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
    /// Three large vaults, a held row on each that a kept payment pays: one vault has its turn a block, and the rows of the others wait for
    /// theirs (held: neither fixed on coins nor closed), so each is settled by its payment, also when their cancels are taken meanwhile.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ThreeLargeVaults_EachRowWaitsForItsVaultsTurn_AndIsSettledByItsPayment_CancelledOrNot(bool cancelled)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            BtcWithdrawals.CheckFixesAgainstKeptForTests = true;
            BtcWithdrawals.FixMismatchesForTests.Clear();
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                BtcWithdrawals.LargeTurnsForTests = new();
                var rows = new List<(VfxTx Request, string Vault, string Payment, V Who)>();
                for (var v = 0; v < 3; v++)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (vault.Script, 25_000_000L)).ToArray()));
                    await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.5M, Signers[v]));
                    var coins = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
                    var pay = Spending(coins[0], (Destination, 10_000_000 - 1_000), (vault.Script, coins[0].ValueSats - 10_000_000));
                    await MineAndReport(pay);
                    await MineAndReport(Spending(coins[1], (Elsewhere(), 10_000L), (vault.Script, coins[1].ValueSats - 11_000)));
                    Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null));
                    rows.Add((RequestBy(Signers[v], vault.Uid, 10_000_000, 5), vault.Uid, pay.GetHash().ToString(), Signers[v]));
                }
                while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                await ValidThenApply(Tip + 1, rows.Select(r => r.Request).ToArray());
                // Their cancels in the block whose start gives the first vault its turn: the others' are taken, to close at their turns.
                if (cancelled) await Apply(Tip + 1, rows.Where(r => Row(r.Request, r.Vault).State == VaultWithdrawalState.Waiting).Select(r => Cancel(r.Who, r.Vault, r.Request.Hash)).ToArray());
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                for (var i = 0; i < 5; i++) await Apply(Tip + 1);
                Assert.Equal(3, BtcWithdrawals.LargeTurnsForTests!.Select(t => t.Vault).Distinct().Count());
                Assert.Empty(BtcWithdrawals.FixMismatchesForTests);
                Assert.All(rows, r => Assert.Equal((VaultWithdrawalState.Settled, r.Payment), (Row(r.Request, r.Vault).State, Row(r.Request, r.Vault).SettledTxid)));
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.CheckFixesAgainstKeptForTests) = (null, null, false);
                RestoreMatchHeights(prior);
            }
        }
    }
}
