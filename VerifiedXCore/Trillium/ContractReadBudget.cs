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
    /// Only the rules' own reads are counted (the scope <see cref="Begin"/> opens): every other reader of a body reads
    /// one these rules have passed.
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

        /// <summary>Counts every contract run on this flow until disposed.</summary>
        public static ContractReadBudget Begin()
        {
            var budget = new ContractReadBudget(Current.Value);
            Current.Value = budget;
            return budget;
        }

        /// <summary>The budget counting runs on this flow; null outside the contract-body rules.</summary>
        internal static ContractReadBudget? Active => Current.Value;

        /// <summary>What the read has spent so far.</summary>
        internal (int Runs, long CompileWork, long CallWork, long Steps, long TextWork) Spent => (_runs, _compileWork, _callWork, _steps, _textWork);

        /// <summary>The call work of each run of the body being read (set by the rules before they read it).</summary>
        internal long CallWorkPerRun { get; set; }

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

        public void Dispose() => Current.Value = _prior;
    }

    /// <summary>Reading a transaction's contract bodies would cost more than <see cref="ContractReadBudget"/> allows.</summary>
    public sealed class ContractReadLimitException : Exception
    {
        public ContractReadLimitException(string message) : base(message) { }
    }
}
