using LiteDB;

namespace VerifiedXCore.Data
{
    /// <summary>Wallet records have increasing numeric ids. No store read remains open between pages or while a record is in use.</summary>
    internal static class WalletRecordPage
    {
        internal const int Size = 64;

        internal static List<long> Ids<T>(ILiteCollection<T> records, long after, out long? next, int size = Size)
        {
            var ids = records.Query().Where(DbQuery.GT("_id", after)).OrderBy("_id")
                .Select("{ _id }").Limit(size + 1).ToEnumerable().Select(r => r["_id"].AsInt64).ToList();
            next = null;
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
            var end = records.Query().OrderBy("_id", LiteDB.Query.Descending).Select("{ _id }").FirstOrDefault();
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
