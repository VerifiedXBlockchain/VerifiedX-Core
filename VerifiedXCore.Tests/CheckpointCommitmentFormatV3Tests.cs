using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

        /// <summary>
        /// A fast rollback of the block that first paid an address took the amount back and left the row, at a zero balance; a
        /// node that replayed the blocks never held it. From the height an account row that holds nothing is left out, so the
        /// two commit alike; below it they differ, as before. A row holding anything (a nonce, a locked balance, a token list,
        /// a recovery account) still counts, whatever its balance.
        /// </summary>
        [Fact]
        public void AnAccountRowThatHoldsNothing_IsLeftOutFromTheHeight_AndOneHoldingAnythingCounts()
        {
            var replayedBelow = CheckpointCommitment.Compute(Gate - 10, "p").Commitment;
            var replayedFrom = CheckpointCommitment.Compute(Gate, "p").Commitment;
            var accounts = StateData.GetAccountStateTrei();
            accounts.Insert(new AccountStateTrei { Key = "xLeftByARollback", Balance = 0M, Nonce = 0, StateRoot = "root-of-the-rolled-back-block" });
            Assert.NotEqual(replayedBelow, CheckpointCommitment.Compute(Gate - 10, "p").Commitment);
            Assert.Equal(replayedFrom, CheckpointCommitment.Compute(Gate, "p").Commitment);

            foreach (var holds in new Action<AccountStateTrei>[]
                     {
                         r => r.Nonce = 1,
                         r => r.LockedBalance = 1M,
                         r => r.TokenAccounts = new List<TokenAccount>(),
                         r => r.RecoveryAccount = "xRecovery",
                         r => r.Balance = 0.00000001M,
                     })
            {
                var row = accounts.FindOne(x => x.Key == "xLeftByARollback")!;
                (row.Nonce, row.LockedBalance, row.TokenAccounts, row.RecoveryAccount, row.Balance) = (0, 0M, null, null, 0M);
                holds(row);
                accounts.Update(row);
                Assert.NotEqual(replayedFrom, CheckpointCommitment.Compute(Gate, "p").Commitment);
            }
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

        /// <summary>
        /// A node's own proof against a committee looks back on the last checkpoints, final ones among them: their votes stay on the
        /// node as long as it does. No rule reads them, so they enter no commitment, and older ones go.
        /// </summary>
        [Fact]
        public void VotesOnlyTheNodesOwnProofReads_AreKept_AndNotCommitted()
        {
            var checkpoint = Gate + 100;                                   // epoch 74
            var epoch = FinalityVote.EpochOf(checkpoint);
            DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection)
                .Insert(new FinalityCheckpointRow { Epoch = epoch - 1, Final = true, Justified = true });
            Vote(epoch - 1);
            var live = CheckpointCommitment.Compute(checkpoint, "p").Commitment;
            // The oldest checkpoint the proof reads until the votes are pruned again.
            var oldest = Enumerable.Range(1, (int)Globals.FinalityEpochBlocks).SelectMany(i => new Finality.VotingLook(Finality.NewestDueTarget(checkpoint + i)).Targets).Min();
            Assert.True(oldest < Finality.LiveVoteFloor(checkpoint));
            Vote(oldest);
            Vote(epoch - Finality.RegularVoteTargets - 4);
            Assert.Equal(live, CheckpointCommitment.Compute(checkpoint, "p").Commitment);

            CheckpointCommitment.OnBlockStart(new Block { Height = checkpoint + 1 });
            Assert.NotNull(Votes().FindById($"{oldest}|xV"));
            Assert.Null(Votes().FindById($"{epoch - Finality.RegularVoteTargets - 4}|xV"));
            Assert.Equal(live, CheckpointCommitment.Compute(checkpoint, "p").Commitment);
        }

        /// <summary>
        /// A vote pruned on the node goes from its snapshot slots as each is next updated: a slot no longer keeps every vote ever
        /// carried, and a restore does not bring them back.
        /// </summary>
        [Fact]
        public async System.Threading.Tasks.Task APrunedVote_LeavesTheSnapshotSlotsToo()
        {
            Vote(10);
            Vote(70);
            // Slots at heights a snapshot is taken at, each anchored to a block of the chain, so later cycles roll them forward
            // by their differences (not rebuild them).
            async System.Threading.Tasks.Task Cycle(long height)
            {
                var hash = $"h{height}";
                if (BlockchainData.GetBlockByHeight(height) == null)
                    BlockchainData.GetBlocks().Insert(new Block { Height = height, Hash = hash, Transactions = new List<Transaction>() });
                StateTreiStatusService.SetSynced(height);
                await StateSnapshotService.UpdateCycleAsync(height, hash);
            }
            var h = 100L;
            for (var i = 0; i < SnapshotManifest.SlotCount; i++, h += 10) await Cycle(h);
            bool InAnySlot(string id) => Enumerable.Range(1, SnapshotManifest.SlotCount)
                .Any(i => DbContext.DB_Snapshot.GetCollection($"s{i}_fnvotes").FindById(id) != null);
            Assert.True(InAnySlot("10|xV"));

            Finality.PruneVotesBelow(50);
            for (var i = 0; i < SnapshotManifest.SlotCount; i++, h += 10) await Cycle(h);
            Assert.False(InAnySlot("10|xV"));
            Assert.True(InAnySlot("70|xV"));
        }

        /// <summary>
        /// A copy whose carried membership record has another body under the same sequence, hash and signatures is another copy:
        /// refused for that body, it counts against nobody, since its producer served the other one. From the membership chain
        /// height, where a block carries such records.
        /// </summary>
        [Fact]
        public void ACopyWhoseMembershipRecordBodyDiffers_IsAnotherCopy()
        {
            CasterMembershipRecord Record(string caster) => new()
            {
                RecordSeq = 3, RecordHash = "the-same-hash", Casters = new List<CasterInfo> { new() { Address = caster, PeerIP = "10.0.0.1", PublicKey = "04ab" } },
                Signatures = new List<RecordSignature> { new() { SignerAddress = "xS", Signature = "sig" } },
            };
            Block Copy(string caster) => new() { Height = 50, Hash = "block-hash", MerkleRoot = "root", Transactions = new List<Transaction>(), MembershipRun = new List<CasterMembershipRecord> { Record(caster) } };
            var served = Copy("xHonest");
            var relayed = Copy("xSwapped");
            // From the membership chain height a block carries its records under its hash; below it a run is no part of a block.
            var priorChainHeight = Globals.MembershipChainHeight;
            Globals.MembershipChainHeight = served.Height;
            try
            {
                Assert.NotEqual(VerifiedXCore.Utilities.ProofUtility.CopyFingerprint(served), VerifiedXCore.Utilities.ProofUtility.CopyFingerprint(relayed));
                VerifiedXCore.Utilities.ProofUtility.NoteServedByProducer(served);
                Assert.False(VerifiedXCore.Utilities.ProofUtility.WasServedByItsProducer(relayed.Hash, relayed.Height, VerifiedXCore.Utilities.ProofUtility.CopyFingerprint(relayed)));
                Assert.True(VerifiedXCore.Utilities.ProofUtility.WasServedByItsProducer(served.Hash, served.Height, VerifiedXCore.Utilities.ProofUtility.CopyFingerprint(served)));
            }
            finally { Globals.MembershipChainHeight = priorChainHeight; }
        }
    }
}
