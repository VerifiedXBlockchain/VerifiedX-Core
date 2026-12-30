using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A slot marked valid keeps a digest of each of its tables. A restore uses the slot only if its tables still give them: one page of
    /// the snapshot file put back to what it held before its last write (a write the disk lost) leaves the slot out, and an older slot
    /// is used.
    /// </summary>
    public partial class StateSnapshotTests
    {
        private static Dictionary<string, List<string>> SlotTables(LiteDatabase store, int slotId) =>
            store.GetCollectionNames().Where(n => n.StartsWith($"s{slotId}_", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal)
                .ToDictionary(n => n, n => store.GetCollection(n).FindAll().Select(d => d.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToList());

        [Fact]
        public async Task ASlotWhoseFileLostAPageWrite_IsNotRestored_AndAnOlderSlotIs()
        {
            await WithBlockStore(async () =>
            {
                for (var i = 0; i < 2_000; i++) SeedAccount("acct-" + i, i, stamp: 35);
                StateWriteContext.SetHeight(35);
                for (var i = 0; i < 20; i++) SmartContractStateTrei.SaveSmartContract(NewContract("sc:" + i));
                StateWriteContext.Clear();
                await AnchoredCycle(40);
                await AnchoredCycle(50);
                await AnchoredCycle(60);
                var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == 40).SlotId;
                Assert.All(StateSnapshotService.GetSlots().Where(x => x.Status == SnapshotSlotStatus.Valid), x => Assert.NotNull(x.RowDigests));
                _snap.Checkpoint();
                var before = File.ReadAllBytes(_snapPath);

                for (var i = 0; i < 1_000; i++) SeedAccount("acct-" + i, 10_000 + i, stamp: 65);
                StateWriteContext.SetHeight(65);
                SmartContractStateTrei.DeleteSmartContract(NewContract("sc:3"));
                StateWriteContext.Clear();
                await AnchoredCycle(70);
                Assert.Equal(70, StateSnapshotService.GetSlots().Single(x => x.SlotId == rolled).Height);
                Assert.Equal(rolled, StateSnapshotService.PickVerifiedSlotForRestore(70)!.SlotId); // honest: the newest slot
                _snap.Checkpoint();
                var after = File.ReadAllBytes(_snapPath);
                var held = SlotTables(_snap, rolled);

                const int size = 8192;
                var (wrong, left, used) = (0, 0, 0);
                var trialPath = _snapPath + ".trial";
                var prior = DbContext.DB_Snapshot;
                try
                {
                    for (var at = size; at + size <= Math.Min(before.Length, after.Length); at += size)
                    {
                        if (before.AsSpan(at, size).SequenceEqual(after.AsSpan(at, size))) continue;
                        var lost = (byte[])after.Clone();
                        Array.Copy(before, at, lost, at, size); // the page as it stood before its last write
                        File.WriteAllBytes(trialPath, lost);
                        try
                        {
                            using var trial = new LiteDatabase(new ConnectionString { Filename = trialPath, Connection = ConnectionType.Direct });
                            Dictionary<string, List<string>> rows;
                            try { rows = SlotTables(trial, rolled); }
                            catch (Exception) { continue; } // the file cannot be read as it is: no restore goes on from it
                            if (DictionaryEquals(rows, held)) continue; // this page held nothing of the slot's rows
                            wrong++;
                            DbContext.DB_Snapshot = trial;
                            var picked = StateSnapshotService.PickVerifiedSlotForRestore(70);
                            Assert.True(picked == null || picked.SlotId != rolled, $"page {at / size}: the slot was restored with other rows");
                            if (picked == null) left++; else used++;
                        }
                        catch (LiteException) { } // the damaged file refuses to open or be read: the restore fails
                        finally { DbContext.DB_Snapshot = prior; }
                    }
                }
                finally { try { File.Delete(trialPath); File.Delete(Path.Combine(Path.GetDirectoryName(trialPath)!, Path.GetFileNameWithoutExtension(trialPath) + "-log.db")); } catch { } }
                Assert.True(wrong > 0, "no lost page write changed the slot's rows");
                Assert.True(used > 0, "an older slot is restored instead");
            });
        }

        private static bool DictionaryEquals(Dictionary<string, List<string>> a, Dictionary<string, List<string>> b) =>
            a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var rows) && rows.SequenceEqual(kv.Value));
    }
}
