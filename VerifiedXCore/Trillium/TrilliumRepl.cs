using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Trillium.CodeAnalysis;
using Trillium.Symbols;
using Trillium.Syntax;

namespace VerifiedXCore.Trillium
{
	internal sealed class TrilliumRepl : Repl
	{
		private static bool _loadingSubmission;
		private static readonly Compilation emptyCompilation = Compilation.CreateScript(null);

		private Compilation _previous;
		/// <summary>The compile work of the submissions <see cref="_previous"/> holds (counted only within a ContractReadBudget).</summary>
		private long _compiledWork;
		/// <summary>What that leaves out of compiling them (LedgerIntegrityRules.CodeMeasure): their nodes and names, the names they declare, and how many they are.</summary>
		private (long Unmeasured, long Names, long Declared, int Submissions) _compiledRest;
		/// <summary>How much the body's own built-ins work text over (CodeMeasure.TextWeight): its functions, which later submissions call, can.</summary>
		private int _bodyTextWeight;
		/// <summary>Whether the body declares a function by the name of the built-in getProperties: the node's getProperties(X) then runs that.</summary>
		private bool _ownGetProperties;
		private bool _showTree;
		private bool _showProgram;
		private readonly Dictionary<VariableSymbol, object> _variables = new Dictionary<VariableSymbol, object>();

		/// <summary>
		/// The table the language's send() writes (global::Trillium.ReadConstants.ReadConstants.SCReadData), as the process
		/// started with it. It is static and is never emptied, and send() throws on a key already in it, so code that sends
		/// kept every text it sent until the node restarted, and read differently on a node that had run it before.
		/// </summary>
		private static readonly Dictionary<string, string[]> ProcessSendTable = global::Trillium.ReadConstants.ReadConstants.SCReadData;

		/// <summary>Held around every run of code that calls send(): the table is one field for the whole process.</summary>
		private static readonly object SendTableLock = new object();

		/// <summary>Whether a submission of this session calls send(), which a later one can reach through a function.</summary>
		private bool _callsSend;

		/// <summary>The texts this session's code sent, where they are kept for the session only (<see cref="SendsKeptForTheRead"/>).</summary>
		private Dictionary<string, string[]>? _ownSends;

		/// <summary>Whether this session's sends are kept for the session only, decided at its first run of code that sends.</summary>
		private bool? _sendsKept;

		/// <summary>
		/// Whether what send() writes is kept for this one read and dropped with it: from Globals.ContractSendsPerReadHeight,
		/// judged at the block being validated or applied, and outside a block (admission, a key ceremony, the API, the
		/// wallet) at the next block's height, the one a transaction admitted now is judged at. Every read then starts with
		/// an empty table, as on a node that has just started. Below it every read writes the process's table, as before:
		/// a read outside a block left keys there that a later block's read on the same node meets.
		/// </summary>
		internal static bool SendsKeptForTheRead(long? blockHeight) =>
			(blockHeight ?? (Globals.LastBlock?.Height ?? -1) + 1) >= Globals.ContractSendsPerReadHeight;

		/// <summary>
		/// Held around a run of code that calls send(): takes <see cref="SendTableLock"/>, points the language's table at this
		/// session's own when its sends are kept for the read, and points it back at the process's table when the run ends.
		/// </summary>
		private sealed class SendTableHold : IDisposable
		{
			public SendTableHold(TrilliumRepl session)
			{
				Monitor.Enter(SendTableLock);
				try
				{
					session._sendsKept ??= SendsKeptForTheRead(VerifiedXCore.Services.ContractClock.BlockHeight); // one table for the whole read
					if (session._sendsKept == true)
						global::Trillium.ReadConstants.ReadConstants.SCReadData = session._ownSends ??= new Dictionary<string, string[]>();
				}
				catch
				{
					Dispose(); // never left holding the lock or another session's table
					throw;
				}
			}

			public void Dispose()
			{
				global::Trillium.ReadConstants.ReadConstants.SCReadData = ProcessSendTable;
				Monitor.Exit(SendTableLock);
			}
		}

