using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault move, a re-key and a new voting topic are judged against the validators active at the block before, which are kept
    /// under that block's hash. Asking for the hash used to read that block with every transaction in it, so a block of moves
    /// after a full one took longer to check and apply than a block has. Driven through VerifyTX at the height and UpdateTreis.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>Stores the tip as a full block, and has the validators active at it read once (that scan reads whole blocks, and is kept).</summary>
        private static void TheTipIsAFullBlock()
        {
            var height = Tip;
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == height);
            BlockchainData.GetBlocks().Insert(new VfxBlock
            {
                Height = height, Hash = $"full-{height}-{Guid.NewGuid():N}", Validator = "v", ChainRefId = "c", Transactions = Enumerable.Range(0, 2_000)
                    .Select(i => new VfxTx { Hash = $"t{i}", FromAddress = "a", ToAddress = "b", Amount = 1, Data = new string('x', 500) }).ToList(),
            });
            VBTCValidatorRegistry.GetActiveValidatorsAt(height);
        }

        private static async Task<long> WholeBlocksRead(Func<Task> work)
        {
            var before = BlockchainData.WholeBlockReadsForTests;
            await work();
            return BlockchainData.WholeBlockReadsForTests - before;
        }

        [Fact]
        public async Task MoveRequestsAfterAFullBlock_ReadNoWholeBlock()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vaults = new List<string> { await S3CVaultAndANewPool() };
                for (var i = 0; i < 4; i++) vaults.Add(await CreateS3CVault(Tip + 1));
                Globals.S3CVaultMoveHeight = Tip + 1;
                TheTipIsAFullBlock();
                var moves = vaults.Select(v => MoveBy(Minter, v)).ToList();

                Assert.Equal(0, await WholeBlocksRead(async () =>
                {
                    foreach (var move in moves)
                    {
                        var (ok, why) = await Verify(move, Tip + 1);
                        Assert.True(ok, why);
                    }
                }));
                Assert.Equal(0, await WholeBlocksRead(() => Apply(Tip + 1, moves.ToArray())));
                Assert.All(vaults, v => Assert.Equal(Tip, BtcAttestStore.ScriptRowForVault(v)!.MoveRequestedAtVfxHeight));

                // The validators named are still judged: one that is no S3C validator is refused, at the same cost.
                TheTipIsAFullBlock();
                Assert.Equal(0, await WholeBlocksRead(() => Refused(MoveBy(Minter, vaults[0], Signers.Take(3).Select(s => s.Address)), "is not an S3C validator that can hold a key")));
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        [Fact]
        public async Task AReKeyAfterAFullBlock_ReadsNoWholeBlock()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.RekeyDueTimeHeight);
            try
            {
                Globals.RekeyDueTimeHeight = H1; // before the moves, as on every network: the time the key fell due is on its row
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                await Mine(MoveBy(Minter, vault));
                var ceremony = S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address);
                var rekey = RekeyTx(vault, ceremony.Proof);
                TheTipIsAFullBlock();

                Assert.Equal(0, await WholeBlocksRead(async () =>
                {
                    var (ok, why) = await Verify(rekey, Tip + 1);
                    Assert.True(ok, why);
                }));
                Assert.Equal(0, await WholeBlocksRead(() => Apply(Tip + 1, rekey)));
                Assert.Equal(ceremony.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.RekeyDueTimeHeight) = prior; }
        }

        /// <summary>
        /// Below RekeyDueTimeHeight a re-key is held to the time of the block its key fell due in, read from this node's own store: that time
        /// alone is read, and the answer is the one the whole block gave.
        /// </summary>
        [Fact]
        public async Task BelowTheDueTimeHeight_AReKeyAfterFullBlocks_IsHeldToTheDueBlocksTime_AndReadsNoWholeBlock()
        {
            var prior = Globals.RekeyDueTimeHeight;
            try
            {
                Globals.RekeyDueTimeHeight = long.MaxValue;
                var (vault, here) = await DueVault();
                var (due, dueTime) = (BtcAttestStore.ScriptRowForVault(vault)!.RekeyDueSinceVfxHeight, TimeUtil.GetTime());
                BlockchainData.GetBlocks().DeleteMany(b => b.Height == due);
                BlockchainData.GetBlocks().Insert(new VfxBlock
                {
                    Height = due, Hash = $"due{due}", Timestamp = dueTime, Validator = "v", ChainRefId = "c", Transactions = Enumerable.Range(0, 2_000)
                        .Select(i => new VfxTx { Hash = $"t{i}", FromAddress = "a", ToAddress = "b", Amount = 1, Data = new string('x', 500) }).ToList(),
                });
                if (due != Tip) TheTipIsAFullBlock(); else VBTCValidatorRegistry.GetActiveValidatorsAt(Tip);
                var (early, after) = (RekeyWithUidTail(vault, here, Tail(BeforeDue(dueTime))), RekeyWithUidTail(vault, here, Tail(dueTime + 60)));

                Assert.Equal(0, await WholeBlocksRead(async () =>
                {
                    await Refused(early, BeforeDueReason);
                    var (ok, why) = await Verify(after, Tip + 1);
                    Assert.True(ok, why);
                }));
            }
            finally { Globals.RekeyDueTimeHeight = prior; }
        }

        [Fact]
        public async Task ANewTopicAfterAFullBlock_ReadsNoWholeBlock_AndCountsTheValidatorsActiveBeforeIt()
        {
            var prior = Globals.VoteTopicRulesHeight;
            try
            {
                await Start();
                Globals.VoteTopicRulesHeight = 1;
                TheTipIsAFullBlock();
                var topics = Enumerable.Range(0, 3).Select(i => SignedBy(Minter, "Topic_Base", TransactionType.VOTE_TOPIC, new
                {
                    Function = "TopicAdd()",
                    Topic = new TopicTrei { TopicUID = $"uid-{i}", TopicName = "t", TopicDescription = "d", TopicOwnerAddress = Minter.Address, VotingEndDate = new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
                })).ToArray();

                Assert.Equal(0, await WholeBlocksRead(() => Apply(Tip + 1, topics)));
                for (var i = 0; i < 3; i++) Assert.Equal(Signers.Count + 1, TopicTrei.GetSpecificTopic($"uid-{i}")!.ValidatorCount); // the four with the balance, and the one without
            }
            finally { Globals.VoteTopicRulesHeight = prior; }
        }
    }
}
