using System.Globalization;
using System.Text;
using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcAttestStore
    {
        // Node-local, never part of a commitment or a snapshot. The key name on a coin may
        // precede its key row. An unnamed coin follows the first key, including when that key changes.
        internal const string HeldByKey = "btc_held_by_key";
        private const string HeldBuilt = "built";
        internal sealed class HeldRow
        {
            [BsonId] public string Id { get; set; } = "";
            public long Sats { get; set; }
            public long Unbacked { get; set; }
            public long Count { get; set; }
            public string? Vault { get; set; }
            public bool Stranded { get; set; }
        }

        // The old walk compares the vault name exactly, even on a case-insensitive store.
        private static string HeldPart(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return bytes.Length <= 200 ? Convert.ToHexString(bytes) : "Z" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        }

        // A key write finds the amounts of its script under every exact spelling of the vault.
        // Coins without a script follow the first key of all names the store considers equal.
        private static string HeldPrefix(LiteDatabase d, string vault, string? script) =>
            script == null ? "E" + HeightPrefix(d, vault) : "K" + HeldPart(script.ToLowerInvariant()) + "|";
        private static string HeldId(LiteDatabase d, string vault, string? script) =>
            HeldPrefix(d, vault, script) + "0" + HeldPart(vault);
        private static string StrandedId(string vault) => "S" + HeldPart(vault);
        private static string ValuePrefix(string id, bool unbacked) => "V" + id + (unbacked ? "|1|" : "|0|");
        // A forward seek starts at this key even when other keys follow it in the store. Largest first.
        private static string ValueDigits(long sats) => (long.MaxValue - sats).ToString("D19", CultureInfo.InvariantCulture);

        private static bool HeldCoin(VaultCoinRow? coin, LiteDatabase d) =>
            coin != null && !string.IsNullOrEmpty(coin.SmartContractUID) && coin.ValueSats > 0 &&
            (coin.Status == VaultCoinStatus.Pinned || (coin.Status == VaultCoinStatus.Unspent && coin.FreeOf != null
                && d.Collation.Compare(coin.SmartContractUID, coin.FreeOf) == 0));

        private static void ChangeHeld(HeldRow row, long sign, long count, long sats, long unbacked)
        {
            row.Sats += sign * sats;
            row.Unbacked += sign * unbacked;
            row.Count += sign * count;
        }

        private static void CountHeld(LiteDatabase d, VaultCoinRow coin, long change, Func<string, HeldRow> get, VaultDepositScriptRow? depositKey = null)
        {
            var vault = coin.SmartContractUID;
            var id = HeldId(d, vault, coin.ScriptHex);
            var total = get(id);
            if (total.Vault == null)
            {
                total.Vault = vault;
                var key = coin.ScriptHex == null ? FirstScriptRowForVault(vault, d)
                    : depositKey?.ScriptHex == coin.ScriptHex && depositKey.SmartContractUID == vault ? depositKey
                    : ScriptRow(coin.ScriptHex, d);
                total.Stranded = key?.StrandedSinceVfxHeight > 0 && d.Collation.Compare(key.SmartContractUID, vault) == 0
                    && (coin.ScriptHex == null || key.ScriptHex.ToLowerInvariant() == coin.ScriptHex.ToLowerInvariant());
            }
            var unbacked = coin.BacksNothing ? coin.ValueSats : 0;
            ChangeHeld(total, change, 1, coin.ValueSats, unbacked);
            if (total.Stranded) ChangeHeld(get(StrandedId(vault)), change, 1, coin.ValueSats, unbacked);
            var amount = get(ValuePrefix(id, coin.BacksNothing) + ValueDigits(coin.ValueSats));
            amount.Sats = coin.ValueSats;
            amount.Count += change;
        }

        // Called in the key's transaction. A key may arrive after its coins, or take the first
        // place from another key. No coin needs to be visited for either change.
        private static void RefreshStranded(LiteDatabase d, VaultDepositScriptRow key, VaultDepositScriptRow? prior)
        {
            bool sameVault = prior != null && d.Collation.Compare(prior.SmartContractUID, key.SmartContractUID) == 0;
            bool sameStatus = (prior?.StrandedSinceVfxHeight > 0) == (key.StrandedSinceVfxHeight > 0);
            if (sameVault && sameStatus && prior!.Generation == key.Generation && prior.SiblingOfScriptHex == key.SiblingOfScriptHex) return;
            var rows = d.GetCollection<HeldRow>(HeldByKey);
            var changes = new Dictionary<string, HeldRow>(StringComparer.Ordinal);
            void Refresh(string vault, string? script)
            {
                var prefix = HeldPrefix(d, vault, script);
                var amounts = rows.Find(DbQuery.Between("_id", prefix + "0", prefix + "1")).ToList();
                if (amounts.Count == 0) return;
                foreach (var amount in amounts)
                {
                    var owner = script == null ? FirstScriptRowForVault(amount.Vault!, d) : key;
                    var stranded = owner?.StrandedSinceVfxHeight > 0 && d.Collation.Compare(owner.SmartContractUID, amount.Vault) == 0;
                    if (amount.Stranded == stranded) continue;
                    amount.Stranded = stranded;
                    changes[amount.Id] = amount;
                    var total = HeldForChange(rows, changes, StrandedId(amount.Vault!));
                    ChangeHeld(total, stranded ? 1 : -1, amount.Count, amount.Sats, amount.Unbacked);
                }
            }
            if (!sameStatus || !sameVault) Refresh(key.SmartContractUID, key.ScriptHex);
            Refresh(key.SmartContractUID, null);
            if (!sameVault && prior != null) Refresh(prior.SmartContractUID, null);
            SaveHeld(rows, changes);
        }

        private static void SaveHeld(ILiteCollection<HeldRow> rows, Dictionary<string, HeldRow> changes)
        {
            foreach (var row in changes.Values)
            {
                if (row.Count < 0 || row.Unbacked < 0 || row.Sats < row.Unbacked)
                    throw new InvalidOperationException("A held coin disagrees with its key's stored amounts.");
                if (row.Count == 0) rows.Delete(row.Id);
                else rows.Upsert(row);
            }
        }

        // A pin just moves the same held value between free and pinned. SaveCoinHolders
        // sends changes to anything else through SaveCoin, which calls this method.
        private static void WriteHeldCoin(LiteDatabase d, VaultCoinRow coin, VaultCoinRow? previous, VaultDepositScriptRow? depositKey)
        {
            var coins = d.GetCollection<VaultCoinRow>(Coins);
            var was = HeldCoin(previous, d);
            var now = HeldCoin(coin, d);
            var changed = was != now || (now && (coin.SmartContractUID != previous!.SmartContractUID
                || coin.ScriptHex != previous.ScriptHex || coin.ValueSats != previous.ValueSats || coin.BacksNothing != previous.BacksNothing));
            var began = changed && d.BeginTrans();
            try
            {
                coins.Upsert(coin);
                if (!changed) return;
                var rows = d.GetCollection<HeldRow>(HeldByKey);
                var changes = new Dictionary<string, HeldRow>(StringComparer.Ordinal);
                HeldRow Get(string id) => HeldForChange(rows, changes, id);
                if (was) CountHeld(d, previous!, -1, Get);
                if (now) CountHeld(d, coin, 1, Get, depositKey);
                SaveHeld(rows, changes);
                if (began) d.Commit();
            }
            catch
            {
                if (began) d.Rollback();
                throw;
            }
            finally { if (changed) Interlocked.Increment(ref _heldKeyVersion); }
        }

        private static HeldRow HeldForChange(ILiteCollection<HeldRow> rows, Dictionary<string, HeldRow> changes, string id)
        {
            if (!changes.TryGetValue(id, out var row)) changes[id] = row = rows.FindById(id) ?? new HeldRow { Id = id };
            return row;
        }

        private static long _heldKeyVersion;
        // A reader beside a block's uncommitted changes sees the old amounts until the commit.
        internal static long HeldKeyVersion => Interlocked.Read(ref _heldKeyVersion) + Commits;

        // Opening a store, restoring and wiping all build afresh, even if an older node
        // left a marker in the file. Never keep a page's reader open while writing.
        internal static void RebuildHeldByKey(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return;
            d.GetCollection<HeldRow>(HeldByKey).Delete(HeldBuilt);
            EnsureHeldByKey(d);
        }

        internal static void EnsureHeldByKey(LiteDatabase d)
        {
            var rows = d.GetCollection<HeldRow>(HeldByKey);
            if (rows.FindById(HeldBuilt) != null) return;
            Interlocked.Increment(ref _heldKeyVersion);
            rows.DeleteAll();
            var coins = d.GetCollection<VaultCoinRow>(Coins);
            const int pageSize = 1_000;
            BsonValue after = BsonValue.MinValue;
            var sums = new Dictionary<string, HeldRow>(StringComparer.Ordinal);
            HeldRow Get(string id) => HeldForChange(rows, sums, id);
            while (true)
            {
                var page = coins.Find(DbQuery.GT("_id", after), 0, pageSize).ToList();
                foreach (var coin in page)
                    if (HeldCoin(coin, d)) CountHeld(d, coin, 1, Get);
                if (sums.Count > 0) rows.Upsert(sums.Values);
                if (page.Count < pageSize) break;
                sums.Clear();
                after = page[^1].Outpoint;
            }
            rows.Insert(new HeldRow { Id = HeldBuilt });
            Interlocked.Increment(ref _heldKeyVersion);
        }

        /// <summary>
        /// Those of these addresses that hold a share of one of these keys that coins lie under, free or pinned and however small. Coins
        /// without a script lie under the first key of their vault as it is now. Read in one pass over the ids of the amounts kept per
        /// key, whatever the number of coins, and each key is looked at once, whatever the number of addresses.
        /// </summary>
        internal static HashSet<string> HoldersWithCoins(HashSet<string> addresses, IReadOnlyCollection<BtcVaultKeys.ListedKey> keys, LiteDatabase d)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            var listed = keys.SelectMany(k => k.Holders).Where(addresses.Contains).ToHashSet(StringComparer.Ordinal);
            if (listed.Count == 0) return found;
            var byId = keys.ToLookup(k => HeldId(d, k.Vault, k.Script), k => k.Holders, StringComparer.Ordinal);
            void Add(string id)
            {
                foreach (var holders in byId[id]) found.UnionWith(holders.Where(listed.Contains));
            }
            var vaults = keys.Select(k => k.Vault).ToHashSet(StringComparer.Ordinal);
            var rows = d.GetCollection<HeldRow>(HeldByKey);
            // The first letter is looked at too: a store's own order can put other ids in a range.
            foreach (var early in rows.Find(DbQuery.Between("_id", "E", "F")).Where(r => r.Id[0] == 'E' && vaults.Contains(r.Vault!)).ToList())
                if (FirstScriptRowForVault(early.Vault, d) is { } first) Add(HeldId(d, early.Vault!, first.ScriptHex));
            foreach (var row in rows.Query().Where(DbQuery.Between("_id", "K", "L")).Select("_id").ToEnumerable())
            {
                if (found.Count == listed.Count) break;
                Add(row["_id"].AsString);
            }
            return found;
        }

        /// <summary>Up to so many keys have their amounts looked up one by one (<see cref="HeldSats"/>). Tests set it lower.</summary>
        internal static int MostAmountsById = 1_024;

        /// <summary>
        /// The sats held under each of these keys, free or pinned, from the amounts kept per key: a key without any is left out. Coins
        /// without a script lie under the first key of their vault as it is now. For many keys the ids of all the amounts are read once,
        /// so a key without coins costs no row.
        /// </summary>
        internal static Dictionary<(string Vault, string Script), long> HeldSats(IReadOnlyCollection<(string Vault, string Script)> keys, LiteDatabase d)
        {
            var found = new Dictionary<(string Vault, string Script), long>();
            var rows = d.GetCollection<HeldRow>(HeldByKey);
            void Add((string Vault, string Script) key, long? sats)
            {
                if (sats > 0) found[key] = found.GetValueOrDefault(key) + sats.Value;
            }
            var asked = keys.ToHashSet();
            var vaults = keys.Select(k => k.Vault).Where(v => !string.IsNullOrEmpty(v)).ToHashSet(StringComparer.Ordinal);
            List<HeldRow> early;
            if (keys.Count <= MostAmountsById)
            {
                foreach (var key in asked.Where(k => !string.IsNullOrEmpty(k.Vault))) Add(key, rows.FindById(HeldId(d, key.Vault, key.Script))?.Sats);
                early = vaults.Select(v => rows.FindById(HeldId(d, v, null))).Where(r => r != null).ToList();
            }
            else
            {
                var byId = asked.Where(k => !string.IsNullOrEmpty(k.Vault)).ToLookup(k => HeldId(d, k.Vault, k.Script), StringComparer.Ordinal);
                var ids = rows.Query().Where(DbQuery.Between("_id", "K", "L")).Select("_id").ToEnumerable().Select(r => r["_id"].AsString).Where(byId.Contains).ToList();
                foreach (var id in ids)
                    foreach (var key in byId[id]) Add(key, rows.FindById(id)?.Sats);
                // The first letter is looked at too: a store's own order can put other ids in a range.
                early = rows.Find(DbQuery.Between("_id", "E", "F")).Where(r => r.Id[0] == 'E' && vaults.Contains(r.Vault!)).ToList();
            }
            foreach (var row in early)
                if (FirstScriptRowForVault(row.Vault, d) is { } first && asked.Contains((row.Vault!, first.ScriptHex))) Add((row.Vault!, first.ScriptHex), row.Sats);
            return found;
        }

        internal static long StrandedAmount(string vault, bool unbacked, LiteDatabase? db)
        {
            var row = (db ?? Db).GetCollection<HeldRow>(HeldByKey).FindById(StrandedId(vault));
            return (unbacked ? row?.Unbacked : row?.Sats) ?? 0;
        }

        // The sum for an explicit set of keys, used to compare a vault's total with its parts.
        internal static long StrandedAmount(string vault, IReadOnlyList<VaultDepositScriptRow> keys, bool unbacked, LiteDatabase? db)
        {
            var d = db ?? Db;
            var rows = d.GetCollection<HeldRow>(HeldByKey);
            long Amount(string? script)
            {
                var row = rows.FindById(HeldId(d, vault, script));
                return (unbacked ? row?.Unbacked : row?.Sats) ?? 0;
            }
            long total = keys.Sum(k => Amount(k.ScriptHex));
            var early = Amount(null);
            if (early != 0 && FirstScriptRowForVault(vault, d) is { } first && keys.Any(k => k.ScriptHex == first.ScriptHex))
                total += early;
            return total;
        }

        // Only the first sweep can decide whether any sweep is possible. Merge the heads
        // of at most four ranges, closing each query before reading the next one.
        internal static VaultDepositScriptRow? BlockingKey(string vault, IReadOnlyList<VaultDepositScriptRow> keys,
            bool backedOnly, bool sweep, LiteDatabase? db)
        {
            if (keys.Count == 0) return null;
            var d = db ?? Db;
            var rows = d.GetCollection<HeldRow>(HeldByKey);
            var early = HeldId(d, vault, null);
            var first = rows.FindById(early) == null ? null : FirstScriptRowForVault(vault, d)?.ScriptHex;
            foreach (var key in keys)
            {
                var heads = new List<(string Prefix, HeldRow Row)>(4);
                void Seek(string prefix, long largest)
                {
                    var range = DbQuery.Between("_id", prefix + ValueDigits(largest), prefix + "g");
                    var row = rows.Query().Where(range).OrderBy("_id").Limit(1).FirstOrDefault();
                    if (row == null || ((backedOnly || sweep) && !BtcCanonicalWithdrawal.WorthItsInput(row.Sats, BtcWithdrawals.SweepFeeRate))) return;
                    heads.Add((prefix, row));
                }
                void Include(string id)
                {
                    Seek(ValuePrefix(id, false), long.MaxValue);
                    if (!backedOnly) Seek(ValuePrefix(id, true), long.MaxValue);
                }
                Include(HeldId(d, vault, key.ScriptHex));
                if (key.ScriptHex == first) Include(early);
                // Before the sweep rule any qualifying coin names the first stranded key.
                if (heads.Count == 0) continue;
                if (!sweep) return keys[0];
                const int limit = BtcCanonicalWithdrawal.MaxInputs;
                var values = new List<long>(limit);
                while (heads.Count != 0)
                {
                    var next = heads.MaxBy(h => h.Row.Sats);
                    heads.Remove(next);
                    var take = (int)Math.Min(next.Row.Count, limit - values.Count);
                    for (int i = 0; i < take; i++) values.Add(next.Row.Sats);
                    if (values.Count == limit) break;
                    Seek(next.Prefix, next.Row.Sats - 1);
                }
                if (BtcCanonicalWithdrawal.MovableSweeps(values, BtcWithdrawals.SweepFeeRate).Any()) return key;
            }
            return null;
        }
    }
}
