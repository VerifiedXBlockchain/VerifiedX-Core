using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The block's budget for reading free coins (VaultPinBudgetHeight) holds back only choosing coins. A request mined
    /// again after a chain change, whose payment Bitcoin already shows, is settled by that payment even with the budget
    /// spent: left waiting, its requester could cancel it and be refunded on top of the Bitcoin it was paid. Through the
    /// node's own block apply.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        [Fact]
        public async Task ARequestWhosePaymentBitcoinShows_IsSettledByIt_EvenWithTheBlocksPinBudgetSpent()
        {
            var prior = (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                var vault = await StoredChainWithAVaultTheValidatorsHold();
                var slot = await Snapshot();
                var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
                var signed = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);

                await Restore(slot);                                       // the request undone; Bitcoin pays it anyway
                await MineAndReport(signed);
                var txid = signed.GetHash().ToString();
                Assert.Null(BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);

                Globals.VaultPinBudgetHeight = 0;
                BtcWithdrawals.PinCoinReadBudgetForTests = 0;              // spent before the block tries anything
                await Mine(request);                                       // mined again

                var row = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(txid, row.SettledTxid);
                Assert.Equal(row.Ref, BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);
            }
            finally { (Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }
    }
}
