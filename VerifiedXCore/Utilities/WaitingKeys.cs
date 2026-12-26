using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// What waiting transactions name (the votes, the burn, the payment, the vault, the contract), read from a transaction's Data
    /// once for as long as it waits. A check that asks whether another waiting transaction names the same thing used to read every
    /// one of them whole and parse it, for each transaction that arrived. Now it reads the waiting rows without their Data, and
    /// one of them whole only when what it names is not kept.
    /// Kept by the transaction's hash, which covers its Data and was checked when the pool took it, and by the rules Data is read
    /// with at the height asked for, so a kept answer does not go out of date. Only for transactions in the pool: one that is
    /// arriving is read by its own check. Bounded, thread-safe, node-local.
    /// </summary>
    internal sealed class WaitingKeys
    {
        private const long WeightPerGeneration = 16L * 1024 * 1024;
        private readonly Func<Transaction, long, IEnumerable<string>?> _read;
        private readonly TwoGenerationCache<(string Hash, bool Strict, bool DatesAsText), string[]> _kept =
            new(Globals.MaxMempoolEntries, WeightPerGeneration, static keys => 64 + keys.Sum(k => 32L + 2L * k.Length));

        /// <summary>Tests only: how often a waiting transaction's Data was read.</summary>
        internal long ReadsForTests;

        /// <param name="read">What a transaction names when its Data is read at a height; null or none when it names nothing.</param>
        public WaitingKeys(Func<Transaction, long, IEnumerable<string>?> read) => _read = read;

        /// <summary>What <paramref name="waiting"/>, a transaction in the pool read whole, names.</summary>
        public string[] Of(Transaction waiting) => Of(waiting.Hash, () => waiting);

        /// <summary>What the transaction of <paramref name="row"/> names; none when it has left the pool since the row was read.</summary>
        public string[] Of(TransactionData.WaitingRow row, ILiteCollection<Transaction> pool) => Of(row.Hash, () => pool.FindById(row.Id));

        /// <summary>
        /// The transactions of <paramref name="type"/> in the pool that name one of <paramref name="keys"/>, without their Data,
        /// except the one with the hash <paramref name="exceptHash"/>.
        /// </summary>
        public IEnumerable<TransactionData.WaitingRow> Naming(TransactionType type, IReadOnlySet<string> keys, string? exceptHash = null)
        {
            if (TransactionData.GetPool() is not { } pool) yield break;
            foreach (var row in TransactionData.WaitingRows(pool, x => x.TransactionType == type))
                if (row.Hash != exceptHash && Of(row, pool).Any(keys.Contains))
                    yield return row;
        }

        /// <summary><see cref="Naming(TransactionType, IReadOnlySet{string}, string?)"/> of one key.</summary>
        public IEnumerable<TransactionData.WaitingRow> Naming(TransactionType type, string key, string? exceptHash = null) =>
            Naming(type, new HashSet<string>(StringComparer.Ordinal) { key }, exceptHash);

        /// <summary>What the transaction in the pool with <paramref name="hash"/> names, read from <paramref name="whole"/> (null when it has left) if it is not kept.</summary>
        public string[] Of(string? hash, Func<Transaction?> whole)
        {
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            var key = (hash ?? "", ConsensusData.IsStrict(height), height >= Globals.DataDatesAsTextHeight);
            if (key.Item1.Length > 0 && _kept.TryGet(key, out var kept)) return kept;
            if (whole() is not { } waiting) return Array.Empty<string>();
            Interlocked.Increment(ref ReadsForTests);
            var named = _read(waiting, height)?.ToArray() ?? Array.Empty<string>();
            if (key.Item1.Length > 0) _kept.Set(key, named);
            return named;
        }
    }
}
