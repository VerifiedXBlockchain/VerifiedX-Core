using System.Collections.Generic;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Consensus rules read older blocks from the node's own block store (a validator's registrations, a topic's creation,
    /// the block of a contract's last update, the blocks the path-audit rules start at). A node missing one judged a block
    /// differently from every node holding it. Startup flagged a store whose count did not match its highest height, but the
    /// flag stopped only the console menu: the validator process and the block download had already started. A node whose
    /// store does not hold every height from genesis once now validates, produces and signs no block.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockStoreGapTests : MembershipChainTestBase
    {
        private readonly bool _priorFlag = Globals.DatabaseCorruptionDetected;
        private readonly V _receiver = NewKey();

        public override void Dispose()
        {
            Globals.DatabaseCorruptionDetected = _priorFlag;
            base.Dispose();
        }

        private static void StoreChain(long highest)
        {
            BlockchainData.GetBlocks().DeleteAll();
            for (long h = 0; h <= highest; h++)
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = h, Hash = "b" + h, Transactions = new List<VfxTx>() });
        }

        [Fact]
        public void AStoreIsWholeOnlyWithEveryHeightFromGenesisOnce_AndStartupFlagsAnyOther()
        {
            StoreChain(5);
            Assert.Null(BlockchainData.BlockStoreGap());
            Globals.DatabaseCorruptionDetected = false;
            StartupService.CheckForDuplicateBlocks();
            Assert.False(Globals.DatabaseCorruptionDetected);

            BlockchainData.GetBlocks().DeleteMany(x => x.Height == 3);                         // a block missing
            Assert.NotNull(BlockchainData.BlockStoreGap());
            StartupService.CheckForDuplicateBlocks();
            Assert.True(Globals.DatabaseCorruptionDetected);

            StoreChain(5);
            BlockchainData.GetBlocks().DeleteMany(x => x.Height == 0);                         // no genesis
            Assert.NotNull(BlockchainData.GetBlocks().FindOne(x => x.Height == 5));
            Assert.NotNull(BlockchainData.BlockStoreGap());

            Assert.Null(EmptyStoreGap());
        }

        private static string? EmptyStoreGap()
        {
            BlockchainData.GetBlocks().DeleteAll();
            return BlockchainData.BlockStoreGap();                                                 // a new node: nothing to miss
        }

        private VfxTx Transfer()
        {
            var sender = Casters[0];
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = _receiver.Address, Amount = 1.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.TX, Data = "[\"memo\"]",
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        [Fact]
        public async Task ANodeFlaggedForAStoreWithAGap_ValidatesAndSignsNoBlock_AndTakesItOnceWhole()
        {
            await Start();
            var block = NextBlock(null, null, Transfer());
            var tip = Globals.LastBlock;

            Globals.DatabaseCorruptionDetected = true;                                             // as startup leaves a store with a gap
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Same(tip, Globals.LastBlock);
            Assert.Null(BlockchainData.GetBlockByHeight(block.Height));
            Assert.Null(StateData.GetSpecificAccountStateTrei(_receiver.Address));
            Assert.False(await BlockValidatorService.ValidateBlockForTask(block, true));             // nor produces one

            Globals.DatabaseCorruptionDetected = false;                                            // re-synced and restarted
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Equal(1M, StateData.GetSpecificAccountStateTrei(_receiver.Address)?.Balance);
        }
    }
}
