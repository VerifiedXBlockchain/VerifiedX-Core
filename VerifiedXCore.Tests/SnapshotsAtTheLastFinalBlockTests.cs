using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node may have to go back to any block from the last final one on, so one snapshot always lies at or below that block, and not far below it. A restore may start
    /// there: what it takes away are the blocks above its target alone.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SnapshotsAtTheLastFinalBlockTests : IDisposable
    {
        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"snap_final_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly (string? Path, Block Tip, bool Synced, bool Resyncing, bool Timers, long Vote, long Enforce, long Epoch) _prior =
            (Globals.CustomPath, Globals.LastBlock, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks);

        public SnapshotsAtTheLastFinalBlockTests()
        {
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            StateSnapshotService.ForgetRebuildForTests();
            (Globals.IsResyncing, Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks) = (false, 100, 50);
        }

        public void Dispose()
        {
            SnapshotRestoreUtility.ClearStateDestroyed();
            try { DbContext.CloseDB(); } catch { }
            (Globals.CustomPath, Globals.LastBlock, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks) = _prior;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Block BlockAt(long height) =>
            new() { Height = height, Hash = $"hash-{height}", PrevHash = $"hash-{height - 1}", StateRoot = $"root-{height}", Timestamp = 1_800_000_000 + height, Transactions = new List<Transaction>() };

        private static void Chain(long to)
        {
            var blocks = BlockchainData.GetBlocks();
            do
            {
                blocks.DeleteAll();
                blocks.InsertBulk(Enumerable.Range(0, (int)to + 1).Select(h => BlockAt(h)));
            }
            while (BlockchainData.GetLastBlock().Height != to); // the store's own ids start over once in 16 million, and the last block is read by them
            Globals.LastBlock = BlockAt(to);
            StateTreiStatusService.SetSynced(to);
        }

        private static void Final(long height) => DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection)
            .Upsert(new FinalityCheckpointRow { Epoch = height / 50, Hash = $"hash-{height}", Justified = true, Final = true });

        /// <summary>A cycle, and the slot it rolls forward off the block path, if any.</summary>
        private static async Task Rolled(Task cycle)
        {
            await cycle;
            if (StateSnapshotService.RollCopy is { } roll) await roll.WaitAsync(TimeSpan.FromSeconds(30));
        }

        private static List<long> Slots() => StateSnapshotService.GetSlots().Where(s => s.Status == SnapshotSlotStatus.Valid).Select(s => s.Height).ToList();

        /// <summary>
        /// Finality <paramref name="behind"/> blocks behind the tip, and for a while at a standstill from 1050 on (<paramref name="stops"/>); on a synced node or one that catches up. The anchors alone
        /// leave one at or below the last final block at every tip from 1200 on. With finality at its usual distance a synced node takes the 100-block slot every hundred blocks as ever; one that catches up takes few.
        /// </summary>
        [Theory]
        [InlineData(62, true, false)]
        [InlineData(130, true, false)]
        [InlineData(260, true, false)]
        [InlineData(62, false, false)]
        [InlineData(130, false, false)]
        [InlineData(62, true, true)]
        [InlineData(62, false, true)]
        public async Task OneSlotAlwaysLiesAtOrBelowTheLastFinalBlock_AndNotFarBelow(long behind, bool synced, bool stops)
        {
            const long to = 4_400;
            Chain(to);
            Globals.IsChainSynced = synced;
            long final = 0;
            var (late, taken) = (0, 0);
            for (long tip = 100; tip <= to; tip += 10)
            {
                Globals.LastBlock = BlockAt(tip);
                if ((tip - behind) / 50 * 50 is var newest && newest > final && !(stops && newest is > 1_050 and < 3_000)) Final(final = newest);
                if (StateSnapshotService.AnchorDue(tip) is var anchor && anchor != 0)
                {
                    StateTreiStatusService.SetSynced(tip);
                    await Rolled(StateSnapshotService.UpdateAnchorCycleAsync(tip, $"hash-{tip}", anchor));
                    taken++;
                }
                if (tip < 1_200) continue;
                var nearest = Slots().Where(h => h <= final).DefaultIfEmpty(-1).Max();
                Assert.True(nearest >= final - (stops ? 3_000 : 1_400), $"at {tip}: final {final}, slots {string.Join(" ", Slots())}");
                if (Slots().Max() < tip - 200) late++;
            }
            if (synced && behind == 62 && !stops) Assert.Equal(0, late);
            if (!synced) Assert.InRange(taken, 5, 10); // each costs a copy: two in a thousand blocks
            // Whatever the way there, the node can go back to the last final block, and not below it.
            Globals.LastBlock = BlockAt(to);
            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(final - 1));
            Assert.Equal(to, Globals.LastBlock.Height);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(final));
            Assert.Equal((final, $"hash-{final}"), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>Below the finality enforce height the anchors are taken as ever, whatever is final, and a node that catches up takes none.</summary>
        [Theory]
        [InlineData(true, 1_000, SnapshotManifest.AnchorSlot1000)]
        [InlineData(true, 1_100, SnapshotManifest.AnchorSlot100)]
        [InlineData(true, 1_110, 0)]
        [InlineData(false, 1_000, 0)]
        [InlineData(false, 1_100, 0)]
        public async Task BelowTheEnforceHeight_TheAnchorsAreTakenInTurn(bool synced, long height, int slot)
        {
            Chain(1_100);
            Final(1_000);
            foreach (var anchor in new[] { SnapshotManifest.AnchorSlot1000, SnapshotManifest.AnchorSlot100 }) await Rolled(StateSnapshotService.UpdateAnchorCycleAsync(900, "hash-900", anchor));
            (Globals.FinalityEnforceHeight, Globals.IsChainSynced) = (2_000, synced);
            Assert.Equal(slot, StateSnapshotService.AnchorDue(height));
        }

        [Fact]
        public async Task RotationReadsTheSlotListOnce()
        {
            Chain(200);
            Final(150);
            foreach (var tip in new[] { 150, 160, 170 }) await Rolled(StateSnapshotService.UpdateCycleAsync(tip, $"hash-{tip}"));
            var reads = 0;
            DbContext.DB_Snapshot = WatchedStore.InPlaceOf(DbContext.DB_Snapshot, DbContext.RSRV_DB_SNAPSHOT, (method, name) =>
            {
                if (method == "Query" && name == DbContext.RSRV_SNAPSHOT_MANIFEST && ++reads == 2)
                    throw new IOException("A second read of the snapshot manifest failed.");
            });
            await Rolled(StateSnapshotService.UpdateCycleAsync(180, "hash-180"));
            Assert.Equal(1, reads);
            reads = 0;
            _ = StateSnapshotService.AnchorDue(200);
            Assert.Equal(1, reads);
            reads = 0;
            Assert.Equal(new[] { 150L, 170, 180 }, Slots().OrderBy(h => h));
        }

        private static Func<int> FailOneRead(bool finalMark)
        {
            var reads = 0;
            void Watch(string method, string? name)
            {
                if (method == "Query" && name == (finalMark ? "rsrv_finality_accepted" : DbContext.RSRV_BLOCKS) && ++reads == 1)
                    throw new IOException("This cycle could not read the final mark or verify an anchor.");
            }
            if (finalMark)
                DbContext.DB_Config = WatchedStore.InPlaceOf(DbContext.DB_Config, DbContext.RSRV_DB_CONFIG, Watch);
            else
                DbContext.DB = WatchedStore.InPlaceOf(DbContext.DB, DbContext.RSRV_DB_NAME, Watch);
            return () => reads;
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task RotationWaitsForAReadableFinalBlock(bool finalMark, bool background)
        {
            Chain(190);
            Final(150);
            foreach (var tip in new[] { 150, 160, 170 }) await Rolled(StateSnapshotService.UpdateCycleAsync(tip, $"hash-{tip}"));
            var reads = FailOneRead(finalMark);
            await Rolled(StateSnapshotService.UpdateCycleAsync(180, "hash-180", background));
            Assert.True(reads() > 0);
            Assert.Equal(new[] { 150L, 160, 170 }, Slots().OrderBy(h => h));
            await Rolled(StateSnapshotService.UpdateCycleAsync(190, "hash-190", background));
            Assert.Equal(new[] { 150L, 170, 190 }, Slots().OrderBy(h => h));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RotationOfAnAnchorWaitsForAReadableFinalBlock(bool finalMark)
        {
            Chain(300);
            Globals.IsChainSynced = true;
            Final(150);
            foreach (var tip in new[] { 150, 170, 180 }) await Rolled(StateSnapshotService.UpdateCycleAsync(tip, $"hash-{tip}"));
            await Rolled(StateSnapshotService.UpdateAnchorCycleAsync(160, "hash-160", SnapshotManifest.AnchorSlot100));
            var reads = FailOneRead(finalMark);
            await Rolled(StateSnapshotService.UpdateDueCycleAsync(200, "hash-200"));
            Assert.True(reads() > 0);
            Assert.Equal(new[] { 150L, 160, 170, 180 }, Slots().OrderBy(h => h));
            Assert.Equal(SnapshotManifest.AnchorSlot100, StateSnapshotService.AnchorDue(300));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RotationCanFillAnEmptySlotWhileTheFinalMarkIsUnreadable(bool background)
        {
            Chain(180);
            Final(150);
            foreach (var tip in new[] { 150, 160 }) await Rolled(StateSnapshotService.UpdateCycleAsync(tip, $"hash-{tip}"));
            var reads = FailOneRead(true);
            try
            {
                await Rolled(StateSnapshotService.UpdateCycleAsync(170, "hash-170", background));
                Assert.True(reads() > 0);
                if (background)
                {
                    Assert.Equal(new[] { 150L, 160 }, Slots().OrderBy(h => h));
                    Assert.Contains(StateSnapshotService.GetSlots(), slot => slot.Status == SnapshotSlotStatus.Updating);
                }
                else Assert.Equal(new[] { 150L, 160, 170 }, Slots().OrderBy(h => h));
            }
            finally
            {
                StateSnapshotService.StopRebuild();
                StateSnapshotService.ForgetRebuildForTests();
            }
        }

        [Fact]
        public async Task RotationBeforeFinalityDoesNotReadTheMark()
        {
            Chain(180);
            Globals.FinalityEnforceHeight = 200;
            foreach (var tip in new[] { 150, 160, 170 }) await Rolled(StateSnapshotService.UpdateCycleAsync(tip, $"hash-{tip}"));
            var reads = FailOneRead(true);
            await Rolled(StateSnapshotService.UpdateCycleAsync(180, "hash-180"));
            Assert.Equal(0, reads());
            Assert.Equal(new[] { 160L, 170, 180 }, Slots().OrderBy(h => h));
        }

        [Fact]
        public async Task RotationUsesOneManifestWhenTheProtectedAnchorLeavesItsTurnToAFineSlot()
        {
            Chain(200);
            Globals.IsChainSynced = true;
            Final(150);
            await Rolled(StateSnapshotService.UpdateAnchorCycleAsync(150, "hash-150", SnapshotManifest.AnchorSlot100));
            foreach (var tip in new[] { 160, 170, 180 }) await Rolled(StateSnapshotService.UpdateCycleAsync(tip, $"hash-{tip}"));
            var reads = 0;
            DbContext.DB_Snapshot = WatchedStore.InPlaceOf(DbContext.DB_Snapshot, DbContext.RSRV_DB_SNAPSHOT, (method, name) =>
            {
                if (method == "Query" && name == DbContext.RSRV_SNAPSHOT_MANIFEST && ++reads == 2)
                    throw new IOException("Another read in the same block failed.");
            });
            await Rolled(StateSnapshotService.UpdateDueCycleAsync(200, "hash-200"));
            Assert.Equal(1, reads);
            reads = 0;
            Assert.Equal(new[] { 150L, 170, 180, 200 }, Slots().OrderBy(h => h));
        }

        [Theory]
        [InlineData(true, false, 220)]
        [InlineData(false, false, 220)]
        [InlineData(false, true, 300)]
        [InlineData(false, false, 300)]
        public async Task RotationRechecksADeferredAnchorBeforeAdvancingIt(bool sameAnchor, bool emptySlots, int readableAt)
        {
            Chain(310);
            Globals.IsChainSynced = true;
            Final(150);
            var prior = Finality.AcceptedFinalReadFailsForTests;
            try
            {
                const int anchor = SnapshotManifest.AnchorSlot100;
                if (!emptySlots)
                    foreach (var tip in new[] { 130, 140 }) await Rolled(StateSnapshotService.UpdateCycleAsync(tip, $"hash-{tip}"));
                await Rolled(StateSnapshotService.UpdateCycleAsync(150, "hash-150"));
                if (!sameAnchor) await Rolled(StateSnapshotService.UpdateAnchorCycleAsync(160, "hash-160", anchor));
                await Rolled(StateSnapshotService.UpdateAnchorCycleAsync(170, "hash-170", sameAnchor ? anchor : SnapshotManifest.AnchorSlot1000, rebuildInBackground: true));
                Assert.True(await StateSnapshotService.RebuildCopy!.WaitAsync(TimeSpan.FromSeconds(30)));
                Finality.AcceptedFinalReadFailsForTests = sameAnchor;
                await Rolled(StateSnapshotService.UpdateDueCycleAsync(200, "hash-200"));
                long HeldAt() => StateSnapshotService.GetSlots().Single(s => s.SlotId == anchor && s.Status == SnapshotSlotStatus.Valid).Height;
                var held = sameAnchor ? 200L : 160L;
                Assert.Equal(held, HeldAt());
                Finality.AcceptedFinalReadFailsForTests = true;
                for (var tip = 210; tip < readableAt; tip += 10)
                {
                    await Rolled(StateSnapshotService.UpdateDueCycleAsync(tip, $"hash-{tip}"));
                    Assert.Equal(held, HeldAt());
                    if (StateSnapshotService.RebuildCopy is { } copy)
                        Assert.True(await copy.WaitAsync(TimeSpan.FromSeconds(30)));
                }
                if (emptySlots) Assert.Equal(new[] { 150L, 160, 200, 220, 240 }, Slots().OrderBy(h => h));
                if (!sameAnchor)
                {
                    Finality.AcceptedFinalReadFailsForTests = false;
                    await Rolled(StateSnapshotService.UpdateDueCycleAsync(readableAt, $"hash-{readableAt}"));
                    Assert.Equal((long)readableAt, HeldAt());
                    await Rolled(StateSnapshotService.UpdateDueCycleAsync(readableAt + 10, $"hash-{readableAt + 10}"));
                    Assert.Equal((long)readableAt, HeldAt());
                    Assert.Contains((long)readableAt + 10, Slots());
                }
            }
            finally
            {
                Finality.AcceptedFinalReadFailsForTests = prior;
                StateSnapshotService.StopRebuild();
                StateSnapshotService.ForgetRebuildForTests();
            }
        }

        /// <summary>One fine slot is copied whole in the background, for as long as it takes, and another is the one that stays: the third goes on alone.</summary>
        [Fact]
        public async Task WhileAFineSlotIsCopied_AndAnotherOneStays_TheThirdGoesOn()
        {
            using var release = new System.Threading.ManualResetEventSlim();
            StateSnapshotService.BackgroundCopyDoneForTests = _ => release.Wait(TimeSpan.FromSeconds(60));
            try
            {
                Chain(200);
                Final(150);
                foreach (var tip in new[] { 130, 140, 150 }) await Rolled(StateSnapshotService.UpdateCycleAsync(tip, $"hash-{tip}"));
                SnapshotManifest.GetManifest()!.Upsert(new SnapshotManifest { SlotId = 1, Status = SnapshotSlotStatus.Invalid });
                foreach (var tip in new[] { 160, 170, 180 }) await Rolled(StateSnapshotService.UpdateCycleAsync(tip, $"hash-{tip}", rebuildInBackground: true));
                Assert.Equal(new[] { 150L, 180 }, Slots().OrderBy(h => h));
            }
            finally
            {
                release.Set();
                StateSnapshotService.StopRebuild();
                StateSnapshotService.BackgroundCopyDoneForTests = null;
                StateSnapshotService.ForgetRebuildForTests();
            }
        }

        /// <summary>A target far past the tip, as an operator may mistype it, ends the restore at the tip and does not look for each block up to it.</summary>
        [Fact]
        public async Task ATargetFarPastTheTip_EndsSoon()
        {
            Chain(60);
            await Rolled(StateSnapshotService.UpdateCycleAsync(50, "hash-50"));
            var restore = Task.Run(() => SnapshotRestoreUtility.TryRestoreAsync(1_000_000_000_000));
            Assert.Same(restore, await Task.WhenAny(restore, Task.Delay(TimeSpan.FromSeconds(30))));
            Assert.False(await restore);
        }

        /// <summary>
        /// A snapshot below the last final block is started from only when that leads somewhere: every block up to the target is held, and there are not so many of them that it
        /// is a rebuild. Otherwise nothing is touched.
        /// </summary>
        [Theory]
        [InlineData(300, 0, true)]
        [InlineData(300, 180, false)]
        [InlineData(300, 270, false)]
        [InlineData(10_100, 0, true)]
        [InlineData(10_150, 0, false)]
        public async Task ARestoreFromBelowTheLastFinalBlock_StartsOnlyWhenItCanEnd(long final, long missing, bool restores)
        {
            Chain(final + 60);
            Globals.LastBlock = BlockAt(100);
            await Rolled(StateSnapshotService.UpdateCycleAsync(100, "hash-100"));
            Globals.LastBlock = BlockAt(final + 60);
            Final(final);
            if (missing > 0) BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == missing);
            Assert.Equal(restores, await SnapshotRestoreUtility.TryRestoreAsync(final + 20));
            Assert.Equal(restores ? final + 20 : final + 60, Globals.LastBlock.Height);
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.Equal(!restores, BlockchainData.GetBlockByHeight(final + 60) != null);
        }
    }
}
