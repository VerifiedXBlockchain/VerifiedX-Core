using LiteDB;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// What the figures of a vault ask of its free coins over and over (BtcWithdrawals.ReadSweepFeesAhead), kept in memory: the values of a
    /// key's free coins, and which inputs of its fixed sweeps are free though they should be held. Node-local and time only: each is what a
    /// read of the store gives, under the marks it was read at.
    /// </summary>
    /// <remarks>
    /// Every write of free coins gives their key a new mark in the same transaction, and a mark is never used again. While a vault is kept, so
    /// is each such step: the mark before it and the coins that came or went. What is kept follows the steps to the marks asked for, back to
    /// where the two parted and on from there, so a writer, a reader that does not see its writes yet and a rollback each get their own. With a
    /// step missing the store is read once more. What was asked for last is what is kept: one set for a key, however many ask.
    /// </remarks>
    public static partial class BtcAttestStore
    {
        /// <summary>A free coin that came (above 0) or went (below), by its value. One whose outpoint is not of the usual form is <see cref="NoPoint"/>.</summary>
        internal readonly record struct FreeChange(VaultFixedRows.PackedCoin Point, long Sats);
        private sealed record FreeStep(string? Script, long Mark, long Before, FreeChange[] Changes, long AtVfxHeight)
        {
            public long Bytes => 200 + 48L * Changes.Length;
        }
        private static readonly VaultFixedRows.PackedCoin NoPoint = new(0, 0, 0, 0, uint.MaxValue); // Bitcoin's own for no output

        private const int MostSteps = 8_192, MostChanges = 65_536; // of one vault
        /// <summary>Above this, keys nobody has asked for in <see cref="FreeKeptForBlocks"/> blocks make room. About eight bytes a coin.</summary>
        internal const long KeptFreeMaxBytes = 64L << 20;
        internal static long? KeptFreeMaxBytesForTests;
        private const long FreeKeptForBlocks = 2 * BtcAttestRules.TakeRetryBlocks;
        private static long VfxNow => Globals.LastBlock?.Height ?? 0;

        private sealed class KeptValues
        {
            public long Named, Early, UsedAt;
            public VaultFixedRows.ByKey? Values; // null until it has been read
            public long Bytes => 200 + (Values?.Bytes ?? 0);
        }

        // The inputs of fixed sweeps that have been looked up, each free or not at these marks.
        private sealed class KeptLook
        {
            public Dictionary<string, long> Marks = new(StringComparer.Ordinal); // by script, "" for the coins that name none
            public readonly Dictionary<VaultFixedRows.PackedCoin, (string Script, long Sats)> Free = new();
            public readonly HashSet<VaultFixedRows.PackedCoin> NotFree = new();
            public long UsedAt;
            public long Bytes => 200 + 100L * Marks.Count + 80L * Free.Count + 64L * NotFree.Count;
        }

        private sealed class KeptVault
        {
            private readonly Dictionary<long, FreeStep> _steps = new();
            private readonly Queue<FreeStep> _inOrder = new();
            private int _changes;
            private long _stepBytes;
            public readonly Dictionary<string, KeptValues> Values = new(StringComparer.Ordinal);
            public KeptLook? Looked;
            public long Bytes => 500 + _stepBytes + (Looked?.Bytes ?? 0);

            /// <summary>Only what a kept key can follow. A coin that names no script counts with the vault's first key, whichever that is by then.</summary>
            public bool Follows(string? script) => Looked != null || (Values.Count > 0 && (script == null || Values.ContainsKey(script)));

            public void Add(FreeStep step)
            {
                _steps[step.Mark] = step;
                _inOrder.Enqueue(step);
                _changes += step.Changes.Length;
                _stepBytes += step.Bytes;
                while (_inOrder.Count > MostSteps || _changes > MostChanges || _inOrder.Peek().AtVfxHeight < step.AtVfxHeight - FreeKeptForBlocks)
                {
                    var gone = _inOrder.Dequeue();
                    _steps.Remove(gone.Mark);
                    _changes -= gone.Changes.Length;
                    _stepBytes -= gone.Bytes;
                }
            }

            /// <summary>The steps from one mark of a script to another, those to be undone first. False when one is missing.</summary>
            public bool Path(long from, long to, List<(FreeStep Step, bool Undo)> path)
            {
                var onward = new Stack<FreeStep>();
                while (from != to)
                {
                    if (!_steps.TryGetValue(Math.Max(from, to), out var step)) return false;
                    if (to > from)
                    {
                        onward.Push(step);
                        to = step.Before;
                    }
                    else
                    {
                        path.Add((step, true));
                        from = step.Before;
                    }
                }
                foreach (var step in onward) path.Add((step, false));
                return true;
            }
        }

        private sealed class KeptFree
        {
            private readonly Dictionary<string, KeptVault> _vaults = new(StringComparer.Ordinal);
            private long _bytes;
            private long? _trimmedAt;
            public long Bytes { get { lock (_vaults) return _bytes; } }

            public void Step(string vault, FreeStep step)
            {
                lock (_vaults)
                {
                    if (!_vaults.TryGetValue(vault, out var kept) || !kept.Follows(step.Script)) return;
                    _bytes -= kept.Bytes;
                    kept.Add(step);
                    _bytes += kept.Bytes;
                }
            }

            private KeptVault Of(string vault)
            {
                Trim();
                if (!_vaults.TryGetValue(vault, out var kept))
                {
                    _vaults[vault] = kept = new();
                    _bytes += kept.Bytes;
                }
                return kept;
            }

            /// <summary>The key's values at these marks, when they are kept or a few steps away. From the first time it is asked for its steps are kept.</summary>
            public VaultFixedRows.ByKey? Values(string vault, string script, long named, long early)
            {
                VaultFixedRows.ByKey values;
                var path = new List<(FreeStep Step, bool Undo)>();
                lock (_vaults)
                {
                    var of = Of(vault);
                    if (!of.Values.TryGetValue(script, out var kept))
                    {
                        of.Values[script] = kept = new();
                        _bytes += kept.Bytes;
                    }
                    kept.UsedAt = VfxNow;
                    if (kept.Values == null) return null;
                    if (kept.Named == named && kept.Early == early) return kept.Values;
                    if (!of.Path(kept.Named, named, path) || !of.Path(kept.Early, early, path)) return null;
                    values = kept.Values;
                }
                var changes = path.SelectMany(p => p.Step.Changes.Select(c => p.Undo ? -c.Sats : c.Sats)).ToList();
                Interlocked.Add(ref _freeCoinsVisited, changes.Count);
                if (values.Changed(changes) is not { } next) return null;
                Keep(vault, script, named, early, next);
                return next;
            }

            public void Keep(string vault, string script, long named, long early, VaultFixedRows.ByKey values)
            {
                lock (_vaults)
                {
                    if (!Of(vault).Values.TryGetValue(script, out var kept)) return; // let go since it was asked for
                    _bytes -= kept.Bytes;
                    (kept.Named, kept.Early, kept.Values) = (named, early, values);
                    _bytes += kept.Bytes;
                }
            }

            /// <summary>
            /// Of these inputs the ones that are free at these marks, by script. <paramref name="unknown"/>: those never looked up, or all of them
            /// when a step is missing.
            /// </summary>
            public Dictionary<string, List<long>> Freed(string vault, Dictionary<string, long> marks, Action<Action<VaultFixedRows.PackedCoin>> inputs,
                List<VaultFixedRows.PackedCoin> unknown)
            {
                var freed = new Dictionary<string, List<long>>(StringComparer.Ordinal);
                lock (_vaults)
                {
                    var of = Of(vault);
                    _bytes -= of.Bytes;
                    if (of.Looked == null || !Move(of, of.Looked, marks)) of.Looked = new() { Marks = marks };
                    var looked = of.Looked;
                    looked.UsedAt = VfxNow;
                    var asked = 0;
                    var once = new HashSet<VaultFixedRows.PackedCoin>(); // an input of two sweeps is one coin
                    inputs(coin =>
                    {
                        asked++;
                        if (looked.NotFree.Contains(coin)) return;
                        if (!looked.Free.TryGetValue(coin, out var free)) unknown.Add(coin);
                        else if (!once.Add(coin)) return;
                        else if (freed.TryGetValue(free.Script, out var values)) values.Add(free.Sats);
                        else freed[free.Script] = new() { free.Sats };
                    });
                    if (looked.NotFree.Count > 2 * asked + 1_024)
                    {
                        var still = new HashSet<VaultFixedRows.PackedCoin>();
                        inputs(coin => still.Add(coin));
                        looked.NotFree.IntersectWith(still); // of sweeps that have ended since
                        looked.NotFree.TrimExcess();
                    }
                    _bytes += of.Bytes;
                }
                return freed;
            }

            /// <summary>
            /// Moves the looked-up inputs to other marks. The steps are kept for each script, and a coin can go under one and come under another in the
            /// same write or in many. So what they come to is added up for each coin and script first, and only then do the coins go and come:
            /// neither the order of the scripts nor that of the steps counts. False when a step is missing or what they come to cannot be.
            /// </summary>
            private static bool Move(KeptVault of, KeptLook looked, Dictionary<string, long> marks)
            {
                var sums = new Dictionary<(VaultFixedRows.PackedCoin Coin, string Script), (int Count, long Sats)>();
                foreach (var script in looked.Marks.Keys.Union(marks.Keys, StringComparer.Ordinal))
                {
                    var (from, to) = (looked.Marks.GetValueOrDefault(script), marks.GetValueOrDefault(script));
                    if (from == to) continue;
                    if (to == 0) // no free coin names it
                    {
                        foreach (var (coin, free) in looked.Free)
                            if (free.Script == script) sums[(coin, script)] = (0, 0);
                        continue;
                    }
                    var path = new List<(FreeStep Step, bool Undo)>();
                    if (!of.Path(from, to, path)) return false;
                    foreach (var (step, undo) in path)
                    {
                        Interlocked.Add(ref _freeCoinsVisited, step.Changes.Length);
                        foreach (var (coin, change) in step.Changes)
                        {
                            if (!sums.TryGetValue((coin, script), out var sum))
                            {
                                if (looked.Free.TryGetValue(coin, out var free)) sum = free.Script == script ? (1, free.Sats) : (0, 0);
                                else if (!looked.NotFree.Contains(coin)) continue; // never looked up
                            }
                            var sats = undo ? -change : change;
                            sums[(coin, script)] = (sum.Count + Math.Sign(sats), sum.Sats + sats);
                        }
                    }
                }
                foreach (var ((coin, script), (count, sats)) in sums)
                {
                    if (count is not (0 or 1) || (count == 0) != (sats == 0)) return false;
                    if (count == 0 && looked.Free.TryGetValue(coin, out var free) && free.Script == script)
                    {
                        looked.Free.Remove(coin);
                        looked.NotFree.Add(coin);
                    }
                }
                foreach (var ((coin, script), (count, sats)) in sums)
                {
                    if (count == 0) continue;
                    if (!looked.NotFree.Remove(coin) && looked.Free[coin].Script != script) return false; // free under two at once
                    looked.Free[coin] = (script, sats);
                }
                looked.Marks = marks;
                return true;
            }

            /// <summary>Keeps what was read of these inputs at these marks. False when what is kept cannot follow to them.</summary>
            public bool Looked(string vault, Dictionary<string, long> marks, List<VaultFixedRows.PackedCoin> asked, List<FreeInput> free)
            {
                lock (_vaults)
                {
                    var of = Of(vault);
                    if (of.Looked is not { } looked) return false;
                    _bytes -= of.Bytes;
                    var follows = Move(of, looked, marks);
                    if (follows)
                    {
                        looked.NotFree.UnionWith(asked);
                        foreach (var (coin, script, sats) in free)
                        {
                            looked.NotFree.Remove(coin);
                            looked.Free[coin] = (script, sats);
                        }
                    }
                    else of.Looked = new();
                    _bytes += of.Bytes;
                    return follows;
                }
            }

            // Once a block. A key asked for lately stays whatever it takes: read again for every figure it would cost far more.
            private void Trim()
            {
                var now = VfxNow;
                if (_trimmedAt == now) return;
                _trimmedAt = now;
                var most = KeptFreeMaxBytesForTests ?? KeptFreeMaxBytes;
                if (_bytes <= most) return;
                bool Idle(long usedAt) => usedAt < now - FreeKeptForBlocks || usedAt > now;
                foreach (var (vault, script, kept) in _vaults.SelectMany(v => v.Value.Values.Select(k => (v.Key, k.Key, k.Value)))
                             .Where(k => Idle(k.Value.UsedAt)).OrderBy(k => k.Value.UsedAt).ToList())
                {
                    if (_bytes <= most) break;
                    _vaults[vault].Values.Remove(script);
                    _bytes -= kept.Bytes;
                }
                foreach (var (vault, kept) in _vaults.ToList())
                {
                    if (kept.Looked is { } looked && Idle(looked.UsedAt))
                    {
                        _bytes -= kept.Bytes;
                        kept.Looked = null;
                        _bytes += kept.Bytes;
                    }
                    if (kept.Looked != null || kept.Values.Count > 0) continue;
                    _vaults.Remove(vault);
                    _bytes -= kept.Bytes;
                }
            }
        }

        private static readonly ConditionalWeakTable<LiteDatabase, KeptFree> _keptFree = new();
        internal static long KeptFreeBytesForTests => _keptFree.TryGetValue(Db, out var kept) ? kept.Bytes : 0;

        /// <summary>
        /// Reads at marks that are still the marks once it has read. LiteDB takes a snapshot per collection on first use, and a trade of coins can
        /// leave a key's count and sum as they were, so the marks are read again in a fresh view. Never ends a caller's transaction: what is read
        /// in one is kept only when it is a writer's, whose own marks no other can have moved. <c>Keep</c>: whether these marks hold for it.
        /// </summary>
        private static (T Read, TMarks At, bool Keep) ReadAtMarks<T, TMarks>(LiteDatabase d, Func<TMarks> marks, Func<TMarks, TMarks, bool> same, Func<TMarks, T> read)
        {
            var own = d.BeginTrans();
            try
            {
                var at = marks();
                for (var attempt = 1; ; attempt++)
                {
                    var found = read(at);
                    if (!own) return (found, at, StoreRoom.WritingOnThisThread(d));
                    own = false;
                    if (!d.Commit()) return (found, at, false);
                    own = d.BeginTrans();
                    if (!own) return (found, at, false);
                    var now = marks();
                    if (same(at, now)) return (found, at, true);
                    if (attempt == 3) return (found, at, false); // a busy writer: this read has its answer, and nothing is kept
                    at = now;
                }
            }
            finally { if (own) d.Commit(); }
        }

        /// <summary>
        /// The values of a key's free coins that can be an input, the largest first. <paramref name="row"/>: its totals as <see cref="CoinsByKey"/>
        /// has just read them. While they stand under the marks of what is kept, or a few steps on, the store is not asked at all.
        /// </summary>
        internal static VaultFixedRows.ByKey FreeValues(string vault, KeyCoinRow row, LiteDatabase? db) =>
            FreeValues(vault, row.ScriptHex, row.EarlyMark != 0, db, (row.NamedMark, row.EarlyMark, row.FreeCount, row.FreeSats));

        /// <summary>The same with the totals read here. <paramref name="first"/>: the vault's first key, which has the coins that name none too.</summary>
        internal static VaultFixedRows.ByKey FreeValues(string vault, string script, bool first, LiteDatabase? db,
            (long Named, long Early, long Count, long Sats)? known = null)
        {
            var d = db ?? Db;
            var off = VaultFigureReads.OffForTests;
            var kept = _keptFree.GetValue(d, _ => new());
            VaultFixedRows.ByKey? Kept((long Named, long Early, long Count, long Sats) at) =>
                !off && kept.Values(vault, script, at.Named, at.Early) is { } values && Agrees(values, at) ? values : null;
            static bool Agrees(VaultFixedRows.ByKey values, (long Named, long Early, long Count, long Sats) at) => values.Count == at.Count && values.Total == at.Sats;
            if (known is { } now && Kept(now) is { } same) return same;

            var rows = d.GetCollection<KeyCoinRow>(KeyCoins);
            var fromStore = false;
            var (found, at, keep) = ReadAtMarks(d, () =>
            {
                var named = rows.FindById(KeyCoinId(vault, script));
                var early = first ? rows.FindById(KeyCoinId(vault, null)) : null;
                return (Named: named?.FreeMark ?? 0, Early: early?.FreeMark ?? 0,
                    Count: (named?.FreeCount ?? 0) + (early?.FreeCount ?? 0), Sats: (named?.FreeSats ?? 0) + (early?.FreeSats ?? 0));
            }, (a, b) => a == b, marks =>
            {
                fromStore = false;
                if (Kept(marks) is { } still) return still;
                fromStore = true;
                var values = FreeCoinsFrom(vault, script, first, LeastSweptSats, d).Select(c => c.ValueSats).ToList();
                BtcCanonicalWithdrawal.NoteSweepWalk();
                Interlocked.Add(ref _freeCoinsVisited, values.Count);
                return VaultFixedRows.ByKey.OfFree(values);
            });
            if (fromStore && keep && !off && Agrees(found, at)) kept.Keep(vault, script, at.Named, at.Early, found);
            return found;
        }

        private const long LeastSweptSats = 115L * BtcWithdrawals.SweepFeeRate / 2 + 1; // the first value that WorthItsInput takes at that rate

        /// <summary>A key's free coins that can be an input, each read from the store.</summary>
        internal static List<VaultCoinRow> FreeCoinsForSweep(string vault, string script, bool first, LiteDatabase? db)
        {
            var coins = FreeCoinsWorth(vault, script, first, LeastSweptSats, db);
            BtcCanonicalWithdrawal.NoteSweepWalk();
            Interlocked.Add(ref _freeCoinsVisited, coins.Count);
            return coins;
        }

        // Beside the totals of a vault's keys stands one number for all the coins its sweeps hold: the sum of a number for each, made of its
        // outpoint and of a secret of this process. The fixed sweeps' rows give the same sum of their inputs. While both agree every input is
        // held, so none is free, and no coin is looked at to know it. The totals are built anew at every start, and so is this.
        // The same row says which rows of the vault's keys go with it: each write of them gives it a new mark (KeyList).
        internal sealed class SweptRow
        {
            [BsonId] public string Id { get; set; } = "";
            public long Sum { get; set; }
            public long KeysMark { get; set; }
        }
        private static readonly byte[] SweptSecret = RandomNumberGenerator.GetBytes(32);
        private static string SweptId(string vault) => KeyCoinPart(vault) + "|9"; // past the keys' own rows

        internal static long SweptNumber(in VaultFixedRows.PackedCoin coin) => SweptNumber(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in coin), 1)));
        private static long SweptNumber(string outpoint) =>
            VaultFixedRows.PackedCoin.TryPack(outpoint, out var coin) ? SweptNumber(coin) : SweptNumber(Encoding.UTF8.GetBytes(outpoint));
        private static long SweptNumber(ReadOnlySpan<byte> outpoint)
        {
            Span<byte> hash = stackalloc byte[32];
            Span<byte> both = outpoint.Length <= 128 ? stackalloc byte[SweptSecret.Length + outpoint.Length] : new byte[SweptSecret.Length + outpoint.Length];
            SweptSecret.CopyTo(both);
            outpoint.CopyTo(both[SweptSecret.Length..]);
            SHA256.HashData(both, hash);
            return MemoryMarshal.Read<long>(hash);
        }

        private static bool HeldBySweep(VaultCoinRow coin) => coin.Status == VaultCoinStatus.Pinned
            && (BtcWithdrawals.IsSweepReference(coin.PinnedToRef) || coin.AlsoPinnedTo?.Any(BtcWithdrawals.IsSweepReference) == true);

        /// <summary>
        /// After the rows of a vault's keys, in their transaction: what the coins its sweeps hold come to, and a new mark when rows were written.
        /// <paramref name="written"/>: the scripts of those rows, null for the coins that name none.
        /// </summary>
        private static void MarkVault(LiteDatabase db, string vault, long swept, params string?[] written)
        {
            if (swept == 0 && written.Length == 0) return;
            var rows = db.GetCollection<SweptRow>(KeyCoins);
            var row = rows.FindById(SweptId(vault)) ?? new SweptRow { Id = SweptId(vault) };
            row.Sum = unchecked(row.Sum + swept);
            if (written.Length > 0)
            {
                var before = row.KeysMark;
                row.KeysMark = Interlocked.Increment(ref _nextFreeMark);
                VaultFigureReads.KeyLists?.Note(db, vault, row.KeysMark, before, written);
            }
            if (row.Sum == 0 && row.KeysMark == 0) rows.Delete(row.Id);
            else rows.Upsert(row);
            if (written.Length > 0) VaultMarkedForTests?.Invoke(db, vault);
        }

        /// <summary>An input of a vault's fixed sweeps that is free, though a sweep should hold it: by the script it names, "" for none.</summary>
        private readonly record struct FreeInput(VaultFixedRows.PackedCoin Coin, string Script, long Sats);

        /// <summary>
        /// The free coins among the inputs of a vault's fixed sweeps, their values by the script they name ("" for none). Null when there is none,
        /// which is nearly always and known from two sums. A rewind can leave some, and so do the steps in between while a report is applied: then
        /// each input is looked up once and followed from there. <paramref name="summed"/>: the vault's rows, for the sweeps they sum;
        /// <paramref name="others"/>: the inputs of its other sweeps. False when only a walk of the coins can tell.
        /// </summary>
        internal static bool TryFreedOfSweeps(string vault, VaultFixedRows? summed, IReadOnlyCollection<string> others, List<KeyCoinRow> keys, LiteDatabase? db,
            out Dictionary<string, List<long>>? freed)
        {
            freed = null;
            if (others.Count == 0 && (summed == null || summed.SweptKeys.Count == 0) || keys.All(k => k.FreeCount == 0)) return true;
            var d = db ?? Db;
            var sum = summed?.SweptSum ?? 0;
            foreach (var outpoint in others) sum = unchecked(sum + SweptNumber(outpoint));
            if ((d.GetCollection<SweptRow>(KeyCoins).FindById(SweptId(vault))?.Sum ?? 0) == sum) return true;

            var packed = new List<VaultFixedRows.PackedCoin>(others.Count);
            foreach (var outpoint in others)
            {
                if (!VaultFixedRows.PackedCoin.TryPack(outpoint, out var coin)) return false;
                packed.Add(coin);
            }
            void Inputs(Action<VaultFixedRows.PackedCoin> each)
            {
                summed?.EachSweptCoin(each);
                packed.ForEach(each);
            }
            static Dictionary<string, long> MarksOf(List<KeyCoinRow> rows)
            {
                var marks = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    if (row.NamedMark != 0) marks[row.ScriptHex] = row.NamedMark;
                    if (row.EarlyMark != 0) marks[""] = row.EarlyMark;
                }
                return marks;
            }
            List<FreeInput> Read(IEnumerable<VaultFixedRows.PackedCoin> coins)
            {
                var free = new List<FreeInput>();
                foreach (var coin in CoinsAt(coins.Select(c => c.Outpoint), d).Values)
                    if (coin.Status == VaultCoinStatus.Unspent && coin.SmartContractUID == vault && BtcCanonicalWithdrawal.WorthItsInput(coin.ValueSats, BtcWithdrawals.SweepFeeRate)
                        && VaultFixedRows.PackedCoin.TryPack(coin.Outpoint, out var point)) free.Add(new(point, coin.ScriptHex ?? "", coin.ValueSats));
                return free;
            }

            var kept = _keptFree.GetValue(d, _ => new());
            var wanted = MarksOf(keys);
            for (var attempt = 1; attempt <= 3 && !VaultFigureReads.OffForTests; attempt++)
            {
                var unknown = new List<VaultFixedRows.PackedCoin>();
                freed = kept.Freed(vault, wanted, Inputs, unknown);
                if (unknown.Count == 0) return true;
                var (free, at, keep) = ReadAtMarks(d, () => MarksOf(CoinsByKey(vault, d)),
                    (a, b) => a.Count == b.Count && a.All(m => b.GetValueOrDefault(m.Key) == m.Value), _ => Read(unknown));
                if (!keep) break;
                kept.Looked(vault, at, unknown, free);
                wanted = at;
            }
            var all = new HashSet<VaultFixedRows.PackedCoin>();
            Inputs(coin => all.Add(coin));
            freed = Read(all).GroupBy(f => f.Script, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(f => f.Sats).ToList(), StringComparer.Ordinal);
            return true;
        }
    }
}
