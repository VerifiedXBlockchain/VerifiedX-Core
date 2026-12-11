using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault transaction on several coins that no withdrawal holds any more (a release, or a spend that voided the
    /// holder) is matched against the vault's waiting requests once for each coin after the first. Each match used to work
    /// out the vault's owner figure again for every waiting request; it is worked out once per coin now, as nothing is
    /// written until a request takes the payment; each retry of a waiting request reads it once, not twice. Driven through VerifyTX and UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task ASpendOnManyCoins_IsMatchedToTheWaitingRequests_WithOneOwnerFigurePerCoin()
        {
            var priorVree = Globals.VreeActivationHeight;
            var priorShortfall = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VreeActivationHeight = 1;                   // payments are attributed by destination
            Globals.VaultShortfallSharedFromStartHeight = 1;    // a waiting request's share is worked out when matched
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                _paidVault = vault.Script;
                const int coins = 5;
                var deposits = new System.Collections.Generic.List<NBitcoin.Transaction>();
                for (var i = 0; i < coins; i++) deposits.Add(await Deposit(vault.Script, 100_000));

                // One withdrawal holds all five coins; the next waits, and is copied until 200 wait.
                var holds = await Mine(Request(vault.Uid, 0.0049M, Minter, feeRate: 1));
                Assert.Equal(coins, WithdrawalRow(holds, vault.Uid).Pins[0].Inputs.Count);
                var waits = await Mine(Request(vault.Uid, 0.0001M, Minter, feeRate: 1));
                var waiting = WithdrawalRow(waits, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, waiting.State);
                const int requests = 200;
                var rows = BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals);
                for (var i = 1; i < requests; i++)
                {
                    var copy = rows.FindById(waiting.Ref);
                    copy.RequestHash = $"{i:x64}";
                    copy.Ref = BtcWithdrawals.RefOf(copy.RequestHash, vault.Uid);
                    rows.Insert(copy);
                }
                Assert.Equal(requests, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Waiting).Count);

                // A transaction the chain never fixed spends all five coins and pays an address that is no request's.
                var spend = Pay(deposits.Select(d => new OutPoint(d.GetHash(), 0)).ToArray(), (Elsewhere(), 490_000));
                var before = BtcWithdrawals.OwnerFigureReads;
                await Report(_btc.Mine(spend));
                var reads = BtcWithdrawals.OwnerFigureReads - before;

                Assert.Equal(VaultWithdrawalState.Void, WithdrawalRow(holds, vault.Uid).State);       // its coins went elsewhere
                Assert.NotNull(BtcAttestStore.Payment(spend.GetHash().ToString(), vault.Uid));         // kept for a later request
                // Four coins after the first, each matched against 200 waiting requests, were 800 owner figures, and the report's
                // retry of each waiting request read two (its kept payments, then its own share): about 1,200 in all. Now one per
                // coin, and one per retry.
                Assert.True(reads <= requests + coins, $"{reads} owner figures for a report matching {coins - 1} coins against {requests} waiting requests");
            }
            finally
            {
                Globals.VreeActivationHeight = priorVree;
                Globals.VaultShortfallSharedFromStartHeight = priorShortfall;
            }
        }
    }
}
