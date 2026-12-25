using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight the held rows to close (a cancel taken) are closed at a block's start within an allowance that
    /// ends: round the vaults, each vault's longest waiting close first. One vault's many cancels, its kept payments to one address
    /// counted once a block, hold another vault's cancel back by a round at most; what the allowance leaves closes in the next block.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(0)]
        [InlineData(500)]
        public async Task ManyCancelsOnOneVault_CloseWithinTheAllowance_RoundTheVaults_AnotherVaultsCancelInTheFirstBlock(int keptToTheAddress)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var attacker = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 40).Select(_ => (attacker.Script, 5_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(attacker.Uid, 1M, Signers[0]));
                var honest = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (honest.Script, 5_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(honest.Uid, 0.1M, Signers[1]));
                // The attacker's vault keeps many small payments to the address its requests ask for (546 sats each, its own key's spends).
                if (keptToTheAddress > 0)
                {
                    await MineAndReport(Pay(null, Enumerable.Range(0, keptToTheAddress).Select(_ => (attacker.Script, 20_000L)).ToArray()));
                    var small = BtcAttestStore.FreeCoinsOf(attacker.Uid).Where(c => c.ValueSats == 20_000).ToList();
                    for (var from = 0; from < small.Count; from += 100)
                        await MineAndReport(small.Skip(from).Take(100).Select(c => Spending(c, (Destination, 546L), (attacker.Script, 20_000L - 546 - 1_000))).ToArray());
                    Assert.Equal(keptToTheAddress, BtcAttestStore.PaymentsOf(attacker.Uid).Count(p => p.ClaimedByRef == null));
                }
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
                // 200 requests on the attacker's vault and one honest one, held (the blocks' budgets spent), then all their cancels taken.
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                var flood = Enumerable.Range(0, 200).Select(_ => RequestBy(Signers[0], attacker.Uid, 100_000, 5)).ToArray();
                await ValidThenApply(Tip + 1, flood);
                var mine = RequestBy(Signers[1], honest.Uid, 100_000, 5);
                await ValidThenApply(Tip + 1, mine);
                await ValidThenApply(Tip + 1, flood.Select(t => Cancel(Signers[0], attacker.Uid, t.Hash)).ToArray());
                // Blocks whose allowance is spent from their start close nothing: the honest cancel is taken a block after the flood's.
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                await ValidThenApply(Tip + 1, Cancel(Signers[1], honest.Uid, mine.Hash));
                Assert.All(flood.Append(mine), t => Assert.NotNull(Row(t, t == mine ? honest.Uid : attacker.Uid).CancelRequestedAtVfxHeight));
                int Closed() => flood.Count(t => Row(t, attacker.Uid).State == VaultWithdrawalState.Cancelled);
                await Apply(Tip + 1);
                BtcWithdrawals.ClosesStartUsedForTests = null;
                Assert.Equal(0, Closed());
                Assert.Equal(VaultWithdrawalState.Waiting, Row(mine, honest.Uid).State);

                // The next: the honest cancel in the first round, though its cancel came after all 200; the allowance ends the block's closes.
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(mine, honest.Uid).State);
                var first = Closed();
                Assert.True(first > 0 && first < 200, $"{first} of 200 closed in one block");
                Assert.True(BtcWithdrawals.ClosesUsedForTests <= BtcWithdrawals.CloseAllowance + BtcWithdrawals.CloseCharge + BtcWithdrawals.PinMatchCharge + keptToTheAddress + 200,
                    $"closes counted {BtcWithdrawals.ClosesUsedForTests}");
                // The kept payments to the address counted once in the block, not once a close: about as many close as with none.
                if (keptToTheAddress > 0) Assert.True(first > 50, $"{first} closed with {keptToTheAddress} kept payments to the address");
                // And the rest in the blocks after.
                for (var b = 0; b < 4 && Closed() < 200; b++) await Apply(Tip + 1);
                Assert.Equal(200, Closed());
            }
            finally { (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests) = (null, null); RestoreMatchHeights(prior); }
        }

        /// <summary>
        /// One vault whose every close counts the whole allowance (5,000 kept payments to the address its requests ask for): 40 of its
        /// cancels taken, then an honest cancel on another vault. The vaults' order in a round turns with the block's height, so the honest
        /// cancel is closed within as many blocks as there are vaults with closes waiting, not as many as there are cancels before it.
        /// </summary>
        [Fact]
        public async Task OneVaultsCostlyCloses_HoldAnotherVaultsCancelNoLongerThanTheVaultsWithClosesWaiting()
        {
            const int before = 40, kept = 5_000;
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var attacker = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 40).Select(_ => (attacker.Script, 5_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(attacker.Uid, 1M, Signers[0]));
                var honest = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (honest.Script, 5_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(honest.Uid, 0.1M, Signers[1]));
                for (var i = 0; i < kept; i++)
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{attacker.Uid}|{i}")).ToString(), SmartContractUID = attacker.Uid, TxHex = "",
                        Inputs = new List<string> { new string('a', 64) + ":" + i }, InputSats = 2_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                        Outputs = new List<BtcTxOutput> { new() { ScriptHex = Destination.ToHex(), Sats = 546 } },
                    });
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                Assert.False(BtcWithdrawals.IsLargeVault(attacker.Uid, Tip + 1, null));
                while (Tip % BtcAttestRules.TakeRetryBlocks != 1) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                var flood = Enumerable.Range(0, before).Select(_ => RequestBy(Signers[0], attacker.Uid, 100_000, 5)).ToArray();
                await ValidThenApply(Tip + 1, flood);
                var mine = RequestBy(Signers[1], honest.Uid, 100_000, 5);
                await ValidThenApply(Tip + 1, mine);
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance; // the cancels' blocks close nothing
                await ValidThenApply(Tip + 1, flood.Select(t => Cancel(Signers[0], attacker.Uid, t.Hash)).ToArray());
                await ValidThenApply(Tip + 1, Cancel(Signers[1], honest.Uid, mine.Hash));
                (BtcWithdrawals.ClosesStartUsedForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null);
                var blocks = 0;
                while (blocks < before + 5 && Row(mine, honest.Uid).State == VaultWithdrawalState.Waiting) { await Apply(Tip + 1); blocks++; }
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(mine, honest.Uid).State);
                Assert.True(blocks <= 2, $"the honest cancel closed after {blocks} blocks, behind {before} costly cancels on one vault");
            }
            finally { (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests) = (null, null); RestoreMatchHeights(prior); }
        }
    }
}
