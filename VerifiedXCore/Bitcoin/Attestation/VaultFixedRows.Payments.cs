namespace VerifiedXCore.Bitcoin.Attestation
{
    internal sealed partial class VaultFixedRows
    {
        // What the noted payments hold, independent of which keys are moving or can pay an exit today.
        // Built once on the immutable rows handed to readers. A writer changes a copy.
        internal sealed class PaymentSums
        {
            internal readonly Dictionary<string, ByKey> Keys = new(StringComparer.Ordinal);
            internal readonly List<int> Other = new();
        }

        internal sealed partial class ByKey
        {
            // Prefix sums of the largest inputs first. Their differences give the individual values too.
            private readonly List<long> _sats = new() { 0 };
            internal bool Exit { get; private set; }
            internal int Count => _parts is { Length: > 0 } ? _parts[^1].End : _sats.Count - 1;
            internal long Total => _parts is { Length: > 0 } ? _parts[^1].Total : _sats[^1];

            internal void Add(bool exit, long sats)
            {
                Exit |= exit;
                if (BtcCanonicalWithdrawal.WorthItsInput(sats, BtcWithdrawals.SweepFeeRate)) _sats.Add(sats);
            }

            internal void Finish()
            {
                _sats.Sort(1, Count, Comparer<long>.Create((a, b) => b.CompareTo(a)));
                for (var i = 1; i <= Count; i++) _sats[i] += _sats[i - 1];
            }

            /// <summary>The value of the i-th largest, from 1.</summary>
            internal long Value(int i) => Prefix(i) - Prefix(i - 1);

            // Split a group between two descending ranges. Take another from this one while its
            // next value beats the smallest one taken from the second. Equal values give the same sum.
            private int FromFirst(int start, ByKey second, int at, int take)
            {
                int low = Math.Max(0, take - (second.Count - at)), high = Math.Min(take, Count - start);
                while (low < high)
                {
                    int mid = (low + high) / 2;
                    if (Value(start + mid + 1) > second.Value(at + take - mid)) low = mid + 1;
                    else high = mid;
                }
                return low;
            }

            // As in MovableSweeps, take the largest remaining inputs. When both free and noted
            // coins have sums, use both ranges. Only the loose values need sorting.
            internal IEnumerable<(int Inputs, long Sats)> Sweeps(List<long>? other, ByKey? second = null)
            {
                other?.Sort();
                int start = 0, at = 0, left = other?.Count ?? 0;
                int remaining = Count + (second?.Count ?? 0);
                while (remaining + left > 0)
                {
                    var inputs = Math.Min(BtcCanonicalWithdrawal.MaxInputs, remaining + left);
                    var take = Math.Min(inputs, remaining);
                    var first = second == null ? take : FromFirst(start, second, at, take);
                    int end = start + first, stop = at + take - first;
                    long sats = 0;
                    for (var n = 0; n < inputs && left > 0; n++)
                    {
                        var next = other![left - 1];
                        if (end - start + stop - at == inputs - n)
                        {
                            // The group is full. A larger loose coin displaces its smallest input.
                            var here = stop == at || end > start && Value(end) <= second!.Value(stop);
                            if (next <= (here ? Value(end) : second!.Value(stop))) break;
                            if (here) end--;
                            else stop--;
                        }
                        sats += next;
                        left--;
                    }
                    sats += Prefix(end) - Prefix(start);
                    if (stop > at) sats += second!.Prefix(stop) - second.Prefix(at);
                    if (BtcCanonicalWithdrawal.VSize(inputs) * BtcWithdrawals.SweepFeeRate > sats - BtcCanonicalWithdrawal.DustSats) yield break;
                    yield return (inputs, sats);
                    remaining -= end - start + stop - at;
                    start = end;
                    at = stop;
                }
            }
        }

        private PaymentSums? _payments;
        private bool _paymentsTried;

        internal PaymentSums? PaymentsByKey()
        {
            lock (_shared)
            {
                if (!_paymentsTried) _payments = SumPayments();
                _paymentsTried = true;
                return _payments;
            }
        }

        internal IEnumerable<FixedWithdrawal> Others(PaymentSums sums) => sums.Other.Select(i => _rows[i].Open());

        private PaymentSums? SumPayments()
        {
            var sums = new PaymentSums();
            var known = new Dictionary<string, (string Script, long Sats, int Row)>(StringComparer.Ordinal);
            var shared = new Dictionary<int, List<int>>();
            void Link(int a, int b)
            {
                if (!shared.TryGetValue(a, out var list)) shared[a] = list = new();
                list.Add(b);
            }
            var exits = new HashSet<string>(StringComparer.Ordinal);
            var inputs = new HashSet<string>(StringComparer.Ordinal);
            var other = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < Count; i++)
            {
                if (_rows[i].Summed) continue;
                var row = _rows[i].Open();
                if (row.Pays == null) continue;
                var note = row.Says;
                if (row.IsSweep || note.CoinsKeyScriptHex == null || note.CoinSats?.Count != row.Coins.Count || note.CoinHeights?.Count != row.Coins.Count)
                {
                    sums.Other.Add(i);
                    other.UnionWith(row.NewestCoins);
                    if (row.IsSweep) other.UnionWith(row.Coins);
                    continue;
                }
                // As in CoinsOfFixed the last note of each live coin wins. Only the newest inputs are booked.
                for (var j = 0; j < row.Coins.Count; j++)
                {
                    var input = row.Coins[j];
                    if (known.TryGetValue(input, out var previous) && previous.Row != i)
                    {
                        Link(previous.Row, i);
                        Link(i, previous.Row);
                    }
                    known[input] = (note.CoinsKeyScriptHex, note.CoinSats[j], i);
                }
                inputs.UnionWith(row.NewestCoins);
                if (row.IsBridgeExit) exits.UnionWith(row.NewestCoins);
            }
            // A takeover can share a coin with an earlier payment, which can itself share another.
            // Read just those rows together in their original order, so the last note still wins.
            var separate = new HashSet<int>();
            var pending = new Queue<int>();
            foreach (var input in other)
                if (known.TryGetValue(input, out var note) && separate.Add(note.Row)) pending.Enqueue(note.Row);
            while (pending.TryDequeue(out var row))
                if (shared.TryGetValue(row, out var neighbours))
                    foreach (var next in neighbours)
                        if (separate.Add(next)) pending.Enqueue(next);
            if (separate.Count > 0)
            {
                sums.Other.AddRange(separate);
                sums.Other.Sort();
            }
            inputs.ExceptWith(SweptAmong(inputs));
            foreach (var input in inputs)
            {
                if (string.IsNullOrEmpty(input)) continue;
                if (!known.TryGetValue(input, out var coin)) return null;
                if (separate.Contains(coin.Row)) continue;
                if (!sums.Keys.TryGetValue(coin.Script, out var key)) sums.Keys[coin.Script] = key = new ByKey();
                key.Add(exits.Contains(input), coin.Sats);
            }
            foreach (var key in sums.Keys.Values) key.Finish();
            return sums;
        }
    }
}
