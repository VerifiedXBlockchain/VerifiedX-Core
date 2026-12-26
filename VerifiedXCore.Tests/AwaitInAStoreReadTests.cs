using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// No loop awaits while its read of a store is open. LiteDB ties a read to the thread it began on: when the loop goes on on
    /// another one, the store's lock stays held and no checkpoint gets the store any more. Read a page or a list first
    /// (BlocksInOrder, SmartContractStateTrei.OneByOne, ToList).
    /// </summary>
    public class AwaitInAStoreReadTests
    {
        private static readonly HashSet<string> StoreTypes = new(StringComparer.Ordinal) { "ILiteCollection", "ILiteQueryable", "ILiteQueryableResult", "LiteCollection" };

        private static string Source([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!, "VerifiedXCore");

        private static CSharpCompilation Compile(IEnumerable<SyntaxTree> trees)
        {
            var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
            return CSharpCompilation.Create("read", trees, framework.Where(f => Path.GetFileName(f) != "VerifiedXCore.dll").Select(f => MetadataReference.CreateFromFile(f)),
                new CSharpCompilationOptions(OutputKind.ConsoleApplication, allowUnsafe: true));
        }

        private static bool Awaits(SyntaxNode body) =>
            body.DescendantNodesAndSelf(n => n is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax)
                .Any(n => n is AwaitExpressionSyntax || n is ForEachStatementSyntax f && f.AwaitKeyword.RawKind != 0);

        private static bool Lazy(ITypeSymbol? type) => type?.Name is "IEnumerable" or "IQueryable";

        /// <summary>
        /// Whether the sequence is, or is made step by step from, an open read of a store. A list, an array or a sorted sequence is
        /// read to its end first. <paramref name="given"/>: what a sequence the method was handed counts as.
        /// </summary>
        private static bool ReadsAStore(ExpressionSyntax sequence, Compilation all, int depth = 0, bool given = false)
        {
            if (depth > 12) return false;
            var model = all.GetSemanticModel(sequence.SyntaxTree);
            var type = model.GetTypeInfo(sequence).Type;
            if (type != null && StoreTypes.Contains(type.Name)) return true;
            if (!Lazy(type)) return false;
            bool Deeper(ExpressionSyntax e) => ReadsAStore(e, all, depth + 1, given);
            switch (sequence)
            {
                case ParenthesizedExpressionSyntax p: return Deeper(p.Expression);
                case PostfixUnaryExpressionSyntax p: return Deeper(p.Operand);
                case CastExpressionSyntax c: return Deeper(c.Expression);
                case BinaryExpressionSyntax b: return Deeper(b.Left) || Deeper(b.Right);
                case ConditionalExpressionSyntax c: return Deeper(c.WhenTrue) || Deeper(c.WhenFalse);
                case ConditionalAccessExpressionSyntax c: return Deeper(c.Expression);
                case IdentifierNameSyntax when model.GetSymbolInfo(sequence).Symbol is ILocalSymbol local:
                    var block = local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
                    if (block is VariableDeclaratorSyntax { Initializer: { } first } && Deeper(first.Value)) return true;
                    return block?.FirstAncestorOrSelf<MemberDeclarationSyntax>()?.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                        .Any(a => a.Left is IdentifierNameSyntax i && i.Identifier.Text == local.Name && a.Right != sequence && !a.Right.Contains(sequence) && Deeper(a.Right)) == true;
                case IdentifierNameSyntax when model.GetSymbolInfo(sequence).Symbol is IParameterSymbol: return given;
                case InvocationExpressionSyntax call:
                    var ours = (model.GetSymbolInfo(call).Symbol as IMethodSymbol)?.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).FirstOrDefault();
                    if (ours != null && GivesOutARead(ours, all, depth + 1, given: false)) return true;
                    if (ours != null && !GivesOutARead(ours, all, depth + 1, given: true)) return false; // what it is handed, it reads to the end
                    if (call.Expression is MemberAccessExpressionSyntax on && Deeper(on.Expression)) return true;
                    return call.ArgumentList.Arguments.Any(a => Deeper(a.Expression));
                default: return false;
            }
        }

        private static bool GivesOutARead(SyntaxNode method, Compilation all, int depth, bool given)
        {
            var own = method.DescendantNodes(n => n is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax || n == method).ToList();
            if (own.OfType<ReturnStatementSyntax>().Any(r => r.Expression != null && ReadsAStore(r.Expression, all, depth, given))) return true;
            if (method is BaseMethodDeclarationSyntax { ExpressionBody: { } arrow } && ReadsAStore(arrow.Expression, all, depth, given)) return true;
            // One that gives its rows out from inside a read.
            return own.OfType<YieldStatementSyntax>().Any(y => y.Ancestors().OfType<ForEachStatementSyntax>().Any(f => ReadsAStore(f.Expression, all, depth, given)));
        }

        private static List<string> Found(IReadOnlyList<SyntaxTree> trees)
        {
            var loops = trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<ForEachStatementSyntax>()).Where(f => Awaits(f.Statement)).ToList();
            var all = Compile(trees);
            return loops.Where(f => ReadsAStore(f.Expression, all)).Select(f => f.GetLocation().GetLineSpan())
                .Select(l => $"{l.Path}:{l.StartLinePosition.Line + 1}").ToList();
        }

        /// <summary>LiteDB's GetPlan leaves its read open (QueryPlan): the store cannot be closed, and the end of that read ends the process.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void NobodyAsksLiteDbForAPlan()
        {
            foreach (var folder in new[] { Source(), Path.Combine(Path.GetDirectoryName(Source())!, "VerifiedXCore.Tests") })
                foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
                    Assert.False(File.ReadAllText(file).Contains("." + "GetPlan()", StringComparison.Ordinal), $"{file} calls GetPlan: use PlanOf (QueryPlan.cs).");
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void NoLoopAwaitsInsideAReadOfAStore()
        {
            var found = Found(Trees());
            Assert.True(found.Count == 0, "A loop awaits while its read of a store is open: " + string.Join(", ", found));
        }

        private static List<SyntaxTree> Trees()
        {
            var source = Source();
            bool Generated(string rel) => rel.StartsWith("bin/", StringComparison.Ordinal) || rel.StartsWith("obj/", StringComparison.Ordinal);
            var trees = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
                .Select(f => (Path: f, Rel: Path.GetRelativePath(source, f).Replace('\\', '/'))).Where(f => !Generated(f.Rel))
                .AsParallel().AsOrdered().Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f.Path), path: f.Rel)).ToList();
            trees.Add(CSharpSyntaxTree.ParseText(string.Concat(new[] { "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks",
                "Microsoft.AspNetCore.Builder", "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Http", "Microsoft.AspNetCore.Routing", "Microsoft.Extensions.Configuration",
                "Microsoft.Extensions.DependencyInjection", "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging", "System.Net.Http.Json" }.Select(n => $"global using global::{n};\n"))));
            Assert.True(trees.Count > 500);
            return trees;
        }

        /// <summary>
        /// A block's apply, and the settlement after it, look for a write left open right before they wait for a collection
        /// (DbExtensions.CommandAsync) and at their end. A wait of any other kind could move them to another thread unseen.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void TheApplyOfABlock_WaitsForNothingButAStoresCollection()
        {
            var all = Compile(Trees());
            var state = all.GetTypeByMetadataName("VerifiedXCore.Data.StateData")!;
            var (others, seen) = OtherWaits(all, new[] { "UpdateTreisCore", "UpdateTreiFromReserve" }.SelectMany(name => state.GetMembers(name)).OfType<IMethodSymbol>().ToArray());
            Assert.True(seen > 20, $"only {seen} methods were followed");
            Assert.True(others.Count == 0, "The apply of a block waits for something else than a store's collection: " + string.Join(", ", others));
        }

        /// <summary>What the methods and those they call wait for, or start, other than DbExtensions' own waits; and how many methods were followed.</summary>
        private static (List<string> Others, int Seen) OtherWaits(CSharpCompilation all, params IMethodSymbol[] from)
        {
            static bool IsTask(ITypeSymbol? type) => type?.Name is "Task" or "ValueTask" or "ConfiguredTaskAwaitable" or "YieldAwaitable" or "ConfiguredValueTaskAwaitable";
            var (others, seen, next) = (new List<string>(), new HashSet<ISymbol>(SymbolEqualityComparer.Default), new Queue<ISymbol>(from));
            while (next.TryDequeue(out var method))
            {
                if (!seen.Add(method.OriginalDefinition)) continue;
                var parts = method.OriginalDefinition.DeclaringSyntaxReferences.Select(r => r.GetSyntax());
                // A replaceable step: what it is made with, and whatever else it is given anywhere.
                if (method is IFieldSymbol or IPropertySymbol)
                    parts = parts.Concat(all.SyntaxTrees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>())
                        .Where(a => a.Left.ToString().Split('.')[^1] == method.Name && SymbolEqualityComparer.Default.Equals(all.GetSemanticModel(a.SyntaxTree).GetSymbolInfo(a.Left).Symbol, method)));
                foreach (var part in parts)
                {
                    var model = all.GetSemanticModel(part.SyntaxTree);
                    void Other(SyntaxNode at) => others.Add($"{part.SyntaxTree.FilePath}:{at.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {at.ToString().Split('\n')[0].Trim()}");
                    foreach (var node in part.DescendantNodes())
                    {
                        if (node is InvocationExpressionSyntax call && model.GetSymbolInfo(call).Symbol is IMethodSymbol called && IsTask(called.ReturnType) && called.Name != "ConfigureAwait")
                        {
                            called = called.ReducedFrom ?? called;
                            if (called.ContainingType.Name == "DbExtensions") continue;
                            if (called.DeclaringSyntaxReferences.Length > 0) next.Enqueue(called);
                            else if (called.MethodKind == MethodKind.DelegateInvoke && model.GetSymbolInfo(call.Expression).Symbol is IFieldSymbol or IPropertySymbol) next.Enqueue(model.GetSymbolInfo(call.Expression).Symbol!);
                            else Other(call);
                        }
                        // A task that is waited for is one of those calls, or one the method was handed: made by its caller, and seen there.
                        else if (node is AwaitExpressionSyntax wait && wait.Expression is not InvocationExpressionSyntax && model.GetSymbolInfo(wait.Expression).Symbol is not IParameterSymbol) Other(wait);
                        else if (node is ForEachStatementSyntax { AwaitKeyword.RawKind: not 0 } or UsingStatementSyntax { AwaitKeyword.RawKind: not 0 } or LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: not 0 }) Other(node);
                    }
                }
            }
            return (others, seen.Count);
        }

        [Theory]
        [InlineData("await DbExtensions.CommandAsync();", 0)]
        [InlineData("await Inner(DbExtensions.CommandAsync());", 0)]
        [InlineData("await Inner(Task.Delay(1));", 1)]
        [InlineData("await Deeper().ConfigureAwait(false);", 1)]
        [InlineData("await Task.Yield();", 1)]
        [InlineData("var t = DbExtensions.CommandAsync(); await t;", 1)]
        [InlineData("await Good();", 0)]
        [InlineData("await Bad();", 1)]
        [InlineData("await Changed();", 1)]
        public void TheCheckOfWaits_TellsThemApart(string body, int others)
        {
            var code = "using System; using System.Threading.Tasks; static class DbExtensions { public static async Task CommandAsync() { await Task.Delay(1); } } class A {" +
                "static async Task Inner(Task given) { await given; } static async Task Deeper() { await Task.Run(() => { }); }" +
                "static Func<Task> Good = () => DbExtensions.CommandAsync(); static Func<Task> Bad = () => Task.Delay(1); static Func<Task> Changed = () => DbExtensions.CommandAsync();" +
                "static void Change() { A.Changed = async () => { await Task.Yield(); }; }" +
                "static async Task M() {" + body + "} }";
            var all = Compile(new[] { CSharpSyntaxTree.ParseText(code, path: "a.cs") });
            Assert.Equal(others, OtherWaits(all, all.GetTypeByMetadataName("A")!.GetMembers("M").OfType<IMethodSymbol>().ToArray()).Others.Count);
        }

        [Theory]
        [InlineData("foreach (var x in col.Find(LiteDB.Query.All())) await Task.Delay(1);", true)]
        [InlineData("var q = col.Query().Where(\"a = 1\").ToEnumerable().Where(x => x != null); foreach (var x in q) { if (x != null) await Task.Delay(1); }", true)]
        [InlineData("IEnumerable<BsonDocument> q; q = col.FindAll(); foreach (var x in q.Skip(1)) await Task.Delay(1);", true)]
        [InlineData("foreach (var x in Rows(col)) await Task.Delay(1);", true)]
        [InlineData("foreach (var x in Each(col)) await Task.Delay(1);", true)]
        [InlineData("foreach (var x in Some(col.FindAll())) await Task.Delay(1);", true)]
        [InlineData("foreach (var x in Some(col.FindAll().ToList())) await Task.Delay(1);", false)]
        [InlineData("foreach (var x in col.FindAll().ToList()) await Task.Delay(1);", false)]
        [InlineData("foreach (var x in col.FindAll().OrderBy(x => x.Count)) await Task.Delay(1);", false)]
        [InlineData("foreach (var x in col.FindAll()) { } await Task.Delay(1);", false)]
        [InlineData("foreach (var x in Listed(col)) await Task.Delay(1);", false)]
        public void TheCheck_TellsThemApart(string body, bool found)
        {
            var code = "using System; using System.Collections.Generic; using System.Linq; using System.Threading.Tasks; using LiteDB; class A {" +
                "static IEnumerable<BsonDocument> Rows(ILiteCollection<BsonDocument> c) { return c.FindAll().Where(x => true); }" +
                "static IEnumerable<BsonDocument> Each(ILiteCollection<BsonDocument> c) { foreach (var x in c.FindAll()) yield return x; }" +
                "static IEnumerable<BsonDocument> Listed(ILiteCollection<BsonDocument> c) { foreach (var x in c.FindAll().ToList()) yield return x; }" +
                "static IEnumerable<BsonDocument> Some(IEnumerable<BsonDocument> rows) { foreach (var x in rows) if (x != null) yield return x; }" +
                "static async Task M(ILiteCollection<BsonDocument> col) {" + body + "} }";
            Assert.Equal(found, Found(new[] { CSharpSyntaxTree.ParseText(code, path: "a.cs") }).Count == 1);
        }
    }
}
