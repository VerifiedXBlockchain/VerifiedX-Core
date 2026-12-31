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
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The checkpoint commitments through a node's own rollback, by the route it takes with finality configured: blocks
    /// applied as received (ValidateBlock), the rollback asked for (BlockRollbackUtility.RollbackBlocks), which refuses to
    /// undo balances and restores a snapshot slot and replays the blocks above it (RollbackBlocksFast's choice), and the blocks
    /// taken back applied again.
    /// Folds run, stop inside heights and leave rows behind as the blocks come; the replay and the blocks applied again give
    /// every checkpoint the commitment it had. So does a restore that starts on a state held for repair, whose replay does
    /// not fold at all. No write of the state on these routes is made with no block height set.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointRollbackRouteTests : MembershipChainTestBase
    {
        private readonly (long Vote, long Epoch, long Defaults, long Format, long Acc, long Fold) _prior =
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight);
        private readonly int _priorBudget = CheckpointAccumulator.FoldBudget;
        private readonly int _priorReadAgain = CheckpointAccumulator.ReadAgainBudget;
        private readonly long[] _nonces = new long[5];

        public override void Dispose()
        {
            StateWriteContext.UnstampedWriteForTests = null;
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = _prior;
            CheckpointAccumulator.FoldBudget = _priorBudget;
            CheckpointAccumulator.ReadAgainBudget = _priorReadAgain;
            base.Dispose();
        }

        /// <summary>A small payment from one of the casters to a new account.</summary>
        private VfxTx Payment(int from)
        {
            var sender = Casters[from];
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = NewKey().Address, Amount = 0.1M, Fee = 0, Nonce = _nonces[from]++,
                TransactionType = TransactionType.TX, Data = "[\"memo\"]",
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        private static Dictionary<long, string> Commitments(long through) =>
            Enumerable.Range(105, (int)Math.Max(0, through - 104)).Select(h => (long)h).Where(h => h % Globals.FinalityEpochBlocks == 0)
                .ToDictionary(h => h, h => CheckpointCommitment.At(h)?.Commitment ?? "");

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARollbackByItsProductionRoute_GivesEveryCheckpointTheCommitmentItHad(bool heldForRepair)
        {
            await Start();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = (102, 5, 103, 104, 105, 105);
            CheckpointAccumulator.FoldBudget = (2) * CheckpointAccumulator.RowUnit;                                    // folds stop inside heights and leave rows behind
            CheckpointAccumulator.ReadAgainBudget = 0;                                                                // nor are they taken in by the re-read
            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);

            // From here every write of the state is made by a node's own routes: none may be made with no block height set.
            var unstampedBefore = StateWriteContext.UnstampedWrites;
            string? firstUnstamped = null;
            StateWriteContext.UnstampedWriteForTests = () => firstUnstamped ??= Environment.StackTrace;

            var blocks = new List<VfxBlock>();
            var folds = CheckpointAccumulator.FoldsForTests;
            for (var i = 0; i < 24; i++)
            {
                var block = NextBlock(null, null, Payment(i % 5), Payment((i + 1) % 5), Payment((i + 2) % 5));
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), $"block {block.Height}");
                blocks.Add(block);
            }
            Assert.True(CheckpointAccumulator.FoldsForTests > folds);
            var tip = Tip;
            var before = Commitments(tip - 1);
            Assert.True(before.Count >= 4);
            Assert.DoesNotContain("", before.Values);

            if (heldForRepair) StateTreiStatusService.SetIncompleteApply("a write this test says was lost");
            folds = CheckpointAccumulator.FoldsForTests;
            var built = CheckpointAccumulator.BuiltWholeForTests;
            // The rollback a node asks for: with finality configured it does not undo balances, it restores and replays.
            Assert.NotNull(BlockRollbackUtility.WhyNotIncremental(blocks.Where(b => b.Height > tip - 8), tip - 8));
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(8));
            Assert.Equal(tip - 8, Tip);
            Assert.True(CheckpointAccumulator.BuiltWholeForTests > built);                    // the restore wiped the kept value
            if (heldForRepair) Assert.Equal(folds, CheckpointAccumulator.FoldsForTests);      // its replay did not fold
            else Assert.True(CheckpointAccumulator.FoldsForTests > folds);
            var replayed = Commitments(Tip - 1);
            Assert.Equal(before.Where(c => c.Key < Tip).ToDictionary(c => c.Key, c => c.Value), replayed);

            foreach (var block in blocks.Where(b => b.Height > Tip))
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), $"block {block.Height} again");
            Assert.Equal(tip, Tip);
            Assert.Equal(before, Commitments(tip - 1));
            Assert.True(StateWriteContext.UnstampedWrites == unstampedBefore, $"a state write made with no block height set, at:\n{firstUnstamped}");
        }

        /// <summary>
        /// A node started below the fold height prepares the value its first checkpoint takes, and that checkpoint takes it. The rollback
        /// a node asks for then goes back below that checkpoint (a restore and a replay), and the blocks taken back are applied again,
        /// this time with no prepared value: every checkpoint has the commitment it had.
        /// </summary>
        [Fact]
        public async Task ARollbackBelowTheFirstFoldCheckpoint_ThatTookAPreparedValue_GivesEveryCheckpointTheCommitmentItHad()
        {
            await Start();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            var fold = (Tip + 17 + 4) / 5 * 5;                       // reached within the blocks below, and above the block the rollback goes back to
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = (102, 5, 103, 104, 105, fold);
            CheckpointAccumulator.FoldBudget = (2) * CheckpointAccumulator.RowUnit;
            CheckpointAccumulator.ReadAgainBudget = 0;
            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var (prepared, taken) = (CheckpointAccumulator.PreparedBuiltForTests, CheckpointAccumulator.PreparedTakenForTests);
            CheckpointAccumulator.BuildAtStart();
            Assert.Equal(prepared + 1, CheckpointAccumulator.PreparedBuiltForTests);

            var blocks = new List<VfxBlock>();
            for (var i = 0; i < 24; i++)
            {
                var block = NextBlock(null, null, Payment(i % 5), Payment((i + 1) % 5), Payment((i + 2) % 5));
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), $"block {block.Height}");
                blocks.Add(block);
            }
            Assert.Equal(taken + 1, CheckpointAccumulator.PreparedTakenForTests);
            var tip = Tip;
            var before = Commitments(tip - 1);
            Assert.DoesNotContain("", before.Values);
            Assert.True(before.ContainsKey(fold));

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(8));
            Assert.True(Tip < fold);
            Assert.Equal(before.Where(c => c.Key < Tip).ToDictionary(c => c.Key, c => c.Value), Commitments(Tip - 1));
            var built = CheckpointAccumulator.BuiltWholeForTests;
            foreach (var block in blocks.Where(b => b.Height > Tip))
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), $"block {block.Height} again");
            Assert.Equal(tip, Tip);
            Assert.Equal(taken + 1, CheckpointAccumulator.PreparedTakenForTests);   // none was prepared on the way back
            Assert.True(CheckpointAccumulator.BuiltWholeForTests > built);
            Assert.Equal(before, Commitments(tip - 1));
        }

        /// <summary>
        /// A node started below the fold height prepares the value its first checkpoint takes and brings it along at a checkpoint. The
        /// rollback a node asks for then goes back below that checkpoint's block: the prepared value goes, and when the blocks are applied
        /// again and on past the height, the first checkpoint from it builds the value whole, as a node that never prepared one does, and
        /// stores the commitment the whole build of that state gives.
        /// </summary>
        [Fact]
        public async Task ARollbackBelowThePreparedValuesBlock_DropsIt_AndTheFoldCheckpointCommitsAsTheWholeBuild()
        {
            await Start();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            var fold = (Tip + 14 + 4) / 5 * 5;                       // above the blocks applied before the rollback, reached after it
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = (102, 5, 103, 104, 105, fold);
            CheckpointAccumulator.FoldBudget = (2) * CheckpointAccumulator.RowUnit;
            CheckpointAccumulator.ReadAgainBudget = 0;
            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var (prepared, brought, taken) = (CheckpointAccumulator.PreparedBuiltForTests, CheckpointAccumulator.PreparedBroughtForTests, CheckpointAccumulator.PreparedTakenForTests);
            CheckpointAccumulator.BuildAtStart();
            Assert.Equal(prepared + 1, CheckpointAccumulator.PreparedBuiltForTests);

            var blocks = new List<VfxBlock>();
            async Task Next(int i)
            {
                var block = NextBlock(null, null, Payment(i % 5), Payment((i + 1) % 5), Payment((i + 2) % 5));
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), $"block {block.Height}");
                blocks.Add(block);
            }
            for (var i = 0; i < 12; i++) await Next(i);
            Assert.True(Tip < fold);
            Assert.True(CheckpointAccumulator.PreparedBroughtForTests > brought);
            var preparedMeta = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.PreparedMetaCollection);
            var through = preparedMeta.FindById(1)!["Through"].AsInt64;
            Assert.True(through > Tip - 8);                                       // brought along to a block the rollback takes back

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(8));
            Assert.True(Tip < through);
            Assert.Null(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.PreparedMetaCollection).FindById(1));

            // At the start of the block after the fold checkpoint, before its own transactions: the stored commitment against the whole build of the same state.
            bool? sameAsWhole = null;
            StateData.BlockStartStepForTests = h =>
            {
                if (h != fold + 1) return;
                var row = CheckpointCommitment.At(fold);
                sameAsWhole = row != null && CheckpointCommitment.Compute(fold, row.Previous).Commitment == row.Commitment;
            };
            try
            {
                var built = CheckpointAccumulator.BuiltWholeForTests;
                foreach (var block in blocks.Where(b => b.Height > Tip).ToList())
                    Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false), $"block {block.Height} again");
                for (var i = 12; Tip <= fold; i++) await Next(i);
                Assert.Equal(taken, CheckpointAccumulator.PreparedTakenForTests);  // none was taken: the fold checkpoint built the value whole
                Assert.True(CheckpointAccumulator.BuiltWholeForTests > built);
                Assert.True(sameAsWhole);
            }
            finally { StateData.BlockStartStepForTests = null; }
        }
    }
}
