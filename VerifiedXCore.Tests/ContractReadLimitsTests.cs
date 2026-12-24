using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The contract-body rules read every body a transaction carries before admission, and the work of that read is
    /// bounded as a whole, not only run by run: the syntax depth and compile work of each body (one with a syntax error
    /// included), the work calls make the evaluator lay out (the clock calls a block answers with code included), no
    /// validateSig(), and the runs, compile work, steps and text of every read of the transaction together
    /// (ContractReadBudget). At admission at every height; in a block from ContractReadLimitsHeight.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ContractReadLimitsTests : IDisposable
    {
        private const string Uid = "6c6c6c6c6c6c6c6c6c6c6c6c6c6c6c6c:1790900004";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorReadHeight = Globals.ContractReadLimitsHeight;
        private readonly long _priorPathAuditHeight = Globals.PathAuditRulesHeight;
        private readonly long _priorRunLimitsHeight = Globals.ContractRunLimitsHeight;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();

        public ContractReadLimitsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"readlimits_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 1000 };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 100M, Nonce = 0 });
        }

        public void Dispose()
        {
            Globals.ContractReadLimitsHeight = _priorReadHeight;
            Globals.PathAuditRulesHeight = _priorPathAuditHeight;
            Globals.ContractRunLimitsHeight = _priorRunLimitsHeight;
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        // ── Bodies ──────────────────────────────────────────────────────────────────────────────────────────────

        private string Plain() => VbtcTestContracts.BuildContractData(Uid, _owner.Address, null, name: "Plain");
        private static string Source(string body) => NEW29_ContractCodeTests.Source(body).Replace("\r\n", "\n");
        private static string Pack(string source) => NEW29_ContractCodeTests.Body(source);
        private string With(string code) => NEW29_ContractCodeTests.WithCode(Plain(), code);

        /// <summary>The plain body, with GetNFTId() (run by every read) first running <paramref name="statement"/>.</summary>
        private string IdRuns(string statement, string declarations) =>
            Pack(Source(Plain()).Replace("   return SmartContractUID\n", "   " + statement + "\n   return SmartContractUID\n") + "\n" + declarations);

        private static string Letters(int i) { var s = ""; do { s = (char)('a' + i % 26) + s; i /= 26; } while (i > 0); return s; }

        /// <summary>
        /// Parentheses each holding an operator chain: the parser's nesting count sees one chain and the parentheses open
        /// around it, so the tree is thousands of levels deep while no part of it is nested past the parser's limit.
        /// </summary>
        private static string DeepInParentheses()
        {
            const int Levels = 80;
            var expression = "1";
            for (var level = 0; level < Levels; level++) // the innermost first: it sits deepest, so its chain is shortest
                expression = "(" + expression + string.Concat(Enumerable.Repeat(" + 1", 245 - 3 * (Levels - level))) + ")";
            return "var deep = " + expression;
        }

        /// <summary>Sixty functions, never called, each assigning a chain of <paramref name="length"/> assignments.</summary>
        private static string ChainedAssignments(int length) => string.Concat(Enumerable.Range(0, 60).Select(f =>
            "function Chain" + Letters(f) + "() : int {\n var q = 0\n q = " + string.Concat(Enumerable.Repeat("q = ", length)) + "1\n return q\n}\n"));

        private string RoyaltyBody() => VbtcTestContracts.BuildContractData(Uid, _owner.Address, new List<SmartContractFeatures>
        {
            new SmartContractFeatures { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = _owner.Address }) },
        }, name: "Royalty");

        /// <summary>A royalty contract whose feature list doubles itself <paramref name="doublings"/> times: one read per entry.</summary>
        private string DoubledFeatures(int doublings)
        {
            var source = Source(RoyaltyBody());
            var at = source.IndexOf("let Features = ", StringComparison.Ordinal);
            var end = source.IndexOf('\n', at);
            var doubled = "var Features = \"1\"\n" + string.Concat(Enumerable.Repeat("Features = Features + \":\" + Features\n", doublings));
            return Pack(source.Substring(0, at) + doubled + source.Substring(end + 1));
        }

        /// <summary>The node's own largest kind of contract: a royalty, 25 evolving states that evolve at dates, 25 assets.</summary>
        private string LargestOwnContract()
        {
            var evolve = Enumerable.Range(1, 25).Select(i => new EvolvingFeature
            {
                EvolutionState = i, Name = "state" + i, Description = "state " + i + " of a long evolving collectible",
                IsDynamic = true, EvolveDate = new DateTime(2025, 1, 1).AddDays(i),
                Properties = new Dictionary<string, string> { ["color"] = "blue" + i, ["power"] = (i * 10).ToString() },
                SmartContractAsset = new SmartContractAsset { Name = "asset" + i + ".png", Location = "", AssetAuthorName = "artist", FileSize = 1000 + i, Extension = ".png" },
            }).ToList();
            var assets = Enumerable.Range(1, 25).Select(i => new MultiAssetFeature { AssetId = Guid.NewGuid(), AssetAuthorName = "artist", FileName = "extra" + i + ".png", Location = "Asset Folder", Extension = ".png", FileSize = 2000 + i }).ToList();
            return VbtcTestContracts.BuildContractData(Uid, _owner.Address, new List<SmartContractFeatures>
            {
                new SmartContractFeatures { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = _owner.Address }) },
                new SmartContractFeatures { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(evolve) },
                new SmartContractFeatures { FeatureName = FeatureName.MultiAsset, FeatureFeatures = JArray.FromObject(assets) },
            }, name: "Largest", description: new string('d', 500));
        }

        // ── Transactions ────────────────────────────────────────────────────────────────────────────────────────

        private Transaction Mint(params string[] bodies)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.NFT_MINT,
                Data = JsonConvert.SerializeObject(bodies.Select(b => new { Function = "Mint()", ContractUID = Uid, Data = b }).ToArray()),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        /// <summary>
        /// Mempool admission, on a thread with a large stack and a time limit: without the limits some of these bodies are
        /// read for minutes or walked by recursion thousands of levels deep, and the test fails rather than the test host.
        /// </summary>
        private static (bool Ok, string Why) Admit(Transaction tx, int seconds = 60)
        {
            (bool, string) result = (true, "did not finish");
            var thread = new Thread(() => result = TransactionValidatorService.VerifyTX(tx).GetAwaiter().GetResult(), 256 * 1024 * 1024) { IsBackground = true };
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(seconds)), $"admission did not finish within {seconds} s");
            return result;
        }

        private static string? InBlock(Transaction tx, long height)
        {
            using (ContractClock.ForBlock(TimeUtil.GetTime(), height))
                return LedgerIntegrityRules.ContractBodyAllowed(tx, height, inBlock: true);
        }

        // ── A body with a syntax error is still compiled ────────────────────────────────────────────────────────

        [Fact]
        public void A_body_nested_deep_in_parentheses_is_refused_though_it_ends_in_a_syntax_error()
        {
            var body = With(DeepInParentheses() + "\n)");
            var tree = LedgerIntegrityRules.ParseContractBody(Source(body));
            Assert.NotEmpty(tree.Diagnostics); // it never runs ...
            Assert.DoesNotContain(tree.Diagnostics, d => d.Message == global::Trillium.Syntax.SyntaxTree.NestingTooDeepMessage); // ... and no part is nested past the parser's limit
            Assert.True(LedgerIntegrityRules.ContractCompileCost(tree.Root).Depth > 5_000); // but the compiler would walk thousands of levels

            var (ok, why) = Admit(Mint(body));
            Assert.False(ok);
            Assert.Equal("Contract code is nested too deeply.", why);
        }

        [Fact]
        public void A_shallow_body_with_a_syntax_error_is_not_refused_by_the_read_limits()
        {
            var broken = Mint(With("var unfinished = (1 + 2 + 3\n"));
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(broken));
            var (_, why) = Admit(broken);
            Assert.DoesNotContain("Contract code", why);
        }

        // ── Compile work ────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void Chained_assignments_whose_compile_grows_with_the_square_of_their_length_are_refused()
        {
            var body = With(ChainedAssignments(50));
            Assert.True(Source(body).Length < 20_000);
            Assert.True(LedgerIntegrityRules.ContractCompileCost(LedgerIntegrityRules.ParseContractBody(Source(body)).Root).Work > LedgerIntegrityRules.MaxContractCompileWork);

            var (ok, why) = Admit(Mint(body));
            Assert.False(ok);
            Assert.Equal("Contract code costs more to compile than a contract may.", why);

            // Short chains compile in a few units each: a body with them is read as before.
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(With(ChainedAssignments(3)))));
        }

        [Fact]
        public void A_function_whose_return_check_grows_with_the_square_of_its_statements_is_refused()
        {
            // The check that every path returns removes the unreachable blocks one at a time, searching them all again
            // after each: here a thousand conditions and fifteen hundred returns, never called.
            var function = "function Returns(b : bool) : bool {\n" + string.Concat(Enumerable.Repeat(" if b { }\n", 1_000))
                + string.Concat(Enumerable.Repeat(" return true\n", 1_500)) + "}\n";
            var body = With(function);
            Assert.True(Source(body).Length < 40_000);

            var (ok, why) = Admit(Mint(body));
            Assert.False(ok);
            Assert.Equal("Contract code costs more to compile than a contract may.", why);

            // A function with a few conditions and returns is read as before.
            var few = "function Returns(b : bool) : bool {\n" + string.Concat(Enumerable.Repeat(" if b { }\n", 20)) + " if b { return false }\n return true\n}\n";
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(With(few))));
        }

        // ── The whole read: runs, compile work, steps and text together ───────────────────────────────────────

        [Fact]
        public void A_feature_list_that_makes_hundreds_of_runs_is_refused_early()
        {
            var body = DoubledFeatures(9); // 512 entries, each one more run that compiles every earlier run again
            Assert.True(Mint(body).Data.Length < 4_000);

            var started = DateTime.UtcNow;
            var (ok, why) = Admit(Mint(body));
            Assert.False(ok);
            Assert.StartsWith("Contract code costs more to run than a contract may: Reading the code ", why); // compiles too much, or runs too often
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20));

            // A short list is read as before.
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(DoubledFeatures(2))));
        }

        [Fact]
        public void Steps_are_counted_across_every_run_of_a_read()
        {
            // A royalty contract naming its royalty eight times, whose NftMain() first runs about 120,000 steps: under
            // one run's limit of a million, over it in the ten runs a read makes of NftMain().
            var leaf = "function Leaf() : int {\n var a = 0\n" + string.Concat(Enumerable.Repeat(" a = a + 1\n", 1_000)) + " return a\n}\n";
            var heavy = "function Heavy() : int { return " + string.Join(" + ", Enumerable.Repeat("Leaf()", 24)) + " }\n";
            var source = Source(RoyaltyBody());
            Assert.Contains("let Features = \"1\"\n", source);
            source = source
                .Replace("let Features = \"1\"\n", "let Features = \"1:1:1:1:1:1:1:1\"\n")
                .Replace("function NftMain(data : string) : string\n{\n", "function NftMain(data : string) : string\n{\n  var heavy = Heavy()\n");
            var body = Pack(source + "\n" + leaf + heavy);

            // Each run alone is within the run limits.
            using (ContractReadScope.Suspend()) Assert.Equal(8, SmartContractMain.GenerateSmartContractInMemory(body).Features.Count);

            var (ok, why) = Admit(Mint(body));
            Assert.False(ok);
            Assert.StartsWith("Contract code costs more to run than a contract may: Code runs more than", why);
            Assert.EndsWith("steps.", why);

            // Light enough, the same contract is read as before.
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(Pack(source.Replace("  var heavy = Heavy()\n", "") + "\n" + leaf + heavy))));
        }

        [Fact]
        public void Every_body_of_a_transaction_counts_against_one_budget()
        {
            var vault = VbtcTestContracts.VaultContractData(Uid, _owner.Address, "bc1qreadlimits");
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(vault)));
            // A vault's read makes 41 runs: seven copies of it in one transaction make more than the budget allows.
            Assert.Equal($"Contract code costs more to run than a contract may: Reading the code takes more than {ContractReadBudget.MaxRuns} runs.",
                LedgerIntegrityRules.ContractBodyAllowed(Mint(Enumerable.Repeat(vault, 7).ToArray())));
        }

        // ── Work the evaluator's steps do not count ─────────────────────────────────────────────────────────────

        [Fact]
        public void A_function_full_of_unreachable_code_called_over_and_over_is_refused()
        {
            // Each call lays out every statement of Fat(), the 1,000 branches after its return included. (Fat() returns no
            // value, so the compiler's return check, counted on its own, does not come into it.)
            var fat = "function Fat() {\n return\n" + string.Concat(Enumerable.Range(0, 1_000).Select(i => " if 1 == " + i + " { print(\"" + i + "\") }\n")) + "}\n";
            var fan = "function Ten() {\n" + string.Concat(Enumerable.Repeat(" Fat()\n", 10)) + "}\n"
                + "function Hundred() {\n" + string.Concat(Enumerable.Repeat(" Ten()\n", 10)) + "}\n"
                + "function Thousand() {\n" + string.Concat(Enumerable.Repeat(" Hundred()\n", 10)) + "}\n";
            var body = IdRuns("Thousand()", fat + fan);

            // Each run alone is within the run limits: the branches never run.
            using (ContractReadScope.Suspend()) Assert.Equal(Uid, SmartContractMain.GenerateSmartContractInMemory(body).SmartContractUID);

            var (ok, why) = Admit(Mint(body));
            Assert.False(ok);
            Assert.Equal("Contract code calls more code than a contract may.", why);

            // The same function called a few times is read as before.
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(IdRuns("Fat()\n   Fat()", fat))));
        }

        /// <summary>
        /// At admission the clock is the built-in; in a block (the producer's check included) a body that reads it runs
        /// behind a dateProc of its own with a branch for every date it names. Admission counts the clock calls as a block
        /// runs them, so a body cheap to admit is not dear to every producer.
        /// </summary>
        [Fact]
        public void Clock_calls_are_counted_as_a_block_runs_them()
        {
            var clock = "function Clock() : bool {\n var r = false\n"
                + string.Concat(Enumerable.Range(0, 400).Select(i => " r = dateProc(\"" + (600_000_000_000_000_000L + i) + "\")\n")) + " return r\n}\n"
                + "function Ten() : bool {\n var a = false\n" + string.Concat(Enumerable.Repeat(" a = Clock()\n", 10)) + " return a\n}\n";
            var body = IdRuns("var clock = Ten()", clock);
            var mint = Mint(body);

            var (ok, why) = Admit(mint);
            Assert.False(ok);
            Assert.Equal("Contract code calls more code than a contract may.", why);

            Globals.ContractReadLimitsHeight = 2_000;
            Assert.Null(InBlock(mint, 1_999));
            Assert.Equal("Contract code calls more code than a contract may.", InBlock(mint, 2_000));

            // A body naming a few dates, as the node's evolving contracts do, is read as before.
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(IdRuns("var clock = dateProc(\"600000000000000000\")", ""))));
        }

        /// <summary>A royalty contract naming its royalty eight times (23 runs a read), with <paramref name="functions"/> functions, never called, each asking about its own date.</summary>
        private string Dated(int functions, bool past)
        {
            var first = past ? 600_000_000_000_000_000L : DateTime.UtcNow.AddYears(50).Ticks;
            var dated = string.Concat(Enumerable.Range(0, functions).Select(i =>
                "function Dated" + Letters(i) + "() : bool { return dateProc(\"" + (first + i) + "\") }\n"));
            return Pack(Source(RoyaltyBody()).Replace("let Features = \"1\"\n", "let Features = \"1:1:1:1:1:1:1:1\"\n") + "\n" + dated);
        }

        /// <summary>
        /// A block compiles the code behind a clock function with a branch for every past date it names, on every run.
        /// Admission counts the body as the next block will compile it, so what it admits a block can include, and it
        /// refuses nothing a block would include: the two agree on every size.
        /// </summary>
        [Fact]
        public void Admission_and_a_block_agree_on_a_body_that_reads_the_clock()
        {
            // From the next block (the tip is 1,000): the block's clock function, the run limits and the read limits.
            Globals.ContractReadLimitsHeight = 1_001;
            Globals.PathAuditRulesHeight = 1_001;
            Globals.ContractRunLimitsHeight = 1_001;
            var verdicts = new List<string?>();
            foreach (var (functions, past) in new[] { (100, true), (200, true), (400, true), (800, true), (1_700, true), (1_700, false) })
            {
                var mint = Mint(Dated(functions, past));
                var admitted = LedgerIntegrityRules.ContractBodyAllowed(mint, 1_001);
                Assert.Equal(admitted, InBlock(mint, 1_001));
                verdicts.Add(admitted);
            }
            Assert.Null(verdicts[0]);                  // a few hundred past dates: admitted, and mined
            Assert.NotNull(verdicts[4]);               // thousands: refused by both
            Assert.Null(verdicts[5]);                  // as many future dates: no branch in the clock function yet
            Assert.Contains(verdicts, v => v != null && v.Contains("compile", StringComparison.Ordinal));

            // Mempool admission refuses the large one too.
            var (ok, why) = Admit(Mint(Dated(1_700, past: true)));
            Assert.False(ok);
            Assert.Equal(verdicts[4], why);
        }

        /// <summary>getMethods() writes out and sorts every function of the code on each call, for a few steps.</summary>
        [Fact]
        public void A_body_that_lists_its_functions_over_and_over_is_refused()
        {
            var many = string.Concat(Enumerable.Range(0, 300).Select(i => "function Listed" + Letters(i) + "() : int { return " + i + " }\n"));
            var list = "function List() : string { return getMethods() }\n"
                + "function Ten() : string { return " + string.Join(" + ", Enumerable.Repeat("List()", 10)) + " }\n"
                + "function Hundred() : string { return " + string.Join(" + ", Enumerable.Repeat("Ten()", 10)) + " }\n";
            var body = IdRuns("var listed = Hundred()", many + list);

            var (ok, why) = Admit(Mint(body));
            Assert.False(ok);
            Assert.Equal("Contract code calls more code than a contract may.", why);

            // Listing them once is read as before.
            Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(IdRuns("var listed = List()", many + "function List() : string { return getMethods() }\n"))));
        }

        [Fact]
        public void A_body_that_calls_validateSig_is_refused()
        {
            // The key part is decoded before anything is checked, in time that grows with the square of its length.
            var body = With("var checked = validateSig(\"message\", \"xAddress\", \"c2ln." + new string('2', 2_000) + "\")");
            var (ok, why) = Admit(Mint(body));
            Assert.False(ok);
            Assert.Equal("Contract code may not call validateSig().", why);

            Globals.ContractReadLimitsHeight = 2_000;
            Assert.Null(InBlock(Mint(body), 1_999));
            Assert.Equal("Contract code may not call validateSig().", InBlock(Mint(body), 2_000));
        }

        // ── The gate, and the node's own contracts ──────────────────────────────────────────────────────────────

        [Fact]
        public void In_a_block_the_read_limits_hold_from_their_height_and_not_below()
        {
            Globals.ContractReadLimitsHeight = 2_000;
            var deep = Mint(With(DeepInParentheses() + "\n)"));
            var chained = Mint(With(ChainedAssignments(50)));

            Assert.Null(InBlock(deep, 1_999));
            Assert.Null(InBlock(chained, 1_999));
            Assert.Equal("Contract code is nested too deeply.", InBlock(deep, 2_000));
            Assert.Equal("Contract code costs more to compile than a contract may.", InBlock(chained, 2_000));
        }

        [Fact]
        public void The_nodes_own_contracts_are_read_within_the_limits()
        {
            Globals.ContractReadLimitsHeight = 2_000;
            var bodies = new[]
            {
                Plain(),
                VbtcTestContracts.VaultContractData(Uid, _owner.Address, "bc1qreadlimits"),
                VbtcTestContracts.TokenContractData(Uid, _owner.Address, 1_000_000),
                RoyaltyBody(),
                LargestOwnContract(),
            };
            foreach (var body in bodies)
            {
                Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(Mint(body)));
                Assert.Null(InBlock(Mint(body), 2_000));
            }

            // The largest leaves room under every limit.
            var largest = bodies[^1];
            var tree = LedgerIntegrityRules.ParseContractBody(Source(largest));
            Assert.True(Source(largest).Contains("dateProc", StringComparison.Ordinal));
            var (depth, compileWork) = LedgerIntegrityRules.ContractCompileCost(tree.Root);
            var (_, callWork) = LedgerIntegrityRules.ContractCallWork(tree.Root);
            Assert.True(depth * 10 < LedgerIntegrityRules.MaxContractSyntaxDepth, $"depth {depth}");
            Assert.True(compileWork * 5 < LedgerIntegrityRules.MaxContractCompileWork, $"compile {compileWork}");
            Assert.True(callWork * 50 < LedgerIntegrityRules.MaxContractCallWork, $"call work {callWork}");
            using var budget = ContractReadBudget.Begin();
            budget.CallWorkPerRun = callWork;
            SmartContractMain.GenerateSmartContractInMemory(largest);
            var spent = budget.Spent;
            Assert.True(spent.Runs * 2 < ContractReadBudget.MaxRuns, $"runs {spent.Runs}");
            Assert.True(spent.CompileWork * 10 < ContractReadBudget.MaxCompileWork * 7, $"compile {spent.CompileWork}");
            Assert.True(spent.CallWork * 4 < ContractReadBudget.MaxCallWork, $"call work {spent.CallWork}");
            Assert.True(spent.Steps * 100 < ContractRunLimits.Contract.MaxSteps, $"steps {spent.Steps}");
        }
    }
}
