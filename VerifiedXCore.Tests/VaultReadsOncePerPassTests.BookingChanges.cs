using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task ClaimingPayments_ReusesTheOutputsAlreadyMatchedAtEachAddress()
        {
            using var heights = new BookingHeights();
            await Start();
            const string vault = "vault";
            const int rows = 80, groups = 12, outputs = 60;
            const long height = 1_000;
            var (a, b) = (BookingAddress(1), BookingAddress(2));
            using var write = StateWriteContext.WritingAt(height);
            for (var n = 0; n < rows; n++)
                BtcAttestStore.SaveWithdrawal(HeldForBooking(vault, $"a{n:D3}", a, 20_000));
            BtcAttestStore.SaveWithdrawal(HeldForBooking(vault, "b", b, 15_000));
            for (var i = 0; i < groups; i++)
                BtcAttestStore.SavePayment(BookingPayment(vault, i, 1, height,
                    Enumerable.Range(0, outputs).Select(j => (a, 24_000L + j)).ToArray()));
            var claims = Enumerable.Range(0, 10).Select(i => BookingPayment(vault, 100 + i, 2, height, (a, 13_000), (b, 14_000))).ToList();
            foreach (var payment in claims) BtcAttestStore.SavePayment(payment);
            using var operation = VaultFigureReads.Open();
            var start = BtcWithdrawals.HeldMatch.OutputsCheckedForTests;
            foreach (var payment in claims)
            {
                var read = BtcWithdrawals.FullAwaited(vault, height, null);
                Assert.Equal(payment.Txid, Assert.Single(read.Payments).Key);
                Assert.Equal((groups + claims.Count(p => p.ClaimedByRef == null)) * rows + 1, read.Work);
                payment.ClaimedByRef = "paid";
                BtcAttestStore.SavePayment(payment);
            }
            var seen = BtcWithdrawals.HeldMatch.OutputsCheckedForTests - start;
            // Each output at a was tried once. Each payment at b was tried only when its turn came.
            Assert.Equal(groups * outputs + 2 * claims.Count, seen);
        }

        // A payment can win at one address and so leave a row for another payment at a
        // different address. Change which payments take part, including putting them back.
        [Theory]
        [InlineData(17)]
        [InlineData(53)]
        public async Task ChangingTheFirstPayment_LeavesTheSameAssignmentsAndChargesAsWalkingTheRows(int seed)
        {
            using var heights = new BookingHeights();
            await Start();
            const string vault = "vault";
            const long height = 1_000;
            using var write = StateWriteContext.WritingAt(height);
            var random = new Random(seed);
            var addresses = Enumerable.Range(1, 3).Select(BookingAddress).ToArray();
            var held = Enumerable.Range(0, 45).Select(n => HeldForBooking(vault, $"{n:D3}", addresses[n % 3], 20_000 + 2_000 * random.Next(4))).ToList();
            foreach (var row in held)
            {
                row.MinPayoutShareSats = random.Next(2) == 0 ? 0 : 21_000;
                BtcAttestStore.SaveWithdrawal(row);
            }
            var payments = Enumerable.Range(0, 18).Select(n => BookingPayment(vault, n, random.Next(3), height,
                Enumerable.Range(0, n % 2 == 0 ? 40 : 2).Select(_ =>
                    (addresses[random.Next(3)], 19_000L + 2_000 * random.Next(6))).ToArray())).ToArray();
            foreach (var payment in payments) BtcAttestStore.SavePayment(payment);

            string Limited(long room)
            {
                var read = new BtcWithdrawals.AwaitedRead(height, null);
                var whole = read.Read(vault, null, long.MaxValue, long.MaxValue, room);
                return $"{whole} {read.AssignmentSteps} {Text(read)}";
            }

            using var operation = VaultFigureReads.Open();
            for (var turn = 0; turn < 32; turn++)
            {
                var plain = MatchedPlainly(vault, height);
                var expected = $"{plain.Work} {plain.Steps} {plain.Assigned}";
                Assert.Equal(expected, Matched(vault, height));
                var room = random.Next(1 + (int)plain.Work);
                var warm = Limited(room);
                VaultFigureReads.OffForTests = true;
                try { Assert.Equal(Limited(room), warm); }
                finally { VaultFigureReads.OffForTests = false; }
                Assert.Equal(expected, Matched(vault, height));

                var payment = payments[random.Next(payments.Length)];
                if (turn % 3 == 0) payment.Dropped = !payment.Dropped;
                else payment.ClaimedByRef = payment.ClaimedByRef == null ? "paid" : null;
                BtcAttestStore.SavePayment(payment);
                if (turn % 4 != 0) continue;
                var row = held[random.Next(held.Count)];
                held.Remove(row);
                row.State = VaultWithdrawalState.Settled;
                BtcAttestStore.SaveWithdrawal(row);
            }
        }
    }
}
