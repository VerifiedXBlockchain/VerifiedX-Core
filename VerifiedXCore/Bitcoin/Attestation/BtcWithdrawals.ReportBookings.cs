namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        internal sealed partial class ReportOpenRows
        {
            // Spending a coin can put another withdrawal on hold. Later coins must see
            // its effect on backing, including a change of which payments count.
            private ReportBookings? _bookings;

            internal IReadOnlyDictionary<string, long> Awaited()
            {
                var held = HeldForShortfall();
                if (held.Count == 0) return NoBookings;
                var version = (KeptPaymentsCache.ChangedVersion(_vault, _db), BtcAttestStore.AllKeysVersion, BtcAttestStore.ScriptsVersion);
                if (_bookings == null || _bookings.Version != version)
                {
                    var set = PaymentsSeenSince(_vault, _vfxHeight - BtcAttestRules.RememberedPaymentBlocks, _vfxHeight, _db);
                    var bookings = new ReportBookings(version, set, new AwaitedRead(_vfxHeight, _db));
                    if (!bookings.Read.Match(_vault, _db, held, OwnScripts, set, long.MaxValue, long.MaxValue, bookings.Assigned.Add))
                        throw new InvalidOperationException("Unlimited report payment lookup stopped.");
                    _bookings = bookings;
                }
                foreach (var row in _bookings.Added) _bookings.Assign(row, this);
                _bookings.Added.Clear();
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
                private readonly Dictionary<string, int[]> _payers = new(StringComparer.OrdinalIgnoreCase);
                private readonly Dictionary<int, VaultPaymentRow> _views = new();

                public ReportBookings(((string, long), long, long) version, KeptPaymentsCache.KeptSet set, AwaitedRead read) =>
                    (Version, _set, Read) = (version, set, read);

                // Only an earlier reference can displace a winner. The displaced
                // row still loses every earlier choice, so it can start over in
                // payment order. Each displacement strictly increases the ref.
                // No payment leaves the total until a hold or payment changes,
                // at which point the report rebuilds the assignment.
                public void Assign(VaultWithdrawalRow row, ReportOpenRows report)
                {
                    while (!string.IsNullOrEmpty(row.DestinationScriptHex))
                    {
                        var script = row.DestinationScriptHex;
                        if (!_payers.TryGetValue(script, out var payers))
                            _payers[script] = payers = KeptPaymentsCache.OpenPayers(_set, new[] { script }).ToArray();
                        string? displaced = null;
                        foreach (var at in payers)
                        {
                            var winner = Assigned.GetValueOrDefault(at);
                            if (winner != null && string.CompareOrdinal(winner, row.Ref) <= 0) continue;
                            if (!_views.TryGetValue(at, out var payment))
                                _views[at] = payment = KeptPaymentsCache.ForBooking(_set, at);
                            if (PaidOutput(row, payment.Outputs, payment.InputSats, report._vfxHeight, report._db, report.OwnScripts, atLeastItsOwn: false) == null)
                                continue;
                            Assigned[at] = row.Ref;
                            if (winner == null)
                            {
                                Read.Payments.Add(payment.Txid, LeftTheVault(report._vault, payment.InputSats, payment.Outputs, report._db, report.OwnScripts));
                                return;
                            }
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
