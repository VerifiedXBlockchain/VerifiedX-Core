using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From FinalityEnforceHeight a committee that keeps finality votes out of its blocks can be replaced: a node holding
    /// enough agreeing, countable votes for a newer checkpoint while none has been justified for six epochs has the proof;
    /// with it, a validator stops acknowledging the committee (which then stands down) and an elector may sign an
    /// emergency election though the committee answers (rule 3).
    /// </summary>
    public partial class FinalityTests
    {
        private void Hold(params FinalityVotePool.Received[] votes)
        {
            foreach (var v in votes) Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
        }

        [Fact]
        public async Task VotesHeldButNeverCarried_ForSixEpochs_ProveTheCommitteeCensors()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await ApplyThrough(655);
                Hold(_seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray());
                Assert.Null(Finality.CommitteeCensorsVotes(655));                 // five epochs: not yet
                await ApplyThrough(661);
                Assert.Contains("which no block carries", Finality.CommitteeCensorsVotes(661));

                Globals.FinalityEnforceHeight = long.MaxValue;
                Assert.Null(Finality.CommitteeCensorsVotes(661));
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        [Fact]
        public async Task TooFewVotes_OrVotesForAnotherState_AreNoProof()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await ApplyThrough(661);
                Hold(Vote(_seats[0], 60, 61), Vote(_seats[1], 60, 61));         // an outage: two of the three needed
                Hold(Vote(_seats[2], 60, 61, commitment: new string('e', 64)));    // a third, for another state
                Assert.Null(Finality.CommitteeCensorsVotes(661));
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        [Fact]
        public void TheProof_WithholdsAcknowledgements_AndOpensRuleThree()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "Services"))) dir = dir.Parent;
            var vree = File.ReadAllText(Path.Combine(dir!.FullName, "VerifiedXCore", "Services", "VreeService.cs"));
            Assert.Contains("Finality.CommitteeCensorsVotes(tip.Height)", vree);
            Assert.Contains("FinalityCensored = Finality.CommitteeCensorsVotes(view.TipHeight) != null", vree);
            var election = File.ReadAllText(Path.Combine(dir.FullName, "VerifiedXCore", "Services", "VreeElection.cs"));
            Assert.Contains("!facts.FinalityCensored", election);
        }
    }
}
