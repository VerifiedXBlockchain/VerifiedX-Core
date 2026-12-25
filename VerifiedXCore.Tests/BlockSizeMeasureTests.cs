using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A received block's size is measured by counting the bytes of its serialization as they are written, without
    /// keeping them, and counting stops once the block is larger than any block may be. A block within the limit
    /// measures exactly what its serialized text measures. What a received block costs the queue's budgets is the memory
    /// the decoded block holds, counted from its fields without writing it out.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockSizeMeasureTests : IDisposable
    {
        private readonly int _priorMaxBlockSize = Globals.MaxBlockSizeBytes;

        public BlockSizeMeasureTests() { Globals.MaxBlockSizeBytes = 10_485_760; }
        public void Dispose() { Globals.MaxBlockSizeBytes = _priorMaxBlockSize; }

        private static Block BlockOf(IEnumerable<Transaction> transactions) => new()
        {
            Height = 10, Hash = "h", PrevHash = "p", Validator = "xValidator", ValidatorSignature = "sig",
            ChainRefId = Data.BlockchainData.ChainRef, StateRoot = "s", MerkleRoot = "m", Transactions = transactions.ToList(),
        };

        private static long Serialized(Block block) => Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(block));

        [Fact]
        public void BlockWithinTheLimit_MeasuresExactlyItsSerializedText()
        {
            var block = BlockOf(Enumerable.Range(0, 200).Select(i => new Transaction
            {
                Hash = $"hash{i}", FromAddress = "xFrom", ToAddress = "xTo", Amount = 1.5M + i, Fee = 0.00001M, Nonce = i,
                // Quotes, escapes, two- and three-byte characters, and a character outside the basic plane.
                Data = "{\"k\":\"line\\nbreak \\\"q\\\" ñ é 漢字 \U0001F600\"}",
                Signature = "sig",
            }));

            Assert.Equal(Serialized(block), BlockStaging.LocalSize(block));
        }

        [Fact]
        public void TextEndingInHalfACharacter_MeasuresAsItsSerializedTextDoes()
        {
            var block = BlockOf(new[] { new Transaction { Data = "tail \uD83D", Hash = "\uD83D\uD83D\uDE00\uDE00" } });
            block.StateRoot = "\uD83D";

            Assert.Equal(Serialized(block), BlockStaging.LocalSize(block));
        }

        [Fact]
        public void EmptyAndMissingParts_MeasureAsBefore()
        {
            Assert.Equal(0, BlockStaging.LocalSize(null));
            Assert.Equal(1024, BlockStaging.QueueCost(null));
            // A block that cannot be serialized (no transaction list) has no size and is over every limit.
            Assert.Equal(long.MaxValue, BlockStaging.LocalSize(new Block()));
            Assert.Equal(1024, BlockStaging.QueueCost(new Block()));
        }

        [Fact]
        public void BlockOfVeryManyEmptyTransactions_IsFoundOversizeWithoutBeingSerializedWhole()
        {
            // What fits in one gossip message: each empty transaction is 3 bytes there and over 200 serialized here.
            var block = BlockOf(Enumerable.Range(0, 392_845).Select(_ => new Transaction()));

            // Warm the serializer's type caches so the measurement below is of this block alone.
            BlockStaging.LocalSize(BlockOf(new[] { new Transaction() }));
            var before = GC.GetAllocatedBytesForCurrentThread();
            var size = BlockStaging.LocalSize(block);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(size > Globals.MaxBlockSizeBytes, $"measured {size}");
            Assert.True(size < Globals.MaxBlockSizeBytes + 1_000_000, $"counting went on to {size}");
            // The whole text is some 90 MB, and several times that in memory; nothing near it is allocated.
            Assert.True(allocated < 40_000_000, $"allocated {allocated} bytes");

            Assert.True(BlockStaging.QueueCost(block) > Globals.MaxPeerRequestBytesPerIP);
            Assert.False(BlockStaging.PassesGossipPreChecks(block, out var reason));
            Assert.Contains("exceeds", reason);
            Assert.False(InputValidationHelper.ValidateBlockSize(block).IsValid);
        }

        [Fact]
        public void LimitFollowsTheConfiguredBlockSize_AndItsDefaultWhenUnset()
        {
            var block = BlockOf(Enumerable.Range(0, 20_000).Select(_ => new Transaction()));
            var whole = Serialized(block);

            Globals.MaxBlockSizeBytes = 0; // unset: the 10 MB default
            Assert.Equal(whole, BlockStaging.LocalSize(block));

            Globals.MaxBlockSizeBytes = 1_000_000;
            var capped = BlockStaging.LocalSize(block);
            Assert.InRange(capped, 1_000_001, whole - 1);
        }

        [Fact]
        public void QueueCost_IsTheMemoryTheDecodedBlockHolds()
        {
            // One transaction of a million characters: two million bytes once decoded, whatever it was on the wire.
            var data = new string('d', 1_000_000);
            var big = BlockOf(new[] { new Transaction { Data = data } });
            Assert.InRange(BlockStaging.QueueCost(big), sizeof(char) * data.Length, sizeof(char) * data.Length + 4096);

            // Every object counts for what it takes with no text in it at all.
            var empty = BlockOf(Enumerable.Empty<Transaction>());
            var many = BlockOf(Enumerable.Range(0, 6_000).Select(_ => new Transaction()));
            Assert.Equal(BlockStaging.QueueCost(empty) + 6_000 * BlockStaging.HeldObjectBytes, BlockStaging.QueueCost(many));
            many.Transactions[7] = null!;
            many.MembershipRun = Enumerable.Range(0, 1_000).Select(_ => new CasterMembershipRecord()).ToList();
            many.ConsensusCertificate = new ConsensusCertificate { Attestations = Enumerable.Range(0, 1_000).Select(_ => new CasterAttestation()).ToList() };
            Assert.True(BlockStaging.QueueCost(many) >= BlockStaging.QueueCost(empty) + 8_000 * BlockStaging.HeldObjectBytes);
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void QueueCost_CountsEveryTextOfABlock()
        {
            const int chars = 10_000;
            var texts = 0;
            object Filled(Type type)
            {
                var made = Activator.CreateInstance(type)!;
                foreach (var p in type.GetProperties().Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
                {
                    var of = p.PropertyType;
                    if (of == typeof(string)) { p.SetValue(made, new string('t', chars)); texts++; }
                    else if (of.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(of))
                    {
                        var entry = of.GetGenericArguments()[0];
                        var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(entry))!;
                        if (entry == typeof(string)) { list.Add(new string('t', chars)); texts++; }
                        else list.Add(Filled(entry));
                        p.SetValue(made, list);
                    }
                    else if (of.IsClass && of.Namespace == typeof(Block).Namespace) p.SetValue(made, Filled(of));
                }
                return made;
            }

            var block = (Block)Filled(typeof(Block));

            // The block's own, its transactions', its certificate's with its witnesses', and its records' with their lists'.
            Assert.True(texts >= 40, $"{texts} texts");
            Assert.True(BlockStaging.QueueCost(block) >= (long)texts * sizeof(char) * chars, $"{texts} texts cost {BlockStaging.QueueCost(block)}");
        }

        [Fact]
        public void QueueCost_OfABlockOfManyEmptyTransactions_WritesNothingOut()
        {
            // As many empty transactions as one message to a hub may hold objects: counted, never serialized.
            var block = BlockOf(Enumerable.Range(0, PeerReplyLimits.Requests.MaxContainers).Select(_ => new Transaction()));
            BlockStaging.QueueCost(block);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var cost = BlockStaging.QueueCost(block);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(allocated < 4096, $"allocated {allocated} bytes");
            // What it holds is more than one peer's budget: it is refused by the queue, and no size is measured for it.
            Assert.True(cost > Globals.MaxPeerRequestBytesPerIP);
        }

        [Fact]
        public void QueueCost_OfTheLargestBlockAProducerBuilds_FitsOnePeersBudget()
        {
            // A megabyte of pool, as a producer takes it (MempoolSizeUtility), in the most and in the fewest transactions.
            static Transaction Tx(int dataChars) => new()
            {
                Hash = new string('a', 64), FromAddress = new string('x', 34), ToAddress = new string('y', 34),
                Signature = new string('s', 190), Data = new string('d', dataChars), Amount = 1.5M, Fee = 0.00001M,
            };
            Block Megabyte(int dataChars)
            {
                var one = JsonConvert.SerializeObject(Tx(dataChars)).Length;
                return BlockOf(Enumerable.Range(0, 1024 * 1024 / one).Select(_ => Tx(dataChars)));
            }

            foreach (var block in new[] { Megabyte(0), Megabyte(2_000), Megabyte(LedgerIntegrityRules.DefaultMaxTxSizeBytes - 1024), Megabyte(Globals.MaxVbtcVaultTxSizeBytes - 1024) })
            {
                block.ConsensusCertificate = new ConsensusCertificate
                {
                    Attestations = Enumerable.Range(0, 5).Select(i => new CasterAttestation { CasterAddress = new string('c', 34), Signature = new string('s', 190), Text = new string('t', 512) }).ToList(),
                };
                Assert.InRange(BlockStaging.QueueCost(block), 1024, Globals.MaxPeerRequestBytesPerIP / 4);
            }
        }
    }
}
