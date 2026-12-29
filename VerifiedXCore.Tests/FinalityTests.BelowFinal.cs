using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From FinalityEnforceHeight nothing rolls back below the last final checkpoint, by any path: the fast rollback, the
    /// rollback through a snapshot, and the snapshot restore all ask Finality.RollbackRefusal before removing a block. A
    /// release's pinned checkpoint naming another block than this node's is the one way past it.
    /// </summary>
    public partial class FinalityTests
    {
        /// <summary>This node's mark of the final checkpoint it accepted is no part of the state: with the row damaged, a block that makes a checkpoint final is applied in full, and the mark is written anew.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ADamagedMarkOfTheAcceptedFinalCheckpoint_LeavesTheApplyWhole(bool misshapen)
        {
            var failed = StateData.BlockStartFailedAtHeight;
            try
            {
                await ApplyThrough(621);
                await Apply(622, VotesTx(_seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray()));
                await ApplyThrough(631);
                await Apply(632, VotesTx(_seats.Take(3).Select(s => Vote(s, 61, 62)).ToArray()));
                Assert.Equal(610, Finality.AcceptedFinalHeight());
                await ApplyThrough(641);
                DamageMark("rsrv_finality_accepted", misshapen);
                StateData.BlockStartFailedAtHeight = -1;

                var block = new Block { Height = 642, Hash = Hex(642), PrevHash = Hex(641), StateRoot = "root642", Timestamp = 1_800_000_642L, Transactions = new List<Transaction> { VotesTx(_seats.Take(3).Select(s => Vote(s, 62, 63)).ToArray()) } };
                BlockchainData.GetBlocks().InsertSafe(block);
                Assert.True(await StateData.UpdateTreis(block));
                Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
                Assert.Equal(62, Finality.LastFinal()!.Epoch);
                Assert.Equal(620, DbContext.DB_Config.GetCollection<Finality.AcceptedFinalRow>("rsrv_finality_accepted").FindById(1).Height);
                Assert.Equal(620, Finality.AcceptedFinalHeight());
            }
            finally { StateData.BlockStartFailedAtHeight = failed; }
        }

        private static void DamageMark(string collection, bool misshapen)
        {
            if (misshapen) StoreBufferPoolTests.Misshape(DbContext.DB_Config, collection, 1, "Height");
            else StoreBufferPoolTests.DamageOnDisk(DbContext.RSRV_DB_CONFIG, collection, 1);
        }

        /// <summary>
        /// A damaged mark holds back no rollback above the final checkpoint it named, and lets none go below it, also when the state was
        /// restored from before that checkpoint was final and only the mark knew of it: it is read from its copy, and written anew. With
        /// both damaged, or without a copy, nobody knows what it held: no rollback then, and nothing lower is written over it.
        /// </summary>
        [Theory]
        [InlineData(false, "the mark")]
        [InlineData(true, "the mark")]
        [InlineData(false, "the copy")]
        [InlineData(true, "the copy")]
        [InlineData(false, "both")]
        [InlineData(true, "both")]
        [InlineData(false, "the mark, which has no copy")]
        [InlineData(true, "the mark, which has no copy")]
        public async Task ADamagedMarkOfTheAcceptedFinalCheckpoint_IsReadFromItsCopy_AndNeverLowered(bool misshapen, string damaged)
        {
            const string mark = "rsrv_finality_accepted", copy = mark + "_copy";
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                // The state as a slot taken at 620 holds it: only the first checkpoint final there.
                var checkpoints = DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);
                var row = checkpoints.FindById(61L)!;
                row.Final = false;
                checkpoints.Upsert(row);

                if (damaged.EndsWith("no copy")) DbContext.DB_Config.DropCollection(copy);
                if (damaged != "the copy") DamageMark(mark, misshapen);
                if (damaged is "the copy" or "both") DamageMark(copy, misshapen);

                if (damaged is "the mark" or "the copy")
                {
                    Assert.Null(Finality.RollbackRefusal(610));
                    Assert.Contains("block 610 is final", Finality.RollbackRefusal(605));
                    foreach (var collection in new[] { mark, copy })
                        Assert.Equal(610, DbContext.DB_Config.GetCollection<Finality.AcceptedFinalRow>(collection).FindById(1).Height);
                }
                else
                {
                    Assert.Contains("cannot be read", Finality.RollbackRefusal(610));
                    Assert.Contains("cannot be read", Finality.RollbackRefusal(605));
                    Assert.Null(Finality.FinalThrough());
                }
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        /// <summary>With the whole page of the mark or of its copy gone, neither can be written there again. The other is raised by the next final checkpoint all the same, and says what is final.</summary>
        [Theory]
        [InlineData("rsrv_finality_accepted")]
        [InlineData("rsrv_finality_accepted_copy")]
        public async Task AMarkOrItsCopyThatCannotBeWritten_DoesNotHoldUpTheOther(string gone)
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                await ApplyThrough(641);
                StoreBufferPoolTests.DamageOnDisk(DbContext.RSRV_DB_CONFIG, gone, 1, page: true);
                await Apply(642, VotesTx(_seats.Take(3).Select(s => Vote(s, 62, 63)).ToArray()));
                Assert.Equal(62, Finality.LastFinal()!.Epoch);

                // The state as it was before 620 was final.
                var checkpoints = DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);
                var row = checkpoints.FindById(62L)!;
                row.Final = false;
                checkpoints.Upsert(row);
                Assert.Equal(620, Finality.AcceptedFinalHeight());
                Assert.Contains("block 620 is final", Finality.RollbackRefusal(615));
                Assert.Null(Finality.RollbackRefusal(620));
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        /// <summary>A mark from before there was a copy gets one at the next checkpoint that is final, or when a rollback is asked for.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AMarkWithoutACopy_GetsOne(bool byRollback)
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                DbContext.DB_Config.DropCollection("rsrv_finality_accepted_copy");
                if (byRollback) Assert.NotNull(Finality.RollbackRefusal(605));
                else
                {
                    await ApplyThrough(641);
                    await Apply(642, VotesTx(_seats.Take(3).Select(s => Vote(s, 62, 63)).ToArray()));
                }
                Assert.Equal(byRollback ? 610 : 620, DbContext.DB_Config.GetCollection<Finality.AcceptedFinalRow>("rsrv_finality_accepted_copy").FindById(1).Height);
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        /// <summary>Checkpoint 610 (epoch 61) made final at block 632.</summary>
        private async Task FinalThrough610()
        {
            await ApplyThrough(621);
            await Apply(622, VotesTx(_seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray()));
            await ApplyThrough(631);
            await Apply(632, VotesTx(_seats.Take(3).Select(s => Vote(s, 61, 62)).ToArray()));
            Assert.Equal(61, Finality.LastFinal()!.Epoch);
        }

        [Fact]
        public async Task FromTheEnforceGate_NoRollbackGoesBelowTheLastFinalCheckpoint()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.PinnedCheckpoints);
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                Assert.Null(Finality.RollbackRefusal(610));
                Assert.Contains("block 610 is final", Finality.RollbackRefusal(609));

                Assert.False(await BlockRollbackUtility.RollbackBlocksFast(30));
                Assert.False(await BlockRollbackUtility.RollbackBlocks(30));
                Assert.Equal(632, Globals.LastBlock.Height);
                Assert.NotNull(Data.BlockchainData.GetBlockByHeight(632));

                // A release pinning another block at 610 lets the node go back below it to take the pinned branch.
                Globals.PinnedCheckpoints = new List<PinnedCheckpoint> { new(610, Hex(9_610), 60, 62) };
                Assert.Null(Finality.RollbackRefusal(605));
                Assert.True(Finality.Pardoned(61));
                Assert.False(Finality.Pardoned(63));
                // A pin naming the block this node holds orders nothing.
                Globals.PinnedCheckpoints = new List<PinnedCheckpoint> { new(610, Hex(610), 60, 62) };
                Assert.NotNull(Finality.RollbackRefusal(605));
            }
            finally { (Globals.FinalityEnforceHeight, Globals.PinnedCheckpoints) = prior; }
        }

        /// <summary>
        /// A snapshot from before the votes that finalized a checkpoint does not make the node forget it: the highest final
        /// checkpoint it accepted is kept outside the state a restore replaces.
        /// </summary>
        [Fact]
        public async Task AFinalCheckpointTheNodeAccepted_StaysFinal_WhenItsStateIsRestoredFromBefore()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                // The state as a slot taken at 620 holds it: only the first checkpoint final there.
                var checkpoints = DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);
                var row = checkpoints.FindById(61L)!;
                row.Final = false;
                checkpoints.Upsert(row);
                Assert.Equal(60, Finality.LastFinal()!.Epoch);
                Assert.Contains("block 610 is final", Finality.RollbackRefusal(605));

                // A mark that cannot be read refuses the rollback rather than forget what it holds.
                Finality.AcceptedFinalReadFailsForTests = true;
                try { Assert.Contains("cannot be read", Finality.RollbackRefusal(605)); }
                finally { Finality.AcceptedFinalReadFailsForTests = false; }
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        [Fact]
        public async Task BelowTheEnforceGate_RollbacksAreAsBefore()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = long.MaxValue;
                await FinalThrough610();
                Assert.Null(Finality.RollbackRefusal(500));
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        [Fact]
        public void PinnedCheckpoints_AreEmptyOnEveryNetwork()
        {
            Assert.Empty(Globals.PinnedCheckpointsMainnet);
            Assert.Empty(Globals.PinnedCheckpointsTestnet);
        }
    }
}
