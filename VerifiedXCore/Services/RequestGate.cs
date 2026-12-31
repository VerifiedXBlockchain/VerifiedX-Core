using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// What others ask of this node (the API and the servers its peers use), counted while it is under way, so that an exit
    /// can refuse more of it and wait for the rest before it closes a store: an answer given out stands for what was saved.
    /// </summary>
    public static class RequestGate
    {
        public enum Side { Api, Peers }

        /// <summary>Given with every refusal of a closing node. The warden reads it: such a node is busy ending, not hung.</summary>
        public const string ClosingHeader = "Node-Closing";
        private const string ClosingMessage = "The node is closing.";

        private sealed class Request
        {
            public Action? CutOff;
            public bool Ended;
            public SemaphoreSlim? Answer;
        }

        private static readonly object Gate = new();
        private static readonly HashSet<Request> UnderWay = new();
        private static readonly bool[] Refusing = new bool[2];
        private static readonly AsyncLocal<Request?> OfThisFlow = new();

        internal static bool Refuses(Side side) { lock (Gate) return Refusing[(int)side]; }

        internal static int CountUnderWay { get { lock (Gate) return UnderWay.Count; } }

        /// <summary>No request of this side is let in from here on.</summary>
        internal static void Refuse(Side side) { lock (Gate) Refusing[(int)side] = true; }

        private static Request? Enter(Side side, Action? cutOff)
        {
            lock (Gate)
            {
                if (Refusing[(int)side]) return null;
                var request = new Request { CutOff = cutOff };
                UnderWay.Add(request);
                return OfThisFlow.Value = request;          // flows to what the request calls
            }
        }

        private static void End(Request? request)
        {
            if (request == null) return;
            lock (Gate)
            {
                request.Ended = true;
                UnderWay.Remove(request);
            }
        }

        /// <summary>
        /// The request this is called from is not waited for any more: the one that asked for the exit and only waits for it,
        /// or a stream that runs until its reader leaves and saves nothing.
        /// </summary>
        internal static void NotWaitedFor() => End(OfThisFlow.Value);

        /// <summary>The hub call this is called from is answered once its method has ended and what this returns is released (<see cref="HubCalls"/>). Null outside a call.</summary>
        internal static SemaphoreSlim? HoldAnswer() => OfThisFlow.Value is { } request ? request.Answer ??= new SemaphoreSlim(0, 1) : null;

        /// <summary>
        /// The request this is called from is not waited for until the scope ends, and is again after it: for a step an exit waits
        /// for on its own, and no longer than it must (the block lock: <see cref="BlockValidatorService.TakeBlockLockForExitAsync"/>).
        /// </summary>
        internal static IDisposable AsideWhile()
        {
            var request = OfThisFlow.Value;
            lock (Gate) if (request == null || !UnderWay.Remove(request)) return new Aside(null);
            return new Aside(request);
        }

        private sealed class Aside : IDisposable
        {
            private Request? _request;
            public Aside(Request? request) => _request = request;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _request, null) is not { } request) return;
                lock (Gate) if (!request.Ended) UnderWay.Add(request);
            }
        }

        /// <summary>
        /// Waits for the requests under way. Those still there after <paramref name="patience"/> have their connection cut,
        /// which ends one that waits for a slow sender or reader. False when some are left at the end of <paramref name="left"/>.
        /// </summary>
        internal static async Task<bool> WaitForThoseUnderWayAsync(TimeSpan patience, Func<TimeSpan> left)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var cut = false;
            while (true)
            {
                List<Request> still;
                lock (Gate)
                {
                    if (UnderWay.Count == 0) return true;
                    still = UnderWay.ToList();
                }
                if (left() == TimeSpan.Zero) return false;
                if (!cut && clock.Elapsed >= patience)
                {
                    cut = true;
                    foreach (var request in still)
                        try { request.CutOff?.Invoke(); }
                        catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine(ex); } // it ended meanwhile
                }
                await Task.Delay(10);
            }
        }

        /// <summary>One piece of work for a peer that comes by neither of the ways below. Dropped once the node closes.</summary>
        internal static async Task RunAsync(Side side, Func<Task> work)
        {
            var request = Enter(side, null);
            if (request == null) return;
            try { await work(); }
            finally { End(request); }
        }

        /// <summary>For a server's pipeline, before anything of it reads or writes a store.</summary>
        public static IApplicationBuilder UseRequestGate(this IApplicationBuilder app, Side side) => app.Use(async (context, next) =>
        {
            var request = Enter(side, context.Abort);
            if (request == null) { await RefuseAsync(context); return; }
            try { await next(); }
            finally { End(request); }
        });

        /// <summary>For a server that has hubs only: a connection lasts for days and is not waited for, its calls are (<see cref="HubCalls"/>).</summary>
        public static IApplicationBuilder UseRequestGateForHubs(this IApplicationBuilder app) => app.Use((context, next) =>
            Refuses(Side.Peers) ? RefuseAsync(context) : next());

        private static Task RefuseAsync(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers[ClosingHeader] = "1";
            return context.Response.WriteAsync(ClosingMessage);
        }

        /// <summary>Every call a peer makes on an open hub connection, and the opening of one.</summary>
        public sealed class HubCalls : IHubFilter
        {
            public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext call, Func<HubInvocationContext, ValueTask<object?>> next)
            {
                if (P2P.HubTransports.GaveItsPlaceUp(call.Context)) return null; // nobody hears its answer
                var request = Enter(Side.Peers, call.Context.Abort) ?? throw new HubException(ClosingMessage);
                try { return await next(call); }
                finally
                {
                    End(request);
                    if (request.Answer != null)
                    {
                        // The method has ended, so nothing of the call is needed any more: what it was sent with is let go before the wait.
                        if (call.HubMethodArguments is object?[] sent) Array.Clear(sent);
                        await Task.WhenAny(request.Answer.WaitAsync(call.Context.ConnectionAborted)); // ends without a throw when the caller leaves
                    }
                }
            }

            public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
            {
                var request = Enter(Side.Peers, context.Context.Abort) ?? throw new HubException(ClosingMessage);
                try { await next(context); }
                finally { End(request); }
            }
        }

        /// <summary>Tests: as before any exit was asked for.</summary>
        internal static void ResetForTests()
        {
            lock (Gate)
            {
                UnderWay.Clear();
                Refusing[0] = Refusing[1] = false;
            }
        }
    }
}
