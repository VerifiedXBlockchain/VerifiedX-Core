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
        /// without a delayed send. Only the due index tells us which rows to try for this block.
        /// </summary>
        /// <param name="beforeFirst">Runs before the first row is settled, when any is due.</param>
        internal static async Task<bool> SettleDue(Block block, Action<Block>? beforeFirst = null)
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb();
            if (rows == null && block.Height < Globals.ReserveSettlementHeight) return true;
            var before = block.Timestamp;
            if (block.Height >= Globals.SignedReserveWaitHeight)
            {
                if (rows != null && !ReserveTransactions.AnyDue(rows, before)) return true;
                try { before = SettlesBefore(); }
                catch (Exception ex) when (StateData.IsNodeLocalFault(ex))
                {
                    // The other nodes settle what is due now.
                    StateTreiStatusService.SetIncompleteApply($"What settles after block {block.Height} could not be read on this node: {ex.Message}");
                    return false;
                }
            }
            if (block.Height >= Globals.ReserveSettlementHeight) return await ReserveSettlement.Settle(rows, block, before, beforeFirst);
            if (rows == null) return true;
            // A vault handover waits for coins, not for signatures.
            var handovers = block.Height >= Globals.SignedReserveWaitHeight
                ? ReserveTransactions.HandoversDue(rows, block.Timestamp) : new List<ReserveTransactions>();
            var due = ReserveTransactions.DueRows(rows, before);
            due.AddRange(handovers.Where(row => row.ConfirmTimestamp >= before));
            if (due.Count == 0) return true;
            beforeFirst?.Invoke(block);
            return await StateData.UpdateTreiFromReserve(due, block);
        }

        /// <summary>
        /// From Globals.SignedReserveWaitHeight a payment due before this time settles: the date of a checkpoint the validators signed, and the wait after it, once they signed
        /// another one dated so long after the first. A block's date is its maker's word, and a validator signs none that is far from its own clock
        /// (FinalityVoteService). A payment is due no sooner than the wait after its own block (ClockRules.ReserveUnlockTimeRefusal), so it was in the chain before the
        /// first of the two. Nothing settles while there are no two such checkpoints.
        /// </summary>
        private static long SettlesBefore()
        {
            const long wait = ClockRules.ReserveWaitSeconds - LedgerIntegrityRules.BlockTimeMarginSeconds;
            using var room = StoreRoom.ForABlock();
            return Finality.SignedDateBefore(wait) is { } date ? date + wait : 0;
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
