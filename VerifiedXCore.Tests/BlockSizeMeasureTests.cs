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
    /// measures exactly what its serialized text measures.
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
            Assert.Equal(Serialized(block), BlockStaging.QueueCost(block));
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
            Assert.Equal(int.MaxValue, BlockStaging.QueueCost(new Block()));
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

            Assert.Equal(int.MaxValue, BlockStaging.QueueCost(block));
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
            // Counting stopped under the queue's per-peer budget; the block still costs more than the budget holds.
            Assert.True(capped < Globals.MaxBufferCostPerIP);
            Assert.Equal(int.MaxValue, BlockStaging.QueueCost(block));
        }
    }
}
