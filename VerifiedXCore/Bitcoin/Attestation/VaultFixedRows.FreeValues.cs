namespace VerifiedXCore.Bitcoin.Attestation
{
    internal sealed partial class VaultFixedRows
    {
        internal sealed partial class ByKey
        {
            // Fixed payments keep one list of sums. A key's free coins change one or a few at a time, so their sums stand in
            // short runs, each in an array of its own size: a change makes anew the runs it touches and shares the others with
            // the sums before it. About eight bytes a coin; which coins they are is not kept.
            private const int RunSize = 256;
            private readonly record struct Run(int Before, long Prior, long[] Sums)
            {
                internal int End => Before + Sums.Length - 1;
                internal long Total => Prior + Sums[^1];
                internal long Last => Sums[^1] - Sums[^2];
            }
            private Run[]? _parts;

            /// <summary>The sums of these free coins' values, in whatever order they come.</summary>
            internal static ByKey OfFree(List<long> sats)
            {
                sats.Sort((a, b) => b.CompareTo(a));
                var runs = new Runs(sats.Count / RunSize + 1);
                runs.Add(sats);
                return runs.Done();
            }

            /// <summary>About what they take in memory.</summary>
            internal long Bytes => 160 + (_parts?.Sum(run => 24L + 24 + 8 * run.Sums.Length) ?? 0);

            private long Prefix(int count)
            {
                if (_parts == null || count == 0) return _sats[count];
                int low = 0, high = _parts.Length - 1;
                while (low < high)
                {
                    int mid = (low + high) / 2;
                    if (_parts[mid].End < count) low = mid + 1;
                    else high = mid;
                }
                var part = _parts[low];
                return part.Prior + part.Sums[count - part.Before];
            }

            /// <summary>
            /// The sums once these values have come (above 0) and gone (below), all in one pass over the runs; null when one is to go that
            /// is not there. These stay as they are for whoever reads them.
            /// </summary>
            internal ByKey? Changed(List<long> changes)
            {
                changes.Sort((a, b) => Math.Abs(b).CompareTo(Math.Abs(a)));
                var net = new List<(long Value, int Count)>();
                foreach (var change in changes)
                {
                    var value = Math.Abs(change);
                    if (net.Count == 0 || net[^1].Value != value) net.Add((value, 0));
                    net[^1] = (value, net[^1].Count + Math.Sign(change));
                }
                net.RemoveAll(n => n.Count == 0);
                if (net.Count == 0) return this;

                var before = _parts ?? Array.Empty<Run>();
                var runs = new Runs(before.Length + net.Count / RunSize + 2);
                var at = 0;
                for (var i = 0; i < before.Length; i++)
                {
                    // A value belongs to the first run that goes down to it, the smallest ones to the last.
                    var (sums, isLast, low) = (before[i].Sums, i == before.Length - 1, before[i].Last);
                    if (at == net.Count || (!isLast && net[at].Value < low))
                    {
                        runs.Add(sums);
                        continue;
                    }
                    var values = new List<long>(sums.Length + 8);
                    var next = 1;
                    long Next() => sums[next] - sums[next - 1];
                    for (; at < net.Count && (isLast || net[at].Value >= low); at++)
                    {
                        var (value, count) = net[at];
                        while (next < sums.Length && Next() > value) { values.Add(Next()); next++; }
                        for (; count > 0; count--) values.Add(value);
                        for (; count < 0 && next < sums.Length && Next() == value; count++) next++;
                        if (count == 0) continue;
                        if (isLast || value != low) return null;
                        net[at] = (value, count);   // equal values can go on in the next run
                        break;
                    }
                    for (; next < sums.Length; next++) values.Add(Next());
                    runs.Add(values);
                }
                if (at < net.Count)
                {
                    // Only where there was no run.
                    if (net.Exists(n => n.Count < 0)) return null;
                    runs.Add(net.SelectMany(n => Enumerable.Repeat(n.Value, n.Count)).ToList());
                }
                return runs.Done();
            }

            // Puts runs one after another, each with what stands before it. Two that have become short are joined,
            // so their number follows the coins there are now.
            private sealed class Runs
            {
                private readonly List<Run> _runs;
                public Runs(int about) => _runs = new List<Run>(about);

                public void Add(long[] sums) => _runs.Add(_runs.Count == 0 ? new Run(0, 0, sums) : new Run(_runs[^1].End, _runs[^1].Total, sums));

                public void Add(List<long> values)
                {
                    if (values.Count == 0) return;
                    if (_runs.Count > 0 && _runs[^1].Sums.Length - 1 + values.Count <= RunSize)
                    {
                        var last = _runs[^1].Sums;
                        values.InsertRange(0, Enumerable.Range(1, last.Length - 1).Select(i => last[i] - last[i - 1]));
                        _runs.RemoveAt(_runs.Count - 1);
                    }
                    var parts = values.Count <= 2 * RunSize ? 1 : (values.Count + RunSize - 1) / RunSize;
                    for (int part = 0, from = 0; part < parts; part++)
                    {
                        var to = (int)((long)values.Count * (part + 1) / parts);
                        var sums = new long[to - from + 1];
                        for (var i = 1; i < sums.Length; i++) sums[i] = sums[i - 1] + values[from + i - 1];
                        Add(sums);
                        from = to;
                    }
                }

                public ByKey Done() => new() { _parts = _runs.ToArray() };
            }
        }
    }
}
