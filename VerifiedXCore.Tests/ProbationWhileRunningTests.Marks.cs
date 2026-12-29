using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node marks its state when its storage failed, which is when the write of the mark fails too. The mark counts in the process all the
    /// same, for whatever asks, and is written once the storage takes it.
    /// </summary>
    public partial class ProbationWhileRunningTests
    {
        private static ILiteCollection<BsonDocument> StoredStatus => DbContext.DB_AccountStateTrei.GetCollection("state_trei_status");

        private const string Reason = "a write of a block failed";

        /// <summary>The status store refuses a record with <see cref="Reason"/>, as its database does it: another has it, and only one may.</summary>
        private static void RefuseTheMark()
        {
            StoredStatus.EnsureIndex("LastFailureReason", unique: true);
            StoredStatus.Insert(new BsonDocument { ["_id"] = 2, ["LastFailureReason"] = Reason });
        }

        /// <summary>What a process that starts knows of the record: nothing.</summary>
        internal static void StartAgain()
        {
            foreach (var kept in new[] { "_lastRead", "_held" })
                typeof(StateTreiStatusService).GetField(kept, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, null);
        }

        /// <summary>Damages the stored record so that it cannot be read, and gives what puts it right.</summary>
        internal static Action DamageTheRecord()
        {
            var row = StoredStatus.FindById(1);
            var height = row["LastSyncedHeight"];
            row["LastSyncedHeight"] = "not a number";
            Assert.True(StoredStatus.Update(row));
            return () => { row["LastSyncedHeight"] = height; Assert.True(StoredStatus.Update(row)); };
        }

        private static void Mark(string kind)
        {
            if (kind == "failed") StateTreiStatusService.SetFailed(Reason);
            else if (kind == "missing writes") StateTreiStatusService.SetIncompleteApply(Reason);
            else if (kind == "burn cut off") Assert.False(StateTreiStatusService.SetBurnCutOff(Reason));                 // (it answers whether it was written)
            else Assert.False(StateTreiStatusService.SetSlashDigestOutvoted(Globals.LastBlock.Height, Reason));
        }

        [Theory]
        [InlineData("failed", true)]
        [InlineData("missing writes", true)]
        [InlineData("burn cut off", false)]
        [InlineData("outvoted", false)]
        public async Task AMarkThatCannotBeWritten_CountsAtOnce_AndIsWrittenOnceItCan(string kind, bool canServe)
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            Assert.Equal(("true", "true"), Answers());
            var again = StateTreiStatusService.WriteAgainMs;
            try
            {
                StateTreiStatusService.WriteAgainMs = 50;
                RefuseTheMark();
                Mark(kind);
                Assert.True(StoredStatus.FindById(1)["IsSynced"].AsBoolean);                                             // the store did refuse it
                Assert.Equal((false, Reason), (StateTreiStatusService.IsSynced(), StateTreiStatusService.GetStatus()!.LastFailureReason));
                Assert.Equal((canServe ? "probation" : "false", "false"), Answers());
                Assert.True(BlockValidatorService.GetProbationStatus().Active);
                Assert.Equal(kind != "failed", StateTreiStatusService.HoldsStateAppliedThroughDown());
                Assert.Equal(kind is "missing writes" or "burn cut off", StateTreiStatusService.NeedsRepair());
                Assert.Equal(kind == "burn cut off", StateTreiStatusService.HeldForBurnRepair());
                Assert.Equal(kind == "outvoted" ? Reason : null, StateTreiStatusService.SlashDigestOutvoted());
                await StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height);                                   // no copy is made of such a state
                Assert.False(StateSnapshotService.HasValidSlot());

                await Task.Delay(200);
                Assert.True(StoredStatus.FindById(1)["IsSynced"].AsBoolean);
                StoredStatus.Delete(2);                                                                                  // the storage is back
                for (var i = 0; i < 200 && StoredStatus.FindById(1)["IsSynced"].AsBoolean; i++) await Task.Delay(50);
                var written = StoredStatus.FindById(1);
                Assert.Equal((false, Reason), (written["IsSynced"].AsBoolean, written["LastFailureReason"].AsString));
                Assert.Equal((kind is "missing writes" or "burn cut off", kind == "burn cut off", kind == "outvoted"),
                    (written["IncompleteApply"] == true, written["BurnCutOff"] == true, written["SlashDigestOutvoted"] == Reason));
                Assert.Equal((canServe ? "probation" : "false", "false"), Answers());
            }
            finally
            {
                StateTreiStatusService.WriteAgainMs = again;
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>The marks a block's apply makes, where a step of it fails for this node's storage and the mark's own write fails with it.</summary>
        [Fact]
        public async Task ABlockAppliedInPart_WhileNothingCanBeWritten_LeavesTheNodeOnProbation()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = "due-payment", FromAddress = From, ToAddress = To, Amount = 1M, Height = 1, ConfirmTimestamp = 1,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            });
            try
            {
                StateData.SettleRowForTests = _ => throw new IOException("the disk");
                StateTreiStatusService.BeforeMarkWriteForTests = _ => throw new IOException("the disk");
                await TakeBlocks(1);
                Assert.True(StoredStatus.FindById(1)["IsSynced"].AsBoolean);
                Assert.True(StateTreiStatusService.NeedsRepair());
                Assert.False(Globals.ProducerReady);
                Assert.Equal(("probation", "false"), Answers());
            }
            finally
            {
                StateData.SettleRowForTests = null;
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>A mark held in the process is lifted by what lifts a written one, and by nothing else; it is not written after that.</summary>
        [Fact]
        public async Task AMarkHeldInTheProcess_IsLiftedAsAWrittenOneIs()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            var again = StateTreiStatusService.WriteAgainMs;
            try
            {
                StateTreiStatusService.WriteAgainMs = 300_000;
                // Missing writes: no number of clean blocks repairs them. A rebuild that starts, and one that ends, do.
                StateTreiStatusService.BeforeMarkWriteForTests = _ => throw new IOException("the disk");
                StateTreiStatusService.SetIncompleteApply(Reason);
                await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS + 1);
                Assert.True(StateTreiStatusService.NeedsRepair());
                Assert.True(StoredStatus.FindById(1)["IsSynced"].AsBoolean);
                StateTreiStatusService.SetFailed("a later failure");                                                     // keeps the one before it
                Assert.True(StateTreiStatusService.NeedsRepair());
                StateTreiStatusService.SetRebuildStarted();
                Assert.Equal((false, (bool?)true, (bool?)null), (StateTreiStatusService.IsSynced(), StateTreiStatusService.GetStatus()!.RebuildInProgress, StateTreiStatusService.GetStatus()!.IncompleteApply));
                StateTreiStatusService.EndRebuildWithFailures("transactions of a replayed block failed", nodeLocalFault: false);  // over, though that cannot be written
                Assert.Equal((false, (bool?)null), (StateTreiStatusService.IsSynced(), StateTreiStatusService.GetStatus()!.RebuildInProgress));
                Assert.True(StoredStatus.FindById(1)["RebuildInProgress"].AsBoolean);
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
                Assert.True(StateTreiStatusService.IsSynced());

                // A failure without missing writes: enough clean blocks lift it, as they lift a written one.
                StateTreiStatusService.WriteAgainMs = 50;
                StateTreiStatusService.SetFailed(Reason);
                Assert.False(StateTreiStatusService.IsSynced());
                await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS);
                Assert.True(StateTreiStatusService.IsSynced());
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                await Task.Delay(300);
                Assert.True(StoredStatus.FindById(1)["IsSynced"].AsBoolean);
            }
            finally
            {
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                StateTreiStatusService.WriteAgainMs = again;
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>
        /// A record that cannot be read now is answered as it was last read, in its own database alone. A mark made meanwhile drops nothing the
        /// stored one says, also where this process never read it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARecordThatCannotBeRead_LiftsNoMark(bool readBefore)
        {
            await Start();
            StateTreiStatusService.SetIncompleteApply("missing writes");
            Assert.True(StateTreiStatusService.NeedsRepair());
            if (!readBefore) StartAgain();
            var again = StateTreiStatusService.WriteAgainMs;
            try
            {
                StateTreiStatusService.WriteAgainMs = 50;
                var row = StoredStatus.FindById(1);
                var height = row["LastSyncedHeight"];
                row["LastSyncedHeight"] = "not a number";
                StoredStatus.Update(row);
                Assert.True(StateTreiStatusService.NeedsRepair());                                                       // never read: it may say anything
                Assert.False(StateTreiStatusService.IsSynced());

                if (!readBefore) StateTreiStatusService.SetFailed(Reason);
                await Task.Delay(200);
                Assert.Equal("missing writes", StoredStatus.FindById(1)["LastFailureReason"].AsString);
                row["LastSyncedHeight"] = height;                                                                       // it reads again
                StoredStatus.Update(row);
                if (!readBefore)
                {
                    for (var i = 0; i < 200 && StoredStatus.FindById(1)["LastFailureReason"] != Reason; i++) await Task.Delay(50);
                    Assert.Equal(Reason, StoredStatus.FindById(1)["LastFailureReason"].AsString);
                }
                Assert.True(StateTreiStatusService.NeedsRepair());
            }
            finally
            {
                StateTreiStatusService.WriteAgainMs = again;
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>
        /// A node that starts and cannot read its record does not take it for one that was never written: that is where a node of an earlier
        /// release trusts its state. Its state counts as one that misses writes, whatever the record says, and once the record reads that counts.
        /// Nor is anything restored from a snapshot meanwhile, by the start or by whoever asks for it.
        /// </summary>
        [Theory]
        [InlineData("missing writes")]
        [InlineData("burn cut off")]
        [InlineData("outvoted")]
        [InlineData("destroyed by a restore")]
        [InlineData("synced")]
        public async Task AStartWithARecordThatCannotBeRead_TrustsNoState(string says)
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            await StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height, Globals.LastBlock.Hash);
            Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(Globals.LastBlock.Height));
            if (says == "missing writes") StateTreiStatusService.SetIncompleteApply(Reason);
            else if (says == "burn cut off") StateTreiStatusService.SetBurnCutOff(Reason);
            else if (says == "outvoted") StateTreiStatusService.SetSlashDigestOutvoted(Globals.LastBlock.Height, Reason);
            else if (says == "destroyed by a restore") { StateTreiStatusService.SetFailed(Reason); StateTreiStatusService.SetRestoreDestroyed(true); }
            var (resyncing, readAgain, applied) = (Globals.IsResyncing, StateTreiStatusService.ReadAgainMs, StateData.StateAppliedThrough);
            try
            {
                StateTreiStatusService.ReadAgainMs = 5;
                var repair = DamageTheRecord();
                var stored = StoredStatus.FindById(1).ToString();
                StartAgain();
                Globals.IsResyncing = true;                                                                              // the catch-up with peers is left out
                await StartupService.DownloadBlocksOnStart();
                Globals.IsResyncing = resyncing;
                Assert.Equal(stored, StoredStatus.FindById(1).ToString());                                               // nothing was written over it
                Assert.Equal(applied, StateData.StateAppliedThrough);                                                    // nor any state wiped
                Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(Globals.LastBlock.Height));
                Assert.Equal(stored, StoredStatus.FindById(1).ToString());
                Assert.Equal((false, true), (StateTreiStatusService.IsSynced(), StateTreiStatusService.NeedsRepair()));
                await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS + 1);
                Assert.Equal((false, true), (StateTreiStatusService.IsSynced(), StateTreiStatusService.NeedsRepair()));
                Assert.Equal(stored, StoredStatus.FindById(1).ToString());

                repair();
                var status = StateTreiStatusService.GetStatus()!;
                Assert.Equal((says == "synced", says is "missing writes" or "burn cut off", says == "burn cut off", says == "outvoted" ? Reason : null, says == "destroyed by a restore"),
                    (status.IsSynced, status.IncompleteApply == true, status.BurnCutOff == true, status.SlashDigestOutvoted, status.RestoreDestroyed == true));
            }
            finally
            {
                (Globals.IsResyncing, StateTreiStatusService.ReadAgainMs) = (resyncing, readAgain);
                SnapshotRestoreUtility.ClearStateDestroyed();
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>
        /// A record that cannot be read for a moment alone holds nothing back: a state that was not stopped properly is restored. Where it reads
        /// only after the start's check, clean blocks do not make that state a good one, and the next start restores it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARecordThatReadsAfterAMoment_IsGoneByAtTheStart(bool duringTheCheck)
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            await StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height, Globals.LastBlock.Hash);
            StateTreiStatusService.SetFailed(Reason);
            var (resyncing, readAgain) = (Globals.IsResyncing, StateTreiStatusService.ReadAgainMs);
            try
            {
                StateTreiStatusService.ReadAgainMs = duringTheCheck ? 200 : 5;
                var repair = DamageTheRecord();
                StartAgain();
                StateData.NoteStateAppliedThrough(-1);                                                                   // as in a new process
                StartupService.SetLastBlock();
                StateTreiStatusService.SetFailed("Improper shutdown");                                                   // (held: what it is added to cannot be read)
                Assert.Equal(-1, StateData.StateAppliedThrough);
                Globals.IsResyncing = true;                                                                              // the catch-up with peers is left out
                var start = StartupService.DownloadBlocksOnStart();
                if (duringTheCheck) await Task.Delay(300); else await start;
                repair();
                await start;
                if (!duringTheCheck)
                {
                    Globals.IsResyncing = resyncing;
                    await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS + 1);
                    Assert.Equal((false, true), (StateTreiStatusService.IsSynced(), StateTreiStatusService.NeedsRepair()));
                    StartAgain();
                    StateData.NoteStateAppliedThrough(-1);
                    StartupService.SetLastBlock();
                    Globals.IsResyncing = true;
                    await StartupService.DownloadBlocksOnStart();
                }
                Assert.True(StateTreiStatusService.IsSynced());
                Assert.Equal(Globals.LastBlock.Height, StateData.StateAppliedThrough);
            }
            finally
            {
                (Globals.IsResyncing, StateTreiStatusService.ReadAgainMs) = (resyncing, readAgain);
                SnapshotRestoreUtility.ClearStateDestroyed();
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        [Fact]
        public async Task AStartupStatusQueryFailureKeepsTheImproperShutdownForTheNextStart()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            await StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height, Globals.LastBlock.Hash);
            Assert.True(StateSnapshotService.HasValidSlot());
            var (resyncing, readAgain) = (Globals.IsResyncing, StateTreiStatusService.ReadAgainMs);
            bool readable = false;
            try
            {
                StateTreiStatusService.ReadAgainMs = 5;
                DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, name) =>
                {
                    if (!readable && method == "Query" && name == "state_trei_status")
                        throw new IOException("The status table cannot be read during startup.");
                });
                StartAgain();
                StateData.NoteStateAppliedThrough(-1);
                StartupService.SetLastBlock();
                StateTreiStatusService.SetFailed("Improper shutdown");
                Globals.IsResyncing = true;
                await StartupService.DownloadBlocksOnStart();
                readable = true;
                Assert.True(StateTreiStatusService.WriteBeforeStop());
                Globals.IsResyncing = resyncing;
                await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS + 1);
                Assert.True(StateTreiStatusService.NeedsRepair());
                Assert.False(StateTreiStatusService.IsSynced());
            }
            finally
            {
                readable = true;
                (Globals.IsResyncing, StateTreiStatusService.ReadAgainMs) = (resyncing, readAgain);
                SnapshotRestoreUtility.ClearStateDestroyed();
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        [Fact]
        public async Task AResetReadDuringStartupCannotHideTheRestoreAfterImproperShutdown()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            await StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height, Globals.LastBlock.Hash);
            Assert.True(StateSnapshotService.HasValidSlot());
            StateTreiStatusService.SetFailed("Improper shutdown");
            var resyncing = Globals.IsResyncing;
            try
            {
                var missed = 0;
                DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, name) =>
                {
                    if (method == "Query" && name == "state_trei_status" && new System.Diagnostics.StackTrace().GetFrames()
                        .Any(frame => frame.GetMethod()?.Name == nameof(StateSnapshotService.PickVerifiedSlotForRestore)))
                    {
                        missed++;
                        throw new IOException("The status query failed during slot selection.");
                    }
                });
                StartAgain();
                Globals.IsResyncing = true;
                await StartupService.DownloadBlocksOnStart();
                Assert.True(missed > 0);
                Assert.True(StateTreiStatusService.IsSynced());
                Assert.Equal(Globals.LastBlock.Height, StateData.StateAppliedThrough);
            }
            finally
            {
                Globals.IsResyncing = resyncing;
                SnapshotRestoreUtility.ClearStateDestroyed();
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>The operator's own restore replaces a record that cannot be read, with the state.</summary>
        [Fact]
        public async Task ARestoreTheOperatorAskedFor_ReplacesARecordThatCannotBeRead()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            await StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height, Globals.LastBlock.Hash);
            DamageTheRecord();
            StartAgain();
            try
            {
                Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(Globals.LastBlock.Height));
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(Globals.LastBlock.Height, askedByOperator: true));
                Assert.False(StateTreiStatusService.CannotBeRead());
                Assert.True(StoredStatus.FindById(1)["IsSynced"].AsBoolean);
            }
            finally
            {
                SnapshotRestoreUtility.ClearStateDestroyed();
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>
        /// A mark made while the stored record cannot be read and never was: clean blocks do not lift what that record may say. A rebuild, which
        /// needs nothing of it, starts and ends all the same.
        /// </summary>
        [Fact]
        public async Task ARecordThatCannotBeRead_IsLiftedByARebuild_AndNotByCleanBlocks()
        {
            await Start();
            await TakeBlocks(1);
            StateTreiStatusService.SetIncompleteApply("missing writes");
            DamageTheRecord();
            StartAgain();
            BlockValidatorService.ResetProbationForTests();
            var again = StateTreiStatusService.WriteAgainMs;
            try
            {
                StateTreiStatusService.WriteAgainMs = 300_000;
                StateTreiStatusService.SetFailed("Improper shutdown");
                await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS + 1);
                Assert.Equal((false, true), (StateTreiStatusService.IsSynced(), StateTreiStatusService.NeedsRepair()));
                Assert.True(StoredStatus.FindById(1)["LastSyncedHeight"].IsString);

                StateTreiStatusService.SetRebuildStarted();
                Assert.Equal((false, (bool?)true, false), (StateTreiStatusService.IsSynced(), StateTreiStatusService.GetStatus()!.RebuildInProgress, StateTreiStatusService.NeedsRepair()));
                Assert.True(StoredStatus.FindById(1)["RebuildInProgress"].AsBoolean);
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
                Assert.True(StateTreiStatusService.IsSynced());
                Assert.True(StoredStatus.FindById(1)["IsSynced"].AsBoolean);
            }
            finally
            {
                StateTreiStatusService.WriteAgainMs = again;
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>
        /// The end of a repair counts at once too when it cannot be written, and is written once the storage takes it: a node whose state is right
        /// does not sit out until somebody repairs it again.
        /// </summary>
        [Fact]
        public async Task TheEndOfARepairThatCannotBeWritten_CountsAtOnce_AndIsWrittenOnceItCan()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            var again = StateTreiStatusService.WriteAgainMs;
            try
            {
                StateTreiStatusService.WriteAgainMs = 50;
                StateTreiStatusService.SetRebuildStarted();
                Assert.Equal(("probation", "false"), Answers());
                StateTreiStatusService.BeforeMarkWriteForTests = _ => throw new IOException("the disk");
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
                Assert.True(StoredStatus.FindById(1)["RebuildInProgress"].AsBoolean);                                    // the store did not take it
                Assert.True(StateTreiStatusService.IsSynced());
                Assert.False(StateTreiStatusService.IsBeingReplaced());
                Assert.Equal(("true", "true"), Answers());
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                for (var i = 0; i < 200 && !StoredStatus.FindById(1)["IsSynced"].AsBoolean; i++) await Task.Delay(50);
                var written = StoredStatus.FindById(1);
                Assert.Equal((true, false), (written["IsSynced"].AsBoolean, written["RebuildInProgress"] == true));
                Assert.Equal(("true", "true"), Answers());
            }
            finally
            {
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                StateTreiStatusService.WriteAgainMs = again;
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>Marks made beside each other, with every third write refused, all count, and are all written in the end.</summary>
        [Fact]
        public async Task MarksMadeAtTheSameTime_AllCount()
        {
            await Start();
            await TakeBlocks(1);
            var (again, writes) = (StateTreiStatusService.WriteAgainMs, 0);
            try
            {
                StateTreiStatusService.WriteAgainMs = 5;
                StateTreiStatusService.BeforeMarkWriteForTests = status => { if (!status.IsSynced && System.Threading.Interlocked.Increment(ref writes) % 3 == 0) throw new IOException("the disk"); };
                for (var round = 0; round < 30; round++)
                {
                    StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
                    Parallel.Invoke(
                        () => StateTreiStatusService.SetFailed(Reason),
                        () => StateTreiStatusService.SetIncompleteApply(Reason),
                        () => StateTreiStatusService.SetBurnCutOff(Reason),
                        () => StateTreiStatusService.SetSlashDigestOutvoted(5, Reason),
                        () => { for (var i = 0; i < 50; i++) Assert.NotNull(StateTreiStatusService.GetStatus()); });
                    var status = StateTreiStatusService.GetStatus()!;
                    Assert.Equal((false, (bool?)true, (bool?)true, Reason), (status.IsSynced, status.IncompleteApply, status.BurnCutOff, status.SlashDigestOutvoted));
                    bool IsWritten() => StoredStatus.FindById(1) is { } row && !row["IsSynced"].AsBoolean && row["IncompleteApply"] == true && row["BurnCutOff"] == true && row["SlashDigestOutvoted"] == Reason;
                    for (var i = 0; i < 400 && !IsWritten(); i++) await Task.Delay(5);
                    Assert.True(IsWritten(), $"round {round}: {StoredStatus.FindById(1)}");
                }
                Assert.True(writes >= 120);
            }
            finally
            {
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                StateTreiStatusService.WriteAgainMs = again;
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>A state database that is being closed, whose record was never read, is no record that cannot be read: nothing is known, and nothing is marked.</summary>
        [Fact]
        public void AStateDatabaseThatIsClosed_SaysNothingOfItsRecord()
        {
            var open = DbContext.DB_AccountStateTrei;
            var closed = new LiteDatabase(new MemoryStream());
            try
            {
                DbContext.DB_AccountStateTrei = closed;
                StartAgain();
                StateTreiStatusService.NoteClosing(closed);
                closed.Dispose();
                Assert.Null(StateTreiStatusService.GetStatus());
                Assert.False(StateTreiStatusService.NeedsRepair());
            }
            finally
            {
                DbContext.DB_AccountStateTrei = open;
                StartAgain();
            }
        }

        /// <summary>
        /// A node that stops writes a mark it still holds. Where its storage does not take it then either, the stop is not noted as a good one: the
        /// next start reads the older record, and distrusts the state for the stop instead. An end of a repair that is not written needs no such
        /// thing, as the older record says the repair did not end.
        /// </summary>
        [Theory]
        [InlineData("missing writes", true, true)]
        [InlineData("missing writes", false, false)]
        [InlineData("failed", false, false)]
        [InlineData("the end of a repair", false, true)]
        [InlineData("nothing", false, true)]
        public async Task ANodeThatStops_WritesAMarkItHolds_OrDoesNotCountTheStopAsAGoodOne(string held, bool storageIsBack, bool goodStop)
        {
            await Start();
            await TakeBlocks(1);
            var again = StateTreiStatusService.WriteAgainMs;
            try
            {
                StateTreiStatusService.WriteAgainMs = 300_000;
                Globals.ValidatorAddress = "";
                if (held == "the end of a repair") StateTreiStatusService.SetRebuildStarted(); else StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
                await Settings.InitiateStartupUpdate();
                Assert.False(Settings.GetSettings()!.CorrectShutdown);
                StateTreiStatusService.BeforeMarkWriteForTests = _ => throw new IOException("the disk");
                if (held == "the end of a repair") StateTreiStatusService.SetSynced(Globals.LastBlock.Height); else if (held != "nothing") Mark(held);
                if (storageIsBack) StateTreiStatusService.BeforeMarkWriteForTests = null;

                await Settings.InitiateShutdownUpdate();
                Assert.Equal(goodStop, Settings.GetSettings()!.CorrectShutdown);
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                StartAgain();
                Settings.TakeBlocksAgain();
                Assert.Equal(held != "the end of a repair" && !storageIsBack, StateTreiStatusService.IsSynced());        // what the next start reads
                Assert.Equal(storageIsBack, StateTreiStatusService.NeedsRepair());
            }
            finally
            {
                Settings.TakeBlocksAgain();
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                StateTreiStatusService.WriteAgainMs = again;
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }
    }
}
