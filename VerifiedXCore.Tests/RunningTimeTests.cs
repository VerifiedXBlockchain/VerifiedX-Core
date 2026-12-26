using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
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
            var code = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Root(), "VerifiedXCore", file))).GetRoot();
            Assert.Empty(code.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Where(m => m.Name.Identifier.Text is "UtcNow" or "Now" or "Today" or "GetTime" or "GetMillisecondTime" && !m.Expression.ToString().EndsWith("RunningTime", StringComparison.Ordinal))
                .Select(m => $"{file} line {m.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {m}"));
        }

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
