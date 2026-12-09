using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The trust model's quorums are whole numbers, and what they promise must hold at every N, not only at the one a test
    /// happens to pick. For every N from 3 up to the largest P whose ceremony fits (b = the dishonest bound, the largest whole
    /// number below N/3; F = N/3 rounded down, the most that may be missing):
    /// <list type="bullet">
    /// <item>A fresh 90/55 key cannot be signed by b dishonest holders, and still signs with F of the seats missing.</item>
    /// <item>From the rooms' floor of 52 seats up, a fresh key has room above the spare the pace needs, and 51 does not.</item>
    /// <item>Two thirds of P (burn attestations, Bitcoin reports): any two quorums share an honest seat, and a quorum forms
    /// with b seats silent.</item>
    /// </list>
    /// All through the production functions, on the real network clock.
    /// </summary>
    [Collection("DbContextSequential")]
    public class IntegerQuorumBoundaryTests : IDisposable
    {
        private readonly (long, long, long, long) _prior =
            (Globals.SeatChangePointBlocks, Globals.RekeyBudgetBlocks, Globals.SeatLeaveWindowBlocks, Globals.SeatJoinWindowBlocks);

        public IntegerQuorumBoundaryTests()
        {
            // The live networks' clock (Globals' defaults; other tests shorten it).
            (Globals.SeatChangePointBlocks, Globals.RekeyBudgetBlocks, Globals.SeatLeaveWindowBlocks, Globals.SeatJoinWindowBlocks) = (7_200, 14_400, 7_200, 204_000);
        }

        public void Dispose() =>
            (Globals.SeatChangePointBlocks, Globals.RekeyBudgetBlocks, Globals.SeatLeaveWindowBlocks, Globals.SeatJoinWindowBlocks) = _prior;

        private static int B(int n) => (n - 1) / 3;
        private static int F(int n) => n / 3;

        /// <summary>The largest P whose public ceremony (90% of the eligible validators) fits the participants a DKG proof may list.</summary>
        private static int LargestCeremonyP()
        {
            var n = FrostDkgAttestation.MinParticipants;
            while (FrostDkgAttestation.PairParticipants(n + 1) <= FrostDkgAttestation.MaxParticipants) n++;
            return n;
        }

        [Fact]
        public void TheLargestPWhoseCeremonyFits_Is568()
        {
            // Above it 90% of P is more than 512 and no public key can be made or re-keyed (VerifiedX-Issues#753 notes the
            // ruling this needs). Pinned so a change to either number is seen here.
            Assert.Equal(568, LargestCeremonyP());
        }

        [Fact]
        public void AFresh9055Key_CannotBeSignedByTheDishonest_AndSignsWithAThirdMissing_AtEveryN()
        {
            for (var n = 3; n <= LargestCeremonyP(); n++)
            {
                var holders = FrostDkgAttestation.PairParticipants(n);
                var threshold = FrostDkgAttestation.PairThreshold(holders);
                Assert.True(holders <= n || n < FrostDkgAttestation.MinParticipants, $"N={n}: {holders} holders");
                Assert.True(threshold > Math.Min(B(n), holders), $"N={n}: {threshold} of {holders} can be signed by {B(n)} dishonest");
                Assert.True(holders - F(n) >= threshold, $"N={n}: {threshold} of {holders} cannot sign with {F(n)} missing");
            }
        }

        [Fact]
        public void FromTheRoomsFloorUp_AFreshKeyHasRoomAboveTheSpare_AndBelowItNot()
        {
            int RoomOverSpare(int n)
            {
                var seats = Enumerable.Range(0, n).Select(i => $"seat{i:D4}").ToList();
                var rooms = BtcVaultKeys.SeatRooms.OfSeats(seats);
                var holders = seats.Take(FrostDkgAttestation.PairParticipants(n)).ToList();
                return rooms.Room(holders, FrostDkgAttestation.PairThreshold(holders.Count)) - rooms.Spare;
            }
            for (var n = BtcVaultKeys.SeatRooms.RoomsFloorSeats; n <= LargestCeremonyP(); n++)
                Assert.True(RoomOverSpare(n) > 0, $"N={n}: no room above the spare");
            Assert.True(RoomOverSpare(BtcVaultKeys.SeatRooms.RoomsFloorSeats - 1) <= 0);   // the floor is the first such N
        }

        [Fact]
        public void TwoThirdsOfP_Intersect_AndFormWithTheDishonestSilent_AtEveryN()
        {
            foreach (var (name, need) in new (string, Func<int, int>)[] { ("burn attestation", BurnAttestations.Need), ("Bitcoin report", BtcAttestRules.RequiredSignatures) })
                for (var n = 3; n <= 1_000; n++)
                {
                    var q = need(n);
                    Assert.True(2 * q - n >= B(n) + 1, $"{name}, N={n}: two quorums of {q} need not share an honest seat");
                    Assert.True(n - B(n) >= q, $"{name}, N={n}: a quorum of {q} does not form with {B(n)} silent");
                }
        }
    }
}
