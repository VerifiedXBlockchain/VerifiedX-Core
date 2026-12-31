using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        private long _allScripts;
        public long AllScriptReads => Interlocked.Read(ref _allScripts);
        private long _keyLinksWritten;
        internal Action? CoinRead, BeforeCommit;
        /// <summary>The withdrawal rows read on this thread, by whatever store is counted.</summary>
        [ThreadStatic] internal static long WithdrawalsReadHere;
        public long KeyLinksWritten => Interlocked.Read(ref _keyLinksWritten);
        private int _openReaders;
        private int _overlaps;
        public int OpenReaders => Volatile.Read(ref _openReaders);
        public int OverlappingQueries => Volatile.Read(ref _overlaps);
        private long _transactions;
        /// <summary>The transactions begun by a caller of the store, not those the store opens around a single read or write.</summary>
        public long Transactions => Interlocked.Read(ref _transactions);
        private readonly ConcurrentDictionary<string, int> _scriptReads = new(StringComparer.Ordinal);
        public int DistinctScripts => _scriptReads.Count;
        internal string? LastKeyLinkEnd;
        public long KeyPaymentQueries => Interlocked.Read(ref _keyPaymentQueries);
        private readonly ConcurrentDictionary<string, long> _alone = new(StringComparer.Ordinal);
        [ThreadStatic] private static bool _inTransaction;
        /// <summary>The writes to a collection that were committed each on its own, outside a transaction.</summary>
        public long WritesAlone(string collection) => _alone.TryGetValue(collection, out var n) ? n : 0;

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
        /// <summary>The collections asked at all.</summary>
        internal IReadOnlyCollection<string> Asked => _queries.Keys.ToList();
        public long Documents(string collection) => _documents.TryGetValue(collection, out var n) ? n : 0;

        /// <summary>The withdrawal rows read with their transactions (<see cref="VaultWithdrawalRow.Pins"/>), and not by some of their fields.</summary>
        public long WithTransactions => Interlocked.Read(ref _withTransactions);

        public void Reset()
        {
            Interlocked.Exchange(ref _withTransactions, 0);
            Interlocked.Exchange(ref _keyPaymentQueries, 0);
            Interlocked.Exchange(ref _keyLinksWritten, 0);
            Interlocked.Exchange(ref _overlaps, 0);
            Interlocked.Exchange(ref _transactions, 0);
            LastKeyLinkEnd = null;
            _scriptReads.Clear();
            Interlocked.Exchange(ref _allScripts, 0);
            _queries.Clear();
            _documents.Clear();
            _alone.Clear();
        }

        public void Dispose() { }

        /// <summary>Forwards every call to the real engine; counts Query and the documents its reader returns.</summary>
        public class CountingEngine : DispatchProxy, ILogWait
        {
            public void WaitForLog() => ((ILogWait)_inner).WaitForLog();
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
                if (method!.Name == nameof(ILiteEngine.Commit)) _counts.BeforeCommit?.Invoke();
                try { result = method.Invoke(_inner, args); }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
                if (method.Name == nameof(ILiteEngine.BeginTrans))
                {
                    _inTransaction = true;
                    if (result is true) Interlocked.Increment(ref _counts._transactions);
                }
                if (method.Name is nameof(ILiteEngine.Commit) or nameof(ILiteEngine.Rollback)) _inTransaction = false;
                if (!_inTransaction && args is { Length: > 0 } && args[0] is string written && method.Name is nameof(ILiteEngine.Insert) or nameof(ILiteEngine.Upsert) or nameof(ILiteEngine.Update))
                    _counts._alone.AddOrUpdate(written, 1, (_, n) => n + 1);
                if (args is { Length: > 0 } && args[0] is BtcAttestStore.PaymentKeyScripts
                    && method.Name is nameof(ILiteEngine.Insert) or nameof(ILiteEngine.Upsert) or nameof(ILiteEngine.Update) or nameof(ILiteEngine.DeleteMany))
                    Interlocked.Add(ref _counts._keyLinksWritten, result is int changes ? Math.Max(1, changes) : 1);
                if (method.Name == nameof(ILiteEngine.Query) && args?[0] is string collection && result is IBsonDataReader reader)
                {
                    if (collection == BtcAttestStore.Coins) _counts.CoinRead?.Invoke();
                    if (collection == BtcAttestStore.Scripts && args[1] is LiteDB.Query scripts && !scripts.Where.Any())
                        Interlocked.Increment(ref _counts._allScripts);
                    if (Interlocked.Increment(ref _counts._openReaders) > 1) Interlocked.Increment(ref _counts._overlaps);
                    _counts._queries.AddOrUpdate(collection, 1, (_, n) => n + 1);
                    if (collection == BtcAttestStore.PaymentKeyScripts && args[1] is LiteDB.Query query)
                        foreach (var test in query.Where)
                            if (test.Source.Contains("BETWEEN", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Increment(ref _counts._keyPaymentQueries);
                                _counts.LastKeyLinkEnd = test.Parameters["1"].AsString;
                                var from = test.Parameters["0"].AsString; // later pages append a transaction ID
                                _counts._scriptReads.AddOrUpdate(from[..from.IndexOf('|')], 1, (_, n) => n + 1);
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
            private int _closed;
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
                if (method.Name == nameof(IDisposable.Dispose) && Interlocked.Exchange(ref _closed, 1) == 0)
                    Interlocked.Decrement(ref _counts._openReaders);
                if (method.Name == nameof(IBsonDataReader.Read) && result is true)
                {
                    _counts._documents.AddOrUpdate(_collection, 1, (_, n) => n + 1);
                    if (_collection == BtcAttestStore.Withdrawals) WithdrawalsReadHere++;
                    if (_collection == BtcAttestStore.Withdrawals && _inner.Current is BsonDocument row && row.ContainsKey(nameof(VaultWithdrawalRow.Pins)))
                        Interlocked.Increment(ref _counts._withTransactions);
                }
                return result;
            }
        }
    }
}