		private static bool CallsSend(SyntaxNode root)
		{
			var pending = new Stack<SyntaxNode>();
			pending.Push(root);
			while (pending.Count > 0)
			{
				var node = pending.Pop();
				if (node is CallExpressionSyntax call && call.Identifier.Text == "send") // the language binds its built-ins by name
					return true;
				foreach (var child in node.GetChildren())
					pending.Push(child);
			}
			return false;
		}
        private static string MainFolder = Globals.IsTestNet != true ? "RBX" : "RBXTest";
        public TrilliumRepl()
		{
			//LoadSubmissions();
		}

		protected override void RenderLine(string line)
		{
			var tokens = SyntaxTree.ParseTokens(line);
			foreach (var token in tokens)
			{
				var isKeyword = token.Kind.ToString().EndsWith("Keyword");
				var isIdentifier = token.Kind == SyntaxKind.IdentifierToken;
				var isNumber = token.Kind == SyntaxKind.NumberToken;
				var isString = token.Kind == SyntaxKind.StringToken;

				if (isKeyword)
					Console.ForegroundColor = ConsoleColor.Blue;
				else if (isIdentifier)
					Console.ForegroundColor = ConsoleColor.DarkYellow;
				else if (isNumber)
					Console.ForegroundColor = ConsoleColor.Cyan;
				else if (isString)
					Console.ForegroundColor = ConsoleColor.Magenta;
				else
					Console.ForegroundColor = ConsoleColor.DarkGray;

				Console.Write(token.Text);

				Console.ResetColor();
			}
		}

		[MetaCommand("cls", "Clears the screen")]
		private void EvaluateCls()
		{
			Console.Clear();
		}

		[MetaCommand("reset", "Clears all previous submissions")]
		private void EvaluateReset()
		{
			_previous = null;
			_compiledWork = 0;
			_compiledRest = default;
			_variables.Clear();
			_callsSend = false;
			_ownSends = null;
			_sendsKept = null;
			ClearSubmissions();
		}

		[MetaCommand("showTree", "Shows the parse tree")]
		private void EvaluateShowTree()
		{
			_showTree = !_showTree;
			Console.WriteLine(_showTree ? "Showing parse trees." : "Not showing parse trees.");
		}

		[MetaCommand("showProgram", "Shows the bound tree")]
		private void EvaluateShowProgram()
		{
			_showProgram = !_showProgram;
			Console.WriteLine(_showProgram ? "Showing bound tree." : "Not showing bound tree.");
		}
		[MetaCommand("load", "Loads a script file")]
		private void EvaluateLoad(string path)
		{
			path = Path.GetFullPath(path);

			if (!File.Exists(path))
			{
				Console.ForegroundColor = ConsoleColor.Red;
				Console.WriteLine($"error: file does not exist '{path}'");
				Console.ResetColor();
				return;
			}

			var text = File.ReadAllText(path);
			EvaluateSubmission(text);
		}

		[MetaCommand("dump", "Shows bound tree of a given function")]
		private void EvaluateDump(string functionName)
		{
			var compilation = _previous ?? emptyCompilation;
			var symbol = compilation.GetSymbols().OfType<FunctionSymbol>().SingleOrDefault(f => f.Name == functionName);
			if (symbol == null)
			{
				Console.ForegroundColor = ConsoleColor.Red;
				Console.WriteLine($"error: function '{functionName}' does not exist");
				Console.ResetColor();
				return;
			}

			compilation.EmitTree(symbol, Console.Out);
		}

		[MetaCommand("ls", "Lists all symbols")]
		private void EvaluateLs()
		{
			var compilation = _previous ?? emptyCompilation;
			var symbols = compilation.GetSymbols().OrderBy(s => s.Kind).ThenBy(s => s.Name);
			foreach (var symbol in symbols)
			{
				symbol.WriteTo(Console.Out);
				Console.WriteLine();
			}
		}

		[MetaCommand("exit", "Exits the Program")]
		private void EvaluateExit()
		{
			Console.WriteLine("Trillium Exiting");
			//Environment.Exit(0);
		}
		protected override bool IsCompleteSubmission(string text)
		{
			if (string.IsNullOrEmpty(text))
				return true;

			var lastTwoLinesAreBlank = text.Split(Environment.NewLine)
										   .Reverse()
										   .TakeWhile(s => string.IsNullOrEmpty(s))
										   .Take(2)
										   .Count() == 2;
			if (lastTwoLinesAreBlank)
				return true;

			var syntaxTree = SyntaxTree.Parse(text);

			// Use Members because we need to exclude the EndOfFileToken.
			if (syntaxTree.Root.Members.Last().GetLastToken().IsMissing)
				return false;

			return true;
		}

