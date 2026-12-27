using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcAttestStore
    {
        internal static bool Watches(string? uid, LiteDatabase? db) =>
            !string.IsNullOrEmpty(uid) && (db ?? Db).GetCollection<VaultDepositScriptRow>(Scripts).Exists(x => x.SmartContractUID == uid);

        private const string GenerationExpression = VaultKeyExpression + " + '|' + FORMAT(IIF($.Generation = null, 0, $.Generation), 'D19')";

        internal static long EndKeyCallsForTests => Interlocked.Read(ref _endKeyCalls);
        private static long _endKeyCalls;

        // The same ends as ScriptRowsForVault. The store only orders generations. Order the keys of
        // that generation here, including keys from another branch and any tie on a single generation.
        internal static (VaultDepositScriptRow? Key, bool Several) EndKey(string uid, bool newest, LiteDatabase? db)
        {
            if (string.IsNullOrEmpty(uid)) return (null, false);
            var d = db ?? Db;
            Interlocked.Increment(ref _endKeyCalls);
            var keys = d.GetCollection<VaultDepositScriptRow>(Scripts);
            var order = BsonExpression.Create(GenerationExpression);
            VaultDepositScriptRow? chosen = null;
            var several = false;
            void ReadEnd(string bucket)
            {
                var prefix = bucket + "|";
                var rows = keys.Query().Where(DbQuery.Between(GenerationExpression, prefix + D19(0), prefix + D19(int.MaxValue)));
                var end = newest ? rows.OrderByDescending(order) : rows.OrderBy(order);
                int? generation = null;
                foreach (var key in end.ToEnumerable())
                {
                    if (string.IsNullOrEmpty(key.SmartContractUID) || d.Collation.Compare(key.SmartContractUID, uid) != 0) continue;
                    if (chosen != null) several = true;
                    generation ??= key.Generation;
                    if (key.Generation != generation) break;
                    if (chosen == null) { chosen = key; continue; }
                    var compare = key.Generation.CompareTo(chosen.Generation);
                    if (compare == 0) compare = (key.SiblingOfScriptHex == null).CompareTo(chosen.SiblingOfScriptHex == null);
                    if (compare == 0) compare = string.CompareOrdinal(key.ScriptHex, chosen.ScriptHex);
                    if (newest ? compare > 0 : compare < 0) chosen = key;
                }
            }
            // The index buckets by length but the store can equate spellings of different lengths.
            // Merge the two ends, as for payments, without sorting either vault history.
            ReadEnd(uid);
            if (d.Collation.Compare(uid, "|long") != 0) ReadEnd("|long");
            return (chosen, several);
        }

        // As FreeCoinsWorth at SweepFeeRate. Put the script between the vault and a final digit, so two
        // ranges can leave out the whole current key without looking up any replaced key that holds nothing.
        private const string SweepCoinsExpression =
            "IIF($.FreeOf = null OR $.ValueSats <= 575, '', IIF(LENGTH($.FreeOf) <= 200, $.FreeOf, '|long')"
            + " + '|' + IIF($.ScriptHex = null, '0', '1' + IIF(LENGTH($.ScriptHex) <= 200, $.ScriptHex, '|long')) + '|1')";

        internal static IEnumerable<VaultCoinRow> SweepCoins(string uid, string? staying, LiteDatabase? db)
        {
            var coins = (db ?? Db).GetCollection<VaultCoinRow>(Coins);
            var prefix = VaultKeyOf(uid) + "|";
            IEnumerable<VaultCoinRow> Between(string low, string high) =>
                coins.Find(DbQuery.Between(SweepCoinsExpression, prefix + low, prefix + high))
                    .Where(c => c.Status == VaultCoinStatus.Unspent && c.SmartContractUID == uid);
            if (staying == null || staying.Length > 200) return Between("0", "2");
            var skip = "1" + staying + "|";
            return Between("0", skip + "0").Concat(Between(skip + "2", "2"));
        }
    }
}
