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
    /// The burn watch's scan state (its cursor and the open burns a restart reads Base again for) is one database document.
    /// It keeps only fields as long as an address can be, so burns with very long destinations cannot push it past the
    /// database's document limit; a burn left out because the list of open burns is full is still read again after a
    /// restart; and polls run one at a time, so a poll asked for by hand and the scheduled one do not save over each
    /// other. Driven through the watch's own poll against providers on loopback.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeExitScanStateTests : BaseProviderTestBase
    {
        private const string BtcDestination = "tb1qscanstatedestination000000000000000000";

        private readonly bool _priorIsChainSynced = Globals.IsChainSynced;
        private readonly bool _priorIsResyncing = Globals.IsResyncing;
        private readonly bool _priorStopAllTimers = Globals.StopAllTimers;
        private readonly ConcurrentBag<Peers> _priorBlockCasters = Globals.BlockCasters;
        private readonly Func<string, bool, (bool Ok, BaseBridgeService.BurnEventInfo? Info, string Reason)>? _priorBurnEvents = BaseBridgeService.BurnEventsForTests;
        private readonly List<string> _burns = new();

        public BridgeExitScanStateTests()
        {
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
            foreach (var burn in _burns) Records.TryRemove(burn, out _);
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

        /// <summary>Polls at least once, and until the cursor reaches <paramref name="block"/>; returns the burns taken.</summary>
        private static async Task<int> PollUntil(long block, int maxPolls)
        {
            var taken = 0;
            for (var i = 0; i < maxPolls && (i == 0 || Cursor.LastScannedBlock < block); i++)
                taken += (await BaseBridgeExitWatchService.PollOnce()).Processed;
            Assert.Equal(block, Cursor.LastScannedBlock);
            return taken;
        }

        // ── The size of what is kept ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// 135 Bitcoin-exit burns with 129,028-character destinations, about 17 MB of destinations together, past the
        /// database's limit for one document. They are spread over Base blocks so that each read span's answer stays
        /// within what a provider's answer may hold (<see cref="BaseRpc.MaxAnswerBytes"/>): the watch reads every one of
        /// them, and kept with their destinations they would fill the document past its limit over a few polls. They are
        /// kept with the digest that stands for each (BaseBridgeService.BoundedDestination), and refunded: the caster reads past them, saves
        /// its cursor each poll, and keeps reading, and each can be handed back after a restart. A burn kept earlier with an
        /// over-long destination is dropped from the list.
        /// </summary>
        [Fact]
        public async Task BurnsWithOverLongDestinations_AreKeptByTheirDigest_AndTheWatchSavesItsCursorAndReadsOn()
        {
            const long b = 1_000_000;
            const int count = 135;
            const long apart = 400; // ten to a 4,000-block read span
            const long last = b + (count - 1) * apart;
            Globals.IsBlockCaster = true;
            var all = Providers(2);
            all.At(last + 10);
            var state = Cursor;
            state.LastScannedBlock = b - 10;
            state.OpenBurns.Add(new OpenBridgeBurn
            {
                BurnId = Burn(), BaseBlock = b - 100, ExitType = BurnExitType.BtcExit, Amount = 0.0003M,
                Burner = "0x00000000000000000000000000000000000000b1", Destination = new string('d', MaxAlertFieldLength + 1),
            });
            BridgeExitSyncState.Save(state);

            var longDestination = "tb1q" + new string('q', 129_024);
            // Each log carries its destination hex-encoded: a span's answer (at most eleven of them) fits what a provider
            // may answer, and all of them kept would not fit in one document.
            Assert.True(11L * (2 * longDestination.Length + 2_000) < BaseRpc.MaxAnswerBytes);
            Assert.True((long)count * longDestination.Length > 16_683_050);
            for (var i = 0; i < count; i++)
                all.AddBurn(Burn(), Contract, vfxExit: false, 30_000, longDestination, blockNumber: b + i * apart);

            // A caster that has just started reads the restart's stretch first, then the ranges with the burns.
            var taken = await PollUntil(last + 10, maxPolls: 40);

            Assert.Equal(count, taken);
            Assert.Equal(count, Cursor.OpenBurns.Count);
            // Kept with the digest that stands for the destination (BaseBridgeService.BoundedDestination), not the text itself.
            Assert.All(Cursor.OpenBurns, k => Assert.True(k.Destination == BaseBridgeService.BoundedDestination(longDestination) && k.CanBeRetaken));
            Assert.Equal(all[0].HashAt(last + 10), Cursor.LastScannedBlockHash);

            // The watch reads on, and a burn with a real address is read and kept for a restart.
            var real = Burn();
            all.AddBurn(real, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: last + 15);
            all.At(last + 20);
            Assert.Equal(1, await PollUntil(last + 20, maxPolls: 3));
            var kept = Assert.Single(Cursor.OpenBurns, k => k.BurnId == real);
            Assert.Equal((real, last + 15, BtcDestination), (kept.BurnId, kept.BaseBlock, kept.Destination));
            Assert.True(kept.CanBeRetaken);
        }

        [Fact]
        public void AFieldAsLongAsAnAlertTakes_IsKept_ALongerDestinationIsKeptWithoutIt_AndALongerBurnerIsNot()
        {
            var state = new BridgeExitSyncState();
            var longest = Burn();
            var longDestination = Burn();
            var longBurner = Burn();
            BaseBridgeExitWatchService.NoteOpenBurn(state, longest, 5_000, BurnExitType.VfxPoolUnlock, 1M, "0x00000000000000000000000000000000000000b1", new string('x', MaxAlertFieldLength));
            BaseBridgeExitWatchService.NoteOpenBurn(state, longDestination, 5_000, BurnExitType.VfxPoolUnlock, 1M, "0x00000000000000000000000000000000000000b1", new string('x', MaxAlertFieldLength + 1));
            BaseBridgeExitWatchService.NoteOpenBurn(state, longBurner, 5_000, BurnExitType.VfxPoolUnlock, 1M, new string('b', MaxAlertFieldLength + 1), "xVfxDestination");

            Assert.Equal(new[] { longest, longDestination }, state.OpenBurns.Select(b => b.BurnId));
            var withoutIt = state.OpenBurns[1];
            Assert.True(withoutIt.Destination == "" && withoutIt.CanBeRetaken);              // the round reads it from Base
            Assert.Null(state.LeftOutFromBlock); // not left out of a full list: not kept at all
        }

        // ── A burn left out of a full list ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The list of open burns is full of burns that are never redeemed, kept fresh as they age out. A real burn read
        /// meanwhile is not kept in the list. A restart a while later, when every burn in the list is newer than it and it
        /// is further back than the restart's stretch, still reads Base again from its block, and the burn is taken up.
        /// </summary>
        [Fact]
        public async Task ABurnLeftOutOfAFullList_IsReadAgainAfterARestart()
        {
            const long x = 2_000_000;
            Globals.IsBlockCaster = true;
            var all = Providers(2);
            all.At(x + 10);
            var state = Cursor;
            state.LastScannedBlock = x - 1;
            for (var i = 0; i < BaseBridgeExitWatchService.MaxOpenBurns; i++)
                state.OpenBurns.Add(new OpenBridgeBurn { BurnId = Burn(), BaseBlock = x - 100 });
            BridgeExitSyncState.Save(state);
            var real = Burn();
            all.AddBurn(real, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: x);

            Assert.Equal(1, await PollUntil(x + 10, maxPolls: 20));
            Assert.Equal(BaseBridgeExitWatchService.MaxOpenBurns, Cursor.OpenBurns.Count);
            Assert.DoesNotContain(real, Cursor.OpenBurns.Select(b => b.BurnId));

            // A while later: the list was kept full with newer burns, and the cursor is far past the real burn.
            state = Cursor;
            foreach (var spam in state.OpenBurns) spam.BaseBlock = x + 50_000;
            state.LastScannedBlock = x + 100_000;
            state.LastScannedBlockHash = null;
            state.Marks.Clear();
            BridgeExitSyncState.Save(state);
            all.At(x + 100_000);
            Assert.True(x < x + 100_000 - BaseBridgeExitWatchService.RestartRewindBlocks);

            // Restart: what was in memory is gone.
            BaseBridgeExitWatchService.ResetRewindForTests();
            BaseBridgeExitWatchService.ResetSpanForTests();
            Records.TryRemove(real, out _);

            // The cursor stays at the head; the catch-up reader reads back to the burn beside the polls.
            Assert.Equal(0, await PollUntil(x + 100_000, maxPolls: 40));
            await CatchUp();
            Assert.NotNull(ProcessedBurnForTests(real));
            Assert.Equal(x + 100_000, Cursor.LastScannedBlock);
        }

        /// <summary>
        /// A burn left out of a full list is read again after a restart however old it is: the restart reads back to the
        /// oldest left out, and the range is read afresh from there, so a burn the chain has since redeemed no longer holds it.
        /// </summary>
        [Fact]
        public void ABurnLeftOut_IsReadAgainHoweverOld_AndTheRangeIsReadAfreshAtTheRestart()
        {
            const long cursor = 10_000_000;
            const long age = BaseBridgeExitWatchService.MaxOpenBurnAgeBlocks;
            var state = new BridgeExitSyncState { LastScannedBlock = cursor };
            for (var i = 0; i < BaseBridgeExitWatchService.MaxOpenBurns; i++)
                state.OpenBurns.Add(new OpenBridgeBurn { BurnId = Burn(), BaseBlock = cursor - 1_000 });
            BaseBridgeExitWatchService.NoteOpenBurn(state, Burn(), cursor - age - 5_000);
            BaseBridgeExitWatchService.NoteOpenBurn(state, Burn(), cursor - 200_000);
            BaseBridgeExitWatchService.NoteOpenBurn(state, Burn(), cursor - 300_000);
            Assert.Equal(BaseBridgeExitWatchService.MaxOpenBurns, state.OpenBurns.Count);
            Assert.Equal((cursor - age - 5_000, cursor - 200_000), (state.LeftOutFromBlock, state.LeftOutToBlock));

            // The checks while polling keep the range, however old: no burn in it is known to be paid.
            BaseBridgeExitWatchService.PruneOpenBurns(state, cursor + 10 * age);
            Assert.Equal((cursor - age - 5_000, cursor - 200_000), (state.LeftOutFromBlock, state.LeftOutToBlock));

            // The restart reads back to the oldest left out, past the age, and forgets the range: reading it sets it again
            // for the burns still left out. The catch-up reader reads it; the cursor stays.
            BaseBridgeExitWatchService.ResetRewindForTests();
            BaseBridgeExitWatchService.ConsumeRewind(state, handling: true);
            Assert.Equal(cursor, state.LastScannedBlock);
            Assert.Equal((cursor - age - 5_000, cursor), (state.CatchUpFromBlock, state.CatchUpToBlock));
            Assert.Null(state.LeftOutFromBlock);
            Assert.Null(state.LeftOutToBlock);
            BaseBridgeExitWatchService.NoteOpenBurn(state, Burn(), cursor - 200_000);
            Assert.Equal((cursor - 200_000, cursor - 200_000), (state.LeftOutFromBlock, state.LeftOutToBlock));
            BaseBridgeExitWatchService.ResetRewindForTests();
        }

        /// <summary>
        /// An unpaid burn more than a day older than the cursor is kept, not dropped for its age: one whose fields were
        /// kept is handed back from them, so the restart does not read Base back that far for it; one kept without them
        /// is read again however old.
        /// </summary>
        [Fact]
        public void AnUnpaidBurnOlderThanADay_IsKept_AndHandedBackFromItsFields_OrReadAgainWithoutThem()
        {
            const long cursor = 542_100;
            var state = new BridgeExitSyncState { LastScannedBlock = cursor };
            var unpaid = Burn();
            BaseBridgeExitWatchService.NoteOpenBurn(state, unpaid, 100_005, BurnExitConsensusService.BurnExitType.BtcExit, 0.0003M,
                "0x00000000000000000000000000000000000000b1", "bc1qdestination0000000000000000000000000");
            Assert.True(cursor - 100_005 > BaseBridgeExitWatchService.MaxOpenBurnAgeBlocks);

            BaseBridgeExitWatchService.PruneOpenBurns(state, cursor);
            Assert.Equal(unpaid, Assert.Single(state.OpenBurns).BurnId);

            // A restart reads the stretch only: the kept fields hand the burn back (RetakeOpenBurns).
            BaseBridgeExitWatchService.ResetRewindForTests();
            BaseBridgeExitWatchService.ConsumeRewind(state, handling: true);
            Assert.Equal(cursor - BaseBridgeExitWatchService.RestartRewindBlocks + 1, state.CatchUpFromBlock);
            Assert.Equal(cursor, state.LastScannedBlock);
            Assert.True(Assert.Single(state.OpenBurns).CanBeRetaken);

            // A burn kept without its fields (before they were kept) is read again however old.
            state.LastScannedBlock = cursor;
            state.OpenBurns.Add(new OpenBridgeBurn { BurnId = Burn(), BaseBlock = 90_000 });
            BaseBridgeExitWatchService.ResetRewindForTests();
            BaseBridgeExitWatchService.ConsumeRewind(state, handling: true);
            Assert.Equal(90_000, state.CatchUpFromBlock);
            Assert.Equal(cursor, state.LastScannedBlock);
            Assert.Equal(2, state.OpenBurns.Count);
            BaseBridgeExitWatchService.ResetRewindForTests();
        }

        // ── Polls one at a time ───────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The scheduled poll is reading a range when the node becomes a caster that handles burns, and a poll asked for by
        /// hand reads Base again from the stretch before the cursor. The scheduled poll ends after it: the look-back stays
        /// in effect, and the cursor is not put back past it.
        /// </summary>
        [Fact]
        public async Task APollAskedForByHand_DuringTheScheduledOne_DoesNotLoseTheLookBack()
        {
            const long cursor = 100_000;
            Globals.IsBlockCaster = false; // not yet handling burns
            var all = Providers(2);
            all.At(cursor + 10);
            var state = Cursor;
            state.LastScannedBlock = cursor;
            BridgeExitSyncState.Save(state);

            using var reading = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var heldRange = FakeBaseRpc.Hex(cursor + 10);
            var lowest = long.MaxValue;
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method != "eth_getLogs") return null;
                    var from = Convert.ToInt64(args[0]!["fromBlock"]!.ToString(), 16);
                    lock (all) lowest = Math.Min(lowest, from);
                    if (string.Equals(args[0]!["toBlock"]!.ToString(), heldRange, StringComparison.OrdinalIgnoreCase))
                    {
                        reading.Set();
                        release.Wait(TimeSpan.FromSeconds(15));
                    }
                    return null;
                };

            var scheduled = Task.Run(BaseBridgeExitWatchService.ReadUntilCaughtUpAsync);
            Assert.True(reading.Wait(TimeSpan.FromSeconds(15)), "the scheduled poll did not reach its range");

            Globals.IsBlockCaster = true;
            var byHand = Task.Run(BaseBridgeExitWatchService.PollOnce);
            await Task.WhenAny(byHand, Task.Delay(2_000));
            release.Set();
            await scheduled;
            await byHand;

            // The look-back is kept for the catch-up reader, which reads it beside the polls; the cursor stays at the head.
            var lookBack = cursor - BaseBridgeExitWatchService.RestartRewindBlocks;
            Assert.Equal(cursor + 10, Cursor.LastScannedBlock);
            Assert.NotNull(Cursor.CatchUpFromBlock);
            await CatchUp();
            lock (all) Assert.InRange(lowest, 0, lookBack + 1);
        }
    }
}
