using System;
using System.IO;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An account row's StateRoot is the root of the copy of the last block that wrote it on this node: a relayer can edit
    /// it outside the block hash, and a rollback, a repair or a peer's rows stamp it differently. From
    /// Globals.CommitmentFormatV3Height the checkpoint commitment leaves it out, so two nodes whose rows differ only there
    /// commit alike; below it they differ, as before. Checkpoints every 10 blocks, the format from 640.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointCommitmentFormatV3Tests : IDisposable
    {
        private const long Gate = 640;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (long Vote, long Epoch, long Defaults, long Format) _prior =
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height);

        public CheckpointCommitmentFormatV3Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fncommit_v3_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FinalityVoteHeight = 600;
            Globals.FinalityEpochBlocks = 10;
            Globals.CommitmentDefaultFieldsHeight = 610;
            Globals.CommitmentFormatV3Height = Gate;
            StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = "xA", Balance = 5M, Nonce = 2, StateRoot = "root-of-the-honest-copy" });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height) = _prior;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Restamp(string root)
        {
            var row = StateData.GetAccountStateTrei().FindOne(x => x.Key == "xA")!;
            row.StateRoot = root;
            StateData.GetAccountStateTrei().Update(row);
        }

        [Fact]
        public void RowsThatDifferOnlyInTheirStateRoot_CommitAlikeFromTheHeight_AndApartBelowIt()
        {
            var honestBelow = CheckpointCommitment.Compute(Gate - 10, "p").Commitment;
            var honestFrom = CheckpointCommitment.Compute(Gate, "p").Commitment;
            Restamp("root-an-edited-relayed-copy-carried");
            Assert.NotEqual(honestBelow, CheckpointCommitment.Compute(Gate - 10, "p").Commitment);
            Assert.Equal(honestFrom, CheckpointCommitment.Compute(Gate, "p").Commitment);

            // Every other field still counts.
            var row = StateData.GetAccountStateTrei().FindOne(x => x.Key == "xA")!;
            row.Balance = 6M;
            StateData.GetAccountStateTrei().Update(row);
            Assert.NotEqual(honestFrom, CheckpointCommitment.Compute(Gate, "p").Commitment);
        }

        /// <summary>The first checkpoint of the new format chains from nothing, so earlier differences do not carry over; the next chains from it.</summary>
        [Fact]
        public void TheFirstCheckpointOfTheFormat_ChainsFromNothing_AndTheNextFromIt()
        {
            var rows = DbContext.DB_BtcAttest.GetCollection<CheckpointCommitmentRow>(CheckpointCommitment.Collection);
            rows.Insert(new CheckpointCommitmentRow { Height = Gate - 10, Commitment = "the-old-format" });
            CheckpointCommitment.OnBlockStart(new Block { Height = Gate + 1 });
            var first = CheckpointCommitment.At(Gate)!;
            Assert.True(string.IsNullOrEmpty(first.Previous));
            Assert.Equal(CheckpointCommitment.Compute(Gate, "").Commitment, first.Commitment);

            CheckpointCommitment.OnBlockStart(new Block { Height = Gate + 11 });
            Assert.Equal(first.Commitment, CheckpointCommitment.At(Gate + 10)!.Previous);
        }
    }
}
