using System.Runtime.InteropServices;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// What the match of a vault's held withdrawals to the kept payments they wait for (<see cref="AwaitedRead"/>) is made from, worked
        /// out once: the rows of each address by the amounts they accept, and the payments to those addresses in their order, each with what it
        /// pays there. A claimed payment can change every assignment after it, so the match is made again after each booking of a block, but not
        /// what it is made from: a hundred bookings unpacked every kept payment and sorted every held row a hundred times.
        ///
        /// <para>It gives what trying the rows one after the other gives, and counts the rows such a walk would have tried.</para>
        /// </summary>
        /// <remarks>For one thread at a time. A row that is no longer held is taken out (<see cref="Remove"/>); after any other change a new one is made.</remarks>
        internal sealed class HeldMatch
        {
            private static long _paymentsUnpacked;
            /// <summary>Tests only: how many payments were unpacked for a match.</summary>
            internal static long PaymentsUnpackedForTests => Interlocked.Read(ref _paymentsUnpacked);

            /// <summary>The held rows at one address, by reference.</summary>
            internal sealed class AtAddress
            {
                private readonly List<VaultWithdrawalRow> _rows;
                private readonly long _height;
                private readonly bool _pays; // no payment to the vault's own address pays anybody
                private FixedByAmount? _amounts;
                private bool _asked;
                private string? _taken; // while there is no tree: one search has taken at most one

                public AtAddress(List<VaultWithdrawalRow> rows, HashSet<string> own, long height) =>
                    (_rows, _height, _pays) = (rows, height, !PaysOwnVault(rows[0], rows[0].DestinationScriptHex, height, null, own));

                public int Remaining => _amounts?.Count ?? _rows.Count - (_taken == null ? 0 : 1);

                /// <summary>
                /// The first of the rows left that one of the outputs pays, if it comes before <paramref name="before"/>; an output is given with
                /// the fee and without. And how many rows a walk would have tried, the found one too: past <paramref name="room"/>, only that it is more.
                /// </summary>
                public (string? Reference, int Tried) First(ReadOnlySpan<(long Amount, long Sats)> outputs, string? before, int room)
                {
                    if (before != null && string.CompareOrdinal(_rows[0].Ref, before) >= 0) return (null, 0);
                    // Most often there is one payment, and one walk costs less than the tree.
                    if (_amounts == null && !_asked)
                    {
                        _asked = true;
                        var tried = 0;
                        foreach (var row in _rows)
                        {
                            if (before != null && string.CompareOrdinal(row.Ref, before) >= 0) break;
                            if (++tried > room) break;
                            RowsWalkedForTests++;
                            if (_pays && Accepts(row, outputs)) return (row.Ref, tried);
                        }
                        return (null, tried);
                    }
                    if (_amounts == null)
                    {
                        _amounts = new FixedByAmount(_height, booking: true);
                        foreach (var row in _rows) _amounts.Add(row);
                        if (_taken != null) _amounts.Take(_taken);
                    }
                    string? first = null;
                    if (_pays)
                        foreach (var (amount, sats) in outputs)
                            if (_amounts.OldestAccepting(amount, sats) is { } reference && (first == null || string.CompareOrdinal(reference, first) < 0)) first = reference;
                    if (first != null && (before == null || string.CompareOrdinal(first, before) < 0)) return (first, _amounts.CountBefore(0, first) + 1);
                    return (null, before == null ? Remaining : _amounts.CountBefore(0, before));
                }

                /// <summary>Tests only (<see cref="PaymentIndexOffForTests"/>): by trying the whole payment on every row left, one after the other. For one match alone.</summary>
                public (string? Reference, int Tried) FirstByTryingEach(HeldMatch match, int i, string? before, int room)
                {
                    var payment = KeptPaymentsCache.ForBooking(match.Set, match.Order[i]);
                    var tried = 0;
                    foreach (var row in _rows)
                    {
                        if (before != null && string.CompareOrdinal(row.Ref, before) >= 0) break;
                        if (++tried > room) break;
                        RowsWalkedForTests++;
                        if (PaidOutput(row, payment.Outputs, payment.InputSats, _height, null, match.OwnScripts, atLeastItsOwn: false) != null) return (row.Ref, tried);
                    }
                    return (null, tried);
                }

                private static bool Accepts(VaultWithdrawalRow row, ReadOnlySpan<(long Amount, long Sats)> outputs)
                {
                    if (row.IsSweep) return false; // paid by none
                    long lowest = PayableSats(row) - BtcCanonicalWithdrawal.DustSats, highest = OwedSats(row);
                    foreach (var (amount, sats) in outputs)
                        if (lowest <= amount && amount <= highest && row.MinPayoutShareSats <= sats) return true;
                    return false;
                }

                /// <summary>Gives the row to a payment, until <see cref="PutBack"/>.</summary>
                public void Take(string reference)
                {
                    if (PaymentIndexOffForTests) Remove(reference);
                    else if (_amounts != null) _amounts.Take(reference);
                    else _taken = reference;
                }

                public void PutBack()
                {
                    _taken = null;
                    _amounts?.PutBack();
                }

                public void Remove(string reference)
                {
                    var at = _rows.FindIndex(r => r.Ref == reference);
                    if (at < 0) return;
                    _rows.RemoveAt(at);
                    if (_taken == reference) _taken = null;
                    _amounts?.Remove(reference);
                }
            }

            /// <summary>One payment: of <see cref="_pays"/> and what left the vault with it. Read when it is first looked at.</summary>
            private record struct Payer(bool Known, int From, int To, long LeftTheVault);

            public readonly KeptPaymentsCache.KeptSet Set;
            public readonly HashSet<string> OwnScripts;
            private readonly Dictionary<string, AtAddress> _byScript;
            /// <summary>The payments to a held row's address, claimed and dropped ones too, by Bitcoin height and transaction: where each is in the set.</summary>
            public readonly int[] Order;
            private readonly Payer[] _payers;
            private readonly List<(AtAddress Rows, int From, int To)> _pays = new(); // of _outputs, in the order of the payment's outputs
            private readonly List<(long Amount, long Sats)> _outputs = new();

            public HeldMatch(IReadOnlyCollection<VaultWithdrawalRow> held, KeptPaymentsCache.KeptSet set, HashSet<string> ownScripts, long height)
            {
                (Set, OwnScripts) = (set, ownScripts);
                _byScript = held.Where(r => !string.IsNullOrEmpty(r.DestinationScriptHex))
                    .OrderBy(r => r.Ref, StringComparer.Ordinal).GroupBy(r => r.DestinationScriptHex!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => new AtAddress(g.ToList(), ownScripts, height), StringComparer.OrdinalIgnoreCase);
                Order = KeptPaymentsCache.PayersInOrder(set, _byScript.Keys).ToArray();
                _payers = new Payer[Order.Length];
            }

            /// <summary>Begins a match: every row is there to be paid again. Which of <see cref="Order"/> are neither claimed nor dropped now.</summary>
            public bool[] Begin()
            {
                foreach (var rows in _byScript.Values) rows.PutBack();
                return KeptPaymentsCache.OpenAmong(Set, Order);
            }

            /// <summary>The addresses payment <paramref name="i"/> of <see cref="Order"/> pays, in the order of its outputs, and what left the vault with it.</summary>
            public (int From, int To, long LeftTheVault) PaymentAt(int i)
            {
                if (!_payers[i].Known) _payers[i] = Read(KeptPaymentsCache.ForBooking(Set, Order[i]));
                var known = _payers[i];
                return (known.From, known.To, known.LeftTheVault);
            }

            public (AtAddress Rows, int From, int To) PaysAt(int at) => _pays[at];
            public ReadOnlySpan<(long Amount, long Sats)> Outputs(int from, int to) => CollectionsMarshal.AsSpan(_outputs)[from..to];

            private Payer Read(VaultPaymentRow payment)
            {
                Interlocked.Increment(ref _paymentsUnpacked);
                var from = _pays.Count;
                var outputs = PaymentOutputs.Of(payment.Outputs, payment.InputSats);
                foreach (var script in outputs.Destinations)
                {
                    if (!_byScript.TryGetValue(script, out var rows)) continue;
                    var start = _outputs.Count;
                    foreach (var (amount, index) in outputs.AmountsTo(script)) _outputs.Add((amount, payment.Outputs[index].Sats));
                    _pays.Add((rows, start, _outputs.Count));
                }
                return new Payer(true, from, _pays.Count, LeftTheVault(payment.SmartContractUID, payment.InputSats, payment.Outputs, null, OwnScripts));
            }

            /// <summary>The row is no longer held.</summary>
            public void Remove(VaultWithdrawalRow row)
            {
                if (!string.IsNullOrEmpty(row.DestinationScriptHex) && _byScript.TryGetValue(row.DestinationScriptHex, out var rows)) rows.Remove(row.Ref);
            }
        }
    }
}
