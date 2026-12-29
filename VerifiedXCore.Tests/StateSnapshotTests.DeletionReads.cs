using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class StateSnapshotTests
    {
        // DeleteMany selects the ids for update. With an equality seek and no remaining
        // filter each row read by that selection is deleted. Check the actual predicate
        // sent to the engine, including its parameters, before counting those rows.
        public class DeletionReads : DispatchProxy
        {
            private ILiteEngine _store = null!;
            public int Seeks;
            public int Rows;
            public int DeletionIndexCalls;

            public static LiteDatabase Open(out DeletionReads reads)
            {
                var proxy = Create<ILiteEngine, DeletionReads>();
                reads = (DeletionReads)(object)proxy;
                reads._store = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() });
                return new LiteDatabase(proxy);
            }

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                object? Run() => method!.Invoke(_store, BindingFlags.DoNotWrapExceptions, null, args, null);
                if (method!.Name == nameof(ILiteEngine.EnsureIndex) && args![0] is string name &&
                    (name.EndsWith("_scstate", StringComparison.Ordinal) || name.EndsWith("_astate", StringComparison.Ordinal)
                        || name.EndsWith("_bridgeexits", StringComparison.Ordinal)))
                    DeletionIndexCalls++;
                if (method.Name != nameof(ILiteEngine.DeleteMany) || args![0] is not string table
                    || !table.EndsWith("_scstate", StringComparison.Ordinal) || args[1] is not BsonExpression predicate)
                    return Run();

                var query = new Query { Select = "{ i: _id }", ForUpdate = true, ExplainPlan = true };
                query.Where.Add(predicate);
                using (var plan = _store.Query(table, query))
                {
                    Assert.True(plan.Read());
                    Assert.Equal("SmartContractUID", plan.Current["index"]["name"].AsString);
                    Assert.StartsWith("INDEX SEEK(", plan.Current["index"]["mode"].AsString);
                    Assert.False(plan.Current.AsDocument.ContainsKey("filters"));
                }
                Seeks++;
                var deleted = (int)Run()!;
                Rows += deleted;
                return deleted;
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnchorAtTwoThousand_ReadsOnlyTheBurnedContracts_AndRestoresTheRest(bool together)
        {
            using var store = DeletionReads.Open(out var reads);
            DbContext.DB_Snapshot = store;
            try
            {
                await WithBlockStore(async () =>
                {
                    const int slot = SnapshotManifest.AnchorSlot1000;
                    var blocks = _live.GetCollection<Block>(DbContext.RSRV_BLOCKS);
                    var contracts = Contracts();
                    contracts.EnsureIndex(c => c.SmartContractUID);
                    contracts.EnsureIndex(c => c.LastModifiedHeight);
                    contracts.Insert(Enumerable.Range(1, 10_000).Select(i => NewContract($"sc:{i}")));
                    blocks.Insert(BlockAt(1000));
                    await StateSnapshotService.UpdateAnchorCycleAsync(1000, "canon-1000", slot);
                    Assert.Equal(10_000, store.GetCollection($"s{slot}_scstate").Count());
                    var calls = reads.DeletionIndexCalls;
                    Assert.Equal(2, calls);

                    for (int i = 1; i <= 1000; i++)
                    {
                        using (StateWriteContext.WritingAt(together ? 2000 : 1000 + i))
                            SmartContractStateTrei.DeleteSmartContract(NewContract($"sc:{i}"));
                    }
                    blocks.Insert(BlockAt(2000));
                    await StateSnapshotService.UpdateAnchorCycleAsync(2000, "canon-2000", slot, rebuildInBackground: true);
                    var rolled = StateSnapshotService.GetSlots().Single(s => s.SlotId == slot);
                    Assert.Equal(SnapshotSlotStatus.Valid, rolled.Status);
                    Assert.Equal(2000, rolled.Height);
                    Assert.Equal(calls, reads.DeletionIndexCalls);
                    Assert.Equal(1000, reads.Seeks);
                    Assert.Equal(1000, reads.Rows);

                    string[] Live() => _live.GetCollection(DbContext.RSRV_SCSTATE_TREI).FindAll().Select(row => row.ToString()).ToArray();
                    var expected = Live();
                    Assert.Equal(9000, expected.Length);
                    contracts.DeleteAll();
                    Assert.True(StateSnapshotService.RestoreSlotToLive(slot));
                    Assert.Equal(expected, Live());
                });
            }
            finally { DbContext.DB_Snapshot = _snap; }
        }
    }
}
