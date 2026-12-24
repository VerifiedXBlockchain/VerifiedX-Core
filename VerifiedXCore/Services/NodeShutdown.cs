using System.Diagnostics;
using System.Runtime.InteropServices;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The one way out of a running node: the exit command, the API's exits, a signal, a restart after an update and the restart
    /// for high CPU use all end here. The state is brought to rest first (a rollback or restore under way ends, the block being
    /// applied is finished, none begins after it), then every store is closed with what it was given on disk, and only then is
    /// the shutdown marked clean (<see cref="Settings.CorrectShutdown"/>). When that does not succeed within
    /// <see cref="Limit"/> the node exits with the mark unset, and the next start restores a snapshot and replays, as after a
    /// crash (StartupService.RunSettingChecks).
    /// </summary>
    public static class NodeShutdown
    {
        /// <summary>How long the state may take to come to rest and the stores to close, in all.</summary>
        internal static TimeSpan Limit = TimeSpan.FromSeconds(120);
        /// <summary>How long a node that holds winning proofs of its own stays up for them before it begins to close.</summary>
        internal static TimeSpan OwnProofsWait = TimeSpan.FromSeconds(30);
        /// <summary>Test seam: how the process ends.</summary>
        internal static Action<int> EndProcess = Environment.Exit;
        /// <summary>Test seam: sets or clears the user's VFX-Restart variable, which has the next start wait for this process to end.</summary>
        internal static Action<string?> SetRestartVariable = value => Environment.SetEnvironmentVariable("VFX-Restart", value, EnvironmentVariableTarget.User);
        /// <summary>Test seam: runs once the state is at rest, before the first store is closed.</summary>
        internal static Action? BeforeStoresCloseForTests;

        private static readonly object Gate = new();
        private static Task<bool>? _exit;
        private static Task<bool>? _closing;
        private static bool _stopping;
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
            lock (StoreCheckpoint.TimerStep)                       // not beside a step of the stores' timer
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

        internal static bool StateWorkUnderWay { get { lock (Gate) return _stateWork > 0; } }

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
        /// For one write of a send. On the way out the first write of a transaction is refused by a throw, so that its sender
        /// is told it was not sent and nothing of it is written; the later writes of one already begun go on. Once the stores
        /// are being closed those throw too: the sender is told that it was recorded in part. <paramref name="hash"/>: null
        /// for a write that is never the first (the balance).
        /// </summary>
        internal static IDisposable BeginSendStep(string? hash)
        {
            lock (Gate)
            {
                if (_sendsOver) throw new InvalidOperationException("The node is closing: the transaction was not recorded in full by this wallet.");
                if (_sendsRefused && hash != null && !SendsBegun.Contains(hash)) throw new InvalidOperationException("The node is closing: the transaction was not sent.");
                if (hash != null && SendsBegun.Add(hash))
                {
                    SendsBegunInOrder.Enqueue(hash);
                    if (SendsBegunInOrder.Count > 10_000) SendsBegun.Remove(SendsBegunInOrder.Dequeue());
                }
                _sendSteps++;
                return new SendStep();
            }
        }

        private sealed class SendStep : IDisposable
        {
            private bool _ended;
            public void Dispose()
            {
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

        private static string? _unsure;

        /// <summary>
        /// What a store holds can no longer be relied on: the node ends, and whatever the other stores do its shutdown is not
        /// marked clean, so the next start restores the state. Returns at once, as its caller may hold the block lock the exit
        /// waits for. <paramref name="restartHelps"/>: whether a warden may start the node again on its own.
        /// </summary>
        internal static void EndStateUnsure(string why, bool restartHelps)
        {
            lock (Gate)
            {
                if (_unsure != null) return;
                _unsure = why;
            }
            ErrorLogUtility.LogError(why, "NodeShutdown.EndStateUnsure()");
            try { Console.WriteLine(why); } catch { } // the terminal may be gone
            _ = Task.Run(() => ExitAsync(restartHelps ? 1 : StayDownCode, "a store can no longer be relied on"));
        }

        /// <summary>
        /// Closes the node (<see cref="CloseAsync"/>) and ends the process with <paramref name="code"/>. The first exit asked
        /// for is the one that happens, with its code and its <paramref name="restart"/>: one asked for meanwhile waits for it.
        /// <paramref name="restart"/> starts the next process, which waits for this one to end. It runs first, while nothing
        /// is closed yet: when it throws the node goes on, and this returns.
        /// </summary>
        public static async Task ExitAsync(int code, string why, Action? restart = null)
        {
            while (true)
            {
                Task<bool> exit;
                bool own;
                lock (Gate)
                {
                    own = _exit == null;
                    exit = _exit ??= Task.Run(() => ExitOnceAsync(code, why, restart));
                }
                if (await exit || own) return;        // a restart that could not begin was no exit: another caller's own is next
                lock (Gate) if (ReferenceEquals(_exit, exit)) _exit = null;
            }
        }

        private static async Task<bool> ExitOnceAsync(int code, string why, Action? restart)
        {
            try { restart?.Invoke(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The next process could not be started ({ex.Message}); the node goes on.", "NodeShutdown.ExitAsync()");
                try { Console.WriteLine($"The restart could not be started ({ex.Message}). The node goes on."); } catch { }
                lock (Gate) _exit = null;
                return false;
            }
            await CloseAsync(why);
            EndProcess(code);
            return true;
        }

        /// <summary>
        /// Brings the state to rest, closes every store and marks the shutdown clean. Whether it was: false leaves the mark
        /// unset. Asked for again, it is the same close.
        /// </summary>
        internal static Task<bool> CloseAsync(string why)
        {
            lock (Gate) return _closing ??= Task.Run(() => CloseOnceAsync(why));
        }

        private static async Task<bool> CloseOnceAsync(string why)
        {
            try
            {
                LogUtility.Log($"Closing the node: {why}.", "NodeShutdown.CloseAsync()");
                Globals.StopAllTimers = true;
                await ValidatorService.AnnounceDepartureOnExitAsync(); // signed with a key read from a store: before they close
                await WaitForOwnProofsAsync();

                var clock = Stopwatch.StartNew();
                TimeSpan Left() => clock.Elapsed < Limit ? Limit - clock.Elapsed : TimeSpan.Zero;

                lock (Gate) _stopping = true;
                // A rebuild replays the whole chain: it is not waited for, and its own mark stops the next start on what it left.
                while (true)
                {
                    lock (Gate) if (_stateWork == 0) break;
                    if (BlockRollbackUtility.IsResetTreisRunning) return NotClean("a rebuild of the state is running");
                    if (Left() == TimeSpan.Zero) return NotClean("a rollback or restore did not end in time");
                    await Task.Delay(50);
                }
                // Held to the end of the process: the block under way is stored and applied in full, and no other begins.
                if (!await BlockValidatorService.ValidateBlockSemaphore.WaitAsync(Left()))
                    return NotClean("the block being applied was not finished in time");
                // A block whose write landed although the store reported it failed is stored and not applied.
                if (Settings.StartRecorded && BlockchainData.GetHeight() is var stored && stored > (Globals.LastBlock?.Height ?? -1))
                    return NotClean($"block {stored} is stored and its state was not applied");
                if (!await EndSendsAsync(Left)) return NotClean("a transaction being sent was not recorded in time");
                BeforeStoresCloseForTests?.Invoke();

                var stores = Task.Factory.StartNew(() => CloseStores(Left()), TaskCreationOptions.LongRunning);
                if (await Task.WhenAny(stores, Task.Delay(Left())) != stores)
                {
                    if (Interlocked.CompareExchange(ref _verdict, 2, 0) == 0) return NotClean("the stores did not close in time");
                    // Every store is closed and the mark is on its way: the last write is given a moment.
                    if (await Task.WhenAny(stores, Task.Delay(TimeSpan.FromSeconds(10))) != stores) return NotClean("the mark was not written in time");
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
            try { Console.WriteLine($"The wallet was not closed cleanly ({reason}). The next start checks the state first."); } catch { } // the terminal may be gone
            return false;
        }

        /// <summary>Closes every store, the settings last with the clean mark written in them. Null when all went well, or why not.</summary>
        private static string? CloseStores(TimeSpan wait)
        {
            if (DbContext.DB_Settings == null) return null;          // no store was opened yet
            StateSnapshotService.StopRebuild();
            DbBackgroundWork.BeginClose(wait, out var inside);        // not ended: no unit of background work enters again
            if (inside > 0) return $"{inside} unit(s) of background work did not end";

            string? failed = null;                                     // one that does not close does not keep the others open
            foreach (var store in DbContext.Stores().Where(x => !ReferenceEquals(x.Db, DbContext.DB_Settings)))
                if (StoreCheckpoint.Close(store.Name, store.Db) is { } why) failed ??= why;
            lock (Gate) failed = _unsure ?? failed;
            if (failed != null)
            {
                // Before the start was recorded, the mark may still be the clean one of the run before.
                if (!Settings.StartRecorded) Settings.TryRecordStart();
                return failed;
            }

            if (Interlocked.CompareExchange(ref _verdict, 1, 0) != 0) return "the stores did not close in time";
            // A process that ends before its start was recorded leaves the mark of the run before it as it was.
            if (Settings.StartRecorded) Settings.MarkCleanShutdown();
            return StoreCheckpoint.Close(nameof(DbContext.DB_Settings), DbContext.DB_Settings);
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
        /// </summary>
        public static void HandleSignals()
        {
            foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGHUP })
            {
                try { Signals.Add(PosixSignalRegistration.Create(signal, OnSignal)); }
                catch (Exception ex) { LogUtility.Log($"{signal} is not handled on this system: {ex.Message}", "NodeShutdown.HandleSignals()"); }
            }
        }

        internal static void OnSignal(PosixSignalContext context)
        {
            context.Cancel = true;
            var signal = context.Signal;
            _ = Task.Run(() => ExitAsync(Globals.IsWardenMonitoring ? 99 : 0, $"{signal} received"));
        }

        /// <summary>Tests: as before any exit was asked for. The block lock an exit took is given back.</summary>
        internal static void ResetForTests()
        {
            lock (Gate)
            {
                (_exit, _closing, _unsure) = (null, null, null);
                (_stopping, _sendsRefused, _sendsOver) = (false, false, false);
                (_stateWork, _sendSteps) = (0, 0);
                SendsBegun.Clear();
                SendsBegunInOrder.Clear();
            }
            Volatile.Write(ref _verdict, 0);
            if (BlockValidatorService.ValidateBlockSemaphore.CurrentCount == 0) BlockValidatorService.ValidateBlockSemaphore.Release();
            DbBackgroundWork.ReopenForTests();
            Settings.StartRecorded = false;
        }
    }
}
