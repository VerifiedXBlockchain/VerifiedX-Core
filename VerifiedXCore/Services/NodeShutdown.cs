using System.Diagnostics;
using System.Runtime.InteropServices;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The one way out of a running node: the exit command, the API's exits, a signal, a restart after an update and the restart
    /// for high CPU use all end here. Nothing more is taken on (<see cref="RequestGate"/>) and the state is brought to rest (a
    /// rollback or restore under way ends, the requests under way are answered, the block being applied is finished, none begins
    /// after it), then every store has what it was given on disk, and only then is the shutdown marked clean
    /// (<see cref="Settings.CorrectShutdown"/>). When that does not succeed within <see cref="Limit"/> the node exits with the
    /// mark unset, and the next start restores a snapshot and replays, as after a crash (StartupService.RunSettingChecks).
    /// </summary>
    public static class NodeShutdown
    {
        /// <summary>How long the way out may take from its first step to the last store on disk, the wait for its own proofs included.</summary>
        internal static TimeSpan Limit = TimeSpan.FromSeconds(70);
        /// <summary>What the last write, the mark, may take beyond that.</summary>
        internal static TimeSpan LastWrite = TimeSpan.FromSeconds(10);
        /// <summary>
        /// When the process ends whatever hangs. Under 90 seconds, after which systemd kills a service that was asked to stop.
        /// </summary>
        internal static TimeSpan HardLimit => Limit + LastWrite + TimeSpan.FromSeconds(2);
        /// <summary>How long the requests under way may take before their connections are cut.</summary>
        internal static TimeSpan RequestPatience = TimeSpan.FromSeconds(10);
        /// <summary>How long a node that holds winning proofs of its own stays up for them before it begins to close.</summary>
        internal static TimeSpan OwnProofsWait = TimeSpan.FromSeconds(30);
        /// <summary>Test seam: how the process ends.</summary>
        internal static Action<int> EndProcess = Environment.Exit;
        /// <summary>Test seam: how it ends at the hard limit, with nothing of its own run any more.</summary>
        internal static Action<int> EndProcessNow = EndNow;
        /// <summary>
        /// For the next process, with the value of the user's VFX-Restart variable: the id of the process that started it.
        /// Returns once that one has ended, so its port and its stores are free, or after <paramref name="wait"/>. True when it
        /// has ended. An id that belongs to another program by now is not waited for.
        /// </summary>
        internal static bool WaitForTheOneBefore(int id, TimeSpan wait, string? name = null)
        {
            try
            {
                using var before = Process.GetProcessById(id);
                using var self = Process.GetCurrentProcess();
                return before.Id == self.Id || before.ProcessName != (name ?? self.ProcessName) || before.WaitForExit((int)wait.TotalMilliseconds);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return true; }   // it has ended
        }

        /// <summary>Test seam: sets or clears the user's VFX-Restart variable, which has the next start wait for this process to end.</summary>
        internal static Action<string?> SetRestartVariable = value => Environment.SetEnvironmentVariable("VFX-Restart", value, EnvironmentVariableTarget.User);
        /// <summary>Test seam: runs once the state is at rest, before the first store is closed.</summary>
        internal static Action? BeforeStoresCloseForTests;
        /// <summary>Test seam: runs once every store had its last checkpoint, before the mark.</summary>
        internal static Action? BeforeTheMarkForTests;
        internal static Action? AfterLogWaitsForTests;
        internal static Action? StoresClosedForTests;

        private static readonly object Gate = new();
        private static Task<bool>? _exit;
        private static Task<bool>? _closing;
        private static bool _stopping;
        private static volatile bool _begun;
        private static volatile TaskCompletionSource _begins = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static ManualResetEventSlim? _ended;
        private static int _stateWork;
        private static readonly AsyncLocal<StateWork?> WorkOfThisFlow = new();
        /// <summary>0: not decided; 1: the stores are closed and the mark is being written; 2: given up, the mark stays unset.</summary>
        private static int _verdict;
        private static readonly List<PosixSignalRegistration> Signals = new();

        // ── Work on the state outside a block ───────────────────────────────────────────────────

        /// <summary>
        /// For the length of a rollback, a restore or a rebuild: an exit waits for it to end. Null once the node is on its way
        /// out: the work must then not begin. Only a step of work already under way (the restore a rollback falls back to,
        /// called by it) is still let in, so that what has begun can finish; work of any other caller is not.
        /// </summary>
        internal static IDisposable? BeginStateWork()
        {
            lock (Gate)
            {
                var outer = WorkOfThisFlow.Value;
                if (_stopping && outer is not { Ended: false }) return null;
                _stateWork++;
                return WorkOfThisFlow.Value = new StateWork(outer);      // flows to what this caller calls, not to others
            }
        }

        private sealed class StateWork : IDisposable
        {
            private readonly StateWork? _outer;
            public bool Ended { get; private set; }
            public StateWork(StateWork? outer) => _outer = outer;
            public void Dispose()
            {
                lock (Gate)
                {
                    if (Ended) return;
                    Ended = true;
                    if (_stateWork > 0) _stateWork--;
                }
                if (ReferenceEquals(WorkOfThisFlow.Value, this)) WorkOfThisFlow.Value = _outer;
            }
        }


        /// <summary>An exit has begun, and nothing takes it back: the timers stay stopped (<see cref="Globals.StopAllTimers"/>).</summary>
        internal static bool Begun => _begun;

        /// <summary>Done once an exit begins: for a wait on others inside a request, which the exit waits for.</summary>
        internal static Task Begins => _begins.Task;

        /// <summary>
        /// Waits this long, or until an exit begins: false then, and what was waited for is given up. For a long wait inside a
        /// request, which the exit waits for.
        /// </summary>
        internal static async Task<bool> WaitAsync(TimeSpan wait)
        {
            await Task.WhenAny(_begins.Task, Task.Delay(wait));
            return !_begun;
        }

        /// <summary>The node is on its way out: long work that can be taken up again later stops where it is.</summary>
        internal static bool Stopping { get { lock (Gate) return _stopping; } }

        // ── Sending a transaction of this node's own ────────────────────────────────────────────

        /// <summary>
        /// A send of this node's own transaction is a few writes one after another in two stores (the mempool, the wallet's
        /// record and balance), made by many callers in either order. How long none may have been made before an exit takes
        /// the sends under way as finished.
        /// </summary>
        internal static TimeSpan QuietAfterSends = TimeSpan.FromMilliseconds(500);
        private static readonly HashSet<string> SendsBegun = new(StringComparer.Ordinal);
        private static readonly Queue<string> SendsBegunInOrder = new();     // the last ten thousand are remembered
        private static bool _sendsRefused;
        private static bool _sendsOver;
        private static int _sendSteps;
        private static long _lastSendStep;

        /// <summary>
        /// For one write of a send, also of a caller that opened no <see cref="BeginSend"/> around it. On the way out the first write of a transaction is refused by a throw, so that its sender
        /// is told it was not sent and nothing of it is written; the later writes of one already begun go on. Once the stores
        /// are being closed those throw too: the sender is told that it was recorded in part. <paramref name="hash"/>: null
        /// for a write that is never the first (the balance).
        /// </summary>
        internal static IDisposable BeginSendStep(string? hash)
        {
            lock (Gate)
            {
                if (_sendsOver) throw new InvalidOperationException("The node is closing: the transaction was not recorded in full by this wallet.");
                if (_sendsRefused && hash != null && !SendsBegun.Contains(hash) && SendOfThisFlow.Value is not { Ended: false }) throw new InvalidOperationException("The node is closing: the transaction was not sent.");
                if (hash != null && SendsBegun.Add(hash))
                {
                    SendsBegunInOrder.Enqueue(hash);
                    if (SendsBegunInOrder.Count > 10_000) SendsBegun.Remove(SendsBegunInOrder.Dequeue());
                }
                _sendSteps++;
                return new SendStep();
            }
        }

        private static readonly AsyncLocal<SendStep?> SendOfThisFlow = new();

        /// <summary>
        /// For the whole of a send, from before its first write (or before the notes it spends are set aside) until its last:
        /// a <c>using</c> scope. Refused by a throw on the way out, with nothing written; one that has begun is waited for, and
        /// all its writes go on, in whatever order they come. Within another it is part of that one.
        /// </summary>
        internal static IDisposable BeginSend()
        {
            lock (Gate)
            {
                var outer = SendOfThisFlow.Value;
                if (_sendsRefused && outer is not { Ended: false }) throw new InvalidOperationException("The node is closing: the transaction was not sent.");
                _sendSteps++;
                return SendOfThisFlow.Value = new SendStep(outer);       // flows to what this caller calls, not to others
            }
        }

        private sealed class SendStep : IDisposable
        {
            private readonly SendStep? _outer;
            private bool _ended;
            public bool Ended => _ended;
            public SendStep(SendStep? outer = null) => _outer = outer;
            public void Dispose()
            {
                if (ReferenceEquals(SendOfThisFlow.Value, this)) SendOfThisFlow.Value = _outer;
                lock (Gate)
                {
                    if (_ended) return;
                    _ended = true;
                    if (_sendSteps > 0) _sendSteps--;
                    _lastSendStep = Environment.TickCount64;
                }
            }
        }

        /// <summary>Lets no new send begin and waits until those under way have made their last write.</summary>
        private static async Task<bool> EndSendsAsync(Func<TimeSpan> left)
        {
            lock (Gate) _sendsRefused = true;
            while (true)
            {
                lock (Gate)
                    if (_sendSteps == 0 && Environment.TickCount64 - _lastSendStep >= QuietAfterSends.TotalMilliseconds) { _sendsOver = true; return true; }
                if (left() == TimeSpan.Zero) return false;
                await Task.Delay(20);
            }
        }

        // ── The way out ─────────────────────────────────────────────────────────────────────────

        /// <summary>The exit code of a node that must not be started again on its own: under the warden it ends the warden too.</summary>
        internal static int StayDownCode => Globals.IsWardenMonitoring ? 99 : 1;

        /// <summary>
        /// Closes the node (<see cref="CloseAsync"/>) and ends the process with <paramref name="code"/>. The first exit asked
        /// for is the one that happens, with its code and its <paramref name="restart"/>: one asked for meanwhile waits for it.
        /// <paramref name="restart"/> starts the next process, which waits for this one to end. It runs first, while nothing
        /// is closed yet. If the restart throws, the node goes on and the caller gets false.
        /// </summary>
        public static Task<bool> ExitAsync(int code, string why, Action? restart = null)
        {
            RequestGate.NotWaitedFor();        // a request that asks for the exit waits for it, not the exit for the request
            return LeaveAsync(code, why, restart, keepSeat: false);
        }

        /// <param name="keepSeat">A caster sends its peers no notice of its departure.</param>
        private static async Task<bool> LeaveAsync(int code, string why, Action? restart, bool keepSeat)
        {
            while (true)
            {
                Task<bool> exit;
                bool own;
                lock (Gate)
                {
                    own = _exit == null;
                    if (own) StartHardLimit(code);        // first, on a thread of its own: all else here needs the thread pool
                    exit = _exit ??= Task.Run(() => ExitOnceAsync(code, why, restart, keepSeat));
                }
                var exited = await exit;
                if (exited || own) return exited;
                // A failed restart leaves the node running. Another caller can still request its own exit.
                lock (Gate) if (ReferenceEquals(_exit, exit)) _exit = null;
            }
        }

        /// <summary>Ends the process at the hard limit, unless the exit got there first or was called off.</summary>
        private static void StartHardLimit(int code)
        {
            var ended = _ended = new ManualResetEventSlim();
            var limit = HardLimit;
            new Thread(() =>
            {
                if (ended.Wait(limit)) return;
                Interlocked.CompareExchange(ref _verdict, 2, 0);                   // the mark is not written any more
                var say = new Thread(() => NotClean($"it had not ended after {limit.TotalSeconds:0} s")) { IsBackground = true };
                say.Start();
                say.Join(1000);                                                     // the log may be what hangs
                EndProcessNow(code);
            }) { IsBackground = true, Name = "Limit of the shutdown" }.Start();
        }

        [DllImport("libc", EntryPoint = "_exit")] private static extern void ExitUnix(int code);
        [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);

        /// <summary>Environment.Exit runs what is registered for the end of the process, which may hang on the same thing.</summary>
        private static void EndNow(int code)
        {
            try
            {
                if (OperatingSystem.IsWindows()) TerminateProcess(Process.GetCurrentProcess().Handle, (uint)code);
                else ExitUnix(code);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { Debug.WriteLine(ex); }
            Process.GetCurrentProcess().Kill();
        }

        private static async Task<bool> ExitOnceAsync(int code, string why, Action? restart, bool keepSeat)
        {
            try { restart?.Invoke(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The next process could not be started ({ex.Message}); the node goes on.", "NodeShutdown.ExitAsync()");
                try { Console.WriteLine($"The restart could not be started ({ex.Message}). The node goes on."); } catch (IOException error) { Debug.WriteLine(error); }
                lock (Gate)
                {
                    _exit = null;
                    _ended?.Set();
                }
                return false;
            }
            await CloseAsync(why, keepSeat);
            EndProcess(code);
            _ended?.Set();
            return true;
        }

        /// <summary>
        /// Brings the state to rest, puts every store on disk and marks the shutdown clean. Whether it was: false leaves the mark
        /// unset. Asked for again, it is the same close.
        /// </summary>
        internal static Task<bool> CloseAsync(string why, bool keepSeat = false)
        {
            lock (Gate) return _closing ??= Task.Run(() => CloseOnceAsync(why, keepSeat));
        }

        private static async Task<bool> CloseOnceAsync(string why, bool keepSeat)
        {
            var clock = Stopwatch.StartNew();
            TimeSpan Left() => clock.Elapsed < Limit ? Limit - clock.Elapsed : TimeSpan.Zero;
            try
            {
                LogUtility.Log($"Closing the node: {why}.", "NodeShutdown.CloseAsync()");
                _begun = true;
                _begins.TrySetResult();
                // From here no commit moves a log above what an exit moves: the next start does (StoreRoom.HoldLogsAbove).
                Volatile.Write(ref StoreRoom.HoldLogsAbove, MostLogMovedAtExit);
                foreach (var (_, db) in DbContext.Stores()) (StoreRoom.EngineAtExit(db) as StoreRoom)?.HoldLogIfLarge();
                Globals.StopAllTimers = true;
                RequestGate.Refuse(RequestGate.Side.Api);
                if (keepSeat) ValidatorService.KeepSeatOnExit();
                // Signed with a key read from a store, so before they close; its peers are not waited for longer than this.
                else await Task.WhenAny(ValidatorService.AnnounceDepartureOnExitAsync(), Task.Delay(TimeSpan.FromSeconds(10)));
                await WaitForOwnProofsAsync();                                // its peers still ask it for them
                RequestGate.Refuse(RequestGate.Side.Peers);

                lock (Gate) _stopping = true;
                // A rebuild replays the whole chain: it is not waited for, and its own mark stops the next start on what it left.
                while (true)
                {
                    lock (Gate) if (_stateWork == 0) break;
                    if (BlockRollbackUtility.IsResetTreisRunning) return NotClean("a rebuild of the state is running");
                    if (Left() == TimeSpan.Zero) return NotClean("a rollback or restore did not end in time");
                    await Task.Delay(50);
                }
                // What was asked before is answered, with what it saves saved.
                if (!await RequestGate.WaitForThoseUnderWayAsync(RequestPatience, Left)) return NotClean("a request under way did not end in time");
                // Held to the end of the process: the block under way is stored and applied in full, and no other begins.
                if (!await BlockValidatorService.TakeBlockLockForExitAsync(Left))
                    return NotClean("the block being applied was not finished in time");
                // A block whose write landed although the store reported it failed is stored and not applied.
                if (Settings.StartRecorded && BlockchainData.GetHeight() is var stored && stored > (Globals.LastBlock?.Height ?? -1))
                    return NotClean($"block {stored} is stored and its state was not applied");
                if (!await EndSendsAsync(Left)) return NotClean("a transaction being sent was not recorded in time");
                BeforeStoresCloseForTests?.Invoke();

                var stores = Task.Factory.StartNew(() =>
                {
                    try { return CloseStores(Left()); }
                    finally { StoresClosedForTests?.Invoke(); }
                }, TaskCreationOptions.LongRunning);
                if (await Task.WhenAny(stores, Task.Delay(Left())) != stores)
                {
                    if (Interlocked.CompareExchange(ref _verdict, 2, 0) == 0) return NotClean("the stores did not close in time");
                    // Every store is on disk and the mark is on its way: the last write is given a moment.
                    if (await Task.WhenAny(stores, Task.Delay(LastWrite)) != stores) return NotClean("the mark was not written in time");
                }
                var failed = await stores;
                return failed == null ? true : NotClean(failed);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _verdict, 2, 0);
                return NotClean(ex.Message);
            }
        }

        private static bool NotClean(string reason)
        {
            ErrorLogUtility.LogError($"The node exits without marking the shutdown clean: {reason}. The next start restores the state from a snapshot.", "NodeShutdown.CloseAsync()");
            try { Console.WriteLine($"The wallet was not closed cleanly ({reason}). The next start checks the state first."); } catch (IOException error) { Debug.WriteLine(error); } // the terminal may be gone
            return false;
        }

        private static readonly object LastLogWait = new();
        private static bool _writtenDuringWait;

        private static int _activeStoreWrites;

        // A commit can already be in the log when its caller has not returned. Register
        // before entering LiteDB, including calls already under way when shutdown begins.
        internal static void BeginStoreWrite()
        {
            lock (LastLogWait) _activeStoreWrites++;
        }

        internal static void EndStoreWrite()
        {
            lock (LastLogWait)
            {
                _activeStoreWrites--;
                if (!_begun) return;
                _writtenDuringWait = true;
                if (_activeStoreWrites == 0) Monitor.PulseAll(LastLogWait);
            }
        }

        /// <summary>
        /// Puts everything on disk, store by store, the settings last with the clean mark written in them. Null when all went
        /// well, or why not.
        ///
        /// The stores are not disposed: the process ends with them open. Parts of the node may still read or write one (its
        /// start, when it is stopped that early; a timer), and a disposed store throws at them, which ended the process before
        /// the mark was written, or loses their commit. A checkpoint leaves the file whole. A commit after it goes to the
        /// store's log and nowhere else, and the next open takes from the log every transaction that is there in full.
        /// </summary>
        private static string? CloseStores(TimeSpan wait)
        {
            var elapsed = Stopwatch.StartNew();
            if (DbContext.DB_Settings == null) return null;          // no store was opened yet
            StateSnapshotService.StopRebuild();
            DbBackgroundWork.BeginClose(wait, out var inside);        // not ended: no unit of background work enters again
            if (inside > 0) return $"{inside} unit(s) of background work did not end";

            // A mark of the state held in this process alone goes with it: written first. One that fails does not keep the others from the disk.
            string? failed = StateTreiStatusService.WriteBeforeStop() ? null : "the record of the state could not be written";
            var stores = DbContext.Stores();
            foreach (var store in stores)
            {
                try { store.Db.WaitForLog(); }
                catch (Exception ex) { failed ??= $"{store.Name}: {ex.Message}"; }
            }

            // Startup checkpoints every store. An open reader can hold the exclusive lock
            // out for a minute. Only start moves within the first two seconds or
            // half the time left, whichever comes first.
            var rooms = stores.Select(store => StoreRoom.EngineAtExit(store.Db)).OfType<StoreRoom>().ToList();
            var remaining = wait - elapsed.Elapsed;
            if (failed == null && remaining > TimeSpan.Zero)
            {
                var budget = TimeSpan.FromMilliseconds(Math.Min(2000, remaining.TotalMilliseconds / 2));
                failed = MoveLogs(stores, budget);
            }
            BeforeTheMarkForTests?.Invoke();
            // Repeat only the log waits, never the checkpoints. The outer deadline still
            // rejects a clean mark if active writers leave no quiet pass.
            while (Volatile.Read(ref _verdict) == 0)
            {
                lock (LastLogWait)
                {
                    if (_activeStoreWrites != 0 || rooms.Any(room => room.HasUncommittedWrite))
                    {
                        // Recheck the shutdown deadline even if the last writer never returns.
                        Monitor.Wait(LastLogWait, 100);
                        continue;
                    }
                    _writtenDuringWait = false;
                }
                foreach (var store in stores)
                {
                    try { store.Db.WaitForLog(); }
                    catch (Exception ex) { failed ??= $"{store.Name}: {ex.Message}"; }
                }
                AfterLogWaitsForTests?.Invoke();
                if (failed != null)
                {
                    // Before the start was recorded, the mark may still be the clean one of the run before.
                    if (!Settings.StartRecorded) Settings.TryRecordStart();
                    return failed;
                }

                lock (LastLogWait)
                {
                    if (_activeStoreWrites != 0 || _writtenDuringWait) continue;
                    if (Interlocked.CompareExchange(ref _verdict, 1, 0) != 0) break;
                    if (Settings.StartRecorded) Settings.MarkCleanShutdown();
                    DbContext.DB_Settings.WaitForLog();
                    return null;
                }
            }
            return "the stores did not close in time";
        }

        /// <summary>The largest log an exit moves into its store's data file: a few seconds of a slow disk. (Tests lower it.)</summary>
        internal static long MostLogMovedAtExit = 128L << 20;

        // Don't start more moves once the shared budget expires. Finish any
        // write already under way so its result always precedes the clean mark.
        private static string? MoveLogs(List<(string Name, LiteDB.LiteDatabase Db)> stores, TimeSpan budget)
        {
            var clock = Stopwatch.StartNew();
            foreach (var store in stores)
            {
                if (clock.Elapsed >= budget)
                {
                    ErrorLogUtility.LogError("Checkpoint time ended. Remaining logs will be moved at startup.", "NodeShutdown.CloseStores()");
                    break;
                }
                try
                {
                    var engine = StoreRoom.EngineAtExit(store.Db);
                    // A move cannot stop halfway: one that may outlast what is left of the exit is the next start's, as a busy store's is.
                    if (StoreRoom.LogBytes(engine) is var bytes && bytes > MostLogMovedAtExit)
                        LogUtility.Log($"{store.Name}: leaving its log of {bytes / (1 << 20):N0} MB for startup.", "NodeShutdown.CloseStores()");
                    else if (!StoreRoom.MoveLogIfIdle(engine))
                        LogUtility.Log($"{store.Name}: leaving the busy store's log for startup.", "NodeShutdown.CloseStores()");
                }
                catch (LiteDB.LiteException ex) when (ex.ErrorCode == LiteDB.LiteException.LOCK_TIMEOUT)
                {
                    ErrorLogUtility.LogError($"{store.Name}: leaving the log for startup. {ex.Message}", "NodeShutdown.CloseStores()");
                }
                catch (Exception ex) { return $"{store.Name}: {ex.Message}"; }
            }
            return null;
        }

        private static async Task WaitForOwnProofsAsync()
        {
            if (string.IsNullOrEmpty(Globals.ValidatorAddress)) return;
            Globals.LastProofBlockheight = 999_999_999_999_999_999;   // no new proof from here on
            var wait = TimeSpan.FromSeconds(10 * Globals.WinningProofs.Count(x => x.Value?.Address == Globals.ValidatorAddress));
            if (wait > TimeSpan.Zero) await Task.Delay(wait < OwnProofsWait ? wait : OwnProofsWait);
        }

        // ── Signals ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A signal to end (a service manager's stop, Ctrl+C, a closed terminal) takes the same way out. Without this the web
        /// hosts' own handling swallows the first two: their servers stop and the process goes on until it is killed.
        /// Under the warden the exit code is the one that ends the warden too, as for the exit command.
        ///
        /// A caster sends no notice of its departure on a signal: that is how a machine or a service is restarted, and its
        /// peers keep its seat as they did when it was killed. The exit command and the API's exits send one.
        /// </summary>
        public static void HandleSignals()
        {
            var signals = new List<PosixSignal> { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGHUP };
            if (Globals.IsWardenMonitoring && !OperatingSystem.IsWindows()) signals.Add((PosixSignal)WardenRestartSignal);
            foreach (var signal in signals)
            {
                try { Signals.Add(PosixSignalRegistration.Create(signal, OnSignal)); }
                catch (Exception ex) { LogUtility.Log($"{signal} is not handled on this system: {ex.Message}", "NodeShutdown.HandleSignals()"); }
            }
        }

        /// <summary>
        /// SIGUSR2, with which a warden ends a node that does not answer, to start it again: the exit code says so. Not SIGUSR1:
        /// on macOS the .NET runtime sends that one to its own threads to halt them for a garbage collection.
        /// </summary>
        internal static readonly int WardenRestartSignal = OperatingSystem.IsMacOS() ? 31 : 12;

        internal static void OnSignal(PosixSignalContext context)
        {
            context.Cancel = true;
            var signal = context.Signal;
            if ((int)signal == WardenRestartSignal) { _ = LeaveAsync(1, "restart by the warden", null, keepSeat: true); return; }
            _ = LeaveAsync(Globals.IsWardenMonitoring ? 99 : 0, $"{signal} received", null, keepSeat: true);
        }

        /// <summary>Tests: as before any exit was asked for. The block lock an exit took is given back.</summary>
        internal static void ResetForTests()
        {
            lock (Gate)
            {
                (_exit, _closing) = (null, null);
                (_stopping, _sendsRefused, _sendsOver) = (false, false, false);
                _begun = false;
                _begins = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _ended?.Set();
                (_stateWork, _sendSteps) = (0, 0);
                SendsBegun.Clear();
                SendsBegunInOrder.Clear();
            }
            Volatile.Write(ref _verdict, 0);
            RequestGate.ResetForTests();
            BlockValidatorService.ResetBlockLockForExitForTests();
            StoreRoom.ReleaseHeldLogsForTests();
            if (BlockValidatorService.ValidateBlockSemaphore.CurrentCount == 0) BlockValidatorService.ValidateBlockSemaphore.Release();
            DbBackgroundWork.ReopenForTests();
            Settings.StartRecorded = false;
        }
    }
}
