using LiteDB;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// A table a state repair clears is made anew, its indexes too (BlockRollbackUtility.WipeChainDerivedState). Its index definitions are
    /// kept in the store before it is dropped, and taken away only once every index is made again: a repair stopped in between, or by an
    /// index that could not be made, finds them on its next try and makes them then.
    /// </summary>
    internal static class TableRenewal
    {
        /// <summary>The definitions of the indexes of a table being made anew, one row an index. Never a table a repair clears.</summary>
        internal const string PendingIndexes = "renewed_table_indexes";

        /// <summary>Test seam: runs before each index is made again, with the table and the index.</summary>
        internal static Action<string, string>? MakingIndexForTests;

        /// <summary>The tables of a store that a repair dropped and did not make again with every index: made again by the next repair, whether or not they exist now.</summary>
        internal static IEnumerable<string> BeingMadeAnew(LiteDatabase db) =>
            db.GetCollection(PendingIndexes).FindAll().Select(kept => kept["Collection"].AsString).Distinct(StringComparer.Ordinal).ToList();

        internal static void Renew(LiteDatabase db, string name)
        {
            var pending = db.GetCollection(PendingIndexes);
            var indexes = new Dictionary<string, BsonDocument>(StringComparer.Ordinal);
            foreach (var kept in pending.Find(DbQuery.EQ("Collection", name)))
                indexes[kept["Name"].AsString] = kept;
            foreach (var index in db.GetCollection("$indexes").Find(DbQuery.EQ("collection", name)).Where(index => index["name"].AsString != "_id"))
                indexes[index["name"].AsString] = new BsonDocument
                {
                    ["_id"] = name + "|" + index["name"].AsString, ["Collection"] = name, ["Name"] = index["name"].AsString,
                    ["Expression"] = index["expression"].AsString, ["Unique"] = index["unique"].AsBoolean,
                };
            pending.Upsert(indexes.Values);
            db.DropCollection(name);
            var rows = db.GetCollection(name);
            foreach (var index in indexes.Values)
            {
                try
                {
                    MakingIndexForTests?.Invoke(name, index["Name"].AsString);
                    rows.EnsureIndex(index["Name"].AsString, BsonExpression.Create(index["Expression"].AsString), index["Unique"].AsBoolean);
                }
                catch (Exception ex)
                {
                    var store = DbContext.Stores().FirstOrDefault(s => ReferenceEquals(s.Db, db)).Name ?? "its store";
                    throw new IOException($"The index {index["Name"].AsString} of {name} could not be made again ({ex.Message}). The next repair makes it; if it still cannot, remove the file of {store} and rebuild the state.", ex);
                }
            }
            pending.DeleteMany(DbQuery.EQ("Collection", name));
            if (!pending.Exists(Query.All())) db.DropCollection(PendingIndexes); // the store keeps no table it did not have
        }
    }
}
