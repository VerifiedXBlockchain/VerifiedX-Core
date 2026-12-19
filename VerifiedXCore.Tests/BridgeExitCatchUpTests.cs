using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The stretch of Base a caster reads again when it starts or becomes a caster (the last two hours, back to its oldest
    /// open burn, and back to the burns left out of a full list of open burns) is read by a catch-up reader beside the
    /// polls: the cursor stays at the head and hands on new burns meanwhile, however old the stretch is. The catch-up
    /// keeps its place in the scan state, so a restart goes on from there. The range of burns left out of a full list is
    /// read again while the node runs, and is cleared once no burn in it is open. Driven through the watch loop's own
    /// poll against providers on loopback.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeExitCatchUpTests : BaseProviderTestBase
    {
        private const string BtcDestination = "tb1qcatchupdestination00000000000000000000";
        private const string Burner = "0x00000000000000000000000000000000000000b1";

        private readonly bool _priorIsChainSynced = Globals.IsChainSynced;
        private readonly bool _priorIsResyncing = Globals.IsResyncing;
        private readonly bool _priorStopAllTimers = Globals.StopAllTimers;
        private readonly ConcurrentBag<Peers> _priorBlockCasters = Globals.BlockCasters;
        private readonly Func<string, bool, (bool Ok, BaseBridgeService.BurnEventInfo? Info, string Reason)>? _priorBurnEvents = BaseBridgeService.BurnEventsForTests;
        private readonly long _priorLeftOutReread = BaseBridgeExitWatchService.LeftOutRereadSeconds;
        private readonly List<string> _burns = new();

        public BridgeExitCatchUpTests()
        {
            Globals.IsBlockCaster = true;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            Globals.BlockCasters = new ConcurrentBag<Peers>(); // no peer is sent anything
            // A round started for a burn stops at its look-up and waits, without a network.
            BaseBridgeService.BurnEventsForTests = (_, _) => (false, null, $"{BaseBridgeService.NotYetOnBase}: test");
            BaseBridgeExitWatchService.ResetRetakesForTests();
        }

        public override void Dispose()
        {
            BaseBridgeExitWatchService.StopCatchUpForTests();
            foreach (var burn in _burns) Records.TryRemove(burn, out _);
            BaseBridgeExitWatchService.LeftOutRereadSeconds = _priorLeftOutReread;
            BaseBridgeExitWatchService.ResetRetakesForTests();
            BaseBridgeService.BurnEventsForTests = _priorBurnEvents;
            Globals.BlockCasters = _priorBlockCasters;
            Globals.StopAllTimers = _priorStopAllTimers;
            Globals.IsResyncing = _priorIsResyncing;
            Globals.IsChainSynced = _priorIsChainSynced;
            base.Dispose();
        }

        private static ConcurrentDictionary<string, ProcessedBurnRecord> Records =>
            (ConcurrentDictionary<string, ProcessedBurnRecord>)typeof(BurnExitConsensusService)
                .GetField("_processedBurns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        private static BridgeExitSyncState Cursor => BridgeExitSyncState.GetOrCreate();

        private string Burn()
        {
            var id = NewBurn();
            _burns.Add(id);
            return id;
        }

        private static bool Taken(string burn) => ProcessedBurnForTests(burn) != null;

        /// <summary>A restart: what the process held in memory is gone, the scan state is what was saved.</summary>
        private void Restart(params string[] burns)
        {
            BaseBridgeExitWatchService.CatchUpTask.Wait(TimeSpan.FromSeconds(30)); // the old process's reader is gone with it
            BaseBridgeExitWatchService.ResetRewindForTests();
            BaseBridgeExitWatchService.ResetSpanForTests();
            foreach (var burn in burns) Records.TryRemove(burn, out _);
        }

        /// <summary>A scan state at <paramref name="cursor"/> whose list of open burns is full of burns the chain has not redeemed.</summary>
        private BridgeExitSyncState FullList(long cursor)
        {
            var state = Cursor;
            state.LastScannedBlock = cursor;
            for (var i = 0; i < BaseBridgeExitWatchService.MaxOpenBurns; i++)
                state.OpenBurns.Add(new OpenBridgeBurn { BurnId = Burn(), BaseBlock = cursor - 100 });
            return state;
        }

        /// <summary>
        /// Makes every log read that starts at or below <paramref name="block"/> wait until <paramref name="release"/> is set:
        /// the catch-up's reads, which are all below the cursor, and not the cursor's.
        /// </summary>
        private static void HoldReadsFrom(IEnumerable<FakeBaseRpc> providers, long block, ManualResetEventSlim release)
        {
            foreach (var p in providers)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16) <= block)
                        release.Wait(TimeSpan.FromSeconds(60)); // longer than a read waits (BaseRpc.RpcTimeout)
                    return null;
                };
        }

        /// <summary>
        /// The list of open burns is full and a caster reads a real burn: it is handed on and left out of the list. While it
        /// is open, the range is read again and set again. Once the chain has redeemed it, the next read of the range clears
        /// it, with no restart, and the cursor never left the head.
        /// </summary>
        [Fact]
        public async Task ALeftOutRange_IsClearedOnceNoBurnInItIsOpen_WithoutARestart()
        {
            const long c = 3_000_000;
            var all = Providers(2);
            all.At(c + 10);
            BridgeExitSyncState.Save(FullList(c));
            await CatchUp(); // the start's stretch, read in the background
            Assert.Equal(c + 10, Cursor.LastScannedBlock);
            Assert.Null(Cursor.LeftOutFromBlock);

            BaseBridgeExitWatchService.LeftOutRereadSeconds = 0;
            var left = Burn();
            all.AddBurn(left, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c + 15);
            all.At(c + 20);
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.True(Taken(left));
            Assert.DoesNotContain(left, Cursor.OpenBurns.Select(b => b.BurnId));
            Assert.Equal((c + 15, c + 15), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));

            // Still open, and the list still full: read again in the background, and left out again.
            await CatchUp();
            Assert.Equal((c + 15, c + 15), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));
            Assert.Equal(c + 20, Cursor.LastScannedBlock);

            // The chain redeems it: the next read of the range finds no burn in it open, and the range is cleared.
            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(left, "VBTC_V2_BRIDGE_POOL_UNLOCK", "vfx-tx", 90));
            await CatchUp();
            Assert.Null(Cursor.LeftOutFromBlock);
            Assert.Null(Cursor.LeftOutToBlock);
            Assert.Null(Cursor.CatchUpFromBlock);
            Assert.Equal(c + 20, Cursor.LastScannedBlock);

            // So a restart reads back only its own stretch, not to the range.
            using var release = new ManualResetEventSlim(false);
            HoldReadsFrom(all, c + 20, release);
            Restart(left);
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.Equal(c + 20 - BaseBridgeExitWatchService.RestartRewindBlocks + 1, Cursor.CatchUpFromBlock);
            release.Set();
        }

        /// <summary>
        /// A caster restarts with a left-out burn far behind its cursor, further than its two-hour stretch. Its catch-up is
        /// held up (a slow backlog): the cursor stays at the head, and new burns are handed on poll after poll. Once the
        /// backlog is served, the catch-up finds the left-out burn and hands it on, and keeps it left out for the next
        /// restart while it is open and the list is full.
        /// </summary>
        [Fact]
        public async Task ARestartWithAnOldLeftOutRange_KeepsTheCursorAtTheHead_AndTheCatchUpStillFindsTheBurn()
        {
            const long c = 6_000_000;
            const long x = c - 100_000;
            Assert.True(x < c - BaseBridgeExitWatchService.RestartRewindBlocks);
            var all = Providers(2);
            var state = FullList(c);
            var leftOut = Burn();
            all.AddBurn(leftOut, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: x);
            BaseBridgeExitWatchService.NoteOpenBurn(state, leftOut, x, BurnExitType.BtcExit, 0.0003M, Burner, BtcDestination);
            Assert.Equal((x, x), (state.LeftOutFromBlock, state.LeftOutToBlock));
            BridgeExitSyncState.Save(state);
            var fresh = Burn();
            all.AddBurn(fresh, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c + 5);
            all.At(c + 10);

            using var release = new ManualResetEventSlim(false);
            HoldReadsFrom(all, c, release);
            Restart(leftOut);

            var poll = BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.Same(poll, await Task.WhenAny(poll, Task.Delay(10_000))); // not held by the backlog
            Assert.Equal(c + 10, Cursor.LastScannedBlock);
            Assert.True(Taken(fresh));
            Assert.False(Taken(leftOut));
            Assert.Equal((x, c), (Cursor.CatchUpFromBlock, Cursor.CatchUpToBlock));
            // The old range was handed to the catch-up; the new burn, left out of the full list too, starts a range of its own.
            Assert.Equal((c + 5, c + 5), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));

            // Base moves on while the backlog is held: new burns are still handed on.
            var fresher = Burn();
            all.AddBurn(fresher, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c + 15);
            all.At(c + 20);
            poll = BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.Same(poll, await Task.WhenAny(poll, Task.Delay(10_000)));
            Assert.True(Taken(fresher));
            Assert.Equal(c + 20, Cursor.LastScannedBlock);
            Assert.Equal(x, Cursor.CatchUpFromBlock);

            release.Set();
            await CatchUp();
            Assert.True(Taken(leftOut));
            Assert.Equal((x, c + 15), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock)); // all still open, the list still full
            Assert.Equal(c + 20, Cursor.LastScannedBlock);
        }

        /// <summary>
        /// A node with a left-out burn far behind its cursor stops being a caster and becomes one again. The cursor reads on
        /// at the head throughout, the burn it read meanwhile is handed on, and the left-out burn is found by the catch-up.
        /// </summary>
        [Fact]
        public async Task ACasterRoleRegained_WithAnOldLeftOutRange_KeepsTheCursorAtTheHead_AndTheCatchUpStillFindsTheBurn()
        {
            const long c = 7_000_000;
            const long x = c - 100_000;
            var all = Providers(2);
            all.At(c);
            BridgeExitSyncState.Save(FullList(c));
            await CatchUp(); // the start's stretch
            var leftOut = Burn();
            all.AddBurn(leftOut, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: x);
            var state = Cursor;
            BaseBridgeExitWatchService.NoteOpenBurn(state, leftOut, x, BurnExitType.BtcExit, 0.0003M, Burner, BtcDestination);
            BridgeExitSyncState.Save(state);

            // Not a caster for a while: the cursor reads on.
            Globals.IsBlockCaster = false;
            all.At(c + 10);
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.Equal(c + 10, Cursor.LastScannedBlock);

            // A caster again, with the backlog held up.
            using var release = new ManualResetEventSlim(false);
            HoldReadsFrom(all, c + 10, release);
            Globals.IsBlockCaster = true;
            var fresh = Burn();
            all.AddBurn(fresh, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c + 15);
            all.At(c + 20);
            var poll = BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.Same(poll, await Task.WhenAny(poll, Task.Delay(10_000)));
            Assert.Equal(c + 20, Cursor.LastScannedBlock);
            Assert.True(Taken(fresh));
            Assert.Equal(x, Cursor.CatchUpFromBlock);

            release.Set();
            await CatchUp();
            Assert.True(Taken(leftOut));
            Assert.Equal(c + 20, Cursor.LastScannedBlock);
        }

        /// <summary>
        /// A restart in the middle of a catch-up goes on from the block the catch-up got to, kept with the cursor: a burn
        /// still ahead of it is found, the blocks it had read are not read again, and the cursor stays at the head.
        /// </summary>
        [Fact]
        public async Task ARestartMidCatchUp_GoesOnFromWhereItGotTo()
        {
            const long c = 8_000_000;
            const long reachedAt = c - 100_000;
            var all = Providers(2);
            all.At(c + 10);
            var state = Cursor;
            state.LastScannedBlock = c;
            state.CatchUpFromBlock = reachedAt;
            state.CatchUpToBlock = c;
            BridgeExitSyncState.Save(state);
            var ahead = Burn();
            all.AddBurn(ahead, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: reachedAt + 10_000);
            var behind = Burn();
            all.AddBurn(behind, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: reachedAt - 10_000);
            var lowest = long.MaxValue;
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs")
                    {
                        var from = Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16);
                        long seen;
                        do seen = Interlocked.Read(ref lowest); while (from < seen && Interlocked.CompareExchange(ref lowest, from, seen) != seen);
                    }
                    return null;
                };

            Restart();
            await CatchUp();
            Assert.True(Taken(ahead));
            Assert.False(Taken(behind));
            Assert.Equal(reachedAt, Interlocked.Read(ref lowest));
            Assert.Equal(c + 10, Cursor.LastScannedBlock);
            Assert.Null(Cursor.CatchUpFromBlock);
        }

        /// <summary>
        /// A burn left out of the full list stays open. Each read of its range sets the range again, and the wait before the
        /// next read doubles (one second, two, four here), however often the watch polls in between: the range is not read
        /// again at the first wait every time.
        /// </summary>
        [Fact]
        public async Task TheWaitBeforeALeftOutRangeIsReadAgain_DoublesWhileABurnInItStaysOpen()
        {
            const long c = 14_000_000;
            var all = Providers(2);
            all.At(c + 10);
            BridgeExitSyncState.Save(FullList(c));
            await CatchUp(); // the start's stretch
            BaseBridgeExitWatchService.LeftOutRereadSeconds = 1;
            var left = Burn();
            all.AddBurn(left, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c + 15);
            all.At(c + 20);
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.Equal((c + 15, c + 15), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));

            // From here every read of block c + 15 is a read of the range again: the cursor is past it. Each takes a while,
            // so the watch polls while one is under way.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var reads = new List<double>();
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16) <= c + 15
                        && c + 15 <= Convert.ToInt64(args[0]!["toBlock"]!.ToString(), 16))
                    {
                        lock (reads) if (reads.Count == 0 || clock.Elapsed.TotalSeconds - reads[^1] > 0.5) reads.Add(clock.Elapsed.TotalSeconds);
                        Thread.Sleep(400);
                    }
                    return null;
                };
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
                await Task.Delay(100);
            }
            await BaseBridgeExitWatchService.CatchUpTask;

            lock (reads)
            {
                Assert.Equal(3, reads.Count); // after waits of 1, 2 and 4 s; the next waits 8 s
                Assert.InRange(reads[1] - reads[0], 1.2, 3.5);
                Assert.InRange(reads[2] - reads[1], 3.2, 5.5);
            }
            Assert.Equal((c + 15, c + 15), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));
            Assert.Equal(c + 20, Cursor.LastScannedBlock);
        }

        /// <summary>
        /// A restart keeps an old left-out burn whose block the providers never serve. The restart's own stretch, newer, is
        /// read first: a burn in it is handed on within a few polls, while the old block still fails. The catch-up reads the
        /// old block narrower and narrower, and once it fails on its own as often as the cursor passes one over, passes it to
        /// the blocks read again on their own and finishes.
        /// </summary>
        [Fact]
        public async Task AnOldBlockTheProvidersCannotServe_DoesNotHoldUpTheRestartStretch_AndIsPassedToTheBlocksReadAgain()
        {
            const long c = 12_000_000;
            const long x = c - 100_000;
            var all = Providers(2);
            var state = FullList(c);
            var stuck = Burn();
            all.AddBurn(stuck, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: x);
            BaseBridgeExitWatchService.NoteOpenBurn(state, stuck, x, BurnExitType.BtcExit, 0.0003M, Burner, BtcDestination);
            BridgeExitSyncState.Save(state);
            var recent = Burn();
            all.AddBurn(recent, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c - 1_000);
            all.At(c);
            var narrowest = long.MaxValue;
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method != "eth_getLogs") return null;
                    var from = Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16);
                    var to = Convert.ToInt64(args[0]!["toBlock"]!.ToString(), 16);
                    if (from > x || x > to) return null;
                    lock (all) narrowest = Math.Min(narrowest, to - from + 1);
                    throw new InvalidOperationException("the provider cannot answer this query");
                };
            Restart(stuck, recent);

            for (var i = 0; i < 3 && !Taken(recent); i++)
            {
                await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
                await BaseBridgeExitWatchService.CatchUpTask;
            }
            Assert.True(Taken(recent));
            Assert.Equal(x, Cursor.CatchUpFromBlock);

            await CatchUp(maxPolls: 120);
            lock (all) Assert.Equal(1, narrowest);
            Assert.Contains(x, Cursor.UnreadBlocks);
            Assert.False(Taken(stuck));
            Assert.Equal(c, Cursor.LastScannedBlock);
        }

        /// <summary>
        /// While the cursor is behind Base, the catch-up reader does not read: the cursor reads first. Once the cursor is at
        /// the head, the reader reads its range.
        /// </summary>
        [Fact]
        public async Task TheCatchUpReader_StandsAsideWhileTheCursorIsBehindBase()
        {
            const long c = 13_000_000;
            var all = Providers(2);
            all.At(c + 20_000);
            var state = Cursor;
            state.LastScannedBlock = c;
            state.CatchUpFromBlock = c - 20_000;
            state.CatchUpToBlock = c;
            BridgeExitSyncState.Save(state);
            var catchUpReads = 0;
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16) <= c)
                        Interlocked.Increment(ref catchUpReads);
                    return null;
                };

            for (var i = 0; i < 3; i++)
            {
                await BaseBridgeExitWatchService.PollOnce(); // one range a poll: still behind
                await BaseBridgeExitWatchService.CatchUpTask;
            }
            Assert.True(Cursor.LastScannedBlock < c + 20_000);
            Assert.Equal(0, Volatile.Read(ref catchUpReads));
            Assert.NotNull(Cursor.CatchUpFromBlock);

            await CatchUp();
            Assert.Equal(c + 20_000, Cursor.LastScannedBlock);
            Assert.True(Volatile.Read(ref catchUpReads) > 0);
        }
    }
}
