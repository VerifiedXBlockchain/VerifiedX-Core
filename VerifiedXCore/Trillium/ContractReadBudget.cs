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

        private static readonly AsyncLocal<ContractReadBudget?> Current = new();

        private readonly ContractReadBudget? _prior;
        private int _runs;
        private long _compileWork;
        private long _callWork;
        private long _steps;
        private long _textWork;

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

        /// <summary>The call work of each run of the body being read (set by the rules before they read it).</summary>
        internal long CallWorkPerRun { get; set; }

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
        /// Before a run that compiles <paramref name="compileWork"/>: counts the run and its work, and returns the limits
        /// it runs within (<paramref name="run"/>, or less where the read has less left).
        /// </summary>
        internal EvaluationLimits BeforeRun(long compileWork, EvaluationLimits run)
        {
            if (++_runs > MaxRuns)
                throw new ContractReadLimitException($"Reading the code takes more than {MaxRuns} runs.");
            _compileWork = Add(_compileWork, compileWork);
            if (_compileWork > MaxCompileWork)
                throw new ContractReadLimitException($"Reading the code compiles more than {MaxCompileWork} units.");
            _callWork = Add(_callWork, CallWorkPerRun);
            if (_callWork > MaxCallWork)
                throw new ContractReadLimitException($"Reading the code lays out more than {MaxCallWork} units of called code.");
            var steps = Math.Min(run.MaxSteps, ContractRunLimits.Contract.MaxSteps - _steps);
            var text = Math.Min(run.MaxTextWork, ContractRunLimits.Contract.MaxTextWork - _textWork);
            return steps == run.MaxSteps && text == run.MaxTextWork ? run : new EvaluationLimits(steps, run.MaxStringLength, text);
        }

        /// <summary>After a run: what it spent.</summary>
        internal void AfterRun(EvaluationResult result)
        {
            _steps = Add(_steps, result.Steps);
            _textWork = Add(_textWork, result.TextWork);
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
    /// </summary>
    public sealed class ContractReadScope : IDisposable
    {
        private static readonly AsyncLocal<ContractReadScope?> Current = new();

        private readonly ContractReadScope? _outer;

        private readonly long _height;

        private ContractReadScope(ContractReadScope? outer, long height) { _outer = outer; _height = height; }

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
        public static bool IsOpen => Live != null;

        /// <summary>
        /// No scope on this flow until disposed: a judgment below the rule's height reads as it always did, whether or not
        /// its caller (an API request, ContractReadBudgetFilter) opened one.
        /// </summary>
        public static IDisposable Suspend()
        {
            var outer = Live;
            Current.Value = null;
            return new Resume(outer);
        }

        private sealed class Resume : IDisposable
        {
            private readonly ContractReadScope? _outer;
            public Resume(ContractReadScope? outer) => _outer = outer;
            public void Dispose() => Current.Value = _outer;
        }

        /// <summary>Gives every contract read on this flow a budget of its own until disposed, judged for the block at <paramref name="height"/>.</summary>
        public static ContractReadScope Begin(long height)
        {
            var scope = new ContractReadScope(Live, height);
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
            if (scope == null || ContractReadBudget.Active != null) return null;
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
        }
    }

    /// <summary>Reading a transaction's contract bodies would cost more than <see cref="ContractReadBudget"/> allows.</summary>
    public sealed class ContractReadLimitException : Exception
    {
        public ContractReadLimitException(string message) : base(message) { }
    }
}
