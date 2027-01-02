using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// One chain, reached by a node that applied its blocks as they came, by one that rebuilt its state from the first block
    /// (BlockRollbackUtility.ResetTreis, at startup, before its last block is loaded), and by one that restored a snapshot slot
    /// and replayed the blocks above it (SnapshotRestoreUtility.TryRestoreAsync): the same rows of the committed collections,
    /// with the same write heights where every block was replayed, and the same commitment at every checkpoint, there and in the
    /// blocks that follow. The chain has three delayed sends of a reserve account, a payment, a contract's transfer and a vBTC
    /// transfer, that fall due between two checkpoints. Checkpoints every
    /// 5 blocks, the set hash and its folds from 105, with a budget so small that folds stop inside heights.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class CheckpointRebuildRouteTests : MembershipChainTestBase
    {
        private const long FirstGate = 102, Fold = 105, SentAt = 107, DueAt = 112;
        private const long Hour = 3_600, Day = 24 * Hour;

        private readonly (long Vote, long Epoch, long Defaults, long Format, long Acc, long Fold) _prior =
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight);
        private readonly (int Fold, int ReadAgain) _priorBudgets = (CheckpointAccumulator.FoldBudget, CheckpointAccumulator.ReadAgainBudget);
        private readonly long _began = TimeUtil.GetTime() - 3 * Day;
        private readonly V _reserve = NewReserveKey();
        private readonly V _receiver = NewKey();
        /// <summary>A contract the reserve account owns, and one in which it holds vBTC.</summary>
        private const string Owned = "0fa1c9d2e4b84f55a5f0a4b1c2d3e4f5:1700000001", HeldIn = "1fa1c9d2e4b84f55a5f0a4b1c2d3e4f5:1700000002";
        private readonly Dictionary<string, long> _nonces = new();
        /// <summary>Accounts written by hand beside the fixture's, as the chain started from them.</summary>
        private readonly List<AccountStateTrei> _more = new();

        public override void Dispose()
        {
            SnapshotRestoreUtility.ClearStateDestroyed();
            StateData.ApplyStepForTests = null;
            StateData.SettleRowForTests = null;
            BlockApplyRecord.BeforeStepForTests = null;
            BlockRollbackUtility.StateWipedForTests = null;
            StateWriteContext.UnstampedWriteForTests = null;
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = _prior;
            (CheckpointAccumulator.FoldBudget, CheckpointAccumulator.ReadAgainBudget) = _priorBudgets;
            base.Dispose();
        }

        private static V NewReserveKey()
        {
            while (true)
            {
                var key = NewKey();
                var address = ReserveAccount.GetHumanAddress(key.Pub);
                if (address.StartsWith("xRBX", StringComparison.Ordinal)) return key with { Address = address };
            }
        }

        // ── The chain ─────────────────────────────────────────────────────────────────────────────

        /// <summary>Ten seconds a block, and a day more from the block at which the reserve payment is due.</summary>
        private long TimeOf(long height) => _began + 10 * (height - H1) + (height >= _dueAt ? Day + Hour : 0);
        private long _dueAt = DueAt;

        private VfxTx Signed(V from, string to, decimal amount, long at, long? unlock = null, TransactionType type = TransactionType.TX, object? data = null)
        {
            var nonce = _nonces[from.Address] = _nonces.TryGetValue(from.Address, out var last) ? last + 1 : 0;
            var tx = new VfxTx
            {
                Timestamp = TimeOf(at), FromAddress = from.Address, ToAddress = to, Amount = amount, Fee = 0, Nonce = nonce,
                TransactionType = type, UnlockTime = unlock, Data = data == null ? null : JsonConvert.SerializeObject(data),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        private VfxBlock Made(params VfxTx[] txs)
        {
            var block = NextBlock(null, null, txs);
            block.Timestamp = TimeOf(block.Height);
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);
            return block;
        }

        /// <summary>The rows this fixture writes by hand, written again after a wipe with the write height they had.</summary>
        private void SeedAgain()
        {
            using var stamping = StateWriteContext.WritingAt(H1 - 1);
            SeedAccounts();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = Vault, ContractData = VbtcTestContracts.VbtcV2ContractData, MinterAddress = Minter.Address, OwnerAddress = Minter.Address });
            foreach (var caster in Casters)
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = caster.Address, Balance = 10M, Nonce = 0 });
            SeedMore();
        }

        private void SeedMore()
        {
            foreach (var row in _more)
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = row.Key, Balance = row.Balance, LockedBalance = row.LockedBalance, Nonce = row.Nonce, RecoveryAccount = row.RecoveryAccount });
            foreach (var row in _moreContracts)
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = row.SmartContractUID, ContractData = row.ContractData, MinterAddress = row.MinterAddress, OwnerAddress = row.OwnerAddress });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = Owned, ContractData = VbtcTestContracts.VbtcV2ContractData, MinterAddress = _reserve.Address, OwnerAddress = _reserve.Address });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = HeldIn, ContractData = VbtcTestContracts.VbtcV2ContractData, MinterAddress = Minter.Address, OwnerAddress = Minter.Address,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = _reserve.Address, Amount = 5M } },
            });
        }

        /// <summary>The chain up to block 101, every block of it stored and applied, then the gates.</summary>
        private async Task StartTheChain(params AccountStateTrei[] more)
        {
            _more.Add(new AccountStateTrei { Key = _reserve.Address, Balance = 1_000M, RecoveryAccount = Casters[4].Address });
            _more.AddRange(more);
            using (StateWriteContext.WritingAt(H1 - 1)) SeedMore();
            // The blocks the fixture stored without applying them: a rebuild applies every stored block.
            foreach (var stored in BlockchainData.GetBlocks().FindAll().OrderBy(b => b.Height).ToList())
                Assert.True(await StateData.UpdateTreis(stored));
            await Start();
            Globals.LastBlock.Timestamp = TimeOf(H1);
            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(Made()), false), Refusals(DateTime.UtcNow.AddMinutes(-1)));
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = (FirstGate, 5, 103, 104, Fold, Fold);
            // Folds that stop inside heights, and no kept element read again, which would take in a row they miss.
            (CheckpointAccumulator.FoldBudget, CheckpointAccumulator.ReadAgainBudget) = (2 * CheckpointAccumulator.RowUnit, 0);
            StateTreiStatusService.SetSynced(Tip);
        }

        /// <summary>Blocks through <paramref name="height"/>, each made, relayed and validated as a node takes it: payments to new accounts, and the reserve account's three sends.</summary>
        private async Task<List<VfxBlock>> BlocksThrough(long height)
        {
            var made = new List<VfxBlock>();
            while (Tip < height)
            {
                var h = Tip + 1;
                var txs = Enumerable.Range(0, 3).Select(i => Signed(Casters[(int)((h + i) % 4)], NewKey().Address, 0.1M, h)).ToList();
                if (h == SentAt)
                {
                    var (to, unlock) = (_receiver.Address, TimeOf(h) + Day);
                    txs.Add(Signed(_reserve, to, 50.0M, h, unlock));
                    txs.Add(Signed(_reserve, to, 0.0M, h, unlock, TransactionType.TKNZ_TX,
                        new[] { new { Function = "Transfer()", ContractUID = Owned, ToAddress = to, Data = VbtcTestContracts.VbtcV2ContractData, MD5List = "NA" } }));
                    txs.Add(Signed(_reserve, to, 0.0M, h, unlock, TransactionType.VBTC_V2_TRANSFER,
                        new { Function = "TransferVBTCV2()", ContractUID = HeldIn, FromAddress = _reserve.Address, ToAddress = to, Amount = 2.0M }));
                }
                made.Add(Made(txs.ToArray()));
                await Take(made[^1]);
            }
            return made;
        }

        private static string Refusals(DateTime since) =>
            string.Join("; ", BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since).Select(r => $"{r.Location} {r.Message}"));

        private static async Task Take(VfxBlock block)
        {
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), $"block {block.Height}: {Refusals(since)}");
        }

        // ── What a node holds ────────────────────────────────────────────────────────────────────

        /// <summary>Every row of the kept collections: its collection and key, what the commitment hashes of it, and its write height.</summary>
        private static List<(string Row, string Content, long Stamp)> Rows() => CheckpointAccumulator.KeptSources.SelectMany(s =>
        {
            var natural = CheckpointCommitment.NaturalKeyOf(s.Tag);
            var db = s.Db()!;
            var defaults = CheckpointCommitment.DefaultFields(s.Tag, db);
            return db.GetCollection(s.Coll).FindAll().Select(doc => ($"{s.Tag} {CheckpointCommitment.Canonical(doc[natural ?? "_id"])}",
                CheckpointCommitment.CanonicalRow(doc, natural != null, defaults, CheckpointCommitment.PathFieldsOf(s.Tag)), doc["LastModifiedHeight"].AsInt64));
        }).OrderBy(r => r.Item1, StringComparer.Ordinal).ThenBy(r => r.Item2, StringComparer.Ordinal).ToList();

        private static List<(string Row, string Content)> Contents(IEnumerable<(string Row, string Content, long Stamp)> rows) => rows.Select(r => (r.Row, r.Content)).ToList();

        private static void AssertSame<T>(IReadOnlyCollection<T> expected, IReadOnlyCollection<T> actual)
        {
            var differ = expected.Except(actual).Select(r => $"live only: {r}").Concat(actual.Except(expected).Select(r => $"here only: {r}")).ToList();
            Assert.True(differ.Count == 0, string.Join("\n", differ));
            Assert.Equal(expected.Count, actual.Count);
        }

        /// <summary>Every commitment stored for a checkpoint, with the place it stopped reading the kept elements again, below <paramref name="tip"/>.</summary>
        private static List<string> Commitments(long tip) => BtcAttestStore.Db!.GetCollection<CheckpointCommitmentRow>(CheckpointCommitment.Collection).FindAll()
            .Where(c => c.Height < tip).OrderBy(c => c.Height).Select(c => $"{c.Height} {c.Commitment} {c.Previous} {c.Rows} {(c.ReadAgainTo is { } to ? Convert.ToHexString(to) : "-")}").ToList();

        /// <summary>The blocks above <paramref name="height"/> go from the store: a node that has the chain only that far.</summary>
        private static void KeepBlocksThrough(long height) => BlockchainData.GetBlocks().DeleteManySafe(b => b.Height > height);

        /// <summary>
        /// A rebuild as an operator asks for it at startup, before the last block is loaded, and the startup steps after it that
        /// load the last block and build the kept value.
        /// </summary>
        private async Task RebuildAtStartup()
        {
            Globals.LastBlock = new VfxBlock { Height = -1 };
            Globals.MemBlocks.Clear();                                                              // a process just started
            BlockRollbackUtility.StateWipedForTests = SeedAgain;
            try { Assert.True(await BlockRollbackUtility.ResetTreis()); }
            finally { BlockRollbackUtility.StateWipedForTests = null; }
            StartupService.SetBlockHeight();
            StartupService.SetLastBlock();
            CheckpointAccumulator.BuildAtStart();
        }

        /// <summary>All three sends took effect, each written with the height of the block after the one that made it due.</summary>
        private void AssertSettled(List<(string Row, string Content, long Stamp)>? rows = null)
        {
            Assert.Equal(50M, StateData.GetSpecificAccountStateTrei(_receiver.Address)!.Balance);
            Assert.Equal(_receiver.Address, SmartContractStateTrei.GetSmartContractState(Owned)!.OwnerAddress);
            Assert.Equal(2M, VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(HeldIn)!, _receiver.Address));
            if (rows == null) return;
            foreach (var row in new[] { $"astate \"{_receiver.Address}\"", $"scstate \"{Owned}\"", $"scstate \"{HeldIn}\"" })
                Assert.Equal((row, _dueAt + 1), (row, rows.Single(r => r.Row == row).Stamp));
        }

        // ── Tests ────────────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, true, false)]
        [InlineData(false, true, true)]
        [InlineData(true, true, true)]
        public async Task AMissedSnapshotChangeRequiresReplayWhenInvalidationAlsoFails(bool settlement, bool invalidationFails, bool killedBeforeMark)
        {
            await StartTheChain();
            const string uid = "2fa1c9d2e4b84f55a5f0a4b1c2d3e4f5:1700000003";
            var owner = Casters[4];
            using (StateWriteContext.WritingAt(Tip))
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, MinterAddress = owner.Address, OwnerAddress = owner.Address,
                    ContractData = VbtcTestContracts.BuildContractData(uid, owner.Address, null),
                });
            await BlocksThrough(DueAt - 1);
            StateSnapshotService.StopRebuild();
            StateSnapshotService.ForgetRebuildForTests();
            StateSnapshotService.InvalidateAbove(-1);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            Assert.Equal(Tip, StateSnapshotService.PickVerifiedSlotForRestore(Tip)?.Height);

            // The same block on a healthy store supplies the live rows and the next commitment.
            var block = settlement ? Made() : Made(Signed(owner, owner.Address, 0, DueAt, type: TransactionType.NFT_BURN,
                data: new[] { new { Function = "Burn()", ContractUID = uid } }));
            await Take(block);
            if (!settlement) Assert.Null(SmartContractStateTrei.GetSmartContractState(uid));
            AssertSettled();
            var rows = Rows();
            var later = await BlocksThrough(117);
            var commitments = Commitments(Tip);
            Assert.Contains(commitments, c => c.StartsWith("115 ", StringComparison.Ordinal));
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(DueAt - 1));
            Assert.NotNull(SmartContractStateTrei.GetSmartContractState(uid));

            var table = settlement ? DbContext.RSRV_RESERVE_STATUS_CHANGES : DbContext.RSRV_STATE_TOMBSTONES;
            var (records, marks, stops) = (0, 0, 0);
            var refusing = false;
            DbContext.DB_Snapshot = WatchedStore.InPlaceOf(DbContext.DB_Snapshot, DbContext.RSRV_DB_SNAPSHOT, (method, name) =>
            {
                if (!refusing) return;
                if (method == "Insert" && name == table)
                {
                    records++;
                    throw new System.IO.IOException("The change could not be saved.");
                }
                if (invalidationFails && method == "Upsert" && name == DbContext.RSRV_SNAPSHOT_MANIFEST)
                {
                    marks++;
                    throw new System.IO.IOException("The slots could not be invalidated.");
                }
            });

            var (again, write) = (StateTreiStatusService.WriteAgainMs, StateTreiStatusService.BeforeMarkWriteForTests);
            using var copied = new System.Threading.ManualResetEventSlim();
            using var release = new System.Threading.ManualResetEventSlim();
            var copying = 0;
            try
            {
                StateSnapshotService.BackgroundCopyDoneForTests = slot =>
                {
                    copying = slot;
                    copied.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                };
                await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash, rebuildInBackground: true);
                Assert.True(copied.Wait(TimeSpan.FromSeconds(30)));
                StateTreiStatusService.WriteAgainMs = 300_000;
                StateTreiStatusService.BeforeMarkWriteForTests = status =>
                {
                    if (status.IncompleteApply != true) return;
                    stops++;
                    if (killedBeforeMark) throw new System.IO.IOException("The account store refused the stop.");
                };
                if (killedBeforeMark) Assert.True(await Settings.RecordStartAsync());
                refusing = true;
                await Take(block);
                refusing = false;
                Assert.True(records > 0);
                if (!invalidationFails)
                {
                    Assert.Equal(0, stops);
                    Assert.True(StateTreiStatusService.IsSynced());
                    Assert.False(StateSnapshotService.HasValidSlot());
                    return;
                }
                Assert.True(marks > 0);
                Assert.True(stops > 0);
                Assert.True(StateTreiStatusService.NeedsRepair());
                Assert.False(StateTreiStatusService.IsSynced());
                release.Set();
                await StateSnapshotService.RebuildCopy!.WaitAsync(TimeSpan.FromSeconds(30));
                await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash, rebuildInBackground: true);
                await StateSnapshotService.UpdateAnchorCycleAsync(Tip, Globals.LastBlock.Hash, SnapshotManifest.AnchorSlot100);
                Assert.All(StateSnapshotService.GetSlots(), slot => Assert.True(slot.Height < DueAt));
                Assert.NotEqual(SnapshotSlotStatus.Valid, SnapshotManifest.GetManifest()!.FindById(copying).Status);
            }
            finally
            {
                refusing = false;
                release.Set();
                StateSnapshotService.BackgroundCopyDoneForTests = null;
                StateSnapshotService.StopRebuild();
                StateSnapshotService.ForgetRebuildForTests();
                (StateTreiStatusService.WriteAgainMs, StateTreiStatusService.BeforeMarkWriteForTests) = (again, write);
            }

            ProbationWhileRunningTests.StartAgain(); // discard unwritten process state
            Assert.Equal(!killedBeforeMark, StateTreiStatusService.NeedsRepair());
            if (killedBeforeMark)
            {
                Assert.False(Settings.GetSettings()!.CorrectShutdown);
                // RunSettingChecks marks this before its 15-second startup wait.
                StateTreiStatusService.SetFailed("Improper shutdown");
            }
            Assert.False(StateTreiStatusService.IsSynced());
            var resyncing = Globals.IsResyncing;
            try
            {
                Globals.IsResyncing = true; // skip peer download
                await StartupService.DownloadBlocksOnStart();
            }
            finally { Globals.IsResyncing = resyncing; }
            Assert.True(StateTreiStatusService.IsSynced());
            if (!settlement) Assert.Null(SmartContractStateTrei.GetSmartContractState(uid));
            AssertSettled();
            var settled = ReserveTransactions.GetReserveTransactionsDb()!.FindAll().ToList();
            Assert.Equal(3, settled.Count);
            Assert.All(settled, row => Assert.Equal(ReserveTransactionStatus.Confirmed, row.ReserveTransactionStatus));
            AssertSame(rows, Rows());
            foreach (var next in later) await Take(next);
            Assert.Equal(commitments, Commitments(Tip));
        }

        [Fact]
        public async Task Settlement_TheCheckpointAfterTheTurnIncludesTheSameChangesOnReplay()
        {
            var prior = Globals.ReserveSettlementHeight;
            try
            {
                Globals.ReserveSettlementHeight = DueAt;
                await StartTheChain();
                await BlocksThrough(122);
                Assert.Equal(DueAt, WorldTrei.GetWorldTreiRecord().ReserveSettledAt);
                var (rows, commitments) = (Rows(), Commitments(Tip));
                AssertSettled(rows);
                Assert.Equal(new[] { "105", "110", "115", "120" }, commitments.Select(c => c.Split(' ')[0]));

                await RebuildAtStartup();
                AssertSame(rows, Rows());
                Assert.Equal(commitments, Commitments(Tip));
                Assert.Equal(DueAt, WorldTrei.GetWorldTreiRecord().ReserveSettledAt);
            }
            finally { Globals.ReserveSettlementHeight = prior; }
        }

        [Fact]
        public async Task ARebuildAtStartup_StampsEveryRowAsTheLiveNodeDid_AndGivesEveryCommitment()
        {
            await StartTheChain();
            var unstamped = StateWriteContext.UnstampedWrites;
            await BlocksThrough(122);
            var (rows, commitments) = (Rows(), Commitments(Tip));
            AssertSettled(rows);
            Assert.Equal(new[] { "105", "110", "115", "120" }, commitments.Select(c => c.Split(' ')[0]));
            var later = await BlocksThrough(127);
            var (rowsLater, commitmentsLater) = (Rows(), Commitments(Tip));
            Assert.Equal(unstamped, StateWriteContext.UnstampedWrites);

            KeepBlocksThrough(122);
            await RebuildAtStartup();

            Assert.Equal(122, Tip);
            AssertSame(rows, Rows());
            Assert.Equal(commitments, Commitments(Tip));
            foreach (var block in later) await Take(block);
            AssertSame(rowsLater, Rows());
            Assert.Equal(commitmentsLater, Commitments(Tip));
            Assert.Equal(unstamped, StateWriteContext.UnstampedWrites);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARestoreFromASlotBelowTheSettlement_StampsEveryRowAsTheLiveNodeDid_AndGivesEveryCommitment(bool rollback)
        {
            await StartTheChain();
            var unstamped = StateWriteContext.UnstampedWrites;
            await BlocksThrough(109);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            await BlocksThrough(122);
            var (rows, commitments) = (Rows(), Commitments(Tip));
            AssertSettled(rows);
            var later = await BlocksThrough(127);
            var (rowsLater, commitmentsLater) = (Rows(), Commitments(Tip));

            StateSnapshotService.InvalidateAbove(109);
            if (rollback)
            {
                Assert.NotNull(BlockRollbackUtility.WhyNotIncremental(later, 122));
                Assert.True(await BlockRollbackUtility.RollbackBlocksFast(later.Count));
            }
            else
            {
                Globals.LastBlock = new VfxBlock { Height = -1 };                                    // at startup
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(122));
            }

            Assert.Equal(122, Tip);
            AssertSettled(Rows());
            AssertSame(rows, Rows());
            Assert.Equal(commitments, Commitments(Tip));
            foreach (var block in later) await Take(block);
            AssertSame(rowsLater, Rows());
            Assert.Equal(commitmentsLater, Commitments(Tip));
            Assert.Equal(unstamped, StateWriteContext.UnstampedWrites);
        }

        /// <summary>
        /// Each block replayed, with the payments that fall due after it, writes its rows with its own height or the one above
        /// it: no lower one, which the checkpoints would read as an older block's.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NoWriteOfAReplayedBlock_IsStampedBelowIt(bool restore)
        {
            await StartTheChain();
            await BlocksThrough(109);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            await BlocksThrough(120);
            StateSnapshotService.InvalidateAbove(109);

            var below = new List<string>();
            var replayed = new List<long>();
            List<(string Row, string Content, long Stamp)>? before = null;
            long of = 0;
            void Look(long next)
            {
                var now = Rows();
                if (before != null)
                {
                    replayed.Add(of);
                    below.AddRange(now.Except(before).Where(r => r.Stamp < of).Select(r => $"block {of}: {r}"));
                }
                (before, of) = (now, next);
            }
            StateData.ApplyStepForTests = Look;
            try
            {
                if (restore)
                {
                    Globals.LastBlock = new VfxBlock { Height = -1 };
                    Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(120));
                }
                else await RebuildAtStartup();
                Look(0);                                                                             // the last block's
            }
            finally { StateData.ApplyStepForTests = null; }

            Assert.Contains(DueAt, replayed);
            Assert.Equal(120, replayed[^1]);
            Assert.True(below.Count == 0, string.Join("\n", below));
            AssertSettled();
        }

        // ── Keys that differ only in case ───────────────────────────────────────────────────────

        /// <summary>A block as it is applied, stored first, whose payments are not judged: the addresses here are of no key.</summary>
        private static async Task ApplyStored(VfxBlock block)
        {
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block), $"block {block.Height}");
            Globals.LastBlock = block;
        }

        private VfxBlock Paying(long height, params (string To, decimal Amount)[] payments) => new()
        {
            Height = height, Hash = $"paying{height}", PrevHash = Globals.LastBlock.Hash, Timestamp = TimeOf(height),
            Transactions = payments.Select(p => Signed(Casters[0], p.To, p.Amount, height)).ToList(),
        };

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task AnUnmarkedCreditNeedsItsHistoryBeforeEitherAccountIsChanged(bool existed, bool hasSlot)
        {
            var recipient = NewKey().Address;
            await StartTheChain(existed ? new[] { new AccountStateTrei { Key = recipient } } : Array.Empty<AccountStateTrei>());
            Globals.FinalityVoteHeight = long.MaxValue;
            StateSnapshotService.InvalidateAbove(-1);
            var target = Tip;
            if (hasSlot) await StateSnapshotService.UpdateCycleAsync(target, Globals.LastBlock.Hash);
            await Take(Made(Signed(Casters[0], recipient, 0.25M, Tip + 1)));

            // The same unmarked credit could have inserted a row or updated an empty one.
            var account = StateData.GetSpecificAccountStateTrei(recipient)!;
            Assert.Equal((0.25M, 0L), (account.Balance, account.Nonce));
            var raw = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);
            var document = raw.FindById(account.Id);
            Assert.True(document.Remove(nameof(AccountStateTrei.FirstBlockWrite)));
            Assert.True(raw.Update(document));

            var tip = Globals.LastBlock;
            var rows = Rows();
            var reversed = 0;
            BlockRollbackUtility.ReverseTxForTests = _ => reversed++;
            try { Assert.Equal(hasSlot, await BlockRollbackUtility.RollbackBlocksFast(1)); }
            finally { BlockRollbackUtility.ReverseTxForTests = null; }
            Assert.Equal(0, reversed);
            if (hasSlot)
            {
                Assert.Equal(target, Tip);
                var restored = StateData.GetSpecificAccountStateTrei(recipient)!;
                Assert.Equal((recipient, 0M, 0L), (restored.Key, restored.Balance, restored.Nonce));
            }
            else
            {
                Assert.Equal(tip.Height, Tip);
                Assert.Equal(tip.Hash, BlockchainData.GetBlockByHeight(tip.Height)!.Hash);
                AssertSame(rows, Rows());
                Assert.Equal(account.Id, StateData.GetSpecificAccountStateTrei(recipient)!.Id);
            }
        }

        [Fact]
        public async Task AnEmptyTokenListProvesAnEarlierAccountWithoutASlot()
        {
            var recipient = NewKey().Address;
            await StartTheChain(new AccountStateTrei { Key = recipient });
            Globals.FinalityVoteHeight = long.MaxValue;
            StateSnapshotService.InvalidateAbove(-1);
            var target = Tip;
            var row = StateData.GetSpecificAccountStateTrei(recipient)!;
            row.TokenAccounts = new();
            using (StateWriteContext.WritingAt(target))
                Assert.True(StateData.GetAccountStateTrei().UpdateSafe(row));
            await Take(Made(Signed(Casters[0], recipient, 0.25M, Tip + 1)));
            var raw = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);
            var document = raw.FindById(row.Id);
            Assert.True(document.Remove(nameof(AccountStateTrei.FirstBlockWrite)));
            Assert.True(raw.Update(document));
            Assert.Empty(StateData.GetSpecificAccountStateTrei(recipient)!.TokenAccounts!);

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(target, Tip);
            var restored = StateData.GetSpecificAccountStateTrei(recipient)!;
            Assert.Equal((row.Id, recipient, 0M, 0L), (restored.Id, restored.Key, restored.Balance, restored.Nonce));
            Assert.Empty(restored.TokenAccounts!);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABlockThatCannotBeRemovedDoesNotReportASuccessfulRollback(bool hasSlot)
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            StateSnapshotService.InvalidateAbove(-1);
            if (hasSlot) await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var recipient = NewKey().Address;
            await Take(Made(Signed(Casters[0], recipient, 0.25M, Tip + 1)));
            var tip = Globals.LastBlock;
            var attempts = 0;
            DbContext.DB = WatchedStore.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME, (method, collection) =>
            {
                if (method == "DeleteMany" && collection == DbContext.RSRV_BLOCKS)
                {
                    attempts++;
                    throw new System.IO.IOException("Block store unavailable for deletion.");
                }
            });
            try
            {
                var rolledBack = await BlockRollbackUtility.RollbackBlocksFast(1);
                Assert.Equal(hasSlot ? 2 : 1, attempts);
                Assert.False(rolledBack);
                Assert.Equal(tip.Hash, BlockchainData.GetBlockByHeight(tip.Height)!.Hash);
                Assert.Equal(tip.Height, Tip);
                if (hasSlot) Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
                else Assert.True(StateTreiStatusService.GetStatus()!.IncompleteApply);
            }
            finally { SnapshotRestoreUtility.ClearStateDestroyed(); }
        }

        [Fact]
        public async Task RevertBeforeRebuildChecksTheTipAndCountsOnlyRemovedBlocks()
        {
            await StartTheChain();
            var target = Tip;
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1)));
            var blocked = true;
            DbContext.DB = WatchedStore.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME, (method, collection) =>
            {
                if (blocked && method == "DeleteMany" && collection == DbContext.RSRV_BLOCKS)
                    throw new System.IO.IOException("Block store unavailable for deletion.");
            });
            Assert.Throws<InvalidOperationException>(() => BlockRollbackUtility.DropBlocksAbove(target));
            Assert.NotNull(BlockchainData.GetBlockByHeight(target + 1));
            blocked = false;
            Assert.Equal(1, BlockRollbackUtility.DropBlocksAbove(target));
            Assert.Null(BlockchainData.GetBlockByHeight(target + 1));
            Assert.NotNull(BlockchainData.GetBlockByHeight(target));
            Assert.Equal(0, BlockRollbackUtility.DropBlocksAbove(target));
        }

        [Fact]
        public async Task StartupRevertDoesNotRebuildWhenTheBlockIsStillStored()
        {
            await StartTheChain();
            var target = Tip;
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1)));
            var before = Rows();
            var wiped = false;
            BlockRollbackUtility.StateWipedForTests = () => wiped = true;
            DbContext.DB = WatchedStore.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME, (method, collection) =>
            {
                if (method == "DeleteMany" && collection == DbContext.RSRV_BLOCKS)
                    throw new System.IO.IOException("Block store unavailable for deletion.");
            });
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Program.RevertAndRebuild(target));
            Assert.Contains("Blocks remain above the rollback target", error.Message);
            Assert.True(StateTreiStatusService.GetStatus()!.RebuildInProgress);
            Assert.False(wiped);
            AssertSame(before, Rows());
            Assert.NotNull(BlockchainData.GetBlockByHeight(target + 1));
        }

        [Fact]
        public async Task ABackgroundRestoreCannotReplaceAPaymentRollbackInProgress()
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            var before = Rows();
            var target = Tip;
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1),
                Signed(Casters[1], NewKey().Address, 0.5M, Tip + 1)));
            var tip = Tip;
            var touched = Rows().Where(r => r.Stamp == tip).Select(r => r.Row).ToHashSet();
            await StateSnapshotService.UpdateCycleAsync(tip, Globals.LastBlock.Hash);
            Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(tip));
            using var firstDone = new System.Threading.ManualResetEventSlim();
            using var resume = new System.Threading.ManualResetEventSlim();
            var count = 0;
            BlockRollbackUtility.ReverseTxForTests = _ =>
            {
                if (++count != 2) return;
                firstDone.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Waiting for the other restore.");
            };
            var rollback = Task.Run(() => BlockRollbackUtility.RollbackBlocksFast(1));
            try
            {
                Assert.True(firstDone.Wait(TimeSpan.FromSeconds(10)));
                Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(tip));
                Assert.True(StateTreiStatusService.IsBeingReplaced());
            }
            finally
            {
                resume.Set();
                await rollback;
                BlockRollbackUtility.ReverseTxForTests = null;
            }
            Assert.True(await rollback);
            Assert.Equal(target, Tip);
            // The fast path stamps restored rows above the discarded tip, so the next snapshot copies them.
            var expected = before.Select(r => touched.Contains(r.Row) ? (r.Row, r.Content, tip + 1) : r).ToList();
            AssertSame(expected, Rows());
            Assert.False(StateTreiStatusService.IsBeingReplaced());
        }

        [Fact]
        public async Task AFailedSnapshotMarkStopsTheFastRollback()
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1)));
            StateSnapshotService.InvalidateAbove(-1);
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(Tip));
            var attempts = 0;
            DbContext.DB_Snapshot = WatchedStore.InPlaceOf(DbContext.DB_Snapshot, DbContext.RSRV_DB_SNAPSHOT, (method, name) =>
            {
                if (name == DbContext.RSRV_SNAPSHOT_MANIFEST && method == "Upsert")
                {
                    attempts++;
                    throw new System.IO.IOException("The slot could not be marked.");
                }
            });

            var ok = await BlockRollbackUtility.RollbackBlocksFast(1);
            Assert.True(attempts > 0);
            Assert.False(ok);
            Assert.True(StateTreiStatusService.GetStatus()!.IncompleteApply);
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Fact]
        public async Task APaymentRollbackPreservesTheProbationTimestamp()
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1)));
            StateTreiStatusService.SetFailed("Waiting for clean blocks.");
            var before = StateTreiStatusService.GetStatus()!;
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            var after = StateTreiStatusService.GetStatus()!;
            Assert.False(after.IsSynced);
            Assert.Equal(before.LastFailureReason, after.LastFailureReason);
            Assert.Equal(before.LastSyncTime, after.LastSyncTime);
        }

        [Theory]
        [InlineData("")]
        [InlineData("before the start's check")]
        [InlineData("before the restore")]
        public async Task StartupRestore_TakesTheSameStateWithOrWithoutALongApply(string applying)
        {
            var longApply = applying != "";
            await StartTheChain();
            await BlocksThrough(DueAt - 1);
            StateSnapshotService.InvalidateAbove(-1);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var block = Made();
            await Take(block);
            var rows = Rows();
            var later = await BlocksThrough(117);
            var commitments = Commitments(Tip);
            Assert.Contains(commitments, c => c.StartsWith("115 ", StringComparison.Ordinal));
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(DueAt - 1));
            if (!longApply) await Take(block);

            var before = Globals.IsResyncing;
            using var release = new System.Threading.ManualResetEventSlim();
            var applies = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (replays, began) = (0, 0);
            Task? validation = null;
            Task? startup = null;
            try
            {
                StateTreiStatusService.SetFailed("Improper shutdown");
                StateData.ApplyStepForTests = height =>
                {
                    if (height != DueAt) return;
                    if (longApply && !applies.Task.IsCompleted)
                    {
                        Globals.IsResyncing = true; // skip peer downloads
                        applies.SetResult(true);
                        if (!release.Wait(TimeSpan.FromSeconds(90))) throw new TimeoutException("Block was never released.");
                    }
                    else replays++;
                };
                if (applying == "before the start's check")
                {
                    validation = Task.Run(() => Take(block));
                    await applies.Task.WaitAsync(TimeSpan.FromSeconds(15));
                }
                else if (longApply)
                {
                    // The start has checked what is stored and asks what the state is marked as: the block begins there.
                    WatchedStore.Around(DbContext.DB_AccountStateTrei, (method, collection) =>
                    {
                        if (method != "Query" || collection != "state_trei_status" || System.Threading.Interlocked.Exchange(ref began, 1) != 0) return;
                        validation = Task.Run(() => Take(block));
                        applies.Task.Wait(TimeSpan.FromSeconds(15));
                    });
                }
                else Globals.IsResyncing = true; // skip peer downloads
                startup = StartupService.DownloadBlocksOnStart();
                if (applying == "before the start's check")
                {
                    await Task.Delay(TimeSpan.FromSeconds(1));
                    Assert.False(ForkRecoveryUtility.IsRecoveryInProgress); // it waits for the block before it reads anything
                    Assert.False(startup.IsCompleted);
                    Assert.Equal(0, replays);
                }
                else if (longApply)
                {
                    Assert.True(applies.Task.IsCompleted);
                    Assert.True(ForkRecoveryUtility.IsRecoveryInProgress);
                    await Task.Delay(TimeSpan.FromSeconds(31));
                    Assert.True(ForkRecoveryUtility.IsRecoveryInProgress);
                    Assert.False(startup.IsCompleted);
                    Assert.Equal(0, replays);
                }
            }
            finally
            {
                release.Set();
                try
                {
                    if (validation != null) await validation;
                    if (startup != null) await startup.WaitAsync(TimeSpan.FromSeconds(30));
                }
                finally
                {
                    StateData.ApplyStepForTests = null;
                    Globals.IsResyncing = before;
                }
            }
            Assert.Equal(1, replays);
            Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.Equal(DueAt, Tip);
            AssertSettled();
            AssertSame(rows, Rows());
            foreach (var next in later) await Take(next);
            Assert.Equal(commitments, Commitments(Tip));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task StartupRestore_RereadsStatusAndTipAfterAnotherRecovery(bool repaired)
        {
            await StartTheChain();
            await BlocksThrough(109);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            await BlocksThrough(115);
            var original = Rows();
            await BlocksThrough(117);
            StateSnapshotService.InvalidateAbove(109);
            StateTreiStatusService.SetFailed("Improper shutdown");
            var before = Globals.IsResyncing;
            var replays = new List<long>();
            try
            {
                Globals.IsResyncing = true;
                Assert.True(ForkRecoveryUtility.TryEnterRecovery());
                Task startup;
                try
                {
                    startup = StartupService.DownloadBlocksOnStart();
                    Assert.False(startup.IsCompleted);
                    Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(115));
                    if (!repaired) StateTreiStatusService.SetFailed("Still awaiting restore");
                    StateData.ApplyStepForTests = replays.Add;
                }
                finally { ForkRecoveryUtility.ExitRecovery(); }
                await startup.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                Globals.IsResyncing = before;
            }
            Assert.Equal(!repaired, replays.Contains(115));
            if (repaired) Assert.Empty(replays);
            Assert.Equal(115, Tip);
            AssertSame(original, Rows());
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
        }

        [Fact]
        public async Task DelayedRecoveryDefersWhenAnotherOperationIsRunning()
        {
            await StartTheChain();
            StateSnapshotService.InvalidateAbove(-1);
            StateTreiStatusService.SetFailed("Waiting for clean blocks.");
            var before = StateTreiStatusService.GetStatus()!;
            using (var busy = SnapshotRestoreUtility.Recovery.TryBegin())
            {
                Assert.NotNull(busy);
                await BlockValidatorService.RecoverAfterTransactionFailures(Tip, Globals.LastBlock.Hash);
                Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
                Assert.Equal(before.LastFailureReason, StateTreiStatusService.GetStatus()!.LastFailureReason);
            }
            Assert.True(ForkRecoveryUtility.TryEnterRecovery());
            try
            {
                await BlockValidatorService.RecoverAfterTransactionFailures(Tip, Globals.LastBlock.Hash);
                Assert.True(ForkRecoveryUtility.IsRecoveryInProgress);
                Assert.Equal(before.LastSyncTime, StateTreiStatusService.GetStatus()!.LastSyncTime);
            }
            finally { ForkRecoveryUtility.ExitRecovery(); }
        }

        [Fact]
        public async Task DelayedRecoveryDropsAReplacedTipAfterDrainingValidation()
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            StateSnapshotService.InvalidateAbove(-1);
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1)));
            var old = Globals.LastBlock;
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            await Take(Made(Signed(Casters[1], NewKey().Address, 0.5M, Tip + 1)));
            Assert.Equal(old.Height, Tip);
            Assert.NotEqual(old.Hash, Globals.LastBlock.Hash);
            var wasResyncing = Globals.IsResyncing;
            Assert.True(await BlockValidatorService.ValidateBlockSemaphore.WaitAsync(TimeSpan.FromSeconds(10)));
            Task? recovery = null;
            try
            {
                recovery = BlockValidatorService.RecoverAfterTransactionFailures(old.Height, old.Hash);
                Assert.True(ForkRecoveryUtility.IsRecoveryInProgress);
                Assert.False(ForkRecoveryUtility.TryEnterRecovery());
            }
            finally
            {
                BlockValidatorService.ValidateBlockSemaphore.Release();
                if (recovery != null) await recovery;
            }
            Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
            Assert.Equal(wasResyncing, Globals.IsResyncing);
            Assert.True(StateTreiStatusService.IsSynced());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AFailureAfterClearingTheStopCannotLeaveTheOldTipInMemory(bool olderSlot)
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            StateSnapshotService.InvalidateAbove(-1);
            if (olderSlot)
            {
                await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
                await Take(Made(Signed(Casters[1], NewKey().Address, 0.5M, Tip + 1)));
                Assert.Equal(Tip - 1, StateSnapshotService.PickVerifiedSlotForRestore(Tip)!.Height);
            }
            var target = Tip;
            var targetHash = Globals.LastBlock.Hash;
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1)));
            var statusWrites = 0;
            var failed = false;
            DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, collection) =>
            {
                if (collection != "state_trei_status") return;
                if (method == "Upsert") statusWrites++;
                if (method == "DeleteMany" && statusWrites == 2 && !failed)
                {
                    failed = true;
                    throw new System.IO.IOException("Failed after the cleared status was written.");
                }
            });
            Assert.Equal(olderSlot, await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.True(failed);
            Assert.Equal(target, BlockchainData.GetLastBlock()!.Height);
            Assert.Equal(target, Tip);
            Assert.Equal(targetHash, Globals.LastBlock.Hash);
        }

        [Fact]
        public async Task AVerifiedSnapshotLiftsTheStopWhenTheSecondDeletionSucceeds()
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            var target = Tip;
            var before = Rows();
            await StateSnapshotService.UpdateCycleAsync(target, Globals.LastBlock.Hash);
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1)));
            var attempts = 0;
            DbContext.DB = WatchedStore.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME, (method, collection) =>
            {
                if (method == "DeleteMany" && collection == DbContext.RSRV_BLOCKS && ++attempts == 1)
                    throw new System.IO.IOException("The first block deletion did not finish.");
            });
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(2, attempts);
            Assert.Equal(target, Tip);
            AssertSame(before, Rows());
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.False(StateTreiStatusService.IsBeingReplaced());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            await Take(Made(Signed(Casters[1], NewKey().Address, 0.25M, Tip + 1)));
        }

        [Fact]
        public async Task TheFirstBalanceChangeAlreadyHasAStopOnDiskThatSurvivesRestart()
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1)));
            StateSnapshotService.InvalidateAbove(-1);
            var file = GetPathUtility.GetDatabasePath() + DbContext.RSRV_DB_ASTATE_TREI;
            var firstWrite = file + ".before-undo.db";
            DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, collection) =>
            {
                if (method != "Update" || collection != DbContext.RSRV_ASTATE_TREI || System.IO.File.Exists(firstWrite)) return;
                // Only the checkpointed file, before the first reversal and before any failure handling.
                using var source = System.IO.File.Open(file, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
                using var copy = System.IO.File.Create(firstWrite);
                source.CopyTo(copy);
            });
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.True(System.IO.File.Exists(firstWrite));
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.False(StateTreiStatusService.IsBeingReplaced());
            var live = DbContext.DB_AccountStateTrei;
            using var reopened = new LiteDatabase(firstWrite);
            try
            {
                DbContext.DB_AccountStateTrei = reopened;
                SnapshotRestoreUtility.RecallStateDestroyed();
                Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
                Assert.False(StateTreiStatusService.IsSynced());
                Assert.NotNull(BlockRollbackUtility.WhyNotIncremental(Array.Empty<VfxBlock>(), Tip));
            }
            finally { DbContext.DB_AccountStateTrei = live; }
        }

        [Fact]
        public async Task RetryingAfterAFailedBlockRemovalDoesNotReverseTheSamePaymentAgain()
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            var recipient = NewKey().Address;
            await Take(Made(Signed(Casters[0], recipient, 0.5M, Tip + 1)));
            var target = Tip;
            await Take(Made(Signed(Casters[0], recipient, 0.25M, Tip + 1)));
            var tip = Globals.LastBlock;
            StateSnapshotService.InvalidateAbove(-1);
            var attempts = 0;
            DbContext.DB = WatchedStore.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME, (method, collection) =>
            {
                if (method == "DeleteMany" && collection == DbContext.RSRV_BLOCKS && ++attempts == 1)
                    throw new System.IO.IOException("The first block deletion did not finish.");
            });
            Assert.False(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(1, attempts);
            Assert.True(StateTreiStatusService.GetStatus()!.IncompleteApply);
            Assert.Equal(target + 1, Tip);
            Assert.Equal(0.5M, StateData.GetSpecificAccountStateTrei(recipient)!.Balance);
            var afterFirst = Rows();
            var reversed = 0;
            BlockRollbackUtility.ReverseTxForTests = _ => reversed++;
            try { Assert.False(await BlockRollbackUtility.RollbackBlocksFast(1)); }
            finally { BlockRollbackUtility.ReverseTxForTests = null; }
            Assert.Equal(0, reversed);
            Assert.Equal(1, attempts);
            Assert.Equal(tip.Hash, BlockchainData.GetBlockByHeight(tip.Height)!.Hash);
            AssertSame(afterFirst, Rows());
            Assert.True(StateTreiStatusService.GetStatus()!.IncompleteApply);
            // Recovery can try to download even though rollback failed. No new block may be judged yet.
            var next = Made(Signed(Casters[1], NewKey().Address, 0.25M, Tip + 1));
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(next), false));
            Assert.Equal(tip.Height, Tip);
            AssertSame(afterFirst, Rows());
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task AnAccountThatCannotBeRestoredDoesNotLoseItsBlock(int failAt)
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            StateSnapshotService.InvalidateAbove(-1);
            // A single payment reverses the sender first and the recipient second.
            await ApplyStored(PaymentWithRoot(Tip + 1, (Spelt, 0.25M)));
            var tip = Globals.LastBlock;
            var updates = 0;
            DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, collection) =>
            {
                if (method == "Update" && collection == DbContext.RSRV_ASTATE_TREI && ++updates == failAt)
                {
                    throw new System.IO.IOException("Account store unavailable for update.");
                }
            });
            var rolledBack = await BlockRollbackUtility.RollbackBlocksFast(1);
            Assert.Equal(failAt, updates);
            Assert.False(rolledBack);
            Assert.Equal(tip.Hash, BlockchainData.GetBlockByHeight(tip.Height)!.Hash);
            Assert.Equal(tip.Height, Tip);
            Assert.True(StateTreiStatusService.GetStatus()!.IncompleteApply);
        }

        private const string Spelt = "xSpeltOneWay", SpeltAgain = "xspeltoneway", SpeltThird = "XSPELTONEWAY";

        /// <summary>
        /// The same blocks on a node that applied them, one that restored a slot below them and one that rebuilt its state from
        /// the first block: the same rows and commitments, at the tip and at the checkpoint after it.
        /// </summary>
        private async Task EveryRouteGivesOneCommitment(Func<long, VfxBlock> blockAt, Action atTip)
        {
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var slot = Tip;
            var folds = CheckpointAccumulator.FoldsForTests;
            while (Tip < 121) await ApplyStored(blockAt(Tip + 1));
            Assert.True(CheckpointAccumulator.FoldsForTests > folds);                                // the live node folded
            atTip();
            var (rows, commitments) = (Contents(Rows()), Commitments(Tip));
            Assert.Equal(new[] { "105", "110", "115", "120" }, commitments.Select(c => c.Split(' ')[0]));
            var last = new List<VfxBlock>();
            while (Tip < 126) { last.Add(blockAt(Tip + 1)); await ApplyStored(last[^1]); }
            var commitmentsLater = Commitments(Tip);

            StateSnapshotService.InvalidateAbove(slot);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(121));
            AssertSame(rows, Contents(Rows()));
            Assert.Equal(commitments, Commitments(Tip));
            foreach (var block in last) await ApplyStored(block);
            Assert.Equal(commitmentsLater, Commitments(Tip));

            KeepBlocksThrough(121);
            await RebuildAtStartup();
            AssertSame(rows, Contents(Rows()));
            Assert.Equal(commitments, Commitments(Tip));
            foreach (var block in last) await ApplyStored(block);
            Assert.Equal(commitmentsLater, Commitments(Tip));
        }

        private VfxBlock PaymentWithRoot(long height, params (string To, decimal Amount)[] payments)
        {
            var block = Paying(height, payments);
            block.MerkleRoot = block.MerkleRootOf();
            block.SetOwnStateRoot();
            Assert.False(string.IsNullOrEmpty(block.StateRoot));
            return block;
        }

        private static (string Commitment, int Rows)[] AllFormats() =>
            new[] { 102L, 103L, 104L, 105L }.Select(h => CheckpointCommitment.Compute(h, "")).ToArray();

        [Theory]
        [InlineData(false, 1)]
        [InlineData(false, 2)]
        [InlineData(true, 1)]
        [InlineData(true, 2)]
        public async Task FastRollbackRestoresThePriorRecipientBeforeAPaymentInAnotherCase(bool existed, int depth)
        {
            await StartTheChain(existed ? new[] { new AccountStateTrei { Key = Spelt } } : Array.Empty<AccountStateTrei>());
            Globals.FinalityVoteHeight = long.MaxValue;
            var target = Tip;
            var original = StateData.GetSpecificAccountStateTrei(Spelt);
            Assert.Equal(existed, original != null);
            var removed = new List<VfxBlock>();
            for (var i = 0; i < depth; i++)
            {
                var block = PaymentWithRoot(Tip + 1, (Spelt, 0.25M), (SpeltAgain, 0.125M));
                removed.Add(block);
                await ApplyStored(block);
            }
            Assert.Equal(0.375M * depth, StateData.GetSpecificAccountStateTrei(Spelt)!.Balance);
            Assert.Null(BlockRollbackUtility.WhyNotIncremental(removed, target));
            var reversed = 0;
            BlockRollbackUtility.ReverseTxForTests = _ => reversed++;
            try { Assert.True(await BlockRollbackUtility.RollbackBlocksFast(depth)); }
            finally { BlockRollbackUtility.ReverseTxForTests = null; }
            Assert.Equal(depth * 2, reversed);
            Assert.Equal(target, Tip);
            var restored = StateData.GetSpecificAccountStateTrei(SpeltAgain);
            if (original == null) Assert.Null(restored);
            else
            {
                Assert.NotNull(restored);
                Assert.Equal((original.Id, original.Key, original.Balance), (restored!.Id, restored.Key, restored.Balance));
            }

            _nonces.Clear();
            await ApplyStored(PaymentWithRoot(Tip + 1, (SpeltAgain, 0.5M)));
            static (string Key, decimal Balance, long Nonce) Recipient()
            {
                var account = StateData.GetSpecificAccountStateTrei(SpeltAgain)!;
                return (account.Key, account.Balance, account.Nonce);
            }
            var live = Recipient();
            Assert.Equal((existed ? Spelt : SpeltAgain, 0.5M, 0L), live);
            var commitments = AllFormats();
            await RebuildAtStartup();
            Assert.Equal(live, Recipient());
            Assert.Equal(commitments, AllFormats());
        }

        [Fact]
        public async Task AReplacementCanFirstUpdateAnOlderAccountAtAnEarlierHeight()
        {
            await StartTheChain(new AccountStateTrei { Key = Spelt });
            Globals.FinalityVoteHeight = long.MaxValue;
            var target = Tip;
            StateSnapshotService.InvalidateAbove(-1);
            await ApplyStored(PaymentWithRoot(Tip + 1, (NewKey().Address, 0.25M)));
            await ApplyStored(PaymentWithRoot(Tip + 1, (Spelt, 0.5M)));
            Assert.Equal(target + 2, StateData.GetSpecificAccountStateTrei(Spelt)!.FirstBlockWrite!.Height);
            var reversed = 0;
            BlockRollbackUtility.ReverseTxForTests = _ => reversed++;
            try
            {
                Assert.True(await BlockRollbackUtility.RollbackBlocksFast(2));
                Assert.Equal(target, Tip);
                _nonces.Clear();
                await ApplyStored(PaymentWithRoot(Tip + 1, (SpeltAgain, 0.75M)));
                Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            }
            finally { BlockRollbackUtility.ReverseTxForTests = null; }
            Assert.Equal(3, reversed);
            Assert.Equal(target, Tip);
            var row = StateData.GetSpecificAccountStateTrei(Spelt)!;
            Assert.Equal((Spelt, 0M), (row.Key, row.Balance));
            Assert.Null(row.FirstBlockWrite);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ReversingAnInsertionRemovesItFromTheRetainedCheckpoint(bool folded, bool repay)
        {
            await StartTheChain();
            if (!folded) Globals.CheckpointFoldHeight = long.MaxValue;
            CheckpointAccumulator.FoldBudget = 1_000 * CheckpointAccumulator.RowUnit;
            while (Tip < 106) await ApplyStored(Paying(Tip + 1));
            StateTreiStatusService.SetSynced(Tip);
            CheckpointAccumulator.BuildAtStart();                           // keep through 106, before the insertion
            var built = CheckpointAccumulator.BuiltWholeForTests;
            var folds = CheckpointAccumulator.FoldsForTests;
            await ApplyStored(PaymentWithRoot(Tip + 1, (Spelt, 0.25M)));
            await ApplyStored(Paying(Tip + 1));                            // fold the payment, if active
            if (folded) Assert.True(CheckpointAccumulator.FoldsForTests > folds);
            var reversed = 0;
            var votes = Globals.FinalityVoteHeight;
            Globals.FinalityVoteHeight = long.MaxValue;
            BlockRollbackUtility.ReverseTxForTests = _ => reversed++;
            try { Assert.True(await BlockRollbackUtility.RollbackBlocksFast(2)); }
            finally
            {
                Globals.FinalityVoteHeight = votes;
                BlockRollbackUtility.ReverseTxForTests = null;
            }
            Assert.Equal(1, reversed);
            Assert.Null(StateData.GetSpecificAccountStateTrei(Spelt));
            _nonces.Clear();
            await ApplyStored(PaymentWithRoot(Tip + 1, (repay ? SpeltAgain : NewKey().Address, 0.5M)));
            while (Tip < 111) await ApplyStored(Paying(Tip + 1));
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
            var entries = BtcAttestStore.Db!.GetCollection(CheckpointAccumulator.ElementsCollection)
                .FindAll().Where(r => r["Tag"].AsString == "astate" && Spelt.Equals(r["Key"].AsString, StringComparison.OrdinalIgnoreCase));
            if (repay)
            {
                var kept = Assert.Single(entries);
                Assert.Equal(SpeltAgain, kept["Key"].AsString);
                if (folded) Assert.Equal(CheckpointAccumulator.PlaceOf(CheckpointAccumulator.ElementName("astate", SpeltThird)), kept["Place"].AsBinary);
            }
            else Assert.Empty(entries);
            var live = CheckpointCommitment.At(110)!.Commitment;
            await RebuildAtStartup();
            Assert.Equal(live, CheckpointCommitment.At(110)!.Commitment);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OlderFundedAccountsCanBeReversedAcrossAnUpgradeWithoutASlot(bool locked)
        {
            await StartTheChain(new AccountStateTrei { Key = Spelt, Balance = locked ? 0M : 2M, LockedBalance = locked ? 2M : 0M });
            Globals.FinalityVoteHeight = long.MaxValue;
            StateSnapshotService.InvalidateAbove(-1);
            var target = Tip;
            var sender = Casters[0].Address;
            var balance = AccountStateTrei.GetAccountBalance(sender);
            await ApplyStored(PaymentWithRoot(Tip + 1, (Spelt, 0.25M), (SpeltAgain, 0.125M)));
            var raw = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);
            foreach (var address in new[] { Spelt, sender })
            {
                var row = raw.FindById(StateData.GetSpecificAccountStateTrei(address)!.Id);
                Assert.True(row.Remove(nameof(AccountStateTrei.FirstBlockWrite)));
                Assert.True(raw.Update(row));
            }
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(target, Tip);
            var restored = StateData.GetSpecificAccountStateTrei(Spelt)!;
            Assert.Equal(locked ? (0M, 2M) : (2M, 0M), (restored.Balance, restored.LockedBalance));
            Assert.Equal(balance, AccountStateTrei.GetAccountBalance(sender));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RollbackAcrossAnUpgradeUsesTheSlotBeforeTheFirstCredit(bool creditedAgain)
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            var target = Tip;
            await StateSnapshotService.UpdateCycleAsync(target, Globals.LastBlock.Hash);
            var first = PaymentWithRoot(Tip + 1, (Spelt, 0.25M));
            await ApplyStored(first);
            // The older node applied the credit without recording when this account was created.
            var account = StateData.GetSpecificAccountStateTrei(Spelt)!;
            var raw = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);
            var document = raw.FindById(account.Id);
            Assert.True(document.Remove(nameof(AccountStateTrei.FirstBlockWrite)));
            Assert.True(raw.Update(document));
            var removed = new List<VfxBlock> { first };
            if (creditedAgain)
            {
                var later = PaymentWithRoot(Tip + 1, (SpeltAgain, 0.5M));
                await ApplyStored(later);
                removed.Insert(0, later);
            }
            Assert.NotNull(BlockRollbackUtility.WhyNotIncremental(removed, target));
            var reversed = 0;
            BlockRollbackUtility.ReverseTxForTests = _ => reversed++;
            try { Assert.True(await BlockRollbackUtility.RollbackBlocksFast((int)(Tip - target))); }
            finally { BlockRollbackUtility.ReverseTxForTests = null; }
            Assert.Equal(0, reversed);
            Assert.Equal(target, Tip);
            Assert.Null(StateData.GetSpecificAccountStateTrei(Spelt));
        }

        [Fact]
        public async Task ConfiguredFinalityRestoresThePriorRootWhenTheReplacementSkipsTheRecipient()
        {
            await StartTheChain();
            var recipient = NewKey().Address;
            await Take(Made(Signed(Casters[0], recipient, 0.25M, Tip + 1)));
            var firstRoot = StateData.GetSpecificAccountStateTrei(recipient)!.StateRoot;
            Assert.False(string.IsNullOrEmpty(firstRoot));
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            await Take(Made(Signed(Casters[0], recipient, 0.5M, Tip + 1)));
            Assert.NotEqual(firstRoot, StateData.GetSpecificAccountStateTrei(recipient)!.StateRoot);
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(firstRoot, StateData.GetSpecificAccountStateTrei(recipient)!.StateRoot);
            _nonces[Casters[0].Address] = 0;
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.5M, Tip + 1)));
            var after = AllFormats();
            await RebuildAtStartup();
            Assert.Equal(after, AllFormats());
        }

        [Fact]
        public async Task AccountCreationHeightIsLocalInEveryCommitmentFormat()
        {
            await StartTheChain();
            await ApplyStored(Paying(Tip + 1, (Spelt, 0.25M)));
            var row = StateData.GetSpecificAccountStateTrei(Spelt)!;
            Assert.Equal(Tip, row.FirstBlockWrite!.Height);
            Assert.True(row.FirstBlockWrite.Created);
            Assert.DoesNotContain(nameof(AccountStateTrei.FirstBlockWrite), JsonConvert.SerializeObject(row));
            var withMarker = AllFormats();
            var raw = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);
            var document = raw.FindById(row.Id);
            Assert.True(document.Remove(nameof(AccountStateTrei.FirstBlockWrite)));
            Assert.True(raw.Update(document));
            Assert.Equal(withMarker, AllFormats());
        }

        [Fact]
        public async Task FastRollbackOfALaterCreditKeepsTheRowCreatedInAnEarlierBlock()
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            await ApplyStored(Paying(Tip + 1, (Spelt, 0.25M)));
            var first = StateData.GetSpecificAccountStateTrei(Spelt)!;
            await ApplyStored(PaymentWithRoot(Tip + 1, (SpeltAgain, 0.5M)));
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            var kept = StateData.GetSpecificAccountStateTrei(SpeltAgain)!;
            Assert.Equal((first.Id, first.Key, first.Balance), (kept.Id, kept.Key, kept.Balance));
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Null(StateData.GetSpecificAccountStateTrei(Spelt));
        }

        /// <summary>
        /// A rollback can leave an empty account in one store only. A later payment finds that row by
        /// address. Both the first build and a later update must commit to the same state as a clean replay.
        /// </summary>
        [Fact]
        public async Task AnEmptyAccountCreditedInAnotherCase_HasTheReplaysCommitmentAndPlaceFromTheFold()
        {
            var left = new AccountStateTrei { Key = Spelt };
            await StartTheChain(left);
            while (Tip < 116)
            {
                var h = Tip + 1;
                await ApplyStored(h == Fold - 1 || h == Fold + 3 ? Paying(h, (SpeltAgain, 0.25M)) : Paying(h));
            }

            static byte[] Place() => Assert.Single(BtcAttestStore.Db!.GetCollection(CheckpointAccumulator.ElementsCollection)
                .FindAll().Where(e => e["Tag"].AsString == "astate" && e["Key"].AsString.Equals(Spelt, StringComparison.OrdinalIgnoreCase)))["Place"].AsBinary;
            static void CheckBalance(string spelling)
            {
                var account = Assert.Single(StateData.GetAccountStateTrei().FindAll().Where(a => a.Key.Equals(Spelt, StringComparison.OrdinalIgnoreCase)));
                Assert.Equal((spelling, 0.50M), (account.Key, account.Balance));
            }

            CheckBalance(Spelt);
            var commitments = Commitments(Tip);
            Assert.Equal(new[] { "105", "110", "115" }, commitments.Select(c => c.Split(' ')[0]));
            var before = CheckpointAccumulator.FromScratch(Fold - 1);
            var whole = CheckpointAccumulator.FromScratch(115);
            var place = Place();
            _more.Remove(left);                                              // a clean store never held the empty account
            await RebuildAtStartup();
            CheckBalance(SpeltAgain);
            Assert.NotEqual(before, CheckpointAccumulator.FromScratch(Fold - 1));
            Assert.Equal(whole, CheckpointAccumulator.FromScratch(115));
            Assert.Equal(place, Place());
            Assert.Equal(CheckpointAccumulator.PlaceOf(CheckpointAccumulator.ElementName("astate", SpeltThird)), place);
            Assert.Equal(commitments, Commitments(Tip));
        }

        /// <summary>
        /// The only reserve transaction after the slot is Recover(). Its handover is already due,
        /// but waits for the vault's deposit to mature. The two replays must settle it on the live block.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARecoverLeavingAHandoverPending_SettlesOnTheLiveBlockInBothReplays(bool restore)
        {
            await StartTheChain();
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            var prior = Globals.VaultAccountingV3Height;
            try
            {
                Globals.VaultAccountingV3Height = Fold;
                var confirmations = new List<long>();
                // Give all three routes the same Bitcoin view at the same heights.
                StateData.ApplyStepForTests = h =>
                {
                    if (h == DueAt + 1) // Read before snapshot maintenance can discard the status change.
                    {
                        var id = ReserveTransactions.GetReserveTransactionsDb()!.FindAll().Single().Id;
                        confirmations.AddRange(ReserveStatusChange.GetChanges()!.FindAll()
                            .Where(c => c.RowId == id && c.Status == ReserveTransactionStatus.Confirmed).Select(c => c.Height));
                    }
                    if (h != SentAt && h != DueAt) return;
                    using var stamp = StateWriteContext.WritingAt(h);
                    // Preserve the starting checkpoint. A restore checks it against the configured view.
                    var view = BtcAttestStore.GetMeta() ?? new AttestationMetaRow();
                    var events = view.EventsThroughHeight + (h == SentAt ? 1 : BtcDepositMaturity.MostRequired);
                    view.EventsThroughHeight = events;
                    view.TipHeight = events + BtcAttestRules.Depth;
                    BtcAttestStore.SaveMeta(view);
                    if (h != SentAt) return;
                    var script = Owned[..32];
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        ScriptHex = script, SmartContractUID = Owned, KeyUID = Owned, DepositAddress = "bc1q" + script.PadLeft(38, '4'),
                        Holders = new List<string>(), MinSigners = 1, CreatedAtVfxHeight = h,
                    });
                    BtcAttestStore.SaveCoin(new VaultCoinRow
                    {
                        Outpoint = new string('a', 64) + ":0", SmartContractUID = Owned, ScriptHex = script, FreeOf = Owned,
                        ValueSats = 2 * BtcDepositMaturity.UsualTierSats, Status = VaultCoinStatus.Unspent, CreatedInHeight = events,
                        CreditedAtVfxHeight = h, RequiredDepthAtCredit = BtcDepositMaturity.MostRequired,
                    }, null);
                };

                var recovery = Casters[4].Address;
                void CheckHandover(bool pending)
                {
                    var contract = SmartContractStateTrei.GetSmartContractState(Owned)!;
                    Assert.Equal(pending ? _reserve.Address : recovery, contract.OwnerAddress);
                    Assert.Equal(pending ? recovery : null, contract.NextOwner);
                    Assert.Equal(pending, contract.IsLocked);
                    var handover = Assert.Single(ReserveTransactions.GetReserveTransactionsDb()!.FindAll());
                    Assert.Equal(recovery, handover.ToAddress);
                    Assert.Equal(SentAt, handover.LastModifiedHeight);
                    if (!pending) Assert.Equal(DueAt + 1, contract.LastModifiedHeight);
                    Assert.Equal(pending ? ReserveTransactionStatus.Pending : ReserveTransactionStatus.Confirmed, handover.ReserveTransactionStatus);
                }

                while (Tip < 121)
                {
                    var h = Tip + 1;
                    var block = Paying(h);
                    if (h == SentAt)
                        block.Transactions.Add(Signed(_reserve, "Reserve_Base", 0M, h, type: TransactionType.RESERVE,
                            data: new { Function = "Recover()", RecoveryAddress = recovery, RecoverySigScript = "" }));
                    await ApplyStored(block);
                    await ReserveService.Run();
                    if (h >= SentAt && h <= DueAt) CheckHandover(h < DueAt);
                }

                Assert.Null(BtcAttestStore.BuiltUnderOtherSettings(Tip));
                Assert.Equal(DueAt, Assert.Single(confirmations));
                confirmations.Clear();
                var (rows, commitments) = (Rows(), Commitments(Tip));
                Assert.Equal(new[] { "105", "110", "115", "120" }, commitments.Select(c => c.Split(' ')[0]));
                if (restore)
                {
                    StateSnapshotService.InvalidateAbove(slot);
                    Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(121), StateTreiStatusService.GetStatus()?.LastFailureReason);
                }
                else await RebuildAtStartup();
                CheckHandover(false);
                Assert.Equal(DueAt, Assert.Single(confirmations));
                AssertSame(rows, Rows());
                Assert.Equal(commitments, Commitments(Tip));
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                Globals.VaultAccountingV3Height = prior;
            }
        }

        /// <summary>
        /// Payments to spellings of one address that differ only in case credit one row, the one the first of them made, before a
        /// checkpoint and after it; and every route to the state gives one commitment.
        /// </summary>
        [Fact]
        public async Task PaymentsToSpellingsOfOneAddress_CreditOneRow_AndEveryRouteGivesOneCommitment()
        {
            await StartTheChain();
            await EveryRouteGivesOneCommitment(h => h switch
            {
                107 => Paying(h, (Spelt, 0.5M)),
                108 => Paying(h, (SpeltAgain, 0.25M), (NewKey().Address, 0.1M)),
                112 => Paying(h, (SpeltThird, 0.125M)),
                113 or 123 => Paying(h, (SpeltAgain, 0.0625M), (Spelt, 0.0625M)),
                _ => Paying(h, (NewKey().Address, 0.01M)),
            }, () =>
            {
                var row = Assert.Single(StateData.GetAccountStateTrei().FindAll().Where(a => a.Key.Equals(Spelt, StringComparison.OrdinalIgnoreCase)));
                Assert.Equal((Spelt, 1M), (row.Key, row.Balance));
            });
        }

        /// <summary>
        /// Rows under spellings that differ only in case, already in a state (no block makes a second one): one element of the
        /// set hash on every route from the fold height. A state built whole by the rule below that height, which takes each
        /// spelling as an element, cannot be kept: two of its elements have one id.
        /// </summary>
        [Fact]
        public async Task RowsUnderTwoSpellings_AlreadyInTheState_AreOneElement_OnEveryRoute()
        {
            await StartTheChain(new AccountStateTrei { Key = Spelt, Balance = 3M }, new AccountStateTrei { Key = SpeltAgain, Balance = 4M });
            var fold = Globals.CheckpointFoldHeight;
            Globals.CheckpointFoldHeight = long.MaxValue;
            var why = Assert.Throws<LiteException>(() => CheckpointAccumulator.BringTo(Fold));
            Assert.Contains("duplicate key", why.Message);
            Globals.CheckpointFoldHeight = fold;

            await EveryRouteGivesOneCommitment(h => Paying(h, (NewKey().Address, 0.01M)), () =>
            {
                Assert.Equal(2, StateData.GetAccountStateTrei().FindAll().Count(a => a.Key.Equals(Spelt, StringComparison.OrdinalIgnoreCase)));
                var tag = CheckpointAccumulator.KeptSources.Single(s => s.Tag == "astate");
                Assert.Equal(1, BtcAttestStore.Db!.GetCollection(CheckpointAccumulator.ElementsCollection).FindAll()
                    .Count(e => e["Tag"].AsString == tag.Tag && e["Key"].AsString.Equals(Spelt, StringComparison.OrdinalIgnoreCase)));
            });
        }

        /// <summary>
        /// Each checkpoint goes on reading the kept elements again from where the one before stopped, and stops at the same place
        /// on a node that kept its value all along, one restarted, one that rolled blocks back and took them again, one that
        /// restored a slot and one that rebuilt its state. A row then changed without a write height is so taken in at the same
        /// checkpoint on all of them.
        /// </summary>
        [Fact]
        public async Task TheReReadGoesOnFromTheSamePlace_OnEveryRoute()
        {
            await StartTheChain();
            CheckpointAccumulator.ReadAgainBudget = 7 * CheckpointAccumulator.RowUnit;
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var slot = Tip;
            const long tip = 122, end = 171;
            // A new account a block up to the tip, then none, so that a round ends.
            VfxBlock BlockAt(long h) => Paying(h, (h <= tip ? NewKey().Address : Casters[1].Address, 0.01M));
            var blocks = new Dictionary<long, VfxBlock>();
            async Task Through(long height)
            {
                while (Tip < height)
                {
                    var h = Tip + 1;
                    if (!blocks.TryGetValue(h, out var block)) block = blocks[h] = BlockAt(h);
                    await ApplyStored(block);
                }
            }
            // A row whose turn comes late from here on: the last one before the place the last checkpoint stopped at.
            string changed = "";
            void ChangeUnstamped()
            {
                var row = StateData.GetAccountStateTrei().FindOne(x => x.Key == changed);
                row.Balance += 1M;
                StateData.GetAccountStateTrei().Update(row);
            }
            async Task<(List<string> AtTip, List<string> AtEnd, long TakenInAt)> Rest()
            {
                var atTip = Commitments(Tip);
                if (changed == "")
                {
                    var to = Convert.ToHexString(CheckpointCommitment.At(120)!.ReadAgainTo!);
                    var places = BtcAttestStore.Db!.GetCollection(CheckpointAccumulator.ElementsCollection).FindAll()
                        .Where(e => e["Tag"].AsString == "astate" && !Casters.Any(c => c.Address == e["Key"].AsString))      // those the blocks pay from and to
                        .OrderBy(e => Convert.ToHexString(e["Place"].AsBinary), StringComparer.Ordinal).ToList();
                    var before = places.Where(e => string.CompareOrdinal(Convert.ToHexString(e["Place"].AsBinary), to) <= 0).ToList();
                    changed = (before.Count > 0 ? before : places)[^1]["Key"].AsString;
                }
                ChangeUnstamped();
                var built = CheckpointAccumulator.BuiltWholeForTests;
                long takenIn = -1;
                CheckpointAccumulator.ReadAgainStepForTests = (_, key) => { if (takenIn < 0 && key.IsString && key.AsString == changed) takenIn = Tip; };
                try { await Through(end); }
                finally { CheckpointAccumulator.ReadAgainStepForTests = null; }
                Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);                       // kept from the tip on
                return (atTip, Commitments(Tip), takenIn);
            }

            await Through(tip);
            var live = await Rest();
            Assert.Equal(new[] { 105L, 110, 115, 120 }, live.AtTip.Select(c => long.Parse(c.Split(' ')[0])));
            Assert.Equal(4, live.AtTip.Select(c => c.Split(' ')[4]).Distinct().Count());               // the place moved each time
            Assert.True(live.TakenInAt > 125, $"taken in at {live.TakenInAt}");                       // not by the first checkpoint after the change

            async Task SameAsLive()
            {
                CheckpointAccumulator.BuildAtStart();
                var here = await Rest();
                Assert.Equal(live.AtTip, here.AtTip);
                Assert.Equal(live.AtEnd, here.AtEnd);
                Assert.Equal(live.TakenInAt, here.TakenInAt);
            }

            // Restored from the slot, and the blocks above it replayed.
            KeepBlocksThrough(tip);
            StateSnapshotService.InvalidateAbove(slot);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(tip));
            await SameAsLive();

            // Restored, eight blocks rolled back and taken again, and the stores closed and opened again as at a restart.
            KeepBlocksThrough(tip);
            StateSnapshotService.InvalidateAbove(slot);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(tip));
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(8));
            Assert.Equal(tip - 8, Tip);
            await Through(tip);
            var last = Globals.LastBlock;
            DbContext.CloseDB();
            DbContext.Initialize();
            Globals.LastBlock = last;
            await SameAsLive();

            // Rebuilt from the first block (which takes the slots with it, so last).
            KeepBlocksThrough(tip);
            await RebuildAtStartup();
            await SameAsLive();
        }

        /// <summary>
        /// A slot taken after a checkpoint that read kept elements again holds the place it stopped at: a node restored from it
        /// goes on from there, reading the same keys at the same checkpoints as the node that never stopped. Where the rows hold
        /// no place (taken out here), both begin from the first element.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASlotTakenAfterACheckpoint_HoldsThePlaceTheReReadStoppedAt(bool placeKept)
        {
            await StartTheChain();
            CheckpointAccumulator.ReadAgainBudget = 7 * CheckpointAccumulator.RowUnit;
            const long slot = 117, end = 131;
            while (Tip < slot) await ApplyStored(Paying(Tip + 1, (NewKey().Address, 0.01M)));
            static byte[]? Place() => CheckpointCommitment.At(115)!.ReadAgainTo;
            Assert.NotNull(Place());
            if (!placeKept)
                foreach (var row in BtcAttestStore.Db!.GetCollection(CheckpointCommitment.Collection).FindAll().ToList())
                {
                    row.Remove("ReadAgainTo");
                    BtcAttestStore.Db!.GetCollection(CheckpointCommitment.Collection).Update(row);
                }
            var place = Place();
            Assert.Equal(placeKept, place != null);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);

            var blocks = new List<VfxBlock>();
            async Task<List<string>> ReadThrough()
            {
                var read = new List<string>();
                CheckpointAccumulator.ReadAgainStepForTests = (tag, key) => read.Add($"{Tip} {tag} {CheckpointCommitment.Canonical(key)}");
                try
                {
                    for (var i = 0; Tip < end; i++)
                    {
                        if (i == blocks.Count) blocks.Add(Paying(Tip + 1, (NewKey().Address, 0.01M)));
                        await ApplyStored(blocks[i]);
                    }
                }
                finally { CheckpointAccumulator.ReadAgainStepForTests = null; }
                return read;
            }
            var (readLive, live) = (await ReadThrough(), Commitments(end));
            Assert.Equal(new[] { "120", "125", "130" }, readLive.Select(k => k.Split(' ')[0]).Distinct());

            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
            Assert.Equal(slot, Tip);
            Assert.Null(CheckpointCommitment.At(120));
            Assert.Equal(place, Place());                                                            // from the slot: no block was replayed
            CheckpointAccumulator.BuildAtStart();
            Assert.Equal(readLive, await ReadThrough());
            Assert.Equal(live, Commitments(end));
        }

        /// <summary>
        /// An address written with the case of a letter changed fails its own checksum, so a payment to it is refused on the
        /// whole way to the state: at admission, by a producer that finds it in its pool, and by a node that gets a block with
        /// it. The same payment to the address as it is goes through, and there is one row.
        /// </summary>
        [Fact]
        public async Task APaymentToAnAddressInAnotherCase_IsRefusedAtAdmission_ByTheProducer_AndInABlock()
        {
            await StartTheChain();
            var address = NewKey().Address;
            var at = Enumerable.Range(1, address.Length - 1).First(i => char.IsLetter(address[i]) && !"iIoOlL".Contains(address[i]));
            var other = address[..at] + (char.IsUpper(address[at]) ? char.ToLowerInvariant(address[at]) : char.ToUpperInvariant(address[at])) + address[(at + 1)..];
            Assert.True(address != other && address.Equals(other, StringComparison.OrdinalIgnoreCase));
            Assert.Equal((true, false), (AddressValidateUtility.ValidateRBXAddress(address), AddressValidateUtility.ValidateRBXAddress(other)));
            const string why = "VFX can only be sent to a VFX address";
            var pool = TransactionData.GetPool();
            VfxTx Payment(string to)
            {
                _nonces.Clear();                                                                    // the sender's first, each time
                var tx = Signed(Casters[0], to, 0.5M, Tip + 1);
                (tx.Timestamp, tx.TransactionRating) = (TimeUtil.GetTime(), TransactionRating.A);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, Casters[0].Key, Casters[0].Pub);
                return tx;
            }

            var refused = Payment(other);
            var (ok, reason) = await TransactionValidatorService.VerifyTX(refused);
            Assert.False(ok);
            Assert.StartsWith(why, reason);
            pool.InsertSafe(refused);
            Assert.DoesNotContain(refused.Hash, (await TransactionData.ProcessTxPool()).Select(t => t.Hash));
            var before = Rows();
            var since = DateTime.UtcNow;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, refused)), false));
            Assert.Contains(why, Refusals(since));
            AssertSame(before, Rows());

            pool.DeleteAllSafe();
            var taken = Payment(address);
            (ok, reason) = await TransactionValidatorService.VerifyTX(taken);
            Assert.True(ok, reason);
            pool.InsertSafe(taken);
            Assert.Contains(taken.Hash, (await TransactionData.ProcessTxPool()).Select(t => t.Hash));
            await Take(NextBlock(null, null, taken));
            var row = Assert.Single(StateData.GetAccountStateTrei().FindAll().Where(a => a.Key.Equals(address, StringComparison.OrdinalIgnoreCase)));
            Assert.Equal((address, 0.5M), (row.Key, row.Balance));
        }
    }
}
