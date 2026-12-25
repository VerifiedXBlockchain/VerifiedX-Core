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
                // The quorum for 65 was held from 655, before the stall counted: twenty blocks on, at 675, it is proof.
                Assert.Contains("would justify epoch 65", Finality.CommitteeCensorsVotes(675));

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

        /// <summary>
        /// A quorum held from early on is tracked from then: once the stall is long enough, the time it has already waited
        /// counts towards its grace, before its target leaves the votes kept.
        /// </summary>
        [Fact]
        public async Task AQuorumHeldFromEarlyOn_CountsItsWaitingTime()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                Finality.ResetCensorshipForTests();
                await ApplyThrough(661);
                Hold(_seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray());
                Assert.Null(Finality.CommitteeCensorsVotes(622));                 // held since 622, the stall not long enough yet
                Assert.Contains("epoch 61", Finality.CommitteeCensorsVotes(660)); // six epochs: proof at once, its grace long past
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
        [Trait("Category", "CodeRules")]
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
