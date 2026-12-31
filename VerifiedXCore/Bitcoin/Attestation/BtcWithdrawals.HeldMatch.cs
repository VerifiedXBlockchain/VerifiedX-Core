namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// What the match of a vault's held withdrawals to the kept payments they wait for (<see cref="AwaitedRead"/>) is made from, worked
        /// out once: the rows of each address by the amounts they accept, and the payments to those addresses in their order, each with what it
        /// pays there. A claimed payment can change every assignment after it, so the match is made again after each booking of a block, but not
        /// what it is made from: a hundred bookings unpacked every kept payment and sorted every held row a hundred times. What payments pay is
        /// read from their index by address (<see cref="KeptPaymentsCache.PaidTo"/>), so none is unpacked, however many outputs it has.
        ///
        /// <para>It gives what trying the rows one after the other gives, and counts the rows such a walk would have tried.</para>
        /// </summary>
        /// <remarks>For one thread at a time. A row that is no longer held is taken out (<see cref="Remove"/>); after any other change a new one is made.</remarks>
        internal sealed class HeldMatch
        {
            // Actual output comparisons and index probes, separate from the charged steps.
            [ThreadStatic] internal static long OutputsCheckedForTests;
            private static long _paymentsPrepared;
            /// <summary>Tests only: how many payments were looked up for a match.</summary>
            internal static long PaymentsPreparedForTests => Interlocked.Read(ref _paymentsPrepared);

            [ThreadStatic] internal static long OutputsSortedForTests, OutputIndexStepsForTests;

            // The outputs of one payment at one address never change with a claim. Keep its
            // first eligible reference, even when another address won the payment.
            internal sealed class Offer
            {
                public readonly AtAddress Rows;
                public readonly (long Amount, long Sats)[] Outputs;
                public long Round = -1;
                public string? First;
                private (long Amount, long Sats)[]? _ordered;

                public Offer(AtAddress rows, (long Amount, long Sats)[] outputs) => (Rows, Outputs) = (rows, outputs);

                // Each amount is the output plus the same nonnegative fee (KeptPaymentsCache.PaidTo).
                // Among amounts at most what the row is owed, the last therefore has the largest
                // output too. Keep the original walk for small groups and for an overflowing sum.
                public bool Pays(VaultWithdrawalRow row)
                {
                    if (Outputs.Length < 8) return AtAddress.Accepts(row, Outputs);
                    if (_ordered == null)
                    {
                        var sorted = Outputs.ToArray();
                        Array.Sort(sorted);
                        OutputsSortedForTests += sorted.Length;
                        _ordered = sorted;
                    }
                    if (_ordered[0].Amount < 0) return AtAddress.Accepts(row, Outputs);
                    var highest = OwedSats(row);
                    int lo = 0, hi = _ordered.Length;
                    while (lo < hi)
                    {
                        OutputIndexStepsForTests++;
                        var mid = lo + (hi - lo) / 2;
                        if (_ordered[mid].Amount <= highest) lo = mid + 1;
                        else hi = mid;
                    }
                    return lo > 0 && AtAddress.Accepts(row, _ordered.AsSpan(lo - 1, 1));
                }
            }

            /// <summary>The held rows at one address, by reference.</summary>
            internal sealed class AtAddress
            {
                private readonly List<VaultWithdrawalRow> _rows;
                private readonly long _height;
                private readonly bool _pays; // no payment to the vault's own address pays anybody
                private FixedByAmount? _amounts; // built once, for every match after it too

                // As one match goes: the first search walks the rows, and later ones too while no more than four are left; then the tree is asked.
                // This determines the charge (AwaitedRead.AssignmentSteps), even when the answer is kept or the index is used early.
                private bool _asked, _byTree;
                private readonly HashSet<string> _taken = new(StringComparer.Ordinal);
                private string _firstInTree = "";

                public AtAddress(List<VaultWithdrawalRow> rows, HashSet<string> own, long height) =>
                    (_rows, _height, _pays) = (rows, height, !PaysOwnVault(rows[0], rows[0].DestinationScriptHex, height, null, own));

                /// <summary>How many rows are left.</summary>
                public int Remaining => _rows.Count - _taken.Count;

                private IEnumerable<VaultWithdrawalRow> Left => _taken.Count == 0 ? _rows : _rows.Where(r => !_taken.Contains(r.Ref));

                // Follow both assignments in payment order. When an earlier payment used to
                // take a row that is still available now, add it to _again. Taking it removes it.
                // Only those rows can improve on a previous answer, including a previous miss.
                private long _round;
                private List<(int Payment, string Ref)> _previous = new(), _winners = new();
                private int _next;
                private readonly Dictionary<string, VaultWithdrawalRow> _again = new(StringComparer.Ordinal);

                private int LowerBound(string reference)
                {
                    int lo = 0, hi = _rows.Count;
                    while (lo < hi)
                    {
                        var mid = lo + (hi - lo) / 2;
                        if (string.CompareOrdinal(_rows[mid].Ref, reference) < 0) lo = mid + 1;
                        else hi = mid;
                    }
                    return lo;
                }

                private void Advance(int payment)
                {
                    while (_next < _previous.Count && _previous[_next].Payment < payment)
                    {
                        var reference = _previous[_next++].Ref;
                        if (_taken.Contains(reference)) continue;
                        var at = LowerBound(reference);
                        if (at < _rows.Count && _rows[at].Ref == reference) _again.Add(reference, _rows[at]);
                    }
                }

                /// <summary>Find the first row before the best at another address and charge the ordered search as on a fresh match.</summary>
                public (string? Reference, int Tried) First(int payment, Offer offer, string? before, int room, ref long steps)
                {
                    if (before != null && string.CompareOrdinal(_byTree ? _firstInTree : Left.First().Ref, before) >= 0)
                    {
                        // Not asked, but kept up with: another address may not come first at the next match.
                        if (_pays && offer.Round == _round - 1)
                        {
                            Advance(payment);
                            if (Follow(offer, out var kept)) (offer.Round, offer.First) = (_round, kept);
                        }
                        return (null, 0);
                    }
                    if (_asked && !_byTree && Remaining > 4)
                    {
                        _firstInTree = Left.First().Ref;
                        _byTree = true;
                    }
                    _asked = true;
                    Advance(payment);
                    string? first = null;
                    if (_pays && (offer.Round != _round - 1 || !Follow(offer, out first)))
                    {
                        first = null; // nothing of an answer that could not be followed: it may be of a row that is gone
                        // A short walk can stop before seeing the whole address. Do not remember
                        // a partial miss. A wide first offer may use the index but pays for the walk.
                        if (!_byTree && (offer.Outputs.Length < 8 || room < 8 || Remaining <= 4))
                        {
                            var tried = 0;
                            foreach (var row in Left)
                            {
                                if (before != null && string.CompareOrdinal(row.Ref, before) >= 0) return (null, tried);
                                if (++tried > room) return (null, tried);
                                steps++;
                                RowsWalkedForTests++;
                                if (!offer.Pays(row)) continue;
                                first = row.Ref;
                                break;
                            }
                            (offer.Round, offer.First) = (_round, first);
                            return (first, tried);
                        }
                        first = ByAmount(offer);
                    }
                    var winner = first != null && (before == null || string.CompareOrdinal(first, before) < 0);
                    var count = winner ? CountBefore(first!) + 1 : before == null ? Remaining : CountBefore(before);
                    if (_byTree) steps += _pays ? offer.Outputs.Length : 0;
                    else steps += Math.Min(room, count);
                    if (count > room) return (null, room + 1);
                    (offer.Round, offer.First) = (_round, first);
                    return (winner ? first : null, count);
                }

                private int CountBefore(string reference)
                {
                    if (_amounts != null) return _amounts.CountBefore(0, reference);
                    if (_taken.Count == 0) return LowerBound(reference);
                    return Left.TakeWhile(r => string.CompareOrdinal(r.Ref, reference) < 0).Count();
                }

                // If the old winner is gone, look just beyond it. With many differences or
                // a long gap, ask the amount index instead, which looks up each output: a row is asked in
                // a few steps, so a payment of many outputs looks as many rows on. Neither limit affects the charge.
                private bool Follow(Offer offer, out string? first)
                {
                    var nearby = Math.Max(8, offer.Outputs.Length);
                    first = null;
                    if (_again.Count > nearby) return false;
                    first = offer.First;
                    foreach (var row in _again.Values)
                        if ((first == null || string.CompareOrdinal(row.Ref, first) < 0) && offer.Pays(row)) first = row.Ref;
                    if (first == null || first != offer.First) return true;
                    var at = LowerBound(first);
                    if (at < _rows.Count && _rows[at].Ref == first && !_taken.Contains(first)) return true;
                    first = null;
                    for (var end = at + nearby; at < _rows.Count; at++)
                    {
                        if (at == end) return false;
                        var row = _rows[at];
                        if (_taken.Contains(row.Ref) || !offer.Pays(row)) continue;
                        first = row.Ref;
                        break;
                    }
                    return true;
                }

                private string? ByAmount(Offer offer)
                {
                    if (_amounts == null)
                    {
                        var amounts = new FixedByAmount(_height, booking: true);
                        foreach (var row in _rows) amounts.Add(row);
                        foreach (var reference in _taken) amounts.Take(reference);
                        _amounts = amounts;
                    }
                    string? first = null;
                    foreach (var (amount, sats) in offer.Outputs)
                    {
                        OutputsCheckedForTests++;
                        if (_amounts.OldestAccepting(amount, sats) is { } reference && (first == null || string.CompareOrdinal(reference, first) < 0)) first = reference;
                    }
                    return first;
                }

                /// <summary>Tests only (<see cref="PaymentIndexOffForTests"/>): by trying the whole payment on every row left, one after the other. For one match alone.</summary>
                public (string? Reference, int Tried) FirstByTryingEach(HeldMatch match, int i, string? before, int room, ref long steps)
                {
                    var payment = KeptPaymentsCache.ForBooking(match.Set, match.Order[i]);
                    var tried = 0;
                    foreach (var row in _rows)
                    {
                        if (before != null && string.CompareOrdinal(row.Ref, before) >= 0) break;
                        if (++tried > room) break;
                        steps++;
                        RowsWalkedForTests++;
                        if (PaidOutput(row, payment.Outputs, payment.InputSats, _height, null, match._ownDestinations, atLeastItsOwn: false) != null) return (row.Ref, tried);
                    }
                    return (null, tried);
                }

                /// <summary>Whether one of the outputs to the row's destination pays it (<see cref="PaidOutput"/> for a booking), given that the destination is not the vault's own.</summary>
                internal static bool Accepts(VaultWithdrawalRow row, ReadOnlySpan<(long Amount, long Sats)> outputs)
                {
                    if (row.IsSweep) return false; // paid by none
                    long lowest = PayableSats(row) - BtcCanonicalWithdrawal.DustSats, highest = OwedSats(row);
                    foreach (var (amount, sats) in outputs)
                    {
                        OutputsCheckedForTests++;
                        if (lowest <= amount && amount <= highest && row.MinPayoutShareSats <= sats) return true;
                    }
                    return false;
                }

                /// <summary>Gives the row to a payment, until <see cref="PutBack"/>.</summary>
                public void Take(int payment, string reference)
                {
                    if (PaymentIndexOffForTests) { Remove(reference); return; }
                    _winners.Add((payment, reference));
                    _again.Remove(reference);
                    _taken.Add(reference);
                    _amounts?.Take(reference);
                }

                /// <summary>For the next match: every row is left, and none was asked for yet.</summary>
                public void PutBack()
                {
                    (_asked, _byTree) = (false, false);
                    _round++;
                    (_previous, _winners) = (_winners, _previous);
                    _next = 0;
                    _winners.Clear();
                    _again.Clear();
                    _taken.Clear();
                    _amounts?.PutBack();
                }

                /// <summary>Between two matches: the row is none of them any more.</summary>
                public void Remove(string reference)
                {
                    var at = _rows.FindIndex(r => r.Ref == reference);
                    if (at < 0) return;
                    _rows.RemoveAt(at);
                    _taken.Remove(reference);
                    _amounts?.Remove(reference);
                }
            }

            public readonly KeptPaymentsCache.KeptSet Set;
            private readonly HashSet<string> _ownDestinations;
            private readonly Dictionary<string, AtAddress> _byScript;
            /// <summary>The payments to a held row's address, claimed and dropped ones too, by Bitcoin height and transaction: where each is in the set.</summary>
            public readonly int[] Order;
            private readonly (int From, int To)[] _payers; // of _pays
            private readonly Offer[] _pays; // each payment's, in the order of its outputs
            private readonly KeptPaymentsCache.PaidToOwn _own;

            /// <summary>The kilobytes it takes, about, with the payments it is made from.</summary>
            public int Units => _units ??= (int)Math.Min(int.MaxValue / 4, (KeptPaymentsCache.BytesOf(Set) + 352L * _held + _pays.Sum(p => 164L + (p.Outputs.Length < 8 ? 16L : 32L) * p.Outputs.Length)) / 1024);
            private int? _units;
            private readonly int _held;

            public HeldMatch(string vault, IReadOnlyCollection<VaultWithdrawalRow> held, KeptPaymentsCache.KeptSet set, long height, LiteDB.LiteDatabase? db, KeptPaymentsCache.PaidToOwn? own = null)
            {
                (Set, _held) = (set, held.Count);
                _own = own ?? new KeptPaymentsCache.PaidToOwn(scripts => OutputScripts(vault, scripts, db));
                _ownDestinations = OutputScripts(vault, held.Select(r => r.DestinationScriptHex), db);
                _byScript = held.Where(r => !string.IsNullOrEmpty(r.DestinationScriptHex))
                    .OrderBy(r => r.Ref, StringComparer.Ordinal).GroupBy(r => r.DestinationScriptHex!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => new AtAddress(g.ToList(), _ownDestinations, height), StringComparer.OrdinalIgnoreCase);
                var pays = new List<(int At, int First, AtAddress Rows, (long Amount, long Sats)[] Outputs)>();
                foreach (var (script, rows) in _byScript)
                    foreach (var (at, first, outputs) in KeptPaymentsCache.PaidTo(set, script)) pays.Add((at, first, rows, outputs));
                Order = KeptPaymentsCache.InOrder(set, pays.Select(p => p.At).ToHashSet());
                var ofPayment = pays.ToLookup(p => p.At);
                _payers = new (int, int)[Order.Length];
                _pays = new Offer[pays.Count];
                for (int i = 0, n = 0; i < Order.Length; i++)
                {
                    var from = n;
                    foreach (var paid in ofPayment[Order[i]].OrderBy(p => p.First)) _pays[n++] = new Offer(paid.Rows, paid.Outputs);
                    _payers[i] = (from, n);
                }
                Interlocked.Add(ref _paymentsPrepared, Order.Length);
            }

            /// <summary>Begins a match: every row is there to be paid again. Which of <see cref="Order"/> are neither claimed nor dropped now.</summary>
            public bool[] Begin()
            {
                foreach (var rows in _byScript.Values) rows.PutBack();
                return KeptPaymentsCache.OpenAmong(Set, Order);
            }

            /// <summary>What payment <paramref name="i"/> of <see cref="Order"/> pays the rows' addresses, in the order of its outputs.</summary>
            public ReadOnlySpan<Offer> PaysAt(int i) => _pays.AsSpan(_payers[i].From, _payers[i].To - _payers[i].From);

            /// <summary>What left the vault with payment <paramref name="i"/> of <see cref="Order"/>.</summary>
            public long LeftWith(int i) => _own.LeftTheVault(Set, Order[i]);

            /// <summary>The row is no longer held.</summary>
            public void Remove(VaultWithdrawalRow row)
            {
                if (!string.IsNullOrEmpty(row.DestinationScriptHex) && _byScript.TryGetValue(row.DestinationScriptHex, out var rows)) rows.Remove(row.Ref);
            }
        }
    }
}
