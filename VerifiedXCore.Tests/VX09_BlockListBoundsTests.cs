using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using VerifiedXCore.Utilities;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// VX-09 (HIGH): "An unauthenticated peer requests the entire block database in one call".
    ///
    /// Audit PoC: SendBlockList(0, 1e9) and (0, long.MaxValue) returned the same as (0, 1000) — the end
    /// bound was never validated; control SendBlockList(5, 10) honoured its arguments. On a populated chain
    /// one call materialises the whole block table plus several copies.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class VX09_BlockListBoundsTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;

        public VX09_BlockListBoundsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vx09_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();

            var blocks = BlockchainData.GetBlocks();
            for (long h = 0; h < 1205; h++)
                blocks.InsertSafe(new Block { Height = h, Hash = "h" + h, Transactions = new List<Transaction>() });
            Globals.LastBlock = new Block { Height = 1204 };
        }

        public void Dispose()
        {
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static P2PServer Peer(string ip)
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse(ip));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            return new P2PServer { Context = context.Object };
        }

        private static async Task<string> ListFrom(string ip, long first, long last)
        {
            using var hub = Peer(ip);
            return await hub.SendBlockList(first, last);
        }

        private static List<Block> Decode(string reply) => JsonConvert.DeserializeObject<List<Block>>(reply.ToDecompress())!;

        [Fact]
        public async Task AddressesWithinOneNetworkShareTheirTwoBlockReplies()
        {
            using var a = await BlockServeLimits.TryEnterAsync("2001:db8::1", TimeSpan.Zero);
            using var b = await BlockServeLimits.TryEnterAsync("2001:db8::2", TimeSpan.Zero);
            using var c = await BlockServeLimits.TryEnterAsync("2001:db8::3", TimeSpan.Zero);
            Assert.NotNull(a);
            Assert.NotNull(b);
            Assert.Null(c);
            using var other = await BlockServeLimits.TryEnterAsync("2001:db8:0:1::1", TimeSpan.Zero);
            Assert.NotNull(other);
        }

        [Fact]
        public async Task ServingLeavesRoomDuringABlockAndReturnsToNormalAfterIt()
        {
            var was = Globals.IsResyncing;
            try
            {
                using var first = await BlockServeLimits.TryEnterAsync("192.0.2.1", TimeSpan.Zero);
                Assert.NotNull(first);
                Globals.IsResyncing = true;
                using var busy = await BlockServeLimits.TryEnterAsync("192.0.2.2", TimeSpan.Zero);
                Assert.Null(busy);
                Globals.IsResyncing = false;
                using var next = await BlockServeLimits.TryEnterAsync("192.0.2.2", TimeSpan.Zero);
                Assert.NotNull(next);
            }
            finally { Globals.IsResyncing = was; }
        }

        [Fact]
        public async Task ARepeatListUsesTheWrittenAnswerUntilAStoredBlockChanges()
        {
            var reply = await ListFrom("192.0.2.1", 5, 10);
            var before = BlockchainData.WholeBlockReadsForTests;
            Assert.Equal(reply, await ListFrom("192.0.2.2", 5, 10));
            Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
            var block = BlockchainData.GetBlockByHeight(5)!;
            block.Hash = "changed";
            Assert.Equal(1, BlockchainData.GetBlocks().DeleteMany(b => b.Height == 5));
            BlockchainData.GetBlocks().Insert(block);
            Assert.Equal("changed", Decode(await ListFrom("192.0.2.1", 5, 10)).First().Hash);
        }

        [Fact]
        public async Task ValidatorAndPeerHandOverTheSameWrittenBlockAndHoldTheirPlacesUntilThen()
        {
            const string ip = "192.0.2.52";
            var prior = BlockServeLimits.TrackedPeerCount;
            using (var peer = Peer(ip))
            using (var validator = new P2PValidatorServer { Context = peer.Context })
            {
                var block = await peer.SendBlock(4);
                Assert.NotNull(block);
                Assert.Same(block, await validator.SendBlockVal(4));
                using var full = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.Zero);
                Assert.Null(full);
                var options = new JsonHubProtocolOptions().PayloadSerializerOptions;
                var json = System.Text.Json.JsonSerializer.Serialize(BlockchainData.GetBlockByHeight(5), options);
                Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(block, options));
            }
            Assert.Equal(prior, BlockServeLimits.TrackedPeerCount);
        }

        [Fact]
        public void CommittedTextIsNeverTakenFromAnOpenWrite()
        {
            var text = BlockReplies.ForHttp(5);
            Assert.Contains("h5", text);
            Assert.True(DbContext.DB.BeginTrans());
            try
            {
                var block = BlockchainData.GetBlockByHeight(5)!;
                block.Hash = "pending";
                Assert.Equal(1, BlockchainData.GetBlocks().DeleteMany(b => b.Height == 5));
                BlockchainData.GetBlocks().Insert(block);
                Assert.Contains("pending", BlockReplies.ForHttp(5));
            }
            finally { DbContext.DB.Rollback(); }
            Assert.Equal(text, BlockReplies.ForHttp(5));
        }

        [Theory]
        [InlineData("GetBlock/5", "h5")]
        [InlineData("VerifyBlock/1205/proof", "candidate")]
        [InlineData("GetApproval/1205", "0")]
        public async Task HttpSharesTheHubPlacesThroughTheEndOfTheResponse(string path, string expected)
        {
            const string ip = "192.0.2.55";
            var previous = (Globals.NextValidatorBlock, Globals.PrivateTxProofRulesHeight);
            var before = BlockServeLimits.TrackedPeerCount;
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Globals.NextValidatorBlock = new Block { Height = 1205, Hash = "candidate", Transactions = new List<Transaction>() };
                Globals.PrivateTxProofRulesHeight = long.MaxValue;
                using var peer = Peer(ip);
                Assert.NotNull(await peer.SendBlock(4));
                using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder()
                    .ConfigureServices(s => s.AddControllers().AddApplicationPart(typeof(Controllers.ValidatorController).Assembly))
                    .Configure(app =>
                    {
                        app.Use(async (context, next) =>
                        {
                            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                            await next();
                            using var another = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.Zero);
                            held.SetResult(another == null);
                        });
                        app.UseRouting();
                        app.UseEndpoints(e => e.MapControllers());
                    }));
                using var client = server.CreateClient();
                Assert.Contains(expected, await client.GetStringAsync("/valapi/Validator/" + path));
                Assert.True(await held.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                using var after = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromSeconds(1));
                Assert.NotNull(after);
            }
            finally { (Globals.NextValidatorBlock, Globals.PrivateTxProofRulesHeight) = previous; }
            Assert.Equal(before, BlockServeLimits.TrackedPeerCount);
        }

        public sealed class ReadingHub : P2PValidatorServer
        {
            public override Task OnConnectedAsync() => Task.CompletedTask;
            public override Task OnDisconnectedAsync(Exception? exception) => Task.CompletedTask;
        }

        [Fact]
        public async Task TheDownloaderGetsTheSameBlocksOverTheHubAndKeepsGoingDuringAnApply()
        {
            using var host = new WebHostBuilder().UseKestrel(o => o.Listen(IPAddress.Loopback, 0))
                .ConfigureServices(s => { s.AddRouting(); s.AddSignalR().WithBoundedRequests(); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(e => e.MapHub<ReadingHub>("/blocks")); })
                .Build();
            await host.StartAsync();
            var url = host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First() + "/blocks";
            await using var connection = new HubConnectionBuilder().WithBoundedReplies().WithUrl(url, o => o.StayAtItsHost()).Build();
            await connection.StartAsync();
            var was = Globals.IsResyncing;
            var before = BlockchainData.WholeBlockReadsForTests;
            try
            {
                for (var h = 1; h <= 12; h++)
                {
                    Globals.IsResyncing = h > 6;
                    var block = await connection.InvokeAsync<Block>("SendBlock", h - 1L);
                    Assert.Equal("h" + h, block.Hash);
                    Assert.Equal(block.Hash, (await connection.InvokeAsync<Block>("SendBlockVal", h - 1L)).Hash);
                }
                Assert.Equal(12, BlockchainData.WholeBlockReadsForTests - before);
                var list = Decode(await connection.InvokeAsync<string>("SendBlockList", 5L, 10L));
                Assert.Equal(6, list.Count);
                Assert.Equal(10, list.Last().Height);
                var queued = new Block { Height = 1205, Hash = "queued", Transactions = new List<Transaction>() };
                Assert.True(Globals.NetworkBlockQueue.TryAdd(queued.Height, queued));
                try { Assert.Equal(queued.Hash, (await connection.InvokeAsync<Block>("SendQueuedBlock", queued.Height)).Hash); }
                finally { Globals.NetworkBlockQueue.TryRemove(queued.Height, out _); }
            }
            finally { Globals.IsResyncing = was; }
        }

        [Theory]
        [InlineData(1_000_000_000L)]
        [InlineData(long.MaxValue)]
        public async Task VX09_AuditPoC_HugeEnd_IsClampedToOneBatch(long end)
        {
            var reply = await ListFrom("172.28.0.99", 0, end);
            var list = Decode(reply);
            Assert.Equal(BlockServeLimits.MaxBlocksPerList, list.Count);        // not the whole chain (1205)
            Assert.Equal(0, list.First().Height);
            Assert.Equal(BlockServeLimits.MaxBlocksPerList - 1, list.Last().Height);
        }

        [Fact]
        public async Task VX09_Control_SmallRange_IsHonoured()
        {
            var list = Decode(await ListFrom("172.28.0.99", 5, 10));
            Assert.Equal(Enumerable.Range(5, 6).Select(x => (long)x), list.Select(b => b.Height));
        }

        [Theory]
        [InlineData(10, 5)]    // end before start
        [InlineData(-1, 5)]    // negative start
        [InlineData(5000, 6000)] // past the tip
        public async Task VX09_MalformedRange_Refused(long start, long end) =>
            Assert.Equal("0", await ListFrom("172.28.0.99", start, end));

        [Fact]
        public void VX09_ReplyFormat_IsUnchanged_ForExistingDownloaders()
        {
            var blocks = Enumerable.Range(0, 3).Select(h => BlockchainData.GetBlockByHeight(h)!).ToList();
            var (json, count) = BlockServeLimits.BuildListJson(0, 2, BlockchainData.GetBlockByHeight);
            Assert.Equal(3, count);
            Assert.Equal(JsonConvert.SerializeObject(blocks), json);
        }

        [Fact]
        public void VX09_ReplyBytes_AreBounded_EvenForLargeBlocks()
        {
            var big = new string('x', 1_000_000);
            Block Get(long h) => new Block { Height = h, Hash = "b" + h, Transactions = new List<Transaction> { new Transaction { Data = big } } };
            var (json, count) = BlockServeLimits.BuildListJson(0, 999, Get);
            Assert.True(json.Length <= BlockServeLimits.MaxListBytes + 1, $"{json.Length}");
            Assert.InRange(count, 1, 8);
        }

        [Fact]
        public async Task VX09_ConcurrentBuildsPerPeer_AreCapped()
        {
            var ip = "172.28.0." + new Random().Next(100, 200);
            var a = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50));
            var b = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50));
            var c = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50));
            Assert.NotNull(a); Assert.NotNull(b); Assert.Null(c);
            a!.Dispose();
            var d = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50));
            Assert.NotNull(d);
            b!.Dispose(); d!.Dispose();
        }

        [Fact]
        public void VX09_SpanByteBudget_IsClamped() =>
            Assert.Equal(BlockServeLimits.MaxListBytes, BlockServeLimits.ClampByteBudget(long.MaxValue));

        [Fact]
        public async Task VX09_FollowUp_SendBlockSpan_TakesAServeSlot()
        {
            const string ip = "172.28.9.99";
            // Seed the span index (the Blockchain summary collection GetBlockSpan reads).
            var index = VerifiedXCore.Models.Blockchain.GetBlockchain()!;
            for (long h = 0; h < 5; h++)
                index.InsertSafe(new VerifiedXCore.Models.Blockchain { Height = h, Hash = "h" + h, Size = 100, CumulativeSize = 100 * (h + 1) });
            using (var hub = Peer(ip)) Assert.NotNull(await hub.SendBlockSpan(0, 1_000_000)); // control: served when slots are free

            var a = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50));
            var b = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50));
            try
            {
                Assert.NotNull(a); Assert.NotNull(b);
                using var waiting = Peer(ip);
                Assert.Null(await waiting.SendBlockSpan(0, 1_000_000)); // both of this peer's slots are held
            }
            finally { a?.Dispose(); b?.Dispose(); }
        }

        [Fact]
        public async Task ThePerPeerTable_ForgetsAddressesOnceTheyAreServed()
        {
            var before = BlockServeLimits.TrackedPeerCount;
            for (var i = 0; i < 500; i++)
            {
                var slot = await BlockServeLimits.TryEnterAsync($"2001:db8::{i:x}", TimeSpan.FromMilliseconds(50));
                Assert.NotNull(slot);
                slot!.Dispose();
            }
            Assert.Equal(before, BlockServeLimits.TrackedPeerCount);
        }

        [Fact]
        public async Task APeerBeingServed_KeepsItsSlotsUntilItsLastRequestEnds()
        {
            const string ip = "198.51.100.171";
            var a = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50));
            var b = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50));
            Assert.Null(await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50))); // its two slots are taken

            a!.Dispose();
            var c = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50)); // the freed slot, same limit
            Assert.NotNull(c);
            Assert.Null(await BlockServeLimits.TryEnterAsync(ip, TimeSpan.FromMilliseconds(50)));

            var tracked = BlockServeLimits.TrackedPeerCount;
            b!.Dispose();
            c!.Dispose();
            Assert.Equal(tracked - 1, BlockServeLimits.TrackedPeerCount);
        }
    }
}