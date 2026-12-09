using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SeatRolesHeight an emergency election's electors are the seats in force at its bond height (trust model of
    /// 3 December 2026, section 4.1), less the sitting committee: a seat whose heartbeats no block carries is an elector,
    /// an active validator that is not a seat is not, and an S3C validator never is. A seat with no known address can
    /// ratify but is never ranked as a candidate. The superset that carried copies are checked against holds every seat.
    /// A caster must be a seat too, on the proposing and the signing side.
    /// </summary>
    public partial class VreeElectionTests
    {
        private sealed class SeatGates : IDisposable
        {
            private readonly (long, long, long) _prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks);
            public SeatGates(long roles)
            {
                Globals.SeatPopulationHeight = 0;
                Globals.SeatChangePointBlocks = 100;
                Globals.SeatRolesHeight = roles;
            }
            public void Dispose() => (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks) = _prior;
        }

        private static void SeatsInForceAt(long height, IEnumerable<string> members) =>
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = ValidatorSeats.ChangePointAtOrBelow(height - 1),
                Members = members.OrderBy(a => a, StringComparer.Ordinal).ToList(),
            });

        [Fact]
        public void FromSeatRolesHeight_TheElectorsAreTheSeats_LessTheCommittee()
        {
            using var gates = new SeatGates(roles: H);
            const string silentSeat = "xSilentSeatNoHeartbeatInAnyBlock01";
            var seats = _electors.Take(8).Select(m => m.Address).Append(silentSeat).Append(_committee[0].Address).ToList();
            SeatsInForceAt(H, seats);
            VreeElection.ClearCachesForTests();

            var epoch = VreeElection.EpochForStall(H, "h")!;
            Assert.Equal(_electors.Take(8).Select(m => m.Address).Append(silentSeat).OrderBy(a => a, StringComparer.Ordinal),
                epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal));
            Assert.DoesNotContain(_electors[9].Address, epoch.Electors.Keys);   // active, but no seat
            Assert.DoesNotContain(_committee[0].Address, epoch.Electors.Keys);   // the committee stays out, as before
            Assert.DoesNotContain(silentSeat, epoch.Ranked);                      // can ratify, cannot be reached as a candidate
            Assert.Contains(_electors[0].Address, epoch.Ranked);

            Assert.Contains(silentSeat, VreeElection.ElectorSupersetAt(VrfSeed.AnchorHeight(H))!);
        }

        /// <summary>
        /// A seat the registry has no address for stays without one in the epoch (which every node must compute alike) and is
        /// not ranked; this node still asks it for its signature at the address its validator directory holds.
        /// </summary>
        [Fact]
        public void ASeatOutsideTheRegistry_IsReachedThroughTheValidatorDirectory()
        {
            using var gates = new SeatGates(roles: H);
            const string silentSeat = "xSilentSeatKnownToTheDirectory001";
            Globals.NetworkValidators[silentSeat] = new NetworkValidator { Address = silentSeat, IPAddress = "10.9.9.9", PublicKey = "04ab" };
            try
            {
                SeatsInForceAt(H, _electors.Take(4).Select(m => m.Address).Append(silentSeat));
                VreeElection.ClearCachesForTests();
                var epoch = VreeElection.EpochForStall(H, "h")!;
                // The epoch is chain-derived on every node: no address for the seat, and it is not ranked ...
                Assert.Equal("", epoch.Electors[silentSeat].IPAddress);
                Assert.DoesNotContain(silentSeat, epoch.Ranked);
                // ... but this node still asks it for its signature, at the address its own directory holds.
                Assert.Equal("10.9.9.9", VreeService.ContactIp(epoch.Electors[silentSeat]));
                Assert.Null(VreeService.ContactIp(new VerifiedXCore.Bitcoin.Models.VBTCValidator { ValidatorAddress = "xKnownNowhere", IPAddress = "" }));
            }
            finally
            {
                Globals.NetworkValidators.TryRemove(silentSeat, out _);
            }
        }

        /// <summary>When the election's anchor predates the seats, the superset still holds the first set and those after it.</summary>
        [Fact]
        public void WhenTheAnchorPredatesTheSeats_TheSupersetStillHoldsEverySeat()
        {
            using var gates = new SeatGates(roles: H);
            var anchor = VrfSeed.AnchorHeight(H);
            Globals.SeatPopulationHeight = anchor + 1;                     // the seats started after the anchor
            const string seat = "xSeatInForceAtTheRolesHeight00001";
            // The set in force at the roles height: taken at a change point after the anchor, as every set is here.
            var cp = ValidatorSeats.ChangePointAtOrBelow(H - 1);
            Assert.True(cp > anchor);
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = cp, Members = new List<string> { seat } });
            Assert.Contains(seat, VreeElection.ElectorSupersetAt(anchor)!);
        }

        /// <summary>
        /// Casters judge whether they can reach the electorate against the seats in force at their tip, as an election at that
        /// tip would: not against a set rounded back to before the last change point.
        /// </summary>
        [Fact]
        public void TheReachSet_IsTheSeatsInForceAtTheTip_NotBeforeTheLastChangePoint()
        {
            using var gates = new SeatGates(roles: 1);
            var cp = ValidatorSeats.ChangePointAtOrBelow(H);               // a change point at or below H (every 100 blocks)
            var store = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            store.Upsert(new SeatSetRow { ChangePointHeight = cp - 100, Members = _electors.Select(m => m.Address).OrderBy(a => a, StringComparer.Ordinal).ToList() });
            store.Upsert(new SeatSetRow { ChangePointHeight = cp, Members = _electors.Take(3).Select(m => m.Address).OrderBy(a => a, StringComparer.Ordinal).ToList() });
            VreeElection.ClearCachesForTests();
            var reach = VreeElection.ReachSetFor(cp + 50, "tip", new HashSet<string>(_committee.Select(m => m.Address), StringComparer.Ordinal))!;
            Assert.Equal(_electors.Take(3).Select(m => m.Address).OrderBy(a => a, StringComparer.Ordinal), reach.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal));
        }

        [Fact]
        public void BelowSeatRolesHeight_TheElectorsAreTakenAsBefore()
        {
            using var gates = new SeatGates(roles: H + 1);
            SeatsInForceAt(H, _electors.Take(3).Select(m => m.Address));
            VreeElection.ClearCachesForTests();
            Assert.Equal(12, VreeElection.EpochForStall(H, "h")!.Electors.Count);
        }

        [Fact]
        public void FromSeatRolesHeight_ACasterMustBeASeat_ToBeSigned()
        {
            var tip = Globals.LastBlock!.Height;
            using var gates = new SeatGates(roles: tip + 1);
            SeatsInForceAt(tip + 1, new[] { _electors[0].Address });
            var outsider = _electors[1];
            var refusal = CasterDiscoveryService.PromotionSigningRefusal(
                new CasterInfo { Address = outsider.Address, PeerIP = outsider.Ip, PublicKey = outsider.Pub }, tip, TimeUtil.GetTime());
            Assert.Equal("candidate is not a validator seat", refusal);
        }
    }
}
