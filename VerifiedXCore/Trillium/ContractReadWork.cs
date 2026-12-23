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

        private long _spent;

        /// <summary>
        /// What the reads on this flow really spent, in the same units: each once, when its budget closes, one a limit stopped or
        /// that no rule counts too, and one that only parsed the code; none for an answer that was kept. This node's own measure (admission and the producer's
        /// pass over the pool), never a block's: which answers are kept differs from node to node.
        /// </summary>
        public long Spent => Interlocked.Read(ref _spent);

        /// <summary>The checks whose read failed in one judgement at admission (<see cref="BeginAdmission"/>): that is their answer for the rest of it.</summary>
        private HashSet<string>? _failedChecks;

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

        /// <summary>
        /// Sums the read work of one judgement at admission on this flow until disposed. A check of a contract whose read failed
        /// (nothing else keeps that) is answered alike for the rest of it: every rule that asks would read the code again.
        /// </summary>
        internal static ContractReadWork BeginAdmission()
        {
            var work = Open(block: false);
            work._failedChecks = new HashSet<string>(StringComparer.Ordinal);
            return work;
        }

        private static ContractReadWork? AdmissionScope()
        {
            for (var work = Live; work != null; work = work._outer)
                if (!work._disposed && work._failedChecks != null) return work;
            return null;
        }

        /// <summary>The read for the check <paramref name="key"/> failed: kept for the judgement at admission open on this flow, if there is one.</summary>
        internal static void NoteCheckFailed(string key)
        {
            if (AdmissionScope()?._failedChecks is { } failed) lock (failed) failed.Add(key);
        }

        /// <summary>Whether the read for the check <paramref name="key"/> failed before in the judgement at admission open on this flow.</summary>
        internal static bool CheckFailed(string key)
        {
            if (AdmissionScope()?._failedChecks is not { } failed) return false;
            lock (failed) return failed.Contains(key);
        }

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

        /// <summary>Whether a block's reads are being summed on this flow (<see cref="BeginBlock"/>).</summary>
        internal static bool InBlock => BlockScope() != null;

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

        /// <summary>
        /// What each body costs its read, as units, however short it is and whatever is in it, text that is no code included: about
        /// a twelfth of a millisecond, to decode it and, where that fails, to find out why. A transaction holds over a thousand.
        /// </summary>
        internal const long EachBodyUnits = 256;

        /// <summary>
        /// What the length of a body costs its read, as units, on top of its compile work: <see cref="EachBodyUnits"/>, one for
        /// every eight characters and one for every line-break character (the parser keeps a record of each line). Counted from
        /// the text alone. A million line breaks take about a tenth of a second a read, a million spaces a hundredth.
        /// </summary>
        internal static long TextUnits(string text)
        {
            var units = EachBodyUnits + text.Length / 8L;
            foreach (var c in text)
                if (c == '\n' || c == '\r') units++;
            return units;
        }

        /// <summary>What the syntax errors of a body cost its read, as units: two for each, as each keeps a message.</summary>
        internal static long SyntaxErrorUnits(int errors) => 2L * errors;

        /// <summary>
        /// What packed data that does not unpack costs its read, as units: <see cref="EachBodyUnits"/>, and one for every 128 bytes
        /// the most it can have unpacked to before the fault was found (packed data grows at most 1,032 times, and no further than
        /// <paramref name="most"/>), none of those for data that is not GZip, which is found at once, or for a string that is not
        /// base64 (<paramref name="packed"/> null). Taken from the packed length, so it does not depend on where the unpacking
        /// library stopped.
        /// </summary>
        internal static long UnpackUnits(byte[]? packed, long most) =>
            EachBodyUnits + (packed is { Length: > 2 } && packed[0] == 0x1f && packed[1] == 0x8b ? Math.Min(most, packed.Length * 1_032L) / 128 : 0);

        /// <summary>Adds a transaction's units to every scope open on this flow.</summary>
        internal static void Note(long units)
        {
            for (var work = Live; work != null; work = work._outer)
                if (!work._disposed) AddTo(ref work._units, units);
        }

        /// <summary>Adds what one read really spent to every scope open on this flow (<see cref="Spent"/>).</summary>
        internal static void NoteSpent(long units)
        {
            if (units == 0) return;
            for (var work = Live; work != null; work = work._outer)
                if (!work._disposed) AddTo(ref work._spent, units);
        }

        private static void AddTo(ref long sum, long units)
        {
            long seen, next;
            do { seen = Interlocked.Read(ref sum); next = Add(seen, units); }
            while (Interlocked.CompareExchange(ref sum, next, seen) != seen);
        }

        internal static long Add(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

        public void Dispose()
        {
            _disposed = true;
            Current.Value = _outer;
        }
    }

    /// <summary>
    /// What one read of a contract body spent, as units: <paramref name="Run"/> is its compile work, calls and steps
    /// (<see cref="ContractReadWork.UnitsOf"/>), <paramref name="Text"/> the length of the code and of the text its runs worked
    /// through (<see cref="ContractReadWork.TextUnits"/>). Kept apart because the second counts only where the rule for it holds
    /// (Globals.ContractTextReadCountHeight), and a read's units are kept with its answer across that height.
    /// </summary>
    internal readonly record struct ContractReadUnits(long Run, long Text)
    {
        /// <summary>
        /// What a read's budget counted, with <paramref name="bodyText"/> units for the length of the code. The text the runs
        /// worked through counts one unit for every 64 characters: joining and comparing text is what a run does fastest.
        /// </summary>
        public static ContractReadUnits Of(ContractReadBudget budget, long bodyText)
        {
            var spent = budget.Spent;
            return new(ContractReadWork.UnitsOf(spent.CompileWork, spent.CallWork, spent.Steps), ContractReadWork.Add(bodyText, spent.TextWork / 64));
        }

        /// <summary>The units that count: both parts, or the runs alone where text does not count.</summary>
        public long Counted(bool text) => text ? ContractReadWork.Add(Run, Text) : Run;
    }
}
