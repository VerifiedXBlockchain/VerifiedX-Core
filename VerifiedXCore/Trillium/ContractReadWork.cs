using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// The read work of contract code, summed while open on a flow: what the contract-body rule's own budget
    /// (LedgerIntegrityRules.ContractBodyAllowed) counted for the bodies each transaction carries, in units of compile work,
    /// call work and steps (<see cref="UnitsOf"/>), and the stored bodies its judgment reads (LedgerIntegrityRules.CountStoredRead),
    /// an answer kept from an earlier read counting as that read did: so the sum is the same on every node with the same binary.
    /// Nested scopes add to the outer one too.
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

        /// <summary>
        /// What the contract-body rule read of a body a transaction carries, or <paramref name="Why"/> its code cannot be read, as of the
        /// block time and chain height it was read at.
        /// </summary>
        internal sealed record CarriedRead(Models.SmartContracts.SmartContractMain? Read, string? Why, long? Time, long Height);

        /// <summary>A block's scope, or one judgement's at admission: the reads of the bodies its transactions carry, by digest (<see cref="KeepCarried"/>).</summary>
        private Dictionary<string, CarriedRead>? _carried;

        /// <summary>The same scopes: the bodies whose packed data was found faulty, by digest, each with the fault (<see cref="KeepFaultyPacked"/>).</summary>
        private Dictionary<string, string>? _faultyPacked;

        private ContractReadWork(ContractReadWork? outer, bool block)
        {
            _outer = outer;
            if (!block) return;
            _answers = new Dictionary<string, object?>(StringComparer.Ordinal);
            _carried = new(StringComparer.Ordinal);
            _faultyPacked = new(StringComparer.Ordinal);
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
            work._carried = new(StringComparer.Ordinal);
            work._faultyPacked = new(StringComparer.Ordinal);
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

        /// <summary>
        /// Keeps the read of the carried body with digest <paramref name="key"/> for the block, or the judgement at admission, open on this
        /// flow (and for the block a producer is making, <see cref="CraftReads"/>): the creation rules and the apply take it (<see cref="Carried"/>), where each read the body again. With neither open,
        /// nothing is kept.
        /// </summary>
        internal static void KeepCarried(string key, CarriedRead read)
        {
            CraftReads.KeepCarried(key, read);
            var within = new List<ContractReadWork>();
            for (var work = Live; work != null; work = work._outer)
            {
                if (work._disposed) continue;
                if (work._carried == null) { within.Add(work); continue; }
                lock (work._carried) work._carried[key] = read;
                foreach (var inner in within) (inner._firstReads ??= new List<string>()).Add(key); // forgotten with its transaction (GiveBackBodies)
                return;
            }
        }

        /// <summary>The read <see cref="KeepCarried"/> keeps on this flow of the carried body with digest <paramref name="key"/>; null for none.</summary>
        internal static CarriedRead? Carried(string key)
        {
            for (var work = Live; work != null; work = work._outer)
                if (!work._disposed && work._carried != null)
                    lock (work._carried) return work._carried.GetValueOrDefault(key) ?? CraftReads.Carried(key);
            return null;
        }

        /// <summary>
        /// Keeps that the packed data of <paramref name="body"/> is faulty, and how, for the block, or the judgement at admission, open on this
        /// flow, and for the block a producer is making (<see cref="CraftReads"/>). A fault can sit at the end of the data, and each reader of
        /// the body unpacked all of it again to meet it. It is a fact of the data alone: nothing counts by it, and it stands whether
        /// or not the transaction is taken into the block. Not kept for a body under <see cref="ShortestFaultyKept"/>.
        /// </summary>
        internal static void KeepFaultyPacked(string body, string fault)
        {
            if (body.Length < ShortestFaultyKept) return;
            string? digest = null;
            for (var work = Live; work != null; work = work._outer)
                if (!work._disposed && work._faultyPacked is { } faulty)
                    lock (faulty) faulty[digest ??= Services.LedgerIntegrityRules.BodyDigest(body)] = fault;
            CraftReads.KeepFaultyPacked(body, fault);
        }

        /// <summary>
        /// The fewest characters of a body whose fault is kept: 64 bytes, packed. Fewer unpack to 66 KB at most, a twentieth of a millisecond, and
        /// a block can carry so many of them that what is kept would take many times the memory the block does.
        /// </summary>
        internal const int ShortestFaultyKept = 88;

        /// <summary>The fault <see cref="KeepFaultyPacked"/> keeps on this flow for <paramref name="body"/>; null for none.</summary>
        internal static string? FaultOfPacked(string body)
        {
            string? digest = null;
            for (var work = Live; work != null; work = work._outer)
                if (!work._disposed && work._faultyPacked is { } faulty)
                    lock (faulty)
                        if (faulty.Count > 0 && faulty.TryGetValue(digest ??= Services.LedgerIntegrityRules.BodyDigest(body), out var fault)) return fault;
            return CraftReads.FaultOfPacked(body);
        }

        /// <summary>Whether the block scope open on this flow has read and counted the stored read <paramref name="key"/>.</summary>
        internal static bool IsCounted(string key) => TryAnswered(key, out _);

        /// <summary>
        /// The transaction this scope summed is not taken into the block: the stored reads it was the first to count, and their
        /// answers, are no longer the block's, so the next transaction that reads one reads and counts it, as block validation will.
        /// What was kept of the bodies it carries goes with them.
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
                lock (work._carried!)
                    foreach (var key in first) work._carried.Remove(key);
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
        /// every eight characters, one for every line-break character, and one for every two
        /// signs (each can be a token, also where the parser then gives up on them). Counted from
        /// the text alone.
        /// </summary>
        internal static long TextUnits(string text)
        {
            var units = EachBodyUnits + text.Length / 8L;
            var signs = 0L;
            foreach (var c in text)
                if (c == '\n' || c == '\r') units++;
                else if (c > ' ' && c < 127 && !char.IsLetterOrDigit(c)) signs++;
            return units + signs / 2;
        }

        /// <summary>What the syntax errors of a body cost its read, as units: two for each, as each makes a message.</summary>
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

        /// <summary>
        /// The characters of text in what a run returned: a text, or the texts of what a built-in makes (properties, a token's
        /// details, voting rules), which the node reads or writes out one by one.
        /// </summary>
        internal static long TextOf(object? value)
        {
            switch (value)
            {
                case null: return 0;
                case string text: return text.Length;
                case Dictionary<string, string> texts: return texts.Sum(t => (long)(t.Key?.Length ?? 0) + (t.Value?.Length ?? 0));
                case System.Collections.IEnumerable items: return items.Cast<object?>().Sum(TextOf);
            }
            if (value.GetType().IsValueType) return 0;
            return value.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0 && (p.PropertyType == typeof(string) || p.PropertyType == typeof(object)))
                .Sum(p => (long)((p.GetValue(value) as string)?.Length ?? 0));
        }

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
    /// (<see cref="ContractReadWork.UnitsOf"/>), <paramref name="Text"/> the length of the code, of the text its runs worked
    /// through and of the text they returned, which the node works through (<see cref="ContractReadWork.TextUnits"/>). Kept apart because the second counts only where the rule for it holds
    /// (Globals.ContractTextReadCountHeight), and a read's units are kept with its answer across that height.
    /// <paramref name="PastLimit"/>: the read finished in a block below that height, where one judged from it is stopped
    /// (<see cref="ContractReadBudget.PastLimit"/>), so its answer is taken again only below that height: a node that took it above would
    /// accept what another is refused.
    /// </summary>
    internal readonly record struct ContractReadUnits(long Run, long Text, bool PastLimit = false)
    {
        /// <summary>
        /// What a read's budget counted, with <paramref name="bodyText"/> units for the length of the code. The text the runs
        /// worked through counts one unit for every 64 characters: joining and comparing text is what a run does fastest. What the
        /// node, or a built-in, does with a text character by character counts more (<see cref="ContractReadBudget.OtherUnits"/>).
        /// </summary>
        public static ContractReadUnits Of(ContractReadBudget budget, long bodyText)
        {
            var spent = budget.Spent;
            return new(ContractReadWork.UnitsOf(spent.CompileWork, spent.CallWork, spent.Steps), ContractReadWork.Add(ContractReadWork.Add(bodyText, spent.TextWork / 64), budget.OtherUnits), budget.PastLimit);
        }

        /// <summary>The units that count: both parts, or the runs alone where text does not count.</summary>
        public long Counted(bool text) => text ? ContractReadWork.Add(Run, Text) : Run;
    }
}
