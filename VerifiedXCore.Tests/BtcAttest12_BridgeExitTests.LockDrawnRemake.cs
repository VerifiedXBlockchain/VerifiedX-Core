using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A handler's transaction for a burn that another applied transaction has drawn a lock from can no longer be mined.
    /// The stuck-exit check made it again only after its threshold, and this node's mempool, still holding the stale copy,
    /// refused the new one. Now each check finds such a burn, takes the node's own copy out of its mempool and makes the
    /// burn again: with the round's votes while they still serve, after a new round otherwise. A pool unlock and an exit on
    /// watched vaults alike; a burn whose locks still hold its parts is left alone. And the check that makes an unlock
    /// again after its threshold takes the stale copy out first. Driven through the stuck-exit check.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static ConcurrentDictionary<string, ProcessedBurnRecord> TrackedBurns =>
            (ConcurrentDictionary<string, ProcessedBurnRecord>)typeof(BurnExitConsensusService)
                .GetField("_processedBurns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        private static Task TheStuckExitCheck() =>
            (Task)typeof(BurnExitConsensusService).GetMethod("CheckForStuckExits", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

        private static VfxTx? Pooled(string hash) => TransactionData.GetPool().FindOne(t => t.Hash == hash);

        private static List<VfxTx> PooledFor(string burn) => TransactionData.GetPool().FindAll()
            .Where(t => t.Data != null && t.Data.Contains(burn, StringComparison.Ordinal)).ToList();

        private static List<PoolUnlockAllocation> AllocationsIn(VfxTx tx) =>
            JObject.Parse(tx.Data!)["Allocations"]!.ToObject<List<PoolUnlockAllocation>>()!;

        private static List<string> VoteSignaturesIn(VfxTx tx) =>
            JObject.Parse(tx.Data!)["CasterConsensusVotes"]!.Select(v => v["Signature"]!.ToString()).ToList();

        /// <summary>
        /// A vault with two locks of 0.003, and this node as a block caster and the handler, with no way to
        /// read Base (a new round's look-up of the burn waits). Runs <paramref name="work"/> with the vault and the locks;
        /// the burns it tracks are forgotten afterwards.
        /// </summary>
        private async Task WithTwoLocks(Func<string, string, string, List<string>, Task> work)
        {
            await Start();
            SeatTheCommittee();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var first = await Lock(vault.Uid, 0.003M);
            var second = await Lock(vault.Uid, 0.003M);
            var tracked = new List<string>();
            var priorCaster = Globals.IsBlockCaster;
            var priorBound = Globals.BridgeVotesBoundToAttemptHeight;
            try
            {
                await AsTheHandler(async () =>
                {
                    Globals.IsBlockCaster = true;
                    BaseBridgeService.BurnEventsForTests = null;
                    await work(vault.Uid, first, second, tracked);
                    return true;
                });
            }
            finally
            {
                foreach (var burn in tracked) TrackedBurns.TryRemove(burn, out _);
                Globals.IsBlockCaster = priorCaster;
                Globals.BridgeVotesBoundToAttemptHeight = priorBound;
            }
        }

        /// <summary>An exit to VFX of 0.002 the committee voted for, sent by this node as its handler: its unlock in the mempool.</summary>
        private async Task<(ProcessedBurnRecord Record, VfxTx Sent)> SentUnlock(List<string> tracked)
        {
            var record = VfxExitRecord(NewBurn(), 200_000, _holder.Address);
            record.DetectedAtBlock = Tip;
            HoldVotesForTheRoundNow(record);
            TrackedBurns[record.BaseBurnTxHash] = record;
            tracked.Add(record.BaseBurnTxHash);
            await ExecuteExitTransaction(record);
            Assert.Equal(BurnExitStatus.Complete, record.Status);
            var sent = Pooled(record.CompletionVfxTxHash);
            Assert.NotNull(sent);
            return (record, sent!);
        }

        /// <summary>Another exit drawing <paramref name="amount"/> from <paramref name="lockId"/> is mined.</summary>
        private async Task AnotherUnlockDraws(string lockId, string vault, decimal amount) =>
            await Mine(VotedPoolUnlock(NewKey(), (lockId, vault, amount)));

        [Fact]
        public async Task AnUnlockWhoseLockAnotherTransactionDrew_IsMadeAgainAtTheNextCheck_WithTheRoundsVotes()
        {
            await WithTwoLocks(async (vault, first, second, tracked) =>
            {
                var (record, stale) = await SentUnlock(tracked);
                var planned = Assert.Single(AllocationsIn(stale)).LockId; // planned from one lock
                var votes = VoteSignaturesIn(stale);

                // Another applied transaction draws that lock below what the unlock takes from it, a block after it was sent.
                await AnotherUnlockDraws(planned, vault, 0.002M);
                var check = TheStuckExitCheck(); // holds the turn until the new unlock is in a block

                VfxTx? remade = null;
                try
                {
                    for (var i = 0; i < 100 && remade == null; i++)
                    {
                        remade = record.CompletionVfxTxHash is { Length: > 0 } sentHash && sentHash != stale.Hash ? Pooled(sentHash) : null;
                        if (remade == null) await Task.Delay(100);
                    }
                    Assert.NotNull(remade);
                    Assert.Null(Pooled(stale.Hash));                          // this node's stale copy is gone
                    Assert.Single(PooledFor(record.BaseBurnTxHash));
                    Assert.Equal(remade!.Hash, record.CompletionVfxTxHash);
                    Assert.Equal(BurnExitStatus.Complete, record.Status);
                    Assert.Equal(votes, VoteSignaturesIn(remade));            // the round's votes, used again
                    Assert.All(AllocationsIn(remade), a => Assert.True(VBTCBridgeLockState.GetByLockId(a.LockId)!.RemainingAmount >= a.UnlockAmount));

                    // And the new unlock is taken in a block.
                    await Mine(remade);
                    Globals.MemBlocks[remade.Hash] = Tip; // as committing the block records its transactions
                }
                finally
                {
                    await check;
                    if (remade != null) Globals.MemBlocks.TryRemove(remade.Hash, out _);
                }
                Assert.True(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(record.BaseBurnTxHash));
            });
        }

        [Fact]
        public async Task AnUnlockWhoseLockAnotherTransactionDrew_GoesToANewRound_WhenItsVotesAreTooOldToBeTaken()
        {
            await WithTwoLocks(async (vault, first, second, tracked) =>
            {
                var (record, stale) = await SentUnlock(tracked);
                await AnotherUnlockDraws(Assert.Single(AllocationsIn(stale)).LockId, vault, 0.002M);

                // Votes bound to their attempt, and the round's past the age admission takes.
                Globals.BridgeVotesBoundToAttemptHeight = Tip + 1;
                record.ConsensusVotes.ForEach(v => v.Timestamp = TimeUtil.GetTime() - BridgeCasterConsensus.VoteMaxAgeSeconds);
                await TheStuckExitCheck();

                Assert.Null(Pooled(stale.Hash));
                Assert.Empty(PooledFor(record.BaseBurnTxHash));   // nothing sent on the old votes
                Assert.Empty(record.ConsensusVotes);              // a new round was held: the votes given up
                Assert.Equal("", record.HandlerCasterAddress);
                Assert.Equal("", record.CompletionVfxTxHash);
                Assert.Equal(BurnExitStatus.Pending, record.Status); // its look-up of the burn on Base waits
                Assert.True(record.NextAttemptAt > 0);
            });
        }

        /// <summary>
        /// A node that has left the committee does not make its unlock again, whether a lock it draws was drawn by another
        /// or it was never mined: the new round it would hold could elect no handler, and the burn would stay pending here.
        /// </summary>
        [Fact]
        public async Task AnUnlockOfANodeThatIsNoLongerACaster_IsNotMadeAgain()
        {
            await WithTwoLocks(async (vault, first, second, tracked) =>
            {
                var (record, stale) = await SentUnlock(tracked);
                await AnotherUnlockDraws(Assert.Single(AllocationsIn(stale)).LockId, vault, 0.002M);
                Assert.True(SentPlanLostALock(record));
                Globals.IsBlockCaster = false;

                await TheStuckExitCheck();
                await RetryUnminedPoolUnlocks(record.CompletionBroadcastAtBlock + 1_000);   // long past the threshold
                Assert.Equal(BurnExitStatus.Complete, record.Status);
                Assert.Equal(stale.Hash, record.CompletionVfxTxHash);
                Assert.NotNull(Pooled(stale.Hash));
                Assert.NotEmpty(record.ConsensusVotes);
            });
        }

        [Fact]
        public async Task AnUnlockWhoseLocksStillHoldItsParts_IsLeftAlone()
        {
            await WithTwoLocks(async (vault, first, second, tracked) =>
            {
                var (untouched, untouchedTx) = await SentUnlock(tracked);
                await TheStuckExitCheck();

                // Drawn, but still holding the part the unlock takes from it (0.0025 left of 0.003, 0.002 taken).
                await AnotherUnlockDraws(Assert.Single(AllocationsIn(untouchedTx)).LockId, vault, 0.0005M);
                await TheStuckExitCheck();

                Assert.NotNull(Pooled(untouchedTx.Hash));
                Assert.Equal(untouchedTx.Hash, untouched.CompletionVfxTxHash);
                Assert.Equal(BurnExitStatus.Complete, untouched.Status);
                Assert.Single(PooledFor(untouched.BaseBurnTxHash));
                await Mine(untouchedTx); // and it is still mined

                // Mined, its lock reads short of the part it took: the burn is redeemed, so nothing is made again.
                await TheStuckExitCheck();
                Assert.Equal(untouchedTx.Hash, untouched.CompletionVfxTxHash);
                Assert.Equal(BurnExitStatus.Complete, untouched.Status);
                Assert.Single(PooledFor(untouched.BaseBurnTxHash));
            });
        }

        /// <summary>
        /// An exit to Bitcoin of 0.002 on watched vaults, as its handler left it when it was not mined in time: voted for,
        /// sent from <paramref name="lockId"/> as ExecuteBtcExit sends it, waiting in the mempool.
        /// </summary>
        private async Task<(ProcessedBurnRecord Record, string Hash)> SentWatchedExit(string vault, string lockId, List<string> tracked)
        {
            var record = BtcExitRecord(NewBurn(), 200_000, BtcDest);
            record.DetectedAtBlock = Tip;
            HoldVotesForTheRoundNow(record);
            TrackedBurns[record.BaseBurnTxHash] = record;
            tracked.Add(record.BaseBurnTxHash);
            var plan = new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault, UnlockAmount = 0.002M } };
            var (sent, hash) = await VBTCService.CreateBridgeExitToBTCTx(Caster.Address, record.Amount, record.BtcDestination, record.BaseBurnTxHash, plan, null,
                record.ConsensusVotes, minPayoutSats: VBTCService.NextBlockHeight >= Globals.ExitMinPayoutHeight ? record.MinPayoutSats : 0,
                baseBurner: VBTCService.NextBlockHeight >= Globals.ExitPartRefundHeight ? record.BurnerAddress : "");
            Assert.True(sent, hash);
            record.Status = BurnExitStatus.VfxTxCreated;
            record.CompletionVfxTxHash = hash;
            record.AllocationsJson = JsonConvert.SerializeObject(plan);
            record.SentPlan = plan;
            return (record, hash);
        }

        [Fact]
        public async Task AnExitOnWatchedVaultsWhoseLockAnotherTransactionDrew_IsMadeAgainAtTheNextCheck()
        {
            await WithTwoLocks(async (vault, first, second, tracked) =>
            {
                var (record, hash) = await SentWatchedExit(vault, first, tracked);

                // Its lock untouched, the check leaves it.
                await TheStuckExitCheck();
                Assert.NotNull(Pooled(hash));
                Assert.Equal(BurnExitStatus.VfxTxCreated, record.Status);

                // Another transaction draws the lock; the round's votes have aged, so a new round is held.
                await AnotherUnlockDraws(first, vault, 0.002M);
                Globals.BridgeVotesBoundToAttemptHeight = Tip + 1;
                record.ConsensusVotes.ForEach(v => v.Timestamp = TimeUtil.GetTime() - BridgeCasterConsensus.VoteMaxAgeSeconds);
                await TheStuckExitCheck();

                Assert.Null(Pooled(hash));
                Assert.Empty(PooledFor(record.BaseBurnTxHash));
                Assert.Empty(record.ConsensusVotes);
                Assert.Equal("", record.CompletionVfxTxHash);
                Assert.Equal(BurnExitStatus.Pending, record.Status);
            });
        }

        /// <summary>
        /// From Globals.ExitMinPayoutHeight a Bitcoin exit's vote signs the holder's least payout too. Votes a round signed
        /// before that height do not count for an exit sent after it: the exit made again past it is not sent on them, and
        /// the burn goes to a new round rather than being given up.
        /// </summary>
        [Fact]
        public async Task AnExitWhoseVotesWereSignedBeforeAHeightThatChangesTheVote_GoesToANewRound_AndIsNotGivenUp()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            try
            {
                await WithTwoLocks(async (vault, first, second, tracked) =>
                {
                    Globals.BridgeBurnBindingHeight = 1;          // admission checks the exit's votes against what they sign
                    Globals.ExitMinPayoutHeight = long.MaxValue;  // the round's votes are signed without the least payout
                    var (record, hash) = await SentWatchedExit(vault, first, tracked);

                    // The lock is drawn in the block from which the vote signs the least payout; the votes are still young.
                    Globals.ExitMinPayoutHeight = Tip + 1;
                    await AnotherUnlockDraws(first, vault, 0.002M);
                    Assert.True(Tip >= Globals.ExitMinPayoutHeight);
                    await TheStuckExitCheck();

                    Assert.Null(Pooled(hash));
                    Assert.Empty(PooledFor(record.BaseBurnTxHash));       // nothing sent on votes admission would refuse
                    Assert.NotEqual(BurnExitStatus.Failed, record.Status);
                    Assert.Equal(BurnExitStatus.Pending, record.Status);  // a new round: its look-up of the burn on Base waits
                    Assert.Empty(record.ConsensusVotes);
                    Assert.Equal("", record.CompletionVfxTxHash);
                });
            }
            finally { Globals.BridgeBurnBindingHeight = priorBinding; }
        }

        [Fact]
        public async Task AnUnlockMadeAgainAfterTheThreshold_TakesItsStaleCopyOutFirst_SoItsNextTransactionIsSent()
        {
            await WithTwoLocks(async (vault, first, second, tracked) =>
            {
                var (record, stale) = await SentUnlock(tracked);
                record.CompletionBroadcastAtBlock = Tip - 51; // never mined, past the threshold, still in this node's mempool
                await TheStuckExitCheck();

                Assert.Null(Pooled(stale.Hash));
                Assert.Equal(BurnExitStatus.Pending, record.Status); // put to a new round

                // That round's votes: the unlock is sent, not refused by this node's own mempool and planned again.
                HoldVotesForTheRoundNow(record);
                await ExecuteExitTransaction(record);
                Assert.Equal(BurnExitStatus.Complete, record.Status);
                Assert.Equal(record.CompletionVfxTxHash, Assert.Single(PooledFor(record.BaseBurnTxHash)).Hash);
            });
        }
    }
}
