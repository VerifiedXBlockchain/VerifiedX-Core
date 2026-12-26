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
            BlockchainData.GetBlocks().InsertBulk(Enumerable.Range(0, (int)to + 1).Select(h => BlockAt(h)));
            Globals.LastBlock = BlockAt(to);
            StateTreiStatusService.SetSynced(to);
        }

        private static void Final(long height) => DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection)
            .Upsert(new FinalityCheckpointRow { Epoch = height / 50, Hash = $"hash-{height}", Justified = true, Final = true });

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
            BlockchainData.GetBlocks().InsertBulk(Enumerable.Range(0, (int)to + 1).Select(h => BlockAt(h)));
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
                    await StateSnapshotService.UpdateAnchorCycleAsync(tip, $"hash-{tip}", anchor);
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
            await StateSnapshotService.UpdateCycleAsync(100, "hash-100");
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
