using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Microsoft.AspNetCore.Hosting;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault outlives the validators that made its key (third pass, 14 October 2026; plan 8.8).
    ///
    /// A vault's Bitcoin sits under a threshold key whose shares the validators of its creation hold. When fewer of them
    /// run than sign together, nothing of the vault can ever be signed again: a withdrawal fixed on its coins can be
    /// neither paid nor given up, and the Bitcoin is lost. Every epoch the chain counts each key's holders that are still
    /// active with their stake bonded; when half of those it can spare are gone the key is due, the validators of the day
    /// make a new one by the rule a creation follows, and the old key's coins are moved to it by transactions fixed by
    /// rule and signed by the old key's holders.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class BtcAttest21_VaultRekeyTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private Btc _btc = new(Checkpoint - 11);
        private readonly Network? _priorNetwork = Globals.BTCNetwork;

        public BtcAttest21_VaultRekeyTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BTCNetwork = Network.Main;
            BtcVaultKeyService.ForgetAttempts();
        }

        public override void Dispose()
        {
            Globals.BTCNetwork = _priorNetwork;
            BtcVaultKeyService.ForgetAttempts();
            BtcAttestRules.ExitReopenBurialBlocksOverride = null;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;

        // ── Bitcoin side ─────────────────────────────────────────────────────────────

        private async Task<BtcTx> Deposit(NBitcoin.Script vault, long sats)
        {
            var tx = Pay(vault, sats);
            await Report(_btc.Mine(tx));
            return tx;
        }

        private async Task Report(long bitcoinHeight)
        {
            _btc.MineEmpty(BtcAttestRules.Depth);
            var meta = BtcAttestStore.GetMeta()!;
            var headers = _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            var report = Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, BtcAttestRules.EpochOf(Tip + 1)));
            var tx = Signed(report);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
        }

        private async Task<BtcTx> SignAndConfirm(VaultPin pin)
        {
            var tx = BtcTx.Parse(pin.TxHex, Network.Main);
            Assert.Equal(pin.Txid, tx.GetHash().ToString());
            await Report(_btc.Mine(tx));
            return tx;
        }

        // ── VFX side ─────────────────────────────────────────────────────────────────

        private static VfxTx SignedBy(V signer, string to, TransactionType type, object data)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = to, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = type, Data = JsonConvert.SerializeObject(data),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        private VfxTx Request(string vault, decimal amount, int feeRate = 10) =>
            SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") });

        private async Task<VfxTx> Mine(VfxTx tx)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
            return tx;
        }

        private static VaultWithdrawalRow Row(VfxTx request, string vault) => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault))!;

        private static VfxTx Lifecycle(V v, TransactionType type, long height) => new()
        {
            TransactionType = type, FromAddress = v.Address, ToAddress = v.Address, Hash = $"{type}-{height}-{v.Address}",
            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.1", FrostPublicKey = v.Pub, IsS3C = false }),
        };

        /// <summary>
        /// Moves the chain to the next epoch's first block the way a node gets there: the validators in
        /// <paramref name="running"/> announce themselves on the way (the registry counts what the blocks hold), those in
        /// <paramref name="leaving"/> send their exit.
        /// </summary>
        private async Task ToNextEpoch(IEnumerable<V> running, IEnumerable<V>? leaving = null)
        {
            var epochStart = H1 + ((Tip - H1) / BtcAttestRules.EpochBlocks + 1) * BtcAttestRules.EpochBlocks;
            var h = epochStart - 20;
            foreach (var v in running)
            {
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = h, Hash = $"h{h}-{Guid.NewGuid():N}", Transactions = new List<VfxTx> { Lifecycle(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h) } });
                h++;
            }
            foreach (var v in leaving ?? Enumerable.Empty<V>())
            {
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = h, Hash = $"h{h}-{Guid.NewGuid():N}", Transactions = new List<VfxTx> { Lifecycle(v, TransactionType.VBTC_V2_VALIDATOR_EXIT, h) } });
                h++;
            }
            await Apply(epochStart);
        }

        /// <summary>A key ceremony as validators run it: a new key UID, a real key, and each participant's attestation.</summary>
        private static (string KeyUid, string Address, NBitcoin.Script Script, string Proof) Ceremony(string rekeyOf, IEnumerable<V> participants, int threshold, string leader, string? uidOfVault = null,
            long? dueOnOtherBranch = null)
        {
            // The UID the chain fixes for the vault's next key (its due key's NextKeyHex, and a time). On another branch the
            // key may have fallen due at another block.
            var current = BtcAttestStore.ScriptRowForVault(uidOfVault ?? rekeyOf);
            if (current != null && dueOnOtherBranch != null)
                current = new VaultDepositScriptRow { SmartContractUID = current.SmartContractUID, Generation = current.Generation, RekeyDueSinceVfxHeight = dueOnOtherBranch.Value };
            var keyUid = current != null ? BtcVaultKeys.NewKeyUid(current) : FrostDkgAttestation.NewContractUid();
            var groupKey = Convert.ToHexString(new Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            var list = participants.ToList();
            var canonical = FrostDkgAttestation.Canonical(list.Select(p => p.Address));
            var keyPackageHash = FrostDkgAttestation.KeyPackageHash("pkp|" + keyUid); // the package every participant finished with
            var message = FrostDkgAttestation.Message(keyUid, groupKey, address, leader, threshold, canonical, rekeyOf, keyPackageHash);
            var proof = FrostDkgAttestation.BuildProof(keyUid, groupKey, address, leader, threshold, canonical,
                list.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, p.Key, p.Pub) }), keyPackageHash);
            return (keyUid, address, ScriptOf(address), proof);
        }

        private static VfxTx RekeyTx(string vault, string proof) =>
            BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, new BtcRekey { ContractUID = vault, DKGProof = proof }.ToCanonicalJson());

        private static async Task Refused(VfxTx tx, string because)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.False(ok, $"accepted; expected: {because}");
            Assert.Contains(because, why);
        }

        private static FrostSigningStartRequest Announce(string keyUid, NBitcoin.Script coinScript, string reference, BtcTx tx, string leader)
        {
            var prevouts = tx.Inputs.Select(i =>
            {
                var coin = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(i.PrevOut.Hash.ToString(), i.PrevOut.N));
                return new PinnedWithdrawalCoin { TxId = i.PrevOut.Hash.ToString(), Vout = i.PrevOut.N, ValueSats = (ulong)(coin?.ValueSats ?? 77_777), ScriptPubKeyHex = coinScript.ToHex() };
            }).ToList();
            var spent = prevouts.Select(p => new TxOut(Money.Satoshis((long)p.ValueSats), NBitcoin.Script.FromHex(p.ScriptPubKeyHex))).ToArray();
            var precomputed = tx.PrecomputeTransactionData(spent);
            var sighashes = Enumerable.Range(0, tx.Inputs.Count)
                .Select(i => Convert.ToHexString(tx.GetSignatureHashTaproot(precomputed, new TaprootExecutionData(i) { SigHash = TaprootSigHash.Default }).ToBytes()).ToLowerInvariant())
                .ToList();
            return new FrostSigningStartRequest
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = keyUid, WithdrawalRequestHash = reference, LeaderAddress = leader,
                MessageHash = sighashes[0], InputIndex = 0, InputCount = tx.Inputs.Count, AllInputSighashes = sighashes,
                UnsignedTxHex = tx.ToHex(), Prevouts = prevouts, Timestamp = TimeUtil.GetTime(),
            };
        }

        private static async Task<decimal> Spendable(string vault, V who) =>
            (await VBTCService.TryGetAvailableTransparentVbtcBalance(vault, who.Address)).availableBalance;

        // ── Health ───────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AKey_IsDueWhenHalfOfTheHoldersItCanSpareAreGone_AndCountedAgainEveryEpoch()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.Equal(0, key.Generation);
            Assert.Equal(vault.Uid, key.KeyUID);
            Assert.Equal(Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), key.Holders);
            Assert.Equal(3, BtcVaultKeys.MinSigners(key));              // 51% of four, rounded up
            Assert.Equal(-1, key.HealthyHolders);                       // not looked at before the first epoch
            Assert.Equal(1, BtcVaultKeys.SpareBeforeRekey(4, 3));
            Assert.Equal(17, BtcVaultKeys.SpareBeforeRekey(100, 67));

            // All four still run: counted, not due.
            await ToNextEpoch(Signers);
            key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.Equal(4, key.HealthyHolders);
            Assert.Equal(0, key.RekeyDueSinceVfxHeight);
            var lookedAt = key.LastModifiedHeight;

            // One sends its exit: three still sign, but the key has nothing left to spare. Due from that epoch on.
            await ToNextEpoch(Signers.Take(3), leaving: Signers.Skip(3));
            key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.Equal(3, key.HealthyHolders);
            Assert.Equal(Tip, key.RekeyDueSinceVfxHeight);
            Assert.True(key.LastModifiedHeight > lookedAt);
            Assert.Null(BtcVaultKeys.CannotSignRefusal(vault.Uid));     // still signs: withdrawals go on
            var dueAt = key.RekeyDueSinceVfxHeight;

            // Nothing changed at the next epoch: the row is not written again, and the key stays due from the same block.
            var stamped = key.LastModifiedHeight;
            await ToNextEpoch(Signers.Take(3));
            key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.Equal(stamped, key.LastModifiedHeight);
            Assert.Equal(dueAt, key.RekeyDueSinceVfxHeight);
        }

        [Fact]
        public async Task AKeyThatCanNoLongerSign_TakesNoNewWithdrawalAndNoBridgeLock()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 300_000);
            await Mine(Request(vault.Uid, 0.0005M));                  // before: accepted and fixed

            await ToNextEpoch(Signers.Take(2), leaving: Signers.Skip(2));
            var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.Equal(2, key.HealthyHolders);
            Assert.Contains("needs to sign", BtcVaultKeys.CannotSignRefusal(vault.Uid));
            await Refused(Request(vault.Uid, 0.0005M), "nothing can be paid from it until it is moved to a new key");
            var lockTx = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = Guid.NewGuid().ToString("N"), Amount = 0.001M, AmountSats = 100_000L, EvmDestination = "0x000000000000000000000000000000000000dEaD" });
            await Refused(lockTx, "nothing can be paid from it until it is moved to a new key");
        }

        // ── Re-key ───────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ADueKey_IsReplacedByTheValidatorsOfTheDay_UnderTheRuleACreationFollows()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var stillHere = Signers.Take(3).ToList();
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);

            // Not due yet: refused.
            await Refused(RekeyTx(vault.Uid, ceremony.Proof), "is not due for replacement");

            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);
            ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address); // made now that it is due: its UID is the one fixed for it

            // What a creation's ceremony must be, a re-key's must be: nearly every eligible validator, each attesting.
            await Refused(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere.Take(2), 3, Signers[0].Address).Proof), "must list 3 to 512 distinct participants");
            await Refused(RekeyTx(vault.Uid, Ceremony(vault.Uid, Signers, 3, Signers[0].Address).Proof), "is not an eligible validator"); // the one that left
            var forged = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            var proof = FrostDkgAttestation.ParseProof(forged.Proof)!;
            proof.Attestations[0].Signature = proof.Attestations[1].Signature;
            await Refused(RekeyTx(vault.Uid, FrostDkgAttestation.BuildProof(proof.ContractUID, proof.GroupPublicKey, proof.TaprootAddress, proof.Owner, proof.Threshold, proof.Participants, proof.Attestations, proof.PublicKeyPackageHash)), "has no valid attestation");
            // The new key's UID is its own: not the vault's, not a contract's.
            var asVault = FrostDkgAttestation.ParseProof(Ceremony(vault.Uid, stillHere, 2, Signers[0].Address).Proof)!;
            await Refused(RekeyTx(vault.Uid, BuildWithUid(asVault, vault.Uid, stillHere)), "the new key's UID is the vault's own");
            // And the vault is named exactly; an S3C vault's key is not the chain's to move.
            var s3c = await CreateS3CVault(Tip + 1);
            // (by the re-key's own rule, judged before the exact-UID rule looks the contract up)
            await Refused(RekeyTx(vault.Uid.ToUpperInvariant(), ceremony.Proof), "a re-key names the vault's UID exactly");
            await Refused(RekeyTx(s3c, ceremony.Proof), "is not due for replacement");

            var rekey = RekeyTx(vault.Uid, ceremony.Proof);
            var (ok, why) = await Verify(rekey, Tip + 1);
            Assert.True(ok, why);
            // One re-key of a vault a block.
            var state = new BtcAttestBlockRules.State();
            Assert.True(BtcAttestBlockRules.TryRegister(rekey, state).Ok);
            Assert.Equal(BtcAttestBlockRules.OneRekeyReason, BtcAttestBlockRules.TryRegister(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, Signers[1].Address).Proof), state).Reason);
            await Apply(Tip + 1, rekey);

            var keys = BtcAttestStore.ScriptRowsForVault(vault.Uid);
            Assert.Equal(2, keys.Count);
            Assert.Equal(Tip, keys[0].RetiredAtVfxHeight);
            var current = keys[1];
            Assert.Equal(current.ScriptHex, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex);
            Assert.Equal(1, current.Generation);
            Assert.Equal(ceremony.KeyUid, current.KeyUID);
            Assert.Equal(ceremony.Address, current.DepositAddress);
            Assert.Equal(stillHere.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), current.Holders);
            Assert.Equal(2, current.MinSigners);           // 67% of three, never all three (RekeyThreshold)
            Assert.Equal(vault.Uid, BtcVaultKeys.VaultOf(ceremony.KeyUid));
            // A signing session names the key. Every check about the vault's exits and withdrawals maps it to the vault:
            // an exit pinned on the new key's coins is judged as the vault's, never refused for naming another contract.
            Assert.Equal(vault.Uid, VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.VaultOf(ceremony.KeyUid));
            var exitReference = BtcWithdrawals.ExitSigningReference(new string('a', 64), vault.Uid);
            Assert.DoesNotContain("prefix does not match", VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.BridgeExitNoLongerSignable(exitReference, ceremony.KeyUid) ?? "");
            Assert.DoesNotContain("prefix does not match", VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.ResolveBtcExitForContract(exitReference, ceremony.KeyUid).Reason);
            Assert.Equal(VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.ResolveBtcExitForContract(exitReference, vault.Uid).Reason,
                VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.ResolveBtcExitForContract(exitReference, ceremony.KeyUid).Reason);
            Assert.Equal(current.Holders, BtcWithdrawalSigner.SignersOf(ceremony.KeyUid));
            Assert.Equal(Signers.Count, BtcWithdrawalSigner.SignersOf(vault.Uid).Count); // the vault's UID still names its first key

            // Once: the vault is not due any more, and the key UID is taken.
            await Refused(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, Signers[0].Address).Proof), "is not due for replacement");
            Assert.Equal(current.GroupKeyHex, FrostDkgGuard.ResolveOnChainGroupPublicKey(ceremony.KeyUid));

            // The API shows the vault at its new address, with both keys.
            var view = JObject.FromObject(BtcVaultView.Vault(vault.Uid)!);
            Assert.Equal(ceremony.Address, (string)view["DepositAddress"]!);
            Assert.Equal(2, ((JArray)view["Keys"]!).Count);
            Assert.True((bool)view["Keys"]![1]!["Current"]!);
        }

        [Fact]
        public async Task AReKeyAndAValidatorLeaving_LeaveTheVaultsKeySharesWhereTheyAre()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var oldGroup = BtcAttestStore.ScriptRowForVault(vault.Uid)!.GroupKeyHex;
            // Each holder's share of the vault's first key, as its node keeps it.
            FrostValidatorKeyStore Share(string uid, V holder, string group) => new()
            {
                SmartContractUID = uid, ValidatorAddress = holder.Address, KeyPackage = $"kp|{uid}|{holder.Address}", PubkeyPackage = "pkp|" + uid,
                GroupPublicKey = group, CreatedTimestamp = TimeUtil.GetTime(),
            };
            foreach (var s in Signers)
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Share(vault.Uid, s, oldGroup)));

            // A holder leaves, the key falls due, and the vault moves to a new key made by those still here.
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            var newGroup = FrostDkgAttestation.ParseProof(ceremony.Proof)!.GroupPublicKey;
            var (ok, why) = await Verify(RekeyTx(vault.Uid, ceremony.Proof), Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, RekeyTx(vault.Uid, ceremony.Proof));
            Assert.Equal(Tip, BtcAttestStore.ScriptRowsForVault(vault.Uid)[0].RetiredAtVfxHeight);

            // The new key's shares are kept under the new key's UID, beside the old ones.
            foreach (var s in stillHere)
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Share(ceremony.KeyUid, s, newGroup)));
            // Neither a save nor a relabel puts the new key over the vault's own shares.
            Assert.False(FrostValidatorKeyStore.SaveKeyPackage(Share(vault.Uid, Signers[0], newGroup)));
            Assert.False(FrostValidatorKeyStore.UpdateSmartContractUID(FrostValidatorKeyStore.GetKeyPackage(ceremony.KeyUid, Signers[0].Address)!.Id, vault.Uid));

            // Every share of the retired key is still there, the departed holder's included: its coins can still be
            // signed out by hand while they are kept.
            foreach (var s in Signers)
            {
                var kept = FrostValidatorKeyStore.GetKeyPackage(vault.Uid, s.Address);
                Assert.NotNull(kept);
                Assert.Equal($"kp|{vault.Uid}|{s.Address}", kept!.KeyPackage);
                Assert.Equal(oldGroup, kept.GroupPublicKey);
            }
            Assert.Equal(Signers.Count + stillHere.Count, FrostValidatorKeyStore.GetAllKeyPackages().Count);
        }

        private static string BuildWithUid(FrostDkgAttestation.Proof template, string uid, IEnumerable<V> participants)
        {
            var list = participants.ToList();
            var canonical = FrostDkgAttestation.Canonical(list.Select(p => p.Address));
            var message = FrostDkgAttestation.Message(uid, template.GroupPublicKey, template.TaprootAddress, template.Owner, template.Threshold, canonical);
            return FrostDkgAttestation.BuildProof(uid, template.GroupPublicKey, template.TaprootAddress, template.Owner, template.Threshold, canonical,
                list.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, p.Key, p.Pub) }));
        }

        private async Task<string> CreateS3CVault(long height)
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = VbtcTestContracts.VaultContractData(uid, Minter.Address, NewTaprootAddress(), isS3C: true, snapshot: Signers.Select(s => s.Address));
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Build();
            await Apply(height, tx);
            return uid;
        }

        // ── Sweep ─────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task TheOldKeysCoins_AreMovedByRule_TheFeeFallsOnTheOwner_AndWithdrawalsGoOnUnderTheNewKey()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var coin = await Deposit(vault.Script, 200_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ownerBefore = await Spendable(vault.Uid, Minter);
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            await Mine(RekeyTx(vault.Uid, ceremony.Proof));

            // The sweep is fixed in the re-key's own block: the old key's coin, one output to the new key.
            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            var pin = Assert.Single(sweep.Pins);
            Assert.Equal(new[] { Outpoint(coin, 0) }, pin.Inputs);
            var fee = BtcCanonicalWithdrawal.VSize(1) * BtcWithdrawals.SweepFeeRate;
            Assert.Equal(fee, pin.FeeSats);
            Assert.Equal(200_000 - fee, pin.DestinationSats);
            Assert.Equal(ceremony.Script.ToHex(), sweep.DestinationScriptHex);
            Assert.Equal(VaultCoinStatus.Pinned, BtcAttestStore.Coin(Outpoint(coin, 0))!.Status);
            // Nobody may cancel, raise or release it; the API names it.
            Assert.Equal("Sweep", (string)JObject.FromObject(BtcVaultView.Vault(vault.Uid)!)["OpenWithdrawals"]![0]!["Kind"]!);

            // Signed by the OLD key's holders, under the vault's own UID (the first key's), for that transaction only.
            var sweepTx = BtcTx.Parse(pin.TxHex, Network.Main);
            BtcWithdrawalSigner.SettleBlocksOverride = 0;
            var (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, sweep.Ref, sweepTx, Signers[3].Address));
            Assert.True(ok, why); // the one that left still holds its share of the old key, and may lead
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(ceremony.KeyUid, vault.Script, sweep.Ref, sweepTx, Signers[0].Address));
            Assert.False(ok); // the new key signs nothing of the old key's coins
            Assert.Contains("does not spend the contract deposit address", why);
            Assert.Equal(BtcAttestStore.ScriptRowsForVault(vault.Uid)[0].ScriptHex, BtcVaultKeys.KeyOfCoins(pin.Inputs)!.ScriptHex);

            // Bitcoin shows it: settled, and the vault's coin is now under the new key.
            await SignAndConfirm(pin);
            Assert.Equal(VaultWithdrawalState.Settled, BtcAttestStore.Withdrawal(sweep.Ref)!.State);
            var moved = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(pin.Txid, 0))!;
            Assert.Equal(200_000 - fee, moved.ValueSats);
            Assert.Equal(ceremony.Script.ToHex(), moved.ScriptHex);
            Assert.Equal(VaultCoinStatus.Unspent, moved.Status);
            var total = BtcAttestStore.Total(vault.Uid);
            Assert.Equal(200_000 - fee, total.HeldSats);
            Assert.Equal(fee, total.SweepFeeSats);
            Assert.Equal(ownerBefore - fee / BtcAttestBalance.SatsPerBtc, await Spendable(vault.Uid, Minter));

            // A withdrawal now: built from the new key's coin, its change back to the new key, signed by the new key's holders.
            var request = await Mine(Request(vault.Uid, 0.0005M));
            var wpin = Assert.Single(Row(request, vault.Uid).Pins);
            Assert.Equal(new[] { moved.Outpoint }, wpin.Inputs);
            var paying = BtcTx.Parse(wpin.TxHex, Network.Main);
            Assert.Equal(ceremony.Script, paying.Outputs[1].ScriptPubKey);
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(ceremony.KeyUid, ceremony.Script, request.Hash, paying, Signers[1].Address));
            Assert.True(ok, why);
            (ok, _) = FrostSigningAuthorization.Authorize(Announce(ceremony.KeyUid, ceremony.Script, request.Hash, paying, Signers[3].Address));
            Assert.False(ok); // not a holder of the new key
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, ceremony.Script, request.Hash, paying, Signers[1].Address));
            Assert.False(ok); // the vault's UID names its first key, which does not hold this coin
            await SignAndConfirm(wpin);
            Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
            Assert.Equal(ceremony.Script.ToHex(), BtcAttestStore.Coin(BtcAttestStore.OutpointKey(wpin.Txid, 1))!.ScriptHex);
        }

        /// <summary>
        /// A signing session on a re-keyed vault names the new key's UID, while a cancellation is filed under the vault's.
        /// Round 2 maps the key to its vault before asking whether a cancellation is being voted on: a holder gives no
        /// share for a withdrawal whose cancellation is open, and gives it as before when none is.
        /// </summary>
        [Fact]
        public async Task OnAReKeyedVault_AnOpenCancellation_StopsTheRound2Share()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            await Mine(RekeyTx(vault.Uid, ceremony.Proof));
            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            await SignAndConfirm(sweep.Pins[0]);
            var request = await Mine(Request(vault.Uid, 0.0005M));
            var paying = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);
            var leader = stillHere[1];

            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            async Task<string> Round2()
            {
                var start = Announce(ceremony.KeyUid, ceremony.Script, request.Hash, paying, leader.Address);
                start.SignerAddresses = stillHere.Select(s => s.Address).ToList();
                start.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{start.SessionId}.{leader.Address}.{start.Timestamp}", leader.Key, leader.Pub);
                start.ContentSignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningStartMessage(start), leader.Key, leader.Pub);
                FrostSessionStorage.SigningSessions.TryAdd(start.SessionId, new SigningSession
                {
                    SessionId = start.SessionId, LeaderAddress = leader.Address, StartTimestamp = TimeUtil.GetTime(), LeaderStartTimestamp = start.Timestamp,
                    MessageHash = start.MessageHash, SmartContractUID = ceremony.KeyUid, WithdrawalRequestHash = request.Hash, MyKeyPackage = "kp",
                    StartContentSignature = start.ContentSignature, StartMessage = FrostDkgLeaderAuth.SigningStartMessage(start),
                });
                try
                {
                    const string nonces = "{}";
                    var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"/frost/sign/round2/{start.SessionId}")
                    { Content = new System.Net.Http.StringContent(nonces, System.Text.Encoding.UTF8, "application/json") };
                    req.Headers.TryAddWithoutValidation("X-Frost-Leader", leader.Address);
                    req.Headers.TryAddWithoutValidation("X-Frost-Timestamp", start.Timestamp.ToString());
                    req.Headers.TryAddWithoutValidation("X-Frost-Signature", start.LeaderSignature);
                    req.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.SigningContentHeader,
                        VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningRound2Message(start.SessionId, nonces), leader.Key, leader.Pub));
                    var r = await client.SendAsync(req);
                    var body = await r.Content.ReadAsStringAsync();
                    Assert.DoesNotContain("Leader auth failed", body);
                    return body;
                }
                finally { FrostSessionStorage.SigningSessions.TryRemove(start.SessionId, out _); }
            }

            // No cancellation: this gate lets the share through (later checks answer for the made-up nonces).
            Assert.DoesNotContain("cancellation", await Round2(), StringComparison.OrdinalIgnoreCase);

            // A cancellation mined for this withdrawal, filed (as every cancellation is) under the vault's UID.
            VBTCWithdrawalCancellation.SaveCancellation(new VBTCWithdrawalCancellation
            {
                CancellationUID = VBTCWithdrawalCancellation.OnChainUidPrefix + "rekeyed-476", SmartContractUID = vault.Uid, OwnerAddress = Minter.Address,
                WithdrawalRequestHash = request.Hash, IsProcessed = false, RequestTime = TimeUtil.GetTime(), RequestBlockHeight = Tip, ValidatorVotes = new(),
            });
            Assert.Contains("A cancellation of this withdrawal is being voted on", await Round2());
        }

        [Fact]
        public async Task AWithdrawalFixedBeforeTheReKey_IsPaidUnderItsOldKey_AndWhatComesBackThereIsMovedOn()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var request = await Mine(Request(vault.Uid, 0.0005M));
            var oldPin = Assert.Single(Row(request, vault.Uid).Pins);

            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            await Mine(RekeyTx(vault.Uid, ceremony.Proof));
            // Every coin of the old key is held by the withdrawal: nothing to sweep yet.
            Assert.Empty(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            // A new withdrawal waits for the new key's coins: it is not mixed onto the old key's.
            var waiting = await Mine(Request(vault.Uid, 0.0002M));
            Assert.Equal(VaultWithdrawalState.Waiting, Row(waiting, vault.Uid).State);

            // The old withdrawal is paid as fixed; its change comes back to the old key, and is swept on at once.
            await SignAndConfirm(oldPin);
            Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
            var change = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(oldPin.Txid, 1))!;
            Assert.Equal(BtcAttestStore.ScriptRowsForVault(vault.Uid)[0].ScriptHex, change.ScriptHex);
            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            Assert.Equal(new[] { change.Outpoint }, sweep.Pins[0].Inputs);
            await SignAndConfirm(sweep.Pins[0]);
            // The waiting withdrawal is fixed on the moved coin, under the new key.
            var fixedNow = Row(waiting, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, fixedNow.State);
            Assert.Equal(ceremony.Script.ToHex(), BtcVaultKeys.KeyOfCoins(fixedNow.Pins[0].Inputs)!.ScriptHex);
        }

        /// <summary>
        /// A withdrawal fixed on the old key before the re-key, paying no less than the market, that never confirms: a
        /// sweep at the market rate could not take its coins, and they stayed (with the vault's change) under a key whose
        /// holders were leaving. Once it has gone the stopped window unconfirmed, a sweep takes them at double its rate;
        /// the withdrawal is void and refunded in full, and the coins are under the new key (third pass review, H2).
        /// </summary>
        [Fact]
        public async Task AWithdrawalOnTheOldKeyThatNeverConfirms_GivesItsCoinsToASweep()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var request = await Mine(Request(vault.Uid, 0.0005M, feeRate: 40));
            var oldPin = Assert.Single(Row(request, vault.Uid).Pins);

            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            await Mine(RekeyTx(vault.Uid, ceremony.Proof));
            Assert.Empty(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            // The market rate (nothing paid in the last 1,000 blocks: the floor) is below what this withdrawal pays: at it,
            // it is not taken, however long it waits.
            Assert.True(BtcWithdrawals.SweepRateAt(Tip + 1) <= 40);

            var stopped = BtcWithdrawals.MovingSince(Row(request, vault.Uid)) + BtcAttestRules.StuckPinBlocks;
            var looks = stopped % BtcAttestRules.TakeRetryBlocks == 0 ? stopped : stopped + BtcAttestRules.TakeRetryBlocks - stopped % BtcAttestRules.TakeRetryBlocks;
            await AdvanceTo(looks - BtcAttestRules.TakeRetryBlocks);
            Assert.Empty(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            await AdvanceTo(looks);

            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            Assert.Equal(80, sweep.Pins[0].FeeRate);
            Assert.Equal(oldPin.Inputs, sweep.Pins[0].Inputs);
            await SignAndConfirm(sweep.Pins[0]);
            Assert.NotEqual(VaultWithdrawalState.Pinned, Row(request, vault.Uid).State);
            Assert.NotEqual(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
            Assert.Equal(ceremony.Script.ToHex(), BtcAttestStore.ScriptRowOfCoin(BtcAttestStore.Coin(BtcAttestStore.OutpointKey(sweep.Pins[0].Txid, 0)))!.ScriptHex);
        }

        // ── A destination that becomes the vault's own ───────────────────────────────

        /// <summary>
        /// A request mined while the vault's only coin is held, naming the address the vault's next key will have; then
        /// the re-key, the held withdrawal's payment and the sweep of its change. The request is tried again on the moved
        /// coin, now under the very key it names.
        /// </summary>
        private async Task<(string Vault, VfxTx Request, string Moved, NBitcoin.Script NewKey)> RequestToTheNextKey()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var holding = await Mine(Request(vault.Uid, 0.0005M));
            var holdingPin = Assert.Single(Row(holding, vault.Uid).Pins);

            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            var request = await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = ceremony.Address, Amount = 0.0002M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));
            Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State); // the vault's only coin is held
            await Mine(RekeyTx(vault.Uid, ceremony.Proof));

            await SignAndConfirm(holdingPin);
            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            await SignAndConfirm(sweep.Pins[0]);
            var moved = BtcAttestStore.OutpointKey(sweep.Pins[0].Txid, 0);
            Assert.Equal(ceremony.Script.ToHex(), BtcAttestStore.Coin(moved)!.ScriptHex);
            return (vault.Uid, request, moved, ceremony.Script);
        }

        /// <summary>
        /// Without the rule (as every node did before its height): the request is fixed on the moved coin and pays the
        /// vault's own new key, change and all. The signers cannot tell the payment from the change, and the coin is held.
        /// </summary>
        [Fact]
        public async Task BeforeTheRecheckHeight_AWithdrawalToTheNextKeysAddress_IsFixedOnTheMovedCoin()
        {
            var prior = Globals.WithdrawalDestinationRecheckHeight;
            Globals.WithdrawalDestinationRecheckHeight = long.MaxValue;
            try
            {
                var (vault, request, moved, newKey) = await RequestToTheNextKey();
                var row = Row(request, vault);
                Assert.Equal(VaultWithdrawalState.Pinned, row.State);
                Assert.Equal(new[] { moved }, row.Pins[0].Inputs);
                var pinned = BtcTx.Parse(row.Pins[0].TxHex, Network.Main);
                Assert.All(pinned.Outputs, o => Assert.Equal(newKey, o.ScriptPubKey));
                // The signers read the pinned transaction as it was built (the payment first, then the change), so they no
                // longer take the change for a second payment, and the coin is not held for good.
                var keyUid = BtcAttestStore.ScriptRow(newKey.ToHex())?.KeyUID ?? vault;
                var (ok, why) = FrostSigningAuthorization.Authorize(Announce(keyUid, newKey, request.Hash, pinned, Signers[0].Address));
                Assert.True(ok, why);
            }
            finally { Globals.WithdrawalDestinationRecheckHeight = prior; }
        }

        private VfxTx Bump(string vault, string requestHash, long feeRate) =>
            SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_COIN_PIN,
                new { Function = BtcWithdrawals.FeeBumpFunction, ContractUID = vault, WithdrawalRequestHash = requestHash, FeeRate = feeRate, Nonce = Guid.NewGuid().ToString("N") });

        private VfxTx Release(string vault, string requestHash, long feeRate) =>
            SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_COIN_PIN,
                new { Function = BtcWithdrawals.ReleaseFunction, ContractUID = vault, WithdrawalRequestHash = requestHash, FeeRate = feeRate, Nonce = Guid.NewGuid().ToString("N") });

        /// <summary>
        /// A withdrawal asked for before a re-key, to the address the re-key gives the vault, is fixed on the old key's coin
        /// (the address is nobody's yet): it pays that address and returns the change to the old key. Once the re-key is in,
        /// a fee raise returns the change, and a release the whole coin, to the vault's current key, which is the
        /// destination. Read by script, the signers took both for a payment beyond the amount and refused, the signers
        /// lead only a withdrawal's newest transaction, and the coin was held for good. Read as built, both are signed.
        /// </summary>
        [Fact]
        public async Task AWithdrawalToTheNextKeysAddress_FixedBeforeTheReKey_IsSignedWhenRaisedOrReleasedAfterIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            var request = await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = ceremony.Address, Amount = 0.0002M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));
            var first = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);
            Assert.Equal(ceremony.Script, first.Outputs[0].ScriptPubKey);                     // the payment, to the next key
            Assert.Equal(vault.Script, first.Outputs[1].ScriptPubKey);                        // the change, to the old one
            await Mine(RekeyTx(vault.Uid, ceremony.Proof));

            await Mine(Bump(vault.Uid, request.Hash, 20));
            var raised = BtcTx.Parse(Row(request, vault.Uid).Pins[^1].TxHex, Network.Main);
            Assert.All(raised.Outputs, o => Assert.Equal(ceremony.Script, o.ScriptPubKey));    // change to the current key: the destination
            var (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, raised, Signers[0].Address));
            Assert.True(ok, why);

            await Mine(Release(vault.Uid, request.Hash, 30));
            var released = BtcTx.Parse(Row(request, vault.Uid).Pins[^1].TxHex, Network.Main);
            Assert.Equal(ceremony.Script, Assert.Single(released.Outputs).ScriptPubKey);      // the coins back to the current key
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, released, Signers[0].Address));
            Assert.True(ok, why);

            // Still refused: a pinned payment whose first output is not the destination.
            var swapped = raised.Clone();
            swapped.Outputs.Clear();
            swapped.Outputs.Add(raised.Outputs[0].Value, vault.Script);
            Assert.Contains("first output is not the authorized destination",
                FrostSigningAuthorization.ReadPinnedOutputs(swapped, ceremony.Script, new[] { vault.Script, ceremony.Script }, release: false).Reason);
        }

        /// <summary>
        /// A withdrawal is not fixed on coins while its destination is an address of the vault that pays it, checked when
        /// it would be fixed and not only when it was mined: it waits, holding nothing, and is refunded when its window
        /// runs out. The vault's coin stays free and the next withdrawal is paid from it.
        /// </summary>
        [Fact]
        public async Task AWithdrawalWhoseDestinationBecameTheVaultsOwnAddress_HoldsNoCoin_AndIsRefunded()
        {
            var prior = Globals.WithdrawalDestinationRecheckHeight;
            Globals.WithdrawalDestinationRecheckHeight = H1;
            try
            {
                var (vault, request, moved, _) = await RequestToTheNextKey();
                var row = Row(request, vault);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                Assert.Empty(row.Pins);
                Assert.Contains("is an address of vault", row.WaitingReason);
                Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(moved)!.Status);

                // A withdrawal to anybody else is fixed on the free coin as before, at a lower fee rate than the blocked
                // one. The blocked one is not kept past its window to take that coin later: it would be refused it too.
                var next = await Mine(Request(vault, 0.0001M, feeRate: 5));
                Assert.Equal(VaultWithdrawalState.Pinned, Row(next, vault).State);
                Assert.Equal(new[] { moved }, Row(next, vault).Pins[0].Inputs);
                var expiresAt = row.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1;
                Assert.Equal(expiresAt, BtcWithdrawals.ExpiresAtVfxHeight(Row(request, vault)));

                // Its window runs out: closed, and the requester has the amount back.
                var before = await Spendable(vault, Minter);
                await AdvanceTo(expiresAt);
                Assert.Equal(VaultWithdrawalState.Expired, Row(request, vault).State);
                Assert.Equal(before + 0.0002M, await Spendable(vault, Minter));
            }
            finally { Globals.WithdrawalDestinationRecheckHeight = prior; }
        }

        /// <summary>
        /// As for a withdrawal, a bridge exit's part is not fixed on coins while its destination is an address of the vault
        /// that pays it: recorded while the vault's coin was held, naming the next key's address, it waits after the re-key
        /// and the sweep, holds nothing, and fails by rule with its lock restored.
        /// </summary>
        [Fact]
        public async Task AnExitWhoseDestinationBecameTheVaultsOwnAddress_HoldsNoCoin_AndFailsWithItsLockRestored()
        {
            var prior = (Globals.WithdrawalDestinationRecheckHeight, Globals.BridgeIntraBlockGuardHeight);
            var caster = Signers[0];
            Globals.WithdrawalDestinationRecheckHeight = H1;
            Globals.BridgeIntraBlockGuardHeight = 1;
            Globals.BootstrapCasterAddresses.Add(caster.Address);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 1_000_000);
                var holding = await Mine(Request(vault.Uid, 0.005M));
                var holdingPin = Assert.Single(Row(holding, vault.Uid).Pins);
                var lockId = Guid.NewGuid().ToString("N");
                await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                    new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = lockId, Amount = 0.004M, AmountSats = 400_000L, EvmDestination = "0x" + new string('a', 40) }));

                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, caster.Address);
                var burn = "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                var exit = SignedBy(caster, caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
                {
                    Function = "VBTCBridgeExitToBTC()", ContractUID = vault.Uid, LockId = lockId,
                    Amount = 0.004M, AmountSats = 400_000L, TotalAmount = 0.004M, TotalAmountSats = 400_000L,
                    BtcDestination = ceremony.Address, BaseBurnTxHash = burn,
                    Allocations = new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = 0.004M } },
                });
                exit.Fee = 0; exit.Build(); exit.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(exit.Hash, caster.Key, caster.Pub);
                await Mine(exit);
                var record = VBTCBridgeBtcExitState.GetByBurnHash(burn)!;
                var partRef = BtcWithdrawals.ExitRefOf(record, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, BtcAttestStore.Withdrawal(partRef)!.State); // the vault's only coin is held
                await Mine(RekeyTx(vault.Uid, ceremony.Proof));

                await SignAndConfirm(holdingPin);
                var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
                await SignAndConfirm(sweep.Pins[0]);
                var moved = BtcAttestStore.OutpointKey(sweep.Pins[0].Txid, 0);

                var part = BtcAttestStore.Withdrawal(partRef)!;
                Assert.Equal(VaultWithdrawalState.Waiting, part.State);
                Assert.Empty(part.Pins);
                Assert.Contains("is an address of vault", part.WaitingReason);
                Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(moved)!.Status);

                await AdvanceTo(part.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.Equal(VaultWithdrawalState.Expired, BtcAttestStore.Withdrawal(partRef)!.State);
                Assert.True(VBTCBridgeBtcExitState.GetByBurnHash(burn)!.IsComplete);
                Assert.False(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked);
            }
            finally
            {
                Globals.BootstrapCasterAddresses.Remove(caster.Address);
                (Globals.WithdrawalDestinationRecheckHeight, Globals.BridgeIntraBlockGuardHeight) = prior;
            }
        }

        private VfxTx RequestTo(string vault, string btcAddress, decimal amount, int feeRate = 10) =>
            SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = btcAddress, Amount = amount, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") });

        /// <summary>
        /// A release returns a withdrawal's coins to the vault's current key. With two coins, the first closes the released
        /// withdrawal and the second is looked at with no withdrawal holding it. Below the height its output, paying the
        /// address another withdrawal asked for before the re-key gave it to the vault, was taken for that withdrawal's
        /// payment: settled, while the Bitcoin never left the vault. From the height an output to the vault's own key pays
        /// nobody: the withdrawal stays open, does not claim the release kept as a payment either, and is refunded when its
        /// window runs out.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AReleaseToTheNewKey_DoesNotPayAWithdrawalAskedForToThatAddress_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.VreeActivationHeight, Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight);
            Globals.VreeActivationHeight = 1;                       // payments are attributed by destination
            Globals.WithdrawalDestinationRecheckHeight = H1;        // and a withdrawal to the vault's own address is never fixed
            Globals.WithdrawalOwnScriptAttributionHeight = fromTheHeight ? H1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 30_000);
                await Deposit(vault.Script, 30_000);
                var released = await Mine(Request(vault.Uid, 0.0005M));
                Assert.Equal(2, Assert.Single(Row(released, vault.Uid).Pins).Inputs.Count);
                await Deposit(vault.Script, 55_000); // free, and too little for the next withdrawal

                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
                // Asked for before the re-key, to the address the re-key gives the vault, for what the release's two coins hold.
                var toNextKey = await Mine(RequestTo(vault.Uid, ceremony.Address, 0.0006M));
                Assert.Equal(VaultWithdrawalState.Waiting, Row(toNextKey, vault.Uid).State);
                await Mine(RekeyTx(vault.Uid, ceremony.Proof));
                var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
                await SignAndConfirm(sweep.Pins[0]);

                await Mine(Release(vault.Uid, released.Hash, 30));
                var release = Row(released, vault.Uid).Pins[^1];
                Assert.True(release.IsRelease);
                Assert.Equal(2, release.Inputs.Count);
                var releaseTx = await SignAndConfirm(release);
                Assert.Equal(ceremony.Script, Assert.Single(releaseTx.Outputs).ScriptPubKey);
                Assert.Equal(VaultWithdrawalState.Released, Row(released, vault.Uid).State);

                var row = Row(toNextKey, vault.Uid);
                if (!fromTheHeight)
                {
                    // Settled by the release, whose Bitcoin is back in the vault.
                    Assert.Equal(VaultWithdrawalState.Settled, row.State);
                    Assert.Equal(release.Txid, row.SettledTxid);
                    return;
                }
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                Assert.Null(row.SettledTxid);
                Assert.Empty(row.Pins);
                // Kept as a payment nothing was open for; the withdrawal, tried again on the vault's changed coins, did not claim it.
                var kept = BtcAttestStore.Payment(release.Txid, vault.Uid);
                Assert.NotNull(kept);
                Assert.Null(kept!.ClaimedByRef);

                var before = await Spendable(vault.Uid, Minter);
                await AdvanceTo(BtcWithdrawals.ExpiresAtVfxHeight(row));
                Assert.Equal(VaultWithdrawalState.Expired, Row(toNextKey, vault.Uid).State);
                Assert.Equal(before + 0.0006M, await Spendable(vault.Uid, Minter));
                Assert.Null(BtcAttestStore.Payment(release.Txid, vault.Uid)!.ClaimedByRef);
            }
            finally { (Globals.VreeActivationHeight, Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight) = prior; }
        }

        /// <summary>
        /// A withdrawal fixed on the old key's coin before the re-key, to the address the re-key gives the vault, that never
        /// confirms: a sweep takes its coin once it has stopped moving, and pays the new key. Below the height the sweep was
        /// taken for the withdrawal's payment: the withdrawal was settled with nothing paid, and the sweep was void. From the
        /// height the sweep is the sweep: settled, and the withdrawal is void and refunded.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASweepOfAStoppedWithdrawalsCoin_DoesNotPayItsDestinationWhenThatIsTheNewKey_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.VreeActivationHeight, Globals.WithdrawalOwnScriptAttributionHeight);
            Globals.VreeActivationHeight = 1;
            Globals.WithdrawalOwnScriptAttributionHeight = fromTheHeight ? H1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
                var request = await Mine(RequestTo(vault.Uid, ceremony.Address, 0.002M, feeRate: 40));
                var oldPin = Assert.Single(Row(request, vault.Uid).Pins);
                await Mine(RekeyTx(vault.Uid, ceremony.Proof));
                var before = await Spendable(vault.Uid, Minter);

                var stopped = BtcWithdrawals.MovingSince(Row(request, vault.Uid)) + BtcAttestRules.StuckPinBlocks;
                await AdvanceTo(stopped % BtcAttestRules.TakeRetryBlocks == 0 ? stopped : stopped + BtcAttestRules.TakeRetryBlocks - stopped % BtcAttestRules.TakeRetryBlocks);
                var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
                Assert.Equal(oldPin.Inputs, sweep.Pins[0].Inputs);
                Assert.Equal(ceremony.Script.ToHex(), sweep.DestinationScriptHex);
                await SignAndConfirm(sweep.Pins[0]);

                var row = Row(request, vault.Uid);
                var swept = BtcAttestStore.Withdrawal(sweep.Ref)!;
                if (!fromTheHeight)
                {
                    Assert.Equal(VaultWithdrawalState.Settled, row.State);
                    Assert.Equal(sweep.Pins[0].Txid, row.SettledTxid);
                    Assert.Equal(VaultWithdrawalState.Void, swept.State);
                    return;
                }
                Assert.Equal(VaultWithdrawalState.Void, row.State);
                Assert.Equal(VaultWithdrawalState.Settled, swept.State);
                Assert.Equal(sweep.Pins[0].Txid, swept.SettledTxid);
                Assert.True(await Spendable(vault.Uid, Minter) > before); // refunded (less the sweep's fee, which falls on the owner)
            }
            finally { (Globals.VreeActivationHeight, Globals.WithdrawalOwnScriptAttributionHeight) = prior; }
        }

        /// <summary>
        /// A holder's withdrawal fixed on the old key's coin before the re-key, to the address the re-key gives the vault.
        /// Its own transaction confirms after the re-key: the payment output is now a coin of the vault. Below the height
        /// the withdrawal was settled, the holder's vBTC spent and the owner's figure grown by it, with nothing paid out.
        /// From the height it is closed unpaid as a release is: the holder has the amount back less the Bitcoin fee that
        /// transaction cost, that fee is added back to the owner, and the vault's coins are exactly what Bitcoin shows.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AWithdrawalFixedToTheNextKeysAddress_IsNotPaidByItsOwnTransactionAfterTheReKey_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.WithdrawalOwnScriptAttributionHeight;
            Globals.WithdrawalOwnScriptAttributionHeight = fromTheHeight ? H1 : long.MaxValue;
            try
            {
                await Start();
                var holder = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                await Mine(SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = 0.0005M }));
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
                var request = await Mine(SignedBy(holder, holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = ceremony.Address, Amount = 0.0003M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));
                var pin = Assert.Single(Row(request, vault.Uid).Pins);
                Assert.Equal(ceremony.Script, BtcTx.Parse(pin.TxHex, Network.Main).Outputs[0].ScriptPubKey); // fixed while the address was nobody's
                await Mine(RekeyTx(vault.Uid, ceremony.Proof));
                var holderBefore = await Spendable(vault.Uid, holder);
                var ownerBefore = await Spendable(vault.Uid, Minter);
                var heldBefore = BtcAttestStore.Total(vault.Uid).HeldSats;

                await SignAndConfirm(pin);
                var row = Row(request, vault.Uid);
                // What it paid is the vault's: a coin under the new key. The vault holds what Bitcoin shows, less the fee only.
                var paidOut = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(pin.Txid, 0))!;
                Assert.Equal(ceremony.Script.ToHex(), paidOut.ScriptHex);
                Assert.Equal(pin.DestinationSats, paidOut.ValueSats);
                Assert.Equal(heldBefore - pin.FeeSats, BtcAttestStore.Total(vault.Uid).HeldSats);
                var fee = pin.FeeSats / BtcAttestBalance.SatsPerBtc;
                if (!fromTheHeight)
                {
                    // Settled: the holder's 0.0003 is spent, and the owner is credited with Bitcoin that never left.
                    Assert.Equal(VaultWithdrawalState.Settled, row.State);
                    Assert.Equal(holderBefore, await Spendable(vault.Uid, holder));
                    Assert.Equal(ownerBefore + 0.0003M - fee, await Spendable(vault.Uid, Minter));
                    return;
                }
                Assert.Equal(VaultWithdrawalState.Released, row.State);
                Assert.Equal(pin.Txid, row.SettledTxid);
                Assert.Contains("an address of vault", row.WaitingReason);
                var mined = VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid)!;
                Assert.Equal(VBTCWithdrawalStatus.Cancelled, mined.Status);
                Assert.True(mined.IsCompleted);
                Assert.Equal(holderBefore + 0.0003M - fee, await Spendable(vault.Uid, holder));
                Assert.Equal(ownerBefore, await Spendable(vault.Uid, Minter)); // the fee is the requester's, as for a release
                Assert.Equal(pin.FeeSats, BtcAttestStore.Total(vault.Uid).ReleaseFeeSats);
            }
            finally { Globals.WithdrawalOwnScriptAttributionHeight = prior; }
        }

        /// <summary>
        /// As for a withdrawal, a bridge exit's part fixed before the re-key to the address the re-key gives its vault is not
        /// paid by its own transaction confirming after it. Below the height the exit completed with nothing paid out; from
        /// the height the part is void, the exit fails by rule and its lock is restored.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitPartFixedToTheNextKeysAddress_IsNotPaidByItsOwnTransactionAfterTheReKey_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.WithdrawalOwnScriptAttributionHeight, Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight);
            var caster = Signers[0];
            Globals.WithdrawalOwnScriptAttributionHeight = fromTheHeight ? H1 : long.MaxValue;
            Globals.BridgeIntraBlockGuardHeight = 1;
            Globals.BridgeVoidKeepsLocksHeight = 1;
            Globals.BootstrapCasterAddresses.Add(caster.Address);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 1_000_000);
                var lockId = Guid.NewGuid().ToString("N");
                await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                    new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = lockId, Amount = 0.004M, AmountSats = 400_000L, EvmDestination = "0x" + new string('a', 40) }));
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, caster.Address);
                var burn = "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                var exit = SignedBy(caster, caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
                {
                    Function = "VBTCBridgeExitToBTC()", ContractUID = vault.Uid, LockId = lockId,
                    Amount = 0.004M, AmountSats = 400_000L, TotalAmount = 0.004M, TotalAmountSats = 400_000L,
                    BtcDestination = ceremony.Address, BaseBurnTxHash = burn,
                    Allocations = new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = 0.004M } },
                });
                exit.Fee = 0; exit.Build(); exit.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(exit.Hash, caster.Key, caster.Pub);
                await Mine(exit);
                var partRef = BtcWithdrawals.ExitRefOf(VBTCBridgeBtcExitState.GetByBurnHash(burn)!, vault.Uid);
                var pin = Assert.Single(BtcAttestStore.Withdrawal(partRef)!.Pins);
                await Mine(RekeyTx(vault.Uid, ceremony.Proof));
                var heldBefore = BtcAttestStore.Total(vault.Uid).HeldSats;

                await SignAndConfirm(pin);
                var part = BtcAttestStore.Withdrawal(partRef)!;
                var record = VBTCBridgeBtcExitState.GetByBurnHash(burn)!;
                Assert.Equal(ceremony.Script.ToHex(), BtcAttestStore.Coin(BtcAttestStore.OutpointKey(pin.Txid, 0))!.ScriptHex);
                Assert.Equal(heldBefore - pin.FeeSats, BtcAttestStore.Total(vault.Uid).HeldSats);
                Assert.True(record.IsComplete);
                if (!fromTheHeight)
                {
                    Assert.Equal(VaultWithdrawalState.Settled, part.State);
                    Assert.False(record.IsFailedRecord);
                    Assert.Equal(400_000, BtcAttestStore.Total(vault.Uid).SettledExitSats);
                    return;
                }
                Assert.Equal(VaultWithdrawalState.Void, part.State);
                Assert.Contains("an address of vault", part.WaitingReason);
                Assert.True(record.IsFailedRecord);
                Assert.False(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked); // restored
                Assert.Equal(0, BtcAttestStore.Total(vault.Uid).SettledExitSats);
            }
            finally
            {
                Globals.BootstrapCasterAddresses.Remove(caster.Address);
                (Globals.WithdrawalOwnScriptAttributionHeight, Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight) = prior;
            }
        }

        // ── An exit over two vaults, to the address one of them is re-keyed to ───────

        private sealed record TwoVaultExit(string X, string Y, string XLock, string YLock, string Burn, string XRef, string YRef, VaultPin XPin, VaultPin YPin, NBitcoin.Script XNewKey, NBitcoin.Script YScript);

        /// <summary>
        /// Runs <paramref name="body"/> on an exit drawing 0.002 from each of two vaults, X and Y, recorded and pinned on both
        /// before X's re-key, to the address that re-key gives X; X is then re-keyed. Withdrawal destinations are re-checked
        /// from the start, as on the custom testnet; <see cref="Globals.WithdrawalOwnScriptAttributionHeight"/> as given. A
        /// <paramref name="burner"/> is carried as the exit's Base burner (recorded from Globals.ExitPartRefundHeight).
        /// </summary>
        private async Task WithATwoVaultExitToTheNextKey(bool fromTheHeight, Func<TwoVaultExit, Task> body, string? burner = null)
        {
            var prior = (Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight, Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight);
            var caster = Signers[0];
            Globals.WithdrawalOwnScriptAttributionHeight = fromTheHeight ? H1 : long.MaxValue;
            Globals.WithdrawalDestinationRecheckHeight = H1;
            Globals.BridgeIntraBlockGuardHeight = 1;
            Globals.BridgeVoidKeepsLocksHeight = 1;
            Globals.BootstrapCasterAddresses.Add(caster.Address);
            try
            {
                await Start();
                var x = await CreateVault(H1 + 1, keyHolders: Signers);
                var y = await CreateVault(H1 + 2, keyHolders: Signers);
                await Deposit(x.Script, 1_000_000);
                await Deposit(y.Script, 1_000_000);
                async Task<string> LockOn(string vault)
                {
                    var lockId = Guid.NewGuid().ToString("N");
                    await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                        new { Function = "VBTCBridgeLock()", ContractUID = vault, LockId = lockId, Amount = 0.002M, AmountSats = 200_000L, EvmDestination = "0x" + new string('a', 40) }));
                    return lockId;
                }
                var xLock = await LockOn(x.Uid);
                var yLock = await LockOn(y.Uid);

                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(x.Uid, stillHere, 2, caster.Address);
                var burn = "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                var exit = SignedBy(caster, caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
                {
                    Function = "VBTCBridgeExitToBTC()", ContractUID = x.Uid, LockId = xLock,
                    Amount = 0.004M, AmountSats = 400_000L, TotalAmount = 0.004M, TotalAmountSats = 400_000L,
                    BtcDestination = ceremony.Address, BaseBurnTxHash = burn,
                    Allocations = new List<PoolUnlockAllocation>
                    {
                        new() { LockId = xLock, SmartContractUID = x.Uid, UnlockAmount = 0.002M },
                        new() { LockId = yLock, SmartContractUID = y.Uid, UnlockAmount = 0.002M },
                    },
                });
                if (burner != null)
                {
                    var data = JObject.Parse(exit.Data);
                    data["BaseBurner"] = burner;
                    exit.Data = JsonConvert.SerializeObject(data);
                }
                exit.Fee = 0; exit.Build(); exit.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(exit.Hash, caster.Key, caster.Pub);
                await Mine(exit);
                var record = VBTCBridgeBtcExitState.GetByBurnHash(burn)!;
                var xRef = BtcWithdrawals.ExitRefOf(record, x.Uid);
                var yRef = BtcWithdrawals.ExitRefOf(record, y.Uid);
                var xPin = Assert.Single(BtcAttestStore.Withdrawal(xRef)!.Pins);
                var yPin = Assert.Single(BtcAttestStore.Withdrawal(yRef)!.Pins);
                await Mine(RekeyTx(x.Uid, ceremony.Proof));
                Assert.Equal(200_000, VBTCBridgeLockState.GetByLockId(xLock)!.UnlockedAmountSats); // drawn by the exit
                await body(new TwoVaultExit(x.Uid, y.Uid, xLock, yLock, burn, xRef, yRef, xPin, yPin, ceremony.Script, y.Script));
            }
            finally
            {
                Globals.BootstrapCasterAddresses.Remove(caster.Address);
                (Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight, Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight) = prior;
            }
        }

        private static VaultWithdrawalRow Part(string reference) => BtcAttestStore.Withdrawal(reference)!;

        /// <summary>
        /// Y's part is paid, then X's own transaction confirms, paying X's new key. Below the height X's part was settled and
        /// its owner credited with Bitcoin that never left. From the height it would have been reopened and waited for good
        /// (no transaction to an address of its own vault is fixed, and an exit being paid never expires); instead it stays
        /// void, its lock is restored, and the exit is complete, paid in Y's part.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATwoVaultExit_WhoseOtherPartIsPaid_EndsWhenItsPartToItsOwnVaultCannotBe_FromTheHeight(bool fromTheHeight) =>
            await WithATwoVaultExitToTheNextKey(fromTheHeight, async e =>
            {
                await SignAndConfirm(e.YPin);
                Assert.Equal(VaultWithdrawalState.Settled, Part(e.YRef).State);
                Assert.False(VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!.IsComplete);

                await SignAndConfirm(e.XPin);
                var record = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                Assert.True(record.IsComplete);
                Assert.False(record.IsFailedRecord);
                Assert.Equal(200_000, BtcAttestStore.Total(e.Y).SettledExitSats);
                if (!fromTheHeight)
                {
                    Assert.Equal(VaultWithdrawalState.Settled, Part(e.XRef).State);
                    Assert.Equal(200_000, BtcAttestStore.Total(e.X).SettledExitSats);
                    return;
                }
                Assert.Equal(VaultWithdrawalState.Void, Part(e.XRef).State);
                Assert.Equal(0, BtcAttestStore.Total(e.X).SettledExitSats);
                Assert.Equal(0, VBTCBridgeLockState.GetByLockId(e.XLock)!.UnlockedAmountSats); // restored
                Assert.Equal(200_000, VBTCBridgeLockState.GetByLockId(e.YLock)!.UnlockedAmountSats); // paid out
                Assert.Equal(e.YPin.Txid, record.BtcTxHash);
            });

        /// <summary>As above, X's own transaction confirming first, while Y's part is still pinned: the exit completes when Y's is paid.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATwoVaultExit_WhosePartToItsOwnVaultConfirmsFirst_CompletesWhenTheOtherPartIsPaid_FromTheHeight(bool fromTheHeight) =>
            await WithATwoVaultExitToTheNextKey(fromTheHeight, async e =>
            {
                await SignAndConfirm(e.XPin);
                Assert.Equal(fromTheHeight ? VaultWithdrawalState.Void : VaultWithdrawalState.Settled, Part(e.XRef).State);
                Assert.Equal(VaultWithdrawalState.Pinned, Part(e.YRef).State);
                Assert.False(VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!.IsComplete);
                if (fromTheHeight) Assert.Equal(0, VBTCBridgeLockState.GetByLockId(e.XLock)!.UnlockedAmountSats);

                await SignAndConfirm(e.YPin);
                var record = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                Assert.True(record.IsComplete);
                Assert.False(record.IsFailedRecord);
                Assert.Equal(fromTheHeight ? e.YPin.Txid : string.Join(",", new[] { (e.XRef, e.XPin.Txid), (e.YRef, e.YPin.Txid) }.OrderBy(p => p.Item1, StringComparer.Ordinal).Select(p => p.Item2)),
                    record.BtcTxHash);
                Assert.Equal(fromTheHeight ? 0 : 200_000, BtcAttestStore.Total(e.X).SettledExitSats);
            });

        /// <summary>
        /// Y's part is paid, then X's coin is spent by a transaction of X's key that the chain had not fixed. Below the height
        /// X's part is reopened, is refused every coin (its destination is now X's own address) and never expires: the share
        /// and its lock are held for good. From the height it stays void, its lock is restored, and the exit is complete.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATwoVaultExit_WhosePartToItsOwnVaultIsVoidedElsewhere_DoesNotWaitForever_FromTheHeight(bool fromTheHeight) =>
            await WithATwoVaultExitToTheNextKey(fromTheHeight, async e =>
            {
                BtcAttestRules.ExitReopenBurialBlocksOverride = 0; // a reopened part is tried again at once (reset in Dispose)
                await SignAndConfirm(e.YPin);
                var coin = e.XPin.Inputs.Single();
                var elsewhere = Pay(new[] { new OutPoint(uint256.Parse(coin[..64]), uint.Parse(coin[65..])) }, (e.XNewKey, 1_000_000 - 5_000));
                await Report(_btc.Mine(elsewhere));
                if (!fromTheHeight)
                {
                    var part = Part(e.XRef);
                    Assert.Equal(VaultWithdrawalState.Waiting, part.State);
                    // Past the exit's window, tried again on every retry (no wait for the voiding spend's burial here): refused.
                    await AdvanceTo(part.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 2 * BtcAttestRules.TakeRetryBlocks);
                    Assert.Equal(VaultWithdrawalState.Waiting, Part(e.XRef).State);
                    Assert.Contains("is an address of vault", Part(e.XRef).WaitingReason);
                    Assert.False(VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!.IsComplete);
                    Assert.Equal(200_000, VBTCBridgeLockState.GetByLockId(e.XLock)!.UnlockedAmountSats); // still drawn
                    return;
                }
                Assert.Equal(VaultWithdrawalState.Void, Part(e.XRef).State);
                Assert.Equal(0, VBTCBridgeLockState.GetByLockId(e.XLock)!.UnlockedAmountSats);
                var record = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                Assert.True(record.IsComplete);
                Assert.False(record.IsFailedRecord);
                Assert.Equal(e.YPin.Txid, record.BtcTxHash);
            });

        /// <summary>
        /// From ExitPartTakeoverHeight: X's own transaction confirms (X's part is void and never payable), then Y's coin is
        /// spent by another transaction. Y's part is reopened with nothing else of its exit paying. X's finished part does not
        /// hold it: once the spend is buried Y's part is fixed again on Y's new coin and paid, or, with no coin, its exit
        /// fails past its window and only Y's lock comes back (X's came back when it was voided).
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATwoVaultExit_WhosePartToItsOwnVaultIsDone_RetriesOrFailsItsOtherPart(bool yGetsACoin)
        {
            var priorTakeover = Globals.ExitPartTakeoverHeight;
            Globals.ExitPartTakeoverHeight = 1;
            try
            {
                await WithATwoVaultExitToTheNextKey(true, async e =>
                {
                    BtcAttestRules.ExitReopenBurialBlocksOverride = 0; // a reopened part is tried again at once (reset in Dispose)
                    await SignAndConfirm(e.XPin);
                    Assert.Equal(VaultWithdrawalState.Void, Part(e.XRef).State);
                    Assert.Equal(0, VBTCBridgeLockState.GetByLockId(e.XLock)!.UnlockedAmountSats);

                    var coin = e.YPin.Inputs.Single();
                    var elsewhere = Pay(new[] { new OutPoint(uint256.Parse(coin[..64]), uint.Parse(coin[65..])) }, (new Key().PubKey.WitHash.ScriptPubKey, 1_000_000 - 5_000));
                    await Report(_btc.Mine(elsewhere));
                    Assert.Equal(VaultWithdrawalState.Waiting, Part(e.YRef).State);
                    Assert.False(VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!.IsComplete);

                    if (yGetsACoin)
                    {
                        await Deposit(e.YScript, 1_000_000);
                        var repinned = Part(e.YRef);
                        Assert.Equal(VaultWithdrawalState.Pinned, repinned.State);
                        await SignAndConfirm(repinned.Pins.Last());
                        var paid = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                        Assert.True(paid.IsComplete);
                        Assert.False(paid.IsFailedRecord);
                        Assert.Equal(repinned.Pins.Last().Txid, paid.BtcTxHash);
                        Assert.Equal(200_000, VBTCBridgeLockState.GetByLockId(e.YLock)!.UnlockedAmountSats); // paid out
                        return;
                    }
                    var part = Part(e.YRef);
                    await AdvanceTo(part.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 2 * BtcAttestRules.TakeRetryBlocks);
                    Assert.Equal(VaultWithdrawalState.Void, Part(e.YRef).State);
                    Assert.Equal(VaultWithdrawalState.Void, Part(e.XRef).State);
                    var failed = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                    Assert.True(failed.IsComplete);
                    Assert.True(failed.IsFailedRecord);
                    Assert.Equal(0, VBTCBridgeLockState.GetByLockId(e.YLock)!.UnlockedAmountSats);
                    Assert.Equal(0, VBTCBridgeLockState.GetByLockId(e.XLock)!.UnlockedAmountSats); // given back once, not twice
                });
            }
            finally
            {
                Globals.ExitPartTakeoverHeight = priorTakeover;
            }
        }

        /// <summary>
        /// A re-key among three validators made a key that all three had to sign (67% of three): with no holder to spare
        /// it was due again at its first count, and the vault was re-keyed and swept again and again. A re-key's key
        /// never needs every holder (fourth review).
        /// </summary>
        [Fact]
        public async Task AReKeyAmongThree_IsTwoOfThree_AndIsNotDueAgain()
        {
            Assert.Equal(2, FrostDkgAttestation.RekeyThreshold(3));
            Assert.Equal(3, FrostDkgAttestation.RekeyThreshold(4));
            Assert.Equal(4, FrostDkgAttestation.RekeyThreshold(5));
            Assert.Equal(7, FrostDkgAttestation.RekeyThreshold(10));
            Assert.Equal(FrostDkgAttestation.ThresholdFor(162, 67), FrostDkgAttestation.RekeyThreshold(162));
            Assert.Equal(51, FrostDkgAttestation.CeremonyThreshold(100, 51, null)); // a creation's is its percentage

            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            await Mine(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, Signers[0].Address).Proof));
            var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.Equal(2, key.MinSigners);
            BtcVaultKeys.CheckHealth(Tip + 1);
            key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.Equal(3, key.HealthyHolders);
            Assert.Equal(0, key.RekeyDueSinceVfxHeight);
        }

        /// <summary>
        /// Anyone who joins a re-key's ceremony learns the new key's UID, and could create an S3C vault under it with a
        /// few validators of its own in seconds, mined before the re-key: the re-key was then refused ("a vault's UID"),
        /// attempt after attempt, while the old key's holders kept leaving. The chain now fixes the new key's UID when
        /// the key falls due, nothing can be created under it, and a re-key under any other UID is refused (fourth
        /// review, round 3).
        /// </summary>
        [Fact]
        public async Task TheNextKeysUid_IsFixedByTheChain_AndNothingIsCreatedUnderIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var due = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.True(due.RekeyDueSinceVfxHeight > 0);

            // The fixed UID: no contract is created under it (an S3C vault, an NFT, anything).
            var fixedUid = BtcVaultKeys.NewKeyUid(due);
            Assert.StartsWith(BtcVaultKeys.NextKeyHex(due) + ":", fixedUid);
            Assert.Equal(vault.Uid, BtcVaultKeys.DueKeyClaiming(fixedUid));
            var squat = new VfxTx
            {
                TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE, FromAddress = Minter.Address, ToAddress = Minter.Address,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = fixedUid, Data = "x" } }),
            };
            Assert.Contains("fixed for vault", LedgerIntegrityRules.CreatedUidWasNeverWatched(squat, Tip + 1));
            Assert.Null(BtcVaultKeys.DueKeyClaiming(FrostDkgAttestation.NewContractUid()));

            // A re-key under any other UID is refused; under the fixed one it is the vault's new key.
            var keyUid = FrostDkgAttestation.NewContractUid();
            var groupKey = Convert.ToHexString(new Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            var canonical = FrostDkgAttestation.Canonical(stillHere.Select(p => p.Address));
            var message = FrostDkgAttestation.Message(keyUid, groupKey, address, Signers[0].Address, 2, canonical, vault.Uid);
            var elsewhere = FrostDkgAttestation.BuildProof(keyUid, groupKey, address, Signers[0].Address, 2, canonical,
                stillHere.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, p.Key, p.Pub) }));
            await Refused(RekeyTx(vault.Uid, elsewhere), "is not the one fixed for this vault's next key");
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            await Mine(RekeyTx(vault.Uid, ceremony.Proof));
            Assert.Equal(ceremony.KeyUid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.KeyUID);
            // Retries have UIDs of their own.
            Assert.NotEqual(BtcVaultKeys.NewKeyUid(due), BtcVaultKeys.NewKeyUid(due));
        }

        /// <summary>
        /// A re-key's leader relays every participant's commitments, and nobody compared what they were given: a leader
        /// could give some participants other commitments than the rest, all attested the same group key, and no group of
        /// holders could ever sign with it (fourth review, round 3). Every attestation now signs the hash of the public
        /// key package its participant finished with, and a re-key's proof must name the one hash all of them signed.
        /// </summary>
        [Fact]
        public async Task AReKey_StandsOnlyIfEveryParticipantFinishedWithTheSameKeyPackage()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            var keyUid = BtcVaultKeys.NewKeyUid(current);
            var groupKey = Convert.ToHexString(new Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            var canonical = FrostDkgAttestation.Canonical(stillHere.Select(p => p.Address));
            string Proof(Func<V, string?> hashSeenBy, string? hashNamed)
            {
                var attestations = stillHere.Select(p => new FrostDkgAttestation.Attestation
                {
                    ValidatorAddress = p.Address,
                    Signature = VerifiedXCore.Services.SignatureService.CreateSignature(
                        FrostDkgAttestation.Message(keyUid, groupKey, address, Signers[0].Address, 2, canonical, vault.Uid, hashSeenBy(p)), p.Key, p.Pub),
                });
                return FrostDkgAttestation.BuildProof(keyUid, groupKey, address, Signers[0].Address, 2, canonical, attestations, hashNamed);
            }
            var honest = FrostDkgAttestation.KeyPackageHash("the package all finished with");
            var other = FrostDkgAttestation.KeyPackageHash("the package one was misled into");

            // No package named: refused.
            await Refused(RekeyTx(vault.Uid, Proof(_ => null, null)), "does not name the public key package");
            // One participant finished with another package: whichever hash the proof names, one attestation fails.
            await Refused(RekeyTx(vault.Uid, Proof(p => p == stillHere[2] ? other : honest, honest)), "has no valid attestation");
            await Refused(RekeyTx(vault.Uid, Proof(p => p == stillHere[2] ? other : honest, other)), "has no valid attestation");
            // All the same: the vault's new key.
            await Mine(RekeyTx(vault.Uid, Proof(_ => honest, honest)));
            Assert.Equal(keyUid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.KeyUID);
        }

        /// <summary>
        /// Anyone could send a vault coins worth less than the fee their inputs add, and every sweep spent more on them
        /// than they held. A sweep leaves such a coin where it is (fourth review, round 3).
        /// </summary>
        [Fact]
        public async Task ASweep_LeavesBehindCoinsWorthLessThanTheirFee()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var big = await Deposit(vault.Script, 100_000);
            var dust = await Deposit(vault.Script, 500);   // its input costs 575 sats at 10 sat/vB
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            await Mine(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, Signers[0].Address).Proof));
            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            Assert.Equal(new[] { BtcAttestStore.OutpointKey(big.GetHash().ToString(), 0) }, sweep.Pins[0].Inputs);
            Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(BtcAttestStore.OutpointKey(dust.GetHash().ToString(), 0))!.Status);
        }

        /// <summary>
        /// A vault's ledger is one list in one database document, two rows a transfer, never pruned, and a write LiteDB
        /// refused (above its document limit) was dropped silently: transfers and requests then wrote nothing while their
        /// withdrawals were still pinned and paid (fourth review, round 5). Rows become one row an address once that saves
        /// enough, with every balance as it was; a vault holds a bounded number of holders with a balance.
        /// </summary>
        [Fact]
        public void AVaultsLedger_IsCompactedToOneRowAnAddress_WithEveryBalanceAsItWas()
        {
            string A(int i) => "xHolder" + i.ToString("D5");
            var rows = new List<SmartContractStateTreiTokenizationTX>();
            for (var i = 0; i < 3_000; i++)
            {
                rows.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = A(i % 7), Amount = 0.00001M * (i + 1) });
                rows.Add(new SmartContractStateTreiTokenizationTX { FromAddress = A((i + 3) % 7), ToAddress = "-", Amount = -0.00001M * (i + 1) });
            }
            rows.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xOwner", Amount = 0.5M });
            var contract = new SmartContractStateTrei { SmartContractUID = "v", SCStateTreiTokenizationTXes = rows.ToList() };
            decimal Balance(SmartContractStateTrei c, string a) => c.SCStateTreiTokenizationTXes!.Where(x => x.FromAddress == a || x.ToAddress == a).Sum(x => x.Amount);
            var before = Enumerable.Range(0, 7).Select(A).Append("xOwner").ToDictionary(a => a, a => Balance(contract, a));
            var total = rows.Sum(x => x.Amount);

            var tail = rows.Skip(rows.Count - BtcVaultLedger.RawTailRows).ToList();
            Assert.True(BtcVaultLedger.Compact(contract));
            Assert.True(contract.SCStateTreiTokenizationTXes!.Count <= 8 + BtcVaultLedger.RawTailRows);
            Assert.Equal(tail, contract.SCStateTreiTokenizationTXes.Skip(contract.SCStateTreiTokenizationTXes.Count - BtcVaultLedger.RawTailRows)); // the newest rows as they were
            foreach (var (a, b) in before) Assert.Equal(b, Balance(contract, a));
            Assert.Equal(total, contract.SCStateTreiTokenizationTXes.Sum(x => x.Amount));
            Assert.Equal(before.Count, BtcVaultLedger.LedgerAddresses(contract));
            Assert.False(BtcVaultLedger.Compact(contract)); // nothing more to save

            // An address whose rows sum to zero is dropped, unless it may yet be refunded: then it keeps a row of zero.
            var zero = new List<SmartContractStateTreiTokenizationTX>();
            for (var i = 0; i < 3_000; i++)
            {
                zero.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xGone" + (i % 2), Amount = 0.00001M });
                zero.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "xGone" + (i % 2), ToAddress = "-", Amount = -0.00001M });
            }
            zero.AddRange(rows.Skip(rows.Count - BtcVaultLedger.RawTailRows)); // the newest rows name others
            var kept = new SmartContractStateTrei { SmartContractUID = "z", SCStateTreiTokenizationTXes = zero.ToList() };
            Assert.True(BtcVaultLedger.Compact(kept, keepAtZero: () => new HashSet<string> { "xGone1" }));
            Assert.DoesNotContain(kept.SCStateTreiTokenizationTXes!, x => x.FromAddress == "xGone0" || x.ToAddress == "xGone0");
            var marker = Assert.Single(kept.SCStateTreiTokenizationTXes!, x => x.FromAddress == "xGone1" || x.ToAddress == "xGone1");
            Assert.Equal(0M, marker.Amount);
            Assert.Equal("-", marker.ToAddress);

            // A row naming two addresses (or none) is not a shape compaction knows: left as it is.
            var odd = new SmartContractStateTrei { SmartContractUID = "w", SCStateTreiTokenizationTXes = rows.Append(new SmartContractStateTreiTokenizationTX { FromAddress = "xA", ToAddress = "xB", Amount = 1M }).ToList() };
            Assert.False(BtcVaultLedger.Compact(odd));
        }

        /// <summary>
        /// The sum of the holders' negative positions was read by summing the whole ledger once a holder: holders times
        /// rows, on every owner action on every node. One pass gives the same figure (fourth review, round 6).
        /// </summary>
        [Fact]
        public void TheHoldersNegativePositions_AreReadInOnePass_WithTheSameFigure()
        {
            var random = new Random(6);
            for (var round = 0; round < 50; round++)
            {
                var rows = new List<SmartContractStateTreiTokenizationTX>();
                var names = Enumerable.Range(0, 1 + random.Next(30)).Select(i => "xH" + i).Append("xOwner").ToList();
                for (var i = random.Next(200); i > 0; i--)
                {
                    var who = names[random.Next(names.Count)];
                    var amount = random.Next(1, 1000) / 100_000M;
                    rows.Add(random.Next(2) == 0
                        ? new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = who, Amount = amount }
                        : new SmartContractStateTreiTokenizationTX { FromAddress = who, ToAddress = "-", Amount = -amount });
                }
                var state = new SmartContractStateTrei { SmartContractUID = "v", OwnerAddress = "xOwner", SCStateTreiTokenizationTXes = rows };
                var expected = names.Where(n => n != "xOwner")
                    .Select(n => rows.Where(r => r.FromAddress == n || r.ToAddress == n).Sum(r => r.Amount)).Where(p => p < 0M).Sum();
                Assert.Equal(expected, VBTCService.NegativeNonOwnerPositions(state, "xOwner"));
            }
        }

        [Fact]
        public async Task AWatchedVaultsLedger_StaysBounded_AndHoldsAtMostItsHolders()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 500_000);
            var holder = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
            await Mine(SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = 0.001M }));

            // A long history of transfers back and forth (written as the ledger holds them).
            var state = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
            for (var i = 0; i < 2_500; i++)
            {
                state.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = holder.Address, Amount = 0.00000001M });
                state.SCStateTreiTokenizationTXes.Add(new SmartContractStateTreiTokenizationTX { FromAddress = holder.Address, ToAddress = "-", Amount = -0.00000001M });
            }
            SmartContractStateTrei.GetSCST().Update(state);
            var spendableBefore = await Spendable(vault.Uid, Minter);

            // The next write on the vault compacts it; every balance is as it was, and the transfer is applied.
            await Mine(SignedBy(holder, Minter.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = holder.Address, ToAddress = Minter.Address, Amount = 0.0004M }));
            state = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
            Assert.True(state.SCStateTreiTokenizationTXes!.Count < 10 + BtcVaultLedger.RawTailRows);
            Assert.Equal(0.0006M, state.SCStateTreiTokenizationTXes.Where(x => x.FromAddress == holder.Address || x.ToAddress == holder.Address).Sum(x => x.Amount));
            Assert.Equal(spendableBefore + 0.0004M, await Spendable(vault.Uid, Minter));

            // At the holder limit, a new holder is refused; an existing one is not.
            BtcVaultLedger.MaxHoldersOverride = BtcVaultLedger.LedgerAddresses(state);
            try
            {
                var newcomer = NewKey();
                var fresh = SignedBy(holder, newcomer.Address, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = holder.Address, ToAddress = newcomer.Address, Amount = 0.0001M });
                await Refused(fresh, "the most a vault holds");
                var returning = SignedBy(holder, Minter.Address, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = holder.Address, ToAddress = Minter.Address, Amount = 0.0001M });
                var (ok, why) = await Verify(returning, Tip + 1);
                Assert.True(ok, why);
                var quick = new ProposalPrecheck(Tip + 1, new[] { fresh, returning });
                Assert.Equal("the vault has no room for another holder", quick.DeadReason(fresh));
                Assert.Null(quick.DeadReason(returning));
            }
            finally { BtcVaultLedger.MaxHoldersOverride = null; }
        }

        /// <summary>
        /// Contract state is looked up through an index on its UID. Should a UID ever be stored twice, the lookup takes the
        /// oldest document, as the scan before the index did; through a non-unique index the first match depends on the
        /// index's random levels, which differ between nodes (fourth review, round 8).
        /// </summary>
        [Fact]
        public async Task AUidStoredTwice_ReadsAsItsOldestDocument_OnEveryNode()
        {
            await Start();
            var uid = FrostDkgAttestation.NewContractUid();
            var scs = SmartContractStateTrei.GetSCST();
            scs.Insert(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "xFirst" });
            for (var i = 0; i < 40; i++) scs.Insert(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "xLater" + i });
            Assert.Equal("xFirst", SmartContractStateTrei.GetSmartContractState(uid)!.OwnerAddress);
            Assert.Equal("xFirst", StateData.GetSpecificSmartContractStateTrei(uid).OwnerAddress);
        }

        /// <summary>
        /// Refunds are credits nobody can refuse, and the count was of balances: a requester who escrowed everything left
        /// it, a new holder took the place, and the refund put the requester back above the limit; enough at once took the
        /// vault's document past LiteDB's limit and froze it (fourth review, round 6). An address stays on the ledger, at
        /// zero, while its withdrawal is open: compaction keeps it, the count includes it, and its refund needs no place.
        /// </summary>
        [Fact]
        public async Task ARequesterWhoEscrowedEverything_KeepsItsPlace_UntilItsWithdrawalCloses()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 500_000);
            var holder = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
            await Mine(SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = 0.001M }));
            var helper = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = helper.Address, Balance = 1M, Nonce = 0 }); // a sender with an account
            await Mine(SignedBy(Minter, helper.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = helper.Address, Amount = 0.0001M }));

            // The vault's one coin is held by the owner's withdrawal; the holder's, for all it has, waits.
            await Mine(Request(vault.Uid, 0.002M));
            var waiting = await Mine(SignedBy(holder, holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.001M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));
            Assert.Equal(VaultWithdrawalState.Waiting, Row(waiting, vault.Uid).State);

            // A long history, then a write: the ledger is compacted, and the holder (at zero) is kept.
            var state = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
            for (var i = 0; i < 2_500; i++)
            {
                state.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = helper.Address, Amount = 0.00000001M });
                state.SCStateTreiTokenizationTXes.Add(new SmartContractStateTreiTokenizationTX { FromAddress = helper.Address, ToAddress = "-", Amount = -0.00000001M });
            }
            SmartContractStateTrei.GetSCST().Update(state);
            await Mine(SignedBy(Minter, helper.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = helper.Address, Amount = 0.0001M }));
            state = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
            Assert.True(state.SCStateTreiTokenizationTXes!.Count < 10 + BtcVaultLedger.RawTailRows);
            var place = Assert.Single(state.SCStateTreiTokenizationTXes, x => x.FromAddress == holder.Address || x.ToAddress == holder.Address);
            Assert.Equal(0M, place.Amount);

            // The vault is full with it counted: a new address is refused, and the refund still lands.
            BtcVaultLedger.MaxHoldersOverride = BtcVaultLedger.LedgerAddresses(state);
            try
            {
                await Refused(SignedBy(helper, NewKey().Address, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = helper.Address, ToAddress = "xNobodyYet", Amount = 0.00001M }), "the most a vault holds");
                await Mine(SignedBy(holder, holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                    new { Function = "VBTCWithdrawalCancel()", ContractUID = vault.Uid, WithdrawalRequestHash = waiting.Hash, FailureProof = "" }));
                state = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                Assert.Equal(0.001M, state.SCStateTreiTokenizationTXes!.Where(x => x.FromAddress == holder.Address || x.ToAddress == holder.Address).Sum(x => x.Amount));
                Assert.True(BtcVaultLedger.LedgerAddresses(state) <= BtcVaultLedger.MaxHoldersOverride);
            }
            finally { BtcVaultLedger.MaxHoldersOverride = null; }
        }

        /// <summary>
        /// Unlocks from the bridge credit an address too, a pool unlock any address its Base burn names: on a full vault
        /// one that is not named yet is refused, and the casters' plan leaves such a vault out (fourth review, round 6).
        /// The vault's owner, and an address already named, are never refused.
        /// </summary>
        [Fact]
        public async Task AFullVault_RefusesACreditToANewAddressFromAnyPath_ButNeverItsOwnerOrAHolder()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 500_000);
            var holder = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 1M, Nonce = 0 }); // a sender with an account
            await Mine(SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = 0.001M }));
            var state = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
            var lockId = "lock-" + Guid.NewGuid().ToString("N");
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState
            {
                LockId = lockId, SmartContractUID = vault.Uid, OwnerAddress = holder.Address, Amount = 0.0005M, AmountSats = 50_000,
                LockTxHash = "h", LockTimestamp = 1, EvmDestination = "0x0",
            });
            VfxTx PoolUnlock(string destination) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
            {
                Function = "VBTCBridgePoolUnlock()", TotalAmount = 0.0001M, TotalAmountSats = 10_000, VfxDestinationAddress = destination,
                ExitBurnTxHash = new string('a', 64), Allocations = new[] { new { LockId = lockId, UnlockAmount = 0.0001M, SmartContractUID = vault.Uid } },
            });
            BtcVaultLedger.MaxHoldersOverride = BtcVaultLedger.LedgerAddresses(state);
            try
            {
                Assert.Null(BtcVaultLedger.CreditRefusal(state, Minter.Address));       // the owner
                Assert.Null(BtcVaultLedger.CreditRefusal(state, holder.Address));       // named already
                Assert.Contains("the most a vault holds", BtcVaultLedger.CreditRefusal(state, "xNew"));
                await Refused(PoolUnlock("xNew"), "the most a vault holds");
                // A field apply ignores does not hide the vault a transfer credits (an empty "Inputs" did; round 7).
                var stranger = NewKey().Address;
                await Refused(SignedBy(holder, stranger, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = holder.Address, ToAddress = stranger, Amount = 0.00001M, Inputs = new object[0] }), "the most a vault holds");
                // A single transfer carrying "Inputs" the typed reader cannot read: the vault it names is still checked (round 17).
                foreach (var junk in new[] { "[{\"Amount\":\"x\"}]", "[1]", "[{\"Amount\":null}]" })
                {
                    var single = new JObject { ["Function"] = "TransferVBTCV2()", ["ContractUID"] = vault.Uid, ["FromAddress"] = holder.Address, ["ToAddress"] = stranger, ["Amount"] = 0.00000001M, ["Inputs"] = JArray.Parse(junk) };
                    Assert.Contains("the most a vault holds", BtcVaultLedger.HolderLimitRefusal(SignedBy(holder, stranger, TransactionType.VBTC_V2_TRANSFER, single)));
                }
                // A multi-transfer naming the vault under another spelling of the input key: apply reads it (round 16).
                foreach (var key in new[] { "SCUID", "scuid", "Scuid" })
                {
                    var input = new JObject { [key] = vault.Uid, ["Amount"] = 0.00001M };
                    var multi = new JObject { ["Function"] = "TransferVBTCMultiV2()", ["FromAddress"] = holder.Address, ["ToAddress"] = stranger, ["Inputs"] = new JArray(input) };
                    Assert.Contains("the most a vault holds", BtcVaultLedger.HolderLimitRefusal(SignedBy(holder, stranger, TransactionType.VBTC_V2_TRANSFER, multi)));
                }
                // A full vault changes hands only to an address its ledger names: each owner a chain of owners left behind
                // was one holder more (round 7).
                VfxTx HandOver(string to) => SignedBy(Minter, to, TransactionType.TKNZ_TX, new[] { new { Function = "Transfer()", ContractUID = vault.Uid, ToAddress = to, Data = "x", MD5List = "NA" } });
                Assert.Contains("the most a vault holds", BtcVaultLedger.HolderLimitRefusal(HandOver("xNew")));
                Assert.Null(BtcVaultLedger.HolderLimitRefusal(HandOver(holder.Address)));
                // A sale's completion hands the vault to its sender, the buyer: held to the same rule (round 8).
                var buyer = NewKey();
                VfxTx Buy(V who) => SignedBy(who, Minter.Address, TransactionType.NFT_SALE, new { Function = "M_Sale_Complete()", ContractUID = vault.Uid, KeySign = "k" });
                Assert.Contains("the most a vault holds", BtcVaultLedger.HolderLimitRefusal(Buy(buyer)));
                Assert.Null(BtcVaultLedger.HolderLimitRefusal(Buy(holder)));
                // A sale adds its key to the vault's document for good: a short key, and a bounded number of sales (round 9).
                VfxTx Sell(string key) => SignedBy(Minter, Minter.Address, TransactionType.NFT_SALE, new { Function = "M_Sale_Start()", ContractUID = vault.Uid, NextOwner = holder.Address, SoldFor = 1M, KeySign = key });
                Assert.Null(BtcVaultLedger.SaleRefusal(Sell("abcdefghij")));
                Assert.Contains("a key of at most", BtcVaultLedger.SaleRefusal(Sell(new string('k', BtcVaultLedger.MaxSaleKeyLength + 1))));
                // A key given as a number is read as its digits by apply: refused, so the bound is exact (round 10).
                Assert.Contains("its key as text", BtcVaultLedger.SaleRefusal(SignedBy(Minter, Minter.Address, TransactionType.NFT_SALE,
                    new { Function = "M_Sale_Complete()", ContractUID = vault.Uid, KeySign = 123456789 })));
                var sold = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                sold.PurchaseKeys = Enumerable.Range(0, BtcVaultLedger.MaxPurchaseKeys).Select(i => "k" + i).ToList();
                SmartContractStateTrei.GetSCST().Update(sold);
                Assert.Contains("can change hands by Transfer()", BtcVaultLedger.SaleRefusal(Sell("abcdefghij")));
                // Nor without bound by the buyers of cancelled keyless sales: from the height a vault keeping the most of them
                // takes no new sale start (each cancel recorded its buyer for good, with no other bound).
                sold.PurchaseKeys = null;
                sold.CancelledSaleBuyers = Enumerable.Range(0, BtcVaultLedger.MaxCancelledSaleBuyers).Select(i => $"xBuyer{i:D29}").ToList();
                SmartContractStateTrei.GetSCST().Update(sold);
                var priorCap = Globals.SaleBuyerCapHeight;
                try
                {
                    Globals.SaleBuyerCapHeight = Tip + 1;
                    Assert.Null(BtcVaultLedger.SaleRefusal(Sell("abcdefghij"), Tip));                                     // below the height
                    Assert.Contains("sales cancelled, the most it keeps", BtcVaultLedger.SaleRefusal(Sell("abcdefghij"), Tip + 1));
                    var (admitted, why) = await Verify(Sell("abcdefghij"), Tip + 1);                                        // as validation judges it
                    Assert.False(admitted);
                    Assert.Contains("sales cancelled, the most it keeps", why);
                    sold.CancelledSaleBuyers!.RemoveAt(0);
                    SmartContractStateTrei.GetSCST().Update(sold);
                    Assert.Null(BtcVaultLedger.SaleRefusal(Sell("abcdefghij"), Tip + 1));                                // one place left
                }
                finally { Globals.SaleBuyerCapHeight = priorCap; }
                Assert.Null(BtcVaultLedger.HolderLimitRefusal(PoolUnlock(holder.Address)));
                // A pool unlock naming a numerically named lock as a JSON number: read as apply reads it (round 13).
                var numberedLock = "9" + Random.Shared.Next(100_000, 999_999);
                VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState
                {
                    LockId = numberedLock, SmartContractUID = vault.Uid, OwnerAddress = holder.Address, Amount = 0.0005M, AmountSats = 50_000,
                    LockTxHash = "h2", LockTimestamp = 2, EvmDestination = "0x0",
                });
                var numericUnlock = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", TotalAmount = 0.0001M, TotalAmountSats = 10_000, VfxDestinationAddress = "xNew",
                    ExitBurnTxHash = new string('c', 64), Allocations = new[] { new { LockId = long.Parse(numberedLock), UnlockAmount = 0.0001M, SmartContractUID = vault.Uid } },
                });
                Assert.Contains("the most a vault holds", BtcVaultLedger.HolderLimitRefusal(numericUnlock));
                VBTCBridgeLockState.GetCollection().Delete(numberedLock);
                Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.0001M, Tip + 1, "xNew"));   // its one lock is on the full vault
                Assert.Equal(lockId, Assert.Single(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.0001M, Tip + 1, holder.Address)!).LockId);
            }
            finally
            {
                BtcVaultLedger.MaxHoldersOverride = null;
                VBTCBridgeLockState.GetCollection().Delete(lockId);
            }
        }

        /// <summary>
        /// A UID the chain fixed for a due key's successor is that vault's re-key's only: an unsigned creation copied
        /// under the leader's session id and UID was opened first, and the leader's own start was then refused (fourth
        /// review, round 6).
        /// </summary>
        [Fact]
        public async Task ACeremonyUnderTheUidFixedForADueKey_IsOnlyThatVaultsSignedReKey()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var fixedUid = BtcVaultKeys.NewKeyUid(BtcAttestStore.ScriptRowForVault(vault.Uid)!);
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new Microsoft.AspNetCore.Hosting.WebHostBuilder().UseStartup<FrostStartup>());
            var body = JsonConvert.SerializeObject(new FrostDKGStartRequest
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = fixedUid, LeaderAddress = Signers[0].Address, LeaderSignature = "sig", Timestamp = TimeUtil.GetTime(),
                ParticipantAddresses = stillHere.Select(s => s.Address).ToList(), RequiredThreshold = 67,
            });
            var priorSynced = Globals.IsChainSynced;
            Globals.IsChainSynced = true; // the route reads the active validators of a node at the tip
            try
            {
                var response = await server.CreateClient().PostAsync("/frost/dkg/start", new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json"));
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Contains("fixed for vault", await response.Content.ReadAsStringAsync());
            }
            finally { Globals.IsChainSynced = priorSynced; }
        }

        /// <summary>
        /// The fee raise is new with the attestation. Its own refusal runs from the recording height, and before it a 9.x
        /// node took a type 44 that 8.x nodes (peers until then) refuse: one fee to split them (fourth review, round 5).
        /// </summary>
        [Fact]
        public async Task AFeeRaise_IsNotTakenBeforeTheRecordingHeight()
        {
            await Start();
            var raise = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_COIN_PIN, new { Function = "VBTCWithdrawalFeeBump()" });
            var (ok, why) = await Verify(raise, H1 - 1);
            Assert.False(ok);
            Assert.Contains("only from the Bitcoin attestation's recording height", why);
        }

        /// <summary>A re-key's UID ends in random digits after its time, so nobody opens sessions under it ahead of its leader.</summary>
        [Fact]
        public void AReKeysUid_EndsInDigitsNobodyCanGuess()
        {
            var key = new VaultDepositScriptRow { SmartContractUID = "v", Generation = 0, RekeyDueSinceVfxHeight = 5 };
            var uids = Enumerable.Range(0, 20).Select(_ => BtcVaultKeys.NewKeyUid(key)).ToList();
            Assert.Equal(20, uids.Distinct().Count());
            Assert.All(uids, u => Assert.Matches("^[0-9a-f]{32}:[0-9]+$", u));
            Assert.All(uids, u => Assert.StartsWith(BtcVaultKeys.NextKeyHex(key) + ":", u));
            Assert.True(uids.Select(u => u[^6..]).Distinct().Count() > 1); // the random tail
            // The time is read without the random digits (read whole, the check that the ceremony ran after the key fell
            // due never refused anything; fourth review, round 6).
            Assert.All(uids, u => Assert.InRange(long.Parse(BtcVaultKeys.KeyUidTime(u)), TimeUtil.GetTime() - 5, TimeUtil.GetTime() + 3_600)); // one process clock, a second a UID
            Assert.Equal("1700000000", BtcVaultKeys.KeyUidTime(new string('a', 32) + ":1700000000"));
        }

        /// <summary>
        /// A withdrawal request mined a second time (by a producer, once the recent-blocks check has forgotten its hash)
        /// debited its requester again with no row to pay, expire or cancel. A watched vault's request is mined once
        /// (fourth review, round 2).
        /// </summary>
        [Fact]
        public async Task AWithdrawalRequest_IsMinedOnce()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var request = await Mine(Request(vault.Uid, 0.0005M));
            Assert.NotNull(Row(request, vault.Uid));
            await Refused(request, "was mined before");
        }

        /// <summary>
        /// An exception the transaction's own data causes is thrown on every node alike: the step is a no-op everywhere,
        /// and flagging it let anyone leave every node's state marked failed with one cheap request (an unreadable
        /// OriginalRequestTime, a field validation never reads), stopping snapshots and failing every later rebuild
        /// (fourth review, round 4). Only a fault of the node's own storage flags the block.
        /// </summary>
        [Fact]
        public async Task ARequestWithAnUnreadableField_DoesNotFlagAnyBlock()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var prior = StateData.BlockStartFailedAtHeight;
            try
            {
                StateData.BlockStartFailedAtHeight = -1;
                await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.0005M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N"), OriginalRequestTime = "not a number" }));
                Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
                Assert.False(StateData.IsNodeLocalFault(new FormatException()));
                Assert.False(StateData.IsNodeLocalFault(new Newtonsoft.Json.JsonReaderException()));
                Assert.True(StateData.IsNodeLocalFault(new System.IO.IOException()));
                Assert.True(StateData.IsNodeLocalFault(new InvalidOperationException("wrapped", new ObjectDisposedException("db"))));
            }
            finally { StateData.BlockStartFailedAtHeight = prior; }
        }

        /// <summary>
        /// A step inside a transaction's apply (recording a withdrawal, settling after a report, a cancel, a fee raise, a
        /// bridge exit) caught its own error and only logged it: a store fault on one node left it debited with no
        /// withdrawal row, unlike its peers, and nothing flagged it. It now marks the block (fourth review).
        /// </summary>
        [Fact]
        public async Task AnApplyStepThatFails_MarksItsBlock()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var broken = new LiteDB.LiteDatabase(new System.IO.MemoryStream());
            broken.Dispose();
            var prior = StateData.BlockStartFailedAtHeight;
            try
            {
                StateData.BlockStartFailedAtHeight = -1;
                BtcWithdrawals.OnRequestApplied(vault.Uid, "a-request", Tip + 1, broken);
                Assert.Equal(Tip + 1, StateData.BlockStartFailedAtHeight);
                // A block applied after it starts clean.
                var request = await Mine(Request(vault.Uid, 0.0001M));
                Assert.NotNull(request);
            }
            finally { StateData.BlockStartFailedAtHeight = prior; }
        }

        // ── What the review of the re-key found (third pass, 14 October 2026) ──────────────────────

        /// <summary>
        /// The new key's threshold was the leader's choice (up to every holder signing together, which any one holder
        /// could then withhold, and which fell due again at once), and the proof named no vault: a creation's proof, or
        /// one made for another vault, served as any due vault's re-key. A re-key's ceremony now signs the vault's UID
        /// into every attestation and uses 67% of its holders, and validators join it only for a vault that is due.
        /// </summary>
        [Fact]
        public async Task AReKeysVaultAndThreshold_AreFixed_NotTheLeaders()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var other = await CreateVault(H1 + 2, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var stillHere = Signers.Take(3).ToList();
            Assert.Contains("is not due", BtcVaultKeys.RekeyCeremonyRefusal(vault.Uid, 67));
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));

            // Validators join only a due vault's ceremony, and only at 67%.
            Assert.Null(BtcVaultKeys.RekeyCeremonyRefusal(vault.Uid, 67));
            Assert.Contains("threshold of 67%", BtcVaultKeys.RekeyCeremonyRefusal(vault.Uid, 100));
            Assert.Contains("no vault", BtcVaultKeys.RekeyCeremonyRefusal(new string('a', 32) + ":1", 67));

            // Every holder signing together: refused.
            var allOfThem = Ceremony(vault.Uid, Signers.Take(3), 3, Signers[0].Address);
            await Refused(RekeyTx(vault.Uid, allOfThem.Proof), "signs with 2 of its 3 holders");
            // A proof made for another vault, or for a creation (no vault named): no valid attestation for this re-key.
            await Refused(RekeyTx(vault.Uid, Ceremony(other.Uid, stillHere, 2, Signers[0].Address, uidOfVault: vault.Uid).Proof), "has no valid attestation");
            var keyUid = BtcVaultKeys.NewKeyUid(BtcAttestStore.ScriptRowForVault(vault.Uid)!); // the right UID: only the binding is wrong
            var groupKey = Convert.ToHexString(new Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            var canonical = FrostDkgAttestation.Canonical(stillHere.Select(p => p.Address));
            var creationHash = FrostDkgAttestation.KeyPackageHash("pkp|" + keyUid);
            var creationMessage = FrostDkgAttestation.Message(keyUid, groupKey, address, Signers[0].Address, 2, canonical, keyPackageHash: creationHash);
            var creationProof = FrostDkgAttestation.BuildProof(keyUid, groupKey, address, Signers[0].Address, 2, canonical,
                stillHere.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(creationMessage, p.Key, p.Pub) }), creationHash);
            await Refused(RekeyTx(vault.Uid, creationProof), "has no valid attestation");
        }

        /// <summary>
        /// Anybody who saw a re-key's ceremony start (every participant) could mint an NFT under the new key's UID before
        /// the re-key was mined, and the re-key was refused for good. Only a vault's or a key's UID blocks it now, and no
        /// contract can be created under a key's UID.
        /// </summary>
        [Fact]
        public async Task AContractMintedUnderTheNewKeysUid_DoesNotBlockTheReKey()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = ceremony.KeyUid, ContractData = VbtcTestContracts.BuildContractData(ceremony.KeyUid, Minter.Address, null, name: "Squatter"),
                MinterAddress = Minter.Address, OwnerAddress = Minter.Address,
            });
            await Mine(RekeyTx(vault.Uid, ceremony.Proof));
            Assert.Equal(ceremony.KeyUid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.KeyUID);
            // And from now on nothing is created under that UID.
            var create = new VfxTx
            {
                TransactionType = TransactionType.NFT_MINT, FromAddress = Minter.Address, ToAddress = Minter.Address,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = ceremony.KeyUid, Data = "x" } }),
            };
            Assert.Contains("is a vault key's", LedgerIntegrityRules.CreatedUidWasNeverWatched(create, Tip + 1));
        }

        /// <summary>
        /// A sweep's Bitcoin fee falls on the owner's figure (what is left of the vault's Bitcoin after every other
        /// claim). An owner who had given away all its vBTC had nothing to carry it with, and the vault then held less
        /// than its holders' claims: the last of them could never be paid in full. Each payment from such a vault now
        /// leaves its share of the shortfall in the vault, so the claims and the Bitcoin come out even.
        /// </summary>
        [Fact]
        public async Task SweepFeesTheOwnerCannotCarry_AreSharedByThePaymentsThatFollow_AndEveryoneIsPaid()
        {
            await Start();
            var holder = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            await Mine(SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = 0.002M }));
            Assert.Equal(0M, await Spendable(vault.Uid, Minter));

            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            await Mine(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, Signers[0].Address).Proof));
            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            var fee = sweep.Pins[0].FeeSats;
            await SignAndConfirm(sweep.Pins[0]);
            Assert.Equal(200_000 - fee, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.True(await Spendable(vault.Uid, Minter) < 0M); // the owner's figure carries the fee it cannot pay

            // The holder withdraws everything it holds: the payment leaves the shortfall in the vault, and is fixed.
            var request = await Mine(SignedBy(holder, holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.002M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));
            var row = Row(request, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, row.State);
            Assert.Equal(fee, row.ShortfallShareSats);
            Assert.Equal(200_000 - fee - row.Pins[0].FeeSats, row.Pins[0].DestinationSats);
            await SignAndConfirm(row.Pins[0]);
            Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Equal(0M, await Spendable(vault.Uid, Minter)); // even again
        }

        /// <summary>A sweep is fixed at what withdrawals of the last thousand blocks paid, not at a rate Bitcoin may ignore.</summary>
        [Fact]
        public async Task ASweepIsFixedAtTheRateWithdrawalsPay()
        {
            await Start();
            Assert.Equal(BtcWithdrawals.SweepFeeRate, BtcWithdrawals.SweepRateAt(Tip + 1));
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 2_000_000);

            // One requester, however many paid withdrawals at a high rate: one sample (fourth review, round 4).
            foreach (var rate in new[] { 900, 950, 1000 })
            {
                var request = await Mine(Request(vault.Uid, 0.002M, rate));
                // Requested and pinned, not paid: it says nothing of what Bitcoin accepts (and could be given up).
                Assert.Equal(BtcWithdrawals.SweepFeeRate, BtcWithdrawals.SweepRateAt(Tip + 1));
                await SignAndConfirm(Row(request, vault.Uid).Pins.Last(p => !p.Dead));
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
            }
            Assert.Equal(BtcWithdrawals.SweepFeeRate, BtcWithdrawals.SweepRateAt(Tip + 1));

            // Five requesters' paid withdrawals: the lower quartile of their rates (the owner's latest is 1000).
            var rates = new[] { 30, 60, 90, 120 };
            foreach (var rate in rates)
            {
                var holder = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
                await Mine(SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = 0.002M }));
                var request = await Mine(SignedBy(holder, holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.002M, FeeRate = rate, UniqueId = Guid.NewGuid().ToString("N") }));
                await SignAndConfirm(Row(request, vault.Uid).Pins.Last(p => !p.Dead));
            }
            Assert.Equal(60, BtcWithdrawals.SweepRateAt(Tip + 1)); // 30, 60, 90, 120, 1000: the second of five
            Assert.Equal(BtcWithdrawals.SweepFeeRate, BtcWithdrawals.SweepRateAt(Tip + 2_000));
        }

        // ── Who leads ────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ValidatorsLeadTheCeremonyInTurns_NoneAppointed_AndNotWhileOneIsUnderWay()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            var eligible = stillHere.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();

            var led = new List<(string Vault, string Leader)>();
            var priorLead = BtcVaultKeyService.LeadRekey;
            var priorEligible = BtcVaultKeyService.Eligible;
            BtcVaultKeyService.LeadRekey = (v, k, me) => { led.Add((v, me)); return Task.FromResult((true, "stub")); };
            BtcVaultKeyService.Eligible = _ => eligible;
            try
            {
                var order = eligible.OrderBy(a => BtcVaultKeyService.Turn(key, a, eligible)).ToList();
                Assert.Equal(eligible.Count, order.Select(a => BtcVaultKeyService.Turn(key, a, eligible)).Distinct().Count());
                var second = order[1];
                // The second in line waits its turn.
                Assert.Empty(await BtcVaultKeyService.TickAsync(second, Tip));
                Assert.Empty(await BtcVaultKeyService.TickAsync(second, key.RekeyDueSinceVfxHeight + BtcVaultKeyService.TurnBlocks - 1));
                Assert.Equal(new[] { vault.Uid }, await BtcVaultKeyService.TickAsync(second, key.RekeyDueSinceVfxHeight + BtcVaultKeyService.TurnBlocks));
                // The first leads at once (another node: its own memory of attempts); a validator that is not eligible never does.
                BtcVaultKeyService.ForgetAttempts();
                Assert.Equal(new[] { vault.Uid }, await BtcVaultKeyService.TickAsync(order[0], Tip));
                Assert.Empty(await BtcVaultKeyService.TickAsync(Signers[3].Address, Tip + 10_000));
                // Not again at once after its own attempt.
                Assert.Empty(await BtcVaultKeyService.TickAsync(order[0], Tip));
                Assert.Equal(2, led.Count);
            }
            finally
            {
                BtcVaultKeyService.LeadRekey = priorLead;
                BtcVaultKeyService.Eligible = priorEligible;
            }
        }
    }
}
