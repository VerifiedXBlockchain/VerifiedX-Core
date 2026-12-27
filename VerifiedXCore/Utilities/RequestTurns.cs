using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// Requests to the validators' port take turns at this node's threads: <see cref="Places"/> at a time, whatever route they ask for.
    /// Anyone may ask there, as many at once as they like, and a request may wait for a lock or a store this node signs with. Without a
    /// limit such requests hold every thread the pool has. This node then waits for one of them as it signs (LiteDB writes on a thread of
    /// the pool), and they wait for it to have signed.
    /// A request waits for its turn without a thread. The turns go to a caster, to the next of the other callers' networks, and to whoever
    /// waits longest, one after the other: so nobody keeps the casters from each other, one network with many requests keeps no other's
    /// behind them, and one among many networks is not left behind by its neighbours' requests either.
    /// It has its turn for as long as it keeps a thread: until its action answers or first waits for something (another node, a delay), and
    /// not while its body comes in or its answer goes out, which a caller can make slow. One that keeps its thread longer than
    /// <see cref="TurnMs"/> leaves its place to the next, so that nothing a route waits for closes this port.
    /// </summary>
    internal sealed class RequestTurns : IAsyncActionFilter
    {
        /// <summary>How many requests have a turn at a time. (Tests change it.)</summary>
        internal static int Places = 8;

        /// <summary>Of these so many are kept for casters, who give each other a few seconds: they wait for no other's turn to end, however slow those are.</summary>
        internal const int KeptForCasters = 2;

        /// <summary>
        /// The most turns of casters, and of the others, that are over while the request still keeps its thread: each is a thread more.
        /// Where there are so many, the next such request keeps its place too. (Tests lower it.)
        /// </summary>
        internal static int MostOverdue = 64;

        /// <summary>
        /// How much may wait, of casters and of the others each: a request counts as one, and one more for each <see cref="BodyPart"/> of
        /// its body, which is in memory by then. More is refused, which costs less than to wait but has the callers back at once: so it is
        /// far more than the callers there are at a busy time. (Tests lower it.)
        /// </summary>
        internal static int MostWaiting = 4_096;
        private const int BodyPart = 4 * 1024;

        private const int TurnMs = 1_000;

        /// <summary>The requests of one caller that wait: a caster's address, or another's network.</summary>
        private sealed class Line
        {
            public readonly string Caller;
            public readonly Side Side;
            public readonly LinkedList<Waiting> Requests = new();
            public readonly LinkedListNode<Line> InSide;
            public int Waiting;
            public Line(string caller, Side side) => (Caller, Side, InSide) = (caller, side, new(this));
        }

        /// <summary>The casters' lines or the others', whose turn is next first.</summary>
        private sealed class Side
        {
            public readonly LinkedList<Line> Lines = new();
            public int Waiting, Turns, Overdue;
        }

        private sealed class Waiting : TaskCompletionSource<bool>
        {
            public readonly Line Line;
            public readonly int Size;
            public readonly LinkedListNode<Waiting> InLine, InAll;
            public Waiting(Line line, int size) : base(TaskCreationOptions.RunContinuationsAsynchronously) => (Line, Size, InLine, InAll) = (line, size, new(this), new(this));
        }

        private readonly object _sync = new();
        private readonly Dictionary<string, Line> _lines = new(StringComparer.Ordinal);
        private readonly Side _casters = new(), _others = new();
        private readonly LinkedList<Waiting> _longest = new();
        private int _next;

        /// <summary>Whether <paramref name="side"/> may have one more turn now.</summary>
        private bool HasAPlaceFor(Side side) =>
            _casters.Turns + _others.Turns < Places && (side == _casters || _others.Turns < Places - KeptForCasters);

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var http = context.HttpContext;
            var address = RemoteIp.Text(http.Connection.RemoteIpAddress) ?? "";
            var caster = BanService.IsCasterIP(address);
            var body = http.Request.ContentLength ?? (HttpMethods.IsGet(http.Request.Method) ? 0 : 64 * 1024); // (one of unknown length: as long as they come without being counted, BodiesInProgress)
            var (turn, full) = await TakeAsync(caster ? address : RemoteIp.Group(http.Connection.RemoteIpAddress) ?? "", caster,
                1 + (int)Math.Min(body / BodyPart, MostWaiting), http.RequestAborted);
            if (turn == null)
            {
                context.Result = full ? new StatusCodeResult(StatusCodes.Status503ServiceUnavailable) : new EmptyResult();
                return;
            }
            using var mine = turn;
            var action = next(); // comes back once the action answered or waits
            mine.Dispose();
            await action;
        }

        /// <summary>A turn for <paramref name="caller"/>, given back when disposed; none when too many wait (full) or the caller left before it came.</summary>
        internal async Task<(IDisposable? Turn, bool Full)> TakeAsync(string caller, bool caster, int size, CancellationToken left)
        {
            Waiting mine;
            lock (_sync)
            {
                var side = caster ? _casters : _others;
                if (HasAPlaceFor(side))
                {
                    side.Turns++;
                    return (new Turn(this, side), false);
                }
                var known = _lines.TryGetValue(caller, out var line);
                line ??= new Line(caller, side);
                // At most half of what is left for one caller: there is room for the next, however much this one sends.
                if (line.Waiting + 2 * size > MostWaiting - side.Waiting) return (null, true);
                if (!known)
                {
                    _lines[caller] = line;
                    side.Lines.AddLast(line.InSide);
                }
                mine = new Waiting(line, size);
                line.Requests.AddLast(mine.InLine);
                _longest.AddLast(mine.InAll);
                line.Waiting += size;
                side.Waiting += size;
            }
            using var leaves = left.Register(() =>
            {
                lock (_sync)
                    if (mine.InAll.List != null)
                    {
                        Remove(mine);
                        mine.TrySetResult(false);
                    }
            });
            return (await mine.Task ? new Turn(this, mine.Line.Side) : null, false);
        }

        private void Remove(Waiting one)
        {
            _longest.Remove(one.InAll);
            one.Line.Requests.Remove(one.InLine);
            one.Line.Waiting -= one.Size;
            one.Line.Side.Waiting -= one.Size;
            if (one.Line.Requests.Count > 0) return;
            one.Line.Side.Lines.Remove(one.Line.InSide);
            _lines.Remove(one.Line.Caller);
        }

        /// <summary>A turn of <paramref name="of"/> ends: the next begins, if one waits that there is a place for. (With the lock held.)</summary>
        private void GiveBack(Side of)
        {
            of.Turns--;
            for (var i = 0; i < 3; i++) // (where nobody waits, the turn is the one's after)
            {
                var next = (_next = (_next + 1) % 3) switch
                {
                    0 => _casters.Lines.First?.Value.Requests.First?.Value,
                    1 => _others.Lines.First?.Value.Requests.First?.Value,
                    _ => _longest.First?.Value,
                };
                if (next == null || !HasAPlaceFor(next.Line.Side)) continue;
                Remove(next);
                next.Line.Side.Turns++;
                if (next.Line.InSide.List is { } lines)
                {
                    lines.Remove(next.Line.InSide);
                    lines.AddLast(next.Line.InSide);
                }
                next.TrySetResult(true);
                return;
            }
        }

        private sealed class Turn : IDisposable
        {
            private readonly RequestTurns _turns;
            private readonly Side _side;
            private readonly Timer _over;
            private bool _overdue, _ended;

            public Turn(RequestTurns turns, Side side)
            {
                (_turns, _side) = (turns, side);
                _over = new Timer(turn => ((Turn)turn!).Over(), this, Timeout.Infinite, Timeout.Infinite);
                _over.Change(TurnMs, TurnMs); // (begun only now: Over uses it)
            }

            /// <summary>The next has its place, and the pool one thread more until this one's is back.</summary>
            private void Over()
            {
                lock (_turns._sync)
                {
                    if (_overdue || _ended || _side.Overdue >= MostOverdue) return; // (the last: it is asked again)
                    _overdue = true;
                    _side.Overdue++;
                    ContractRequestReads.Threads(1);
                    _turns.GiveBack(_side);
                }
                _over.Dispose();
            }

            public void Dispose()
            {
                lock (_turns._sync)
                {
                    if (_ended) return;
                    _ended = true;
                    if (_overdue)
                    {
                        _side.Overdue--;
                        ContractRequestReads.Threads(-1);
                    }
                    else _turns.GiveBack(_side);
                }
                _over.Dispose();
            }
        }
    }
}
