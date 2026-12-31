using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Moq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VX09_BlockListBoundsTests
    {
        [Fact]
        public async Task AListOnEachHubAndABlockOverHttpMayFinishAtAnOrdinaryLineRate()
        {
            var bytes = new byte[5 * 1024 * 1024];
            new Random(1305).NextBytes(bytes);
            var block = BlockchainData.GetBlockByHeight(4)!;
            block.Transactions.Add(new Transaction { Data = Convert.ToBase64String(bytes) });
            var content = Newtonsoft.Json.JsonConvert.SerializeObject(block);
            // Start with a finished, cached answer so the test only measures delivery.
            var written = BlockReplies.List(4, 4, () => ("[" + content + "]").ToCompress());
            using var closed = new CancellationTokenSource();
            using var peer = Peer("192.0.2.21");
            using var validator = new P2PValidatorServer { Context = Peer("192.0.2.22").Context };
            Mock.Get(peer.Context).Setup(x => x.Abort()).Callback(closed.Cancel);
            Mock.Get(validator.Context).Setup(x => x.Abort()).Callback(closed.Cancel);

            // Both hubs send the same list. The HTTP body has a different length,
            // so finish each handover on its own 2 Mbit/s connection.
            static Task Read(int bytes) => Task.Delay(TimeSpan.FromSeconds(bytes * 8d / 2_000_000));
            var list = await peer.SendBlockList(4, 4);
            Assert.Same(written, list);
            Assert.InRange(list.Length, 7 * 1024 * 1024, 9 * 1024 * 1024);
            Assert.Equal(list, await validator.SendBlockList(4, 4));
            var hubs = Read(list.Length);
            var http = new DefaultHttpContext();
            http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.23");
            var lifetime = new Mock<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>();
            lifetime.SetupGet(x => x.RequestAborted).Returns(closed.Token);
            lifetime.Setup(x => x.Abort()).Callback(closed.Cancel);
            http.Features.Set(lifetime.Object);
            Assert.True(await BlockReplyAttribute.Take(http));
            using var delivery = (BlockServeLimits.Place)http.Items[typeof(BlockReplyAttribute)]!;
            var action = new ActionContext(http, new RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
            var result = new ResultExecutingContext(action, new List<IFilterMetadata>(), new OkObjectResult(content), new ValidatorController());
            await new BlockReplyAttribute().OnResultExecutionAsync(result, async () =>
            {
                Assert.IsType<OkObjectResult>(result.Result);
                await Read(Encoding.UTF8.GetByteCount(content));
                Assert.False(closed.IsCancellationRequested);
                return new ResultExecutedContext(action, result.Filters, result.Result, result.Controller);
            });
            delivery.Dispose();
            await hubs;
            Assert.False(closed.IsCancellationRequested);
        }

        [Theory]
        [InlineData(0, 20)]
        [InlineData(40, 120)]
        [InlineData(200, 500)]
        public void ThePauseFollowsPreparationTimeWithinItsBounds(long work, long pause) =>
            Assert.Equal(pause, BlockServeLimits.PauseAfter(work));

        [Fact]
        public async Task AReadThatEndsAfterTheCallerLeavesStillSetsThePause()
        {
            var before = Globals.IsResyncing;
            using var caller = new CancellationTokenSource();
            try
            {
                Globals.IsResyncing = true;
                var wait = TimeSpan.FromSeconds(2);
                using var first = await BlockServeLimits.Take("192.0.2.120", caller.Token, () => { });
                Assert.NotNull(first);
                caller.Cancel();
                await Task.Delay(80);
                var returned = Environment.TickCount64;
                first!.WorkEnded();
                using var next = await BlockServeLimits.TryEnterAsync("192.0.2.121", wait);
                Assert.NotNull(next);
                Assert.True(Environment.TickCount64 - returned >= 200);
            }
            finally { Globals.IsResyncing = before; }
        }

        [Theory]
        [InlineData("public")]
        [InlineData("validator")]
        [InlineData("caster")]
        public async Task EachPoolServesOneAtATimeOnlyWhileABlockIsUnderWay(string pool)
        {
            const string a = "192.0.2.121", b = "192.0.2.122";
            var before = (Globals.BlockCasters, Globals.NetworkValidators, Globals.IsResyncing);
            try
            {
                Globals.BlockCasters = new();
                Globals.NetworkValidators = new();
                foreach (var address in new[] { a, b })
                {
                    if (pool == "caster") Globals.BlockCasters.Add(new Peers { PeerIP = address });
                    if (pool == "validator") Globals.NetworkValidators[address] = new NetworkValidator { IPAddress = address, Address = address };
                }

                Globals.IsResyncing = false;
                using (var one = await BlockServeLimits.TryEnterAsync(a, TimeSpan.Zero))
                using (var two = await BlockServeLimits.TryEnterAsync(b, TimeSpan.Zero))
                {
                    Assert.NotNull(one);
                    Assert.NotNull(two);
                }

                Globals.IsResyncing = true;
                var wait = TimeSpan.FromSeconds(2);
                using var first = await BlockServeLimits.TryEnterAsync(a, wait);
                Assert.NotNull(first);
                var waiting = BlockServeLimits.TryEnterAsync(b, wait);
                var hadToWait = !waiting.IsCompleted;
                var beforeReturn = Environment.TickCount64;
                first!.Dispose();
                using var next = await waiting;
                Assert.True(hadToWait);
                Assert.NotNull(next);
                Assert.True(Environment.TickCount64 - beforeReturn >= 20);
            }
            finally { (Globals.BlockCasters, Globals.NetworkValidators, Globals.IsResyncing) = before; }
        }

        [Fact]
        public void BusyPoolsShareThePauseAndCastersGoFirstInEachRound()
        {
            var caster = new BlockServeLimits.Pool();
            var validator = new BlockServeLimits.Pool();
            var peer = new BlockServeLimits.Pool();
            var busy = new BlockServeLimits.BusyTurns(caster, validator, peer);
            busy.Replied(100, 0);
            Assert.False(busy.TryStart(peer, 101));
            Assert.False(busy.TryStart(validator, 102));
            Assert.False(busy.TryStart(caster, 119));
            Assert.False(busy.TryStart(peer, 120));
            Assert.True(busy.TryStart(caster, 120));
            busy.Leave(caster);
            Assert.False(busy.TryStart(validator, 139));
            busy.Replied(145, 50);
            Assert.False(busy.TryStart(validator, 294));
            Assert.False(busy.TryStart(caster, 295));
            Assert.True(busy.TryStart(validator, 295));
            busy.Leave(validator);
            busy.Leave(peer); // Its connection ended before the turn.
            Assert.True(busy.TryStart(caster, 315));
            busy.Leave(caster);
        }

        [Fact]
        public Task CastersHaveTheirOwnTurnsWhileValidatorsAreReading() => WithCaster(async ip =>
        {
            Globals.IsResyncing = false;
            const string a = "192.0.2.101", b = "192.0.2.102";
            var saved = Globals.NetworkValidators;
            Globals.NetworkValidators = new();
            try
            {
                foreach (var address in new[] { a, b })
                    Globals.NetworkValidators[address] = new NetworkValidator { IPAddress = address, Address = address };
                using var one = await BlockServeLimits.TryEnterAsync(a, TimeSpan.Zero);
                using var two = await BlockServeLimits.TryEnterAsync(b, TimeSpan.Zero);
                Assert.NotNull(one);
                Assert.NotNull(two);
                // Both validator turns are still occupied when the block arrives.
                Globals.IsResyncing = true;
                await CheckRound(ip);
                Globals.IsResyncing = false;
                two!.Dispose();
                using var second = await BlockServeLimits.TryEnterAsync(a, TimeSpan.Zero);
                Assert.Null(second);
            }
            finally { Globals.NetworkValidators = saved; }
        });

        [Fact]
        public async Task AReplyKeepsItsBytesAndSourceAfterTheTurnAndMakesRoomOnlyInOrder()
        {
            bool first = false, second = false;
            using var a = await BlockServeLimits.Take("192.0.2.111", default, () => first = true);
            using var b = await BlockServeLimits.Take("192.0.2.112", default, () => second = true);
            Assert.True(a!.Send(BlockServeLimits.SourceBytes));
            Assert.True(b!.Send(BlockServeLimits.SourceBytes));
            await Task.Delay(1250);
            using var also = await BlockServeLimits.TryEnterAsync("192.0.2.111", TimeSpan.Zero);
            Assert.NotNull(also);
            using var third = await BlockServeLimits.TryEnterAsync("192.0.2.111", TimeSpan.Zero);
            Assert.Null(third);
            using (var request = await BlockServeLimits.Take("192.0.2.113", default, () => { }))
                Assert.False(request!.Send(1));
            Assert.False(first);
            Assert.False(second);
            await Task.Delay(1000);
            using var later = await BlockServeLimits.Take("192.0.2.113", default, () => { });
            Assert.True(later!.Send(1));
            Assert.True(first);
            Assert.False(second);
        }
    }
}
