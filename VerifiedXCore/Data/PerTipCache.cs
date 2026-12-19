using VerifiedXCore.Models;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// What a check read from a waiting transaction's Data, by the transaction's hash (which covers its Data), kept for the
    /// tip of the chain it was read at: a value read against one tip (its rules' heights, the state it looked up) is used
    /// only while that block is the tip, and everything kept is dropped when the tip changes. Holds at most
    /// <see cref="Globals.MaxMempoolEntries"/> values (more are not kept). Node-local.
    /// </summary>
    internal sealed class PerTipCache<T> where T : class
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, T> _values = new(StringComparer.Ordinal);
        private Block? _tip;
        private long _tipHeight;
        private string? _tipHash;

        /// <summary>The value kept for <paramref name="hash"/> at the current tip, or null.</summary>
        public T? Get(string? hash)
        {
            if (string.IsNullOrEmpty(hash)) return null;
            lock (_gate)
            {
                AtCurrentTip();
                return _values.TryGetValue(hash, out var value) ? value : null;
            }
        }

        /// <summary>Keeps <paramref name="value"/> for <paramref name="hash"/> at the current tip.</summary>
        public void Put(string? hash, T value)
        {
            if (string.IsNullOrEmpty(hash)) return;
            lock (_gate)
            {
                AtCurrentTip();
                if (_values.Count >= Math.Max(1, Globals.MaxMempoolEntries) && !_values.ContainsKey(hash)) return;
                _values[hash] = value;
            }
        }

        /// <summary>Drops everything kept, so the next read is made again.</summary>
        public void Clear()
        {
            lock (_gate) { _values.Clear(); _tip = null; _tipHash = null; _tipHeight = 0; }
        }

        private void AtCurrentTip()
        {
            var tip = Globals.LastBlock;
            if (ReferenceEquals(tip, _tip) && tip?.Height == _tipHeight && tip?.Hash == _tipHash) return;
            _values.Clear();
            _tip = tip;
            _tipHeight = tip?.Height ?? 0;
            _tipHash = tip?.Hash;
        }
    }
}
