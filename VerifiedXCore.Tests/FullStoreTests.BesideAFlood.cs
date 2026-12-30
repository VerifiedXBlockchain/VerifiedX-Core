using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    public partial class FullStoreTests
    {
        /// <summary>One caller's requests have taken all they may in a store, and nobody may wait any more. Another's single look-up is answered.</summary>
        [Fact]
        public async Task ACallerThatHoldsNoRoom_IsAnswered_BesideAFloodOfAnother()
        {
            await Start();
            Startup.APIEnabled = true;
            StoreRoom.RequestWaitMs = 0;
            const string path = "/scapi/SCV1/GetSmartContractsState/" + Vault;
            var room = RoomIn(DbContext.DB_SmartContractStateTrei);
            using var host = Api();
            var alone = await Ask(host, path, "10.2.0.1");
            Assert.Equal(HttpStatusCode.OK, alone.Status);
            using var release = new ManualResetEventSlim();
            var flood = true;
            StoreRoom.OpenForTests = _ => { if (Volatile.Read(ref flood)) release.Wait(60_000); };
            ThreadPool.GetMinThreads(out var workers, out var io);
            ThreadPool.SetMinThreads(450, io);
            var asked = Enumerable.Range(0, 400).Select(i => Task.Run(() => Ask(host, path, "10.1.0." + (i % 250 + 1)))).ToList(); // one network's
            try
            {
                Until(() => asked.Count(a => a.IsCompleted) == 325, $"the flood has its share: {room.NowForTests}");
                Assert.Equal((75, 0), room.NowForTests);
                Volatile.Write(ref flood, false);
                for (var i = 0; i < 50; i++) Assert.Equal(alone, await Ask(host, path, "10.2.0.1"));
                var more = await Ask(host, path, "10.1.0.1"); // the flood itself has no more
                Assert.NotEqual(alone, more);
                Assert.Equal((75, 0), room.NowForTests);
            }
            finally
            {
                release.Set();
                await Task.WhenAll(asked);
                ThreadPool.SetMinThreads(workers, io);
            }
            Assert.Equal((0, 0), room.NowForTests);
        }

        /// <summary>
        /// A block a peer pushes is not looked up when it cannot be the next one: one at a height this node has, or one that names another
        /// parent than the tip. Nobody is banned for one that is late, and the next block is taken as ever.
        /// </summary>
        [Theory]
        [InlineData("the validators' hub")]
        [InlineData("the casters' hub")]
        public async Task APushedBlockThatIsNotTheNext_IsRefusedWithoutALookUp(string way)
        {
            const string late = "198.51.100.7", wrong = "198.51.100.8";
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            var (banned, validators, largest) = (Globals.BannedIPs, Globals.NetworkValidators.ToArray(), Globals.MaxBlockSizeBytes);
            Globals.MaxBlockSizeBytes = 10_485_760; // (other tests leave it at 0)
            Globals.BannedIPs = new();
            if (BlockchainData.GetBlockByHeight(Tip) == null) BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            var (tip, parent) = (Globals.LastBlock, BlockchainData.GetBlockByHeight(Tip - 1)!);
            var next = Relayed(NextBlock(null, null));
            next.Size = BlockStaging.LocalSize(next);
            var validatorsHub = way == "the validators' hub"; // it takes blocks from validators alone, and bans none of them
            if (validatorsHub) foreach (var (address, ip) in new[] { (Producer.Address, late), ("xOther", wrong) }) Globals.NetworkValidators[address] = new NetworkValidator { Address = address, IPAddress = ip };
            VfxBlock Pushed(long height, string prevHash) => new()
            {
                Height = height, Hash = Guid.NewGuid().ToString("N"), PrevHash = prevHash, ChainRefId = BlockchainData.ChainRef, Timestamp = TimeUtil.GetTime(),
                Version = BlockVersionUtility.GetBlockVersion(height), Transactions = new List<Transaction>(), Validator = "x", MerkleRoot = "m", Size = 500,
            };
            Task<bool> Push(VfxBlock block, string ip) => validatorsHub
                ? new P2PValidatorServer { Context = Caller(ip), Clients = Nobody() }.ReceiveBlockVal(block)
                : new P2PBlockcasterServer { Context = Caller(ip), Clients = Nobody() }.ReceiveBlockVal(block);
            var lookUps = 0;
            DbContext.DB = WatchedStore.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME, (call, collection) => { if (call == "Query" && collection == DbContext.RSRV_BLOCKS) Interlocked.Increment(ref lookUps); });
            try
            {
                Assert.False(await Push(Pushed(tip.Height - 5, "another"), late));
                Assert.False(await Push(Pushed(tip.Height, "another"), late));
                Assert.False(await Push(Pushed(tip.Height, parent.Hash), late));
                Assert.Equal(0, Volatile.Read(ref lookUps));
                Assert.False(Globals.BannedIPs.ContainsKey(late));

                Assert.False(await Push(Pushed(tip.Height + 1, "another"), wrong));
                Assert.False(await Push(Pushed(tip.Height + 9, "another"), wrong));
                Assert.Equal(0, Volatile.Read(ref lookUps));
                Assert.Equal(!validatorsHub, Globals.BannedIPs.ContainsKey(wrong)); // as before

                await Push(next, late);
                Assert.Equal(next.Hash, Globals.LastBlock.Hash);
            }
            finally
            {
                (Globals.BannedIPs, Globals.MaxBlockSizeBytes) = (banned, largest);
                Globals.NetworkValidators.Clear();
                foreach (var (address, validator) in validators) Globals.NetworkValidators[address] = validator;
            }
        }
    }
}
