using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VX09_BlockListBoundsTests
    {
        private static async Task WithCaster(Func<string, Task> check)
        {
            const string ip = "192.0.2.87";
            var before = (Globals.BlockCasters, Globals.NextValidatorBlock, Globals.PrivateTxProofRulesHeight, Globals.IsResyncing);
            try
            {
                Globals.BlockCasters = new(new[] { new Peers { PeerIP = ip } });
                Globals.PrivateTxProofRulesHeight = long.MaxValue;
                Globals.NextValidatorBlock = new Block { Height = 1205, Hash = "validator", Transactions = new List<Transaction>() };
                await check(ip);
            }
            finally { (Globals.BlockCasters, Globals.NextValidatorBlock, Globals.PrivateTxProofRulesHeight, Globals.IsResyncing) = before; }
        }

        private static async Task CheckRound(string ip)
        {
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder()
                .ConfigureServices(s => s.AddControllers().AddApplicationPart(typeof(ValidatorController).Assembly))
                .Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                        return next();
                    });
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapControllers());
                }));
            using var client = server.CreateClient();
            var replies = await Task.WhenAll(client.GetStringAsync("/valapi/Validator/VerifyBlock/1205/proof"),
                client.GetStringAsync("/valapi/Validator/GetBlock/5"));
            Assert.Contains("validator", replies[0]);
            Assert.Contains("h5", replies[1]);
        }

        [Fact]
        public Task AValidatorAndACasterHaveTheirOwnRoomWhileAPublicCallerWaits() => WithCaster(async ip =>
        {
            var validator = new NetworkValidator { Address = "xBlockReader", IPAddress = "192.0.2.86" };
            var publicPlaces = new List<IDisposable>();
            Task<IDisposable?>? waiting = null;
            Assert.True(Globals.NetworkValidators.TryAdd(validator.Address, validator));
            try
            {
                for (int i=1; i <= BlockServeLimits.MaxConcurrentGlobal; i++)
                {
                    var place = await BlockServeLimits.TryEnterAsync($"192.0.2.{i}", TimeSpan.Zero);
                    Assert.NotNull(place);
                    publicPlaces.Add(place!);
                }
                Globals.IsResyncing = true;
                waiting = BlockServeLimits.TryEnterAsync("192.0.2.77", TimeSpan.FromSeconds(5));
                Assert.False(waiting.IsCompleted);
                await CheckRound(ip);
                using var other = await BlockServeLimits.TryEnterAsync(validator.IPAddress, TimeSpan.FromMilliseconds(500));
                Assert.NotNull(other);
                Assert.False(waiting.IsCompleted);
            }
            finally
            {
                Globals.NetworkValidators.TryRemove(validator.Address, out _);
                foreach (var place in publicPlaces) place.Dispose();
                if (waiting != null) (await waiting)?.Dispose();
            }
        });

        // Keep the completion pending in the fixture, without holding open network connections.
        [Theory]
        [InlineData("http", false)]
        [InlineData("peer", false)]
        [InlineData("validator", false)]
        [InlineData("http", true)]
        [InlineData("peer", true)]
        [InlineData("validator", true)]
        public Task AReplyWhoseHandoffNeverEndsLetsTheNextDownloadThrough(string route, bool besideBlock) => WithCaster(async ip =>
        {
            var ends = new List<CancellationTokenSource>();
            var closed = new List<TaskCompletionSource<bool>>();
            var hubs = new List<P2PServer>();
            var prior = BlockServeLimits.TrackedPeerCount;
            try
            {
                for (int i=1; i <= BlockServeLimits.MaxConcurrentGlobal; i++)
                {
                    var end = new CancellationTokenSource();
                    ends.Add(end);
                    var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    closed.Add(done);
                    end.Token.Register(() => done.TrySetResult(true));
                    var address = $"198.51.100.{i}";
                    if (route == "http")
                    {
                        var context = new DefaultHttpContext();
                        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
                        var lifetime = new Mock<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>();
                        lifetime.SetupGet(x => x.RequestAborted).Returns(end.Token);
                        lifetime.Setup(x => x.Abort()).Callback(() => end.Cancel());
                        context.Features.Set(lifetime.Object);
                        Assert.True(await BlockReplyAttribute.Take(context));
                        Assert.True(((BlockServeLimits.Place)context.Items[typeof(BlockReplyAttribute)]!).Send(1024));
                    }
                    else
                    {
                        var hub = new P2PValidatorServer { Context = Peer(address).Context };
                        hubs.Add(hub);
                        Mock.Get(hub.Context).SetupGet(x => x.ConnectionAborted).Returns(end.Token);
                        Mock.Get(hub.Context).Setup(x => x.Abort()).Callback(() => end.Cancel());
                        Assert.NotNull(route == "peer" ? await hub.SendBlock(4) : await hub.SendBlockVal(4));
                    }
                }
                Globals.IsResyncing = besideBlock;
                var next = ListFrom("203.0.113.1", 5, 6);
                // Observe the download and the last close directly. Starting the
                // separate MVC host can take longer than either of them.
                var lastClose = Task.WhenAll(closed.Select(t => t.Task));
                var first = Task.WhenAny(next, lastClose);
                var round = CheckRound(ip);
                Assert.Same(next, await first.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.Equal(2, Decode(await next).Count);
                await round;
                await lastClose.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.All(ends, t => Assert.True(t.IsCancellationRequested));
            }
            finally
            {
                foreach (var h in hubs) h.Dispose();
                foreach (var end in ends) { end.Cancel(); end.Dispose(); }
            }
            Assert.Equal(prior, BlockServeLimits.TrackedPeerCount);
        });

        [Fact]
        public async Task AHubThatEndsGivesItsRepliesBackImmediately()
        {
            using var ends = new CancellationTokenSource();
            using var first = Peer("192.0.2.71");
            using var second = Peer("192.0.2.71");
            Mock.Get(first.Context).SetupGet(x => x.ConnectionAborted).Returns(ends.Token);
            Assert.NotNull(await first.SendBlock(1));
            Assert.NotNull(await second.SendBlock(2));
            ends.Cancel();
            using var third = await BlockServeLimits.TryEnterAsync("192.0.2.71", TimeSpan.Zero);
            Assert.NotNull(third);
        }

        [Fact]
        public async Task TheSameWrittenBytesOnTwoConnectionsCountForBothUntilHandedOver()
        {
            var ended = false;
            using var a = await BlockServeLimits.Take("2001:db8::1", default, () => ended = true);
            using var b = await BlockServeLimits.Take("2001:db8::2", default, () => ended = true);
            using var c = await BlockServeLimits.Take("192.0.2.13", default, () => ended = true);
            Assert.True(a!.Send(BlockServeLimits.SourceBytes));
            Assert.False(b!.Send(1));
            b.Dispose();
            using var d = await BlockServeLimits.Take("192.0.2.14", default, () => ended = true);
            Assert.True(c!.Send(BlockServeLimits.PoolBytes - BlockServeLimits.SourceBytes));
            Assert.False(d!.Send(1));
            a.Dispose();
            Assert.True(d.Send(1));
            using var again = await BlockServeLimits.Take("2001:db8::3", default, () => ended = true);
            Assert.True(again!.Send(1));
            Assert.False(ended);
        }

        public sealed class LaterHub : Hub
        {
            public Block? SendBlock(long height) =>
                Context.Items.TryAdd("block", true) ? null : new Block { Height = height + 1, Hash = "later", Transactions = new List<Transaction>() };
            public long? SendBlockSpan(long first, long bytes) => Context.Items.TryAdd("span", true) ? null : first;
            public string SendBlockList(long first, long last) => Context.Items.TryAdd("list", true) ? "0" : Answer();
            private static string Answer() => VerifiedXCore.Extensions.GenericExtensions.ToCompress("[{\"Height\":5}]");
        }

        [Fact]
        public async Task TheDownloaderAsksAgainWhenTheFirstReplyWasEmpty()
        {
            using var host = new WebHostBuilder().UseKestrel(o => o.Listen(IPAddress.Loopback, 0))
                .ConfigureServices(s => { s.AddRouting(); s.AddSignalR().WithBoundedRequests(); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(e => e.MapHub<LaterHub>("/later")); })
                .Build();
            await host.StartAsync();
            var url = host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First() + "/later";
            await using var connection = new HubConnectionBuilder().WithBoundedReplies().WithUrl(url, o => o.StayAtItsHost()).Build();
            await connection.StartAsync();
            var node = new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" };
            Assert.Equal(5L, await P2PClient.GetBlockSpan(5, 1_000, node));
            Assert.Equal(5, Assert.Single((await P2PClient.GetBlockList((5,5), node))!).Height);
            Assert.Equal(5, (await P2PClient.GetBlock(5, node)).Height);
            Assert.Equal(HubConnectionState.Connected, connection.State);
        }

        private sealed class NextReply : HttpMessageHandler
        {
            public int Calls;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(++Calls == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("next block") });
        }

        [Fact]
        public async Task AValidatorAsksForTheSameHeightWhenTheSourceWasBusy()
        {
            var before = NodeHttp.PeerHandlerForTests;
            using var answer = new NextReply();
            NodeHttp.PeerHandlerForTests = answer;
            try
            {
                var text = await NodeHttp.GetForShortReplyAsync("http://192.0.2.77/valapi/validator/GetBlock/5", maxBytes: NodeHttp.MaxBlockAnswerBytes);
                Assert.Equal("next block", text);
                Assert.Equal(2, answer.Calls);
            }
            finally { NodeHttp.PeerHandlerForTests = before; }
        }
    }
}
