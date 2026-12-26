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
    /// Whoever connects to a hub that asks for a signature has it checked, and is turned away when it is wrong, before the hub reads
    /// an account for them or remembers their signature: both cost the node something, and anyone can connect. Read from the hubs'
    /// own code, whichever file declares one.
    /// </summary>
    [Trait("Category", "CodeRules")]
    public class PreAuthenticationDoSTests
    {
        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") => Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        /// <summary>The node's own source files, by their path under the node's folder.</summary>
        internal static Dictionary<string, string> NodeSource()
        {
            var node = Path.Combine(Root(), "VerifiedXCore");
            var files = Directory.EnumerateFiles(node, "*.cs", SearchOption.AllDirectories)
                .Select(x => (Path: x, Name: Path.GetRelativePath(node, x).Replace('\\', '/')))
                .Where(x => !x.Name.StartsWith("bin/", StringComparison.Ordinal) && !x.Name.StartsWith("obj/", StringComparison.Ordinal))
                .ToDictionary(x => x.Name, x => File.ReadAllText(x.Path));
            Assert.True(files.Count > 500, $"{files.Count} source files found in {node}");
            return files;
        }

        private static bool ChecksTheSignature(InvocationExpressionSyntax call) => call.Expression.ToString().EndsWith("SignatureService.VerifySignature", StringComparison.Ordinal);

        /// <summary>What only somebody who has shown a right signature may make the node do.</summary>
        private static bool IsForTheAuthenticated(InvocationExpressionSyntax call)
        {
            var name = call.Expression.ToString();
            return name.Contains("StateData.", StringComparison.Ordinal) || name.Contains("StateTrei.", StringComparison.Ordinal)
                || name.EndsWith("ConsensusRequestAuth.TryConsume", StringComparison.Ordinal);
        }

        /// <summary>Why a hub's connect method does not turn a wrong signature away first; null when it does, or asks for none.</summary>
        private static string? OutOfOrder(MethodDeclarationSyntax connect, out bool asksForASignature)
        {
            var calls = connect.DescendantNodes().OfType<InvocationExpressionSyntax>().OrderBy(x => x.SpanStart).ToList();
            var check = calls.FirstOrDefault(ChecksTheSignature);
            asksForASignature = check != null;
            if (check == null) return null;

            var statement = check.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>();
            var verdict = statement?.Declaration.Variables.Single().Identifier.Text;
            var next = statement?.Parent?.ChildNodes().SkipWhile(x => x != statement).Skip(1).FirstOrDefault();
            if (next is not IfStatementSyntax refusal || refusal.Condition.ToString() != "!" + verdict || !refusal.Statement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any())
                return "a wrong signature is not turned away right after it is checked";
            var early = calls.FirstOrDefault(x => x.SpanStart < refusal.Span.End && IsForTheAuthenticated(x));
            return early == null ? null : $"{early.Expression} runs before a wrong signature is turned away";
        }

        private static IEnumerable<(string Hub, MethodDeclarationSyntax Connect)> ConnectMethods(string source) =>
            CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Where(x => x.Identifier.Text == "OnConnectedAsync" && x.Modifiers.Any(SyntaxKind.OverrideKeyword))
                .Select(x => (x.FirstAncestorOrSelf<ClassDeclarationSyntax>()!.Identifier.Text, x));

        [Fact]
        public void EveryHubThatAsksForASignature_TurnsAWrongOneAway_BeforeItReadsAnAccountOrRemembersTheSignature()
        {
            var asking = new List<string>();
            foreach (var (file, source) in NodeSource().Where(x => x.Value.Contains("OnConnectedAsync", StringComparison.Ordinal)))
                foreach (var (hub, connect) in ConnectMethods(source))
                {
                    var why = OutOfOrder(connect, out var asks);
                    Assert.True(why == null, $"{file}, {hub}: {why}");
                    if (asks) asking.Add(hub);
                }

            foreach (var hub in new[] { "ConsensusServer", "P2PAdjServer", "P2PBlockcasterServer", "P2PValidatorServer" })
                Assert.Contains(hub, asking);
        }

        /// <summary>The rule itself: each way a hub could be turned around is told.</summary>
        [Theory]
        [InlineData("var ok = SignatureService.VerifySignature(a, m, s); if (!ok) { return; } var x = StateData.GetSpecificAccountStateTrei(a);", null)]
        [InlineData("var x = StateData.GetSpecificAccountStateTrei(a); var ok = SignatureService.VerifySignature(a, m, s); if (!ok) { return; }", "StateData.GetSpecificAccountStateTrei runs before")]
        [InlineData("if (!ConsensusRequestAuth.TryConsume(s, now)) return; var ok = SignatureService.VerifySignature(a, m, s); if (!ok) return;", "ConsensusRequestAuth.TryConsume runs before")]
        [InlineData("var ok = SignatureService.VerifySignature(a, m, s); var x = StateData.GetSpecificAccountStateTrei(a); if (!ok) return;", "not turned away right after")]
        [InlineData("var ok = SignatureService.VerifySignature(a, m, s); if (!ok) { Log(); } var x = StateData.GetSpecificAccountStateTrei(a);", "not turned away right after")]
        public void AHubThatIsTurnedAround_IsTold(string body, string? why)
        {
            var (_, connect) = Assert.Single(ConnectMethods($"class H : Hub {{ public override async Task OnConnectedAsync() {{ {body} }} }}"));
            var told = OutOfOrder(connect, out var asks);
            Assert.True(asks);
            if (why == null) Assert.Null(told);
            else Assert.Contains(why, told);
        }
    }
}
