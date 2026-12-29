using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The attestation database reopened over an engine that counts what is asked of it: every query per collection (a
    /// FindById, a Find, a FindAll) and every document those queries hand back. The node's code is unchanged and runs
    /// against the same file, with the same mapper and indexes; only the engine underneath is wrapped. For the timing
    /// tests, which report how many coin and key lookups a pass makes (no counter of its own exists in the store).
    /// </summary>
    internal sealed class CountedAttestStore : IDisposable
    {
        private readonly ConcurrentDictionary<string, long> _queries = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, long> _documents = new(StringComparer.Ordinal);
        private long _withTransactions;
        private long _keyPaymentQueries;
        private readonly ConcurrentDictionary<string, int> _scriptReads = new(StringComparer.Ordinal);
        public int DistinctScripts => _scriptReads.Count;
        public long KeyPaymentQueries => Interlocked.Read(ref _keyPaymentQueries);

        private CountedAttestStore() { }

        /// <summary>Closes DbContext.DB_BtcAttest and opens the same file again behind a counting engine. DbContext.CloseDB disposes it.</summary>
        public static CountedAttestStore Install() => Install((engine, mapper) => new LiteDatabase(engine, mapper));

        internal static CountedAttestStore Install(Func<ILiteEngine, BsonMapper, LiteDatabase> open)
        {
            var counts = new CountedAttestStore();
            var mapper = DbContext.DB_BtcAttest.Mapper;
            DbContext.DB_BtcAttest.Dispose();
            var engine = new LiteEngine(new EngineSettings { Filename = GetPathUtility.GetDatabasePath() + DbContext.RSRV_DB_BTC_ATTEST });
            var counted = DispatchProxy.Create<ILiteEngine, CountingEngine>();
            ((CountingEngine)(object)counted).Init(engine, counts);
            DbContext.DB_BtcAttest = open(counted, mapper);
            BtcAttestStore.EnsureIndexes(DbContext.DB_BtcAttest);
            counts.Reset(); // what opening the store read (its indexes, the vaults' sums built whole) is not the reads counted after
            return counts;
        }

        public long Queries(string collection) => _queries.TryGetValue(collection, out var n) ? n : 0;
        public long Documents(string collection) => _documents.TryGetValue(collection, out var n) ? n : 0;

        /// <summary>The withdrawal rows read with their transactions (<see cref="VaultWithdrawalRow.Pins"/>), and not by some of their fields.</summary>
        public long WithTransactions => Interlocked.Read(ref _withTransactions);

        public void Reset()
        {
            Interlocked.Exchange(ref _withTransactions, 0);
            Interlocked.Exchange(ref _keyPaymentQueries, 0);
            _scriptReads.Clear();
            _queries.Clear();
            _documents.Clear();
        }

        public void Dispose() { }

        /// <summary>Forwards every call to the real engine; counts Query and the documents its reader returns.</summary>
        public class CountingEngine : DispatchProxy
        {
            private ILiteEngine _inner = null!;
            private CountedAttestStore _counts = null!;

            internal void Init(ILiteEngine inner, CountedAttestStore counts)
            {
                _inner = inner;
                _counts = counts;
            }

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                object? result;
                try { result = method!.Invoke(_inner, args); }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
                if (method.Name == nameof(ILiteEngine.Query) && args?[0] is string collection && result is IBsonDataReader reader)
                {
                    _counts._queries.AddOrUpdate(collection, 1, (_, n) => n + 1);
                    if (collection == BtcAttestStore.Payments && args[1] is LiteDB.Query query)
                        foreach (var test in query.Where)
                            if (test.Source.Contains(".Outputs[", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref _counts._keyPaymentQueries);
                                _counts._scriptReads.AddOrUpdate(test.Parameters["0"].AsString, 1, (_, n) => n + 1);
                                break;
                            }
                    var counted = DispatchProxy.Create<IBsonDataReader, CountingReader>();
                    ((CountingReader)(object)counted).Init(reader, collection, _counts);
                    return counted;
                }
                return result;
            }
        }

        /// <summary>Counts the documents a query's reader hands back.</summary>
        public class CountingReader : DispatchProxy
        {
            private IBsonDataReader _inner = null!;
            private string _collection = "";
            private CountedAttestStore _counts = null!;

            internal void Init(IBsonDataReader inner, string collection, CountedAttestStore counts)
            {
                _inner = inner;
                _collection = collection;
                _counts = counts;
            }

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                object? result;
                try { result = method!.Invoke(_inner, args); }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
                if (method.Name == nameof(IBsonDataReader.Read) && result is true)
                {
                    _counts._documents.AddOrUpdate(_collection, 1, (_, n) => n + 1);
                    if (_collection == BtcAttestStore.Withdrawals && _inner.Current is BsonDocument row && row.ContainsKey(nameof(VaultWithdrawalRow.Pins)))
                        Interlocked.Increment(ref _counts._withTransactions);
                }
                return result;
            }
        }
    }
}
