using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task ReportFigures_OnlyActualDestinationsCanAddStepsToAnAssignment()
        {
            await Start();
            const string vault = "figures";
            var script = "0014" + new string('b', 40);
            using (StateWriteContext.WritingAt(Tip))
            {
                BtcAttestStore.SavePayment(BookingPayment(vault, 1, 1, Tip, (BookingAddress(1), 20_000)));
                BtcAttestStore.SavePayment(BookingPayment(vault, 2, 2, Tip, (script.ToUpperInvariant(), 20_000)));
                BtcAttestStore.SavePayment(BookingPayment(vault, 3, 3, Tip, (script, 20_000)));
            }
            // Give a private copy of the index one extra candidate for this destination.
            var rows = KeptPaymentsCache.PackedSeenSince(vault, 0, Tip, null);
            var set = new KeptPaymentsCache.KeptSet { Payments = rows.Payments };
            var expected = KeptPaymentsCache.OpenPayers(set, new[] { script }).ToArray();
            Assert.Equal(new[] { 2, 3 }.Select(n => n.ToString("x64")), expected.Select(i => set.Payments[i].Txid));
            var entries = set.ByDestination!;
            var hint = entries.Single(e => e.At == expected[0]).Hash;
            for (var i = 0; i < entries.Length; i++) entries[i].Hash = hint;
            Array.Sort(entries);
            Assert.Equal(expected, KeptPaymentsCache.OpenPayers(set, new[] { script }).ToArray());
        }

        [Theory]
        [InlineData(300, 300, true)]
        [InlineData(300, 300, false)]
        [InlineData(1200, 1200, true)]
        [InlineData(1200, 1200, false)]
        public async Task ReportFigures_AWaitingRequestUsesTheReportsRoom(int coins, int held, bool waiting)
        {
            var limits = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight);
            try
            {
                await Start();
                await FigureReport(coins, held, waiting, active: true, cold: false);
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = prior;
                RestoreBudgetHeights(limits);
            }
        }

        [Fact]
        public async Task ReportFigures_TenCoinsGiveTheSameRowsAndForgettingTheWindowDoesNotChangeTheCharge()
        {
            var limits = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight);
            try
            {
                await Start();
                var before = await FigureReport(10, 3, true, active: false, cold: false);
                var kept = await FigureReport(10, 3, true, active: true, cold: false);
                var fresh = await FigureReport(10, 3, true, active: true, cold: true);
                Assert.Equal(0, before.Used);
                Assert.Equal(before.Rows, kept.Rows);
                Assert.Equal(kept, fresh);
                Assert.Equal((24L, 30L, 27L), (kept.Steps, kept.Payments, kept.Units));
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = prior;
                RestoreBudgetHeights(limits);
            }
        }

        private async Task<(string? Rows, long Steps, long Payments, long Units, long Used)> FigureReport(
            int coins, int held, bool waiting, bool active, bool cold)
        {
            BudgetFrom(active);
            (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1, 1);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var uid = vault.Uid;
            await OwnerBalanceHeld(uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, coins).Select(_ => (vault.Script, 20_000L)).ToArray()));
            await ValidThenApply(Tip + 1, TransferTo(uid, (coins == 10 ? 1.599M : 1.595M) + coins * 0.0002M, Signers[0]));
            var script = BookingAddress(77);
            var address = Script.FromHex(script).GetDestinationAddress(Network.Main)!.ToString();
            var requests = Enumerable.Range(0, coins).Select(_ => RequestTo(Signers[0], uid, 15_000, 10, address)).ToArray();
            foreach (var batch in requests.Chunk(100)) await ValidThenApply(Next(retry: false), batch);
            var pending = Request(uid, 50_000, 2);
            if (waiting)
            {
                await ValidThenApply(Next(retry: false), pending);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(pending, uid).State);
            }
            var inputs = requests.Select(t => BtcAttestStore.Coin(Row(t, uid).Pins.Single().Inputs.Single())!).ToList();
            using (StateWriteContext.WritingAt(Tip))
                for (int n = 1; n <= held; n++)
                {
                    var row = HeldForBooking(uid, $"!{uid}-{n:D5}", script, 15_000);
                    row.HeldUntilVfxHeight = Tip + 1000;
                    BtcAttestStore.SaveWithdrawal(row);
                    BtcAttestStore.SavePayment(BookingPayment(uid, n, n, Tip, (script, 14_000)));
                }
            Assert.Equal(held, BtcWithdrawals.AwaitedPayments(uid, Tip + 1, null).Count);
            var payment = Pay(inputs.Select(OutPointOf), (Destination, 10_000L), (Elsewhere(), coins * 20_000L - 15_000));
            var clock = Stopwatch.StartNew();
            if (cold)
            {
                KeptPaymentsCache.ForgetAll();
                BtcWithdrawals.ReportHoldsForTests = _ => KeptPaymentsCache.ForgetAll();
            }
            try { await MineAndReport(payment); }
            finally { BtcWithdrawals.ReportHoldsForTests = null; }
            clock.Stop();
            var work = BtcWithdrawals.ReportFiguresForTests;
            Console.WriteLine($"Report of {coins} coins, {held} held, waiting {waiting}: {clock.ElapsedMilliseconds} ms, {work.Steps} steps, {work.Payments} payments, {work.Units} units of {BtcWithdrawals.ReportBudgetUsedForTests}");
            Assert.All(requests, t => Assert.Equal(VaultWithdrawalState.Held, Row(t, uid).State));
            if (coins == 10)
            {
                Assert.Equal(held, BtcWithdrawals.AwaitedPayments(uid, Tip, null).Count);
                var rows = requests.Append(pending).Select(t => Row(t, uid))
                    .Concat(Enumerable.Range(1, held).Select(n => BtcAttestStore.Withdrawal($"!{uid}-{n:D5}")!));
                var outcome = string.Join("|", rows.Select(r => $"{r.State}/{r.AmountSats}/{r.ShortfallShareSats}/{r.HeldForTxid == payment.GetHash().ToString()}/{r.SettledTxid != null}/{r.LiveCoins().Count()}"));
                return (outcome, work.Steps, work.Payments, work.Units, BtcWithdrawals.ReportBudgetUsedForTests);
            }
            if (waiting)
            {
                Assert.True(work.Steps > 0 && work.Payments > 0);
                Assert.Equal((work.Steps + work.Payments) / 2, work.Units);
                Assert.InRange(work.Units, 1, BtcWithdrawals.PinCoinReadBudget + held);
                Assert.True(BtcWithdrawals.ReportBudgetUsedForTests >= BtcWithdrawals.PinCoinReadBudget);
                Assert.True(work.Payments < (long)held * coins);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(pending, uid).State);

                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(other.Script, 2_000_000));
                await ValidThenApply(Tip + 1, TransferTo(other.Uid, 0.01M, Signers[1]));
                var second = RequestBy(Signers[1], other.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), second);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(second, other.Uid).State);

                await MineAndReport(Pay(vault.Script, 100_000_000));
                if (Row(pending, uid).State == VaultWithdrawalState.Waiting) await Apply(Next(retry: true));
                Assert.Contains(Row(pending, uid).State, new[] { VaultWithdrawalState.Pinned, VaultWithdrawalState.Settled });
            }
            else Assert.Equal((0L, 0L, 0L), work);
            return default;
        }
    }
}
