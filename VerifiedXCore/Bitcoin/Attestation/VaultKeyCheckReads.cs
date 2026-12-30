using System.Collections.Concurrent;
using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Key reads on the node's own store for one check of transactions. Keep the ends separately from the
    /// full lists needed by holder checks. A script is already a primary key. Reading it needs no list.
    /// Entries expire on a write of the vault's keys, a change of store, commit, rollback, wipe or restore.
    /// </summary>
    public static class VaultKeyCheckReads
    {
        private readonly record struct Stamp(LiteDatabase Db, long All, long Vault, long Commits);
        private sealed record Entry<T>(Stamp At, T Value);

        /// <summary>One check's reads. Closed when the check that opened it ends: work it started that outlives it (a task it set
        /// off carries the flow's values) then reads the store, or opens a check of its own.</summary>
        private sealed class Scope
        {
            public readonly ConcurrentDictionary<(string Uid, bool Stranded), Entry<List<VaultDepositScriptRow>>> ByVault = new();
            public readonly ConcurrentDictionary<(string Uid, bool Newest), Entry<VaultDepositScriptRow>> Ends = new();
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
                _owned.Ends.Clear();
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

        private static Stamp At(LiteDatabase db, string uid) =>
            new(db, BtcAttestStore.AllKeysVersion, BtcAttestStore.KeysVersionOf(uid), BtcAttestStore.Commits);

        /// <summary>Only callers needing the entire ordered history use this read.</summary>
        public static IReadOnlyList<VaultDepositScriptRow> Rows(string? scUID) => ReadRows(scUID, false);

        internal static IReadOnlyList<VaultDepositScriptRow> Stranded(string uid) => ReadRows(uid, true);

        private static IReadOnlyList<VaultDepositScriptRow> ReadRows(string? uid, bool stranded)
        {
            if (string.IsNullOrEmpty(uid)) return Array.Empty<VaultDepositScriptRow>();
            List<VaultDepositScriptRow> Read(LiteDatabase? store) => stranded
                ? BtcAttestStore.StrandedKeys(uid, store) : BtcAttestStore.ScriptRowsForVault(uid, store);
            if (Current is not { } scope || BtcAttestStore.Db is not { } db) return Read(null);
            var stamp = At(db, uid);
            if (scope.ByVault.TryGetValue((uid, stranded), out var saved) && saved.At == stamp) return saved.Value;
            var rows = Read(db);
            if ((stranded || rows.Count != 0) && !scope.Closed) scope.ByVault[(uid, stranded)] = new(stamp, rows);
            return rows;
        }

        private static VaultDepositScriptRow? End(string? uid, bool newest)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            if (Current is not { } scope || BtcAttestStore.Db is not { } db)
                return BtcAttestStore.EndKey(uid, newest, null).Key;
            var stamp = At(db, uid);
            if (scope.Ends.TryGetValue((uid, newest), out var saved) && saved.At == stamp) return saved.Value;
            var key = BtcAttestStore.EndKey(uid, newest, db).Key;
            if (key != null && !scope.Closed) scope.Ends[(uid, newest)] = new(stamp, key);
            return key;
        }

        public static VaultDepositScriptRow? CurrentKey(string? scUID) => End(scUID, true);
        internal static VaultDepositScriptRow? FirstKey(string? scUID) => End(scUID, false);

        public static bool HasScript(string? scUID, string? scriptHex) => BtcAttestStore.HasScript(scUID, scriptHex);
    }
}
