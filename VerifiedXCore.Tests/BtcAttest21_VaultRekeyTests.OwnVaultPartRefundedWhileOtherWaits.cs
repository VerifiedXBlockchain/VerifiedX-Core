using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BridgeBurnOutcomeHeight a two-vault exit whose part X pays its own vault, while part Y waits on its voided
    /// transaction's burial with its pins, is not failed: X is refunded to the burner and the exit keeps paying, so Y is
    /// fixed again (or refunded) once that spend is buried. Failed, the burn was exitable again in full while Y's signed
    /// transaction could still be paid after a deep reorganisation. Below the height (no fee booked) the exit fails.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_AnOwnVaultPart_IsRefunded_NotFailed_WhileAnotherPartWaits(bool rule)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.BridgeBurnOutcomeHeight);
            (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight) = (H1, H1, H1);
            Globals.BridgeBurnOutcomeHeight = rule ? 1 : long.MaxValue;
            try
            {
                await WithATwoVaultExitToTheNextKey(true, async e =>
                {
                    // Y's coin is spent by something else: Y is voided and waits, with its pins, for that spend's burial.
                    var yCoin = BtcAttestStore.Coin(e.YPin.Inputs[0])!;
                    var parts = yCoin.Outpoint.Split(':');
                    var foreign = Pay(new[] { new OutPoint(uint256.Parse(parts[0]), uint.Parse(parts[1])) }, (Elsewhere(), yCoin.ValueSats - 2_000));
                    await Report(_btc.Mine(foreign));
                    var y = Part(e.YRef);
                    Assert.Equal(VaultWithdrawalState.Waiting, y.State);
                    Assert.NotEmpty(y.Pins);

                    await SignAndConfirm(e.XPin);                                            // X pays its own new key
                    var record = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                    Assert.Equal(VaultWithdrawalState.Void, Part(e.XRef).State);
                    if (rule)
                    {
                        Assert.False(record.IsFailedRecord);
                        Assert.False(record.IsComplete);                                     // still paying: Y waits
                        Assert.NotNull(VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(e.Burn, e.X)));
                        Assert.Equal(VaultWithdrawalState.Waiting, Part(e.YRef).State);
                    }
                    else Assert.True(record.IsFailedRecord);
                }, burner: Burner549);
            }
            finally { (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.BridgeBurnOutcomeHeight) = prior; }
        }
    }
}
