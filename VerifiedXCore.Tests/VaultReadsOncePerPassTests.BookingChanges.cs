using System;
using System.Collections.Generic;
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

        // A claim can give a payment an earlier row. Closing a hold can move it to
        // a later one. All the following payments can change places in either case.
        [Theory]
        [InlineData(100, 0)]
        [InlineData(0, 0)]
        [InlineData(50, 0)]
        [InlineData(0, 9)]
        [InlineData(0, 50)]
        public async Task PaymentsThatChangePlaces_CheckTheirAmountsOnce(int claims, int gap)
        {
            using var heights = new BookingHeights();
            await Start();
            const string vault = "vault";
            const long height = 1_000;
            const int bookings = 100, groups = 20, outputs = 500;
            var address = BookingAddress(1);
            using var write = StateWriteContext.WritingAt(height);
            var held = Enumerable.Range(0, bookings + groups).Select(n => HeldForBooking(vault, $"{n:D3}", address, 20_000)).ToArray();
            foreach (var row in held) BtcAttestStore.SaveWithdrawal(row);
            for (var n = 0; n < held.Length - 1; n++)
                for (var i = 0; i < gap; i++)
                    BtcAttestStore.SaveWithdrawal(HeldForBooking(vault, $"{n:D3}:{i:D2}", address, 15_000));
            var earlier = Enumerable.Range(0, claims).Select(n => BookingPayment(vault, n, 1, height, (address, 19_000))).ToArray();
            foreach (var payment in earlier) BtcAttestStore.SavePayment(payment);
            for (var n = 0; n < groups; n++)
                BtcAttestStore.SavePayment(BookingPayment(vault, 1_000 + n, 2, height,
                    Enumerable.Range(0, outputs).Select(i => (address, i == n ? 19_000L : 30_000L - i)).ToArray()));

            using var operation = VaultFigureReads.Open();
            var start = BtcWithdrawals.HeldMatch.OutputsCheckedForTests;
            var sorted = BtcWithdrawals.HeldMatch.OutputsSortedForTests;
            var probes = BtcWithdrawals.HeldMatch.OutputIndexStepsForTests;
            var claimed = 0;
            var closed = 0;
            var assigned = new List<string>();
            BtcWithdrawals.BookingChosenForTests = (reference, txid) => assigned.Add(reference);
            try
            {
                for (var n = 0; ; n++)
                {
                    assigned.Clear();
                    var read = BtcWithdrawals.FullAwaited(vault, height, null);
                    var count = claims - claimed + groups;
                    Assert.Equal(held.Skip(closed).Take(count).Select(row => row.Ref), assigned);
                    // The rows between earlier winners are still there for every later payment.
                    Assert.Equal(count + gap * (count * closed + count * (count - 1) / 2), read.Work);
                    if (n == bookings) break;
                    if (claimed < claims && (claims == bookings || n % 2 == 0))
                    {
                        var payment = earlier[claimed++];
                        payment.ClaimedByRef = "paid";
                        BtcAttestStore.SavePayment(payment);
                    }
                    else
                    {
                        var row = held[closed++];
                        row.State = VaultWithdrawalState.Settled;
                        BtcAttestStore.SaveWithdrawal(row);
                    }
                }
            }
            finally { BtcWithdrawals.BookingChosenForTests = null; }
            var checks = BtcWithdrawals.HeldMatch.OutputsCheckedForTests - start;
            sorted = BtcWithdrawals.HeldMatch.OutputsSortedForTests - sorted;
            probes = BtcWithdrawals.HeldMatch.OutputIndexStepsForTests - probes;
            Console.WriteLine($"Claims {claims}, gap {gap}, output checks {checks}, sorted once {sorted}, binary search comparisons {probes}");
            Assert.InRange(checks, groups * outputs, 2 * groups * outputs);
            Assert.InRange(sorted, 0, groups * outputs);
            Assert.InRange(probes, 0, 9 * groups * bookings * (gap + 1));
        }

        [Fact]
        public async Task AlternatingDestinations_KeepTheSearchEvenWhenTheFirstAddressWins()
        {
            using var heights = new BookingHeights();
            await Start();
            const string vault = "vault";
            const long height = 1_000;
            const int bookings = 100, groups = 20, outputs = 500;
            var (a, b) = (BookingAddress(1), BookingAddress(2));
            using var write = StateWriteContext.WritingAt(height);
            var held = Enumerable.Range(0, bookings + groups + 2)
                .Select(n => HeldForBooking(vault, $"{n:D3}", n % 2 == 0 ? b : a, 20_000)).ToArray();
            foreach (var row in held) BtcAttestStore.SaveWithdrawal(row);
            for (var n = 0; n < groups; n++)
                BtcAttestStore.SavePayment(BookingPayment(vault, n, 1, height, Enumerable.Range(0, outputs)
                    .Select(i => (i % 2 == 0 ? a : b, i / 2 == n ? 19_000L : 30_000L - i)).ToArray()));

            using var operation = VaultFigureReads.Open();
            var start = BtcWithdrawals.HeldMatch.OutputsCheckedForTests;
            var assigned = new List<string>();
            BtcWithdrawals.BookingChosenForTests = (reference, txid) => assigned.Add(reference);
            try
            {
                for (var n = 0; n <= bookings; n++)
                {
                    assigned.Clear();
                    var read = BtcWithdrawals.FullAwaited(vault, height, null);
                    Assert.Equal(held.Skip(n).Take(groups).Select(row => row.Ref), assigned);
                    Assert.Equal(groups + groups / 2, read.Work);
                    if (n == bookings) break;
                    held[n].State = VaultWithdrawalState.Settled;
                    BtcAttestStore.SaveWithdrawal(held[n]);
                }
            }
            finally { BtcWithdrawals.BookingChosenForTests = null; }
            var checks = BtcWithdrawals.HeldMatch.OutputsCheckedForTests - start;
            Console.WriteLine($"Alternating addresses, output checks {checks}");
            Assert.InRange(checks, groups * outputs, 2 * groups * outputs);
        }

        [Fact]
        public async Task ASettledWinnerIsNotReturnedAfterSeveralPaymentsAreClaimedTogether()
        {
            using var heights = new BookingHeights();
            await Start();
            const string vault = "vault";
            const long height = 1_000;
            var address = BookingAddress(1);
            using var write = StateWriteContext.WritingAt(height);
            var earlier = Enumerable.Range(0, 9).Select(n => BookingPayment(vault, n, 1, height, (address, 19_000))).ToArray();
            for (var n = 0; n < earlier.Length; n++)
            {
                BtcAttestStore.SaveWithdrawal(HeldForBooking(vault, $"a{n:D3}", address, 20_000));
                BtcAttestStore.SavePayment(earlier[n]);
            }
            var last = HeldForBooking(vault, "z", address, 25_000);
            BtcAttestStore.SaveWithdrawal(last);
            BtcAttestStore.SavePayment(BookingPayment(vault, 9, 2, height, (address, 24_000)));
            using var operation = VaultFigureReads.Open();
            Assert.EndsWith("0009=z", Matched(vault, height));
            foreach (var payment in earlier)
            {
                payment.ClaimedByRef = "paid";
                BtcAttestStore.SavePayment(payment);
            }
            last.State = VaultWithdrawalState.Settled;
            BtcAttestStore.SaveWithdrawal(last);
            var fresh = MatchedPlainly(vault, height);
            Assert.Empty(fresh.Assigned);
            Assert.Equal($"{fresh.Work} {fresh.Steps} {fresh.Assigned}", Matched(vault, height));
        }

        // The payment pays two addresses. While the first address comes first the second is not asked, and its next row
        // the payment fits may be too far on to be followed. It must still be found once the first address has none.
        [Theory]
        [InlineData(3)]
        [InlineData(8)]
        [InlineData(9)]
        [InlineData(40)]
        public async Task AnAddressNotAskedForAWhile_StillGivesItsNextRow_HoweverFarOn(int between)
        {
            using var heights = new BookingHeights();
            await Start();
            const string vault = "vault";
            const long height = 1_000;
            var (first, second) = (BookingAddress(1), BookingAddress(2));
            using var write = StateWriteContext.WritingAt(height);
            var (atFirst, atSecond) = (HeldForBooking(vault, "b", first, 20_000), HeldForBooking(vault, "a", second, 20_000));
            foreach (var row in Enumerable.Range(0, between).Select(n => HeldForBooking(vault, $"c{n:D3}", second, 5_000)) // too small for the payment
                         .Append(HeldForBooking(vault, "z", second, 20_000)).Append(atFirst).Append(atSecond)) BtcAttestStore.SaveWithdrawal(row);
            BtcAttestStore.SavePayment(BookingPayment(vault, 0, 1, height, (first, 19_000), (second, 19_000)));
            using var operation = VaultFigureReads.Open();
            void Gives(string reference)
            {
                var fresh = MatchedPlainly(vault, height);
                Assert.Equal("0000=" + reference, fresh.Assigned);
                Assert.Equal($"{fresh.Work} {fresh.Steps} {fresh.Assigned}", Matched(vault, height));
            }
            Gives("a");
            foreach (var (row, next) in new[] { (atSecond, "b"), (atFirst, "z") })
            {
                row.State = VaultWithdrawalState.Settled;
                BtcAttestStore.SaveWithdrawal(row);
                Gives(next);
            }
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

        [Theory]
        [InlineData(41, true)]
        [InlineData(43, false)]
        [InlineData(47, false)]
        public async Task TakingWinnersAndClosingHolds_StillChargesTheSameAtEveryCut(int seed, bool equal)
        {
            using var heights = new BookingHeights();
            await Start();
            const string vault = "vault";
            const long height = 1_000;
            var draw = new Random(seed);
            var addresses = Enumerable.Range(1, 3).Select(BookingAddress).ToArray();
            using var write = StateWriteContext.WritingAt(height);
            long Amount() => equal ? 20_000 : 20_000 + draw.Next(5) * 2_000;
            var held = Enumerable.Range(0, 72).Select(n => HeldForBooking(vault, $"{n:D3}", addresses[n % 3], Amount())).ToList();
            foreach (var row in held)
            {
                row.MinPayoutShareSats = draw.Next(3) == 0 ? row.AmountSats - 1_000 : 0;
                BtcAttestStore.SaveWithdrawal(row);
            }
            var payments = Enumerable.Range(0, 48).Select(n => BookingPayment(vault, n, draw.Next(6), height,
                Enumerable.Range(0, 30).Select(i => (addresses[(i + n) % 3], Amount() - 1_000)).ToArray())).ToDictionary(p => p.Txid);
            foreach (var payment in payments.Values) BtcAttestStore.SavePayment(payment);

            using var operation = VaultFigureReads.Open();
            int claimed = 0, closed = 0;
            for (var turn = 0; turn < 60; turn++)
            {
                var winners = new List<string>();
                var plain = MatchedPlainly(vault, height, winners: winners);
                var expected = $"{plain.Work} {plain.Steps} {plain.Assigned}";
                Assert.Equal(expected, Matched(vault, height));
                var limit = draw.Next(1 + (int)plain.Work);
                var partial = MatchedPlainly(vault, height, limit);
                Assert.Equal($"{partial.Work} {partial.Steps} {partial.Assigned}", Matched(vault, height, limit));
                if (turn % 2 == 0) Assert.Equal(expected, Matched(vault, height));
                if (turn % 3 == 1)
                {
                    var at = (closed++ % 3) switch { 0 => 0, 1 => held.Count / 2, _ => held.Count - 1 };
                    var row = held[at];
                    held.RemoveAt(at);
                    row.State = VaultWithdrawalState.Settled;
                    BtcAttestStore.SaveWithdrawal(row);
                }
                else
                {
                    var payment = payments[winners[draw.Next(winners.Count)]];
                    payment.ClaimedByRef = "paid";
                    BtcAttestStore.SavePayment(payment);
                    claimed++;
                }
            }
            Assert.Equal((40, 20), (claimed, closed));
        }
    }
}
