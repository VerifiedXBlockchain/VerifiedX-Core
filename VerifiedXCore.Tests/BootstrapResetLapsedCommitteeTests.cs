using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The reset ladder runs for a committee past its term. A seed reset's committee (the seeds) has a drawn term like any
    /// other, ending at the next seat change point; past its lapse and the hand-over its certificates count for nothing. If
    /// no electorate can elect its successor, the seeds answering the survey must not count as a reachable quorum, or no
    /// reset and no block can follow. Change points every 100 blocks from 900; the reset takes effect at 1000, so its term
    /// ends at 1100 and its certificates count through 1112.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BootstrapResetLapsedCommitteeTests : IDisposable
    {
        private readonly (long, long, long, long) _prior = (Globals.DrawnCommitteeHeight, Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.VreeActivationHeight);
        private readonly List<string> _seeds = new() { "xSeedA", "xSeedB", "xSeedC" };
        private readonly CasterMembershipRecord _reset;

        public BootstrapResetLapsedCommitteeTests()
        {
            Globals.DrawnCommitteeHeight = 900;
            Globals.SeatPopulationHeight = 900;
            Globals.SeatChangePointBlocks = 100;
            Globals.VreeActivationHeight = 900;
            _reset = new CasterMembershipRecord
            {
                RecordSeq = 7, EffectiveFromHeight = 1000, ChangeType = CasterMembershipStore.BootstrapResetChangeType,
                Casters = _seeds.Select(a => new CasterInfo { Address = a }).ToList(),
            };
        }

        public void Dispose() =>
            (Globals.DrawnCommitteeHeight, Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.VreeActivationHeight) = _prior;

        private bool CanCertify(long next, IReadOnlyCollection<string>? agreed = null) =>
            BootstrapResetService.SeedsCanCertify(_reset, agreed ?? _seeds, next, _ => _reset, _ => null);

        [Fact]
        public void ASeedCommittee_IsAReachableQuorum_ThroughItsHandover_AndNotPastIt()
        {
            Assert.Equal(1100, VreeElection.TermOf(_reset, _ => null)!.LapseHeight);
            Assert.True(CanCertify(1001));
            Assert.True(CanCertify(1100 + VreeElection.HandoverBlocks));
            Assert.False(CanCertify(1100 + VreeElection.HandoverBlocks + 1));
            Assert.False(CanCertify(1712));
        }

        [Fact]
        public void TooFewAgreedSeeds_AreNoQuorum_WithinTheTermAsBefore()
        {
            Assert.False(CanCertify(1050, new[] { "xSeedA" }));
            Assert.True(CanCertify(1050, new[] { "xSeedA", "xSeedB" }));
        }

        [Fact]
        public void BelowTheDrawnCommitteeGate_ACommitteeHasNoTerm_AndStaysReachable()
        {
            Globals.DrawnCommitteeHeight = long.MaxValue;
            Assert.True(CanCertify(5000));
        }

        [Fact]
        public void PastTheLapse_TheLadderSurveysAndProposes_WhereBeforeItSawAReachableQuorum()
        {
            var state = new BootstrapResetService.State();
            var reachable = CanCertify(1113);
            for (var i = 0; i < BootstrapResetService.RequiredConsecutiveSurveys - 1; i++)
                Assert.Equal(BootstrapResetService.Decision.StreakAdvanced,
                    BootstrapResetService.Decide(state, 0, CasterMembershipStore.BootstrapResetMinStallSeconds, reachable, NetworkStallSurvey.Verdict.Stalled));
            Assert.Equal(BootstrapResetService.Decision.Propose,
                BootstrapResetService.Decide(state, 0, CasterMembershipStore.BootstrapResetMinStallSeconds, reachable, NetworkStallSurvey.Verdict.Stalled));

            var within = new BootstrapResetService.State();
            Assert.Equal(BootstrapResetService.Decision.QuorumReachableBySeeds,
                BootstrapResetService.Decide(within, 0, CasterMembershipStore.BootstrapResetMinStallSeconds, CanCertify(1112), NetworkStallSurvey.Verdict.Stalled));
        }
    }
}
