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

        /// <summary>
        /// What <paramref name="select"/> reads of every record (its <c>_id</c> among it), in the order of the ids, of whatever kind they are. Each
        /// page's read is closed before the first of its rows is given, so a long read holds no more of the store than a page of records takes.
        /// </summary>
        internal static IEnumerable<BsonDocument> Rows<T>(ILiteCollection<T> records, BsonExpression select)
        {
            BsonValue? after = null;
            while (true)
            {
                var from = after == null ? records.Query() : records.Query().Where(DbQuery.GT("_id", after));
                var page = from.OrderBy("_id").Select(select).Limit(Size).ToList();
                foreach (var row in page) yield return row;
                if (page.Count < Size) yield break;
                after = page[^1]["_id"];
            }
        }

        /// <summary>The ids of all records there now, of whatever kind, from the index alone: for a pass that reads one record at a time by them.</summary>
        internal static List<BsonValue> AllIds<T>(ILiteCollection<T> records) =>
            records.Query().Select("{ _id }").ToEnumerable().Select(r => r["_id"]).ToList();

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
