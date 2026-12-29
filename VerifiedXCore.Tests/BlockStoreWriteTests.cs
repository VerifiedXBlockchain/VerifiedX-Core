using System;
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

        private static LiteDB.ILiteCollection<LiteDB.BsonDocument> Rows() => DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);

        /// <summary>
        /// The same for a stored block whose hash is empty, missing or no text, and for one with more than a hundred blocks stored
        /// after it: what counts is that there is a block at the height. The store keeps the rows it had.
        /// </summary>
        [Theory]
        [InlineData("held")]
        [InlineData("empty")]
        [InlineData("missing")]
        [InlineData("number")]
        [InlineData("under a hundred others")]
        public async Task ABlockAlreadyStoredAtItsHeight_IsRefused_WhateverItsRowSays_AndTheStoreStaysAsItWas(string how)
        {
            await Start();
            var block = NextBlock(null, null, Transfer());
            BlockchainData.GetBlocks().Insert(Relayed(block));
            var row = Rows().FindOne(DbQuery.EQ("Height", block.Height));
            if (how == "empty") row["Hash"] = "";
            if (how == "missing") row.Remove("Hash");
            if (how == "number") row["Hash"] = 610;
            Assert.True(Rows().Update(row));
            if (how == "under a hundred others")
                for (var i = 1; i <= 101; i++) BlockchainData.GetBlocks().Insert(new Block { Height = block.Height + i, Hash = $"above-{i}", Transactions = new List<VfxTx>() });
            var (tip, stored) = (Globals.LastBlock, Rows().FindAll().Select(r => r.ToString()).ToList());

            var refused = await Assert.ThrowsAsync<BlockchainData.BlockNotStoredException>(() => BlockchainData.AddBlock(Relayed(block)));
            Assert.StartsWith($"block {block.Height} was not stored: ", refused.Message);
            if (how is "held" or "under a hundred others") Assert.Contains($"the store already holds block {block.Hash} at this height", refused.Message);
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));

            Assert.Same(tip, Globals.LastBlock);
            Assert.Equal(stored, Rows().FindAll().Select(r => r.ToString()));
            Assert.Equal(0M, Received());
        }

        /// <summary>
        /// A block after full ones is stored without reading any of them whole: that there is none at its height yet is asked of the index.
        /// </summary>
        [Fact]
        public async Task ABlockAfterFullOnes_IsStoredWithoutReadingAWholeBlock()
        {
            await Start();
            var before = Tip;
            for (var i = 1; i <= 5; i++)
                BlockchainData.GetBlocks().Insert(new Block
                {
                    Height = before - i, Hash = $"full-{i}", Validator = "v", ChainRefId = "c",
                    Transactions = Enumerable.Range(0, 1_000).Select(t => new VfxTx { Hash = $"t{t}", FromAddress = "a", ToAddress = "b", Amount = 1, Data = new string('x', 500) }).ToList(),
                });
            var reads = BridgeStoreReads.OpenBlocks();
            var block = NextBlock(null, null, Transfer());

            // Validation stores it with this call; the seats' notices, told beside a block's apply, are not part of it.
            var made = await reads.DuringAsync(() => BlockchainData.AddBlock(Relayed(block)));
            Assert.Equal(block.Height, Tip);
            Assert.Equal(block.Hash, BlockchainData.StoredBlockHashAt(block.Height));
            Assert.Empty(made.Where(r => r.Records > 0 && r.Fields == "$").Select(r => r.ToString()));
            Assert.Contains(made, r => r.Mode.StartsWith("INDEX SEEK(Height", StringComparison.Ordinal));
        }
    }
}
