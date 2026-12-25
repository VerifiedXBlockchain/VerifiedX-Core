using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The evidence rows in the checkpoint's set hash when a rollback removes them: a deleted row carries no write height, so
    /// the set hash learns of it from the height the state was taken back to. Checkpoints every 5 blocks.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private readonly (long Vote, long Epoch, long Defaults, long Format, long Acc, long Fold) _priorSetHash =
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight);

        private readonly int _priorReadAgain = CheckpointAccumulator.ReadAgainBudget;

        private void RestoreSetHashGlobals()
        {
            CheckpointAccumulator.ReadAgainBudget = _priorReadAgain;
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = _priorSetHash;
        }

        /// <summary>The set hash from the next checkpoint on, and the blocks to the one after that checkpoint, whose start computes it, and one more.</summary>
        private async Task StartTheSetHash()
        {
            await StartTheChain(3);
            await Advance(3);
            var from = (Tip / 5 + 1) * 5;
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = (from, 5, from, from, from, from);
            CheckpointAccumulator.ReadAgainBudget = 0;                       // a removal that is missed is not taken in by the re-read
            StateTreiStatusService.SetSynced(Tip);
            await Advance((int)(from + 1 - Tip));
            Assert.NotNull(CheckpointCommitment.At(from));
        }

        private static string CommitmentAt(long checkpoint) => CheckpointCommitment.At(checkpoint)!.Commitment;

        /// <summary>
        /// A block that recorded evidence, and the one after it whose start folded the row in, taken back by the fast rollback:
        /// the next checkpoint's commitment is that of a node that never took them. By the route a node with finality configured
        /// takes (a restore), and by the one that undoes the blocks in place.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ADeletedEvidenceRow_AfterAFastRollback_LeavesTheSet(bool inPlace)
        {
            await StartTheSetHash();
            var below = Tip;
            var checkpoint = below + 4;
            await StateSnapshotService.UpdateCycleAsync(below, Globals.LastBlock.Hash);
            // A node that never takes the evidence.
            var plain = new List<VfxBlock>();
            while (Tip < checkpoint + 1) { plain.Add(Next()); Assert.True(await Take(plain[^1])); }
            var without = CommitmentAt(checkpoint);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(below));
            Assert.Null(CheckpointCommitment.At(checkpoint));
            // The restore dropped the kept value: it is built again as at a node's start, so that the blocks fold.
            CheckpointAccumulator.BuildAtStart();

            var folds = CheckpointAccumulator.FoldsForTests;
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            Assert.Single(SlashingEvidence.AllRows());
            Assert.True(await Take(Next()));
            Assert.True(CheckpointAccumulator.FoldsForTests > folds);
            Assert.Single(Elements(ValidatorEvidenceTag));

            var votes = Globals.FinalityVoteHeight;
            var built = CheckpointAccumulator.BuiltWholeForTests;
            if (inPlace) Globals.FinalityVoteHeight = long.MaxValue;
            try { Assert.True(await BlockRollbackUtility.RollbackBlocksFast(2)); }
            finally { Globals.FinalityVoteHeight = votes; }
            Assert.Equal(below, Tip);
            Assert.Empty(SlashingEvidence.AllRows());

            foreach (var block in plain) Assert.True(await Take(block));
            Assert.Equal(inPlace ? built : built + 1, CheckpointAccumulator.BuiltWholeForTests);       // in place: the kept value went on
            Assert.Empty(Elements(ValidatorEvidenceTag));
            Assert.Equal(without, CommitmentAt(checkpoint));
        }

        /// <summary>
        /// A fast rollback that stops after it removed the rows puts them back: they stay in the set, and the next checkpoint's
        /// commitment is that of a node that was never asked to roll back.
        /// </summary>
        [Fact]
        public async Task AnEvidenceRow_PutBackByARollbackThatStopped_StaysInTheSet()
        {
            await StartTheSetHash();
            var below = Tip;
            var checkpoint = below + 4;
            await StateSnapshotService.UpdateCycleAsync(below, Globals.LastBlock.Hash);
            var blocks = new List<VfxBlock> { Next(Offence(Signers[0], _members[^1], Tip - 1)) };
            Assert.True(await Take(blocks[0]));
            while (Tip < checkpoint + 1) { blocks.Add(Next()); Assert.True(await Take(blocks[^1])); }
            var with = CommitmentAt(checkpoint);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(below));
            CheckpointAccumulator.BuildAtStart();

            Assert.True(await Take(blocks[0]));
            Assert.True(await Take(blocks[1]));
            var tip = Tip;
            StateSnapshotService.InvalidateAbove(-1);                                               // no slot to restore instead
            var votes = Globals.FinalityVoteHeight;
            var reversals = 0;
            Globals.FinalityVoteHeight = long.MaxValue;
            BlockRollbackUtility.ReverseTxForTests = _ => { reversals++; throw new IOException("injected balance step"); };
            try { Assert.False(await BlockRollbackUtility.RollbackBlocksFast(2)); }
            finally { (BlockRollbackUtility.ReverseTxForTests, Globals.FinalityVoteHeight) = (null, votes); }
            Assert.Equal(1, reversals);
            Assert.Equal(tip, Tip);
            Assert.Single(SlashingEvidence.AllRows());

            foreach (var block in blocks.Skip(2)) Assert.True(await Take(block));
            Assert.Single(Elements(ValidatorEvidenceTag));
            Assert.Equal(with, CommitmentAt(checkpoint));
        }

        private const string ValidatorEvidenceTag = "valevid";

        private static List<string> Elements(string tag) => BtcAttestStore.Db!.GetCollection(CheckpointAccumulator.ElementsCollection).FindAll()
            .Where(e => e["Tag"].AsString == tag).Select(e => e["Key"].ToString()).ToList();
    }
}
