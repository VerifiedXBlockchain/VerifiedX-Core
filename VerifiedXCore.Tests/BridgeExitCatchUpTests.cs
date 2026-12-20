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
using Newtonsoft.Json.Linq;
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
        private readonly Func<long> _priorLeftOutClock = BaseBridgeExitWatchService.LeftOutClock;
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
            BaseBridgeExitWatchService.LeftOutClock = _priorLeftOutClock;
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
        /// is open, the range is read again and set again, and so it is while the chain's redemption of it is not final.
        /// Once that is final, the next read of the range clears it, with no restart, and the cursor never left the head.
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

            // The chain redeems it, in a block not final yet: the range is read again and still holds it.
            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(left, "VBTC_V2_BRIDGE_POOL_UNLOCK", "vfx-tx", 90));
            await CatchUp();
            Assert.Equal((c + 15, c + 15), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));

            // Its redemption final: the next read of the range finds no burn in it open, and the range is cleared.
            PassTheRedemptionWatchOf(left);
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
        /// The catch-up reader runs beside the polls, which do not wait for it. Closing the stores is not held while it waits
        /// on Base (that is outside DbBackgroundWork); what it read is kept inside it, so nothing is kept onto closed stores,
        /// and once they are open again the range is read and its burn handed on.
        /// </summary>
        [Fact]
        public async Task ClosingTheStores_IsNotHeldByACatchUpWaitingOnBase_AndItKeepsNothingUntilTheyReopen()
        {
            const long c = 9_500_000;
            var all = Providers(2);
            all.At(c + 10);
            var state = Cursor;
            state.LastScannedBlock = c;
            state.CatchUpFromBlock = c - 50;
            state.CatchUpToBlock = c - 1;
            BridgeExitSyncState.Save(state);
            var old = Burn();
            all.AddBurn(old, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c - 20);
            using var reading = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16) <= c - 1)
                    {
                        reading.Set();
                        release.Wait(TimeSpan.FromSeconds(30));
                    }
                    return null;
                };
            (long?, long?) range = default;
            try
            {
                await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();   // the poll starts the catch-up reader
                Assert.True(reading.Wait(TimeSpan.FromSeconds(30)));        // it is waiting on Base
                range = (Cursor.CatchUpFromBlock, Cursor.CatchUpToBlock);
                var close = Task.Run(VerifiedXCore.Data.DbContext.CloseDB);
                Assert.True(close.Wait(TimeSpan.FromSeconds(10)));          // not held by Base
                release.Set();
                await BaseBridgeExitWatchService.CatchUpTask;
                Assert.Equal(0, VerifiedXCore.Data.DbBackgroundWork.InsideForTests);
            }
            finally
            {
                release.Set();
                VerifiedXCore.Data.DbContext.Initialize();                  // open again
            }
            Assert.False(Taken(old));                                        // nothing kept while they were closed
            Assert.Equal(range, (Cursor.CatchUpFromBlock, Cursor.CatchUpToBlock));             // nor moved

            foreach (var p in all) p.On = null;
            await CatchUp();
            Assert.True(Taken(old));
            Assert.Null(Cursor.CatchUpFromBlock);
        }

        /// <summary>
        /// A restart after the catch-up had read its range down from the cursor to a place far below it. The restart's own
        /// stretch is read first, as a range of its own, and then the older range goes on from the place it got to: the
        /// blocks between that place and the restart's stretch, read before the restart, are not read again.
        /// </summary>
        [Fact]
        public async Task ARestartMidCatchUp_ReadsItsOwnStretch_ThenGoesOnFromWhereTheCatchUpGotTo()
        {
            const long c = 8_000_000;
            const long reachedAt = c - 150_000; // read down to here, from the cursor
            var all = Providers(2);
            all.At(c + 10);
            var state = Cursor;
            state.LastScannedBlock = c;
            state.CatchUpFromBlock = c - 200_000;
            state.CatchUpToBlock = reachedAt;
            BridgeExitSyncState.Save(state);
            var inStretch = Burn();
            all.AddBurn(inStretch, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c - 1_000);
            var alreadyRead = Burn();
            all.AddBurn(alreadyRead, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c - 100_000);
            var stillAhead = Burn();
            all.AddBurn(stillAhead, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c - 170_000);
            var ranges = new List<(long From, long To)>();
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method != "eth_getLogs") return null;
                    var from = Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16);
                    var to = Convert.ToInt64(args[0]!["toBlock"]!.ToString(), 16);
                    if (from <= c) lock (ranges) ranges.Add((from, to));
                    return null;
                };

            Restart();
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            // The restart's stretch is a range of its own above the older range, which keeps its place.
            var stretchFrom = c - BaseBridgeExitWatchService.RestartRewindBlocks + 1;
            await CatchUp();

            Assert.True(Taken(inStretch));
            Assert.True(Taken(stillAhead));
            Assert.False(Taken(alreadyRead));
            lock (ranges)
            {
                Assert.Equal(c, ranges[0].To);                                                   // the stretch first, newest first
                Assert.DoesNotContain(ranges, r => r.To > reachedAt && r.From < stretchFrom);     // nothing between read again
                Assert.Equal(c - 200_000, ranges.Min(r => r.From));
                var firstOlder = ranges.FindIndex(r => r.To <= reachedAt);
                Assert.True(firstOlder > 0 && ranges[firstOlder].To == reachedAt);               // then from its place
                Assert.All(ranges.Take(firstOlder), r => Assert.True(r.From >= stretchFrom));
            }
            Assert.Equal(c + 10, Cursor.LastScannedBlock);
            Assert.Null(Cursor.CatchUpRecentFromBlock);
        }

        /// <summary>
        /// A burn left out of the full list stays open. Each read of its range sets the range again, and the wait before the
        /// next read doubles from ten minutes up to four hours, however often the watch polls while a read is under way. The
        /// range reading clear (once the burn's redemption is final) starts the wait over. Counted on the watch's clock, set by the test.
        /// </summary>
        [Fact]
        public async Task TheWaitBeforeALeftOutRangeIsReadAgain_DoublesToFourHours_AndStartsOverOnceTheRangeIsClear()
        {
            const long c = 14_000_000;
            var now = 1_000_000L;
            BaseBridgeExitWatchService.LeftOutClock = () => Interlocked.Read(ref now);
            var all = Providers(2);
            all.At(c + 10);
            BridgeExitSyncState.Save(FullList(c));
            await CatchUp(); // the start's stretch; the wait counts from its end
            var left = Burn();
            all.AddBurn(left, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c + 15);
            all.At(c + 20);
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.Equal((c + 15, c + 15), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));

            // From here every read of block c + 15 is a read of the range again: the cursor is past it. Each takes a while,
            // and the watch polls again while it is under way.
            var reads = 0;
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16) <= c + 15
                        && c + 15 <= Convert.ToInt64(args[0]!["toBlock"]!.ToString(), 16))
                    {
                        Interlocked.Increment(ref reads);
                        Thread.Sleep(200);
                    }
                    return null;
                };
            async Task<int> ReadsAt(long at)
            {
                Interlocked.Exchange(ref now, at);
                var before = Volatile.Read(ref reads);
                await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
                await BaseBridgeExitWatchService.PollOnce(); // a poll while the read is under way
                await BaseBridgeExitWatchService.CatchUpTask;
                await BaseBridgeExitWatchService.PollOnce();
                await BaseBridgeExitWatchService.CatchUpTask;
                return Volatile.Read(ref reads) > before ? 1 : 0;
            }
            var last = now;
            async Task WaitsFor(long wait)
            {
                Assert.Equal(0, await ReadsAt(last + wait - 1));
                Assert.Equal(1, await ReadsAt(last + wait));
                last += wait;
            }

            foreach (var wait in new long[] { 600, 1_200, 2_400, 4_800, 9_600, 14_400, 14_400 })
                await WaitsFor(wait);
            Assert.Equal((c + 15, c + 15), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));

            // Paid, in a block not final yet: the range is read again after the same wait, and still holds it.
            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(left, "VBTC_V2_BRIDGE_POOL_UNLOCK", "vfx-tx", 90));
            await WaitsFor(14_400);
            Assert.Equal((c + 15, c + 15), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));

            // The payment final: the next read clears the range, and the wait starts over for a burn left out after.
            PassTheRedemptionWatchOf(left);
            await WaitsFor(14_400);
            Assert.Null(Cursor.LeftOutFromBlock);
            var third = Burn();
            all.AddBurn(third, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c + 35);
            all.At(c + 40);
            foreach (var p in all) p.On = null;
            var thirdReads = 0;
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16) <= c + 35
                        && c + 35 <= Convert.ToInt64(args[0]!["toBlock"]!.ToString(), 16))
                        Interlocked.Increment(ref thirdReads);
                    return null;
                };
            Interlocked.Exchange(ref now, last);
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync(); // the cursor reads it, and leaves it out
            Assert.Equal((c + 35, c + 35), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));
            var byCursor = Volatile.Read(ref thirdReads);
            Interlocked.Exchange(ref now, last + 600);
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            await BaseBridgeExitWatchService.CatchUpTask;
            Assert.True(Volatile.Read(ref thirdReads) > byCursor); // read again after the first wait, not a doubled one
            Assert.Equal(c + 40, Cursor.LastScannedBlock);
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
        /// While the cursor is behind Base, the catch-up reader does not read: the cursor reads first. That holds when the
        /// cursor's own recent range keeps failing, which leaves it behind without the poll reading on, and when it is
        /// many ranges behind. Once the cursor is at the head, the reader reads its range.
        /// </summary>
        [Fact]
        public async Task TheCatchUpReader_StandsAsideWhileTheCursorIsBehindBase()
        {
            const long c = 13_000_000;
            var all = Providers(2);
            all.At(c);
            var state = Cursor;
            state.LastScannedBlock = c - 10;
            BridgeExitSyncState.Save(state);
            await CatchUp(); // the start: the cursor reads a range at the head, the reader its stretch
            state = Cursor;
            state.CatchUpFromBlock = c - 20_000;
            state.CatchUpToBlock = c;
            BridgeExitSyncState.Save(state);
            all.At(c + 10);
            var catchUpReads = 0;
            var recentFails = true;
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method != "eth_getLogs") return null;
                    var from = Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16);
                    if (from <= c) Interlocked.Increment(ref catchUpReads);
                    else if (Volatile.Read(ref recentFails) && ((JObject)args[0]!)["topics"] != null)
                        throw new InvalidOperationException("the provider cannot answer this query");
                    return null;
                };

            // The cursor's recent range fails, poll after poll.
            for (var i = 0; i < 4; i++)
            {
                await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
                await BaseBridgeExitWatchService.CatchUpTask;
            }
            Assert.Equal(c, Cursor.LastScannedBlock);
            Assert.Equal(0, Volatile.Read(ref catchUpReads));

            // Served again, but Base has moved on by many ranges: one range a poll, still behind.
            Volatile.Write(ref recentFails, false);
            all.At(c + 20_000);
            for (var i = 0; i < 3; i++)
            {
                await BaseBridgeExitWatchService.PollOnce();
                await BaseBridgeExitWatchService.CatchUpTask;
            }
            Assert.True(Cursor.LastScannedBlock < c + 20_000);
            Assert.Equal(0, Volatile.Read(ref catchUpReads));
            Assert.NotNull(Cursor.CatchUpFromBlock);

            await CatchUp();
            Assert.Equal(c + 20_000, Cursor.LastScannedBlock);
            Assert.True(Volatile.Read(ref catchUpReads) > 0);
        }

        /// <summary>
        /// The list of open burns stays full and a new burn is left out every ten minutes. Each new one is read again on its
        /// own after ten minutes, the part of the range newer than the last hand-over; the whole range, back to the oldest
        /// burn still open, is read again only as the doubling wait allows (after 10, 20, 40 and 80 minutes here).
        /// </summary>
        [Fact]
        public async Task BurnsLeftOutEveryTenMinutes_AreReadAgainOnTheirOwn_AndTheWholeRangeKeepsItsDoubledWait()
        {
            const long c = 15_000_000;
            const long oldest = c + 15;
            var now = 1_000_000L;
            BaseBridgeExitWatchService.LeftOutClock = () => Interlocked.Read(ref now);
            var all = Providers(2);
            all.At(c + 10);
            BridgeExitSyncState.Save(FullList(c));
            await CatchUp(); // the start's stretch; the wait counts from its end
            all.AddBurn(Burn(), Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: oldest);
            all.At(c + 20);
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.Equal((oldest, oldest), (Cursor.LeftOutFromBlock, Cursor.LeftOutToBlock));

            // Reads below the cursor are the catch-up's: the cursor's start just past the block it was at.
            var catchUpFrom = new List<long>();
            var cursorAt = c + 20L;
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method != "eth_getLogs") return null;
                    var from = Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16);
                    if (from <= Interlocked.Read(ref cursorAt)) lock (catchUpFrom) catchUpFrom.Add(from);
                    return null;
                };

            var whole = new List<int>();
            for (var k = 1; k <= 15; k++)
            {
                Interlocked.Exchange(ref now, 1_000_000L + 600L * k);
                all.AddBurn(Burn(), Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: oldest + 10L * k);
                all.At(c + 20 + 10L * k);
                lock (catchUpFrom) catchUpFrom.Clear();
                await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync(); // reads the new burn, which is left out
                Interlocked.Exchange(ref cursorAt, c + 20 + 10L * k);
                await BaseBridgeExitWatchService.PollOnce();
                await BaseBridgeExitWatchService.CatchUpTask;
                await BaseBridgeExitWatchService.PollOnce();
                await BaseBridgeExitWatchService.CatchUpTask;
                lock (catchUpFrom)
                {
                    Assert.NotEmpty(catchUpFrom); // something is read again every ten minutes
                    if (catchUpFrom.Contains(oldest)) whole.Add(k);
                    else Assert.All(catchUpFrom, f => Assert.True(f > oldest + 10L * (k - 2), $"at {k}: a read from {f}"));
                }
            }
            Assert.Equal(new[] { 1, 3, 7, 15 }, whole);
            Assert.Equal(oldest, Cursor.LeftOutFromBlock);
        }

        /// <summary>
        /// The node begins handling burns again while the catch-up is part-way down a range of its own stretch above an
        /// older range. The new stretch joins that range by its newest block, so the range is read again from the cursor
        /// down; the older range keeps its place and is read after it, and the blocks between are not read.
        /// </summary>
        [Fact]
        public async Task ASecondStretch_WhileTheNewerRangeIsPartRead_JoinsItByItsTop_AndTheOlderRangeKeepsItsPlace()
        {
            const long c = 16_000_000;
            const long olderTop = c - 150_000;
            var all = Providers(2);
            all.At(c + 10);
            var state = Cursor;
            state.LastScannedBlock = c;
            state.CatchUpFromBlock = c - 200_000;
            state.CatchUpToBlock = olderTop;
            state.CatchUpRecentFromBlock = c - 35_000;
            state.CatchUpRecentToBlock = c - 10_000; // read down to here from the cursor
            BridgeExitSyncState.Save(state);
            var ranges = new List<(long From, long To)>();
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method != "eth_getLogs") return null;
                    var from = Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16);
                    var to = Convert.ToInt64(args[0]!["toBlock"]!.ToString(), 16);
                    if (from <= c) lock (ranges) ranges.Add((from, to));
                    return null;
                };

            Restart();
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            await CatchUp();

            var stretchFrom = c - BaseBridgeExitWatchService.RestartRewindBlocks + 1;
            lock (ranges)
            {
                Assert.Equal(c, ranges[0].To);
                Assert.Equal(stretchFrom, ranges.Where(r => r.From > olderTop).Min(r => r.From)); // joined: from the cursor down to its oldest block
                Assert.DoesNotContain(ranges, r => r.To > olderTop && r.From < stretchFrom);
                Assert.Equal(c - 200_000, ranges.Min(r => r.From));
            }
            Assert.Null(Cursor.CatchUpFromBlock);
            Assert.Null(Cursor.CatchUpRecentFromBlock);
        }

        /// <summary>
        /// The node stops and starts handling burns while the catch-up's last read of an older range is under way. Starting
        /// again adds its stretch as a newer range; the read then finishes the older range, the newer one becomes what is
        /// left, and it is read: the burns of both are taken.
        /// </summary>
        [Fact]
        public async Task AHandlingFlip_DuringTheLastReadOfTheOlderRange_LeavesTheNewStretchToRead()
        {
            const long c = 17_000_000;
            var all = Providers(2);
            all.At(c);
            var state = Cursor;
            state.LastScannedBlock = c - 10;
            BridgeExitSyncState.Save(state);
            await CatchUp(); // started and caught up
            var older = Burn();
            all.AddBurn(older, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c - 48_000);
            var inStretch = Burn();
            all.AddBurn(inStretch, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c - 2_000);
            state = Cursor;
            state.CatchUpFromBlock = c - 50_000;
            state.CatchUpToBlock = c - 46_001; // one read of 4,000 blocks
            BridgeExitSyncState.Save(state);
            using var reading = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && Convert.ToInt64(args[0]!["toBlock"]!.ToString(), 16) == c - 46_001)
                    {
                        reading.Set();
                        release.Wait(TimeSpan.FromSeconds(60));
                    }
                    return null;
                };

            await BaseBridgeExitWatchService.PollOnce(); // starts the reader on the older range
            Assert.True(reading.Wait(TimeSpan.FromSeconds(15)), "the catch-up did not reach the older range");
            Globals.IsBlockCaster = false;
            await BaseBridgeExitWatchService.PollOnce();
            Globals.IsBlockCaster = true;
            await BaseBridgeExitWatchService.PollOnce();
            Assert.Equal((c - BaseBridgeExitWatchService.RestartRewindBlocks + 1, c), (Cursor.CatchUpRecentFromBlock, Cursor.CatchUpRecentToBlock));
            release.Set();
            await BaseBridgeExitWatchService.CatchUpTask;
            await CatchUp();

            Assert.True(Taken(older));
            Assert.True(Taken(inStretch));
            Assert.Null(Cursor.CatchUpFromBlock);
            Assert.Null(Cursor.CatchUpRecentFromBlock);
        }

        /// <summary>
        /// A catch-up that reads many ranges, here the start's two-hour stretch with a burn in it, logs one line as it
        /// starts (its blocks and how far behind the head) and one as it finishes (its blocks, how long, the burns found).
        /// </summary>
        [Fact]
        public async Task ACatchUp_LogsOneLineAsItStarts_AndOneAsItFinishes()
        {
            const long c = 18_000_000;
            var lines = new List<string>();
            BaseBridgeExitWatchService.CatchUpLoggedForTests = line => { lock (lines) lines.Add(line); };
            try
            {
                var all = Providers(2);
                all.At(c);
                var state = Cursor;
                state.LastScannedBlock = c;
                BridgeExitSyncState.Save(state);
                var burn = Burn();
                all.AddBurn(burn, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: c - 20_000);
                var reads = 0;
                foreach (var p in all)
                    p.On = (method, args) =>
                    {
                        if (method == "eth_getLogs" && Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16) <= c) Interlocked.Increment(ref reads);
                        return null;
                    };

                await CatchUp();

                Assert.True(Taken(burn));
                Assert.True(Volatile.Read(ref reads) > 2 * 2 * 2); // several ranges, two kinds, two providers
                var from = c - BaseBridgeExitWatchService.RestartRewindBlocks + 1;
                lock (lines)
                {
                    var started = Assert.Single(lines, l => l.Contains("Catch-up started"));
                    Assert.Contains($"blocks {from} to {c} again", started);
                    Assert.Contains($"{BaseBridgeExitWatchService.RestartRewindBlocks - 1:N0} blocks behind the head", started);
                    var finished = Assert.Single(lines, l => l.Contains("Catch-up finished"));
                    Assert.Contains($"blocks {from} to {c} read again in", finished);
                    Assert.Contains("1 burn(s) handed on", finished);
                    Assert.Equal(2, lines.Count);
                }
            }
            finally { BaseBridgeExitWatchService.CatchUpLoggedForTests = null; }
        }

        /// <summary>
        /// A burn one provider serves in a block the two others keep failing is handed on from the reads that do not pass
        /// the range, and the block is passed to the blocks read again on their own, so no read of it passes: the line as
        /// the catch-up finishes still counts the burn.
        /// </summary>
        [Fact]
        public async Task ACatchUp_CountsABurnHandedOnFromAReadThatDidNotPassTheRange()
        {
            const long c = 19_000_000;
            const long b = c - 20_000;
            var lines = new List<string>();
            BaseBridgeExitWatchService.CatchUpLoggedForTests = line => { lock (lines) lines.Add(line); };
            try
            {
                var all = Providers(3);
                all.At(c);
                var state = Cursor;
                state.LastScannedBlock = c;
                BridgeExitSyncState.Save(state);
                var burn = Burn();
                all.AddBurn(burn, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: b);
                foreach (var failing in all.Skip(1))
                    failing.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && ((JObject)args[0]!)["topics"] != null
                        && Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16) <= b && b <= Convert.ToInt64(args[0]!["toBlock"]!.ToString(), 16))
                        throw new InvalidOperationException("the provider cannot answer this query");
                    return null;
                };

                for (var i = 0; i < 200 && (i == 0 || Cursor.CatchUpFromBlock != null); i++)
                {
                    await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
                    await BaseBridgeExitWatchService.CatchUpTask;
                }
                Assert.True(Taken(burn));
                Assert.Null(Cursor.CatchUpFromBlock);
                Assert.Contains(b, Cursor.UnreadBlocks);
                lock (lines)
                {
                    var finished = Assert.Single(lines, l => l.Contains("Catch-up finished"));
                    Assert.Contains("1 burn(s) handed on", finished);
                    Assert.Single(lines, l => l.Contains("Catch-up started"));
                }
            }
            finally { BaseBridgeExitWatchService.CatchUpLoggedForTests = null; }
        }
    }
}
