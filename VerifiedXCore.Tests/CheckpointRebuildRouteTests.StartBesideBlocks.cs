using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block that reaches the node while it starts. The start drops the deletion records above the stored tip, which a rollback that did
    /// not finish may have left; the records of a block taken beside it are not among them, so no snapshot brings back what it deleted.
    /// </summary>
    public partial class CheckpointRebuildRouteTests
    {
        /// <summary>Contracts the chain starts with, beside the fixture's own.</summary>
        private readonly List<SmartContractStateTrei> _moreContracts = new();

        [Fact]
        public async Task AContractBurnedWhileTheNodeStarts_StaysGone_AfterARestart_ARestoreAndARebuild()
        {
            const string uid = "2fa1c9d2e4b84f55a5f0a4b1c2d3e4f5:1700000003";
            var owner = Casters[4];
            _moreContracts.Add(new SmartContractStateTrei
            {
                SmartContractUID = uid, MinterAddress = owner.Address, OwnerAddress = owner.Address,
                ContractData = VbtcTestContracts.BuildContractData(uid, owner.Address, null),
            });
            await StartTheChain();
            await BlocksThrough(115);
            StateSnapshotService.InvalidateAbove(-1);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var first = Assert.Single(StateSnapshotService.GetSlots(), s => s.Status == SnapshotSlotStatus.Valid).SlotId;
            StateTombstone.GetTombstones()!.Insert(new StateTombstone { SourceColl = StateTombstone.COLL_SCSTATE, Key = "left-over", Height = Tip + 5 });

            var burn = Made(Signed(owner, owner.Address, 0, Tip + 1, type: TransactionType.NFT_BURN, data: new[] { new { Function = "Burn()", ContractUID = uid } }));
            await StartBeside(burn);
            Assert.Equal(burn.Height, Tip);
            Assert.Null(SmartContractStateTrei.GetSmartContractState(uid));
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.Equal(new[] { (uid, burn.Height) }, Deletions());

            // A later start, with the block as its stored tip, keeps the record too.
            await StartAgain(fromKept: false);
            await WithoutPeers(StartupService.DownloadBlocksOnStart);
            Assert.Equal(new[] { (uid, burn.Height) }, Deletions());

            // Every slot is taken in turn, until the one copied before the burn is rolled forward over it.
            for (var i = 0; i < SnapshotManifest.SlotCount; i++)
            {
                await BlocksThrough(Tip + 1);
                await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            }
            Assert.Equal(first, StateSnapshotService.PickVerifiedSlotForRestore(Tip)!.SlotId);
            var (rows, commitments) = (Rows(), Commitments(Tip));

            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(Tip));
            Assert.Null(SmartContractStateTrei.GetSmartContractState(uid));
            AssertSame(rows, Rows());
            Assert.Equal(commitments, Commitments(Tip));

            await RebuildAtStartup();
            AssertSame(rows, Rows());
            Assert.Equal(commitments, Commitments(Tip));
        }

        private static (string, long)[] Deletions() => StateTombstone.GetTombstones()!.FindAll().Select(t => (t.Key, t.Height)).ToArray();

        private static async Task WithoutPeers(Func<Task> start)
        {
            var resyncing = Globals.IsResyncing;
            try
            {
                Globals.IsResyncing = true; // the catch-up with peers is left out
                await start();
            }
            finally { Globals.IsResyncing = resyncing; }
        }

        /// <summary>
        /// The node starts, and <paramref name="block"/> comes once the start has read the stored tip and is about to drop the records above
        /// it. The start is held there for as long as a block needs; one that waits for the start is taken after it.
        /// </summary>
        private async Task StartBeside(Block block)
        {
            var resyncing = Globals.IsResyncing;
            var came = 0;
            Task taking = Task.CompletedTask;
            WatchedStore.Around(DbContext.DB_Snapshot, (method, collection) =>
            {
                if (method != "DeleteMany" || collection != DbContext.RSRV_STATE_TOMBSTONES || Interlocked.Exchange(ref came, 1) != 0) return;
                taking = Task.Run(() => Take(block));
                Task.WaitAny(taking, Task.Delay(TimeSpan.FromSeconds(2)));
            });
            try
            {
                StateData.ApplyStepForTests = height => { if (height == block.Height) Globals.IsResyncing = true; }; // from here on the catch-up with peers is left out
                await StartupService.DownloadBlocksOnStart().WaitAsync(TimeSpan.FromSeconds(60));
                Assert.Equal(1, came);
                await taking;
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                Globals.IsResyncing = resyncing;
            }
        }
    }
}
