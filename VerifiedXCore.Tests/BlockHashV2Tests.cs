using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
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

                // A missing field and an empty one are one field (the block store reads each back as the other), and the
                // run's signatures are each their own.
                var none = Shifted(block, "a", null!);
                var empty = Shifted(block, "a", "");
                Assert.Equal(none.GetBlockHash(), empty.GetBlockHash());
                RecordSignature Sig(string s, string sig) => new() { SignerAddress = s, Signature = sig };
                var one = new CasterMembershipRecord { RecordSeq = 1, RecordHash = "h", Signatures = new List<RecordSignature> { Sig("a", "b,c=d") } };
                var two = new CasterMembershipRecord { RecordSeq = 1, RecordHash = "h", Signatures = new List<RecordSignature> { Sig("a", "b"), Sig("c", "d") } };
                Assert.Equal(Block.MembershipRunDigest(new[] { one }), Block.MembershipRunDigest(new[] { two }));
                Assert.NotEqual(Block.MembershipRunDigestV2(new[] { one }), Block.MembershipRunDigestV2(new[] { two }));
            }
            finally { Globals.BlockHashV2Height = prior; }
        }

        /// <summary>
        /// Fixed inputs with their text and hash written out, computed apart from the code (SHA-256 over the UTF-8 text, lower-case
        /// hex): a change to the tag, the order of the fields or how a length is written changes every block hash from the
        /// height, and this fails.
        /// </summary>
        [Fact]
        public void TheVersion2Hash_OfFixedInputs_IsTheOneWrittenHere()
        {
            var prior = (Globals.BlockHashV2Height, Globals.VrfMixHeight, Globals.MembershipChainHeight);
            (Globals.BlockHashV2Height, Globals.VrfMixHeight, Globals.MembershipChainHeight) = (0, 0, 0);
            try
            {
                var block = new Block
                {
                    Height = 1000, Version = 5, PrevHash = "ab", MerkleRoot = "cd", Timestamp = 1_700_000_000, NumOfTx = 2, Validator = "xV",
                    TotalValidators = 3, ValidatorAnswer = "ans", ChainRefId = "c|d", VrfProof = "p", VrfMix = null,
                    MembershipRun = new List<CasterMembershipRecord>
                    {
                        new() { RecordSeq = 7, RecordHash = "rh", Signatures = new List<RecordSignature> { new() { SignerAddress = "s1", Signature = "g;1" } } },
                    },
                };
                const string runDigest = "b16179d00a42733c845a90f3b506336b3499173391d0eb618d66c598c6b5baed";
                Assert.Equal(runDigest, Block.MembershipRunDigestV2(block.MembershipRun));
                Assert.Equal("VFXBLOCK2;4:1000;1:5;2:ab;2:cd;10:1700000000;1:2;2:xV;1:3;3:ans;3:c|d;1:p;-;64:" + runDigest + ";", block.PreimageV2());
                Assert.Equal("98448e8881db500ea60ee509216920511c05b14c6538d74f26efa794bcc97ae0", block.GetBlockHash());
            }
            finally { (Globals.BlockHashV2Height, Globals.VrfMixHeight, Globals.MembershipChainHeight) = prior; }
        }

        /// <summary>
        /// A block as the block store gives it back: put into a collection of the blocks database (the store's own mapper) and
        /// read again, as a node serves a block it holds to a peer that syncs or recovers.
        /// </summary>
        private static Block AsTheBlockStoreGivesItBack(Block block)
        {
            var store = DbContext.DB.GetCollection<Block>("rsrv_blocks_as_stored_test");
            store.DeleteAll();
            store.Insert(Relayed(block));
            return store.FindAll().Single();
        }

        /// <summary>This node holds the four-caster record, pinned as the anchor of a membership chain that starts at the next block.</summary>
        private async Task<CasterMembershipRecord> StartTheChainAtTheNextBlock()
        {
            await Start();
            var anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            Hold(anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            return anchor;
        }

        /// <summary>
        /// From the height, a block whose carried record lists a signer with an empty signature and one with none (entries
        /// the record's check passes over) is taken as its producer relays it and also as the block store gives it back: the
        /// store reads an empty text as none and none as empty, and the hash does not tell them apart, so the copy a node
        /// serves from its store keeps the block's hash.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ABlockWithEmptyOrMissingRunEntries_ReadBackFromTheBlockStore_IsTaken()
        {
            var prior = Globals.BlockHashV2Height;
            try
            {
                var anchor = await StartTheChainAtTheNextBlock();
                Globals.BlockHashV2Height = Tip + 1;
                var demotion = Next(anchor, Casters.Take(3), "Demotion", Casters[3].Address, 60);
                demotion.Signatures.Add(new RecordSignature { SignerAddress = demotion.Signatures[0].SignerAddress, Signature = "" });
                demotion.Signatures.Add(new RecordSignature { SignerAddress = demotion.Signatures[1].SignerAddress, Signature = null! });
                var block = NextBlock(null, new List<CasterMembershipRecord> { anchor, demotion });

                var served = AsTheBlockStoreGivesItBack(block);
                Assert.Equal(block.Hash, served.GetBlockHash());
                Assert.True(await BlockValidatorService.ValidateBlock(served, false));
                Assert.Equal(block.Hash, BlockchainData.GetBlockByHeight(block.Height)!.Hash);
            }
            finally { Globals.BlockHashV2Height = prior; }
        }

        /// <summary>
        /// No signature list counts as an empty one, as the block store reads a missing list back: the run digest is the same,
        /// and a block carrying a record with no list has, read back from the store, the hash it was made with.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ARecordWithNoSignatureList_HashesAsAnEmptyOne_AndKeepsItsHashThroughTheBlockStore()
        {
            var prior = Globals.BlockHashV2Height;
            try
            {
                await Start();
                Globals.MembershipChainHeight = Tip + 1;
                Globals.BlockHashV2Height = Tip + 1;
                CasterMembershipRecord Unsigned(List<RecordSignature>? signatures) => new() { RecordSeq = 4, RecordHash = "rh", Signatures = signatures! };
                Assert.Equal(Block.MembershipRunDigestV2(new[] { Unsigned(new List<RecordSignature>()) }), Block.MembershipRunDigestV2(new[] { Unsigned(null) }));

                var block = NextBlock(null, new List<CasterMembershipRecord> { Unsigned(null) });
                var served = AsTheBlockStoreGivesItBack(block);
                Assert.NotNull(served.MembershipRun![0].Signatures);                              // the store's reading: an empty list
                Assert.Equal(block.Hash, served.GetBlockHash());
            }
            finally { Globals.BlockHashV2Height = prior; }
        }

        /// <summary>
        /// A block with no transactions has an empty merkle root, which the block store would read back as none. Such a block
        /// is never taken, so never stored or served: it carries no coinbase transaction, and block validation refuses it at
        /// that check, whatever the hash version.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABlockWithNoTransactions_IsRefusedAtTheCoinbaseCheck(bool fromTheHeight)
        {
            var prior = Globals.BlockHashV2Height;
            try
            {
                await Start();
                Globals.BlockHashV2Height = fromTheHeight ? Tip + 1 : long.MaxValue;
                var block = NextBlock(null, null);
                block.Transactions = new List<Transaction>();
                block.NumOfTx = 0;
                block.MerkleRoot = block.MerkleRootOf();
                block.Hash = block.GetBlockHash();
                block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);
                Assert.Equal("", block.MerkleRoot);

                var since = System.DateTime.UtcNow;
                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                Assert.Equal(new[] { "BlockValidatorService.ValidateBlock()-12" }, StepsSince(since));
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
