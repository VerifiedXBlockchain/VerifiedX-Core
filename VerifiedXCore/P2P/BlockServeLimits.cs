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

        // Classify the connection address before grouping callers by source. A public
        // waiter never holds a turn or reply space reserved for production.
        private static readonly Pool Public = new(), Producers = new();
        internal sealed class Pool
        {
            internal readonly SemaphoreSlim Next = new(1, 1);
            internal readonly SemaphoreSlim Returned = new(0, 1);
            internal readonly Dictionary<string, PeerSlot> Sources = new(StringComparer.Ordinal);
            internal int Serving;
            internal long LastReply, Bytes;
            internal int Count { get { lock (this) return Sources.Count; } }
        }

        internal sealed class PeerSlot
        {
            internal readonly SemaphoreSlim Semaphore = new(MaxConcurrentPerIp, MaxConcurrentPerIp);
            internal int Users;
            internal long Bytes;
        }

        internal static int TrackedPeerCount => Public.Count + Producers.Count;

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
        public static (string Json, int Count) BuildListJson(long start, long end, Func<long, Block?> getBlock)
        {
            var sb = new StringBuilder("[");
            int count = 0;
            for (long h = start; h <= end; h++)
            {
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

        // Only one waiter per pool polls the count. Others wait off thread, in
        // arrival order, after taking a place for their own source.
        private const int BetweenBusyRepliesMs = 20;
        internal static readonly TimeSpan DeliveryTime = TimeSpan.FromMilliseconds(1800);
        private static readonly TimeSpan WaitForPlace = TimeSpan.FromMilliseconds(2400);

        // The largest JSON message a peer will read fits on its own. Charge the wire
        // payload per answer even when two callers share the same written block.
        internal const long SourceBytes = 64L * 1024 * 1024;
        internal const long PoolBytes = 2 * SourceBytes;

        public static async Task<IDisposable?> TryEnterAsync(string ip, TimeSpan wait) =>
            await Enter(ip, wait, default);

        internal static async Task<Place?> Take(string ip, CancellationToken ended, Action abort)
        {
            var place = await Enter(ip, WaitForPlace, ended);
            if (place == null) return null;
            place.Watch(ended, abort);
            return ended.IsCancellationRequested ? null : place;
        }

        private static async Task<Place?> Enter(string ip, TimeSpan wait, CancellationToken ended)
        {
            var known = BanService.IsCasterIP(ip) || BanService.IsValidatorIP(ip);
            var pool = known ? Producers : Public;
            var key = RemoteIp.Source(ip ?? "");
            var until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
            int Left() => (int)Math.Clamp(until - Environment.TickCount64, 0, int.MaxValue);
            PeerSlot slot;
            lock (pool)
            {
                if (!pool.Sources.TryGetValue(key, out slot!)) pool.Sources[key] = slot = new();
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
                            var room = known ? pool.Serving < 2
                                : BlockValidatorService.BlockUnderWay
                                    ? pool.Serving == 0 && Environment.TickCount64 - pool.LastReply >= BetweenBusyRepliesMs
                                    : pool.Serving < MaxConcurrentGlobal;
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
                finally { pool.Next.Release(); }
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

        // Completion, a disconnected caller and the deadline may race. Only the
        // deadline of a still outstanding answer may close the connection.
        internal sealed class Place : IDisposable
        {
            private readonly Pool _pool;
            private readonly string _key;
            private readonly PeerSlot _slot;
            private CancellationTokenRegistration _closed;
            private Timer? _deadline;
            private bool _done;
            private long _bytes;

            internal Place(Pool pool, string key, PeerSlot slot) => (_pool, _key, _slot) = (pool, key, slot);

            internal void Watch(CancellationToken ended, Action abort)
            {
                _deadline = new Timer(_ =>
                {
                    if (!End()) return;
                    try { abort(); }
                    catch (Exception ex) { ErrorLogUtility.LogError(ex.Message, "BlockServeLimits.Abort"); }
                }, null, DeliveryTime, Timeout.InfiniteTimeSpan);
                lock (_pool)
                {
                    _closed = ended.Register(Dispose);
                    if (_done) _closed.Unregister();
                }
            }

            internal bool Send(long bytes)
            {
                lock (_pool)
                {
                    if (_done || bytes < 0 || bytes > SourceBytes - _slot.Bytes || bytes > PoolBytes - _pool.Bytes)
                        return false;
                    _bytes += bytes;
                    _slot.Bytes += bytes;
                    _pool.Bytes += bytes;
                    return true;
                }
            }

            private bool End()
            {
                lock (_pool)
                {
                    if (_done) return false;
                    _done = true;
                    _pool.LastReply = Environment.TickCount64;
                    _pool.Serving--;
                    if (_pool.Returned.CurrentCount == 0) _pool.Returned.Release();
                    _slot.Bytes -= _bytes;
                    _pool.Bytes -= _bytes;
                    if (--_slot.Users == 0) _pool.Sources.Remove(_key);
                }
                _deadline?.Dispose();
                _closed.Unregister();
                _slot.Semaphore.Release();
                return true;
            }

            public void Dispose() => End();
        }
    }
}
