using VerifiedXCore.Models;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// The state a <see cref="PerTipCache{T}"/> value was read against: the tip block, and how many blocks' state had been
    /// applied when it was read. A block becomes the tip (Globals.LastBlock) before its state is applied, so the tip alone
    /// does not tell a value read before the apply from one read after it.
    /// </summary>
    internal sealed record CacheTip(Block? Block, long Height, string? Hash, long AppliedCount)
    {
        private static long _stateApplied;

        /// <summary>Called once a block's state is applied (BlockValidatorService.ApplyStateAsync), whether or not it was.</summary>
        internal static void StateApplied() => Interlocked.Increment(ref _stateApplied);

        internal static CacheTip Current()
        {
            var tip = Globals.LastBlock;
            return new CacheTip(tip, tip?.Height ?? 0, tip?.Hash, Interlocked.Read(ref _stateApplied));
        }

        internal bool Same(CacheTip other) => ReferenceEquals(Block, other.Block) && Height == other.Height && Hash == other.Hash
            && AppliedCount == other.AppliedCount;
    }

    /// <summary>
    /// What a check read from a waiting transaction's Data, by the transaction's hash (which covers its Data), kept for the
    /// state it was read against (<see cref="CacheTip"/>): a value read against one tip (its rules' heights, the state it
    /// looked up) is used only while that tip stands and no block's state has been applied since, and everything kept is
    /// dropped when either changes. A value is kept only if the tip has not moved since its read began. Holds at most
    /// <see cref="Capacity"/> values: one more starts it again empty, so rows that left the pool cannot fill it for good.
    /// Node-local.
    /// </summary>
    internal sealed class PerTipCache<T> where T : class
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, T> _values = new(StringComparer.Ordinal);
        private CacheTip? _tip;

        /// <summary>The value kept for <paramref name="hash"/> at the current tip, or null; <paramref name="readAt"/> is the
        /// tip a value read now is read against, to pass to <see cref="Put"/>.</summary>
        public T? Get(string? hash, out CacheTip readAt)
        {
            lock (_gate)
            {
                readAt = AtCurrentTip();
                if (string.IsNullOrEmpty(hash)) return null;
                return _values.TryGetValue(hash, out var value) ? value : null;
            }
        }

        /// <summary>Keeps <paramref name="value"/>, read against <paramref name="readAt"/>, for <paramref name="hash"/>, unless
        /// the tip has moved since.</summary>
        public void Put(string? hash, T value, CacheTip readAt)
        {
            if (string.IsNullOrEmpty(hash)) return;
            lock (_gate)
            {
                if (!AtCurrentTip().Same(readAt)) return;
                if (_values.Count >= Capacity && !_values.ContainsKey(hash)) _values.Clear();
                _values[hash] = value;
            }
        }

        /// <summary>The most values kept: twice the pool's entries, so rows coming and going between blocks do not keep
        /// starting it again.</summary>
        public static int Capacity => 2 * Math.Max(1, Globals.MaxMempoolEntries);

        /// <summary>The number of values kept at the current tip.</summary>
        public int Count
        {
            get { lock (_gate) { AtCurrentTip(); return _values.Count; } }
        }

        /// <summary>Drops everything kept, so the next read is made again.</summary>
        public void Clear()
        {
            lock (_gate) { _values.Clear(); _tip = null; }
        }

        private CacheTip AtCurrentTip()
        {
            var now = CacheTip.Current();
            if (_tip != null && _tip.Same(now)) return _tip;
            _values.Clear();
            _tip = now;
            return now;
        }
    }
}
