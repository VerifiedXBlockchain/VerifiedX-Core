using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a vault's waiting withdrawals, its kept payments and its sweep plans read, counted in rows read from the store,
    /// through the node's own block apply: each is read once for the pass, the block start, the report or the plan, not once per
    /// waiting request, per output of a kept payment, per unfixed spend or per replaced key. The same requests wait, the same
    /// payments stay kept, and no sweep is fixed that was not.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class VaultReadsOncePerPassTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly Network? _priorNetwork = Globals.BTCNetwork;
        private readonly (long Minimum, long Move, long Recheck, long OwnScript, long Vree, long ReplacedKey) _priorHeights =
            (Globals.WithdrawalMinimumHeight, Globals.S3CVaultMoveHeight, Globals.WithdrawalDestinationRecheckHeight,
             Globals.WithdrawalOwnScriptAttributionHeight, Globals.VreeActivationHeight, Globals.ReplacedKeyCoinsHeight);
        private readonly List<V> _pool = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();
        private readonly int? _priorStuckPinBlocks = BtcAttestRules.StuckPinBlocksOverride;
        private readonly long _priorValueOrder = Globals.CoinsInValueOrderHeight;

        public VaultReadsOncePerPassTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BTCNetwork = Network.Main;
            Globals.WithdrawalMinimumHeight = 1;
            Globals.S3CVaultMoveHeight = 1;
            Globals.WithdrawalDestinationRecheckHeight = 1;
            Globals.WithdrawalOwnScriptAttributionHeight = 1;
            Globals.VreeActivationHeight = 1;
            Globals.ReplacedKeyCoinsHeight = 1;
            BtcWithdrawalSigner.ForgetAttempts();
        }

        public override void Dispose()
        {
            BtcWithdrawalSigner.ForgetAttempts();
            BtcAttestRules.StuckPinBlocksOverride = _priorStuckPinBlocks;
            Globals.CoinsInValueOrderHeight = _priorValueOrder;
            (Globals.WithdrawalMinimumHeight, Globals.S3CVaultMoveHeight, Globals.WithdrawalDestinationRecheckHeight,
             Globals.WithdrawalOwnScriptAttributionHeight, Globals.VreeActivationHeight, Globals.ReplacedKeyCoinsHeight) = _priorHeights;
            Globals.BTCNetwork = _priorNetwork;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;

        /// <summary>
        /// The transactions put in the pool as a peer's delivery leaves them, and checked together by a block's building
        /// (TransactionData.ProcessTxPool): what it proposes of them. The pool is emptied after.
        /// </summary>
        private static async Task<List<VfxTx>> ThroughThePool(IEnumerable<VfxTx> txs)
        {
            foreach (var tx in txs)
            {
                tx.TransactionRating = TransactionRating.A;
                TransactionData.GetPool().InsertSafe(tx);
            }
            try { return await TransactionData.ProcessTxPool(); }
            finally { TransactionData.GetPool().DeleteAll(); }
        }

        private async Task MineAndReport(params BtcTx[] txs)
        {
            var height = _btc.Mine(txs);
            _btc.MineEmpty(BtcAttestRules.Depth);
            var headers = _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, height + BtcAttestRules.Depth);
            foreach (var part in BtcBlockScanner.BuildForward(_btc.Block(height), height, headers, BtcAttestRules.EpochOf(Tip + 1)))
            {
                var report = Signed(part);
                var (ok, why) = await Verify(report, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, report);
            }
        }

        private VfxTx Request(string vault, long sats, long feeRate, string btcAddress = BtcDest)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = btcAddress, Amount = sats / 100_000_000M, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        private static async Task ValidThenApply(long height, params VfxTx[] txs)
        {
            foreach (var tx in txs)
            {
                var (ok, why) = await Verify(tx, height);
                Assert.True(ok, why);
            }
            await Apply(height, txs);
        }

        private static long Next(bool retry)
        {
            var h = Tip + 1;
            while ((h % BtcAttestRules.TakeRetryBlocks == 0) != retry) h++;
            return h;
        }

        private static VaultWithdrawalRow Row(VfxTx request, string vault) => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault))!;
        private static int CountOf(string vault, VaultWithdrawalState state) => BtcAttestStore.WithdrawalsOf(vault, state).Count;

        // ── A self-custody vault whose owner has moved its key to its own three validators again and again ─────────────────

        private void PoolAnnouncesItself()
        {
            foreach (var v in _pool)
                StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            var h = Tip - 1;
            foreach (var v in _pool)
            {
                BlockchainData.GetBlocks().Insert(new VerifiedXCore.Models.Block
                {
                    Height = h, Hash = $"s3c{h}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx>
                    {
                        new()
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = $"s3c-{h}",
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.9", FrostPublicKey = v.Pub, IsS3C = true }),
                        },
                    },
                });
                h--;
            }
            VBTCValidatorRegistry.InvalidateCache();
        }

        /// <summary>The proof of the key ceremony the vault's own validators run for its next key.</summary>
        private string Ceremony(VaultDepositScriptRow replaced, string vault) => CeremonyWithAddress(replaced, vault).Proof;

        /// <summary>A re-key's ceremony proof for the pool, and the address of the key it makes (known before the re-key is mined).</summary>
        private (string Proof, string Address) CeremonyWithAddress(VaultDepositScriptRow replaced, string vault)
        {
            var keyUid = BtcVaultKeys.NewKeyUid(replaced);
            var threshold = FrostDkgAttestation.RekeyThreshold(_pool.Count);
            var secrets = _pool.Select(_ => new Key().ToBytes()).ToList();
            var terms = secrets.Select(b => { NBitcoin.Secp256k1.ECPrivKey.TryCreate(b, out var k); return k!.CreatePubKey(); }).ToList();
            Assert.True(NBitcoin.Secp256k1.ECPubKey.TryCombine(NBitcoin.Secp256k1.Context.Instance, terms, out var sum));
            var groupKey = Convert.ToHexString(sum!.ToBytes(true)[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            var canonical = FrostDkgAttestation.Canonical(_pool.Select(p => p.Address));
            var package = FrostDkgAttestation.KeyPackageHash("pkp|" + keyUid);
            var message = FrostDkgAttestation.Message(keyUid, groupKey, address, Minter.Address, threshold, canonical, vault, package);
            var round1 = _pool.Select((p, i) => (p.Address, Proof: FrostDkgAttestation.SignPossession(
                    JsonConvert.SerializeObject(new { coefficients = new[] { Convert.ToHexString(secrets[i]).ToLowerInvariant() } }), keyUid, Minter.Address, groupKey)!))
                .ToDictionary(x => x.Address, x => x.Proof, StringComparer.Ordinal);
            return (FrostDkgAttestation.BuildProof(keyUid, groupKey, address, Minter.Address, threshold, canonical,
                _pool.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, p.Key, p.Pub) }), package, round1), address);
        }

        /// <summary>A self-custody vault that has had <paramref name="keys"/> keys: its owner's move and the re-key, each accepted by block validation.</summary>
        private async Task<(string Uid, Script Script)> VaultOfKeys(int keys)
        {
            while (Tip < H1 + 16) await Apply(Tip + 1);
            PoolAnnouncesItself();
            var vault = await CreateVault(Tip + 1, keyHolders: _pool, isS3C: true);
            for (var i = 1; i < keys; i++)
                await AddKey(vault.Uid);
            Assert.Equal(keys, BtcAttestStore.ScriptRowsForVault(vault.Uid).Count);
            return (vault.Uid, Script.FromHex(BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex));
        }

        /// <summary>The owner moves the vault to its own validators again and they make it a new key: both accepted by block validation.</summary>
        private async Task AddKey(string vault)
        {
            var move = VBTCService.BuildS3CVaultMoveTx(vault, Minter.Address, _pool.Select(p => p.Address));
            move.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
            await ValidThenApply(Tip + 1, move);
            var rekey = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY,
                new BtcRekey { ContractUID = vault, DKGProof = Ceremony(BtcAttestStore.ScriptRowForVault(vault)!, vault) }.ToCanonicalJson());
            await ValidThenApply(Tip + 1, rekey);
        }

        /// <summary>The vault's one large coin, held by a withdrawal at the highest rate: the owner's balance, never one of these requests'.</summary>
        private async Task OwnerBalanceHeld(string vault, Script script)
        {
            await MineAndReport(Pay(script, 200_000_000));
            await ValidThenApply(Tip + 1, Request(vault, 40_000_000, BtcCanonicalWithdrawal.MaxFeeRate));
            Assert.Empty(BtcAttestStore.FreeCoinsOf(vault));
        }

        private static BtcTx Spending(VaultCoinRow coin, params (Script Script, long Sats)[] outputs)
        {
            var split = coin.Outpoint.LastIndexOf(':');
            return Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) }, outputs);
        }

        // ── The current key and whether it can sign, per pass ──────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WaitingRequestsOnAVaultOfManyKeys_ReadItsKeyRowsOncePerPass_NotForEachRequest(bool coinsInValueOrder)
        {
            const int keys = 8, waiting = 20;
            Globals.CoinsInValueOrderHeight = coinsInValueOrder ? 1 : long.MaxValue;
            await Start();
            var vault = await VaultOfKeys(keys);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            var requests = Enumerable.Range(0, waiting).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            Assert.Equal(waiting, CountOf(vault.Uid, VaultWithdrawalState.Waiting));

            var counts = CountedAttestStore.Install();
            await Apply(Next(retry: true));
            var retryRows = counts.Documents(BtcAttestStore.Scripts);
            counts.Reset();
            await MineAndReport(Pay(vault.Script, 1_000));                    // a coin too small to pay any of them
            var reportRows = counts.Documents(BtcAttestStore.Scripts);

            // Each pass read the vault's eight key rows a few times in all (its keys, its owner's figure); read for each request
            // to check its key can sign and to build on the free and the takeable coins, they were 3 x 8 rows a request.
            Assert.True(retryRows < waiting * keys, $"{retryRows} key rows read in the 30-block retry of {waiting} requests");
            Assert.True(reportRows < waiting * keys, $"{reportRows} key rows read in the report's retry of {waiting} requests");
            Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
        }

        // ── Requests kept past their window, judged once per vault in every block ──────────────────────────────────────────

        [Fact]
        public async Task RequestsKeptPastTheirWindow_ReadTheirVaultsKeyRowsOncePerBlock_AndAreKeptAsBefore()
        {
            const int keys = 8, waiting = 20;
            await Start();
            var vault = await VaultOfKeys(keys);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            // A withdrawal at 1 sat/vB, still moving, holds the vault's other coin: requests at 2 sat/vB wait for it to stop.
            await MineAndReport(Pay(vault.Script, 10_000));
            await ValidThenApply(Tip + 1, Request(vault.Uid, 10_000, 1));
            var requests = Enumerable.Range(0, waiting).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            var requestedAt = Next(retry: false);
            await ValidThenApply(requestedAt, requests);
            await AdvanceTo(requestedAt + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 2);
            Assert.Equal(waiting, CountOf(vault.Uid, VaultWithdrawalState.Waiting));    // kept past their window

            var counts = CountedAttestStore.Install();
            var height = Next(retry: false);
            await Apply(height);
            var keyRows = counts.Documents(BtcAttestStore.Scripts);

            // The block start judged all twenty against the vault's keys read once; judged one at a time, each read them twice.
            Assert.True(keyRows < waiting * keys, $"{keyRows} key rows read by a block start judging {waiting} kept requests");
            Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
            var pinned = FixedWithdrawal.OfVault(vault.Uid);
            Assert.All(requests, r => Assert.True(BtcWithdrawals.KeptForTakeoverUntil(Row(r, vault.Uid), pinned, height + 1) > height + 1));
        }

        // ── Kept payments matched to waiting requests, and a report's unfixed spends ───────────────────────────────────────

        [Fact]
        public async Task WaitingRequestsToAnAddressAKeptPaymentPaysManyTimes_ReadTheVaultsKeysOncePerPass()
        {
            const int outputs = 50, waiting = 20;
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            // A transaction of the vault's key that pays nothing open: many small outputs to the address the requests name.
            await MineAndReport(Pay(vault.Script, 3_000_000));
            var destination = BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey;
            await MineAndReport(Spending(BtcAttestStore.FreeCoinsOf(vault.Uid).Single(), Enumerable.Range(0, outputs).Select(_ => (destination, 546L)).ToArray()));
            Assert.Single(BtcAttestStore.PaymentsOf(vault.Uid));
            var requests = Enumerable.Range(0, waiting).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            Assert.Equal(waiting, CountOf(vault.Uid, VaultWithdrawalState.Waiting));

            var counts = CountedAttestStore.Install();
            await Apply(Next(retry: true));
            var keyRows = counts.Documents(BtcAttestStore.Scripts);

            // Matched against the payment, each request looked for the vault's own scripts at each of its fifty outputs: one read
            // of the vault's keys each, 50 a request. Now once for the pass.
            Assert.True(keyRows < waiting, $"{keyRows} key rows read in the 30-block retry");
            Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
            Assert.Null(BtcAttestStore.PaymentsOf(vault.Uid).Single().ClaimedByRef);
        }

        [Fact]
        public async Task AReportOfManyUnfixedSpends_ReadsTheVaultsOpenRowsOnceForTheReport()
        {
            const int spends = 10, waiting = 30;
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, spends).Select(_ => (vault.Script, 330L)).ToArray()));
            var requests = Enumerable.Range(0, waiting).Select(_ => Request(vault.Uid, 10_000, 10)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            Assert.Equal(waiting, CountOf(vault.Uid, VaultWithdrawalState.Waiting));
            var txs = BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c => Spending(c, (Elsewhere(), 200L))).ToArray();
            Assert.Equal(spends, txs.Length);
            if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);

            var counts = CountedAttestStore.Install();
            await MineAndReport(txs);
            var rows = counts.Documents(BtcAttestStore.Withdrawals);

            // Each spend paid nothing open, so each is kept. Matched one at a time, each read every open row of the vault: 10 x 31.
            Assert.Equal(spends, BtcAttestStore.PaymentsOf(vault.Uid).Count);
            Assert.True(rows < spends * waiting, $"{rows} withdrawal rows read by a report of {spends} unfixed spends");
            Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
        }

        // ── Sweep plans of a vault of many replaced keys ───────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ASweepPlanOfManyReplacedKeys_ReadsThePinnedWithdrawalsOncePerPlan()
        {
            const int keys = 8, stuck = 3, coinsEach = 10;
            BtcAttestRules.StuckPinBlocksOverride = 40;
            await Start();
            var vault = await VaultOfKeys(keys);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            // Withdrawals at 1 sat/vB on coins of the current key, stopped moving. (An owner's vault cannot be moved with a withdrawal fixed
            // under its key, so here no stopped withdrawal is under a replaced key: with them under two replaced keys, where the plan's
            // shared read decides, see BtcAttest21_VaultRekeyTests.ASweepPlanOfKeysWithStoppedWithdrawalsUnderEach_ReadsThePinnedWithdrawalsOnce.)
            await MineAndReport(Pay(null, Enumerable.Range(0, stuck * coinsEach).Select(_ => (vault.Script, 1_200L)).ToArray()));
            var stopped = Enumerable.Range(0, stuck).Select(_ => Request(vault.Uid, coinsEach * 1_200L, 1)).ToArray();
            await ValidThenApply(Tip + 1, stopped);
            Assert.All(stopped, r => Assert.Equal(coinsEach, Row(r, vault.Uid).Pins.Single().Inputs.Count));
            await AdvanceTo(Tip + BtcAttestRules.StuckPinBlocks + 1);
            // A coin too small to move on each replaced key: every plan looks at every one of them.
            var replaced = BtcAttestStore.ScriptRowsForVault(vault.Uid).Take(keys - 1).Select(k => Script.FromHex(k.ScriptHex)).ToArray();
            await MineAndReport(Pay(null, replaced.Select(s => (s, 330L)).ToArray()));
            var sweepsBefore = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Count(w => w.IsSweep);

            var counts = CountedAttestStore.Install();
            var reads = BtcWithdrawals.PinnedSetReads;
            await Apply(Next(retry: true));
            var pinnedSetReads = BtcWithdrawals.PinnedSetReads - reads;
            var coinRows = counts.Documents(BtcAttestStore.Coins);
            var withdrawalRows = counts.Documents(BtcAttestStore.Withdrawals);

            // One plan, seven replaced keys with a coin: the stopped withdrawals, their coins, the vault's free coins and the coins
            // a sweep may take read once for the plan, not once per key.
            Assert.True(pinnedSetReads <= 1, $"{pinnedSetReads} reads of the pinned set"); // none of its own when the plan reads them itself
            Assert.True(coinRows < (keys - 1) * stuck * coinsEach, $"{coinRows} coin rows read by the plan");
            // The vault's pinned withdrawals (the stopped ones and the owner's) read once for the plan, not twice for each key.
            Assert.True(withdrawalRows < (keys - 1) * (stuck + 1), $"{withdrawalRows} withdrawal rows read by the retry block");
            Assert.Equal(sweepsBefore, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Count(w => w.IsSweep));
            Assert.Equal(keys - 1, BtcAttestStore.FreeCoinsOf(vault.Uid).Count);
        }

        // ── Requests checked before they are applied ──────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task RequestsCheckedTogether_ReadTheirVaultsKeyRowsOnce_NotForEachRequest()
        {
            const int keys = 8, requests = 20;
            await Start();
            var vault = await VaultOfKeys(keys);
            await MineAndReport(Pay(vault.Script, 1_000_000)); // the requester's vBTC
            var txs = Enumerable.Range(0, requests).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();

            var counts = CountedAttestStore.Install();
            var one = await Verify(txs[0], Tip + 1);
            var ofOne = counts.Documents(BtcAttestStore.Scripts);
            counts.Reset();
            // A block's building checks the pool's transactions together, as a block's validation checks the block's.
            Assert.Equal(requests, (await ThroughThePool(txs)).Count);
            var ofAll = counts.Documents(BtcAttestStore.Scripts);

            // Checked alone, a request read the vault's eight key rows twice (its keys, once for every rule that looks at them,
            // and its owner's figure); checked together, twenty requests read them twice in all. Before, each request read them
            // four times.
            Assert.True(one.Ok, one.Why);
            Assert.True(ofOne <= 2 * keys, $"{ofOne} key rows read checking one request");
            Assert.True(ofAll <= 2 * keys, $"{ofAll} key rows read checking {requests} requests together");
        }

        [Fact]
        public async Task WithTheFreezeEnforced_ThePoolAndAReceivedBlock_ReadKeysOncePerCheck()
        {
            const int keys = 8, requests = 20;
            await Start();
            var vault = await VaultOfKeys(keys);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            var txs = Enumerable.Range(0, requests).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            var prior = (Globals.BitcoinAttestationHeight, Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight);
            try
            {
                // The two heights differ. A watched vault created before the interval
                // is still checked for its first key, but needs no code read.
                (Globals.BitcoinAttestationHeight, Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (H1, Tip, Tip + 1);
                Assert.True(BtcLegacyFreeze.Active(Tip + 1));
                Assert.True(BtcAttestStore.ScriptRowsForVault(vault.Uid).First().CreatedAtVfxHeight < Tip);
                var counts = CountedAttestStore.Install();
                var selected = await ThroughThePool(txs);
                var pool = counts.Documents(BtcAttestStore.Scripts);
                Assert.Equal(requests, selected.Count);
                counts.Reset();
                var (taken, why) = await InPeerBlock(NewKey(), selected.ToArray());
                var block = counts.Documents(BtcAttestStore.Scripts);
                Assert.True(taken, why);
                Assert.True(pool <= 2 * keys, $"{pool} key documents at selection");
                Assert.True(block <= 8 * keys, $"{block} key documents validating and applying the block");
            }
            finally { (Globals.BitcoinAttestationHeight, Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = prior; }
        }

        [Fact]
        public async Task ABlockOfRequestsApplied_ReadsTheirVaultsKeyRowsOnce_NotForEachRequest()
        {
            const int keys = 8, requests = 20;
            await Start();
            var vault = await VaultOfKeys(keys);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            var txs = Enumerable.Range(0, requests).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            var height = Next(retry: false);
            foreach (var tx in txs)
            {
                var (ok, why) = await Verify(tx, height);
                Assert.True(ok, why);
            }

            var counts = CountedAttestStore.Install();
            await Apply(height, txs);
            var keyRows = counts.Documents(BtcAttestStore.Scripts);

            // Each request applied asked whether its vault is watched, twice, and its fix tried it on the vault's keys: read for
            // each, every key row of the vault each time. Now the block's apply reads them a few times in all.
            Assert.Equal(requests, CountOf(vault.Uid, VaultWithdrawalState.Waiting));
            Assert.True(keyRows < requests * keys / 2, $"{keyRows} key rows read applying {requests} requests");
        }

        [Fact]
        public async Task WorkACheckSetOffThatOutlivesIt_ReadsTheStore_NotWhatTheCheckKept()
        {
            await Start();
            var vault = await VaultOfKeys(2);
            var gate = new TaskCompletionSource();
            Task<long> later;
            using (VaultKeyCheckReads.Open())
            {
                Assert.NotNull(VaultKeyCheckReads.CurrentKey(vault.Uid));
                // A task the check sets off carries the check's flow, as fork recovery's do.
                later = Task.Run(async () =>
                {
                    await gate.Task;
                    var before = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                    VaultKeyCheckReads.CurrentKey(vault.Uid);
                    VaultKeyCheckReads.CurrentKey(vault.Uid);
                    return BtcAttestStore.ScriptRowsForVaultCallsForTests - before;
                });
            }
            gate.SetResult();
            // The check has ended: each read goes to the store.
            Assert.Equal(2, await later);
        }

        [Fact]
        public async Task ARequestCheckedAgainstTheSendersPendingRequests_ReadsTheirVaultsKeysOnce_NotForEachOne()
        {
            const int keys = 8, pending = 20;
            await Start();
            var vault = await VaultOfKeys(keys);
            await MineAndReport(Pay(vault.Script, 1_000_000)); // the requester's vBTC
            var waiting = Enumerable.Range(0, pending).Select(_ => Request(vault.Uid, 10_000, 2)).ToList();
            var tx = Request(vault.Uid, 10_000, 2);

            var reads = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            var (ok, why) = VerifiedXCore.Services.SameBlockDebitGuard.CheckAgainstPending(tx, waiting);
            var vaultKeyReads = BtcAttestStore.ScriptRowsForVaultCallsForTests - reads;

            // Admission checks a request against the sender's requests waiting in the pool: each one's debit asked whether its
            // vault is watched, reading every key of the vault for it.
            Assert.True(ok, why);
            Assert.True(vaultKeyReads <= 2, $"{vaultKeyReads} reads of the vault's keys against {pending} pending requests");
        }

        [Fact]
        public async Task ACheckOfRequests_ReadsTheVaultsKeysAgain_OnceANewKeyIsWritten()
        {
            await Start();
            var vault = await VaultOfKeys(2);
            await MineAndReport(Pay(vault.Script, 1_000_000)); // the requester's vBTC
            static string AddressOf(VaultDepositScriptRow key) => Script.FromHex(key.ScriptHex).GetDestinationAddress(Network.Main)!.ToString();
            using (VaultKeyCheckReads.Open())
            {
                // To an address of the vault, the first key's or the current one's: refused.
                foreach (var key in BtcAttestStore.ScriptRowsForVault(vault.Uid))
                    Assert.False((await Verify(Request(vault.Uid, 10_000, 2, AddressOf(key)), Tip + 1)).Ok);
                Assert.True((await Verify(Request(vault.Uid, 10_000, 2), Tip + 1)).Ok);
                // A new key written in the middle of the check: an address of it is the vault's too.
                await AddKey(vault.Uid);
                var added = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(3, BtcAttestStore.ScriptRowsForVault(vault.Uid).Count);
                var (ok, why) = await Verify(Request(vault.Uid, 10_000, 2, AddressOf(added)), Tip + 1);
                Assert.False(ok);
                Assert.Contains("deposit address", why);
            }
        }

        // ── A report whose unfixed spends each follow a saved row ───────────────────────────────────────────────────────

        [Fact]
        public async Task AReportOfManySpendsThatEachVoidAWithdrawalAndPayNothingOpen_ReadsTheVaultsOpenRowsOnce()
        {
            const int pairs = 12, waiting = 40;
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script); // the requester's vBTC, on a coin a withdrawal holds
            // A coin for each of twelve withdrawals that pay more than the requests below, each fixed on its own coin.
            await MineAndReport(Pay(null, Enumerable.Range(0, pairs).Select(_ => (vault.Script, 20_000L)).ToArray()));
            var fixedOnes = Enumerable.Range(0, pairs).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray();
            await ValidThenApply(Tip + 1, fixedOnes);
            Assert.All(fixedOnes, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, vault.Uid).State));
            // And twelve coins too small to pay any request, free.
            await MineAndReport(Pay(null, Enumerable.Range(0, pairs).Select(_ => (vault.Script, 330L)).ToArray()));
            var requests = Enumerable.Range(0, waiting).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            Assert.Equal(waiting, CountOf(vault.Uid, VaultWithdrawalState.Waiting));
            if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);

            // Twelve Bitcoin transactions the chain did not fix, each spending one withdrawal's coin and one free coin, paying
            // nothing open: each voids its withdrawal (a row saved) and is then kept as a payment.
            var held = fixedOnes.Select(r => BtcAttestStore.Coin(Row(r, vault.Uid).Pins.Single().Inputs.Single())!).ToList();
            var free = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
            Assert.Equal(pairs, free.Count);
            BtcTx SpendingBoth(VaultCoinRow a, VaultCoinRow b) => Pay(new[] { a, b }.Select(c =>
            {
                var split = c.Outpoint.LastIndexOf(':');
                return new OutPoint(uint256.Parse(c.Outpoint[..split]), uint.Parse(c.Outpoint[(split + 1)..]));
            }), (Elsewhere(), 19_000L));
            var txs = held.Zip(free, SpendingBoth).ToArray();

            var counts = CountedAttestStore.Install();
            await MineAndReport(txs);
            var rows = counts.Documents(BtcAttestStore.Withdrawals);

            // Read again after each void, every open row of the vault was read for each spend: 12 x 52 rows and more.
            Assert.All(fixedOnes, r => Assert.Equal(VaultWithdrawalState.Void, Row(r, vault.Uid).State));
            Assert.Equal(pairs, BtcAttestStore.PaymentsOf(vault.Uid).Count);
            Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
            Assert.True(rows < pairs * waiting / 2, $"{rows} withdrawal rows read by a report of {pairs} such spends");
        }

        // ── A sweep plan that fixes a sweep for each replaced key ───────────────────────────────────────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASweepPlanThatFixesASweepForEachOfManyReplacedKeys_ReadsThePinnedWithdrawalsOncePerPlan(bool coinsInValueOrder)
        {
            const int keys = 8, stuck = 3, coinsEach = 10;
            BtcAttestRules.StuckPinBlocksOverride = 40;
            Globals.CoinsInValueOrderHeight = coinsInValueOrder ? 1 : long.MaxValue;
            await Start();
            var vault = await VaultOfKeys(keys);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, stuck * coinsEach).Select(_ => (vault.Script, 1_200L)).ToArray()));
            var stopped = Enumerable.Range(0, stuck).Select(_ => Request(vault.Uid, coinsEach * 1_200L, 1)).ToArray();
            await ValidThenApply(Tip + 1, stopped);
            await AdvanceTo(Tip + BtcAttestRules.StuckPinBlocks + 1);
            Assert.DoesNotContain(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned), w => w.IsSweep);
            if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);

            // A coin worth moving on each replaced key: the plan the report makes fixes a sweep for every one of them.
            var replaced = BtcAttestStore.ScriptRowsForVault(vault.Uid).Take(keys - 1).ToList();
            var counts = CountedAttestStore.Install();
            var reads = BtcWithdrawals.PinnedSetReads;
            await MineAndReport(Pay(null, replaced.Select(k => (Script.FromHex(k.ScriptHex), 50_000L)).ToArray()));
            var pinnedSetReads = BtcWithdrawals.PinnedSetReads - reads;
            var withdrawalRows = counts.Documents(BtcAttestStore.Withdrawals);
            var keyRows = counts.Documents(BtcAttestStore.Scripts);

            var sweeps = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep).ToList();
            Assert.Equal(replaced.Select(k => k.ScriptHex).OrderBy(x => x, StringComparer.Ordinal), sweeps.Select(w => w.SweepFromScriptHex!).OrderBy(x => x, StringComparer.Ordinal));
            // Each sweep fixed kept what the plan had read: the stopped withdrawals and their coins read once, not again for each key,
            // and the vault's keys read once for the plan, not again for each sweep built.
            Assert.True(pinnedSetReads <= 1, $"{pinnedSetReads} reads of the pinned set"); // none of its own when the plan reads them itself
            Assert.True(withdrawalRows < (keys - 1) * (stuck + 1), $"{withdrawalRows} withdrawal rows read by the report");
            // From the height the sweep reads only its key's coins in value order; below it, every free coin of the vault and each
            // coin's key, as before.
            if (coinsInValueOrder) Assert.True(keyRows <= 4 * keys, $"{keyRows} key rows read by the report");
        }

        // ── What a pass keeps across a settlement or a fix, budget-held requests, and a payment spending many held coins ───

        /// <summary>A Bitcoin transaction of the vault's key that pays <paramref name="sats"/> to the requests' address, less a 500-sat fee, the rest back.</summary>
        private static BtcTx PaysTheAddress(VaultCoinRow coin, Script vault, long sats) =>
            Spending(coin, (BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey, sats - 500), (vault, coin.ValueSats - sats));

        /// <summary>
        /// One block, round after round: a large request on vault B, which nothing can pay (it reads B's stopped withdrawals' coins
        /// to look for some), a request on vault A that a kept payment settles, and a small request on B fixed on a free coin, in
        /// the order <paramref name="fixBeforeSettlement"/> gives. A new pair of vaults each time, alike. What the block's budget
        /// counted, and the rows of A's kept payments read.
        /// </summary>
        private async Task<(long Used, long HeldRows, long PaymentRows, long HeldReads, string Outcome)> SettlementsBetweenAnotherVaultsTries(int rounds, bool fixBeforeSettlement, bool tight = false, bool alsoPin = true)
        {
            var b = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(b.Uid, b.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, 10).Select(_ => (b.Script, 1_200L)).ToArray()));
            await ValidThenApply(Tip + 1, Request(b.Uid, 10 * 1_200L, 1));
            await AdvanceTo(Tip + BtcAttestRules.StuckPinBlocks + 1);
            await MineAndReport(Pay(null, Enumerable.Range(0, rounds).Select(_ => (b.Script, 20_000L)).ToArray()));
            var a = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(null, Enumerable.Range(0, rounds).Select(_ => (a.Script, 50_000L)).ToArray()));
            // The same-height tie breaker is the paying transaction's id, which changes between
            // the two runs. Give the payments successive heights in funding output order.
            foreach (var coin in BtcAttestStore.FreeCoinsOf(a.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToArray())
                await MineAndReport(PaysTheAddress(coin, a.Script, 10_000));
            Assert.Equal(rounds, BtcAttestStore.PaymentsOf(a.Uid).Count(p => p.ClaimedByRef == null));
            while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0 || (Tip + 2) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);

            var large = Enumerable.Range(0, rounds).Select(i => Request(b.Uid, 100_000, 30 - 3 * i)).ToArray();
            var ofA = Enumerable.Range(0, rounds).Select(i => Request(a.Uid, 10_000, (fixBeforeSettlement ? 28 : 29) - 3 * i)).ToArray();
            var small = Enumerable.Range(0, alsoPin ? rounds : 0).Select(i => Request(b.Uid, 10_000, (fixBeforeSettlement ? 29 : 28) - 3 * i)).ToArray();
            var all = large.Concat(ofA).Concat(small).ToArray();
            var height = Tip + 1;
            foreach (var tx in all) Assert.True((await Verify(tx, height)).Ok);
            var counts = CountedAttestStore.Install();
            var heldReads = BtcWithdrawals.PinnedSetReads;
            await Apply(height, all);
            heldReads = BtcWithdrawals.PinnedSetReads - heldReads;
            var paymentRows = counts.Documents(BtcAttestStore.Payments);
            var used = (BtcWithdrawals.PinBudgetUsedForTests, BtcWithdrawals.HeldRowsUsedForTests);

            // The runs use different transactions. Within each funding transaction compare output
            // indexes too, so exchanging two equal outputs changes the result.
            string Coin(string o) => $"{BtcAttestStore.Coin(o)!.ValueSats}:{o[(o.LastIndexOf(':') + 1)..]}";
            var outcome = string.Join("\n", large.Select(r => Row(r, b.Uid)).Concat(ofA.Select(r => Row(r, a.Uid))).Concat(small.Select(r => Row(r, b.Uid)))
                .Select(r => $"{r.State}|{r.WaitingReason}|{string.Join(",", r.LiveCoins().Select(Coin))}"));
            if (!tight)
            {
                Assert.All(ofA, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, a.Uid).State));
                Assert.All(small, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, b.Uid).State));
                Assert.All(large, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, b.Uid).State));
            }
            return (used.Item1, used.Item2, paymentRows, heldReads, outcome);
        }

        [Theory]
        [InlineData(2)]
        [InlineData(4)]
        public async Task AnUntouchedVaultsPinnedRows_AreReadOnceAcrossOtherSettlements(int rounds)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight);
            (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = (1, 1);
            BtcAttestRules.StuckPinBlocksOverride = 40;
            try
            {
                await Start();
                var kept = await SettlementsBetweenAnotherVaultsTries(rounds, false, alsoPin: false);
                BtcWithdrawals.KeepAcrossWritesOffForTests = true;
                var fresh = await SettlementsBetweenAnotherVaultsTries(rounds, false, alsoPin: false);
                Assert.Equal((fresh.Used, fresh.HeldRows, fresh.Outcome), (kept.Used, kept.HeldRows, kept.Outcome));
                Assert.Equal(rounds, fresh.HeldReads);
                Assert.Equal(1, kept.HeldReads);
            }
            finally
            {
                BtcWithdrawals.KeepAcrossWritesOffForTests = false;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = prior;
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task RequestsAKeptPaymentSettles_CountForTheBlocksBudgetAsReadingEverythingAgain_AndReadItsVaultsPaymentsOnce(bool fixBeforeSettlement, bool tight)
        {
            const int rounds = 3;
            BtcAttestRules.StuckPinBlocksOverride = 40;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.HeldRowsBudgetForTests);
            (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = (1, 1);
            // Tight: both budgets run out inside the block, so whether each is spent decides which requests are tried there.
            if (tight) (BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.HeldRowsBudgetForTests) = (400, 4);
            BtcWithdrawals.CheckKeptTakeableForTests = true;
            BtcWithdrawals.KeptTakeableMismatchesForTests.Clear();
            try
            {
                await Start();
                var kept = BtcWithdrawals.KeptAcrossSettlements;
                var keeping = await SettlementsBetweenAnotherVaultsTries(rounds, fixBeforeSettlement, tight);
                Assert.True(BtcWithdrawals.KeptAcrossSettlements - kept >= rounds);
                // The same block on a pair of vaults alike, with nothing kept across a settlement (nor in memory from block to block):
                // what the budget counts is the same.
                (BtcWithdrawals.KeepAcrossWritesOffForTests, KeptPaymentsCache.OffForTests) = (true, true);
                var readingAgain = await SettlementsBetweenAnotherVaultsTries(rounds, fixBeforeSettlement, tight);
                (BtcWithdrawals.KeepAcrossWritesOffForTests, KeptPaymentsCache.OffForTests) = (false, false);

                Assert.Equal((readingAgain.Used, readingAgain.HeldRows), (keeping.Used, keeping.HeldRows));
                Assert.Equal(readingAgain.Outcome, keeping.Outcome);
                if (tight) Assert.Contains(BtcWithdrawals.PinBudgetWaitingReason, keeping.Outcome);
                // Every settlement resets the charge. B adds a pin each round, so the kept set
                // must gain each new row before the next charge is calculated.
                Assert.InRange(keeping.HeldReads, 0, 1);
                if (!tight)
                {
                    Assert.Equal(1, keeping.HeldReads);
                    Assert.True(readingAgain.HeldReads >= rounds, $"{readingAgain.HeldReads} fresh reads of B's fixed withdrawals");
                }
                Assert.True(keeping.HeldRows > 0);
                Assert.Empty(BtcWithdrawals.KeptTakeableMismatchesForTests);
                // A's kept payments were read once, not again after each settlement of its own (each settling payment is read whole
                // once more, to be claimed: what is matched is a view of it, KeptPaymentsCache).
                if (!tight)
                {
                    Assert.True(keeping.PaymentRows <= 2 * rounds, $"{keeping.PaymentRows} payment rows read");
                    Assert.True(readingAgain.PaymentRows > keeping.PaymentRows, $"{readingAgain.PaymentRows} payment rows read again");
                }
            }
            finally
            {
                (BtcWithdrawals.KeepAcrossWritesOffForTests, KeptPaymentsCache.OffForTests) = (false, false);
                BtcWithdrawals.CheckKeptTakeableForTests = false;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.HeldRowsBudgetForTests) = prior;
            }
        }

        [Fact]
        public async Task RequestsFixedOneAfterAnother_ReadTheVaultsKeptPaymentsOnce()
        {
            const int requests = 10, payments = 6;
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            // Kept payments of the vault's key to the requests' address, none for an amount a request asks.
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 50_000L)).ToArray()));
            await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c => PaysTheAddress(c, vault.Script, 3_000)).ToArray());
            Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
            await MineAndReport(Pay(null, Enumerable.Range(0, requests).Select(_ => (vault.Script, 20_000L)).ToArray()));
            var txs = Enumerable.Range(0, requests).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            var height = Next(retry: false);
            foreach (var tx in txs) Assert.True((await Verify(tx, height)).Ok);

            var counts = CountedAttestStore.Install();
            await Apply(height, txs);
            var paymentRows = counts.Documents(BtcAttestStore.Payments);

            // Each fix made the next request read the vault's kept payments again: 10 x 6. Now once for the block.
            Assert.All(txs, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, vault.Uid).State));
            Assert.True(paymentRows < requests * payments / 2, $"{paymentRows} payment rows read fixing {requests} requests");
        }

        [Fact]
        public async Task RequestsTheBudgetHoldsBack_ReadTheVaultsKeysOnceABlock_ThoughAKeptPaymentPaysTheirAddressManyTimes()
        {
            const int outputs = 50, held = 12;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            // Every try counts for the block's budget, so the block's first try spends it and the rest are only matched to payments.
            (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = (1, 1);
            BtcWithdrawals.PinCoinReadBudgetForTests = 1;
            try
            {
                const int keys = 4;
                await Start();
                var vault = await VaultOfKeys(keys);
                await MineAndReport(Pay(vault.Script, 3_000_000));
                var destination = BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey;
                await MineAndReport(Spending(BtcAttestStore.FreeCoinsOf(vault.Uid).Single(), Enumerable.Range(0, outputs).Select(_ => (destination, 546L)).Append((vault.Script, 2_000_000L)).ToArray()));
                Assert.Single(BtcAttestStore.PaymentsOf(vault.Uid));
                var txs = Enumerable.Range(0, held).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
                await ValidThenApply(Next(retry: false), txs);
                Assert.True(BtcAttestStore.WithdrawalsHeldByPinBudget().Count >= held - 2);

                var counts = CountedAttestStore.Install();
                await Apply(Next(retry: false));
                var keyRows = counts.Documents(BtcAttestStore.Scripts);

                // Each request held back was matched to the payment at the block's start, and each of the payment's fifty outputs
                // to its address read the vault's keys. Now the block's start reads them a few times in all. They are still held back:
                // the block's first try spent its budget, and the others were only matched to the payment.
                Assert.True(BtcAttestStore.WithdrawalsHeldByPinBudget().Count >= held - 2);
                Assert.True(keyRows < held * keys, $"{keyRows} key rows read by a block start of {held} held-back requests");
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        [Fact]
        public async Task APaymentSpendingTheCoinsOfManyFixedWithdrawals_ReadsTheVaultsKeysOnce()
        {
            const int pinned = 30, keys = 4;
            await Start();
            var vault = await VaultOfKeys(keys);
            await MineAndReport(Pay(null, Enumerable.Range(0, pinned).Select(_ => (vault.Script, 20_000L)).ToArray()));
            var fixedOnes = Enumerable.Range(0, pinned).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray();
            await ValidThenApply(Tip + 1, fixedOnes);
            Assert.All(fixedOnes, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, vault.Uid).State));
            if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
            var coins = fixedOnes.Select(r => BtcAttestStore.Coin(Row(r, vault.Uid).Pins.Single().Inputs.Single())!).ToList();
            // One Bitcoin transaction the chain did not fix, spending every one of their coins, paying each requester's address
            // less than it is owed.
            var tx = Pay(coins.Select(c =>
            {
                var split = c.Outpoint.LastIndexOf(':');
                return new OutPoint(uint256.Parse(c.Outpoint[..split]), uint.Parse(c.Outpoint[(split + 1)..]));
            }), (BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey, 1_000L), (Elsewhere(), pinned * 20_000L - 50_000L));

            var counts = CountedAttestStore.Install();
            await MineAndReport(tx);
            var keyRows = counts.Documents(BtcAttestStore.Scripts);
            var withdrawalRows = counts.Documents(BtcAttestStore.Withdrawals);

            // Each coin's holder asked whether the transaction pays it, reading the vault's keys for that: 30 x 4. And each coin, its
            // holder voided, matched the transaction again to every open row of the vault: 30 x 30.
            Assert.All(fixedOnes, r => Assert.Equal(VaultWithdrawalState.Void, Row(r, vault.Uid).State));
            Assert.True(keyRows < pinned * keys / 2, $"{keyRows} key rows read by the report");
            Assert.True(withdrawalRows < pinned * pinned / 3, $"{withdrawalRows} withdrawal rows read by the report");
        }


        [Fact]
        public async Task TheVaultsView_ReadsItsPinnedWithdrawalsOnce_NotForEachWaitingRequest()
        {
            const int pinned = 6, waiting = 20;
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script); // the requester's vBTC, on a coin a withdrawal holds
            await MineAndReport(Pay(null, Enumerable.Range(0, pinned).Select(_ => (vault.Script, 20_000L)).ToArray()));
            await ValidThenApply(Tip + 1, Enumerable.Range(0, pinned).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray());
            var requests = Enumerable.Range(0, waiting).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            Assert.Equal(waiting, CountOf(vault.Uid, VaultWithdrawalState.Waiting));

            var counts = CountedAttestStore.Install();
            Assert.NotNull(BtcVaultView.Vault(vault.Uid));
            var rows = counts.Documents(BtcAttestStore.Withdrawals);

            // Each waiting request's expiry read the vault's pinned withdrawals, twice (its summary and its field): 20 x 2 x 7.
            Assert.True(rows < waiting * pinned, $"{rows} withdrawal rows read by the vault's view");
            Assert.All(requests, r => Assert.Equal(BtcWithdrawals.ExpiresAtVfxHeight(Row(r, vault.Uid)), Row(r, vault.Uid).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1));
        }

        // ── Honest use, as before ─────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AWaitingRequestOnAVaultOfManyKeys_IsFixedOnItsCurrentKey_OnceACoinCanPayIt()
        {
            const int keys = 4;
            await Start();
            var vault = await VaultOfKeys(keys);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            var requests = Enumerable.Range(0, 3).Select(_ => Request(vault.Uid, 10_000, 2)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            Assert.Equal(3, CountOf(vault.Uid, VaultWithdrawalState.Waiting));

            await MineAndReport(Pay(vault.Script, 50_000));

            // The report's retry fixed one of them on the new coin, under the vault's current key.
            var pinned = requests.Select(r => Row(r, vault.Uid)).Where(r => r.State == VaultWithdrawalState.Pinned).ToList();
            Assert.Single(pinned);
            var coin = BtcAttestStore.Coin(pinned[0].Pins.Single().Inputs.Single())!;
            Assert.Equal(BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, BtcAttestStore.ScriptRowOfCoin(coin)!.ScriptHex);
            Assert.Equal(2, CountOf(vault.Uid, VaultWithdrawalState.Waiting));
        }

        [Fact]
        public async Task TwoUnfixedSpendsOfOneReport_EachPayingTheSameAddressAndAmount_SettleTwoRequests_NotOneTwice()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            // Two coins, each held by a withdrawal paying more than the two requests after them: no free coin is left for those.
            await MineAndReport(Pay(null, (vault.Script, 100_000L), (vault.Script, 100_000L)));
            await ValidThenApply(Tip + 1, Request(vault.Uid, 60_000, 100), Request(vault.Uid, 60_000, 100));
            Assert.Empty(BtcAttestStore.FreeCoinsOf(vault.Uid));
            var first = Request(vault.Uid, 10_000, 2);
            await ValidThenApply(Next(retry: false), first);
            var second = Request(vault.Uid, 10_000, 2);
            await ValidThenApply(Next(retry: false), second);
            Assert.Equal(2, CountOf(vault.Uid, VaultWithdrawalState.Waiting));
            if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);

            // Two Bitcoin transactions the chain did not fix, each spending one of the held coins: 9,500 sats to the requests'
            // address with a 500-sat fee, the rest back to the vault. Each pays what one request is owed.
            var destination = BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey;
            var held = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).SelectMany(r => r.Pins.Single().Inputs)
                .Select(o => BtcAttestStore.Coin(o)!).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
            Assert.Equal(2, held.Count);
            var txs = held.Select(c => Spending(c, (destination, 9_500L), (vault.Script, c.ValueSats - 10_000L))).ToArray();
            await MineAndReport(txs);

            var settled = new[] { Row(first, vault.Uid), Row(second, vault.Uid) };
            Assert.All(settled, r => Assert.Equal(VaultWithdrawalState.Settled, r.State));
            // In the report's order, each to the oldest request still open: the first transaction to the first request.
            Assert.Equal(txs[0].GetHash().ToString(), settled[0].SettledTxid);
            Assert.Equal(txs[1].GetHash().ToString(), settled[1].SettledTxid);
            Assert.Empty(BtcAttestStore.PaymentsOf(vault.Uid));
        }

        [Fact]
        public async Task ASweepPlanOfTwoReplacedKeys_FixesASweepForEach()
        {
            const int keys = 3;
            await Start();
            var vault = await VaultOfKeys(keys);
            var replaced = BtcAttestStore.ScriptRowsForVault(vault.Uid).Take(keys - 1).ToList();
            await MineAndReport(Pay(null, replaced.Select(k => (Script.FromHex(k.ScriptHex), 50_000L)).ToArray()));
            await Apply(Next(retry: true));

            // The first sweep fixed wrote the store: the second key's sweep was planned on what was read again after it.
            var sweeps = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep).ToList();
            Assert.Equal(replaced.Select(k => k.ScriptHex).OrderBy(x => x, StringComparer.Ordinal),
                sweeps.Select(w => w.SweepFromScriptHex!).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Empty(BtcAttestStore.FreeCoinsOf(vault.Uid));
        }
    }
}
