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
                Finality.ResetCensorshipForTests();
                Hold(_seats.Take(3).Select(s => Vote(s, 60, 65)).ToArray());
                Assert.Null(Finality.CommitteeCensorsVotes(655));                 // five epochs: not yet
                await ApplyThrough(681);
                Hold(_seats.Take(3).Select(s => Vote(s, 60, 66)).ToArray());
                Assert.Null(Finality.CommitteeCensorsVotes(661));                 // six epochs, but the quorum is new: time to carry it
                Assert.Null(Finality.CommitteeCensorsVotes(675));
                Assert.Contains("which no block carries", Finality.CommitteeCensorsVotes(681)); // twenty blocks on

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
                Finality.ResetCensorshipForTests();
                Hold(Vote(_seats[0], 60, 66), Vote(_seats[1], 60, 66));         // an outage: two of the three needed
                Hold(Vote(_seats[2], 60, 66, commitment: new string('e', 64)));    // a third, for another state
                Assert.Null(Finality.CommitteeCensorsVotes(661));
                Assert.Null(Finality.CommitteeCensorsVotes(700));
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        /// <summary>A held vote whose voter already has another vote carried for that target can complete nothing: no proof.</summary>
        [Fact]
        public async Task AHeldVoteWhoseVoterHasAnotherCarried_IsNoProof()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                Finality.ResetCensorshipForTests();
                await ApplyThrough(701);
                await Apply(702, VotesTx(Vote(_seats[2], 60, 69, commitment: new string('e', 64)))); // carried, for another state
                await ApplyThrough(710);
                Hold(Vote(_seats[0], 60, 69), Vote(_seats[1], 60, 69), Vote(_seats[2], 60, 69));
                Assert.Null(Finality.CommitteeCensorsVotes(710));
                Assert.Null(Finality.CommitteeCensorsVotes(740));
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
