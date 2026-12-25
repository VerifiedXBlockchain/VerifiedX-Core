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
    /// Tests that hold the node's code itself to a rule or a list: they read its source, or go over its compiled types, its hosts'
    /// routes, every member of a type or every kind of transaction. A change anywhere in the node can break one, and a run of the
    /// tests of the changed area leaves them out. They carry [Trait("Category", "CodeRules")], on the method or the class, and
    /// .github/workflows/code-rules.yml runs all that do on every pull request into devnet. Run them here with:
    /// dotnet test VerifiedXCore.Tests --filter Category=CodeRules
    /// The mark is asked for below where a test reads the source or goes over the types or routes. Going over the members of one
    /// type is also how many tests save and restore the settings, so there the mark is up to who writes the test.
    /// </summary>
    [Trait("Category", "CodeRules")]
    public class CodeRulesTests
    {
        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        /// <summary>These probe every route and hub method for the time and memory it takes, half a minute each: a busy build machine would fail them.</summary>
        private static readonly string[] Measured =
        {
            "NetworkHubSurfaceTests.An_unknown_caller_cannot_make_any_hub_method_do_more_than_the_baseline_lists",
            "NetworkHubSurfaceTests.First_connections_from_one_address_at_once_save_it_once",
            "NetworkSurfaceTests.An_unknown_caller_cannot_make_any_route_do_more_than_the_baseline_lists",
        };

        /// <summary>A test without the mark is not run by the check, so what it holds would fall behind unnoticed.</summary>
        [Fact]
        public void Every_test_over_the_nodes_code_carries_the_mark()
        {
            var tests = TestsOverTheCode(FilesOf(Path.Combine(Root(), "VerifiedXCore.Tests")).Select(File.ReadAllText));
            Assert.True(tests.Count >= 60, $"Only {tests.Count} tests over the node's code were found: the search no longer sees how they reach it.");
            var unmarked = tests.Where(t => !t.Marked && !Measured.Contains(t.Test)).Select(t => t.Test).OrderBy(t => t, StringComparer.Ordinal).ToList();
            Assert.True(unmarked.Count == 0, "Add [Trait(\"Category\", \"CodeRules\")] to:" + Environment.NewLine + string.Join(Environment.NewLine, unmarked));
        }

        [Fact]
        public void The_check_runs_what_carries_the_mark_on_each_pull_request_into_devnet()
        {
            var workflow = File.ReadAllText(Path.Combine(Root(), ".github", "workflows", "code-rules.yml"));
            Assert.Matches(@"pull_request:\s+branches: \[ devnet \]", workflow);
            Assert.Contains("--filter Category=CodeRules", workflow);
            Assert.Contains("RunConfiguration.TreatNoTestsAsError=true", workflow); // a filter that matches nothing passes otherwise
        }

        [Fact]
        public void A_test_is_found_however_it_reaches_the_code()
        {
            var tests = TestsOverTheCode(new[]
            {
                @"class Paths { static string Here([CallerFilePath] string p = """") => p;
                    static string Source => File.ReadAllText(Here());
                    static IEnumerable<object[]> Files() => new[] { new object[] { Source } };
                    [Fact] public void ByAHelper() { Assert.Contains(""x"", Source); }
                    [Theory, MemberData(nameof(Files))] public void ByItsCases(string s) { }
                    [Fact, Trait(""Category"", ""CodeRules"")] public void Marked() { Here(); }
                    [Fact] public void OfItsOwn() { Assert.True(true); } }",
                @"partial class Parts { [Fact] public void InAnotherFile() { Up(); } }",
                @"partial class Parts { static void Up() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null) d = d.Parent; }
                    [Fact] public void OfAFixture() { File.ReadAllText(Path.Combine(AppContext.BaseDirectory, ""Fixtures"", ""a.txt"")); } }",
                @"class Types { internal static object All() => typeof(Globals).Assembly.GetTypes(); }",
                @"class ByAnotherClass { [Fact] public void Uses() { Types.All(); } [Fact] public void SameNameElsewhere() { Other.All(); } }",
                @"class AtItsStart { readonly string _s; public AtItsStart() { _s = Paths.Here(); } [Fact] public void Any() { } }",
                @"[Trait(""Category"", ""CodeRules"")] class AllOfIt { [Fact] public void One() { Paths.Here(); } }",
                @"class Heir : Paths { [Fact] public void ByWhatItInherits() { Here(); } }",
                @"class InFull { [Fact] public void ByItsFullName() { VerifiedXCore.Tests.Paths.Here(); } }",
                @"class Routes { [Fact] public void OfAHost() { host.Services.GetRequiredService<EndpointDataSource>(); } }",
                @"class Relative { [Fact] public void ByAFilesName() { File.ReadAllText(""../../Program.cs""); } [Fact] public void OnlyNamesIt() { Assert.Equal(""a.cs"", Name()); } }",
            });
            Assert.Equal(new[] { "AllOfIt.One marked", "AtItsStart.Any", "ByAnotherClass.Uses", "Heir.ByWhatItInherits", "InFull.ByItsFullName", "Parts.InAnotherFile",
                    "Paths.ByAHelper", "Paths.ByItsCases", "Paths.Marked marked", "Relative.ByAFilesName", "Routes.OfAHost" },
                tests.Select(t => t.Test + (t.Marked ? " marked" : "")).OrderBy(t => t, StringComparer.Ordinal));
        }

        [Fact]
        public void A_test_in_a_folder_of_the_project_is_searched_too_and_what_a_build_wrote_is_not()
        {
            var project = Path.Combine(Path.GetTempPath(), "vfx_code_rules_" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var file in new[] { "Top.cs", "Bridge/Exits/Deep.cs", "Bridge/obj/Named.cs", "obj/Debug/Made.cs", "bin/Debug/Copied.cs", "Fixtures/a.txt" })
                {
                    var path = Path.Combine(project, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, "");
                }
                Assert.Equal(new[] { "Bridge/Exits/Deep.cs", "Bridge/obj/Named.cs", "Top.cs" },
                    FilesOf(project).Select(f => Path.GetRelativePath(project, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal));
            }
            finally { Directory.Delete(project, recursive: true); }
        }

        /// <summary>The source files a project is built from: those of its folder and the folders in it, but for its own bin and obj.</summary>
        private static IEnumerable<string> FilesOf(string project) =>
            Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories)
                .Where(f => Path.GetRelativePath(project, f).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"));

        /// <summary>
        /// The tests of these files that come to the node's code: by the path of a test's own file, by going up from the build to
        /// the repository, by a source file's name, by the types of an assembly or the routes of a host, themselves or through other
        /// members of the test classes.
        /// </summary>
        private static List<(string Test, bool Marked)> TestsOverTheCode(IEnumerable<string> files)
        {
            var classes = files.SelectMany(text => CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
                .Where(t => t.Parent is not TypeDeclarationSyntax).ToLookup(t => t.Identifier.Text, StringComparer.Ordinal);
            var members = classes.SelectMany(c => c.SelectMany(part => part.DescendantNodes().OfType<MemberDeclarationSyntax>())
                .Where(m => m is not TypeDeclarationSyntax).SelectMany(m => NamesOf(m).Select(name => (Key: (Class: c.Key, Name: name), Member: m)))).ToList();
            string[] Own(string name) => classes[name].SelectMany(part => part.BaseList?.Types.Select(t => LastName(t.Type)) ?? Array.Empty<string>()).Append(name).ToArray();
            var uses = members.Select(m => (m.Key, Used: Uses(Own(m.Key.Class), m.Member))).ToList();
            var reach = members.Where(m => ComesToTheCode(m.Member)).Select(m => m.Key).ToHashSet();
            // What a class does as it is made, it does for each of its tests.
            bool Reaches((string Class, string Name) key) => reach.Contains(key) || reach.Contains((key.Class, AtStart));
            for (var before = -1; before != reach.Count;)
            {
                before = reach.Count;
                foreach (var (key, used) in uses) if (used.Any(reach.Contains)) reach.Add(key);
            }
            return members.Where(m => m.Member is MethodDeclarationSyntax && Has(m.Member.AttributeLists, "Fact", "Theory") && Reaches(m.Key))
                .Select(m => ($"{m.Key.Class}.{m.Key.Name}", IsMarked(m.Member.AttributeLists) || classes[m.Key.Class].Any(part => IsMarked(part.AttributeLists)))).ToList();
        }

        private const string AtStart = "(made)";

        private static IEnumerable<string> NamesOf(MemberDeclarationSyntax member) => member switch
        {
            MethodDeclarationSyntax m => new[] { m.Identifier.Text },
            PropertyDeclarationSyntax p => new[] { p.Identifier.Text },
            // A static field is read by its name; one of the object is set as the object is made.
            FieldDeclarationSyntax f => f.Declaration.Variables.Select(v => v.Identifier.Text)
                .Concat(f.Modifiers.Any(SyntaxKind.StaticKeyword) ? Array.Empty<string>() : new[] { AtStart }),
            ConstructorDeclarationSyntax => new[] { AtStart },
            _ => Array.Empty<string>(),
        };

        private static bool ComesToTheCode(MemberDeclarationSyntax member)
        {
            var names = member.DescendantNodes().OfType<SimpleNameSyntax>().Select(n => n.Identifier.Text).ToHashSet(StringComparer.Ordinal);
            return names.Contains("CallerFilePath") || names.Contains("GetTypes") || names.Contains("EndpointDataSource")
                || ((names.Contains("File") || names.Contains("Directory")) && member.DescendantTokens().Any(t => t.ValueText.EndsWith(".cs", StringComparison.Ordinal)))
                // Up from the build, but for the proof parameters a developer's node has downloaded.
                || (names.Contains("BaseDirectory") && names.Contains("Parent") && !member.DescendantTokens().Any(t => t.ValueText == "PlonkParams"));
        }

        /// <summary>The members it names: those of its own class and what that derives from by their name alone, another's as Class.Member.</summary>
        private static HashSet<(string Class, string Name)> Uses(string[] own, MemberDeclarationSyntax member) =>
            member.DescendantNodes().OfType<SimpleNameSyntax>().SelectMany(n => (n.Parent is MemberAccessExpressionSyntax access && access.Name == n
                    && access.Expression is not (ThisExpressionSyntax or BaseExpressionSyntax) ? new[] { LastName(access.Expression) } : own)
                .Select(of => (of, n.Identifier.Text))).ToHashSet();

        private static string LastName(SyntaxNode name) => name switch
        {
            SimpleNameSyntax n => n.Identifier.Text,
            MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
            QualifiedNameSyntax q => q.Right.Identifier.Text,
            _ => "",
        };

        private static bool Has(IEnumerable<AttributeListSyntax> lists, params string[] names) =>
            lists.SelectMany(l => l.Attributes).Any(a => names.Contains(a.Name.ToString()));

        private static bool IsMarked(IEnumerable<AttributeListSyntax> lists) =>
            lists.SelectMany(l => l.Attributes).Any(a => a.Name.ToString() == "Trait"
                && a.ArgumentList?.Arguments.Select(x => (x.Expression as LiteralExpressionSyntax)?.Token.ValueText).SequenceEqual(new[] { "Category", "CodeRules" }) == true);
    }
}
