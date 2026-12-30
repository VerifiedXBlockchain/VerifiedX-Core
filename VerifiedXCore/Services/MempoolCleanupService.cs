using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// HAL-071 Fix: Background service to periodically clean up the mempool
    /// </summary>
    public class MempoolCleanupService
    {
        private static Timer? _cleanupTimer;
        private static Timer? _factsTimer;
        private static int _readingFacts;
        private static bool _isRunning = false;

        /// <summary>How long one pass of the start-up read of the pool's facts runs, and how often it runs until none is left.</summary>
        internal const int FactsReadPassMs = 1_000;

        /// <summary>
        /// Start the mempool cleanup timer
        /// </summary>
        public static void Start()
        {
            if (_isRunning)
                return;

            _isRunning = true;

            // Run cleanup every N minutes (configured in Globals.MempoolCleanupIntervalMinutes)
            var intervalMs = Globals.MempoolCleanupIntervalMinutes * 60 * 1000;
            
            _cleanupTimer = new Timer(
                callback: _ => RunCleanup(),
                state: null,
                dueTime: intervalMs, // First run after interval
                period: intervalMs   // Subsequent runs every interval
            );

            // The facts of the rows the pool kept over a restart are read in the background, a pass at a time, until all are read:
            // a proposal before that reads only a bounded share of them (CandidateFacts.ReadMissing).
            _factsTimer = new Timer(_ => ReadPoolFacts(), null, 0, FactsReadPassMs);

            LogUtility.Log($"HAL-071: Mempool cleanup service started (interval: {Globals.MempoolCleanupIntervalMinutes} minutes)",
                "MempoolCleanupService.Start");
        }

        /// <summary>
        /// One pass of the start-up read of the pool's facts, inside DbBackgroundWork (CloseDB waits for it): the rows with none
        /// yet, for <see cref="FactsReadPassMs"/>. Once none is left the timer stops; the mempool reads a new row's facts as it
        /// takes it.
        /// </summary>
        internal static int ReadPoolFacts()
        {
            if (Globals.StopAllTimers || Interlocked.Exchange(ref _readingFacts, 1) == 1) return -1;
            try
            {
                using var unit = VerifiedXCore.Data.DbBackgroundWork.Enter();
                if (!unit.Entered) return -1;
                var rows = VerifiedXCore.Data.TransactionData.GetPool()?.FindAll().ToList();
                if (rows == null) return -1;
                var started = Environment.TickCount64;
                var left = VerifiedXCore.Data.CandidateFacts.ReadMissing(rows, FactsReadPassMs, () => Environment.TickCount64).Count;
                // Then, a few blocks before a rule's height, the facts for that height (CandidateFacts.ReadAheadOfTheNextRule).
                if (left == 0)
                    left = VerifiedXCore.Data.CandidateFacts.ReadAheadOfTheNextRule(rows, Math.Max(1, FactsReadPassMs - (Environment.TickCount64 - started)), () => Environment.TickCount64);
                if (left == 0) _factsTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                return left;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Reading the pool's facts failed: {ex.Message}", "MempoolCleanupService.ReadPoolFacts");
                return -1;
            }
            finally { Interlocked.Exchange(ref _readingFacts, 0); }
        }

        /// <summary>
        /// Starts the background read of the pool's facts again (it stops once nothing is left to read): a proposal that found
        /// rows unread, or a rule's height coming, asks for it.
        /// </summary>
        internal static void ReadFactsAgain() => _factsTimer?.Change(0, FactsReadPassMs);

        /// <summary>
        /// Stop the mempool cleanup timer
        /// </summary>
        public static void Stop()
        {
            _factsTimer?.Dispose();
            _factsTimer = null;
            if (_cleanupTimer != null)
            {
                _cleanupTimer.Dispose();
                _cleanupTimer = null;
                _isRunning = false;

                LogUtility.Log("HAL-071: Mempool cleanup service stopped",
                    "MempoolCleanupService.Stop");
            }
        }

        /// <summary>
        /// Execute the cleanup logic
        /// </summary>
        private static void RunCleanup()
        {
            try
            {
                if (Globals.StopAllTimers)
                    return;

                var statsBefore = MempoolEvictionUtility.GetMempoolStats();

                // Run the cleanup
                MempoolEvictionUtility.CleanupMempool();

                var statsAfter = MempoolEvictionUtility.GetMempoolStats();

                // Log stats if there was a significant change
                if (statsBefore.count != statsAfter.count || 
                    Math.Abs(statsBefore.sizeBytes - statsAfter.sizeBytes) > 1000000) // > 1MB change
                {
                    //ErrorLogUtility.LogError(
                    //    $"HAL-071: Mempool cleanup completed. Before: {statsBefore.count} txs ({statsBefore.sizeBytes} bytes), " +
                    //    $"After: {statsAfter.count} txs ({statsAfter.sizeBytes} bytes)",
                    //    "MempoolCleanupService.RunCleanup");
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"HAL-071: Error in mempool cleanup: {ex.Message}",
                    "MempoolCleanupService.RunCleanup");
            }
        }

        /// <summary>
        /// Manually trigger a cleanup (for testing or emergency use)
        /// </summary>
        public static void TriggerManualCleanup()
        {
            RunCleanup();
        }
    }
}
