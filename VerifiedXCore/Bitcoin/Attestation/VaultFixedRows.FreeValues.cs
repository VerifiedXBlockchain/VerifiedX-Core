namespace VerifiedXCore.Bitcoin.Attestation
{
    internal sealed partial class VaultFixedRows
    {
        internal sealed partial class ByKey
        {
            // Fixed payments keep one array of sums. Free coins change one or a few at a time.
            // Keep their sums in short runs, so a change copies one run and shifts the totals
            // before the later runs. An earlier reader keeps its own runs and totals.
            private const int RunSize = 128;
            private readonly record struct Run(int Before, long Prior, List<long> Sums)
            {
                internal int End => Before + Sums.Count - 1;
                internal long Total => Prior + Sums[^1];
                internal long Last => Sums[^1] - Sums[^2];
            }
            private List<Run>? _parts;

            // FreeCoinsWorth gives the largest first. Only used before handing out the sums.
            internal void AppendSorted(long sats)
            {
                _parts ??= new();
                if (_parts.Count == 0 || _parts[^1].Sums.Count > RunSize)
                    _parts.Add(new Run(Count, Total, new List<long> { 0 }));
                var sums = _parts[^1].Sums;
                sums.Add(sums[^1] + sats);
            }

            private long Prefix(int count)
            {
                if (_parts == null || count == 0) return _sats[count];
                int low = 0, high = _parts.Count - 1;
                while (low < high)
                {
                    int mid = (low + high) / 2;
                    if (_parts[mid].End < count) low = mid + 1;
                    else high = mid;
                }
                var part = _parts[low];
                return part.Prior + part.Sums[count - part.Before];
            }

            internal ByKey CopyFree() => new() { _parts = _parts == null ? new() : new(_parts) };

            // Only on a private copy. Equal inputs have the same effect at any place in their run.
            internal bool ChangeFree(long change)
            {
                var runs = _parts!;
                var value = Math.Abs(change);
                var add = change > 0;
                if (runs.Count == 0)
                {
                    if (add) AppendSorted(value);
                    return add;
                }
                int at = 0, last = runs.Count - 1;
                while (at < last)
                {
                    var mid = (at + last) / 2;
                    if (runs[mid].Last > value) at = mid + 1;
                    else last = mid;
                }
                var part = runs[at];
                var sums = new List<long>(part.Sums.Count + 1);
                sums.AddRange(part.Sums);
                int i = 1, end = sums.Count;
                while (i < end)
                {
                    int mid = (i + end) / 2;
                    if (sums[mid] - sums[mid - 1] > value) i = mid + 1;
                    else end = mid;
                }
                if (add) sums.Insert(i, sums[i - 1]);
                else
                {
                    if (i == sums.Count || sums[i] - sums[i - 1] != value) return false;
                    sums.RemoveAt(i);
                }
                for (; i < sums.Count; i++) sums[i] += change;
                for (int j = at + 1; j < runs.Count; j++)
                {
                    var later = runs[j];
                    runs[j] = new Run(later.Before + (add ? 1 : -1), later.Prior + change, later.Sums);
                }

                if (sums.Count == 1) runs.RemoveAt(at);
                else
                {
                    runs[at] = part with { Sums = sums };
                    if (sums.Count > 2 * RunSize + 1)
                    {
                        // The second run's sums start at zero again.
                        var rest = sums.GetRange(RunSize, sums.Count - RunSize);
                        for (var j = 0; j < rest.Count; j++) rest[j] -= sums[RunSize];
                        sums.RemoveRange(RunSize + 1, rest.Count - 1);
                        runs.Insert(at + 1, new Run(runs[at].End, runs[at].Total, rest));
                    }
                }
                return true;
            }
        }
    }
}
