using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight: what an exit part's matching to kept payments counts in the refund step of a block (counted
    /// apart, then for the rest of the block) stays counted for its vault; and an exit tried in full whose own matching spent the
    /// block's budget is still fixed in that block.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task FromTheHeight_AnExitPartsMatchingInTheRefundStep_StaysCountedForItsVault_ForTheRestOfTheBlock()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight);
            try
            {
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = Globals.DepthAtCreditHeight = Globals.VreeActivationHeight = 1;
                Globals.WithdrawalMatchBudgetHeight = 1;
                Globals.ExitPartRefundHeight = H1 + 1;
                var (burn, vault, _, _) = await ASplitExitWhoseSecondVaultCannotPay();
                Assert.NotEmpty(BtcAttestStore.PaymentsOf(vault)); // the spend that voided its part is kept: its part is matched to it
                for (var i = 0; i < BtcAttestRules.ExitReopenBurialBlocks + BtcAttestRules.ExitPartRefundBlocks + 1; i++) await Deposit(_paidVault, 10_000);
                await AdvanceTo(Looks(Tip + 1) - 1);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);

                await Apply(Tip + 1); // the 30th block: its retry of every waiting row matches the part, and so does the refund step, apart
                Assert.Equal(VaultWithdrawalState.Void, Part(burn, vault).State);
                // Each of the two passes counted the vault's kept payments and the part's match: both are counted for the vault.
                var one = BtcAttestStore.PaymentsOf(vault).Count + 1 + BtcWithdrawals.PinMatchCharge;
                Assert.True(BtcWithdrawals.VaultMatchUsedForTests(vault) >= 2 * one, $"{BtcWithdrawals.VaultMatchUsedForTests(vault)} counted for the vault");
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight) = prior;
                ResetPartRefundGlobals();
            }
        }

        [Fact]
        public async Task FromTheHeight_AnExitTriedInFullWhoseMatchingSpentTheBudget_IsFixedInItsBlock()
        {
            const int payments = 8, budget = 10_000;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VreeActivationHeight) = (1, 1, 1);
                Globals.WithdrawalMatchBudgetHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 2_000_000);
                var lockId = await Lock(vault.Uid, 0.0003M);
                var destination = NBitcoin.BitcoinAddress.Create(BtcDest, NBitcoin.Network.Main).ScriptPubKey;
                for (var i = 0; i < payments; i++)
                {
                    var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderByDescending(c => c.ValueSats).First();
                    var split = coin.Outpoint.LastIndexOf(':');
                    await Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) },
                        (destination, 546L), (vault.Script, coin.ValueSats - 546 - 500))));
                }
                Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
                while (IsLook(Tip + 1)) await Apply(Tip + 1);

                // The block opens one unit short of its budget: matching the exit's part spends it, and the exit, tried in full, is fixed.
                var exit = Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.0003M));
                var (ok, why) = await Verify(exit, Tip + 1);
                Assert.True(ok, why);
                BtcWithdrawals.PinCoinReadBudgetForTests = budget;
                BtcWithdrawals.PinBudgetStartsUsedForTests = budget - 1;
                await Apply(Tip + 1, exit);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                var part = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Concat(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Waiting)).Single(r => r.IsBridgeExit);
                Assert.True(BtcWithdrawals.PinBudgetUsedForTests >= budget, "the budget was not spent");
                Assert.Equal(VaultWithdrawalState.Pinned, part.State);
            }
            finally
            {
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior;
            }
        }
    }
}
