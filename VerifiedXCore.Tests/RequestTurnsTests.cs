using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>Requests to the validators' port take turns at the node's threads (<see cref="RequestTurns"/>).</summary>
    public class RequestTurnsTests
    {
        private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

        private static async Task<List<IDisposable>> AllTaken(RequestTurns turns)
        {
            var taken = new List<IDisposable>();
            for (var i = 0; i < RequestTurns.Places; i++) taken.Add((await turns.TakeAsync("a", default))!);
            return taken;
        }

        /// <summary>A caller with one request is next, however many another has waiting, and one that left takes no turn.</summary>
        [Fact]
        public async Task TheCallersAreNextOneAfterTheOther()
        {
            var turns = new RequestTurns();
            var taken = await AllTaken(turns);
            var order = new List<string>();
            using var left = new CancellationTokenSource();
            var gone = turns.TakeAsync("a", left.Token);
            async Task Asks(string caller)
            {
                var turn = await turns.TakeAsync(caller, default);
                lock (order) order.Add(caller);
                turn!.Dispose();
            }
            var asked = new[] { "a", "a", "a", "b", "b", "c" }.Select(Asks).ToList();
            left.Cancel();
            Assert.Null(await gone.WaitAsync(Long));
            Assert.Empty(order);
            taken[0].Dispose();
            taken[0].Dispose(); // given back once
            await Task.WhenAll(asked).WaitAsync(Long);
            Assert.Equal(new[] { "a", "b", "c", "a", "b", "a" }, order);

            // All places are free again, and no more than there are.
            taken.ForEach(t => t.Dispose());
            taken = await AllTaken(turns);
            var one = turns.TakeAsync("a", default);
            Assert.False(one.IsCompleted);
            taken[0].Dispose();
            Assert.NotNull(await one.WaitAsync(Long));
        }

        /// <summary>Nothing that keeps its thread for good keeps the port closed: after a second the next has its turn.</summary>
        [Fact]
        public async Task ATurnEnds_HoweverLongTheThreadIsKept()
        {
            var turns = new RequestTurns();
            await AllTaken(turns);
            Assert.NotNull(await turns.TakeAsync("b", default).WaitAsync(Long));
        }

        /// <summary>A request that waits for another node or a delay keeps nobody out, and one whose action fails neither.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARequestHasItsTurn_UntilItsActionWaitsOrFails(bool fails)
        {
            var turns = new RequestTurns();
            var asks = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
            var answer = new TaskCompletionSource<ActionExecutedContext>();
            var begun = Enumerable.Range(0, RequestTurns.Places * 3).Select(_ => turns.OnActionExecutionAsync(
                new ActionExecutingContext(asks, new List<IFilterMetadata>(), new Dictionary<string, object?>(), this),
                () => fails ? throw new InvalidOperationException() : answer.Task)).ToList();
            var next = turns.TakeAsync("b", default);
            Assert.NotNull(await next.WaitAsync(TimeSpan.FromMilliseconds(900))); // sooner than its turn ends anyway
            Assert.All(begun, b => Assert.Equal(fails, b.IsFaulted));
            answer.SetResult(new ActionExecutedContext(asks, new List<IFilterMetadata>(), this));
            if (!fails) await Task.WhenAll(begun).WaitAsync(Long);
        }

        /// <summary>The action of a caller that left while it waited is not run.</summary>
        [Fact]
        public async Task ACallerThatLeft_RunsNothing()
        {
            var turns = new RequestTurns();
            var taken = await AllTaken(turns);
            using var left = new CancellationTokenSource();
            var context = new ActionExecutingContext(new ActionContext(new DefaultHttpContext { RequestAborted = left.Token }, new RouteData(), new ActionDescriptor()),
                new List<IFilterMetadata>(), new Dictionary<string, object?>(), this);
            var asked = turns.OnActionExecutionAsync(context, () => throw new InvalidOperationException("run"));
            left.Cancel();
            await asked.WaitAsync(Long);
            Assert.IsType<EmptyResult>(context.Result);
            taken.ForEach(t => t.Dispose());
        }
    }
}
