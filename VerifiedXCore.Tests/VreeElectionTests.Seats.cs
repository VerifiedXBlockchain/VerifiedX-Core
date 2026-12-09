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
