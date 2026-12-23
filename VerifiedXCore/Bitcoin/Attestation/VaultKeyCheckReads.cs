using System.Collections.Concurrent;
using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// What one check of transactions reads of vaults' keys, read once per vault and kept for its later transactions: the vault's
    /// current key (<see cref="BtcAttestStore.ScriptRowForVault"/>) and the scripts of every key it has had. A check of a block's
    /// transactions, of the transactions a block is built from, or of one transaction (<see cref="Open"/>) read every key row of a
    /// vault several times for each withdrawal request on it, so a vault of many keys made each of its requests cost every node
    /// all of them again. What is kept is what a read now would return: it is read again once the vault keys may have changed
    /// (<see cref="BtcAttestStore.ScriptsVersion"/>, moved by every key written, a rollback, a wipe or a restore) or the store's
    /// writes were committed (<see cref="BtcAttestStore.Commits"/>), and only the node's own store is kept. Nothing outlives the
    /// check: the same refusals as before. The key row given out is only read by its callers.
    /// </summary>
    public static class VaultKeyCheckReads
    {
        private sealed record Keys(LiteDatabase Db, long Version, long Commits, VaultDepositScriptRow? Current, HashSet<string> Scripts);

        private sealed class Scope { public readonly ConcurrentDictionary<string, Keys> ByVault = new(StringComparer.Ordinal); }

        private static readonly AsyncLocal<Scope?> _scope = new();

        /// <summary>Opens a check (one inside another shares the outer one's); disposed, what it kept is dropped.</summary>
        public static IDisposable Open()
        {
            if (_scope.Value != null) return new Close(owns: false);
            _scope.Value = new Scope();
            return new Close(owns: true);
        }

        private sealed class Close : IDisposable
        {
            private readonly bool _owns;
            public Close(bool owns) => _owns = owns;
            public void Dispose() { if (_owns) _scope.Value = null; }
        }

        private static Keys? Of(string? scUID)
        {
            if (string.IsNullOrEmpty(scUID) || _scope.Value is not { } scope || BtcAttestStore.Db is not { } db) return null;
            // The numbers are read before the rows: a write or a commit after them moves one, and the rows are read again.
            var (version, commits) = (BtcAttestStore.ScriptsVersion, BtcAttestStore.Commits);
            if (scope.ByVault.TryGetValue(scUID, out var kept) && ReferenceEquals(kept.Db, db) && kept.Version == version && kept.Commits == commits) return kept;
            var rows = BtcAttestStore.ScriptRowsForVault(scUID);
            var keys = new Keys(db, version, commits, rows.LastOrDefault(), rows.Select(k => k.ScriptHex).ToHashSet(StringComparer.Ordinal));
            scope.ByVault[scUID] = keys;
            return keys;
        }

        /// <summary><see cref="BtcAttestStore.ScriptRowForVault"/> on the node's own store, once per vault in an open check.</summary>
        public static VaultDepositScriptRow? CurrentKey(string? scUID) =>
            Of(scUID) is { } keys ? keys.Current : BtcAttestStore.ScriptRowForVault(scUID);

        /// <summary>Whether <paramref name="scriptHex"/> is the script of a key the vault has had (compared as written), on the node's own store.</summary>
        public static bool HasScript(string? scUID, string? scriptHex) =>
            Of(scUID) is { } keys ? scriptHex != null && keys.Scripts.Contains(scriptHex) : BtcAttestStore.ScriptRowsForVault(scUID).Any(k => k.ScriptHex == scriptHex);
    }
}
