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
    /// does not settle it. Every node holds what was asked and puts it back.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(true, 0)]
        [InlineData(true, 7_200)]                                                                // asked two hours before: sent under a new time
        [InlineData(false, 0)]
        public async Task ARateAskedForAnExit_ThatARewindRemoves_IsPutBack_AndThePaymentSignedAtIt_SettlesTheExit(bool putBack, long age)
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

                var control = await Mine(Control(burn, BtcWithdrawals.RateAction, 50));
                control.Timestamp -= age;
                control.Build();
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                await Mine(Control(burn, BtcWithdrawals.RateAction, 60));
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                var raised = Part(burn, vault).Pins.Single(p => p.FeeRate == 50);

                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
                Globals.LastBlock = BlockchainData.GetBlockByHeight(slot)!;
                Assert.Equal(BtcWithdrawals.ExitFeeRate, Assert.Single(Part(burn, vault).Pins).FeeRate);
                Assert.Null(BtcWithdrawals.ExitControlOf(burn));
                Assert.Equal(2, SignedRequestCarry.Held().Count);

                if (putBack)
                {
                    // One control of a burn waits at a time: the first goes in, and the other once it is mined.
                    var first = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                    Assert.Equal(first, Assert.Single(sent).Hash);
                    Assert.Equal(age == 0, first == control.Hash);
                    Assert.Equal(control.Data, sent[0].Data);
                    Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                    await Mine(TransactionData.GetPool().FindOne(x => x.Hash == first)!);
                    TransactionData.GetPool().DeleteManySafe(x => x.Hash == first);             // as applying its block does
                    Assert.Equal(50, Part(burn, vault).Pins.Last(p => !p.Dead).FeeRate);
                    var second = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                    Assert.Single(SignedRequestCarry.Held());
                    await Mine(TransactionData.GetPool().FindOne(x => x.Hash == second)!);
                    TransactionData.GetPool().DeleteManySafe(x => x.Hash == second);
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
        /// A cancellation is not held: it is taken only while nothing of the exit is fixed on coins, so nothing is signed that needs
        /// it. A held rate is let go once the exit is cancelled, paid, or its burn refunded, and not for a lower one.
        /// </summary>
        [Fact]
        public async Task AHeldRate_IsLetGo_OnceTheExitNeedsItNoMore_AndACancellationIsNotHeld()
        {
            var prior = (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                var (vault, lockId, burn) = await AHoldersBurn();
                VfxTx Asked(long rate) => Control(burn, BtcWithdrawals.RateAction, rate);
                int Hold(VfxTx tx) => SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { tx } } });
                Assert.Equal(0, Hold(Control(burn, BtcWithdrawals.CancelAction)));

                Assert.Equal(1, Hold(Asked(50)));
                await Mine(Asked(40));
                Assert.False(BtcWithdrawals.ExitRateStands(BtcWithdrawals.ParseExitControl(Asked(50).Data, Tip)!));
                Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                TransactionData.GetPool().DeleteAll();
                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());

                var other = NewBurn();
                AttestHoldersBurn(other);
                Assert.Equal(1, Hold(Control(other, BtcWithdrawals.RateAction, 50)));
                await Mine(HoldersExit(other, (lockId, vault, 0.004M)));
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
