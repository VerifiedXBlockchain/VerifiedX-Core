using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// In a drawn term (trust model item 11) the committee does not choose who fills a vacant seat: a record may add one
    /// member, the next address in the term's draw order that has not sat this term, and the term's records together may
    /// take out at most two of five members. Here the term started below the gate, so no seed drew it: its order is the
    /// seats in force ranked by the hash of the record that started it.
    /// </summary>
    public partial class VreeElectionTests
    {
        private List<string> ExpectedFillOrder() =>
            VreeElection.Ranked(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("VFX_COMMITTEE_FILL_V1|" + _head.RecordHash))).ToLowerInvariant(),
                _electors.Concat(_committee).Select(m => m.Address));

        private CasterMembershipRecord Append(CasterMembershipRecord prev, long effective, IEnumerable<Member> members, string change, out string why)
        {
            var record = Signed(Ordinary(prev.RecordSeq + 1, effective, prev.RecordHash, members, change), Members(prev).Take(prev.Casters.Count / 2 + 1));
            CasterMembershipStore.TryAppend(record, out why);
            return record;
        }

        [Fact]
        public void AVacantSeat_GoesToTheNextAddressInTheDrawOrder_AndToNobodyElse()
        {
            using var gates = new DrawnGates(H);
            SeatsInForceAt(H, _electors.Concat(_committee).Select(m => m.Address));
            StallAt(H + 20, 5);

            var order = ExpectedFillOrder();
            var next = order.First(a => !_committee.Any(m => m.Address == a));
            var demoted = Append(_head, H + 21, _committee.Take(4), "Demotion", out var why);
            Assert.True(why.Length == 0, why);
            Assert.Equal(next, VreeElection.NextFill(demoted, CasterMembershipStore.GetBySeq));

            // Any other seat is refused, however many members sign it.
            var other = _electors.First(m => m.Address != next);
            var wrong = Signed(Ordinary(demoted.RecordSeq + 1, H + 22, demoted.RecordHash, _committee.Take(4).Append(other), "Promotion"), _committee.Take(4));
            Assert.False(CasterMembershipStore.TryAppend(wrong, out var refused));
            Assert.Contains("draw order", refused);

            var right = Append(demoted, H + 22, _committee.Take(4).Append(Of(next)), "Promotion", out why);
            Assert.True(why.Length == 0, why);
            // The demoted member sat this term: the next seat skips it, and the one just filled.
            var after = order.First(a => !_committee.Any(m => m.Address == a) && a != next);
            Assert.Equal(after, VreeElection.NextFill(right, CasterMembershipStore.GetBySeq));
        }

        [Fact]
        public void ADrawnTerm_TakesOutAtMostTwoOfFive()
        {
            using var gates = new DrawnGates(H);
            SeatsInForceAt(H, _electors.Concat(_committee).Select(m => m.Address));
            StallAt(H + 20, 5);

            var members = _committee.ToList();
            var prev = _head;
            var height = H + 21;
            for (var i = 0; i < 2; i++)
            {
                members.RemoveAt(members.Count - 1);
                prev = Append(prev, height++, members, "Demotion", out var why);
                Assert.True(why.Length == 0, why);
                members.Add(Of(VreeElection.NextFill(prev, CasterMembershipStore.GetBySeq)!));
                prev = Append(prev, height++, members, "Promotion", out why);
                Assert.True(why.Length == 0, why);
            }
            members.RemoveAt(members.Count - 1);
            var third = Signed(Ordinary(prev.RecordSeq + 1, height, prev.RecordHash, members, "Demotion"), Members(prev).Take(3));
            Assert.False(CasterMembershipStore.TryAppend(third, out var refused));
            Assert.Contains("at most 2", refused);
        }

        /// <summary>
        /// The first drawn term counts from the committee in force at the gate: removals and fills from before the gate take
        /// nothing from its allowance, and who sat before it does not shorten its draw order.
        /// </summary>
        [Fact]
        public void TheFirstDrawnTerm_CountsFromTheCommitteeInForceAtTheGate()
        {
            using var gates = new DrawnGates(H);
            SeatsInForceAt(H, _electors.Concat(_committee).Select(m => m.Address));
            StallAt(H - 50, 5);
            var members = _committee.ToList();
            var prev = _head;
            var height = H - 40L;
            for (var i = 0; i < 2; i++)
            {
                members.RemoveAt(members.Count - 1);
                prev = Append(prev, height++, members, "Demotion", out var why);
                Assert.True(why.Length == 0, why);
                members.Add(_electors[i]);
                prev = Append(prev, height++, members, "Promotion", out why);
                Assert.True(why.Length == 0, why);
            }

            StallAt(H + 20, 5);
            for (var i = 0; i < 2; i++)
            {
                members.RemoveAt(members.Count - 1);
                prev = Append(prev, H + 21 + 2 * i, members, "Demotion", out var why);
                Assert.True(why.Length == 0, why);
                members.Add(Of(VreeElection.NextFill(prev, CasterMembershipStore.GetBySeq)!));
                prev = Append(prev, H + 22 + 2 * i, members, "Promotion", out why);
                Assert.True(why.Length == 0, why);
            }
        }

        /// <summary>
        /// Records that change nobody, however many, do not push a term's removals out of what is counted: the whole term is
        /// read, so the allowance stays spent.
        /// </summary>
        [Fact]
        public void RecordsThatChangeNobody_DoNotResetTheRemovalAllowance()
        {
            using var gates = new DrawnGates(H);
            SeatsInForceAt(H, _electors.Concat(_committee).Select(m => m.Address));
            StallAt(H + 20, 5);
            var members = _committee.ToList();
            var prev = _head;
            var height = H + 21L;
            for (var i = 0; i < 2; i++)
            {
                members.RemoveAt(members.Count - 1);
                prev = Append(prev, height++, members, "Demotion", out var why);
                Assert.True(why.Length == 0, why);
                members.Add(Of(VreeElection.NextFill(prev, CasterMembershipStore.GetBySeq)!));
                prev = Append(prev, height++, members, "Promotion", out why);
                Assert.True(why.Length == 0, why);
            }
            for (var i = 0; i < 40; i++)
            {
                prev = Append(prev, height++, members, "Demotion", out var why);
                Assert.True(why.Length == 0, why);
            }
            members.RemoveAt(members.Count - 1);
            var third = Signed(Ordinary(prev.RecordSeq + 1, height, prev.RecordHash, members, "Demotion"), Members(prev).Take(3));
            Assert.False(CasterMembershipStore.TryAppend(third, out var refused));
            Assert.Contains("at most 2", refused);
        }

        [Fact]
        public void ADrawnCommittee_FillsOneSeatAtATime()
        {
            using var gates = new DrawnGates(H);
            SeatsInForceAt(H, _electors.Concat(_committee).Select(m => m.Address));
            StallAt(H + 20, 5);
            var demoted = Append(_head, H + 21, _committee.Take(3), "Demotion", out var why);
            Assert.True(why.Length == 0, why);
            var two = Signed(Ordinary(demoted.RecordSeq + 1, H + 22, demoted.RecordHash, _committee.Take(3).Concat(_electors.Take(2)), "Promotion"), _committee.Take(3));
            Assert.False(CasterMembershipStore.TryAppend(two, out var refused));
            Assert.Contains("one seat at a time", refused);
        }

        [Fact]
        public void BelowTheGate_TheCommitteeStillChoosesWhoFillsASeat()
        {
            using var gates = new DrawnGates(long.MaxValue);
            SeatsInForceAt(H, _electors.Concat(_committee).Select(m => m.Address));
            StallAt(H + 20, 5);
            var demoted = Append(_head, H + 21, _committee.Take(4), "Demotion", out var why);
            Assert.True(why.Length == 0, why);
            Assert.Null(VreeElection.NextFill(demoted, CasterMembershipStore.GetBySeq));
            var chosen = ExpectedFillOrder().Last(a => !_committee.Any(m => m.Address == a));
            Append(demoted, H + 22, _committee.Take(4).Append(Of(chosen)), "Promotion", out why);
            Assert.True(why.Length == 0, why);
        }
    }
}
