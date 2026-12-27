using System.Reflection;
using System.Runtime.CompilerServices;
using LiteDB;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// The only code that opens a store and the only code that checkpoints one.
    ///
    /// A checkpoint moves a store's log into its data file. LiteDB (5.0.15) runs one inside a commit once the log is long, and
    /// that can throw after the commit took effect: a write that is there is then taken for one that failed. So every store
    /// is opened with LiteDB's own checkpoints off (its CHECKPOINT setting at 0, kept in the file), and the node runs them
    /// here, where a failure is no answer to a write.
    ///
    /// A checkpoint that meets the last page of a commit while the log writer still holds it is worse than a failure: LiteDB
    /// drops its index of the log and keeps old pages in its cache, and the store then reads rows from before the commit. So
    /// the store's own lock is taken first, which every read and commit holds while it lasts, and the writer is seen idle
    /// under it. A store that lost its index all the same is closed at once and the node ends, with its shutdown not marked
    /// clean: the file is whole, and is read afresh at the next start.
    ///
    /// LiteDB's own way to that lock waits up to a minute for a read under way, and every other read and commit of the store
    /// waits behind it. So it is asked for here for a moment only (<see cref="HoldUp"/>), and the checkpoint gives way.
    /// </summary>
    internal static class StoreCheckpoint
    {
        private const int PageBytes = 8192;
        /// <summary>A log is moved into its data file from this many pages on (what LiteDB's own setting was).</summary>
        internal static long DuePages = 1_000;
        /// <summary>A log this long is reported, its checkpoint is tried more than once in a step, and its writer is waited for (<see cref="Patience"/>).</summary>
        internal static long LongPages = 10_000;
        /// <summary>The timer looks at the logs' lengths every <see cref="LookEvery"/>, and moves one of this length at once: commits that follow one another without a pause write a hundred megabytes in a few seconds, and a block may be long in coming.</summary>
        internal static long SoonPages = 5_000;
        internal static TimeSpan LookEvery = TimeSpan.FromSeconds(1);
        /// <summary>
        /// How long a log may get before those who write to the store at others' asking are refused (<see cref="IsFarBehind"/>). Reads
        /// that overlap without a gap keep a log from being moved for as long as they go on, and nothing else ends its growth then.
        /// </summary>
        internal static long MostPages = 40_000;
        /// <summary>How long a store is held up at a time: while its lock is waited for, and while its writer finishes under it.</summary>
        internal static TimeSpan HoldUp = TimeSpan.FromMilliseconds(20);
        /// <summary>
        /// Once in <see cref="LongHoldUpEvery"/>, for all stores together, one whose long log could not be moved is held up for this
        /// long: reads that overlap without a gap never let it go within <see cref="HoldUp"/>, though each of them ends.
        /// </summary>
        internal static TimeSpan LongHoldUp = TimeSpan.FromSeconds(1);
        internal static TimeSpan LongHoldUpEvery = TimeSpan.FromMinutes(1);
        /// <summary>What all stores together may cost a block without a checkpoint to show for it, and how long a long log is tried for.</summary>
        internal static TimeSpan StepWait = TimeSpan.FromMilliseconds(60);
        /// <summary>
        /// How long a step waits for the writer of a log of <see cref="LongPages"/>, and as long again for each such length more, up
        /// to <see cref="MostPatience"/>. The step comes right after a block's commits: a disk that takes longer to flush them than
        /// the short waits would never let a log be moved while blocks follow one another. No read or commit is held up by it.
        /// </summary>
        internal static TimeSpan Patience = TimeSpan.FromMilliseconds(250);
        internal static TimeSpan MostPatience = TimeSpan.FromSeconds(5);
        /// <summary>After such a wait (longer than <see cref="HoldUp"/>) none follows, for any store, for this many times as long: together they cost blocks a tenth of the time at most.</summary>
        private const int PatienceRest = 9;
        /// <summary>
        /// The pages of one store that may wait for its writer, in memory. From here on the disk is slower than the blocks, and
        /// the blocks go at its pace. Each commit waits for the queue to return to the limit while the writer advances.
        /// The steps between blocks also wait up to <see cref="MostPatience"/> when a store is behind.
        /// </summary>
        internal static long MostWaiting = 5_000;
        /// <summary>How long a caller that needs its write on disk waits for the writer.</summary>
        internal static TimeSpan DurableWait = TimeSpan.FromSeconds(5);
        /// <summary>A step that did not get through is tried again after this.</summary>
        internal static TimeSpan AgainAfter = TimeSpan.FromSeconds(10);
        /// <summary>A log writer that owes pages, or a flush, and has written nothing for this long is taken for dead.</summary>
        internal static TimeSpan WriterDeadAfter = TimeSpan.FromSeconds(60);
        internal static TimeSpan TimerEvery = TimeSpan.FromSeconds(30);

        /// <summary>Test seam: runs once a store was seen idle, before its checkpoint, with the store's lock held.</summary>
        internal static Action<LiteDatabase>? BeforeCheckpointForTests;
        /// <summary>Test seam: runs before a store is disposed, after its last checkpoint.</summary>
        internal static Action<LiteDatabase>? BeforeDisposeForTests;

        private sealed class Known
        {
            public string? Path;
            public string Name = "a store";
            public readonly object Gate = new();
            public volatile bool Lost;
            public volatile bool Closed;
            public DateTime NotBefore;
            public DateTime SaidAt;
            public long SaidLongAt;
            public (long File, DateTime Since)? Stuck;
            public bool LongStayed;
            public bool Behind;
            public Dictionary<OpenWrite, int> Writing = new();
            public string LogPath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path!) ?? "", $"{System.IO.Path.GetFileNameWithoutExtension(Path)}-log{System.IO.Path.GetExtension(Path)}");
            public long LogFileBytes { get { var log = new FileInfo(LogPath); return log.Exists ? log.Length : 0; } }
            public Inside? Inside;
            public StoreRoom? Room;
        }

        /// <summary>A transaction that writes and has not ended. It takes pages as it goes on, so one that is worked in is another a moment later; one that waits for another to end has none yet.</summary>
        private readonly record struct OpenWrite(uint Id, int Thread, int Pages);

        private enum WriterRecovery { Restarted, Busy, Failed }

        // A writer gives its last page back before flushing. It can still be in that flush
        // when the queue's newest task has ended. Watch the stream shared by all its writers.
        private sealed class LogStream : Stream
        {
            private readonly Stream _file;
            private int _flushing;
            public LogStream(Stream file) => _file = file;
            public bool Flushing => Volatile.Read(ref _flushing) != 0;

            public override void Flush()
            {
                Interlocked.Increment(ref _flushing);
                try
                {
                    // Preserve LiteDB's FlushToDisk when the log is a file.
                    if (_file is FileStream file) file.Flush(flushToDisk: true);
                    else _file.Flush();
                }
                finally { Interlocked.Decrement(ref _flushing); }
            }

            public override bool CanRead => _file.CanRead;
            public override bool CanSeek => _file.CanSeek;
            public override bool CanWrite => _file.CanWrite;
            public override long Length => _file.Length;
            public override long Position { get => _file.Position; set => _file.Position = value; }
            public override int Read(byte[] buffer, int offset, int count) => _file.Read(buffer, offset, count);
            public override void Write(byte[] buffer, int offset, int count) => _file.Write(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => _file.Seek(offset, origin);
            public override void SetLength(long value) => _file.SetLength(value);
            protected override void Dispose(bool disposing)
            {
                if (disposing) _file.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// The parts of a store that LiteDB keeps to itself. Its lock: a read or a commit holds it shared from its beginning
        /// until its pages are queued and given back, a checkpoint holds it alone. Its log writer: a queue of pages and the
        /// task that empties it; under the lock the writer is started under, an ended task and an empty queue mean that every
        /// page of every commit made so far is in the log file and flushed. The names are those of the LiteDB shipped with
        /// the node: with another, no store opens.
        /// </summary>
        private sealed class Inside
        {
            private const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            private readonly object _queue;
            private readonly Func<Task?> _task;
            private readonly Func<int> _length;
            private readonly Func<bool> _running;
            private readonly Action _startAgain;
            private readonly LogStream? _stream;
            private readonly Func<long> _logBytes;
            private readonly System.Collections.IDictionary _pages;
            private readonly object _log;
            private readonly System.Reflection.FieldInfo _number;
            private readonly Func<object?> _open;
            private readonly Func<List<OpenWrite>> _writing;

            public readonly ReaderWriterLockSlim Lock;

            public Inside(LiteDatabase db, bool watchLog = false)
            {
                var engine = EngineOf(db);
                var locker = engine.GetType().GetField("_locker", Any)!.GetValue(engine)!;
                Lock = (ReaderWriterLockSlim)locker.GetType().GetField("_transaction", Any)!.GetValue(locker)!;
                _log = engine.GetType().GetField("_walIndex", Any)!.GetValue(engine)!;
                _number = _log.GetType().GetField("_lastTransactionID", Any)!;
                _ = (int)_number.GetValue(_log)!;
                var monitor = engine.GetType().GetField("_monitor", Any)!.GetValue(engine)!;
                var slot = monitor.GetType().GetField("_slot", Any)!.GetValue(monitor)!;
                var open = slot.GetType().GetProperty("Value")!;
                _open = () => open.GetValue(slot);
                var all = (System.Collections.IDictionary)monitor.GetType().GetField("_transactions", Any)!.GetValue(monitor)!;
                var one = all.GetType().GetGenericArguments()[1];
                var (id, thread, reads, pages) = (one.GetProperty("TransactionID", Any)!, one.GetProperty("ThreadID", Any)!, one.GetProperty("QueryOnly", Any)!, one.GetProperty("Pages", Any)!);
                var taken = pages.PropertyType.GetProperty("TransactionSize", Any)!;
                _writing = () =>
                {
                    lock (all)                                          // as LiteDB does
                        return all.Values.Cast<object>().Where(t => !(bool)reads.GetValue(t)!)
                            .Select(t => new OpenWrite((uint)id.GetValue(t)!, (int)thread.GetValue(t)!, (int)taken.GetValue(pages.GetValue(t))!)).Where(write => write.Pages > 0).ToList();
                };
                var disk = engine.GetType().GetField("_disk", Any)!.GetValue(engine)!;
                var writer = disk.GetType().GetProperty("Queue", Any)!.GetValue(disk)!;
                var type = writer.GetType();
                if (watchLog)
                {
                    var stream = type.GetField("_stream", Any)!;
                    _stream = new LogStream((Stream)stream.GetValue(writer)!);
                    stream.SetValue(writer, _stream);
                }
                var task = type.GetField("_task", Any)!;
                var length = type.GetProperty("Length", Any)!;
                _queue = type.GetField("_queue", Any)!.GetValue(writer)!;
                _task = () => (Task?)task.GetValue(writer);
                _length = () => (int)length.GetValue(writer)!;
                var running = type.GetField("_running", Any)!;
                _running = () => (int)running.GetValue(writer)! != 0;
                var run = type.GetMethod("Run", Any)!.CreateDelegate<Action>(writer);
                _startAgain = () => { running.SetValue(writer, 0); run(); };
                var size = disk.GetType().GetMethod("GetVirtualLength", Any)!;
                var log = new[] { Enum.Parse(size.GetParameters()[0].ParameterType, "Log") };
                _logBytes = () => (long)size.Invoke(disk, log)!;
                var cache = disk.GetType().GetProperty("Cache", Any)!.GetValue(disk)!;
                _pages = (System.Collections.IDictionary)cache.GetType().GetField("_readable", Any)!.GetValue(cache)!;
                _ = (_task(), _length(), _running(), _open(), _writing(), Read(db));       // not there: found out now, not at the first use
            }

            /// <summary>Whether this thread has a transaction open that writes: what it writes joins that one, and is not committed before its end.</summary>
            public bool OpenOnThisThread => _open() != null;

            /// <summary>The transactions of all threads that write and are open now, with a page at least. A single insert is one, for as long as it takes.</summary>
            public List<OpenWrite> Writing => _writing();

            /// <summary>The pages that wait to be written, in memory.</summary>
            public int Waiting => _length();

            /// <summary>How long the log is with them.</summary>
            public long LogBytes => _logBytes();

            /// <summary>What LiteDB says of itself, and how long its log is with what waits to be written (it reports that in 32 bits).</summary>
            public Reading Read(LiteDatabase db)
            {
                static int Figure(BsonValue from, string name) => from.IsDocument && from[name] is { IsInt32: true } figure ? figure.AsInt32 : throw new InvalidOperationException($"this LiteDB does not report {name}");
                var info = db.GetCollection("$database").FindAll().First();
                return new Reading(Figure(info, "asyncQueueLength"), Figure(info["cache"], "pagesInUse"), _logBytes(), Figure(info, "currentReadVersion"));
            }

            /// <summary>
            /// Runs a checkpoint and lets the transactions' numbers go on after it, where LiteDB begins them at one again. A
            /// transaction takes its number before it waits for the store's lock, so one that waited for the checkpoint would
            /// share it with a later one, in the same log. When one of the two is large enough to be written before its end
            /// (LiteDB does that from 100,000 pages on, all open transactions together) and is then undone, or cut off by the
            /// end of the process, the next checkpoint takes its pages for the other's, which was committed, and puts them
            /// into the data file. At most a hundred transactions are open, so no more numbers than that are given out while
            /// the checkpoint has the lock: the step is wider than that.
            /// </summary>
            public void Checkpoint(LiteDatabase db)
            {
                var number = (int)_number.GetValue(_log)!;
                db.Checkpoint();
                _number.SetValue(_log, (number is < 0 or > 1_000_000_000 ? 0 : number) + 200);
            }

            /// <summary>Under the store's lock: every read after it takes its pages from the file, not from memory.</summary>
            public void ForgetPages() => _pages.Clear();

            /// <summary>
            /// True when every page is written, false while some are not. Throws what ended the writer, if anything did. The newest
            /// task may have ended while the one before it goes on: it looks at the queue once more after it gave its place up.
            /// </summary>
            public bool AllWritten()
            {
                lock (_queue)
                {
                    var task = _task();
                    if (task is { IsFaulted: true }) throw task.Exception!;
                    return _length() == 0 && !_running() && _stream?.Flushing != true && task is null or { IsCompleted: true };
                }
            }

            /// <summary>
            /// LiteDB can start a task just as its predecessor empties the queue. The new task then
            /// returns without clearing its flag. Only after the watchdog's full wait, exclude new
            /// commits, check that no writer holds a page or is still flushing, and let Run take over.
            /// An empty queue only needs its flag cleared. Never replace a live or faulted task.
            /// </summary>
            public WriterRecovery RestartEndedWriter(LiteDatabase db)
            {
                if (!Lock.TryEnterWriteLock(HoldUp))
                {
                    // A reader can outlast the short lock wait. Retry on the next tick without
                    // resetting the watchdog or changing the writer while a commit can run.
                    lock (_queue)
                        return _stream is { Flushing: false } && _running() && _task() is { IsCompletedSuccessfully: true }
                            ? WriterRecovery.Busy : WriterRecovery.Failed;
                }
                try
                {
                    lock (_queue)
                    {
                        if (_stream is not { Flushing: false } || !_running() || _task() is not { IsCompletedSuccessfully: true })
                            return WriterRecovery.Failed;
                        var now = Read(db);
                        if (now.PagesInUse > now.Queued || now.Queued != _length() || _stream.Flushing) return WriterRecovery.Failed;
                        _startAgain();
                        return WriterRecovery.Restarted;
                    }
                }
                finally { Lock.ExitWriteLock(); }
            }
        }

        internal static object EngineOf(LiteDatabase db)
        {
            var engine = typeof(LiteDatabase).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(db)!;
            return engine is StoreRoom room ? room.EngineForCheckpoint : engine;
        }

        private static Inside InsideOf(LiteDatabase db, Known store) => store.Inside ??= new Inside(db);

        private static readonly ConditionalWeakTable<LiteDatabase, Known> Stores = new();
        private static Known Of(LiteDatabase db) => Stores.GetValue(db, _ => new Known());

        // ── Opening ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Opens a store, with LiteDB's own checkpoints off before anything is written to it (index builds included). A file
        /// from a build that left them on is changed by the first open. A build that knows nothing of this can open the file
        /// again: it keeps the setting and reads the log.
        ///
        /// What the last run left in the log is put into the file before anything is read. LiteDB numbers its transactions from
        /// one again after a checkpoint (see <see cref="Inside.Checkpoint"/>), so the log of a build that lets it can hold two
        /// of one number, and the index LiteDB builds from it then takes the older one's pages for the newest. A checkpoint does
        /// not use that index, it copies the pages in the order they were written.
        /// </summary>
        internal static LiteDatabase Open(string path, BsonMapper? mapper = null)
        {
            var room = DbContext.OpenForCheckpoint(path);
            var db = new LiteDatabase(room, mapper);
            Inside inside;
            try
            {
                inside = new Inside(db, watchLog: true);
                inside.Checkpoint(db);                                  // nothing to do for an empty log
            }
            catch (Exception ex)
            {
                try { Release(db); } catch (Exception) { }              // the log stays as it was, for the next try
                throw new IOException($"The last writes to {path} could not be put into it: {(ex.InnerException ?? ex).Message}", ex);
            }
            var store = new Known { Path = path, Name = Path.GetFileName(path), Inside = inside, Room = room };
            Stores.Add(db, store);
            room.AfterBlockCommit = () => AfterBlockCommit(db, store, inside);
            if (db.CheckpointSize != 0) db.CheckpointSize = 0;
            return db;
        }

        /// <summary>A copy of a store, in memory, to read.</summary>
        internal static LiteDatabase OpenCopy(MemoryStream copy) => new(copy);

        // ── One checkpoint ──────────────────────────────────────────────────────────────────────

        private readonly record struct Reading(long Queued, long PagesInUse, long LogBytes, int ReadVersion);

        private static Reading Read(LiteDatabase db) => InsideOf(db, Of(db)).Read(db);

        private static bool SeenIdle(Inside inside, TimeSpan wait)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!inside.AllWritten())
            {
                if (clock.Elapsed >= wait) return false;
                Thread.Sleep(1);
            }
            return true;
        }

        /// <summary>
        /// Puts everything committed to the store so far into its data file, flushed. Null when that is done, or why not;
        /// it never throws. No read or commit of the store is held up for longer than <see cref="HoldUp"/> at a time by the
        /// wait for it.
        /// </summary>
        internal static string? Try(LiteDatabase? db, TimeSpan? wait = null) => Try(db, wait ?? DurableWait, wait ?? DurableWait, out _, HoldUp);

        /// <param name="wait">For how long it is tried again when something other than a read is in the way.</param>
        /// <param name="readWait">The same while a read is under way.</param>
        /// <param name="hold">For how long the first try holds the store up; those after it <see cref="HoldUp"/>.</param>
        private static string? Try(LiteDatabase? db, TimeSpan wait, TimeSpan readWait, out bool heldByRead, TimeSpan hold)
        {
            heldByRead = false;
            if (db == null) return "it is not open";
            var store = Of(db);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            if (!Monitor.TryEnter(store.Gate, wait > HoldUp ? wait : HoldUp)) return "another checkpoint of it is under way";
            try
            {
                while (true)
                {
                    if (store.Lost) return "it was closed: what it read could no longer be trusted";
                    var why = Once(db, store, hold, out heldByRead, out var final);
                    hold = HoldUp;
                    if (why == null || final || clock.Elapsed >= (heldByRead ? readWait : wait)) return why;
                    Thread.Sleep(10);
                }
            }
            finally { Monitor.Exit(store.Gate); }
        }

        /// <summary>One try. Final: another would not end otherwise.</summary>
        private static string? Once(LiteDatabase db, Known store, TimeSpan hold, out bool heldByRead, out bool final)
        {
            (heldByRead, final) = (false, false);
            string? lost = null;
            try
            {
                var inside = InsideOf(db, store);
                SeenIdle(inside, HoldUp);                                // a late writer is waited for before anybody is held up
                var held = System.Diagnostics.Stopwatch.StartNew();
                if (!inside.Lock.TryEnterWriteLock(hold)) { heldByRead = true; return "a read of it is under way"; }
                try
                {
                    // Alone with the store: nothing is added to the queue, and no page belongs to a read.
                    var before = default(Reading);
                    try
                    {
                        if (!SeenIdle(inside, hold - held.Elapsed > HoldUp ? hold - held.Elapsed : HoldUp)) return "its log writer has not caught up";
                        before = Read(db);
                        if (before.PagesInUse != 0 && before.LogBytes != 0) return "a page of it is still being written or read";
                        BeforeCheckpointForTests?.Invoke(db);
                        inside.Checkpoint(db);
                        store.Stuck = null;
                        return null;
                    }
                    catch (Exception ex) when (ex is not AggregateException)
                    {
                        var why = (ex.InnerException ?? ex).Message;
                        if (!why.Contains("no pages in use", StringComparison.Ordinal) && !IndexDropped(db, before)) return why;
                        store.Lost = true;
                        lost = why;
                        inside.ForgetPages();                            // the file has every commit; a read that waits goes on before the store is closed
                    }
                }
                finally { inside.Lock.ExitWriteLock(); }
                final = true;
                Lose(db, store, lost);                                   // LiteDB does not close a store whose lock is held
                return lost;
            }
            catch (AggregateException ex)                                // what ended the writer's task
            {
                final = true;
                var why = (ex.InnerException ?? ex).Message;
                WriterDied(db, store, why);
                return why;
            }
            catch (LockRecursionException)                               // what this thread has open may be the very write asked for
            {
                final = true;
                return "this thread has a read or a transaction of it open";
            }
            catch (Exception ex) { return ex.Message; }
        }

        /// <summary>
        /// Returns once every commit made to the store so far is on disk, in its log: the next open reads it from there.
        /// It moves nothing and waits for no reader, only for the log writer. Null when they are there, or why that is not
        /// known; also when this thread has a transaction open, as a write it made last is then not committed. It never throws.
        /// </summary>
        internal static string? OnDisk(LiteDatabase? db, TimeSpan? wait = null)
        {
            if (db == null) return "its store is not open";
            var store = Of(db);
            try
            {
                if (store.Lost) return "its store was closed";
                if (InsideOf(db, store).OpenOnThisThread) return $"{store.Name} has a transaction open that is not committed";
                return SeenIdle(InsideOf(db, store), wait ?? DurableWait) ? null : $"{store.Name} has not caught up with its writes";
            }
            catch (AggregateException ex)
            {
                var why = (ex.InnerException ?? ex).Message;
                WriterDied(db, store, why);
                return why;
            }
            catch (Exception ex) { return ex.Message; }
        }

        /// <summary>Whether this thread has a write to the store open: what it writes there joins that one.</summary>
        internal static bool HasWriteOpenHere(LiteDatabase db) => InsideOf(db, Of(db)).OpenOnThisThread;

        /// <summary>
        /// Waits for the store's log writer for as long as it gets on, up to <paramref name="limit"/>: a slow disk has the time it needs,
        /// one that has written nothing for <see cref="DurableWait"/> has not. It never throws.
        /// </summary>
        internal static void WaitWhileItWrites(LiteDatabase db, TimeSpan limit)
        {
            try
            {
                var (store, inside, clock) = (Of(db), InsideOf(db, Of(db)), System.Diagnostics.Stopwatch.StartNew());
                var (seen, at) = ((store.LogFileBytes, inside.Waiting), clock.Elapsed);
                while (clock.Elapsed < limit && !SeenIdle(inside, TimeSpan.FromMilliseconds(20)))
                {
                    var now = (store.LogFileBytes, inside.Waiting);
                    if (now != seen) (seen, at) = (now, clock.Elapsed);
                    else if (clock.Elapsed - at >= DurableWait) return;
                }
            }
            catch (Exception) { }                                        // what ended the writer is met by the try that follows
        }

        /// <summary>
        /// One piece of work on the state, a block's apply or a settlement: whether it left a write open on any thread it went over. What
        /// LiteDB could neither commit nor undo stays open: whatever its thread writes to that store from then on joins it, returns as if
        /// it were written, and is lost at the end of the process.
        ///
        /// Such work goes on on another thread only where a write waits for its collection (DbExtensions.CommandAsync). It is in no write
        /// there, nor at its end, so one that is open on its own thread then was left. Writes of other threads are not looked at.
        /// </summary>
        internal sealed class WorkOnState : IDisposable
        {
            private static readonly AsyncLocal<WorkOnState?> Current = new();
            private readonly WorkOnState? _outer = Current.Value;
            private volatile string? _leftOpen;

            public WorkOnState() => Current.Value = this;
            public void Dispose() => Current.Value = _outer;

            /// <summary>Before the work waits, and with that may leave this thread. It never throws.</summary>
            internal static void LeavesThread() { if (Current.Value is { } work) _ = work.LeftOpen; }

            /// <summary>The store in which a write was left open, on this thread or one the work was on before, or null.</summary>
            public string? LeftOpen => _leftOpen ??= OpenOnThisThread();

            private static string? OpenOnThisThread()
            {
                try { return DbContext.Stores().Select(x => Opened(x.Db)).FirstOrDefault(x => x?.Inside!.OpenOnThisThread == true)?.Name; }
                catch (Exception ex) { ErrorLogUtility.LogError($"The stores could not be looked at for a write left open: {ex.Message}", "StoreCheckpoint.WorkOnState"); return null; }
            }

            private static Known? Opened(LiteDatabase db) => Stores.TryGetValue(db, out var store) && store.Path != null && !store.Lost ? store : null;
        }

        /// <summary>
        /// Puts everything committed to the store so far on disk: into its data file, or, while a read keeps that from it, into
        /// its log, from where the next open takes it. So a read that lasts holds up no write that must not be lost. Null when
        /// it is there, or why that is not known. It never throws. The exit does not use it: what is open there may be a
        /// write that was not finished, and the shutdown is then not clean.
        /// </summary>
        internal static string? Secure(LiteDatabase? db, TimeSpan? wait = null) =>
            Try(db, wait ?? DurableWait, StepWait, out var heldByRead, HoldUp) is { } why ? heldByRead ? OnDisk(db, wait) : why : null;

        /// <summary>
        /// As <see cref="Secure"/>, for a write nothing may go on without. Where the state is wiped, restored, rebuilt or rolled
        /// back it is given <see cref="RepairWait"/>: to give up there because the disk is slow leaves the state in pieces.
        /// </summary>
        internal static void Require(LiteDatabase? db, TimeSpan? wait = null)
        {
            if (Secure(db, wait) is { } why) throw new IOException($"The write is not known to be on disk: {why}.");
        }

        /// <summary>How long a state that is wiped, restored, rebuilt or rolled back waits for its writes before it is not taken for whole.</summary>
        internal static TimeSpan RepairWait = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Returns once every commit made so far to any store, or to <paramref name="these"/>, is on disk, as <see cref="OnDisk"/>, within
        /// <paramref name="wait"/> for all of them together. Null when they are there, or the first store for which that is not known.
        /// </summary>
        internal static string? AllOnDisk(TimeSpan wait, IEnumerable<LiteDatabase>? these = null)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var db in these ?? DbContext.Stores().Select(x => x.Db))
                if (OnDisk(db, wait > clock.Elapsed ? wait - clock.Elapsed : TimeSpan.Zero) is { } why) return why;
            return null;
        }

        /// <summary>
        /// Rebuilds a store's file (at the start only, before anything else uses it). When it throws, what the store holds in
        /// memory no longer goes with its file: the caller closes it and opens the file again (DbContext.RebuildWallet).
        /// </summary>
        internal static void Rebuild(ILiteDatabase db)
        {
            Require(db as LiteDatabase);
            db.Rebuild();
        }

        /// <summary>LiteDB starts its count of commits again when it drops the index of the log, which only a checkpoint that went through may do.</summary>
        private static bool IndexDropped(LiteDatabase db, Reading before)
        {
            try { return before.ReadVersion > 0 && Read(db).ReadVersion < before.ReadVersion; }
            catch { return false; }
        }

        private static void Lose(LiteDatabase db, Known store, string why)
        {
            BeforeDisposeForTests?.Invoke(db);
            try { Release(db); }
            catch (Exception ex) { ErrorLogUtility.LogError($"{store.Name} did not close: {(ex.InnerException ?? ex).Message}", "StoreCheckpoint.Lose()"); }
            NodeShutdown.EndStateUnsure($"{store.Name} read rows from before its last commits after a checkpoint failed ({why}). Its file is whole. Start the node again: it restores the state from a snapshot.", restartHelps: true);
        }

        private static void WriterDied(LiteDatabase db, Known store, string why)
        {
            // A block may already be on disk without its state. Record this outside the state
            // stores, even when the writer that failed is the one that holds the state status.
            if (!ReferenceEquals(db, DbContext.DB_Settings) &&
                (ReferenceEquals(db, DbContext.DB) || StateSnapshotService.StateStores.Contains(db)))
            {
                try { StateTreiStatusService.NoteWriterFailure(store.Name); }
                catch (Exception ex)
                {
                    why += $" The record of missing state writes could not be saved ({ex.Message}). Rebuild the state before using this node.";
                }
            }
            var free = "";
            try { free = $" {FreeDiskBytes(GetPathUtility.GetDatabasePath()) >> 20:N0} MB are free on it."; } catch (Exception) { } // the figure only helps the operator
            NodeShutdown.EndStateUnsure($"{store.Name} can no longer be written to ({why}): commits since then are not on disk. Check that the disk is not full and is healthy, then start the node again.{free}", restartHelps: false);
        }

        // ── The steps ───────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The lock a store's writers outside a block hold, where they have one: the step leaves the store to them. For the
        /// others (peers, wallet, config, keys, settings) the store's own lock keeps every commit out.
        /// </summary>
        private static object? WritersLock(LiteDatabase db) =>
            ReferenceEquals(db, DbContext.DB_Mempool) ? MempoolEvictionUtility.AdmitLock
            : ReferenceEquals(db, DbContext.DB_Snapshot) ? StateSnapshotService.SlotWrites
            : null;

        /// <summary>
        /// After a block's automatic or explicit commit, before the next can add more pages.
        /// A batch can put us over the limit once. Let the writer catch up while it makes progress.
        /// A stopped writer belongs to the timer. Nothing here may turn a commit into a failed write.
        /// </summary>
        private static void AfterBlockCommit(LiteDatabase db, Known store, Inside inside)
        {
            try
            {
                if (store.Lost || store.Closed || inside.OpenOnThisThread) return;
                var waiting = inside.Waiting;
                // Build.Flush used the backlog as a reason to move a due log. Remember
                // it here, before waiting brings the queue back under the limit.
                var behind = waiting > MostWaiting;
                if (behind)
                {
                    var progressed = Environment.TickCount64;
                    do
                    {
                        Thread.Sleep(1);
                        var left = inside.Waiting;
                        if (left < waiting) progressed = Environment.TickCount64;
                        else if (Environment.TickCount64 - progressed >= DurableWait.TotalMilliseconds) return;
                        waiting = left;
                    } while (waiting > MostWaiting);
                }
                // A reader can hold the log over the limit for many commits. Keep waiting
                // for the writer above, but give the failed checkpoint its usual retry delay.
                if (DateTime.UtcNow < store.NotBefore) return;
                if (inside.LogBytes / PageBytes < (behind ? DuePages : LongPages) || inside.Lock.IsReadLockHeld) return;
                // As on the timer, wait outside the store lock and check again under it.
                // A long block must not wait for the next block to try its checkpoint.
                WaitWhileItWrites(db, MostPatience); // another thread can go on adding work
                StepTook(db, waitedForWriter: true);
            }
            catch (Exception) { } // the commit already succeeded
        }

        /// <summary>
        /// Checkpoints the store if its log is long enough. Never throws, and a store that is busy is left for a later step:
        /// nothing depends on it but the length of the log.
        /// </summary>
        internal static void Step(LiteDatabase? db) => StepTook(db);

        /// <summary>
        /// Whether the store takes no more for now from those who do not have to write: its writer is behind (see
        /// <see cref="MostWaiting"/>), or its log could not be moved for so long that it holds <see cref="MostPages"/>. What is
        /// refused for it is sent again by its sender. A block's own writes are never refused: they go at the disk's pace.
        /// </summary>
        internal static bool IsFarBehind(LiteDatabase? db)
        {
            if (db == null) return false;
            var inside = InsideOf(db, Of(db));
            return Of(db).Behind || inside.Waiting >= MostWaiting || HasAsMuchAsItMay(db);
        }

        /// <summary>The second of the two alone, for a write whose sender is answered only once it is on disk: one such cannot put the writer behind.</summary>
        internal static bool HasAsMuchAsItMay(LiteDatabase? db) => db != null && InsideOf(db, Of(db)).LogBytes / PageBytes >= MostPages;

        /// <summary>What the sender of something that was refused for it is told.</summary>
        internal const string FarBehind = "the disk of this node does not keep up with what it is sent; send it again later";

        private static DateTime _patientAgain;
        private static DateTime _longHoldUpAgain;

        /// <summary>Waits for the writer of a long log. Null when it has caught up.</summary>
        private static string? WaitForWriter(LiteDatabase db, long pages)
        {
            var most = Patience * ((double)pages / Math.Max(1, LongPages));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var why = OnDisk(db, most < MostPatience ? most : MostPatience);
            if (clock.Elapsed > HoldUp) _patientAgain = DateTime.UtcNow + clock.Elapsed * PatienceRest;
            return why;
        }

        /// <summary>How long the store's log is. The file does not show what still waits in memory.</summary>
        private static long PagesOf(Known store, Inside inside) => Math.Max(store.LogFileBytes, inside.LogBytes) / PageBytes;

        /// <summary>The step, and the time it cost without a checkpoint to show for it: all of it, or what was waited before one.</summary>
        /// <param name="waitedForWriter">
        /// The timer and the step within a block already waited outside the store lock. They need no rest and hold a store up for half of
        /// <see cref="LongHoldUp"/> at the most, and one whose writer is behind at every step: commits that never wait for the disk
        /// would else keep it behind for as long as they follow one another.
        /// </param>
        private static TimeSpan StepTook(LiteDatabase? db, bool waitedForWriter = false)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (db == null || !Stores.TryGetValue(db, out var store) || store.Path == null || store.Lost) return default;
                var inside = InsideOf(db, store);
                var pages = PagesOf(store, inside);
                if (pages < DuePages) { (store.SaidLongAt, store.Behind) = (0, false); return default; }
                if (pages >= LongPages && pages >= 2 * store.SaidLongAt)
                {
                    store.SaidLongAt = pages;
                    ErrorLogUtility.LogError($"The log of {store.Name} holds {pages:N0} pages ({pages * PageBytes >> 20:N0} MB) that could not be moved into its data file yet. Nothing is lost; reads and the next start after a crash get slower.", "StoreCheckpoint.Step()");
                }
                store.Behind |= inside.Waiting >= MostWaiting;
                var isLong = pages >= LongPages;
                if (!store.Behind && !waitedForWriter)
                {
                    if (DateTime.UtcNow < store.NotBefore) return default;
                    if (isLong && DateTime.UtcNow < _patientAgain) return default;   // at a later step
                    if (isLong && WaitForWriter(db, pages) != null)
                    {
                        store.NotBefore = DateTime.UtcNow + AgainAfter;
                        return clock.Elapsed;
                    }
                }
                var writers = WritersLock(db);
                if (writers != null && !Monitor.TryEnter(writers, HoldUp)) return clock.Elapsed;
                try
                {
                    var behind = store.Behind && waitedForWriter;
                    if (store.Behind && !waitedForWriter && OnDisk(db, MostPatience) != null) return clock.Elapsed;      // the next step waits on
                    store.Behind = false;
                    var waited = clock.Elapsed;
                    var wait = isLong ? StepWait : TimeSpan.Zero;
                    var hold = HoldUp;
                    if (isLong && store.LongStayed && DateTime.UtcNow >= _longHoldUpAgain)
                    {
                        hold = waitedForWriter ? LongHoldUp / 2 : LongHoldUp;
                        _longHoldUpAgain = DateTime.UtcNow + LongHoldUpEvery;
                    }
                    if (behind) hold = LongHoldUp / 2;
                    var why = Try(db, wait, wait, out _, hold);
                    store.Behind = behind && why != null && OnDisk(db, TimeSpan.Zero) != null;
                    store.LongStayed = isLong && why != null;
                    store.NotBefore = why == null ? default : DateTime.UtcNow + AgainAfter;
                    if (why != null && DateTime.UtcNow - store.SaidAt > TimeSpan.FromMinutes(10))
                    {
                        store.SaidAt = DateTime.UtcNow;
                        LogUtility.Log($"The log of {store.Name} ({pages:N0} pages) stays for now: {why}.", "StoreCheckpoint.Step()");
                    }
                    return why == null ? waited : clock.Elapsed;
                }
                finally { if (writers != null) Monitor.Exit(writers); }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"A checkpoint step failed: {ex.Message}", "StoreCheckpoint.Step()"); return clock.Elapsed; }
        }

        /// <summary>
        /// Between two blocks, for every store: after a block's state is applied and recorded, with the block lock (or a
        /// rebuild's or a restore's hold on the state) still held, so nothing writes to the state's stores. Stores that are
        /// busy cost the block <see cref="StepWait"/> together, not each: the next step begins with the store behind the one that
        /// used that up. A disk that is slow costs one block <see cref="MostPatience"/> at the most, and a log that is long because
        /// it is always read, <see cref="LongHoldUp"/>; the checkpoint itself comes on top.
        /// </summary>
        internal static void StepAll()
        {
            try
            {
                var lost = TimeSpan.Zero;
                var stores = DbContext.Stores();
                var first = _firstStore;
                for (var i = 0; i < stores.Count; i++)
                {
                    var at = (first + i) % stores.Count;
                    if ((lost += StepTook(stores[at].Db)) < StepWait) continue;
                    _firstStore = at + 1;
                    return;
                }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"A checkpoint step failed: {ex.Message}", "StoreCheckpoint.StepAll()"); }
        }

        private static int _firstStore;

        /// <summary>Tests: as before any step was made.</summary>
        internal static void ResetStepsForTests() => (_firstStore, _patientAgain, _longHoldUpAgain) = (0, default, default);

        /// <summary>Tests: whether the last step of the store was tried and did not get through.</summary>
        internal static bool LastStepFailedForTests(LiteDatabase db) => Of(db).NotBefore != default;

        /// <summary>Every open store, whatever the length of its log (at the start, and after a restore).</summary>
        internal static void All()
        {
            foreach (var store in DbContext.Stores())
                if (Try(store.Db) is { } why) LogUtility.Log($"The log of {store.Name} stays for now: {why}.", "StoreCheckpoint.All()");
        }

        /// <summary>Whether a store's log writer failed, or owes pages and has stopped writing, or a write to it was left open: its commits return and are lost.</summary>
        private static void WatchWriter(LiteDatabase db)
        {
            if (!Stores.TryGetValue(db, out var store) || store.Path == null || store.Lost) return;
            // One write that is open at three ticks and took no page between them was left so (see WorkOnState): no log is moved any more, and what its thread writes is lost.
            store.Writing = InsideOf(db, store).Writing.Where(write => store.Room?.IsBlockWrite(write.Thread) != true)
                .ToDictionary(write => write, write => store.Writing.TryGetValue(write, out var ticks) ? ticks + 1 : 1);
            if (store.Writing.ContainsValue(3))
                NodeShutdown.EndStateUnsure($"A write to {store.Name} was neither finished nor undone: what was written after it may not be saved. Start the node again: it restores the state from a snapshot.", restartHelps: true);
            // One that failed in the flush after its last page leaves none behind: only its task tells.
            bool idle;
            try { idle = InsideOf(db, store).AllWritten(); }
            catch (AggregateException ex) { WriterDied(db, store, (ex.InnerException ?? ex).Message); return; }
            var now = Read(db);
            var written = store.LogFileBytes;
            if (idle && (now.Queued == 0 && now.PagesInUse == 0 || written >= now.LogBytes)) { store.Stuck = null; return; }
            if (store.Stuck is not { } stuck || stuck.File != written) { store.Stuck = (written, DateTime.UtcNow); return; }
            if (DateTime.UtcNow - stuck.Since < WriterDeadAfter) return;
            switch (InsideOf(db, store).RestartEndedWriter(db))
            {
                case WriterRecovery.Busy: return;
                case WriterRecovery.Restarted:
                    store.Stuck = null;
                    LogUtility.Log($"Restarted the log writer for {store.Name} after its task ended with the running flag set.", "StoreCheckpoint.WatchWriter()");
                    return;
            }
            WriterDied(db, store, $"its log has not been written to for {(DateTime.UtcNow - stuck.Since).TotalSeconds:0} s while {(now.LogBytes > written ? $"{(now.LogBytes - written) / PageBytes} page(s) wait" : "its last flush has not ended")}");
        }

        // ── The timer, for when no block comes ──────────────────────────────────────────────────

        /// <summary>Held by a timer's step: work on the state outside a block (NodeShutdown.BeginStateWork) begins after it, never beside it.</summary>
        internal static readonly object TimerStep = new();

        private static Timer? _timer;
        private static int _ticking;

        internal static void StartTimer() => _timer ??= new Timer(_ => OnTimer(), null, LookEvery, LookEvery);
        internal static void OnTimer() { if (DateTime.UtcNow >= _tickAt) Tick(); else Look(); }
        private static DateTime _tickAt;

        /// <summary>Looks after every log writer and, when no block, rebuild or restore is under way, does the step of a block.</summary>
        internal static void Tick() => Beat(watch: true, DuePages);

        /// <summary>Between two ticks: only what cannot wait for the next, a log of <see cref="SoonPages"/> or a store whose writer was behind. It reads lengths, and takes no lock unless there is one.</summary>
        internal static void Look() => Beat(watch: false, SoonPages);

        private static void Beat(bool watch, long from)
        {
            if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
            try
            {
                // Only now: one that finds a look under way is made up for a second later, not half a minute.
                if (watch) _tickAt = DateTime.UtcNow + TimerEvery;
                if (!watch && !DbContext.Stores().Any(x => IsDue(x.Db, from))) return;
                DbBackgroundWork.Run(() =>
                {
                    foreach (var store in DbContext.Stores())
                    {
                        try { if (watch) WatchWriter(store.Db); }
                        catch (Exception ex) { ErrorLogUtility.LogError($"The log writer of {store.Name} could not be looked at: {ex.Message}", "StoreCheckpoint.Tick()"); }
                    }
                    foreach (var store in DbContext.Stores()) StepBetweenBlocks(store.Db, from);
                });
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"The checkpoint timer failed: {ex.Message}", "StoreCheckpoint.Tick()"); }
            finally { Volatile.Write(ref _ticking, 0); }
        }

        private static bool IsDue(LiteDatabase db, long from) =>
            Stores.TryGetValue(db, out var store) && store.Path != null && !store.Lost && (store.Behind || PagesOf(store, InsideOf(db, store)) >= from);

        /// <summary>
        /// The timer's step of one store. Its writer is waited for first, with nothing held; the block lock is taken for this store
        /// alone, so a block that comes meanwhile waits for one short try, or for one log to be moved.
        /// </summary>
        private static void StepBetweenBlocks(LiteDatabase db, long from)
        {
            if (!IsDue(db, from)) return;
            OnDisk(db, LookEvery);                                                           // not caught up: tried all the same, under the lock nothing is added
            if (!BlockValidatorService.ValidateBlockSemaphore.Wait(0)) return;               // a block is in hand: it does the step itself
            try { lock (TimerStep) if (!NodeShutdown.StateWorkUnderWay && !NodeShutdown.Stopping) StepTook(db, waitedForWriter: true); }
            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
        }

        // ── Closing ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Closes a store as it is: its last writes stay in its log, for the next open. The only way a store is closed, as LiteDB's
        /// own throws when it meets the log writer at work, and leaves the files open. Throws when the store does not close.
        /// </summary>
        internal static void Release(LiteDatabase db, TimeSpan? wait = null)
        {
            WaitForWriterToEnd(db, wait ?? DurableWait);
            db.Dispose();
        }

        /// <summary>Returns once the log writer has ended, or after <paramref name="wait"/>. One that failed is left to the close, which meets it.</summary>
        internal static void WaitForWriterToEnd(LiteDatabase db, TimeSpan wait)
        {
            try { SeenIdle(InsideOf(db, Of(db)), wait); }
            catch (Exception) { }
        }

        /// <summary>
        /// Closes a store for good with every commit it returned from in its data file: a checkpoint, then the close. A log
        /// that is there afterwards was written to in between. Null when it is closed with everything on disk, or why not.
        /// </summary>
        internal static string? Close(string name, LiteDatabase db)
        {
            var store = Of(db);
            if (store.Lost) return $"{name}: it was closed after a checkpoint failed";
            // The same handle can still be in DbContext when a second close begins.
            // Only a completed close counts. A reopened store has its own record.
            if (store.Closed) return null;
            if (Try(db) is { } open) return $"{name}: {open}";
            long logThen;
            try { logThen = Read(db).LogBytes; }                     // more than nothing when it holds a transaction that was rolled back
            catch (Exception ex) { return $"{name}: {ex.Message}"; }
            BeforeDisposeForTests?.Invoke(db);
            for (var attempt = 1; ; attempt++)
            {
                try { Release(db, TimeSpan.FromMilliseconds(100)); break; }
                catch (Exception ex)
                {
                    if (attempt == 10) return $"{name}: {(ex.InnerException ?? ex).Message}";
                    Thread.Sleep(100);
                }
            }
            if (store.Path != null && store.LogFileBytes > logThen) return $"{name}: it was written to while it closed";
            store.Closed = true;
            return null;
        }

        /// <summary>
        /// Whether the disk has room for a restore, which puts one collection at a time through a log. Null when it has, or
        /// when that cannot be told; else the message for the operator.
        /// </summary>
        internal static string? NoRoomForRestore()
        {
            try
            {
                // With no snapshot that the restore would take there is none: the node goes on with the state it has.
                if (SnapshotRestoreUtility.SlotFor(Globals.LastBlock.Height) == null) return null;
                var largest = new[] { DbContext.RSRV_DB_ASTATE_TREI, DbContext.RSRV_DB_SCSTATE_TREI, DbContext.RSRV_DB_VBTC, DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS, DbContext.RSRV_DB_BTC_ATTEST, DbContext.RSRV_DB_PRIVACY }
                    .Select(x => new FileInfo(GetPathUtility.GetDatabasePath() + x)).Where(x => x.Exists).Select(x => x.Length).DefaultIfEmpty(0).Max();
                var needed = Math.Min(largest, 1L << 30) + (64L << 20);
                var free = FreeDiskBytes(GetPathUtility.GetDatabasePath());
                return free >= needed ? null
                    : $"The disk is short of space ({free >> 20:N0} MB free, {needed >> 20:N0} MB needed). The node does not start. Free some space, then start it again.";
            }
            catch (Exception ex)
            {
                LogUtility.Log($"The free disk space could not be read: {ex.Message}", "StoreCheckpoint.NoRoomForRestore()");
                return null;
            }
        }

        /// <summary>
        /// Whether the disk is as good as full, asked before the first store is opened: opening one writes to it. A service
        /// manager that starts the node again and again then has it write nothing. Null when it is not, or when that cannot
        /// be told; else the message for the operator.
        /// </summary>
        internal static string? DiskFull()
        {
            try
            {
                var free = FreeDiskBytes(GetPathUtility.GetDatabasePath());
                return free >= LeastFreeBytes ? null : $"The disk is full ({free >> 20:N0} MB free, {LeastFreeBytes >> 20:N0} MB needed). The node does not start, and its databases were not opened. Free some space, then start it again.";
            }
            catch (Exception) { return null; }                          // a folder whose disk is not known is opened as before
        }

        private const long LeastFreeBytes = 64L << 20;

        /// <summary>Test seam.</summary>
        internal static Func<string, long> FreeDiskBytes = folder => new DriveInfo(folder).AvailableFreeSpace;
    }
}
