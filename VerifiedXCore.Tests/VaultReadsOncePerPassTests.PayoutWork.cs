using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>What judging payments by a vault's kept rows and payments costs: counted, for what once made every booking of a block read or work out all of it again.</summary>
    public partial class VaultReadsOncePerPassTests
    {
        private VaultWithdrawalRow SettledOf(string uid) => BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Settled).First();

        /// <summary>Bookings on several vaults in one block: each vault's rows are read once for the check and once for the apply in whatever order they come, however many outputs the vaults' payments have.</summary>
        [Fact]
        public async Task BookingsOnSeveralVaultsInTurn_ReadEachVaultsRowsNoMoreOftenThanOneVaultAfterAnother()
        {
            const int vaults = 3, each = 4, held = 60, outputs = 6_000;
            using var heights = new BookingHeights();
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                async Task<double> Reads(bool inTurn)
                {
                    var all = new List<(string Uid, VerifiedXCore.Models.Transaction[] Books)>();
                    for (var v = 0; v < vaults; v++)
                    {
                        var (uid, _, books) = await PaymentsToBook(each, ofPaid: false);
                        using (StateWriteContext.WritingAt(Tip))
                        {
                            for (var n = 0; n < held; n++) BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, BookingAddress(77), 15_000, 1.ToString("x64")));
                            for (var n = 0; n < 3; n++) BtcAttestStore.SavePayment(BookingPayment(uid, 5_000 + n, 100, Tip, Enumerable.Range(0, outputs).Select(o => (BookingAddress(77), 20_000L + o)).ToArray()));
                        }
                        all.Add((uid, books));
                    }
                    var txs = inTurn ? Enumerable.Range(0, each).SelectMany(i => all.Select(a => a.Books[i])).ToArray() : all.SelectMany(a => a.Books).ToArray();
                    KeptPaymentsCache.ForgetAll();
                    using var counts = CountedAttestStore.Install();
                    await JudgedThenApplied(Next(retry: false), txs);
                    return (double)counts.Documents(BtcAttestStore.Withdrawals) / (vaults * held);
                }
                var after = await Reads(false);
                var inTurn = await Reads(true);
                Assert.InRange(after, 2, 4.5);
                Assert.InRange(inTurn, 2, 4.5);
            }
            finally { RestoreBudgetHeights(limits); }
        }

        /// <summary>Over the limit, the vault not asked for the longest goes, and only as many as it takes.</summary>
        [Fact]
        public async Task OverTheLimit_TheVaultLeastRecentlyAskedForIsReadAgainAndNoOther()
        {
            const int held = 200;
            using var heights = new BookingHeights();
            await Start();
            var uids = new List<string>();
            for (var v = 0; v < 3; v++)
            {
                uids.Add((await CreateVault(Tip + 1, keyHolders: Signers)).Uid);
                using (StateWriteContext.WritingAt(Tip))
                    for (var n = 0; n < held; n++) BtcAttestStore.SaveWithdrawal(HeldRequest(uids[v], n, BookingAddress(77), 15_000, 1.ToString("x64")));
            }
            BtcWithdrawals.PayoutRows.MostKept = 2 * held + held / 2; // two of them
            using var counts = CountedAttestStore.Install();
            using var operation = VaultFigureReads.Open();
            long ReadsOf(int v)
            {
                counts.Reset();
                Assert.Equal(held, BtcWithdrawals.PayoutRows.HeldOf(uids[v], Tip + 1, null).Count);
                return counts.Documents(BtcAttestStore.Withdrawals);
            }
            Assert.Equal(new long[] { held, held, 0, held, 0, held }, new[] { 0, 1, 0, 2, 0, 1 }.Select(ReadsOf)); // the third puts out the second, not the first
        }

        /// <summary>
        /// A payment may pay thousands of addresses nothing of the vault is open at. Whom it is owed to is found with a few look-ups, not one for
        /// each address, in a block and by admissions one after the other; and it is the one that asking at every address finds.
        /// </summary>
        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 1_500)] // more open rows than the first look-ups are worth
        public async Task PaymentsToManyAddresses_AreJudgedWithAFewLookUps(bool admissions, int waiting)
        {
            const int payments = 6, addresses = 300;
            using var heights = new BookingHeights();
            await Start();
            var (uid, _, _) = await PaymentsToBook(1, ofPaid: true);
            var settled = SettledOf(uid);
            using (StateWriteContext.WritingAt(Tip))
            {
                // Each payment is owed to the one open at the last address it pays.
                for (var n = 0; n < payments; n++) BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, BookingAddress(10_000 + addresses * n + addresses - 1), 15_000, 1.ToString("x64")));
                for (var n = 0; n < waiting; n++)
                {
                    var row = HeldRequest(uid, 1_000 + n, BookingAddress(77), 15_000, "");
                    row.State = VaultWithdrawalState.Waiting;
                    BtcAttestStore.SaveWithdrawal(row);
                }
            }
            var paying = Enumerable.Range(0, payments).Select(n =>
                BookingPayment(uid, 9_000 + n, 100, Tip, Enumerable.Range(0, addresses).Select(i => (BookingAddress(10_000 + addresses * n + i), 14_000L)).ToArray())).ToArray();
            foreach (var payment in paying) payment.InputSats = payment.Outputs.Sum(o => o.Sats) + 1_000;
            string? Owed(VaultPaymentRow payment) => BtcWithdrawals.OwedInstead(settled, payment, Tip + 1, null)?.Ref;
            using var counts = CountedAttestStore.Install();
            var lookUps = new List<long>();
            using (admissions ? null : VaultFigureReads.Open())
                for (var n = 0; n < payments; n++)
                    using (admissions ? VaultFigureReads.Open(admission: true) : null)
                    {
                        counts.Reset();
                        Assert.Equal($"{n:x8}|{uid}", Owed(paying[n]));
                        lookUps.Add(counts.Queries(BtcAttestStore.Withdrawals));
                    }
            // Asked address by address each took two for every one of them.
            var most = waiting == 0 ? 60 : 250;
            Assert.True(lookUps.Sum() < most, string.Join(", ", lookUps));
        }

        /// <summary>Whether a payment pays the address of a row is known without going through its outputs for each row.</summary>
        [Fact]
        public async Task APaymentOfManyOutputs_IsNotWalkedForEachRowItMayBeOwedTo()
        {
            const int outputs = 2_000, held = 100;
            using var heights = new BookingHeights();
            await Start();
            var (uid, _, _) = await PaymentsToBook(1, ofPaid: true);
            var settled = SettledOf(uid);
            using (StateWriteContext.WritingAt(Tip))
                for (var n = 0; n < held; n++) BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, BookingAddress(77), n < held - 1 ? 9_000 : 15_000, 1.ToString("x64")));
            var payment = BookingPayment(uid, 9_000, 100, Tip, Enumerable.Range(0, outputs).Select(i => (BookingAddress(10_000 + i), 14_000L)).Append((BookingAddress(77), 14_000L)).ToArray());
            var owed = "";
            long Looked()
            {
                var before = BtcWithdrawals.OutputsLookedAtForTests;
                owed = BtcWithdrawals.OwedInstead(settled, payment, Tip + 1, null)?.Ref;
                return BtcWithdrawals.OutputsLookedAtForTests - before;
            }
            Assert.InRange(Looked(), 0, 4 * outputs);
            Assert.Equal($"{held - 1:x8}|{uid}", owed);
        }

        /// <summary>A report that keeps payments one after the other takes each into the vault's index once, not all those kept before it again.</summary>
        [Fact]
        public async Task AReportThatKeepsPayments_IndexesEachOnce()
        {
            const int kept = 60, coins = 12;
            using var heights = new BookingHeights();
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                async Task<long> Indexed(int spent)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    var uid = vault.Uid;
                    await OwnerBalanceHeld(uid, vault.Script);
                    await MineAndReport(Pay(null, Enumerable.Range(0, coins).Select(_ => (vault.Script, 20_000L)).ToArray()));
                    await ValidThenApply(Tip + 1, TransferTo(uid, 1.599M + coins * 0.0002M, Signers[0]));
                    var requests = Enumerable.Range(0, coins).Select(_ => RequestTo(Signers[0], uid, 15_000, 10, BtcDest)).ToArray();
                    await ValidThenApply(Next(retry: false), requests);
                    var pending = Request(uid, 50_000, 2);
                    await ValidThenApply(Next(retry: false), pending);
                    Assert.Equal(VaultWithdrawalState.Waiting, Row(pending, uid).State);
                    using (StateWriteContext.WritingAt(Tip))
                        for (var n = 0; n < kept; n++)
                        {
                            BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, BookingAddress(77), 15_000, 1.ToString("x64")));
                            BtcAttestStore.SavePayment(BookingPayment(uid, 5_000 + n, 100, Tip, (BookingAddress(77), 14_000), (BookingAddress(78), 20_000)));
                        }
                    // Each spends the coin of one that is fixed and pays nobody: kept, and the waiting one's share is worked out again.
                    var payments = requests.Take(spent).Select(t => Spending(BtcAttestStore.Coin(Row(t, uid).Pins.Single().Inputs.Single())!, (Destination, 9_000L), (vault.Script, 10_000L))).ToArray();
                    KeptPaymentsCache.ForgetAll();
                    var before = KeptPaymentsCache.PaymentsIndexedForTests;
                    await MineAndReport(payments);
                    Assert.Equal(kept + spent, BtcAttestStore.PaymentsOf(uid).Count);
                    return KeptPaymentsCache.PaymentsIndexedForTests - before;
                }
                var few = await Indexed(2);
                var many = await Indexed(coins);
                Assert.InRange(few, kept, 3 * kept);
                Assert.InRange(many - few, 0, 4 * coins);
            }
            finally { RestoreBudgetHeights(limits); }
        }

        /// <summary>A vault's index of payments, moved on by each payment as it is kept, is the one that is built from all of them.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task TheIndexMovedOnByEachPayment_IsTheOneBuiltFromAll(int seed)
        {
            await Start();
            const string uid = "vault";
            const long height = 1_000;
            var draw = new Random(seed);
            T One<T>(params T[] of) => of[draw.Next(of.Length)];
            var addresses = new[] { BookingAddress(1), BookingAddress(2), BookingAddress(3), new string('a', 86), "0014" + new string('b', 40), "not a script", BookingAddress(9) };
            KeptPaymentsCache.KeptSet Now() => KeptPaymentsCache.PackedSeenSince(uid, 0, height, null);
            using var write = StateWriteContext.WritingAt(height);
            var saved = new List<VaultPaymentRow>();
            var movedOn = 0;
            for (var step = 0; step < 120; step++)
            {
                if (saved.Count > 5 && draw.Next(4) == 0)
                {
                    var changed = One(saved.ToArray());
                    if (draw.Next(2) == 0) changed.ClaimedByRef = changed.ClaimedByRef == null ? "taken" : null;
                    else changed.Dropped = !changed.Dropped;
                    BtcAttestStore.SavePayment(changed);
                }
                else
                {
                    var payment = BookingPayment(uid, draw.Next(1 << 20), draw.Next(4), height - draw.Next(6), Enumerable.Range(0, 1 + draw.Next(5))
                        .Select(_ => (draw.Next(4) == 0 ? One(addresses).ToUpperInvariant() : One(addresses), One(400L, 545L, 546L, 14_000L, 20_000L))).ToArray());
                    if (draw.Next(8) == 0) payment.InputSats -= 3_000; // no fee can be read
                    var indexed = KeptPaymentsCache.PaymentsIndexedForTests;
                    BtcAttestStore.SavePayment(payment);
                    saved.Add(payment);
                    if (KeptPaymentsCache.PaymentsIndexedForTests == indexed + 1) movedOn++;
                }
                var now = Now();
                var built = new KeptPaymentsCache.KeptSet { Payments = now.Payments };
                Assert.Equal(saved.Count, now.Payments.Count);
                string PaidAt(KeptPaymentsCache.KeptSet set, string address) =>
                    string.Join("; ", KeptPaymentsCache.PaidTo(set, address).Select(p => $"{p.At} {p.First} {string.Join(",", p.Outputs)}"));
                foreach (var address in addresses.Take(6 + step % 2)) // the last is asked for only now and then
                {
                    Assert.Equal(PaidAt(built, address), PaidAt(now, address));
                    Assert.Equal(KeptPaymentsCache.OpenPayers(built, new[] { address }), KeptPaymentsCache.OpenPayers(now, new[] { address }));
                }
                Assert.Equal(built.Totals, now.Totals);
                Assert.Equal(built.ByAge, now.ByAge);
                Assert.Equal(built.ByDestination, now.ByDestination);
                var some = Enumerable.Range(0, saved.Count).Where(_ => draw.Next(1 + step % 12) == 0).ToHashSet();
                Assert.Equal(some.OrderBy(at => now.Payments[at].BitcoinHeight).ThenBy(at => now.Payments[at].Txid, StringComparer.Ordinal), KeptPaymentsCache.InOrder(now, some));
            }
            Assert.True(movedOn > 60, $"only {movedOn} payments moved the index on");
        }

        /// <summary>What a block's apply kept of the vaults' rows is let go when the block has been applied.</summary>
        [Fact]
        public async Task RowsKeptForABlocksApply_AreLetGoWithTheBlock()
        {
            using var heights = new BookingHeights();
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                var (uid, _, books) = await PaymentsToBook(2, ofPaid: false);
                using (StateWriteContext.WritingAt(Tip))
                    for (var n = 0; n < 20; n++)
                    {
                        BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, BookingAddress(77), 15_000, 1.ToString("x64")));
                        BtcAttestStore.SavePayment(BookingPayment(uid, 5_000 + n, 100, Tip, (BookingAddress(77), 14_000)));
                    }
                var kept = 0;
                BtcWithdrawals.BookingChosenForTests = (_, _) => kept = Math.Max(kept, BtcWithdrawals.PayoutRows.OfBlockForTests?.KeptForTests ?? 0);
                try { await ValidThenApply(Next(retry: false), books); }
                finally { BtcWithdrawals.BookingChosenForTests = null; }
                Assert.InRange(kept, 20, int.MaxValue);
                Assert.Equal(0, BtcWithdrawals.PayoutRows.OfBlockForTests!.KeptForTests);
            }
            finally { RestoreBudgetHeights(limits); }
        }
    }
}
