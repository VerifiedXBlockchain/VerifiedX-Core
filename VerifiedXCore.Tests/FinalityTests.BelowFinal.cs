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
        /// <summary>This node's mark of the final checkpoint it accepted is no part of the state: with the row damaged, a block that makes a checkpoint final is applied in full.</summary>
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
                DamageMark(misshapen);
                StateData.BlockStartFailedAtHeight = -1;

                var block = new Block { Height = 642, Hash = Hex(642), PrevHash = Hex(641), StateRoot = "root642", Timestamp = 1_800_000_642L, Transactions = new List<Transaction> { VotesTx(_seats.Take(3).Select(s => Vote(s, 62, 63)).ToArray()) } };
                BlockchainData.GetBlocks().InsertSafe(block);
                Assert.True(await StateData.UpdateTreis(block));
                Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
                Assert.Equal(62, Finality.LastFinal()!.Epoch);
                Assert.Null(Finality.AcceptedFinalHeight()); // and it is still said that the mark cannot be read
            }
            finally { StateData.BlockStartFailedAtHeight = failed; }
        }

        /// <summary>
        /// A damaged mark is written anew by the first final checkpoint made after the damage was found (at the tip, 641, and a minute for
        /// blocks ahead of the clock): no mark could name a higher one. Until then nothing is rolled back.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ADamagedMarkOfTheAcceptedFinalCheckpoint_IsWrittenAnew_ByOneMadeSince(bool misshapen)
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                await ApplyThrough(641);
                DamageMark(misshapen);
                for (var final = 62L; final <= 71; final++)
                {
                    await ApplyThrough(final * 10 + 21);
                    await Apply(final * 10 + 22, VotesTx(_seats.Take(3).Select(s => Vote(s, final, final + 1)).ToArray()));
                    Assert.Equal(final, Finality.LastFinal()!.Epoch);
                    Assert.Equal(final < 71 ? null : 710, Finality.AcceptedFinalHeight());
                    if (final < 71) Assert.Contains("cannot be read", Finality.RollbackRefusal(final * 10));
                }
                Assert.Null(Finality.RollbackRefusal(710));
                Assert.Contains("block 710 is final", Finality.RollbackRefusal(709));
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        /// <summary>
        /// With the state restored from before the checkpoint the mark held, the state's own last final one is lower: it is not written over a
        /// damaged mark, and nothing is rolled back.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ADamagedMarkOfTheAcceptedFinalCheckpoint_IsNotLoweredToTheStates(bool misshapen)
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                var checkpoints = DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);
                var row = checkpoints.FindById(61L)!;
                row.Final = false;
                checkpoints.Upsert(row);
                DamageMark(misshapen);
                foreach (var target in new[] { 605L, 605L, 620L }) Assert.Contains("cannot be read", Finality.RollbackRefusal(target));
                Assert.Null(Finality.FinalThrough());
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        /// <summary>A mark that was written anew and is damaged once more: what counts is when that was found, not the first time.</summary>
        [Fact]
        public async Task AMarkDamagedAgain_IsNotLoweredByWhatWasMadeBetween()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                await ApplyThrough(641);
                DamageMark(true);
                Assert.Contains("cannot be read", Finality.RollbackRefusal(620));
                await ApplyThrough(725);
                Finality.NoteFinal(720, Hex(720));
                Assert.Equal(720, Finality.AcceptedFinalHeight());
                DamageMark(true);
                Finality.NoteFinal(710, Hex(710));
                Assert.Null(Finality.AcceptedFinalHeight());
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        private static void DamageMark(bool misshapen)
        {
            if (misshapen) StoreBufferPoolTests.Misshape(DbContext.DB_Config, "rsrv_finality_accepted", 1, "Height");
            else StoreBufferPoolTests.DamageOnDisk(DbContext.RSRV_DB_CONFIG, "rsrv_finality_accepted", 1);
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
