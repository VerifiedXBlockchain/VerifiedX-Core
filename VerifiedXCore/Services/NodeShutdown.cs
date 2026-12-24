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
        /// <summary>Test seam: runs once the state is at rest, before the first store is closed.</summary>
        internal static Action? BeforeStoresCloseForTests;

        private static readonly object Gate = new();
        private static Task<bool>? _closing;
        private static bool _stopping;
        private static int _stateWork;
        /// <summary>0: not decided; 1: the stores are closed and the mark is being written; 2: given up, the mark stays unset.</summary>
        private static int _verdict;
        private static readonly List<PosixSignalRegistration> Signals = new();

        // ── Work on the state outside a block ───────────────────────────────────────────────────

        /// <summary>
        /// For the length of a rollback, a restore or a rebuild: an exit waits for it to end. Null once the node is on its way
        /// out: the work must then not begin. Work inside work that is already under way (a restore a rollback falls back to)
        /// is always let in, so that what has begun can finish.
        /// </summary>
        internal static IDisposable? BeginStateWork()
        {
            lock (Gate)
            {
                if (_stopping && _stateWork == 0) return null;
                _stateWork++;
                return new StateWork();
            }
        }

        private sealed class StateWork : IDisposable
        {
            private int _ended;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _ended, 1) != 0) return;
                lock (Gate) _stateWork--;
            }
        }

        // ── The way out ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Closes the node (<see cref="CloseAsync"/>) and ends the process with <paramref name="code"/>.
        /// <paramref name="beforeEnd"/> runs in between, when the stores are closed (it starts the next process on a restart).
        /// </summary>
        public static async Task ExitAsync(int code, string why, Action? beforeEnd = null)
        {
            await CloseAsync(why);
            try { beforeEnd?.Invoke(); }
            catch (Exception ex) { ErrorLogUtility.LogError($"The step before the exit failed: {ex.Message}", "NodeShutdown.ExitAsync()"); }
            EndProcess(code);
        }

        /// <summary>
        /// Brings the state to rest, closes every store and marks the shutdown clean. Whether it was: false leaves the mark
        /// unset. Asked for again (a signal while the exit command runs), it is the same close.
        /// </summary>
        public static Task<bool> CloseAsync(string why)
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

            foreach (var store in DbContext.Stores().Where(x => !ReferenceEquals(x.Db, DbContext.DB_Settings)))
                if (DbContext.CloseWithAllOnDisk(store.Name, store.Db) is { } failed) return failed;

            if (Interlocked.CompareExchange(ref _verdict, 1, 0) != 0) return "the stores did not close in time";
            // A process that ends before its start was recorded leaves the mark of the run before it as it was.
            if (Settings.StartRecorded) Settings.MarkCleanShutdown();
            return DbContext.CloseWithAllOnDisk(nameof(DbContext.DB_Settings), DbContext.DB_Settings);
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
            lock (Gate) { _closing = null; _stopping = false; _stateWork = 0; }
            Volatile.Write(ref _verdict, 0);
            if (BlockValidatorService.ValidateBlockSemaphore.CurrentCount == 0) BlockValidatorService.ValidateBlockSemaphore.Release();
            DbBackgroundWork.ReopenForTests();
            Settings.StartRecorded = false;
        }
    }
}
