using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Bitcoin.Models;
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
                    || args[1] is not BsonExpression predicate) return Run();
                var expected = table.EndsWith("_scstate", StringComparison.Ordinal) ? "SmartContractUID"
                    : table.EndsWith("_bridgeexits", StringComparison.Ordinal) ? "_id" : null;
                if (expected == null) return Run();

                var query = new Query { Select = "{ i: _id }", ForUpdate = true, ExplainPlan = true };
                query.Where.Add(predicate);
                using (var plan = _store.Query(table, query))
                {
                    Assert.True(plan.Read());
                    Assert.Equal(expected, plan.Current["index"]["name"].AsString);
                    Assert.StartsWith("INDEX SEEK(", plan.Current["index"]["mode"].AsString);
                    Assert.False(plan.Current.AsDocument.ContainsKey("filters"));
                    // LiteDB releases an explain cursor after yielding its single plan.
                    Assert.False(plan.Read());
                }
                Seeks++;
                var deleted = (int)Run()!;
                Rows += deleted;
                return deleted;
            }
        }

        [Fact]
        public async Task SlotIndexes_OnlyContractsNeedADeletionIndex_AndNewAccountsRollForward()
        {
            await WithBlockStore(async () =>
            {
                SeedAccount("original", 42m, stamp: 35);
                foreach (var height in new long[] { 40, 50, 60 }) await AnchoredCycle(height);
                var slot = StateSnapshotService.GetSlots().Single(s => s.Height == 40).SlotId;
                var table = $"s{slot}_astate";
                void CheckIndexes()
                {
                    AssertContractLookup(slot);
                    var indexes = _snap.GetCollection("$indexes").Find(DbQuery.EQ("collection", table));
                    Assert.Equal("_id", Assert.Single(indexes)["name"].AsString);
                }

                CheckIndexes(); // Whole copy.
                Assert.True(_snap.GetCollection($"s{slot}_scstate").DropIndex("SmartContractUID"));
                StateSnapshotService.EnsureDeletionIndexes(_snap);
                CheckIndexes(); // Startup on an existing slot.

                var accounts = Accounts();
                accounts.Insert(Enumerable.Range(1, 1800).Select(i =>
                {
                    var row = NewAccount($"account-{i}", i);
                    row.LastModifiedHeight = 65;
                    return row;
                }));
                await AnchoredCycle(70);
                var rolled = StateSnapshotService.GetSlots().Single(s => s.SlotId == slot);
                Assert.Equal(70, rolled.Height);
                Assert.Equal(SnapshotSlotStatus.Valid, rolled.Status);
                CheckIndexes();
                var live = _live.GetCollection(DbContext.RSRV_ASTATE_TREI).FindAll().Select(row => row.ToString()).ToArray();
                Assert.Equal(1801, live.Length);
                Assert.Equal(live, _snap.GetCollection(table).FindAll().Select(row => row.ToString()));
            });
        }

        [Fact]
        public async Task AnAccountAndAFailedExit_LeaveTheRollingSlotWithoutReplacementRows()
        {
            using var store = DeletionReads.Open(out var reads);
            DbContext.DB_Snapshot = store;
            try
            {
                await WithBlockStore(async () =>
                {
                    var burn = "0x" + new string('a', 64);
                    WriteAt(35, () =>
                    {
                        Accounts().Insert(NewAccount("alice", 1m));
                        Assert.True(VBTCBridgeBtcExitState.TryInsert(new VBTCBridgeBtcExitState
                        {
                            BaseBurnTxHash = burn, LockId = "lock", BtcTxHash = VBTCBridgeBtcExitState.FailedMarkerPrefix + "old"
                        }));
                    });
                    foreach (var height in new long[] { 40, 50, 60 }) await AnchoredCycle(height);
                    var slot = StateSnapshotService.GetSlots().Single(s => s.Height == 40).SlotId;
                    var accounts = store.GetCollection($"s{slot}_astate");
                    var exits = store.GetCollection($"s{slot}_bridgeexits");
                    Assert.Equal("alice", Assert.Single(accounts.FindAll())["Key"].AsString);
                    Assert.NotNull(exits.FindById(burn));
                    WriteAt(65, () =>
                    {
                        Assert.Equal(1, Accounts().DeleteMany(a => a.Key == "alice"));
                        // A supplied account deletion still applies even though the node never records one.
                        StateTombstone.Record(StateTombstone.COLL_ASTATE, "alice");
                        Assert.True(VBTCBridgeBtcExitState.DeleteFailedRecord(burn));
                    });
                    await AnchoredCycle(70);
                    Assert.Equal(slot, StateSnapshotService.GetSlots().Single(s => s.Height == 70).SlotId);
                    Assert.Equal(1, reads.Seeks); // Only the exit has an indexed deletion.
                    Assert.Equal(1, reads.Rows);
                    Assert.Empty(accounts.FindAll());
                    Assert.Null(exits.FindById(burn));
                });
            }
            finally { DbContext.DB_Snapshot = _snap; }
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
                    Assert.Equal(1, calls);

                    for (int i = 1; i <= 1000; i++)
                    {
                        using (StateWriteContext.WritingAt(together ? 2000 : 1000 + i))
                            SmartContractStateTrei.DeleteSmartContract(NewContract($"sc:{i}"));
                    }
                    blocks.Insert(BlockAt(2000));
                    await StateSnapshotService.UpdateAnchorCycleAsync(2000, "canon-2000", slot, rebuildInBackground: true);
                    await RollDone();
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
