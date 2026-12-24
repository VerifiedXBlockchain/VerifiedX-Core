using Trillium.CodeAnalysis;
using VerifiedXCore.Services;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// What the contract-body rules (<see cref="LedgerIntegrityRules.ContractBodyAllowed"/>) may spend reading the bodies
    /// of one transaction, every run of every read counted together. A read of a body runs it once and then runs a dozen
    /// or more small submissions against it (one per value the node reads, more for each entry of its feature list), and
    /// each run compiles the body and every earlier submission again. <see cref="ContractRunLimits"/> bounds each run;
    /// this bounds their sum: the runs, the compile work (<see cref="LedgerIntegrityRules.ContractCompileCost"/> of every
    /// submission each run compiles), the work calls make the evaluator lay out
    /// (<see cref="LedgerIntegrityRules.ContractCallWork"/> of the body, for every run), and the steps and text of all
    /// runs together, which may not exceed one run's. All counted, never timed, so every node stops the same transaction
    /// at the same point. Over a limit the read stops with <see cref="ContractReadLimitException"/>.
    ///
    /// Only the rules' own reads are counted together (the scope <see cref="Begin"/> opens). While a transaction is judged
    /// from Globals.StoredReadBudgetHeight every other read gets a budget of its own (<see cref="ContractReadScope"/>).
    /// </summary>
    public sealed class ContractReadBudget : IDisposable
    {
        /// <summary>
        /// The most runs. A vault's read makes 41; the largest the node's own contracts make (a royalty, 25 evolving
        /// states and 25 assets) 95. The time of a run grows with the runs before it, so 256 runs take a few times as long
        /// as 95, and twice as many over ten times.
        /// </summary>
        public const int MaxRuns = 256;

        /// <summary>
        /// The most compile work, in <see cref="LedgerIntegrityRules.ContractCompileCost"/> units (each at most about a
        /// third of a microsecond). A vault's read compiles about 114,000; the largest the node's own contracts need (above,
        /// its states evolving at dates) about 1,600,000, in about a quarter of a second.
        /// </summary>
        public const long MaxCompileWork = 2_500_000;

        /// <summary>
        /// The most work calls make the evaluator lay out, in <see cref="LedgerIntegrityRules.ContractCallWork"/> units
        /// (each a few nanoseconds, so about a tenth of a second). The largest read the node's own contracts need uses
        /// about 1,300,000 (its clock function, counted for every run).
        /// </summary>
        public const long MaxCallWork = 32_000_000;

        /// <summary>
        /// The most a read may count in all, besides the length of its code (<see cref="ContractReadUnits"/>): a quarter of what a block may
        /// (Globals.MaxBlockContractReadWork), so a carried vault, which counts four times over (LedgerIntegrityRules.CarriedBodyReads), can fit
        /// one. It is asked before and after every run, so a read stops soon after what it has cost, whatever it was spent on. Held always outside a
        /// block, and in one from Globals.ContractTextReadCountHeight.
        /// </summary>
        public const long MaxUnits = 3_000_000;

        private static readonly AsyncLocal<ContractReadBudget?> Current = new();

        private readonly ContractReadBudget? _prior;
        private int _runs;
        private long _compileWork;
        private long _callWork;
        private long _steps;
        private long _textWork;
        private long _returnedText;
        private long _workedText;
        private long _failedText;
        private long _failedSteps;
        private long _builtinWork;
        private long _uncompiled;
        private EvaluationLimits? _running; // the limits of the last run begun; null when a limit of the read kept it from starting

        private ContractReadBudget(ContractReadBudget? prior) { _prior = prior; }

        private volatile bool _disposed;

        /// <summary>
        /// The budget open on this flow, passing over one already disposed: work started inside a budget (a task run from
        /// within it) keeps a copy of the flow's value after the budget closed, and would be counted against it for good.
        /// </summary>
        private static ContractReadBudget? Live
        {
            get
            {
                var budget = Current.Value;
                while (budget != null && budget._disposed) budget = budget._prior;
                return budget;
            }
        }

        /// <summary>Counts every contract run on this flow until disposed.</summary>
        public static ContractReadBudget Begin()
        {
            var budget = new ContractReadBudget(Live);
            Current.Value = budget;
            return budget;
        }

        /// <summary>The budget counting runs on this flow; null outside the contract-body rules.</summary>
        internal static ContractReadBudget? Active => Live;

        /// <summary>What the read has spent so far.</summary>
        internal (int Runs, long CompileWork, long CallWork, long Steps, long TextWork) Spent => (_runs, _compileWork, _callWork, _steps, _textWork);

        /// <summary>
        /// What the read spent that neither its steps nor <see cref="ContractReadUnits.Of"/>'s rate for joined text count, as units: one
        /// for every four characters the node was handed, which it splits, converts or rewrites, or a built-in works over; the built-ins
        /// that take far longer than a step; what compiling it takes that its compile work leaves out; and the steps and text a run that failed can have
        /// worked through.
        /// </summary>
        internal long OtherUnits => Add(Add(Add(_returnedText, _workedText) / 4, Add(_builtinWork, _uncompiled)), Add(_failedSteps, _failedText / 64));

        /// <summary>All the read counted, besides the length of its code (as <see cref="ContractReadUnits.Of"/> adds it up).</summary>
        private long Units => Add(Add(ContractReadWork.UnitsOf(_compileWork, _callWork, _steps), _textWork / 64), OtherUnits);

        /// <summary>
        /// Whether the read counted more than <see cref="MaxUnits"/>, or more steps or text than one run may (<see cref="ContractRunLimits.Contract"/>).
        /// Some built-ins catch the fault of a run that a limit stops, and the code runs on: past those totals a read whose runs share them
        /// can answer otherwise than one whose runs do not. A read gives an answer past them only where it is not held to them: in a
        /// block below Globals.ContractTextReadCountHeight.
        /// </summary>
        internal bool PastLimit => Units > MaxUnits || PastRunLimits;

        private bool PastRunLimits => _steps > ContractRunLimits.Contract.MaxSteps || _textWork > ContractRunLimits.Contract.MaxTextWork;

        /// <summary>Whether a read past its limits stops here: always outside a block, and in one from Globals.ContractTextReadCountHeight.</summary>
        internal static bool Holds => !(ContractClock.BlockHeight is long judged && judged < Globals.ContractTextReadCountHeight);

        /// <summary>Whether the last run was let run less than a run may (<see cref="ContractRunLimits.Contract"/>), for what the read had left.</summary>
        internal bool RunHadLess { get; private set; }

        private void Hold()
        {
            if (!PastLimit || !Holds) return;
            throw new ContractReadLimitException(PastRunLimits
                ? "Reading the code takes more steps, or works through more text, than a run may."
                : $"Reading the code counts more than {MaxUnits} units.");
        }

        /// <summary>The call work of each run of the body being read: set by a reader before it reads it, or by <see cref="Reading"/>.</summary>
        internal long CallWorkPerRun { get => _callWorkPerRun ?? 0; set => _callWorkPerRun = value; }

        private long? _callWorkPerRun;

        /// <summary>
        /// The first code of a read is about to run (TrilliumRepl): where its reader did not say what its calls and slow built-ins can spend,
        /// they are counted here, so no reader runs code whose calls count nothing.
        /// </summary>
        internal void Reading(global::Trillium.Syntax.CompilationUnitSyntax body)
        {
            if (_callWorkPerRun != null) return;
            CallWorkPerRun = LedgerIntegrityRules.ContractCallWork(body, out var builtins).Work;
            Builtins = builtins;
        }

        /// <summary>The slow built-ins the body being read calls (set with <see cref="CallWorkPerRun"/>): each run counts what it can spend in them.</summary>
        internal LedgerIntegrityRules.BuiltinWork Builtins { get; set; }

        /// <summary>
        /// The units of <paramref name="characters"/> of text a run worked through whose code can hand them to a built-in as a signature's key,
        /// which is decoded in time that grows with the square of its length; 0 for any other code.
        /// </summary>
        private long KeyUnits(long characters) => Builtins.Signs ? characters * characters / KeyCharactersPerUnit : 0;

        private const long KeyCharactersPerUnit = 1_000;

        /// <summary>The units of the length of the code read within this budget (ContractReadWork.TextUnits), for <see cref="ContractReadWork.Spent"/>.</summary>
        internal long BodyText { get; set; }

        /// <summary>
        /// Compile work the body being read adds on top of its own text, as a block will compile it (set by the rules at
        /// admission: the clock function a block writes in front of it). Counted with the body's first run, and so in
        /// every run after it that compiles the body again.
        /// </summary>
        internal long BodyCompileWork { get; set; }

        /// <summary>Returns <see cref="BodyCompileWork"/> once (to the body's first run), then 0.</summary>
        internal long TakeBodyCompileWork()
        {
            var work = BodyCompileWork;
            BodyCompileWork = 0;
            return work;
        }

        /// <summary>
        /// Before a run that compiles <paramref name="compileWork"/>, and <paramref name="uncompiled"/> units that leaves out: counts the
        /// run and its work, and returns the limits it runs within (<paramref name="run"/>, or less where the read has less left). Text a
        /// built-in can work over (<paramref name="textWeight"/>, as for <see cref="AfterRun"/>) is let run no further than the read may count.
        /// Code that can catch a limit has all of <paramref name="run"/> instead, as the apply gives it: stopped sooner it could go on to
        /// another answer than there. The read stops after the run that takes more than it has left (<see cref="PastLimit"/>).
        /// </summary>
        internal EvaluationLimits BeforeRun(long compileWork, long uncompiled, int textWeight, EvaluationLimits run)
        {
            _running = null;
            if (++_runs > MaxRuns)
                throw new ContractReadLimitException($"Reading the code takes more than {MaxRuns} runs.");
            _compileWork = Add(_compileWork, compileWork);
            if (_compileWork > MaxCompileWork)
                throw new ContractReadLimitException($"Reading the code compiles more than {MaxCompileWork} units.");
            _callWork = Add(_callWork, CallWorkPerRun);
            if (_callWork > MaxCallWork)
                throw new ContractReadLimitException($"Reading the code lays out more than {MaxCallWork} units of called code.");
            _builtinWork = Add(_builtinWork, Builtins.Units);
            _uncompiled = Add(_uncompiled, uncompiled);
            Hold();
            var (stepsTaken, textTaken) = Builtins.Catches && Holds ? (0L, 0L) : (_steps, _textWork);
            var steps = Math.Min(run.MaxSteps, ContractRunLimits.Contract.MaxSteps - stepsTaken);
            var text = Math.Min(run.MaxTextWork, ContractRunLimits.Contract.MaxTextWork - textTaken);
            if (textWeight > 0 && Holds) text = Math.Min(text, 4 * (MaxUnits - Units + 1) / textWeight + 4);
            if (Builtins.Signs && Holds) text = Math.Min(text, (long)Math.Sqrt(KeyCharactersPerUnit * (MaxUnits - Units + 1)) + 1);
            RunHadLess = steps < run.MaxSteps || text < run.MaxTextWork;
            return _running = RunHadLess ? new EvaluationLimits(steps, run.MaxStringLength, text) : run;
        }

        /// <summary>
        /// After a run: what it spent, the text it worked through again <paramref name="textWeight"/> times where it can have called a
        /// built-in that works each character over (<see cref="LedgerIntegrityRules.CodeMeasure"/>), and the text it returned, which the
        /// node works through next, unless the read stops here (<see cref="PastLimit"/>).
        /// </summary>
        internal void AfterRun(EvaluationResult result, int textWeight)
        {
            _steps = Add(_steps, result.Steps);
            _textWork = Add(_textWork, result.TextWork);
            _workedText = Add(_workedText, textWeight * result.TextWork);
            _builtinWork = Add(_builtinWork, KeyUnits(result.TextWork));
            _returnedText = Add(_returnedText, ContractReadWork.TextOf(result.Value));
            Hold();
        }

        /// <summary>
        /// After a run that failed, or that a limit stopped, which does not say what it spent: it counts as the most it can have,
        /// the steps it was let take (or the call work of a run and the <paramref name="compileWork"/> of the code, which count every node
        /// it can evaluate, those of a do-while loop, which only stored code can have, once, where that is less) and
        /// <paramref name="characters"/> of text, or as much as it was let work through. One the read's own limits kept from starting did
        /// nothing. Past its limits the read is stopped, as after a run that finished, unless <paramref name="fault"/> is a limit's stop already
        /// or a fault of this node, which no other has. Code that caught a limit it had only here (LedgerIntegrityRules.CatchingBuiltins) and
        /// then failed is always past them, because its text counts as all it was allowed: as the apply runs it, it may not fail.
        /// </summary>
        internal void AfterFailedRun(long compileWork, long characters, int textWeight, Exception fault)
        {
            if (_running is not { } run) return;
            var steps = Add(CallWorkPerRun, compileWork);
            characters = Math.Min(characters, run.MaxTextWork);
            _failedSteps = Add(_failedSteps, Math.Min(run.MaxSteps, steps));
            _failedText = Add(_failedText, characters);
            _workedText = Add(_workedText, textWeight * characters);
            _builtinWork = Add(_builtinWork, KeyUnits(characters));
            if (fault is not EvaluationLimitException && !VerifiedXCore.Data.StateData.IsNodeLocalFault(fault)) Hold();
        }

        private static long Add(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

        public void Dispose()
        {
            if (!_disposed) ContractReadWork.NoteSpent(ContractReadUnits.Of(this, BodyText).Counted(text: true));
            _disposed = true;
            Current.Value = _prior;
        }
    }

    /// <summary>
    /// While a transaction is judged from Globals.StoredReadBudgetHeight (TransactionValidatorService.VerifyTX): every
    /// contract read no budget already counts (a stored body read for its royalty, its Evolving feature, a sale, whether it
    /// is a vault, ...) runs within a <see cref="ContractReadBudget"/> of its own (<see cref="BudgetForRead"/>), and a read
    /// that a limit stops, of the budget or of a run, is noted here and thrown on as <see cref="ContractReadLimitException"/>.
    /// The judgment then refuses the transaction, even where a reader on the way caught the throw and answered for it.
    /// Counted, never timed, so every node refuses the same transaction.
    /// With no scope open a read is this node's own (<see cref="ReadsForItself"/>) and has a budget all the same, alone. Only a
    /// block's judgement and apply, and what must tell the same as they did, read without one, where they say so (<see cref="Suspend"/>).
    /// </summary>
    public sealed class ContractReadScope : IDisposable
    {
        private static readonly AsyncLocal<ContractReadScope?> Current = new();

        private readonly ContractReadScope? _outer;

        private readonly long? _height; // null: no read budget here (Suspend)

        private readonly bool _forItself; // opened by a read of this node's own (ForItself)

        private static int _blocks; // the scopes open of a block's judgement or apply, on any flow

        private int _ofABlock; // 1 while this is one of them

        private ContractReadScope(ContractReadScope? outer, long? height, bool forItself)
        {
            (_outer, _height, _forItself) = (outer, height, forItself);
            if (height != null || forItself) return;
            _ofABlock = 1;
            Interlocked.Increment(ref _blocks);
        }

        /// <summary>
        /// Whether this node is judging or applying a block now, on any flow, or reading as one does (<see cref="Suspend"/>): what it reads
        /// for a request gives way to that (ContractRequestReads).
        /// </summary>
        internal static bool BlockAtWork => Volatile.Read(ref _blocks) > 0 && Volatile.Read(ref _waits) == 0;

        private static int _waits; // the steps that wait for the queries this node has open

        /// <summary>
        /// For a step that waits until every query is read to its end (DbContext.CheckPoint): until disposed nothing gives way to a block.
        /// A request may be reading contracts within a query, and it and the block would wait for each other.
        /// </summary>
        internal static IDisposable WaitsForQueries() => new QueryWait();

        private sealed class QueryWait : IDisposable
        {
            private int _ended;
            public QueryWait() => Interlocked.Increment(ref _waits);
            public void Dispose() { if (Interlocked.Exchange(ref _ended, 1) == 0) Interlocked.Decrement(ref _waits); }
        }

        private volatile bool _disposed;

        /// <summary>
        /// The scope open on this flow, passing over one already disposed. Work an API request starts (a validator's block loop
        /// begun from a request, say) keeps a copy of the request's flow after the request ends: read through it, block
        /// validation and apply on that node ran within the request's budget, and once one read was stopped every later read
        /// on that work failed, while every other node read without one.
        /// </summary>
        private static ContractReadScope? Live
        {
            get
            {
                var scope = Current.Value;
                while (scope != null && scope._disposed) scope = scope._outer;
                return scope;
            }
        }

        /// <summary>The height of the block the transaction being judged is for (admission: tip + 1); null outside a scope.</summary>
        internal static long? Height => Live?._height;

        /// <summary>Why the first read a limit stopped was stopped; null while none was.</summary>
        public string? Stopped { get; private set; }

        /// <summary>Whether a transaction is being judged under the read budget on this flow.</summary>
        public static bool IsOpen => Height != null;

        /// <summary>
        /// Whether a read on this flow now is this node's own: its wallet, an API request, another node or a shop asks for it, and nothing
        /// waits for it to answer as on every node. Not in a block's judgement or apply, nor in a transaction's.
        /// </summary>
        internal static bool ReadsForItself => Live == null && ContractClock.BlockHeight == null && ContractReadBudget.Active == null;

        /// <summary>
        /// Whether what is read on this flow now is this node's own, also where that read opened a scope and said so
        /// (<see cref="Begin"/>, <see cref="Suspend"/>). A scope that does not say so is a judgement's or an apply's.
        /// </summary>
        internal static bool ForItself => ContractClock.BlockHeight == null && Live is not { _forItself: false };

        /// <summary>
        /// Whether a block is being judged or applied on this flow, or what must read as they do (<see cref="Suspend"/>): a transaction
        /// at admission below Globals.StoredReadBudgetHeight too. Not at admission from there, nor in a read of this node's own.
        /// </summary>
        internal static bool InBlock => ContractClock.BlockHeight != null || Live is { _height: null };

        /// <summary>
        /// No read budget on this flow until disposed, whatever is open around it: a block is judged and applied so on every node (each
        /// transaction's judgment opens a scope of its own), and a transaction below the rule's height reads as it always did.
        /// <paramref name="forItself"/>: <see cref="ForItself"/>, for one that is no judgement's.
        /// </summary>
        public static IDisposable Suspend(bool forItself = false) => Open(null, forItself);

        /// <summary>
        /// Gives every contract read on this flow a budget of its own until disposed, judged for the block at <paramref name="height"/>.
        /// <paramref name="forItself"/>: <see cref="ForItself"/>, for one that is no judgement's.
        /// </summary>
        public static ContractReadScope Begin(long height, bool forItself = false) => Open(height, forItself);

        private static ContractReadScope Open(long? height, bool forItself)
        {
            var scope = new ContractReadScope(Live, height, forItself);
            Current.Value = scope;
            return scope;
        }

        /// <summary>
        /// A budget for the read about to start, when a scope is open and no budget counts the read already (the
        /// contract-body rules count theirs together); null otherwise, and the read runs as it always did. Once a read
        /// was stopped the transaction is refused, so no later read of its judgment runs.
        /// </summary>
        internal static ContractReadBudget? BudgetForRead()
        {
            var scope = Live;
            if (scope?._height == null || ContractReadBudget.Active != null) return null;
            if (scope.Stopped is { } why) throw new ContractReadLimitException(why);
            return ContractReadBudget.Begin();
        }

        /// <summary>A read within a budget from <see cref="BudgetForRead"/> was stopped by a limit: noted, and the exception to throw.</summary>
        internal static ContractReadLimitException Note(string why)
        {
            Live?.Record(why);
            return new ContractReadLimitException(why);
        }

        private void Record(string why) => Stopped ??= why;

        public void Dispose()
        {
            _disposed = true;
            Current.Value = _outer;
            if (Interlocked.Exchange(ref _ofABlock, 0) == 1) Interlocked.Decrement(ref _blocks);
        }
    }

    /// <summary>Reading a transaction's contract bodies would cost more than <see cref="ContractReadBudget"/> allows.</summary>
    public sealed class ContractReadLimitException : Exception
    {
        public ContractReadLimitException(string message) : base(message) { }
    }
}
