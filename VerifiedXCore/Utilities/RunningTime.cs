using System.Diagnostics;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// This process's own time. It begins with the machine's clock and only goes ahead from then on, also when that clock is set. For answers kept in memory
    /// that are told apart by when they were given: with the machine's clock, an old one could count as newer than one that came after it. Never for a time that
    /// others see or that outlives the process (a block, a transaction, a message, a stored row).
    /// </summary>
    internal static class RunningTime
    {
        private static readonly DateTime _begun = DateTime.UtcNow;
        private static readonly Stopwatch _since = Stopwatch.StartNew();

        public static DateTime UtcNow => _begun + _since.Elapsed;
    }
}
