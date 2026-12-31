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
    /// alone (no block, no pool pass around it) also takes what an earlier admission read at the same tip, as long as
    /// nothing of that vault was written, and one of them reads it for all that wait: so each owner debit sent to a node,
    /// refused ones included, does not walk the vault's coins again, also beside a block that writes other vaults' coins. What a block's own
    /// apply writes of the vault counts from the end of that apply on (<see cref="ForABlocksWrites"/>). A block's validation and
    /// apply and the producer's choice never take from that: what decides a block is read within its own operation, but for
    /// the young sats, which those share among themselves while the store itself says that the rows are the same
    /// (<see cref="Judged"/>). Outside a scope every call reads.
    /// </summary>
    internal static class VaultFigureReads
    {
        private sealed class Scope
        {
            public readonly Dictionary<(string Kind, string Vault, long Height), (LiteDatabase? Db, long Version, long Value)> Kept = new();
            public Dictionary<(string Vault, long Height), LockAnswer>? Locks;
            public readonly BtcWithdrawals.PayoutRows PayoutRows = new();
            public BtcAttestStore.KeyLists KeyLists = new();
            public long Reads;
            public bool Admission;
            public bool Settling;
            public bool Ended;
            public Booking? Booking;
            public long BookedPayments;
            public long BookedRequests;
        }

        /// <summary>What admissions read, across admissions (<see cref="Open"/> with admission), under the same version rule.</summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<(string Kind, string Vault, long Height), (LiteDatabase? Db, long Version, long Value)> _acrossAdmissions = new(4_096);

        /// <summary>
        /// A store's young sats, as the steps of its blocks read them: the producer's choice, its check of what it built, a caster's before it
        /// signs and a node's before it takes the block judge the state after the same block, and each read the same coins again.
        /// </summary>
        /// <remarks>
        /// What is kept is what a read now gives every thread. The store tells that itself (<see cref="VerifiedXCore.Data.StoreRoom.CollectionRevision"/>), whoever
        /// writes and however a transaction ends, with nothing for the writer to note: each write of the rows the figure is made of moves the
        /// revision, and so does the end of the transaction it is in, by a commit or taken back. While such a transaction is open its rows are its
        /// thread's alone, and inside any transaction rows can be older ones: the figure is neither taken nor kept then, so an apply never sees a
        /// check's figure over its own rows, nor a check an apply's. A rollback with nothing written (a refused block) moves nothing. A store
        /// opened again starts with none.
        /// </remarks>
        private sealed class Judged
        {
            private readonly VerifiedXCore.Data.StoreRoom.CollectionRevision _rows;
            private readonly VerifiedXCore.Utilities.TwoGenerationCache<string, ((long Rows, long Rule, int Depth) At, long Sats)> _young = new(4_096);

            public Judged(VerifiedXCore.Data.StoreRoom.CollectionRevision rows) => _rows = rows;

            private (long, long, int) Now => (_rows.Version, Globals.VaultMadeWithinInputsHeight, BtcAttestRules.Depth);

            public long Read(string vault, Func<long> read)
            {
                if (!_rows.SameForAll) return read();
                var at = Now;
                BeforeTakingForTests?.Invoke();
                if (_young.TryGet(vault, out var kept) && kept.At == at)
                {
                    TakenForTests?.Invoke(vault, kept.Sats, read);
                    return kept.Sats;
                }
                var sats = read();
                // Nothing was written from before the first row was read until after the last: it is no figure of rows from before and after a write,
                // which a step that looked at the store before that write could still take.
                if (_rows.SameForAll && Now == at) _young.Set(vault, (at, sats));
                return sats;
            }

            public void Forget() => _young.Clear();
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, Judged> _judged = new();

        /// <summary>Shares the young sats of <paramref name="db"/> from here on. A store opened without the node's own wrapper has none to share.</summary>
        internal static void Watch(LiteDatabase db, VerifiedXCore.Data.StoreRoom.CollectionRevision rows) => _judged.AddOrUpdate(db, new Judged(rows));

        /// <summary>Test seam: runs when a step has seen what the store holds, before it looks for an earlier step's figure of it.</summary>
        internal static Action? BeforeTakingForTests;

        /// <summary>Test seam: told of each figure a step takes from an earlier one, with what reads it anew.</summary>
        internal static Action<string, long, Func<long>>? TakenForTests;

        internal static void ForgetJudgedForTests()
        {
            if (BtcAttestStore.Db is { } db && _judged.TryGetValue(db, out var judged)) judged.Forget();
        }

        private static readonly AsyncLocal<Scope?> _scope = new();
        /// <summary>Disables the memo, so every call reads (tests).</summary>
        internal static bool OffForTests;

        /// <summary>
        /// Nested calls share the outer scope, except that <paramref name="settling"/> starts empty for one batch of
        /// waiting payments and restores the caller's scope when the batch ends.
        /// <paramref name="admission"/>: one transaction's admission, which may take what earlier admissions read (above); it
        /// counts only for a scope this call opens, never for one nested in a block's or a pool pass's.
        /// Work that an operation left running can open one once that operation has ended: it is an operation of its own then.
        /// </summary>
        public static IDisposable Open(bool admission = false, bool settling = false)
        {
            var outer = _scope.Value;
            var within = outer is { Ended: false };
            if (!settling && within) return NoScope.Instance;
            var scope = new Scope { Admission = admission && !settling, Settling = settling };
            if (within) scope.KeyLists = outer!.KeyLists; // these follow every write by themselves
            _scope.Value = scope;
            return new Closer(scope, outer, ownLists: !within);
        }

        /// <summary>
        /// The withdrawal rows this flow's scope keeps for judging payments (<see cref="BtcWithdrawals.PayoutRows"/>); null outside one, and for an
        /// admission, which shares those of the admissions before it (<see cref="BtcWithdrawals.AdmissionRows"/>).
        /// </summary>
        internal static BtcWithdrawals.PayoutRows? PayoutRows => _scope.Value is { Admission: false } scope ? scope.PayoutRows : null;

        /// <summary>The lists of the vaults' keys and their coins that this flow's scope keeps; null outside one.</summary>
        internal static BtcAttestStore.KeyLists? KeyLists => OffForTests ? null : _scope.Value?.KeyLists;

        /// <summary>Whether this flow's scope is one transaction's admission alone, which other threads may write beside.</summary>
        internal static bool InAdmission => _scope.Value?.Admission == true;

        /// <summary>Figures read (not taken from the memo) in this flow's scope (tests).</summary>
        internal static long ReadsInScope => _scope.Value?.Reads ?? 0;
        /// <summary>Figures read (not taken from a memo) in any scope, on every flow (tests: an admission's scope is its own).</summary>
        internal static long ReadsForTests => Interlocked.Read(ref _readsForTests);
        private static long _readsForTests;

        // The transfer check and its comparison with another waiting send share this same entry.
        // Of the key writes only a change of stranded status affects which young coins count.
        private static long YoungVersion => unchecked(BtcAttestStore.CoinsVersion + BtcAttestStore.StrandedKeysVersion + Interlocked.Read(ref _coinCommits));
        private static long _coinCommits;
        [ThreadStatic] private static (long All, long OfCoins) _writtenAtCommit;

        /// <summary>
        /// This thread's writes to all databases are committed together (DbContext.Commit): the genesis block, and what is written at the start of a
        /// node. Until now every other thread read the rows as they were before them: what an admission kept of those ends here. An ordinary block
        /// does not come here: its vault rows are committed singly or in small groups, each of which drops the vault's figures after its own
        /// commit (BtcAttestStore). A commit with nothing written on its own thread ends nothing.
        /// </summary>
        internal static void Committed()
        {
            var written = (BtcAttestStore.WritesOnThisThread, BtcAttestStore.CoinWritesOnThisThread);
            if (written == _writtenAtCommit) return;
            if (written.CoinWritesOnThisThread != _writtenAtCommit.OfCoins) Interlocked.Increment(ref _coinCommits);
            _writtenAtCommit = written;
            EveryVaultChanged(BtcAttestStore.Db);
        }

        public static long Read(string kind, string? scUID, long height, LiteDatabase? db, Func<long> read, Func<long>? versionOf = null, bool ofCoins = false)
        {
            var scope = _scope.Value;
            // Many admissions can be under way, each until its turn or an answer from elsewhere comes: none holds a vault's keys meanwhile.
            if (scope?.Admission == true && !OffForTests)
            {
                var figureOf = read;
                read = () => { try { return figureOf(); } finally { scope.KeyLists.LetGo(); } };
            }
            if (scope == null || OffForTests || string.IsNullOrEmpty(scUID)) { if (scope != null) scope.Reads++; return read(); }
            if (scope.Admission && db == null && BtcAttestStore.Db is { } storeForTransfer && Globals.LastBlock is { } tip)
            {
                var figures = _transfers.GetValue(storeForTransfer, d => new(4_096, StringComparer.Create(d.Collation.Culture, d.Collation.SortOptions)));
                TransferFigures? entry;
                lock (figures)
                {
                    if (!figures.TryGet(scUID, out entry) || entry == null || entry.Vault != scUID
                        || entry.Tip != tip.Hash || entry.Height != tip.Height)
                    {
                        entry = new TransferFigures(scUID, tip.Hash, tip.Height);
                        figures.Set(scUID, entry);
                    }
                }
                // Wait only for this vault's read. Writers can discard the entry without waiting for it.
                lock (entry.Values)
                {
                    if (entry.Values.TryGetValue((kind, height), out var known)) return known;
                    // Young sats outlast the tip: what any admission read of them holds until a coin, a key's stranded status or Bitcoin's height changes.
                    var coins = YoungVersion;
                    if (ofCoins && _acrossAdmissions.TryGet((kind, scUID, height), out var young) && young.Version == coins && ReferenceEquals(young.Db, storeForTransfer))
                        return entry.Values[(kind, height)] = young.Value;
                    scope.Reads++;
                    Interlocked.Increment(ref _readsForTests);
                    var figure = entry.Values[(kind, height)] = read();
                    if (ofCoins) _acrossAdmissions.Set((kind, scUID, height), (storeForTransfer, coins, figure));
                    return figure;
                }
            }
            var key = (kind, scUID, height);
            // Kept under the store's write version, or one that moves on every write the figure can read (versionOf; ofCoins: the coins and which keys are stranded).
            var version = ofCoins ? YoungVersion : versionOf?.Invoke() ?? BtcAttestStore.WritesVersion;
            // Settlement and recovery of waiting payments read balances anew but change no bridge locks. Young sats,
            // backing and sweep fees do not read ledger entries. In a block's regular apply keep counting ledger writes:
            // a new bridge lock changes OpenLocksOf, and only its ledger write makes SweepFeesAhead read that again.
            // The coin version already excludes all these writes. Subtracting them could hide a later credit.
            if (!ofCoins)
            {
                if (scope.Settling) version -= BtcAttestStore.LedgerWrites;
                // Ledger, payment and spent-holder writes never affect the inputs, even inside a booking.
                version -= scope.BookedPayments + (scope.Booking?.PaymentWrites ?? 0);
                if (kind == "sweepfees") version -= scope.BookedRequests;
            }
            if (scope.Kept.TryGetValue(key, out var kept) && kept.Version == version && ReferenceEquals(kept.Db, db)) return kept.Value;
            // Across admissions the store itself is compared (not the argument, null for the node's own): reopened, it is another.
            var store = scope.Admission ? db ?? BtcAttestStore.Db : null;
            if (scope.Admission && _acrossAdmissions.TryGet(key, out var earlier) && earlier.Version == version && ReferenceEquals(earlier.Db, store))
            {
                scope.Kept[key] = (db, version, earlier.Value);
                return earlier.Value;
            }
            long Counted()
            {
                scope.Reads++;
                Interlocked.Increment(ref _readsForTests);
                return read();
            }
            var value = ofCoins && !scope.Admission && (db ?? BtcAttestStore.Db) is { } judgedIn && _judged.TryGetValue(judgedIn, out var judged)
                ? judged.Read(scUID, Counted) : Counted();
            // Kept under the version read before it: a write meanwhile moves it on and the next call reads again.
            // A booked request can be briefly fixed inside its booking. Never keep an intermediate answer.
            if (scope.Booking == null) scope.Kept[key] = (db, version, value);
            if (scope.Admission) _acrossAdmissions.Set(key, (store, version, value));
            return value;
        }

        // Admissions alone can reuse a vault's three inputs at the same tip, whatever kind of transaction asks. Balances,
        // pending sends and completed withdrawals are still read for each. Keep spelling exact on read,
        // but invalidate every spelling the store considers equal. A racing read fills only its old entry.
        private sealed record TransferFigures(string Vault, string? Tip, long Height)
        {
            public readonly Dictionary<(string Kind, long Height), long> Values = new();
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase,
            VerifiedXCore.Utilities.TwoGenerationCache<string, TransferFigures?>> _transfers = new();

        /// <summary>
        /// Rows a vault's figures are made of were written (none named: of any vault): what admissions keep of it ends here, or with the block whose
        /// apply wrote them (<see cref="ForABlocksWrites"/>). <paramref name="replaced"/>: a wipe or a restore, which ends it at once in any case.
        /// </summary>
        internal static void TransferInputsChanged(LiteDatabase? db, string? vault = null, bool replaced = false)
        {
            if (db == null) return;
            if (_blockWrites.Value is { } block && block.Note(db, vault) && !replaced) return;
            Drop(db, vault);
        }

        /// <summary>Rows of every vault may have changed (a wipe, a restore, writes taken back): nothing that admissions keep stands.</summary>
        internal static void EveryVaultChanged(LiteDatabase? db)
        {
            TransferInputsChanged(db, replaced: true);
            BtcWithdrawals.AdmissionRows.Drop(db, null);
        }

        /// <summary>
        /// Withdrawal rows, payments or a key of the vault were written, or places of its coins: what admissions keep of its rows
        /// (<see cref="BtcWithdrawals.AdmissionRows"/>) ends here, or with the block whose apply wrote them, as for <see cref="TransferInputsChanged"/>.
        /// </summary>
        internal static void PayoutRowsChanged(LiteDatabase db, string? vault)
        {
            if (string.IsNullOrEmpty(vault) || _blockWrites.Value is { } block && block.NoteRows(db, vault)) return;
            BtcWithdrawals.AdmissionRows.Drop(db, vault);
        }

        private static void Drop(LiteDatabase db, string? vault)
        {
            if (!_transfers.TryGetValue(db, out var figures)) return;
            lock (figures)
            {
                if (string.IsNullOrEmpty(vault)) figures.Clear();
                else if (figures.TryGet(vault, out var entry) && entry != null) figures.Set(vault, null);
            }
        }

        /// <summary>
        /// Opened around the writes of one block's apply. A block can write a vault hundreds of times, and each write ended what admissions keep of
        /// it: the next one went through all the vault has fixed again, beside the block. Until this is closed they keep what the first of them read
        /// at this tip, as if they had come a moment earlier, and the vaults written are let go together when it is: the block was applied, or
        /// not in full, or its apply threw.
        /// </summary>
        /// <remarks>
        /// For admissions alone. The block, its check and the producer's choice take nothing from there, and what is admitted is judged again before
        /// it goes into a block. A figure first read between two writes of the block is let go with the rest: every vault written is noted, whether
        /// something is kept of it then or not. Only this flow's writes wait. Another's end it at once, and so do those of work that a block
        /// started and that goes on after it.
        /// </remarks>
        internal static IDisposable ForABlocksWrites()
        {
            if (_blockWrites.Value is { Closed: false }) return NoScope.Instance;
            var writes = new BlockWrites();
            _blockWrites.Value = writes;
            return writes;
        }

        private static readonly AsyncLocal<BlockWrites?> _blockWrites = new();

        /// <summary>Test seam: runs in a block's flow after each write of a vault it noted, with the vault, or null for all.</summary>
        internal static Action<string?>? NotedForTests;

        private sealed class BlockWrites : IDisposable
        {
            private readonly HashSet<(LiteDatabase Db, string? Vault)> _written = new();
            private readonly HashSet<(LiteDatabase Db, string Vault)> _rows = new();
            public bool Closed { get; private set; }

            /// <summary>False once closed: the write ends what is kept by itself.</summary>
            public bool Note(LiteDatabase db, string? vault)
            {
                lock (_written)
                {
                    if (Closed) return false;
                    _written.Add((db, string.IsNullOrEmpty(vault) ? null : vault));
                }
                NotedForTests?.Invoke(vault);
                return true;
            }

            /// <summary>The same for the vault's rows (<see cref="PayoutRowsChanged"/>).</summary>
            public bool NoteRows(LiteDatabase db, string vault)
            {
                lock (_written)
                {
                    if (Closed) return false;
                    if (_rows.Add((db, vault))) BtcWithdrawals.AdmissionRows.WrittenByABlock(db, vault);
                    return true;
                }
            }

            public void Dispose()
            {
                lock (_written) Closed = true; // a write noted before this is let go below, one after it by itself
                if (ReferenceEquals(_blockWrites.Value, this)) _blockWrites.Value = null;
                foreach (var (db, vault) in _written) Drop(db, vault);
                foreach (var (db, vault) in _rows) BtcWithdrawals.AdmissionRows.Drop(db, vault);
                _written.Clear();
                _rows.Clear();
            }
        }

        // A request that was not fixed can be briefly pinned to an already spent payment, then settled.
        // Only after settlement is that pin gone again. Count just those writes whose effects
        // they do not read. Any other write (including another flow's or a bridge lock) still moves
        // the version past the one expected here. The owner's ledger and add-backs are read each time.
        internal sealed class Booking : IDisposable
        {
            private readonly Scope? _owner;
            internal readonly string Reference;
            internal long PaymentWrites;
            internal long RequestWrites;

            internal Booking(string reference)
            {
                Reference = reference;
                if (_scope.Value is { Admission: false, Settling: false, Booking: null } scope)
                {
                    _owner = scope;
                    scope.Booking = this;
                }
            }

            internal bool Settled;

            public void Dispose()
            {
                if (_owner == null) return;
                _owner.Booking = null;
                if (!Settled) return;
                _owner.BookedPayments += PaymentWrites;
                _owner.BookedRequests += RequestWrites;
            }
        }

        internal static Booking? CurrentBooking => _scope.Value?.Booking;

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
            private readonly Scope _of;
            private readonly Scope? _outer;
            private readonly bool _ownLists;

            public Closer(Scope of, Scope? outer, bool ownLists) => (_of, _outer, _ownLists) = (of, outer, ownLists);

            public void Dispose()
            {
                _scope.Value = _outer;
                _of.Ended = true;
                if (_ownLists) _of.KeyLists.LetGo(ended: true); // what it left running still has the scope
            }
        }

        private sealed class NoScope : IDisposable
        {
            public static readonly NoScope Instance = new();
            public void Dispose() { }
        }
    }
}
