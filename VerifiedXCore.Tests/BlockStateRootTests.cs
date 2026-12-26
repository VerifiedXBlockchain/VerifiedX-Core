using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block's StateRoot is not covered by its hash, so two copies of one block can carry different texts there. Every
    /// node works the value out from the block's hashed fields (Block.GetStateRoot, what a producer's Build sets), and
    /// stores the block and writes its account rows and the world record with that value, whatever the copy it was given
    /// carried: from a peer's message to a caster or a validator, a download, or its own store when the state is replayed.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockStateRootTests : MembershipChainTestBase
    {
        private readonly V _receiver = NewKey();
        private List<V> Committee => Casters.Take(4).ToList();

        // The caster path takes each height once per process; every test here starts a chain at the same heights.
        private static readonly System.Reflection.FieldInfo AcceptedHeight =
            typeof(BlockcasterNode).GetField("_acceptedHeight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        public BlockStateRootTests() => AcceptedHeight.SetValue(null, -1L);

        public override void Dispose()
        {
            AcceptedHeight.SetValue(null, -1L);
            BlockRollbackUtility.StateWipedForTests = null;
            base.Dispose();
        }

        /// <summary>The chain at its tip, on a block with a hash of its own (the fixture's first blocks are named, not hashed).</summary>
        private async Task StartOnAHashedBlock()
        {
            await Start();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
        }

        /// <summary>One VFX from the first caster to <see cref="_receiver"/>.</summary>
        private VfxTx Transfer(long nonce = 0)
        {
            var sender = Casters[0];
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = _receiver.Address, Amount = 1.0M, Fee = 0, Nonce = nonce,
                TransactionType = TransactionType.TX, Data = "[\"memo\"]",
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        /// <summary>A copy of the block as a peer passes it on, with this text as its state root.</summary>
        private static VfxBlock CopyWith(VfxBlock block, string? stateRoot)
        {
            var copy = Relayed(block);
            copy.StateRoot = stateRoot!;
            return copy;
        }

        private static string? RootOf(V v) => StateData.GetSpecificAccountStateTrei(v.Address)?.StateRoot;

        /// <summary>The block is the tip, and the store, both accounts it moved funds between and the world record hold its own root.</summary>
        private void AssertHeldWithItsOwnRoot(VfxBlock block)
        {
            var own = block.GetStateRoot();
            Assert.Equal(64, own.Length);
            Assert.Equal(block.Hash, Globals.LastBlock.Hash);
            Assert.Equal(own, Globals.LastBlock.StateRoot);
            Assert.Equal(own, BlockchainData.GetBlockByHeight(block.Height)!.StateRoot);
            AssertRowsHoldTheRootOf(block);
        }

        private void AssertRowsHoldTheRootOf(VfxBlock block)
        {
            var own = block.GetStateRoot();
            Assert.Equal(1M, StateData.GetSpecificAccountStateTrei(_receiver.Address)?.Balance);
            Assert.Equal(own, RootOf(_receiver));
            Assert.Equal(own, RootOf(Casters[0]));
            Assert.Equal(own, WorldTrei.GetWorldTreiRecord().StateRoot);
            // The rows a checkpoint reads again: none is longer than an account's own fields.
            var rows = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI).FindAll().ToList();
            Assert.All(rows, row => Assert.InRange(LiteDB.BsonSerializer.Serialize(row).Length, 1, 1_024));
        }

        [Theory]
        [InlineData(65_536)]
        [InlineData(1_000_000)]
        [InlineData(64)]
        [InlineData(0)]
        [InlineData(null)]
        public async Task ABlockWhoseCopyCarriesAnotherStateRoot_IsStoredAndAppliedWithItsOwn(int? length)
        {
            await StartOnAHashedBlock();
            var block = NextBlock(null, null, Transfer());

            Assert.True(await BlockValidatorService.ValidateBlock(CopyWith(block, length is int n ? new string('a', n) : null), false));

            AssertHeldWithItsOwnRoot(block);
        }

        /// <summary>The value a producer's Build sets is the one every node keeps: an honest copy is held as it was sent.</summary>
        [Fact]
        public async Task ABlockWithTheRootItsProducerBuilt_IsHeldAsItWasSent()
        {
            await StartOnAHashedBlock();
            var sent = NextBlock(null, null, Transfer());
            var built = new VfxBlock
            {
                Height = sent.Height, Timestamp = sent.Timestamp, Transactions = sent.Transactions, Validator = sent.Validator, ChainRefId = sent.ChainRefId,
                TotalValidators = sent.TotalValidators, ValidatorAnswer = sent.ValidatorAnswer, VrfProof = sent.VrfProof, VrfMix = sent.VrfMix, MembershipRun = sent.MembershipRun,
            };
            built.Build();
            Assert.Equal(sent.Hash, built.Hash);
            sent.StateRoot = built.StateRoot;

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(sent), false));

            AssertHeldWithItsOwnRoot(sent);
            Assert.Equal(sent.StateRoot, BlockchainData.GetBlockByHeight(sent.Height)!.StateRoot);
            Assert.Equal(sent.Hash, BlockchainData.GetBlockByHeight(sent.Height)!.GetBlockHash());
        }

        /// <summary>
        /// The other texts a block's hash does not cover and no rule reads: a copy with a long one is the same block, and the
        /// store keeps what a producer puts there. The next block is taken on top of it.
        /// </summary>
        [Theory]
        [InlineData("adjudicator signature")]
        [InlineData("VRF proof below its height")]
        [InlineData("VRF mix below its height")]
        [InlineData("reward signature")]
        public async Task ABlockWhoseCopyCarriesALongTextOutsideItsHash_IsStoredWithoutIt(string field)
        {
            await StartOnAHashedBlock();
            var block = NextBlock(null, null, Transfer());
            Assert.False(BlockVrf.Active(block.Height));
            var copy = Relayed(block);
            var text = new string('a', 1_000_000);
            switch (field)
            {
                case "adjudicator signature": copy.AdjudicatorSignature = text; break;
                case "VRF proof below its height": copy.VrfProof = text; break;
                case "VRF mix below its height": copy.VrfMix = text; break;
                default: copy.Transactions.First(LedgerIntegrityRules.IsCoinbase).Signature = text; break;
            }
            Assert.Equal(block.Hash, copy.GetBlockHash());

            Assert.True(await BlockValidatorService.ValidateBlock(copy, false));

            AssertHeldWithItsOwnRoot(block);
            var stored = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS).Find(LiteDB.Query.EQ("Height", block.Height)).Single();
            Assert.InRange(LiteDB.BsonSerializer.Serialize(stored).Length, 1, 10_000);
            Assert.InRange(JsonConvert.SerializeObject(Globals.LastBlock).Length, 1, 10_000);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
        }

        /// <summary>Texts a block needs are kept: a transfer's signature, and the fixed text a reward or genesis transaction may be built with.</summary>
        [Fact]
        public async Task ABlocksOwnTexts_AreStoredAsTheyWereSent()
        {
            await StartOnAHashedBlock();
            var block = NextBlock(null, null, Transfer());
            block.Transactions.First(LedgerIntegrityRules.IsCoinbase).Signature = "COINBASE_TX";

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));

            var stored = BlockchainData.GetBlockByHeight(block.Height)!;
            Assert.Equal(block.Transactions.Select(t => t.Signature), stored.Transactions.Select(t => t.Signature));
            Assert.Equal(block.ValidatorSignature, stored.ValidatorSignature);
        }

        public static IEnumerable<object[]> Routes() => new[] { "caster", "caster in the round", "validator", "download" }.Select(r => new object[] { r });

        /// <summary>
        /// Every way a certified block reaches a node: a peer's message to a caster's handler (as a node that is no caster, and as
        /// a caster whose round agreed on the block) or to a validator's, and the downloader's staging map while a download runs.
        /// </summary>
        [Theory]
        [MemberData(nameof(Routes))]
        public async Task ABlockFromAPeer_IsStoredAndAppliedWithItsOwnStateRoot_OnEveryRoute(string route)
        {
            await Start();
            var anchor = Record(3, 50, "prev", Committee, "Promotion", Committee.Last().Address);
            Hold(anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { anchor })), false));
            var block = NextBlock(Committee.Take(3), null, Transfer());
            var copy = CopyWith(block, new string('a', 65_536));

            switch (route)
            {
                case "caster": await BlockcasterNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(copy), "10.0.0.7"); break;
                case "caster in the round":
                    Globals.IsBlockCaster = true;
                    Globals.CasterApprovedBlockHashDict[block.Height] = block.Hash;
                    try { await BlockcasterNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(copy), "10.0.0.7"); }
                    finally { Globals.CasterApprovedBlockHashDict.TryRemove(block.Height, out _); }
                    break;
                case "validator": await ValidatorNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(copy), "10.0.0.7"); break;
                default:
                    Assert.True(BlockStaging.Stage(copy, "10.0.0.7"));
                    await Globals.BlocksDownloadSlim.WaitAsync(); // held by the downloader while it runs
                    try { await BlockValidatorService.ValidateBlocks(); }
                    finally { Globals.BlocksDownloadSlim.Release(); }
                    break;
            }

            AssertHeldWithItsOwnRoot(block);
        }

        /// <summary>
        /// A checkpoint reads the rows written since the one before, and every row when its set hash is built whole. A block whose
        /// copy carried a long text in the field costs either no more memory than one that carried its own root.
        /// </summary>
        [Fact]
        public async Task ACheckpointAfterSuchABlock_ReadsNoMoreThanAfterAnyOther()
        {
            await StartOnAHashedBlock();
            CheckpointAccumulator.BringTo(Tip); // the first is built whole; each later one is brought along

            var plain = NextBlock(null, null, Transfer());
            Assert.True(await BlockValidatorService.ValidateBlock(CopyWith(plain, plain.GetStateRoot()), false));
            var broughtAfterPlain = AllocatedBy(() => CheckpointAccumulator.BringTo(Tip));
            var wholeAfterPlain = AllocatedBy(() => CheckpointAccumulator.FromScratch(Tip));

            Assert.True(await BlockValidatorService.ValidateBlock(CopyWith(NextBlock(null, null, Transfer(nonce: 1)), new string('a', 4_000_000)), false));
            Assert.Equal(2M, StateData.GetSpecificAccountStateTrei(_receiver.Address)?.Balance);
            Assert.InRange(AllocatedBy(() => CheckpointAccumulator.BringTo(Tip)), 0, broughtAfterPlain + 2_000_000);
            Assert.InRange(AllocatedBy(() => CheckpointAccumulator.FromScratch(Tip)), 0, wholeAfterPlain + 2_000_000);
        }

        private static long AllocatedBy(Action work)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            work();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        /// <summary>Puts <paramref name="stateRoot"/> on the stored copy of a block, as a store written before this rule may hold it.</summary>
        private static void StoreWith(long height, string stateRoot)
        {
            var blocks = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);
            var stored = blocks.FindOne(LiteDB.Query.EQ("Height", height));
            stored["StateRoot"] = stateRoot;
            Assert.True(blocks.Update(stored));
        }

        [Fact]
        public async Task ARebuildFromAStoreThatHoldsAnotherStateRoot_WritesTheBlocksOwn()
        {
            await StartOnAHashedBlock();
            var block = NextBlock(null, null, Transfer());
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            StoreWith(block.Height, new string('a', 65_536));
            var wiped = false;
            BlockRollbackUtility.StateWipedForTests = () =>
            {
                wiped = true;
                Assert.Null(StateData.GetSpecificAccountStateTrei(_receiver.Address)); // what is checked below was written again
                // The balances this harness wrote by hand, as the chain started from them.
                SeedAccounts();
                foreach (var caster in Casters)
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = caster.Address, Balance = 10M, Nonce = 0 });
            };

            Assert.True(await BlockRollbackUtility.ResetTreis());
            Assert.True(wiped);

            AssertRowsHoldTheRootOf(block);
        }

        [Fact]
        public async Task ASnapshotRestoreThatReplaysAStoredBlockWithAnotherStateRoot_WritesTheBlocksOwn()
        {
            await StartOnAHashedBlock();
            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var block = NextBlock(null, null, Transfer());
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            StoreWith(block.Height, new string('a', 65_536));

            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(Tip));

            AssertRowsHoldTheRootOf(block);
        }
    }
}
