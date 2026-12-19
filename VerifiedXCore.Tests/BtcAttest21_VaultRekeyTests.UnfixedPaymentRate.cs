using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VaultAccountingV3Height a withdrawal paid by a Bitcoin transaction the chain did not fix for it adds nothing to
    /// the sweep-rate ring: the rate on its row is the one requested, not anything Bitcoin was paid. Below the height it
    /// joined the ring as a fixed transaction's rate does.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_APaymentByAnUnfixedTransaction_AddsNoSweepRateSample(bool rule)
        {
            var prior = (Globals.SweepRateRingHeight, Globals.VaultAccountingV3Height, Globals.VreeActivationHeight);
            Globals.SweepRateRingHeight = 1;
            Globals.VaultAccountingV3Height = rule ? 1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                var request = await Mine(Request(vault.Uid, 0.0005M, feeRate: 80));
                var pin = Row(request, vault.Uid).Pins[0];
                Globals.VreeActivationHeight = 1;                                              // a payment is matched by its destination

                // Bitcoin confirms another transaction on the same coin with the same outputs (another lock time): not the one fixed.
                var fixedTx = BtcTx.Parse(pin.TxHex, Network.Main);
                var other = fixedTx.Clone();
                other.LockTime = new LockTime(fixedTx.LockTime.Value + 1);
                Assert.NotEqual(fixedTx.GetHash(), other.GetHash());
                await Report(_btc.Mine(other));

                Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
                var samples = VaultFigures.SweepRateRing()!.Samples;
                if (rule) Assert.Empty(samples);
                else Assert.Equal(80, Assert.Single(samples).Rate);
                if (!rule) return;

                // Bitcoin drops its block and confirms it again: still no sample, as the pin keeps how it was paid.
                var shared = _btc.Tip - BtcAttestRules.Depth - 1;
                await Reorganise(shared);
                Assert.NotEqual(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
                await Report(_btc.Mine(other));
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
                Assert.Empty(VaultFigures.SweepRateRing()!.Samples);

                // A node that builds the ring from the rows (a resync from before the ring's height) leaves it out as well.
                BtcAttestStore.Db.GetCollection<VaultFigures.SweepRateRow>(VaultFigures.SweepRates).DeleteAll();
                Assert.Null(VaultFigures.SweepRateRing());
                VaultFigures.OnBlockStart(Tip + 1);
                Assert.Empty(VaultFigures.SweepRateRing()!.Samples);
            }
            finally { (Globals.SweepRateRingHeight, Globals.VaultAccountingV3Height, Globals.VreeActivationHeight) = prior; }
        }
    }
}
