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
    /// BlockchainData.GetBlockByHeight reads a block with every transaction in it. Where only the block's hash is used,
    /// BlockchainData.StoredBlockHashAt gives the same answer for the cost of an empty block (or GetBlockHashByHeight, where a stored
    /// block without a hash is this node's own fault and no answer). The places left are named here, each with why it is rare.
    /// </summary>
    [Trait("Category", "CodeRules")]
    public class BlockReadForItsHashTests
    {
        private static readonly Dictionary<string, string> Rare = new(StringComparer.Ordinal)
        {
            ["Data/BlockchainData.cs StoredBlockHashAt"] = "a stored hash that is no text: read as the whole block gives it",
            ["Services/ConsensusMessageFormatter.cs GenesisHash"] = "the first block, kept once read",
            ["Services/ForkCorrectionService.cs HandleForkCorrectionAsync"] = "a caster's correction, which brings a whole block and is checked as one first",
            ["Utilities/BlockRollbackUtility.cs RepairInterruptedEvidenceRollback"] = "at the start after an interrupted rollback: a block that cannot be read stops the repair",
            ["Utilities/ForkRecoveryUtility.cs ReorgToBranchAsync"] = "once, after a reorganisation",
            ["Utilities/ForkRecoveryUtility.cs DeepReorgAsync"] = "once, after a reorganisation",
        };

        [Fact]
        public void ABlockIsNotReadWholeForItsHashAlone()
        {
            var root = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Here()))!, "VerifiedXCore");
            var found = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Text: File.ReadAllText(f)))
                .Where(f => !f.Path.StartsWith("bin/", StringComparison.Ordinal) && !f.Path.StartsWith("obj/", StringComparison.Ordinal) )
                .SelectMany(f => ReadForTheHash(f.Text).Select(member => $"{f.Path} {member}")).GroupBy(p => p).Select(p => p.Count() == 1 ? p.Key : $"{p.Key} ({p.Count()} reads)")
                .OrderBy(p => p, StringComparer.Ordinal).ToList();
            var added = found.Where(p => !Rare.ContainsKey(p)).ToList();
            Assert.True(added.Count == 0, "Ask BlockchainData.StoredBlockHashAt for the hash, the whole block is read for it alone in:" + Environment.NewLine + string.Join(Environment.NewLine, added));
            Assert.Equal(Rare.Keys.OrderBy(p => p, StringComparer.Ordinal), found); // one that is gone leaves the list
        }

        [Theory]
        [InlineData("var hash = BlockchainData.GetBlockByHeight(h)?.Hash;", true)]
        [InlineData("return VerifiedXCore.Data.BlockchainData.GetBlockByHeight(h)!.Hash == other;", true)]
        [InlineData("var b = BlockchainData.GetBlockByHeight(h); return b != null && b.Hash == other;", true)]
        [InlineData("var b = tip.Height == h ? tip : BlockchainData.GetBlockByHeight(h); if (b?.Hash != other) return;", true)]
        [InlineData("Block? b = BlockchainData.GetBlockByHeight(h); if (b is null || string.IsNullOrEmpty(b.Hash)) return;", true)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is { } b && b.Hash == other;", true)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is { Hash: var held } && held == other;", true)]
        [InlineData("return (BlockchainData.GetBlockByHeight(h) ?? tip).Hash == other;", true)]
        [InlineData("Block? b; b = BlockchainData.GetBlockByHeight(h); return b?.Hash == other;", true)]
        [InlineData("Block? b = tip; if (h > 0) { b = BlockchainData.GetBlockByHeight(h); } return b?.Hash == other;", true)]
        [InlineData("return BlockchainData.GetBlockByHash(other)?.Hash == other;", true)]
        [InlineData("return BlockchainData.GetBlocks().FindOne(x => x.Height == h)?.Hash == other;", true)]
        [InlineData("return BlockchainData.GetBlocks().Query().Where(x => x.Height == h).FirstOrDefault()?.Hash == other;", true)]
        [InlineData("var parent = BlockAt(h); return parent == null || parent.Hash != other;", true)]
        [InlineData("return VreeElection.BlockAt(h)?.Hash == other;", true)]
        [InlineData("return bitcoin.BlockAt(h)?.Hash == other;", false)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is { } b && b.Hash == other && b.Timestamp > 0;", false)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is { Hash: var held, Timestamp: > 0 } && held == other;", false)]
        [InlineData("Block? b; b = BlockchainData.GetBlockByHeight(h); if (b?.Hash == other) Take(b);", false)]
        [InlineData("return BlockchainData.GetBlocks().Query().Where(x => x.Height == h).Select(x => new { x.Hash }).FirstOrDefault()?.Hash == other;", false)]
        [InlineData("var b = BlockchainData.GetBlockByHeight(h); return b != null && b.Hash == other && b.Timestamp > 0;", false)]
        [InlineData("var b = BlockchainData.GetBlockByHeight(h); if (b?.Hash == other) Take(b);", false)]
        [InlineData("var b = BlockchainData.GetBlockByHeight(h); return b == null;", false)]
        [InlineData("var txs = BlockchainData.GetBlockByHeight(h)?.Transactions;", false)]
        [InlineData("var hash = BlockchainData.StoredBlockHashAt(h);", false)]
        public void AReadForTheHashAlone_IsFoundHoweverItIsWritten(string code, bool found) =>
            Assert.Equal(found ? new[] { "M" } : Array.Empty<string>(), ReadForTheHash($"class C {{ void M(long h, string other, Block tip) {{ {code} }} }}"));

        private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

        /// <summary>The members that read a whole block and use nothing of it but its hash: at once, in a pattern, or through a local that is only compared with null beside it.</summary>
        private static IEnumerable<string> ReadForTheHash(string text) =>
            CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Where(ReadsAWholeBlock)
                .Where(call => TakesTheHash(call) || Matched(call)?.Subpatterns is { Count: > 0 } parts && parts.All(p => p.NameColon?.Name.Identifier.Text == "Hash")
                    || (LocalOf(call) is { } local && OnlyItsHashIsUsed(call, local)))
                .Select(call => call.Ancestors().Select(a => a switch
                {
                    MethodDeclarationSyntax m => m.Identifier.Text, PropertyDeclarationSyntax p => p.Identifier.Text, ConstructorDeclarationSyntax c => c.Identifier.Text, _ => null,
                }).FirstOrDefault(name => name != null) ?? "a field");

        /// <summary>By height or hash, through the elections' seam, or one row of the block collection that is not projected.</summary>
        private static bool ReadsAWholeBlock(InvocationExpressionSyntax call)
        {
            var (name, of) = call.Expression switch
            {
                MemberAccessExpressionSyntax member => (member.Name.Identifier.Text, member.Expression.ToString()),
                IdentifierNameSyntax alone => (alone.Identifier.Text, ""),
                _ => ("", ""),
            };
            return name switch
            {
                "GetBlockByHeight" or "GetBlockByHash" => true,
                "BlockAt" => of is "" || of.EndsWith("VreeElection", StringComparison.Ordinal),
                "FindOne" or "FindById" or "First" or "FirstOrDefault" or "Single" or "SingleOrDefault" or "Last" or "LastOrDefault" =>
                    of.Contains("GetBlocks()", StringComparison.Ordinal) && !of.Contains(".Select(", StringComparison.Ordinal),
                _ => false,
            };
        }

        /// <summary>The read itself through a <c>!</c>, brackets, or as one side of a choice (<c>? :</c>, <c>??</c>).</summary>
        private static ExpressionSyntax Outermost(ExpressionSyntax read)
        {
            while (read.Parent is PostfixUnaryExpressionSyntax or ParenthesizedExpressionSyntax || read.Parent is ConditionalExpressionSyntax choice && choice.Condition != read
                || read.Parent is BinaryExpressionSyntax either && either.IsKind(SyntaxKind.CoalesceExpression)) read = (ExpressionSyntax)read.Parent;
            return read;
        }

        /// <summary>Whether <c>.Hash</c> or <c>?.Hash</c> is read of an expression.</summary>
        private static bool TakesTheHash(ExpressionSyntax value)
        {
            value = Outermost(value);
            return value.Parent switch
            {
                MemberAccessExpressionSyntax member when member.Expression == value => member.Name.Identifier.Text == "Hash",
                ConditionalAccessExpressionSyntax asked when asked.Expression == value =>
                    asked.WhenNotNull.DescendantNodesAndSelf().OfType<MemberBindingExpressionSyntax>().FirstOrDefault()?.Name.Identifier.Text == "Hash",
                _ => false,
            };
        }

        /// <summary>The <c>{ ... }</c> a read is matched with, or null.</summary>
        private static PropertyPatternClauseSyntax? Matched(ExpressionSyntax read) =>
            Outermost(read).Parent is IsPatternExpressionSyntax { Pattern: RecursivePatternSyntax pattern } ? pattern.PropertyPatternClause : null;

        /// <summary>The local a read is kept in: declared with it, given it later, or named by a <c>{ }</c> pattern.</summary>
        private static string? LocalOf(ExpressionSyntax read)
        {
            read = Outermost(read);
            return read.Parent switch
            {
                EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax } local } => local.Identifier.Text,
                AssignmentExpressionSyntax { Left: IdentifierNameSyntax local } given when given.Right == read => local.Identifier.Text,
                IsPatternExpressionSyntax { Pattern: RecursivePatternSyntax { Designation: SingleVariableDesignationSyntax local } pattern } when pattern.PropertyPatternClause?.Subpatterns.Count is null or 0 => local.Identifier.Text,
                _ => null,
            };
        }

        /// <summary>Every use of the local after the read, in the block that declares it or (declared elsewhere) in the whole member.</summary>
        private static bool OnlyItsHashIsUsed(ExpressionSyntax read, string local)
        {
            var declaredIn = read.Ancestors().OfType<BlockSyntax>().FirstOrDefault(b => b.Statements.OfType<LocalDeclarationStatementSyntax>().Any(s => s.Declaration.Variables.Any(v => v.Identifier.Text == local)));
            var scope = (SyntaxNode?)declaredIn ?? read.Ancestors().OfType<MemberDeclarationSyntax>().First();
            var uses = scope.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(n => n.Identifier.Text == local && n.SpanStart > read.Span.End && !(n.Parent is MemberAccessExpressionSyntax m && m.Name == n) && !(n.Parent is AssignmentExpressionSyntax given && given.Left == n)).ToList();
            return uses.Any(TakesTheHash) && uses.All(n => TakesTheHash(n) || ComparedWithNull(n));
        }

        private static bool ComparedWithNull(ExpressionSyntax use) => use.Parent switch
        {
            BinaryExpressionSyntax compared => compared.Left.IsKind(SyntaxKind.NullLiteralExpression) || compared.Right.IsKind(SyntaxKind.NullLiteralExpression),
            IsPatternExpressionSyntax pattern => pattern.Pattern.DescendantTokens().Any(t => t.IsKind(SyntaxKind.NullKeyword)),
            _ => false,
        };
    }
}
