using VerifiedXCore.Models;

namespace VerifiedXCore.Tests
{
    internal static class BlockRootForTests
    {
        /// <summary>The merkle root of a whole block's transactions, at the block's own height.</summary>
        public static string MerkleRootOf(this Block block) => Block.MerkleRootOf(block.Height, block.Transactions)!;
    }
}
