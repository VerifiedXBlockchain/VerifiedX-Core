using LiteDB;
using System.Text;
using VerifiedXCore.Data;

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

        private static void CountKeyCoin(Dictionary<(string Vault, string? Script), KeyCoinRow> changes, VaultCoinRow? coin, int sign)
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
                if (delta.FreeChanged) row.FreeMark = Interlocked.Increment(ref _nextFreeMark);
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

        internal sealed class FreeSet
        {
            internal readonly long Named, Early;
            private readonly IReadOnlyList<VaultCoinRow> _coins;
            private readonly HashSet<VaultFixedRows.PackedCoin> _outpoints;
            private readonly HashSet<string>? _other;
            private volatile WeakReference<VaultFixedRows>? _disjoint;
            internal readonly VaultFixedRows.ByKey Values = new();
            internal int Count => _coins.Count;

            internal FreeSet(long named, long early, IReadOnlyList<VaultCoinRow> coins)
            {
                (Named, Early, _coins) = (named, early, coins);
                _outpoints = new(coins.Count);
                BtcCanonicalWithdrawal.NoteSweepWalk();
                foreach (var coin in Coins)
                {
                    Values.AppendSorted(coin.ValueSats);
                    if (VaultFixedRows.PackedCoin.TryPack(coin.Outpoint, out var packed)) _outpoints.Add(packed);
                    else (_other ??= new(StringComparer.Ordinal)).Add(coin.Outpoint);
                }
            }

            // Both building the sums and the fallback walk take every coin in the list.
            internal IReadOnlyList<VaultCoinRow> Coins
            {
                get
                {
                    Interlocked.Add(ref _freeCoinsVisited, Count);
                    return _coins;
                }
            }

            internal bool Overlaps(HashSet<string> fixedFor, VaultFixedRows? rows)
            {
                foreach (var point in fixedFor)
                    if (VaultFixedRows.PackedCoin.TryPack(point, out var packed) ? _outpoints.Contains(packed) : _other?.Contains(point) == true) return true;
                // Both sets are immutable once handed out. Check the summed sweeps just once
                // for this pair, without keeping the fixed rows alive after the next write.
                if (rows == null || rows.SweptKeys.Count == 0) return false;
                if (_disjoint?.TryGetTarget(out var prior) == true && ReferenceEquals(prior, rows)) return false;
                if (rows.SweepsAny(_outpoints)) return true;
                _disjoint = new(rows);
                return false;
            }
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase,
            VerifiedXCore.Utilities.TwoGenerationCache<(string Vault, string Script, bool First), FreeSet>> _freeSets = new();

        internal static FreeSet FreeForSweep(string vault, string script, bool first, LiteDatabase? db)
        {
            var d = db ?? Db;
            var cache = _freeSets.GetValue(d, _ => new(4_096, 262_144, entry => Math.Min(entry.Count, 262_144)));
            var rows = d.GetCollection<KeyCoinRow>(KeyCoins);
            long Mark(string? of) => rows.FindById(KeyCoinId(vault, of))?.FreeMark ?? 0;
            var named = Mark(script);
            var early = first ? Mark(null) : 0;
            var id = (vault, script, first);
            if (!VaultFigureReads.OffForTests && cache.TryGet(id, out var kept) && kept.Named == named && kept.Early == early)
                return kept;
            // LiteDB gives each collection its own snapshot. Even a caller that writes may
            // have opened Coins before the mark changed. Keep only a load in a fresh view.
            FreeSet Load() => new(named, early, FreeCoinsWorth(vault, script, first, 115L * BtcWithdrawals.SweepFeeRate / 2 + 1, d));
            if (!d.BeginTrans()) return Load();
            FreeSet set;
            try { set = Load(); }
            finally { d.Commit(); }
            if (!VaultFigureReads.OffForTests && named == Mark(script) && (!first || early == Mark(null)))
                cache.Set(id, set);
            return set;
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
            foreach (var coin in d.GetCollection<VaultCoinRow>(Coins).FindAll()) CountKeyCoin(sums, coin, 1);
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
