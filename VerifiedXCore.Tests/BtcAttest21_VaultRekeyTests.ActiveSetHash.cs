using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using LiteDB;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The active validators at a height (asked once a check and twice an apply of every vault move) are kept by that block's hash,
    /// read alone: after a full block, asking again reads no whole block.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task TheActiveValidatorsAtAHeight_ReadTheBlocksHashAlone_NotTheWholeBlock()
        {
            await Start();
            var height = Tip + 1_000;
            var full = new VerifiedXCore.Models.Block
            {
                Height = height, Hash = "a-full-block-" + height, Validator = "v", ChainRefId = "c", Transactions = Enumerable.Range(0, 2_000)
                    .Select(i => new VerifiedXCore.Models.Transaction { Hash = $"t{i}", FromAddress = "a", ToAddress = "b", Amount = 1, Data = new string('x', 500) }).ToList(),
            };
            BlockchainData.GetBlocks().Insert(full);
            try
            {
                Assert.Equal(full.Hash, BlockchainData.GetBlockHashByHeight(height));
                VBTCValidatorRegistry.GetActiveValidatorsAt(height); // the first ask scans the blocks and keeps the answer under the hash
                var before = BlockchainData.WholeBlockReadsForTests;
                for (var i = 0; i < 5; i++) VBTCValidatorRegistry.GetActiveValidatorsAt(height);
                Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
            }
            finally { BlockchainData.GetBlocks().DeleteMany(b => b.Height == height); }
        }

        /// <summary>
        /// A stored block whose hash is damaged is read for the active validators as its whole block gives the hash: one empty or missing is
        /// no hash to keep the answer by, so the blocks are scanned and nothing is kept, and no fault of this node is seen. Whatever else the
        /// row holds gives the same answer or the same throw as a read of the whole block.
        /// </summary>
        [Theory]
        [InlineData("number")]
        [InlineData("list")]
        [InlineData("document")]
        [InlineData("true or false")]
        [InlineData("missing")]
        [InlineData("empty")]
        public async Task TheActiveValidatorsAtABlockWhoseStoredHashIsDamaged_AreReadAsTheWholeBlockGivesIt(string damage)
        {
            await Start();
            var height = Tip + 1_000;
            BlockchainData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = height, Hash = "a-block-" + height, Validator = "v", ChainRefId = "c", Transactions = new System.Collections.Generic.List<VerifiedXCore.Models.Transaction>() });
            try
            {
                var asked = VBTCValidatorRegistry.GetActiveValidatorsAt(height).Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal).ToList();
                var blocks = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);
                var row = blocks.FindOne(Query.EQ("Height", height));
                row["Hash"] = damage switch
                {
                    "number" => new BsonValue(610), "list" => new BsonArray { row["Hash"] }, "document" => new BsonDocument(), "true or false" => new BsonValue(true), "missing" => BsonValue.Null, _ => new BsonValue(""),
                };
                Assert.True(blocks.Update(row));
                static string Outcome(Func<string?> read) { try { return "gives " + (read() ?? "null"); } catch (Exception ex) { return "throws " + ex.GetType().Name; } }
                Assert.Equal(Outcome(() => BlockchainData.GetBlockByHeight(height)?.Hash), Outcome(() => BlockchainData.StoredBlockHashAt(height)));
                if (damage is not ("missing" or "empty")) return;
                using var watch = NodeStateFaultException.Watching();
                var again = VBTCValidatorRegistry.GetActiveValidatorsAt(height).Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal).ToList();
                Assert.Equal(asked, again);
                Assert.Null(watch.Seen);
            }
            finally { BlockchainData.GetBlocks().DeleteMany(b => b.Height == height); }
        }
    }
}
