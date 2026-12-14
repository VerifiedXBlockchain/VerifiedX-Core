using System;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>
        /// A restarted caster takes up the watched exits the chain holds failed, to make them again; one whose burn the chain
        /// has refunded is finished, and is not taken up (a round for each refunded exit held the caster for hours).
        /// </summary>
        [Fact]
        public async Task ARestartedCaster_DoesNotTakeUpAFailedExitWhoseBurnIsRefunded()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            await Mine(Request(vault.Uid, 0.001M));   // holds the vault's only coin: the exit cannot be pinned
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            await Apply(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
            Assert.True(Record(burn).IsFailedRecord);
            Assert.Equal(1, BurnExitConsensusService.ReloadUnfinishedWatchedExits(Tip));

            Assert.True(VBTCBridgeRefundState.TryInsert(new VBTCBridgeRefundState
            {
                RefundId = burn, BaseBurnTxHash = burn, BaseBurner = "0xburner", AmountSats = 400_000,
                Reason = VBTCBridgeRefundState.BelowSmallestExitReason, VfxTxHash = "refund-tx", VfxHeight = Tip,
            }));
            Assert.Equal(0, BurnExitConsensusService.ReloadUnfinishedWatchedExits(Tip));

            // It is held as the refund the chain carries, and watched like one: if a reorganisation removes the refund, the
            // burn goes to a new round rather than staying unpaid.
            var held = BurnExitConsensusService.ProcessedBurnForTests(burn)!;
            Assert.Equal(BurnExitConsensusService.BurnExitStatus.Complete, held.Status);
            Assert.True(held.IsRefund);
            Assert.Equal(Tip, held.RedemptionSeenAtBlock);
            Assert.Equal(0, BurnExitConsensusService.ReopenUnlocksTheChainLost(Tip + 1, _ => false, _ => false, () => true));      // missing: noted
            Assert.Equal(1, BurnExitConsensusService.ReopenUnlocksTheChainLost(Tip + 1 + BurnExitConsensusService.RedemptionMissingBlocks, _ => false, _ => false, () => true));
            Assert.Equal(BurnExitConsensusService.BurnExitStatus.Pending, held.Status);
            Assert.False(held.IsRefund);
        }

        /// <summary>
        /// The retries of exits that stopped run in a lane of their own: a turn of the loop starts new burns' rounds while
        /// the lane is still busy (it ran first and held them all), and the lane runs one turn at a time.
        /// </summary>
        [Fact]
        public async Task StuckExitRetries_DoNotHoldUpRoundsForNewBurns()
        {
            var release = new TaskCompletionSource();
            var stuckRuns = 0;
            var pendingRuns = 0;
            Func<Task> stuck = async () => { Interlocked.Increment(ref stuckRuns); await release.Task; };
            Func<Task> pending = () => { Interlocked.Increment(ref pendingRuns); return Task.CompletedTask; };

            var first = BurnExitConsensusService.ConsensusTick(stuck, pending);
            Assert.True(await Task.WhenAny(first, Task.Delay(5_000)) == first, "the turn waited for the stuck-exit lane");
            for (var i = 0; i < 100 && stuckRuns == 0; i++) await Task.Delay(10);    // the lane has started
            await BurnExitConsensusService.ConsensusTick(stuck, pending);
            Assert.Equal(2, pendingRuns);
            Assert.Equal(1, stuckRuns);                                                  // one lane turn at a time

            release.SetResult();
            for (var i = 0; i < 100 && !LaneIdle(); i++) await Task.Delay(10);        // the first turn has ended
            await BurnExitConsensusService.ConsensusTick(stuck, pending);
            for (var i = 0; i < 100 && stuckRuns < 2; i++) await Task.Delay(10);
            Assert.Equal(2, stuckRuns);                                                  // the next turn once it ended

            static bool LaneIdle() => typeof(BurnExitConsensusService).GetField("_stuckExitLane", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .GetValue(null) is not Task lane || lane.IsCompleted;
        }
    }
}
