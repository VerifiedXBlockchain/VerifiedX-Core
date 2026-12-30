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

        internal sealed class ByKey
        {
            // Prefix sums of the largest inputs first. Their differences give the individual values too.
            private readonly List<long> _sats = new() { 0 };
            internal bool Exit { get; private set; }
            internal int Count => _sats.Count - 1;
            internal long Total => _sats[^1];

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

            // As in MovableSweeps, each transaction takes the largest remaining inputs. Only the other
            // coins (free or without notes) need sorting. Take a whole range of noted coins at once.
            internal IEnumerable<(int Inputs, long Sats)> Sweeps(List<long>? other)
            {
                other?.Sort();
                int start = 0, left = other?.Count ?? 0;
                while (start < Count || left > 0)
                {
                    var inputs = Math.Min(BtcCanonicalWithdrawal.MaxInputs, Count - start + left);
                    var end = start + Math.Min(inputs, Count - start);
                    long sats = 0;
                    for (var n = 0; n < inputs && left > 0; n++)
                    {
                        var next = other![left - 1];
                        if (end - start == inputs - n)
                        {
                            if (next <= _sats[end] - _sats[end - 1]) break;
                            end--;
                        }
                        sats += next;
                        left--;
                    }
                    sats += _sats[end] - _sats[start];
                    if (BtcCanonicalWithdrawal.VSize(inputs) * BtcWithdrawals.SweepFeeRate > sats - BtcCanonicalWithdrawal.DustSats) yield break;
                    yield return (inputs, sats);
                    start = end;
                }
            }
        }

        private PaymentSums? _payments;

        internal PaymentSums? PaymentsByKey()
        {
            lock (_shared) return _payments ??= SumPayments();
        }

        internal IEnumerable<FixedWithdrawal> Others(PaymentSums sums) => sums.Other.Select(i => _rows[i].Open());

        private PaymentSums? SumPayments()
        {
            var sums = new PaymentSums();
            var known = new Dictionary<string, (string Script, long Sats)>(StringComparer.Ordinal);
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
                    known[row.Coins[j]] = (note.CoinsKeyScriptHex, note.CoinSats[j]);
                inputs.UnionWith(row.NewestCoins);
                if (row.IsBridgeExit) exits.UnionWith(row.NewestCoins);
            }
            // A note shared with a row still to be read has to be considered with it.
            if (other.Overlaps(known.Keys)) return null;
            inputs.ExceptWith(SweptAmong(inputs));
            foreach (var input in inputs)
            {
                if (string.IsNullOrEmpty(input)) continue;
                if (!known.TryGetValue(input, out var coin)) return null;
                if (!sums.Keys.TryGetValue(coin.Script, out var key)) sums.Keys[coin.Script] = key = new ByKey();
                key.Add(exits.Contains(input), coin.Sats);
            }
            foreach (var key in sums.Keys.Values) key.Finish();
            return sums;
        }
    }
}
