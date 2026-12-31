using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// A vault's withdrawals, exit parts and sweeps fixed on coins, as they are at one moment: what <see cref="FixedWithdrawal.OfVault"/>
    /// reads, packed, each row about a fifth of its size as objects. A sweep whose coins are noted on it is asked for nothing of its own: what a
    /// block needs of all of them (their number, their fees, the keys they empty) is summed as they come and go, so a vault of very many costs
    /// their number of steps only where a coin is looked for among theirs. Every other row is opened when asked for. In the order of their
    /// references, whatever order the store gives them in. Never changes once handed out: <see cref="KeptFixedRows"/> changes a copy.
    /// </summary>
    internal sealed partial class VaultFixedRows
    {
        private Row[] _rows;
        private readonly Dictionary<string, int> _sweptKeys;
        private readonly Dictionary<string, string> _shared = new(StringComparer.Ordinal);
        private long _sweepFees, _sweepFeesAtCeiling, _sweptSum;

        /// <summary>Tests only: every sweep is opened, as one whose coins are not noted yet is.</summary>
        internal static bool SumNothingForTests;
        internal static Action? OpenedForTests;

        private VaultFixedRows(Row[] rows, int count, Dictionary<string, int> sweptKeys) => (_rows, Count, _sweptKeys) = (rows, count, sweptKeys);

        public static VaultFixedRows Of(IEnumerable<FixedWithdrawal> rows)
        {
            var sorted = rows.OrderBy(r => r.Ref, StringComparer.Ordinal).ToList();
            var all = new VaultFixedRows(new Row[sorted.Count], 0, new(StringComparer.Ordinal));
            foreach (var row in sorted) all.Insert(all.Count, all.Pack(row));
            return all;
        }

        /// <summary>The same rows, to be changed without changing these.</summary>
        internal VaultFixedRows Copy()
        {
            var copy = new VaultFixedRows((Row[])_rows.Clone(), Count, new(_sweptKeys, StringComparer.Ordinal))
            {
                Transactions = Transactions, CoinsNamed = CoinsNamed, Bytes = Bytes, _sweepFees = _sweepFees, _sweepFeesAtCeiling = _sweepFeesAtCeiling, _sweptSum = _sweptSum,
            };
            foreach (var (text, same) in _shared) copy._shared[text] = same;
            lock (_shared) // somebody may be asking for the payments' sums
            {
                (copy._payments, copy._paymentsTried, copy._index, copy._changed) = (_payments, _paymentsTried, _index, _changed);
                (_index, _changed) = (null, null);
            }
            return copy;
        }

        /// <summary>How many rows are fixed, sweeps among them.</summary>
        public int Count { get; private set; }
        /// <summary>The transactions all of them hold, a row with none counted as one, and the coins those name: what reading them counts in a block's budget.</summary>
        public long Transactions { get; private set; }
        public long CoinsNamed { get; private set; }
        /// <summary>About what the rows take in memory.</summary>
        public long Bytes { get; private set; }

        /// <summary>
        /// What the summed sweeps keep back for their fees: each its newest transaction's, and <paramref name="atCeiling"/> the most a sweep of
        /// its coins can be raised to when that is more (BtcWithdrawals.ReadSweepFeesAhead).
        /// </summary>
        public long SweepFees(bool atCeiling) => atCeiling ? _sweepFeesAtCeiling : _sweepFees;

        /// <summary>The keys the summed sweeps empty.</summary>
        public IReadOnlyCollection<string> SweptKeys => _sweptKeys.Keys;

        /// <summary>One number for all the coins the summed sweeps spend, to compare with that of the coins held for sweeps (BtcAttestStore.TryFreedOfSweeps).</summary>
        internal long SweptSum => _sweptSum;

        /// <summary>Every row that is not a summed sweep.</summary>
        public IEnumerable<FixedWithdrawal> NotSummed()
        {
            for (var i = 0; i < Count; i++)
                if (!_rows[i].Summed) yield return _rows[i].Open();
        }

        /// <summary>Recent payments and exit parts, including parts still due a turn when raises span blocks, lowest rate first.</summary>
        public IEnumerable<FixedWithdrawal> MovingFrom(long from, bool inTurns) =>
            Enumerable.Range(0, Count).Select(i => _rows[i]).Where(r => !r.IsSweep && r.Pays >= 0
                && (r.CountedFrom >= from || inTurns && r.CanRaiseExit)).OrderBy(r => r.Pays).Select(r => r.Open());

        /// <summary>Those of these coins that a summed sweep spends.</summary>
        public HashSet<string> SweptAmong(IEnumerable<string> outpoints)
        {
            var swept = new HashSet<string>(StringComparer.Ordinal);
            if (_sweptKeys.Count == 0) return swept;
            var asked = new Dictionary<PackedCoin, string>();
            foreach (var outpoint in outpoints)
                if (!string.IsNullOrEmpty(outpoint) && PackedCoin.TryPack(outpoint, out var coin)) asked[coin] = outpoint;
            if (asked.Count == 0) return swept;
            for (var i = 0; i < Count; i++)
                if (_rows[i].Summed)
                    foreach (var coin in _rows[i].PackedCoins)
                        if (asked.TryGetValue(coin, out var outpoint)) swept.Add(outpoint);
            return swept;
        }

        internal void EachSweptCoin(Action<PackedCoin> each)
        {
            for (var i = 0; i < Count; i++)
                if (_rows[i].Summed)
                    foreach (var coin in _rows[i].PackedCoins) each(coin);
        }

        /// <summary>The row of this reference; null when it is not among them.</summary>
        public FixedWithdrawal? Find(string? reference) => reference != null && PlaceOf(reference) is >= 0 and var at ? _rows[at].Open() : null;

        /// <summary>All of them, the summed sweeps too (tests, and to compare).</summary>
        internal IEnumerable<FixedWithdrawal> All() => Enumerable.Range(0, Count).Select(i => _rows[i].Open());

        /// <summary>A row as it is now in place of what it was: fixed (<paramref name="now"/>), or no longer among them. Before these are handed out only.</summary>
        internal void Set(string reference, FixedWithdrawal? now)
        {
            var at = PlaceOf(reference);
            var (was, next) = (at >= 0 ? _rows[at] : null, now == null ? null : Pack(now));
            if (_index != null) _changed![reference] = (_changed.TryGetValue(reference, out var earlier) ? earlier.Was : was, next);
            if (_changed?.Count > Count + 1) (_index, _changed) = (null, null); // nobody asked for long: adding all rows up is less than these by now
            _payments = null;
            _paymentsTried = false;
            if (at >= 0) Remove(at);
            if (next != null) Insert(at >= 0 ? at : ~at, next);
        }

        private int PlaceOf(string reference)
        {
            var (from, to) = (0, Count - 1);
            while (from <= to)
            {
                var middle = (from + to) / 2;
                var order = string.CompareOrdinal(_rows[middle].Ref, reference);
                if (order == 0) return middle;
                if (order < 0) from = middle + 1;
                else to = middle - 1;
            }
            return ~from;
        }

        private void Insert(int at, Row row)
        {
            if (Count == _rows.Length) Array.Resize(ref _rows, Math.Max(4, Count + Count / 4));
            Array.Copy(_rows, at, _rows, at + 1, Count - at);
            _rows[at] = row;
            Count++;
            Sum(row, 1);
        }

        private void Remove(int at)
        {
            var row = _rows[at];
            Array.Copy(_rows, at + 1, _rows, at, Count - at - 1);
            _rows[--Count] = null!;
            Sum(row, -1);
        }

        private void Sum(Row row, int sign)
        {
            var opened = row.Open();
            Transactions += sign * Math.Max(1, opened.Says.Transactions);
            CoinsNamed += sign * opened.Says.CoinsNamed;
            Bytes += sign * row.Bytes;
            // Allow for a payment's place in the index and its sums (PaymentIndex), even if each payment has a key of its own.
            if (!row.Summed)
            {
                Bytes += sign * ((opened.IsSweep ? 8L : 224L) + 112L * opened.Coins.Count);
                return;
            }
            _sweepFees += sign * opened.Says.NewestFeeSats;
            _sweepFeesAtCeiling += sign * Math.Max(opened.Says.NewestFeeSats, BtcWithdrawals.SweepFeeAtCeiling(opened.NewestCoins.Count, opened.Says.CoinSats!.Sum()));
            foreach (var coin in row.PackedCoins) _sweptSum = unchecked(_sweptSum + sign * BtcAttestStore.SweptNumber(coin));
            var key = opened.Says.CoinsKeyScriptHex!;
            var left = _sweptKeys.GetValueOrDefault(key) + sign;
            if (left == 0 || left == 1 && sign == 1) Bytes += sign * (96L + 2L * key.Length);
            if (left == 0) _sweptKeys.Remove(key);
            else _sweptKeys[key] = left;
        }

        /// <summary>One string for every row that says the same: the vault, a key, the script sweeps pay.</summary>
        private string? Shared(string? text)
        {
            if (text == null) return null;
            if (_shared.TryGetValue(text, out var same)) return same;
            if (_shared.Count < 1_000) _shared[text] = text;
            return text;
        }

        private Row Pack(FixedWithdrawal row) => new(row, Shared(row.SmartContractUID)!, Shared(row.Says.CoinsKeyScriptHex));

        /// <summary>A coin "txid:output" as its 36 bytes.</summary>
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 4)]
        internal readonly record struct PackedCoin(ulong A, ulong B, ulong C, ulong D, uint Output)
        {
            public const int Size = 36;

            public static bool TryPack(string outpoint, out PackedCoin coin)
            {
                Span<byte> bytes = stackalloc byte[Size];
                var packs = KeptPaymentsCache.TryPackOutpoint(outpoint, bytes);
                coin = packs ? System.Runtime.InteropServices.MemoryMarshal.Read<PackedCoin>(bytes) : default;
                return packs;
            }

            public string Outpoint => KeptPaymentsCache.OutpointOf(System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref System.Runtime.CompilerServices.Unsafe.AsRef(in this), 1)));
        }

        /// <summary>
        /// One row, packed: its coins first when each is of the usual form, then the rest in the order <see cref="Open"/> reads it. What
        /// <see cref="Open"/> gives is what was packed.
        /// </summary>
        internal sealed class Row
        {
            private readonly byte[] _packed;
            private readonly string _vault;
            private readonly string? _key;
            public readonly long Pays = -1;
            public readonly long CountedFrom;
            private readonly int _coins; // packed at the front; -1 when they stand among the rest as they are written
            public readonly bool IsSweep;
            public readonly bool CanRaiseExit;
            public readonly bool IsExit;
            public readonly bool Summed;
            /// <summary>A payment with a transaction that can still confirm and with its coins' figures: in the payments' sums (<see cref="PaymentIndex"/>).</summary>
            public readonly bool Noted;

            public Row(FixedWithdrawal row, string vault, string? key)
            {
                var says = row.Says;
                (_vault, _key, IsSweep, IsExit) = (vault, key, row.IsSweep, row.IsBridgeExit);
                if (says.Pays is { } pays) Pays = pays;
                CanRaiseExit = row.IsBridgeExit && BtcWithdrawals.RuleMayRaise(row);
                CountedFrom = row.IsBridgeExit ? says.NewestAt : says.MovingSince;
                using var bytes = new System.IO.MemoryStream(160);
                using var write = new System.IO.BinaryWriter(bytes);
                Span<byte> one = stackalloc byte[PackedCoin.Size];
                _coins = says.Coins.Count;
                foreach (var coin in says.Coins)
                {
                    if (coin == null || !KeptPaymentsCache.TryPackOutpoint(coin, one)) { _coins = -1; bytes.SetLength(0); break; }
                    write.Write(one);
                }
                if (_coins < 0) Texts(write, says.Coins);
                // A sweep whose coins are all noted and are those of its newest transaction: nothing of it depends on another row or on a coin's.
                Summed = row.IsSweep && Pays >= 0 && _coins >= 0 && key != null && says.NewestCoins == null && says.CoinSats?.Count == _coins && says.CoinHeights?.Count == _coins
                    && says.CoinSats.TrueForAll(s => s > 0) && !SumNothingForTests;
                Noted = !row.IsSweep && Pays >= 0 && key != null && says.CoinSats?.Count == says.Coins.Count && says.CoinHeights?.Count == says.Coins.Count;
                var afterVault = BtcWithdrawals.SweepPrefix + vault + "|";
                if (row.Ref.Length == 65 + vault.Length && row.Ref[64] == '|' && row.Ref.EndsWith(vault, StringComparison.Ordinal) && KeptPaymentsCache.IsHex(row.Ref[..64]))
                {
                    write.Write((byte)1);
                    write.Write(BoundedDecode.Hex(row.Ref[..64], 32));
                }
                else if (row.Ref.StartsWith(afterVault, StringComparison.Ordinal)) { write.Write((byte)2); write.Write(row.Ref[afterVault.Length..]); }
                else { write.Write((byte)0); write.Write(row.Ref); }
                write.Write((ushort)((row.IsBridgeExit ? 1 : 0) | (row.IsSweep ? 2 : 0) | (says.FirstAt != null ? 4 : 0) | (says.NewestCoins != null ? 8 : 0) | (says.NewestIsRelease ? 16 : 0)
                    | (says.LiveRelease ? 32 : 0) | (says.CoinSats != null ? 64 : 0) | (says.CoinHeights != null ? 128 : 0) | (says.Pays != null ? 256 : 0)
                    | (says.RaiseOrder != null ? 512 : 0)));
                Text(write, row.DestinationScriptHex);
                Text(write, says.NewestTxid);
                if (says.NewestCoins != null) Texts(write, says.NewestCoins);
                foreach (var number in new[] { row.PayableSats, row.MinPayoutShareSats, says.Transactions, says.CoinsNamed, says.LivePayments, says.FirstAt ?? 0, says.Pays ?? 0, says.NewestAt,
                    says.NewestFeeSats, says.NewestChangeSats, says.MovingSince, says.Releases }) write.Write7BitEncodedInt64(number);
                foreach (var numbers in new[] { says.CoinSats, says.CoinHeights })
                {
                    if (numbers == null) continue;
                    write.Write7BitEncodedInt(numbers.Count);
                    foreach (var number in numbers) write.Write7BitEncodedInt64(number);
                }
                write.Flush();
                _packed = bytes.ToArray();
            }

            public string Vault => _vault;
            public string? Key => _key;

            /// <summary>The object with its place in the list, and its bytes, each as the runtime holds it.</summary>
            public long Bytes => 72 + 8 + 24 + (_packed.Length + 7 & ~7);

            public ReadOnlySpan<PackedCoin> PackedCoins => _coins <= 0 ? default
                : System.Runtime.InteropServices.MemoryMarshal.Cast<byte, PackedCoin>(_packed.AsSpan(0, _coins * PackedCoin.Size));

            public string Ref
            {
                get
                {
                    using var read = Rest();
                    if (_coins < 0) ReadTexts(read);
                    return RefOf(read);
                }
            }

            /// <summary>What stands behind the coins packed at the front.</summary>
            private System.IO.BinaryReader Rest()
            {
                var front = Math.Max(0, _coins) * PackedCoin.Size;
                return new System.IO.BinaryReader(new System.IO.MemoryStream(_packed, front, _packed.Length - front, writable: false));
            }

            private string RefOf(System.IO.BinaryReader read) => read.ReadByte() switch
            {
                1 => KeptPaymentsCache.Hex(read.ReadBytes(32)) + "|" + _vault,
                2 => BtcWithdrawals.SweepPrefix + _vault + "|" + read.ReadString(),
                _ => read.ReadString(),
            };

            public FixedWithdrawal Open()
            {
                OpenedForTests?.Invoke();
                using var read = Rest();
                var coins = _coins < 0 ? ReadTexts(read) : new List<string>(_coins);
                for (var at = 0; at < _coins * PackedCoin.Size; at += PackedCoin.Size)
                    coins.Add(KeptPaymentsCache.OutpointOf(_packed.AsSpan(at, PackedCoin.Size)));
                var reference = RefOf(read);
                int flags = read.ReadUInt16();
                bool Has(int flag) => (flags & flag) != 0;
                var destination = ReadText(read);
                var txid = ReadText(read);
                var newestCoins = Has(8) ? ReadTexts(read) : null;
                long Next() => read.Read7BitEncodedInt64();
                List<long> Numbers()
                {
                    var numbers = new List<long>(read.Read7BitEncodedInt());
                    for (var i = numbers.Capacity; i > 0; i--) numbers.Add(Next());
                    return numbers;
                }
                var (payable, minPayout) = (Next(), Next());
                var says = new FixedFigures
                {
                    Ref = reference, Transactions = (int)Next(), CoinsNamed = (int)Next(), LivePayments = (int)Next(), FirstAt = Next() is var first && Has(4) ? first : null,
                    Pays = Next() is var pays && Has(256) ? pays : null, NewestAt = Next(), NewestFeeSats = Next(), NewestChangeSats = Next(), MovingSince = Next(), Releases = (int)Next(),
                    Coins = coins, NewestCoins = newestCoins, NewestTxid = txid, NewestIsRelease = Has(16), LiveRelease = Has(32),
                    RaiseOrder = Has(512) ? "" : null, CoinSats = Has(64) ? Numbers() : null, CoinHeights = Has(128) ? Numbers() : null, CoinsKeyScriptHex = _key,
                };
                if (says.RaiseOrder != null) says.RaiseOrder = FixedFigures.RaiseOrderAt(IsSweep, says.NewestAt) + BtcAttestStore.OrderTagOf(reference);
                return new FixedWithdrawal(reference, _vault, Has(1), Has(2), destination!, payable, minPayout, says);
            }

            // A script or an id is lower-case hex: half its characters in bytes. Anything else is kept as it is written.
            private static void Text(System.IO.BinaryWriter write, string? text)
            {
                if (text == null) write.Write((byte)0);
                else if (KeptPaymentsCache.IsHex(text))
                {
                    write.Write((byte)1);
                    write.Write7BitEncodedInt(text.Length / 2);
                    write.Write(BoundedDecode.Hex(text, text.Length / 2));
                }
                else { write.Write((byte)2); write.Write(text); }
            }

            private static string? ReadText(System.IO.BinaryReader read) => read.ReadByte() switch
            {
                0 => null,
                1 => KeptPaymentsCache.Hex(read.ReadBytes(read.Read7BitEncodedInt())),
                _ => read.ReadString(),
            };

            private static void Texts(System.IO.BinaryWriter write, List<string> texts)
            {
                write.Write7BitEncodedInt(texts.Count);
                foreach (var text in texts) Text(write, text);
            }

            private static List<string> ReadTexts(System.IO.BinaryReader read)
            {
                var texts = new List<string>(read.Read7BitEncodedInt());
                for (var i = texts.Capacity; i > 0; i--) texts.Add(ReadText(read)!);
                return texts;
            }
        }
    }
}
