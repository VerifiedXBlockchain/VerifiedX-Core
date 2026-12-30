using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The record of the last block against the other stores on disk. A commit returns before its pages are there, so each test follows
    /// the writes and the waits themselves, never how fast a disk is.
    /// </summary>
    public partial class CheckpointRebuildRouteTests
    {
        private const string Blocks = "blocks", Accounts = "accounts";
        private static readonly string[] Reading = { "Query", "Pragma", "get_IsDisposed", "Checkpoint", "WaitForLog", "BeginTrans" };

        /// <summary>Tells of every write to the block store and the stores of the state, and of every wait for one of their logs.</summary>
        private static void Watch(Action<string, string, string?> written, Action<string> waited)
        {
            var stores = StateSnapshotService.StateStores().Select((db, i) => (Name: db == DbContext.DB_AccountStateTrei ? Accounts : $"state {i}", Db: db))
                .Append((Blocks, DbContext.DB)).ToList();
            foreach (var (name, db) in stores)
                WatchedStore.Around(db, (method, collection) =>
                {
                    if (method == nameof(LiteDatabase.WaitForLog)) waited(name);
                    else if (!Reading.Contains(method)) written(name, method, collection);
                });
        }

        [Fact]
        public async Task EachStepOfABlock_IsOnDiskBeforeAnotherStoreIsWritten_AndEndsThereAfterThemAll()
        {
            await StartTheChain();
            await BlocksThrough(DueAt - 1);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var (unsaved, touched, wrong, steps) = (new HashSet<string>(), new HashSet<string>(), new List<string>(), new List<BlockApplyRecord.Step>());
            var stored = 0;
            var (begunUnsaved, rowUnsaved) = (false, false);      // a step has begun, or any was written, and its row is not on disk yet
            BlockApplyRecord.Step? now = null;
            BlockApplyRecord.BeforeStepForTests = (step, height) =>
            {
                now = step;
                steps.Add(step);
                if (step == BlockApplyRecord.Step.Applying && unsaved.Contains(Blocks)) wrong.Add("the block was not on disk when its apply began");
                if (step is BlockApplyRecord.Step.Applied or BlockApplyRecord.Step.Done)
                    wrong.AddRange(unsaved.Select(x => $"{x} was not on disk when block {height} was recorded as {step}"));
            };
            Watch((store, method, collection) =>
            {
                lock (unsaved)
                {
                    if (begunUnsaved && store is not (Accounts or Blocks)) wrong.Add($"{store} was written before the step {now} was on disk");
                    var storing = store == Blocks && collection == DbContext.RSRV_BLOCKS && method == nameof(LiteDB.Engine.ILiteEngine.Insert);
                    if (storing) stored++;
                    if (storing && rowUnsaved) wrong.Add($"a block was stored before the step {now} of the one before was on disk");
                    if (store == Accounts && collection == BlockApplyRecord.Collection)
                    {
                        begunUnsaved = now is BlockApplyRecord.Step.Applying or BlockApplyRecord.Step.Settling;
                        rowUnsaved = true;
                    }
                    unsaved.Add(store);
                    touched.Add(store);
                }
            }, store =>
            {
                lock (unsaved)
                {
                    unsaved.Remove(store);
                    if (store == Accounts) begunUnsaved = rowUnsaved = false;
                }
            });

            await BlocksThrough(DueAt);                           // payments fall due at it

            Assert.Empty(wrong);
            Assert.Equal(1, stored);                              // the block itself was seen on its way to the store
            Assert.Equal(new[] { BlockApplyRecord.Step.Applying, BlockApplyRecord.Step.Applied, BlockApplyRecord.Step.Settling, BlockApplyRecord.Step.Done }, steps);
            Assert.True(touched.Count > 4, string.Join(", ", touched));
            Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));

            // The next block is stored only once the record of this one is on disk.
            await BlocksThrough(DueAt + 1);
            Assert.Empty(wrong);

            // A rollback takes the block out of the store again: gone there before the record says the state is that of the one below.
            steps.Clear();
            Assert.True(await BlockRollbackUtility.RollbackBlocks(1));
            Assert.Equal(DueAt, Tip);
            Assert.Empty(wrong);
            Assert.Equal(BlockApplyRecord.Step.Done, steps.Last());
            Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
        }

        /// <summary>A store whose log cannot be written: the block is not recorded as further than what is certainly on disk.</summary>
        [Theory]
        [InlineData(true)]      // the record's own, as the block's apply begins
        [InlineData(false)]     // another store's, as it ends
        public async Task AStepThatCannotBeOnDisk_IsNotTakenForWhole(bool asItBegins)
        {
            await StartTheChain();
            await BlocksThrough(DueAt - 1);
            var before = Rows();
            var (begun, fails) = (false, (string?)null);
            BlockApplyRecord.BeforeStepForTests = (_, _) => begun = true;
            Watch((_, _, _) => { }, store =>
            {
                if (begun && store != Blocks && asItBegins == (store == Accounts)) fails ??= store;
                if (store == fails) throw new IOException("Test log unavailable"); // from the first time on, as a real one
            });

            Assert.Equal(!asItBegins, await BlockValidatorService.ValidateBlock(Relayed(Made()), false));

            fails = "";
            BlockApplyRecord.BeforeStepForTests = null;
            Assert.Equal(DueAt, Tip);
            Assert.Equal(BlockApplyRecord.Tip.CutOff, BlockApplyRecord.Of(Globals.LastBlock));
            if (!asItBegins) return;
            Assert.True(StateTreiStatusService.NeedsRepair());    // nothing of it was applied, and the node knows
            AssertSame(before, Rows());
        }
    }
}
