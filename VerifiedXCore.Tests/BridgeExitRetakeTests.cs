using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// While a caster runs, the watch of Base hands back to the casters' consensus each open burn the chain has not
    /// redeemed or refunded and of which this caster holds no record (its round failed and the record was pruned), so
    /// the burn gets a new round without a restart. Each burn waits longer between hand-backs.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeExitRetakeTests : IDisposable
    {
        private const long Latest = 50_000_000;
        private const string BtcDestination = "tb1qretakedestination0000000000000000000000";
        private const string VfxDestination = "xRetakeVfxDestinationAddress00000";
        private const string Burner = "0x00000000000000000000000000000000000000b1";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly bool _priorIsBlockCaster, _priorIsChainSynced, _priorIsResyncing, _priorStopAllTimers;
        private readonly ConcurrentBag<Peers> _priorBlockCasters;
        private readonly Func<string, bool, (bool Ok, BaseBridgeService.BurnEventInfo? Info, string Reason)>? _priorBurnEvents;
        private readonly string _run = Guid.NewGuid().ToString("N");
        private readonly List<string> _burns = new();

        public BridgeExitRetakeTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"bridgeexitretaketests_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();

            _priorLastBlock = Globals.LastBlock;
            _priorIsBlockCaster = Globals.IsBlockCaster;
            _priorIsChainSynced = Globals.IsChainSynced;
            _priorIsResyncing = Globals.IsResyncing;
            _priorStopAllTimers = Globals.StopAllTimers;
            _priorBlockCasters = Globals.BlockCasters;
            _priorBurnEvents = BaseBridgeService.BurnEventsForTests;

            Globals.LastBlock = new Block { Height = 1_000 };
            Globals.IsBlockCaster = true;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            Globals.BlockCasters = new ConcurrentBag<Peers>(); // no peer is sent anything
            // Base gives no answer yet: a round started for a burn stops at its look-up and waits, without a network.
            BaseBridgeService.BurnEventsForTests = (_, _) => (false, null, $"{BaseBridgeService.NotYetOnBase}: test");
            BaseBridgeExitWatchService.ResetRetakesForTests();
        }

        public void Dispose()
        {
            foreach (var burn in _burns) Records.TryRemove(burn, out _);
            BaseBridgeExitWatchService.ResetRetakesForTests();
            BaseBridgeService.BurnEventsForTests = _priorBurnEvents;
            Globals.BlockCasters = _priorBlockCasters;
            Globals.StopAllTimers = _priorStopAllTimers;
            Globals.IsResyncing = _priorIsResyncing;
            Globals.IsChainSynced = _priorIsChainSynced;
            Globals.IsBlockCaster = _priorIsBlockCaster;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static ConcurrentDictionary<string, ProcessedBurnRecord> Records =>
            (ConcurrentDictionary<string, ProcessedBurnRecord>)typeof(BurnExitConsensusService)
                .GetField("_processedBurns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        private string Burn(int n)
        {
            var id = $"0x{_run}{new string('0', 24)}{n:x8}";
            _burns.Add(id);
            return id;
        }

        /// <summary>A burn this caster read on Base and handed on, as the watch keeps it.</summary>
        private string Open(BridgeExitSyncState state, int n, BurnExitType type = BurnExitType.BtcExit, long baseBlock = Latest - 1_000)
        {
            var id = Burn(n);
            BaseBridgeExitWatchService.NoteOpenBurn(state, id, baseBlock, type, 0.001M, Burner,
                type == BurnExitType.BtcExit ? BtcDestination : VfxDestination);
            return id;
        }

        /// <summary>A record whose round failed, detected long enough ago to be pruned.</summary>
        private static void FailedLongAgo(string burn) =>
            Records[burn] = new ProcessedBurnRecord
            {
                BaseBurnTxHash = burn, ExitType = BurnExitType.BtcExit, Status = BurnExitStatus.Failed, Amount = 0.001M,
                BtcDestination = BtcDestination, BurnerAddress = Burner, FieldsFromBase = true,
                DetectedAt = DateTime.UtcNow.AddHours(-2),
            };

        /// <summary>The burn handed back: tracked again, pending and due at once for the sweep, which holds its round.</summary>
        private static ProcessedBurnRecord HandedBack(string burn)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (Records.TryGetValue(burn, out var r) && r.Status == BurnExitStatus.Pending
                    && BurnExitConsensusService.DueForARound(new[] { r }, TimeUtil.GetTime()).Count == 1) return r;
                Thread.Sleep(20);
            }
            throw new Xunit.Sdk.XunitException($"{burn} was not handed back for a round");
        }

        // ── (1) a failed record pruned while the caster runs ─────────────────────────────────────────────────

        [Fact]
        public void AFailedRecordPrunedWhileTheCasterRuns_IsHandedBackOnTheNextPass_AndGetsANewRound()
        {
            var state = new BridgeExitSyncState();
            var btc = Open(state, 1, BurnExitType.BtcExit);
            var vfx = Open(state, 2, BurnExitType.VfxPoolUnlock);
            FailedLongAgo(btc);
            FailedLongAgo(vfx);

            // Not handed back while the failed record is still held.
            Assert.Empty(BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime()));

            BurnExitConsensusService.PruneExpiredRecords();
            Assert.Null(ProcessedBurnForTests(btc));
            Assert.Null(ProcessedBurnForTests(vfx));

            var retaken = BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime());

            Assert.Equal(new[] { btc, vfx }, retaken);
            var btcRecord = HandedBack(btc);
            Assert.Equal(BurnExitType.BtcExit, btcRecord.ExitType);
            Assert.Equal(BtcDestination, btcRecord.BtcDestination);
            Assert.Equal(0.001M, btcRecord.Amount);
            Assert.Equal(Burner, btcRecord.BurnerAddress);
            var vfxRecord = HandedBack(vfx);
            Assert.Equal(BurnExitType.VfxPoolUnlock, vfxRecord.ExitType);
            Assert.Equal(VfxDestination, vfxRecord.VfxDestinationAddress);
            Assert.Equal("", vfxRecord.BtcDestination);
            Assert.Equal(2, state.OpenBurns.Count); // still open until the chain redeems them
        }

        [Fact]
        public void ABurnThisCasterNeverHeldARecordOf_IsHandedBack()
        {
            var state = new BridgeExitSyncState();
            var burn = Open(state, 3);

            Assert.Equal(new[] { burn }, BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime()));
            HandedBack(burn);
        }

        // ── (2) burns that are not handed back ───────────────────────────────────────────────────────────────

        [Fact]
        public void ARedeemedBurn_ABurnWithAnExitOpenOnChain_AndARefundedBurn_AreNotHandedBack_ButAnOldUnpaidOneIs()
        {
            var state = new BridgeExitSyncState();
            var redeemed = Open(state, 10);
            var exitOpen = Open(state, 11);
            var refunded = Open(state, 12);
            var tooOld = Open(state, 13, baseBlock: Latest - BaseBridgeExitWatchService.MaxOpenBurnAgeBlocks - 1);
            var stillHeld = Open(state, 14);
            var exitFailed = Open(state, 15);
            var open = Open(state, 16);

            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(redeemed, "VBTC_V2_BRIDGE_POOL_UNLOCK", "vfx-tx", 900));
            VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState { BaseBurnTxHash = exitOpen, ExitTxHash = "exit-tx", ExitVfxHeight = 950 });
            Assert.True(VBTCBridgeRefundState.TryInsert(new VBTCBridgeRefundState
            {
                RefundId = refunded, BaseBurnTxHash = refunded, BaseBurner = Burner, AmountSats = 100_000,
                Reason = VBTCBridgeRefundState.BelowSmallestExitReason, VfxTxHash = "refund-tx", VfxHeight = 900,
            }));
            Records[stillHeld] = new ProcessedBurnRecord { BaseBurnTxHash = stillHeld, Status = BurnExitStatus.InConsensus };
            // An exit the chain failed paid nothing: the burn may be exited again, like one never exited.
            VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState
            {
                BaseBurnTxHash = exitFailed, ExitTxHash = "failed-exit-tx", BtcTxHash = VBTCBridgeBtcExitState.FailedMarkerPrefix + "rule",
            });

            var retaken = BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime());

            // Oldest first: the burn more than a day old that the chain has neither paid nor refunded is not forgotten.
            Assert.Equal(new[] { tooOld, exitFailed, open }, retaken);
            foreach (var burn in new[] { redeemed, exitOpen, refunded })
                Assert.Null(ProcessedBurnForTests(burn));
            Assert.Equal(BurnExitStatus.InConsensus, ProcessedBurnForTests(stillHeld)!.Status); // its round is left to run
            // Redeemed, or with an exit open on chain: kept, not handed back, until the block that holds it is final.
            Assert.Equal(1_001, state.OpenBurns.Single(b => b.BurnId == redeemed).SettledAtVfx);  // its write height, above its own block field
            Assert.Equal(950, state.OpenBurns.Single(b => b.BurnId == exitOpen).SettledAtVfx);
            Assert.Equal(2, state.OpenBurns.Count(b => b.BurnId == redeemed || b.BurnId == exitOpen));
            Assert.Contains(tooOld, state.OpenBurns.Select(b => b.BurnId));
            HandedBack(tooOld);
            HandedBack(exitFailed);
            HandedBack(open);
        }

        /// <summary>
        /// A burn the chain redeemed in a block that was not final, and a reorganisation then removed that block: it was
        /// dropped from the open burns at once, and nothing took it up again. It is kept until the block that holds its
        /// redemption is final (below the finality enforce height, until the redemption watch is over). Once the redemption
        /// is gone it is open again and handed back; one removed and mined again in a later block is watched from that block;
        /// a redemption whose block is final is dropped.
        /// </summary>
        [Fact]
        public void ABurnRedeemedInABlockAReorganisationRemoves_StaysOpen_AndIsHandedBack_AndARedemptionMinedAgainIsWatchedAgain()
        {
            var state = new BridgeExitSyncState();
            var lost = Open(state, 20, BurnExitType.VfxPoolUnlock);
            var kept = Open(state, 21, BurnExitType.VfxPoolUnlock);
            var again = Open(state, 22, BurnExitType.VfxPoolUnlock);
            foreach (var burn in new[] { lost, kept, again })
                Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(burn, "VBTC_V2_BRIDGE_POOL_UNLOCK", "vfx-tx-" + burn, 1_000));

            // Redeemed in a block not yet final: all kept, none handed back.
            Assert.Empty(BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime()));
            Assert.All(state.OpenBurns, b => Assert.Equal(1_001, b.SettledAtVfx));

            // A reorganisation removes the block that redeemed two; one of them is mined again in a later block.
            foreach (var burn in new[] { lost, again })
            {
                var n = VBTCBridgeConsumedBurn.Normalize(burn);
                VBTCBridgeConsumedBurn.GetCollection().DeleteMany(x => x.BaseBurnTxHash == n);
            }
            Globals.LastBlock = new Block { Height = 1_000 + BurnExitConsensusService.RedemptionWatchBlocks };
            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(again, "VBTC_V2_BRIDGE_POOL_UNLOCK", "vfx-tx-again", Globals.LastBlock.Height + 1));
            Globals.LastBlock = new Block { Height = 1_000 + BurnExitConsensusService.RedemptionWatchBlocks + 2 };   // past the first block's watch

            var retaken = BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime());
            Assert.Equal(new[] { lost }, retaken);                                      // open again, and handed back
            Assert.DoesNotContain(kept, state.OpenBurns.Select(b => b.BurnId));         // its block's watch is over: dropped
            Assert.Equal(0, state.OpenBurns.Single(b => b.BurnId == lost).SettledAtVfx);
            Assert.Equal(1_000 + BurnExitConsensusService.RedemptionWatchBlocks + 1,    // mined again: watched from its new block
                state.OpenBurns.Single(b => b.BurnId == again).SettledAtVfx);
            HandedBack(lost);
        }

        /// <summary>
        /// With the list full, a burn read whose redemption is in a final block is not put in the range read again after a
        /// restart; one whose block is not final yet is.
        /// </summary>
        [Fact]
        public void WithTheListFull_ABurnRedeemedInAFinalBlockIsNotReadAgain_ButOneNotFinalYetIs()
        {
            var state = new BridgeExitSyncState();
            for (var i = 0; i < BaseBridgeExitWatchService.MaxOpenBurns; i++)
                state.OpenBurns.Add(new OpenBridgeBurn { BurnId = $"0x{_run}full{i:x8}", BaseBlock = Latest - 2_000 });
            var final = Burn(30);
            var notFinal = Burn(31);
            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(final, "VBTC_V2_BRIDGE_POOL_UNLOCK", "vfx-tx-final", 400));
            Globals.LastBlock = new Block { Height = 400 + BurnExitConsensusService.RedemptionWatchBlocks + 2 };   // past the first's watch
            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(notFinal, "VBTC_V2_BRIDGE_POOL_UNLOCK", "vfx-tx-new", Globals.LastBlock.Height));
            // The first was recorded with a write height at the tip of its time: as old as its block.
            var n = VBTCBridgeConsumedBurn.Normalize(final);
            var row = VBTCBridgeConsumedBurn.GetCollection().FindOne(x => x.BaseBurnTxHash == n);
            row.LastModifiedHeight = 400;
            VBTCBridgeConsumedBurn.GetCollection().Update(row);

            BaseBridgeExitWatchService.NoteOpenBurn(state, final, Latest - 500, BurnExitType.VfxPoolUnlock, 0.001M, Burner, VfxDestination);
            Assert.Null(state.LeftOutFromBlock);
            BaseBridgeExitWatchService.NoteOpenBurn(state, notFinal, Latest - 400, BurnExitType.VfxPoolUnlock, 0.001M, Burner, VfxDestination);
            Assert.Equal((Latest - 400, Latest - 400), (state.LeftOutFromBlock, state.LeftOutToBlock));
        }

        [Theory]
        [InlineData("caster")]
        [InlineData("synced")]
        [InlineData("resyncing")]
        [InlineData("timers")]
        public void NothingIsHandedBack_WhileThisNodeDoesNotHandleBurns(string guard)
        {
            var state = new BridgeExitSyncState();
            var burn = Open(state, 20);
            switch (guard)
            {
                case "caster": Globals.IsBlockCaster = false; break;
                case "synced": Globals.IsChainSynced = false; break;
                case "resyncing": Globals.IsResyncing = true; break;
                default: Globals.StopAllTimers = true; break;
            }

            Assert.Empty(BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime()));
            Assert.Null(ProcessedBurnForTests(burn));
        }

        [Fact]
        public void ABurnKeptWithoutItsFields_IsNotHandedBack_UntilBaseIsReadPastIt()
        {
            var state = new BridgeExitSyncState();
            var burn = Burn(30);
            BaseBridgeExitWatchService.NoteOpenBurn(state, burn, Latest - 1_000); // as a caster kept it before the fields were

            Assert.Empty(BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime()));

            // Read on Base again (a restart's rewind): the fields are filled in, the burn is not kept twice.
            BaseBridgeExitWatchService.NoteOpenBurn(state, burn, Latest - 1_000, BurnExitType.BtcExit, 0.001M, Burner, BtcDestination);
            Assert.Single(state.OpenBurns);
            Assert.Equal(new[] { burn }, BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime()));
            HandedBack(burn);
        }

        [Fact]
        public void TheKeptFields_SurviveARestart()
        {
            var state = BridgeExitSyncState.GetOrCreate();
            var burn = Open(state, 31, BurnExitType.VfxPoolUnlock);
            BridgeExitSyncState.Save(state);

            var kept = Assert.Single(BridgeExitSyncState.GetOrCreate().OpenBurns);

            Assert.Equal(burn, kept.BurnId);
            Assert.Equal(BurnExitType.VfxPoolUnlock, kept.ExitType);
            Assert.Equal(0.001M, kept.Amount);
            Assert.Equal(Burner, kept.Burner);
            Assert.Equal(VfxDestination, kept.Destination);
            Assert.True(kept.CanBeRetaken);
        }

        // ── (3) the wait between hand-backs ──────────────────────────────────────────────────────────────────

        [Fact]
        public void ABurnThatFailsAgain_IsNotHandedBackBeforeItsWait_AndTheWaitGrows()
        {
            var state = new BridgeExitSyncState();
            var burn = Open(state, 40);
            var t0 = TimeUtil.GetTime();

            Assert.Equal(new[] { burn }, BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, t0));
            HandedBack(burn);
            Records.TryRemove(burn, out _); // the round failed again and its record was pruned

            var first = BaseBridgeExitWatchService.RetakeWaitSeconds(1);
            Assert.Equal(BaseBridgeExitWatchService.RetakeFirstWaitSeconds, first);
            Assert.Empty(BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, t0 + first - 1));
            Assert.Null(ProcessedBurnForTests(burn));

            var t1 = t0 + first;
            Assert.Equal(new[] { burn }, BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, t1));
            HandedBack(burn);
            Records.TryRemove(burn, out _);

            var second = BaseBridgeExitWatchService.RetakeWaitSeconds(2);
            Assert.Equal(2 * first, second);
            Assert.Empty(BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, t1 + second - 1));
            Assert.Equal(new[] { burn }, BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, t1 + second));
            HandedBack(burn);
        }

        [Fact]
        public void TheWaitBetweenHandBacks_DoublesUpToItsCap()
        {
            Assert.Equal(600, BaseBridgeExitWatchService.RetakeWaitSeconds(1));
            Assert.Equal(1_200, BaseBridgeExitWatchService.RetakeWaitSeconds(2));
            Assert.Equal(2_400, BaseBridgeExitWatchService.RetakeWaitSeconds(3));
            Assert.Equal(BaseBridgeExitWatchService.RetakeMaxWaitSeconds, BaseBridgeExitWatchService.RetakeWaitSeconds(6));
            Assert.Equal(BaseBridgeExitWatchService.RetakeMaxWaitSeconds, BaseBridgeExitWatchService.RetakeWaitSeconds(int.MaxValue));
        }

        [Fact]
        public void APassWithMoreBurnsThanItTakes_HandsBackTheOldestOnBaseFirst()
        {
            var state = new BridgeExitSyncState();
            // Kept newest first, as a range's pool-unlock burns are kept before its Bitcoin exits.
            var burns = Enumerable.Range(0, BaseBridgeExitWatchService.MaxRetakesPerPass + 2)
                .Select(i => (Block: Latest - 1_000 - i, Type: i % 2 == 0 ? BurnExitType.VfxPoolUnlock : BurnExitType.BtcExit))
                .Select((b, i) => (Id: Open(state, 200 + i, b.Type, b.Block), b.Block))
                .ToList();
            var oldestFirst = burns.OrderBy(b => b.Block).Select(b => b.Id).ToList();

            var firstPass = BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime());

            Assert.Equal(oldestFirst.Take(BaseBridgeExitWatchService.MaxRetakesPerPass), firstPass);
            foreach (var b in firstPass) HandedBack(b);
        }

        [Fact]
        public void ABurnIsHandedBackAtMostOnceAPass_AndAPassHandsBackABoundedNumber()
        {
            var state = new BridgeExitSyncState();
            var burn = Open(state, 50);
            state.OpenBurns.Add(state.OpenBurns[0]); // the same burn twice
            Assert.Equal(new[] { burn }, BaseBridgeExitWatchService.CheckOpenBurns(state, Latest, TimeUtil.GetTime()));
            HandedBack(burn);

            var many = new BridgeExitSyncState();
            var burns = Enumerable.Range(100, BaseBridgeExitWatchService.MaxRetakesPerPass + 3).Select(n => Open(many, n)).ToList();
            var now = TimeUtil.GetTime();
            var firstPass = BaseBridgeExitWatchService.CheckOpenBurns(many, Latest, now);
            Assert.Equal(burns.Take(BaseBridgeExitWatchService.MaxRetakesPerPass), firstPass); // oldest first
            foreach (var b in firstPass) HandedBack(b);
            Assert.Equal(burns.Skip(BaseBridgeExitWatchService.MaxRetakesPerPass), BaseBridgeExitWatchService.CheckOpenBurns(many, Latest, now));
            foreach (var b in burns.Skip(BaseBridgeExitWatchService.MaxRetakesPerPass)) HandedBack(b);
        }
    }
}
