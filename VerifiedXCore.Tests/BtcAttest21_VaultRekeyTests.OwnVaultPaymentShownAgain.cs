using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An exit's part whose transaction paid the address its vault's re-key gave it is closed void: the Bitcoin stayed in
    /// the vault. When Bitcoin shows that transaction again (a rewind dropped it and it confirmed once more), nothing left
    /// the vault for anybody. From Globals.SharedCoinReplacementHeight it is not recorded on the part as an unowed payment;
    /// below it, it was.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>Bitcoin reorganises: the blocks above <paramref name="sharedHeight"/> are replaced by a longer branch, and the validators sign the rewind.</summary>
        private async Task Reorganise(long sharedHeight)
        {
            var branch = _btc.ForkAfter(sharedHeight);
            branch.MineEmpty((int)(_btc.Tip - sharedHeight) + 2);
            var count = (int)(BtcAttestStore.GetMeta()!.TipHeight - sharedHeight) + 1;
            var rewind = Signed(BtcBlockScanner.BuildRewind(sharedHeight, branch.HeaderHexes(sharedHeight + 1, sharedHeight + count), BtcAttestRules.EpochOf(Tip + 1)));
            var (ok, why) = await Verify(rewind, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, rewind);
            _btc = branch;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APartsPaymentToItsOwnVault_ShownAgainAfterARewind_IsNoUnowedPayment_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.SharedCoinReplacementHeight;
            Globals.SharedCoinReplacementHeight = fromTheHeight ? H1 : long.MaxValue;
            try
            {
                await WithATwoVaultExitToTheNextKey(true, async e =>
                {
                    await SignAndConfirm(e.YPin);
                    var below = _btc.Tip;
                    await SignAndConfirm(e.XPin);
                    var x = Part(e.XRef);
                    Assert.Equal(VaultWithdrawalState.Void, x.State);
                    Assert.Null(x.SettledTxid);
                    Assert.Null(x.UnowedPaymentTxids);

                    await Reorganise(below);
                    await SignAndConfirm(e.XPin);
                    x = Part(e.XRef);
                    Assert.Equal(VaultWithdrawalState.Void, x.State);
                    Assert.Equal(0, BtcAttestStore.Total(e.X).SettledExitSats);
                    if (fromTheHeight) Assert.Null(x.UnowedPaymentTxids);
                    else Assert.Equal(new[] { e.XPin.Txid }, x.UnowedPaymentTxids);
                });
            }
            finally { Globals.SharedCoinReplacementHeight = prior; }
        }
    }
}
