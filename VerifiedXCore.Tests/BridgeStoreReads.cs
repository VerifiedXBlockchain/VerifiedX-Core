using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Puts a counting engine under the database that holds the bridge's exits, locks, redeemed burns and refunds: for each
    /// query, how the database reads its collection and how many records it gives. Counted at the database itself, so a full
    /// read is seen however the code asks for it. Opened after DbContext.Initialize; closed with the other databases.
    /// <see cref="OpenAttestation"/> does the same for every collection of the database the seats and finality are kept in,
    /// <see cref="OpenBlocks"/> for the blocks, <see cref="OpenSigningRecords"/> for what this validator signed,
    /// <see cref="OpenOwnLocks"/> for the bridge locks this node made itself, <see cref="OpenOwnCommitteeRecords"/> for its committee records,
    /// <see cref="OpenVotes"/> for the votes on the network's topics.
    /// </summary>
    internal sealed class BridgeStoreReads
    {
        /// <summary>One query: its collection, the database's own words for how it finds the records, the records given.</summary>
        internal sealed class Read
        {
            public string Collection = "";
            public string Mode = "";
            public bool Filtered;
            public int Records;
            /// <summary>The fields it loads of each record; "$" for the whole record.</summary>
            public string Fields = "";
            public override string ToString() => $"{Collection}: {Mode}{(Filtered ? " and a filter" : "")}, {Records} records";
        }

        private static readonly string[] Stores =
        {
            VBTCBridgeBtcExitState.CollectionName, VBTCBridgeLockState.CollectionName, VBTCBridgeConsumedBurn.CollectionName, VBTCBridgeRefundState.CollectionName,
        };

        private readonly List<Read> _reads = new();
        /// <summary>Runs before a counted query is made, where another thread could come in between two of them.</summary>
        internal Action<Read>? BeforeQuery;
        /// <summary>The collections counted; null for all.</summary>
        private string[]? _counted = Stores;

        /// <param name="also">Other collections of the same database to count.</param>
        public static BridgeStoreReads Open(params string[] also)
        {
            var reads = new BridgeStoreReads { _counted = Stores.Concat(also).ToArray() };
            DbContext.DB_VBTCWithdrawalRequests.Dispose();
            DbContext.DB_VBTCWithdrawalRequests = new LiteDatabase(new Engine(new LiteEngine(GetDatabasePath() + DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS), reads));
            return reads;
        }

        public static BridgeStoreReads OpenAttestation()
        {
            var reads = new BridgeStoreReads { _counted = null };
            DbContext.DB_BtcAttest = reads.InPlaceOf(DbContext.DB_BtcAttest, DbContext.RSRV_DB_BTC_ATTEST);
            return reads;
        }

        public static BridgeStoreReads OpenSigningRecords()
        {
            var reads = new BridgeStoreReads { _counted = new[] { FrostSignedWithdrawalEvidence.CollectionName } };
            DbContext.DB_vBTC = reads.InPlaceOf(DbContext.DB_vBTC, DbContext.RSRV_DB_VBTC);
            return reads;
        }

        public static BridgeStoreReads OpenOwnLocks()
        {
            var reads = new BridgeStoreReads { _counted = new[] { "rsrv_bridge_locks" } }; // BridgeLockRecord.COLLECTION_NAME
            DbContext.DB_vBTC = reads.InPlaceOf(DbContext.DB_vBTC, DbContext.RSRV_DB_VBTC);
            return reads;
        }

        /// <summary>The votes on the network's topics.</summary>
        public static BridgeStoreReads OpenVotes()
        {
            var reads = new BridgeStoreReads { _counted = new[] { DbContext.RSRV_VOTE } };
            DbContext.DB_Vote = reads.InPlaceOf(DbContext.DB_Vote, DbContext.RSRV_DB_VOTE);
            return reads;
        }

        /// <summary>The committee records this node holds itself.</summary>
        public static BridgeStoreReads OpenOwnCommitteeRecords()
        {
            var reads = new BridgeStoreReads { _counted = new[] { "rsrv_caster_membership" } }; // CasterMembershipStore.COLLECTION_NAME
            DbContext.DB_Config = reads.InPlaceOf(DbContext.DB_Config, DbContext.RSRV_DB_CONFIG);
            return reads;
        }

        /// <param name="also">Other collections of the same database to count.</param>
        public static BridgeStoreReads OpenBlocks(params string[] also)
        {
            var reads = new BridgeStoreReads { _counted = new[] { DbContext.RSRV_BLOCKS }.Concat(also).ToArray() };
            DbContext.DB = reads.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME);
            return reads;
        }

        private LiteDatabase InPlaceOf(LiteDatabase db, string file)
        {
            var mapper = db.Mapper;
            db.Dispose();
            return new LiteDatabase(new Engine(new LiteEngine(GetDatabasePath() + file), this), mapper);
        }

        private static string GetDatabasePath() => VerifiedXCore.Utilities.GetPathUtility.GetDatabasePath();

        /// <summary>The queries of the bridge's stores while <paramref name="step"/> ran.</summary>
        public List<Read> During(Action step)
        {
            lock (_reads) _reads.Clear();
            step();
            lock (_reads) return _reads.ToList();
        }

        public async System.Threading.Tasks.Task<List<Read>> DuringAsync(Func<System.Threading.Tasks.Task> step)
        {
            lock (_reads) _reads.Clear();
            await step();
            lock (_reads) return _reads.ToList();
        }

        /// <summary>The queries that go through a whole collection or an index from one end: not a seek, nor a range with two ends (whose records are counted). Without <paramref name="filtered"/>, not those that judge what a seek found further.</summary>
        public static List<string> Full(IEnumerable<Read> reads, bool filtered = true) =>
            reads.Where(r => filtered && r.Filtered || !(r.Mode.StartsWith("INDEX SEEK", StringComparison.Ordinal) || r.Mode.StartsWith("INDEX RANGE SCAN", StringComparison.Ordinal)))
                .Select(r => r.ToString()).ToList();

        /// <summary>
        /// Each query of the signing records goes by the payment's own reference, not by the vault or another index: what a query
        /// gives is counted after its filter, so records loaded and passed over are not seen in <see cref="Read.Records"/>.
        /// </summary>
        public static void AllByThePayment(IReadOnlyCollection<Read> reads) => Xunit.Assert.True(reads.Count > 0 && reads.All(r =>
                r.Mode.StartsWith("INDEX SEEK(WithdrawalRequestHash", StringComparison.Ordinal) || r.Mode.StartsWith("INDEX SEEK(RequestInAnySpelling", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, reads));

        private sealed class Engine : ILiteEngine, ILogWait
        {
            public void WaitForLog() => ((ILogWait)_inner).WaitForLog();
            private readonly ILiteEngine _inner;
            private readonly BridgeStoreReads _owner;
            public Engine(ILiteEngine inner, BridgeStoreReads owner) { _inner = inner; _owner = owner; }

            public IBsonDataReader Query(string collection, Query query)
            {
                if (_owner._counted?.Contains(collection) == false || query.ExplainPlan) return _inner.Query(collection, query);
                var read = new Read { Collection = collection };
                query.ExplainPlan = true;
                using (var plan = _inner.Query(collection, query))
                    while (plan.Read()) // to its end: only there does the database close a plan's transaction
                    {
                        read.Mode = plan.Current["index"]["mode"].AsString;
                        read.Fields = plan.Current["lookup"]["fields"] is { IsArray: true } fields ? string.Join(",", fields.AsArray.Select(f => f.AsString)) : "$";
                        read.Filtered = plan.Current["filters"].IsArray && plan.Current["filters"].AsArray.Count > 0;
                    }
                query.ExplainPlan = false;
                lock (_owner._reads) _owner._reads.Add(read);
                _owner.BeforeQuery?.Invoke(read);
                return new Reader(_inner.Query(collection, query), read);
            }

            public int Checkpoint() => _inner.Checkpoint();
            public long Rebuild(RebuildOptions options) => _inner.Rebuild(options);
            public bool BeginTrans() => _inner.BeginTrans();
            public bool Commit() => _inner.Commit();
            public bool Rollback() => _inner.Rollback();
            public int Insert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId) => _inner.Insert(collection, docs, autoId);
            public int Update(string collection, IEnumerable<BsonDocument> docs) => _inner.Update(collection, docs);
            public int UpdateMany(string collection, BsonExpression transform, BsonExpression predicate) => _inner.UpdateMany(collection, transform, predicate);
            public int Upsert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId) => _inner.Upsert(collection, docs, autoId);
            public int Delete(string collection, IEnumerable<BsonValue> ids) => _inner.Delete(collection, ids);
            public int DeleteMany(string collection, BsonExpression predicate) => _inner.DeleteMany(collection, predicate);
            public bool DropCollection(string name) => _inner.DropCollection(name);
            public bool RenameCollection(string name, string newName) => _inner.RenameCollection(name, newName);
            public bool EnsureIndex(string collection, string name, BsonExpression expression, bool unique) => _inner.EnsureIndex(collection, name, expression, unique);
            public bool DropIndex(string collection, string name) => _inner.DropIndex(collection, name);
            public BsonValue Pragma(string name) => _inner.Pragma(name);
            public bool Pragma(string name, BsonValue value) => _inner.Pragma(name, value);
            public void Dispose() => _inner.Dispose();
        }

        private sealed class Reader : IBsonDataReader
        {
            private readonly IBsonDataReader _inner;
            private readonly Read _read;
            public Reader(IBsonDataReader inner, Read read) { _inner = inner; _read = read; }
            public BsonValue this[string field] => _inner[field];
            public string Collection => _inner.Collection;
            public BsonValue Current => _inner.Current;
            public bool HasValues => _inner.HasValues;
            public bool Read()
            {
                var more = _inner.Read();
                if (more) _read.Records++;
                return more;
            }
            public void Dispose() => _inner.Dispose();
        }
    }
}
