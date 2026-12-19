using System.Collections.Generic;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block's hash was taken over its fields joined with nothing between them, so two blocks whose fields differ (one
    /// field's end moved into the next) had the same hash, and the run digest joined signatures with an unescaped comma.
    /// From BlockHashV2Height each field is written with its length (Block.PreimageV2): blocks that differ in any field have
    /// different hashes. Below the height a block keeps its hash. Through BlockValidatorService.ValidateBlock.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockHashV2Tests : MembershipChainTestBase
    {
        /// <summary>The block with its two last fields as given: the producer's answer and the chain reference, adjacent in the old text.</summary>
        private static Block Shifted(Block b, string answer, string chainRef) => new()
        {
            Height = b.Height, Version = b.Version, PrevHash = b.PrevHash, MerkleRoot = b.MerkleRoot, Timestamp = b.Timestamp,
            NumOfTx = b.NumOfTx, Validator = b.Validator, TotalValidators = b.TotalValidators, ValidatorAnswer = answer, ChainRefId = chainRef,
        };

        [Fact]
        public async Task FromTheHeight_BlocksWhoseFieldsDiffer_HaveDifferentHashes_AndBelowIt_AsBefore()
        {
            var prior = Globals.BlockHashV2Height;
            try
            {
                await Start();
                var block = NextBlock(null, null);
                var a = Shifted(block, "ab", "c");
                var b = Shifted(block, "a", "bc");

                Globals.BlockHashV2Height = long.MaxValue;
                Assert.Equal(a.GetBlockHash(), b.GetBlockHash());                          // below the height: one hash for two blocks
                Globals.BlockHashV2Height = block.Height;
                Assert.NotEqual(a.GetBlockHash(), b.GetBlockHash());

                // A missing field is not an empty one, and the run's signatures are each their own.
                var none = Shifted(block, "a", null!);
                var empty = Shifted(block, "a", "");
                Assert.NotEqual(none.GetBlockHash(), empty.GetBlockHash());
                RecordSignature Sig(string s, string sig) => new() { SignerAddress = s, Signature = sig };
                var one = new CasterMembershipRecord { RecordSeq = 1, RecordHash = "h", Signatures = new List<RecordSignature> { Sig("a", "b,c=d") } };
                var two = new CasterMembershipRecord { RecordSeq = 1, RecordHash = "h", Signatures = new List<RecordSignature> { Sig("a", "b"), Sig("c", "d") } };
                Assert.Equal(Block.MembershipRunDigest(new[] { one }), Block.MembershipRunDigest(new[] { two }));
                Assert.NotEqual(Block.MembershipRunDigestV2(new[] { one }), Block.MembershipRunDigestV2(new[] { two }));
            }
            finally { Globals.BlockHashV2Height = prior; }
        }

        [Fact]
        public async Task FromTheHeight_ABlockHashedTheOldWay_IsRefused_AndOneHashedTheNewWay_IsTaken()
        {
            var prior = Globals.BlockHashV2Height;
            try
            {
                await Start();
                Globals.BlockHashV2Height = long.MaxValue;
                var old = NextBlock(null, null);                                           // hashed as below the height
                Globals.BlockHashV2Height = old.Height;
                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(old), false));

                var current = NextBlock(null, null);
                Assert.Equal(VerifiedXCore.Services.HashingService.GenerateHash(current.PreimageV2()), current.Hash);
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(current), false));

                // Below the height the old hash is the block's.
                Globals.BlockHashV2Height = Tip + 2;
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            }
            finally { Globals.BlockHashV2Height = prior; }
        }
    }
}
