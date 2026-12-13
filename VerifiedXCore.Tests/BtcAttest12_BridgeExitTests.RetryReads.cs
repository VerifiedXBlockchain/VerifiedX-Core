using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A retry pass reads each vault once for all its waiting requests: its owner figure, free coins, keys and kept payments
    /// are kept for the pass's later rows and read again only after a row is fixed or settled. A vault's owner who queues
    /// requests the vault cannot pay no longer makes every node read the whole vault once per request on every retry, and
    /// each coin of a transaction that pays no open request is no longer matched against every open request again.
    /// The rows are fixed as before: a row fixed in the pass does not leave the next one the same coins.
    /// Driven through VerifyTX and UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>One withdrawal holds every coin of the vault and 200 requests wait behind it.</summary>
        private async Task<(string Vault, NBitcoin.Transaction[] Deposits, VfxTx Holds)> TwoHundredWaiting(int coins)
        {
            var vault = await CreateVault(H1 + 1);
            _paidVault = vault.Script;
            var deposits = new System.Collections.Generic.List<NBitcoin.Transaction>();
            for (var i = 0; i < coins; i++) deposits.Add(await Deposit(vault.Script, 100_000));
            var holds = await Mine(Request(vault.Uid, coins * 0.001M - 0.0001M, Minter, feeRate: 1));
            Assert.Equal(coins, WithdrawalRow(holds, vault.Uid).Pins[0].Inputs.Count);
            var waits = await Mine(Request(vault.Uid, 0.0001M, Minter, feeRate: 1));
            var waiting = WithdrawalRow(waits, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Waiting, waiting.State);
            var rows = BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals);
            for (var i = 1; i < 200; i++)
            {
                var copy = rows.FindById(waiting.Ref);
                copy.RequestHash = $"{i:x64}";
                copy.Ref = BtcWithdrawals.RefOf(copy.RequestHash, vault.Uid);
                rows.Insert(copy);
            }
            Assert.Equal(200, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Waiting).Count);
            return (vault.Uid, deposits.ToArray(), holds);
        }

        [Fact]
        public async Task TheTakeoverRetry_ReadsAVaultsOwnerFigureOnce_ForAllItsWaitingRequests()
        {
            var priorShortfall = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1; // each waiting request's share is worked out as it is tried
            try
            {
                await Start();
                var (vault, _, _) = await TwoHundredWaiting(coins: 3);
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);

                var before = BtcWithdrawals.OwnerFigureReads;
                await Apply(Tip + 1); // every waiting request is tried again
                var reads = BtcWithdrawals.OwnerFigureReads - before;

                Assert.Equal(200, BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting).Count); // still nothing to pay them with
                Assert.True(reads <= 2, $"{reads} owner figures for one retry of 200 waiting requests on one vault");
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = priorShortfall; }
        }

        [Fact]
        public async Task ASpendThatPaysNoRequest_IsMatchedOnce_NotOncePerCoin()
        {
            var priorVree = Globals.VreeActivationHeight;
            var priorShortfall = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VreeActivationHeight = 1;                   // payments are attributed by destination
            Globals.VaultShortfallSharedFromStartHeight = 1;
            try
            {
                await Start();
                const int coins = 5;
                var (vault, deposits, holds) = await TwoHundredWaiting(coins);

                // A transaction the chain never fixed spends all five coins and pays an address that is no request's.
                var spend = Pay(deposits.Select(d => new OutPoint(d.GetHash(), 0)).ToArray(), (Elsewhere(), 490_000));
                var before = BtcWithdrawals.OwnerFigureReads;
                await Report(_btc.Mine(spend));
                var reads = BtcWithdrawals.OwnerFigureReads - before;

                Assert.Equal(VaultWithdrawalState.Void, WithdrawalRow(holds, vault).State);
                Assert.NotNull(BtcAttestStore.Payment(spend.GetHash().ToString(), vault)); // kept for a later request
                Assert.Equal(200, BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting).Count);
                // Matched once (no request's destination is paid, so no share is worked out) and retried once for the vault.
                Assert.True(reads <= 3, $"{reads} owner figures for a report spending {coins} coins of a vault with 200 waiting requests");
            }
            finally
            {
                Globals.VreeActivationHeight = priorVree;
                Globals.VaultShortfallSharedFromStartHeight = priorShortfall;
            }
        }

        [Fact]
        public async Task ARowFixedInARetryPass_LeavesTheNextRowTheCoinsThatAreStillFree()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            _paidVault = vault.Script;
            await Deposit(vault.Script, 1_000_000);
            var holds = await Mine(Request(vault.Uid, 0.009M, Minter, feeRate: 1)); // holds the vault's only coin
            Assert.Equal(VaultWithdrawalState.Pinned, WithdrawalRow(holds, vault.Uid).State);
            var first = await Mine(Request(vault.Uid, 0.0004M, Minter, feeRate: 2));
            var second = await Mine(Request(vault.Uid, 0.0004M, Minter, feeRate: 1));
            Assert.Equal(VaultWithdrawalState.Waiting, WithdrawalRow(first, vault.Uid).State);
            Assert.Equal(VaultWithdrawalState.Waiting, WithdrawalRow(second, vault.Uid).State);

            // Two coins arrive in one report: the retry pass fixes the first request, then the second on the other coin.
            await Report(_btc.Mine(Pay(vault.Script, 200_000), Pay(vault.Script, 200_000)));

            var a = WithdrawalRow(first, vault.Uid);
            var b = WithdrawalRow(second, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, a.State);
            Assert.Equal(VaultWithdrawalState.Pinned, b.State);
            Assert.Single(a.Pins[0].Inputs);
            Assert.Single(b.Pins[0].Inputs);
            Assert.NotEqual(a.Pins[0].Inputs[0], b.Pins[0].Inputs[0]);
        }
    }
}
