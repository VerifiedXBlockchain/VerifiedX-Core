using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.P2P
{
    /// <summary>
    /// Block downloads on both hubs and HTTP share the same places. Normal sync asks
    /// for the next block immediately, so it does not use the transaction queue's delay.
    /// </summary>
    public static class BlockServeLimits
    {
        /// <summary>Most blocks one SendBlockList reply may contain.</summary>
        public const int MaxBlocksPerList = 1000;

        /// <summary>Most serialized block bytes one SendBlockList reply may contain (≥ the V2 client's 1 MB
        /// spans; matches the 8 MB batch planned for block streaming V3).</summary>
        public const long MaxListBytes = 8L * 1024 * 1024;

        /// <summary>Concurrent block replies per source (IPv4 address or IPv6 /64), and in total while idle.</summary>
        public const int MaxConcurrentPerIp = 2;
        public static int MaxConcurrentGlobal => Math.Clamp(Environment.ProcessorCount, 3, 6);

        // Use the connection address, never a name in the request. Public downloads,
        // validators and casters have separate queues, turns and reply budgets.
        private static readonly Pool Public = new(), Validators = new(), Casters = new();
        private static readonly BusyTurns Busy = new(Casters, Validators, Public);
        internal sealed class Pool
        {
            internal readonly SemaphoreSlim Next = new(1, 1);
            internal readonly SemaphoreSlim Returned = new(0, 1);
            internal readonly Dictionary<string, PeerSlot> Sources = new(StringComparer.Ordinal);
            internal readonly LinkedList<Place> Delivering = new();
            internal long Capacity => this == Public ? PoolBytes : PoolBytes / 2;
            internal int Serving;
            internal long Bytes;
            internal int Count { get { lock (this) return Sources.Count; } }
        }

        // Only the first waiter of each free pool is here. Give the waiting pools
        // a round in production order, so a new caller cannot keep jumping the line.
        // A slow handover occupies its own pool only. Other pools can start again
        // after the shared pause, even if that reply is still outstanding.
        internal sealed class BusyTurns
        {
            private readonly Pool[] _order;
            private readonly HashSet<Pool> _waiting = new();
            private readonly List<Pool> _round = new();
            private long _next;

            internal BusyTurns(params Pool[] order) => _order = order;

            internal bool TryStart(Pool pool, long now)
            {
                lock (_waiting)
                {
                    _waiting.Add(pool);
                    if (now < _next) return false;
                    if (_round.Count == 0)
                        foreach (var candidate in _order)
                            if (_waiting.Contains(candidate)) _round.Add(candidate);
                    if (_round[0] != pool) return false;
                    _next = now + MinimumPauseMs;
                    return true;
                }
            }

            // Also leave the round on timeout, disconnect or the end of block work.
            internal void Leave(Pool pool)
            {
                lock (_waiting)
                    if (_waiting.Remove(pool)) _round.Remove(pool);
            }

            internal void Replied(long now, long workMs)
            {
                lock (_waiting) _next = Math.Max(_next, now + PauseAfter(workMs));
            }
        }

        internal sealed class PeerSlot
        {
            internal readonly SemaphoreSlim Semaphore;
            internal PeerSlot(int count) => Semaphore = new(count, count);
            internal int Users;
            internal long Bytes;
        }

        internal static int TrackedPeerCount => Public.Count + Validators.Count + Casters.Count;

        internal static (int Turns, int Sources, int Replies, long Bytes) PublicUseForTests
        {
            get { lock (Public) return (Public.Serving, Public.Sources.Count, Public.Delivering.Count, Public.Bytes); }
        }

        /// <summary>
        /// Validates and clamps a requested height range. Returns null when the request is malformed
        /// (negative start, end before start, start past the tip).
        /// </summary>
        public static (long Start, long End)? ClampRange(long start, long end, long tip)
        {
            if (start < 0 || end < start || start > tip) return null;
            var clampedEnd = Math.Min(end, tip);
            clampedEnd = Math.Min(clampedEnd, start + MaxBlocksPerList - 1);
            return (start, clampedEnd);
        }

        /// <summary>Clamps a caller-supplied cumulative byte budget (SendBlockSpan) to [0, MaxListBytes].</summary>
        public static long ClampByteBudget(long requested) => Math.Clamp(requested, 0, MaxListBytes);

        /// <summary>
        /// Serializes blocks start..end (already clamped) as the same JSON array SendBlockList has always
        /// returned, stopping once <see cref="MaxListBytes"/> is reached (at least one block is always
        /// included so progress is guaranteed). Bytes are measured locally, never taken from Block.Size.
        /// </summary>
        public static (string Json, int Count) BuildListJson(long start, long end, Func<long, Block?> getBlock) =>
            BuildListJson(start, end, getBlock, null);

        internal static (string Json, int Count) BuildListJson(long start, long end, Func<long, Block?> getBlock, Func<bool>? stopped)
        {
            var sb = new StringBuilder("[");
            int count = 0;
            for (long h = start; h <= end; h++)
            {
                // A cancelled prefix must never be kept as the reply to the whole range.
                if (stopped?.Invoke() == true) return ("[]", 0);
                var block = getBlock(h);
                if (block == null) break;
                var json = JsonConvert.SerializeObject(block);
                if (count > 0 && sb.Length + json.Length + 1 > MaxListBytes) break;
                if (count > 0) sb.Append(',');
                sb.Append(json);
                count++;
                if (sb.Length >= MaxListBytes) break;
            }
            sb.Append(']');
            return (sb.ToString(), count);
        }

        // Leave time for validation after expensive work, including a read whose
        // caller left. Time spent waiting for the connection is not work.
        private const int MinimumPauseMs = 20;
        internal static long PauseAfter(long workMs) => Math.Clamp(3 * workMs, MinimumPauseMs, 500);
        private const int TurnMs = 1000;
        private const int GraceMs = 2000;
        private const int MiB = 1024 * 1024;
        private static readonly TimeSpan WaitForPlace = TimeSpan.FromMilliseconds(2400);

        // The largest JSON message a peer will read fits on its own. Charge the wire
        // payload per answer even when two callers share the same written block.
        internal const long SourceBytes = 64L * MiB;
        internal const long PoolBytes = 2 * SourceBytes;

        public static async Task<IDisposable?> TryEnterAsync(string ip, TimeSpan wait) =>
            await Enter(ip, wait, default);

        internal static async Task<Place?> Take(string ip, CancellationToken ended, Action abort)
        {
            var place = await Enter(ip, WaitForPlace, ended);
            if (place == null) return null;
            place.Watch(ended, abort);
            if (!ended.IsCancellationRequested) return place;
            place.Dispose();
            return null;
        }

        // Only the head of each queue polls. Other callers wait off thread.
        private static async Task<Place?> Enter(string ip, TimeSpan wait, CancellationToken ended)
        {
            var pool = BanService.IsCasterIP(ip) ? Casters : BanService.IsValidatorIP(ip) ? Validators : Public;
            var key = RemoteIp.Source(ip ?? "");
            var until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
            int Left() => (int)Math.Clamp(until - Environment.TickCount64, 0, int.MaxValue);
            PeerSlot slot;
            lock (pool)
            {
                if (!pool.Sources.TryGetValue(key, out slot!))
                    pool.Sources[key] = slot = new PeerSlot(pool == Public ? MaxConcurrentPerIp : 1);
                slot.Users++;
            }
            var source = false;
            var serving = false;
            try
            {
                source = await slot.Semaphore.WaitAsync(Left(), ended);
                if (!source || !await pool.Next.WaitAsync(Left(), ended)) return null;
                try
                {
                    do
                    {
                        lock (pool)
                        {
                            if (ended.IsCancellationRequested) return null;
                            var room = BlockValidatorService.BlockUnderWay
                                ? pool.Serving == 0 && Busy.TryStart(pool, Environment.TickCount64)
                                : pool.Serving < (pool == Public ? MaxConcurrentGlobal : 2);
                            if (room)
                            {
                                pool.Serving++;
                                serving = true;
                                return new Place(pool, key, slot);
                            }
                        }
                        var left = Left();
                        if (left == 0) return null;
                        // Wake the head of the line as soon as a reply ends. Also
                        // notice a change to BlockUnderWay when no reply ends.
                        await pool.Returned.WaitAsync(Math.Min(10, left), ended);
                    } while (true);
                }
                finally
                {
                    Busy.Leave(pool);
                    pool.Next.Release();
                }
            }
            catch (OperationCanceledException) when (ended.IsCancellationRequested) { return null; }
            finally
            {
                if (!serving)
                {
                    if (source) slot.Semaphore.Release();
                    lock (pool) if (--slot.Users == 0) pool.Sources.Remove(key);
                }
            }
        }

        // The turn limits work. A finished reply still in transit keeps only
        // its source place and its bytes once the turn has been returned.
        internal sealed class Place : IDisposable
        {
            private readonly Pool _pool;
            private readonly string _key;
            private readonly PeerSlot _slot;
            private CancellationTokenRegistration _closed;
            private Action? _abort;
            private Timer? _timer;
            private LinkedListNode<Place>? _pending;
            private bool _done, _returned;
            private volatile bool _ended;
            internal bool CallerLeft() => _ended;
            private readonly long _started = Environment.TickCount64;
            private long _bytes, _ready, _until;

            internal Place(Pool pool, string key, PeerSlot slot) => (_pool, _key, _slot) = (pool, key, slot);

            internal void Watch(CancellationToken ended, Action abort)
            {
                _abort = abort;
                _closed = ended.Register(CallerEnded);
            }

            // Before Send the reader still owns both places, even after disconnection.
            // After Send only the reply is outstanding and the caller can release it.
            internal void CallerEnded()
            {
                lock (_pool)
                {
                    _ended = true;
                    if (!_done && _pending != null) Finish();
                }
            }

            internal void WorkEnded()
            {
                lock (_pool) if (!_done && _pending == null) Finish();
            }

            // Start both clocks when the answer is ready. Allow five seconds
            // per MiB on top of the initial grace period for delivery.
            internal bool Send(long bytes)
            {
                List<Place>? displaced = null;
                var ready = false;
                lock (_pool)
                {
                    if (_done || _ended || _pending != null || bytes < 0 || bytes > SourceBytes) return false;
                    var now = Environment.TickCount64;
                    bool Fits() => bytes <= SourceBytes - _slot.Bytes && bytes <= _pool.Capacity - _pool.Bytes;
                    while (!Fits())
                    {
                        // Only replies drawing on the full budget can make room for this one.
                        var oldest = _pool.Delivering.First;
                        if (bytes > SourceBytes - _slot.Bytes)
                            while (oldest != null && oldest.Value._slot != _slot) oldest = oldest.Next;
                        if (oldest == null || now - oldest.Value._ready < GraceMs) break;
                        var earlier = oldest.Value;
                        earlier.Finish();
                        (displaced ??= new()).Add(earlier);
                    }
                    if (Fits())
                    {
                        ready = true;
                        _ready = now;
                        _until = now + GraceMs + (bytes * 5000 + MiB - 1) / MiB;
                        _bytes = bytes;
                        _slot.Bytes += bytes;
                        _pool.Bytes += bytes;
                        _pending = _pool.Delivering.AddLast(this);
                        _timer = new Timer(_ => Tick(), null, TurnMs, Timeout.Infinite);
                    }
                }
                // A connection abort can run callbacks, including Dispose.
                if (displaced != null) foreach (var place in displaced) place.Abort();
                return ready;
            }

            private void Tick()
            {
                lock (_pool)
                {
                    if (_done) return;
                    ReturnTurn();
                    var left = _until - Environment.TickCount64;
                    if (left > 0)
                    {
                        _timer!.Change((int)left, Timeout.Infinite);
                        return;
                    }
                    Finish();
                }
                Abort();
            }

            private void Abort()
            {
                try { _abort?.Invoke(); }
                catch (Exception ex) { ErrorLogUtility.LogError(ex.Message, "BlockServeLimits.Abort"); }
            }

            // Both releases are under the pool lock. Only the first completion,
            // disconnect or timeout releases the source and its reserved bytes.
            private void ReturnTurn()
            {
                if (_returned) return;
                _returned = true;
                var now = Environment.TickCount64;
                var finished = _pending == null ? now : _ready;
                Busy.Replied(now, finished - _started);
                _pool.Serving--;
                if (_pool.Returned.CurrentCount == 0) _pool.Returned.Release();
            }

            private void Finish()
            {
                _done = true;
                ReturnTurn();
                if (_pending != null) _pool.Delivering.Remove(_pending);
                _slot.Bytes -= _bytes;
                _pool.Bytes -= _bytes;
                if (--_slot.Users == 0) _pool.Sources.Remove(_key);
                _timer?.Dispose();
                _closed.Unregister();
                _slot.Semaphore.Release();
            }

            public void Dispose()
            {
                lock (_pool) if (!_done) Finish();
            }
        }
    }
}
