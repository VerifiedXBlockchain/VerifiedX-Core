using System;
using System.Collections.Generic;
using System.Threading;
using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// A vault's young sats, backing and sweep fees ahead, each read once per vault for one operation (a block's apply,
    /// one validation of a block, the producer's choice, one admission) while the attest store is not written. Each walks
    /// the vault's recent coins or pinned withdrawals, and each owner debit, each transaction of a block and each waiting
    /// row read them again: a vault with many small coins made every one of them slow for every node.
    /// What is kept is what a read now would return: an entry is read again once the store has been written
    /// (<see cref="BtcAttestStore.WritesVersion"/>, which moves after every write as well as before), and for another
    /// database or height. Kept for the flow that opened the scope only (and the work it awaits), never across operations,
    /// so no other thread's half-written state reaches it. Outside a scope every call reads.
    /// </summary>
    internal static class VaultFigureReads
    {
        private sealed class Scope
        {
            public readonly Dictionary<(string Kind, string Vault, long Height), (LiteDatabase? Db, long Version, long Value)> Kept = new();
            public long Reads;
        }

        private static readonly AsyncLocal<Scope?> _scope = new();
        /// <summary>Disables the memo, so every call reads (tests).</summary>
        internal static bool OffForTests;

        /// <summary>Opens a scope for this flow; nested scopes share the outer one. Disposed, what it kept is dropped.</summary>
        public static IDisposable Open()
        {
            if (_scope.Value != null) return NoScope.Instance;
            _scope.Value = new Scope();
            return new Closer();
        }

        /// <summary>Figures read (not taken from the memo) in this flow's scope (tests).</summary>
        internal static long ReadsInScope => _scope.Value?.Reads ?? 0;

        public static long Read(string kind, string? scUID, long height, LiteDatabase? db, Func<long> read, Func<long>? versionOf = null)
        {
            var scope = _scope.Value;
            if (scope == null || OffForTests || string.IsNullOrEmpty(scUID)) { if (scope != null) scope.Reads++; return read(); }
            var key = (kind, scUID, height);
            // Kept under the store's write version, or one that moves on every write the figure can read (versionOf).
            var version = versionOf?.Invoke() ?? BtcAttestStore.WritesVersion;
            if (scope.Kept.TryGetValue(key, out var kept) && kept.Version == version && ReferenceEquals(kept.Db, db)) return kept.Value;
            scope.Reads++;
            var value = read();
            // Kept under the version read before it: a write meanwhile moves it on and the next call reads again.
            scope.Kept[key] = (db, version, value);
            return value;
        }

        private sealed class Closer : IDisposable
        {
            public void Dispose() => _scope.Value = null;
        }

        private sealed class NoScope : IDisposable
        {
            public static readonly NoScope Instance = new();
            public void Dispose() { }
        }
    }
}
