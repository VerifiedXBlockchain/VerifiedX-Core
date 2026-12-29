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
    /// block without a hash is this node's own fault and no answer). Where only its time is used, BlockchainData.StoredBlockTimeAt
    /// does the same. The places left are named here, each with why it is rare.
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

        private static readonly Dictionary<string, string> RareForTheTime = new(StringComparer.Ordinal)
        {
            ["Data/BlockchainData.cs StoredBlockTimeAt"] = "a stored time that is missing or no number: read as the whole block gives it",
        };

        [Fact]
        public void ABlockIsNotReadWholeForItsHashAlone() => OnlyWhereItIsRare("Hash", "BlockchainData.StoredBlockHashAt for the hash", Rare);

        [Fact]
        public void ABlockIsNotReadWholeForItsTimeAlone() => OnlyWhereItIsRare("Timestamp", "BlockchainData.StoredBlockTimeAt for the time", RareForTheTime);

        private static readonly Dictionary<string, string> HandedOn = new(StringComparer.Ordinal)
        {
            ["P2P/P2PServer.cs SendBlockList"] = "serves the blocks",
            ["Services/CasterSeatService.cs ResumeAttemptAsync"] = "reads their certificates",
            ["Services/VreeElection.cs a field"] = "the elections' seam, whose calls are looked at as such",
        };

        /// <summary>
        /// A look-up of whole blocks handed to another member is called there under a name of its own, where what is used of the block is not
        /// seen by the tests above: each is named here, with what its reader uses. One that uses the time alone takes StoredBlockTimeAt.
        /// </summary>
        [Fact]
        public void AWholeBlockLookUpHandedOn_IsNamedHere() =>
            Assert.Equal(HandedOn.Keys.OrderBy(p => p, StringComparer.Ordinal), FoundInTheSource(LookUpsHandedOn));

        [Theory]
        [InlineData("Ask(h, BlockchainData.GetBlockByHeight);", true)]
        [InlineData("Ask(h, VreeElection.BlockAt);", true)]
        [InlineData("Func<long, Block?> at = GetBlockByHeight;", true)]
        [InlineData("at = BlockchainData.GetBlockByHeight;", true)]
        [InlineData("Ask(h, x => BlockchainData.GetBlockByHeight(x));", true)] // what is used of the block is seen no better than without the lambda
        [InlineData("Ask(h, x => { return (BlockAt(x))!; });", true)]
        [InlineData("Ask(h, (Func<long, Block?>)BlockchainData.GetBlockByHeight);", true)]
        [InlineData("Ask(h, (BlockchainData.GetBlockByHeight));", true)]
        [InlineData("return BlockchainData.GetBlockByHeight;", true)]
        [InlineData("Func<long, Block?> At() => BlockchainData.GetBlockByHeight;", true)]
        [InlineData("var all = new Func<long, Block?>[] { GetBlockByHeight };", true)]
        [InlineData("var all = new List<Func<long, Block?>> { GetBlockByHeight };", true)]
        [InlineData("Ask(h, given ?? GetBlockByHeight);", true)]
        [InlineData("Ask(h, h > 0 ? given : GetBlockByHeight);", true)]
        [InlineData("var time = BlockAt.Invoke(h)?.Timestamp;", true)]
        [InlineData("Ask(h, at: BlockAt);", true)]
        [InlineData("Ask(h, BlockchainData.StoredBlockTimeAt);", false)]
        [InlineData("Ask(BlockchainData.GetBlockByHeight(h));", false)]
        [InlineData("Ask(h, x => BlockchainData.GetBlockByHeight(x)?.Transactions);", false)]
        [InlineData("Log(nameof(BlockchainData.GetBlockByHeight));", false)]
        [InlineData("Ask(h, BlockAt: given);", false)]
        [InlineData("BlockAt = given;", false)]
        public void ALookUpHandedOn_IsFound(string code, bool found) =>
            Assert.Equal(found ? new[] { "M" } : Array.Empty<string>(), LookUpsHandedOn($"class C {{ void M(long h) {{ {code} }} }}"));

        /// <summary>The members with a look-up that is not called there, or is all a lambda does.</summary>
        private static IEnumerable<string> LookUpsHandedOn(string text) =>
            CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>().Where(n => n.Identifier.Text is "GetBlockByHeight" or "GetBlockByHash" or "BlockAt")
                .Select(n => n.Parent is MemberAccessExpressionSyntax of && of.Name == n ? (ExpressionSyntax)of : n)
                .Where(e => e.Parent switch
                {
                    InvocationExpressionSyntax call => Outermost(call).Parent is LambdaExpressionSyntax or ReturnStatementSyntax { Parent.Parent: LambdaExpressionSyntax },
                    NameColonSyntax or NameEqualsSyntax => false,
                    AssignmentExpressionSyntax given => given.Right == e,
                    ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } } => false,
                    _ => true,
                }).Select(MemberOf);

        private static List<string> FoundInTheSource(Func<string, IEnumerable<string>> members)
        {
            var root = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Here()))!, "VerifiedXCore");
            return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Text: File.ReadAllText(f)))
                .Where(f => !f.Path.StartsWith("bin/", StringComparison.Ordinal) && !f.Path.StartsWith("obj/", StringComparison.Ordinal))
                .SelectMany(f => members(f.Text).Select(member => $"{f.Path} {member}")).GroupBy(p => p).Select(p => p.Count() == 1 ? p.Key : $"{p.Key} ({p.Count()} reads)")
                .OrderBy(p => p, StringComparer.Ordinal).ToList();
        }

        private static void OnlyWhereItIsRare(string field, string ask, Dictionary<string, string> rare)
        {
            var found = FoundInTheSource(text => ReadForAlone(text, field));
            var added = found.Where(p => !rare.ContainsKey(p)).ToList();
            Assert.True(added.Count == 0, $"Ask {ask}, the whole block is read for it alone in:" + Environment.NewLine + string.Join(Environment.NewLine, added));
            Assert.Equal(rare.Keys.OrderBy(p => p, StringComparer.Ordinal), found); // one that is gone leaves the list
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
        [InlineData("return BlockchainData.GetBlockByHeight(h) is not { } b || b.Hash != other;", true)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is Block b && b.Hash == other;", true)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is not Block b || b.Hash != other;", true)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is var b && b?.Hash == other;", true)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is not { Hash: \"\" };", true)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is { Hash: var held } b && b != null && held == other;", true)]
        [InlineData("Block? b = null; while (h-- > 0) { if (b?.Hash == other) return; b = BlockchainData.GetBlockByHeight(h); }", true)]
        [InlineData("tip = BlockchainData.GetBlockByHeight(h); return tip?.Hash == other;", true)]
        [InlineData("return bitcoin.BlockAt(h)?.Hash == other;", false)]
        [InlineData("if (BlockchainData.GetBlockByHeight(h) is { Hash: var held } b && held == other) Take(b);", false)]
        [InlineData("if (BlockchainData.GetBlockByHeight(h) is not Block b || b.Hash != other) return; Take(b);", false)]
        [InlineData("_kept = BlockchainData.GetBlockByHeight(h); return _kept?.Hash == other;", false)]        // a field: used elsewhere
        [InlineData("given = BlockchainData.GetBlockByHeight(h); return given?.Hash == other;", false)]        // the caller's
        [InlineData("Block? b = null; while (h-- > 0) { if (b != null) Take(b); b = BlockchainData.GetBlockByHeight(h); if (b?.Hash == other) return; }", false)]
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
            Assert.Equal(found ? new[] { "M" } : Array.Empty<string>(), ReadForAlone($"class C {{ Block? _kept; void M(long h, string other, Block tip, out Block? given) {{ {code} }} }}", "Hash"));

        [Theory]
        [InlineData("return BlockchainData.GetBlockByHeight(h)?.Timestamp ?? 0;", true)]
        [InlineData("var b = BlockchainData.GetBlockByHeight(h); if (b != null) wait = now - b.Timestamp;", true)]
        [InlineData("var b = BlockchainData.GetBlockByHeight(h); if (b == null) { hi = h - 1; continue; } if (b.Timestamp <= other) lo = h;", true)]
        [InlineData("return BlockAt(h + 1)?.Timestamp is { } next ? Math.Max(next, BlockAt(h + 2)?.Timestamp ?? next) : null;", true, 2)]
        [InlineData("return BlockchainData.GetBlockByHeight(h) is { Timestamp: > 0 };", true)]
        [InlineData("return BlockchainData.GetBlockByHeight(h)?.Hash == other;", false)]
        [InlineData("var b = BlockchainData.GetBlockByHeight(h); return b != null && b.Hash == other && b.Timestamp > 0;", false)]
        [InlineData("var b = BlockchainData.GetBlockByHeight(h); if (b.Timestamp > end) break; Take(b.Transactions);", false)]
        [InlineData("return BlockchainData.StoredBlockTimeAt(h) ?? 0;", false)]
        public void AReadForTheTimeAlone_IsFoundHoweverItIsWritten(string code, bool found, int times = 1) =>
            Assert.Equal(found ? Enumerable.Repeat("M", times) : Array.Empty<string>(), ReadForAlone($"class C {{ void M(long h, long other, Block tip) {{ {code} }} }}", "Timestamp"));

        private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

        /// <summary>The members that read a whole block and use nothing of it but this field: at once, in a pattern, or through a local that is only compared with null beside it.</summary>
        private static IEnumerable<string> ReadForAlone(string text, string field) =>
            CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Where(ReadsAWholeBlock)
                .Where(call => Takes(call, field) || Matched(call)?.Subpatterns is { Count: > 0 } parts && parts.All(p => p.NameColon?.Name.Identifier.Text == field)
                        && (Named(PatternOf(call)) is not { } named || NothingElseIsUsed(call, named, field, orNothing: true))
                    || (LocalOf(call) is { } local && NothingElseIsUsed(call, local, field)))
                .Select(MemberOf);

        private static string MemberOf(SyntaxNode node) => node.Ancestors().Select(a => a switch
        {
            MethodDeclarationSyntax m => m.Identifier.Text, PropertyDeclarationSyntax p => p.Identifier.Text, ConstructorDeclarationSyntax c => c.Identifier.Text, _ => null,
        }).FirstOrDefault(name => name != null) ?? "a field";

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

        /// <summary>Whether the field is read of an expression, as in <c>.Hash</c> or <c>?.Hash</c>.</summary>
        private static bool Takes(ExpressionSyntax value, string field)
        {
            value = Outermost(value);
            return value.Parent switch
            {
                MemberAccessExpressionSyntax member when member.Expression == value => member.Name.Identifier.Text == field,
                ConditionalAccessExpressionSyntax asked when asked.Expression == value =>
                    asked.WhenNotNull.DescendantNodesAndSelf().OfType<MemberBindingExpressionSyntax>().FirstOrDefault()?.Name.Identifier.Text == field,
                _ => false,
            };
        }

        /// <summary>The pattern a read is matched with, or null: of <c>is not</c> the one after the <c>not</c>.</summary>
        private static PatternSyntax? PatternOf(ExpressionSyntax read)
        {
            var pattern = (Outermost(read).Parent as IsPatternExpressionSyntax)?.Pattern;
            while (pattern is UnaryPatternSyntax or ParenthesizedPatternSyntax) pattern = pattern is UnaryPatternSyntax not ? not.Pattern : ((ParenthesizedPatternSyntax)pattern).Pattern;
            return pattern;
        }

        /// <summary>The <c>{ ... }</c> a read is matched with, or null.</summary>
        private static PropertyPatternClauseSyntax? Matched(ExpressionSyntax read) => (PatternOf(read) as RecursivePatternSyntax)?.PropertyPatternClause;

        /// <summary>The local a pattern names, or null.</summary>
        private static string? Named(PatternSyntax? pattern) => (pattern switch
        {
            RecursivePatternSyntax { Designation: SingleVariableDesignationSyntax local } => local,
            DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax local } => local,
            VarPatternSyntax { Designation: SingleVariableDesignationSyntax local } => local,
            _ => null,
        })?.Identifier.Text;

        /// <summary>The local a read is kept in: declared with it, given it later, or named by a pattern that asks nothing of the block.</summary>
        private static string? LocalOf(ExpressionSyntax read)
        {
            read = Outermost(read);
            return read.Parent switch
            {
                EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax } local } => local.Identifier.Text,
                AssignmentExpressionSyntax { Left: IdentifierNameSyntax local } given when given.Right == read && IsTheMembersOwn(local) => local.Identifier.Text,
                IsPatternExpressionSyntax when Matched(read)?.Subpatterns.Count is null or 0 => Named(PatternOf(read)),
                _ => null,
            };
        }

        /// <summary>Whether a name is a local of its member or a parameter it was given by value. A field or an <c>out</c> one is used where these tests do not look.</summary>
        private static bool IsTheMembersOwn(IdentifierNameSyntax name) => name.Ancestors().OfType<MemberDeclarationSyntax>().First().DescendantNodes().Any(n => n switch
        {
            VariableDeclaratorSyntax { Parent.Parent: not BaseFieldDeclarationSyntax } local => local.Identifier.Text == name.Identifier.Text,
            SingleVariableDesignationSyntax local => local.Identifier.Text == name.Identifier.Text,
            ParameterSyntax given => given.Identifier.Text == name.Identifier.Text && !given.Modifiers.Any(m => m.IsKind(SyntaxKind.OutKeyword) || m.IsKind(SyntaxKind.RefKeyword)),
            _ => false,
        });

        /// <summary>
        /// Every use of the local after the read, or before it in a loop they share, in the block that declares it or (declared elsewhere) in
        /// the whole member. With <paramref name="orNothing"/> it need not be used at all.
        /// </summary>
        private static bool NothingElseIsUsed(ExpressionSyntax read, string local, string field, bool orNothing = false)
        {
            var declaredIn = read.Ancestors().OfType<BlockSyntax>().FirstOrDefault(b => b.Statements.OfType<LocalDeclarationStatementSyntax>().Any(s => s.Declaration.Variables.Any(v => v.Identifier.Text == local)));
            var scope = (SyntaxNode?)declaredIn ?? read.Ancestors().OfType<MemberDeclarationSyntax>().First();
            var loop = read.Ancestors().TakeWhile(a => a != scope).LastOrDefault(a => a is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax);
            var uses = scope.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(n => n.Identifier.Text == local && (n.SpanStart > read.Span.End || loop?.Span.Contains(n.Span) == true)
                    && !(n.Parent is MemberAccessExpressionSyntax m && m.Name == n) && !(n.Parent is AssignmentExpressionSyntax given && given.Left == n)).ToList();
            return (orNothing || uses.Any(n => Takes(n, field))) && uses.All(n => Takes(n, field) || ComparedWithNull(n));
        }

        private static bool ComparedWithNull(ExpressionSyntax use) => use.Parent switch
        {
            BinaryExpressionSyntax compared => compared.Left.IsKind(SyntaxKind.NullLiteralExpression) || compared.Right.IsKind(SyntaxKind.NullLiteralExpression),
            IsPatternExpressionSyntax pattern => pattern.Pattern.DescendantTokens().Any(t => t.IsKind(SyntaxKind.NullKeyword)),
            _ => false,
        };
    }
}
