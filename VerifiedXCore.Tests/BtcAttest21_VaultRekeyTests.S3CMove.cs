using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An S3C vault's key was never replaced by the chain, so a retiring pool left its vault frozen once its bonds released.
    /// From Globals.S3CVaultMoveHeight its owner moves it: a signed move request makes the key due (refused while a withdrawal
    /// is pinned), the owner leads the key ceremony among S3C validators, and the re-key is recorded as any other.
    /// Driven through VerifyTX at the height and UpdateTreis.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private readonly List<V> _pool = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();
        private readonly List<V> _otherPool = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();
        private readonly List<V> _bigPool = Enumerable.Range(0, 5).Select(_ => NewKey()).ToList();

        /// <summary>An S3C vault, and three funded S3C validators registered in the blocks the registry reads.</summary>
        private async Task<string> S3CVaultAndANewPool()
        {
            await Start();
            // Registered after the epoch's signer set was drawn (as a pool joining later would be): a replay draws the same set.
            for (var i = 0; i < 15; i++) await Apply(Tip + 1);
            foreach (var v in _pool.Concat(_otherPool).Concat(_bigPool))
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            var h = Tip - 10;
            foreach (var v in _pool.Concat(_otherPool).Concat(_bigPool))
            {
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = h, Hash = $"s3c{h}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx>
                    {
                        new VfxTx
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = $"s3c-{h}",
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.9", FrostPublicKey = v.Pub, IsS3C = true }),
                        },
                    },
                });
                h++;
            }
            VBTCValidatorRegistry.InvalidateCache();
            return await CreateS3CVault(Tip + 1);
        }

        private VfxTx MoveBy(V signer, string vault, IEnumerable<string>? to = null)
        {
            var tx = VBTCService.BuildS3CVaultMoveTx(vault, signer.Address, to ?? _pool.Select(p => p.Address));
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        [Fact]
        public async Task AnS3CVaultsOwner_MovesItsKeyToAnotherPool_AndTheChainRecordsIt()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                var before = BtcAttestStore.ScriptRowForVault(vault)!;

                // Below the height neither the request nor the re-key is taken.
                Globals.S3CVaultMoveHeight = long.MaxValue;
                await Refused(MoveBy(Minter, vault), "only from the S3C vault move height");

                Globals.S3CVaultMoveHeight = Tip + 1;
                await Refused(MoveBy(Signers[0], vault), "Only the vault's owner moves its key");
                var publicVault = await CreateVault(Tip + 1, keyHolders: Signers);
                await Refused(MoveBy(Minter, publicVault.Uid), "Only an S3C vault is moved by its owner");
                await Refused(MoveBy(Minter, vault, Signers.Take(3).Select(s => s.Address)), "is not an S3C validator that can hold a key");
                await Refused(MoveBy(Minter, vault, _pool.Take(2).Select(p => p.Address)), "S3C validators to hold the new key");
                var unsorted = MoveBy(Minter, vault);
                unsorted.Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = BtcVaultKeys.MoveFunction, ContractUID = vault, To = _pool.Select(p => p.Address).OrderByDescending(a => a, StringComparer.Ordinal) });
                unsorted.Build();
                unsorted.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(unsorted.Hash, Minter.Key, Minter.Pub);
                await Refused(unsorted, "A move request's data is");

                var move = MoveBy(Minter, vault);
                var (ok, why) = await Verify(move, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, move);
                var due = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal(Tip, due.RekeyDueSinceVfxHeight);
                Assert.Equal(Tip, due.MoveRequestedAtVfxHeight);
                Assert.Equal(_pool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal), due.MoveTo);

                // Its holders healthy, the key stays due through the health checks: the owner asked.
                await ToNextEpoch(Signers);
                Assert.True(BtcAttestStore.ScriptRowForVault(vault)!.RekeyDueSinceVfxHeight > 0);

                var threshold = FrostDkgAttestation.RekeyThreshold(_pool.Count);
                // Led by anyone but the owner, or held by any set but the one the owner named (S3C validators or not): refused.
                await Refused(RekeyTx(vault, S3C(vault, _pool, threshold, Signers[0].Address).Proof), "its owner leads");
                await Refused(RekeyTx(vault, S3C(vault, _otherPool, threshold, Minter.Address).Proof), "exactly the S3C validators its owner's move request names");
                await Refused(RekeyTx(vault, S3C(vault, Signers.Take(3), FrostDkgAttestation.RekeyThreshold(3), Minter.Address).Proof), "exactly the S3C validators its owner's move request names");

                var ceremony = S3C(vault, _pool, threshold, Minter.Address);
                var rekey = RekeyTx(vault, ceremony.Proof);
                (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);

                var moved = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal(before.Generation + 1, moved.Generation);
                Assert.Equal(ceremony.KeyUid, moved.KeyUID);
                Assert.Equal(_pool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal), moved.Holders);
                Assert.Null(moved.MoveRequestedAtVfxHeight);
                Assert.True(BtcAttestStore.ScriptRow(before.ScriptHex)!.RetiredAtVfxHeight > 0);   // the old key retired: swept from
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// An S3C key due because its holders are leaving, with no move request from its owner: S3C validators the owner never
        /// named cannot make a key for it, even naming the owner in their proof.
        /// </summary>
        [Fact]
        public async Task AnS3CKeyDueWithNoMoveRequest_IsNotTakenByValidatorsNamingItsOwner()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                key.RekeyDueSinceVfxHeight = Tip;                                         // due by its holders' health
                BtcAttestStore.SaveScript(key);

                await Refused(RekeyTx(vault, S3C(vault, _otherPool, FrostDkgAttestation.RekeyThreshold(3), Minter.Address).Proof),
                    "exactly the S3C validators its owner's move request names");
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>The raw route builds the move for its owner to sign and submits it; anyone else is refused by the same rule.</summary>
        [Fact]
        public async Task TheRawRoute_BuildsTheMoveForItsOwner_AndRefusesItForAnyoneElse()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var api = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
                var to = _pool.Select(p => p.Address).ToList();

                var refused = Newtonsoft.Json.Linq.JObject.Parse(api.GetRawS3CVaultMoveTxData(new VerifiedXCore.Bitcoin.Controllers.VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Signers[0].Address, To = to }));
                Assert.False((bool)refused["Success"]!);
                Assert.Contains("Only the vault's owner moves its key", (string)refused["Message"]!);

                var built = Newtonsoft.Json.Linq.JObject.Parse(api.GetRawS3CVaultMoveTxData(new VerifiedXCore.Bitcoin.Controllers.VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Minter.Address, To = to }));
                Assert.True((bool)built["Success"]!, built.ToString());
                var hash = (string)built["Hash"]!;
                var sent = Newtonsoft.Json.Linq.JObject.Parse(await api.SendRawS3CVaultMoveTx(new VerifiedXCore.Bitcoin.Controllers.RawVBTCTxSubmission
                {
                    Hash = hash, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(hash, Minter.Key, Minter.Pub), PublicKey = Minter.Pub,
                }));
                Assert.True((bool)sent["Success"]!, sent.ToString());
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task PreparingAnOpenMove_TakesOneTimeOnlyWhenThereIsRoom(bool full, bool signed)
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight, FrostCoordinatorKeys.MaxPending);
            string? held = null;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.CeremonyStartSignedHeight = signed ? Tip + 1 : long.MaxValue;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                var api = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
                var payload = new VerifiedXCore.Bitcoin.Controllers.VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Minter.Address };
                Newtonsoft.Json.Linq.JObject Prepare() => Newtonsoft.Json.Linq.JObject.Parse(api.PrepareS3CVaultMoveRaw(payload));
                long NextTime() => long.Parse(BtcVaultKeys.KeyUidTime(BtcVaultKeys.NewKeyUid(key, Minter.Address)));
                var before = NextTime();
                if (full) FrostCoordinatorKeys.MaxPending = 0;
                var first = Prepare();
                Assert.Equal(!full, (bool)first["Success"]!);
                held = (string?)first["CeremonyId"];
                if (!full) FrostCoordinatorKeys.MaxPending = signed ? FrostCoordinatorKeys.PendingCount : 1;
                for (int i = 0; i < 200; i++)
                {
                    var again = Prepare();
                    Assert.Equal(!full, (bool)again["Success"]!);
                    Assert.Equal(held, (string?)again["CeremonyId"]);
                    Assert.Equal((string?)first["CoordinatorAddress"], (string?)again["CoordinatorAddress"]);
                }
                var next = NextTime();
                Assert.InRange(next, before + 1, Math.Max(TimeUtil.GetTime(), before) + (full ? 1 : 2));
                if (held != null)
                {
                    if (signed) Assert.True(FrostCoordinatorKeys.Claim(held, FrostCoordinatorKeys.Peek(held)!));
                    else Globals.CeremonyStartSignedHeight = Tip + 1;
                    var fresh = Prepare();
                    Assert.True((bool)fresh["Success"]!);
                    Assert.NotEqual(held, (string)fresh["CeremonyId"]!);
                    if (!signed) FrostCoordinatorKeys.TakeMove(held, null, DateTime.UtcNow);
                    held = (string)fresh["CeremonyId"]!;
                }
            }
            finally
            {
                if (held != null && FrostCoordinatorKeys.Peek(held) is { } coordinator) FrostCoordinatorKeys.Claim(held, coordinator);
                if (held != null && !signed) FrostCoordinatorKeys.TakeMove(held, null, DateTime.UtcNow);
                (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight, FrostCoordinatorKeys.MaxPending) = prior;
            }
        }

        /// <summary>
        /// A web wallet's owner: Prepare refuses until a move is open, then gives the UID the chain reserved for the next key
        /// and a delegation naming it; Execute takes only the owner's signatures and delegation, and runs the move with them.
        /// </summary>
        [Fact]
        public async Task AWalletThatSignsElsewhere_LeadsTheMoveThroughPrepareAndExecute()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.CeremonyStartSignedHeight = Tip + 1;
                var api = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
                var payload = new VerifiedXCore.Bitcoin.Controllers.VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Minter.Address };

                var early = Newtonsoft.Json.Linq.JObject.Parse(api.PrepareS3CVaultMoveRaw(payload));
                Assert.False((bool)early["Success"]!);
                Assert.Contains("No move of this vault is open", (string)early["Message"]!);
                Assert.Contains("Only the owner", (string)Newtonsoft.Json.Linq.JObject.Parse(api.PrepareS3CVaultMoveRaw(
                    new VerifiedXCore.Bitcoin.Controllers.VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Signers[0].Address }))["Message"]!);

                await Apply(Tip + 1, MoveBy(Minter, vault));
                var prepared = Newtonsoft.Json.Linq.JObject.Parse(api.PrepareS3CVaultMoveRaw(payload));
                Assert.True((bool)prepared["Success"]!, prepared.ToString());
                var keyUid = (string)prepared["CeremonyId"]!;
                Assert.StartsWith(BtcVaultKeys.NextKeyHex(BtcAttestStore.ScriptRowForVault(vault)!) + ":", keyUid);
                var coordinator = (string)prepared["CoordinatorAddress"]!;
                Assert.Equal(VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.DelegationMessage(VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName, keyUid, coordinator),
                    (string)prepared["DelegationMessage"]!);

                string Sign(string field) => VerifiedXCore.Services.SignatureService.CreateSignature((string)prepared[field]!, Minter.Key, Minter.Pub);
                var execute = new VerifiedXCore.Bitcoin.Controllers.ExecuteS3CVaultMoveRawPayload
                {
                    SmartContractUID = vault, OwnerAddress = Minter.Address, CeremonyId = keyUid, SessionId = (string)prepared["SessionId"]!,
                    StartTimestamp = (long)prepared["StartTimestamp"]!, StartSignature = Sign("StartMessage"),
                    ShareDistributionTimestamp = (long)prepared["ShareDistributionTimestamp"]!, ShareDistributionSignature = Sign("ShareDistributionMessage"),
                    DelegationSignature = VerifiedXCore.Services.SignatureService.CreateSignature("not the delegation", Minter.Key, Minter.Pub),
                };
                Assert.Contains("Invalid delegation signature", (string)Newtonsoft.Json.Linq.JObject.Parse(await api.ExecuteS3CVaultMoveRaw(execute))["Message"]!);

                // With the owner's delegation the move is led: here none of the named validators answers, so it stops there.
                execute.DelegationSignature = Sign("DelegationMessage");
                var again = Newtonsoft.Json.Linq.JObject.Parse(api.PrepareS3CVaultMoveRaw(payload));
                Assert.Equal(keyUid, (string)again["CeremonyId"]!);
                var run = Newtonsoft.Json.Linq.JObject.Parse(await api.ExecuteS3CVaultMoveRaw(execute));
                var waiting = Assert.IsType<FrostCoordinatorKey>(FrostCoordinatorKeys.Peek(keyUid));
                Assert.True(FrostCoordinatorKeys.Claim(keyUid, waiting));
                Assert.False((bool)run["Success"]!);
                Assert.Contains("cannot be reached", (string)run["Message"]!);
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight) = prior; }
        }

        /// <summary>
        /// A re-key of <paramref name="vault"/> for <paramref name="replaced"/> (a key of it that fell due), made by
        /// <paramref name="participants"/> as an S3C ceremony makes it: each participant's Round 1 constant term from a real
        /// secret, the group key their sum, and (unless <paramref name="possession"/> is false) each term's possession signature
        /// over this key, its owner and its group key, beside each participant's attestation.
        /// </summary>
        private static (string KeyUid, string Proof) CeremonyFor(VaultDepositScriptRow replaced, string vault, IEnumerable<V> participants, int threshold, string leader,
            bool possession = true, string? possessionUid = null, long ago = 0)
        {
            var keyUid = ago == 0 ? BtcVaultKeys.NewKeyUid(replaced) : $"{BtcVaultKeys.NextKeyHex(replaced)}:{TimeUtil.GetTime() - ago}123456";
            var list = participants.ToList();
            var secrets = list.Select(_ => new NBitcoin.Key().ToBytes()).ToList();
            var terms = secrets.Select(b => { NBitcoin.Secp256k1.ECPrivKey.TryCreate(b, out var k); return k!.CreatePubKey(); }).ToList();
            Assert.True(NBitcoin.Secp256k1.ECPubKey.TryCombine(NBitcoin.Secp256k1.Context.Instance, terms, out var sum));
            var groupKey = Convert.ToHexString(sum!.ToBytes(true)[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            var canonical = FrostDkgAttestation.Canonical(list.Select(p => p.Address));
            var keyPackageHash = FrostDkgAttestation.KeyPackageHash("pkp|" + keyUid);
            var message = FrostDkgAttestation.Message(keyUid, groupKey, address, leader, threshold, canonical, vault, keyPackageHash);
            var round1 = possession
                ? list.Select((p, i) => (p.Address, Proof: FrostDkgAttestation.SignPossession(
                        Newtonsoft.Json.JsonConvert.SerializeObject(new { coefficients = new[] { Convert.ToHexString(secrets[i]).ToLowerInvariant() } }), possessionUid ?? keyUid, leader, groupKey)!))
                    .ToDictionary(x => x.Address, x => x.Proof, StringComparer.Ordinal)
                : null;
            return (keyUid, FrostDkgAttestation.BuildProof(keyUid, groupKey, address, leader, threshold, canonical,
                list.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, p.Key, p.Pub) }),
                keyPackageHash, round1));
        }

        /// <summary>
        /// The proof of a moved vault's new key, read while this node was out of memory for a moment, was taken for none: the vault kept its old
        /// key on this node alone, and the block counted as applied in full.
        /// </summary>
        [Fact]
        public async Task AMovedKeysProof_ReadWithoutMemory_DoesNotCountAsAppliedInFull()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                await Mine(MoveBy(Minter, vault));
                var made = S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address);
                var rekey = RekeyTx(vault, made.Proof);
                Assert.True((await Verify(rekey, Tip + 1)).Ok);

                var block = new VfxBlock { Height = Tip + 1, Hash = "short", StateRoot = "short", Timestamp = TimeUtil.GetTime(), Transactions = new List<VfxTx> { rekey } };
                var applied = true;
                Assert.True(await RawSendWaitingOverspendTests.OutOfMemoryIn(nameof(FrostDkgAttestation.ParseProof), async () => applied = await StateData.UpdateTreis(block)) > 0);

                Assert.NotEqual(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                Assert.False(applied);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary><see cref="CeremonyFor"/> for the vault's key now.</summary>
        private static (string KeyUid, string Proof) S3C(string vault, IEnumerable<V> participants, int threshold, string leader, bool possession = true, string? possessionUid = null, long ago = 0) =>
            CeremonyFor(BtcAttestStore.ScriptRowForVault(vault)!, vault, participants, threshold, leader, possession, possessionUid, ago);

        private static List<string> SweepsFrom(string vault, string scriptHex) =>
            new[] { VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned }.SelectMany(st => BtcAttestStore.WithdrawalsOf(vault, st))
                .Where(w => w.IsSweep && w.SweepFromScriptHex == scriptHex).Select(w => w.Ref).ToList();

        /// <summary>
        /// The move takes effect at exactly its height; the coins under the old key are swept to the new one; a replay of the
        /// same blocks from nothing ends in the same keys and sweep; and an open move is given a new set when one it named goes.
        /// </summary>
        [Fact]
        public async Task AMove_IsRecordedFromItsHeight_SweepsTheOldKey_ReplaysTheSame_AndTakesANewSet()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                var before = BtcAttestStore.ScriptRowForVault(vault)!;
                await Deposit(NBitcoin.Script.FromHex(before.ScriptHex), 400_000);

                Globals.S3CVaultMoveHeight = Tip + 2;
                var move = MoveBy(Minter, vault);
                Assert.False((await Verify(move, Tip + 1)).Ok);                           // the block before the height
                var (ok, why) = await Verify(move, Tip + 2);                              // the height itself
                Assert.True(ok, why);
                await Apply(Tip + 1);
                await Apply(Tip + 1, move);
                var dueAt = BtcAttestStore.ScriptRowForVault(vault)!.RekeyDueSinceVfxHeight;

                // One it named went away: a new request names another set; the key stays due from when it fell due.
                var again = MoveBy(Minter, vault, _otherPool.Select(p => p.Address));
                (ok, why) = await Verify(again, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, again);
                var open = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal(dueAt, open.RekeyDueSinceVfxHeight);
                Assert.Equal(_otherPool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal), open.MoveTo);
                var threshold = FrostDkgAttestation.RekeyThreshold(3);
                await Refused(RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address).Proof), "exactly the S3C validators its owner's move request names");

                var rekey = RekeyTx(vault, S3C(vault, _otherPool, threshold, Minter.Address).Proof);
                (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);
                Assert.NotEmpty(SweepsFrom(vault, before.ScriptHex));                    // the old key's coins go to the new key

                string Keys() => JsonConvert.SerializeObject(BtcAttestStore.ScriptRowsForVault(vault).OrderBy(k => k.ScriptHex, StringComparer.Ordinal)
                    .Select(k => new { k.ScriptHex, k.Generation, k.RetiredAtVfxHeight, k.MoveRequestedAtVfxHeight, k.MoveTo, k.MovedToBefore, k.EligibleWhenDue, k.Holders, k.KeyUID }));
                var live = (Keys(), string.Join(",", SweepsFrom(vault, before.ScriptHex)));

                // A snapshot's copy of the rows, put back over wiped state: the same keys, eligibility and sweep.
                await StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = StateSnapshotService.GetSlots().Single(x => x.Height == Tip);
                VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Assert.True(live == (Keys(), string.Join(",", SweepsFrom(vault, before.ScriptHex))), "after a snapshot restore");

                var blocks = AppliedBlocks.ToList();
                VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                SeedAccounts();
                foreach (var v in _pool.Concat(_otherPool).Concat(_bigPool))
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
                StateWriteContext.Clear();
                Globals.LastBlock = new VfxBlock { Height = H1 - 2 };
                foreach (var block in blocks)
                {
                    Assert.True(await StateData.UpdateTreis(block), $"block {block.Height} did not apply on replay");
                    Globals.LastBlock = block;
                }
                string AllRows() => string.Join(" | ", Enum.GetValues<VaultWithdrawalState>().SelectMany(st => BtcAttestStore.WithdrawalsOf(vault, st)).Select(w => $"{w.Ref}:{w.State}:{w.IsSweep}"));
                Assert.True(live == (Keys(), string.Join(",", SweepsFrom(vault, before.ScriptHex))), "after replay: " + AllRows() + " / coins: " + BtcAttestStore.Total(vault).HeldSats);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// A move's key made on another branch (deposits may be paid to it there) is recorded like a public vault's sibling:
        /// retired, its coins swept to the current key, under the same rule (the set its owner named for that move).
        /// </summary>
        [Fact]
        public async Task AMovesKeyMadeOnAnotherBranch_IsRecordedRetired_ForTheSetItsOwnerNamed()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.SiblingKeyHeight = 1;
                Globals.ReplacedKeyCoinsHeight = 1; // a key from another branch is judged against the set saved for the move
                // The key fell due by its holders' health first, with the public set of the day saved on it.
                var dueFirst = BtcAttestStore.ScriptRowForVault(vault)!;
                dueFirst.RekeyDueSinceVfxHeight = Tip;
                dueFirst.EligibleWhenDue = Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                BtcAttestStore.SaveScript(dueFirst);
                await Apply(Tip + 1, MoveBy(Minter, vault, _otherPool.Select(p => p.Address)));
                // The public set saved when it fell due is replaced by the S3C validators eligible as the move was named.
                var saved = BtcAttestStore.ScriptRowForVault(vault)!.EligibleWhenDue!;
                Assert.Superset(new HashSet<string>(_otherPool.Concat(_pool).Select(p => p.Address)), new HashSet<string>(saved.Intersect(_otherPool.Concat(_pool).Select(p => p.Address))));
                Assert.DoesNotContain(Signers[0].Address, saved);
                Assert.Contains(_otherPool[0].Address, saved);
                // The owner replaces the set with another before any key is made: the first set stays authorised for a key
                // it made on another branch, the second is the only one for this branch's next key.
                await Apply(Tip + 1, MoveBy(Minter, vault));
                Assert.Equal(new[] { $"{Minter.Address}|" + string.Join(",", FrostDkgAttestation.Canonical(_otherPool.Select(p => p.Address))) }, BtcAttestStore.ScriptRowForVault(vault)!.MovedToBefore);
                var moved = BtcAttestStore.ScriptRowForVault(vault)!;
                var threshold = FrostDkgAttestation.RekeyThreshold(3);
                await Apply(Tip + 1, RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address).Proof));
                var replacedKey = BtcAttestStore.ScriptRow(moved.ScriptHex)!;
                Assert.True(replacedKey.RetiredAtVfxHeight > 0);

                await Refused(RekeyTx(vault, CeremonyFor(replacedKey, vault, _bigPool.Take(3), threshold, Minter.Address).Proof), "exactly the S3C validators its owner's move request names");
                // Made on the other branch by the set named first and replaced since: still recorded, its coins swept.
                var other = RekeyTx(vault, CeremonyFor(replacedKey, vault, _otherPool, threshold, Minter.Address).Proof);
                var (ok, why) = await Verify(other, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, other);
                var sibling = Assert.Single(BtcAttestStore.ScriptRowsForVault(vault), k => k.SiblingOfScriptHex == replacedKey.ScriptHex);
                Assert.True(sibling.RetiredAtVfxHeight > 0);
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = prior; }
        }

        /// <summary>An S3C vault whose owner named <see cref="_otherPool"/> first, then <see cref="_pool"/> (the move still open).</summary>
        private async Task<string> MoveNamedTwice()
        {
            var vault = await S3CVaultAndANewPool();
            Globals.S3CVaultMoveHeight = Tip + 1;
            Globals.SiblingKeyHeight = 1;
            Globals.ReplacedKeyCoinsHeight = 1;
            await Apply(Tip + 1, MoveBy(Minter, vault, _otherPool.Select(p => p.Address)));
            await Apply(Tip + 1, MoveBy(Minter, vault));
            return vault;
        }

        /// <summary>
        /// A key made on another branch by a set the vault's earlier owner named is recorded after the vault changes hands,
        /// naming that owner (what is paid to it is swept to the vault's current key, its new owner's); naming another owner,
        /// one that never named the set, it is refused.
        /// </summary>
        [Fact]
        public async Task AMovesKeyFromAnotherBranch_IsRecordedAfterTheVaultChangesHands_NamingTheOwnerThatNamedItsSet()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            try
            {
                var vault = await MoveNamedTwice();
                var moved = BtcAttestStore.ScriptRowForVault(vault)!;
                var threshold = FrostDkgAttestation.RekeyThreshold(3);
                await Apply(Tip + 1, RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address).Proof));   // the set named last finishes it
                var replacedKey = BtcAttestStore.ScriptRow(moved.ScriptHex)!;
                Assert.True(replacedKey.RetiredAtVfxHeight > 0);

                var newOwner = Signers[1];
                var state = SmartContractStateTrei.GetSmartContractState(vault)!;
                state.OwnerAddress = newOwner.Address;                                                       // the vault changes hands
                SmartContractStateTrei.GetSCST().Update(state);

                await Refused(RekeyTx(vault, CeremonyFor(replacedKey, vault, _otherPool, threshold, newOwner.Address).Proof), "names the owner that named its set");
                var other = RekeyTx(vault, CeremonyFor(replacedKey, vault, _otherPool, threshold, Minter.Address).Proof);
                var (ok, why) = await Verify(other, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, other);
                var sibling = Assert.Single(BtcAttestStore.ScriptRowsForVault(vault), k => k.SiblingOfScriptHex == replacedKey.ScriptHex);
                Assert.True(sibling.RetiredAtVfxHeight > 0);
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = prior; }
        }

        /// <summary>
        /// Each set named for a move has its own room for keys from other branches: a set the owner replaced fills only its
        /// own, and a key the set named last made on another branch is still recorded after it.
        /// </summary>
        [Fact]
        public async Task AReplacedSetFillsOnlyItsOwnRoomForKeysFromOtherBranches()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            try
            {
                var vault = await MoveNamedTwice();
                var moved = BtcAttestStore.ScriptRowForVault(vault)!;
                var threshold = FrostDkgAttestation.RekeyThreshold(3);
                await Apply(Tip + 1, RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address).Proof));
                var replacedKey = BtcAttestStore.ScriptRow(moved.ScriptHex)!;

                for (var i = 0; i < BtcVaultKeys.MaxSiblingsPerKey; i++)
                    await Apply(Tip + 1, RekeyTx(vault, CeremonyFor(replacedKey, vault, _otherPool, threshold, Minter.Address).Proof));
                await Refused(RekeyTx(vault, CeremonyFor(replacedKey, vault, _otherPool, threshold, Minter.Address).Proof), "by this set");

                var last = RekeyTx(vault, CeremonyFor(replacedKey, vault, _pool, threshold, Minter.Address).Proof);
                var (ok, why) = await Verify(last, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, last);
                Assert.Equal(BtcVaultKeys.MaxSiblingsPerKey + 1, BtcAttestStore.ScriptRowsForVault(vault).Count(k => k.SiblingOfScriptHex == replacedKey.ScriptHex));
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = prior; }
        }

        /// <summary>
        /// A held re-key whose key a set named before the last made waits for its move past the usual hold (the chain takes it
        /// only once the key it replaces is retired), and is recorded once the set named last finishes the move.
        /// </summary>
        [Fact]
        public async Task AHeldKeyOfASetNamedBefore_WaitsForItsMove_PastTheUsualHold_AndIsRecordedOnceTheMoveFinishes()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight, Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                var vault = await MoveNamedTwice();
                var threshold = FrostDkgAttestation.RekeyThreshold(3);
                var earlier = RekeyTx(vault, S3C(vault, _otherPool, threshold, Minter.Address).Proof);   // made by the set named first
                Assert.True(BtcRekey.TryParse(earlier.Data, out var parsed, out _));
                Assert.True(BtcVaultKeys.HeldForItsMove(parsed!));
                Assert.False(BtcVaultKeys.HeldForItsMove(BtcRekey.TryParse(RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address).Proof).Data, out var lastSet, out _) ? lastSet! : parsed!));

                Globals.ValidatorAddress = Signers[0].Address;
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                Assert.Equal(1, SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Hash = "removed", Transactions = new List<VfxTx> { earlier } } }));
                var carried = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
                var row = carried.FindAll().Single();
                row.HeldAt -= SignedRequestCarry.ReportAfterSeconds + 60;                                         // held longer than the usual hold
                carried.Update(row);

                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                Assert.Single(SignedRequestCarry.Held());                                                    // kept: its move is still open

                await Apply(Tip + 1, RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address).Proof));   // the set named last finishes it
                var put = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                var pooled = TransactionData.GetPool().FindOne(x => x.Hash == put);
                await Apply(Tip + 1, pooled);
                Assert.Contains(BtcAttestStore.ScriptRowsForVault(vault), k => k.SiblingOfScriptHex != null);
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally
            {
                (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight, Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                TransactionData.GetPool().DeleteAll();
                DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName).DeleteAll();
            }
        }

        /// <summary>A move request and a re-key of one vault never share a block: the first would change what the second was judged on.</summary>
        [Fact]
        public async Task AMoveRequestAndARekeyOfOneVault_DoNotShareABlock()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var again = MoveBy(Minter, vault, _otherPool.Select(p => p.Address));
                var rekey = RekeyTx(vault, S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(3), Minter.Address).Proof);

                var state = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(again, state).Ok);
                Assert.False(BtcAttestBlockRules.TryRegister(rekey, state).Ok);

                state = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(rekey, state).Ok);
                Assert.Equal(BtcAttestBlockRules.OneMoveReason, BtcAttestBlockRules.TryRegister(again, state).Reason);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// A move's few new holders must show they hold the key, as an S3C creation's must: a proof without the possession
        /// terms, or with terms signed for another key, is refused; the same ceremony with them is taken.
        /// </summary>
        [Fact]
        public async Task AMovesKey_IsTakenOnlyWithItsHoldersPossessionProofs()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var threshold = FrostDkgAttestation.RekeyThreshold(3);

                await Refused(RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address, possession: false).Proof), "proof that its participants hold the key");
                await Refused(RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address, possessionUid: vault).Proof), "no valid possession signature");
                var (ok, why) = await Verify(RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address).Proof), Tip + 1);
                Assert.True(ok, why);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// With five holders the public pair share and the re-key share differ: an S3C key signs at the re-key share, pair
        /// rule or not, and a move's ceremony asked at the pair share is refused by the chain.
        /// </summary>
        [Fact]
        public async Task AFiveHolderMove_SignsAtTheRekeyShare_NotThePairShare()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.VaultKeyPairHeight);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.VaultKeyPairHeight = 1;                                       // the public pair rule in force
                Assert.NotEqual(FrostDkgAttestation.RekeyThreshold(5), FrostDkgAttestation.PairThreshold(5));
                await Apply(Tip + 1, MoveBy(Minter, vault, _bigPool.Select(p => p.Address)));

                await Refused(RekeyTx(vault, S3C(vault, _bigPool, FrostDkgAttestation.PairThreshold(5), Minter.Address).Proof), "signs with");
                var (ok, why) = await Verify(RekeyTx(vault, S3C(vault, _bigPool, FrostDkgAttestation.RekeyThreshold(5), Minter.Address).Proof), Tip + 1);
                Assert.True(ok, why);
                // A participant joins the move's ceremony only at that share and only among exactly the set named.
                Assert.Null(BtcVaultKeys.RekeyCeremonyRefusal(vault, FrostDkgAttestation.RekeyThresholdPercent, _bigPool.Select(p => p.Address).ToList()));
                Assert.NotNull(BtcVaultKeys.RekeyCeremonyRefusal(vault, FrostDkgAttestation.PairThresholdPercent, _bigPool.Select(p => p.Address).ToList()));
                Assert.Contains("exactly the S3C validators its owner named", BtcVaultKeys.RekeyCeremonyRefusal(vault, FrostDkgAttestation.RekeyThresholdPercent, _bigPool.Take(4).Select(p => p.Address).ToList()));
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.VaultKeyPairHeight) = prior; }
        }

        /// <summary>
        /// A move's ceremony keeps a named validator that failed a recent ceremony (the chain takes the key only from the whole
        /// set), and an attempt that loses one ends the run with the move's reason instead of running again with fewer. Driven
        /// through the ceremony runner with the move's own participation rule.
        /// </summary>
        [Fact]
        public async Task AMovesCeremony_KeepsARememberedFailure_AndStopsRatherThanRunWithFewer()
        {
            var priorLibrary = Globals.FrostFFIAvailable;
            var named = _bigPool.Select(p => new VBTCValidator { ValidatorAddress = p.Address, IPAddress = "10.0.0.1" }).ToList();
            var seen = new List<List<string>>();
            try
            {
                Globals.FrostFFIAvailable = true;
                FrostMPCService.RecentDkgFailures[named[0].ValidatorAddress] = (TimeUtil.GetTime() + 600, "failed a ceremony before");
                FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
                {
                    seen.Add(participants.Select(p => p.ValidatorAddress).ToList());
                    var attempt = new FrostMPCService.DkgAttempt { Error = "one did not finish" };
                    attempt.Failed[participants[1].ValidatorAddress] = "did not finish the key ceremony";
                    return Task.FromResult(attempt);
                };

                var run = await FrostMPCService.CoordinateDKGCeremony("move-key", Minter.Address, named, FrostDkgAttestation.RekeyThresholdPercent,
                    participantShortfall: n => VBTCService.S3CMoveShortfall(named.Count, n), rekeyOf: "vault");

                Assert.Equal(named.Select(v => v.ValidatorAddress), Assert.Single(seen));     // all five, the remembered one too; one attempt
                Assert.Null(run.Result);
                Assert.Contains($"exactly the {named.Count} S3C validators", run.Error);
            }
            finally
            {
                Globals.FrostFFIAvailable = priorLibrary;
                FrostMPCService.AttemptRunnerForTests = null;
                FrostMPCService.RecentDkgFailures.Clear();
            }
        }

        /// <summary>
        /// An S3C vault's re-key or move request is judged against its owner before the block, and a change of that owner applied
        /// first in the block made an accepted re-key apply as refused, its key never recorded. The two do not share a block,
        /// whichever comes first: a Transfer() of the vault, a sale's completion, a reserve recovery or callback of its owner.
        /// A change of another contract's owner does; below the move height nothing changes.
        /// </summary>
        [Fact]
        public async Task AnS3CVaultsMoveOrReKeyAndAChangeOfItsOwner_DoNotShareABlock()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var rekey = RekeyTx(vault, S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(3), Minter.Address).Proof);
                var again = MoveBy(Minter, vault, _otherPool.Select(p => p.Address));
                VfxTx Call(TransactionType type, string data) => new() { TransactionType = type, FromAddress = Minter.Address, ToAddress = Signers[1].Address, Hash = Guid.NewGuid().ToString("N"), Data = data };
                var transfer = Call(TransactionType.NFT_TX, $"[{{\"Function\":\"Transfer()\",\"ContractUID\":\"{vault}\"}}]");
                var sale = Call(TransactionType.NFT_SALE, $"{{\"Function\":\"Sale_Complete()\",\"ContractUID\":\"{vault}\"}}");
                // A sale's start names the vault's next owner and locks it, which refuses its move and re-key from then.
                var saleStart = Call(TransactionType.NFT_SALE, $"{{\"Function\":\"Sale_Start()\",\"ContractUID\":\"{vault}\"}}");
                var manualSaleStart = Call(TransactionType.NFT_SALE, $"{{\"Function\":\"M_Sale_Start()\",\"ContractUID\":\"{vault}\"}}");
                var recover = Call(TransactionType.RESERVE, "{\"Function\":\"Recover()\",\"RecoveryAddress\":\"xR\",\"RecoverySigScript\":\"s\"}");
                var otherTransfer = Call(TransactionType.NFT_TX, "[{\"Function\":\"Transfer()\",\"ContractUID\":\"another-nft\"}]");

                foreach (var change in new[] { transfer, sale, saleStart, manualSaleStart, recover })
                    foreach (var moving in new[] { rekey, again })
                    {
                        var state = new BtcAttestBlockRules.State();
                        Assert.True(BtcAttestBlockRules.TryRegister(moving, state).Ok);
                        Assert.Equal(BtcAttestBlockRules.MoveAndOwnerChangeReason, BtcAttestBlockRules.TryRegister(change, state).Reason);
                        state = new BtcAttestBlockRules.State();
                        Assert.True(BtcAttestBlockRules.TryRegister(change, state).Ok);
                        Assert.Equal(BtcAttestBlockRules.MoveAndOwnerChangeReason, BtcAttestBlockRules.TryRegister(moving, state).Reason);
                    }
                var mixed = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(rekey, mixed).Ok);
                Assert.True(BtcAttestBlockRules.TryRegister(otherTransfer, mixed).Ok);             // another contract's owner

                // The producer keeps the first of them, as validation would.
                Assert.Single(VerifiedXCore.Data.TransactionData.ClosingPasses(new List<VfxTx> { rekey, transfer }));
                Assert.Single(VerifiedXCore.Data.TransactionData.ClosingPasses(new List<VfxTx> { saleStart, rekey }));

                Globals.S3CVaultMoveHeight = long.MaxValue;                                       // below the height: as before
                var before = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(rekey, before).Ok);
                Assert.True(BtcAttestBlockRules.TryRegister(transfer, before).Ok);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// A plain payment naming the vault in a Transfer() call in its Data changes no owner when applied, but it counted as a
        /// change of the vault's owner and held the owner's move (or the re-key) out of its block, every block it was sent in.
        /// From the height only a transaction whose functions block apply runs counts; a real Transfer() of the vault still does.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APlainPaymentNamingTheVault_HoldsNoMoveOutOfItsBlock_FromTheHeight(bool rule)
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.OwnerChangeTypesHeight);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.OwnerChangeTypesHeight = rule ? Tip + 1 : long.MaxValue;
                var move = MoveBy(Minter, vault);
                VfxTx Call(TransactionType type, string data) => new() { TransactionType = type, FromAddress = Signers[2].Address, ToAddress = Signers[1].Address, Hash = Guid.NewGuid().ToString("N"), Data = data };
                var payment = Call(TransactionType.TX, $"[{{\"Function\":\"Transfer()\",\"ContractUID\":\"{vault}\"}}]");
                var transfer = Call(TransactionType.NFT_TX, $"[{{\"Function\":\"Transfer()\",\"ContractUID\":\"{vault}\"}}]");

                var state = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(payment, state).Ok);
                Assert.Equal(rule, BtcAttestBlockRules.TryRegister(move, state).Ok);                          // held out below the height only
                Assert.Equal(rule ? 2 : 1, VerifiedXCore.Data.TransactionData.ClosingPasses(new List<VfxTx> { payment, move }).Count); // as the producer keeps them

                var real = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(transfer, real).Ok);
                Assert.Equal(BtcAttestBlockRules.MoveAndOwnerChangeReason, BtcAttestBlockRules.TryRegister(move, real).Reason); // a real change of owner still does
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.OwnerChangeTypesHeight) = prior; }
        }

        /// <summary>A block producer keeps one of a move request and a re-key of the same vault, as block validation does.</summary>
        [Fact]
        public async Task TheProducer_KeepsOneOfAMoveRequestAndARekeyOfOneVault()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var again = MoveBy(Minter, vault, _otherPool.Select(p => p.Address));
                var rekey = RekeyTx(vault, S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(3), Minter.Address).Proof);

                // Through the proposal's closing passes, as the producer runs them on its approved transactions.
                var kept = VerifiedXCore.Data.TransactionData.ClosingPasses(new List<VfxTx> { again, rekey });
                Assert.Single(kept);
                Assert.Single(VerifiedXCore.Data.TransactionData.ClosingPasses(new List<VfxTx> { rekey, again }));
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>A key whose reserve address has the xRBX prefix (not every key's does), as a reserve account's owner signs.</summary>
        private static V NewReserveKey()
        {
            while (true)
            {
                var key = new EllipticCurve.PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                var address = ReserveAccount.GetHumanAddress(pub);
                if (address.StartsWith("xRBX", StringComparison.Ordinal)) return new V(key, pub, address);
            }
        }

        /// <summary>
        /// A reserve's key does not move a vault the reserve holds: every other way out of a reserve-held vault waits out the
        /// reserve's delay and can be called back or recovered, and a move hands the vault's Bitcoin to a new key at once. No
        /// owner moves a vault, or finishes a move's re-key, while the vault is changing hands (on sale, in a delayed transfer,
        /// held for a recovery's handover). Refused at the block's height and at apply; once the change is called back the
        /// move goes on.
        /// </summary>
        [Fact]
        public async Task AMove_IsRefusedFromAReserve_AndAMoveOrItsRekey_WhileTheVaultChangesHands()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var reserve = NewReserveKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve.Address, Balance = 10M, Nonce = 0 });
                void Hands(string owner, string? nextOwner)
                {
                    var state = SmartContractStateTrei.GetSmartContractState(vault)!;
                    state.OwnerAddress = owner;
                    state.NextOwner = nextOwner;                                               // as a sale, delayed transfer or handover leaves it
                    state.IsLocked = nextOwner != null;
                    SmartContractStateTrei.GetSCST().Update(state);
                }

                // A reserve holding the vault (a Transfer() into it settled): no move, at the height or at apply.
                Hands(reserve.Address, null);
                var fromReserve = MoveBy(reserve, vault);
                await Refused(fromReserve, "A reserve account does not move a vault's key");
                await Apply(Tip + 1, fromReserve);
                Assert.False(BtcAttestStore.ScriptRowForVault(vault)!.MoveRequestedAtVfxHeight > 0);
                // Nor while a recovery hands it over (the reserve still its owner, the recovery address named, locked).
                Hands(reserve.Address, Signers[2].Address);
                await Refused(MoveBy(reserve, vault), "A reserve account does not move a vault's key");

                // Its owner's vault on sale: no move opens, at the height or at apply ...
                Hands(Minter.Address, Signers[1].Address);
                var onSale = MoveBy(Minter, vault);
                await Refused(onSale, "changing hands");
                await Apply(Tip + 1, onSale);
                Assert.False(BtcAttestStore.ScriptRowForVault(vault)!.MoveRequestedAtVfxHeight > 0);

                // ... and a move opened before the sale is not finished during it; its participants refuse the ceremony too.
                Hands(Minter.Address, null);
                await Apply(Tip + 1, MoveBy(Minter, vault));
                Hands(Minter.Address, Signers[1].Address);
                var rekey = RekeyTx(vault, S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address).Proof);
                await Refused(rekey, "changing hands");
                Assert.Contains("changing hands", BtcVaultKeys.RekeyCeremonyRefusal(vault, FrostDkgAttestation.RekeyThresholdPercent, _pool.Select(p => p.Address).ToList()));

                // The sale called back: the move goes on.
                Hands(Minter.Address, null);
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);
                Assert.Equal(_pool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal), BtcAttestStore.ScriptRowForVault(vault)!.Holders);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// A move one owner opened is not finished after the vault changes hands: the set it named could otherwise make the
        /// new owner's key, name the new owner in its proof (text its participants sign), and be swept to. The new owner
        /// opens its own move.
        /// </summary>
        [Fact]
        public async Task AMoveOpenedBeforeTheVaultChangedHands_IsNotFinishedForItsNewOwner()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                await Apply(Tip + 1, MoveBy(Minter, vault, _otherPool.Select(p => p.Address)));
                var newOwner = Signers[1];
                var state = SmartContractStateTrei.GetSmartContractState(vault)!;
                state.OwnerAddress = newOwner.Address;                                        // the vault changes hands
                SmartContractStateTrei.GetSCST().Update(state);
                var threshold = FrostDkgAttestation.RekeyThreshold(3);

                await Refused(RekeyTx(vault, S3C(vault, _otherPool, threshold, newOwner.Address).Proof), "opened by an earlier owner");
                // Its participants refuse such a ceremony too: a key it made would be refused.
                Assert.Contains("opened by an earlier owner", BtcVaultKeys.RekeyCeremonyRefusal(vault, FrostDkgAttestation.RekeyThresholdPercent, _otherPool.Select(p => p.Address).ToList()));
                var (ok, why) = await Verify(MoveBy(newOwner, vault), Tip + 1);              // its own move
                Assert.True(ok, why);
                await Apply(Tip + 1, MoveBy(newOwner, vault));
                Assert.Equal(newOwner.Address, BtcAttestStore.ScriptRowForVault(vault)!.MoveRequestedBy);
                (ok, why) = await Verify(RekeyTx(vault, S3C(vault, _pool, threshold, newOwner.Address).Proof), Tip + 1);
                Assert.True(ok, why);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// A move its owner opened stayed open while the vault changed hands, and came back once the vault returned to that
        /// owner: the set it named could then finish it, ahead of any new move in the block after. From the height the move is
        /// closed in the block the vault changes hands. The vault's key stays due, the set stays authorised for a key it made on
        /// another branch, and the owner opens its own move again. Through block apply.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AMoveIsClosedWhenTheVaultChangesHands_AndDoesNotComeBackWithIt_FromTheHeight(bool rule)
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.MoveClosedOnChangeOfHandsHeight);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.MoveClosedOnChangeOfHandsHeight = rule ? Tip + 1 : long.MaxValue;
                await Apply(Tip + 1, MoveBy(Minter, vault, _otherPool.Select(p => p.Address)));
                var other = Signers[1];
                var code = SmartContractStateTrei.GetSmartContractState(vault)!.ContractData;    // a transfer carries the vault's code
                VfxTx HandOver(V from, string to) => SignedBy(from, to, TransactionType.TKNZ_TX, new[] { new { Function = "Transfer()", ContractUID = vault, ToAddress = to, Data = code, MD5List = "NA" } });
                await Apply(Tip + 1, HandOver(Minter, other.Address));
                Assert.Equal(other.Address, SmartContractStateTrei.GetSmartContractState(vault)!.OwnerAddress);
                await Apply(Tip + 1, HandOver(other, Minter.Address));
                Assert.Equal(Minter.Address, SmartContractStateTrei.GetSmartContractState(vault)!.OwnerAddress);   // back with its opener

                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.True(key.MoveRequestedAtVfxHeight > 0);                                    // the key stays due either way
                var threshold = FrostDkgAttestation.RekeyThreshold(3);
                var (ok, why) = await Verify(RekeyTx(vault, S3C(vault, _otherPool, threshold, Minter.Address).Proof), Tip + 1);
                Assert.Equal(!rule, ok);                                                          // the old set finishes it only below
                if (!rule) return;
                Assert.Null(key.MoveTo);
                Assert.Contains(key.MovedToBefore!, e => e.StartsWith(Minter.Address + "|", StringComparison.Ordinal));   // still named before

                await Apply(Tip + 1, MoveBy(Minter, vault));                                     // its owner opens its own
                (ok, why) = await Verify(RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address).Proof), Tip + 1);
                Assert.True(ok, why);
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.MoveClosedOnChangeOfHandsHeight) = prior; }
        }

        /// <summary>
        /// A vault handed to a reserve before the height, with its move still open, and handed back to the move's opener by the
        /// reserve's delayed transfer after it: the move is closed as the transfer settles (after its block's transactions),
        /// so the set it named does not finish it. Through the reserve's own settlement.
        /// </summary>
        [Fact]
        public async Task AMoveIsClosedWhenAReservesDelayedTransferHandsTheVaultBack()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.MoveClosedOnChangeOfHandsHeight);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.MoveClosedOnChangeOfHandsHeight = long.MaxValue;
                await Apply(Tip + 1, MoveBy(Minter, vault, _otherPool.Select(p => p.Address)));
                var reserve = NewReserveKey();
                var state = SmartContractStateTrei.GetSmartContractState(vault)!;
                state.OwnerAddress = reserve.Address;                                           // handed to the reserve before the height
                state.NextOwner = Minter.Address;                                               // and sent back, delayed
                state.IsLocked = true;
                SmartContractStateTrei.GetSCST().Update(state);
                Assert.NotNull(BtcAttestStore.ScriptRowForVault(vault)!.MoveTo);               // still open

                Globals.MoveClosedOnChangeOfHandsHeight = Tip;
                var row = new ReserveTransactions
                {
                    Id = Guid.NewGuid(), Hash = "rtx" + Guid.NewGuid().ToString("N"), FromAddress = reserve.Address, ToAddress = Minter.Address,
                    TransactionType = TransactionType.NFT_TX, ConfirmTimestamp = 1, Timestamp = 1, Height = Tip, Signature = "",
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = vault, ToAddress = Minter.Address } }),
                    ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                };
                ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(row);
                await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { row }, Globals.LastBlock);
                Assert.Equal(Minter.Address, SmartContractStateTrei.GetSmartContractState(vault)!.OwnerAddress);

                Assert.Null(BtcAttestStore.ScriptRowForVault(vault)!.MoveTo);                   // closed as it settled
                var (ok, _) = await Verify(RekeyTx(vault, S3C(vault, _otherPool, FrostDkgAttestation.RekeyThreshold(3), Minter.Address).Proof), Tip + 1);
                Assert.False(ok);
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.MoveClosedOnChangeOfHandsHeight) = prior; }
        }

        /// <summary>
        /// A replacement is never refused (a move is never stuck on a set that has gone), the most recent earlier sets are kept
        /// up to their bound, and a set named before may be named again.
        /// </summary>
        [Fact]
        public async Task AnOpenMove_TakesEveryReplacement_KeepingTheMostRecentEarlierSets()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var all = _pool.Concat(_otherPool).Concat(_bigPool).Select(v => v.Address).ToList();
                var sets = Enumerable.Range(0, all.Count).SelectMany(i => Enumerable.Range(i + 1, all.Count - i - 1).Select(j => new[] { all[i], all[j], all[(j + 1) % all.Count] }))
                    .Select(set => FrostDkgAttestation.Canonical(set)).Where(set => set.Count == 3).Select(set => string.Join(",", set)).Distinct().Take(BtcVaultKeys.MaxMoveSetsKept + 3)
                    .Select(set => set.Split(',')).ToList();
                foreach (var set in sets)
                {
                    var move = MoveBy(Minter, vault, set);
                    var (ok, why) = await Verify(move, Tip + 1);
                    Assert.True(ok, why);
                    await Apply(Tip + 1, move);
                }
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal(BtcVaultKeys.MaxMoveSetsKept, key.MovedToBefore!.Count);
                Assert.Equal($"{Minter.Address}|" + string.Join(",", sets[^2]), key.MovedToBefore.Last());       // the most recent earlier set last, with who named it
                Assert.DoesNotContain($"{Minter.Address}|" + string.Join(",", sets[0]), key.MovedToBefore);     // the oldest given up
                // Naming an earlier set again is taken.
                var (again, againWhy) = await Verify(MoveBy(Minter, vault, sets[^3]), Tip + 1);
                Assert.True(again, againWhy);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>An S3C key's keys from other branches stay within the per-key cap: a set named once cannot add rows for good.</summary>
        [Fact]
        public async Task AnS3CKeysKeysFromOtherBranches_StayWithinTheCap()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.SiblingKeyHeight = 1;
                Globals.ReplacedKeyCoinsHeight = 1;                                          // uncapped for a public key
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var moved = BtcAttestStore.ScriptRowForVault(vault)!;
                var threshold = FrostDkgAttestation.RekeyThreshold(3);
                await Apply(Tip + 1, RekeyTx(vault, S3C(vault, _pool, threshold, Minter.Address).Proof));
                var replacedKey = BtcAttestStore.ScriptRow(moved.ScriptHex)!;
                for (var i = 0; i < BtcVaultKeys.MaxSiblingsPerKey; i++)
                    await Apply(Tip + 1, RekeyTx(vault, CeremonyFor(replacedKey, vault, _pool, threshold, Minter.Address).Proof));
                Assert.Equal(BtcVaultKeys.MaxSiblingsPerKey, BtcAttestStore.ScriptRowsForVault(vault).Count(k => k.SiblingOfScriptHex == replacedKey.ScriptHex));

                await Refused(RekeyTx(vault, CeremonyFor(replacedKey, vault, _pool, threshold, Minter.Address).Proof), "keys made on other branches");
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = prior; }
        }

        [Fact]
        public async Task AnS3CVaultWithAPinnedWithdrawal_IsNotMoved()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var pinned = new VaultWithdrawalRow
                {
                    Ref = BtcWithdrawals.RefOf("pinned-request", vault), SmartContractUID = vault, RequestHash = "pinned-request", Requester = Minter.Address,
                    AmountSats = 10_000, State = VaultWithdrawalState.Pinned,
                };
                BtcAttestStore.SaveWithdrawal(pinned);

                await Refused(MoveBy(Minter, vault), "A vault with a pinned withdrawal is not moved");

                // Also when it was fixed before the block and its fee is raised in it; only one first fixed in the block does not count.
                void PinnedAt(params long[] blocks)
                {
                    pinned.Pins = blocks.Select((at, i) => new VaultPin { Txid = $"{i:x64}", Inputs = new List<string> { "coin:0" }, FeeRate = 10, PinnedAtVfxHeight = at }).ToList();
                    BtcAttestStore.SaveWithdrawal(pinned);
                }
                PinnedAt(Tip, Tip + 1);
                await Refused(MoveBy(Minter, vault), "A vault with a pinned withdrawal is not moved");
                PinnedAt(Tip + 1, Tip + 1);
                Assert.Null(BtcVaultKeys.MoveRequestRefusal(MoveBy(Minter, vault), Tip + 1));
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// A move judged against the state before its block, and a waiting withdrawal that a Bitcoin report earlier in the same
        /// block pins (it brings the coins the withdrawal waited for): the move still opens at its apply, as it would have with
        /// the pin a block later. A withdrawal pinned before the block still refuses it.
        /// </summary>
        [Fact]
        public async Task AMoveInTheBlockWhoseReportPinsAWaitingWithdrawal_StillOpens_AndAPinBeforeTheBlockRefusesTheNext()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
                Assert.True(BtcCanonicalWithdrawal.TryDestinationScript(BtcDest, out var destination));
                var reference = BtcWithdrawals.RefOf("waiting-request", vault);
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = reference, SmartContractUID = vault, RequestHash = "waiting-request", Requester = Minter.Address,
                    AmountSats = 50_000, FeeRate = 10, RequestVfxHeight = Tip, State = VaultWithdrawalState.Waiting, DestinationScriptHex = destination,
                });

                Globals.S3CVaultMoveHeight = Tip + 1;
                var move = MoveBy(Minter, vault);
                var bitcoinHeight = _btc.Mine(Pay(script, 200_000));
                _btc.MineEmpty(BtcAttestRules.Depth);
                var meta = BtcAttestStore.GetMeta()!;
                var report = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight,
                    _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth), BtcAttestRules.EpochOf(Tip + 1))));
                foreach (var tx in new[] { report, move })
                {
                    var (ok, why) = await Verify(tx, Tip + 1);
                    Assert.True(ok, why);
                }
                var at = Tip + 1;
                await Apply(at, report, move);

                var pinned = BtcAttestStore.Withdrawal(reference)!;
                Assert.Equal(VaultWithdrawalState.Pinned, pinned.State);                  // pinned by the report, before the move
                Assert.Equal(at, pinned.Pins.Min(p => p.PinnedAtVfxHeight));
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal(at, key.MoveRequestedAtVfxHeight);                          // and the move opened
                Assert.Equal(_pool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal), key.MoveTo);

                // From the next block the withdrawal is pinned before it: another move request is refused.
                await Refused(MoveBy(Minter, vault, _otherPool.Select(p => p.Address)), "A vault with a pinned withdrawal is not moved");
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        [Fact]
        public async Task ParticipantsOfAnS3CVaultsMove_AreS3COnly_AndItsLeaderIsItsOwner()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var eligible = VBTCValidatorRegistry.GetActiveValidatorsAt(Tip);
                Assert.Null(FrostDkgAttestation.ParticipantClassRefusal(eligible, _pool.Select(p => p.Address).ToList(), rekey: true, s3cVault: true));
                Assert.Contains("is not an S3C validator", FrostDkgAttestation.ParticipantClassRefusal(eligible, Signers.Select(s => s.Address).ToList(), rekey: true, s3cVault: true));
                Assert.Null(BtcVaultKeys.MoveLeaderRefusal(vault, Minter.Address, leaderSignedStart: true));
                Assert.Contains("its owner leads", BtcVaultKeys.MoveLeaderRefusal(vault, Signers[0].Address, leaderSignedStart: true));
                Assert.Contains("its owner leads", BtcVaultKeys.MoveLeaderRefusal(vault, Minter.Address, leaderSignedStart: false));
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }
    }
}
