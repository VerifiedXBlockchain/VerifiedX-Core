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
    /// height: a write that does not stamp LastModifiedHeight with StateWriteContext.WriteHeight is seen only when its bucket is
    /// read again, and a restored node would miss it. Every write was checked when the set hash came in (20 Dec 2026). The write
    /// calls of each file that handles a committed row's class are held to <see cref="CommittedWriteBaseline"/>: a file with one
    /// more, or a new such file, fails here until the new write is checked to stamp and the entry raised. A file with fewer must
    /// lower its entry. Regenerate: set VFX_WRITE_COMMITTED_BASELINE=1 and run this test.
    /// A deleted row carries no write height at all, so the calls that delete rows, in those files and in the ones that open a
    /// committed row's store, are held the same way to a list of their own (<see cref="CommittedDeleteBaseline"/>, checked 25 Dec
    /// 2026): a new one fails here until it is checked how the set hash and the snapshots learn of it.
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

        /// <summary>
        /// Inserts into a list in memory, each read. By its look such a call is no different from a row stored under a fixed id, so a
        /// new one, or one of these that changes, counts as a write until it is read and put here.
        /// </summary>
        private static readonly HashSet<(string File, string Call)> InMemory = new()
        {
            ("Bitcoin/FROST/Models/FrostSessions.cs", "counts.Insert(0, counts[0] + paid)"),
            ("Bitcoin/Services/BitcoinTransactionService.cs", "rest.Insert(0, smallestCovering)"),
            ("Services/RecoveryTokens.cs", "held.Insert(0, Entry(token, height))"),
        };

        /// <summary>The calls of <paramref name="file"/> named as a write to a collection, without those known to be into a list in memory.</summary>
        private static int Writes(string file, SyntaxNode root) => root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Count(call => call.Expression is MemberAccessExpressionSyntax m && WriteCalls.Contains(m.Name.Identifier.Text)
                && !InMemory.Contains((file, call.ToString())));

        /// <summary>The calls that delete rows of a collection, or a collection.</summary>
        private static readonly HashSet<string> DeleteCalls = new(StringComparer.Ordinal)
        {
            "Delete", "DeleteMany", "DeleteAll", "DeleteSafe", "DeleteManySafe", "DeleteAllSafe",
            "DeleteSafeAsync", "DeleteManySafeAsync", "DeleteAllSafeAsync", "DropCollection",
        };

        /// <summary>The calls of <paramref name="root"/> named as a delete from a collection, those on files and folders left out.</summary>
        private static int Deletes(string file, SyntaxNode root) => root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Count(call => DeleteCalls.Contains(call.Expression switch
            {
                MemberAccessExpressionSyntax m when m.Expression.ToString() is not ("File" or "Directory" or "System.IO.File" or "System.IO.Directory") => m.Name.Identifier.Text,
                MemberBindingExpressionSyntax b => b.Name.Identifier.Text,                          // rows?.Delete(id)
                _ => "",
            }));

        /// <summary>The ways to a committed collection that name no row's class: a delete needs none, as the wipe of the state shows.</summary>
        private static readonly string[] Stores =
        {
            "GetAccountStateTrei", "GetSCST", "DB_AccountStateTrei", "DB_SmartContractStateTrei", "DB_BtcAttest", "BtcAttestStore",
        };

        /// <summary>What <paramref name="calls"/> counts, in each file that names a committed row's class or one of <paramref name="also"/>.</summary>
        private static SortedDictionary<string, int> Count(Func<string, SyntaxNode, int> calls, params string[] also)
        {
            var rowTypes = CheckpointCommitment.RowTypes.Values.Select(t => t.Name).Concat(also).ToHashSet(StringComparer.Ordinal);
            var source = Path.Combine(Root(), "VerifiedXCore");
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, path).Replace('\\', '/');
                if (rel.StartsWith("bin/") || rel.StartsWith("obj/")) continue;
                var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
                if (!root.DescendantNodes().OfType<IdentifierNameSyntax>().Any(n => rowTypes.Contains(n.Identifier.Text))) continue;
                var found = calls(rel, root);
                if (found > 0) counts[rel] = found;
            }
            return counts;
        }

        /// <summary>
        /// A row's write height is stamped with StateWriteContext.WriteHeight, which reports a write made with no block height set;
        /// StampHeight is the height read that reports nothing. No assignment of a write height (LastModifiedHeight, or a tombstone's
        /// Height) anywhere in the node reads StampHeight, and the stamping extensions do not read it at all, so a write added later
        /// cannot go round the report.
        /// </summary>
        [Fact]
        public void No_write_height_is_stamped_with_the_height_read_that_does_not_report()
        {
            var source = Path.Combine(Root(), "VerifiedXCore");
            var problems = new List<string>();
            static bool ReadsStampHeight(SyntaxNodeOrToken n) => n.AsNode() is { } node && node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(i => i.Identifier.Text == "StampHeight");
            foreach (var path in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, path).Replace('\\', '/');
                if (rel.StartsWith("bin/") || rel.StartsWith("obj/") || rel == "Data/StateWriteContext.cs") continue;
                var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
                foreach (var assign in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    var target = assign.Left switch
                    {
                        MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
                        IdentifierNameSyntax i => i.Identifier.Text,
                        _ => "",
                    };
                    if ((target == "LastModifiedHeight" || target == "Height" && rel == "Models/StateTombstone.cs") && ReadsStampHeight(assign.Right))
                        problems.Add($"{rel}:{assign.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {assign}");
                }
                if (rel == "Extensions/StateTreiStampExtensions.cs" && ReadsStampHeight(root))
                    problems.Add($"{rel}: reads StampHeight");
            }
            Assert.True(problems.Count == 0, "Stamp a write with StateWriteContext.WriteHeight, not StampHeight:\n" + string.Join("\n", problems));
        }

        [Fact]
        public void No_file_handling_committed_rows_writes_more_than_the_list_allows()
        {
            var now = Count(Writes);
            if (Regenerated("CommittedWriteBaseline", "Write calls allowed per file that handles a committed row's class (CommittedWriteRatchetTests). Each checked to stamp.", now)) return;
            var problems = new List<string>();
            foreach (var (file, n) in now)
            {
                var allowed = CommittedWriteBaseline.Allowed.TryGetValue(file, out var a) ? a : 0;
                if (n > allowed)
                    problems.Add($"{file}: {n} writes, the list allows {allowed}. Check each new write to a committed row stamps LastModifiedHeight with StateWriteContext.WriteHeight (the checkpoint set hash and the snapshots read changes by it), then raise the entry (VFX_WRITE_COMMITTED_BASELINE=1).");
                else if (n < allowed)
                    problems.Add($"{file}: {n} writes, the list still allows {allowed}. Lower the entry (VFX_WRITE_COMMITTED_BASELINE=1).");
            }
            foreach (var file in CommittedWriteBaseline.Allowed.Keys.Where(f => !now.ContainsKey(f)))
                problems.Add($"{file}: no writes now, the list still allows {CommittedWriteBaseline.Allowed[file]}. Remove the entry (VFX_WRITE_COMMITTED_BASELINE=1).");
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        /// <summary>With VFX_WRITE_COMMITTED_BASELINE=1, writes the list <paramref name="name"/> from what was counted, and says so.</summary>
        private static bool Regenerated(string name, string summary, SortedDictionary<string, int> now)
        {
            if (Environment.GetEnvironmentVariable("VFX_WRITE_COMMITTED_BASELINE") != "1") return false;
            var sb = new StringBuilder();
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine();
            sb.AppendLine("namespace VerifiedXCore.Tests");
            sb.AppendLine("{");
            sb.AppendLine($"    /// <summary>{summary}</summary>");
            sb.AppendLine($"    public static class {name}");
            sb.AppendLine("    {");
            sb.AppendLine("        public static readonly Dictionary<string, int> Allowed = new()");
            sb.AppendLine("        {");
            foreach (var (k, v) in now) sb.AppendLine($"            [\"{k}\"] = {v},");
            sb.AppendLine("        };");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            File.WriteAllText(Path.Combine(Root(), "VerifiedXCore.Tests", name + ".cs"), sb.ToString());
            return true;
        }

        private static List<string> BeyondTheDeletesAllowed(IDictionary<string, int> now, IReadOnlyDictionary<string, int> allowed) =>
            now.Keys.Union(allowed.Keys).OrderBy(f => f, StringComparer.Ordinal)
                .Select(file => (file, n: now.TryGetValue(file, out var n) ? n : 0, a: allowed.TryGetValue(file, out var a) ? a : 0))
                .Where(x => x.n != x.a)
                .Select(x => x.n > x.a
                    ? $"{x.file}: {x.n} deletes, the list allows {x.a}. A deleted row has no write height: check that a new delete of a committed row is told to the checkpoint set hash (CheckpointAccumulator.NoteRemoved, or a state taken back or wiped) and to the snapshots (StateTombstone), then raise the entry (VFX_WRITE_COMMITTED_BASELINE=1)."
                    : $"{x.file}: {x.n} deletes, the list still allows {x.a}. Lower the entry (VFX_WRITE_COMMITTED_BASELINE=1).")
                .ToList();

        [Fact]
        public void No_file_handling_committed_rows_deletes_more_than_the_list_allows()
        {
            var now = Count(Deletes, Stores);
            if (Regenerated("CommittedDeleteBaseline", "Delete calls allowed per file that handles a committed row's class or its store (CommittedWriteRatchetTests). Each checked for how the set hash and the snapshots learn of it.", now)) return;
            var problems = BeyondTheDeletesAllowed(now, CommittedDeleteBaseline.Allowed);
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        [Fact]
        public void A_new_delete_in_such_a_file_is_found()
        {
            static int Of(string calls) => Deletes("Any.cs", CSharpSyntaxTree.ParseText($"class C {{ void A() {{ {calls} }} }}").GetRoot());
            var before = Of("rows.Delete(row.Id); rows.DeleteManySafe(x => x.Height > h); File.Delete(path); System.IO.Directory.Delete(folder, true); DeleteBackup(row);");
            Assert.Equal(2, before);
            var after = Of("rows.Delete(row.Id); rows.DeleteManySafe(x => x.Height > h); rows?.DeleteAllSafe();");
            Assert.Equal(3, after);

            var allowed = new Dictionary<string, int> { ["Any.cs"] = before };
            Assert.Empty(BeyondTheDeletesAllowed(new Dictionary<string, int> { ["Any.cs"] = before }, allowed));
            Assert.Contains("Any.cs: 3 deletes, the list allows 2", Assert.Single(BeyondTheDeletesAllowed(new Dictionary<string, int> { ["Any.cs"] = after }, allowed)));
            Assert.Contains("New.cs: 1 deletes, the list allows 0", Assert.Single(BeyondTheDeletesAllowed(new Dictionary<string, int> { ["Any.cs"] = before, ["New.cs"] = 1 }, allowed)));
        }

        [Fact]
        public void Only_an_insert_known_to_be_into_a_list_in_memory_is_no_write()
        {
            static int Of(string file, string calls) => Writes(file, CSharpSyntaxTree.ParseText($"class C {{ void A() {{ {calls} }} }}").GetRoot());

            Assert.Equal(5, Of("Any.cs", "rows.Insert(row); rows.Insert(row.Id, row); rows.Insert(1, row); rows.InsertSafe(row); rows.Upsert(row); rows.Add(row);")); // all but Add
            Assert.Equal(0, Of("Services/RecoveryTokens.cs", "held.Insert(0, Entry(token, height));"));
            Assert.Equal(1, Of("Services/RecoveryTokens.cs", "held.Insert(0, row);"));
            Assert.Equal(1, Of("Any.cs", "held.Insert(0, Entry(token, height));"));
        }
    }
}
