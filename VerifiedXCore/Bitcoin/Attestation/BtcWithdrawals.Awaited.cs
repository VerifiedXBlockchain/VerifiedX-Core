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
        internal sealed class AwaitedRead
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

            public bool Read(string vault, LiteDatabase? db, long allowance, long units, long work)
            {
                IReadOnlyCollection<VaultWithdrawalRow> held = !PaymentIndexOffForTests && _reportOpenRows != null
                    && _height >= Globals.SignedPaymentSettlesHeight && _reportHeight >= Globals.SignedPaymentSettlesHeight
                    && ReportOpenRowsOf(vault, db) is var report && report.Of(db)
                    ? report.HeldForShortfall() : PayoutRows.HeldOf(vault, _height, db);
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
                return PayoutRows.WithMatch(vault, held, set, own, _height, db, match => Match(match, allowance, work));
            }

            /// <summary>
            /// Every row prefers the same payment order. For each payment the earliest eligible reference across all its outputs wins. False
            /// when a limit is reached first: what is counted then is up to the first row past it.
            /// </summary>
            public bool Match(HeldMatch match, long allowance, long work, Action<int, string>? assigned = null)
            {
                var open = match.Begin();
                for (var i = 0; i < open.Length; i++)
                {
                    if (!open[i]) continue;
                    var (from, to, left) = match.PaymentAt(i);
                    string? chosen = null;
                    HeldMatch.AtAddress? source = null;
                    for (var at = from; at < to; at++)
                    {
                        var pays = match.PaysAt(at);
                        if (pays.Rows.Remaining == 0) continue;
                        var room = RowsLeft(pays.Rows.Remaining, allowance, work);
                        var (reference, tried) = PaymentIndexOffForTests ? pays.Rows.FirstByTryingEach(match, i, chosen, room, ref AssignmentSteps)
                            : pays.Rows.First(match.Outputs(pays.From, pays.To), chosen, room, ref AssignmentSteps);
                        Work += Math.Min(tried, room + 1L);
                        if (tried > room) return false;
                        if (reference != null) (chosen, source) = (reference, pays.Rows);
                    }
                    if (chosen == null) continue;
                    source!.Take(chosen);
                    var txid = match.Set.Payments[match.Order[i]].Txid;
                    assigned?.Invoke(match.Order[i], chosen);
                    BookingChosenForTests?.Invoke(chosen, txid);
                    Payments.Add(txid, left);
                }
                return true;
            }

            // Fits() holds on entry. If either limit would be crossed, count only
            // through the first excess row, even when the search skips a whole prefix.
            private int RowsLeft(int remaining, long allowance, long work)
            {
                long available = Math.Min(remaining, work - Work);
                long charges = allowance - (Units + PartUnitsPerCharge - 1) / PartUnitsPerCharge;
                if ((Work + available) / PartWorkPerCharge > charges)
                    available = (charges + 1) * PartWorkPerCharge - 1 - Work;
                return (int)available;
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
            // What the operation keeps stands across the writes that cannot change it (PayoutRows); the others until any write.
            var (operations, place) = PayoutRows.AwaitedOf(vault, height, db);
            var kept = block?.Awaited.GetValueOrDefault(vault) ?? pass?.Awaited ?? _decisionReads?.GetValueOrDefault(vault);
            if (kept?.Current(height, db) != true) kept = operations;
            // A short allowance stops at the very same entry on a warm node as on a cold one.
            if (kept != null && kept.Charge <= allowance && kept.Units <= units && kept.Work <= work)
            {
                read = kept;
                return true;
            }
            read = new AwaitedRead(height, db);
            if (!read.Read(vault, db, allowance, units, work)) return false;
            PayoutRows.Keep(vault, read, place, height, db);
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

        internal static AwaitedRead FullAwaited(string vault, long vfxHeight, LiteDatabase? db)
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
