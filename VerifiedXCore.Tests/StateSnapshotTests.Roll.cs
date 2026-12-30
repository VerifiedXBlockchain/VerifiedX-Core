using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A slot rolled forward from the block path: the block waits only for the copy's reads of the state to be opened, and the copy
    /// then holds the state as it stood at that block while later blocks go on. Rows are counted, not timed.
    /// </summary>
    public partial class StateSnapshotTests
    {
        /// <summary>Holds a roll on its own thread at one of its steps ("opened", a collection's tag once copied, "marking") until released.</summary>
        private sealed class HeldRoll : IDisposable
        {
            public readonly ManualResetEventSlim Reached = new(false);
            public readonly ManualResetEventSlim Release = new(false);

            public HeldRoll(string step)
            {
                StateSnapshotService.RollStepForTests = at =>
                {
                    if (at != step) return;
                    Reached.Set();
                    Release.Wait(TimeSpan.FromSeconds(30));
                };
            }

            public void WaitReached() => Assert.True(Reached.Wait(TimeSpan.FromSeconds(30)));

            public void Dispose()
            {
                StateSnapshotService.RollStepForTests = null;
                Release.Set();
                try { StateSnapshotService.RollCopy?.Wait(TimeSpan.FromSeconds(30)); } catch { }
            }
        }

        /// <summary>Every row of every collection of a slot, by collection.</summary>
        private Dictionary<string, List<string>> SlotRows(int slotId) =>
            _snap.GetCollectionNames().Where(n => n.StartsWith($"s{slotId}_", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal)
                .ToDictionary(n => n, n => _snap.GetCollection(n).FindAll().Select(d => d.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToList());

        /// <summary>How many rows differ between two reads of a slot: rows written, replaced or removed in between.</summary>
        private static int RowsChanged(Dictionary<string, List<string>> before, Dictionary<string, List<string>> after) =>
            before.Keys.Union(after.Keys).Sum(n =>
            {
                var a = before.TryGetValue(n, out var x) ? x : new List<string>();
                var b = after.TryGetValue(n, out var y) ? y : new List<string>();
                return a.Except(b).Count() + b.Except(a).Count();
            });

        /// <summary>Every live collection a slot copies, as it stands.</summary>
        private Dictionary<string, List<string>> LiveState() =>
            StateSnapshotService.SourceCollectionNames.Distinct().ToDictionary(c => c, LiveRows);

        private SnapshotManifest Slot(int slotId) => StateSnapshotService.GetSlots().Single(x => x.SlotId == slotId);

        private ILiteCollection<BsonDocument> TokenVotes() => DbContext.DB_Wallet!.GetCollection(DbContext.RSRV_TOKEN_VOTE);

        private static BsonDocument TokenVote(string id) => new() { ["_id"] = id, ["Vote"] = "yes", ["Data"] = new string('v', 200) };

        /// <summary>The block path's own cycle, as ValidateBlock calls it, at a block the store holds.</summary>
        private async Task BlockAtCadence(long height)
        {
            _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(height));
            await StateSnapshotService.UpdateDueCycleAsync(height, $"canon-{height}");
        }

        private async Task Synced(Func<Task> body)
        {
            var prior = Globals.IsChainSynced;
            Globals.IsChainSynced = true;
            try { await WithBlockStore(body); }
            finally { Globals.IsChainSynced = prior; }
        }

        /// <summary>Three fine slots at 40, 50 and 60 and both anchor slots at 60, every one anchored, all copied here.</summary>
        private async Task SlotsAt40To60()
        {
            SeedAccount("alice", 100m, stamp: 35);
            for (var i = 0; i < 50; i++) TokenVotes().Insert(TokenVote("vote-" + i));
            await AnchoredCycle(40);
            await AnchoredCycle(50);
            await AnchoredCycle(60);
            await StateSnapshotService.UpdateAnchorCycleAsync(60, "canon-60", SnapshotManifest.AnchorSlot100);
            await StateSnapshotService.UpdateAnchorCycleAsync(60, "canon-60", SnapshotManifest.AnchorSlot1000);
        }

        [Theory]
        [InlineData("a tenth block")]
        [InlineData("a hundredth block")]
        [InlineData("a thousandth block")]
        [InlineData("the end of a retake")]
        public async Task TheBlocksOwnCycle_CopiesNoRow_AndTheSlotIsRolledToItsBlockOffThePath(string block)
        {
            await Synced(async () =>
            {
                await SlotsAt40To60();
                long height;
                int slotId;
                switch (block)
                {
                    case "a tenth block": (height, slotId) = (70, Slot40()); break;
                    case "a hundredth block": (height, slotId) = (100, SnapshotManifest.AnchorSlot100); break;
                    case "a thousandth block": (height, slotId) = (1000, SnapshotManifest.AnchorSlot1000); break;
                    default:
                        slotId = Slot40();
                        var manifest = SnapshotManifest.GetManifest()!;
                        var broken = Slot(slotId);
                        broken.Status = SnapshotSlotStatus.Invalid;
                        manifest.Upsert(broken);
                        await BlockAtCadence(70); // retakes it in the background and rolls the slot at 50 forward
                        await RollDone();
                        Assert.True(await StateSnapshotService.RebuildCopy!);
                        height = 80;              // the next cycle finishes it
                        break;
                }
                // Rows the cycle has to copy: a thousand accounts written since, and votes a slot copies whole.
                for (var i = 0; i < 1_000; i++) SeedAccount("acct-" + i, i, stamp: height - 5);
                SeedAccount("alice", 7m, stamp: height - 5);
                for (var i = 50; i < 650; i++) TokenVotes().Insert(TokenVote("vote-" + i));

                var before = SlotRows(slotId);
                var (statusBefore, heightBefore) = (Slot(slotId).Status, Slot(slotId).Height);
                using (var held = new HeldRoll("opened"))
                {
                    await BlockAtCadence(height);
                    Assert.Equal(0, RowsChanged(before, SlotRows(slotId)));       // the block copied none
                    Assert.Equal((statusBefore, heightBefore), (Slot(slotId).Status, Slot(slotId).Height));
                    held.WaitReached();
                }
                await RollDone();

                var slot = Slot(slotId);
                Assert.Equal(SnapshotSlotStatus.Valid, slot.Status);
                Assert.Equal(height, slot.Height);
                Assert.Equal($"canon-{height}", slot.BlockHash);
                Assert.Equal(7m, SlotBalance(slotId, "alice"));
                Assert.Equal(999m, SlotBalance(slotId, "acct-999"));
                Assert.Equal(650, _snap.GetCollection($"s{slotId}_tokenvote").Count());
            });

            int Slot40() => StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
        }

        [Fact]
        public async Task CollectionsCopiedWhole_AreNotCopiedByTheBlock()
        {
            await Synced(async () =>
            {
                await SlotsAt40To60();
                var slotId = StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
                var calledBack = _live.GetCollection(DbContext.RSRV_RESERVE_TRANSACTIONS_CALLED_BACK);
                for (var i = 0; i < 3_000; i++)
                {
                    TokenVotes().Insert(TokenVote("whole-" + i));
                    calledBack.Insert(new BsonDocument { ["_id"] = "cb-" + i, ["Hash"] = "h" + i });
                }

                var before = SlotRows(slotId);
                using (var held = new HeldRoll("opened"))
                {
                    await BlockAtCadence(70);
                    Assert.Equal(0, RowsChanged(before, SlotRows(slotId)));
                    Assert.Equal(50, _snap.GetCollection($"s{slotId}_tokenvote").Count());
                    Assert.Equal(0, _snap.GetCollection($"s{slotId}_rsrvtxcb").Count());
                    held.WaitReached();
                }
                await RollDone();
                Assert.Equal(3_050, _snap.GetCollection($"s{slotId}_tokenvote").Count());
                Assert.Equal(3_000, _snap.GetCollection($"s{slotId}_rsrvtxcb").Count());
            });
        }

        /// <summary>
        /// The copy is held after the accounts and before the rest. Blocks then change rows it has copied and rows it has not: an account
        /// paid again and one made, a contract deleted (a deletion record) and one made, a reserve send settled (a status record), votes
        /// removed and added. The slot then holds the state at its own block, the same as the live state was when that block returned.
        /// </summary>
        [Fact]
        public async Task ASlotRolledWhileBlocksGoOn_HoldsExactlyTheStateAtItsBlock()
        {
            await Synced(async () =>
            {
                StateWriteContext.SetHeight(35);
                SmartContractStateTrei.SaveSmartContract(NewContract("sc:deleted-at-75"));
                SmartContractStateTrei.SaveSmartContract(NewContract("sc:kept"));
                StateWriteContext.Clear();
                WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("settles-at-75")));
                await SlotsAt40To60();
                SeedAccount("alice", 50m, stamp: 65);
                SeedAccount("bob", 5m, stamp: 65);
                TokenVotes().Insert(TokenVote("vote-at-65"));

                var slotId = StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
                Dictionary<string, List<string>> atBlock;
                using (var held = new HeldRoll("astate"))
                {
                    await BlockAtCadence(70);
                    atBlock = LiveState(); // nothing is written between the block's return and here
                    held.WaitReached();

                    // Meanwhile the slot is not used, and the older ones are.
                    Assert.Equal(SnapshotSlotStatus.Updating, Slot(slotId).Status);
                    Assert.Equal(60, StateSnapshotService.PickSlotForRestore(70)!.Height);

                    // Block 75 while the copy is held.
                    SeedAccount("alice", 1m, stamp: 75);
                    SeedAccount("carol", 3m, stamp: 75);
                    StateWriteContext.SetHeight(75);
                    SmartContractStateTrei.DeleteSmartContract(NewContract("sc:deleted-at-75"));
                    SmartContractStateTrei.SaveSmartContract(NewContract("sc:made-at-75"));
                    StateWriteContext.Clear();
                    Assert.True(await StateData.UpdateTreiFromReserve(ReserveRows().Find(x => x.Hash == "settles-at-75").ToList(), BlockAt(75)));
                    TokenVotes().Delete("vote-1");
                    TokenVotes().Insert(TokenVote("vote-at-75"));
                    Assert.NotEqual(atBlock, LiveState());
                }
                Assert.True(await (Task<bool>)StateSnapshotService.RollCopy!);

                var slot = Slot(slotId);
                Assert.Equal(SnapshotSlotStatus.Valid, slot.Status);
                Assert.Equal(70, slot.Height);
                Assert.Equal(50m, SlotBalance(slotId, "alice"));
                Assert.Equal("Pending", SlotReserveStatus(slotId, "settles-at-75"));

                // Restored, the slot gives back the state at block 70, row for row.
                foreach (var coll in StateSnapshotService.SourceCollectionNames)
                    _live.GetCollection(coll).DeleteAll();
                Assert.True(StateSnapshotService.RestoreSlotToLive(slotId));
                Assert.Equal(atBlock, LiveState());
            });
        }

        [Theory]
        [InlineData("astate")]
        [InlineData("marking")]
        public async Task ARollbackOrRestoreBelowARollsBlock_LeavesNoSlotAboveIt_AndTheRolledSlotUnusable(string heldAt)
        {
            await Synced(async () =>
            {
                await SlotsAt40To60();
                SeedAccount("alice", 9m, stamp: 65);
                var slotId = StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
                using (var held = new HeldRoll(heldAt))
                {
                    await BlockAtCadence(70);
                    held.WaitReached();
                    StateSnapshotService.InvalidateAbove(65); // as a rollback or a restore to 65 does
                }
                Assert.False(await (Task<bool>)StateSnapshotService.RollCopy!);
                var slot = Slot(slotId);
                Assert.NotEqual(SnapshotSlotStatus.Valid, slot.Status);
                Assert.NotEqual(slot, StateSnapshotService.PickSlotForRestore(1_000), new ManifestById());
                Assert.All(StateSnapshotService.GetSlots().Where(x => x.Status == SnapshotSlotStatus.Valid), x => Assert.True(x.Height <= 65));

                // The next cycle retakes the slot.
                await BlockAtCadence(80);
                Assert.Equal(SnapshotSlotStatus.Updating, Slot(slotId).Status);
                Assert.NotNull(StateSnapshotService.RebuildCopy);
            });
        }

        /// <summary>
        /// A rollback or a restore that begins while a slot is rolled forward waits for the roll (its recovery gate): the slot is then at
        /// its block and usable, as when the block copied it itself, and a recovery to that block or above it starts from it.
        /// </summary>
        [Fact]
        public async Task ARecoveryBeginningDuringARoll_WaitsForIt_AndFindsTheSlotAtItsBlock()
        {
            await Synced(async () =>
            {
                await SlotsAt40To60();
                SeedAccount("alice", 9m, stamp: 65);
                var slotId = StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
                SnapshotRestoreUtility.Recovery? recovery = null;
                try
                {
                    using (var held = new HeldRoll("astate"))
                    {
                        await BlockAtCadence(70);
                        held.WaitReached();
                        var begin = Task.Run(SnapshotRestoreUtility.Recovery.TryBegin);
                        Assert.False(SpinWait.SpinUntil(() => begin.IsCompleted, TimeSpan.FromMilliseconds(500))); // held with the roll
                        Assert.False(StateSnapshotService.RollStopAskedForTests);
                        held.Release.Set();
                        recovery = await begin.WaitAsync(TimeSpan.FromSeconds(30));
                        Assert.NotNull(recovery);
                        Assert.True(StateSnapshotService.RollCopy!.IsCompleted);
                    }
                    Assert.True(await (Task<bool>)StateSnapshotService.RollCopy!);
                    Assert.Equal(SnapshotSlotStatus.Valid, Slot(slotId).Status);
                    Assert.Equal(70, StateSnapshotService.PickSlotForRestore(72)!.Height);
                    Assert.Equal(9m, SlotBalance(slotId, "alice"));
                }
                finally { recovery?.Dispose(); }
            });
        }

        [Fact]
        public async Task ACycleWhileARollIsUnderWay_IsSkipped_AndAnAnchorsTurnIsTakenByTheNextCycle()
        {
            await Synced(async () =>
            {
                await SlotsAt40To60();
                List<(int, SnapshotSlotStatus, long)> Slots() => StateSnapshotService.GetSlots().Select(x => (x.SlotId, x.Status, x.Height)).ToList();
                using (var held = new HeldRoll("astate"))
                {
                    await BlockAtCadence(70);
                    held.WaitReached();
                    var roll = StateSnapshotService.RollCopy;
                    var during = Slots();
                    await BlockAtCadence(80);   // one roll at a time
                    await BlockAtCadence(100);  // the hundred-block slot's turn waits
                    Assert.Same(roll, StateSnapshotService.RollCopy);
                    Assert.Equal(during, Slots());
                }
                await RollDone();
                SeedAccount("alice", 4m, stamp: 105);
                await BlockAtCadence(110);      // takes that turn
                await RollDone();
                var anchor = Slot(SnapshotManifest.AnchorSlot100);
                Assert.Equal(SnapshotSlotStatus.Valid, anchor.Status);
                Assert.Equal(110, anchor.Height);
                Assert.Equal(4m, SlotBalance(anchor.SlotId, "alice"));
            });
        }

        /// <summary>
        /// A roll that does not have its reads of the state when the block stops waiting for it leaves its slot as it was (a slot being
        /// retaken keeps its background copy), and a later cycle rolls it, or finishes it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARollWhoseReadsDoNotOpenInTime_LeavesItsSlotAsItWas_AndALaterCycleTakesIt(bool retake)
        {
            var prior = StateSnapshotService.HandOverMs;
            try
            {
                await Synced(async () =>
                {
                    await SlotsAt40To60();
                    var slotId = StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
                    long height = 70;
                    if (retake)
                    {
                        var manifest = SnapshotManifest.GetManifest()!;
                        var broken = Slot(slotId);
                        broken.Status = SnapshotSlotStatus.Invalid;
                        manifest.Upsert(broken);
                        await BlockAtCadence(70);
                        await RollDone();
                        Assert.True(await StateSnapshotService.RebuildCopy!);
                        height = 80;
                    }
                    SeedAccount("alice", 7m, stamp: height - 5);
                    var before = SlotRows(slotId);
                    var manifestBefore = (Slot(slotId).Status, Slot(slotId).Height);
                    StateSnapshotService.HandOverMs = 100;
                    using (var held = new HeldRoll("opening"))
                    {
                        await BlockAtCadence(height); // stops waiting after 100 ms
                        held.WaitReached();
                    }
                    Assert.False(await (Task<bool>)StateSnapshotService.RollCopy!);
                    Assert.Equal(0, RowsChanged(before, SlotRows(slotId)));
                    Assert.Equal(manifestBefore, (Slot(slotId).Status, Slot(slotId).Height));
                    if (retake) Assert.NotNull(StateSnapshotService.RebuildCopy); // its copy is kept

                    StateSnapshotService.HandOverMs = prior;
                    await BlockAtCadence(height + 10);
                    await RollDone();
                    Assert.Equal(SnapshotSlotStatus.Valid, Slot(slotId).Status);
                    Assert.Equal(height + 10, Slot(slotId).Height);
                    Assert.Equal(7m, SlotBalance(slotId, "alice"));
                });
            }
            finally { StateSnapshotService.HandOverMs = prior; }
        }

        /// <summary>
        /// More rows changed since the slot's height than one held read copies: the reads are ended, the changed rows are caught up a page
        /// at a time with no read held, and the next block finishes the slot from held reads that copy no more rows than the limit. A
        /// finish that meets too many rows again catches up again. Each finished slot holds exactly the state at its block.
        /// </summary>
        [Fact]
        public async Task MoreChangedRowsThanOneHeldReadTakes_AreCaughtUpWithNoReadHeld_AndNoHeldReadCopiesMoreThanTheLimit()
        {
            var (prior, priorTip) = (StateSnapshotService.HeldReadRows, Globals.LastBlock);
            try
            {
                await Synced(async () =>
                {
                    await SlotsAt40To60();
                    StateSnapshotService.HeldReadRows = 100;
                    var slotId = StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
                    var held = new List<long>();
                    async Task Block(long height)
                    {
                        Globals.LastBlock = BlockAt(height);
                        _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(height));
                        await StateSnapshotService.UpdateDueCycleAsync(height, $"canon-{height}");
                    }

                    for (var i = 0; i < 1_200; i++) SeedAccount("many-" + i, i, stamp: 65); // more than two pages
                    bool? readHeld = null;
                    StateSnapshotService.RollStepForTests = step =>
                    {
                        if (step == "catching up") readHeld = !StoreRoom.MoveLogIfIdle(StoreRoom.EngineAtExit(_live));
                    };
                    await Block(70);
                    Assert.False(await (Task<bool>)StateSnapshotService.RollCopy!);
                    StateSnapshotService.RollStepForTests = null;
                    held.Add(StateSnapshotService.LastRollHeldRowsForTests);
                    Assert.False(readHeld); // the store's log moved: no read of the roll's was open
                    Assert.Equal(SnapshotSlotStatus.Updating, Slot(slotId).Status);
                    Assert.True(StateSnapshotService.FinishDueAtThisBlock);
                    Assert.Equal(1_199m, SlotBalance(slotId, "many-1199"));

                    // Block 71 changes too many rows again: caught up again, from it.
                    for (var i = 0; i < 500; i++) SeedAccount("many-" + i, 2_000 + i, stamp: 71);
                    await Block(71);
                    Assert.False(await (Task<bool>)StateSnapshotService.RollCopy!);
                    held.Add(StateSnapshotService.LastRollHeldRowsForTests);
                    Assert.True(StateSnapshotService.FinishDueAtThisBlock);

                    // Block 72 changes a few: it finishes the slot from its own held reads.
                    for (var i = 0; i < 20; i++) SeedAccount("few-" + i, i, stamp: 72);
                    TokenVotes().Insert(TokenVote("vote-at-72"));
                    await Block(72);
                    var atBlock = LiveState();
                    Assert.True(await (Task<bool>)StateSnapshotService.RollCopy!);
                    held.Add(StateSnapshotService.LastRollHeldRowsForTests);
                    Assert.Equal(SnapshotSlotStatus.Valid, Slot(slotId).Status);
                    Assert.Equal(72, Slot(slotId).Height);
                    Assert.False(StateSnapshotService.FinishDueAtThisBlock);
                    Assert.All(held, rows => Assert.InRange(rows, 0, 100));
                    Assert.True(held[^1] > 20); // the finish did copy from its held reads: the rows of 72 and the whole collections

                    foreach (var coll in StateSnapshotService.SourceCollectionNames)
                        _live.GetCollection(coll).DeleteAll();
                    Assert.True(StateSnapshotService.RestoreSlotToLive(slotId));
                    Assert.Equal(atBlock, LiveState());
                });
            }
            finally
            {
                (StateSnapshotService.HeldReadRows, Globals.LastBlock) = (prior, priorTip);
                StateSnapshotService.RollStepForTests = null;
            }
        }

        /// <summary>
        /// A node still catching up at its start takes a due anchor slot from the finality enforce height. Copied whole, the slot is
        /// retaken in the background: the block's own call returns while the copy is under way. When the copy ends and no block came
        /// meanwhile, it is finished at once at the block it was due at; when one came, that node's next block finishes it from held reads
        /// opened at that block, which copy no row on the block's thread. Either way the slot holds exactly its block's state.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANodeCatchingUpAtStart_TakesADueAnchorSlotOffItsBlockPath_AtItsBlockOrTheNext(bool blockMeanwhile)
        {
            var (priorEnforce, priorTip) = (Globals.FinalityEnforceHeight, Globals.LastBlock);
            try
            {
                await Synced(async () =>
                {
                    await SlotsAt40To60();
                    var manifest = SnapshotManifest.GetManifest()!;
                    var anchor = Slot(SnapshotManifest.AnchorSlot100);
                    anchor.Status = SnapshotSlotStatus.Invalid; // due: it is taken whole
                    manifest.Upsert(anchor);
                    for (var i = 0; i < 2_000; i++) SeedAccount("at-95-" + i, i, stamp: 95);
                    Globals.FinalityEnforceHeight = 50;
                    Globals.IsChainSynced = false;
                    Assert.Equal(SnapshotManifest.AnchorSlot100, StateSnapshotService.AnchorDue(100));

                    Task<bool> copy;
                    Dictionary<string, List<string>> atBlock;
                    using (var heldCopy = new HeldCopy())
                    {
                        Globals.LastBlock = BlockAt(100);
                        await BlockAtCadence(100);
                        atBlock = LiveState();
                        copy = StateSnapshotService.RebuildCopy!;
                        Assert.NotNull(copy);
                        Assert.False(copy.IsCompleted);                                    // the block did not wait for it
                        Assert.NotEqual(SnapshotSlotStatus.Valid, Slot(SnapshotManifest.AnchorSlot100).Status);
                        heldCopy.WaitCopied();
                        if (blockMeanwhile)
                        {
                            SeedAccount("at-101", 1m, stamp: 101);
                            SeedAccount("at-95-0", 500m, stamp: 101);
                            Globals.LastBlock = BlockAt(101);
                            _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(101));
                        }
                    }
                    Assert.True(await copy);
                    long at = 100;
                    if (blockMeanwhile)
                    {
                        Assert.Equal(SnapshotSlotStatus.Updating, Slot(SnapshotManifest.AnchorSlot100).Status);
                        var before = SlotRows(SnapshotManifest.AnchorSlot100);
                        using (var held = new HeldRoll("opened"))
                        {
                            Assert.True(StateSnapshotService.WorkDueAtThisBlock);
                            await StateSnapshotService.UpdateDueCycleAsync(101, "canon-101");
                            atBlock = LiveState();
                            Assert.Equal(0, RowsChanged(before, SlotRows(SnapshotManifest.AnchorSlot100))); // the block copied none
                            held.WaitReached();
                        }
                        at = 101;
                    }
                    await RollDone();
                    var slot = Slot(SnapshotManifest.AnchorSlot100);
                    Assert.Equal((SnapshotSlotStatus.Valid, at, $"canon-{at}"), (slot.Status, slot.Height, slot.BlockHash));
                    foreach (var coll in StateSnapshotService.SourceCollectionNames)
                        _live.GetCollection(coll).DeleteAll();
                    Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                    Assert.Equal(atBlock, LiveState());
                });
            }
            finally { (Globals.FinalityEnforceHeight, Globals.LastBlock) = (priorEnforce, priorTip); }
        }

        /// <summary>
        /// The first slot at start is copied with the block lock free: blocks go on meanwhile. The lock is taken only to choose the slot
        /// and to open the reads that finish it, and the slot holds the state at the block it was finished at, with that block's anchor.
        /// </summary>
        [Fact]
        public async Task Bootstrap_CopiesTheFirstSlotWithTheBlockLockFree_AndTheSlotHoldsItsBlocksState()
        {
            var priorTip = Globals.LastBlock;
            try
            {
                await WithBlockStore(async () =>
                {
                    for (var i = 0; i < 1_200; i++) SeedAccount("acct-" + i, i, stamp: 35);
                    Globals.LastBlock = BlockAt(40);
                    _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(40));
                    var gate = BlockValidatorService.ValidateBlockSemaphore;
                    Task bootstrap;
                    using (var heldCopy = new HeldCopy())
                    {
                        bootstrap = Task.Run(StateSnapshotService.BootstrapAsync);
                        heldCopy.WaitCopied();
                        Assert.Equal(1, gate.CurrentCount); // not held while it copies
                        Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(10)));
                        try
                        {
                            // A block meanwhile.
                            SeedAccount("acct-0", 1_000m, stamp: 41);
                            Globals.LastBlock = BlockAt(41);
                            _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(41));
                        }
                        finally { gate.Release(); }
                    }
                    await bootstrap.WaitAsync(TimeSpan.FromSeconds(30));
                    var atBlock = LiveState();
                    var slot = Assert.Single(StateSnapshotService.GetSlots().Where(x => x.Status == SnapshotSlotStatus.Valid));
                    Assert.Equal((41L, "canon-41"), (slot.Height, slot.BlockHash));
                    foreach (var coll in StateSnapshotService.SourceCollectionNames)
                        _live.GetCollection(coll).DeleteAll();
                    Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                    Assert.Equal(atBlock, LiveState());
                });
            }
            finally { Globals.LastBlock = priorTip; }
        }

        /// <summary>
        /// Blocks go on between the passes of a catch-up: one deletes a contract, deletes another and makes it again, and settles a reserve
        /// send, another changes more rows than one held read takes, so more passes follow. Every deletion and status record up to the
        /// block the slot is finished at reaches it: restored, the slot equals the live state at that block.
        /// </summary>
        [Fact]
        public async Task DeletionsAndStatusChangesBetweenCatchUpPasses_AllReachTheFinishedSlot()
        {
            var (prior, priorTip) = (StateSnapshotService.HeldReadRows, Globals.LastBlock);
            try
            {
                await Synced(async () =>
                {
                    StateWriteContext.SetHeight(35);
                    SmartContractStateTrei.SaveSmartContract(NewContract("sc:deleted"));
                    SmartContractStateTrei.SaveSmartContract(NewContract("sc:made-again"));
                    StateWriteContext.Clear();
                    WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("settles")));
                    await SlotsAt40To60();
                    StateSnapshotService.HeldReadRows = 100;
                    var slotId = StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
                    void At(long height) { Globals.LastBlock = BlockAt(height); _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(height)); }

                    for (var i = 0; i < 1_200; i++) SeedAccount("many-" + i, i, stamp: 65);
                    var pass = 0;
                    StateSnapshotService.RollStepForTests = step =>
                    {
                        if (step != "caught up a pass") return;
                        if (++pass == 1)
                        {
                            // Block 71, while the passes run.
                            StateWriteContext.SetHeight(71);
                            SmartContractStateTrei.DeleteSmartContract(NewContract("sc:deleted"));
                            SmartContractStateTrei.DeleteSmartContract(NewContract("sc:made-again"));
                            var again = NewContract("sc:made-again");
                            again.OwnerAddress = "new-owner";
                            SmartContractStateTrei.SaveSmartContract(again);
                            StateWriteContext.Clear();
                            Assert.True(StateData.UpdateTreiFromReserve(ReserveRows().Find(x => x.Hash == "settles").ToList(), BlockAt(71)).GetAwaiter().GetResult());
                            for (var i = 0; i < 300; i++) SeedAccount("at-71-" + i, i, stamp: 71); // more than one held read: another pass
                            At(71);
                        }
                        else if (pass == 2)
                        {
                            SeedAccount("at-72", 1m, stamp: 72);
                            At(72);
                        }
                    };
                    At(70);
                    await StateSnapshotService.UpdateDueCycleAsync(70, "canon-70");
                    Assert.False(await (Task<bool>)StateSnapshotService.RollCopy!);
                    StateSnapshotService.RollStepForTests = null;
                    Assert.True(pass >= 3, $"{pass} passes");
                    Assert.True(StateSnapshotService.FinishDueAtThisBlock);

                    At(73);
                    await StateSnapshotService.UpdateDueCycleAsync(73, "canon-73");
                    var atBlock = LiveState();
                    Assert.True(await (Task<bool>)StateSnapshotService.RollCopy!);
                    Assert.Equal((SnapshotSlotStatus.Valid, 73L), (Slot(slotId).Status, Slot(slotId).Height));
                    Assert.Equal(0, SlotCount(slotId, "scstate", "sc:deleted"));
                    Assert.Equal("Confirmed", SlotReserveStatus(slotId, "settles"));
                    foreach (var coll in StateSnapshotService.SourceCollectionNames)
                        _live.GetCollection(coll).DeleteAll();
                    Assert.True(StateSnapshotService.RestoreSlotToLive(slotId));
                    Assert.Equal(atBlock, LiveState());
                });
            }
            finally
            {
                (StateSnapshotService.HeldReadRows, Globals.LastBlock) = (prior, priorTip);
                StateSnapshotService.RollStepForTests = null;
                StateWriteContext.Clear();
            }
        }

        private sealed class ManifestById : IEqualityComparer<SnapshotManifest?>
        {
            public bool Equals(SnapshotManifest? x, SnapshotManifest? y) => x?.SlotId == y?.SlotId;
            public int GetHashCode(SnapshotManifest? obj) => obj?.SlotId ?? 0;
        }

        [Fact]
        public async Task AStopBeforeTheStoresClose_WaitsForARoll_WhichEndsItsReadsAndLeavesItsSlotUnusable()
        {
            await Synced(async () =>
            {
                await SlotsAt40To60();
                SeedAccount("alice", 9m, stamp: 65);
                var slotId = StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
                using (var held = new HeldRoll("astate"))
                {
                    await BlockAtCadence(70);
                    held.WaitReached();
                    var stop = Task.Run(StateSnapshotService.StopRebuild); // the first step of closing the stores
                    SpinWait.SpinUntil(() => StateSnapshotService.RollStopAskedForTests, TimeSpan.FromSeconds(30));
                    Assert.True(StateSnapshotService.RollStopAskedForTests);
                    Assert.False(stop.IsCompleted); // it waits for the roll
                    held.Release.Set();
                    await stop.WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.True(StateSnapshotService.RollCopy!.IsCompleted);
                }
                Assert.False(await (Task<bool>)StateSnapshotService.RollCopy!);
                Assert.Equal(SnapshotSlotStatus.Updating, Slot(slotId).Status);

                // No read of the roll's is left open on the store: its log moves.
                SeedAccount("alice", 10m, stamp: 75);
                Assert.True(StoreRoom.MoveLogIfIdle(StoreRoom.EngineAtExit(_live)));
            });
        }

        /// <summary>A checkpoint of a store a roll reads from (as the block path makes every 150 blocks) does not wait for that read.</summary>
        [Fact]
        public async Task ACheckpointOfAStoreARollReads_DoesNotWaitForIt_AndTheSlotHoldsTheBlocksVotes()
        {
            var walletPath = Path.Combine(Path.GetTempPath(), $"snap_wallet_{Guid.NewGuid():N}.db");
            var wallet = new LiteDatabase(new StoreRoom(new LiteEngine(new EngineSettings { Filename = walletPath })));
            var priorWallet = DbContext.DB_Wallet;
            DbContext.DB_Wallet = wallet;
            try
            {
                await Synced(async () =>
                {
                    await SlotsAt40To60();
                    TokenVotes().Insert(TokenVote("vote-at-65"));
                    var slotId = StateSnapshotService.GetSlots().Single(x => x.SlotId <= SnapshotManifest.SlotCount && x.Height == 40).SlotId;
                    using (var held = new HeldRoll("astate")) // before the votes are copied: the wallet store's read is held
                    {
                        await BlockAtCadence(70);
                        held.WaitReached();
                        TokenVotes().Insert(TokenVote("vote-at-75"));
                        var checkpoint = Task.Run(() => wallet.Checkpoint());
                        Assert.True(checkpoint.Wait(TimeSpan.FromSeconds(10)), "the checkpoint waited for the roll's read");
                    }
                    await RollDone();
                    Assert.Equal(SnapshotSlotStatus.Valid, Slot(slotId).Status);
                    Assert.Equal(51, _snap.GetCollection($"s{slotId}_tokenvote").Count());
                    Assert.True(StoreRoom.MoveLogIfIdle(StoreRoom.EngineAtExit(wallet))); // with the roll's read ended, the log moves
                });
            }
            finally
            {
                DbContext.DB_Wallet = priorWallet;
                try { StateSnapshotService.RollCopy?.Wait(TimeSpan.FromSeconds(30)); } catch { }
                wallet.Dispose();
                try { File.Delete(walletPath); } catch { }
            }
        }

        /// <summary>
        /// Ordinary blocks from 40 to 110, every cycle waited for: the fine slots end at 70, 80 and 90, and the hundred-block slot,
        /// copied whole from 100 in the background, is finished at 110, as when each cycle copied in the block. Each holds the
        /// state at its height.
        /// </summary>
        [Fact]
        public async Task OrdinaryBlocks_LeaveValidSlotsAtTheSameHeights_EachHoldingItsBlocksState()
        {
            await Synced(async () =>
            {
                var states = new Dictionary<long, Dictionary<string, List<string>>>();
                for (long height = 31; height <= 110; height++)
                {
                    SeedAccount("alice", height, stamp: height);
                    if (height % 7 == 0) TokenVotes().Insert(TokenVote("vote-" + height));
                    if (height % StateSnapshotService.SnapshotCadence != 0) continue;
                    await BlockAtCadence(height);
                    states[height] = LiveState();
                    await RollDone();
                    if (StateSnapshotService.RebuildCopy is { } copy) await copy.WaitAsync(TimeSpan.FromSeconds(30));
                }

                var valid = StateSnapshotService.GetSlots().Where(x => x.Status == SnapshotSlotStatus.Valid).ToList();
                Assert.Equal(new long[] { 70, 80, 90 }, valid.Where(x => x.SlotId <= SnapshotManifest.SlotCount).Select(x => x.Height).OrderBy(h => h));
                Assert.Equal(110, valid.Single(x => x.SlotId == SnapshotManifest.AnchorSlot100).Height);
                foreach (var slot in valid.OrderBy(x => x.Height))
                {
                    foreach (var coll in StateSnapshotService.SourceCollectionNames)
                        _live.GetCollection(coll).DeleteAll();
                    Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                    Assert.Equal(states[slot.Height], LiveState());
                }
            });
        }
    }
}
