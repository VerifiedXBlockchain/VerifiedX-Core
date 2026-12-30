using System;
using System.Reflection;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// One of the node's databases, opened so that a test is told of each call it makes of its engine, before it is made: which one
    /// (Query, Update, ...) and on which collection. Opened after DbContext.Initialize in the place of the one there; closed with the others.
    /// </summary>
    public class WatchedStore : DispatchProxy, ILogWait
    {
        private ILiteEngine _inner = null!;
        private Action<string, string?> _called = null!;
        private string? _keepRowsOnClear;
        private Action<string, Query>? _onQuery;

        public void WaitForLog()
        {
            _called(nameof(WaitForLog), null);
            ((ILogWait)_inner).WaitForLog();
        }

        public static LiteDatabase InPlaceOf(LiteDatabase open, string file, Action<string, string?> called,
            string? keepRowsOnClear = null, Action<string, Query>? onQuery = null)
        {
            var mapper = open.Mapper;
            using (VerifiedXCore.Data.DbBackgroundWork.BeginClose()) open.Dispose();
            var engine = Create<ILiteEngine, WatchedStore>();
            var watched = (WatchedStore)(object)engine;
            watched._inner = new LiteEngine(GetPathUtility.GetDatabasePath() + file);
            watched._called = called;
            watched._keepRowsOnClear = keepRowsOnClear;
            watched._onQuery = onQuery;
            return new LiteDatabase(engine, mapper);
        }

        /// <summary>The open database itself, watched from here on. Collections taken from it before are not.</summary>
        public static void Around(LiteDatabase open, Action<string, string?> called)
        {
            var field = typeof(LiteDatabase).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var engine = Create<ILiteEngine, WatchedStore>();
            ((WatchedStore)(object)engine)._inner = (ILiteEngine)field.GetValue(open)!;
            ((WatchedStore)(object)engine)._called = called;
            field.SetValue(open, engine);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            _called(method!.Name, args?.Length > 0 ? args[0] as string : null);
            if (_keepRowsOnClear != null && args?[0] as string == _keepRowsOnClear)
            {
                if (method.Name == nameof(ILiteEngine.DeleteMany)) return 0;
                if (method.Name == nameof(ILiteEngine.DropCollection)) return false; // a clear, emptying or making the table anew, that leaves its rows
            }
            if (_onQuery != null && method.Name == nameof(ILiteEngine.Query) && args?[0] is string name && args[1] is Query query)
                _onQuery(name, query);
            return method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }
}
