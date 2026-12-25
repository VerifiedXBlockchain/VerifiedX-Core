using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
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
    }
}
