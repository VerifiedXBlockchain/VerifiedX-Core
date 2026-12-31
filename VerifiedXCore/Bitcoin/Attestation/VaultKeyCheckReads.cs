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
            public readonly ConcurrentDictionary<string, Entry<OutputKey?>> Outputs = new(StringComparer.Ordinal);
            public readonly ConcurrentDictionary<string, Entry<HashSet<string>>> Scripts = new(StringComparer.Ordinal);
            public volatile bool Closed;
        }

        private static readonly AsyncLocal<Scope?> _scope = new();

        private static Scope? Current => _scope.Value is { Closed: false } open ? open : null;

        /// <summary>
        /// Opens a check (one inside another shares the outer one's, unless it is to read all of its own: <paramref name="apart"/>);
        /// disposed, what it kept is dropped.
        /// </summary>
        public static IDisposable Open(bool apart = false)
        {
            var outer = Current;
            if (outer != null && !apart) return new Close(null, null);
            var scope = new Scope();
            _scope.Value = scope;
            return new Close(scope, outer);
        }

        private sealed class Close : IDisposable
        {
            private readonly Scope? _owned, _outer;
            public Close(Scope? owned, Scope? outer) => (_owned, _outer) = (owned, outer);
            public void Dispose()
            {
                if (_owned == null) return;
                _owned.Closed = true;
                _owned.ByVault.Clear();
                _owned.Ends.Clear();
                _owned.Watched.Clear();
                _owned.Outputs.Clear();
                _owned.Scripts.Clear();
                if (ReferenceEquals(_scope.Value, _owned)) _scope.Value = _outer;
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

        // An output can be asked about by several vaults. Keep the actual spelling of both fields:
        // membership uses the store's vault comparison, but change also asks for an exact vault id.
        internal sealed record OutputKey(string Script, string Vault);

        private static Stamp ScriptStamp(LiteDatabase db) =>
            new(db, BtcAttestStore.AllKeysVersion, BtcAttestStore.ScriptsVersion, BtcAttestStore.Commits);

        internal static bool HasOutputAnswer(string script, LiteDatabase db) =>
            Current is { } scope && scope.Outputs.TryGetValue(script.ToLowerInvariant(), out var saved) && saved.At == ScriptStamp(db);

        internal static OutputKey? AtOutput(string? script, LiteDatabase db, bool asListed = false)
        {
            if (script == null || script.Length == 0 && !asListed) return null;
            var scope = Current;
            var at = ScriptStamp(db);
            var id = script.ToLowerInvariant();
            if (scope != null && scope.Outputs.TryGetValue(id, out var saved) && saved.At == at) return saved.Value;
            // A list compares even the empty string. A direct ScriptRow lookup always skips it.
            var row = id.Length == 0 ? db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindById(id)
                : BtcAttestStore.ScriptRow(id, db);
            var answer = row is { } key ? new OutputKey(key.ScriptHex, key.SmartContractUID) : null;
            if (scope is { Closed: false }) scope.Outputs[id] = new(at, answer);
            return answer;
        }

        /// <summary>Reuse a complete list if this pass has it. For many outputs, ask the vault index
        /// only as far as the number of scripts still unknown. Read the list if it is shorter.</summary>
        internal static HashSet<string>? ListedScripts(string uid, LiteDatabase db, int unknown = 0)
        {
            var scope = Current;
            var at = ScriptStamp(db);
            if (scope != null && scope.Scripts.TryGetValue(uid, out var saved) && saved.At == at) return saved.Value;
            IReadOnlyList<VaultDepositScriptRow> rows;
            if (scope != null && scope.ByVault.TryGetValue((uid, false), out var all) && all.At == At(db, uid))
                rows = all.Value;
            else
            {
                if (unknown <= 1 || db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts)
                    .Query().Where(k => k.SmartContractUID == uid).Select("{ SmartContractUID }")
                    .Offset(unknown - 1).Limit(1).ToList().Count != 0) return null;
                rows = BtcAttestStore.ScriptRowsForVault(uid, db);
                // A later change calculation needs the exact id, even when the names compare equal.
                if (scope is { Closed: false })
                    foreach (var key in rows)
                        if (!string.IsNullOrEmpty(key.ScriptHex) && key.ScriptHex == key.ScriptHex.ToLowerInvariant())
                            scope.Outputs[key.ScriptHex] = new(at, new OutputKey(key.ScriptHex, key.SmartContractUID));
            }
            var scripts = rows.Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (scope is { Closed: false }) scope.Scripts[uid] = new(at, scripts);
            return scripts;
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
