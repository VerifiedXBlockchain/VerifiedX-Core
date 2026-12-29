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
        public async Task AHeldCancelCreditsTheCandidateBeforeAllowingASmallerPayout()
        {
            var budget = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight,
                BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests);
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var uid = vault.Uid;
                await OwnerBalanceHeld(uid, vault.Script);
                await ValidThenApply(Tip + 1, TransferTo(uid, 1.5M, Signers[0]));
                var pin = Assert.Single(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned));
                var coin = BtcAttestStore.Coin(pin.Pins.Single().Inputs.Single())!;
                await MineAndReport(Spending(coin, (Destination, 39_999_500L), (vault.Script, 149_986_000L), (Elsewhere(), 10_014_000L)));
                Assert.Equal(14_000, BtcWithdrawals.ShortfallSatsOf(uid, Tip));
                BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                var request = RequestBy(Signers[0], uid, 15_000, 2);
                await ValidThenApply(Next(retry: false), request);
                var row = Row(request, uid);
                Assert.NotNull(BtcWithdrawals.HeldSince(row));
                using (StateWriteContext.WritingAt(Tip))
                    BtcAttestStore.SavePayment(BookingPayment(uid, 10, 1, Tip, (row.DestinationScriptHex!, 13_453)));
                Assert.Null(BtcWithdrawals.KeptPaymentThatPaysForTests(row, Tip));
                var reads = BtcWithdrawals.HeldLookupsForTests;
                await ValidThenApply(Next(retry: false), Cancel(Signers[0], uid, request.Hash));
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(request, uid).State);
                Assert.Equal(reads, BtcWithdrawals.HeldLookupsForTests);
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight,
                    BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests) = prior;
                RestoreBudgetHeights(budget);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACancelChecksTheAmountBeforeBookingAndSearchesHeldRowsByAmount(bool pays)
        {
            var budget = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, BtcWithdrawals.PaymentIndexOffForTests);
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1);
                async Task<(long Seeks, long Read, long Visited, long Charge, string Outcome)> CancelOne(int count)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    var uid = vault.Uid;
                    await OwnerBalanceHeld(uid, vault.Script);
                    await ValidThenApply(Tip + 1, TransferTo(uid, 0.01M, Signers[0]));
                    var amount = await SpendableOf(uid, Signers[0]);
                    var request = RequestBy(Signers[0], uid, 15_000, 2);
                    await ValidThenApply(Next(retry: false), request);
                    var row = Row(request, uid);
                    Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                    Assert.Null(BtcWithdrawals.HeldSince(row));
                    var dest = row.DestinationScriptHex!;
                    using (StateWriteContext.WritingAt(Tip))
                    {
                        for (var i = 0; i < count; i++)
                        {
                            var held = HeldForBooking(uid, $"{uid}-{i:D3}", dest, 51_000);
                            held.HeldUntilVfxHeight = Tip + 100;
                            if (i == 0)
                            {
                                held.IsBridgeExit = true;
                                held.MinPayoutShareSats = 50_001;
                            }
                            BtcAttestStore.SaveWithdrawal(held);
                            BtcAttestStore.SavePayment(BookingPayment(uid, i, i, Tip, (dest, i % 2 == 0 ? 30_000 : 6_000)));
                        }
                        if (pays)
                        {
                            BtcAttestStore.SavePayment(BookingPayment(uid, count, count, Tip, (dest, 14_000)));
                            BtcAttestStore.SavePayment(BookingPayment(uid, count + 1, count + 1, Tip, (dest, 50_000)));
                            BtcAttestStore.SavePayment(BookingPayment(uid, count + 2, count + 2, Tip, (dest, 50_000)));
                        }
                        else
                        {
                            var claimed = BookingPayment(uid, count, count, Tip, (dest, 14_000));
                            claimed.ClaimedByRef = "already-paid";
                            BtcAttestStore.SavePayment(claimed);
                            var dropped = BookingPayment(uid, count + 1, count + 1, Tip, (dest, 14_000));
                            dropped.Dropped = true;
                            BtcAttestStore.SavePayment(dropped);
                            BtcAttestStore.SavePayment(BookingPayment(uid, count + 2, count + 2, Tip - BtcAttestRules.RememberedPaymentBlocks, (dest, 14_000)));
                        }
                    }
                    var seeks = BtcWithdrawals.HeldLookupsForTests;
                    var reads = BtcWithdrawals.AwaitedRowsReadForTests;
                    var walked = BtcWithdrawals.RowsWalkedForTests;
                    using var counts = CountedAttestStore.Install();
                    await ValidThenApply(Next(retry: false), Cancel(Signers[0], uid, request.Hash));
                    seeks = BtcWithdrawals.HeldLookupsForTests - seeks;
                    reads = BtcWithdrawals.AwaitedRowsReadForTests - reads;
                    walked = BtcWithdrawals.RowsWalkedForTests - walked;
                    var charge = BtcWithdrawals.ClosesUsedForTests;
                    row = Row(request, uid);
                    Assert.Equal(pays ? VaultWithdrawalState.Settled : VaultWithdrawalState.Cancelled, row.State);
                    Assert.Equal(pays ? count.ToString("x64") : null, row.SettledTxid);
                    Assert.Equal(amount - (pays ? 0.00015M : 0M), await SpendableOf(uid, Signers[0]));
                    if (pays)
                        Assert.Equal(new[] { count + 1, count + 2 }.Select(i => i.ToString("x64")), BtcWithdrawals.AwaitedPayments(uid, Tip, null).Keys);
                    Console.WriteLine($"Counts cancel {count}, pays {pays}, held {seeks}/{reads}, payments {counts.Queries(BtcAttestStore.Payments)}/{counts.Documents(BtcAttestStore.Payments)}, walked {walked}, charge {charge}");
                    return (seeks, reads, walked, charge, $"{row.State}/{row.SettledTxid}/{row.ShortfallShareSats}");
                }

                var small = await CancelOne(12);
                var large = await CancelOne(48);
                BtcWithdrawals.PaymentIndexOffForTests = true;
                var plain = await CancelOne(48);
                Assert.Equal(large.Outcome, plain.Outcome);
                Assert.Equal(large.Charge, plain.Charge);
                if (pays)
                {
                    Assert.InRange(large.Visited, 1, 5 * small.Visited);
                    Assert.True(large.Visited < plain.Visited / 4);
                    Assert.True(large.Seeks <= small.Seeks + 1);
                    Assert.True(large.Read <= 4 * small.Read);
                }
                else
                {
                    Assert.Equal(0, large.Seeks);
                    Assert.Equal(0, large.Read);
                }
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, BtcWithdrawals.PaymentIndexOffForTests) = prior;
                RestoreBudgetHeights(budget);
            }
        }
    }
}
