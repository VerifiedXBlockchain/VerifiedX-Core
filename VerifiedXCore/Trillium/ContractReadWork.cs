using System;
using System.Collections.Generic;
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

        /// <summary>A block's scope (<see cref="BeginBlock"/>): the stored bodies whose read it has counted, by digest.</summary>
        private readonly HashSet<string>? _bodies;

        /// <summary>The stored bodies this scope's reads were the first in their block to count (<see cref="GiveBackBodies"/>).</summary>
        private List<string>? _firstBodies;

        /// <summary>The units summed in this scope.</summary>
        public long Units => Interlocked.Read(ref _units);

        private ContractReadWork(ContractReadWork? outer, bool block)
        {
            _outer = outer;
            if (block) _bodies = new HashSet<string>(StringComparer.Ordinal);
        }

        private volatile bool _disposed;

        /// <summary>
        /// The scope open on this flow, passing over one already disposed: work started inside a block's validation keeps a
        /// copy of the flow, and would add its reads to that block's sum (or to a later one's, through the copy) after it closed.
        /// </summary>
        private static ContractReadWork? Live
        {
            get
            {
                var work = Current.Value;
                while (work != null && work._disposed) work = work._outer;
                return work;
            }
        }

        /// <summary>Sums the carried-body read work on this flow until disposed.</summary>
        public static ContractReadWork Begin() => Open(block: false);

        /// <summary>
        /// Sums a block's read work on this flow until disposed, counting each stored body's read once in it
        /// (<see cref="NoteStoredOnce"/>): block validation, and the producer's choice of the block's transactions.
        /// </summary>
        public static ContractReadWork BeginBlock() => Open(block: true);

        private static ContractReadWork Open(bool block)
        {
            var work = new ContractReadWork(Live, block);
            Current.Value = work;
            return work;
        }

        /// <summary>
        /// A stored body's read of <paramref name="units"/>, counted once in the block scope open on this flow: a later read of
        /// the body with digest <paramref name="bodyDigest"/> in that block adds nothing. With no block scope open (admission),
        /// counted every time, as <see cref="Note"/>.
        /// </summary>
        internal static void NoteStoredOnce(string bodyDigest, long units)
        {
            ContractReadWork? block = null;
            for (var work = Live; work != null; work = work._outer)
                if (!work._disposed && work._bodies != null) { block = work; break; }
            if (block != null)
            {
                lock (block._bodies!)
                    if (!block._bodies.Add(bodyDigest)) return;
                for (var work = Live; work != null && work != block; work = work._outer)
                    if (!work._disposed) (work._firstBodies ??= new List<string>()).Add(bodyDigest);
            }
            Note(units);
        }

        /// <summary>Whether the block scope open on this flow has counted the read of the body with digest <paramref name="bodyDigest"/>.</summary>
        internal static bool IsCounted(string bodyDigest)
        {
            for (var work = Live; work != null; work = work._outer)
            {
                if (work._disposed || work._bodies == null) continue;
                lock (work._bodies) return work._bodies.Contains(bodyDigest);
            }
            return false;
        }

        /// <summary>
        /// The transaction this scope summed is not taken into the block: the stored bodies it was the first to count are no
        /// longer counted there, so the next transaction that reads one counts it, as block validation will.
        /// </summary>
        public void GiveBackBodies()
        {
            var first = _firstBodies;
            if (first == null) return;
            _firstBodies = null;
            for (var work = _outer; work != null; work = work._outer)
            {
                if (work._bodies == null) continue;
                lock (work._bodies)
                    foreach (var body in first) work._bodies.Remove(body);
                return;
            }
        }

        /// <summary>
        /// One transaction's carried-body read, as units: compile work, plus call work at a sixteenth (a read's most call work
        /// is 12.8 times its most compile work, rounded up), plus one per evaluation step.
        /// </summary>
        public static long UnitsOf(long compileWork, long callWork, long steps) => Add(Add(compileWork, callWork / 16), steps);

        /// <summary>Adds a transaction's units to every scope open on this flow.</summary>
        internal static void Note(long units)
        {
            for (var work = Live; work != null; work = work._outer)
            {
                if (work._disposed) continue;
                long seen, next;
                do { seen = Interlocked.Read(ref work._units); next = Add(seen, units); }
                while (Interlocked.CompareExchange(ref work._units, next, seen) != seen);
            }
        }

        private static long Add(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

        public void Dispose()
        {
            _disposed = true;
            Current.Value = _outer;
        }
    }
}
