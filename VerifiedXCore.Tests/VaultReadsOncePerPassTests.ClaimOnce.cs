using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A kept payment matched through the views of one destination settles one row only, also when the vault's payments are held by
    /// nothing but the pass that read them (a node keeping nothing in memory, or a vault too large to keep): the claim is made on what
    /// the pass holds, so the next row of the pass does not find the payment open.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OneKeptPayment_SettlesOneOfTwoRowsItPays_WhetherOrNotTheNodeKeepsPaymentsInMemory(bool keepNothing)
        {
            var prior = BudgetHeights();
            if (keepNothing) (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests) = (1L, 1L);
            try
            {
                await Start();
                BudgetFrom(true);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (vault.Script, 1_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.02M, Signers[0]));
                // A payment of the vault's key to the address, for 100,000 less the fee: kept, nothing asks for it yet.
                var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).First();
                var pay = Spending(coin, (Destination, 99_000L - 100), (vault.Script, coin.ValueSats - 100_000));
                await MineAndReport(pay);
                Assert.Single(BtcAttestStore.PaymentsOf(vault.Uid), p => p.ClaimedByRef == null);
                // Two requests it would pay, in one block: matched in one pass, one after the other.
                var first = RequestBy(Signers[0], vault.Uid, 100_000, 5);
                var second = RequestBy(Signers[0], vault.Uid, 100_000, 5);
                await ValidThenApply(Tip + 1, first, second);
                var txid = pay.GetHash().ToString();
                var settledByIt = new[] { first, second }.Select(t => Row(t, vault.Uid)).Where(r => r.State == VaultWithdrawalState.Settled && r.SettledTxid == txid).ToList();
                Assert.Single(settledByIt);
                Assert.Equal(settledByIt[0].Ref, BtcAttestStore.PaymentsOf(vault.Uid).Single(p => p.Txid == txid).ClaimedByRef);
            }
            finally
            {
                (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests) = (null, null);
                RestoreBudgetHeights(prior);
            }
        }
    }
}
