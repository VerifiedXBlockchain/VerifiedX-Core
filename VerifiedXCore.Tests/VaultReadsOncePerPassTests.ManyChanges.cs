using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The match of held withdrawals to the payments they wait for, asked again after any number of payments were claimed and rows closed: who gets
    /// which payment and what is counted are those of a match made from nothing, whole or cut off anywhere.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// Earlier payments are claimed, or the rows they took are closed, and with them the row of a later payment that no other row fits. That one is
        /// given to no payment again, and every other gets the row it gets from nothing.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(8)]
        [InlineData(9)]
        [InlineData(12)]
        [InlineData(50)]
        [InlineData(60)] // as many as the wide payment has outputs
        [InlineData(61)]
        [InlineData(130)]
        public async Task ARowClosedWithManyOtherChanges_IsNotGivenToItsPaymentAgain(int changes)
        {
            const int outputs = 60;
            using var heights = new BookingHeights();
            await Start();
            const long height = 1_000;
            var transactions = 0; // a transaction is one of a kind, whatever vault it pays
            foreach (var wide in new[] { false, true })
                foreach (var closedEvery in new[] { 0, 1, 3 }) // none of the earlier rows is closed, all, every third
                    foreach (var others in new[] { 0, 6 })
                    {
                        var vault = $"vault {wide} {closedEvery} {others}";
                        var address = BookingAddress(1);
                        using var write = StateWriteContext.WritingAt(height);
                        var early = Enumerable.Range(0, changes).Select(n => HeldForBooking(vault, $"a{n:D3}", address, 20_000)).ToArray();
                        var last = HeldForBooking(vault, "z", address, 50_000);
                        foreach (var row in early.Append(last).Concat(Enumerable.Range(0, others).Select(n => HeldForBooking(vault, $"b{n}", address, 90_000)))) BtcAttestStore.SaveWithdrawal(row);
                        (string, long)[] Outputs(long sats) => wide ? Enumerable.Range(0, outputs).Select(i => (address, i == 7 ? sats : 5_000L + i)).ToArray() : new[] { (address, sats) };
                        var firsts = Enumerable.Range(0, changes).Select(n => BookingPayment(vault, transactions + n, 1, height, Outputs(19_000))).ToArray();
                        foreach (var payment in firsts.Append(BookingPayment(vault, transactions + changes, 2, height, Outputs(49_000)))) BtcAttestStore.SavePayment(payment);
                        transactions += changes + 1;

                        using var operation = VaultFigureReads.Open();
                        Assert.Contains("z", Matched(vault, height));
                        for (var n = 0; n < changes; n++)
                            if (closedEvery > 0 && n % closedEvery == 0)
                            {
                                early[n].State = VaultWithdrawalState.Settled;
                                BtcAttestStore.SaveWithdrawal(early[n]);
                            }
                            else
                            {
                                firsts[n].ClaimedByRef = "paid";
                                BtcAttestStore.SavePayment(firsts[n]);
                            }
                        last.State = VaultWithdrawalState.Settled;
                        BtcAttestStore.SaveWithdrawal(last);
                        var plain = MatchedPlainly(vault, height);
                        Assert.DoesNotContain("z", plain.Assigned);
                        for (var again = 0; again < 3; again++) Assert.Equal($"{plain.Work} {plain.Steps} {plain.Assigned}", Matched(vault, height));
                    }
        }

        /// <summary>
        /// Between two questions none to a hundred and thirty changes: payments claimed, dropped and open again, rows closed, those that were just given
        /// a payment most often. Then a question with any limit, one with another or the same, and one with none.
        /// </summary>
        [Theory]
        [InlineData(1, 1, 90, 60)]
        [InlineData(2, 3, 90, 60)]
        [InlineData(3, 2, 160, 120)]
        [InlineData(4, 4, 24, 20)]
        [InlineData(5, 1, 160, 90)]
        public async Task AnyChangesBetweenTwoQuestions_WithAnyLimits_GiveWhatAMatchFromNothingGives(int seed, int at, int rows, int paying)
        {
            using var heights = new BookingHeights();
            await Start();
            const long height = 1_000;
            var draw = new Random(seed);
            var addresses = Enumerable.Range(1, at).Select(BookingAddress).ToArray();
            using var write = StateWriteContext.WritingAt(height);
            long questions = 0, cut = 0, most = 0;
            for (var round = 0; round < 6; round++)
            {
                var vault = $"vault {round}";
                var equal = draw.Next(3) == 0;
                long Amount() => equal ? 20_000 : 20_000 + 2_000 * draw.Next(6);
                var held = Enumerable.Range(0, rows).Select(n => HeldForBooking(vault, $"{n:D3}", addresses[draw.Next(at)], Amount())).ToDictionary(r => r.Ref);
                foreach (var row in held.Values)
                {
                    row.MinPayoutShareSats = draw.Next(3) == 0 ? row.AmountSats - 1_000 : 0;
                    BtcAttestStore.SaveWithdrawal(row);
                }
                var payments = Enumerable.Range(0, paying).Select(n => BookingPayment(vault, 1_000 * round + n, draw.Next(4), height,
                    Enumerable.Range(0, new[] { 1, 2, 7, 8, 9, 40 }[draw.Next(6)]).Select(_ => (addresses[draw.Next(at)], Amount() - 1_000)).ToArray())).ToDictionary(p => p.Txid);
                foreach (var payment in payments.Values) BtcAttestStore.SavePayment(payment);

                using var operation = VaultFigureReads.Open();
                for (var turn = 0; turn < 22 && held.Count > 0; turn++)
                {
                    var winners = new List<string>();
                    var plain = MatchedPlainly(vault, height, winners: winners);
                    var whole = $"{plain.Work} {plain.Steps} {plain.Assigned}";
                    void Limited(long limit)
                    {
                        var partly = MatchedPlainly(vault, height, limit);
                        Assert.Equal($"{partly.Work} {partly.Steps} {partly.Assigned}", Matched(vault, height, limit));
                        (questions, cut) = (questions + 1, cut + (partly.Work > limit ? 1 : 0));
                    }
                    if (plain.Work < 40) for (var limit = plain.Work; limit >= 0; limit--) Limited(limit);
                    var some = draw.Next(1 + (int)plain.Work);
                    switch (draw.Next(5))
                    {
                        case 0: Limited(some); Limited(draw.Next(1 + some)); break;
                        case 1: Limited(some); Limited(some + draw.Next(20)); break;
                        case 2: Limited(some); Limited(some); break;
                        case 3: Limited(some); break; // and the changes come after a match that was cut off
                    }
                    if (draw.Next(4) > 0) Assert.Equal(whole, Matched(vault, height));

                    var changes = new[] { 0, 1, 2, 8, 9, 12, 40, 50, 130 }[draw.Next(9)];
                    var given = plain.Assigned.Split(',', StringSplitOptions.RemoveEmptyEntries);
                    var made = 0;
                    for (var n = 0; n < changes; n++)
                        switch (draw.Next(6))
                        {
                            case < 3 when winners.Count > 0:
                            {
                                var payment = payments[winners[draw.Next(Math.Min(winners.Count, 1 + changes))]];
                                if (payment.ClaimedByRef != null) break;
                                payment.ClaimedByRef = "paid";
                                BtcAttestStore.SavePayment(payment);
                                made++;
                                break;
                            }
                            case 3 when held.Count > 0:
                            {
                                var reference = held.Keys.OrderBy(r => r, StringComparer.Ordinal).ElementAt(draw.Next(2) == 0 ? 0 : draw.Next(held.Count));
                                held.Remove(reference, out var row);
                                row!.State = VaultWithdrawalState.Settled;
                                BtcAttestStore.SaveWithdrawal(row);
                                made++;
                                break;
                            }
                            default:
                            {
                                var payment = payments.Values.ElementAt(draw.Next(payments.Count));
                                if (draw.Next(2) == 0) payment.Dropped = !payment.Dropped;
                                else payment.ClaimedByRef = null;
                                BtcAttestStore.SavePayment(payment);
                                made++;
                                break;
                            }
                        }
                    Assert.True(given.Length <= rows);
                    most = Math.Max(most, made);
                }
            }
            Assert.True(questions > 100 && cut > 40 && most > 50, $"{questions} with a limit, {cut} of them cut off, {most} changes at most");
        }
    }
}
