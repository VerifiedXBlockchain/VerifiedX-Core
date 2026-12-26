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
    /// (<see cref="BtcAttestStore.KeysVersionOf"/>, moved by each key of the vault written, and <see cref="BtcAttestStore.AllKeysVersion"/>, by a rollback, a wipe or a restore) or the store's
    /// writes were committed (<see cref="BtcAttestStore.Commits"/>), and only the node's own store is kept. Nothing outlives the
    /// check: the same refusals as before. The key rows given out are only read by their callers.
    /// </summary>
    public static class VaultKeyCheckReads
    {
        private sealed record Keys(LiteDatabase Db, long AllVersion, long VaultVersion, long Commits, List<VaultDepositScriptRow> Rows, HashSet<string> Scripts, string[] Uids)
        {
            /// <summary>The current key: the last row, found once.</summary>
            public VaultDepositScriptRow? Current { get; } = Rows.Count == 0 ? null : Rows[^1];
        }

        /// <summary>One check's reads. Closed when the check that opened it ends: work it started that outlives it (a task it set
        /// off carries the flow's values) then reads the store, or opens a check of its own.</summary>
        private sealed class Scope
        {
            public readonly ConcurrentDictionary<string, Keys> ByVault = new(StringComparer.Ordinal);
            public readonly ConcurrentDictionary<string, (LiteDatabase Db, long Scripts, long All, long Commits)> Watched = new(StringComparer.Ordinal);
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
                _owned.Watched.Clear();
                if (ReferenceEquals(_scope.Value, _owned)) _scope.Value = null;
            }
        }

        // An existence check needs only one row. Keep positive answers for this check, invalidating
        // on any script write because the store can equate different spellings of the same UID.
        internal static bool Watches(string uid)
        {
            if (Current is not { } scope) return BtcAttestStore.Watches(uid, null);
            var stamp = (BtcAttestStore.Db, BtcAttestStore.ScriptsVersion, BtcAttestStore.AllKeysVersion, BtcAttestStore.Commits);
            if (scope.Watched.TryGetValue(uid, out var saved) && saved == stamp) return true;
            if (!BtcAttestStore.Watches(uid, null)) return false;
            if (!scope.Closed) scope.Watched[uid] = stamp;
            return true;
        }

        private static Keys? Of(string? scUID)
        {
            if (string.IsNullOrEmpty(scUID) || Current is not { } scope || BtcAttestStore.Db is not { } db) return null;
            // Kept under the version of each UID its rows are stored with (the store matches a vault by its collation, which can
            // take another spelling for the same vault), every vault's version and the commits. Valid while none has moved.
            if (scope.ByVault.TryGetValue(scUID, out var kept) && ReferenceEquals(kept.Db, db) && kept.AllVersion == BtcAttestStore.AllKeysVersion
                && kept.VaultVersion == VersionOf(kept.Uids) && kept.Commits == BtcAttestStore.Commits) return kept;
            // The store's key version is read before the rows: a key written meanwhile moves it, and what was read is not kept.
            var (before, all, commits) = (BtcAttestStore.ScriptsVersion, BtcAttestStore.AllKeysVersion, BtcAttestStore.Commits);
            var rows = BtcAttestStore.ScriptRowsForVault(scUID);
            var uids = rows.Select(r => r.SmartContractUID).Distinct(StringComparer.Ordinal).ToArray(); // nearly always one
            var keys = new Keys(db, all, VersionOf(uids), commits, rows, rows.Select(k => k.ScriptHex).ToHashSet(StringComparer.Ordinal), uids);
            // A vault with no key yet is not kept: its first key, stored under a spelling not known yet, would not be seen.
            if (rows.Count == 0 || BtcAttestStore.ScriptsVersion != before) return keys;
            if (!scope.Closed) scope.ByVault[scUID] = keys;
            return keys;
        }

        /// <summary>The key versions of the UIDs a vault's rows are stored with (BtcAttestStore.KeysVersionOf), worked out once per read: a use looks them up only.</summary>
        private static long VersionOf(string[] uids)
        {
            long sum = 0;
            foreach (var uid in uids) sum += BtcAttestStore.KeysVersionOf(uid);
            return sum;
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
