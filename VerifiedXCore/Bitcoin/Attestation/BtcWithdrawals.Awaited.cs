using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        // Rows read when building the awaited payment set, including incomplete reads.
        [ThreadStatic] internal static long AwaitedRowsReadForTests;
        [ThreadStatic] internal static long HeldLookupsForTests;

        // Counts the contents of the ranges, including skipped entries, regardless of what is in memory.
        // Only a completed lookup can be used by the owner figure, a mark or a booking.
        private sealed class AwaitedRead
        {
            public readonly Dictionary<string, long> Payments = new(StringComparer.Ordinal);
            public long Units, Work;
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
                public readonly IEnumerator<VaultPaymentRow> Cursor;
                private readonly List<VaultWithdrawalRow> _rows;
                private BookingRows? _index;
                private bool _tried;
                public int Remaining => _index?.Remaining ?? _rows.Count;

                public Destination(List<VaultWithdrawalRow> rows, IEnumerator<VaultPaymentRow> cursor) => (_rows, Cursor) = (rows, cursor);

                public (string? Reference, int Tried) First(VaultPaymentRow payment, string? before, long height, LiteDatabase? db, HashSet<string> own, int room)
                {
                    if (before != null && string.CompareOrdinal(_rows[0].Ref, before) >= 0) return (null, 0);
                    // The common report has just one payment. Build only for a second search at this address.
                    if (_tried && _rows.Count > 4 && !PaymentIndexOffForTests)
                        return (_index ??= new BookingRows(_rows, height)).First(payment, before, height, db, own);
                    _tried = true;
                    var tried = 0;
                    foreach (var row in _rows)
                    {
                        if (before != null && string.CompareOrdinal(row.Ref, before) >= 0) break;
                        if (++tried > room) break;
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
                private readonly int[] _live;
                public int Remaining { get; private set; }

                public BookingRows(List<VaultWithdrawalRow> rows, long height)
                {
                    _rows = rows;
                    Remaining = rows.Count;
                    _amounts = new FixedByAmount(height, booking: true);
                    _live = new int[rows.Count + 1];
                    for (int i = 1; i <= rows.Count; i++)
                    {
                        _amounts.Add(rows[i - 1]);
                        _live[i] = i & -i;
                    }
                }

                private int LowerBound(string reference)
                {
                    int lo = 0, hi = _rows.Count;
                    while (lo < hi)
                    {
                        int mid = lo + (hi - lo) / 2;
                        if (string.CompareOrdinal(_rows[mid].Ref, reference) < 0) lo = mid + 1;
                        else hi = mid;
                    }
                    return lo;
                }

                private int LivePrefix(int count)
                {
                    int live = 0;
                    for (; count > 0; count -= count & -count) live += _live[count];
                    return live;
                }

                public (string? Reference, int Tried) First(VaultPaymentRow payment, string? before, long height, LiteDatabase? db, HashSet<string> own)
                {
                    var destination = _rows[0].DestinationScriptHex!;
                    string? first = null;
                    if (payment.Outputs != null && !PaysOwnVault(_rows[0], destination, height, db, own))
                    {
                        foreach (var (amount, index) in PaymentOutputs.Of(payment.Outputs, payment.InputSats).AmountsTo(destination))
                        {
                            var reference = _amounts.OldestAccepting(amount, payment.Outputs[index].Sats);
                            if (reference != null && (first == null || string.CompareOrdinal(reference, first) < 0)) first = reference;
                        }
                    }
                    if (first != null && (before == null || string.CompareOrdinal(first, before) < 0))
                        return (first, LivePrefix(LowerBound(first) + 1));
                    return (null, before == null ? Remaining : LivePrefix(LowerBound(before)));
                }

                public void Take(string reference)
                {
                    _amounts.Remove(reference);
                    for (int i = LowerBound(reference) + 1; i < _live.Length; i += i & -i) _live[i]--;
                    Remaining--;
                }
            }

            public bool Read(string vault, LiteDatabase? db, long allowance, long units, long work)
            {
                IReadOnlyCollection<VaultWithdrawalRow> held = !PaymentIndexOffForTests && _reportOpenRows != null
                    && _height >= Globals.SignedPaymentSettlesHeight && _reportHeight >= Globals.SignedPaymentSettlesHeight
                    && ReportOpenRowsOf(vault, db) is var report && report.Of(db)
                    ? report.HeldForShortfall() : HeldRows(vault, _height, db);
                if (held.Count == 0) return true;
                bool Fits() => Units <= units && Work <= work && Charge <= allowance;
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
                Units += held.Count;
                if (!Fits()) return false;
                var own = OwnScriptsOf(vault, db);
                var since = _height - BtcAttestRules.RememberedPaymentBlocks;
                var ranges = new List<Destination>();
                var next = new PriorityQueue<Destination, VaultPaymentRow>(Comparer<VaultPaymentRow>.Create((a, b) =>
                    a.BitcoinHeight != b.BitcoinHeight ? a.BitcoinHeight.CompareTo(b.BitcoinHeight) : string.CompareOrdinal(a.Txid, b.Txid)));

                bool Advance(Destination range)
                {
                    while (range.Remaining > 0 && range.Cursor.MoveNext())
                    {
                        var payment = range.Cursor.Current;
                        Units += PaymentUnits(payment);
                        if (!Fits()) return false;
                        if (payment.SeenAtVfxHeight < since || payment.Dropped || payment.ClaimedByRef != null
                            || _store.Collation.Compare(payment.SmartContractUID, vault) != 0) continue;
                        next.Enqueue(range, payment);
                        break;
                    }
                    return true;
                }

                try
                {
                    foreach (var group in held.Where(r => !string.IsNullOrEmpty(r.DestinationScriptHex))
                        .OrderBy(r => r.Ref, StringComparer.Ordinal).GroupBy(r => r.DestinationScriptHex!, StringComparer.OrdinalIgnoreCase))
                    {
                        Units++; // a seek, even for an empty range
                        if (!Fits()) return false;
                        var range = new Destination(group.ToList(), BtcAttestStore.PaymentsTo(vault, group.Key, db).GetEnumerator());
                        ranges.Add(range);
                        if (!Advance(range)) return false;
                    }
                    // Every row prefers the same payment order. The earliest remaining payment belongs
                    // to the first eligible Ref, exactly as in the row-first walk. Bring together all
                    // destinations paid by that transaction before assigning it, then advance only those.
                    var same = new List<Destination>();
                    while (next.TryPeek(out _, out var payment))
                    {
                        same.Clear();
                        string? chosen = null;
                        Destination? source = null;
                        while (next.TryPeek(out var range, out var head) && head.Txid == payment.Txid)
                        {
                            same.Add(next.Dequeue());
                            var room = RowsLeft(range.Remaining);
                            var (reference, tried) = range.First(payment, chosen, _height, db, own, room);
                            Work += Math.Min(tried, room + 1L);
                            if (tried > room) return false;
                            if (reference != null) (chosen, source) = (reference, range);
                        }
                        if (chosen != null)
                        {
                            source!.Take(chosen);
                            Payments.Add(payment.Txid, LeftTheVault(vault, payment.InputSats, payment.Outputs, db, own));
                        }
                        foreach (var range in same)
                            if (!Advance(range)) return false;
                    }
                    return true;
                }
                finally
                {
                    foreach (var range in ranges) range.Cursor.Dispose();
                }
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
            var block = _pinBudget?.Height == height ? _pinBudget : null;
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
        internal static IReadOnlyDictionary<string, long> AwaitedPayments(string vault, long vfxHeight, LiteDatabase? db) =>
            FullAwaited(vault, vfxHeight, db).Payments;
    }
}
