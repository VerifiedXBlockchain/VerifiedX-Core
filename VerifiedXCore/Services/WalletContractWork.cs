using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// What a block's contract transactions leave for this node's own wallet to do: reading the code of a contract an address
    /// here received and saving its local copy, or taking the copy away once it is sent on. It is the wallet's record only and
    /// decides nothing a block holds, and reading code can take long, so it runs behind the block: one piece at a time, in the
    /// order the blocks gave them, and a block's apply waits for its own pieces no longer than <see cref="BlockWaitMs"/> in
    /// all. An ordinary contract is read well within that, so the wallet has it when the block is applied, as before.
    ///
    /// At most <see cref="MostWaiting"/> pieces wait. Past that a piece is left out and its address noted, and once the others
    /// are done the address's local contracts are brought in line with the state.
    /// </summary>
    internal static class WalletContractWork
    {
        /// <summary>The longest one block's apply waits for its pieces, all together.</summary>
        internal const int BlockWaitMs = 1_000;

        /// <summary>The most pieces waiting; each may hold a transaction with a contract's code.</summary>
        internal const int MostWaiting = 1_000;

        private sealed record Piece(Func<Task> Work, TaskCompletionSource Done);

        private static readonly object Gate = new();
        private static readonly Queue<Piece> Waiting = new();
        private static readonly HashSet<string> LeftOut = new(StringComparer.Ordinal);
        private static bool _running;
        private static int _unfinished;

        /// <summary>What is left of the wait of the block being applied on this flow; null outside a block's apply.</summary>
        private sealed class BlockPass : IDisposable
        {
            public long LeftMs = BlockWaitMs;
            public void Dispose() => Current.Value = null;
        }

        private static readonly AsyncLocal<BlockPass?> Current = new();

        /// <summary>A block's wallet pass on this flow until disposed: its pieces are waited for up to <see cref="BlockWaitMs"/> in all.</summary>
        public static IDisposable BeginBlock()
        {
            var pass = new BlockPass();
            Current.Value = pass;
            return pass;
        }

        /// <summary>
        /// Runs <paramref name="work"/>, for the wallet address <paramref name="address"/>, after every piece before it. Within a
        /// block's pass (<see cref="BeginBlock"/>) returns when it is done, when the block has waited as long as it may, or at
        /// once where earlier pieces are still not done; outside one, when it is done. A fault in it is logged.
        /// </summary>
        public static async Task RunAsync(string address, Func<Task> work)
        {
            var piece = new Piece(work, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            bool next;
            lock (Gate)
            {
                if (Waiting.Count >= MostWaiting)
                {
                    LeftOut.Add(address);
                    return;
                }
                next = _unfinished == 0;
                Waiting.Enqueue(piece);
                _unfinished++;
                if (!_running)
                {
                    _running = true;
                    Start();
                }
            }

            var pass = Current.Value;
            if (pass == null)
            {
                await piece.Done.Task.ConfigureAwait(false);
                return;
            }
            if (!next || pass.LeftMs <= 0) return;
            var waited = Stopwatch.StartNew();
            await Task.WhenAny(piece.Done.Task, Task.Delay(TimeSpan.FromMilliseconds(pass.LeftMs))).ConfigureAwait(false);
            pass.LeftMs -= waited.ElapsedMilliseconds;
        }

        /// <summary>Without the caller's flow: a piece is read within its own limits and by this node's clock, not the block's.</summary>
        private static void Start()
        {
            using AsyncFlowControl? noFlow = ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.SuppressFlow();
            SafeTask.Forget(Task.Run(RunWaitingAsync), "WalletContractWork.RunWaitingAsync()");
        }

        private static async Task RunWaitingAsync()
        {
            while (true)
            {
                Piece? piece;
                lock (Gate)
                {
                    if (!Waiting.TryDequeue(out piece))
                    {
                        if (LeftOut.Count == 0)
                        {
                            _running = false;
                            return;
                        }
                        var address = LeftOut.First();
                        LeftOut.Remove(address);
                        piece = new Piece(() => BringInLineAsync(address), new TaskCompletionSource());
                        _unfinished++;
                    }
                }
                try
                {
                    // Not while the stores are being closed: the piece waits until they are open again.
                    while (!await DbBackgroundWork.RunAsync(piece.Work).ConfigureAwait(false))
                        await Task.Delay(250).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"A block's contract could not be applied to the wallet: {ex}", "WalletContractWork.RunWaitingAsync()");
                }
                finally
                {
                    lock (Gate) _unfinished--;
                    piece.Done.TrySetResult();
                }
            }
        }

        /// <summary>The local contracts of <paramref name="address"/> as the state has them: those sent on go, those missing are read and saved.</summary>
        private static async Task BringInLineAsync(string address)
        {
            await StartupService.UpdateSCOwnership().ConfigureAwait(false);
            await AccountData.RestoreSmartContractsForAddress(address, onlyMissing: true).ConfigureAwait(false);
        }
    }
}
