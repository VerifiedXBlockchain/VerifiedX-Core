using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProbationWhileRunningTests
    {
        /// <summary>A rollback restores the votes from a snapshot, a rebuild makes their table anew: after each the look-up goes by the voter's address.</summary>
        [Fact]
        public async Task TheVotesAreIndexed_AfterARollbackToASnapshot_AndAfterARebuild()
        {
            const string voter = "RVoter", topic = "topic";
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            Assert.True(Vote.SaveVote(VoteLookUpTests.AVote(voter, topic)));
            VoteLookUpTests.VotesOfOthers(300);
            await StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height, Globals.LastBlock.Hash);
            var atSlot = Globals.LastBlock.Height;
            await TakeBlocks(1);
            Assert.True(Vote.SaveVote(VoteLookUpTests.AVote(voter, "a later topic")));

            Assert.True(await BlockRollbackUtility.RollbackBlocks(1));
            Assert.Equal((atSlot, 301), (Globals.LastBlock.Height, Vote.GetVotes()!.Count()));
            LooksUpByTheVoter(hasVoted: true);

            var previous = BlockRollbackUtility.StateWipedForTests;
            BlockRollbackUtility.StateWipedForTests = SeedAccounts; // the fixture's balances are in no block
            try { Assert.True(await BlockRollbackUtility.ResetTreis()); }
            finally { BlockRollbackUtility.StateWipedForTests = previous; }
            Assert.Empty(Vote.GetVotes()!.FindAll()); // nor are these votes
            VoteLookUpTests.VotesOfOthers(300);
            LooksUpByTheVoter(hasVoted: false);

            static void LooksUpByTheVoter(bool hasVoted)
            {
                Assert.True(VoteLookUpTests.Indexed());
                VoteLookUpTests.AllByTheVoter(BridgeStoreReads.OpenVotes().During(() =>
                    Assert.Equal(hasVoted, Vote.CheckSpecificAddressVoteOnTopic(voter, topic, Globals.LastBlock.Height + 1))));
            }
        }
    }
}
