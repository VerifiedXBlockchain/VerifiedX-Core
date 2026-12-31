using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcAttestStore
    {
        // Node-local, never part of a commitment or a snapshot: written with the key's row, built again from the rows when a store is
        // opened or restored. A re-key can be for a key its vault has since replaced, and finds it here without reading the others.
        internal const string RekeyTargets = "btc_rekey_targets";

        /// <summary>What a replaced key is looked up by: the names its successor can have, or the key it was recorded beside.</summary>
        internal sealed class RekeyTargetRow
        {
            [BsonId] public string ScriptHex { get; set; } = "";
            public string? SiblingOf { get; set; }
            // Both names: the key's row and the heights of this node decide which one counts when the key is read.
            public string? ByGeneration { get; set; }
            public string? ByBlock { get; set; }
        }

        private static RekeyTargetRow? RekeyTargetOf(VaultDepositScriptRow key)
        {
            if (key.SiblingOfScriptHex != null) return new RekeyTargetRow { ScriptHex = key.ScriptHex, SiblingOf = key.SiblingOfScriptHex };
            if (key.RetiredAtVfxHeight <= 0 || key.RekeyDueSinceVfxHeight <= 0) return null;
            var (byGeneration, byBlock) = BtcVaultKeys.SuccessorNames(key);
            return new RekeyTargetRow { ScriptHex = key.ScriptHex, ByGeneration = byGeneration, ByBlock = byBlock };
        }

        /// <summary>Called in the transaction that writes the key, whatever else of its row changed.</summary>
        private static void SaveRekeyTarget(LiteDatabase db, VaultDepositScriptRow? prior, VaultDepositScriptRow key)
        {
            if (prior != null && prior.SmartContractUID == key.SmartContractUID && prior.Generation == key.Generation
                && prior.SiblingOfScriptHex == key.SiblingOfScriptHex && prior.RekeyDueSinceVfxHeight == key.RekeyDueSinceVfxHeight
                && prior.RetiredAtVfxHeight == key.RetiredAtVfxHeight) return;
            var rows = db.GetCollection<RekeyTargetRow>(RekeyTargets);
            if (RekeyTargetOf(key) is { } target) rows.Upsert(target);
            else if (prior != null && RekeyTargetOf(prior) != null) rows.Delete(key.ScriptHex);
        }

        private static void RebuildRekeyTargets(LiteDatabase db)
        {
            var rows = db.GetCollection<RekeyTargetRow>(RekeyTargets);
            rows.DeleteAll();
            rows.EnsureIndex(r => r.SiblingOf);
            rows.EnsureIndex(r => r.ByGeneration);
            rows.EnsureIndex(r => r.ByBlock);
            var keys = db.GetCollection<VaultDepositScriptRow>(Scripts);
            const int pageSize = 1_000; // a page's reader is closed before its rows are written
            BsonValue after = BsonValue.MinValue;
            while (true)
            {
                var page = keys.Find(DbQuery.GT("_id", after), 0, pageSize).ToList();
                var targets = page.Select(RekeyTargetOf).OfType<RekeyTargetRow>().ToList();
                if (targets.Count > 0) rows.Upsert(targets);
                if (page.Count < pageSize) break;
                after = page[^1].ScriptHex;
            }
        }

        private static List<string> RekeyTargetsWhere(string field, string value, LiteDatabase d) =>
            d.GetCollection<RekeyTargetRow>(RekeyTargets).Find(DbQuery.EQ(field, value)).Select(t => t.ScriptHex).ToList();

        /// <summary>The vault's replaced keys whose successor can have this name (BtcVaultKeys.NextKeyHex), in the order of <see cref="ScriptRowsForVault"/>.</summary>
        internal static List<VaultDepositScriptRow> ReplacedKeysNamed(string hex, string vault, LiteDatabase? db)
        {
            var d = db ?? Db;
            return KeysOfVault(RekeyTargetsWhere(nameof(RekeyTargetRow.ByGeneration), hex, d).Concat(RekeyTargetsWhere(nameof(RekeyTargetRow.ByBlock), hex, d)), vault, d);
        }

        /// <summary>The vault's keys recorded beside this one, in the same order.</summary>
        internal static List<VaultDepositScriptRow> SiblingsOf(string scriptHex, string vault, LiteDatabase? db) =>
            KeysOfVault(RekeyTargetsWhere(nameof(RekeyTargetRow.SiblingOf), scriptHex, db ?? Db), vault, db ?? Db);

        private static List<VaultDepositScriptRow> KeysOfVault(IEnumerable<string> scripts, string vault, LiteDatabase d) =>
            InGenerationOrder(scripts.Distinct(StringComparer.Ordinal).Select(s => ScriptRow(s, d)).OfType<VaultDepositScriptRow>()
                .Where(k => d.Collation.Compare(k.SmartContractUID, vault) == 0));
    }
}
