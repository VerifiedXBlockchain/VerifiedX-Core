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
    [Collection("DbContextSequential")] // (the size of the thread pool is everybody's)
    public class RequestTurnsTests
    {
        private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

        private static async Task<IDisposable?> Take(RequestTurns turns, string caller, CancellationToken left = default, bool caster = false)
        {
            var (turn, full) = await turns.TakeAsync(caller, caster, 1, left);
            Assert.False(full);
            return turn;
        }

        /// <summary>Takes every place: those that others may have, then those kept for casters.</summary>
        private static async Task<List<IDisposable>> AllTaken(RequestTurns turns)
        {
            var taken = new List<IDisposable>();
            for (var i = 0; i < RequestTurns.Places; i++)
            {
                var caster = i >= RequestTurns.Places - RequestTurns.KeptForCasters;
                var next = Take(turns, caster ? "9*" : "a", caster: caster);
                Assert.True(next.IsCompleted);
                taken.Add((await next)!);
            }
            return taken;
        }

        /// <summary>Lets <paramref name="callers"/> wait in this order, then one place serve them one after the other: in which order it does. (Those with a * are casters.)</summary>
        private static async Task<string> Served(params string[] callers)
        {
            var turns = new RequestTurns();
            var taken = await AllTaken(turns);
            var order = new List<string>();
            using var left = new CancellationTokenSource();
            var gone = new[] { Take(turns, "a", left.Token), Take(turns, "z", left.Token) };
            async Task Asks(string caller)
            {
                var turn = await Take(turns, caller, caster: caller.EndsWith('*'));
                lock (order) order.Add(caller);
                turn!.Dispose();
            }
            var asked = callers.Select(Asks).ToList();
            left.Cancel(); // who left takes no turn
            Assert.All(await Task.WhenAll(gone).WaitAsync(Long), Assert.Null);
            Assert.Empty(order);
            taken[0].Dispose();
            taken[0].Dispose(); // given back once
            await Task.WhenAll(asked).WaitAsync(Long);

            // All places are free again, and no more than there are.
            taken.ForEach(t => t.Dispose());
            taken = await AllTaken(turns);
            var one = Take(turns, "a");
            Assert.False(one.IsCompleted);
            taken.ForEach(t => t.Dispose());
            using var last = await one.WaitAsync(Long);
            Assert.NotNull(last);
            return string.Join(" ", order);
        }

        /// <summary>The next network, then whoever waits longest: neither many requests of one network nor many networks leave one behind.</summary>
        [Fact]
        public async Task TheNextNetwork_AndWhoWaitsLongest_TakeTurns()
        {
            Assert.Equal("a a b a c a a", await Served("a", "a", "a", "a", "a", "b", "c"));
            Assert.Equal("a a b a c a d e f g h i", await Served("a", "a", "a", "a", "b", "c", "d", "e", "f", "g", "h", "i"));
        }

        /// <summary>Every third turn is a caster's, one caster after the other, whoever else waits; and it is not all casters'.</summary>
        [Fact]
        public async Task ACasterWaitsBehindNobodyButCasters()
        {
            Assert.Equal("a a 1* b a 2* c a 1* d", await Served("a", "a", "a", "a", "b", "c", "d", "1*", "1*", "2*"));
            Assert.Equal("a 1* 2* 1* 1*", await Served("1*", "1*", "1*", "2*", "a"));
        }

        /// <summary>However many others have or wait for a turn, and however long they keep it, a caster has one at once.</summary>
        [Fact]
        public async Task TwoPlacesAreKeptForCasters()
        {
            var turns = new RequestTurns();
            using var left = new CancellationTokenSource();
            var others = Enumerable.Range(0, 40).Select(i => Take(turns, $"n{i}", left.Token)).ToList();
            Assert.Equal(RequestTurns.Places - RequestTurns.KeptForCasters, others.Count(o => o.IsCompleted));
            for (var i = 0; i < 20; i++)
            {
                var caster = Take(turns, "1*", caster: true);
                Assert.True(caster.IsCompleted);
                (await caster)!.Dispose(); // (and it does not go to one of the others)
            }
            Assert.Equal(RequestTurns.Places - RequestTurns.KeptForCasters, others.Count(o => o.IsCompleted));
            left.Cancel();
            (await Task.WhenAll(others).WaitAsync(Long)).ToList().ForEach(o => o?.Dispose());
        }

        /// <summary>Requests that keep their threads for good take so many and no more; the next turn begins when one of them ends, and casters go on.</summary>
        [Fact]
        public async Task OnlySoManyKeepAThreadBeyondTheirTurn()
        {
            var most = RequestTurns.MostOverdue;
            RequestTurns.MostOverdue = 2;
            try
            {
                var turns = new RequestTurns();
                using var left = new CancellationTokenSource();
                var asked = Enumerable.Range(0, 20).Select(i => Take(turns, $"n{i}", left.Token)).ToList();
                var places = RequestTurns.Places - RequestTurns.KeptForCasters;
                int Begun() => asked.Count(a => a.IsCompleted);
                Assert.Equal(places, Begun());
                Assert.True(SpinWait.SpinUntil(() => Begun() == places + 2, Long));
                await Task.Delay(1_500);
                Assert.Equal(places + 2, Begun());
                using (var caster = await Take(turns, "1*", caster: true).WaitAsync(TimeSpan.FromMilliseconds(900))) Assert.NotNull(caster);
                (await asked[0])!.Dispose(); // (whether it is one of the two that are over, or has its turn still)
                Assert.True(SpinWait.SpinUntil(() => Begun() == places + 3, Long));
                left.Cancel();
                (await Task.WhenAll(asked).WaitAsync(Long)).ToList().ForEach(a => a?.Dispose());
            }
            finally { RequestTurns.MostOverdue = most; }
        }

        /// <summary>So much waits and no more, a caller's no more than half of what is left; casters have a line of their own.</summary>
        [Fact]
        public async Task TheLineIsFull_ForTheCallerThatFillsIt_First()
        {
            var most = RequestTurns.MostWaiting;
            RequestTurns.MostWaiting = 8;
            using var left = new CancellationTokenSource();
            try
            {
                var turns = new RequestTurns();
                var taken = await AllTaken(turns);
                var waiting = new List<Task>();
                async Task<int> Fit(string caller, bool caster = false, int size = 1)
                {
                    for (var n = 0; ; n++)
                    {
                        var asked = turns.TakeAsync(caller, caster, size, left.Token);
                        if (asked.IsCompleted)
                        {
                            Assert.True((await asked).Full);
                            return n;
                        }
                        waiting.Add(asked);
                    }
                }
                Assert.Equal(0, await Fit("a", size: 9));
                Assert.Equal(4, await Fit("a"));
                Assert.Equal(2, await Fit("b"));
                Assert.Equal(1, await Fit("c"));
                Assert.Equal(0, await Fit("d"));
                Assert.Equal(1, await Fit("1", caster: true, size: 3));
                Assert.Equal(2, await Fit("2", caster: true));
                left.Cancel();
                await Task.WhenAll(waiting).WaitAsync(Long);
                left.Dispose();
                var again = turns.TakeAsync("e", false, 1, default);
                Assert.False(again.IsCompleted); // there is room again
                taken.ForEach(t => t.Dispose());
                using var last = (await again.WaitAsync(Long)).Turn;
                Assert.NotNull(last);
            }
            finally { RequestTurns.MostWaiting = most; }
        }

        /// <summary>A caster is known by its address: its neighbours fill the line of their network, not its own.</summary>
        [Fact]
        public async Task ACasterHasALineOfItsOwn_ByItsAddress()
        {
            var (most, casters) = (RequestTurns.MostWaiting, Globals.BlockCasters);
            (RequestTurns.MostWaiting, Globals.BlockCasters) = (2, new System.Collections.Concurrent.ConcurrentBag<VerifiedXCore.Models.Peers> { new() { PeerIP = "10.7.7.1", ValidatorAddress = "x" } });
            try
            {
                var turns = new RequestTurns();
                var taken = await AllTaken(turns);
                var run = new List<string>();
                (ActionExecutingContext Context, Task Asked) Asks(string ip)
                {
                    var http = new DefaultHttpContext();
                    http.Request.Method = "GET";
                    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
                    var context = new ActionExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>(), new Dictionary<string, object?>(), this);
                    return (context, turns.OnActionExecutionAsync(context, () =>
                    {
                        lock (run) run.Add(ip);
                        return Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), this));
                    }));
                }
                var neighbour = Asks("10.7.7.2");
                var tooMany = Asks("10.7.7.3");
                var caster = Asks("::ffff:10.7.7.1");
                await tooMany.Asked.WaitAsync(Long);
                Assert.Equal(503, Assert.IsType<StatusCodeResult>(tooMany.Context.Result).StatusCode);
                Assert.False(neighbour.Asked.IsCompleted || caster.Asked.IsCompleted);
                taken.ForEach(t => t.Dispose());
                await Task.WhenAll(neighbour.Asked, caster.Asked).WaitAsync(Long);
                Assert.Equal(new[] { "10.7.7.2", "::ffff:10.7.7.1" }, run.OrderBy(x => x, StringComparer.Ordinal));
            }
            finally { (RequestTurns.MostWaiting, Globals.BlockCasters) = (most, casters); }
        }

        /// <summary>Nothing that keeps its thread for good keeps the port closed: after a second the next has its turn, and the pool a thread more until it is back.</summary>
        [Fact]
        public async Task ATurnEnds_HoweverLongTheThreadIsKept()
        {
            ThreadPool.GetMinThreads(out var before, out _);
            int More() { ThreadPool.GetMinThreads(out var now, out _); return now - before; }
            var turns = new RequestTurns();
            var kept = await AllTaken(turns);
            using var next = await Take(turns, "b").WaitAsync(Long);
            Assert.NotNull(next);
            Assert.True(SpinWait.SpinUntil(() => More() >= RequestTurns.Places, Long), $"{More()}");
            kept.ForEach(t => t.Dispose());
            next!.Dispose();
            Assert.Equal(0, More());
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
            var next = Take(turns, "b");
            using var given = await next.WaitAsync(TimeSpan.FromMilliseconds(900)); // sooner than its turn ends anyway
            Assert.NotNull(given);
            Assert.All(begun, b => Assert.Equal(fails, b.IsFaulted));
            answer.SetResult(new ActionExecutedContext(asks, new List<IFilterMetadata>(), this));
            if (!fails) await Task.WhenAll(begun).WaitAsync(Long);
        }

        /// <summary>The action of a caller that left while it waited is not run, nor that of one there is no room for: it is told to come again.</summary>
        [Fact]
        public async Task ACallerThatLeft_OrFindsNoRoom_RunsNothing()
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

            var most = RequestTurns.MostWaiting;
            RequestTurns.MostWaiting = 0;
            try { await turns.OnActionExecutionAsync(context, () => throw new InvalidOperationException("run")).WaitAsync(Long); }
            finally { RequestTurns.MostWaiting = most; }
            Assert.Equal(503, Assert.IsType<StatusCodeResult>(context.Result).StatusCode);
            taken.ForEach(t => t.Dispose());
        }
    }
}
