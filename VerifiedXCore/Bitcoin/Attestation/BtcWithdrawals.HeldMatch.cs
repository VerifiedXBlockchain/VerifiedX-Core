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

            // One group per payment and address, in output order. Its amounts do not change with a claim.
            // Remember only the last complete search, including a miss. Before is the best reference the
            // other addresses have offered for this payment, and Position identifies the rows still available.
            internal sealed class Offer
            {
                public readonly AtAddress Rows;
                public readonly (long Amount, long Sats)[] Outputs;
                public object? Position;
                public string? Before;
                public (string? Reference, int Tried) Answer;

                public Offer(AtAddress rows, (long Amount, long Sats)[] outputs) => (Rows, Outputs) = (rows, outputs);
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
                private readonly List<string> _taken = new(); // while the rows are walked: a few at most
                private string _firstInTree = "";

                public AtAddress(List<VaultWithdrawalRow> rows, HashSet<string> own, long height) =>
                    (_rows, _height, _pays) = (rows, height, !PaysOwnVault(rows[0], rows[0].DestinationScriptHex, height, null, own));

                /// <summary>How many rows are left.</summary>
                public int Remaining => _byTree ? _amounts!.Count : _rows.Count - _taken.Count;

                private IEnumerable<VaultWithdrawalRow> Left => _taken.Count == 0 ? _rows : _rows.Where(r => !_taken.Contains(r.Ref));

                // An address starts each match with the same rows. The same sequence of winners leaves
                // exactly the same rows. On a different choice discard the rest of that sequence. There
                // is at most one position per row, and no reliance on a hash of the preceding choices.
                private object _start = new();
                private readonly List<(string Reference, object Position)> _winners = new();
                private int _given;
                private object Position => _given == 0 ? _start : _winners[_given - 1].Position;

                /// <summary>
                /// The first reference this payment can take before the best at another address. Count
                /// exactly the same rows and amount searches as a fresh match, even on a repeated offer.
                /// </summary>
                public (string? Reference, int Tried) First(Offer offer, string? before, int room, ref long steps)
                {
                    if (before != null && string.CompareOrdinal(_byTree ? _firstInTree : Left.First().Ref, before) >= 0) return (null, 0);
                    if (_asked && !_byTree && Remaining > 4)
                    {
                        _firstInTree = Left.First().Ref;
                        var amounts = Amounts();
                        foreach (var reference in _taken) amounts.Take(reference);
                        _byTree = true;
                    }
                    _asked = true;
                    var answer = offer.Answer;
                    if (offer.Position != Position || offer.Before != before)
                    {
                        answer = Search(offer.Outputs, before, room);
                        if (answer.Tried <= room) (offer.Position, offer.Before, offer.Answer) = (Position, before, answer);
                    }
                    if (_byTree) steps += _pays ? offer.Outputs.Length : 0;
                    else
                    {
                        steps += Math.Min(room, answer.Tried);
                        if (answer.Tried > room) return (null, room + 1);
                    }
                    return answer;
                }

                private (string? Reference, int Tried) Search(ReadOnlySpan<(long Amount, long Sats)> outputs, string? before, int room)
                {
                    // A wide first offer can use the same amount index as later ones. At that point
                    // nothing has been taken yet. Its charge is still the length of the ordered walk.
                    const int walkLimit = 8;
                    if (!_byTree && (outputs.Length < walkLimit || room < walkLimit || Remaining <= 4))
                    {
                        var tried = 0;
                        foreach (var row in Left)
                        {
                            if (before != null && string.CompareOrdinal(row.Ref, before) >= 0) break;
                            if (++tried > room) break;
                            RowsWalkedForTests++;
                            if (_pays && Accepts(row, outputs)) return (row.Ref, tried);
                        }
                        return (null, tried);
                    }
                    var amounts = Amounts();
                    string? first = null;
                    if (_pays)
                        foreach (var (amount, sats) in outputs)
                        {
                            OutputsCheckedForTests++;
                            if (amounts.OldestAccepting(amount, sats) is { } reference && (first == null || string.CompareOrdinal(reference, first) < 0)) first = reference;
                        }
                    if (first != null && (before == null || string.CompareOrdinal(first, before) < 0)) return (first, amounts.CountBefore(0, first) + 1);
                    return (null, before == null ? Remaining : amounts.CountBefore(0, before));
                }

                private FixedByAmount Amounts()
                {
                    if (_amounts != null) return _amounts;
                    var amounts = new FixedByAmount(_height, booking: true);
                    foreach (var row in _rows) amounts.Add(row);
                    return _amounts = amounts;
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
                public void Take(string reference)
                {
                    if (PaymentIndexOffForTests) { Remove(reference); return; }
                    if (_given < _winners.Count && _winners[_given].Reference != reference)
                        _winners.RemoveRange(_given, _winners.Count - _given);
                    if (_given == _winners.Count) _winners.Add((reference, new object()));
                    _given++;
                    if (_byTree) _amounts!.Take(reference);
                    else _taken.Add(reference);
                }

                /// <summary>For the next match: every row is left, and none was asked for yet.</summary>
                public void PutBack()
                {
                    (_asked, _byTree) = (false, false);
                    _given = 0;
                    _taken.Clear();
                    _amounts?.PutBack();
                }

                /// <summary>Between two matches: the row is none of them any more.</summary>
                public void Remove(string reference)
                {
                    var at = _rows.FindIndex(r => r.Ref == reference);
                    if (at < 0) return;
                    _start = new object();
                    _given = 0;
                    _winners.Clear();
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
            public int Units => _units ??= (int)Math.Min(int.MaxValue / 4, (KeptPaymentsCache.BytesOf(Set) + 264L * _held + _pays.Sum(p => 164L + 16L * p.Outputs.Length)) / 1024);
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
