using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A split exit whose part on vault X pays the address X's re-key gives it. From
    /// Globals.WithdrawalOwnScriptAttributionHeight that part is closed void as never payable and its lock comes back, and the
    /// exit completes on its other part. The burner's vBTC.b behind X's part was burned on Base and X's satoshis left no vault
    /// for it: from Globals.ExitPartUnpaidRefundHeight, with the exit naming its burner, the part is refunded to the burner, as
    /// a part refunded by rule is (VBTCBridgeRefundState "{burn}#{vault}"). Below it nothing is refunded.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private const string Burner549 = "0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        public enum OwnVaultPartEnd { OtherPaidFirst, OwnConfirmsFirst, OwnVoidedElsewhere }

        [Theory]
        [InlineData(OwnVaultPartEnd.OtherPaidFirst, true)]
        [InlineData(OwnVaultPartEnd.OwnConfirmsFirst, true)]
        [InlineData(OwnVaultPartEnd.OwnVoidedElsewhere, true)]
        [InlineData(OwnVaultPartEnd.OtherPaidFirst, false)]
        [InlineData(OwnVaultPartEnd.OwnConfirmsFirst, false)]
        [InlineData(OwnVaultPartEnd.OwnVoidedElsewhere, false)]
        public async Task ATwoVaultExit_WhosePartToItsOwnVaultIsClosedAsNeverPayable_RefundsThatPartToTheBurner(OwnVaultPartEnd end, bool fromTheHeight)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight);
            Globals.ExitPartTakeoverHeight = H1;   // the gates as on testnet from 261,100
            Globals.ExitPartRefundHeight = H1;
            Globals.ExitPartUnpaidRefundHeight = fromTheHeight ? H1 : long.MaxValue;
            try
            {
                await WithATwoVaultExitToTheNextKey(true, async e =>
                {
                    BtcAttestRules.ExitReopenBurialBlocksOverride = 0; // reset in Dispose
                    Assert.Equal(Burner549, VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!.BaseBurner);
                    switch (end)
                    {
                        case OwnVaultPartEnd.OtherPaidFirst:
                            await SignAndConfirm(e.YPin);
                            await SignAndConfirm(e.XPin);
                            break;
                        case OwnVaultPartEnd.OwnConfirmsFirst:
                            await SignAndConfirm(e.XPin);
                            await SignAndConfirm(e.YPin);
                            break;
                        case OwnVaultPartEnd.OwnVoidedElsewhere:
                            await SignAndConfirm(e.YPin);
                            var coin = e.XPin.Inputs.Single();
                            var elsewhere = Pay(new[] { new OutPoint(uint256.Parse(coin[..64]), uint.Parse(coin[65..])) }, (e.XNewKey, 1_000_000 - 5_000));
                            await Report(_btc.Mine(elsewhere));
                            break;
                    }

                    // Well past every window: the exit's 360 blocks, the burial and the refund wait, several 30-block looks.
                    var requested = Part(e.XRef).RequestVfxHeight;
                    for (var i = 0; i < 4; i++) await Deposit(e.YScript, 10_000);
                    var through = requested + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 4 * BtcAttestRules.TakeRetryBlocks;
                    for (var look = (Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks; look <= through; look += BtcAttestRules.TakeRetryBlocks)
                        await AdvanceTo(look);

                    var x = Part(e.XRef);
                    var y = Part(e.YRef);
                    var record = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                    var refund = VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(e.Burn, e.X));
                    var state = $"X={x.State} (refundedAt={x.ExitRefundedAtVfxHeight}, reopenedAt={x.ReopenedAtBitcoinHeight}, why={x.WaitingReason}); Y={y.State}; " +
                                $"exit complete={record.IsComplete} failed={record.IsFailedRecord} btc={record.BtcTxHash}; burn consumed={VBTCBridgeConsumedBurn.IsConsumed(e.Burn)}; " +
                                $"X lock drawn={VBTCBridgeLockState.GetByLockId(e.XLock)!.UnlockedAmountSats}; Y lock drawn={VBTCBridgeLockState.GetByLockId(e.YLock)!.UnlockedAmountSats}; " +
                                $"refunds={VBTCBridgeRefundState.GetCollection().Count()}; X settled exit sats={BtcAttestStore.Total(e.X).SettledExitSats}";

                    Assert.True(VaultWithdrawalState.Settled == y.State, state);
                    Assert.True(VBTCBridgeConsumedBurn.IsConsumed(e.Burn), state);
                    Assert.True(record.IsComplete && !record.IsFailedRecord, state);
                    Assert.True(VaultWithdrawalState.Void == x.State, state);
                    Assert.True(0 == BtcAttestStore.Total(e.X).SettledExitSats, state);           // nothing left X for the burner
                    Assert.True(0 == VBTCBridgeLockState.GetByLockId(e.XLock)!.UnlockedAmountSats, state); // X's lock given back once
                    Assert.True(200_000 == VBTCBridgeLockState.GetByLockId(e.XLock)!.RemainingAmountSats, state);
                    Assert.True(200_000 == VBTCBridgeLockState.GetByLockId(e.YLock)!.UnlockedAmountSats, state); // paid out
                    Assert.True(x.Pins.All(p => p.Dead), state);                                     // nothing of X's can pay the holder
                    Assert.Equal(e.YPin.Txid, record.BtcTxHash);
                    if (!fromTheHeight)
                    {
                        Assert.True(refund == null, state);
                        Assert.True(0 == x.ExitRefundedAtVfxHeight, state);
                        return;
                    }
                    // X's satoshis go back to the burner, once.
                    Assert.True(refund != null, "no refund recorded for X's part: " + state);
                    Assert.Equal($"{e.Burn}#{e.X}", refund!.RefundId);
                    Assert.Equal(Burner549, refund.BaseBurner);
                    Assert.Equal(200_000, refund.AmountSats);
                    Assert.Equal(VBTCBridgeRefundState.ExitPartUnpaidReason, refund.Reason);
                    Assert.True(x.ExitRefundedAtVfxHeight > 0, state);
                    Assert.Equal(x.ExitRefundedAtVfxHeight, refund.VfxHeight);
                    Assert.Single(VBTCBridgeRefundState.GetCollection().FindAll());
                }, burner: Burner549);
            }
            finally { (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight) = prior; }
        }

        /// <summary>
        /// X's own transaction confirms while Y's part is pinned, then Y's coin is spent by another transaction and Y's vault has
        /// no coin left. From the height X's part is refunded when it is closed, so the exit is paying: Y's part is reopened and
        /// waits past the exit's window without the exit being failed (made again, X's share would be paid on top of its
        /// refund), and once its Bitcoin wait is over it is refunded too. Below the height nothing is refunded and the exit fails
        /// by rule at its window, its locks back (as without a burner).
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATwoVaultExit_WhosePartToItsOwnVaultIsRefunded_IsNeverFailed_ItsOtherUnpaidPartIsRefundedToo(bool fromTheHeight)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight);
            Globals.ExitPartTakeoverHeight = H1;
            Globals.ExitPartRefundHeight = H1;
            Globals.ExitPartUnpaidRefundHeight = fromTheHeight ? H1 : long.MaxValue;
            try
            {
                await WithATwoVaultExitToTheNextKey(true, async e =>
                {
                    BtcAttestRules.ExitReopenBurialBlocksOverride = 0; // reset in Dispose
                    BtcAttestRules.ExitPartRefundBlocksOverride = 1;
                    await SignAndConfirm(e.XPin);
                    Assert.Equal(VaultWithdrawalState.Void, Part(e.XRef).State);
                    Assert.Equal(VaultWithdrawalState.Pinned, Part(e.YRef).State);
                    Assert.Equal(fromTheHeight, Part(e.XRef).ExitRefundedAtVfxHeight > 0);
                    Assert.Equal(fromTheHeight ? 1 : 0, VBTCBridgeRefundState.GetCollection().Count());

                    var coin = e.YPin.Inputs.Single();
                    var elsewhere = Pay(new[] { new OutPoint(uint256.Parse(coin[..64]), uint.Parse(coin[65..])) }, (new Key().PubKey.WitHash.ScriptPubKey, 1_000_000 - 5_000));
                    await Report(_btc.Mine(elsewhere));
                    Assert.Equal(VaultWithdrawalState.Waiting, Part(e.YRef).State);

                    // Past the exit's window before Bitcoin moves on: the exit would be failed by rule here.
                    await AdvanceTo(Part(e.YRef).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 2 * BtcAttestRules.TakeRetryBlocks);
                    if (fromTheHeight)
                    {
                        Assert.Equal(VaultWithdrawalState.Waiting, Part(e.YRef).State);
                        Assert.False(VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!.IsComplete);
                        for (var i = 0; i < 4; i++) await Deposit(e.XNewKey, 10_000);             // Bitcoin moves on; Y's vault gets nothing
                        await AdvanceTo((Tip / BtcAttestRules.TakeRetryBlocks + 2) * BtcAttestRules.TakeRetryBlocks);
                    }

                    var y = Part(e.YRef);
                    var record = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                    var state = $"Y={y.State} (refundedAt={y.ExitRefundedAtVfxHeight}, why={y.WaitingReason}); exit complete={record.IsComplete} btc={record.BtcTxHash}";
                    Assert.True(VaultWithdrawalState.Void == y.State, state);
                    Assert.True(record.IsComplete, state);
                    Assert.True(0 == VBTCBridgeLockState.GetByLockId(e.XLock)!.UnlockedAmountSats, state); // each lock given back once
                    Assert.True(0 == VBTCBridgeLockState.GetByLockId(e.YLock)!.UnlockedAmountSats, state);
                    Assert.True(200_000 == VBTCBridgeLockState.GetByLockId(e.YLock)!.RemainingAmountSats, state);
                    if (!fromTheHeight)
                    {
                        Assert.True(record.IsFailedRecord, state);
                        Assert.Equal(0, VBTCBridgeRefundState.GetCollection().Count());
                        return;
                    }
                    Assert.False(record.IsFailedRecord, state);
                    Assert.True(y.ExitRefundedAtVfxHeight > 0, state);
                    var refunds = VBTCBridgeRefundState.GetCollection().FindAll().OrderBy(r => r.RefundId, StringComparer.Ordinal).ToList();
                    Assert.Equal(new[] { $"{e.Burn}#{e.X}", $"{e.Burn}#{e.Y}" }.OrderBy(r => r, StringComparer.Ordinal), refunds.Select(r => r.RefundId));
                    Assert.All(refunds, r => Assert.Equal(200_000, r.AmountSats));
                    Assert.All(refunds, r => Assert.Equal(Burner549, r.BaseBurner));
                }, burner: Burner549);
            }
            finally
            {
                BtcAttestRules.ExitPartRefundBlocksOverride = null;
                (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight) = prior;
            }
        }
    }
}
