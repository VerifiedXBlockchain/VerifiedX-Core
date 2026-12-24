using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// The indexes on the Base burn a bridge record names, in the stores that are kept for good: the exits to Bitcoin, the
    /// redeemed burns, the locks a burn's unlock drew and the refunds. A record keeps its burn's id as its transaction wrote
    /// it, in either letter case, with or without "0x"; the index holds it in lower case, so a look-up asks for the two
    /// spellings that leaves and reads the records of that burn, not every record there is. The index changes no record.
    /// What a look-up here gives is every record that can match and few others: the caller judges each as it always did, and
    /// on a node where the indexes could not be made the same query reads the whole store and gives the same records.
    /// </summary>
    internal static class BridgeBurnIndex
    {
        internal const string BurnIndexName = "BridgeBurn";
        internal const string TransactionIndexName = "BridgeBurnTransaction";

        /// <summary>The key of an id over 200 characters, which no burn has (LiteDB refuses a key over 1,023 bytes and the record would be lost).</summary>
        private const string LongKey = "|long";
        private static readonly BsonValue Long = LongKey;

        /// <summary>The whole id: a burn's transaction hash and, for one of several burns in it, ":" and its position.</summary>
        private static string Burn(string field) => $"IIF(LENGTH($.{field}) <= 200, LOWER(TRIM($.{field})), '{LongKey}')";

        /// <summary>
        /// "|" and the id's transaction hash alone: the burns of one Base transaction share it. A record that names no burn has the
        /// key null. The "|" is there because LiteDB fails the write of a record when a split leaves nothing to take the first of.
        /// </summary>
        private static string Transaction(string field) =>
            $"IIF(LENGTH($.{field}) = 0, null, IIF(LENGTH($.{field}) <= 200, FIRST(SPLIT('|' + LOWER(TRIM($.{field})), ':')), '{LongKey}'))";

        /// <summary>Makes the indexes wherever the database is opened, over the records it already holds.</summary>
        internal static void Ensure(LiteDatabase db, string caller)
        {
            foreach (var (collection, field) in new[]
            {
                (VBTCBridgeBtcExitState.CollectionName, VBTCBridgeBtcExitState.BurnField),
                (VBTCBridgeConsumedBurn.CollectionName, VBTCBridgeConsumedBurn.BurnField),
                (VBTCBridgeLockState.CollectionName, VBTCBridgeLockState.BurnField),
                (VBTCBridgeRefundState.CollectionName, VBTCBridgeRefundState.BurnField),
            })
            {
                try
                {
                    var records = db.GetCollection(collection);
                    records.EnsureIndex(BurnIndexName, BsonExpression.Create(Burn(field)));
                    records.EnsureIndex(TransactionIndexName, BsonExpression.Create(Transaction(field)));
                }
                catch (Exception ex) { ErrorLogUtility.LogError($"Bridge burn index on {collection}: {ex.Message}", caller); }
            }
        }

        /// <summary>The records whose id is the burn <paramref name="n"/> (normalized), and only its: another burn of the same transaction is not read.</summary>
        public static IEnumerable<T> RecordsOf<T>(ILiteCollection<T> records, string field, string n) =>
            records.Find(DbQuery.In(Burn(field), Spellings(n).Append(Long)));

        /// <summary>
        /// The records whose id names one of the burns <paramref name="burns"/> (normalized) or may
        /// (<see cref="VBTCBridgeConsumedBurn.Overlaps"/>): for a burn named by its position its own and those of the bare
        /// transaction hash, for a bare hash those of every burn in that transaction.
        /// </summary>
        public static IEnumerable<T> RecordsNaming<T>(ILiteCollection<T> records, string field, params string[] burns)
        {
            var whole = new List<BsonValue>();
            var ofTransaction = new List<BsonValue>();
            foreach (var n in burns)
            {
                var colon = n.IndexOf(':');
                if (colon < 0) ofTransaction.AddRange(new BsonValue[] { "|" + n, "|0x" + n });
                else whole.AddRange(Spellings(n).Concat(Spellings(n[..colon])));
            }
            var found = Enumerable.Empty<T>();
            if (whole.Count > 0) found = found.Concat(records.Find(DbQuery.In(Burn(field), whole.Append(Long))));
            if (ofTransaction.Count > 0) found = found.Concat(records.Find(DbQuery.In(Transaction(field), ofTransaction.Append(Long))));
            return found;
        }

        /// <summary>The records whose id begins with <paramref name="start"/>, in lower case without "0x": an id goes on in hex digits and ":", which all sort before "g" (the node runs, and its databases compare, as en-US).</summary>
        public static IEnumerable<T> RecordsBeginning<T>(ILiteCollection<T> records, string field, string start) =>
            Spellings(start).SelectMany(s => records.Find(DbQuery.Between(Burn(field), s, s.AsString + "g"))).Concat(records.Find(DbQuery.EQ(Burn(field), Long)));

        private static IEnumerable<BsonValue> Spellings(string n) => new BsonValue[] { n, "0x" + n };
    }
}
