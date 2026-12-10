using System;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The seed reset's stall survey, from SlashBurnHeight: a member slashed or exited as of the block after the tip cannot
    /// certify (the verifier leaves it out), so it leaves the committee gate as the election's survey does, and the countable
    /// members that must answer are those that leave too few silent to certify out of sight. A member whose exit point is the
    /// next block is still in the gate. Below the gate it is as before. For committees of three to five.
    /// </summary>
    public partial class VreeElectionTests
    {
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public void TheSeedResetSurvey_DropsExitedAndSlashedMembersFromItsCommitteeGate(int size)
        {
            using var gate = new BurnGate(H - 1_000);
            BondEveryone();
            var record = Ordinary(HeadSeq, 500, "prev", _committee.Take(size));
            var members = record.Casters.Select(c => c.Address).ToList();
            BondOf(members[0], exitHeight: H);               // exited by the tip's block
            BondOf(members[1], exitHeight: H + 1);           // its exit point is the next block: still in the gate
            if (size > 3) BondOf(members[2], slashedAt: H - 3);
            var expected = size > 3 ? new[] { members[0], members[2] } : new[] { members[0] };

            var (uncountable, quorum) = NetworkStallSurvey.CommitteeGate(record, H);
            Assert.Equal(expected.OrderBy(a => a, StringComparer.Ordinal), uncountable.OrderBy(a => a, StringComparer.Ordinal));
            Assert.Equal(NetworkStallSurvey.CommitteeQuorum(size, expected.Length), quorum);

            // The departed members answer at the tip; of the others, the first `answering` do.
            var committee = members.Select((a, i) => new NetworkStallSurvey.Node { Ip = $"10.6.0.{i + 1}", Address = a, IsCommittee = true }).ToList();
            var others = Enumerable.Range(0, 6).Select(i => new NetworkStallSurvey.Node { Ip = $"10.7.0.{i + 1}", Address = $"xOther{i}" }).ToList();
            var known = committee.Concat(others).ToList();
            var countable = committee.Where(n => !uncountable.Contains(n.Address)).ToList();
            for (var answering = 0; answering <= countable.Count; answering++)
            {
                var replies = others.Concat(committee.Where(n => uncountable.Contains(n.Address))).Concat(countable.Take(answering))
                    .Select(n => new NetworkStallSurvey.Reply { Ip = n.Ip, Height = H, TipHash = "t" }).ToList();
                var verdict = NetworkStallSurvey.Evaluate(known, replies, H, "t", quorum, uncountable).Verdict;
                Assert.Equal(countable.Count - answering >= ConsensusQuorum.Required(size), verdict == NetworkStallSurvey.Verdict.CommitteeUnreachable);
            }

            // Below the gate every member is in the gate, against the record's quorum.
            gate.Set(long.MaxValue);
            var (none, recordQuorum) = NetworkStallSurvey.CommitteeGate(record, H);
            Assert.Empty(none);
            Assert.Equal(ConsensusQuorum.Required(size), recordQuorum);
            Assert.Equal((0, 0), (NetworkStallSurvey.CommitteeGate(null, H).Uncountable.Count, NetworkStallSurvey.CommitteeGate(null, H).Quorum));
        }

        /// <summary>
        /// The seed reset's survey drops from its committee gate exactly the members the certificate verifier leaves out of the
        /// next block's attestors: slashed, exited, or holding no bond, as of the block after the tip.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public void TheSeedResetSurveysGate_LeavesOutExactlyWhatTheVerifierLeavesOut(int size)
        {
            using var gate = new BurnGate(H - 1_000);
            BondEveryone();
            var record = Ordinary(HeadSeq, 500, "prev", _committee.Take(size));
            var members = record.Casters.Select(c => c.Address).ToList();
            foreach (var m in members) BondOf(m);
            BondOf(members[0], exitHeight: H);
            BondOf(members[1], slashedAt: H - 3);
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Delete(members[2]);   // no bond
            if (size > 3) BondOf(members[3], exitHeight: H + 1);                                                    // still a member

            var set = members.ToHashSet(StringComparer.Ordinal);
            var countable = ConsensusCertificateVerifier.WithoutDeparted(set, H + 1);
            var (uncountable, quorum) = NetworkStallSurvey.CommitteeGate(record, H);
            Assert.Equal(set.Except(countable).OrderBy(a => a, StringComparer.Ordinal), uncountable.OrderBy(a => a, StringComparer.Ordinal));
            Assert.Equal(new[] { members[0], members[1], members[2] }.OrderBy(a => a, StringComparer.Ordinal), uncountable.OrderBy(a => a, StringComparer.Ordinal));
            Assert.Equal(NetworkStallSurvey.CommitteeQuorum(size, 3), quorum);
        }
    }
}
