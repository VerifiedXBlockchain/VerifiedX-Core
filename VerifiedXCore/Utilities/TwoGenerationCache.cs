using System.Collections.Generic;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// A bounded cache of two generations: entries go to the current one; when it holds <see cref="Capacity"/> it becomes
    /// the old one and the previous old one is dropped. A hit in the old generation is copied into the current one, so an
    /// entry in use is never dropped by others coming and going. Emptying the whole cache at the bound, as before, let
    /// anyone who cycled one entry past it make every hot entry be worked out again. Thread-safe.
    /// </summary>
    internal sealed class TwoGenerationCache<TKey, TValue> where TKey : notnull
    {
        private readonly object _lock = new();
        private readonly IEqualityComparer<TKey>? _comparer;
        private Dictionary<TKey, TValue> _current;
        private Dictionary<TKey, TValue> _old;

        /// <summary>Entries per generation (at least 1).</summary>
        public int Capacity { get; set; }

        public TwoGenerationCache(int capacity, IEqualityComparer<TKey>? comparer = null)
        {
            Capacity = capacity;
            _comparer = comparer;
            _current = new Dictionary<TKey, TValue>(comparer);
            _old = new Dictionary<TKey, TValue>(comparer);
        }

        public bool TryGet(TKey key, out TValue value)
        {
            lock (_lock)
            {
                if (_current.TryGetValue(key, out value!)) return true;
                if (!_old.TryGetValue(key, out value!)) return false;
                SetLocked(key, value);
                return true;
            }
        }

        public void Set(TKey key, TValue value)
        {
            lock (_lock) SetLocked(key, value);
        }

        private void SetLocked(TKey key, TValue value)
        {
            if (!_current.ContainsKey(key) && _current.Count >= System.Math.Max(1, Capacity))
            {
                _old = _current;
                _current = new Dictionary<TKey, TValue>(_comparer);
            }
            _current[key] = value;
        }

        public void Clear()
        {
            lock (_lock)
            {
                _current.Clear();
                _old.Clear();
            }
        }
    }
}
