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
    public class WatchedStore : DispatchProxy
    {
        private ILiteEngine _inner = null!;
        private Action<string, string?> _called = null!;

        public static LiteDatabase InPlaceOf(LiteDatabase open, string file, Action<string, string?> called)
        {
            var mapper = open.Mapper;
            using (VerifiedXCore.Data.DbBackgroundWork.BeginClose()) open.Dispose();
            var engine = Create<ILiteEngine, WatchedStore>();
            ((WatchedStore)(object)engine)._inner = new LiteEngine(GetPathUtility.GetDatabasePath() + file);
            ((WatchedStore)(object)engine)._called = called;
            return new LiteDatabase(engine, mapper);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            _called(method!.Name, args?.Length > 0 ? args[0] as string : null);
            return method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }
}
