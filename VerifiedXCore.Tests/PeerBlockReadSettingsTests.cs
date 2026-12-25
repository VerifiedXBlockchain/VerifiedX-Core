using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block another node sent is read with <see cref="JsonSecurityHelper.PeerObjectSettings"/>: names such as "$id" and
    /// "$ref" are members like any other, so an entry that refers to another is not built into the same object, and a block
    /// is never served on as many times its own length. An honest block holds no such names and reads as it did.
    /// </summary>
    public class PeerBlockReadSettingsTests
    {
        /// <summary>
        /// Reads of a peer's block that keep the default settings, and why: the block is checked against its own hash and
        /// certificate and only its height and hash are kept; it is never stored or served on.
        /// </summary>
        private static readonly HashSet<string> LeftAsTheyAre = new(StringComparer.Ordinal)
        {
            "Services/VreeService.cs",
        };

        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        /// <summary>Whether a generic argument names a block or a list of blocks.</summary>
        private static bool IsBlocks(TypeSyntax type) => type switch
        {
            IdentifierNameSyntax n => n.Identifier.Text == "Block",
            QualifiedNameSyntax q => IsBlocks(q.Right),
            GenericNameSyntax g => g.TypeArgumentList.Arguments.Count == 1 && IsBlocks(g.TypeArgumentList.Arguments[0]),
            _ => false,
        };

        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryReadOfAPeersBlock_UsesThePeerSettings()
        {
            var root = Path.Combine(Root(), "VerifiedXCore");
            var sep = Path.DirectorySeparatorChar;
            var unsafeReads = new List<string>();
            var reads = 0;
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains(sep + "bin" + sep) || file.Contains(sep + "obj" + sep)) continue;
                var relative = Path.GetRelativePath(root, file).Replace(sep, '/');
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
                foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (call.Expression is not MemberAccessExpressionSyntax { Name: GenericNameSyntax name } || name.Identifier.Text != "DeserializeObject")
                        continue;
                    if (!name.TypeArgumentList.Arguments.Any(IsBlocks))
                        continue;
                    reads++;
                    var args = call.ArgumentList.Arguments;
                    var withPeerSettings = args.Count >= 2 && args[1].Expression.ToString().EndsWith("JsonSecurityHelper.PeerObjectSettings", StringComparison.Ordinal);
                    if (!withPeerSettings && !LeftAsTheyAre.Contains(relative))
                        unsafeReads.Add($"{relative}:{call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
                }
            }

            Assert.True(reads > 5, $"only {reads} reads of a block found: the scan no longer sees them");
            Assert.True(unsafeReads.Count == 0, "read without JsonSecurityHelper.PeerObjectSettings: " + string.Join(", ", unsafeReads));
        }

        [Fact]
        public void AnEntryThatRefersToAnother_IsNotTheSameObject()
        {
            var text = "{\"Height\":1,\"Transactions\":[{\"$id\":\"1\",\"Data\":\"" + new string('d', 1000) + "\"}," + string.Join(",", Enumerable.Repeat("{\"$ref\":\"1\"}", 100)) + "]}";

            var block = JsonConvert.DeserializeObject<Block>(text, JsonSecurityHelper.PeerObjectSettings)!;

            Assert.Equal(101, block.Transactions.Count);
            Assert.Equal(new string('d', 1000), block.Transactions[0].Data);
            Assert.All(block.Transactions.Skip(1), t => Assert.NotSame(block.Transactions[0], t));
            Assert.True(JsonConvert.SerializeObject(block).Length < 101 * 1000);
        }

        [Fact]
        public void AnHonestBlock_ReadsAsItWasWritten()
        {
            var written = new Block
            {
                Height = 7, Validator = "xValidator", PrevHash = new string('p', 64), ChainRefId = "ref", Timestamp = 1_000,
                Transactions = Enumerable.Range(0, 3).Select(i => new Transaction
                {
                    Hash = new string('a', 64), FromAddress = new string('x', 34), ToAddress = new string('y', 34), Amount = 0.00001M, Nonce = i,
                    Data = "{\"$id\":\"1\",\"$ref\":\"1\",\"Function\":\"Transfer()\"}",
                }).ToList(),
            };
            written.MerkleRoot = written.MerkleRootOf();
            written.Hash = written.GetBlockHash();
            var text = JsonConvert.SerializeObject(written);

            var read = JsonConvert.DeserializeObject<Block>(text, JsonSecurityHelper.PeerObjectSettings)!;

            Assert.Equal(text, JsonConvert.SerializeObject(read));
            Assert.Equal(written.Hash, read.GetBlockHash());
            Assert.Equal(written.MerkleRoot, read.MerkleRootOf());
        }
    }
}
