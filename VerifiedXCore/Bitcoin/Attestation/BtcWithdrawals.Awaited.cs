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

            private sealed record Destination(List<VaultWithdrawalRow> Rows, IEnumerator<VaultPaymentRow> Cursor);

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
                var ranges = new List<Destination>();
                var next = new PriorityQueue<Destination, VaultPaymentRow>(Comparer<VaultPaymentRow>.Create((a, b) =>
                    a.BitcoinHeight != b.BitcoinHeight ? a.BitcoinHeight.CompareTo(b.BitcoinHeight) : string.CompareOrdinal(a.Txid, b.Txid)));

                bool Advance(Destination range)
                {
                    while (range.Rows.Count > 0 && range.Cursor.MoveNext())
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
                        VaultWithdrawalRow? chosen = null;
                        Destination? source = null;
                        while (next.TryPeek(out var range, out var head) && head.Txid == payment.Txid)
                        {
                            same.Add(next.Dequeue());
                            foreach (var row in range.Rows)
                            {
                                if (chosen != null && string.CompareOrdinal(row.Ref, chosen.Ref) >= 0) break;
                                Work++;
                                if (!Fits()) return false;
                                if (PaidOutput(row, payment.Outputs, payment.InputSats, _height, db, own, atLeastItsOwn: false) == null) continue;
                                chosen = row;
                                source = range;
                                break;
                            }
                        }
                        if (chosen != null)
                        {
                            source!.Rows.Remove(chosen);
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
