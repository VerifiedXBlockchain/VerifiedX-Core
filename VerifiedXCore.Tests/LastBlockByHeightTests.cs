using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The store makes a block's id from the clock. After the clock was set back, newer blocks have lower ids than older ones:
    /// a restart took the block with the highest id for the tip, refused every next block as already stored, and stayed there.
    /// </summary>
    [Collection("DbContextSequential")]
    public class LastBlockByHeightTests : MembershipChainTestBase
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _priorMemBlocks = Globals.MemBlocks;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _priorHashes = Globals.BlockHashes;

        public override void Dispose()
        {
            Globals.MemBlocks = _priorMemBlocks;
            Globals.BlockHashes = _priorHashes;
            TxHashGuard.BlockTimes.Clear();
            base.Dispose();
        }

        private static ILiteCollection<BsonDocument> Rows() => DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);

        /// <summary>The blocks from <paramref name="height"/> on get the ids they have when the clock was set back an hour before them.</summary>
        private static void ClockSetBackBefore(long height)
        {
            var before = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3_600;
            foreach (var row in Rows().Find(DbQuery.GTE("Height", height)).ToList())
            {
                Assert.True(Rows().Delete(row["_id"]));
                row["_id"] = new ObjectId(before, 1, 1, (int)row["Height"].AsInt64);
                Rows().Insert(row);
            }
        }

        [Fact]
        public async Task AfterTheClockWasSetBack_ARestartBeginsAtTheHighestBlock_AndTheNextIsTaken()
        {
            await Start();
            for (var i = 0; i < 3; i++) Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            var tip = Globals.LastBlock;
            ClockSetBackBefore(tip.Height - 1);

            Globals.LastBlock = new Block { Height = -1 };
            StartupService.SetBlockHeight();
            StartupService.SetLastBlock();

            Assert.Equal((tip.Height, tip.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false), string.Join(", ", BlockDiagnostics.RollbackSnapshot().Select(r => r.Location).TakeLast(2)));
            Assert.Equal(tip.Height + 1, BlockchainData.GetLastBlock().Height);
        }

        /// <summary>What a start holds of the newest blocks (the transactions already mined, the hashes) is of the newest by height too.</summary>
        [Fact]
        public void AfterTheClockWasSetBack_ARestartHoldsWhatTheNewestBlocksCarried()
        {
            Rows().DeleteAll();
            const int newest = 450;
            for (var h = 0; h <= newest; h++)
                BlockchainData.GetBlocks().Insert(new Block
                {
                    Height = h, Hash = $"hash-{h}", PrevHash = $"hash-{h - 1}", Timestamp = 1_800_000_000 + 12 * h,
                    Transactions = new List<Transaction> { new() { Hash = $"tx-{h}" } },
                });
            ClockSetBackBefore(newest - 9);
            Globals.LastBlock = BlockchainData.GetLastBlock();

            StartupService.StartupMemBlocks();
            StartupService.StartupBlockHashes();

            for (var h = newest - 20; h <= newest; h++)
            {
                Assert.Equal(h, Globals.MemBlocks[$"tx-{h}"]);
                Assert.Equal($"hash-{h}", Globals.BlockHashes[h]);
            }
            Assert.Equal(400, Globals.BlockHashes.Count);
        }
    }
}
