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

        private static LiteDB.ILiteCollection<FinalityVoteRow> Votes() => DbContext.DB_BtcAttest.GetCollection<FinalityVoteRow>(Finality.VotesCollection);

        private static void Vote(long target, string voter = "xV") =>
            Votes().Upsert(new FinalityVoteRow { Id = $"{target}|{voter}", Voter = voter, SourceEpoch = target - 1, TargetEpoch = target, Counted = true });

        /// <summary>
        /// From the height the commitment hashes only the votes a rule can still read: those in the epochs kept for counting,
        /// and those after the last final checkpoint. Two nodes that differ only in older votes commit alike; one more live vote
        /// changes it. The older ones are then deleted, and a vote after the last final checkpoint stays however old.
        /// </summary>
        [Fact]
        public void OnlyVotesARuleCanStillRead_AreCommitted_AndTheRestAreDropped()
        {
            var checkpoint = Gate + 100;                                   // epoch 74
            var epoch = FinalityVote.EpochOf(checkpoint);
            DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection)
                .Insert(new FinalityCheckpointRow { Epoch = epoch - 20, Final = true, Justified = true });   // finality has stalled
            Vote(epoch - 1);                                               // kept for counting
            Vote(epoch - 10);                                              // after the last final checkpoint: an outage reader reads it
            var withLive = CheckpointCommitment.Compute(checkpoint, "p");

            Vote(epoch - 30);                                              // before the last final checkpoint and out of the kept epochs
            Assert.Equal(withLive.Commitment, CheckpointCommitment.Compute(checkpoint, "p").Commitment);
            Assert.Equal(withLive.Rows, CheckpointCommitment.Compute(checkpoint, "p").Rows);
            Assert.NotEqual(withLive.Commitment, CheckpointCommitment.Compute(checkpoint - 100, "p").Commitment); // below the height: every vote
            Vote(epoch - 2);
            Assert.NotEqual(withLive.Commitment, CheckpointCommitment.Compute(checkpoint, "p").Commitment);

            CheckpointCommitment.OnBlockStart(new Block { Height = checkpoint + 1 });
            Assert.Null(Votes().FindById($"{epoch - 30}|xV"));
            Assert.NotNull(Votes().FindById($"{epoch - 10}|xV"));
            Assert.True(Finality.VotedSince("xV", epoch - 20));
        }
    }
}
