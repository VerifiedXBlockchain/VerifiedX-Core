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
    /// A split exit whose part on vault X pays the address X's re-key gives it (VerifiedX-Issues#549). From
    /// Globals.WithdrawalOwnScriptAttributionHeight that part is closed void as never payable and its lock comes back, and the
    /// exit completes on its other part. With Globals.ExitPartRefundHeight live and the exit naming its burner, the burner's
    /// vBTC.b behind X's part was burned on Base and X's satoshis left no vault for it: the part must be refunded to the
    /// burner, as a part refunded by rule is (VBTCBridgeRefundState "{burn}#{vault}").
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private const string Burner549 = "0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        public enum OwnVaultPartEnd { OtherPaidFirst, OwnConfirmsFirst, OwnVoidedElsewhere }

        [Theory(Skip = "reproduces VerifiedX-Issues#549 until fixed")]
        [InlineData(OwnVaultPartEnd.OtherPaidFirst)]
        [InlineData(OwnVaultPartEnd.OwnConfirmsFirst)]
        [InlineData(OwnVaultPartEnd.OwnVoidedElsewhere)]
        public async Task ATwoVaultExit_WhosePartToItsOwnVaultIsClosedAsNeverPayable_RefundsThatPartToTheBurner(OwnVaultPartEnd end)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight);
            Globals.ExitPartTakeoverHeight = H1;   // the three gates as on testnet from 261,100
            Globals.ExitPartRefundHeight = H1;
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
                    // The correct outcome: X's satoshis go back to the burner.
                    Assert.True(refund != null, "no refund recorded for X's part: " + state);
                    Assert.Equal(Burner549, refund!.BaseBurner);
                    Assert.Equal(200_000, refund.AmountSats);
                    Assert.True(x.ExitRefundedAtVfxHeight > 0, state);
                }, burner: Burner549);
            }
            finally { (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight) = prior; }
        }
    }
}
