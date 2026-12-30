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
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AHeldCancelCreditsTheCandidateBeforeAllowingASmallerPayout(bool spent)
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
                if (spent)
                {
                    BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                    BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                }
                else
                {
                    // Keep the request waiting for a coin without spending its cancel allowance.
                    var other = RequestBy(Signers[0], uid, 100_000, 2);
                    await ValidThenApply(Next(retry: false), other);
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(other, uid).State);
                    Assert.Equal(14_000, BtcWithdrawals.ShortfallSatsOf(uid, Tip));
                }
                var request = RequestBy(Signers[0], uid, 15_000, 2);
                await ValidThenApply(Next(retry: false), request);
                var row = Row(request, uid);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                if (spent) Assert.NotNull(BtcWithdrawals.HeldSince(row));
                using (StateWriteContext.WritingAt(Tip))
                    BtcAttestStore.SavePayment(BookingPayment(uid, 10, 1, Tip, (row.DestinationScriptHex!, 13_453)));
                Assert.Null(BtcWithdrawals.KeptPaymentThatPaysForTests(row, Tip));
                var reads = BtcWithdrawals.HeldLookupsForTests;
                var before = await SpendableOf(uid, Signers[0]);
                await ValidThenApply(Next(retry: false), Cancel(Signers[0], uid, request.Hash));
                if (spent)
                {
                    Assert.Equal(VaultWithdrawalState.Waiting, Row(request, uid).State);
                    Assert.Equal(Tip, Row(request, uid).CancelRequestedAtVfxHeight);
                    Assert.Equal(before, await SpendableOf(uid, Signers[0]));
                    Assert.Equal(reads, BtcWithdrawals.HeldLookupsForTests);
                    (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests) = (null, null);
                    await Apply(Next(retry: false));
                }
                else Assert.Equal(reads, BtcWithdrawals.HeldLookupsForTests);
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(request, uid).State);
                Assert.Equal(before + 0.00015M, await SpendableOf(uid, Signers[0]));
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
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task ACancelWaitsIfTheBookingReadForItsExactShortfallDoesNotFit(bool room, bool? directFirst = null)
        {
            var budget = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight,
                BtcWithdrawals.ClosesStartUsedForTests);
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
                await MineAndReport(Spending(coin, (Destination, 39_999_500L), (vault.Script, 149_973_000L), (Elsewhere(), 10_027_000L)));
                await ValidThenApply(Next(retry: false), RequestBy(Signers[0], uid, 100_000, 2));
                Assert.Equal(27_000, BtcWithdrawals.ShortfallSatsOf(uid, Tip));
                var request = RequestBy(Signers[0], uid, 15_000, 2);
                await ValidThenApply(Next(retry: false), request);
                var row = Row(request, uid);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                Assert.Null(BtcWithdrawals.HeldSince(row));
                var dest = row.DestinationScriptHex!;
                using (StateWriteContext.WritingAt(Tip))
                {
                    // When present the direct payment follows the smaller one by txid at the same
                    // Bitcoin height. The order they were saved in must not decide the charge.
                    var direct = BookingPayment(uid, 12, 1, directFirst == true ? Tip - 1 : Tip, (dest, 14_000));
                    if (directFirst == true) BtcAttestStore.SavePayment(direct);
                    // The smaller payment fits only until the other booking counts in backing.
                    BtcAttestStore.SavePayment(BookingPayment(uid, 10, 1, directFirst == false ? Tip - 1 : Tip, (dest, 13_453)));
                    if (directFirst == false) BtcAttestStore.SavePayment(direct);
                    BtcAttestStore.SavePayment(BookingPayment(uid, 11, 2, Tip, (dest, 50_000)));
                    for (var i = 0; i < 24; i++)
                    {
                        var held = HeldForBooking(uid, $"{uid}-{i:D3}", dest, 51_000);
                        held.HeldUntilVfxHeight = Tip + 100;
                        BtcAttestStore.SaveWithdrawal(held);
                    }
                }
                var before = await SpendableOf(uid, Signers[0]);
                if (directFirst is bool first)
                    Assert.Equal((first ? 12 : 10).ToString("x64"), BtcAttestStore.EachPaymentSeenSince(uid, Tip - 1, null).First().Txid);
                var windowAndWalk = directFirst.HasValue ? 11 : 9;
                var initial = room ? 0 : BtcWithdrawals.CloseAllowance - (windowAndWalk + 83);
                BtcWithdrawals.ClosesStartUsedForTests = initial;
                var reads = BtcWithdrawals.HeldLookupsForTests;
                await ValidThenApply(Next(retry: false), Cancel(Signers[0], uid, request.Hash));
                Assert.Equal(reads + 1, BtcWithdrawals.HeldLookupsForTests);
                var charge = BtcWithdrawals.ClosesUsedForTests - initial;
                // Each additional payment costs one unit in the window and one on the walk.
                // The partial lookup counts the 24 held rows. The full lookup adds four stored
                // payments and one unit of items, rounded up with the holds, then the close.
                Assert.Equal((long)windowAndWalk + (room ? 15 + BtcWithdrawals.CloseCharge : 12), charge);
                if (!room)
                {
                    Assert.Equal(VaultWithdrawalState.Waiting, Row(request, uid).State);
                    Assert.Equal(Tip, Row(request, uid).CancelRequestedAtVfxHeight);
                    Assert.Equal(before, await SpendableOf(uid, Signers[0]));
                    BtcWithdrawals.ClosesStartUsedForTests = null;
                    await Apply(Next(retry: false));
                }
                if (directFirst.HasValue)
                {
                    Assert.Equal(VaultWithdrawalState.Settled, Row(request, uid).State);
                    Assert.Equal(12.ToString("x64"), Row(request, uid).SettledTxid);
                    Assert.Equal(before, await SpendableOf(uid, Signers[0]));
                }
                else
                {
                    Assert.Equal(VaultWithdrawalState.Cancelled, Row(request, uid).State);
                    Assert.Equal(before + 0.00015M, await SpendableOf(uid, Signers[0]));
                }
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight,
                    BtcWithdrawals.ClosesStartUsedForTests) = prior;
                RestoreBudgetHeights(budget);
            }
        }

        [Fact]
        public async Task AReportAfterACancelWithoutRoomLeavesItForTheNextVaultTurn()
        {
            var budget = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, BtcWithdrawals.ClosesStartUsedForTests);
            try
            {
                await Start();
                BudgetFrom(true);
                Globals.SignedPaymentSettlesHeight = 1;
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var uid = vault.Uid;
                await OwnerBalanceHeld(uid, vault.Script);
                await ValidThenApply(Tip + 1, TransferTo(uid, 0.01M, Signers[0]));
                var request = RequestBy(Signers[0], uid, 15_000, 2);
                await ValidThenApply(Next(retry: false), request);
                var row = Row(request, uid);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                Assert.Null(BtcWithdrawals.HeldSince(row));
                using (StateWriteContext.WritingAt(Tip))
                    BtcAttestStore.SavePayment(BookingPayment(uid, 10, 1, Tip, (row.DestinationScriptHex!, 30_000)));

                var at = Next(retry: false);
                var height = _btc.Mine(Pay(vault.Script, 8_000));
                _btc.MineEmpty(BtcAttestRules.Depth);
                var headers = _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, height + BtcAttestRules.Depth);
                var report = Signed(BtcBlockScanner.BuildForward(_btc.Block(height), height, headers, BtcAttestRules.EpochOf(at)).Single());
                var before = await SpendableOf(uid, Signers[0]);
                var used = BtcWithdrawals.CloseAllowance - 1;
                BtcWithdrawals.ClosesStartUsedForTests = used;
                await ValidThenApply(at, Cancel(Signers[0], uid, request.Hash), report);
                row = Row(request, uid);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                Assert.Equal(at, row.CancelRequestedAtVfxHeight);
                Assert.Equal(used, BtcWithdrawals.ClosesUsedForTests);
                Assert.Equal(before, await SpendableOf(uid, Signers[0]));

                BtcWithdrawals.ClosesStartUsedForTests = null;
                await Apply(Next(retry: false));
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(request, uid).State);
                Assert.Equal(before + 0.00015M, await SpendableOf(uid, Signers[0]));
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, BtcWithdrawals.ClosesStartUsedForTests) = prior;
                RestoreBudgetHeights(budget);
            }
        }

        [Fact]
        public async Task CancelsShareTheCurrentWindowButEachWalkCountsEvenWithThePaymentsInMemory()
        {
            var budget = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, BtcWithdrawals.ClosesStartUsedForTests);
            try
            {
                await Start();
                BudgetFrom(true);
                Globals.SignedPaymentSettlesHeight = 1;
                async Task<(long Charge, string Decisions)> CancelTogether(bool warm)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    var uid = vault.Uid;
                    await OwnerBalanceHeld(uid, vault.Script);
                    await ValidThenApply(Tip + 1, TransferTo(uid, 0.01M, Signers[0]));
                    var initial = await SpendableOf(uid, Signers[0]);
                    var requests = Enumerable.Range(0, 20).Select(_ => RequestBy(Signers[0], uid, 15_000, 2)).ToArray();
                    await ValidThenApply(Next(retry: false), requests);
                    var dest = Row(requests[0], uid).DestinationScriptHex!;
                    Assert.All(requests, request =>
                    {
                        var row = Row(request, uid);
                        Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                        Assert.Null(BtcWithdrawals.HeldSince(row));
                        Assert.Equal(dest, row.DestinationScriptHex);
                    });
                    var at = Next(retry: false);
                    var since = at - BtcAttestRules.RememberedPaymentBlocks;
                    using (StateWriteContext.WritingAt(Tip))
                        for (int i = 0; i < 192; i++)
                        {
                            var payment = BookingPayment(uid, 1000 + i, i, i < 96 ? since - 2 : Tip, (dest, i < 160 ? 14_000 : 30_000));
                            if (i >= 96 && i < 128) payment.ClaimedByRef = "taken";
                            if (i >= 128 && i < 160) payment.Dropped = true;
                            BtcAttestStore.SavePayment(payment);
                        }
                    using var counts = CountedAttestStore.Install();
                    KeptPaymentsCache.ClearForTests();
                    if (warm)
                    {
                        Assert.Equal(96, KeptPaymentsCache.PackedSeenSince(uid, since, at, null).PaymentCount);
                        counts.Reset();
                    }
                    BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance - 760;
                    try { await ValidThenApply(at, requests.Select(r => Cancel(Signers[0], uid, r.Hash)).ToArray()); }
                    finally { BtcWithdrawals.ClosesStartUsedForTests = prior.ClosesStartUsedForTests; }
                    var charge = BtcWithdrawals.ClosesUsedForTests - (BtcWithdrawals.CloseAllowance - 760);
                    var read = counts.Documents(BtcAttestStore.Payments);
                    var rows = requests.Select(r => Row(r, uid)).ToArray();
                    var closed = rows.Count(r => r.State == VaultWithdrawalState.Cancelled);
                    Console.WriteLine($"Counts cancels warm {warm}, read {read}, charged {charge}, closed {closed}");
                    Assert.InRange(read, warm ? 0 : 96, warm ? 0 : 192);
                    Assert.InRange(closed, 1, requests.Length - 1);
                    // 96 payments with one output each, 32 open at the destination per walk.
                    long window = 96 + 96 / BtcWithdrawals.OutputsPerUnit;
                    long walk = BtcWithdrawals.PinMatchCharge + 32 + 32 / BtcWithdrawals.OutputsPerUnit;
                    Assert.Equal(window + closed * (walk + BtcWithdrawals.CloseCharge), charge);
                    Assert.All(rows.Skip(closed), r =>
                    {
                        Assert.Equal(VaultWithdrawalState.Waiting, r.State);
                        Assert.Equal(at, r.CancelRequestedAtVfxHeight);
                        Assert.NotNull(BtcWithdrawals.HeldSince(r));
                    });
                    Assert.Equal(initial - (rows.Length - closed) * 0.00015M, await SpendableOf(uid, Signers[0]));
                    await Apply(Next(retry: false));
                    Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Cancelled, Row(r, uid).State));
                    Assert.Equal(initial, await SpendableOf(uid, Signers[0]));
                    return (charge, string.Join(",", rows.Select(r => r.State)));
                }
                Assert.Equal(await CancelTogether(false), await CancelTogether(true));
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, BtcWithdrawals.ClosesStartUsedForTests) = prior;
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
