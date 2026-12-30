using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight a kept payment is claimed for a row only as the store holds it right then: one another row claimed
    /// meanwhile (behind the copy that offered it: a view, a part's packing) is not claimed again, and the row is not paid by it. On the
    /// ordinary route and on a large vault's part alike.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APaymentClaimedBehindTheCopyThatOffersIt_IsNotClaimedAgain_TheRowIsNotPaidByIt(bool large)
        {
            var prior = BudgetHeights();
            var priorMatch = DevnetMatchHeights();
            try
            {
                await Start();
                if (large) BtcWithdrawals.LargeVaultUnitsForTests = 1;
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script); // the vault's one coin held by the owner's withdrawal: nothing free
                var bigCoin = BtcAttestStore.CoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000_000);
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[0]));
                BudgetFrom(true);
                var asked = RequestBy(Signers[0], vault.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), asked);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(asked, vault.Uid).State);
                var pay = Spending(bigCoin, (Destination, 10_000L - 500), (vault.Script, bigCoin.ValueSats - 10_000));
                var txid = pay.GetHash().ToString();
                var offered = 0;
                // Right before the claim: another row's claim of the payment reaches the store, and nothing that keeps copies hears of it.
                BtcWithdrawals.ClaimingForTests = (payment, row, db) =>
                {
                    if (payment.Txid != txid) return;
                    offered++;
                    var stored = DbContext.DB_BtcAttest.GetCollection<VaultPaymentRow>(BtcAttestStore.Payments).FindById(VaultPaymentRow.IdOf(txid, vault.Uid))!;
                    stored.ClaimedByRef = "another-row";
                    DbContext.DB_BtcAttest.GetCollection<VaultPaymentRow>(BtcAttestStore.Payments).Update(stored);
                };
                // A payment of it, in a report over its budget: kept, matched at a later try.
                BtcWithdrawals.ReportBudgetForTests = 0;
                try { await MineAndReport(pay); }
                finally { BtcWithdrawals.ReportBudgetForTests = null; }
                Assert.NotNull(BtcAttestStore.Payment(txid, vault.Uid));
                // Tried with the held rows at the next block's start, or at its vault's turn on a large vault.
                for (var b = 0; b < 40 && offered == 0 && Row(asked, vault.Uid).State == VaultWithdrawalState.Waiting; b++) await Apply(Next(retry: false));
                Assert.True(offered > 0, $"the payment was never offered to the row: {Row(asked, vault.Uid).State} {Row(asked, vault.Uid).WaitingReason}, claimed by {BtcAttestStore.Payment(txid, vault.Uid)?.ClaimedByRef}, settled {Row(asked, vault.Uid).SettledTxid}");
                // Not paid by it (it may be fixed on the coin the payment's change made instead), and the payment stays the other row's.
                Assert.NotEqual(VaultWithdrawalState.Settled, Row(asked, vault.Uid).State);
                Assert.Equal("another-row", BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);
            }
            finally { BtcWithdrawals.ClaimingForTests = null; BtcWithdrawals.PinBudgetStartsUsedForTests = null; BtcWithdrawals.LargeVaultUnitsForTests = null; RestoreMatchHeights(priorMatch); RestoreBudgetHeights(prior); }
        }
    }
}
