using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// Requests to the validators' port take turns at this node's threads: <see cref="Places"/> at a time, whatever route they ask for.
    /// Anyone may ask there, as many at once as they like, and a request may wait for a lock or a store this node signs with. Without a
    /// limit such requests hold every thread the pool has. This node then waits for one of them as it signs (LiteDB writes on a thread of
    /// the pool), and they wait for it to have signed.
    /// A request waits for its turn without a thread, the callers one after the other, so that one with many requests keeps nobody else's
    /// behind them. It has its turn for as long as it keeps a thread: until its action answers or first waits for something (another node,
    /// a delay), and not while its body comes in or its answer goes out, which a caller can make slow. One that keeps its thread longer
    /// than <see cref="TurnMs"/> is not counted any more, so that nothing a route waits for closes this port.
    /// </summary>
    internal sealed class RequestTurns : IAsyncActionFilter
    {
        /// <summary>How many requests have a turn at a time. (Tests change it.)</summary>
        internal static int Places = 8;

        private const int TurnMs = 1_000;

        private readonly object _sync = new();
        private readonly Dictionary<string, Queue<TaskCompletionSource<bool>>> _waiting = new(StringComparer.Ordinal);
        /// <summary>The callers in <see cref="_waiting"/>, whose turn is next first.</summary>
        private readonly Queue<string> _callers = new();
        private int _taken;

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var http = context.HttpContext;
            using var turn = await TakeAsync(RemoteIp.Group(http.Connection.RemoteIpAddress) ?? "", http.RequestAborted);
            if (turn == null)
            {
                context.Result = new EmptyResult(); // the caller left
                return;
            }
            var action = next(); // comes back once the action answered or waits
            turn.Dispose();
            await action;
        }

        /// <summary>A turn for <paramref name="caller"/>, given back when disposed; null when the caller left before it came.</summary>
        internal async Task<IDisposable?> TakeAsync(string caller, CancellationToken left)
        {
            TaskCompletionSource<bool> mine;
            lock (_sync)
            {
                if (_taken < Places)
                {
                    _taken++;
                    return new Turn(this);
                }
                mine = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_waiting.TryGetValue(caller, out var line))
                {
                    _waiting[caller] = line = new();
                    _callers.Enqueue(caller);
                }
                line.Enqueue(mine);
            }
            using var leaves = left.Register(() => mine.TrySetResult(false));
            return await mine.Task ? new Turn(this) : null;
        }

        private void GiveBack()
        {
            lock (_sync)
            {
                while (_callers.TryDequeue(out var caller))
                {
                    var line = _waiting[caller];
                    var given = false;
                    while (!given && line.TryDequeue(out var next)) given = next.TrySetResult(true); // (false: that one left)
                    if (line.Count > 0) _callers.Enqueue(caller);
                    else _waiting.Remove(caller);
                    if (given) return; // the place is the next one's
                }
                _taken--;
            }
        }

        private sealed class Turn : IDisposable
        {
            private readonly RequestTurns _turns;
            private readonly Timer _over;
            private int _given;

            public Turn(RequestTurns turns)
            {
                _turns = turns;
                _over = new Timer(turn => ((Turn)turn!).Dispose(), this, TurnMs, Timeout.Infinite);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _given, 1) == 1) return;
                _over.Dispose();
                _turns.GiveBack();
            }
        }
    }
}
