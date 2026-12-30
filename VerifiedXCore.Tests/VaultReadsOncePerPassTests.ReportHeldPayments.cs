using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task OneReport_ReadsTheHeldRowsOnceAcrossPaymentsToOtherDestinations()
        {
            await Start();
            var counts = await ReportWithHeldPayments(12, 8, sameDestination: false);
            Assert.Equal(1, counts.HeldLookups);
        }

        [Fact]
        public async Task OneReport_AsksOnceForThePaymentSharedBySeveralHolds()
        {
            await Start();
            var single = await ReportWithHeldPayments(1, 1, sameDestination: true);
            var shared = await ReportWithHeldPayments(16, 1, sameDestination: true);
            Assert.Equal(single.PaymentReads, shared.PaymentReads);
        }

        [Fact]
        public async Task OneReport_UsesTheReadForOrderingWhenTheSamePaymentIsConfirmedAgain()
        {
            await Start();
            var counts = await ReportWithHeldPayments(16, 1, sameDestination: true, confirmAgain: true);
            Assert.Equal(1, counts.PaymentReads);
        }

        [Fact]
        public async Task OneReport_ExtendsOnlyEarlierWaitsPaidAtTheRequiredShare()
        {
            var limits = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight);
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
                var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                var height = Tip + 1;
                var until = height + BtcAttestRules.HeldForBookingBlocks;
                using var write = StateWriteContext.WritingAt(height);
                var script = BookingAddress(10);
                void Put(string reference, long? end, long least)
                {
                    var row = HeldForBooking(uid, reference, script, 15_000);
                    row.IsBridgeExit = true;
                    row.MinPayoutShareSats = least;
                    row.HeldUntilVfxHeight = end;
                    row.WaitingReason = "unchanged";
                    // The payment falls below the fixed payout. It may extend a wait, but cannot settle the row.
                    row.Pins.Add(new VaultPin { Txid = reference, DestinationSats = 14_500, Dead = true });
                    BtcAttestStore.SaveWithdrawal(row);
                }
                Put("short", until - 1, 14_000);
                Put("later", until + 1, 14_000);
                Put("equal", until, 14_000);
                Put("absent", null, 14_000);
                Put("below", until - 1, 14_001);
                var effects = new[] { 21, 22 }.Select(n => SpendForBooking(uid, n, height, script.ToUpperInvariant(), 14_000)).ToList();
                BtcWithdrawals.OnCoinsChanged(effects, new Transaction { Hash = "report" }, height);
                var extended = BtcAttestStore.Withdrawal("short")!;
                Assert.Equal(VaultWithdrawalState.Held, extended.State);
                Assert.Equal(until, extended.HeldUntilVfxHeight);
                Assert.Contains(effects[0].Txid, extended.WaitingReason);
                foreach (var reference in new[] { "later", "equal", "absent", "below" })
                    Assert.Equal("unchanged", BtcAttestStore.Withdrawal(reference)!.WaitingReason);
                Assert.Equal(until - 1, BtcAttestStore.Withdrawal("below")!.HeldUntilVfxHeight);
                Assert.Equal(until + 1, BtcAttestStore.Withdrawal("later")!.HeldUntilVfxHeight);
                Assert.Null(BtcAttestStore.Withdrawal("absent")!.HeldUntilVfxHeight);
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight) = prior;
                RestoreBudgetHeights(limits);
            }
        }

        [Fact]
        public async Task OneReport_AReconfirmedPaymentGivesTheNextPaymentToTheOtherHold()
        {
            var limits = BudgetHeights();
            var failedAt = StateData.BlockStartFailedAtHeight;
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight);
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
                var height = Tip + 1;
                var uid = (await CreateVault(height, keyHolders: Signers)).Uid;
                var address = Convert.ToHexString(Destination.ToBytes()).ToLowerInvariant();
                using var write = StateWriteContext.WritingAt(height);
                var first = BookingPayment(uid, 31, 100, Tip, (address, 13_600));
                first.Dropped = true;
                BtcAttestStore.SavePayment(first);
                foreach (var reference in new[] { "a", "b" })
                {
                    Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
                    {
                        RequestorAddress = Minter.Address, OriginalRequestTime = 1, OriginalSignature = reference,
                        OriginalUniqueId = reference, Timestamp = 1, SmartContractUID = uid, Amount = 0.00015M,
                        BTCDestination = BtcDest, FeeRate = 1, TransactionHash = reference, Status = VBTCWithdrawalStatus.Requested
                    }, true));
                    var row = HeldForBooking(uid, $"{reference}|{uid}", address, 15_000);
                    (row.RequestHash, row.Requester, row.RequestVfxHeight, row.FeeRate) = (reference, Minter.Address, Tip, 1);
                    row.HeldForTxid = reference == "a" ? first.Txid : 33.ToString("x64");
                    row.HeldUntilVfxHeight = height + BtcAttestRules.HeldForBookingBlocks + 1;
                    row.Pins.Add(new VaultPin { Txid = reference, DestinationSats = 14_000, Dead = true });
                    BtcAttestStore.SaveWithdrawal(row);
                }
                // The first payment is enough for a booking only. Its new confirmation changes
                // the order for the second spend, without either hold being written in between.
                var again = SpendForBooking(uid, 31, height, address, 13_600);
                var second = SpendForBooking(uid, 32, height, address, 14_000);
                StateData.BlockStartFailedAtHeight = -1;
                BtcWithdrawals.OnCoinsChanged(new[] { again, second }, new Transaction { Hash = "report" }, height);
                Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
                Assert.False(BtcAttestStore.Payment(first.Txid, uid)!.Dropped);
                Assert.False(VBTCWithdrawalRequest.GetByTransactionHash("a", uid)!.IsCompleted);
                Assert.Equal(second.Txid, VBTCWithdrawalRequest.GetByTransactionHash("b", uid)!.BTCTxHash);
                Assert.Equal(VaultWithdrawalState.Held, BtcAttestStore.Withdrawal($"a|{uid}")!.State);
                Assert.Equal(second.Txid, BtcAttestStore.Withdrawal($"b|{uid}")!.SettledTxid);
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight) = prior;
                StateData.BlockStartFailedAtHeight = failedAt;
                RestoreBudgetHeights(limits);
            }
        }

        [Fact]
        public async Task HeldPaymentAnswers_FollowThePaymentAndTheSavedHold()
        {
            var prior = Globals.SignedPaymentSettlesHeight;
            try
            {
                await Start();
                Globals.SignedPaymentSettlesHeight = 1;
                var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                var address = BookingAddress(12);
                using var write = StateWriteContext.WritingAt(Tip);
                var payment = BookingPayment(uid, 12, 100, Tip, (address, 14_000));
                var first = HeldForBooking(uid, "first", address, 15_000);
                var second = HeldForBooking(uid, "second", address, 15_000);
                var smaller = HeldForBooking(uid, "smaller", address, 12_000);
                foreach (var row in new[] { first, second, smaller })
                {
                    row.HeldForTxid = payment.Txid;
                    BtcAttestStore.SaveWithdrawal(row);
                }
                var view = new BtcWithdrawals.ReportOpenRows(uid, null, Tip);
                void Check(bool paid)
                {
                    var reads = BtcAttestStore.PaymentReadsForTests;
                    foreach (var row in view.HeldForShortfall())
                        Assert.Equal(paid && row.Ref != "smaller", view.HasOwnPayment(row));
                    Assert.Equal(1, BtcAttestStore.PaymentReadsForTests - reads);
                }
                void SaveAndCheck(bool paid)
                {
                    BtcAttestStore.SavePayment(payment);
                    view.PaymentWritten(payment.Id);
                    Check(paid);
                }

                Check(false);
                SaveAndCheck(true);
                payment.Dropped = true;
                SaveAndCheck(false);
                payment.Dropped = false;
                payment.ClaimedByRef = "other";
                SaveAndCheck(false);
                payment.ClaimedByRef = null;
                SaveAndCheck(true);

                first.HeldForTxid = 99.ToString("x64");
                BtcAttestStore.SaveWithdrawal(first);
                view.RowSaved(first, null);
                Assert.False(view.HasOwnPayment(first));
                Assert.True(view.HasOwnPayment(second));
                view.Drop();
                Assert.Equal(new[] { "second" }, view.HeldForShortfall().Where(r => view.HasOwnPayment(r)).Select(r => r.Ref));
            }
            finally { Globals.SignedPaymentSettlesHeight = prior; }
        }

        private static BtcCoinEffect SpendForBooking(string uid, int number, long height, string script, long sats)
        {
            var payment = BookingPayment(uid, number, 101, height, (script, sats));
            var coin = new VaultCoinRow
            {
                Outpoint = BtcAttestStore.OutpointKey((10000 + number).ToString("x64"), 0), SmartContractUID = uid, ValueSats = payment.InputSats,
                Status = VaultCoinStatus.Spent, CreatedInHeight = 90, SpentInHeight = 101, SpentByTxid = payment.Txid
            };
            BtcAttestStore.SaveCoin(coin, null);
            return new BtcCoinEffect
            {
                IsSpend = true, SmartContractUID = uid, Outpoint = coin.Outpoint, Txid = payment.Txid,
                Sats = coin.ValueSats, BitcoinHeight = 101, Outputs = payment.Outputs
            };
        }

        private async Task<(long HeldLookups, long PaymentReads)> ReportWithHeldPayments(int holds, int spends, bool sameDestination, bool confirmAgain = false)
        {
            var limits = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                BudgetFrom(true);
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1);
                var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                var height = Tip + 1;
                using var write = StateWriteContext.WritingAt(height);
                var address = BookingAddress(1);
                var original = BookingPayment(uid, 1, 100, Tip, (address, confirmAgain ? 18_000 : 14_000));
                original.Dropped = confirmAgain;
                BtcAttestStore.SavePayment(original);
                var rows = Enumerable.Range(1, holds).Select(n => HeldForBooking(uid, $"{uid}-hold-{n:D2}", address, 15_000)).ToList();
                foreach (var row in rows)
                {
                    row.HeldForTxid = original.Txid;
                    row.HeldUntilVfxHeight = height + 100;
                    BtcAttestStore.SaveWithdrawal(row);
                }

                // The new payments exceed what any of these rows is owed. All stay unclaimed.
                var effects = Enumerable.Range(1, spends).Select(n =>
                    SpendForBooking(uid, confirmAgain ? 1 : 100 * holds + n, height, sameDestination ? address : BookingAddress(n + 1), 18_000)).ToList();
                var before = (BtcWithdrawals.HeldLookupsForTests, BtcAttestStore.PaymentReadsForTests);
                BtcWithdrawals.OnCoinsChanged(effects, new Transaction { Hash = (500 + holds).ToString("x64") }, height);
                var lookups = BtcWithdrawals.HeldLookupsForTests - before.HeldLookupsForTests;
                var reads = BtcAttestStore.PaymentReadsForTests - before.PaymentReadsForTests;
                foreach (var effect in effects)
                    Assert.Null(Assert.IsType<VaultPaymentRow>(BtcAttestStore.Payment(effect.Txid, uid)).ClaimedByRef);
                if (confirmAgain) Assert.False(BtcAttestStore.Payment(original.Txid, uid)!.Dropped);
                foreach (var row in rows)
                {
                    var after = BtcAttestStore.Withdrawal(row.Ref)!;
                    Assert.Equal(VaultWithdrawalState.Held, after.State);
                    Assert.Equal(original.Txid, after.HeldForTxid);
                    Assert.Equal(height + 100, after.HeldUntilVfxHeight);
                }
                return (lookups, reads);
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
                RestoreBudgetHeights(limits);
            }
        }
    }
}
