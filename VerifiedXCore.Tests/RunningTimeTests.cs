using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What Bitcoin servers say of a vault is kept for a while, and a balance goes only with what was found before it. A machine's clock can be set back between the two:
    /// then a balance with a withdrawn coin still in it would count as the later one. So those times are the process's own (<see cref="RunningTime"/>).
    /// </summary>
    public class RunningTimeTests
    {
        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        [Theory]
        [Trait("Category", "CodeRules")]
        [InlineData("Bitcoin/ElectrumX/DepositBalanceLookup.cs")]
        [InlineData("Bitcoin/Services/CompletedWithdrawalConfirmation.cs")]
        [InlineData("Bitcoin/Services/VbtcOwnerDepositCheck.cs")]
        [InlineData("Bitcoin/Services/LookupAllowance.cs")]
        public void WhatServersSaidOfAVault_IsNotDatedByTheMachinesClock(string file)
        {
            Assert.Empty(MachinesClock(CodeOf(file)).Select(m => $"{file} line {m.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {m.Parent}"));
        }

        /// <summary>How long a server that failed is not asked goes by it too: with the machine's clock set back by an hour, it would be an hour longer.</summary>
        [Theory]
        [Trait("Category", "CodeRules")]
        [InlineData("GetCandidates")]
        [InlineData("ReportFailure")]
        public void AServersCooldown_IsNotDatedByTheMachinesClock(string method)
        {
            var methods = CodeOf("Bitcoin/ElectrumX/ElectrumServerPool.cs").DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.Text == method).ToList();
            Assert.NotEmpty(methods);
            Assert.Empty(methods.SelectMany(MachinesClock).Select(m => m.Parent!.ToString()));
        }

        [Fact]
        public void TheRuleSeesEachWayToAskTheMachinesClock()
        {
            foreach (var (code, asks) in new[] { ("DateTime.UtcNow", 1), ("UtcNow", 1), ("System.DateTime.Now", 1), ("TimeUtil.GetTime()", 1), ("TimeUtil.GetReserveTime()", 1), ("RunningTime.UtcNow", 0), ("Utilities.RunningTime.UtcNow", 0) })
                Assert.Equal((code, asks), (code, MachinesClock(CSharpSyntaxTree.ParseText($"class C {{ object M() => {code}; }}").GetRoot()).Count()));
        }

        private static SyntaxNode CodeOf(string file) => CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Root(), "VerifiedXCore", file))).GetRoot();

        private static IEnumerable<IdentifierNameSyntax> MachinesClock(SyntaxNode code) => code.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(n => n.Identifier.Text is "UtcNow" or "Now" or "Today" or "GetTime" or "GetMillisecondTime" or "GetReserveTime"
                && !(n.Parent is MemberAccessExpressionSyntax m && m.Name == n && m.Expression.ToString().EndsWith("RunningTime", StringComparison.Ordinal)));

        [Fact]
        public async Task ItOnlyGoesAhead()
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                var last = RunningTime.UtcNow;
                for (var i = 0; i < 200_000; i++)
                {
                    var now = RunningTime.UtcNow;
                    Assert.True(now >= last, $"{now:O} after {last:O}");
                    last = now;
                }
            })));
            var before = RunningTime.UtcNow;
            await Task.Delay(50);
            Assert.InRange(RunningTime.UtcNow - before, TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(30));
        }
    }
}
