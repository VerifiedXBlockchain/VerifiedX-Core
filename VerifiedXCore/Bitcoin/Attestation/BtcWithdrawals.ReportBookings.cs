namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        // A bounded cache may forget a vault's version. During a budgeted report
        // only an actual payment write can restart its assignment for this reason.
        internal static void NoteReportPaymentWritten(VaultPaymentRow payment, LiteDB.LiteDatabase? db)
        {
            if (_reportOpenRowsByVault == null || _reportOpenRowsByVault.Count == 0) return;
            if (_reportOpenRowsByVault.TryGetValue(VaultKeyOf(db ?? BtcAttestStore.Db, payment.SmartContractUID), out var rows))
                foreach (var open in rows)
                    if (open.Of(db)) open.PaymentWritten(payment.Id);
        }

        internal sealed partial class ReportOpenRows
        {
            // Spending a coin can put another withdrawal on hold. Later coins must see
            // its effect on backing, including a change of which payments count.
            private ReportBookings? _bookings;
            private long _bookingSteps;
            // Each payment kept rebuilds the assignment. What a payment paid the vault's own keys stays.
            private (long Version, KeptPaymentsCache.PaidToOwn Paid)? _paidToOwn;
            private KeptPaymentsCache.PaidToOwn PaidToOwnKeys
            {
                get
                {
                    var version = BtcAttestStore.ScriptsVersion;
                    if (_paidToOwn is not { } known || known.Version != version)
                        _paidToOwn = known = (version, new KeptPaymentsCache.PaidToOwn(scripts => OutputScripts(_vault, scripts, _db)));
                    return known.Paid;
                }
            }
            internal long BookingStepsForTests => _bookingSteps;
            internal void PaymentWritten(string id)
            {
                if (_reportBudget != null) _bookings = null;
                ChangedPayment(id);
            }

            internal IReadOnlyDictionary<string, long> Awaited()
            {
                var held = HeldForShortfall();
                if (held.Count == 0) return NoBookings;
                var budget = _reportBudget;
                var counted = budget != null && budget.Height == _vfxHeight && Of(budget.Db);
                // A report never changes keys. A pool rollback on another thread can move
                // both key versions. Only the report's own writes may restart charged work.
                var version = counted ? default : (KeptPaymentsCache.ChangedVersion(_vault, _db), BtcAttestStore.AllKeysVersion, BtcAttestStore.ScriptsVersion);
                if (_bookings == null || _bookings.Version != version)
                {
                    var set = PaymentsSeenSince(_vault, _vfxHeight - BtcAttestRules.RememberedPaymentBlocks, _vfxHeight, _db);
                    var bookings = new ReportBookings(version, set, new AwaitedRead(_vfxHeight, _db));
                    if (!bookings.Read.Match(new HeldMatch(_vault, held, set, _vfxHeight, _db, PaidToOwnKeys), long.MaxValue, long.MaxValue, bookings.Assigned.Add))
                        throw new InvalidOperationException("Unlimited report payment lookup stopped.");
                    if (counted) ChargeFigure(budget!, steps: bookings.Read.AssignmentSteps);
                    _bookings = bookings;
                }
                var before = _bookingSteps;
                foreach (var row in _bookings.Added) _bookings.Assign(row, this);
                _bookings.Added.Clear();
                if (counted && _bookingSteps != before) ChargeFigure(budget!, steps: _bookingSteps - before);
                return _bookings.Read.Payments;
            }

            private static readonly IReadOnlyDictionary<string, long> NoBookings = new Dictionary<string, long>();

            private sealed class ReportBookings
            {
                public readonly ((string Vault, long Version), long, long) Version;
                private readonly KeptPaymentsCache.KeptSet _set;
                public readonly AwaitedRead Read;
                public readonly Dictionary<int, string> Assigned = new();
                public readonly List<VaultWithdrawalRow> Added = new();
                private readonly Dictionary<string, (int At, (long Amount, long Sats)[] Outputs)[]> _payers = new(StringComparer.OrdinalIgnoreCase);
                private readonly Dictionary<string, int> _next = new(StringComparer.Ordinal);

                public ReportBookings(((string, long), long, long) version, KeptPaymentsCache.KeptSet set, AwaitedRead read) =>
                    (Version, _set, Read) = (version, set, read);

                // The payments to the row's destination, in their order, that are neither claimed nor dropped, with what each pays there:
                // nothing when that is one of the vault's own scripts, which counts as a step all the same.
                private (int At, (long Amount, long Sats)[] Outputs)[] OpenPayers(VaultWithdrawalRow row, ReportOpenRows report)
                {
                    var paid = KeptPaymentsCache.PaidTo(_set, row.DestinationScriptHex).ToDictionary(p => p.At, p => p.Outputs);
                    var own = PaysOwnVault(row, row.DestinationScriptHex, report._vfxHeight, report._db, report.KnownScripts);
                    return KeptPaymentsCache.OpenPayers(_set, new[] { row.DestinationScriptHex }).Select(at => (at, own ? Array.Empty<(long, long)>() : paid[at])).ToArray();
                }

                // Only an earlier reference can displace a winner. The displaced
                // row still loses every earlier choice, so resume just after
                // the payment it lost. Each displacement increases the ref.
                // No payment leaves the total until a hold or payment changes,
                // at which point the report rebuilds the assignment.
                public void Assign(VaultWithdrawalRow row, ReportOpenRows report)
                {
                    var lost = -1;
                    while (!string.IsNullOrEmpty(row.DestinationScriptHex))
                    {
                        var script = row.DestinationScriptHex;
                        if (!_payers.TryGetValue(script, out var payers))
                            _payers[script] = payers = OpenPayers(row, report);
                        // The initial match walked all destinations together. Locate
                        // its winner in this script's list only on first displacement.
                        if (!_next.TryGetValue(row.Ref, out var start) && lost >= 0)
                            start = Array.FindIndex(payers, p => p.At == lost) + 1;
                        string? displaced = null;
                        for (int i = start; i < payers.Length; i++)
                        {
                            report._bookingSteps++;
                            var (at, outputs) = payers[i];
                            var winner = Assigned.GetValueOrDefault(at);
                            if (winner != null && string.CompareOrdinal(winner, row.Ref) <= 0) continue;
                            if (!HeldMatch.AtAddress.Accepts(row, outputs)) continue;
                            Assigned[at] = row.Ref;
                            _next[row.Ref] = i + 1;
                            var txid = _set.Payments[at].Txid;
                            BookingChosenForTests?.Invoke(row.Ref, txid);
                            if (winner == null)
                            {
                                Read.Payments.Add(txid, report.PaidToOwnKeys.LeftTheVault(_set, at));
                                return;
                            }
                            lost = at;
                            displaced = winner;
                            break;
                        }
                        if (displaced == null) return;
                        row = report._held[displaced];
                    }
                }
            }
        }
    }
}
