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
    /// the writer is first seen idle (<see cref="Settled"/>), and the caller holds the lock the store's writers hold. A
    /// store that lost its index all the same (it has writers under no common lock) is closed at once and the node ends,
    /// with its shutdown not marked clean: the file is whole, and is read afresh at the next start.
    /// </summary>
    internal static class StoreCheckpoint
    {
        private const int PageBytes = 8192;
        /// <summary>A log is moved into its data file from this many pages on (what LiteDB's own setting was).</summary>
        internal static long DuePages = 1_000;
        /// <summary>A log this long is reported, and its checkpoint may wait for the store's readers.</summary>
        internal static long LongPages = 10_000;
        /// <summary>How long a step between blocks waits for one store's writer, and for a long log.</summary>
        internal static TimeSpan StepWait = TimeSpan.FromMilliseconds(100);
        internal static TimeSpan LongStepWait = TimeSpan.FromSeconds(2);
        /// <summary>How long a caller that needs its write on disk waits for the writer.</summary>
        internal static TimeSpan DurableWait = TimeSpan.FromSeconds(5);
        /// <summary>While a read is under way, the log complete on disk and not growing for this long is idle too.</summary>
        internal static TimeSpan SteadyFor = TimeSpan.FromSeconds(1);
        /// <summary>A step that did not get through is tried again after this; one that waited for a long read, after the second.</summary>
        internal static TimeSpan AgainAfter = TimeSpan.FromSeconds(10);
        internal static TimeSpan AgainAfterLongRead = TimeSpan.FromMinutes(30);
        /// <summary>A log writer that owes pages and has written none for this long is taken for dead.</summary>
        internal static TimeSpan WriterDeadAfter = TimeSpan.FromSeconds(60);
        internal static TimeSpan TimerEvery = TimeSpan.FromSeconds(30);

        /// <summary>Test seam: runs once a store was seen idle, before its checkpoint.</summary>
        internal static Action<LiteDatabase>? BeforeCheckpointForTests;
        /// <summary>Test seam: runs after a closing store's last checkpoint, before it is disposed.</summary>
        internal static Action<LiteDatabase>? BeforeDisposeForTests;

        private sealed class Known
        {
            public string? Path;
            public string Name = "a store";
            public readonly object Gate = new();
            public volatile bool Lost;
            public DateTime NotBefore;
            public DateTime SaidAt;
            public long SaidLongAt;
            public (long File, DateTime Since)? Stuck;
            public string LogPath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path!) ?? "", $"{System.IO.Path.GetFileNameWithoutExtension(Path)}-log{System.IO.Path.GetExtension(Path)}");
            public long LogFileBytes { get { var log = new FileInfo(LogPath); return log.Exists ? log.Length : 0; } }
            public LogWriter? Writer;
        }

        /// <summary>
        /// A store's log writer, which LiteDB keeps to itself: a queue of pages and the task that empties it. Under the lock
        /// the writer is started under, an ended task and an empty queue mean that every page of every commit made so far is
        /// in the log file and flushed. The names are those of the LiteDB shipped with the node; a test holds them.
        /// </summary>
        private sealed class LogWriter
        {
            private const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            private readonly object _queue;
            private readonly Func<Task?> _task;
            private readonly Func<int> _length;

            private LogWriter(object writer)
            {
                var type = writer.GetType();
                var task = type.GetField("_task", Any)!;
                var length = type.GetProperty("Length", Any)!;
                _queue = type.GetField("_queue", Any)!.GetValue(writer)!;
                _task = () => (Task?)task.GetValue(writer);
                _length = () => (int)length.GetValue(writer)!;
                _ = (_task(), _length());                             // not there: found out now, not at the first use
            }

            /// <summary>Null when this LiteDB is built otherwise.</summary>
            public static LogWriter? Of(LiteDatabase db)
            {
                try
                {
                    var engine = typeof(LiteDatabase).GetField("_engine", Any)!.GetValue(db)!;
                    var disk = engine.GetType().GetField("_disk", Any)!.GetValue(engine)!;
                    return new LogWriter(disk.GetType().GetProperty("Queue", Any)!.GetValue(disk)!);
                }
                catch (Exception ex) when (ex is NullReferenceException or InvalidCastException or ArgumentNullException) { return null; }
            }

            /// <summary>True when every page is written, false while some are not. Throws what ended the writer, if anything did.</summary>
            public bool AllWritten()
            {
                lock (_queue)
                {
                    var task = _task();
                    if (task is { IsFaulted: true }) throw task.Exception!;
                    return _length() == 0 && task is null or { IsCompleted: true };
                }
            }
        }

        private static LogWriter? WriterOf(LiteDatabase db, Known store) => store.Writer ??= LogWriter.Of(db);

        private static readonly ConditionalWeakTable<LiteDatabase, Known> Stores = new();
        private static Known Of(LiteDatabase db) => Stores.GetValue(db, _ => new Known());

        // ── Opening ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Opens a store, with LiteDB's own checkpoints off before anything is written to it (index builds included). A file
        /// from a build that left them on is changed by the first open. A build that knows nothing of this can open the file
        /// again: it keeps the setting and reads the log.
        ///
        /// What the last run left in the log is put into the file before anything is read. LiteDB numbers its transactions from
        /// one again after a checkpoint, while a commit that waited for that checkpoint keeps its old number: a log can hold two
        /// of one number, and the index LiteDB builds from it then takes the older one's pages for the newest. A checkpoint does
        /// not use that index, it copies the pages in the order they were written.
        /// </summary>
        internal static LiteDatabase Open(string path, BsonMapper? mapper = null)
        {
            var db = new LiteDatabase(new ConnectionString { Filename = path, Connection = ConnectionType.Direct, ReadOnly = false }, mapper);
            try { db.Checkpoint(); }                                    // nothing to do for an empty log
            catch (Exception ex)
            {
                try { db.Dispose(); } catch (Exception) { }             // the log stays as it was, for the next try
                throw new IOException($"The last writes to {path} could not be put into it: {(ex.InnerException ?? ex).Message}", ex);
            }
            Stores.Add(db, new Known { Path = path, Name = Path.GetFileName(path) });
            if (db.CheckpointSize != 0) db.CheckpointSize = 0;
            return db;
        }

        /// <summary>A copy of a store, in memory, to read.</summary>
        internal static LiteDatabase OpenCopy(MemoryStream copy) => new(copy);

        // ── One checkpoint ──────────────────────────────────────────────────────────────────────

        private readonly record struct Reading(long Queued, long PagesInUse, long LogBytes, int ReadVersion);

        private static Reading Read(LiteDatabase db)
        {
            var info = db.GetCollection("$database").FindAll().First();
            return new Reading(info["asyncQueueLength"].AsInt32, info["cache"]["pagesInUse"].AsInt32, (uint)info["logFileSize"].AsInt32, info["currentReadVersion"].AsInt32);
        }

        /// <summary>
        /// Waits until every page committed so far is written and given back: none queued, none in use. A read holds pages
        /// too, so while one is under way the log on disk being complete and not growing for <see cref="SteadyFor"/> counts
        /// as well: the checkpoint itself then waits for the read. Null, or what it still waited for.
        /// </summary>
        private static string? Settled(LiteDatabase db, Known store, TimeSpan wait, out Reading now)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            (long Log, TimeSpan Since)? steady = null;
            while (true)
            {
                now = Read(db);
                if (now.Queued == 0 && (now.PagesInUse == 0 || now.LogBytes == 0)) return null;
                if (now.Queued == 0 && store.Path != null && store.LogFileBytes >= now.LogBytes && ReadUnderWay(db))
                {
                    if (steady is not { } s || s.Log != now.LogBytes) steady = (now.LogBytes, clock.Elapsed);
                    else if (clock.Elapsed - s.Since >= SteadyFor) return null;
                }
                else steady = null;
                if (clock.Elapsed >= wait)
                    return now.Queued > 0 ? $"its log writer has not caught up, {now.Queued} page(s) wait" : "a page of it is still being written or read";
                Thread.Sleep(1);
            }
        }

        /// <summary>A transaction of another thread, or one this thread has open besides this query: without one, a page in use is the log writer's.</summary>
        private static bool ReadUnderWay(LiteDatabase db)
        {
            try { return db.GetCollection("$transactions").FindAll().Count() > 1; }
            catch (Exception) { return true; }                       // the list changed while it was read: there are others
        }

        /// <summary>
        /// Puts everything committed to the store so far into its data file, flushed. Null when that is done, or why not;
        /// it never throws. The caller holds the lock the store's writers hold, where they have one.
        /// </summary>
        internal static string? Try(LiteDatabase? db, TimeSpan? wait = null) => Try(db, wait ?? DurableWait, out _);

        private static string? Try(LiteDatabase? db, TimeSpan wait, out bool heldByRead)
        {
            heldByRead = false;
            if (db == null) return "it is not open";
            var store = Of(db);
            lock (store.Gate)
            {
                string? why = null;
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    if (store.Lost) return "it was closed: what it read could no longer be trusted";
                    var before = default(Reading);
                    try
                    {
                        if ((why = Settled(db, store, wait, out before)) != null) return why;
                        BeforeCheckpointForTests?.Invoke(db);
                        db.Checkpoint();
                        store.Stuck = null;
                        return null;
                    }
                    catch (Exception ex)
                    {
                        why = (ex.InnerException ?? ex).Message;
                        if (why.Contains("no pages in use", StringComparison.Ordinal) || IndexDropped(db, before)) { Lose(db, store, why); return why; }
                        if (ex is AggregateException) { WriterDied(store, why); return why; }       // what ended the writer's task
                        heldByRead = ex is LiteException { ErrorCode: LiteException.LOCK_TIMEOUT };
                        if (heldByRead || ex is LockRecursionException) return why;                  // a read (here: this thread's own) holds it
                        Thread.Sleep(50);
                    }
                }
                return why;
            }
        }

        /// <summary>
        /// Returns once every commit made to the store so far is on disk, in its log: the next open reads it from there.
        /// It moves nothing and waits for no reader, only for the log writer. Null when they are there, or why that is not
        /// known. It never throws.
        /// </summary>
        internal static string? OnDisk(LiteDatabase? db, TimeSpan? wait = null)
        {
            if (db == null) return "its store is not open";
            var store = Of(db);
            try
            {
                if (store.Lost) return "its store was closed";
                if (WriterOf(db, store) is not { } writer) return Try(db, wait);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (!writer.AllWritten())
                {
                    if (clock.Elapsed >= (wait ?? DurableWait)) return $"{store.Name} has not caught up with its writes";
                    Thread.Sleep(1);
                }
                return null;
            }
            catch (AggregateException ex)
            {
                var why = (ex.InnerException ?? ex).Message;
                WriterDied(store, why);
                return why;
            }
            catch (Exception ex) { return ex.Message; }
        }

        /// <summary>As <see cref="Try(LiteDatabase, TimeSpan?)"/>, for a write nothing may go on without.</summary>
        internal static void Require(LiteDatabase? db)
        {
            if (Try(db) is { } why) throw new IOException($"The write is not known to be on disk: {why}.");
        }

        /// <summary>Rebuilds a store's file (at the start only, before anything else uses it).</summary>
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
            store.Lost = true;
            // At once: a commit made on the old pages would damage the file, which is whole now.
            try { db.Dispose(); }
            catch (Exception ex) { ErrorLogUtility.LogError($"{store.Name} did not close: {(ex.InnerException ?? ex).Message}", "StoreCheckpoint.Lose()"); }
            NodeShutdown.EndStateUnsure($"{store.Name} read rows from before its last commits after a checkpoint failed ({why}). Its file is whole. Start the node again: it restores the state from a snapshot.", restartHelps: true);
        }

        private static void WriterDied(Known store, string why)
        {
            var free = "";
            try { free = $" {FreeDiskBytes(GetPathUtility.GetDatabasePath()) >> 20:N0} MB are free on it."; } catch (Exception) { } // the figure only helps the operator
            NodeShutdown.EndStateUnsure($"{store.Name} can no longer be written to ({why}): commits since then are not on disk. Check that the disk is not full and is healthy, then start the node again.{free}", restartHelps: false);
        }

        // ── The steps ───────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The lock a store's writers outside a block hold, where they have one. The others (peers, wallet, config, keys,
        /// settings) are written under several locks or none: a commit that falls between the idle check and the checkpoint
        /// can still meet it, and is then handled as described above.
        /// </summary>
        private static object? WritersLock(LiteDatabase db) =>
            ReferenceEquals(db, DbContext.DB_Mempool) ? MempoolEvictionUtility.AdmitLock
            : ReferenceEquals(db, DbContext.DB_Snapshot) ? StateSnapshotService.SlotWrites
            : null;

        /// <summary>
        /// Checkpoints the store if its log is long enough. Never throws, and a store that is busy is left for a later step:
        /// nothing depends on it but the length of the log.
        /// </summary>
        internal static void Step(LiteDatabase? db)
        {
            try
            {
                if (db == null || !Stores.TryGetValue(db, out var store) || store.Path == null || store.Lost) return;
                var pages = store.LogFileBytes / PageBytes;
                if (pages < DuePages) { store.SaidLongAt = 0; return; }
                if (pages >= LongPages && pages >= 2 * store.SaidLongAt)
                {
                    store.SaidLongAt = pages;
                    ErrorLogUtility.LogError($"The log of {store.Name} holds {pages:N0} pages ({pages * PageBytes >> 20:N0} MB) that could not be moved into its data file yet. Nothing is lost; reads and the next start after a crash get slower.", "StoreCheckpoint.Step()");
                }
                if (DateTime.UtcNow < store.NotBefore) return;
                var writers = WritersLock(db);
                if (writers != null && !Monitor.TryEnter(writers, StepWait)) return;
                try
                {
                    var why = Try(db, pages >= LongPages ? LongStepWait : StepWait, out var heldByRead);
                    store.NotBefore = why == null ? default : DateTime.UtcNow + (heldByRead ? AgainAfterLongRead : AgainAfter);
                    if (why != null && DateTime.UtcNow - store.SaidAt > TimeSpan.FromMinutes(10))
                    {
                        store.SaidAt = DateTime.UtcNow;
                        LogUtility.Log($"The log of {store.Name} ({pages:N0} pages) stays for now: {why}.", "StoreCheckpoint.Step()");
                    }
                }
                finally { if (writers != null) Monitor.Exit(writers); }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"A checkpoint step failed: {ex.Message}", "StoreCheckpoint.Step()"); }
        }

        /// <summary>
        /// Between two blocks, for every store: after a block's state is applied and recorded, with the block lock (or a
        /// rebuild's or a restore's hold on the state) still held, so nothing writes to the state's stores.
        /// </summary>
        internal static void StepAll()
        {
            try { foreach (var store in DbContext.Stores()) Step(store.Db); }
            catch (Exception ex) { ErrorLogUtility.LogError($"A checkpoint step failed: {ex.Message}", "StoreCheckpoint.StepAll()"); }
        }

        /// <summary>Every open store, whatever the length of its log (at the start, and after a restore).</summary>
        internal static void All()
        {
            foreach (var store in DbContext.Stores())
                if (Try(store.Db) is { } why) LogUtility.Log($"The log of {store.Name} stays for now: {why}.", "StoreCheckpoint.All()");
        }

        /// <summary>Whether a store's log writer owes pages and has stopped writing: its commits return and are lost.</summary>
        private static void WatchWriter(LiteDatabase db)
        {
            if (!Stores.TryGetValue(db, out var store) || store.Path == null || store.Lost) return;
            var now = Read(db);
            var written = store.LogFileBytes;
            if (now.Queued == 0 && now.PagesInUse == 0 || written >= now.LogBytes) { store.Stuck = null; return; }
            if (store.Stuck is not { } stuck || stuck.File != written) { store.Stuck = (written, DateTime.UtcNow); return; }
            if (DateTime.UtcNow - stuck.Since < WriterDeadAfter) return;
            WriterDied(store, $"its log has not been written to for {(DateTime.UtcNow - stuck.Since).TotalSeconds:0} s while {(now.LogBytes - written) / PageBytes} page(s) wait");
        }

        // ── The timer, for when no block comes ──────────────────────────────────────────────────

        /// <summary>Held by a timer's step: work on the state outside a block (NodeShutdown.BeginStateWork) begins after it, never beside it.</summary>
        internal static readonly object TimerStep = new();

        private static Timer? _timer;
        private static int _ticking;

        internal static void StartTimer() => _timer ??= new Timer(_ => Tick(), null, TimerEvery, TimerEvery);

        /// <summary>Looks after every log writer and, when no block, rebuild or restore is under way, does the step of a block.</summary>
        internal static void Tick()
        {
            if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
            try
            {
                DbBackgroundWork.Run(() =>
                {
                    foreach (var store in DbContext.Stores())
                    {
                        try { WatchWriter(store.Db); }
                        catch (Exception ex) { ErrorLogUtility.LogError($"The log writer of {store.Name} could not be looked at: {ex.Message}", "StoreCheckpoint.Tick()"); }
                    }
                    if (!BlockValidatorService.ValidateBlockSemaphore.Wait(0)) return;               // a block is in hand: it does the step itself
                    try { lock (TimerStep) if (!NodeShutdown.StateWorkUnderWay && !NodeShutdown.Stopping) StepAll(); }
                    finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
                });
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"The checkpoint timer failed: {ex.Message}", "StoreCheckpoint.Tick()"); }
            finally { Volatile.Write(ref _ticking, 0); }
        }

        // ── Closing ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Closes a store for good with every commit it returned from in its data file: a checkpoint, then the close. A log
        /// that is there afterwards was written to in between. Null when it is closed with everything on disk, or why not.
        /// </summary>
        internal static string? Close(string name, LiteDatabase db)
        {
            var store = Of(db);
            if (store.Lost) return $"{name}: it was closed after a checkpoint failed";
            if (Try(db) is { } open) return $"{name}: {open}";
            long logThen;
            try { logThen = Read(db).LogBytes; }                     // more than nothing when it holds a transaction that was rolled back
            catch (Exception ex) { return $"{name}: {ex.Message}"; }
            BeforeDisposeForTests?.Invoke(db);
            for (var attempt = 1; ; attempt++)
            {
                try { db.Dispose(); break; }
                catch (Exception ex)
                {
                    if (attempt == 10) return $"{name}: {(ex.InnerException ?? ex).Message}";
                    Thread.Sleep(100);
                }
            }
            return store.Path != null && store.LogFileBytes > logThen ? $"{name}: it was written to while it closed" : null;
        }

        /// <summary>
        /// Whether the disk has room for a restore, which puts one collection at a time through a log. Null when it has, or
        /// when that cannot be told; else the message for the operator.
        /// </summary>
        internal static string? NoRoomForRestore()
        {
            try
            {
                var largest = new[] { DbContext.RSRV_DB_ASTATE_TREI, DbContext.RSRV_DB_SCSTATE_TREI, DbContext.RSRV_DB_VBTC, DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS, DbContext.RSRV_DB_BTC_ATTEST, DbContext.RSRV_DB_PRIVACY }
                    .Select(x => new FileInfo(GetPathUtility.GetDatabasePath() + x)).Where(x => x.Exists).Select(x => x.Length).DefaultIfEmpty(0).Max();
                var needed = Math.Min(largest, 1L << 30) + (64L << 20);
                var free = FreeDiskBytes(GetPathUtility.GetDatabasePath());
                return free >= needed ? null
                    : $"The last run did not end cleanly, so the state has to be restored, and the disk has no room for it ({free >> 20:N0} MB free, {needed >> 20:N0} MB needed). The node does not start. Free some space, then start it again.";
            }
            catch (Exception ex)
            {
                LogUtility.Log($"The free disk space could not be read: {ex.Message}", "StoreCheckpoint.NoRoomForRestore()");
                return null;
            }
        }

        /// <summary>Test seam.</summary>
        internal static Func<string, long> FreeDiskBytes = folder => new DriveInfo(folder).AvailableFreeSpace;
    }
}
