using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>The held and open rows a payment's booking is judged by are read once for a block's check and once for its apply, and are what a read then would give.</summary>
    public partial class VaultReadsOncePerPassTests
    {
        private sealed class BookingHeights : IDisposable
        {
            private readonly (long, long, long, long, long) _prior = (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight,
                Globals.SignedExitPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight);
            private readonly (int, int, int) _rows = (BtcWithdrawals.PayoutRows.MostKept, BtcWithdrawals.AdmissionRows.MostKept, BtcWithdrawals.PayoutRows.LookUpsBeforeWhole);
            public BookingHeights() => (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight,
                Globals.SignedExitPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1, 1, 1, 1);
            public void Dispose()
            {
                (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight,
                    Globals.SignedExitPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight) = _prior;
                (BtcWithdrawals.PayoutRows.MostKept, BtcWithdrawals.AdmissionRows.MostKept, BtcWithdrawals.PayoutRows.LookUpsBeforeWhole) = _rows;
                VaultFigureReads.OffForTests = false;
            }
        }

        private static string DestinationHex => Convert.ToHexString(Destination.ToBytes()).ToLowerInvariant();

        /// <summary>The one a payment is owed to as it was found before any row was kept: every open row read, each held one's own payment read, then tried in order.</summary>
        private static VaultWithdrawalRow? OwedByReadingAll(string vault, VaultPaymentRow payment, long height)
        {
            bool ItsPaymentIsKept(VaultWithdrawalRow row) => row.State == VaultWithdrawalState.Held
                && BtcAttestStore.Payment(row.HeldForTxid ?? "", row.SmartContractUID) is { ClaimedByRef: null, Dropped: false } its
                && BtcWithdrawals.PaidOutput(row, its.Outputs, its.InputSats, height, null, atLeastItsOwn: false) != null;
            // The vault's figures are the same for each of its rows.
            var figure = BtcWithdrawals.ShortfallOf(vault, height);
            var own = BtcAttestStore.ScriptRowsForVault(vault).Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var left = BtcWithdrawals.AwaitedPayments(vault, height, null).ContainsKey(payment.Txid) ? 0
                : Math.Max(0, payment.InputSats - payment.Outputs.Where(o => own.Contains(o.ScriptHex!)).Sum(o => o.Sats));
            bool Pays(VaultWithdrawalRow row)
            {
                row.ShortfallShareSats = Math.Max(row.ShortfallShareSats, BtcWithdrawals.ShareLeftUnpaid(row, figure, left));
                return BtcWithdrawals.PaidOutput(row, payment.Outputs, payment.InputSats, height, null, own, atLeastItsOwn: false) != null;
            }
            return BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).FindAll().ToList()
                .Where(r => r.SmartContractUID == vault && (r.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned or VaultWithdrawalState.Held)
                    && payment.Outputs.Any(o => o.Sats >= BtcCanonicalWithdrawal.DustSats && string.Equals(o.ScriptHex, r.DestinationScriptHex, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(ItsPaymentIsKept).ThenBy(r => r.RequestVfxHeight).ThenBy(r => r.Ref, StringComparer.Ordinal)
                .FirstOrDefault(Pays);
        }

        private static string Text(VaultWithdrawalRow? row) => row == null ? "none" : Newtonsoft.Json.JsonConvert.SerializeObject(row);

        private static string Text(BtcWithdrawals.AwaitedRead read) =>
            $"{read.Units} {read.Work} {read.Charge}: {string.Join(",", read.Payments.Select(p => $"{p.Key[^4..]}={p.Value}"))}";

        /// <summary>
        /// The search for what each kept payment pays, written out plainly: the first at an address walks its rows, and so does each while no
        /// more than four are left; from then on every amount is one step. A report is charged for these steps, so every node must count the same.
        /// </summary>
        private static (string Assigned, long Work, long Steps, int ByAmount) MatchedPlainly(string uid, long height, long limit = long.MaxValue, List<string>? winners = null)
        {
            var own = BtcAttestStore.ScriptRowsForVault(uid).Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var held = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Held).OrderBy(r => r.Ref, StringComparer.Ordinal)
                .GroupBy(r => r.DestinationScriptHex, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var byAmount = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // the first row there was as the amounts were first asked
            var assigned = new List<string>();
            long work = 0, steps = 0;
            var open = BtcAttestStore.PaymentsOfSeenSince(uid, height - BtcAttestRules.RememberedPaymentBlocks).Where(p => !p.Dropped && p.ClaimedByRef == null);
            foreach (var payment in open.OrderBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal))
            {
                (string Ref, string Script)? chosen = null;
                // A script longer than any address is nobody's destination, in a kept payment too.
                var paid = payment.Outputs.Where(o => o.Sats >= BtcCanonicalWithdrawal.DustSats && o.ScriptHex.Length <= BtcAttestStore.AddressScriptChars).ToList();
                foreach (var script in paid.Select(o => o.ScriptHex).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!held.TryGetValue(script, out var left) || left.Count == 0) continue;
                    if (chosen is { } first && string.CompareOrdinal(byAmount.GetValueOrDefault(script) ?? left[0].Ref, first.Ref) >= 0) continue;
                    var before = chosen is { } c ? left.Where(r => string.CompareOrdinal(r.Ref, c.Ref) < 0).ToList() : left;
                    var found = before.FindIndex(r => BtcWithdrawals.PaidOutput(r, payment.Outputs, payment.InputSats, height, null, own, atLeastItsOwn: false) != null);
                    var tried = found < 0 ? before.Count : found + 1;
                    if (!byAmount.ContainsKey(script) && walked.Contains(script) && left.Count > 4) byAmount[script] = left[0].Ref;
                    walked.Add(script);
                    if (!byAmount.ContainsKey(script)) steps += Math.Min(tried, limit - work);
                    else if (payment.InputSats >= payment.Outputs.Sum(o => o.Sats) && !(own.Contains(script) && height >= Globals.WithdrawalOwnScriptAttributionHeight))
                        steps += paid.Count(o => string.Equals(o.ScriptHex, script, StringComparison.OrdinalIgnoreCase));
                    if (tried > limit - work) return (string.Join(",", assigned), limit + 1, steps, byAmount.Count);
                    work += tried;
                    if (found >= 0) chosen = (before[found].Ref, script);
                }
                if (chosen is not { } taken) continue;
                held[taken.Script].RemoveAll(r => r.Ref == taken.Ref);
                winners?.Add(payment.Txid);
                assigned.Add($"{payment.Txid[^4..]}={taken.Ref}");
            }
            return (string.Join(",", assigned), work, steps, byAmount.Count);
        }

        private static string Matched(string uid, long height, long limit = long.MaxValue)
        {
            var assigned = new List<string>();
            BtcWithdrawals.BookingChosenForTests = (reference, txid) => assigned.Add($"{txid[^4..]}={reference}");
            try
            {
                var read = new BtcWithdrawals.AwaitedRead(height, null);
                var complete = read.Read(uid, null, long.MaxValue, long.MaxValue, limit);
                Assert.Equal(read.Work <= limit, complete);
                return $"{read.Work} {read.AssignmentSteps} {string.Join(",", assigned)}";
            }
            finally { BtcWithdrawals.BookingChosenForTests = null; }
        }

        /// <summary>
        /// The steps of a match are those of the first one a node makes, by walking and then by amount, however many matches were made from
        /// what an operation keeps, and while payments are claimed and rows paid between them.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task StepsOfAMatch_AreThoseOfAFirstOneHoweverOftenItIsMade(int seed)
        {
            using var heights = new BookingHeights();
            await Start();
            const string uid = "vault";
            const long height = 1_000;
            var draw = new Random(seed);
            T One<T>(params T[] of) => of[draw.Next(of.Length)];
            var addresses = Enumerable.Range(1, 5).Select(BookingAddress).ToArray(); // the last is the vault's own
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = addresses[^1], SmartContractUID = uid, CreatedAtVfxHeight = 1 });
            for (var n = 0; n < 50; n++)
            {
                var row = HeldForBooking(uid, $"{draw.Next(1 << 16):x4}-{n}", addresses[One(0, 0, 0, 0, 1, 1, 1, 2, 3, 4)], One(20_000L, 20_000L, 20_300L, 26_000L, 90_000L));
                (row.MinPayoutShareSats, row.ShortfallShareSats) = (One(0L, 0L, 0L, 12_000L, 19_000L), One(0L, 0L, 700L));
                BtcAttestStore.SaveWithdrawal(row);
            }
            var payments = Enumerable.Range(0, 60).Select(n => BookingPayment(uid, n, draw.Next(9), height,
                Enumerable.Range(0, 1 + draw.Next(4)).Select(_ => (One(addresses), One(400L, 12_000L, 18_900L, 19_000L, 19_000L, 19_300L, 25_000L))).ToArray())).ToList();
            foreach (var payment in payments)
            {
                if (draw.Next(10) == 0) payment.InputSats -= 2_000; // less than it paid out: no fee can be read
                BtcAttestStore.SavePayment(payment);
            }

            using var write = StateWriteContext.WritingAt(height);
            using var operation = VaultFigureReads.Open();
            int walked = 0, byAmount = 0;
            for (var step = 0; step < 30; step++)
            {
                var plainly = MatchedPlainly(uid, height);
                var expected = $"{plainly.Work} {plainly.Steps} {plainly.Assigned}";
                Assert.Equal(expected, Matched(uid, height));
                Assert.Equal(expected, Matched(uid, height));
                (walked, byAmount) = (walked + (plainly.Steps > 0 && plainly.ByAmount < 4 ? 1 : 0), byAmount + plainly.ByAmount);
                // As a booking: a payment is claimed, and most times a row is paid with it.
                var claimed = One(payments.Where(p => p.ClaimedByRef == null).ToArray());
                claimed.ClaimedByRef = "taken";
                BtcAttestStore.SavePayment(claimed);
                if (draw.Next(4) == 0) continue;
                // The seed chooses a position, so give each reference the same place regardless of store order.
                var paid = One(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Held).OrderBy(r => r.Ref, StringComparer.Ordinal).ToArray());
                paid.State = VaultWithdrawalState.Settled;
                BtcAttestStore.SaveWithdrawal(paid);
            }
            Assert.True(walked > 0 && byAmount > 30, $"{walked} matches had an address that was only walked, {byAmount} addresses were asked by amount");
        }

        /// <summary>
        /// Rows, payments and keys are written in any order while one operation goes on, by it, by another flow or taken back, and after every
        /// write whom each payment is owed to, with what share, and what the held rows wait for, with what it is charged, are as a node that
        /// keeps nothing works them out: in a check, and in a step of a block's apply. With room for a few rows only as well, and with
        /// addresses looked up one by one or all the vault's open rows read after the first of them.
        /// </summary>
        [Theory]
        [InlineData(1, 50_000, false, 16)]
        [InlineData(2, 50_000, true, 1)]
        [InlineData(3, 50_000, true, 16)]
        [InlineData(4, 50_000, false, 1)]
        [InlineData(5, 4, false, 1)]
        [InlineData(6, 4, true, 16)]
        [InlineData(7, 50_000, false, 16, true)]
        [InlineData(8, 50_000, false, 1, true)]
        [InlineData(9, 50_000, false, 16, true)]
        [InlineData(10, 4, false, 1, true)]
        public async Task PayoutRows_AreAsReadNowAfterEveryWrite(int seed, int mostKept, bool applying, int lookUpsBeforeWhole, bool fromChecks = false)
        {
            using var heights = new BookingHeights();
            var limits = BudgetHeights();
            await Start();
            BudgetFrom(true);
            (BtcWithdrawals.PayoutRows.MostKept, BtcWithdrawals.PayoutRows.LookUpsBeforeWhole) = (mostKept, lookUpsBeforeWhole);
            var draw = new Random(seed);
            T One<T>(params T[] of) => of[draw.Next(of.Length)];
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var second = await CreateVault(Tip + 1, keyHolders: Signers);
            // The first vault holds less than it owes, so a row's share of that decides what pays it.
            await MineAndReport(Pay(vault.Script, 200_000_000));
            await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5M, Signers[0]));
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000_000);
            await MineAndReport(Spending(coin, (Elsewhere(), 100_000_000L), (vault.Script, 99_999_000L)));
            var height = Tip + 1;
            Assert.True(BtcWithdrawals.ShortfallOf(vault.Uid, height).Owner < 0);
            using var write = StateWriteContext.WritingAt(height);

            var addresses = new[] { BookingAddress(1), BookingAddress(2), BookingAddress(3), new string('a', 86), new string('b', 90) };
            var payments = new Dictionary<int, VaultPaymentRow>();
            var refs = new List<string>();
            var inTransaction = false;
            var settled = new[] { vault.Uid, second.Uid }.ToDictionary(uid => uid, uid => new VaultWithdrawalRow { Ref = "settled|" + uid, SmartContractUID = uid, State = VaultWithdrawalState.Settled });

            void SaveRow()
            {
                VaultWithdrawalRow row;
                if (refs.Count > 40 || refs.Count > 6 && draw.Next(2) == 0)
                {
                    row = BtcAttestStore.Withdrawal(One(refs.ToArray()))!;
                    if (draw.Next(3) == 0) row.ShortfallShareSats = One(0L, 700L, 5_000L);
                }
                else
                {
                    var uid = draw.Next(4) == 0 ? second.Uid : vault.Uid;
                    row = new VaultWithdrawalRow
                    {
                        Ref = $"{draw.Next(1 << 16):x4}-{refs.Count}|{uid}", SmartContractUID = uid, RequestHash = refs.Count.ToString("x64"), Requester = Signers[0].Address,
                        DestinationScriptHex = One(addresses), AmountSats = One(20_000L, 20_000L, 20_300L, 26_000L), ShortfallShareSats = One(0L, 0L, 700L, 5_000L), RequestVfxHeight = height - draw.Next(4),
                        MinPayoutShareSats = One(0L, 0L, 0L, 0L, 12_000L, 19_000L, 24_000L), FeeRate = 10,
                        Pins = Enumerable.Range(0, draw.Next(2)).Select(_ => new VaultPin { Txid = draw.Next().ToString("x64"), Inputs = new() { $"{draw.Next():x64}:0" }, DestinationSats = 1_000, TxHex = "00" }).ToList(),
                    };
                    if (draw.Next(5) == 0) row.ShareGivenBackOnLocks = new() { new PoolUnlockAllocation { LockId = "lock", UnlockAmount = 0.000003M, SmartContractUID = uid } };
                    refs.Add(row.Ref);
                }
                if (draw.Next(12) == 0 && row.ShareGivenBackOnLocks != null) row.ShareGivenBackOnLocks[0].UnlockAmount += 0.000002M; // in place, as the chain gives a share back
                row.State = One(VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned, VaultWithdrawalState.Held, VaultWithdrawalState.Held, VaultWithdrawalState.Held, VaultWithdrawalState.Settled);
                if (row.State == VaultWithdrawalState.Held) (row.HeldForTxid, row.HeldUntilVfxHeight) = (draw.Next(12).ToString("x64"), height + 100);
                BtcAttestStore.SaveWithdrawal(row);
            }

            void SaveReasons()
            {
                var waiting = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Waiting);
                foreach (var row in waiting) (row.WaitingReason, row.ShortfallShareSats) = ("waits " + draw.Next(), One(0L, 700L, 5_000L));
                if (draw.Next(2) == 0) BtcAttestStore.SaveWaitingReasons(waiting, null);
                else foreach (var row in waiting) BtcAttestStore.SaveWithdrawal(row, null, reasonOnly: true);
            }

            void SavePayment()
            {
                var n = draw.Next(12);
                if (!payments.TryGetValue(n, out var payment))
                    payments[n] = payment = BookingPayment(n % 4 == 3 ? second.Uid : vault.Uid, n, draw.Next(5), height,
                        Enumerable.Range(0, 1 + draw.Next(3)).Select(_ => (draw.Next(3) == 0 ? One(addresses).ToUpperInvariant() : One(addresses), One(400L, 12_000L, 18_900L, 19_000L, 19_000L, 19_300L, 25_000L))).ToArray());
                else if (draw.Next(2) == 0) payment.ClaimedByRef = payment.ClaimedByRef == null ? "taken" : null;
                else if (draw.Next(2) == 0) payment.Dropped = !payment.Dropped;
                else if (draw.Next(2) == 0) payment.BitcoinHeight = draw.Next(5);
                else payment.SeenAtVfxHeight = One(height, height - 1, height - BtcAttestRules.RememberedPaymentBlocks - 1);
                BtcAttestStore.SavePayment(payment);
            }

            // At an address held withdrawals wait at, or any.
            void SaveKey(string? at = null)
            {
                var held = at ?? BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Held).GroupBy(r => r.DestinationScriptHex).OrderByDescending(g => g.Count()).First().Key;
                BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = held, SmartContractUID = vault.Uid, CreatedAtVfxHeight = height });
            }

            void TakenBack()
            {
                Assert.True(BtcAttestStore.Db.BeginTrans());
                var before = payments.ToDictionary(p => p.Key, p => Newtonsoft.Json.JsonConvert.SerializeObject(p.Value));
                var known = refs.Count;
                inTransaction = true;
                SaveRow(); SavePayment(); Compare();
                DbContext.Rollback("test", "take the block's writes back");
                inTransaction = false;
                payments.Clear();
                foreach (var (n, text) in before) payments[n] = Newtonsoft.Json.JsonConvert.DeserializeObject<VaultPaymentRow>(text)!;
                refs.RemoveRange(known, refs.Count - known);
            }

            // A block's writes beside an admission's check: made on a flow that has no part in the operation.
            void ByAnother(Action writes)
            {
                Task other;
                using (ExecutionContext.SuppressFlow()) other = Task.Run(() => { using var at = StateWriteContext.WritingAt(height); writes(); });
                other.GetAwaiter().GetResult();
            }

            // As a node that keeps nothing: on a flow of its own, but for a transaction, which only this thread sees into.
            T Cold<T>(Func<T> read)
            {
                if (!inTransaction)
                {
                    T? answer = default;
                    ByAnother(() => answer = read());
                    return answer!;
                }
                VaultFigureReads.OffForTests = true;
                try { return read(); }
                finally { VaultFigureReads.OffForTests = false; }
            }

            // By trying every held row left on every payment.
            T ByWalking<T>(Func<T> read) => Cold(() =>
            {
                BtcWithdrawals.PaymentIndexOffForTests = true;
                try { return read(); }
                finally { BtcWithdrawals.PaymentIndexOffForTests = false; }
            });

            int found = 0, afterItsOwn = 0, shared = 0, awaited = 0, cutShort = 0;
            void Compare()
            {
                foreach (var payment in payments.Values.OrderBy(_ => draw.Next()).Take(5).ToList())
                {
                    var actual = BtcWithdrawals.OwedInstead(settled[payment.SmartContractUID], payment, height, null);
                    var expected = Cold(() => OwedByReadingAll(payment.SmartContractUID, payment, height));
                    Assert.Equal(Text(expected), Text(actual));
                    if (expected == null) continue;
                    found++;
                    if (expected.ShortfallShareSats > 0) shared++;
                    if (expected.State == VaultWithdrawalState.Held && payments.Values.Any(p => p.Txid == expected.HeldForTxid && p.ClaimedByRef == null && !p.Dropped)) afterItsOwn++;
                }
                foreach (var uid in new[] { vault.Uid, second.Uid })
                {
                    var actual = BtcWithdrawals.FullAwaited(uid, height, null);
                    var expected = ByWalking(() => BtcWithdrawals.FullAwaited(uid, height, null));
                    Assert.Equal(Text(expected), Text(actual));
                    awaited += expected.Payments.Count;
                    // Ended by a limit part of the way, it has counted the same, and leaves nothing behind for the next.
                    var (allowance, units, work) = (draw.Next(4) == 0 ? draw.Next(3) : long.MaxValue, draw.Next(4) == 0 ? draw.Next(60) : long.MaxValue, draw.Next(1 + (int)expected.Work));
                    string Limited()
                    {
                        var read = new BtcWithdrawals.AwaitedRead(height, null);
                        var whole = read.Read(uid, null, allowance, units, work);
                        if (!whole) cutShort++;
                        return $"{whole} {Text(read)}";
                    }
                    Assert.Equal(ByWalking(Limited), Limited());
                    var plainly = Cold(() => MatchedPlainly(uid, height));
                    Assert.Equal($"{plainly.Work} {plainly.Steps} {plainly.Assigned}", Matched(uid, height));
                }
            }

            // A block's check and then its apply, over and over at one height: what the check read is what the apply goes on with, if nothing was written since.
            int taken = 0, readAgain = 0;
            void CheckThenApply()
            {
                using var check = VaultFigureReads.Open();
                Compare();
                var between = draw.Next(4);
                if (between == 0) ByAnother(SaveRow);
                else if (between == 1) SavePayment();
                BtcWithdrawals.OnBlockStart(height);
                Assert.Equal(0, VaultFigureReads.PayoutRows!.Units); // nothing is left behind for whatever the check still has running
                using var pins = new BtcWithdrawals.ApplyingPins(height, null);
                if (BtcWithdrawals.PayoutRows.OfBlockForTests!.Units > 0) taken++; else readAgain++;
                Compare();
                for (var writes = draw.Next(4); writes > 0; writes--) { if (draw.Next(2) == 0) SaveRow(); else SavePayment(); Compare(); }
            }

            if (applying) BtcWithdrawals.OnBlockStart(height);
            using (applying ? new BtcWithdrawals.ApplyingPins(height, null) : VaultFigureReads.Open())
            {
                for (var step = 0; step < 200; step++)
                {
                    if (step == 150) SaveKey(); // a payment to it is the vault's own from here on
                    else if (fromChecks && step % 5 == 4) CheckThenApply();
                    else if (fromChecks && step is 60 or 110) SaveKey(addresses[step == 60 ? 1 : 3]);
                    // Several writes may follow one another before anything is asked for.
                    else for (var writes = 1 + draw.Next(3); writes > 0; writes--)
                        switch (draw.Next(24))
                        {
                            case < 10: SaveRow(); break;
                            case < 18: SavePayment(); break;
                            case < 19: SaveReasons(); break;
                            case 19: TakenBack(); break;
                            case < 22: ByAnother(SaveRow); break;
                            default: ByAnother(SavePayment); break;
                        }
                    Compare();
                }
            }
            RestoreBudgetHeights(limits);
            if (fromChecks) Assert.True(taken > 10, $"only {taken} applies began with the rows of their check, {readAgain} with none");
            Assert.True(found > 60, $"only {found} payments were owed to a row");
            Assert.True(afterItsOwn > 5, $"only {afterItsOwn} were owed to one held for a payment of its own");
            Assert.True(shared > 20, $"only {shared} left a share unpaid");
            Assert.True(awaited > 40, $"only {awaited} payments were waited for");
            Assert.True(cutShort > 100, $"only {cutShort} matches were ended by a limit");
        }

        /// <summary>Requests of a vault that a payment each was signed for: with <paramref name="ofPaid"/>, all signed for one that another payment settled.</summary>
        private async Task<(string Uid, VfxTx[] Requests, VfxTx[] Bookings)> PaymentsToBook(int count, bool ofPaid)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var uid = vault.Uid;
            await OwnerBalanceHeld(uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, count + 1).Select(_ => (vault.Script, 20_000L)).ToArray()));
            var requests = Enumerable.Range(0, count).Select(_ => Request(uid, 15_000, 10)).ToArray();
            VfxTx? paid = null;
            if (ofPaid)
            {
                paid = Request(uid, 15_000, 10);
                await ValidThenApply(Next(retry: false), paid);
                await MineAndReport(NBitcoin.Transaction.Parse(Row(paid, uid).Pins.Single().TxHex, NBitcoin.Network.Main));
                Assert.Equal(VaultWithdrawalState.Settled, Row(paid, uid).State);
            }
            var coins = BtcAttestStore.FreeCoinsOf(uid).Where(c => c.ValueSats == 20_000).Take(count).ToArray();
            var payments = coins.Select(coin => Spending(coin, (Destination, 14_000L), (vault.Script, 5_000L))).ToArray();
            await MineAndReport(payments);
            return (uid, requests, payments.Select((payment, i) =>
            {
                var txid = payment.GetHash().ToString();
                var request = paid ?? requests[i];
                var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
                return BtcPaymentBooking.Create(request, uid, txid, Signers.Take(3).OrderBy(v => v.Address, StringComparer.Ordinal).Select(v => new BtcPaymentBooking.Attestation
                {
                    ValidatorAddress = v.Address, Signature = SignatureService.CreateSignature(message, v.Key, v.Pub),
                }), onChain: ofPaid);
            }).ToArray());
        }

        private VaultWithdrawalRow HeldRequest(string uid, int n, string script, long amount, string heldFor)
        {
            var row = HeldForBooking(uid, $"{n:x8}|{uid}", script, amount);
            (row.RequestHash, row.Requester, row.FeeRate, row.RequestVfxHeight) = ((900_000 + n).ToString("x64"), Signers[1].Address, 10, 5);
            (row.HeldForTxid, row.HeldUntilVfxHeight) = (heldFor, Tip + 500);
            row.Pins = new() { new VaultPin { Txid = (800_000 + n).ToString("x64"), TxHex = "00", Inputs = new() { $"{(700_000 + n).ToString("x64")}:0" }, DestinationSats = amount - 1_600, FeeSats = 1_600, PinnedAtVfxHeight = 6 } };
            return row;
        }

        /// <summary>A block judged and applied as a node does it: all its transactions within one operation, then its apply in another.</summary>
        private static async Task JudgedThenApplied(long height, params VfxTx[] txs)
        {
            using (VaultFigureReads.Open())
                foreach (var tx in txs)
                {
                    var (ok, why) = await Verify(tx, height);
                    Assert.True(ok, why);
                }
            await Apply(height, txs);
        }

        /// <summary>
        /// Payments signed for a withdrawal that is paid already are owed to equal ones that are held. Each was looked for among all the
        /// vault's held rows, and for each of those the whole payment it waits for was read, by every booking, twice where it is applied.
        /// </summary>
        [Fact]
        public async Task PaymentsOwedToHeldWithdrawals_ReadTheHeldRowsAndTheirPaymentOnceInACheckAndOnceInAnApply()
        {
            const int bookings = 5, few = 20, many = 120;
            using var heights = new BookingHeights();
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                async Task<(long Rows, long Payments)> With(int held)
                {
                    var (uid, _, books) = await PaymentsToBook(bookings, ofPaid: true);
                    var taker = BookingPayment(uid, 1, 100, Tip, (DestinationHex, 14_000));
                    using (StateWriteContext.WritingAt(Tip))
                    {
                        BtcAttestStore.SavePayment(taker);
                        for (var n = 0; n < held; n++)
                        {
                            // Most ask for less than it pays. Those it does pay are the last by reference.
                            var row = HeldRequest(uid, n, DestinationHex, n < held - bookings ? 9_000 : 15_000, taker.Txid);
                            BtcAttestStore.SaveWithdrawal(row);
                            Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
                            {
                                RequestorAddress = row.Requester, OriginalRequestTime = 1, OriginalSignature = row.RequestHash, OriginalUniqueId = row.RequestHash, Timestamp = 1,
                                SmartContractUID = uid, Amount = row.AmountSats / 100_000_000M, BTCDestination = BtcDest, FeeRate = 10, TransactionHash = row.RequestHash,
                                Status = VBTCWithdrawalStatus.Requested,
                            }, true));
                        }
                    }
                    KeptPaymentsCache.ForgetAll();
                    using var counts = CountedAttestStore.Install();
                    await JudgedThenApplied(Next(retry: false), books);
                    Assert.Equal(Enumerable.Range(held - bookings, bookings).Select(n => $"{n:x8}|{uid}"),
                        BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Settled).Where(r => r.Requester == Signers[1].Address).Select(r => r.Ref).OrderBy(r => r, StringComparer.Ordinal));
                    return (counts.Documents(BtcAttestStore.Withdrawals), counts.Documents(BtcAttestStore.Payments));
                }
                var first = await With(few);
                var second = await With(many);
                Assert.Equal(first.Payments, second.Payments);
                // Those held for a booking, and those open at the address, for the check and again for the apply; and the start of the block looks once.
                Assert.InRange(second.Rows - first.Rows, 0, 5 * (many - few));
            }
            finally { RestoreBudgetHeights(limits); }
        }

        /// <summary>
        /// Bookings, requests and cancels of one block on a vault with held withdrawals: those are read once for its check and once for its
        /// apply, and so is each payment they may wait for, however many transactions the block has.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneBlockOnAVaultWithHeldWithdrawals_ReadsThemAsOftenForManyTransactionsAsForOne(bool atOneAddress)
        {
            const int held = 80;
            using var heights = new BookingHeights();
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                async Task<(long Held, long Payments)> With(int each)
                {
                    var (uid, _, books) = await PaymentsToBook(each, ofPaid: false);
                    var waiting = Enumerable.Range(0, each).Select(_ => Request(uid, 21_000, 2)).ToArray();
                    await ValidThenApply(Next(retry: false), waiting);
                    using (StateWriteContext.WritingAt(Tip))
                        for (var n = 0; n < held; n++)
                        {
                            var script = atOneAddress ? DestinationHex : BookingAddress(77);
                            BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, script, 15_000, 1.ToString("x64")));
                            BtcAttestStore.SavePayment(BookingPayment(uid, 5_000 + n, 100, Tip, (script, 14_000 + n % 3)));
                        }
                    // In turn: a request saves its own row and counts nothing against the block's budget.
                    var cancels = waiting.Where(r => Row(r, uid).State is VaultWithdrawalState.Waiting).Select(r => CancelOf(uid, r.Hash)).ToArray();
                    var txs = Enumerable.Range(0, each).SelectMany(i => new[] { books[i], Request(uid, 20_000, 2) }.Concat(cancels.Skip(i).Take(1))).ToArray();
                    KeptPaymentsCache.ForgetAll();
                    using var counts = CountedAttestStore.Install();
                    var unpacked = BtcWithdrawals.HeldMatch.PaymentsPreparedForTests;
                    await JudgedThenApplied(Next(retry: false), txs);
                    // Whole reads of the held ones, and of the payments there are.
                    return (counts.Documents(BtcAttestStore.Withdrawals) / held, (BtcWithdrawals.HeldMatch.PaymentsPreparedForTests - unpacked) / held);
                }
                var one = await With(1);
                var many = await With(8);
                Assert.InRange(one.Held, 2, 4);
                Assert.InRange(many.Held, 2, 6); // and a few rows of each transaction's own
                Assert.InRange(one.Payments, 2, 3);
                Assert.InRange(many.Payments, 2, 3);
            }
            finally { RestoreBudgetHeights(limits); }
        }

        private VfxTx CancelOf(string vault, string requestHash)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = VerifiedXCore.Models.TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalCancel()", ContractUID = vault, WithdrawalRequestHash = requestHash }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        /// <summary>Whom a payment is owed to is the same on a node that was started again, and on one that went back to a kept state and applied the block again, also within one operation.</summary>
        [Fact]
        public async Task WhomAPaymentIsOwedTo_IsTheSameAfterARestartAndARestore()
        {
            using var heights = new BookingHeights();
            await Start();
            var (uid, _, books) = await PaymentsToBook(2, ofPaid: true);
            var payment = BtcAttestStore.PaymentsOfSeenSince(uid, 0).First(p => p.ClaimedByRef == null);
            var settled = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Settled).Single();
            var taker = BookingPayment(uid, 1, 100, Tip, (DestinationHex, 14_000));
            using (StateWriteContext.WritingAt(Tip))
            {
                BtcAttestStore.SavePayment(taker);
                // The oldest is held for a payment that is kept and pays it; the next for one the chain does not have.
                foreach (var (n, age, heldFor) in new[] { (1, 3L, taker.Txid), (2, 5L, 99.ToString("x64")), (3, 4L, 98.ToString("x64")) })
                {
                    var row = HeldRequest(uid, n, DestinationHex, 15_000, heldFor);
                    row.RequestVfxHeight = age;
                    BtcAttestStore.SaveWithdrawal(row);
                }
            }
            string? Owed() => BtcWithdrawals.OwedInstead(settled, payment, Tip + 1, null)?.Ref;
            var expected = $"{3:x8}|{uid}";
            await StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = StateSnapshotService.GetSlots().First(x => x.Height == Tip);
            using (VaultFigureReads.Open())
            {
                Assert.Equal(expected, Owed());
                using var restarted = CountedAttestStore.Install(); // the store closed and opened again
                Assert.Equal(expected, Owed());
                using (StateWriteContext.WritingAt(Tip + 1))
                {
                    var row = BtcAttestStore.Withdrawal(expected)!;
                    row.State = VaultWithdrawalState.Void;
                    BtcAttestStore.SaveWithdrawal(row);
                    taker.ClaimedByRef = "another";
                    BtcAttestStore.SavePayment(taker);
                }
                Assert.Equal($"{1:x8}|{uid}", Owed());
                BlockRollbackUtility.WipeChainDerivedState();
                Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Assert.Equal(expected, Owed());
            }
            Assert.Equal(expected, Owed());
        }

        /// <summary>Readers that an operation starts beside itself share its flow: each gets the whole answer, whichever is at the kept rows first.</summary>
        [Fact]
        public async Task ReadersOfOneOperationOnSeveralThreads_EachGetTheWholeAnswer()
        {
            using var heights = new BookingHeights();
            await Start();
            var (uid, _, _) = await PaymentsToBook(2, ofPaid: true);
            var payment = BtcAttestStore.PaymentsOfSeenSince(uid, 0).First(p => p.ClaimedByRef == null);
            var settled = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Settled).Single();
            void Save(int n, long amount)
            {
                using var write = StateWriteContext.WritingAt(Tip);
                BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, DestinationHex, amount, 1.ToString("x64")));
                BtcAttestStore.SavePayment(BookingPayment(uid, 5_000 + n, 100, Tip, (DestinationHex, amount - 1_000)));
            }
            for (var n = 0; n < 30; n++) Save(n + 100, 15_000);
            using (VaultFigureReads.Open())
                for (var round = 0; round < 12; round++)
                {
                    Save(50 - round, 15_000); // before all others by reference: the one it is owed to from now on
                    var expected = $"{50 - round:x8}|{uid}";
                    var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
                        (BtcWithdrawals.OwedInstead(settled, payment, Tip + 1, null)?.Ref, BtcWithdrawals.FullAwaited(uid, Tip + 1, null).Payments.Count))));
                    Assert.All(answers, answer => Assert.Equal((expected, 31 + round), answer));
                    Assert.Equal(expected, BtcWithdrawals.OwedInstead(settled, payment, Tip + 1, null)?.Ref);
                }
        }

        /// <summary>Asked first after everything a report keeps was let go, whether a held withdrawal's own payment is kept is answered from the row as it is now.</summary>
        [Fact]
        public async Task HeldPaymentAnswers_AfterADropAreOfTheRowsReadAgain()
        {
            using var heights = new BookingHeights();
            await Start();
            var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
            using var write = StateWriteContext.WritingAt(Tip);
            var payment = BookingPayment(uid, 12, 100, Tip, (BookingAddress(12), 14_000));
            BtcAttestStore.SavePayment(payment);
            var row = HeldForBooking(uid, "held", BookingAddress(12), 15_000);
            row.HeldForTxid = payment.Txid;
            BtcAttestStore.SaveWithdrawal(row);
            var view = new BtcWithdrawals.ReportOpenRows(uid, null, Tip);
            Assert.True(view.HasOwnPayment(view.HeldForShortfall().Single()));
            view.Drop();
            row.AmountSats = 30_000; // which that payment does not pay
            BtcAttestStore.SaveWithdrawal(row);
            Assert.False(view.HasOwnPayment(row));
        }
    }
}
