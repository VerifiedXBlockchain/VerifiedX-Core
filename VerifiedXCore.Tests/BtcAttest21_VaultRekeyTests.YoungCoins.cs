using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>
        /// From DepthAtCreditHeight a withdrawal is not paid from a coin its owner cannot spend yet (one credited with a depth
        /// it has not reached): the young 50 BTC coin is the smallest that covers the amount, but the two older coins pay it.
        /// Paid from the young coin, the payout would let its owner spend as much elsewhere, and leave the loss on this
        /// withdrawal if a reorganisation undid the deposit. Below the height the young coin pays it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AWithdrawal_IsNotPaidFromAYoungCoin_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, fromTheHeight ? 1 : long.MaxValue);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 60_000_000);
                await Deposit(vault.Script, 60_000_000);
                var young = await Deposit(vault.Script, 50 * 100_000_000L);
                var youngCoin = BtcAttestStore.OutpointKey(young.GetHash().ToString(), 0);
                Assert.Equal(1.2M, BtcAttestBalance.DepositBtc(vault.Uid));             // the 50 BTC is not the owner's to spend yet

                var request = await Mine(Request(vault.Uid, 1M));
                var row = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, row.State);
                var inputs = row.Pins.Last(p => !p.Dead).Inputs;
                Assert.Equal(!fromTheHeight, inputs.Contains(youngCoin));
                if (fromTheHeight) Assert.Equal(2, inputs.Count);
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = prior; }
        }
    }
}
