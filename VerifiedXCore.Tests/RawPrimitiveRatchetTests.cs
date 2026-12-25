using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The raw primitives that have let a peer's or a caller's input cost a node more than it should, or bypass a rule, have
    /// one bounded version each, in one file. Their raw use in the node is held to <see cref="RawPrimitiveBaseline"/>, a
    /// list that is there to shrink: a file that uses one more time than it does today, or a file that starts using one, fails
    /// here with the bounded version to use instead. A file that uses one less must lower its entry, so a removed use
    /// cannot quietly come back.
    /// An entry is raised only for a use that the bounded version does not fit. There are two kinds:
    /// - A text this node has just written itself, as to copy an object (PrivateRawTxService.TryGetPending).
    /// - A contract's packed text (KeysNamedOnChain, LedgerIntegrityRules): the transaction that carries it bounds it, decoding
    ///   it takes less than the text itself does, and it is unpacked no further than a limit. Refused for its length, a vault's
    ///   key would count as named by no contract, and a node's own lack of memory as a fault of the text.
    /// Regenerate the list after removing uses: set VFX_WRITE_RAW_BASELINE=1 and run this test.
    /// </summary>
    [Trait("Category", "CodeRules")]
    public class RawPrimitiveRatchetTests
    {
        /// <summary>
        /// A raw primitive: calls named <paramref name="Calls"/> ("Receiver.Method", or "*.Method" for any receiver), and
        /// for body reads and async void the syntax they have. Matched on the parsed code, so comments, strings and spacing
        /// do not count or hide a use.
        /// </summary>
        public sealed record Primitive(string Name, string[] Calls, string UseInstead, params string[] Homes);

        /// <summary>Each raw primitive, the bounded version to use, and the files where the bounded version lives.</summary>
        public static readonly Primitive[] Primitives =
        {
            new("json-parse", new[] { "JObject.Parse", "JArray.Parse", "JToken.Parse", "JsonConvert.DeserializeObject" },
                "BoundedJson.Parse for a peer's or a caller's text, ConsensusData for a transaction's Data",
                "Utilities/BoundedJson.cs", "Utilities/ConsensusData.cs"),
            new("base58", new[] { "*.Base58Decode" }, "BoundedDecode.Base58", "Utilities/BoundedDecode.cs", "Utilities/Base58Utility.cs"),
            new("base64", new[] { "Convert.FromBase64String" }, "BoundedDecode.Base64", "Utilities/BoundedDecode.cs"),
            new("hex", new[] { "Convert.FromHexString", "*.HexToByte" }, "BoundedDecode.Hex", "Utilities/BoundedDecode.cs", "Utilities/HexByteUtility.cs"),
            new("bitcoin-address", new[] { "BitcoinAddress.Create" }, "BoundedDecode.BitcoinAddress", "Utilities/BoundedDecode.cs"),
            new("body-read", new[] { "Request.Body" }, "BoundedJsonBodies.ReadBody", "Utilities/BoundedJson.cs"),
            new("log-write", new[] { "File.AppendAllText", "File.AppendAllTextAsync" }, "LogFile.Append", "Utilities/LogFile.cs"),
            new("async-void", new[] { "async void" }, "async Task (an exception in async void ends the process)"),
            new("port-probe", new[] { "PortUtility.IsPortOpen" },
                "await PortUtility.IsPortOpenAsync (the blocking probe holds a thread for up to a second per call)", "Utilities/PortUtility.cs"),
            new("contract-state", new[] { "SmartContractStateTrei.GetSmartContractState" },
                "SmartContractStateTrei.GetSmartContractHeader where the ledger rows are not read (the full read builds every row a vault has)",
                "Models/SmartContractStateTrei.cs"),
            new("mempool-add", new[] { "TransactionData.AddToPool" },
                "TransactionData.SubmitOwnTransaction for a transaction this node made (it reports a refusal and records nothing until the mempool takes it), or read AddToPool's answer",
                "Data/TransactionData.cs"),
            new("loopback-check", new[] { "IPAddress.IsLoopback" },
                "for a route of the operator's, [OperatorRoute] on the action or MapOperatorGet/MapOperatorPost (a connection from this machine is also a web page open on it; the mark checks the Host and the browser's origin too)",
                "Utilities/OperatorRoutes.cs"),
            new("peer-client", new[] { "HttpClientFactory.CreateClient" },
                "NodeHttp.PostForShortReplyAsync for one node's short answer, PeerAsk.AskAsync to ask several (each carries a deadline of its own; a client made here has only the factory's 30 seconds for a request unless its call site sets one)",
                "Utilities/NodeHttp.cs", "Utilities/PeerAsk.cs"),
            new("base-client", new[] { "new Web3", "new RpcClient" },
                "BaseRpc: an authorizing or an advisory read, or BaseRpc.SenderAsync to send (a client made anywhere else reads Base without the provider checks)",
                "Bitcoin/Services/BaseRpc.cs"),
            new("query-text", new[] { "Query.EQ", "Query.Not", "Query.LT", "Query.LTE", "Query.GT", "Query.GTE", "Query.Between", "Query.StartsWith", "Query.Contains", "Query.In", "Query.Any", "Query.And", "Query.Or" },
                "DbQuery, which gives the value as a parameter (LiteDB.Query writes it into the condition's text, and the database compiles and keeps each text it has not seen: slower than the look-up itself, and memory a node never gives back; And and Or join the texts alone, so the parameters of the conditions they join are lost)",
                "Data/DbQuery.cs"),
        };

        /// <summary>The clients of a Base provider: made in BaseRpc only.</summary>
        private static readonly HashSet<string> BaseClientTypes = new(StringComparer.Ordinal) { "Web3", "RpcClient" };

        /// <summary>The last identifier of a type: "Web3" for Nethereum.Web3.Web3.</summary>
        private static string TypeName(TypeSyntax? type) => type switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.Text,
            AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
            SimpleNameSyntax n => n.Identifier.Text,
            NullableTypeSyntax nullable => TypeName(nullable.ElementType),
            _ => "",
        };

        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        /// <summary>The last identifier of an expression: "JsonConvert" for Newtonsoft.Json.JsonConvert.</summary>
        private static string LastName(ExpressionSyntax e) => e switch
        {
            MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
            SimpleNameSyntax n => n.Identifier.Text,
            _ => "",
        };

        private static readonly HashSet<string> VoidCallbackCalls = new(StringComparer.Ordinal) { "ForEach", "For", "Invoke" };
        private static readonly HashSet<string> VoidCallbackTypes = new(StringComparer.Ordinal) { "Timer", "Thread", "TimerCallback", "ThreadStart", "Action" };

        /// <summary>Whether a lambda stands where the code takes only a delegate returning void.</summary>
        private static bool TakesOnlyVoid(AnonymousFunctionExpressionSyntax lambda)
        {
            if (lambda.Parent is AssignmentExpressionSyntax assign && assign.IsKind(SyntaxKind.AddAssignmentExpression) && assign.Right == lambda)
                return true; // an event handler
            if (lambda.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: var owner } })
            {
                if (owner is InvocationExpressionSyntax call)
                {
                    var name = call.Expression is MemberAccessExpressionSyntax m ? m.Name.Identifier.Text : call.Expression is SimpleNameSyntax n ? n.Identifier.Text : "";
                    var receiver = call.Expression is MemberAccessExpressionSyntax mm ? LastName(mm.Expression) : "";
                    return name == "ForEach" || (receiver == "Parallel" && VoidCallbackCalls.Contains(name));
                }
                if (owner is ObjectCreationExpressionSyntax created)
                    return VoidCallbackTypes.Contains(created.Type is QualifiedNameSyntax q ? q.Right.Identifier.Text : created.Type.ToString());
            }
            return false;
        }

        /// <summary>What a node is, as the primitives name it: "Receiver.Method" or "*.Method" for a call, "Request.Body", "async void".</summary>
        private static IEnumerable<string> Names(SyntaxNode node)
        {
            switch (node)
            {
                case InvocationExpressionSyntax call:
                    var (receiver, method) = call.Expression switch
                    {
                        MemberAccessExpressionSyntax m => (LastName(m.Expression), m.Name.Identifier.Text),
                        SimpleNameSyntax n => ("", n.Identifier.Text),
                        _ => ("", ""),
                    };
                    if (method.Length > 0) { yield return $"{receiver}.{method}"; yield return $"*.{method}"; }
                    break;
                case MemberAccessExpressionSyntax access when access.Name.Identifier.Text == "Body" && LastName(access.Expression) == "Request":
                    yield return "Request.Body";
                    break;
                // A client of a Base provider, written with its type or as new(...) where a variable or field of that type is declared.
                case ObjectCreationExpressionSyntax created when BaseClientTypes.Contains(TypeName(created.Type)):
                    yield return "new " + TypeName(created.Type);
                    break;
                case ImplicitObjectCreationExpressionSyntax { Parent: EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } } }
                    when BaseClientTypes.Contains(TypeName(declaration.Type)):
                    yield return "new " + TypeName(declaration.Type);
                    break;
                case MethodDeclarationSyntax declared when declared.Modifiers.Any(SyntaxKind.AsyncKeyword) && declared.ReturnType is PredefinedTypeSyntax { Keyword.Text: "void" }:
                    yield return "async void";
                    break;
                case LocalFunctionStatementSyntax local when local.Modifiers.Any(SyntaxKind.AsyncKeyword) && local.ReturnType is PredefinedTypeSyntax { Keyword.Text: "void" }:
                    yield return "async void";
                    break;
                // An async lambda or anonymous method where only a void delegate is taken is async void by another name:
                // a List.ForEach or Parallel callback, a Timer or Thread callback, an event handler.
                case AnonymousFunctionExpressionSyntax lambda when lambda.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword) && TakesOnlyVoid(lambda):
                    yield return "async void";
                    break;
            }
        }

        private static readonly string[] Net6Symbols =
            { "NET", "NET6_0", "NET6_0_OR_GREATER", "NET5_0_OR_GREATER", "NETCOREAPP", "NETCOREAPP3_1_OR_GREATER", "NETCOREAPP3_0_OR_GREATER",
              "NETCOREAPP2_1_OR_GREATER", "NETCOREAPP2_0_OR_GREATER", "NETCOREAPP1_0_OR_GREATER", "TRACE" };

        /// <summary>The preprocessor symbols of each build of the node.</summary>
        private static readonly string[][] BuildSymbols = { Net6Symbols.Append("DEBUG").ToArray(), Net6Symbols.Append("RELEASE").ToArray() };

        /// <summary>Uses of each primitive in each production file, keyed "path|primitive", homes left out.</summary>
        internal static SortedDictionary<string, int> Count()
        {
            var root = Path.Combine(Root(), "VerifiedXCore");
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var sep = Path.DirectorySeparatorChar;
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains(sep + "bin" + sep) || file.Contains(sep + "obj" + sep)) continue;
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var text = File.ReadAllText(file);
                // As the node is built (net6.0, Debug and Release): code under #if counts as it is compiled.
                var builds = BuildSymbols.Select(symbols => CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(preprocessorSymbols: symbols))
                    .GetRoot().DescendantNodes().SelectMany(Names).ToList()).ToList();
                foreach (var p in Primitives)
                {
                    if (p.Homes.Contains(relative)) continue;
                    var n = builds.Max(names => names.Count(name => p.Calls.Contains(name)));
                    if (n > 0) counts[$"{relative}|{p.Name}"] = n;
                }
            }
            return counts;
        }

        [Fact]
        public void No_file_uses_a_raw_primitive_more_than_the_list_allows()
        {
            var now = Count();
            if (Environment.GetEnvironmentVariable("VFX_WRITE_RAW_BASELINE") == "1")
            {
                var sb = new StringBuilder();
                sb.AppendLine("using System.Collections.Generic;");
                sb.AppendLine();
                sb.AppendLine("namespace VerifiedXCore.Tests");
                sb.AppendLine("{");
                sb.AppendLine("    /// <summary>Raw primitive uses allowed per file (RawPrimitiveRatchetTests). Raised only for the reason given there.</summary>");
                sb.AppendLine("    public static class RawPrimitiveBaseline");
                sb.AppendLine("    {");
                sb.AppendLine("        public static readonly Dictionary<string, int> Allowed = new()");
                sb.AppendLine("        {");
                foreach (var (k, v) in now) sb.AppendLine($"            [\"{k}\"] = {v},");
                sb.AppendLine("        };");
                sb.AppendLine("    }");
                sb.AppendLine("}");
                File.WriteAllText(Path.Combine(Root(), "VerifiedXCore.Tests", "RawPrimitiveBaseline.cs"), sb.ToString());
                return;
            }

            var problems = Problems(now);
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        /// <summary>On its own too: a look-up written with its value in the text costs the node memory for as long as it runs.</summary>
        [Fact]
        public void No_look_up_starts_writing_its_value_into_the_conditions_text()
        {
            var problems = Problems(Count(), "query-text");
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        /// <summary>Where the uses counted differ from the list, for one primitive or for all.</summary>
        private static List<string> Problems(SortedDictionary<string, int> now, string? only = null)
        {
            bool Judged(string key) => only == null || key.EndsWith("|" + only, StringComparison.Ordinal);
            var problems = new List<string>();
            foreach (var (key, n) in now.Where(kv => Judged(kv.Key)))
            {
                var allowed = RawPrimitiveBaseline.Allowed.TryGetValue(key, out var a) ? a : 0;
                if (n > allowed)
                {
                    var p = Primitives.First(x => key.EndsWith("|" + x.Name, StringComparison.Ordinal));
                    problems.Add($"{key}: {n} uses, {allowed} allowed. Use {p.UseInstead}.");
                }
            }
            foreach (var (key, allowed) in RawPrimitiveBaseline.Allowed.Where(kv => Judged(kv.Key)))
            {
                var n = now.TryGetValue(key, out var c) ? c : 0;
                if (n < allowed) problems.Add($"{key}: {n} uses, the list still allows {allowed}. Lower the entry (VFX_WRITE_RAW_BASELINE=1).");
            }
            return problems;
        }

        [Fact]
        public void A_use_is_found_however_it_is_spaced_and_never_in_a_comment_or_a_string()
        {
            var code = "class C { async void A() { var b = Convert.FromBase64String (t); var j = Newtonsoft.Json.JsonConvert.DeserializeObject<int>(t); /* JObject.Parse(x) */ var s = \"JToken.Parse(y)\"; var r = HttpContext.Request.Body; } }";
            var names = CSharpSyntaxTree.ParseText(code).GetRoot().DescendantNodes().SelectMany(Names).ToList();
            Assert.Contains("Convert.FromBase64String", names);
            Assert.Contains("JsonConvert.DeserializeObject", names);
            Assert.Contains("Request.Body", names);
            Assert.Contains("async void", names);
            Assert.DoesNotContain("JObject.Parse", names);
            Assert.DoesNotContain("JToken.Parse", names);
        }

        [Fact]
        public void A_client_of_a_Base_provider_is_found_however_its_type_is_written()
        {
            var code = "class C { Nethereum.Web3.Web3 f = new(u); void A() { var a = new Web3(u); var b = new Nethereum.Web3.Web3(account, u); Web3 c = new(u); var d = new RpcClient(new Uri(u)); /* new Web3(u) */ var s = \"new Web3(u)\"; var e = new Web3Other(u); } }";
            var names = CSharpSyntaxTree.ParseText(code).GetRoot().DescendantNodes().SelectMany(Names).ToList();
            Assert.Equal(4, names.Count(n => n == "new Web3")); // the field, a, b and c; not the comment, the string or the other type
            Assert.Equal(1, names.Count(n => n == "new RpcClient"));
        }

        [Fact]
        public void No_file_but_the_Base_layer_makes_a_client_of_a_Base_provider()
        {
            var uses = Count().Where(kv => kv.Key.EndsWith("|base-client", StringComparison.Ordinal)).Select(kv => $"{kv.Key}: {kv.Value}").ToList();
            Assert.True(uses.Count == 0, "A client of a Base provider is made outside Bitcoin/Services/BaseRpc.cs: " + string.Join(", ", uses));
            Assert.DoesNotContain(RawPrimitiveBaseline.Allowed.Keys, k => k.EndsWith("|base-client", StringComparison.Ordinal));
        }

        [Fact]
        public void An_async_callback_where_only_void_is_taken_counts_as_async_void()
        {
            var code = "class C { void A() { list.ForEach(async x => await W()); Parallel.ForEach(list, async x => await W()); var t = new System.Threading.Timer(async _ => await W()); e.Elapsed += async (s, a) => await W(); Task.Run(async () => await W()); list.ForEach(x => SafeTask.Forget(new Func<string, Task>(async y => await W())(x), \"w\")); } }";
            var names = CSharpSyntaxTree.ParseText(code).GetRoot().DescendantNodes().SelectMany(Names).ToList();
            Assert.Equal(4, names.Count(n => n == "async void")); // ForEach, Parallel.ForEach, Timer, event; Task.Run and the Func<Task> are not
        }

        [Fact]
        public void A_use_under_the_builds_symbols_counts()
        {
            var code = "class C { void A() {\n#if NET6_0_OR_GREATER\n var b = Convert.FromHexString(t);\n#endif\n#if RELEASE\n var j = JObject.Parse(t);\n#endif\n } }";
            var seen = BuildSymbols.SelectMany(symbols => CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(preprocessorSymbols: symbols))
                .GetRoot().DescendantNodes().SelectMany(Names)).ToList();
            Assert.Contains("Convert.FromHexString", seen); // compiled into every build of the node
            Assert.Contains("JObject.Parse", seen);         // compiled into the Release build
        }

        [Fact]
        public void Every_primitive_has_its_bounded_home()
        {
            var root = Path.Combine(Root(), "VerifiedXCore");
            foreach (var p in Primitives)
                foreach (var home in p.Homes)
                    Assert.True(File.Exists(Path.Combine(root, home)), $"{p.Name}: {home} is missing");
        }
    }
}
