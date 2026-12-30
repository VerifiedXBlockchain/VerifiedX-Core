using LiteDB;
using System.Collections.Immutable;
using System.Text;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcAttestStore
    {
        // Derived from the live coins and keys. Never copied to a slot or included in the state commitment.
        internal const string KeyCoins = "btc_key_coins";

        internal sealed class KeyCoinRow
        {
            [BsonId] public string Id { get; set; } = "";
            public string Vault { get; set; } = "";
            public string? SweepOrder { get; set; }
            public string KeyLookup { get; set; } = "";
            public string ScriptHex { get; set; } = "";
            public int Generation { get; set; }
            public bool Sibling { get; set; }
            public bool Retired { get; set; }
            public bool Stranded { get; set; }
            public bool Due { get; set; }
            public long FreeCount { get; set; }
            public long FreeMark { get; set; }
            internal bool FreeChanged;
            internal List<FreeChange>? Changes;
            public long FreeSats { get; set; }
            public long HeldCount { get; set; }

            internal void SetKey(VaultDepositScriptRow key)
            {
                ScriptHex = key.ScriptHex;
                Generation = key.Generation;
                Sibling = key.SiblingOfScriptHex != null;
                Retired = key.RetiredAtVfxHeight > 0;
                Stranded = key.StrandedSinceVfxHeight > 0;
                Due = key.RekeyDueSinceVfxHeight > 0;
                SweepOrder = Retired && !Stranded && Vault == key.SmartContractUID
                    ? KeyCoinPart(Vault) + "G" + D19(Generation) + (Sibling ? "0" : "1") + KeyCoinPart(ScriptHex)
                    : null;
            }

            internal void Add(KeyCoinRow other)
            {
                FreeCount += other.FreeCount;
                FreeSats += other.FreeSats;
                HeldCount += other.HeldCount;
            }
        }

        // The spelling of the vault and script matters to the free coin ranges. Keep the components
        // distinct even on a case-insensitive store. Limit the byte length of either part of a store key.
        private static string KeyCoinPart(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return bytes.Length <= 200 ? Convert.ToHexString(bytes) : "Z" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        }

        private static string KeyCoinId(string vault, string? script) =>
            KeyCoinPart(vault) + "|" + (script == null ? "0" : "1" + KeyCoinPart(script));

        // A key write covers every spelling the store considers equal. This secondary
        // lookup never orders the coins or the keys of a vault.
        private static string KeyLookup(LiteDatabase db, string vault, string? script) =>
            HeightPrefix(db, vault) + (script == null ? "0" : "1" + KeyCoinPart(script));

        private static void CountKeyCoin(Dictionary<(string Vault, string? Script), KeyCoinRow> changes, VaultCoinRow? coin, int sign, bool keepChanges = true)
        {
            if (coin == null || string.IsNullOrEmpty(coin.SmartContractUID)) return;
            static bool Payment(string? r) => !string.IsNullOrEmpty(r) && !BtcWithdrawals.IsSweepReference(r);
            var free = coin.Status == VaultCoinStatus.Unspent && BtcCanonicalWithdrawal.WorthItsInput(coin.ValueSats, BtcWithdrawals.SweepFeeRate);
            var held = coin.Status == VaultCoinStatus.Pinned && (Payment(coin.PinnedToRef) || coin.AlsoPinnedTo?.Any(Payment) == true);
            if (!free && !held) return;
            var at = (coin.SmartContractUID, coin.ScriptHex);
            if (!changes.TryGetValue(at, out var row)) changes[at] = row = new KeyCoinRow();
            if (free)
            {
                row.FreeChanged = true; // two coins can trade places without changing either total
                if (keepChanges && (row.Changes ??= new(1)).Count <= MostChanges)
                    row.Changes.Add(new FreeChange(coin.Outpoint, sign * coin.ValueSats, coin.CreatedInHeight));
                row.FreeCount += sign;
                row.FreeSats += sign * coin.ValueSats;
            }
            if (held) row.HeldCount += sign;
        }

        // A coin without a script follows the vault's first key, which can change when a sibling
        // arrives. Keep its subtotal apart and combine it with that key only when reading.
        private static void ApplyKeyCoins(LiteDatabase db, Dictionary<(string Vault, string? Script), KeyCoinRow> changes, VaultDepositScriptRow? depositKey = null)
        {
            var rows = db.GetCollection<KeyCoinRow>(KeyCoins);
            foreach (var ((vault, script), delta) in changes)
            {
                if (!delta.FreeChanged && delta.HeldCount == 0) continue;
                var id = KeyCoinId(vault, script);
                var row = rows.FindById(id);
                if (row == null)
                {
                    row = new KeyCoinRow { Id = id, Vault = vault, KeyLookup = KeyLookup(db, vault, script) };
                    var key = script == null ? FirstScriptRowForVault(vault, db)
                        : depositKey?.ScriptHex == script && depositKey.SmartContractUID == vault ? depositKey
                        : ScriptRow(script, db);
                    if (key != null && (script == null || key.ScriptHex == script) && db.Collation.Compare(vault, key.SmartContractUID) == 0)
                        row.SetKey(key);
                }
                row.Add(delta);
                if (delta.FreeChanged)
                {
                    var before = row.FreeMark;
                    row.FreeMark = Interlocked.Increment(ref _nextFreeMark);
                    if (delta.Changes is { Count: <= MostChanges } batch && _freeSets.TryGetValue(db, out var history))
                        history.Steps.Set(row.FreeMark, new FreeStep(before, batch));
                }
                if (row.FreeCount < 0 || row.FreeSats < 0 || row.HeldCount < 0 || (row.FreeCount == 0 && row.FreeSats != 0))
                    throw new InvalidOperationException("The stored coin count of a vault key disagrees with its coins.");
                if (row.FreeCount == 0 && row.HeldCount == 0) rows.Delete(id);
                else rows.Upsert(row);
            }
        }

        // KeyCoins is rebuilt on open. The mark changes in the coin's transaction, including a
        // pin or release, so a reader beside a writer and a rollback both see their own set.
        private static long _nextFreeMark;
        private static long _freeCoinsVisited;
        internal static long FreeCoinsVisitedForTests => Interlocked.Read(ref _freeCoinsVisited);

        // A mark belongs to just one write. A batch can free several inputs together. Keep
        // only the changes needed for pricing, never a reference to a writer's mutable coin.
        internal readonly record struct FreeChange(string Point, long Change, long Height);
        internal sealed record FreeStep(long Before, List<FreeChange> Changes);
        private const int MostChanges = 1_024;

        internal sealed class FreeSet
        {
            private readonly ImmutableDictionary<VaultFixedRows.PackedCoin, VaultCoinRow> _coins;
            private readonly ImmutableDictionary<string, VaultCoinRow> _other;
            private volatile WeakReference<VaultFixedRows>? _disjoint;
            internal readonly VaultFixedRows.ByKey Values;
            internal int Count => Values.Count;

            internal FreeSet(IReadOnlyList<VaultCoinRow> coins)
            {
                var packed = ImmutableDictionary.CreateBuilder<VaultFixedRows.PackedCoin, VaultCoinRow>();
                var other = ImmutableDictionary.CreateBuilder<string, VaultCoinRow>(StringComparer.Ordinal);
                Values = new();
                BtcCanonicalWithdrawal.NoteSweepWalk();
                Interlocked.Add(ref _freeCoinsVisited, coins.Count);
                foreach (var coin in coins)
                {
                    Values.AppendSorted(coin.ValueSats);
                    if (VaultFixedRows.PackedCoin.TryPack(coin.Outpoint, out var point)) packed.Add(point, coin);
                    else other.Add(coin.Outpoint, coin);
                }
                _coins = packed.ToImmutable();
                _other = other.ToImmutable();
            }

            // A change shares untouched paths in the outpoint maps and untouched runs of sums.
            internal FreeSet? Changed(string vault, Stack<(string? Script, FreeStep Step)> steps)
            {
                var values = Values.CopyFree();
                var packed = _coins.ToBuilder();
                var other = _other.ToBuilder();
                foreach (var (script, step) in steps)
                {
                    Interlocked.Add(ref _freeCoinsVisited, step.Changes.Count);
                    foreach (var (point, change, height) in step.Changes)
                    {
                        bool packs = VaultFixedRows.PackedCoin.TryPack(point, out var id);
                        if (change < 0)
                        {
                            if (!(packs ? packed.Remove(id) : other.Remove(point))) return null;
                        }
                        else
                        {
                            var coin = new VaultCoinRow { Outpoint = point, SmartContractUID = vault, ScriptHex = script,
                                ValueSats = change, CreatedInHeight = height, Status = VaultCoinStatus.Unspent, FreeOf = vault };
                            if (packs ? packed.ContainsKey(id) : other.ContainsKey(point)) return null;
                            if (packs) packed.Add(id, coin);
                            else other.Add(point, coin);
                        }
                        if (!values.ChangeFree(change)) return null;
                    }
                }
                return new FreeSet(packed.ToImmutable(), other.ToImmutable(), values);
            }

            private FreeSet(ImmutableDictionary<VaultFixedRows.PackedCoin, VaultCoinRow> coins,
                ImmutableDictionary<string, VaultCoinRow> other, VaultFixedRows.ByKey values) =>
                (_coins, _other, Values) = (coins, other, values);

            // Only the plain walk, e.g. for an input of a sweep freed by a rewind.
            internal IReadOnlyList<VaultCoinRow> Coins
            {
                get
                {
                    Interlocked.Add(ref _freeCoinsVisited, Count);
                    return _coins.Values.Concat(_other.Values).OrderByDescending(c => c.ValueSats)
                        .ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
                }
            }

            internal bool Overlaps(HashSet<string> fixedFor, VaultFixedRows? rows)
            {
                foreach (var point in fixedFor)
                    if (VaultFixedRows.PackedCoin.TryPack(point, out var packed) ? _coins.ContainsKey(packed) : _other.ContainsKey(point)) return true;
                // Both sets are immutable once handed out. Check the summed sweeps just once
                // for this pair, without keeping the fixed rows alive after the next write.
                if (rows == null || rows.SweptKeys.Count == 0) return false;
                if (_disjoint?.TryGetTarget(out var prior) == true && ReferenceEquals(prior, rows)) return false;
                if (rows.SweepsAny(_coins.ContainsKey)) return true;
                _disjoint = new(rows);
                return false;
            }
        }

        private sealed class FreeHistory
        {
            internal readonly TwoGenerationCache<long, FreeStep> Steps = new(4_096, 8_192, step => step.Changes.Count);
            internal readonly TwoGenerationCache<(string Vault, string Script, bool First, long Named, long Early), FreeSet>
                Sets = new(4_096, 262_144, entry => Math.Min(entry.Count, 262_144));

            // Trace the two marks backwards in write order. A rollback restores the old marks.
            // A missing link, a rebuild or too many changes means reading the current set afresh.
            internal FreeSet? Find(string vault, string script, bool first, long named, long early)
            {
                Stack<(string? Script, FreeStep Step)>? steps = null;
                int left = MostChanges;
                while (true)
                {
                    if (Sets.TryGet((vault, script, first, named, early), out var set))
                        return steps == null ? set : set.Changed(vault, steps);
                    if (!Steps.TryGet(Math.Max(named, early), out var step) || step.Changes.Count > left) return null;
                    left -= step.Changes.Count;
                    (steps ??= new()).Push((named > early ? script : null, step));
                    if (named > early) named = step.Before;
                    else early = step.Before;
                }
            }
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, FreeHistory> _freeSets = new();

        internal static FreeSet FreeForSweep(string vault, string script, bool first, LiteDatabase? db)
        {
            var d = db ?? Db;
            var history = _freeSets.GetValue(d, _ => new());
            var rows = d.GetCollection<KeyCoinRow>(KeyCoins);
            (long Named, long Early, long Count, long Sats) Marks()
            {
                var named = rows.FindById(KeyCoinId(vault, script));
                var early = first ? rows.FindById(KeyCoinId(vault, null)) : null;
                return (named?.FreeMark ?? 0, early?.FreeMark ?? 0,
                    (named?.FreeCount ?? 0) + (early?.FreeCount ?? 0), (named?.FreeSats ?? 0) + (early?.FreeSats ?? 0));
            }

            // LiteDB takes a snapshot per collection on first use. A trade can leave the count and
            // sum unchanged but move the marks between opening KeyCoins and opening Coins. Check
            // both marks in a fresh view. Never end a caller's transaction or share a reader's load.
            var own = d.BeginTrans();
            try
            {
                var marks = Marks();
                for (int attempt = 1; ; attempt++)
                {
                    bool Agrees(FreeSet found) => marks.Count == found.Count && marks.Sats == found.Values.Total;
                    var set = VaultFigureReads.OffForTests ? null : history.Find(vault, script, first, marks.Named, marks.Early);
                    if (set == null || !Agrees(set))
                        set = new FreeSet(FreeCoinsWorth(vault, script, first, 115L * BtcWithdrawals.SweepFeeRate / 2 + 1, d));

                    if (own)
                    {
                        own = false;
                        if (!d.Commit()) return set;
                        own = d.BeginTrans();
                        if (!own) return set;
                        var now = Marks();
                        if (marks != now)
                        {
                            if (attempt == 3) return set; // a busy writer: give this read its answer without keeping it
                            marks = now;
                            continue;
                        }
                    }
                    else if (!StoreRoom.WritingOnThisThread(d)) return set;

                    if (!VaultFigureReads.OffForTests && Agrees(set))
                        history.Sets.Set((vault, script, first, marks.Named, marks.Early), set);
                    return set;
                }
            }
            finally { if (own) d.Commit(); }
        }

        private static void RefreshKeyCoins(LiteDatabase db, VaultDepositScriptRow key)
        {
            var rows = db.GetCollection<KeyCoinRow>(KeyCoins);
            var vault = key.SmartContractUID;
            if (string.IsNullOrEmpty(vault)) return;
            List<KeyCoinRow> Affected(string? script) =>
                rows.Find(DbQuery.EQ(nameof(KeyCoinRow.KeyLookup), KeyLookup(db, vault, script)))
                    .Where(r => db.Collation.Compare(r.Vault, vault) == 0 && r.Id == KeyCoinId(r.Vault, script)).ToList();
            foreach (var named in Affected(key.ScriptHex))
            {
                named.SetKey(key);
                rows.Update(named);
            }
            var early = Affected(null);
            if (early.Count == 0 || FirstScriptRowForVault(vault, db) is not { } first) return;
            foreach (var row in early)
            {
                row.SetKey(first);
                rows.Update(row);
            }
        }

        private static void WithKeyCoins(LiteDatabase db, Action write)
        {
            var began = db.BeginTrans();
            try
            {
                write();
                if (began) db.Commit();
            }
            catch
            {
                if (began) db.Rollback();
                throw;
            }
        }

        internal static void RebuildKeyCoins(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return;
            var sums = new Dictionary<(string Vault, string? Script), KeyCoinRow>();
            foreach (var coin in d.GetCollection<VaultCoinRow>(Coins).FindAll()) CountKeyCoin(sums, coin, 1, keepChanges: false);
            var rows = d.GetCollection<KeyCoinRow>(KeyCoins);
            rows.DeleteAll();
            rows.EnsureIndex(r => r.KeyLookup);
            rows.EnsureIndex(r => r.SweepOrder);
            ApplyKeyCoins(d, sums);
        }

        // G ends a hex vault name, H passes all its keys. A seek finishes before any
        // other query starts. The number of other vaults and their old keys is immaterial.
        private static List<KeyCoinRow> SweepRange(string from, string to, int most, LiteDatabase? db)
        {
            const string order = nameof(KeyCoinRow.SweepOrder);
            return (db ?? Db).GetCollection<KeyCoinRow>(KeyCoins).Query()
                .Where(DbQuery.Between(order, from, to)).OrderBy(BsonExpression.Create(order)).Limit(most).ToList();
        }

        internal static string? NextSweepVault(string? after, LiteDatabase? db) =>
            SweepRange(after == null ? "0" : KeyCoinPart(after) + "H", "ZZ", 1, db).FirstOrDefault()?.Vault;

        internal static KeyCoinRow? NextSweepKey(string vault, string? after, LiteDatabase? db)
        {
            var prefix = KeyCoinPart(vault) + "G";
            var rows = SweepRange(after == null ? prefix : after + "G", prefix + "G", 2, db);
            if (rows.Count == 0) return null;
            // The oldest key can have two rows at the same place, one for the coins
            // recorded before scripts and one for coins that name it. Take both or neither.
            var first = rows[0];
            if (rows.Count == 2 && rows[1].SweepOrder == first.SweepOrder) first.Add(rows[1]);
            return first;
        }

        // The market and any higher takeover rate are at least SweepFeeRate. A free coin below
        // that floor cannot be an input. Include every key used by a fixed payment or exit, even
        // when it has no free coins, so the plan can still take over stopped payments in key order.
        internal static List<VaultDepositScriptRow> SweepKeys(string vault, string current, IEnumerable<string> fixedScripts, LiteDatabase? db)
        {
            var d = db ?? Db;
            var free = CoinsByKey(vault, d).Where(k => k.FreeCount != 0).Select(k => k.ScriptHex);
            var keys = new List<VaultDepositScriptRow>();
            foreach (var script in free.Concat(fixedScripts).Distinct(StringComparer.Ordinal))
            {
                if (script == current) continue;
                var key = ScriptRow(script, d);
                if (key != null && key.ScriptHex == script && d.Collation.Compare(key.SmartContractUID, vault) == 0)
                    keys.Add(key);
            }
            return InGenerationOrder(keys);
        }

        internal static List<KeyCoinRow> CoinsByKey(string vault, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var prefix = KeyCoinPart(vault) + "|";
            var byScript = new Dictionary<string, KeyCoinRow>(StringComparer.Ordinal);
            foreach (var row in d.GetCollection<KeyCoinRow>(KeyCoins).Find(DbQuery.Between("_id", prefix, prefix + "2")))
            {
                if (row.Vault != vault || string.IsNullOrEmpty(row.ScriptHex)) continue;
                if (byScript.TryGetValue(row.ScriptHex, out var named)) named.Add(row);
                else byScript.Add(row.ScriptHex, row);
            }
            return byScript.Values.OrderBy(r => r.Generation).ThenByDescending(r => r.Sibling).ThenBy(r => r.ScriptHex, StringComparer.Ordinal).ToList();
        }
    }
}
