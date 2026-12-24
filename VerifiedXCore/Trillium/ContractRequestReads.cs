using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Newtonsoft.Json;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// The contract code this node reads because a request asked for it (its API, its arbiter). One read can take most of a second and
    /// hundreds of megabytes, and a request costs its sender next to nothing, so <see cref="Places"/> run at a time, a quarter of the
    /// node's processors, and the others wait for a place. They are taken where the code is run or parsed (<see cref="Place"/>), so a
    /// route has them without asking.
    /// A read that has begun to wait is never refused: many callers take a read that failed for an answer ("not a vault", "no holders").
    /// Its wait holds a thread, so requests are held back before that, at the door (<see cref="EnterAsync"/>): of the routes seen to
    /// read contract code, <see cref="MostInside"/> requests are worked on at a time. One that finds no room waits there, holding no
    /// thread, and is told the node is busy once that took <see cref="DoorWaitMs"/>, with nothing done for it yet.
    /// Both go round the callers (<see cref="RemoteIp.Group"/>), so one caller's many requests do not keep another's waiting.
    /// What a read leaves in memory stops the whole node while it is cleared, so even a few of them make a block take several times as
    /// long: none begins while a block is judged or applied, for as long as a request can wait for that (<see cref="GivesWayMs"/>).
    /// This node's own choice, never a block's or a transaction's: what is read to judge or apply one takes no part in it
    /// (<see cref="ContractReadScope.ForItself"/>), nor does what this node reads with no request waiting for it.
    /// </summary>
    internal static class ContractRequestReads
    {
        /// <summary>How many reads run at once for requests. (Tests lower it.)</summary>
        internal static int Places = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);

        /// <summary>The most requests worked on at once on the routes that read contract code. (Tests lower it.)</summary>
        internal static int MostInside = 128;

        /// <summary>The most requests waiting at the door; past that one is told at once that the node is busy. (Tests lower it.)</summary>
        internal static int MostAtDoor = 512;

        /// <summary>How long a request waits at the door. (Tests lower it.)</summary>
        internal static int DoorWaitMs = 10_000;

        /// <summary>
        /// How long, together, one request's reads wait for blocks, in line or with a place: a node that catches up judges one after
        /// another, and a wallet is to be answered meanwhile. (Tests lower it.)
        /// </summary>
        internal static int GivesWayMs = 3_000;

        internal const string Busy = "This node is reading as much contract code as it does at once. Ask again shortly.";

        /// <summary>What one caller has here now; kept while it has anything. Served: when it last got a place, in turns.</summary>
        private sealed class Caller
        {
            public int Inside, AtDoor, Reading, Waiting;
            public long Served;
        }

        /// <summary>A request being worked on, or waiting to be.</summary>
        private sealed class Request
        {
            public string Caller = "";
            public Endpoint? Route;
            public bool Inside;
            public bool Ended;
            public long GaveWayMs;
            public readonly TaskCompletionSource<bool> LetIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static readonly object Gate = new();
        private static readonly Dictionary<string, Caller> Callers = new(StringComparer.Ordinal);
        private static readonly HashSet<Endpoint> Routes = new(); // those that were seen to read contract code
        private static readonly List<Request> Door = new();
        private static readonly List<(string Caller, TaskCompletionSource<bool> Placed)> Line = new();
        private static int _inside, _reading;
        private static long _turn;

        private static readonly AsyncLocal<Request?> Current = new();
        private static readonly AsyncLocal<bool> HoldsPlace = new();

        /// <summary>The requests worked on, those at the door, the reads that run and those that wait for a place, now (tests).</summary>
        internal static (int Inside, int AtDoor, int Reading, int Waiting) NowForTests { get { lock (Gate) return (_inside, Door.Count, _reading, Line.Count); } }

        /// <summary>
        /// A place to read contract code in, until disposed; the caller waits for it here. Null, at once, when no request waits for the read,
        /// when it judges or applies a block or a transaction, and inside a read that has a place.
        /// </summary>
        public static IDisposable? Place()
        {
            if (Current.Value is not { } request || HoldsPlace.Value || !ContractReadScope.ForItself) return null;
            TaskCompletionSource<bool>? wait = null;
            var (since, givesWay) = (Environment.TickCount64, ContractReadScope.BlockAtWork);
            lock (Gate)
            {
                if (request.Ended) return null; // work a request began and left running: a validator's block loop, say
                if (request.Route != null) Routes.Add(request.Route);
                if (!request.Inside) CountInside(request);
                var caller = Of(request.Caller);
                if (caller.Reading == 0 && caller.Waiting == 0) caller.Served = _turn;
                if (_reading < Places) Give(caller);
                else
                {
                    caller.Waiting++;
                    Line.Add((request.Caller, wait = new(TaskCreationOptions.RunContinuationsAsynchronously)));
                }
            }
            wait?.Task.Wait();
            HoldsPlace.Value = true;
            for (; ContractReadScope.BlockAtWork; givesWay = true)
            {
                var now = Environment.TickCount64;
                if (givesWay && Interlocked.Add(ref request.GaveWayMs, now - since) >= GivesWayMs) break;
                since = now;
                Thread.Sleep(10);
            }
            return new Held(request.Caller);
        }

        private static void Give(Caller caller)
        {
            _reading++;
            caller.Reading++;
            caller.Served = ++_turn;
        }

        private sealed class Held : IDisposable
        {
            private readonly string _caller;
            private int _disposed;
            public Held(string caller) => _caller = caller;

            /// <summary>The place goes to the caller with the fewest reads running, of those to the one that got one least lately.</summary>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
                HoldsPlace.Value = false;
                lock (Gate)
                {
                    _reading--;
                    Of(_caller).Reading--;
                    if (Line.Count > 0)
                    {
                        var next = Line.MinBy(w => (Of(w.Caller).Reading, Of(w.Caller).Served));
                        Line.Remove(next);
                        Of(next.Caller).Waiting--;
                        Give(Of(next.Caller));
                        next.Placed.SetResult(true);
                    }
                    Forget(_caller);
                }
            }
        }

        /// <summary>Waits until there is room for the request; false when there was none in time, or its caller went away.</summary>
        private static async Task<bool> EnterAsync(Request request, CancellationToken aborted)
        {
            lock (Gate)
            {
                if (request.Route == null || !Routes.Contains(request.Route)) return true;
                var caller = Of(request.Caller);
                if (HasRoom(caller.Inside, _inside, MostInside)) { CountInside(request); return true; }
                if (!HasRoom(caller.AtDoor, Door.Count, MostAtDoor)) { Forget(request.Caller); return false; }
                caller.AtDoor++;
                Door.Add(request);
            }
            try { await request.LetIn.Task.WaitAsync(TimeSpan.FromMilliseconds(DoorWaitMs), aborted); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
            lock (Gate)
            {
                if (Door.Remove(request)) Of(request.Caller).AtDoor--;
                Forget(request.Caller);
                return request.Inside;
            }
        }

        /// <summary>Whether a caller with <paramref name="own"/> of the <paramref name="all"/> there now has room for one more: it fills no more than a fifth, and one with none finds room while there is any.</summary>
        private static bool HasRoom(int own, int all, int most) => 4 * own < most - all;

        private static void CountInside(Request request)
        {
            request.Inside = true;
            _inside++;
            Of(request.Caller).Inside++;
        }

        private static void End(Request request)
        {
            lock (Gate)
            {
                request.Ended = true;
                if (!request.Inside) return;
                _inside--;
                Of(request.Caller).Inside--;
                Forget(request.Caller);
                while (Door.Where(r => HasRoom(Of(r.Caller).Inside, _inside, MostInside)).MinBy(r => Of(r.Caller).Inside) is { } next)
                {
                    Door.Remove(next);
                    Of(next.Caller).AtDoor--;
                    CountInside(next);
                    next.LetIn.SetResult(true);
                }
            }
        }

        private static Caller Of(string caller) => Callers.TryGetValue(caller, out var known) ? known : Callers[caller] = new();

        private static void Forget(string caller)
        {
            if (Callers.TryGetValue(caller, out var c) && c is { Inside: 0, AtDoor: 0, Reading: 0, Waiting: 0 }) Callers.Remove(caller);
        }

        /// <summary>Works on a request once there is room for it, its reads taking places; false when it was not worked on (<see cref="Busy"/>).</summary>
        private static async Task<bool> RunAsync(HttpContext context, Func<Task> work)
        {
            var request = new Request { Caller = RemoteIp.Group(context.Connection.RemoteIpAddress) ?? "", Route = context.GetEndpoint() };
            if (!await EnterAsync(request, context.RequestAborted)) return false;
            Current.Value = request;
            try { await work(); }
            finally { End(request); }
            return true;
        }

        /// <summary>
        /// The door of a host of controllers: the last filter before an action, so a request that is not allowed in, or whose body is not
        /// here yet, does not come to it.
        /// </summary>
        internal sealed class Filter : IAsyncActionFilter, IOrderedFilter
        {
            public int Order => int.MaxValue;

            public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
            {
                if (!await RunAsync(context.HttpContext, () => next()))
                    context.Result = new ContentResult { StatusCode = StatusCodes.Status503ServiceUnavailable, ContentType = "application/json", Content = BusyAnswer };
            }
        }

        /// <summary>The door of a host whose routes are mapped one by one, after routing.</summary>
        internal static void UseContractRequestReads(this IApplicationBuilder app) => app.Use(async (HttpContext context, Func<Task> next) =>
        {
            if (await RunAsync(context, next)) return;
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(BusyAnswer);
        });

        private static string BusyAnswer => JsonConvert.SerializeObject(new { Success = false, Message = Busy });
    }
}
