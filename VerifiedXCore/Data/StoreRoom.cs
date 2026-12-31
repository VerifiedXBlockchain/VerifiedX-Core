using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// The room in one of this node's stores. A store takes a hundred open queries and writes at a time and refuses the next, whoever asks
    /// (<see cref="StateData.IsStoreFull"/>). Every store is opened through this (<see cref="DbContext"/>), so what it says holds for each
    /// route there is and each that comes:
    /// What a request to this node asks for (<see cref="UseStoreRoom"/>: its API, its validator port, its peers) has <see cref="MostOfRequests"/>
    /// rooms. A look-up inside another, which holds a room already, and a write, which holds its collection against all others, find up to
    /// <see cref="MostOfRequestsInAll"/>, and a caller that holds no room in the store finds one up to half way there: whoever asks for a
    /// lot has taken the share, and leaves the others some. The next look-up waits for a room, those of the caller with the fewest first; a write never waits.
    /// A request may hold a lock while it waits, one this node needs to sign or to take a block, with others behind it that wait with it next.
    /// So requests wait no longer than <see cref="RequestWaitMs"/> from when the first found no room, all of them together, and are refused
    /// from then on as a full store refuses them, until there was room for all for a while.
    /// What judges, applies, replays or takes back a block (<see cref="ForABlock"/>) and is refused all the same asks again, for at most
    /// <see cref="PatienceMs"/>: nothing was done yet when a store refuses, and a room is free again in a moment. A store that stays full is
    /// a fault of this node, as before. Requests get no room in it meanwhile.
    /// What this node does with neither around it asks the store as it always did.
    /// This node's own handling: no block or transaction means anything else by it.
    /// </summary>
    internal sealed class StoreRoom : ILiteEngine, ILogWait
    {
        /// <summary>How many of a store's hundred rooms requests take. (Tests lower it.)</summary>
        internal static int MostOfRequests = 75;

        /// <summary>As <see cref="MostOfRequests"/>, with their writes and their look-ups inside others. (Tests lower it.)</summary>
        internal static int MostOfRequestsInAll = 90;

        /// <summary>The most requests waiting for a room, in all stores: each holds a thread. (Tests lower it.)</summary>
        internal static int MostWaiting = 512;

        /// <summary>How long requests wait for a room, all together: from when the first found none, in any store. (Tests change it.)</summary>
        internal static int RequestWaitMs = 200;

        /// <summary>Once none was without a room for so long, they wait again.</summary>
        private const int CalmMs = 1_000;

        /// <summary>How long a block's work waits for a store that is full. (Tests lower it.)</summary>
        internal static int PatienceMs = 10_000;

        /// <summary>How often who waits looks whether it still may.</summary>
        private const int LookMs = 50;

        /// <summary>How long requests' new reads and writes of a store wait at most while its log is moved. (Tests change it.)</summary>
        internal static int LogMoveHoldMs = 200;

        /// <summary>How far past the engine's own limit a store's log grows before requests make way for its move: so many times the limit.</summary>
        private const int LogFarPastTimes = 2;

        /// <summary>Test seam: runs in a request's query that has its room and is open, with the collection it asks.</summary>
        internal static Action<string>? OpenForTests;

        /// <summary>What a store says that has no room, said here: to a request, or once a block's patience ran out.</summary>
        internal sealed class NoRoom : LiteException
        {
            public NoRoom() : base(0, StateData.StoreFullMessage) { }
        }

        // ── Whose work a flow does ───────────────────────────────────────────────────────────────

        private sealed class Work : IDisposable
        {
            private readonly Work? _outer;
            /// <summary>The request's caller; null for a block's work.</summary>
            public readonly string? Caller;
            private int _ended;

            public Work(string? caller)
            {
                (_outer, Caller) = (Live, caller);
                Flow.Value = this;
            }

            /// <summary>
            /// The one a flow does now. Work that goes on after what began it ended, on a copy of its flow, is no longer that one's; and what
            /// a block's work left running is this node's own, not a request's of the peer that brought the block and is still connected.
            /// </summary>
            public static Work? Live
            {
                get
                {
                    var (work, ofABlock) = (Flow.Value, false);
                    while (work != null && Volatile.Read(ref work._ended) == 1) (work, ofABlock) = (work._outer, ofABlock || work.Caller == null);
                    return ofABlock && work?.Caller != null ? null : work;
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _ended, 1) == 1) return;
                Flow.Value = _outer;
            }
        }

        private static readonly AsyncLocal<Work?> Flow = new();

        /// <summary>What is asked on this flow until disposed judges, applies, replays or takes back a block, whoever began it.</summary>
        public static IDisposable ForABlock() => new Work(null);

        /// <summary>What is asked on this flow until disposed is asked for a request of <paramref name="caller"/>'s.</summary>
        internal static IDisposable ForARequest(string caller) => new Work(caller);

        /// <summary>Goes first in every host that answers others: what its routes and hubs ask the stores is a request's.</summary>
        public static void UseStoreRoom(IApplicationBuilder app) => app.Use(async (HttpContext context, Func<Task> next) =>
        {
            using var request = ForARequest(RemoteIp.Group(context.Connection.RemoteIpAddress) ?? "");
            await next();
        });

        private static readonly object Crowd = new();
        private static long _crowdedSince, _crowdedLast = -CalmMs;

        /// <summary>Whether a request that finds no room may wait for one, still: see <see cref="RequestWaitMs"/>.</summary>
        private static bool RequestsMayWait()
        {
            lock (Crowd)
            {
                var now = Environment.TickCount64;
                if (now - _crowdedLast >= CalmMs) _crowdedSince = now;
                _crowdedLast = now;
                return now - _crowdedSince < RequestWaitMs;
            }
        }

        /// <summary>As if there had been room for all for a while (tests).</summary>
        internal static void CalmForTests() { lock (Crowd) _crowdedLast = -CalmMs; }

        // ── The room requests take ───────────────────────────────────────────────────────────────

        /// <summary>The rooms the requests' work on one thread holds, in any store.</summary>
        private sealed class Here { public int Rooms, Writes; }

        [ThreadStatic] private static Here? _here;

        private sealed class Waiting
        {
            public string Caller = "";
            public bool Inner; // inside a look-up that holds a room
            public readonly TaskCompletionSource<bool> Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly ILiteEngine _store;
        private readonly object _gate = new();
        private readonly Dictionary<string, int> _callers = new(StringComparer.Ordinal); // the rooms each caller's requests hold
        private readonly List<Waiting> _line = new();
        private readonly ThreadLocal<Room?> _transaction = new(); // that of the write or transaction a request has open on this thread
        private static int _waiting; // in every store's line
        private int _ofRequests;
        private int _blocksWaiting;
        private long _fullSince; // since when no query or write found room; 0: the last one did

        // What is derived in memory from some collections can watch them, including writes through the
        // underlying LiteDatabase API. No extra store query is needed to test its revision.
        internal sealed class CollectionRevision
        {
            private readonly string[] _names;
            private long _version;
            private int _pending;
            // With byId: the version each document was last written at, whole from the version _from on.
            // Kept in two parts: when the later one is full it takes the place of the earlier one, so the last MostWritten are always told.
            private Dictionary<BsonValue, long>? _written;
            private Dictionary<BsonValue, long> _earlier = new();
            private long _from, _writtenFrom;
            private readonly object _byIdLock = new();
            /// <summary>The documents whose writes are told apart at the least, twice as many at the most; after more, and after a write that names none, any may have changed.</summary>
            internal const int MostWritten = 10_000;

            public CollectionRevision(params string[] names) : this(names, false) { }
            public CollectionRevision(string name, bool byId) : this(new[] { name }, byId) { }
            public CollectionRevision(string[] names, bool byId) => (_names, _written) = (names, byId ? new() : null);
            public bool Watches(string name) => Array.Exists(_names, n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            public long Version => Interlocked.Read(ref _version);
            // Null outside an explicit transaction. A transaction can hold an older view even before its first write.
            internal ThreadLocal<bool?> TransactionWrite { get; } = new();
            public bool Pending => Volatile.Read(ref _pending) != 0;
            /// <summary>Whether this thread reads the rows every other does: it has no transaction open, and nothing written here waits for its commit or rollback.</summary>
            public bool SameForAll => !TransactionWrite.Value.HasValue && !Pending;
            public bool ById => _written != null;
            /// <summary>The collection was written: the documents <paramref name="ids"/>, or any.</summary>
            public void Changed(IReadOnlyCollection<BsonValue>? ids = null)
            {
                if (_written == null)
                {
                    Interlocked.Increment(ref _version);
                    return;
                }
                lock (_byIdLock)
                {
                    var version = Interlocked.Increment(ref _version);
                    if (ids == null || ids.Count > MostWritten || ids.Any(id => id.IsNull)) // without an id: the store gives it one
                    {
                        _written.Clear();
                        _earlier.Clear();
                        _from = _writtenFrom = version;
                        return;
                    }
                    if (_written.Count + ids.Count > MostWritten)
                    {
                        (_earlier, _written) = (_written, _earlier);
                        _written.Clear();
                        (_from, _writtenFrom) = (_writtenFrom, version);
                    }
                    foreach (var id in ids) _written[id] = version;
                }
            }

            /// <summary>The version now, and with byId the documents written after <paramref name="version"/>; null when any may have been.</summary>
            public (long Version, BsonValue[]? Ids) Since(long version)
            {
                if (_written == null) return (Version, null);
                lock (_byIdLock)
                    return (Version, version < _from ? null : _earlier.Where(w => w.Value > version && !_written.ContainsKey(w.Key)).Concat(_written.Where(w => w.Value > version)).Select(w => w.Key).ToArray());
            }

            // A different reader still sees the committed collection while one explicit writer
            // is editing it. Stop offering that version *before* entering the engine to commit.
            // A standalone write commits inside the write call, so has no such interval.
            private long? _beforeWrite;
            internal long? CommittedVersion
            {
                get
                {
                    if (_written == null || TransactionWrite.Value.HasValue) return null;
                    lock (_byIdLock) return Pending ? _beforeWrite : Version;
                }
            }

            public void BeginWrite()
            {
                if (_written == null) { Interlocked.Increment(ref _pending); return; }
                lock (_byIdLock)
                    _beforeWrite = Interlocked.Increment(ref _pending) == 1 && TransactionWrite.Value == false ? Version : null;
            }

            internal void EndingTransaction()
            {
                if (_written != null && TransactionWrite.Value == true)
                    lock (_byIdLock) _beforeWrite = null;
            }

            public void EndWrite()
            {
                // A standalone write already moved the version after committing. Only an
                // explicit transaction needs another step when its private view ends.
                if (TransactionWrite.Value == true) Interlocked.Increment(ref _version);
                Interlocked.Decrement(ref _pending);
            }

            /// <summary>This thread's transaction is no longer open, however it ended.</summary>
            internal void TransactionEnded()
            {
                if (TransactionWrite.Value == true) EndWrite();
                TransactionWrite.Value = null;
            }
        }

        private readonly CollectionRevision[] _watched;

        public StoreRoom(ILiteEngine store, params CollectionRevision[] watched)
        {
            _store = store;
            _watched = watched;
            if (store is LiteEngine engine) (_logLength, _inTransaction, _moveLog) = LogOf(engine);
        }

        /// <summary>The rooms requests hold in this store and how many wait for one, now (tests).</summary>
        internal (int Rooms, int Waiting) NowForTests { get { lock (_gate) return (_ofRequests, _line.Count); } }

        /// <summary>A room a request holds, until its query or write ended. One nobody ended is given back once nothing holds it any more.</summary>
        private sealed class Room : IDisposable
        {
            private readonly StoreRoom _in;
            private readonly string _caller;
            private readonly Here _of;
            private readonly bool _write;
            private int _left;

            public Room(StoreRoom store, string caller, Here of, bool write)
            {
                (_in, _caller, _of, _write) = (store, caller, of, write);
                Interlocked.Increment(ref of.Rooms);
                if (write) Interlocked.Increment(ref of.Writes);
            }

            ~Room() => Leave();

            public void Dispose()
            {
                Leave();
                GC.SuppressFinalize(this);
            }

            private void Leave()
            {
                if (Interlocked.Exchange(ref _left, 1) == 1) return;
                Interlocked.Decrement(ref _of.Rooms);
                if (_write) Interlocked.Decrement(ref _of.Writes);
                lock (_in._gate)
                {
                    _in._ofRequests--;
                    if (--_in._callers[_caller] == 0) _in._callers.Remove(_caller);
                    _in.LetIn();
                }
            }
        }

        /// <summary>How many rooms may be taken for <paramref name="caller"/> to have one, which holds others here or none. (Under the gate.)</summary>
        private int Most(string caller, bool more) => Volatile.Read(ref _blocksWaiting) > 0 ? 0 : more ? MostOfRequestsInAll
            : _callers.ContainsKey(caller) ? MostOfRequests : (MostOfRequests + MostOfRequestsInAll + 1) / 2;

        /// <summary>A room for a request's query or write. Throws what a full store throws when there is none for it, in time.</summary>
        private Room Enter(string caller, bool write)
        {
            var here = _here ??= new();
            if (here.Rooms == 0 && !_logMoveOver.IsSet) WaitForLogMove(caller);
            Waiting? waiting = null;
            lock (_gate)
            {
                var inner = here.Rooms > 0;
                if (_ofRequests < Most(caller, inner || write)) Take(caller);
                else if (write || here.Writes > 0 || !RequestsMayWait() || !HasPlaceInLine(caller)) throw new NoRoom();
                else _line.Add(waiting = new Waiting { Caller = caller, Inner = inner });
            }
            if (waiting != null) WaitFor(waiting);
            return new Room(this, caller, here, write);
        }

        /// <summary>
        /// Takes a place in the line, given back by <see cref="Leave(Waiting)"/>. One caller's do not fill it: one with none in it finds a
        /// place while there is any. The places are those of all stores together, and each store asks under its own lock: looked up and
        /// taken in one step, so that no two take the same.
        /// </summary>
        private bool HasPlaceInLine(string caller)
        {
            var ofCaller = _line.Count(w => w.Caller == caller);
            while (true)
            {
                var waiting = Volatile.Read(ref _waiting);
                if (ofCaller >= MostWaiting - waiting) return false;
                if (Interlocked.CompareExchange(ref _waiting, waiting + 1, waiting) == waiting) return true;
            }
        }

        private void Take(string caller)
        {
            _ofRequests++;
            _callers[caller] = _callers.GetValueOrDefault(caller) + 1;
        }

        private void WaitFor(Waiting waiting)
        {
            ContractRequestReads.Threads(1); // nothing else this node does waits for a thread because of it
            try
            {
                while (!waiting.Turn.Task.Wait(LookMs))
                    lock (_gate)
                    {
                        if (waiting.Turn.Task.IsCompleted || RequestsMayWait()) continue;
                        Leave(waiting);
                        throw new NoRoom();
                    }
            }
            finally { ContractRequestReads.Threads(-1); }
        }

        private void Leave(Waiting waiting)
        {
            _line.Remove(waiting);
            Interlocked.Decrement(ref _waiting);
        }

        /// <summary>
        /// Lets in who waits while there is room: a look-up inside another first, then those of the caller with the fewest rooms, in turn.
        /// While the log is moved only the look-ups inside others (<see cref="MoveLogIfFarPast"/>); the rest once it is over.
        /// </summary>
        private void LetIn()
        {
            while (_line.Count > 0)
            {
                var next = _line.MinBy(w => (!w.Inner, _callers.GetValueOrDefault(w.Caller)))!;
                if (_ofRequests >= Most(next.Caller, next.Inner) || (!next.Inner && !_logMoveOver.IsSet)) return;
                Leave(next);
                Take(next.Caller);
                next.Turn.SetResult(true);
            }
        }

        // ── A block's patience ───────────────────────────────────────────────────────────────────

        [ThreadStatic] private static bool _asksAgain;

        /// <summary>
        /// Whether <paramref name="refusal"/>, a store's that is full, is no answer yet, as it is thrown on this thread: a block's work asks
        /// again (<see cref="NodeStateFaultException"/> notes a refusal as it is thrown, whoever catches it).
        /// </summary>
        internal static bool IsAskedAgain(Exception refusal) => _asksAgain && refusal is not NoRoom;

        private T AskForABlock<T>(Func<T> ask)
        {
            var (began, waits) = (0L, false);
            try
            {
                while (true)
                {
                    var outer = _asksAgain;
                    _asksAgain = true;
                    try { return Found(ask()); }
                    catch (LiteException ex) when (ex is not NoRoom && StateData.IsStoreFull(ex)) { }
                    finally { _asksAgain = outer; }

                    var now = Environment.TickCount64;
                    if (!waits)
                    {
                        (began, waits) = (now, true);
                        Interlocked.Increment(ref _blocksWaiting);
                    }
                    var full = Interlocked.CompareExchange(ref _fullSince, now, 0);
                    // Full for so long already: it is not waited for once more by each step.
                    if (now - began >= PatienceMs || (full != 0 && now - full >= PatienceMs)) throw new NoRoom();
                    Thread.Sleep(5);
                }
            }
            finally
            {
                if (waits)
                {
                    Interlocked.Decrement(ref _blocksWaiting);
                    lock (_gate) LetIn();
                }
            }
        }

        private T Found<T>(T answer)
        {
            if (Volatile.Read(ref _fullSince) != 0) Volatile.Write(ref _fullSince, 0);
            return answer;
        }

        // ── The store's log ──────────────────────────────────────────────────────────────────────

        // The engine moves its log into the data file after a commit only while nobody reads the store, and gives up at once otherwise:
        // reads that overlap without a gap would leave the log to grow with every commit of a block, up to all the memory or disk there is.
        // So once it is far past the engine's limit, after a write outside a transaction (a block's, this node's own or a request's), requests'
        // new reads and writes of the store wait while those under way end and the log is moved: at most LogMoveHoldMs, and a read under way
        // (or a look-up inside one) is never held or cut off. A hold that did not move the log leaves requests unheld at least as long before
        // the next. Reads of this node's own are not held: what it does itself, a block's work beside it, does not wait for a request.

        private readonly Func<long>? _logLength;      // the bytes in the store's log, as the engine counts them
        private readonly Func<bool>? _inTransaction;  // whether this thread is in one of the engine's transactions
        private readonly Func<int>? _moveLog;         // the engine's move, which gives up while anyone reads
        private readonly ManualResetEventSlim _logMoveOver = new(true);
        private long _logHoldUntil, _nextLogHold;
        private int _logHolds;

        /// <summary>The bytes in the store's log, whether requests are held for its move now, and how many times they were (tests).</summary>
        internal (long LogBytes, bool Holds, int Held) LogForTests => (_logLength?.Invoke() ?? 0, !_logMoveOver.IsSet, Volatile.Read(ref _logHolds));

        private static (Func<long>, Func<bool>, Func<int>) LogOf(LiteEngine engine)
        {
            var disk = typeof(LiteEngine).GetField("_disk", PrivateField)?.GetValue(engine);
            var locker = typeof(LiteEngine).GetField("_locker", PrivateField)?.GetValue(engine);
            var wal = typeof(LiteEngine).GetField("_walIndex", PrivateField)?.GetValue(engine);
            var length = disk?.GetType().GetMethod("GetVirtualLength");
            var inTransaction = locker?.GetType().GetProperty("IsInTransaction")?.GetMethod;
            var move = wal?.GetType().GetMethod("TryCheckpoint", Type.EmptyTypes);
            var origin = length?.GetParameters().SingleOrDefault()?.ParameterType;
            if (origin is not { IsEnum: true } || inTransaction == null || move == null)
                throw new MissingMemberException("LiteDB", "the log of a store");
            var log = Expression.Constant(Enum.Parse(origin, "Log"), origin);
            return (Expression.Lambda<Func<long>>(Expression.Call(Expression.Constant(disk), length!, log)).Compile(),
                inTransaction.CreateDelegate<Func<bool>>(locker), move.CreateDelegate<Func<int>>(wal));
        }

        /// <summary>What a write returns, once the log was given its turn.</summary>
        private T Moved<T>(T written)
        {
            if (_logLength != null) MoveLogIfFarPast();
            return written;
        }

        private void MoveLogIfFarPast()
        {
            if (_inTransaction!() || Volatile.Read(ref _held) != 0) return; // its commit moves it; a log held for the next start is not
            var limit = _store.Pragma("CHECKPOINT").AsInt32 * 8192L;
            if (limit <= 0 || _logLength!() <= LogFarPastTimes * limit) return;
            lock (_gate)
            {
                var now = Environment.TickCount64;
                if (!_logMoveOver.IsSet || now < _nextLogHold) return;
                Volatile.Write(ref _logHoldUntil, now + LogMoveHoldMs);
                _logMoveOver.Reset();
                _logHolds++;
            }
            var moved = false;
            Services.NodeShutdown.BeginStoreWrite(); // a close waits for the move as for a write
            try
            {
                while (!(moved = _logLength() <= limit || _moveLog!() != 0) && Environment.TickCount64 < Volatile.Read(ref _logHoldUntil))
                    Thread.Sleep(1);
            }
            catch (Exception ex)
            {
                if (!LogIsWritten()) throw; // the log's own write failed: the commit is not stored, as before
                NoteMoveFailed(ex);         // the commit before it is in the log: the write is not failed for it
            }
            finally
            {
                lock (_gate)
                {
                    _nextLogHold = moved ? 0 : Environment.TickCount64 + LogMoveHoldMs;
                    _logMoveOver.Set();
                    LetIn();
                }
                Services.NodeShutdown.EndStoreWrite();
            }
        }

        // A commit is in the log once the engine took it; the engine then moves the log into the data file, as MoveLogIfFarPast does.
        // A move that fails (a full or failing disk) takes nothing of the commit back: the log keeps it, and the next move or the next
        // start puts it in the data file. So a write is not reported failed for it (once the log writer says it wrote all it was
        // given: a move first waits for that writer, whose own failure would come out of the move too), and a write outside a transaction is made in one
        // of its own, so that what it returns is known when the move after its commit fails.

        private long _moveFailedLogged = -60_000;

        private void NoteMoveFailed(Exception ex)
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _moveFailedLogged) < 60_000) return;
            Interlocked.Exchange(ref _moveFailedLogged, now);
            ErrorLogUtility.LogError($"A store's log could not be moved into its data file. Its commits stay in the log; the next move or start puts them there. {ex.Message}", "StoreRoom.MoveLog()");
        }

        /// <summary>Whether <paramref name="ex"/>, thrown by a commit, came from the move of the log after it: the commit is in.</summary>
        private bool MoveFailedAfterCommit(Exception ex)
        {
            if (_moveLog == null || _inTransaction!()) return false; // the commit itself failed: its transaction is still open
            var move = _moveLog.Method.MethodHandle;
            if (!new System.Diagnostics.StackTrace(ex).GetFrames().Any(f => f.GetMethod() is { } m && m.MethodHandle == move)) return false;
            if (!LogIsWritten()) return false;
            NoteMoveFailed(ex);
            return true;
        }

        /// <summary>Whether the store's log writer has written every commit it was given; one that failed says so to every later wait.</summary>
        private bool LogIsWritten()
        {
            try { ((ILogWait)_store).WaitForLog(); return true; }
            catch (Exception) { return false; }
        }

        private T OwnTransaction<T>(Func<T> write)
        {
            if (_moveLog == null || _inTransaction!() || !_store.BeginTrans()) return write(); // it joins what this thread has open
            T written;
            try { written = write(); }
            catch
            {
                RollBackOwn();
                throw;
            }
            try { _store.Commit(); }
            catch (Exception ex)
            {
                // Asked once the engine's own cleanup ran (not in a filter): its locks are given back by then.
                if (MoveFailedAfterCommit(ex)) return written;
                RollBackOwn();
                throw;
            }
            return written;
        }

        private void RollBackOwn()
        {
            try { _store.Rollback(); }
            catch (Exception ex) { ErrorLogUtility.LogError($"A write's transaction could not be rolled back: {ex.Message}", "StoreRoom.OwnTransaction()"); }
        }

        /// <summary>
        /// A request's new read or write waits while the log is moved, at most to the end of the hold, and goes on then, whatever was moved.
        /// Each waits on a thread and takes a place of those who wait for a room (<see cref="MostWaiting"/>, in all stores): with none left,
        /// it is refused as a full store refuses it.
        /// </summary>
        private void WaitForLogMove(string caller)
        {
            var left = Volatile.Read(ref _logHoldUntil) - Environment.TickCount64;
            if (left <= 0) return;
            lock (_gate)
                if (!HasPlaceInLine(caller)) throw new NoRoom();
            try
            {
                ContractRequestReads.Threads(1);
                try { _logMoveOver.Wait((int)Math.Min(left, LogMoveHoldMs)); }
                finally { ContractRequestReads.Threads(-1); }
            }
            finally { Interlocked.Decrement(ref _waiting); }
        }

        // ── The store ────────────────────────────────────────────────────────────────────────────

        public IBsonDataReader Query(string collection, Query query)
        {
            if (Work.Live is not { } work) return Found(_store.Query(collection, query));
            if (work.Caller is not { } caller) return AskForABlock(() => _store.Query(collection, query));
            if (_transaction.Value != null) return _store.Query(collection, query); // it joins that one: it takes no room, and says nothing of any
            var room = Enter(caller, write: false);
            try
            {
                var rows = new Rows(Found(_store.Query(collection, query)), room);
                OpenForTests?.Invoke(collection);
                return rows;
            }
            catch
            {
                room.Dispose();
                throw;
            }
        }

        // Between the first write and the end of an explicit transaction there
        // may be no call in progress and nothing in the log for WaitForLog yet.
        private readonly ThreadLocal<bool?> _transactionWritten = new();
        private int _uncommitted;
        internal bool HasUncommittedWrite => Volatile.Read(ref _uncommitted) != 0;

        private void EndPendingWrite()
        {
            if (_transactionWritten.Value == true) Interlocked.Decrement(ref _uncommitted);
            _transactionWritten.Value = null;
        }

        private T Write<T>(Func<T> write, bool changesData = true)
        {
            Services.NodeShutdown.BeginStoreWrite();
            try
            {
                HoldLogIfLarge();
                if (changesData && _transactionWritten.IsValueCreated && _transactionWritten.Value == false)
                {
                    _transactionWritten.Value = true;
                    Interlocked.Increment(ref _uncommitted);
                }
                return WriteInRoom(write);
            }
            finally { Services.NodeShutdown.EndStoreWrite(); }
        }

        private T WriteInRoom<T>(Func<T> write)
        {
            if (Work.Live is not { } work) return Found(write());
            if (work.Caller is not { } caller) return AskForABlock(write);
            if (_transaction.Value != null) return write();
            using var room = Enter(caller, write: true);
            _transaction.Value = room;
            try { return Found(write()); }
            finally { _transaction.Value = null; }
        }

        /// <summary>The rows of a request's query. The store ends the query at the last one, or as it is disposed.</summary>
        private sealed class Rows : IBsonDataReader
        {
            private readonly IBsonDataReader _of;
            private readonly Room _room;
            public Rows(IBsonDataReader of, Room room) => (_of, _room) = (of, room);

            public BsonValue this[string field] => _of[field];
            public string Collection => _of.Collection;
            public BsonValue Current => _of.Current;
            public bool HasValues => _of.HasValues;

            public bool Read()
            {
                var more = false;
                try { return more = _of.Read(); }
                finally { if (!more) _room.Dispose(); }
            }

            public void Dispose()
            {
                try { _of.Dispose(); }
                finally { _room.Dispose(); }
            }
        }

        private bool Begin()
        {
            var began = _store.BeginTrans();
            if (began)
            {
                // A failed operation may already have rolled back an earlier transaction.
                EndPendingWrite();
                _transactionWritten.Value = false;
                foreach (var revision in _watched)
                {
                    revision.TransactionEnded();
                    revision.TransactionWrite.Value = false;
                }
            }
            return began;
        }

        public bool BeginTrans()
        {
            if (Work.Live is not { Caller: { } caller } || _transaction.Value != null) return Write(Begin, changesData: false);
            var room = Enter(caller, write: true);
            var began = false;
            try { return began = Found(Begin()); }
            finally
            {
                if (began) _transaction.Value = room;
                else room.Dispose();
            }
        }

        public bool Commit() => Moved(End(_store.Commit));
        public bool Rollback() => End(_store.Rollback);

        /// <summary>Test seam: runs once a commit or rollback has ended the engine's transaction, before it returns.</summary>
        internal static Action? TransactionEndedForTests;

        private bool End(Func<bool> transaction)
        {
            Services.NodeShutdown.BeginStoreWrite();
            var open = false;
            try
            {
                HoldLogIfLarge();
                bool ended;
                try
                {
                    foreach (var revision in _watched) revision.EndingTransaction();
                    ended = transaction();
                    TransactionEndedForTests?.Invoke();
                }
                catch (Exception ex)
                {
                    if (!MoveFailedAfterCommit(ex))
                    {
                        // Ended all the same: what this thread writes next is not of this transaction.
                        if (_inTransaction != null && !_inTransaction()) EndPendingWrite();
                        else open = true; // or it is not known: its rows can be this thread's alone still
                        throw;
                    }
                    ended = true;
                }
                EndPendingWrite();
                return ended;
            }
            finally
            {
                try
                {
                    if (!open) foreach (var revision in _watched) revision.TransactionEnded();
                }
                finally
                {
                    Services.NodeShutdown.EndStoreWrite();
                    if (_transaction.Value is { } room)
                    {
                        _transaction.Value = null;
                        room.Dispose();
                    }
                }
            }
        }

        private T Change<T>(string name, Func<T> write, string? renamed = null, List<BsonValue>? ids = null)
        {
            var watching = _watched.Length == 0 ? _watched : Array.FindAll(_watched, r => r.Watches(name) || (renamed != null && r.Watches(renamed)));
            if (watching.Length == 0) return Moved(Write(write));
            // Explicit transactions can see their own changes before other threads do.
            // Keep what is shared out of use until the commit or rollback completes. A write outside one
            // is a transaction of its own: committed inside this call, before its revision has moved.
            foreach (var revision in watching)
            {
                if (revision.TransactionWrite.Value == true) continue;
                revision.BeginWrite();
                if (revision.TransactionWrite.Value == false) revision.TransactionWrite.Value = true;
            }
            T written;
            var completed = false;
            try
            {
                written = Write(write);
                completed = true;
            }
            finally
            {
                // An interrupted batch may have supplied only part of its ids. Record
                // the change before making a standalone write available to readers.
                foreach (var revision in watching)
                {
                    revision.Changed(completed ? ids : null);
                    if (revision.TransactionWrite.Value != true) revision.EndWrite();
                }
            }
            return Moved(written);
        }

        /// <summary>A write of whole documents, whose ids are noted as the store takes them where a watcher tells them apart.</summary>
        private int ChangeDocuments(string name, IEnumerable<BsonDocument> docs, Func<IEnumerable<BsonDocument>, int> write)
        {
            if (!_watched.Any(r => r.ById && r.Watches(name))) return Change(name, () => OwnTransaction(() => write(docs)));
            var ids = new List<BsonValue>();
            return Change(name, () => OwnTransaction(() => write(docs.Select(doc => { ids.Add(doc["_id"]); return doc; }))), ids: ids);
        }

        public int Insert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId) => ChangeDocuments(collection, docs, d => _store.Insert(collection, d, autoId));
        public int Update(string collection, IEnumerable<BsonDocument> docs) => ChangeDocuments(collection, docs, d => _store.Update(collection, d));
        public int UpdateMany(string collection, BsonExpression transform, BsonExpression predicate) => Change(collection, () => OwnTransaction(() => _store.UpdateMany(collection, transform, predicate)));
        public int Upsert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId) => ChangeDocuments(collection, docs, d => _store.Upsert(collection, d, autoId));
        public int Delete(string collection, IEnumerable<BsonValue> ids) => Change(collection, () => OwnTransaction(() => _store.Delete(collection, ids)));
        public int DeleteMany(string collection, BsonExpression predicate) => Change(collection, () => OwnTransaction(() => _store.DeleteMany(collection, predicate)));
        public bool DropCollection(string name) => Change(name, () => _store.DropCollection(name));
        public bool RenameCollection(string name, string newName) => Change(name, () => _store.RenameCollection(name, newName), newName);
        public bool EnsureIndex(string collection, string name, BsonExpression expression, bool unique) => Moved(Write(() => _store.EnsureIndex(collection, name, expression, unique)));
        public bool DropIndex(string collection, string name) => Moved(Write(() => _store.DropIndex(collection, name)));
        public BsonValue Pragma(string name) => _store.Pragma(name);
        public bool Pragma(string name, BsonValue value) => Write(() => _store.Pragma(name, value));
        public int Checkpoint()
        {
            if (Volatile.Read(ref _held) != 0) return 0; // a held log is the next start's
            // A checkpoint waits for every open read, and new reads wait behind it: one held open here is never waited for.
            // What was committed is on disk in the log all the same.
            lock (_heldReadGate)
            {
                if (_heldReads == 0) return _store.Checkpoint();
                WaitForLog();
                return MoveLogIfIdle(this) ? 1 : 0;
            }
        }

        private readonly object _heldReadGate = new();
        private int _heldReads;

        /// <summary>Whether a read begun with <see cref="BeginHeldRead"/> is open on this store now.</summary>
        internal bool HasHeldRead { get { lock (_heldReadGate) return _heldReads > 0; } }

        /// <summary>
        /// Begins a read on this thread that stays open across queries, each collection read as it was when first touched
        /// (StateSnapshotService). Until <see cref="EndHeldRead"/>, a checkpoint of the store moves its log only when no read is
        /// open, and does not wait for this one.
        /// </summary>
        internal static bool BeginHeldRead(LiteDatabase db)
        {
            if (EngineAtExit(db) is not StoreRoom room) return db.BeginTrans();
            lock (room._heldReadGate)
            {
                room._heldReads++;
                var began = false;
                try { return began = db.BeginTrans(); }
                finally { if (!began) room._heldReads--; }
            }
        }

        /// <summary>Ends a read begun with <see cref="BeginHeldRead"/>, on the same thread.</summary>
        internal static void EndHeldRead(LiteDatabase db)
        {
            try { db.Rollback(); }
            finally
            {
                if (EngineAtExit(db) is StoreRoom room)
                    lock (room._heldReadGate) room._heldReads--;
            }
        }

        // ── A log left to the next start ─────────────────────────────────────────────────────────
        // A move of a log cannot stop halfway, and the engine moves the whole of it after any commit while nobody reads the store.
        // On the way out a log above a size (HoldLogsAbove, set by the exit) is held for the next start, which moves every log: one
        // transaction that writes nothing is kept open on it, as a reader would be, so no commit moves it. It takes one thread for all.

        /// <summary>The size above which a store's log is held for the next start; none while the node is not on its way out.</summary>
        internal static long HoldLogsAbove = long.MaxValue;

        private int _held;
        private static readonly System.Collections.Concurrent.BlockingCollection<Action> HolderWork = new();
        private static readonly List<StoreRoom> Held = new();
        private static Thread? _holder;

        /// <summary>Holds this store's log for the next start when it is above <see cref="HoldLogsAbove"/>. Whether it is held.</summary>
        internal bool HoldLogIfLarge()
        {
            if (Volatile.Read(ref _held) != 0) return true;
            if (_logLength == null || Volatile.Read(ref HoldLogsAbove) == long.MaxValue || _logLength() <= Volatile.Read(ref HoldLogsAbove)) return false;
            if (Interlocked.Exchange(ref _held, 1) != 0) return true;
            using var taken = new ManualResetEventSlim();
            OnHolder(() =>
            {
                try
                {
                    // Inside DbBackgroundWork, which closing the stores waits for; none is held once they close.
                    if (!DbBackgroundWork.Run(() =>
                        {
                            _store.BeginTrans();
                            lock (Held) Held.Add(this);
                        }))
                        Volatile.Write(ref _held, 0);
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref _held, 0);
                    ErrorLogUtility.LogError($"A store's log could not be held for the next start: {ex.Message}", "StoreRoom.HoldLogIfLarge()");
                }
                finally { taken.Set(); }
            });
            taken.Wait(1_000);
            return Volatile.Read(ref _held) != 0;
        }

        private static void OnHolder(Action work)
        {
            lock (HolderWork)
                if (_holder == null)
                {
                    _holder = new Thread(() => { foreach (var next in HolderWork.GetConsumingEnumerable()) next(); }) { IsBackground = true, Name = "Logs held for the next start" };
                    _holder.Start();
                }
            HolderWork.Add(work);
        }

        /// <summary>Tests: no log is held any more, and none is held from here on.</summary>
        internal static void ReleaseHeldLogsForTests()
        {
            Volatile.Write(ref HoldLogsAbove, long.MaxValue);
            using var released = new ManualResetEventSlim();
            OnHolder(() =>
            {
                lock (Held)
                {
                    foreach (var room in Held)
                    {
                        try { room._store.Rollback(); } catch (Exception) { } // a store closed meanwhile
                        Volatile.Write(ref room._held, 0);
                    }
                    Held.Clear();
                }
                released.Set();
            });
            released.Wait(5_000);
        }

        // Only at exit. The bundled engine uses TryCheckpoint after a commit.
        // Its public Checkpoint can wait a full minute behind a single reader.
        private const BindingFlags PrivateField = BindingFlags.Instance | BindingFlags.NonPublic;

        internal static ILiteEngine EngineAtExit(LiteDatabase db) =>
            typeof(LiteDatabase).GetField("_engine", PrivateField)?.GetValue(db) as ILiteEngine
                ?? throw new MissingFieldException("LiteDatabase", "_engine");

        /// <summary>The bytes in the log of one of this node's stores, as its engine counts them; 0 for any other engine.</summary>
        internal static long LogBytes(ILiteEngine engine) => engine is StoreRoom { _logLength: { } length } ? length() : 0;

        internal static bool MoveLogIfIdle(ILiteEngine engine)
        {
            if (engine is StoreRoom room) engine = room._store;
            if (engine is not LiteEngine)
            {
                engine.Checkpoint();
                return true;
            }

            var wal = typeof(LiteEngine).GetField("_walIndex", PrivateField)?.GetValue(engine);
            var move = wal?.GetType().GetMethod("TryCheckpoint", Type.EmptyTypes)?.CreateDelegate<Func<int>>(wal);
            if (move == null) throw new MissingMethodException("LiteDB TryCheckpoint is unavailable.");
            // A zero result can also mean there was nothing to move.
            return move() != 0 || wal!.GetType().GetProperty("CurrentReadVersion")?.GetValue(wal) is 0;
        }

        public void WaitForLog() => ((ILogWait)_store).WaitForLog();
        public long Rebuild(RebuildOptions options) => _store.Rebuild(options);
        public void Dispose()
        {
            try { _store.Dispose(); }
            finally
            {
                foreach (var revision in _watched) revision.Changed(); // a retained handle cannot serve a cached answer after close
                _transactionWritten.Dispose();
            }
        }
    }
}
