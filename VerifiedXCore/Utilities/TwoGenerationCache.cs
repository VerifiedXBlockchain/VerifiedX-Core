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
        private readonly System.Func<TValue, long>? _weigh;
        private long _currentWeight;

        /// <summary>Entries per generation (at least 1).</summary>
        public int Capacity { get; set; }

        /// <summary>The weight a generation holds at most (at least 1), for a cache built with a weight; else unused.</summary>
        public long WeightPerGeneration { get; set; }

        public TwoGenerationCache(int capacity, IEqualityComparer<TKey>? comparer = null)
        {
            Capacity = capacity;
            _comparer = comparer;
            _current = new Dictionary<TKey, TValue>(comparer);
            _old = new Dictionary<TKey, TValue>(comparer);
        }

        /// <summary>
        /// A cache bounded by weight as well (bytes, say): a generation also turns old once what it holds would weigh more than
        /// <paramref name="weightPerGeneration"/>, so the two together never weigh more than twice that. A value that alone
        /// weighs more is not kept, and what was kept under its key before is dropped.
        /// </summary>
        public TwoGenerationCache(int capacity, long weightPerGeneration, System.Func<TValue, long> weigh, IEqualityComparer<TKey>? comparer = null)
            : this(capacity, comparer)
        {
            _weigh = weigh;
            WeightPerGeneration = weightPerGeneration;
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
            var weight = _weigh == null ? 0 : _weigh(value);
            var most = System.Math.Max(1, WeightPerGeneration);
            if (_weigh != null && weight > most)
            {
                // Never kept (see the weighed constructor), nor what was kept under its key before.
                if (_current.TryGetValue(key, out var dropped)) { _current.Remove(key); _currentWeight -= _weigh!(dropped); }
                _old.Remove(key);
                return;
            }
            var replaced = _current.TryGetValue(key, out var before);
            var weightLeft = _currentWeight - (replaced && _weigh != null ? _weigh(before!) : 0);
            if ((!replaced && _current.Count >= System.Math.Max(1, Capacity)) || (_weigh != null && weightLeft + weight > most))
            {
                _old = _current;
                _current = new Dictionary<TKey, TValue>(_comparer);
                weightLeft = 0;
            }
            _current[key] = value;
            _currentWeight = weightLeft + weight;
        }

        /// <summary>Tests only: every value held, once each (a value in both generations, copied by a hit, is counted once).</summary>
        internal List<TValue> ValuesForTests()
        {
            lock (_lock)
            {
                var values = new List<TValue>(_current.Values);
                foreach (var (key, value) in _old)
                    if (!_current.TryGetValue(key, out var now) || !ReferenceEquals(now, value)) values.Add(value);
                return values;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _current.Clear();
                _old.Clear();
                _currentWeight = 0;
            }
        }
    }
}
