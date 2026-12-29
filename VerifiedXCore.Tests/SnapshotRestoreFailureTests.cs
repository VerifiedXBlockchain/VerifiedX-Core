using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A snapshot restore that fails after it has wiped the state (and deleted the blocks above its target) leaves the
    /// in-memory tip on the block store's tip and stops block validation, instead of reading as "nothing changed".
    /// </summary>
    [Collection("DbContextSequential")]
    public class SnapshotRestoreFailureTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorResyncing = Globals.IsResyncing;
        private readonly bool _priorStopTimers = Globals.StopAllTimers;
        private readonly long _priorBondHeight = Globals.ValidatorBondHeight;

        public SnapshotRestoreFailureTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"restore_fail_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            SnapshotRestoreUtility.ClearStateDestroyed();
            // A test that runs the start sets the signing record's process-wide state (restart floor, missing-record wait, writer lock).
            SigningRecord.ResetForTests();
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.IsResyncing = _priorResyncing;
            Globals.StopAllTimers = _priorStopTimers;
            Globals.ValidatorBondHeight = _priorBondHeight;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Block AddBlock(long height)
        {
            var block = new Block
            {
                Height = height, Hash = $"hash-{height}", PrevHash = $"hash-{height - 1}", StateRoot = $"root-{height}", Timestamp = TimeUtil.GetTime(),
                Transactions = new List<Transaction>(),
            };
            BlockchainData.GetBlocks().InsertSafe(block);
            return block;
        }

        /// <summary>
        /// A chain 1..50 with a verified snapshot slot at 45 and no block 46. The validator bonds are made to start at 46,
        /// so replaying block 47 fails: its block-start step finds no bonds (the block that starts them is missing).
        /// </summary>
        private static async Task ChainWithSlotAt45_ThatFailsToReplay()
        {
            Block tip = null!;
            for (long h = 1; h <= 45; h++) tip = AddBlock(h);
            Globals.LastBlock = tip;
            StateTreiStatusService.SetSynced(45);
            await StateSnapshotService.UpdateCycleAsync(45, tip.Hash);
            Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(48));
            for (long h = 47; h <= 50; h++) tip = AddBlock(h);
            Globals.LastBlock = tip;
            Globals.ValidatorBondHeight = 46;
        }

        [Fact]
        public async Task AKnownResetStillDiscardsTheCopiesIfTheNextStatusReadFails()
        {
            for (long h = 1; h <= 50; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(50);
            await StateSnapshotService.UpdateCycleAsync(40, "hash-40");
            Assert.True(StateSnapshotService.HasValidSlot());
            StateTreiStatusService.SetSnapshotReset(true);
            var readable = true;
            DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, name) =>
            {
                if (!readable && method == "Query" && name == "state_trei_status")
                    throw new IOException("The next status read failed.");
            });
            Assert.True(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
            readable = false;
            Assert.Null(StateSnapshotService.PickVerifiedSlotForRestore(50));
            Assert.DoesNotContain(SnapshotManifest.GetManifest()!.FindAll(), slot => slot.Status == SnapshotSlotStatus.Valid);
            readable = true;
            Assert.Null(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
        }

        [Fact]
        public void AFailedManifestReadWhileResettingCopiesIsNotALostLiveWrite()
        {
            StateTreiStatusService.SetSynced(60);
            StateSnapshotService.GetSlots();
            StoreBufferPoolTests.Misshape(DbContext.DB_Snapshot, DbContext.RSRV_SNAPSHOT_MANIFEST, 1, "Height");
            using var watch = NodeStateFaultException.Watching();
            StateSnapshotService.RetakeAfterMissedChange();
            Assert.True(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
            Assert.False(watch.StoreFailed);
            Assert.Null(watch.Seen);
            Assert.ThrowsAny<Exception>(() => SnapshotManifest.GetManifest()!.FindById(1));
            Assert.NotNull(watch.Seen);
        }

        [Fact]
        public async Task ADeletionThatCannotBeRecordedLeavesNoUsableSlot()
        {
            for (long h = 1; h <= 60; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(60);
            foreach (var height in new[] { 40, 50, 60 })
                await StateSnapshotService.UpdateCycleAsync(height, $"hash-{height}");
            Assert.All(StateSnapshotService.GetSlots(), slot => Assert.Equal(SnapshotSlotStatus.Valid, slot.Status));
            var writes = 0;
            DbContext.DB_Snapshot = WatchedStore.InPlaceOf(DbContext.DB_Snapshot, DbContext.RSRV_DB_SNAPSHOT, (method, name) =>
            {
                if (name == DbContext.RSRV_STATE_TOMBSTONES && method == "Insert" && ++writes == 1)
                    throw new IOException("The deletion could not be saved.");
            });

            using (StateWriteContext.WritingAt(61))
                StateTombstone.Record(StateTombstone.COLL_SCSTATE, "removed");
            Assert.Equal(1, writes);
            Assert.Null(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
            Assert.All(StateSnapshotService.GetSlots(), slot => Assert.Equal(SnapshotSlotStatus.Invalid, slot.Status));
            Assert.Null(StateSnapshotService.PickVerifiedSlotForRestore(61));
            Assert.True(StateTreiStatusService.IsSynced());
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(false, true, true)]
        [InlineData(true, false, true)]
        public async Task AFailedDeletionAndSlotWriteRequireFreshCopiesEvenAfterReopening(bool reopen, bool reserve, bool statusFails)
        {
            for (long h = 1; h <= 60; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(60);
            foreach (var height in new[] { 40, 50, 60 })
                await StateSnapshotService.UpdateCycleAsync(height, $"hash-{height}");
            await StateSnapshotService.UpdateAnchorCycleAsync(60, "hash-60", SnapshotManifest.AnchorSlot100);
            var slots = StateSnapshotService.GetSlots();
            Assert.Equal(4, slots.Count);
            Assert.All(slots, slot => Assert.Equal(SnapshotSlotStatus.Valid, slot.Status));
            int deletions = 0, invalidations = 0;
            bool writable = false;
            DbContext.DB_Snapshot = WatchedStore.InPlaceOf(DbContext.DB_Snapshot, DbContext.RSRV_DB_SNAPSHOT, (method, name) =>
            {
                if (writable) return;
                if (method == "Insert" && name == (reserve ? DbContext.RSRV_RESERVE_STATUS_CHANGES : DbContext.RSRV_STATE_TOMBSTONES))
                {
                    deletions++;
                    throw new IOException("Could not save the deletion.");
                }
                if (method == "Upsert" && name == DbContext.RSRV_SNAPSHOT_MANIFEST)
                {
                    invalidations++;
                    throw new IOException("Could not update a snapshot slot.");
                }
            });
            var prior = StateTreiStatusService.BeforeMarkWriteForTests;
            var failedWrites = 0;
            try
            {
                if (statusFails)
                    StateTreiStatusService.BeforeMarkWriteForTests = status =>
                    {
                        if (status.SnapshotResetRequired != true) return;
                        failedWrites++;
                        throw new IOException("Could not write the local mark.");
                    };
                using (StateWriteContext.WritingAt(61))
                {
                    if (reserve) ReserveStatusChange.Record(new ReserveTransactions { Id = Guid.NewGuid() });
                    else StateTombstone.Record(StateTombstone.COLL_SCSTATE, "removed");
                }
                Assert.True(deletions > 0);
                Assert.True(invalidations > 0);
                if (statusFails) Assert.True(failedWrites > 0);
                Assert.True(StateTreiStatusService.IsSynced());
                Assert.True(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
                Assert.False(StateSnapshotService.HasValidSlot());
                Assert.Null(StateSnapshotService.PickVerifiedSlotForRestore(61));
                Assert.False(StateSnapshotService.RestoreSlotToLive(slots[0].SlotId));
                await StateSnapshotService.UpdateCycleAsync(62, "hash-62");
                await StateSnapshotService.UpdateAnchorCycleAsync(63, "hash-63", SnapshotManifest.AnchorSlot100);
                Assert.All(SnapshotManifest.GetManifest()!.FindAll(), slot => Assert.True(slot.Height <= 60));
                Assert.True(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
            }
            finally { StateTreiStatusService.BeforeMarkWriteForTests = prior; }

            if (reserve)
            {
                StateTreiStatusService.SetFailed("A separate failed operation.");
                Assert.True(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
                StateTreiStatusService.SetRebuildStarted();
                Assert.True(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
                StateTreiStatusService.SetSynced(61);
                Assert.True(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
            }
            if (reopen)
            {
                DbContext.CloseDB();
                DbContext.Initialize();
            }
            else
            {
                Assert.False(StateSnapshotService.HasValidSlot());
                writable = true;
            }
            if (!statusFails || !reopen) Assert.True(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
            Assert.Null(StateSnapshotService.PickSlotForRestore(61));
            Assert.Null(StateTreiStatusService.GetStatus()!.SnapshotResetRequired);
            Assert.All(StateSnapshotService.GetSlots(), slot => Assert.Equal(SnapshotSlotStatus.Invalid, slot.Status));
            Assert.False(StateSnapshotService.HasValidSlot());
            await StateSnapshotService.UpdateCycleAsync(70, "hash-70");
            var fresh = Assert.Single(StateSnapshotService.GetSlots(), s => s.Status == SnapshotSlotStatus.Valid);
            Assert.Equal(70, fresh.Height);
            Assert.Null(StateSnapshotService.PickSlotForRestore(61));
        }

        [Fact]
        public async Task ARequiredSnapshotResetDoesNotStopFreshSyncCopies()
        {
            for (long h = 1; h <= 50; h++) Globals.LastBlock = AddBlock(h);
            Assert.Null(StateTreiStatusService.GetStatus());
            await StateSnapshotService.UpdateCycleAsync(40, "hash-40");
            Assert.True(StateSnapshotService.HasValidSlot());
            StateTreiStatusService.SetSnapshotReset(true);
            await StateSnapshotService.UpdateCycleAsync(50, "hash-50");
            Assert.Null(StateSnapshotService.PickSlotForRestore(40));
            Assert.Equal(50, StateSnapshotService.PickSlotForRestore(50)?.Height);
        }

        [Fact]
        public void AReadFailureWhileMarkingRepairedKeepsTheRepairAndThePendingReset()
        {
            StateTreiStatusService.SetFailed("Requires repair");
            StateTreiStatusService.SetSnapshotReset(true);
            bool readable = false;
            DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, name) =>
            {
                if (!readable && method == "Query" && name == "state_trei_status")
                    throw new IOException("The status record cannot be read yet.");
            });
            StateTreiStatusService.SetSynced(60);
            readable = true;
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.True(StateTreiStatusService.WriteBeforeStop());
            DbContext.CloseDB();
            DbContext.Initialize();
            var saved = StateTreiStatusService.GetStatus()!;
            Assert.True(saved.IsSynced);
            Assert.Equal(60, saved.LastSyncedHeight);
            Assert.True(saved.SnapshotResetRequired);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARebuildCanReplaceAStatusWhoseQueryFailsWithoutRevivingOldCopies(bool cannotInvalidate)
        {
            for (long h = 1; h <= 50; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(50);
            await StateSnapshotService.UpdateCycleAsync(40, "hash-40");
            Assert.True(StateSnapshotService.HasValidSlot());
            StateTreiStatusService.SetSnapshotReset(true);
            bool readable = false;
            DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, name) =>
            {
                if (!readable && method == "Query" && name == "state_trei_status")
                    throw new IOException("The status table cannot be read before the rebuild.");
            });
            if (cannotInvalidate)
            {
                DbContext.DB_Snapshot = WatchedStore.InPlaceOf(DbContext.DB_Snapshot, DbContext.RSRV_DB_SNAPSHOT, (method, name) =>
                {
                    if (!readable && method == "Upsert" && name == DbContext.RSRV_SNAPSHOT_MANIFEST)
                        throw new IOException("The snapshot table cannot be marked before the rebuild.");
                });
            }
            StateTreiStatusService.SetRebuildStarted();
            readable = true;
            var status = StateTreiStatusService.GetStatus()!;
            Assert.True(status.RebuildInProgress);
            Assert.Equal(cannotInvalidate ? true : (bool?)null, status.SnapshotResetRequired);
            Assert.Null(StateSnapshotService.PickSlotForRestore(50));
            Assert.DoesNotContain(SnapshotManifest.GetManifest()!.FindAll(), slot => slot.Status == SnapshotSlotStatus.Valid);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RetryingTheResetKeepsTheStoredSyncRecord(bool required)
        {
            StateTreiStatusService.SetSynced(51);
            if (!required) StateTreiStatusService.SetSnapshotReset(true);
            var prior = StateTreiStatusService.GetStatus()!;
            var reads = 0;
            DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, name) =>
            {
                if (method == "Query" && name == "state_trei_status" && ++reads == 1)
                    throw new IOException("The first status query failed.");
            });
            StateTreiStatusService.SetSnapshotReset(required);
            Assert.True(reads > 1);
            DbContext.CloseDB();
            DbContext.Initialize();
            var saved = StateTreiStatusService.GetStatus()!;
            Assert.Equal((prior.IsSynced, prior.LastSyncedHeight, prior.LastSyncTime), (saved.IsSynced, saved.LastSyncedHeight, saved.LastSyncTime));
            Assert.Equal(required ? true : (bool?)null, saved.SnapshotResetRequired);
        }

        [Fact]
        public void AnEmptyTableIsCheckedAtBothEndsOfEachIndex()
        {
            const string table = VerifiedXCore.Privacy.PrivacyDbContext.PRIV_POOL_STATE;
            var pool = DbContext.DB_Privacy.GetCollection(table);
            pool.EnsureIndex("Height");
            pool.EnsureIndex("ByName", LiteDB.BsonExpression.Create("LOWER($.Name)"));
            pool.Insert(new LiteDB.BsonDocument { ["_id"] = "first", ["Height"] = 1, ["Name"] = "Alice" });
            var reads = new List<(string Key, int Order)>();
            bool cleared = false;
            DbContext.DB_Privacy = WatchedStore.InPlaceOf(DbContext.DB_Privacy, DbContext.RSRV_DB_PRIVACY,
                (method, name) => { if (method == "DeleteMany" && name == table) cleared = true; },
                onQuery: (name, query) =>
                {
                    if (cleared && name == table && query.OrderBy != null)
                        reads.Add((query.OrderBy.Source, query.Order));
                });
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(cleared);
            Assert.Empty(DbContext.DB_Privacy.GetCollection(table).FindAll());
            foreach (var key in new[] { "$._id", "$.Height", "LOWER($.Name)" })
            {
                Assert.Contains((key, LiteDB.Query.Ascending), reads);
                Assert.Contains((key, LiteDB.Query.Descending), reads);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATableStillContainingARowAfterClearStopsTheRepairBeforeReplay(bool restore)
        {
            for (long h = 0; h <= 45; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(45);
            if (restore) await StateSnapshotService.UpdateCycleAsync(45, Globals.LastBlock.Hash);
            Globals.LastBlock = AddBlock(46);
            const string name = VerifiedXCore.Privacy.PrivacyDbContext.PRIV_POOL_STATE;
            var pool = DbContext.DB_Privacy.GetCollection(name);
            pool.Insert(new LiteDB.BsonDocument { ["_id"] = "left", ["Height"] = 46 });
            pool.EnsureIndex("Height");
            var clears = 0;
            DbContext.DB_Privacy = WatchedStore.InPlaceOf(DbContext.DB_Privacy, DbContext.RSRV_DB_PRIVACY, (method, table) =>
            {
                if (method == "DeleteMany" && table == name) clears++;
            }, keepRowsOnClear: name);
            int replayed = 0;
            StateData.ApplyStepForTests = _ => replayed++;
            try
            {
                var ok = restore ? await SnapshotRestoreUtility.TryRestoreAsync(46) : await BlockRollbackUtility.ResetTreis();
                Assert.Equal(1, clears);
                Assert.False(ok);
                Assert.Equal(0, replayed);
                Assert.NotNull(DbContext.DB_Privacy.GetCollection(name).FindById("left"));
                Assert.False(StateTreiStatusService.IsSynced());
                Assert.Contains(name, StateTreiStatusService.GetStatus()!.LastFailureReason);
            }
            finally { StateData.ApplyStepForTests = null; }
        }

        [Theory]
        [InlineData(false, true, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        [InlineData(true, true, true)]
        public async Task AFailedClear_StopsBeforeReplay_AndCanBeRetried(bool restore, bool contracts, bool attestations)
        {
            for (long h = 0; h <= 45; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(45);
            if (restore)
            {
                await StateSnapshotService.UpdateCycleAsync(45, Globals.LastBlock.Hash);
                Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(45));
            }
            Globals.LastBlock = AddBlock(46);
            // The last table group must still be cleared after either earlier failure.
            var pool = DbContext.DB_Privacy.GetCollection(VerifiedXCore.Privacy.PrivacyDbContext.PRIV_POOL_STATE);
            pool.Insert(new LiteDB.BsonDocument { ["_id"] = "before" });
            var prior = (DbContext.DB_SmartContractStateTrei, DbContext.DB_BtcAttest);
            var closed = new LiteDB.LiteDatabase(Path.Combine(_tempRoot, "closed.db"));
            closed.Dispose();
            Task<bool> Run() => restore ? SnapshotRestoreUtility.TryRestoreAsync(46) : BlockRollbackUtility.ResetTreis();
            var replayed = 0;
            StateData.ApplyStepForTests = _ => replayed++;
            try
            {
                if (contracts) DbContext.DB_SmartContractStateTrei = closed;
                if (attestations) DbContext.DB_BtcAttest = closed;
                Assert.False(await Run());
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                (DbContext.DB_SmartContractStateTrei, DbContext.DB_BtcAttest) = prior;
            }
            Assert.Equal(0, replayed);

            Assert.Null(pool.FindById("before"));
            var failed = StateTreiStatusService.GetStatus()!;
            Assert.False(failed.IsSynced);
            Assert.True(restore ? failed.RestoreDestroyed : failed.RebuildInProgress);
            if (contracts) Assert.Contains("SmartContractStateTrei", failed.LastFailureReason);
            if (attestations) Assert.Contains("BtcAttest", failed.LastFailureReason);

            // Reopen the stores and have startup recover the stop from the saved status.
            DbContext.CloseDB();
            SnapshotRestoreUtility.ClearStateDestroyed();
            StartupService.StartupDatabase();
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.False(StateTreiStatusService.IsSynced());
            Assert.True(await Run());
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.Equal(46, Globals.LastBlock.Height);
        }

        [Fact]
        public async Task FailedReplay_LeavesTheTipOnTheStoredChain_AndStopsValidation()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();

            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));

            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.Equal(BlockchainData.GetLastBlock()!.Height, Globals.LastBlock.Height);
            Assert.Equal(48, Globals.LastBlock.Height);   // blocks 49 and 50 were deleted; the in-memory tip is not left on them
            Assert.False(StateTreiStatusService.IsSynced());

            // The old branch's next block is not accepted over the gap, on the wiped state.
            var next = new Block { Height = 51, Hash = "hash-51", PrevHash = "hash-50", Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() };
            Assert.False(await BlockValidatorService.ValidateBlock(next, true));
            var onStoredTip = new Block { Height = 49, Hash = "hash-49b", PrevHash = "hash-48", Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() };
            Assert.False(await BlockValidatorService.ValidateBlock(onStoredTip, true));
        }

        /// <summary>
        /// A store that is full for a moment while a block is replayed delays the restore, which then succeeds. One that stays full fails
        /// it, as any fault of this node's storage does.
        /// </summary>
        [Theory]
        [InlineData(500, true)]
        [InlineData(4_000, false)]
        public async Task AStoreFullWhileABlockIsReplayed_FailsTheRestore_OnlyWhenItStaysFull(int fullMs, bool good)
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Globals.ValidatorBondHeight = _priorBondHeight;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45);
            for (long h = 46; h <= 48; h++) AddBlock(h);
            var patience = StoreRoom.PatienceMs;
            StoreRoom.PatienceMs = good ? 20_000 : 200;
            var full = 0;
            StateData.ApplyStepForTests = height =>
            {
                if (height != 47) return;
                full++;
                var store = new FullStoreTests.Full(DbContext.DB_WorldStateTrei);
                _ = Task.Run(async () => { await Task.Delay(fullMs); store.Dispose(); });
            };
            try
            {
                Assert.Equal(good, await SnapshotRestoreUtility.TryRestoreAsync(48));
                Assert.Equal(1, full);
                Assert.Equal(good, StateTreiStatusService.IsSynced());
                Assert.Equal(!good, SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                StoreRoom.PatienceMs = patience;
                if (!good) await Task.Delay(fullMs); // (the store closes with no query open)
            }
        }

        /// <summary>What a restore, a rebuild of the state and one of the withdrawal store read beside the blocks' own apply is waited for too.</summary>
        [Theory]
        [InlineData("restored")]
        [InlineData("rebuilt")]
        [InlineData("withdrawals rebuilt")]
        public async Task WhatReplaysBlocks_WaitsForAStoreThatIsFullForAMoment(string done)
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Globals.ValidatorBondHeight = _priorBondHeight;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45);
            for (long h = 46; h <= 48; h++) AddBlock(h);
            Globals.LastBlock = BlockchainData.GetLastBlock()!;
            var patience = StoreRoom.PatienceMs;
            StoreRoom.PatienceMs = 20_000;
            var ended = Task.CompletedTask;
            void FullForAMoment(LiteDB.LiteDatabase db)
            {
                var store = new FullStoreTests.Full(db);
                ended = Task.Run(async () => { await Task.Delay(400); store.Dispose(); });
            }
            try
            {
                if (done == "restored")
                {
                    StateData.ApplyStepForTests = height => { if (height == 46) FullForAMoment(DbContext.DB_Reserve); }; // asked for what falls due, after the apply
                    Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(48));
                }
                else if (done == "rebuilt")
                {
                    StateData.ApplyStepForTests = height => { if (height == 48) FullForAMoment(DbContext.DB_Wallet); }; // asked for the accounts, after the last block
                    Assert.True(await BlockRollbackUtility.ResetTreis());
                }
                else
                {
                    FullForAMoment(DbContext.DB); // the blocks
                    Assert.True((await VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test")) is { Success: true, Errors: 0 });
                }
                Assert.True(StateTreiStatusService.IsSynced());
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                StoreRoom.PatienceMs = patience;
                await ended;
            }
        }

        /// <summary>
        /// A restore brings the withdrawal store back as the slot held it: it does not clear a rebuild left unfinished
        /// (blocks stay held until a rebuild finishes).
        /// </summary>
        [Fact]
        public async Task SuccessfulRestore_LeavesAnUnfinishedWithdrawalStoreRebuildUnfinished()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Globals.ValidatorBondHeight = _priorBondHeight;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45);
            for (long h = 46; h <= 48; h++) AddBlock(h);
            VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.SetUnfinishedForTests(true);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(48));
            Assert.True(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsUnfinished);
            VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.SetUnfinishedForTests(false);
        }

        /// <summary>
        /// A store a block's apply lost a write to needs the state rebuilt with it. A restore that wipes both, copies them
        /// back from one slot and replays every block above it lifts that; one whose replay fails does not.
        /// </summary>
        [Fact]
        public async Task SuccessfulRestore_RebuildsAStoreThatNeededTheStateRebuilt_AFailedOneDoesNot()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.MarkNeedsStateRebuild("test");
            try
            {
                Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));
                Assert.True(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsUnfinished);

                Globals.ValidatorBondHeight = _priorBondHeight;
                BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45);
                for (long h = 46; h <= 48; h++) AddBlock(h);
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(48));
                Assert.False(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsUnfinished);
                Assert.False(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.HoldsBlocks());
            }
            finally { VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.ClearNeedsStateRebuildForTests(); }
        }

        /// <summary>
        /// D37: a caster's fork self-heal rolled the tip back on its own flag while a desync reconcile, a readiness recovery
        /// or a fork-correction reorg on the same node held the recovery interlock; two writers that each read the tip
        /// before either removed it reversed its payment twice in state (the sender refunded twice). The self-heal now
        /// takes the same interlock: while another recovery holds it, it stands down and rolls nothing back.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task CasterForkSelfHeal_WhileAnotherRecoveryHoldsTheInterlock_RollsNothingBack()
        {
            const string sender = "xSelfHealSender00000000000000000001";
            const string recipient = "xSelfHealRecipient000000000000000001";
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender, Balance = 100M, Nonce = 1 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = recipient, Balance = 10M });
            AddBlock(4);
            var tip = new Block
            {
                Height = 5, Hash = "hash-5", PrevHash = "hash-4", StateRoot = "root-5", Timestamp = TimeUtil.GetTime(),
                Transactions = new List<Transaction>
                {
                    new Transaction { Hash = "pay-1", FromAddress = sender, ToAddress = recipient, Amount = 10M, Fee = 0.0001M, TransactionType = TransactionType.TX, Height = 5 },
                },
            };
            BlockchainData.GetBlocks().InsertSafe(tip);
            Globals.LastBlock = tip;

            ForkRecoveryUtility.SetRecoveryInProgressForTests(true);   // a RecoverAsync / ReorgToBranch is mid-rollback
            try
            {
                var selfHeal = typeof(VerifiedXCore.Nodes.BlockcasterNode).GetMethod("ForkRecoveryAsync",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                await (Task)selfHeal.Invoke(null, new object[] { 5L })!;
                Assert.True(ForkRecoveryUtility.IsRecoveryInProgress);   // the holder's interlock is left as it was
            }
            finally { ForkRecoveryUtility.SetRecoveryInProgressForTests(false); }

            Assert.Equal(100M, StateData.GetSpecificAccountStateTrei(sender)!.Balance);     // no refund from a second writer
            Assert.Equal(10M, StateData.GetSpecificAccountStateTrei(recipient)!.Balance);
            Assert.NotNull(BlockchainData.GetBlockByHeight(5));                             // the tip is left to the holder
            Assert.Equal(5, Globals.LastBlock.Height);
        }

        /// <summary>
        /// While the withdrawal store is unfinished (blocks are held, so the node falls behind on purpose), fork recovery
        /// waits: rolling back or restoring then would stop the rebuild that makes the store whole. Afterwards it runs.
        /// </summary>
        [Fact]
        public async Task ForkRecovery_WaitsWhileTheWithdrawalStoreIsUnfinished()
        {
            for (long h = 1; h <= 5; h++) AddBlock(h);
            Globals.LastBlock = BlockchainData.GetBlocks().FindOne(x => x.Height == 5);
            VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.SetUnfinishedForTests(true);
            try
            {
                Assert.False(await ForkRecoveryUtility.RecoverAsync(5, "test"));
                Assert.False(await ForkRecoveryUtility.ReorgToBranchAsync(5, "other-5", "127.0.0.1", "test"));
                Assert.False(await ForkRecoveryUtility.DeepReorgAsync(5, "other-5", "127.0.0.1", "test"));
                Assert.Equal(5, Globals.LastBlock.Height);
                Assert.NotNull(BlockchainData.GetBlocks().FindOne(x => x.Height == 5));   // nothing rolled back
                Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
            }
            finally { VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.SetUnfinishedForTests(false); }
        }

        [Fact]
        public async Task ARestoreThatStopsAfterRemovingBlocks_HasAlreadyDroppedTheirDeletionRecords()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            var tombstones = StateTombstone.GetTombstones()!;
            tombstones.Insert(new StateTombstone { SourceColl = StateTombstone.COLL_SCSTATE, Key = "kept", Height = 47 });
            tombstones.Insert(new StateTombstone { SourceColl = StateTombstone.COLL_SCSTATE, Key = "removed-branch", Height = 49 });

            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48)); // ends early, after blocks 49 and 50 are gone

            Assert.Equal(new[] { "kept" }, tombstones.FindAll().Select(x => x.Key).ToArray());
        }

        [Fact]
        public async Task SuccessfulRestore_DoesNotStopValidation_AndClearsAnEarlierFailure()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);

            // Under the settings the slot was taken with, and with the missing block back, the restore succeeds and lifts the stop.
            Globals.ValidatorBondHeight = _priorBondHeight;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45); // re-added in height order, as a chain is stored
            for (long h = 46; h <= 48; h++) AddBlock(h);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(48));
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.Equal(48, Globals.LastBlock.Height);
            Assert.True(StateTreiStatusService.IsSynced());
        }

        [Fact]
        public async Task TheStop_KeepsTheNodeOutOfProduction_AndOutlivesARestart()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));
            Assert.False(Globals.ProducerReady);

            // A restart forgets the in-memory flag; the recorded status brings it back.
            SnapshotRestoreUtility.ClearStateDestroyed();
            SnapshotRestoreUtility.RecallStateDestroyed();
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);

            // A later failure reason (an improper shutdown flagged at startup) does not drop it.
            SnapshotRestoreUtility.ClearStateDestroyed();
            StateTreiStatusService.SetFailed("Improper shutdown.");
            SnapshotRestoreUtility.RecallStateDestroyed();
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);

            // A state that is merely unverified (synced once, then flagged) is not stopped.
            SnapshotRestoreUtility.ClearStateDestroyed();
            StateTreiStatusService.SetSynced(48);
            StateTreiStatusService.SetFailed("Improper shutdown.");
            SnapshotRestoreUtility.RecallStateDestroyed();
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Fact]
        public void ACrashMidRestore_StillStopsTheNodeAfterTheRestart()
        {
            // The restore marked the state before its wipe, then the process died before it finished.
            StateTreiStatusService.SetFailed("Snapshot restore in progress (slot 1 -> 48).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            StateTreiStatusService.SetFailed("Improper shutdown.");

            SnapshotRestoreUtility.RecallStateDestroyed();

            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Fact]
        public async Task AReplayRangeWithAMissingBlock_IsNotARestoredState()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Globals.ValidatorBondHeight = _priorBondHeight; // every block present replays; block 46 is still missing

            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));

            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.False(StateTreiStatusService.IsSynced());
        }

        [Fact]
        public async Task ARebuildOverAGappedBlockStore_DoesNotLiftTheStop()
        {
            for (long h = 0; h <= 5; h++) if (h != 3) AddBlock(h);
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 5).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            SnapshotRestoreUtility.RecallStateDestroyed();

            Assert.False(await BlockRollbackUtility.ResetTreis());
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.False(StateTreiStatusService.IsSynced());

            // A store missing its first heights (from genesis) does not lift it either.
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height < 3);
            for (long h = 3; h <= 5; h++) if (BlockchainData.GetBlocks().FindOne(x => x.Height == h) == null) AddBlock(h);
            Assert.False(await BlockRollbackUtility.ResetTreis());
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);

            // With every block from genesis, the rebuild succeeds and lifts the stop.
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height >= 0);
            for (long h = 0; h <= 5; h++) AddBlock(h);
            Assert.True(await BlockRollbackUtility.ResetTreis());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.True(StateTreiStatusService.IsSynced());
        }

        /// <summary>
        /// A record that cannot be read may hold a restore's stop: a rebuild over it has to find a block of every height, as one over that stop
        /// has. A failure the chain itself causes strands no node after it either.
        /// </summary>
        [Theory]
        [InlineData("every block", true)]
        [InlineData("a block is missing", false)]
        [InlineData("a transaction fails on every node", false)]
        public async Task ARebuildOverARecordThatCannotBeRead_NeedsABlockOfEveryHeight(string store, bool rebuilt)
        {
            var missing = store == "a block is missing";
            for (long h = 0; h <= 5; h++)
            {
                if (missing && h == 3) continue;
                if (h != 4) { AddBlock(h); continue; }
                BlockchainData.GetBlocks().InsertSafe(new Block
                {
                    Height = 4, Hash = "hash-4", PrevHash = "hash-3", StateRoot = "root-4", Timestamp = TimeUtil.GetTime(),
                    Transactions = new List<Transaction> { new Transaction { Hash = "tx-4", FromAddress = "xA", ToAddress = "xB", Amount = 0M, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime() } },
                });
            }
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 5).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            ProbationWhileRunningTests.DamageTheRecord();
            ProbationWhileRunningTests.StartAgain();
            if (store.StartsWith("a transaction"))
                StateData.ApplyStepForTests = h => { if (h == 4) throw new ArgumentException("unreadable field"); }; // what the data causes, on every node
            try { Assert.Equal(rebuilt, await BlockRollbackUtility.ResetTreis()); }
            finally { StateData.ApplyStepForTests = null; }

            Assert.Equal(rebuilt, StateTreiStatusService.IsSynced());
            var status = StateTreiStatusService.GetStatus()!;
            Assert.Equal((missing, missing), (status.RestoreDestroyed == true, status.RebuildInProgress == true));
            SnapshotRestoreUtility.RecallStateDestroyed(); // the next start
            Assert.Equal(missing, SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        /// <summary>A rebuild of a destroyed state that replays every block, with failures the chain itself causes alone, lets the node go on at once.</summary>
        [Fact]
        public async Task ARebuildOfADestroyedState_WithFailuresTheChainCauses_LiftsTheStopAtOnce()
        {
            for (long h = 0; h <= 5; h++) AddBlock(h);
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 5).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            SnapshotRestoreUtility.RecallStateDestroyed();
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            StateData.ApplyStepForTests = h => { if (h == 4) throw new ArgumentException("unreadable field"); };
            try { Assert.False(await BlockRollbackUtility.ResetTreis()); }
            finally { StateData.ApplyStepForTests = null; }

            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            var status = StateTreiStatusService.GetStatus()!;
            Assert.Equal((false, false, false), (status.IsSynced, status.RestoreDestroyed == true, status.RebuildInProgress == true));
        }

        [Fact]
        public async Task ARebuildWhereATransactionHitsAStorageFault_DoesNotLiftTheStop()
        {
            for (long h = 0; h <= 5; h++)
            {
                if (h != 3) { AddBlock(h); continue; }
                BlockchainData.GetBlocks().InsertSafe(new Block
                {
                    Height = 3, Hash = "hash-3", PrevHash = "hash-2", StateRoot = "root-3", Timestamp = TimeUtil.GetTime(),
                    Transactions = new List<Transaction> { new Transaction { Hash = "tx-3", FromAddress = "xA", ToAddress = "xB", Amount = 0M, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime() } },
                });
            }
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 5).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            SnapshotRestoreUtility.RecallStateDestroyed();

            var hits = 0;
            StateData.TxApplyForTests = tx => { if (tx.Hash == "tx-3") { hits++; throw new System.IO.IOException("disk read failed"); } };
            try
            {
                Assert.Single(BlockchainData.GetBlocks().FindOne(x => x.Height == 3).Transactions);
                var rebuilt = await BlockRollbackUtility.ResetTreis();
                Assert.Equal(1, hits);
                Assert.False(rebuilt); // the transaction's state is missing: not the network's
                Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            }
            finally { StateData.TxApplyForTests = null; }

            // The same chain without the fault rebuilds and lifts the stop.
            Assert.True(await BlockRollbackUtility.ResetTreis());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Fact]
        public void TheStop_IsRecalledWhenTheDatabaseOpens_BeforeAnyBlockCanArrive()
        {
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 48).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            DbContext.CloseDB();
            SnapshotRestoreUtility.ClearStateDestroyed(); // a fresh process

            StartupService.StartupDatabase();

            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Fact]
        public async Task NoUsableSlot_IsNotADestroyedState()
        {
            for (long h = 1; h <= 3; h++) Globals.LastBlock = AddBlock(h);

            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(2)); // nothing wiped, nothing deleted

            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.Equal(3, Globals.LastBlock.Height);
        }
    }
}
