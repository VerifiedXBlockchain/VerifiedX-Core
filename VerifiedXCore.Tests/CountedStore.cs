using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// One of the node's databases, open as production opens it, that counts the documents its queries go over: a query that finds its rows
    /// by an index counts the rows it gives, one that has to look at each document to know counts the whole collection.
    /// </summary>
    public class CountedStore : DispatchProxy, ILogWait
    {
        public void WaitForLog() => ((ILogWait)_inner).WaitForLog();
        private ILiteEngine _inner = null!;
        private readonly Dictionary<string, int> _read = new();

        /// <summary>The documents of a collection gone over since the last <see cref="Clear"/>.</summary>
        public int Read(string collection) { lock (_read) return _read.GetValueOrDefault(collection); }
        /// <summary>Of the rows its queries gave since then, those that were given whole: with a contract's code.</summary>
        public int WithCode(string collection) => Read(collection + " with code");
        /// <summary>How each query found its rows, for a failing test.</summary>
        public List<string> Plans { get; } = new();
        public void Clear() { lock (_read) { _read.Clear(); Plans.Clear(); } }

        public static (LiteDatabase Db, CountedStore Counted) InPlaceOf(LiteDatabase open, string file)
        {
            using (VerifiedXCore.Data.DbBackgroundWork.BeginClose()) open.Dispose();
            var engine = Create<ILiteEngine, CountedStore>();
            var counted = (CountedStore)(object)engine;
            counted._inner = new LiteEngine(GetPathUtility.GetDatabasePath() + file);
            return (new LiteDatabase(engine), counted);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(ILiteEngine.Query) || args![1] is not Query { ExplainPlan: false } query)
                return method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
            var collection = (string)args[0]!;
            BsonDocument plan;
            query.ExplainPlan = true;
            try { plan = _inner.Query(collection, query).ToEnumerable().ToList().Single().AsDocument; } // (to its end: one left open there holds up the thread's next write)
            finally { query.ExplainPlan = false; }
            var mode = plan["index"]["mode"].AsString;
            var byIndex = !mode.StartsWith("FULL", StringComparison.Ordinal) && !(plan["filters"] is BsonArray { Count: > 0 });
            Note(collection, byIndex ? 0 : _inner.Query(collection, new Query()).ToEnumerable().Count(), $"{collection}: {mode} {plan["filters"]}");
            return new Rows(_inner.Query(collection, query), row =>
            {
                if (byIndex) Note(collection, 1, null);
                if (row is BsonDocument whole && whole.ContainsKey("ContractData")) Note(collection + " with code", 1, null);
            });
        }

        private void Note(string collection, int documents, string? plan)
        {
            lock (_read)
            {
                _read[collection] = _read.GetValueOrDefault(collection) + documents;
                if (plan != null) Plans.Add(plan);
            }
        }

        private sealed class Rows : IBsonDataReader
        {
            private readonly IBsonDataReader _of;
            private readonly Action<BsonValue> _given;
            public Rows(IBsonDataReader of, Action<BsonValue> given) => (_of, _given) = (of, given);
            public BsonValue this[string field] => _of[field];
            public string Collection => _of.Collection;
            public BsonValue Current => _of.Current;
            public bool HasValues => _of.HasValues;
            public bool Read() { var more = _of.Read(); if (more) _given(_of.Current); return more; }
            public void Dispose() => _of.Dispose();
        }
    }
}
