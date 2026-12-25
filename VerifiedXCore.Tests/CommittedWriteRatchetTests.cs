using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The finality commitment's set hash (CheckpointAccumulator) and the snapshots read a committed row's changes by its write
    /// height: a write that does not stamp LastModifiedHeight with StateWriteContext.StampHeight is seen only when its bucket is
    /// read again, and a restored node would miss it. Every write was checked when the set hash came in (20 Dec 2026). The write
    /// calls of each file that handles a committed row's class are held to <see cref="CommittedWriteBaseline"/>: a file with one
    /// more, or a new such file, fails here until the new write is checked to stamp and the entry raised. A file with fewer must
    /// lower its entry. Regenerate: set VFX_WRITE_COMMITTED_BASELINE=1 and run this test.
    /// </summary>
    [Trait("Category", "CodeRules")]
    public class CommittedWriteRatchetTests
    {
        private static readonly HashSet<string> WriteCalls = new(StringComparer.Ordinal)
        {
            "Insert", "InsertBulk", "Update", "Upsert", "UpdateMany", "UpdateOrThrow",
            "InsertSafe", "InsertBulkSafe", "UpdateSafe", "UpsertSafe", "UpdateManySafe",
            "InsertSafeAsync", "InsertBulkSafeAsync", "UpdateSafeAsync", "UpsertSafeAsync", "UpdateManySafeAsync",
        };

        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        /// <summary>A call named as a write to a collection is. Insert at a place given as a number, Insert(0, x), is one into a list in memory.</summary>
        private static bool IsWrite(InvocationExpressionSyntax call) =>
            call.Expression is MemberAccessExpressionSyntax m && WriteCalls.Contains(m.Name.Identifier.Text)
            && !(m.Name.Identifier.Text == "Insert" && call.ArgumentList.Arguments.Count == 2
                && call.ArgumentList.Arguments[0].Expression.IsKind(SyntaxKind.NumericLiteralExpression));

        private static SortedDictionary<string, int> Count()
        {
            var rowTypes = CheckpointCommitment.RowTypes.Values.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            var source = Path.Combine(Root(), "VerifiedXCore");
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, path).Replace('\\', '/');
                if (rel.StartsWith("bin/") || rel.StartsWith("obj/")) continue;
                var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
                if (!root.DescendantNodes().OfType<IdentifierNameSyntax>().Any(n => rowTypes.Contains(n.Identifier.Text))) continue;
                var writes = root.DescendantNodes().OfType<InvocationExpressionSyntax>().Count(IsWrite);
                if (writes > 0) counts[rel] = writes;
            }
            return counts;
        }

        [Fact]
        public void No_file_handling_committed_rows_writes_more_than_the_list_allows()
        {
            var now = Count();
            if (Environment.GetEnvironmentVariable("VFX_WRITE_COMMITTED_BASELINE") == "1")
            {
                var sb = new StringBuilder();
                sb.AppendLine("using System.Collections.Generic;");
                sb.AppendLine();
                sb.AppendLine("namespace VerifiedXCore.Tests");
                sb.AppendLine("{");
                sb.AppendLine("    /// <summary>Write calls allowed per file that handles a committed row's class (CommittedWriteRatchetTests). Each checked to stamp.</summary>");
                sb.AppendLine("    public static class CommittedWriteBaseline");
                sb.AppendLine("    {");
                sb.AppendLine("        public static readonly Dictionary<string, int> Allowed = new()");
                sb.AppendLine("        {");
                foreach (var (k, v) in now) sb.AppendLine($"            [\"{k}\"] = {v},");
                sb.AppendLine("        };");
                sb.AppendLine("    }");
                sb.AppendLine("}");
                File.WriteAllText(Path.Combine(Root(), "VerifiedXCore.Tests", "CommittedWriteBaseline.cs"), sb.ToString());
                return;
            }
            var problems = new List<string>();
            foreach (var (file, n) in now)
            {
                var allowed = CommittedWriteBaseline.Allowed.TryGetValue(file, out var a) ? a : 0;
                if (n > allowed)
                    problems.Add($"{file}: {n} writes, the list allows {allowed}. Check each new write to a committed row stamps LastModifiedHeight with StateWriteContext.StampHeight (the checkpoint set hash and the snapshots read changes by it), then raise the entry (VFX_WRITE_COMMITTED_BASELINE=1).");
                else if (n < allowed)
                    problems.Add($"{file}: {n} writes, the list still allows {allowed}. Lower the entry (VFX_WRITE_COMMITTED_BASELINE=1).");
            }
            foreach (var file in CommittedWriteBaseline.Allowed.Keys.Where(f => !now.ContainsKey(f)))
                problems.Add($"{file}: no writes now, the list still allows {CommittedWriteBaseline.Allowed[file]}. Remove the entry (VFX_WRITE_COMMITTED_BASELINE=1).");
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        [Fact]
        public void An_insert_into_a_list_in_memory_is_no_write_and_one_under_an_id_is()
        {
            var code = "class C { void A() { held.Insert(0, x); rows.Insert(row); rows.Insert(row.Id, row); rows.Insert(id, new Row { Id = id }); rows.InsertSafe(1, row); rows.Upsert(row); other.Add(row); } }";
            Assert.Equal(5, CSharpSyntaxTree.ParseText(code).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Count(IsWrite)); // all but the first and the last
        }
    }
}
