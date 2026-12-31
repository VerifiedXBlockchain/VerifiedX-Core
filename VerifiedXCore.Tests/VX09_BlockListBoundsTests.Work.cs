using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Moq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VX09_BlockListBoundsTests
    {
        private static Task WithResource(DefaultHttpContext http, Func<Task> action, RequestTurns? turns = null)
        {
            var filter = new BlockReplyAttribute();
            var filters = new List<IFilterMetadata> { filter };
            var context = new ActionContext(http, new RouteData(), new ActionDescriptor());
            var entering = new ResourceExecutingContext(context, filters, new List<IValueProviderFactory>());
            return filter.OnResourceExecutionAsync(entering, async () =>
            {
                var controller = new ValidatorController();
                var call = new ActionExecutingContext(context, filters, new Dictionary<string, object>(), controller);
                async Task<ActionExecutedContext> Read()
                {
                    Assert.True(http.Items.ContainsKey(typeof(BlockReplyAttribute)));
                    await action();
                    return new ActionExecutedContext(context, filters, controller);
                }
                await (turns ?? new RequestTurns()).OnActionExecutionAsync(call, async () =>
                {
                    await filter.OnActionExecutionAsync(call, Read);
                    return new ActionExecutedContext(context, filters, controller);
                });
                return new ResourceExecutedContext(context, filters);
            });
        }

        [Fact]
        public async Task WaitingForARequestTurnLeavesTheBlockPlaceFree()
        {
            var turns = new RequestTurns();
            var before = RequestTurns.Places;
            using var end = new CancellationTokenSource();
            var http = new DefaultHttpContext { RequestAborted = end.Token };
            http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.58");
            try
            {
                RequestTurns.Places = RequestTurns.KeptForCasters;
                var queued = WithResource(http, () => throw new InvalidOperationException("The request has no turn"), turns);
                try
                {
                    Assert.False(queued.IsCompleted);
                    Assert.Equal(0, BlockServeLimits.PublicUseForTests.Turns);
                }
                finally
                {
                    end.Cancel();
                    await queued;
                }
            }
            finally { RequestTurns.Places = before; }
        }

        [Theory]
        [InlineData("list")]
        [InlineData("http")]
        [InlineData("validator")]
        public async Task ACallerLeavingDuringAReadDoesNotFreeTheWorkInProgress(string route)
        {
            var limit = BlockServeLimits.MaxConcurrentGlobal;
            var prior = BlockServeLimits.TrackedPeerCount;
            var calls = new List<Task>();
            var source = new AsyncLocal<CancellationTokenSource>();
            int open = 0, peak = 0, asked = 0;
            async Task Ask()
            {
                var height = ++asked;
                var ip = $"192.0.2.{height}";
                using var end = new CancellationTokenSource();
                source.Value = end;
                if (route == "http")
                {
                    var http = new DefaultHttpContext { RequestAborted = end.Token };
                    http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                    var controller = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = http } };
                    await WithResource(http, () =>
                    {
                        Assert.IsType<OkObjectResult>(controller.GetBlock(height).Result);
                        return Task.CompletedTask;
                    });
                }
                else
                {
                    using var hub = new P2PValidatorServer { Context = Peer(ip).Context };
                    Mock.Get(hub.Context).SetupGet(x => x.ConnectionAborted).Returns(end.Token);
                    if (route == "list") await hub.SendBlockList(height, height);
                    else await hub.SendBlockVal(height - 1);
                }
            }

            // Start the next call inside the actual block read. The first call beyond the
            // limit must wait asynchronously until one of the reads unwinds.
            WatchedStore.Around(DbContext.DB, (method, collection) =>
            {
                if (method != "Query" || collection != DbContext.RSRV_BLOCKS) return;
                peak = Math.Max(peak, ++open);
                try
                {
                    source.Value!.Cancel();
                    if (asked <= limit) calls.Add(Ask());
                }
                finally { open--; }
            });
            await Ask();
            await Task.WhenAll(calls);
            Assert.Equal(limit + 1, asked);
            Assert.Equal(limit, peak);
            Assert.Equal(prior, BlockServeLimits.TrackedPeerCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheSourceStaysWithTheHubWorkEvenIfTheHubIsDisposed(bool dispose)
        {
            const string ip = "192.0.2.81";
            var prior = BlockServeLimits.TrackedPeerCount;
            using var end = new CancellationTokenSource();
            using var hub = Peer(ip);
            Mock.Get(hub.Context).SetupGet(x => x.ConnectionAborted).Returns(end.Token);
            var reads = 0;
            bool? hadRoom = null;
            using (var first = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.Zero))
            {
                Assert.NotNull(first);
                WatchedStore.Around(DbContext.DB, (method, collection) =>
                {
                    if (method != "Query" || collection != DbContext.RSRV_BLOCKS || ++reads != 1) return;
                    if (dispose) hub.Dispose();
                    else end.Cancel();
                    using var other = BlockServeLimits.TryEnterAsync(ip, TimeSpan.Zero).GetAwaiter().GetResult();
                    hadRoom = other != null;
                });
                Assert.Equal("0", await hub.SendBlockList(6, 9));
                Assert.False(hadRoom);
                Assert.Equal(1, reads);
            }
            Assert.Equal(prior, BlockServeLimits.TrackedPeerCount);
            Assert.Equal(4, Decode(await ListFrom(ip, 6, 9)).Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnHttpActionThatEndsWithoutAResultReturnsItsPlace(bool cancel)
        {
            var prior = BlockServeLimits.TrackedPeerCount;
            using var end = new CancellationTokenSource();
            var http = new DefaultHttpContext { RequestAborted = end.Token };
            http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.40");
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WithResource(http, () => Task.FromCanceled(new CancellationToken(true))));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => WithResource(http, () => throw new InvalidOperationException()));
            try { Assert.Equal(prior, BlockServeLimits.TrackedPeerCount); }
            finally { end.Cancel(); }
        }

        [Fact]
        public async Task ACallerLeavingInLineNeverStartsTheRead()
        {
            const string ip = "192.0.2.83";
            var prior = BlockServeLimits.TrackedPeerCount;
            using (var a = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.Zero))
            using (var b = await BlockServeLimits.TryEnterAsync(ip, TimeSpan.Zero))
            using (var end = new CancellationTokenSource())
            using (var hub = Peer(ip))
            {
                Mock.Get(hub.Context).SetupGet(x => x.ConnectionAborted).Returns(end.Token);
                var before = BlockchainData.WholeBlockReadsForTests;
                var waiting = hub.SendBlockList(9, 10);
                Assert.False(waiting.IsCompleted);
                end.Cancel();
                Assert.Equal("0", await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
                Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
            }
            Assert.Equal(prior, BlockServeLimits.TrackedPeerCount);
        }

        [Fact]
        public async Task AListContinuesForAnotherReaderWhenItsFirstCallerLeaves()
        {
            using var end = new CancellationTokenSource();
            using var hub = Peer("192.0.2.91");
            Mock.Get(hub.Context).SetupGet(x => x.ConnectionAborted).Returns(end.Token);
            using var firstRead = new ManualResetEventSlim();
            using var joined = new ManualResetEventSlim();
            var reads = 0;
            WatchedStore.Around(DbContext.DB, (method, collection) =>
            {
                if (method != "Query" || collection != DbContext.RSRV_BLOCKS || Interlocked.Increment(ref reads) != 1) return;
                firstRead.Set();
                if (!joined.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            });

            var first = Task.Run(() => hub.SendBlockList(10, 15));
            Assert.True(firstRead.Wait(TimeSpan.FromSeconds(10)));
            var next = Task.Run(() => ListFrom("192.0.2.92", 10, 15));
            bool shared;
            try
            {
                shared = SpinWait.SpinUntil(() => BlockReplies.ListReadersForTests == 2, TimeSpan.FromSeconds(5));
                end.Cancel();
            }
            finally { joined.Set(); }
            Assert.Equal("0", await first);
            var reply = await next;
            Assert.True(shared);
            Assert.Equal(6, Decode(reply).Count);
            Assert.Equal(reply, await ListFrom("192.0.2.93", 10, 15));
            Assert.Equal(6, reads);
            Assert.Equal(0, BlockReplies.ListReadersForTests);
            Assert.Equal((0, 0, 0, 0L), BlockServeLimits.PublicUseForTests);
        }

        [Fact]
        public async Task WorkAndDeliveryReleaseEachPlaceOnceWhateverEndsFirst()
        {
            var random = new Random(1305);
            for (var i = 0; i < 100; i++)
            {
                using var end = new CancellationTokenSource();
                using var place = await BlockServeLimits.Take("192.0.2.94", end.Token, end.Cancel);
                Assert.NotNull(place);
                bool left = random.Next(3) == 0;
                if (left) end.Cancel();
                Assert.Equal((1, 1, 0, 0L), BlockServeLimits.PublicUseForTests);
                var bytes = random.Next(1000);
                Assert.Equal(!left, place!.Send(bytes));
                var events = new Action[] { end.Cancel, place.WorkEnded, place.CallerEnded, place.Dispose };
                foreach (var action in events.OrderBy(_ => random.Next())) action();
                Assert.Equal((0, 0, 0, 0L), BlockServeLimits.PublicUseForTests);
            }

            // Exercise real expiry and displacement, then let late completions and
            // connection callbacks run in either order on the same places.
            var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var a = new CancellationTokenSource();
            using var b = new CancellationTokenSource();
            using var large = await BlockServeLimits.Take("192.0.2.95", a.Token, a.Cancel);
            using var small = await BlockServeLimits.Take("192.0.2.96", b.Token, () => { b.Cancel(); expired.TrySetResult(true); });
            Assert.True(large!.Send(BlockServeLimits.SourceBytes));
            Assert.True(small!.Send(1));
            large.WorkEnded();
            small.WorkEnded();
            await expired.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(b.IsCancellationRequested);
            Assert.False(a.IsCancellationRequested);
            using var later = await BlockServeLimits.Take("192.0.2.95", default, () => { });
            Assert.True(later!.Send(1));
            Assert.True(a.IsCancellationRequested);
            var late = new Action[] { a.Cancel, b.Cancel, large.Dispose, small.Dispose, later.WorkEnded, later.CallerEnded };
            foreach (var action in late.OrderBy(_ => random.Next())) action();
            Assert.Equal((0, 0, 0, 0L), BlockServeLimits.PublicUseForTests);
        }
    }
}
