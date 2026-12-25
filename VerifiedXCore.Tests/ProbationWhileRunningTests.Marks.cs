using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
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
            if (!readBefore) typeof(StateTreiStatusService).GetField("_lastRead", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, null);
            var again = StateTreiStatusService.WriteAgainMs;
            try
            {
                StateTreiStatusService.WriteAgainMs = 50;
                var row = StoredStatus.FindById(1);
                var height = row["LastSyncedHeight"];
                row["LastSyncedHeight"] = "not a number";
                StoredStatus.Update(row);
                Assert.Equal(readBefore, StateTreiStatusService.NeedsRepair());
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
    }
}
