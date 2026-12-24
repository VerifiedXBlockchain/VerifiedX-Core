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

        /// <summary>
        /// An exit with a part on a vault whose own requests keep being held back (its kept payments spend its share at its first try
        /// in a block), and a part on another vault: the exit is tried at the next block's start before the vault's held requests,
        /// and fixed, not held behind every one of them.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AnExitWithAPartOnAVaultOfManyHeldRequests_IsTriedBeforeThem()
        {
            const int payments = 6, outputsEach = 1_500, backlog = 40;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = Globals.DepthAtCreditHeight = Globals.VreeActivationHeight = 1;
                Globals.WithdrawalMatchBudgetHeight = 1;
                await Start();
                var busy = await CreateVault(H1 + 1);
                var other = await CreateVault(H1 + 2);
                await Deposit(busy.Script, 2_000_000);
                await Deposit(other.Script, 2_000_000);
                var busyLock = await Lock(busy.Uid, 0.0003M);
                var otherLock = await Lock(other.Uid, 0.0003M);
                // The busy vault's kept payments: payments of its key with many outputs of nothing.
                for (var i = 0; i < payments; i++) await Deposit(busy.Script, 100_000);
                foreach (var coin in BtcAttestStore.FreeCoinsOf(busy.Uid).Where(c => c.ValueSats == 100_000).ToList())
                {
                    var split = coin.Outpoint.LastIndexOf(':');
                    var outputs = Enumerable.Range(0, outputsEach).Select(_ => (NBitcoin.Script.Empty, 0L)).ToList();
                    outputs.Add((Elsewhere(), coin.ValueSats - 2_000));
                    await Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) }, outputs.ToArray())));
                }
                Assert.Equal(payments, BtcAttestStore.PaymentsOf(busy.Uid).Count);
                for (var i = 0; i < 6; i++) await Deposit(busy.Script, 60_000); // coins for its part, beside those its own requests take
                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3) || IsLook(Tip + 4)) await Apply(Tip + 1);

                // A block of the busy vault's requests: its first try reads its kept payments and spends its share; the rest are held.
                BtcWithdrawals.PinCoinReadBudgetForTests = 2_000;
                var requests = Enumerable.Range(0, backlog).Select(i => Request(busy.Uid, 0.0001M, feeRate: 20 + i % 10)).ToArray();
                foreach (var r in requests) { var (ok, why) = await Verify(r, Tip + 1); Assert.True(ok, why); }
                await Apply(Tip + 1, requests);
                Assert.True(requests.Count(r => WithdrawalRow(r, busy.Uid).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason) > backlog / 2, "the busy vault's requests are not held");

                // The exit, in the next block: that block's start spends the busy vault's share again on its held rows, so it is held too.
                var burn = NewBurn();
                await Mine(Exit(burn, BtcDest, (busyLock, busy.Uid, 0.0003M), (otherLock, other.Uid, 0.0003M)));
                var afterExit = string.Join(" ; ", new[] { busy.Uid, other.Uid }.Select(v => $"{Part(burn, v).State}|{Part(burn, v).WaitingReason}"));
                await Apply(Tip + 1); // the next block's start tries the exit first
                Assert.True(new[] { busy.Uid, other.Uid }.All(v => Part(burn, v).State == VaultWithdrawalState.Pinned),
                    $"after the exit's block: {afterExit}; after the next: {string.Join(" ; ", new[] { busy.Uid, other.Uid }.Select(v => $"{Part(burn, v).State}|{Part(burn, v).WaitingReason}"))}");
                Assert.All(new[] { busy.Uid, other.Uid }, v => Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, v).State));
                Assert.Contains(requests, r => WithdrawalRow(r, busy.Uid).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason); // its backlog still held
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior;
            }
        }
    }
}
