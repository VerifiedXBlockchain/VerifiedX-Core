using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Work started on a thread of its own and not awaited where it starts (Task.Run, Task.Factory.StartNew,
    /// ThreadPool.QueueUserWorkItem, new Thread, SafeTask.Forget, or an asynchronous call discarded with <c>_ =</c>) can still
    /// be reading the stores when they are closed; a store disposed under
    /// a running read leaves that read's transaction open, and its finalizer ends the process. Such work runs each unit that
    /// touches the stores inside DbBackgroundWork, which CloseDB waits for. The starts were classified when the gate came in
    /// (20 Dec 2026), and those that tests reach and that read the stores often were put inside it. Known still outside it,
    /// each touching the stores between waits on the network or a timer: the bridge mint's background steps and retries
    /// (UserBridgeMintService), an exit's consensus round (BurnExitConsensusService.RunConsensusRound), a key package's
    /// backup broadcast (FrostValidatorKeyStore), a background DKG (VBTCController), and the recoveries
    /// BlockValidatorService.ValidateBlock starts after repeated refusals. The starts of each file are held to
    /// <see cref="BackgroundStartBaseline"/>: a file with one more, or a new
    /// such file, fails here until the new start is checked (its work touches no store, is awaited or waited for, or enters
    /// DbBackgroundWork) and the entry raised. A file with fewer must lower its entry.
    /// Regenerate: set VFX_WRITE_BACKGROUND_BASELINE=1 and run this test.
    /// </summary>
    [Trait("Category", "CodeRules")]
    public class BackgroundStartRatchetTests
    {
        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        private static bool IsStart(ExpressionSyntax e) => e switch
        {
            InvocationExpressionSyntax i when i.Expression is MemberAccessExpressionSyntax m =>
                (m.Name.Identifier.Text == "Run" && m.Expression.ToString() is "Task" or "System.Threading.Tasks.Task")
                || (m.Name.Identifier.Text == "StartNew" && m.Expression.ToString().EndsWith("Task.Factory", StringComparison.Ordinal))
                || (m.Name.Identifier.Text == "QueueUserWorkItem" && m.Expression.ToString().EndsWith("ThreadPool", StringComparison.Ordinal))
                || (m.Name.Identifier.Text == "Forget" && m.Expression.ToString().EndsWith("SafeTask", StringComparison.Ordinal)),
            ObjectCreationExpressionSyntax o => o.Type.ToString() is "Thread" or "System.Threading.Thread",
            _ => false,
        };

        /// <summary><c>_ = SomethingAsync(...)</c>: an asynchronous call started and not waited for.</summary>
        private static bool DiscardsAnAsyncCall(AssignmentExpressionSyntax a) =>
            a.Left is IdentifierNameSyntax { Identifier.Text: "_" }
            && a.Right is InvocationExpressionSyntax i
            && (i.Expression switch
            {
                MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
                IdentifierNameSyntax n => n.Identifier.Text,
                GenericNameSyntax g => g.Identifier.Text,
                _ => "",
            }).EndsWith("Async", StringComparison.Ordinal);

        /// <summary>Awaited where it starts: the operand of an await, through .ConfigureAwait(...) if any.</summary>
        private static bool AwaitedInPlace(ExpressionSyntax e)
        {
            var node = e.Parent;
            while (node is MemberAccessExpressionSyntax or InvocationExpressionSyntax or ParenthesizedExpressionSyntax)
            {
                if (node is MemberAccessExpressionSyntax ma && ma.Name.Identifier.Text != "ConfigureAwait") return false;
                node = node.Parent;
            }
            return node is AwaitExpressionSyntax;
        }

        private static SortedDictionary<string, int> Count()
        {
            var source = Path.Combine(Root(), "VerifiedXCore");
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, path).Replace('\\', '/');
                if (rel.StartsWith("bin/") || rel.StartsWith("obj/")) continue;
                var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
                var starts = root.DescendantNodes().OfType<ExpressionSyntax>().Count(e => IsStart(e) && !AwaitedInPlace(e))
                    + root.DescendantNodes().OfType<AssignmentExpressionSyntax>().Count(DiscardsAnAsyncCall);
                if (starts > 0) counts[rel] = starts;
            }
            return counts;
        }

        [Fact]
        public void No_file_starts_more_background_work_than_the_list_allows()
        {
            var now = Count();
            if (Environment.GetEnvironmentVariable("VFX_WRITE_BACKGROUND_BASELINE") == "1")
            {
                var sb = new StringBuilder();
                sb.AppendLine("using System.Collections.Generic;");
                sb.AppendLine();
                sb.AppendLine("namespace VerifiedXCore.Tests");
                sb.AppendLine("{");
                sb.AppendLine("    /// <summary>Background starts not awaited in place, allowed per file (BackgroundStartRatchetTests). Each classified against the stores' close there.</summary>");
                sb.AppendLine("    public static class BackgroundStartBaseline");
                sb.AppendLine("    {");
                sb.AppendLine("        public static readonly Dictionary<string, int> Allowed = new()");
                sb.AppendLine("        {");
                foreach (var (k, v) in now) sb.AppendLine($"            [\"{k}\"] = {v},");
                sb.AppendLine("        };");
                sb.AppendLine("    }");
                sb.AppendLine("}");
                File.WriteAllText(Path.Combine(Root(), "VerifiedXCore.Tests", "BackgroundStartBaseline.cs"), sb.ToString());
                return;
            }
            var problems = new List<string>();
            foreach (var (file, n) in now)
            {
                var allowed = BackgroundStartBaseline.Allowed.TryGetValue(file, out var a) ? a : 0;
                if (n > allowed)
                    problems.Add($"{file}: {n} background starts, the list allows {allowed}. Check the new one: if its work touches a store after the caller returns, run each such unit inside DbBackgroundWork (CloseDB waits for it); then raise the entry (VFX_WRITE_BACKGROUND_BASELINE=1).");
                else if (n < allowed)
                    problems.Add($"{file}: {n} background starts, the list still allows {allowed}. Lower the entry (VFX_WRITE_BACKGROUND_BASELINE=1).");
            }
            foreach (var file in BackgroundStartBaseline.Allowed.Keys.Where(f => !now.ContainsKey(f)))
                problems.Add($"{file}: no background starts now, the list still allows {BackgroundStartBaseline.Allowed[file]}. Remove the entry (VFX_WRITE_BACKGROUND_BASELINE=1).");
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }
    }
}