		/// <summary>
		/// The contract code this reads, as its body holds it. A block writes its clock in front of what is run first, and what is run
		/// after it is a line: neither says whether the code is within the limits of a body (LedgerIntegrityRules.ReadText).
		/// </summary>
		internal string? ContractCode { get; init; }

		private int _runs;

		private long _textWork, _returnedText; // of the runs that finished

		/// <summary>
		/// Whether the code made no more runs, and its runs no more text and handed back no more, than a judged read may
		/// (<see cref="ContractReadBudget"/>), whether or not a budget counted them. What the code took of this node's memory then has a bound
		/// (LedgerIntegrityRules.RunFaultIsThisNodes).
		/// </summary>
		internal bool WithinAJudgedRead => _runs <= ContractReadBudget.MaxRuns && _textWork <= ContractRunLimits.Contract.MaxTextWork && _returnedText / 4 <= ContractReadBudget.MaxUnits;

		/// <summary>
		/// The first lack of memory met while code runs on this thread, also one a built-in caught (LedgerIntegrityRules.CatchingBuiltins:
		/// the code then runs on to another answer than on a node that has the memory). Null outside a run.
		/// </summary>
		[ThreadStatic] private static OutOfMemoryException? _lackedMemory;

		[ThreadStatic] private static bool _running;

		/// <summary>Told of every exception as it is thrown, before anything catches it (NodeStateFaultException.Watch).</summary>
		internal static void NoteLackOfMemory(OutOfMemoryException ex)
		{
			if (_running) _lackedMemory ??= ex;
		}

		/// <summary>Tests only: runs as contract code is about to be run and the run is counted, with the text of the run.</summary>
		internal static Action<string>? RunForTests;

		protected override EvaluationResult? EvaluateSubmission(string text)
		{
			// NEW-29: every contract the node runs is parsed with the language's loop/recursion ban on. It was off (the
			// parameter defaults to false), so a body with `while true` ran forever and one that called itself overflowed
			// the stack and killed the node - reachable from one signed mint, which VX-02 decompiles at admission. The ban
			// refuses while/for loops and call-graph cycles at parse time, so such a body never runs; to every reader it
			// is an undecompilable body. No mainnet or testnet contract body uses a loop or recursion.
			// Not covered by the ban: do-while (refused in new bodies by LedgerIntegrityRules.ContractBodyAllowed).
			var syntaxTree = VerifiedXCore.Services.LedgerIntegrityRules.ReadText(text, packed: false, () => SyntaxTree.Parse(text, preventLoopsAndRecursion: true), of: ContractCode);
			var compilation = Compilation.CreateScript(_previous, syntaxTree);

			if (_showTree)
				syntaxTree.Root.WriteTo(Console.Out);

			if (_showProgram)
				compilation.EmitTree(Console.Out);

			// Every run within the contract limits (steps, string length, text worked through): a body that builds a huge
			// string without a loop or a call stops here, on every node at the same point.
			// Within the contract-body rules every run of the read is counted together: this run compiles every earlier
			// submission again with its own.
			var budget = ContractReadBudget.Active;
			if (_previous == null) budget?.Reading(syntaxTree.Root);
			var code = default(VerifiedXCore.Services.LedgerIntegrityRules.CodeMeasure);
			var compileWork = budget == null ? 0L : VerifiedXCore.Services.LedgerIntegrityRules.ContractCompileCost(syntaxTree.Root, out code).Work
				+ (_previous == null ? budget.TakeBodyCompileWork() : 0); // the body is the first submission
			// Whether the run can call a built-in that works each character of a text over: itself, or through the body's functions.
			var ownWeight = code.TextWeight;
			if (_previous == null)
			{
				_bodyTextWeight = ownWeight;
				_ownGetProperties = syntaxTree.Root.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Identifier.Text == "getProperties");
			}
			var textWeight = Math.Max(ownWeight, _bodyTextWeight);
			// This run's compile goes through every node and name again, and declares every name again for each submission: 256 characters a unit.
			var rest = (Unmeasured: _compiledRest.Unmeasured + code.Unmeasured, Names: _compiledRest.Names + code.Names, Declared: _compiledRest.Declared + code.Declared, Submissions: _compiledRest.Submissions + 1);
			var uncompiled = rest.Unmeasured + (rest.Names + rest.Declared * rest.Submissions) / 256;
			_callsSend |= CallsSend(syntaxTree.Root);
			EvaluationResult result;
			EvaluationResult Run()
			{
				_runs++;
				VerifiedXCore.Data.NodeStateFaultException.Hook(); // for NoteLackOfMemory
				(_running, _lackedMemory) = (true, null);
				bool WasThisNodes(OutOfMemoryException? lack) => lack != null && VerifiedXCore.Services.LedgerIntegrityRules.RunFaultIsThisNodes(lack, ContractCode ?? text, this, packed: false);
				EvaluationLimits Counted(EvaluationLimits limits) { RunForTests?.Invoke(text); return limits; }
				try
				{
					var ran = compilation.Evaluate(_variables, Counted(ContractRunLimits.For(VerifiedXCore.Services.ContractClock.BlockHeight, budget, _compiledWork + compileWork, uncompiled, textWeight)));
					if (WasThisNodes(_lackedMemory)) throw _lackedMemory!;
					return ran;
				}
				// Code that caught it and then failed, or met a limit, may not have done so with the memory.
				catch (Exception ex) when (!ReferenceEquals(ex, _lackedMemory) && WasThisNodes(_lackedMemory)) { throw _lackedMemory!; }
				finally { (_running, _lackedMemory) = (false, null); }
			}
			try
			{
				using (_callsSend ? new SendTableHold(this) : null)
					result = ForTheOperator ? Run() : ContractOutput.Quietly(Run);
			}
			catch (Exception ex)
			{
				// The node's own getProperties(X) reads no more than the longest text it can name, whatever else the body has; anything else, up to its limit.
				var most = _previous != null && ownWeight > 0 && !_ownGetProperties ? _variables.Values.Select(v => (long)((v as string)?.Length ?? 0)).DefaultIfEmpty().Max() : long.MaxValue;
				budget?.AfterFailedRun(_compiledWork + compileWork, most, textWeight, ex);
				throw;
			}
			budget?.AfterRun(result, textWeight);
			_textWork += result.TextWork;
			_returnedText += ContractReadWork.TextOf(result.Value);

