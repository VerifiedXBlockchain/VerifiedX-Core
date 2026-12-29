using LiteDB;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// Wallet records have increasing numeric ids. No store read remains open between pages or while a record is in use. One stored under
    /// another kind of id than this build gives is passed over.
    /// </summary>
    internal static class WalletRecordPage
    {
        internal const int Size = 64;

        /// <summary>The records after <paramref name="after"/> whose id is a number (the store orders the other kinds outside the numbers).</summary>
        private static BsonExpression After(long after) => DbQuery.Between("_id", after + 1, long.MaxValue);

        internal static List<long> Ids<T>(ILiteCollection<T> records, long after, out long? next, int size = Size)
        {
            next = null;
            if (after == long.MaxValue) return new List<long>();
            var ids = records.Query().Where(After(after)).OrderBy("_id")
                .Select("{ _id }").Limit(size + 1).ToEnumerable().Select(r => r["_id"].AsInt64).ToList();
            if (ids.Count > size)
            {
                ids.RemoveAt(size);
                next = ids[^1];
            }
            return ids;
        }

        /// <summary>New records beyond the original end are for the next pass.</summary>
        internal static IEnumerable<long> ScanIds<T>(ILiteCollection<T> records)
        {
            var end = records.Query().Where(After(0)).OrderBy("_id", LiteDB.Query.Descending).Select("{ _id }").FirstOrDefault();
            if (end == null) yield break;
            var last = end["_id"].AsInt64;
            long? after = 0;
            while (after.HasValue)
            {
                var page = Ids(records, after.Value, out after);
                foreach (var id in page)
                {
                    if (id > last) yield break;
                    yield return id;
                }
            }
        }
    }
}
