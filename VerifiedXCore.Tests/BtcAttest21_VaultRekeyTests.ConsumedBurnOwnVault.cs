using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A two-vault exit whose part on Y was paid, then dropped by a rewind (the burn stays consumed), and Y's coin spent by another
    /// transaction; then X's part, which pays the address X's re-key gave it, is voided too, as never payable. From
    /// Globals.ConsumedBurnExitRefundHeight the exit is not failed there: X's part is refunded when it is closed, and Y's part once its
    /// wait is over. Below it the exit is failed with its burn consumed.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitWhosePaidPartWasDropped_ThenItsOwnVaultPartVoided_IsRefundedFromTheHeight_NotFailed(bool fromTheHeight)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.ConsumedBurnExitRefundHeight);
            Globals.ExitPartTakeoverHeight = H1;
            Globals.ExitPartRefundHeight = H1;
            Globals.ExitPartUnpaidRefundHeight = H1;
            Globals.ConsumedBurnExitRefundHeight = fromTheHeight ? H1 : long.MaxValue;
            try
            {
                await WithATwoVaultExitToTheNextKey(true, async e =>
                {
                    BtcAttestRules.ExitReopenBurialBlocksOverride = 0; // reset in Dispose
                    BtcAttestRules.ExitPartRefundBlocksOverride = 1;
                    var paidIn = _btc.Mine(NBitcoin.Transaction.Parse(e.YPin.TxHex, Network.Main));
                    await Report(paidIn);
                    Assert.Equal(VaultWithdrawalState.Settled, Part(e.YRef).State);
                    await Reorganise(paidIn - 1);
                    Assert.Equal(VaultWithdrawalState.Pinned, Part(e.YRef).State);
                    Assert.True(VBTCBridgeConsumedBurn.IsConsumed(e.Burn));

                    OutPoint Of(string coin) => new(uint256.Parse(coin[..64]), uint.Parse(coin[65..]));
                    await Report(_btc.Mine(Pay(new[] { Of(e.YPin.Inputs.Single()) }, (new Key().PubKey.WitHash.ScriptPubKey, 1_000_000 - 5_000))));
                    Assert.Equal(VaultWithdrawalState.Waiting, Part(e.YRef).State);
                    await Report(_btc.Mine(Pay(new[] { Of(e.XPin.Inputs.Single()) }, (e.XNewKey, 1_000_000 - 5_000))));
                    Assert.Equal(VaultWithdrawalState.Void, Part(e.XRef).State);

                    var record = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                    if (!fromTheHeight)
                    {
                        Assert.True(record.IsFailedRecord);                                       // its burn consumed: neither paid nor refunded
                        Assert.Equal(0, VBTCBridgeRefundState.GetCollection().Count());
                        return;
                    }
                    Assert.False(record.IsComplete);
                    Assert.True(Part(e.XRef).ExitRefundedAtVfxHeight > 0);

                    var requested = Part(e.YRef).RequestVfxHeight;
                    for (var i = 0; i < 4; i++) await Deposit(e.XNewKey, 10_000);                 // Bitcoin moves on; Y's vault gets nothing
                    var through = requested + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 4 * BtcAttestRules.TakeRetryBlocks;
                    for (var look = (Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks; look <= through; look += BtcAttestRules.TakeRetryBlocks)
                        await AdvanceTo(look);

                    record = VBTCBridgeBtcExitState.GetByBurnHash(e.Burn)!;
                    Assert.True(record.IsComplete);
                    Assert.False(record.IsFailedRecord);
                    Assert.True(Part(e.YRef).ExitRefundedAtVfxHeight > 0);
                    var refunds = VBTCBridgeRefundState.GetCollection().FindAll().Select(r => r.RefundId).OrderBy(r => r, System.StringComparer.Ordinal).ToList();
                    Assert.Equal(new[] { $"{e.Burn}#{e.X}", $"{e.Burn}#{e.Y}" }.OrderBy(r => r, System.StringComparer.Ordinal), refunds);
                }, burner: Burner549);
            }
            finally
            {
                BtcAttestRules.ExitPartRefundBlocksOverride = null;
                (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.ConsumedBurnExitRefundHeight) = prior;
            }
        }
    }
}