			if (!result.Diagnostics.Any())
			{
				if (result.Value != null)
				{
					if(Globals.ShowTrilliumOutput)
					{
						Console.ForegroundColor = ConsoleColor.White;
						Console.WriteLine(result.Value);
					}

                    Console.ResetColor();
				}
				_previous = compilation;
				_compiledWork += compileWork;
				_compiledRest = rest;

				//SaveSubmission(text);
			}
			else
			{
				if(Globals.ShowTrilliumDiagnosticBag)
					Console.Out.WriteDiagnostics(result.Diagnostics);
			}

			return result;
		}

		private static string GetSubmissionsDirectory()
		{
			var trilliumLocation = Globals.IsTestNet != true ? "Trillium" : "TrilliumTestNet";

			string path = GetPathUtility.GetTrilliumPath();
            
			return path;
		}

		private void LoadSubmissions()
		{
			var submissionsDirectory = GetSubmissionsDirectory();
			if (!Directory.Exists(submissionsDirectory))
				return;

			var files = Directory.GetFiles(submissionsDirectory).OrderBy(f => f).ToArray();
			if (files.Length == 0)
				return;

			Console.ForegroundColor = ConsoleColor.DarkGray;
			Console.WriteLine($"Loaded {files.Length} submission(s)");
			Console.ResetColor();

			_loadingSubmission = true;

			foreach (var file in files)
			{
				//var text = File.ReadAllText(file);
				//EvaluateSubmission(text);
			}

			_loadingSubmission = false;
		}

		private static void ClearSubmissions()
		{
			var dir = GetSubmissionsDirectory();
			if (Directory.Exists(dir))
				try
				{
					Directory.Delete(dir, recursive: true);
				}
				catch { }
		}

		private static void SaveSubmission(string text)
		{
			if (_loadingSubmission)
				return;

			var submissionsDirectory = GetSubmissionsDirectory();
			Directory.CreateDirectory(submissionsDirectory);
			var count = Directory.GetFiles(submissionsDirectory).Length;
			var name = $"submission{count:0000}";
			var fileName = Path.Combine(submissionsDirectory, name);
			File.WriteAllText(fileName, text);
		}
	}
}
