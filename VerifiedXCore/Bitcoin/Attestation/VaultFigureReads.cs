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
    /// so no other thread's half-written state reaches it, but for admissions: a scope opened for one transaction's admission
    /// alone (no block, no pool pass around it) also takes what an earlier admission read under the same version, so each
    /// owner debit sent to a node, refused ones included, does not walk the vault's coins again. A block's validation and
    /// apply and the producer's choice never take from that: what decides a block is read within its own operation. Outside
    /// a scope every call reads.
    /// </summary>
    internal static class VaultFigureReads
    {
        private sealed class Scope
        {
            public readonly Dictionary<(string Kind, string Vault, long Height), (LiteDatabase? Db, long Version, long Value)> Kept = new();
            public Dictionary<(string Vault, long Height), LockAnswer>? Locks;
            public readonly BtcWithdrawals.PayoutRows PayoutRows = new();
            public long Reads;
            public bool Admission;
            public bool Settling;
        }

        /// <summary>What admissions read, across admissions (<see cref="Open"/> with admission), under the same version rule.</summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<(string Kind, string Vault, long Height), (LiteDatabase? Db, long Version, long Value)> _acrossAdmissions = new(4_096);

        private static readonly AsyncLocal<Scope?> _scope = new();
        /// <summary>Disables the memo, so every call reads (tests).</summary>
        internal static bool OffForTests;

        /// <summary>
        /// Nested calls share the outer scope, except that <paramref name="settling"/> starts empty for one batch of
        /// waiting payments and restores the caller's scope when the batch ends.
        /// <paramref name="admission"/>: one transaction's admission, which may take what earlier admissions read (above); it
        /// counts only for a scope this call opens, never for one nested in a block's or a pool pass's.
        /// </summary>
        public static IDisposable Open(bool admission = false, bool settling = false)
        {
            var outer = _scope.Value;
            if (!settling && outer != null) return NoScope.Instance;
            _scope.Value = new Scope { Admission = admission && !settling, Settling = settling };
            return new Closer(outer);
        }

        private static volatile BtcWithdrawals.PayoutRows _admissionRows = new();

        /// <summary>
        /// The withdrawal rows this flow's scope keeps for judging payments (<see cref="BtcWithdrawals.PayoutRows"/>); null outside one. An
        /// admission's are those of the admissions before it, as long as nothing was written: they are never a block's.
        /// </summary>
        internal static BtcWithdrawals.PayoutRows? PayoutRows => _scope.Value is not { } scope ? null : scope.Admission ? _admissionRows : scope.PayoutRows;

        /// <summary>What admissions keep between them is let go; one that is at them now ends with what it has.</summary>
        internal static void ForgetAdmissionRows() => _admissionRows = new();

        /// <summary>Whether this flow's scope is one transaction's admission alone, which other threads may write beside.</summary>
        internal static bool InAdmission => _scope.Value?.Admission == true;

        /// <summary>Figures read (not taken from the memo) in this flow's scope (tests).</summary>
        internal static long ReadsInScope => _scope.Value?.Reads ?? 0;
        /// <summary>Figures read (not taken from a memo) in any scope, on every flow (tests: an admission's scope is its own).</summary>
        internal static long ReadsForTests => Interlocked.Read(ref _readsForTests);
        private static long _readsForTests;

        public static long Read(string kind, string? scUID, long height, LiteDatabase? db, Func<long> read, Func<long>? versionOf = null, bool ofCoins = false)
        {
            var scope = _scope.Value;
            if (scope == null || OffForTests || string.IsNullOrEmpty(scUID)) { if (scope != null) scope.Reads++; return read(); }
            var key = (kind, scUID, height);
            // Kept under the store's write version, or one that moves on every write the figure can read (versionOf; ofCoins: the coins' own, and that of the keys whose coins do not count).
            var version = ofCoins ? BtcAttestStore.CoinsVersion + BtcAttestStore.StrandedKeysVersion : versionOf?.Invoke() ?? BtcAttestStore.WritesVersion;
            // Settlement and recovery of waiting payments read balances anew but change no bridge locks. Young sats,
            // backing and sweep fees do not read ledger entries. In a block's regular apply keep counting ledger writes:
            // a new bridge lock changes OpenLocksOf, and only its ledger write makes SweepFeesAhead read that again.
            // Young sats are kept under a version no ledger write moves (BtcAttestStore.CoinsVersion), nor a key saved for anything but being
            // stranded: kept under every key write, a block of bookings of the owner's, each followed by a new vault, read the coins again for each.
            if (scope.Settling && !ofCoins) version -= BtcAttestStore.LedgerWrites;
            if (scope.Kept.TryGetValue(key, out var kept) && kept.Version == version && ReferenceEquals(kept.Db, db)) return kept.Value;
            // Across admissions the store itself is compared (not the argument, null for the node's own): reopened, it is another.
            var store = scope.Admission ? db ?? BtcAttestStore.Db : null;
            if (scope.Admission && _acrossAdmissions.TryGet(key, out var earlier) && earlier.Version == version && ReferenceEquals(earlier.Db, store))
            {
                scope.Kept[key] = (db, version, earlier.Value);
                return earlier.Value;
            }
            scope.Reads++;
            Interlocked.Increment(ref _readsForTests);
            var value = read();
            // Kept under the version read before it: a write meanwhile moves it on and the next call reads again.
            scope.Kept[key] = (db, version, value);
            if (scope.Admission) _acrossAdmissions.Set(key, (store, version, value));
            return value;
        }

        private readonly record struct LockAnswer(LiteDatabase Db, long Version, string? Refusal);
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<(string Vault, long Height), LockAnswer> _admissionLocks = new(4_096);

        // Keep the exact message, including the first key named, or a successful check.
        internal static string? LockRefusal(string vault, long height, LiteDatabase? db, Func<string?> read)
        {
            var scope = _scope.Value;
            if (scope == null || OffForTests) return read();
            var store = db ?? BtcAttestStore.Db;
            var version = BtcAttestStore.HeldKeyVersion;
            var key = (vault, height);
            var locks = scope.Locks ??= new();
            bool Current(LockAnswer entry) => entry.Version == version && ReferenceEquals(entry.Db, store);
            if (locks.TryGetValue(key, out var kept) && Current(kept)) return kept.Refusal;
            if (scope.Admission && _admissionLocks.TryGet(key, out var earlier) && Current(earlier))
            {
                locks[key] = earlier;
                return earlier.Refusal;
            }
            var answer = new LockAnswer(store, version, read());
            locks[key] = answer;
            if (scope.Admission) _admissionLocks.Set(key, answer);
            return answer.Refusal;
        }

        private sealed class Closer : IDisposable
        {
            private readonly Scope? _outer;

            public Closer(Scope? outer) => _outer = outer;

            public void Dispose() => _scope.Value = _outer;
        }

        private sealed class NoScope : IDisposable
        {
            public static readonly NoScope Instance = new();
            public void Dispose() { }
        }
    }
}
