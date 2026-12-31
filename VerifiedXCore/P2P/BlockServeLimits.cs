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

        /// <summary>
        /// One entry per peer address that is being served or waiting; removed when its last user leaves. Kept forever,
        /// the table grew by one semaphore for every distinct address that ever asked (an IPv6 host has billions).
        /// </summary>
        private sealed class PeerSlot
        {
            public readonly SemaphoreSlim Semaphore = new(MaxConcurrentPerIp, MaxConcurrentPerIp);
            public int Users;
        }
        private static readonly Dictionary<string, PeerSlot> _perIp = new(StringComparer.Ordinal);
        private static readonly object _perIpLock = new();

        /// <summary>Peer addresses currently tracked (for tests).</summary>
        internal static int TrackedPeerCount { get { lock (_perIpLock) return _perIp.Count; } }

        private static PeerSlot EnterSlot(string key)
        {
            lock (_perIpLock)
            {
                if (!_perIp.TryGetValue(key, out var slot))
                    _perIp[key] = slot = new PeerSlot();
                slot.Users++;
                return slot;
            }
        }

        private static void LeaveSlot(string key, PeerSlot slot)
        {
            lock (_perIpLock)
            {
                if (--slot.Users == 0 && _perIp.TryGetValue(key, out var current) && ReferenceEquals(current, slot))
                    _perIp.Remove(key);
            }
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

        // Only the next caller waits on the global count. Other callers wait off-thread
        // in arrival order, after taking their source's place. A busy node can always
        // hand a block to a syncing peer, with a short gap between replies.
        private static readonly SemaphoreSlim Next = new(1, 1);
        private static int _serving;
        private const int BetweenBusyRepliesMs = 20;
        internal static readonly TimeSpan WaitForPlace = TimeSpan.FromSeconds(2);
        private static long _lastReply;

        public static async Task<IDisposable?> TryEnterAsync(string ip, TimeSpan wait)
        {
            var key = RemoteIp.Source(ip ?? "");
            var slot = EnterSlot(key);
            var until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
            int Left() => (int)Math.Clamp(until - Environment.TickCount64, 0, int.MaxValue);
            var source = false;
            var serving = false;
            try
            {
                source = await slot.Semaphore.WaitAsync(Left());
                if (!source || !await Next.WaitAsync(Left())) return null;
                try
                {
                    do
                    {
                        lock (_perIpLock)
                        {
                            var room = BlockValidatorService.BlockUnderWay
                                ? _serving == 0 && Environment.TickCount64 - _lastReply >= BetweenBusyRepliesMs
                                : _serving < MaxConcurrentGlobal;
                            if (room)
                            {
                                _serving++;
                                serving = true;
                                return new Releaser(key, slot);
                            }
                        }
                        var left = Left();
                        if (left == 0) return null;
                        await Task.Delay(Math.Min(10, left));
                    } while (true);
                }
                finally { Next.Release(); }
            }
            finally
            {
                if (!serving)
                {
                    if (source) slot.Semaphore.Release();
                    LeaveSlot(key, slot);
                }
            }
        }

        private sealed class Releaser : IDisposable
        {
            private readonly string _key;
            private PeerSlot? _slot;
            public Releaser(string key, PeerSlot slot) { _key = key; _slot = slot; }
            public void Dispose()
            {
                var slot = Interlocked.Exchange(ref _slot, null);
                if (slot == null) return;
                lock (_perIpLock)
                {
                    _lastReply = Environment.TickCount64;
                    _serving--;
                }
                slot.Semaphore.Release();
                LeaveSlot(_key, slot);
            }
        }
    }
}
