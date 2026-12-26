using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The holder of a burn asked for a higher fee rate for its exit, and a rewind removes that but not the exit: the payment
    /// signed at the raised fee pays less than the exit's transaction the chain still has, and from TakeoverPayoutBoundHeight
    /// does not settle it. Or the holder cancelled the exit, and the burn was given back on Base for that: a chain without the
    /// cancellation pays the exit as well. Every node holds what was asked and puts it back.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(true, 0, 60)]
        [InlineData(true, 600, 60)]                                                              // a mempool takes one of a few minutes no more
        [InlineData(true, 7_200, 60)]                                                            // and a block none of two hours
        [InlineData(true, 0, 5_000)]                                                             // more than the exit can bear: it keeps its transactions
        [InlineData(false, 0, 60)]
        public async Task ARateAskedForAnExit_ThatARewindRemoves_IsPutBack_AndThePaymentSignedAtIt_SettlesTheExit(bool putBack, long age, long asked)
        {
            var prior = (Globals.ExitHolderControlHeight, Globals.TakeoverPayoutBoundHeight, Globals.VreeActivationHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            var sent = new List<VfxTx>();
            try
            {
                (Globals.TakeoverPayoutBoundHeight, Globals.VreeActivationHeight) = (1, 1);
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = tx => { sent.Add(tx); return Task.CompletedTask; };

                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
                StateTreiStatusService.SetSynced(Tip);
                var slot = Tip;
                await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
                Assert.Equal(slot, StateSnapshotService.PickVerifiedSlotForRestore(slot)?.Height);

                var controls = new List<VfxTx>();
                foreach (var rate in new[] { 50, asked })
                {
                    controls.Add(await Mine(Control(burn, BtcWithdrawals.RateAction, rate)));
                    controls.Last().Timestamp -= age;
                    controls.Last().Build();
                    BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                }
                var raised = Part(burn, vault).Pins.Single(p => p.FeeRate == 50);

                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
                Globals.LastBlock = BlockchainData.GetBlockByHeight(slot)!;
                Assert.Equal(BtcWithdrawals.ExitFeeRate, Assert.Single(Part(burn, vault).Pins).FeeRate);
                Assert.Null(BtcWithdrawals.ExitControlOf(burn));
                Assert.Equal(2, SignedRequestCarry.Held().Count);

                if (putBack)
                {
                    // One control of a burn waits at a time, and they go in as the first chain had them: the lower rate before the higher.
                    foreach (var control in controls)
                    {
                        var back = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                        Assert.Equal((back, control.Data), (sent.Last().Hash, sent.Last().Data));
                        Assert.False(BtcAttestTxValidator.TooOldForPeers(sent.Last(), TimeUtil.GetTime()));
                        Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                        await Mine(TransactionData.GetPool().FindOne(x => x.Hash == back)!);
                        TransactionData.GetPool().DeleteManySafe(x => x.Hash == back);          // as applying its block does
                    }
                    Assert.Equal(new[] { BtcWithdrawals.ExitFeeRate, 50, 60 }.Where(r => r < 60 || asked == 60), Part(burn, vault).Pins.Select(p => p.FeeRate));
                    await SignedRequestCarry.ResubmitDueAsync();
                    Assert.Empty(SignedRequestCarry.Held());
                }
                await SignAndConfirm(raised);
                Assert.Equal(putBack ? VaultWithdrawalState.Settled : VaultWithdrawalState.Void, Part(burn, vault).State);
            }
            finally
            {
                (Globals.ExitHolderControlHeight, Globals.TakeoverPayoutBoundHeight, Globals.VreeActivationHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                SnapshotRestoreUtility.ClearStateDestroyed();
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// The validators give a burn back on Base for its holder's cancellation. Removed by a rewind it goes in again, before a
        /// rate the holder asked for earlier, and the exit is not taken; left off, the exit is taken and paid as well.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACancellationOfAnExit_ThatARewindRemoves_IsPutBack_AndTheExitIsNotPaidAsWell(bool putBack)
        {
            var prior = (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                var (vault, lockId, burn) = await AHoldersBurn();
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
                StateTreiStatusService.SetSynced(Tip);
                var slot = Tip;
                await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
                await Mine(Control(burn, BtcWithdrawals.RateAction, 50));
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                var cancellation = await Mine(Control(burn, BtcWithdrawals.CancelAction));
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                Assert.True(BtcWithdrawals.ExitCancelledByHolder(burn, Tip));

                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
                Globals.LastBlock = BlockchainData.GetBlockByHeight(slot)!;
                Assert.Null(BtcWithdrawals.ExitControlOf(burn));
                Assert.Equal(2, SignedRequestCarry.Held().Count);
                if (putBack)
                {
                    var back = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                    var waiting = TransactionData.GetPool().FindOne(x => x.Hash == back)!;
                    Assert.Equal(cancellation.Data, waiting.Data);
                    await Mine(waiting);
                    TransactionData.GetPool().DeleteAll();
                    await SignedRequestCarry.ResubmitDueAsync();
                    Assert.Empty(SignedRequestCarry.Held());
                }
                Assert.Equal(putBack, BtcWithdrawals.ExitCancelledByHolder(burn, Tip));
                var (taken, why) = await Verify(HoldersExit(burn, (lockId, vault, 0.004M)), Tip + 1);
                Assert.Equal(!putBack, taken);
                if (putBack) Assert.Contains("cancelled", why);
            }
            finally
            {
                (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                SnapshotRestoreUtility.ClearStateDestroyed();
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// A rate asked before its exit was on the chain, or removed with it, goes in only after the exit: recorded before, the exit
        /// would start at the last of them. The new chain takes the exit at the rule's rate, then each rate as the first chain had it.
        /// </summary>
        [Fact]
        public async Task RatesRemovedWithTheirExit_GoInAfterIt_AndThePaymentSignedAtOne_SettlesTheExit()
        {
            var prior = (Globals.ExitHolderControlHeight, Globals.TakeoverPayoutBoundHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                Globals.TakeoverPayoutBoundHeight = 1;
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                var (vault, lockId, burn) = await AHoldersBurn();
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
                StateTreiStatusService.SetSynced(Tip);
                var slot = Tip;
                await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
                var exit = HoldersExit(burn, (lockId, vault, 0.004M));
                foreach (var tx in new[] { exit, Control(burn, BtcWithdrawals.RateAction, 50), Control(burn, BtcWithdrawals.RateAction, 5_000) })
                {
                    await Mine(tx);
                    BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                }
                var signed = Part(burn, vault).Pins.Single(p => p.FeeRate == 50);
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
                Globals.LastBlock = BlockchainData.GetBlockByHeight(slot)!;

                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                Assert.All(SignedRequestCarry.Held(), h => Assert.Equal((false, "its exit is not on this chain yet"), (h.Reported, h.LastRefusal)));
                await Mine(exit);
                foreach (var _ in new[] { 50, 5_000 })
                {
                    var back = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                    await Mine(TransactionData.GetPool().FindOne(x => x.Hash == back)!);
                    TransactionData.GetPool().DeleteAll();
                }
                Assert.Equal(new[] { BtcWithdrawals.ExitFeeRate, 50 }, Part(burn, vault).Pins.Select(p => p.FeeRate));
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());
                await SignAndConfirm(signed);
                Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault).State);
            }
            finally
            {
                (Globals.ExitHolderControlHeight, Globals.TakeoverPayoutBoundHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                SnapshotRestoreUtility.ClearStateDestroyed();
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// The holder asked for a higher rate on the new chain before the held one is back, and the held one is taken no more. Where the
        /// exit has a transaction at the higher rate, the held one is let go; where it cannot bear it, the payment signed at the
        /// held one is not the exit's own: it stays held, and the operator is told at once.
        /// </summary>
        [Theory]
        [InlineData(60, true)]
        [InlineData(5_000, false)]
        public async Task AHeldRate_BehindAHigherOne_IsLetGo_OnlyWhenTheExitHasATransactionAtIt(long higher, bool letGo)
        {
            var prior = (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                Assert.Equal(1, SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { Control(burn, BtcWithdrawals.RateAction, 50) } } }));
                await Mine(Control(burn, BtcWithdrawals.RateAction, higher));
                Assert.Equal(letGo ? 2 : 1, Part(burn, vault).Pins.Count);

                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                Assert.Equal(letGo, SignedRequestCarry.Held().Count == 0);
                if (letGo) return;
                var held = Assert.Single(SignedRequestCarry.Held());
                Assert.True(held.Reported);
                Assert.Contains("asked for 5000 sat/vB already", held.LastRefusal);
                // One the exit cannot bear either was never signed: nothing is lost with it.
                Assert.True(BtcWithdrawals.ExitControlStands(BtcWithdrawals.ParseExitControl(Control(burn, BtcWithdrawals.RateAction, 4_900).Data, Tip)!));
            }
            finally
            {
                (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// A held rate is let go once the exit is cancelled, paid, or its burn refunded, and not for a lower one; a cancellation not
        /// for a rate. Once the exit has its transactions on coins no chain takes the cancellation, and the operator is told at
        /// once. A node that sends only its wallet's own sends none of them, and lets them go as well.
        /// </summary>
        [Fact]
        public async Task AHeldControl_IsLetGo_OnceTheExitNeedsItNoMore()
        {
            var prior = (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                var (vault, lockId, burn) = await AHoldersBurn();
                VfxTx Asked(long rate) => Control(burn, BtcWithdrawals.RateAction, rate);
                int Hold(VfxTx tx) => SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { tx } } });
                bool Stands(VfxTx tx) => BtcWithdrawals.ExitControlStands(BtcWithdrawals.ParseExitControl(tx.Data, Tip)!);
                var cancellation = Control(burn, BtcWithdrawals.CancelAction);

                Assert.Equal(1, Hold(Asked(50)));
                await Mine(Asked(40));
                Assert.Equal((false, false, false), (Stands(Asked(40)), Stands(Asked(50)), Stands(cancellation)));
                await SignedRequestCarry.OwnPassAsync();
                Assert.Single(SignedRequestCarry.Held());
                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                Assert.True(Stands(cancellation));
                await SignedRequestCarry.OwnPassAsync();
                Assert.Empty(SignedRequestCarry.Held());

                var other = NewBurn();
                AttestHoldersBurn(other);
                Assert.Equal(1, Hold(Control(other, BtcWithdrawals.RateAction, 50)));
                Assert.Equal(1, Hold(Control(other, BtcWithdrawals.CancelAction)));
                await Mine(HoldersExit(other, (lockId, vault, 0.004M)));
                await Mine(Control(other, BtcWithdrawals.RateAction, 40));
                Assert.Equal((true, false), (Stands(Control(other, BtcWithdrawals.RateAction, 40)), Stands(Control(other, BtcWithdrawals.RateAction, 50))));
                await SignedRequestCarry.OwnPassAsync();
                Assert.Empty(TransactionData.GetPool().FindAll());
                Assert.Equal(2, SignedRequestCarry.Held().Count);
                Assert.Single(await SignedRequestCarry.ResubmitDueAsync());                     // the rate; the cancellation comes too late
                TransactionData.GetPool().DeleteAll();
                var late = Assert.Single(SignedRequestCarry.Held(), h => h.Reported);
                Assert.Contains("can no longer be cancelled", late.LastRefusal);
                await SignAndConfirm(Part(other, vault).Pins.Last(p => !p.Dead));
                Assert.True(Record(other).IsComplete);
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally
            {
                (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                TransactionData.GetPool().DeleteAll();
            }
        }
    }
}
