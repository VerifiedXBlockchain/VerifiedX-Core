using System;
using System.Reflection;
using LiteDB;
using LiteDB.Engine;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A query's plan, read as LiteDB's own GetPlan does, but to its end. GetPlan leaves the read open: its store
    /// can then not be closed on that thread, and the end of the abandoned read ends the process.
    /// </summary>
    internal static class QueryPlan
    {
        internal static BsonDocument PlanOf<T>(this ILiteQueryableResult<T> query)
        {
            object Field(string name)
            {
                for (var type = query.GetType(); type != null; type = type.BaseType)
                    if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is { } field) return field.GetValue(query)!;
                throw new MissingFieldException(query.GetType().Name, name);
            }
            var asked = (Query)Field("_query");
            asked.ExplainPlan = true;
            using var reader = ((ILiteEngine)Field("_engine")).Query((string)Field("_collection"), asked);
            reader.Read();
            var plan = reader.Current.AsDocument;
            while (reader.Read()) { }                    // the engine gives the read back at its end, not when it is disposed
            return plan;
        }
    }
}
