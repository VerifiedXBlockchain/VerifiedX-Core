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
    /// check: the same refusals as before. The key rows given out are only read by their callers.
    /// </summary>
    public static class VaultKeyCheckReads
    {
        private sealed record Keys(LiteDatabase Db, long Version, long Commits, List<VaultDepositScriptRow> Rows, HashSet<string> Scripts)
        {
            public VaultDepositScriptRow? Current => Rows.LastOrDefault();
        }

        /// <summary>One check's reads. Closed when the check that opened it ends: work it started that outlives it (a task it set
        /// off carries the flow's values) then reads the store, or opens a check of its own.</summary>
        private sealed class Scope
        {
            public readonly ConcurrentDictionary<string, Keys> ByVault = new(StringComparer.Ordinal);
            public volatile bool Closed;
        }

        private static readonly AsyncLocal<Scope?> _scope = new();

        private static Scope? Current => _scope.Value is { Closed: false } open ? open : null;

        /// <summary>Opens a check (one inside another shares the outer one's); disposed, what it kept is dropped.</summary>
        public static IDisposable Open()
        {
            if (Current != null) return new Close(null);
            var scope = new Scope();
            _scope.Value = scope;
            return new Close(scope);
        }

        private sealed class Close : IDisposable
        {
            private readonly Scope? _owned;
            public Close(Scope? owned) => _owned = owned;
            public void Dispose()
            {
                if (_owned == null) return;
                _owned.Closed = true;
                _owned.ByVault.Clear();
                if (ReferenceEquals(_scope.Value, _owned)) _scope.Value = null;
            }
        }

        private static Keys? Of(string? scUID)
        {
            if (string.IsNullOrEmpty(scUID) || Current is not { } scope || BtcAttestStore.Db is not { } db) return null;
            // The numbers are read before the rows: a write or a commit after them moves one, and the rows are read again.
            var (version, commits) = (BtcAttestStore.ScriptsVersion, BtcAttestStore.Commits);
            if (scope.ByVault.TryGetValue(scUID, out var kept) && ReferenceEquals(kept.Db, db) && kept.Version == version && kept.Commits == commits) return kept;
            var rows = BtcAttestStore.ScriptRowsForVault(scUID);
            var keys = new Keys(db, version, commits, rows, rows.Select(k => k.ScriptHex).ToHashSet(StringComparer.Ordinal));
            if (!scope.Closed) scope.ByVault[scUID] = keys;
            return keys;
        }

        /// <summary><see cref="BtcAttestStore.ScriptRowsForVault"/> on the node's own store, once per vault in an open check. Only read.</summary>
        public static IReadOnlyList<VaultDepositScriptRow> Rows(string? scUID) =>
            Of(scUID) is { } keys ? keys.Rows : BtcAttestStore.ScriptRowsForVault(scUID);

        /// <summary><see cref="BtcAttestStore.ScriptRowForVault"/> on the node's own store, once per vault in an open check.</summary>
        public static VaultDepositScriptRow? CurrentKey(string? scUID) =>
            Of(scUID) is { } keys ? keys.Current : BtcAttestStore.ScriptRowForVault(scUID);

        /// <summary>Whether <paramref name="scriptHex"/> is the script of a key the vault has had (compared as written), on the node's own store.</summary>
        public static bool HasScript(string? scUID, string? scriptHex) =>
            Of(scUID) is { } keys ? scriptHex != null && keys.Scripts.Contains(scriptHex) : BtcAttestStore.ScriptRowsForVault(scUID).Any(k => k.ScriptHex == scriptHex);
    }
}
