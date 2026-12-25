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
            using (VerifiedXCore.Data.DbBackgroundWork.BeginClose()) VerifiedXCore.Data.StoreCheckpoint.Release(open);
            var engine = Create<ILiteEngine, WatchedStore>();
            ((WatchedStore)(object)engine)._inner = new LiteEngine(GetPathUtility.GetDatabasePath() + file);
            ((WatchedStore)(object)engine)._called = called;
            return new LiteDatabase(engine);
        }

        /// <summary>As <see cref="InPlaceOf"/>, for a store that stays open: its log writer can still be held, and what the node knows of the store stays true.</summary>
        public static void Over(LiteDatabase open, Action<string, string?> called)
        {
            var engine = Create<ILiteEngine, WatchedStore>();
            ((WatchedStore)(object)engine)._inner = (ILiteEngine)EngineOf(open);
            ((WatchedStore)(object)engine)._called = called;
            Engine.SetValue(open, engine);
        }

        private static readonly FieldInfo Engine = typeof(LiteDatabase).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!;

        /// <summary>The store's own engine, watched or not.</summary>
        internal static object EngineOf(LiteDatabase db) => Engine.GetValue(db) is var engine && engine is WatchedStore watched ? watched._inner : engine!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            _called(method!.Name, args?.Length > 0 ? args[0] as string : null);
            return method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }
}
