using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        private static HashSet<string>? KnownScripts(string vault, LiteDatabase? db)
        {
            if (string.IsNullOrEmpty(vault)) return null;
            if (SettlingScripts(vault, db) is { } settling) return settling;
            if (_reportOpenRows != null && _reportOpenRows.TryGetValue(vault, out var report) && report.Of(db)
                && report.KnownScripts is { } known) return known;
            if (_rowReadsOpen && ReferenceEquals(db, _retryReadsDb) && _retryReads != null
                && _retryReads.TryGetValue(vault, out var reads) && reads.Version == BtcAttestStore.WritesVersion)
            {
                if (reads.OwnScripts != null) return reads.OwnScripts;
                if (reads.Scripts != null) return reads.OwnScripts = reads.Scripts.Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            return VaultKeyCheckReads.ListedScripts(vault, db ?? BtcAttestStore.Db);
        }

        private static bool OwnOutput(string vault, string? script, LiteDatabase db, bool asListed = false) =>
            !string.IsNullOrEmpty(vault) && VaultKeyCheckReads.AtOutput(script, db, asListed) is { } key
            && string.Equals(key.Script, script, StringComparison.OrdinalIgnoreCase)
            && db.Collation.Compare(key.Vault, vault) == 0;

        /// <summary>Only the scripts among these outputs matter. Never use this set for another payment.
        /// A short vault list, or one already read in this pass, can answer all of them at once.</summary>
        private static HashSet<string> OutputScripts(string vault, IReadOnlyList<BtcTxOutput> outputs, LiteDatabase? db, BtcTxOutput? paid = null) =>
            OutputScripts(vault, outputs.Where(o => o != paid).Select(o => o.ScriptHex), db);

        private static HashSet<string> OutputScripts(string vault, IEnumerable<string?> destinations, LiteDatabase? db)
        {
            if (KnownScripts(vault, db) is { } known) return known;
            if (string.IsNullOrEmpty(vault)) return new(StringComparer.OrdinalIgnoreCase);
            var store = db ?? BtcAttestStore.Db;
            var scripts = destinations.Select(s => s ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = scripts.Count(s => !VaultKeyCheckReads.HasOutputAnswer(s, store));
            if (VaultKeyCheckReads.ListedScripts(vault, store, unknown) is { } shorter) return shorter;
            scripts.RemoveWhere(s => !OwnOutput(vault, s, store, asListed: true));
            return scripts;
        }
    }
}
