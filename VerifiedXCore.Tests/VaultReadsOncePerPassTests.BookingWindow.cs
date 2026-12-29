using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        private static string BookingAddress(int n) => "0014" + n.ToString("x40");

        [Fact]
        public async Task BookingReadsOneWindowAndClosesTheReaderBeforeMatching()
        {
            var prior = Globals.SignedPaymentSettlesHeight;
            try
            {
                await Start();
                Globals.SignedPaymentSettlesHeight = 1;
                var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                using var write = StateWriteContext.WritingAt(Tip);
                for (int n = 1; n <= 6; n++)
                {
                    var script = BookingAddress(n);
                    BtcAttestStore.SaveWithdrawal(HeldForBooking(uid, $"held-{n}", script, 51_000));
                    BtcAttestStore.SavePayment(BookingPayment(uid, n, 7 - n, Tip, (script, 50_000)));
                }
                using var counts = CountedAttestStore.Install();
                var found = BtcWithdrawals.AwaitedPayments(uid, Tip, null);
                Assert.Equal(Enumerable.Range(1, 6).Reverse().Select(n => n.ToString("x64")), found.Keys);
                Assert.Equal(6, counts.Documents(BtcAttestStore.Payments));
                Assert.Equal(0, counts.OpenReaders);
                Assert.Equal(0, counts.OverlappingQueries);
                Assert.Equal(0, counts.KeyPaymentQueries);
                Assert.Equal(1, counts.Queries(BtcAttestStore.Payments));
            }
            finally { Globals.SignedPaymentSettlesHeight = prior; }
        }

        [Theory]
        [InlineData(101, false, false)]
        [InlineData(101, false, true)]
        [InlineData(101, true, false)]
        [InlineData(101, true, true)]
        [InlineData(300, false, false)]
        [InlineData(300, false, true)]
        [InlineData(300, true, false)]
        [InlineData(300, true, true)]
        [InlineData(1000, false, false)]
        [InlineData(1000, false, true)]
        [InlineData(1000, true, false)]
        [InlineData(1000, true, true)]
        public async Task BookingWindow_OneReadForManyDestinationsAlsoAfterRestore(int count, bool budgeted, bool paid)
        {
            var limits = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                await Start();
                BudgetFrom(budgeted);
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                var uid = vault.Uid;
                using (StateWriteContext.WritingAt(Tip))
                    for (int n = 1; n <= count; n++)
                    {
                        var row = HeldForBooking(uid, $"held-{n:D5}", BookingAddress(n), 51_000);
                        row.HeldUntilVfxHeight = Tip + 500;
                        row.RequestVfxHeight = Tip;
                        BtcAttestStore.SaveWithdrawal(row);
                        BtcAttestStore.SavePayment(BookingPayment(uid, n, count + 1 - n, Tip, (BookingAddress(n + count), 50_000)));
                    }

                using var counts = CountedAttestStore.Install();
                void Check()
                {
                    KeptPaymentsCache.ForgetAll();
                    counts.Reset();
                    var found = BtcWithdrawals.AwaitedPayments(uid, Tip, null);
                    Assert.Equal(paid ? count : 0, found.Count);
                    if (paid) Assert.Equal(Enumerable.Range(1, count).Reverse().Select(n => (n + count).ToString("x64")), found.Keys);
                    Assert.Equal(0, counts.KeyPaymentQueries);
                    Assert.Equal(0, counts.OpenReaders);
                    Assert.Equal(0, counts.OverlappingQueries);
                    Assert.Equal(1, counts.Queries(BtcAttestStore.Payments));
                    Assert.Equal(paid ? 2 * count : count, counts.Documents(BtcAttestStore.Payments));
                    Console.WriteLine($"Booking window {count}, paid {paid}, budgeted {budgeted}: {counts.Queries(BtcAttestStore.Payments)} query, {counts.Documents(BtcAttestStore.Payments)} rows");
                }

                if (paid)
                {
                    using var write = StateWriteContext.WritingAt(Tip);
                    for (int n = 1; n <= count; n++)
                        BtcAttestStore.SavePayment(BookingPayment(uid, count + n, count + 1 - n, Tip, (BookingAddress(n), 50_000)));
                }
                Check();
                await StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = StateSnapshotService.GetSlots().First(x => x.Height == Tip);
                var from = AppliedBlocks.Count;
                var request = Request(uid, 20_000, 2);
                KeptPaymentsCache.ForgetAll();
                counts.Reset();
                await ValidThenApply(Next(retry: false), request);
                KeptPaymentsCache.ForgetAll();
                await Apply(Next(retry: true));
                Assert.Equal(0, counts.KeyPaymentQueries);
                Assert.Equal(0, counts.OpenReaders);
                var queries = counts.Queries(BtcAttestStore.Payments);
                Console.WriteLine($"Request and retry {count}: {queries} queries, {counts.Documents(BtcAttestStore.Payments)} rows");
                Assert.Equal(2, queries);
                Assert.Equal((paid ? 4 : 2) * count, counts.Documents(BtcAttestStore.Payments));
                Assert.Equal(0, counts.OverlappingQueries);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(request, uid).State);
                var expected = AttestState();
                BlockRollbackUtility.WipeChainDerivedState();
                Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Globals.LastBlock = AppliedBlocks[from - 1];
                Check();
                KeptPaymentsCache.ForgetAll();
                counts.Reset();
                foreach (var block in AppliedBlocks.Skip(from))
                {
                    foreach (var tx in block.Transactions)
                    {
                        var (ok, why) = await Verify(tx, block.Height);
                        Assert.True(ok, why);
                    }
                    KeptPaymentsCache.ForgetAll();
                    Assert.True(await StateData.UpdateTreis(block));
                    Globals.LastBlock = block;
                }
                Assert.Equal(0, counts.KeyPaymentQueries);
                Assert.Equal(0, counts.OpenReaders);
                Console.WriteLine($"Replay {count}: {counts.Queries(BtcAttestStore.Payments)} queries, {counts.Documents(BtcAttestStore.Payments)} rows");
                Assert.Equal(0, counts.OverlappingQueries);
                Assert.Equal(2, counts.Queries(BtcAttestStore.Payments));
                Assert.Equal((paid ? 4 : 2) * count, counts.Documents(BtcAttestStore.Payments));
                Assert.Equal(expected, AttestState());
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
                RestoreBudgetHeights(limits);
            }
        }

        [Fact]
        public async Task BookingWindow_AgreesOnEveryReferenceWithTheRowFirstWalk()
        {
            var prior = Globals.SignedPaymentSettlesHeight;
            try
            {
                await Start();
                Globals.SignedPaymentSettlesHeight = 1;
                var random = new Random(2912);
                using var write = StateWriteContext.WritingAt(Tip);
                for (var trial = 0; trial < 24; trial++)
                {
                    var uid = $"choices-{trial}";
                    var held = Enumerable.Range(0, 55).Select(n => HeldForBooking(uid, $"{trial}-{n:D3}", BookingAddress(random.Next(6)),
                        1000 + 10000 * random.Next(1, 5))).ToArray();
                    foreach (var row in held.OrderBy(_ => random.Next())) BtcAttestStore.SaveWithdrawal(row);
                    var payments = new List<VaultPaymentRow>();
                    for (var n = 1; n <= 50; n++)
                    {
                        var outputs = Enumerable.Range(0, random.Next(1, 8))
                            .Select(_ => (BookingAddress(random.Next(6)), 10000L * random.Next(1, 5))).ToArray();
                        var payment = BookingPayment(uid, 100 * trial + n, random.Next(4), Tip, outputs);
                        if (n % 11 == 0) payment.Dropped = true;
                        if (n % 17 == 0) payment.ClaimedByRef = "settled";
                        payments.Add(payment);
                        BtcAttestStore.SavePayment(payment);
                    }
                    var open = payments.Where(p => !p.Dropped && p.ClaimedByRef == null).OrderBy(p => p.BitcoinHeight)
                        .ThenBy(p => p.Txid, StringComparer.Ordinal).ToList();
                    var expected = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var row in held.OrderBy(r => r.Ref, StringComparer.Ordinal))
                    {
                        var chosen = open.FirstOrDefault(p => BtcWithdrawals.PaidOutput(row, p.Outputs, p.InputSats, Tip, null, own, atLeastItsOwn: false) != null);
                        if (chosen == null) continue;
                        expected.Add(row.Ref, chosen.Txid);
                        open.Remove(chosen);
                    }
                    var actual = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    BtcWithdrawals.BookingChosenForTests = actual.Add;
                    var found = BtcWithdrawals.AwaitedPayments(uid, Tip, null);
                    Assert.NotEmpty(expected);
                    Assert.Equal(expected.ToArray(), actual.ToArray());
                    Assert.Equal(expected.Count, found.Count);
                }
            }
            finally
            {
                BtcWithdrawals.BookingChosenForTests = null;
                Globals.SignedPaymentSettlesHeight = prior;
            }
        }

        [Theory]
        [InlineData(12)]
        [InlineData(1000)]
        public async Task BookingWindow_OneReportOfManyCoins(int count)
        {
            var limits = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight);
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (vault.Script, 20_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.25M, Signers[0]));
                var requests = Enumerable.Range(0, count).Select(i => RequestTo(Signers[0], vault.Uid, 15_000, 10,
                    NBitcoin.Script.FromHex(BookingAddress(i + 1)).GetDestinationAddress(NBitcoin.Network.Main)!.ToString())).ToArray();
                foreach (var batch in requests.Chunk(100)) await ValidThenApply(Next(retry: false), batch);
                var waiting = Request(vault.Uid, 50_000, 2);
                await ValidThenApply(Next(retry: false), waiting);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(waiting, vault.Uid).State);
                var coins = requests.Select(t => BtcAttestStore.Coin(Row(t, vault.Uid).Pins.Single().Inputs.Single())!).ToList();
                var tx = Pay(coins.Select(OutPointOf), (Destination, 10_000L), (vault.Script, coins.Sum(c => c.ValueSats) - 15_000));
                using var counts = CountedAttestStore.Install();
                KeptPaymentsCache.ForgetAll();
                var reads = KeptPaymentsCache.StoreReadsForTests;
                var observed = new List<int>();
                BtcWithdrawals.ReportHoldsForTests = observed.Add;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                try { await MineAndReport(tx); }
                finally { BtcWithdrawals.ReportHoldsForTests = null; }
                Console.WriteLine($"Report {count} coins, {observed.Count} figures: {counts.Queries(BtcAttestStore.Payments)} payment queries, {counts.Documents(BtcAttestStore.Payments)} rows, {counts.OverlappingQueries} overlaps, {timer.ElapsedMilliseconds} ms");
                Assert.Equal(0, counts.OverlappingQueries);
                Assert.Equal(0, counts.KeyPaymentQueries);
                // One lookup of the new transaction and one empty window. Adding it needs no second window read.
                Assert.Equal(2, counts.Queries(BtcAttestStore.Payments));
                Assert.Equal(0, counts.Documents(BtcAttestStore.Payments));
                Assert.Equal(reads + 1, KeptPaymentsCache.StoreReadsForTests);
                var kept = BtcAttestStore.Payment(tx.GetHash().ToString(), vault.Uid);
                Assert.NotNull(kept);
                Assert.Equal(count, kept!.Inputs.Count);
                Assert.Equal(Enumerable.Range(1, count), observed.Distinct());
                Assert.All(requests, t => Assert.Equal(VaultWithdrawalState.Held, Row(t, vault.Uid).State));
                Assert.Empty(BtcWithdrawals.AwaitedPayments(vault.Uid, Tip + 1, null));
                KeptPaymentsCache.ForgetAll();
                Assert.Empty(BtcWithdrawals.AwaitedPayments(vault.Uid, Tip + 1, null));
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = prior;
                RestoreBudgetHeights(limits);
            }
        }

        [Fact]
        public async Task BookingWindow_FallingReferencesResumeAfterThePaymentTheyLost()
        {
            var prior = Globals.SignedPaymentSettlesHeight;
            try
            {
                await Start();
                Globals.SignedPaymentSettlesHeight = 1;
                using var write = StateWriteContext.WritingAt(Tip);
                long CountSteps(int count)
                {
                    var uid = $"falling-{count}";
                    var script = BookingAddress(count);
                    for (int n = 1; n <= count; n++)
                        BtcAttestStore.SavePayment(BookingPayment(uid, 1000 * count + n, count + 1 - n, Tip, (script, 50_000)));

                    var report = new BtcWithdrawals.ReportOpenRows(uid, null, Tip);
                    var owners = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    BtcWithdrawals.BookingChosenForTests = (reference, txid) => owners[txid] = reference;
                    for (int n = count; n > 0; n--)
                    {
                        var row = HeldForBooking(uid, $"{uid}-{n:D4}", script, 51_000);
                        BtcAttestStore.SaveWithdrawal(row);
                        report.RowSaved(row, null);
                        Assert.Equal(count - n + 1, report.Awaited().Count);
                    }

                    var fresh = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    BtcWithdrawals.BookingChosenForTests = (reference, txid) => fresh.Add(txid, reference);
                    Assert.Equal(count, BtcWithdrawals.AwaitedPayments(uid, Tip, null).Count);
                    Assert.Equal(count, fresh.Count);
                    Assert.Equal(fresh.ToArray(), owners.ToArray());
                    Console.WriteLine($"{count} falling references took {report.BookingStepsForTests} payment steps");
                    return report.BookingStepsForTests;
                }

                var small = CountSteps(32);
                var large = CountSteps(128);
                Assert.True(small > 0);
                Assert.InRange(large, small, 16 * small);
            }
            finally
            {
                BtcWithdrawals.BookingChosenForTests = null;
                Globals.SignedPaymentSettlesHeight = prior;
            }
        }

        [Fact]
        public async Task BookingWindow_AReportAddsEarlierReferencesAndSeesAssignmentsMove()
        {
            var prior = Globals.SignedPaymentSettlesHeight;
            try
            {
                await Start();
                Globals.SignedPaymentSettlesHeight = 1;
                var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                using var write = StateWriteContext.WritingAt(Tip);
                string a = BookingAddress(1), b = BookingAddress(2), c = BookingAddress(3);
                var both = BookingPayment(uid, 1, 1, Tip, (a, 50_000), (b, 50_000));
                BtcAttestStore.SavePayment(both);
                BtcAttestStore.SavePayment(BookingPayment(uid, 2, 2, Tip, (b, 50_000), (c, 50_000)));
                BtcAttestStore.SavePayment(BookingPayment(uid, 3, 3, Tip, (c, 50_000)));
                var report = new BtcWithdrawals.ReportOpenRows(uid, null, Tip);
                var expected = new List<string>();
                void Check() => Assert.Equal(BtcWithdrawals.AwaitedPayments(uid, Tip, null).OrderBy(x => x.Key), report.Awaited().OrderBy(x => x.Key));
                Check();
                foreach (var (reference, script) in new[] { ("y", b), ("z", c), ("a", a) })
                {
                    var row = HeldForBooking(uid, reference, script, 51_000);
                    BtcAttestStore.SaveWithdrawal(row);
                    report.RowSaved(row, null);
                    expected.Add((expected.Count + 1).ToString("x64"));
                    Check();
                    Assert.Equal(expected, report.Awaited().Keys);
                }
                both.ClaimedByRef = "earlier";
                BtcAttestStore.SavePayment(both);
                Check();
                Assert.Equal(2, report.Awaited().Count);
                var changed = BtcAttestStore.Withdrawal("z")!;
                changed.State = VaultWithdrawalState.Void;
                BtcAttestStore.SaveWithdrawal(changed);
                report.RowSaved(changed, null);
                Check();
                Assert.Single(report.Awaited());
            }
            finally { Globals.SignedPaymentSettlesHeight = prior; }
        }

        [Fact]
        public async Task BookingWindow_ManyOutputsToTheSameDestinationsCountOnce()
        {
            var limits = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                var uid = vault.Uid;
                using (StateWriteContext.WritingAt(Tip))
                {
                    for (int n = 0; n < 99; n++)
                    {
                        var held = HeldForBooking(uid, $"wide-{n:D3}", BookingAddress(n), 51_000);
                        held.HeldUntilVfxHeight = Tip + 500;
                        BtcAttestStore.SaveWithdrawal(held);
                    }
                    var outputs = Enumerable.Range(0, 2871).Select(i => (BookingAddress(i % 99), 50_000L)).ToArray();
                    for (int n = 1; n <= 20; n++) BtcAttestStore.SavePayment(BookingPayment(uid, n, n, Tip, outputs));
                }
                using var counts = CountedAttestStore.Install();
                KeptPaymentsCache.ForgetAll();
                await ValidThenApply(Next(retry: false), Request(uid, 20_000, 2));
                Assert.Equal(20, BtcWithdrawals.AwaitedPayments(uid, Tip, null).Count);
                Console.WriteLine($"Wide payments: {counts.Queries(BtcAttestStore.Payments)} queries, {counts.Documents(BtcAttestStore.Payments)} rows");
                Assert.Equal(1, counts.Queries(BtcAttestStore.Payments));
                Assert.Equal(20, counts.Documents(BtcAttestStore.Payments));
                Assert.Equal(0, counts.OverlappingQueries);
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
                RestoreBudgetHeights(limits);
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(1700)]
        public Task BookingWindow_AHundredBookingsAlongsideHolds(int count) => CheckBookings(count, retired: 0);

        [Fact]
        public Task BookingWindow_AHundredBookingsShareTheCurrentKeyInEachPass() => CheckBookings(1, retired: 1000);

        private async Task CheckBookings(int count, int retired)
        {
            var limits = BudgetHeights();
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var uid = vault.Uid;
                await OwnerBalanceHeld(uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Range(0, 100).Select(_ => (vault.Script, 20_000L)).ToArray()));
                var coins = BtcAttestStore.FreeCoinsOf(uid);
                Assert.Equal(100, coins.Count);
                var requests = coins.Select(_ => Request(uid, 15_000, 10)).ToArray();
                var payments = coins.Select(coin => Spending(coin, (Destination, 14_000L), (vault.Script, 5_000L))).ToArray();
                await MineAndReport(payments);
                var bookings = requests.Select((request, i) =>
                {
                    var txid = payments[i].GetHash().ToString();
                    var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
                    return BtcPaymentBooking.Create(request, uid, txid, Signers.Take(3).Select(v => new BtcPaymentBooking.Attestation
                    {
                        ValidatorAddress = v.Address,
                        Signature = SignatureService.CreateSignature(message, v.Key, v.Pub),
                    }));
                }).ToArray();
                using (StateWriteContext.WritingAt(Tip))
                    for (int n = 1; n <= count; n++)
                    {
                        var row = HeldForBooking(uid, $"held-{n:D5}", BookingAddress(n), 51_000);
                        row.HeldUntilVfxHeight = Tip + 500;
                        row.RequestVfxHeight = Tip;
                        BtcAttestStore.SaveWithdrawal(row);
                    }
                if (retired > 0)
                {
                    using var write = StateWriteContext.WritingAt(Tip);
                    var current = BtcAttestStore.ScriptRowForVault(uid)!;
                    current.Generation = retired + 1;
                    BtcAttestStore.SaveScript(current);
                    for (int n = 1; n <= retired; n++)
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            SmartContractUID = uid, ScriptHex = OutputKey(n), Generation = n, RetiredAtVfxHeight = Tip
                        });
                }
                using var counts = CountedAttestStore.Install();
                KeptPaymentsCache.ForgetAll();
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var height = Next(retry: false);
                if (retired == 0) await ValidThenApply(height, bookings);
                else
                {
                    var ends = BtcAttestStore.EndKeyCallsForTests;
                    var histories = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                    using (VaultFigureReads.Open())
                    using (VaultKeyCheckReads.Open())
                        foreach (var tx in bookings)
                        {
                            var (ok, why) = await Verify(tx, height);
                            Assert.True(ok, why);
                        }
                    var checking = BtcAttestStore.EndKeyCallsForTests - ends;
                    var checkedHistories = BtcAttestStore.ScriptRowsForVaultCallsForTests - histories;
                    ends = BtcAttestStore.EndKeyCallsForTests;
                    histories = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                    await Apply(height, bookings);
                    var applying = BtcAttestStore.EndKeyCallsForTests - ends;
                    var appliedHistories = BtcAttestStore.ScriptRowsForVaultCallsForTests - histories;
                    Console.WriteLine($"{retired} retired keys. Current key reads checking {checking}, applying {applying}. Histories checking {checkedHistories}, applying {appliedHistories}.");
                    Assert.Equal(1L, checking);
                    Assert.Equal(1L, applying);
                    // Matching the held withdrawal needs the vault's own scripts once in each pass.
                    Assert.Equal(1L, checkedHistories);
                    Assert.Equal(1L, appliedHistories);
                }
                Console.WriteLine($"100 bookings alongside {count} holds: {counts.Queries(BtcAttestStore.Payments)} queries, {counts.Documents(BtcAttestStore.Payments)} rows, {counts.OverlappingQueries} overlaps, {timer.ElapsedMilliseconds} ms");
                Assert.Equal(0, counts.OverlappingQueries);
                Assert.Equal(0, counts.KeyPaymentQueries);
                // Four point reads per booking plus one read of the 100-payment window.
                Assert.Equal(401, counts.Queries(BtcAttestStore.Payments));
                Assert.Equal(500, counts.Documents(BtcAttestStore.Payments));
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
            }
            finally
            {
                (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
                RestoreBudgetHeights(limits);
            }
        }

        [Theory]
        [InlineData(12, 0)]
        [InlineData(13, 1)]
        public async Task BookingWindow_AStoppedLookupNeverReplacesTheCompleteAssignment(int room, int assigned)
        {
            var limits = BudgetHeights();
            var prior = Globals.SignedPaymentSettlesHeight;
            try
            {
                await Start();
                Globals.SignedPaymentSettlesHeight = 1;
                // 21 stored rows, two units for their outputs and two held rows cost
                // 13 charges. The 20th row comparison takes the charge to 14.
                BudgetFrom(true, blockBudget: (14 + room) * 10);
                var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                var height = Tip + 1;
                var script = BookingAddress(1);
                using var write = StateWriteContext.WritingAt(height);
                foreach (var reference in new[] { "a", "b" })
                    BtcAttestStore.SaveWithdrawal(HeldForBooking(uid, reference, script, 51_000));
                for (int n = 1; n <= 21; n++)
                    BtcAttestStore.SavePayment(BookingPayment(uid, n, n, height, (script, n == 1 || n == 21 ? 50_000 : 30_000)));
                var waiting = new VaultWithdrawalRow { SmartContractUID = uid, Ref = "retry", DestinationScriptHex = script, State = VaultWithdrawalState.Waiting };
                foreach (var cold in new[] { true, false })
                {
                    BtcWithdrawals.OnBlockStart(height);
                    using var applying = new BtcWithdrawals.ApplyingPins(height, null);
                    Assert.False(BtcWithdrawals.HeldForVaultTurn(waiting, height, null));
                    Assert.Equal(14, BtcWithdrawals.VaultMatchUsedForTests(uid));
                    if (cold)
                    {
                        BtcAttestStore.NoteWritten();
                        KeptPaymentsCache.ForgetAll();
                    }
                    var choices = new List<string>();
                    BtcWithdrawals.BookingChosenForTests = (reference, _) => choices.Add(reference);
                    try { Assert.True(BtcWithdrawals.HeldForVaultTurn(waiting, height, null)); }
                    finally { BtcWithdrawals.BookingChosenForTests = null; }
                    Assert.Equal(new[] { "a" }.Take(assigned), choices);
                    Assert.Equal(14 + room + 1, BtcWithdrawals.VaultMatchUsedForTests(uid));
                    Assert.Equal(new[] { 1, 21 }.Select(n => n.ToString("x64")), BtcWithdrawals.AwaitedPayments(uid, height, null).Keys);
                }
            }
            finally
            {
                Globals.SignedPaymentSettlesHeight = prior;
                RestoreBudgetHeights(limits);
            }
        }
    }
}
