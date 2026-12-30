using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// How long the maintenance holds of one committee keep the electors from replacing it: an hour in its term, all of them together, by
    /// each elector's own count.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>What an elector says when it is asked for the election at this tip after it stood that long; no member of the committee answers.</summary>
        private static string AskedToElect(long stood)
        {
            TipMade(stood);
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true);
            var answer = VreeService.AnswerSignature(Globals.LastBlock.Height, 0);
            return answer.Signature.Length > 0 ? "signed" : answer.Refusal;
        }

        private const string Held = "rule 4: a maintenance hold is active";

        /// <summary>
        /// The committee signs a hold with every block and makes the next one just before the hold is over. Together they keep an elector from
        /// signing for an hour; from then on it signs as soon as an election opens. It does not matter what becomes of the records: carried by
        /// a block, dropped because none carried them, or each in the place of the one before.
        /// </summary>
        [Theory]
        [InlineData(3_600, 1, "kept")]
        [InlineData(3_600, 1, "dropped")]
        [InlineData(3_600, 1, "replaced")]
        [InlineData(1_800, 2, "kept")]
        [InlineData(1_800, 2, "replaced")]
        [InlineData(700, 5, "dropped")]
        public async Task ACommitteeThatSignsAHoldWithEveryBlock_HoldsTheElectionOffForAnHourInAll(int seconds, int holds, string records)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(700, _ => _seats, Honest);
            for (var i = 1; i <= holds + 3; i++)
            {
                if (records != "kept" && i > 1) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").DeleteMany(r => r.RecordSeq > 0);
                CasterMembershipStore.InvalidateCache();
                if (records == "dropped" && i > 1) Assert.Equal("signed", AskedToElect(400));      // nothing holds it off meanwhile
                Pending(VreeElection.MaintenanceHoldChangeType, Globals.LastBlock.Height + 1, seconds);
                foreach (var stood in new long[] { 310, seconds / 2, seconds - 10 })
                    if (stood >= 310) Assert.Equal((i, stood, i <= holds ? Held : "signed"), (i, stood, AskedToElect(stood)));
                await RunCommittee(Globals.LastBlock.Height + 1, _ => _seats, Honest);
            }
        }

        /// <summary>
        /// Only the time counts in which a hold kept the elector from signing. An operator can announce as many as it likes and use a little of each,
        /// and a restart that is over before an election would open uses nothing.
        /// </summary>
        [Fact]
        public async Task AHoldThatWasHardlyNeeded_UsesHardlyAnyOfTheHour()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(700, _ => _seats, Honest);
            for (var i = 0; i < 6; i++)
            {
                Pending(VreeElection.MaintenanceHoldChangeType, Globals.LastBlock.Height + 1, 3_600);
                Assert.StartsWith("no election is open", AskedToElect(200));
                Assert.Equal((i, Held), (i, AskedToElect(500)));                                   // six times 500 seconds
                await RunCommittee(Globals.LastBlock.Height + 1, _ => _seats, Honest);
            }
            Pending(VreeElection.MaintenanceHoldChangeType, Globals.LastBlock.Height + 1, 3_600);
            Assert.Equal((Held, Held, "signed"), (AskedToElect(400), AskedToElect(600), AskedToElect(601)));
        }

        /// <summary>The next term has an hour of its own, whatever the one before it used.</summary>
        [Fact]
        public async Task TheNextTerm_HasAnHourOfItsOwn()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(700, _ => _seats, Honest);
            Pending(VreeElection.MaintenanceHoldChangeType, 701, 3_600);
            Assert.Equal((Held, "signed"), (AskedToElect(3_590), AskedToElect(3_610)));
            await RunCommittee(701, _ => _seats, Honest);
            Pending(VreeElection.MaintenanceHoldChangeType, 702, 3_600);
            Assert.Equal("signed", AskedToElect(400));

            var (elected, refusals) = ElectedAtTheTip(Outside, stood: 700);
            Assert.True(elected != null, string.Join(" | ", refusals));
            var prior = Globals.MembershipUncarriedReplaceHeight;
            Globals.MembershipUncarriedReplaceHeight = Start;                                      // the holds no block carried do not keep the elected one's block out
            try
            {
                var (taken, why) = await Takes(RealBlock(MembersOf(elected!), elected));
                Assert.True(taken, why);
            }
            finally { Globals.MembershipUncarriedReplaceHeight = prior; }
            Pending(VreeElection.MaintenanceHoldChangeType, 703, 3_600);
            var elector = _seats.First(s => !MembersOf(elected!).Contains(s));
            (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (elector.Address, elector.Key, elector.Pub), elector.Address);
            Assert.Equal((Held, Held), (AskedToElect(400), AskedToElect(3_500)));
        }
    }
}
