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

        /// <summary>
        /// A block's scope (<see cref="BeginBlock"/>): the stored reads it has counted, by key, each with the answer the read
        /// gave, so a later read of the same body in the block takes that answer and runs nothing (<see cref="TryAnswered"/>).
        /// </summary>
        private readonly Dictionary<string, object?>? _answers;

        /// <summary>The stored reads this scope's work was the first in its block to count (<see cref="GiveBackBodies"/>).</summary>
        private List<string>? _firstReads;

        /// <summary>The units summed in this scope.</summary>
        public long Units => Interlocked.Read(ref _units);

        private ContractReadWork(ContractReadWork? outer, bool block)
        {
            _outer = outer;
            if (block) _answers = new Dictionary<string, object?>(StringComparer.Ordinal);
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
        /// Sums a block's read work on this flow until disposed, reading and counting each stored body once in it
        /// (<see cref="NoteFirstRead"/>): block validation, and the producer's choice of the block's transactions.
        /// </summary>
        public static ContractReadWork BeginBlock() => Open(block: true);

        private static ContractReadWork Open(bool block)
        {
            var work = new ContractReadWork(Live, block);
            Current.Value = work;
            return work;
        }

        private static ContractReadWork? BlockScope()
        {
            for (var work = Live; work != null; work = work._outer)
                if (!work._disposed && work._answers != null) return work;
            return null;
        }

        /// <summary>
        /// The first read in its block of the stored read <paramref name="key"/>: its <paramref name="units"/> count and its
        /// <paramref name="answer"/> is kept, so a later read of the same body in the block takes the answer and runs and counts
        /// nothing (<see cref="TryAnswered"/>). With no block scope open (admission), counted as <see cref="Note"/>, every time.
        /// </summary>
        internal static void NoteFirstRead(string key, long units, object? answer)
        {
            var block = BlockScope();
            if (block != null)
            {
                lock (block._answers!)
                {
                    if (block._answers.ContainsKey(key)) return;
                    block._answers[key] = answer;
                }
                for (var work = Live; work != null && work != block; work = work._outer)
                    if (!work._disposed) (work._firstReads ??= new List<string>()).Add(key);
            }
            Note(units);
        }

        /// <summary>The answer the block scope open on this flow kept for the stored read <paramref name="key"/>, if it has read it.</summary>
        internal static bool TryAnswered(string key, out object? answer)
        {
            answer = null;
            var block = BlockScope();
            if (block == null) return false;
            lock (block._answers!) return block._answers.TryGetValue(key, out answer);
        }

        /// <summary>Whether the block scope open on this flow has read and counted the stored read <paramref name="key"/>.</summary>
        internal static bool IsCounted(string key) => TryAnswered(key, out _);

        /// <summary>
        /// The transaction this scope summed is not taken into the block: the stored reads it was the first to count, and their
        /// answers, are no longer the block's, so the next transaction that reads one reads and counts it, as block validation will.
        /// </summary>
        public void GiveBackBodies()
        {
            var first = _firstReads;
            if (first == null) return;
            _firstReads = null;
            for (var work = _outer; work != null; work = work._outer)
            {
                if (work._answers == null) continue;
                lock (work._answers)
                    foreach (var key in first) work._answers.Remove(key);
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
