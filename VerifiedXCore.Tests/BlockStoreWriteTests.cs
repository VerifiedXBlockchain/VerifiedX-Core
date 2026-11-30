using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block's state is applied only when the block is stored. BlockchainData.AddBlock moved the tip before it wrote the
    /// block, and a failed write was logged and swallowed (by the store's write wrapper, and again by AddBlock), so the caller
    /// applied the state of a block the node did not hold: its state ran ahead of its stored chain. A block already stored
    /// at its height was passed over the same way, and its state applied again. Both are now refused, with the tip, the
    /// state and the store as they were. Through BlockValidatorService.ValidateBlock at the synced tip.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockStoreWriteTests : MembershipChainTestBase
    {
        private readonly V _receiver = NewKey();

        public override void Dispose()
        {
            BlockchainData.FailBlockInsertForTests = null;
            base.Dispose();
        }

        /// <summary>One VFX from the first caster to <see cref="_receiver"/>.</summary>
        private VfxTx Transfer()
        {
            var sender = Casters[0];
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = _receiver.Address, Amount = 1.0M, Fee = 0, Nonce = 0, // spelled as a block carries it
                TransactionType = TransactionType.TX, Data = "[\"memo\"]",
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        private decimal Received() => StateData.GetSpecificAccountStateTrei(_receiver.Address)?.Balance ?? 0M;

        private static decimal BalanceOf(V v) => StateData.GetSpecificAccountStateTrei(v.Address)?.Balance ?? 0M;

        [Fact]
        public async Task ABlockWhoseWriteFails_LeavesTheTipTheStateAndTheStoreAsTheyWere_AndIsTakenOnceItCanBeWritten()
        {
            await Start();
            var block = NextBlock(null, null, Transfer());
            var tip = Globals.LastBlock;
            var sent = BalanceOf(Casters[0]);

            BlockchainData.FailBlockInsertForTests = () => true;
            var since = System.DateTime.UtcNow;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Equal(new[] { "BlockValidatorService.ValidateBlock()-14" }, StepsSince(since)); // refused at the write, after every check passed

            Assert.Same(tip, Globals.LastBlock);                         // the tip did not move
            Assert.Null(BlockchainData.GetBlockByHeight(block.Height));   // the store does not hold it
            Assert.Equal(0M, Received());                                 // and its state was not applied
            Assert.Equal(sent, BalanceOf(Casters[0]));

            BlockchainData.FailBlockInsertForTests = null;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Equal(block.Height, Tip);
            Assert.Equal(block.Hash, BlockchainData.GetBlockByHeight(block.Height)?.Hash);
            Assert.Equal(1M, Received());
        }

        /// <summary>
        /// The store holds a block at the height after the tip (it ran ahead of the tip). Validation takes only the block
        /// after the tip, so that block reached AddBlock, which returned without storing it, and its state was applied
        /// again on every retry. It is refused now, and nothing is applied.
        /// </summary>
        [Fact]
        public async Task ABlockAlreadyStoredAtItsHeight_IsRefused_AndItsStateIsNotAppliedAgain()
        {
            await Start();
            var block = NextBlock(null, null, Transfer());
            BlockchainData.GetBlocks().Insert(Relayed(block));          // the store is ahead of the tip
            var tip = Globals.LastBlock;
            var since = System.DateTime.UtcNow;

            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Equal(new[] { "BlockValidatorService.ValidateBlock()-14", "BlockValidatorService.ValidateBlock()-14" }, StepsSince(since));

            Assert.Same(tip, Globals.LastBlock);
            Assert.Equal(0M, Received());
        }
    }
}
