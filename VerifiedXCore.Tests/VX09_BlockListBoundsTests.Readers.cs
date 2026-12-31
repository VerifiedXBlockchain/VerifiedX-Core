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

            var list = await peer.SendBlockList(4, 4);
            Assert.Same(written, list);
            Assert.InRange(list.Length, 7 * 1024 * 1024, 9 * 1024 * 1024);
            Assert.Equal(list, await validator.SendBlockList(4, 4));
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
                // The connection completes each reply at 10 Mbit/s, without opening sockets.
                var size = Math.Max(list.Length, Encoding.UTF8.GetByteCount(content));
                await Task.Delay(TimeSpan.FromSeconds(size * 8d / 10_000_000));
                Assert.False(closed.IsCancellationRequested);
                return new ResultExecutedContext(action, result.Filters, result.Result, result.Controller);
            });
        }

        [Fact]
        public Task CastersHaveTheirOwnTurnsWhileValidatorsAreReading() => WithCaster(async ip =>
        {
            Globals.IsResyncing = true;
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
                await CheckRound(ip);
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
