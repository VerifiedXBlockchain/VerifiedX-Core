using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    public class ReserveService
    {
        static SemaphoreSlim RunLock = new SemaphoreSlim(1, 1);
        static SemaphoreSlim RunUnlockWipeLock = new SemaphoreSlim(1, 1);

        public static async Task Run()
        {
            try
            {
                await RunLock.WaitAsync();
                // Keep the lock through settlement so the next block cannot take the same pending rows.
                await SettleDue(Globals.LastBlock, BlockApplyRecord.Settling);
            }
            finally
            {
                RunLock.Release();
            }
        }

        /// <summary>
        /// Settle after every block, live or replayed. Recover() can leave a vault handover pending
        /// without a delayed send. A due send can wait for another block from ReserveSettlementHeight.
        /// </summary>
        /// <param name="beforeFirst">Runs before the first row is settled, when any is due.</param>
        internal static async Task<bool> SettleDue(Block block, Action<Block>? beforeFirst = null)
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb();
            if (block.Height >= Globals.ReserveSettlementHeight)
                return await ReserveSettlement.Settle(rows, block, beforeFirst);
            if (rows == null) return true;
            var due = ReserveTransactions.DueRows(rows, block.Timestamp);
            if (due.Count == 0) return true;
            beforeFirst?.Invoke(block);
            return await StateData.UpdateTreiFromReserve(due, block);
        }

        public static async Task RunUnlockWipe()
        {
            // Loops forever: this sweep is the ONLY thing that expires session unlock keys,
            // which gate reserve sends (including the vBTC exit path). As a one-shot it ran
            // once at boot — when the dictionary is necessarily empty — so an unlocked
            // reserve account stayed "unlocked" for the life of the process.
            while (true)
            {
                // Acquire OUTSIDE the try: if WaitAsync ever threw inside it (shutdown/dispose),
                // the finally would Release an unheld semaphore → SemaphoreFullException from
                // the finally escapes the loop and this task dies silently forever.
                await RunUnlockWipeLock.WaitAsync();
                try
                {
                    var delay = Task.Delay(new TimeSpan(0, 1, 0));

                    if(Globals.ReserveAccountUnlockKeys.Any())
                    {
                        foreach(var rAUK in  Globals.ReserveAccountUnlockKeys)
                        {
                            if(rAUK.Value.DeleteAfterTime < TimeUtil.GetTime())
                            {
                                Globals.ReserveAccountUnlockKeys.TryRemove(rAUK); // VX-14: this exact expired entry, never a fresh re-unlock
                            }
                        }
                    }

                    await delay;
                }
                catch { }
                finally { RunUnlockWipeLock.Release(); }
            }
        }

    }
}
