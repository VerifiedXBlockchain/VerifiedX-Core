using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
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
    /// A caster's record of a pool unlock follows the chain: one a reorganisation removed is voted on again, and a
    /// burn another caster's transaction paid is complete here too, not put to new rounds.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeExitRecoveryTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly bool _priorBlockCaster;
        private readonly long _priorBurnRefundHeight = Globals.BridgeBurnRefundHeight;
        private readonly bool _priorChainSynced = Globals.IsChainSynced;
        private readonly string _priorValidatorAddress = Globals.ValidatorAddress;
        private readonly string _run = Guid.NewGuid().ToString("N");
        private readonly List<string> _burns = new();

        public BridgeExitRecoveryTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"bridgeexitrecoverytests_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorBlockCaster = Globals.IsBlockCaster;
            Globals.IsBlockCaster = true;                                          // this node is a caster: only a caster takes up a burn's rounds
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 1_000 };
        }

        public void Dispose()
        {
            foreach (var burn in _burns) Records.TryRemove(burn, out _);
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.IsBlockCaster = _priorBlockCaster;
            Globals.BridgeBurnRefundHeight = _priorBurnRefundHeight;
            Globals.IsChainSynced = _priorChainSynced;
            Globals.ValidatorAddress = _priorValidatorAddress;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static ConcurrentDictionary<string, ProcessedBurnRecord> Records =>
            (ConcurrentDictionary<string, ProcessedBurnRecord>)typeof(BurnExitConsensusService)
                .GetField("_processedBurns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        private string Burn(int n)
        {
            var hash = $"0x{_run}{new string('0', 24)}{n:x8}";
            _burns.Add(hash);
            return hash;
        }

        /// <summary>A burn recorded as redeemed by the block at <paramref name="height"/>, written as applying that block writes it (stamped at its height).</summary>
        private static bool ConsumedAt(string hash, string type, string vfxTxHash, long height)
        {
            VerifiedXCore.Data.StateWriteContext.SetHeight(height);
            try { return VBTCBridgeConsumedBurn.TryMarkConsumed(hash, type, vfxTxHash, height); }
            finally { VerifiedXCore.Data.StateWriteContext.Clear(); }
        }

        private ProcessedBurnRecord Track(int n, BurnExitType type, BurnExitStatus status, Action<ProcessedBurnRecord>? set = null)
        {
            var record = new ProcessedBurnRecord
            {
                BaseBurnTxHash = Burn(n), ExitType = type, Status = status, Amount = 0.001M, DetectedAtBlock = 900,
                VfxDestinationAddress = "xDestinationAddressForTheUnlock000", FieldsFromBase = true,
            };
            set?.Invoke(record);
            Records[record.BaseBurnTxHash] = record;
            return record;
        }

        // ── A pool unlock a reorganisation removed ──────────────────────────────────────────────────────────

        /// <summary>
        /// A pool unlock a reorganisation removed and a later block mined again, between two checks: the watch follows the
        /// block that holds it now, so it is not ended by the finality of the block it was first seen in, while the later one
        /// could still be taken back.
        /// </summary>
        [Fact]
        public void ARedemptionMinedAgainInALaterBlock_IsWatchedFromThatBlock()
        {
            var record = Track(40, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { r.RedemptionSeenAtBlock = 1_000; r.CompletionVfxTxHash = "unlock-1"; });
            var at = 1_000L;
            int Check(long block) => ReopenUnlocksTheChainLost(block, redeemed: _ => true, inMempool: _ => false, stateIsSettled: () => true, redeemedAt: _ => at);

            // Mined again at 1,400: the watch counts from there.
            at = 1_400;
            Assert.Equal(0, Check(1_000 + RedemptionWatchBlocks + 1));
            Assert.Equal(1_400, record.RedemptionSeenAtBlock);                               // not ended by the first block's watch
            Assert.Equal(0, Check(1_400 + RedemptionWatchBlocks + 1));
            Assert.Equal(0, record.RedemptionSeenAtBlock);                                   // over from the block that holds it
        }

        [Fact]
        public async Task APoolUnlockReadFromARecentBlock_ThatAReorganisationThenRemoves_IsVotedOnAgain()
        {
            // A caster starts and reads its recent blocks: one holds the pool unlock that paid a burn.
            var burn = Burn(10);
            var unlock = new Transaction
            {
                Hash = "unlock-tx", TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, FromAddress = "xCaster", ToAddress = "xHolder",
                Data = JsonConvert.SerializeObject(new { Function = "BridgePoolUnlock()", ExitBurnTxHash = burn }),
            };
            BlockData.GetBlocks().Insert(new Block { Height = 990, Hash = "b990", Transactions = new List<Transaction> { unlock } });
            Assert.True(ConsumedAt(burn, "POOL_UNLOCK", "unlock-tx", 990)); // as applying that block does
            await (Task)typeof(BurnExitConsensusService).GetMethod("CatchUpSync", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

            var record = ProcessedBurnForTests(burn);
            Assert.NotNull(record);
            Assert.Equal(BurnExitStatus.Complete, record!.Status);
            Assert.Equal(BurnExitType.VfxPoolUnlock, record.ExitType);

            // While the chain holds the redemption nothing changes.
            Assert.Equal(0, ReopenUnlocksTheChainLost(1_000, stateIsSettled: () => true));
            Assert.Equal(BurnExitStatus.Complete, record.Status);

            // The block is replaced by one without the unlock: the state rolled back no longer has the burn redeemed.
            // Found missing once it is only noted; found missing again a few blocks on, the burn is voted on again.
            VBTCBridgeConsumedBurn.GetCollection().DeleteAll();
            Assert.Equal(0, ReopenUnlocksTheChainLost(1_001, stateIsSettled: () => true));
            Assert.Equal(BurnExitStatus.Complete, record.Status);
            Assert.Equal(1, ReopenUnlocksTheChainLost(1_001 + RedemptionMissingBlocks, stateIsSettled: () => true));

            Assert.Equal(BurnExitStatus.Pending, record.Status);
            Assert.Equal("", record.CompletionVfxTxHash);
            Assert.False(record.FieldsFromBase); // its amount and destination are read from Base again by the round
            Assert.Contains(record, DueForARound(Records.Values, TimeUtil.GetTime()));
        }

        [Fact]
        public void OnlyAPoolUnlockTheChainHasSurelyLost_IsReopened()
        {
            var B = RedemptionWatchBlocks + 1_000;                               // the checks, far enough up that a watch can be over
            void Seen(ProcessedBurnRecord r) { r.RedemptionSeenAtBlock = B - 10; r.CompletionVfxTxHash = "tx-" + r.BaseBurnTxHash[^2..]; }
            var lost = Track(20, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, Seen);
            var held = Track(21, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, Seen);
            var backInMempool = Track(22, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, Seen);
            var unread = Track(23, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, Seen);
            var bitcoinExit = Track(24, BurnExitType.BtcExit, BurnExitStatus.Complete, Seen);
            var ownSendWaiting = Track(25, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { Seen(r); r.CompletionBroadcastAtBlock = B - 2; });
            var settled = Track(26, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { Seen(r); r.RedemptionSeenAtBlock = B - RedemptionWatchBlocks - 1; });
            var missingOnce = Track(27, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, Seen);

            var missingOnceIsBack = false;
            int Check(long block) => ReopenUnlocksTheChainLost(block,
                redeemed: burn => burn == held.BaseBurnTxHash || burn == settled.BaseBurnTxHash ? true : burn == unread.BaseBurnTxHash ? null : burn == missingOnce.BaseBurnTxHash ? missingOnceIsBack : false,
                inMempool: tx => tx == backInMempool.CompletionVfxTxHash,
                stateIsSettled: () => true,
                redeemedAt: burn => ProcessedBurnForTests(burn)?.RedemptionSeenAtBlock is long seen && seen > 0 ? seen : null); // held where it was seen

            Assert.Equal(0, Check(B)); // first found missing: noted only
            missingOnceIsBack = true;      // a read that came back empty once, the redemption is there again
            Assert.Equal(1, Check(B + RedemptionMissingBlocks));

            Assert.Equal(BurnExitStatus.Pending, lost.Status);
            Assert.All(new[] { held, backInMempool, unread, bitcoinExit, ownSendWaiting, settled, missingOnce }, r => Assert.Equal(BurnExitStatus.Complete, r.Status));
            Assert.Equal(0, Check(B + 10 + RedemptionMissingBlocks));
            Assert.Equal(BurnExitStatus.Complete, missingOnce.Status); // its count started over
            Assert.Equal(0, settled.RedemptionSeenAtBlock);              // its watch over, read held once more: let go
        }

        [Fact]
        public void WhileTheNodeRestoresOrReplaysItsState_NoUnlockIsReopened()
        {
            // A restore empties the record of redeemed burns and refills it: every unlock looks lost meanwhile.
            var record = Track(28, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { r.RedemptionSeenAtBlock = 990; r.CompletionVfxTxHash = "tx"; });

            for (var block = 1_000; block < 1_020; block++)
                Assert.Equal(0, ReopenUnlocksTheChainLost(block, redeemed: _ => false, inMempool: _ => false, stateIsSettled: () => false));

            Assert.Equal(BurnExitStatus.Complete, record.Status);
            Assert.Equal(0, record.RedemptionMissingSinceBlock);

            // And it is kept past the usual time a completed record is held, while it is watched.
            record.DetectedAt = DateTime.UtcNow.AddHours(-30);
            PruneExpiredRecords();
            Assert.NotNull(ProcessedBurnForTests(record.BaseBurnTxHash));
        }

        // ── Watched until final (Globals.FinalityEnforceHeight) ─────────────────────────────────────────────

        /// <summary>
        /// The watch of a pool unlock ended 500 blocks after it was seen; with finality stalled, a reorganisation deeper than
        /// that removed the unlock and nobody voted on it again. From the enforce height it ends once the block it was seen at
        /// is final, the depth below which nothing rolls the node back.
        /// </summary>
        /// <summary>
        /// A redemption the chain holds whose block could not be read is not judged by the block it was seen at: a later block
        /// may hold it now, and the first one's finality says nothing of that. It stays watched until a read finds its block.
        /// </summary>
        [Fact]
        public void ARedemptionWhoseBlockCouldNotBeRead_StaysWatched()
        {
            var record = Track(41, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { r.RedemptionSeenAtBlock = 1_000; r.CompletionVfxTxHash = "unlock-2"; });
            long? at = null;
            int Check(long block) => ReopenUnlocksTheChainLost(block, redeemed: _ => true, inMempool: _ => false, stateIsSettled: () => true, redeemedAt: _ => at);

            Assert.Equal(0, Check(1_000 + RedemptionWatchBlocks + 1));
            Assert.Equal(1_000, record.RedemptionSeenAtBlock);                               // not let go on an unread height
            at = 1_000;
            Assert.Equal(0, Check(1_000 + RedemptionWatchBlocks + 2));
            Assert.Equal(0, record.RedemptionSeenAtBlock);                                   // read: over
        }

        [Fact]
        public void FromTheEnforceHeight_AnUnlockIsWatchedUntilItsBlockIsFinal()
        {
            var (prior, priorConfig) = (Globals.FinalityEnforceHeight, DbContext.DB_Config);
            Globals.FinalityEnforceHeight = 1;
            DbContext.DB_Config = new LiteDB.LiteDatabase(new MemoryStream());          // the node's mark of the final checkpoint it accepted
            try
            {
                if (BlockchainData.GetBlockByHeight(0) == null)                       // the chain is named by its block 0
                    BlockData.GetBlocks().Insert(new Block { Height = 0, Hash = "genesis-" + _run, Transactions = new List<Transaction>() });
                var record = Track(30, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { r.RedemptionSeenAtBlock = 990; r.CompletionVfxTxHash = "tx"; });
                var held = true;
                int Check(long block) => ReopenUnlocksTheChainLost(block, redeemed: _ => held, inMempool: _ => false, stateIsSettled: () => true, redeemedAt: _ => held ? 990L : null);

                // 600 blocks on, nothing final: still watched though the chain holds it.
                Assert.Equal(0, Check(990 + 600));
                Assert.Equal(990, record.RedemptionSeenAtBlock);

                // A reorganisation deeper than 500 blocks removes it: voted on again.
                held = false;
                Assert.Equal(0, Check(990 + 601));
                Assert.Equal(1, Check(990 + 601 + RedemptionMissingBlocks));
                Assert.Equal(BurnExitStatus.Pending, record.Status);

                // Once the block it was seen at is final, the next read that finds it held lets it go.
                var final = Track(31, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { r.RedemptionSeenAtBlock = 990; r.CompletionVfxTxHash = "tx2"; });
                held = true;
                VerifiedXCore.Services.Finality.NoteFinal(995, "final-995");
                Assert.Equal(0, Check(1_000));
                Assert.Equal(0, final.RedemptionSeenAtBlock);

                // Below the enforce height the 500 blocks end it.
                Globals.FinalityEnforceHeight = long.MaxValue;
                var before = Track(32, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { r.RedemptionSeenAtBlock = 2_000; r.CompletionVfxTxHash = "tx3"; });
                Assert.Equal(0, Check(2_000 + RedemptionWatchBlocks));
                Assert.Equal(2_000, before.RedemptionSeenAtBlock);
                Assert.Equal(0, Check(2_000 + RedemptionWatchBlocks + 1));
                Assert.Equal(0, before.RedemptionSeenAtBlock);
            }
            finally { (Globals.FinalityEnforceHeight, DbContext.DB_Config) = (prior, priorConfig); }
        }

        /// <summary>
        /// A caster restarted read back its last 500 blocks only: during a stall of finality an unlock older than that was
        /// not watched again. From the enforce height it reads every block above the last final one.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheEnforceHeight_ARestartReadsBackEveryBlockAboveTheLastFinal(bool enforced)
        {
            var (prior, priorConfig) = (Globals.FinalityEnforceHeight, DbContext.DB_Config);
            Globals.FinalityEnforceHeight = enforced ? 1 : long.MaxValue;
            DbContext.DB_Config = new LiteDB.LiteDatabase(new MemoryStream());          // the node's mark of the final checkpoint it accepted
            try
            {
                if (BlockchainData.GetBlockByHeight(0) == null)                       // the chain is named by its block 0
                    BlockData.GetBlocks().Insert(new Block { Height = 0, Hash = "genesis-" + _run, Transactions = new List<Transaction>() });
                Globals.LastBlock = new Block { Height = 1_000 + RedemptionWatchBlocks + 2_000 };   // the unlock is past the plain watch
                var burn = Burn(33);
                var unlock = new Transaction
                {
                    Hash = "unlock-old", TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, FromAddress = "xCaster", ToAddress = "xHolder",
                    Data = JsonConvert.SerializeObject(new { Function = "BridgePoolUnlock()", ExitBurnTxHash = burn }),
                };
                BlockData.GetBlocks().Insert(new Block { Height = 1_000, Hash = "b1000", Transactions = new List<Transaction> { unlock } });
                await (Task)typeof(BurnExitConsensusService).GetMethod("CatchUpSync", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

                var record = ProcessedBurnForTests(burn);
                if (!enforced)
                {
                    Assert.Null(record);                                             // past the plain watch: not read
                    return;
                }
                Assert.NotNull(record);
                Assert.Equal(1_000, record!.RedemptionSeenAtBlock);                  // watched again
                var far = 2_001 + RedemptionWatchBlocks + 1_000;
                Assert.Equal(0, CatchUpScanFrom(far));

                // With block 2,000 final, the reading starts above it.
                VerifiedXCore.Services.Finality.NoteFinal(2_000, "final-2000");
                Assert.Equal(2_001, CatchUpScanFrom(far));
                Assert.Equal(2_001, CatchUpScanFrom(far + 2_000));                   // every block above it, however many
                Assert.Equal(Math.Max(0, 2_300 - RedemptionWatchBlocks), CatchUpScanFrom(2_300));   // and never fewer than the plain watch
            }
            finally { (Globals.FinalityEnforceHeight, DbContext.DB_Config) = (prior, priorConfig); }
        }

        // ── A burn another caster's transaction paid ────────────────────────────────────────────────────────

        [Fact]
        public async Task ABurnPaidThroughAnotherCastersUnlock_IsCompleteHere_AndNotPutToNewRounds()
        {
            // This caster agreed to the exit; another was the handler. Fifty blocks on, its record is where its round ended.
            var paid = Track(30, BurnExitType.VfxPoolUnlock, BurnExitStatus.ConsensusReached, r => r.DetectedAtBlock = 900);
            Assert.True(ConsumedAt(paid.BaseBurnTxHash, "POOL_UNLOCK", "handlers-tx", 905));

            await (Task)typeof(BurnExitConsensusService).GetMethod("CheckForStuckExits", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

            Assert.Equal(BurnExitStatus.Complete, paid.Status);
            Assert.Empty(paid.HandlerCasterAddress);
            Assert.DoesNotContain(paid, DueForARound(Records.Values, long.MaxValue)); // no sweep takes it up
            Assert.Equal(1_000, paid.RedemptionSeenAtBlock); // and it is watched like any pool unlock seen on chain
        }

        [Fact]
        public void ABitcoinExitWithOnlyOnePartPaid_IsNotCompleteYet_AndIsOnceTheChainsExitIs()
        {
            // Bitcoin has paid one vault's part: the burn is recorded as redeemed, the exit on chain is still open.
            var exit = Track(32, BurnExitType.BtcExit, BurnExitStatus.VfxTxCreated);
            VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState { BaseBurnTxHash = exit.BaseBurnTxHash, ExitTxHash = "exit-tx" });
            Assert.True(ConsumedAt(exit.BaseBurnTxHash, "BTC_EXIT_COMPLETE", "report", 950));

            Assert.False(FollowRedemptionOnChain(exit, 1_000));
            Assert.Equal(BurnExitStatus.VfxTxCreated, exit.Status);

            var onChain = VBTCBridgeBtcExitState.GetByBurnHash(exit.BaseBurnTxHash)!;
            onChain.IsComplete = true;
            VBTCBridgeBtcExitState.GetCollection().Update(onChain);
            Assert.True(FollowRedemptionOnChain(exit, 1_000));
            Assert.Equal(BurnExitStatus.Complete, exit.Status);
        }

        [Fact]
        public void APendingPoolUnlockAnotherCasterPaid_IsHeldAndWatched_SoItIsVotedOnAgainIfTheChainLosesIt()
        {
            // This caster's round fell short; another caster's unlock then paid the burn.
            var paid = Track(33, BurnExitType.VfxPoolUnlock, BurnExitStatus.Pending);
            Assert.True(ConsumedAt(paid.BaseBurnTxHash, "POOL_UNLOCK", "handlers-tx", 995));

            Assert.Empty(WithoutRedeemed(new List<ProcessedBurnRecord> { paid })); // no round for it
            Assert.Same(paid, ProcessedBurnForTests(paid.BaseBurnTxHash));          // and the caster still knows the burn
            Assert.Equal(BurnExitStatus.Complete, paid.Status);
            Assert.Equal(1_000, paid.RedemptionSeenAtBlock);

            // A reorganisation removes that payment: found missing twice, the burn is pending here again.
            VBTCBridgeConsumedBurn.GetCollection().DeleteAll();
            Assert.Equal(0, ReopenUnlocksTheChainLost(1_001, stateIsSettled: () => true));
            Assert.Equal(1, ReopenUnlocksTheChainLost(1_001 + RedemptionMissingBlocks, stateIsSettled: () => true));
            Assert.Equal(BurnExitStatus.Pending, paid.Status);
        }

        [Fact]
        public void APoolUnlockKnownOnlyFromAnAlert_ThatAnotherCasterPaid_IsKeptForTheWholeWatch()
        {
            // A caster's alert made the record; the burn was paid before this caster looked it up on Base itself.
            var alerted = Track(34, BurnExitType.VfxPoolUnlock, BurnExitStatus.Pending, r => { r.AlertedBy = "xOtherCaster"; r.FoundOnBase = false; r.FieldsFromBase = false; });
            Assert.True(ConsumedAt(alerted.BaseBurnTxHash, "POOL_UNLOCK", "handlers-tx", 995));
            WithoutRedeemed(new List<ProcessedBurnRecord> { alerted });

            // Past the time an alert never found on Base is dropped, and past the time a completed record is held.
            alerted.DetectedAt = DateTime.UtcNow.AddHours(-30);
            PruneExpiredRecords();

            Assert.Same(alerted, ProcessedBurnForTests(alerted.BaseBurnTxHash));
            Assert.False(alerted.IsUnverifiedAlert); // and it no longer counts against the caster that alerted it

            // The watch over, it goes as any completed record does.
            ReopenUnlocksTheChainLost(1_000 + RedemptionWatchBlocks + 1, stateIsSettled: () => true);
            PruneExpiredRecords();
            Assert.Null(ProcessedBurnForTests(alerted.BaseBurnTxHash));
        }

        [Fact]
        public void ABurnTheChainHasNotPaid_IsStillTakenForStuck()
        {
            var unpaid = Track(31, BurnExitType.VfxPoolUnlock, BurnExitStatus.ConsensusReached);

            Assert.False(FollowRedemptionOnChain(unpaid, 1_000));
            Assert.Equal(BurnExitStatus.ConsensusReached, unpaid.Status);
        }

        // ── The end of the watch ────────────────────────────────────────────────────────────────────────────

        private static Task StuckCheck() =>
            (Task)typeof(BurnExitConsensusService).GetMethod("CheckForStuckExits", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

        [Fact]
        public async Task AnUnlockLostWhileTheCasterWasBehind_IsVotedOnAgain_ThoughItsTipIsNowPastTheWatch()
        {
            // The caster saw the unlock at 990, then stalled; meanwhile a reorganisation took the unlock away. It catches
            // up to a tip past the end of the watch, and its first check reads the chain it caught up to.
            Globals.IsChainSynced = true;
            var lost = Track(40, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { r.RedemptionSeenAtBlock = 990; r.CompletionVfxTxHash = "lost-tx"; });
            var tip = 990 + RedemptionWatchBlocks + 100;

            Globals.LastBlock = new Block { Height = tip };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.Complete, lost.Status); // found missing once: noted only
            Assert.Equal(990, lost.RedemptionSeenAtBlock);       // and still watched
            Assert.Equal(tip, lost.RedemptionMissingSinceBlock);

            Globals.LastBlock = new Block { Height = tip + RedemptionMissingBlocks };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.Pending, lost.Status);
            Assert.Contains(lost, DueForARound(Records.Values, TimeUtil.GetTime()));
        }

        [Fact]
        public async Task AnUnlockTheChainStillHoldsAtTheEndOfTheWatch_IsLetGo_AndOneThatCouldNotBeReadIsNot()
        {
            Globals.IsChainSynced = true;
            var held = Track(41, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { r.RedemptionSeenAtBlock = 990; r.CompletionVfxTxHash = "held-tx"; });
            Assert.True(ConsumedAt(held.BaseBurnTxHash, "POOL_UNLOCK", "held-tx", 990));

            Globals.LastBlock = new Block { Height = 990 + RedemptionWatchBlocks }; // the last block of the watch
            await StuckCheck();
            Assert.Equal(990, held.RedemptionSeenAtBlock);

            Globals.LastBlock = new Block { Height = 990 + RedemptionWatchBlocks + 1 };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.Complete, held.Status);
            Assert.Equal(0, held.RedemptionSeenAtBlock); // the watch is over
            held.DetectedAt = DateTime.UtcNow.AddHours(-30);
            PruneExpiredRecords();
            Assert.Null(ProcessedBurnForTests(held.BaseBurnTxHash)); // and the record goes as any completed one does

            // A read that fails past the end of the watch concludes nothing: the record is kept and read again.
            var unread = Track(42, BurnExitType.VfxPoolUnlock, BurnExitStatus.Complete, r => { r.RedemptionSeenAtBlock = 990; r.CompletionVfxTxHash = "unread-tx"; });
            Assert.Equal(0, ReopenUnlocksTheChainLost(990 + RedemptionWatchBlocks + 50, redeemed: _ => null, inMempool: _ => false, stateIsSettled: () => true));
            Assert.Equal(990, unread.RedemptionSeenAtBlock);
            Assert.Equal(BurnExitStatus.Complete, unread.Status);
        }

        // ── A refund a reorganisation removed ───────────────────────────────────────────────────────────────

        /// <summary>The chain recording the whole burn refunded, as applying its refund does.</summary>
        private static void RefundOnChain(string burn, long height)
        {
            Assert.True(VBTCBridgeRefundState.TryInsert(new VBTCBridgeRefundState
            {
                RefundId = burn, BaseBurnTxHash = burn, BaseBurner = "0xburner", AmountSats = 100,
                Reason = VBTCBridgeRefundState.BelowSmallestExitReason, VfxTxHash = "refund-tx", VfxHeight = height,
            }));
            Assert.True(ConsumedAt(burn, "BRIDGE_REFUND", "refund-tx", height));
        }

        /// <summary>A reorganisation onto a branch without the refund: the state rolled back holds neither record.</summary>
        private static void RefundRolledBack()
        {
            VBTCBridgeRefundState.GetCollection().DeleteAll();
            VBTCBridgeConsumedBurn.GetCollection().DeleteAll();
        }

        private ProcessedBurnRecord TrackRefund(int n, BurnExitStatus status, Action<ProcessedBurnRecord>? set = null) =>
            Track(n, BurnExitType.BtcExit, status, r => { r.Amount = 0.000001M; r.BurnerAddress = "0xburner"; r.BtcDestination = "tb1qdestination"; set?.Invoke(r); });

        [Fact]
        public async Task ARefundThisCasterSent_ThatAReorganisationThenRemoves_IsVotedOnAgain()
        {
            Globals.IsChainSynced = true;
            Globals.BridgeBurnRefundHeight = 1; // a burn below the smallest exit part is refunded
            // As the caster's refund leaves its record: sent at 995, complete for this caster.
            var sent = TrackRefund(50, BurnExitStatus.Complete, r => { r.IsRefund = true; r.CompletionVfxTxHash = "refund-tx"; r.CompletionBroadcastAtBlock = 995; });
            Assert.Equal(VBTCBridgeRefundState.BelowSmallestExitReason, RefundReasonFor(sent, 1_001));
            RefundOnChain(sent.BaseBurnTxHash, 996);

            await StuckCheck(); // seen mined
            Assert.Equal(BurnExitStatus.Complete, sent.Status);
            Assert.Equal(0, sent.CompletionBroadcastAtBlock);
            Assert.Equal(1_000, sent.RedemptionSeenAtBlock);

            RefundRolledBack();
            Globals.LastBlock = new Block { Height = 1_001 };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.Complete, sent.Status); // found missing once: noted only
            Globals.LastBlock = new Block { Height = 1_001 + RedemptionMissingBlocks };
            await StuckCheck();

            Assert.Equal(BurnExitStatus.Pending, sent.Status);
            Assert.False(sent.IsRefund);
            Assert.Equal("", sent.CompletionVfxTxHash);
            Assert.Contains(sent, DueForARound(Records.Values, TimeUtil.GetTime()));
            Assert.Equal(BridgeCasterConsensus.RefundBurnType, RoundBurnType(sent, 1_005)); // and its round is a refund round again
        }

        [Fact]
        public async Task ARefundAnotherCasterSent_IsHeldAndWatched_ByACasterThatVotedForIt()
        {
            Globals.IsChainSynced = true;
            Globals.BridgeBurnRefundHeight = 1;
            // This caster agreed to the refund; another was the handler. Fifty blocks on, its record is where its round ended.
            var agreed = TrackRefund(51, BurnExitStatus.ConsensusReached, r => r.DetectedAtBlock = 900);
            RefundOnChain(agreed.BaseBurnTxHash, 905);

            await StuckCheck();
            Assert.Equal(BurnExitStatus.Complete, agreed.Status); // not put to a new round
            Assert.True(agreed.IsRefund);
            Assert.Equal(1_000, agreed.RedemptionSeenAtBlock);

            RefundRolledBack();
            Globals.LastBlock = new Block { Height = 1_001 };
            await StuckCheck();
            Globals.LastBlock = new Block { Height = 1_001 + RedemptionMissingBlocks };
            await StuckCheck();
            Assert.Equal(BurnExitStatus.Pending, agreed.Status);
        }

        [Fact]
        public void APendingBurnAnotherCasterRefunded_IsHeldAndWatched_NotDropped()
        {
            Globals.BridgeBurnRefundHeight = 1;
            var pending = TrackRefund(52, BurnExitStatus.Pending);
            RefundOnChain(pending.BaseBurnTxHash, 995);

            Assert.Empty(WithoutRedeemed(new List<ProcessedBurnRecord> { pending })); // no round for it
            Assert.Same(pending, ProcessedBurnForTests(pending.BaseBurnTxHash));       // and the caster still knows the burn
            Assert.Equal(BurnExitStatus.Complete, pending.Status);
            Assert.True(pending.IsRefund);

            RefundRolledBack();
            Assert.Equal(0, ReopenUnlocksTheChainLost(1_001, stateIsSettled: () => true));
            Assert.Equal(1, ReopenUnlocksTheChainLost(1_001 + RedemptionMissingBlocks, stateIsSettled: () => true));
            Assert.Equal(BurnExitStatus.Pending, pending.Status);

            // A Bitcoin exit the chain paid, not refunded, is still dropped: Bitcoin may have paid it.
            var paidExit = Track(53, BurnExitType.BtcExit, BurnExitStatus.Pending);
            Assert.True(ConsumedAt(paidExit.BaseBurnTxHash, "BTC_EXIT_COMPLETE", "report", 995));
            WithoutRedeemed(new List<ProcessedBurnRecord> { paidExit });
            Assert.Null(ProcessedBurnForTests(paidExit.BaseBurnTxHash));
        }

        [Fact]
        public void AnExitRefundedWhileThisCastersRoundFellShort_LeavesTheSweep_ThoughItsRecordNamesTheFailedExit()
        {
            Globals.BridgeBurnRefundHeight = 1;
            // This caster followed the exit consensus sent (its record names that exit), the exit failed by rule, and this
            // caster's refund round fell short: it is pending again, still naming the failed exit.
            var refunded = TrackRefund(56, BurnExitStatus.InConsensus, r => r.CompletionVfxTxHash = "failed-exit-tx");
            NoteShortRound(refunded, TimeUtil.GetTime() - RetryBackoffDue);
            VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState
            {
                BaseBurnTxHash = refunded.BaseBurnTxHash, ExitTxHash = "failed-exit-tx", BtcTxHash = VBTCBridgeBtcExitState.FailedMarkerPrefix + "rule",
            });
            // The other casters reached the refund and it is on chain.
            RefundOnChain(refunded.BaseBurnTxHash, 995);

            Assert.DoesNotContain(refunded, Sweep()); // no round for it
            Assert.Same(refunded, ProcessedBurnForTests(refunded.BaseBurnTxHash)); // and the caster still knows the burn
            Assert.Equal(BurnExitStatus.Complete, refunded.Status);
            Assert.True(refunded.IsRefund);
            Assert.Equal("", refunded.CompletionVfxTxHash);
            Assert.Equal(1_000, refunded.RedemptionSeenAtBlock);
            Assert.DoesNotContain(refunded, Sweep()); // nor in any later sweep

            // A reorganisation that removes the refund puts the burn to a new round.
            RefundRolledBack();
            Assert.Equal(0, ReopenUnlocksTheChainLost(1_001, stateIsSettled: () => true));
            Assert.Equal(1, ReopenUnlocksTheChainLost(1_001 + RedemptionMissingBlocks, stateIsSettled: () => true));
            Assert.Equal(BurnExitStatus.Pending, refunded.Status);
            Assert.Contains(refunded, Sweep());
        }

        [Fact]
        public void AnExitNotRefunded_WhoseRoundFellShort_KeepsItsRounds()
        {
            Globals.BridgeBurnRefundHeight = 1;
            // Failed on chain, refund not yet reached: the burn still needs this caster's vote.
            var failed = TrackRefund(57, BurnExitStatus.InConsensus, r => r.CompletionVfxTxHash = "failed-exit-tx");
            NoteShortRound(failed, TimeUtil.GetTime() - RetryBackoffDue);
            VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState
            {
                BaseBurnTxHash = failed.BaseBurnTxHash, ExitTxHash = "failed-exit-tx", BtcTxHash = VBTCBridgeBtcExitState.FailedMarkerPrefix + "rule",
            });
            // Redeemed but not refunded (Bitcoin has paid a part, the exit is open): this caster's own exit is kept too.
            var partPaid = Track(58, BurnExitType.BtcExit, BurnExitStatus.InConsensus, r => r.CompletionVfxTxHash = "sent-exit-tx");
            NoteShortRound(partPaid, TimeUtil.GetTime() - RetryBackoffDue);
            Assert.True(ConsumedAt(partPaid.BaseBurnTxHash, "BTC_EXIT_COMPLETE", "report", 995));

            var sweep = Sweep();

            Assert.Contains(failed, sweep);
            Assert.Contains(partPaid, sweep);
            Assert.All(new[] { failed, partPaid }, r => Assert.Equal(BurnExitStatus.Pending, r.Status));
            Assert.All(new[] { failed, partPaid }, r => Assert.False(r.IsRefund));
        }

        /// <summary>Enough seconds in the past that a burn noted short once is due for its next round.</summary>
        private const long RetryBackoffDue = 3_600;

        /// <summary>The burns this test tracks that the caster's sweep puts to a round, as ProcessPendingBurns picks them.</summary>
        private List<ProcessedBurnRecord> Sweep() =>
            WithoutRedeemed(SweepOrder(DueForARound(Records.Values.Where(r => _burns.Contains(r.BaseBurnTxHash)), TimeUtil.GetTime())));

        [Fact]
        public async Task AHandlerWhoseRefundIsRefused_BecauseTheChainAlreadyHoldsOne_KeepsTheBurnWatched()
        {
            Globals.BridgeBurnRefundHeight = 1;
            Globals.ValidatorAddress = "xHandlerWithNoAccountHere"; // its refund transaction is not sent
            var execute = typeof(BurnExitConsensusService).GetMethod("ExecuteBurnRefund", BindingFlags.NonPublic | BindingFlags.Static)!;

            var refunded = TrackRefund(54, BurnExitStatus.ConsensusReached);
            RefundOnChain(refunded.BaseBurnTxHash, 995);
            await (Task)execute.Invoke(null, new object[] { refunded, VBTCBridgeRefundState.BelowSmallestExitReason })!;
            Assert.Equal(BurnExitStatus.Complete, refunded.Status);
            Assert.True(refunded.IsRefund);
            Assert.Equal(1_000, refunded.RedemptionSeenAtBlock);

            // One the chain has not refunded fails as before.
            var notRefunded = TrackRefund(55, BurnExitStatus.ConsensusReached);
            await (Task)execute.Invoke(null, new object[] { notRefunded, VBTCBridgeRefundState.BelowSmallestExitReason })!;
            Assert.Equal(BurnExitStatus.Failed, notRefunded.Status);
            Assert.False(notRefunded.IsRefund);
        }

        [Fact]
        public async Task ARecordOnceARefund_ThatBitcoinThenPaidAsAnExit_IsNotWatchedAsARefund()
        {
            Globals.IsChainSynced = true;
            Globals.BridgeBurnRefundHeight = 1;
            // This caster's refund was never mined: the burn goes back to a round.
            var record = TrackRefund(57, BurnExitStatus.Complete, r => { r.IsRefund = true; r.CompletionVfxTxHash = "refund-tx"; r.CompletionBroadcastAtBlock = 900; });
            await RetryUnminedPoolUnlocks(1_000);
            Assert.False(record.IsRefund);

            // That round paid it as a Bitcoin exit, and the chain's exit is complete.
            record.Status = BurnExitStatus.VfxTxCreated;
            record.IsRefund = true; // even were it left set
            VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState { BaseBurnTxHash = record.BaseBurnTxHash, ExitTxHash = "exit-tx", IsComplete = true });
            Assert.True(ConsumedAt(record.BaseBurnTxHash, "BTC_EXIT_COMPLETE", "report", 995));
            Assert.True(FollowRedemptionOnChain(record, 1_000));
            Assert.False(record.IsRefund);
            Assert.Equal(0, record.RedemptionSeenAtBlock); // not watched: Bitcoin has paid it

            VBTCBridgeConsumedBurn.GetCollection().DeleteAll();
            Assert.Equal(0, ReopenUnlocksTheChainLost(1_001, stateIsSettled: () => true));
            Assert.Equal(0, ReopenUnlocksTheChainLost(1_001 + RedemptionMissingBlocks, stateIsSettled: () => true));
            Assert.Equal(BurnExitStatus.Complete, record.Status);
        }

        /// <summary>
        /// A refund this caster sent, lost to a reorganisation before it was seen mined, together with whatever made the
        /// burn refundable: the record is made again, to a round that decides afresh whether the burn is refunded or paid.
        /// </summary>
        private async Task ARefundSentAndLostBeforeItWasSeenMined_IsMadeAgain(int n, Action<ProcessedBurnRecord> refundable, Action loseTheReason)
        {
            Globals.IsChainSynced = true;
            Globals.BridgeBurnRefundHeight = 1;
            var sent = TrackRefund(n, BurnExitStatus.Complete, r => { refundable(r); r.IsRefund = true; r.CompletionVfxTxHash = "refund-tx"; r.CompletionBroadcastAtBlock = 995; });
            Assert.NotNull(RefundReasonFor(sent, 1_001));

            // The replacement branch holds neither the refund nor what made the burn refundable.
            loseTheReason();
            Assert.Null(RefundReasonFor(sent, 1_001));

            Globals.LastBlock = new Block { Height = 995 + DroppedUnlockBlocks };
            await StuckCheck();

            Assert.NotEqual(BurnExitStatus.Complete, sent.Status); // not held as complete for good
            Assert.False(sent.IsRefund);
            Assert.Equal(0, sent.CompletionBroadcastAtBlock);
            Assert.Equal("", sent.CompletionVfxTxHash);
            Assert.Equal(995 + DroppedUnlockBlocks, sent.DetectedAtBlock); // made again at this height
        }

        [Fact]
        public async Task AMinPayoutRefundSent_LostWithItsFailedExitBeforeItWasSeenMined_IsMadeAgain()
        {
            var priorMinPayout = Globals.ExitMinPayoutHeight;
            Globals.ExitMinPayoutHeight = 1;
            try
            {
                string? burn = null;
                await ARefundSentAndLostBeforeItWasSeenMined_IsMadeAgain(58,
                    r =>
                    {
                        burn = r.BaseBurnTxHash;
                        r.Amount = 0.004M; // payable in size: refundable only because its exit failed below the holder's minimum
                        r.MinPayoutSats = 398_000;
                        VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState
                        {
                            BaseBurnTxHash = r.BaseBurnTxHash, ExitTxHash = "exit-tx", AmountSats = 400_000, MinPayoutSats = 398_000,
                            BtcTxHash = VBTCBridgeBtcExitState.FailedMarkerPrefix + "expired",
                        });
                        Assert.Equal(VBTCBridgeRefundState.MinPayoutExitFailedReason, RefundReasonFor(r, 1_001));
                    },
                    () => VBTCBridgeBtcExitState.GetCollection().DeleteAll());
            }
            finally { Globals.ExitMinPayoutHeight = priorMinPayout; }
        }

        [Fact]
        public async Task ABelowSmallestExitRefundSent_LostBeforeItWasSeenMined_IsMadeAgain()
        {
            // The reason holds by the burn's size; with refunds no longer taken at the next height it no longer does, and
            // the record is still followed by what this caster sent.
            await ARefundSentAndLostBeforeItWasSeenMined_IsMadeAgain(59,
                r => Assert.Equal(VBTCBridgeRefundState.BelowSmallestExitReason, RefundReasonFor(r, 1_001)),
                () => Globals.BridgeBurnRefundHeight = long.MaxValue);
        }

        [Theory]
        [InlineData("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4")]
        [InlineData("/Date(9999999999999999)/")] // the destination is whatever the burner wrote
        public async Task ARefundReadFromARecentBlock_ThatAReorganisationThenRemoves_IsVotedOnAgain(string destination)
        {
            var burn = Burn(56);
            var refundTx = new Transaction
            {
                Hash = "refund-tx", TransactionType = TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, FromAddress = "xCaster", ToAddress = "xCaster",
                Data = JsonConvert.SerializeObject(new { Function = "VBTCBridgeBurnRefund()", BaseBurnTxHash = burn, Destination = destination }),
            };
            BlockData.GetBlocks().Insert(new Block { Height = 990, Hash = "b990", Transactions = new List<Transaction> { refundTx } });
            RefundOnChain(burn, 990);
            await (Task)typeof(BurnExitConsensusService).GetMethod("CatchUpSync", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

            var record = ProcessedBurnForTests(burn);
            Assert.NotNull(record);
            Assert.Equal(BurnExitStatus.Complete, record!.Status);
            Assert.True(record.IsRefund);
            Assert.Equal(990, record.RedemptionSeenAtBlock);

            RefundRolledBack();
            Assert.Equal(0, ReopenUnlocksTheChainLost(1_001, stateIsSettled: () => true));
            Assert.Equal(1, ReopenUnlocksTheChainLost(1_001 + RedemptionMissingBlocks, stateIsSettled: () => true));
            Assert.Equal(BurnExitStatus.Pending, record.Status);
        }

        /// <summary>
        /// The stuck-exit lane runs beside the sweep's rounds. A round waiting a long time for its turn to execute looks stuck
        /// by its age, and the lane reset its record and started another round on it: it leaves a round still running here alone.
        /// </summary>
        [Fact]
        public async Task TheStuckExitLane_LeavesARoundStillRunningHereAlone()
        {
            Globals.IsChainSynced = true;
            var waiting = Track(61, BurnExitType.VfxPoolUnlock, BurnExitStatus.ConsensusReached, r => { r.HandlerCasterAddress = "xHandler"; r.ConsensusVotes.Add(new CasterConsensusVote()); });
            Globals.LastBlock = new Block { Height = 900 + 51 };
            var active = (System.Collections.Concurrent.ConcurrentDictionary<string, byte>)typeof(BurnExitConsensusService)
                .GetField("_activeRounds", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            Assert.True(active.TryAdd(waiting.BaseBurnTxHash, 0));
            try
            {
                Assert.True(RoundRunning(waiting.BaseBurnTxHash));
                await StuckCheck();
                Assert.Equal(BurnExitStatus.ConsensusReached, waiting.Status);       // untouched
                Assert.Equal("xHandler", waiting.HandlerCasterAddress);
                Assert.Single(waiting.ConsensusVotes);
            }
            finally { active.TryRemove(waiting.BaseBurnTxHash, out _); }

            await StuckCheck();                                                    // once it has returned, it is retried
            Assert.Equal("", waiting.HandlerCasterAddress);
        }

    }
}
