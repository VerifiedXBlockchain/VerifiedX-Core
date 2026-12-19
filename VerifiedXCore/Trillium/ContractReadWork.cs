using System;
using System.Threading;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// The read work of the contract bodies transactions carry, summed while open on a flow: what the contract-body rule's
    /// own budget (LedgerIntegrityRules.ContractBodyAllowed) counted for each transaction, in units of compile work, call
    /// work and steps (<see cref="UnitsOf"/>). Those reads keep nothing between them, and run in the same order on every
    /// node with the same binary, so the sum is the same on every node; reads of stored bodies, which caches make cheap
    /// on one node and not on another, are not counted. Nested scopes add to the outer one too.
    /// </summary>
    public sealed class ContractReadWork : IDisposable
    {
        private static readonly AsyncLocal<ContractReadWork?> Current = new();
        private readonly ContractReadWork? _outer;

        private long _units;

        /// <summary>The units summed in this scope.</summary>
        public long Units => Interlocked.Read(ref _units);

        private ContractReadWork(ContractReadWork? outer) { _outer = outer; }

        /// <summary>Sums the carried-body read work on this flow until disposed.</summary>
        public static ContractReadWork Begin()
        {
            var work = new ContractReadWork(Current.Value);
            Current.Value = work;
            return work;
        }

        /// <summary>
        /// One transaction's carried-body read, as units: compile work, plus call work at a sixteenth (a read's most call work
        /// is 12.8 times its most compile work, rounded up), plus one per evaluation step.
        /// </summary>
        public static long UnitsOf(long compileWork, long callWork, long steps) => Add(Add(compileWork, callWork / 16), steps);

        /// <summary>Adds a transaction's units to every scope open on this flow.</summary>
        internal static void Note(long units)
        {
            for (var work = Current.Value; work != null; work = work._outer)
            {
                long seen, next;
                do { seen = Interlocked.Read(ref work._units); next = Add(seen, units); }
                while (Interlocked.CompareExchange(ref work._units, next, seen) != seen);
            }
        }

        private static long Add(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

        public void Dispose() => Current.Value = _outer;
    }
}
