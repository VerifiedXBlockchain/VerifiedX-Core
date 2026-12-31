namespace VerifiedXCore.Bitcoin.Attestation
{
    internal sealed partial class VaultFixedRows
    {
        /// <summary>
        /// What the coins of the payments whose coins are noted come to by key, independent of which keys are moving or can pay an exit today, and what
        /// is to be looked at one by one besides (<see cref="Others"/>). Never changes once handed out.
        /// </summary>
        internal sealed record PaymentSums(Dictionary<string, ByKey> Keys, List<(string Ref, Row? Row, FixedWithdrawal? Part)> Other);

        internal sealed partial class ByKey
        {
            /// <summary>An exit part spends one of these coins.</summary>
            internal bool Exit { get; private init; }
            internal int Count => _parts.Length == 0 ? 0 : _parts[^1].End;
            internal long Total => _parts.Length == 0 ? 0 : _parts[^1].Total;

            internal ByKey With(bool exit) => exit == Exit ? this : new ByKey { _parts = _parts, Exit = exit };

            /// <summary>The value of the i-th largest, from 1.</summary>
            internal long Value(int i) => Prefix(i) - Prefix(i - 1);

            /// <summary>All of them (tests, and to compare).</summary>
            internal IEnumerable<long> Values() => Enumerable.Range(1, Count).Select(Value);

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
        private PaymentIndex? _index;
        /// <summary>The rows written since the index was last in step, by reference: what each was then, and is now.</summary>
        private Dictionary<string, (Row? Was, Row? Now)>? _changed;
        internal int ChangesNotedForTests => _changed?.Count ?? 0;

        /// <summary>
        /// The payments' sums. The first time they are added up from all rows; after that only by the rows written since. Null when a payment spends a
        /// coin it does not hold, which no writer of these rows leaves: then every row is to be looked at.
        /// </summary>
        internal PaymentSums? PaymentsByKey()
        {
            lock (_shared)
            {
                if (_paymentsTried) return _payments;
                var (index, changed) = (_index, _changed);
                (_index, _changed) = (null, null); // should this be cut off on the way, they are added up from the rows again
                if (index == null || !index.Step(this, changed!.Values))
                {
                    index = new PaymentIndex();
                    if (!index.Step(this, _rows.Take(Count).Select(row => ((Row?)null, (Row?)row)).ToList())) index = null;
                }
                (_index, _changed, _payments, _paymentsTried) = (index, new(StringComparer.Ordinal), index?.Sums, true);
                return _payments;
            }
        }

        /// <summary>The rows that are not in the sums, and of the payments that are, the coins such a row names too. In the order of their references.</summary>
        internal IEnumerable<FixedWithdrawal> Others(PaymentSums sums) => sums.Other.Select(other => other.Part ?? other.Row!.Open());

        /// <summary>
        /// The sums with what it takes to change them by the rows that change: who holds each coin of a noted payment. It has one owner at a time, and
        /// moves on to the copy that is changed (<see cref="Copy"/>); what it gave stays with whoever has it.
        /// </summary>
        /// <remarks>
        /// A coin counts once, whichever payments hold it, by the last note of it in the order of the references, and for an exit when an exit part's
        /// newest transaction spends it. It counts while a newest transaction of a payment spends it and no summed sweep does. A coin that a row
        /// without sums names too (a payment whose coins are not noted, a sweep that is not summed) is looked at together with that row. That is
        /// these coins alone, not all of the payments that hold them: payments can be tied to each other by shared coins, all of a vault's.
        /// </remarks>
        private sealed class PaymentIndex
        {
            /// <summary>A payment that holds a coin: the coin's place in its note, -1 when it only spends it, and whether its newest transaction spends it.</summary>
            private readonly record struct Holder(Row Row, int At, bool Newest);
            private readonly record struct Apart(Row Row, int At, string Outpoint, long Sats, long MadeAt, bool Newest, bool Exit);

            private readonly Dictionary<PackedCoin, Holder> _held = new();
            private readonly Dictionary<PackedCoin, List<Holder>> _alsoHeld = new(); // the others, where there are more
            private readonly Dictionary<PackedCoin, int> _swept = new();             // of the held ones: how many summed sweeps spend it
            private readonly Dictionary<string, Row> _unsummed = new(StringComparer.Ordinal);
            private readonly Dictionary<PackedCoin, int> _named = new();             // how many of those name it
            private readonly Dictionary<PackedCoin, Apart> _apart = new();           // the held ones among them
            private readonly Dictionary<string, (int Coins, int Exits)> _ofKey = new(StringComparer.Ordinal);
            private Dictionary<string, ByKey> _keys = new(StringComparer.Ordinal);
            private List<(string Ref, Row? Row, FixedWithdrawal? Part)> _others = new();
            private int _unknown; // spent by a payment, and noted by none that holds it

            internal PaymentSums? Sums => _unknown == 0 ? new PaymentSums(_keys, _others) : null;

            /// <summary>Takes these rows' changes over. False when they do not fit what is kept: this is not to be used any more then.</summary>
            internal bool Step(VaultFixedRows rows, IReadOnlyCollection<(Row? Was, Row? Now)> changes)
            {
                var opened = new Dictionary<Row, Opened>();
                Opened Read(Row row) => opened.TryGetValue(row, out var read) ? read : opened[row] = new Opened(row);
                var touched = new HashSet<PackedCoin>();
                foreach (var (was, now) in changes)
                    foreach (var row in new[] { was, now })
                    {
                        if (row == null || row.Pays < 0) continue;
                        if (!row.Summed) foreach (var coin in Read(row).Coins) touched.Add(coin.Coin);
                        else if (_held.Count > 0) foreach (var coin in row.PackedCoins) if (_held.ContainsKey(coin)) touched.Add(coin);
                    }

                // What these coins come to goes, the rows change, and what they come to then is put in its place.
                var values = new Dictionary<string, List<long>>(StringComparer.Ordinal);
                var othersChange = false;
                foreach (var coin in touched) Count(coin, -1);
                foreach (var (was, now) in changes)
                {
                    Sweep(was, -1);
                    Sweep(now, 1);
                }
                foreach (var (was, _) in changes)
                {
                    if (was == null || was.Pays < 0 || was.Summed) continue;
                    if (!was.Noted) { othersChange |= _unsummed.Remove(was.Ref); foreach (var coin in Read(was).Coins) Add(_named, coin.Coin, -1); }
                    else foreach (var coin in Read(was).Coins) Leave(was, coin.Coin);
                }
                var first = new HashSet<PackedCoin>();
                foreach (var (_, now) in changes)
                {
                    if (now == null || now.Pays < 0 || now.Summed) continue;
                    if (!now.Noted) { (_unsummed[now.Ref], othersChange) = (now, true); foreach (var coin in Read(now).Coins) Add(_named, coin.Coin, 1); }
                    else foreach (var (coin, at, newest) in Read(now).Coins) if (Hold(coin, new Holder(now, at, newest))) first.Add(coin);
                }
                // The sweeps were there before the payment, or came with it.
                if (first.Count > 0 && rows._sweptKeys.Count > 0) rows.EachSweptCoin(coin => { if (first.Contains(coin)) Add(_swept, coin, 1); });
                foreach (var coin in touched) Count(coin, 1);

                if (values.Count > 0)
                {
                    var keys = new Dictionary<string, ByKey>(_keys, StringComparer.Ordinal);
                    foreach (var (key, changed) in values)
                    {
                        var (coins, exits) = _ofKey[key];
                        if (coins == 0) { _ofKey.Remove(key); keys.Remove(key); continue; }
                        if ((keys.GetValueOrDefault(key) ?? new ByKey()).Changed(changed) is not { } sums) return false;
                        keys[key] = sums.With(exits > 0);
                    }
                    _keys = keys;
                }
                if (othersChange)
                    _others = _apart.Values.OrderBy(coin => coin.At).GroupBy(coin => (coin.Row, coin.Newest, coin.Exit)).OrderBy(some => some.Key.Newest).ThenBy(some => some.Key.Exit)
                        .Select(some => (some.Key.Row.Ref, (Row?)null, (FixedWithdrawal?)PartOf(some.Key.Row, some.Key.Newest, some.Key.Exit, some.ToList())))
                        .Concat(_unsummed.Select(row => (row.Key, (Row?)row.Value, (FixedWithdrawal?)null))).OrderBy(other => other.Item1, StringComparer.Ordinal).ToList();
                return true;

                void Count(PackedCoin coin, int sign)
                {
                    if (coin == NoCoin || !_held.TryGetValue(coin, out var holder)) return;
                    var (note, newest, exit) = (holder.At >= 0 ? holder : (Holder?)null, holder.Newest, holder.Newest && holder.Row.IsExit);
                    if (_alsoHeld.TryGetValue(coin, out var more))
                        foreach (var other in more)
                        {
                            newest |= other.Newest;
                            exit |= other.Newest && other.Row.IsExit;
                            if (other.At >= 0 && (note == null || string.CompareOrdinal(other.Row.Ref, note.Value.Row.Ref) > 0)) note = other;
                        }
                    var counts = newest && !_swept.ContainsKey(coin);
                    if (note is not { } last)
                    {
                        if (counts) _unknown += sign;
                        return;
                    }
                    if (_named.ContainsKey(coin))
                    {
                        othersChange = true;
                        if (sign < 0) _apart.Remove(coin);
                        else _apart[coin] = new Apart(last.Row, last.At, Read(last.Row).Outpoint(last.At), Read(last.Row).Sats[last.At], Read(last.Row).MadeAt[last.At], newest, exit);
                        return;
                    }
                    if (!counts) return;
                    var key = last.Row.Key!;
                    var (coins, exits) = _ofKey.GetValueOrDefault(key);
                    _ofKey[key] = (coins + sign, exits + (exit ? sign : 0));
                    if (!values.TryGetValue(key, out var changed)) values[key] = changed = new List<long>();
                    var sats = Read(last.Row).Sats[last.At];
                    if (BtcCanonicalWithdrawal.WorthItsInput(sats, BtcWithdrawals.SweepFeeRate)) changed.Add(sign * sats);
                }

                void Sweep(Row? row, int sign)
                {
                    if (row is { Summed: true } && _held.Count > 0)
                        foreach (var coin in row.PackedCoins)
                            if (_held.ContainsKey(coin)) Add(_swept, coin, sign);
                }
            }

            private static void Add(Dictionary<PackedCoin, int> counts, PackedCoin coin, int sign)
            {
                var count = counts.GetValueOrDefault(coin) + sign;
                if (count == 0) counts.Remove(coin);
                else counts[coin] = count;
            }

            /// <summary>True when nobody held the coin.</summary>
            private bool Hold(PackedCoin coin, Holder holder)
            {
                if (_held.TryAdd(coin, holder)) return true;
                if (!_alsoHeld.TryGetValue(coin, out var more)) _alsoHeld[coin] = more = new List<Holder>(1);
                more.Add(holder);
                return false;
            }

            private void Leave(Row row, PackedCoin coin)
            {
                if (!_alsoHeld.TryGetValue(coin, out var more))
                {
                    _held.Remove(coin);
                    _swept.Remove(coin);
                    return;
                }
                if (_held[coin].Row == row)
                {
                    _held[coin] = more[^1];
                    more.RemoveAt(more.Count - 1);
                }
                else more.RemoveAt(more.FindIndex(holder => holder.Row == row));
                if (more.Count == 0) _alsoHeld.Remove(coin);
            }

            /// <summary>These coins of a payment as a row of their own.</summary>
            private static FixedWithdrawal PartOf(Row row, bool newest, bool exit, List<Apart> coins) => new(row.Ref, row.Vault, exit, false, "", 0, 0, new FixedFigures
            {
                Ref = row.Ref, Pays = row.Pays, Coins = coins.ConvertAll(coin => coin.Outpoint), NewestCoins = newest ? null : new(),
                CoinSats = coins.ConvertAll(coin => coin.Sats), CoinHeights = coins.ConvertAll(coin => coin.MadeAt), CoinsKeyScriptHex = row.Key,
            });

            /// <summary>What is needed of a row that is not a summed sweep, read once a step.</summary>
            private sealed class Opened
            {
                /// <summary>Each coin once: of a noted payment those it holds and those its newest transaction spends, of any other row those looked for by it.</summary>
                internal readonly List<(PackedCoin Coin, int At, bool Newest)> Coins = new();
                internal readonly List<long> Sats = new(), MadeAt = new();
                private readonly Row _row;
                private readonly List<string>? _texts;

                internal Opened(Row row)
                {
                    var open = row.Open();
                    _row = row;
                    if (!row.Noted)
                    {
                        foreach (var coin in (row.IsSweep ? open.NewestCoins.Concat(open.Coins) : open.NewestCoins).Select(NumberOf).Distinct()) Coins.Add((coin, -1, true));
                        return;
                    }
                    (Sats, MadeAt) = (open.Says.CoinSats!, open.Says.CoinHeights!);
                    var packed = row.PackedCoins;
                    if (packed.Length == 0) _texts = open.Coins;
                    var spent = open.Says.NewestCoins?.Select(NumberOf).ToHashSet();
                    var seen = new HashSet<PackedCoin>();
                    for (var at = open.Coins.Count - 1; at >= 0; at--) // the last note of a coin is its note
                    {
                        var coin = packed.Length == 0 ? NumberOf(open.Coins[at]) : packed[at];
                        if (seen.Add(coin)) Coins.Add((coin, at, spent == null || spent.Contains(coin)));
                    }
                    if (spent != null) foreach (var coin in spent) if (seen.Add(coin)) Coins.Add((coin, -1, true));
                }

                internal string Outpoint(int at) => _texts != null ? _texts[at] : _row.PackedCoins[at].Outpoint;
            }

            private static readonly PackedCoin NoCoin = NumberOf("");

            /// <summary>The coin's 36 bytes; one not written in the usual form by the hash of its text.</summary>
            private static PackedCoin NumberOf(string? outpoint)
            {
                if (!string.IsNullOrEmpty(outpoint) && PackedCoin.TryPack(outpoint, out var coin)) return coin;
                Span<byte> bytes = stackalloc byte[PackedCoin.Size];
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(outpoint ?? ""), bytes);
                bytes[32..].Fill(0xFF);
                return System.Runtime.InteropServices.MemoryMarshal.Read<PackedCoin>(bytes);
            }
        }
    }
}
