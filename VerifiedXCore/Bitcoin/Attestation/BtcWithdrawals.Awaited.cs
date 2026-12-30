using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        // Rows read when building the awaited payment set, including incomplete reads.
        [ThreadStatic] internal static long AwaitedRowsReadForTests;
        [ThreadStatic] internal static long HeldLookupsForTests;
        [ThreadStatic] internal static Action<string, string>? BookingChosenForTests;

        // Counts the contents of the ranges, including skipped entries, regardless of what is in memory.
        // Only a completed lookup can be used by the owner figure, a mark or a booking.
        private sealed class AwaitedRead
        {
            public readonly Dictionary<string, long> Payments = new(StringComparer.Ordinal);
            public long Units, Work;
            // A report charges only the rows visited and amount searches performed.
            // Work still includes the skipped rows for the block's ordered walk.
            public long AssignmentSteps;
            public long Charge => (Units + PartUnitsPerCharge - 1) / PartUnitsPerCharge + Work / PartWorkPerCharge;
            private readonly long _version = BtcAttestStore.WritesVersion;
            private readonly long _keys = BtcAttestStore.AllKeysVersion;
            private readonly LiteDatabase _store;
            private readonly long _height;

            public AwaitedRead(long height, LiteDatabase? db) => (_height, _store) = (height, db ?? BtcAttestStore.Db);
            public bool Current(long height, LiteDatabase? db) =>
                height == _height && ReferenceEquals(db ?? BtcAttestStore.Db, _store)
                && _version == BtcAttestStore.WritesVersion && _keys == BtcAttestStore.AllKeysVersion;

            private sealed class Destination
            {
                private readonly List<VaultWithdrawalRow> _rows;
                private BookingRows? _index;
                private bool _tried;
                public int Remaining => _index?.Remaining ?? _rows.Count;

                public Destination(List<VaultWithdrawalRow> rows) => _rows = rows;

                public (string? Reference, int Tried) First(VaultPaymentRow payment, string? before, long height, LiteDatabase? db, HashSet<string> own, int room, ref long steps)
                {
                    if (before != null && string.CompareOrdinal(_rows[0].Ref, before) >= 0) return (null, 0);
                    // The common report has just one payment. Build only for a second search at this address.
                    if (_tried && _rows.Count > 4 && !PaymentIndexOffForTests)
                        return (_index ??= new BookingRows(_rows, height)).First(payment, before, height, db, own, ref steps);
                    _tried = true;
                    var tried = 0;
                    foreach (var row in _rows)
                    {
                        if (before != null && string.CompareOrdinal(row.Ref, before) >= 0) break;
                        if (++tried > room) break;
                        steps++;
                        RowsWalkedForTests++;
                        if (PaidOutput(row, payment.Outputs, payment.InputSats, height, db, own, atLeastItsOwn: false) != null)
                            return (row.Ref, tried);
                    }
                    return (null, tried);
                }

                public void Take(string reference)
                {
                    if (_index != null) _index.Take(reference);
                    else _rows.RemoveAt(_rows.FindIndex(r => r.Ref == reference));
                }
            }

            // The amount search finds the first eligible reference. The budget still counts every
            // live row the ordered walk would have tried, including the winner. A Fenwick tree
            // keeps those prefix counts as payments take rows out of the running.
            private sealed class BookingRows
            {
                private readonly List<VaultWithdrawalRow> _rows;
                private readonly FixedByAmount _amounts;
                public int Remaining => _amounts.Count;

                public BookingRows(List<VaultWithdrawalRow> rows, long height)
                {
                    _rows = rows;
                    _amounts = new FixedByAmount(height, booking: true);
                    foreach (var row in rows) _amounts.Add(row);
                }

                public (string? Reference, int Tried) First(VaultPaymentRow payment, string? before, long height, LiteDatabase? db, HashSet<string> own, ref long steps)
                {
                    var destination = _rows[0].DestinationScriptHex!;
                    string? first = null;
                    if (payment.Outputs != null && !PaysOwnVault(_rows[0], destination, height, db, own))
                    {
                        foreach (var (amount, index) in PaymentOutputs.Of(payment.Outputs, payment.InputSats).AmountsTo(destination))
                        {
                            steps++;
                            var reference = _amounts.OldestAccepting(amount, payment.Outputs[index].Sats);
                            if (reference != null && (first == null || string.CompareOrdinal(reference, first) < 0)) first = reference;
                        }
                    }
                    if (first != null && (before == null || string.CompareOrdinal(first, before) < 0))
                        return (first, _amounts.CountBefore(0, first) + 1);
                    return (null, before == null ? Remaining : _amounts.CountBefore(0, before));
                }

                public void Take(string reference) => _amounts.Remove(reference);
            }

            public bool Read(string vault, LiteDatabase? db, long allowance, long units, long work)
            {
                IReadOnlyCollection<VaultWithdrawalRow> held = !PaymentIndexOffForTests && _reportOpenRows != null
                    && _height >= Globals.SignedPaymentSettlesHeight && _reportHeight >= Globals.SignedPaymentSettlesHeight
                    && ReportOpenRowsOf(vault, db) is var report && report.Of(db)
                    ? report.HeldForShortfall() : HeldRows(vault, _height, db);
                if (held.Count == 0) return true;
                bool Fits() => Units <= units && Work <= work && Charge <= allowance;
                Units += held.Count;
                if (!Fits()) return false;
                var own = OwnScriptsOf(vault, db);
                var since = _height - BtcAttestRules.RememberedPaymentBlocks;
                var set = PaymentsSeenSince(vault, since, _height, db);
                // Count the whole stored window once, including claimed and dropped
                // payments, even on a cache hit. A short turn stops at the first
                // excess unit and never publishes a partial assignment.
                Units += SizeOf(set);
                if (!Fits())
                {
                    if (Units > units) Units = units + 1;
                    if (Charge > allowance) Units = allowance * PartUnitsPerCharge + 1;
                    return false;
                }
                return Match(vault, db, held, own, set, allowance, work);
            }

            public bool Match(string vault, LiteDatabase? db, IReadOnlyCollection<VaultWithdrawalRow> held, HashSet<string> own,
                KeptPaymentsCache.KeptSet set, long allowance, long work, Action<int, string>? assigned = null)
            {
                int RowsLeft(int remaining)
                {
                    // Fits() holds on entry. If either limit would be crossed, count only
                    // through the first excess row, even when the search skips a whole prefix.
                    long available = Math.Min(remaining, work - Work);
                    long charges = allowance - (Units + PartUnitsPerCharge - 1) / PartUnitsPerCharge;
                    if ((Work + available) / PartWorkPerCharge > charges)
                        available = (charges + 1) * PartWorkPerCharge - 1 - Work;
                    return (int)available;
                }
                var byScript = held.Where(r => !string.IsNullOrEmpty(r.DestinationScriptHex))
                    .OrderBy(r => r.Ref, StringComparer.Ordinal).GroupBy(r => r.DestinationScriptHex!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => new Destination(g.ToList()), StringComparer.OrdinalIgnoreCase);

                // Every row prefers the same payment order. For each payment
                // the earliest eligible reference across all its outputs wins.
                foreach (var at in KeptPaymentsCache.OpenPayers(set, byScript.Keys))
                {
                    var payment = KeptPaymentsCache.ForBooking(set, at);
                    string? chosen = null;
                    Destination? source = null;
                    foreach (var script in PaymentOutputs.Of(payment.Outputs, payment.InputSats).Destinations)
                    {
                        if (!byScript.TryGetValue(script, out var range) || range.Remaining == 0) continue;
                        var room = RowsLeft(range.Remaining);
                        var (reference, tried) = range.First(payment, chosen, _height, db, own, room, ref AssignmentSteps);
                        Work += Math.Min(tried, room + 1L);
                        if (tried > room) return false;
                        if (reference != null) (chosen, source) = (reference, range);
                    }
                    if (chosen == null) continue;
                    source!.Take(chosen);
                    assigned?.Invoke(at, chosen);
                    BookingChosenForTests?.Invoke(chosen, payment.Txid);
                    Payments.Add(payment.Txid, LeftTheVault(vault, payment.InputSats, payment.Outputs, db, own));
                }
                return true;
            }
        }

        // A booking can ask for the same set through the payment, the owner and the backing
        // outside a retry pass. Share the answer for that decision only, including nested reads.
        [ThreadStatic] private static Dictionary<string, AwaitedRead>? _decisionReads;

        private readonly struct AwaitedScope : IDisposable
        {
            private readonly bool _owns;
            public AwaitedScope()
            {
                _owns = _decisionReads == null;
                if (_owns) _decisionReads = new(StringComparer.Ordinal);
            }
            public void Dispose()
            {
                if (_owns) _decisionReads = null;
            }
        }

        private static bool TryAwaited(string vault, long height, LiteDatabase? db, out AwaitedRead read,
            long allowance = long.MaxValue, long units = long.MaxValue, long work = long.MaxValue)
        {
            var pass = RetryReadsOf(vault, db);
            var block = _pinBudget?.Height == height && ReferenceEquals(_pinBudget.Db, db) ? _pinBudget : null;
            var kept = block?.Awaited.GetValueOrDefault(vault) ?? pass?.Awaited ?? _decisionReads?.GetValueOrDefault(vault);
            // A short allowance stops at the very same entry on a warm node as on a cold one.
            if (kept != null && kept.Current(height, db) && kept.Charge <= allowance && kept.Units <= units && kept.Work <= work)
            {
                read = kept;
                return true;
            }
            read = new AwaitedRead(height, db);
            if (!read.Read(vault, db, allowance, units, work)) return false;
            if (pass != null) pass.Awaited = read;
            if (block != null) block.Awaited[vault] = read;
            else if (_decisionReads != null) _decisionReads[vault] = read;
            return true;
        }

        // The first lookup in each vault's turn can be larger than its allowance. It must finish so a cold
        // start never sends the same row back to the front without an answer.
        private static bool WaitForAwaited(string vault, long height, LiteDatabase? db)
        {
            if (height < Globals.SignedPaymentSettlesHeight || !MatchBudgeted(height, db) && !MatchCountedOutsidePass(height, db)) return false;
            var budget = _pinBudget!;
            var start = budget.InRetry || IsHeldVault(vault);
            var room = _chargingCloses ? CloseAllowanceNow - budget.Closes.Used
                : Math.Min(PinRoom(budget), VaultMatchShareNow - (budget.MatchByVault?.GetValueOrDefault(vault) ?? 0));
            if (start && !_chargingCloses) room = Math.Min(room, StartShareNow - budget.StartWork);
            var turn = (vault, _chargingCloses, start);
            var first = !budget.AwaitedTurns.Contains(turn);
            var complete = TryAwaited(vault, height, db, out var read, first ? long.MaxValue : Math.Max(0, room));
            if (read.Charge > 0)
            {
                budget.AwaitedTurns.Add(turn);
                if (!start && !_chargingCloses) budget.LargestNewRead = Math.Max(budget.LargestNewRead, read.Charge);
                ChargeMatch(vault, read.Charge);
            }
            return !complete;
        }

        private static AwaitedRead FullAwaited(string vault, long vfxHeight, LiteDatabase? db)
        {
            if (!TryAwaited(vault, vfxHeight, db, out var read)) throw new InvalidOperationException("Unlimited payment lookup stopped.");
            return read;
        }

        // A booking needs a verdict immediately, even after all the retry room has been used.
        internal static IReadOnlyDictionary<string, long> AwaitedPayments(string vault, long vfxHeight, LiteDatabase? db)
        {
            if (!PaymentIndexOffForTests && _reportOpenRows != null && vfxHeight == _reportHeight
                && vfxHeight >= Globals.SignedPaymentSettlesHeight && ReportOpenRowsOf(vault, db) is var report && report.Of(db))
                return report.Awaited();
            return FullAwaited(vault, vfxHeight, db).Payments;
        }
    }
}
