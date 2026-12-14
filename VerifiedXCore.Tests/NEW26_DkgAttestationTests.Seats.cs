using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SeatRolesHeight a public vault's key ceremony is judged against the seats (trust model of 3 December 2026,
    /// section 4.1): its participants are seats in force at the block, its participation is counted against their number
    /// N whether or not their heartbeats were mined, and no ceremony is taken while N is below 90% of the reference.
    /// Driven through VerifyTX at a block height, as block validation judges a contract creation.
    /// </summary>
    public partial class NEW26_DkgAttestationTests
    {
        private sealed class SeatGates : IDisposable
        {
            private readonly long _pop = Globals.SeatPopulationHeight, _roles = Globals.SeatRolesHeight, _cp = Globals.SeatChangePointBlocks;
            public SeatGates(long roles)
            {
                Globals.SeatPopulationHeight = 0;
                Globals.SeatChangePointBlocks = 50;
                Globals.SeatRolesHeight = roles;
            }
            public void Dispose() { Globals.SeatPopulationHeight = _pop; Globals.SeatRolesHeight = _roles; Globals.SeatChangePointBlocks = _cp; }
        }

        /// <summary>The seats in force for block 100: the set taken at change point 50.</summary>
        private static void SeatsInForce(IEnumerable<string> members, int? reference = null)
        {
            var list = members.OrderBy(a => a, StringComparer.Ordinal).ToList();
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = 50, Members = list, Reference = reference ?? list.Count });
        }

        [Fact]
        public async Task FromSeatRolesHeight_AParticipantThatIsNotASeat_IsRefused()
        {
            using var gates = new SeatGates(roles: 100);
            SeatsInForce(_public.Take(9).Select(v => v.Address));      // _public[9] is active, funded and aged, but no seat
            var uid = NewUid();
            var (ok, message) = await Verify(CreateFor(uid, _public, Proof(uid, _public)));
            Assert.False(ok);
            Assert.Contains("is not an eligible validator", message);

            var seats = _public.Take(9).ToList();
            var uid2 = NewUid();
            var (seated, seatedWhy) = await Verify(CreateFor(uid2, seats, Proof(uid2, seats)));
            Assert.True(seated, seatedWhy);
        }

        [Fact]
        public async Task FromSeatRolesHeight_ParticipationIsCountedAgainstN_NotAgainstWhoseHeartbeatsWereMined()
        {
            using var gates = new SeatGates(roles: 100);
            // Eleven seats: the ten public validators and one whose heartbeats no block carries. 90% of 11 is 10.
            SeatsInForce(_public.Select(v => v.Address).Append(_otherCreator.Address));
            var nine = _public.Take(9).ToList();
            var uid = NewUid();
            var (ok, message) = await Verify(CreateFor(uid, nine, Proof(uid, nine)));
            Assert.False(ok);
            Assert.Contains("at least 10 of the 11 eligible validators", message);

            // Below the height the same ceremony is judged against the ten active validators, and nine of them suffice.
            using var below = new SeatGates(roles: 101);
            var uid2 = NewUid();
            var (old, oldWhy) = await Verify(CreateFor(uid2, nine, Proof(uid2, nine)));
            Assert.True(old, oldWhy);
        }

        [Fact]
        public async Task WhileTheSeatsAreBelowNinetyPercentOfTheirReference_NoPublicCeremonyIsTaken()
        {
            using var gates = new SeatGates(roles: 100);
            SeatsInForce(_public.Select(v => v.Address), reference: 12);  // 10 is below 90% of 12
            var uid = NewUid();
            var (ok, message) = await Verify(CreateFor(uid, _public, Proof(uid, _public)));
            Assert.False(ok);
            Assert.Equal(FrostDkgAttestation.CeremoniesStoppedReason, message);

            // A wallet is told before it runs one.
            Assert.Equal(FrostDkgAttestation.CeremoniesStoppedReason, FrostDkgAttestation.PreCeremonyShortfall(10, isS3C: false, s3cPoolSize: 0));

            // At 90% exactly ceremonies go on.
            SeatsInForce(_public.Select(v => v.Address), reference: 11);   // 10 x 10 = 100 is not below 9 x 11 = 99
            var uid2 = NewUid();
            var (fine, fineWhy) = await Verify(CreateFor(uid2, _public, Proof(uid2, _public)));
            Assert.True(fine, fineWhy);
        }

        [Fact]
        public async Task AnS3CVaultsCeremony_IsNotJudgedAgainstTheSeats()
        {
            using var gates = new SeatGates(roles: 100);
            SeatsInForce(_public.Select(v => v.Address), reference: 50);   // stopped for public ceremonies
            var uid = NewUid();
            var (ok, message) = await Verify(CreateFor(uid, _s3c, Proof(uid, _s3c), isS3C: true));
            Assert.True(ok, message);
        }

        [Fact]
        public void TheParticipantsALeaderPicks_AreSeats_FromSeatRolesHeight()
        {
            using var gates = new SeatGates(roles: 100);
            SeatsInForce(_public.Take(7).Select(v => v.Address));
            var active = VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidatorsAt(99);
            var picked = ValidatorBond.CeremonyEligible(active, 100).Select(v => v.ValidatorAddress).ToHashSet();
            Assert.All(_public.Take(7), v => Assert.Contains(v.Address, picked));
            Assert.DoesNotContain(_public[8].Address, picked);
            Assert.All(_s3c, v => Assert.Contains(v.Address, picked));    // S3C validators are left as they are
        }

        [Fact]
        public void AboveFiveHundredAndSixtyEightSeats_NinetyPercentCannotBeMet()
        {
            Assert.True(FrostDkgAttestation.PairParticipants(568) <= FrostDkgAttestation.MaxParticipants);
            Assert.True(FrostDkgAttestation.PairParticipants(569) > FrostDkgAttestation.MaxParticipants);
        }
    }
}
