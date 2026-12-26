using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight no withdrawal leaves the waiting state unpaid while a payment Bitcoin shows for its vault pays
    /// it: a report over its budget keeps a payment of the vault's key that pays a waiting request without matching it (fixed rows
    /// only), then the request is cancelled in the next block, or its window ends. The pass right after the report matches every
    /// waiting row of the vault to the kept payments, or holds it (and a held row's cancel is matched first): it is settled by the
    /// payment, nothing is refunded, and the vault's figure is as the payment left it.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(false, true, 40)]
        [InlineData(true, true, 40)]
        public async Task FromTheHeight_AWaitingRowAPaymentKeptOverAReportsBudgetPays_IsSettled_ThoughItIsCancelledOrItsWindowEnds(bool windowEnds, bool blockBudgetSpent, int ahead = 0)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script); // the vault's one coin held by the owner's withdrawal: nothing free
                var bigCoin = BtcAttestStore.CoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000_000);
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[0]));
                BudgetFrom(true);
                var mine = RequestBy(Signers[0], vault.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), mine);
                var row = Row(mine, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                Assert.NotEqual(BtcWithdrawals.PinBudgetWaitingReason, row.WaitingReason);
                // To the last block of its window, when it is to end (the retries on the way find nothing that pays it).
                if (windowEnds)
                    while (Tip + 1 < row.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS) await Apply(Tip + 1);
                // A request beyond the first page is never visited by a spent report. It must still
                // be matched before a cancellation or an expiry can return anything to its owner.
                if (ahead > 0)
                {
                    var own = BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex;
                    StateWriteContext.SetHeight(Tip);
                    try
                    {
                        for (var i = 0; i < ahead; i++)
                            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                            {
                                Ref = $"{i:D4}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"),
                                Requester = Signers[1].Address, AmountSats = 50_000, FeeRate = 10, RequestVfxHeight = Tip,
                                State = VaultWithdrawalState.Waiting, WaitingReason = "coins", DestinationScriptHex = own,
                            });
                    }
                    finally { StateWriteContext.Clear(); }
                    var page = BtcAttestStore.ReportRetryPage(vault.Uid, null, 32, null);
                    Assert.Equal(32, page.Count);
                    Assert.DoesNotContain(page, x => x.Row.Ref == row.Ref);
                }
                var spendable = await SpendableOf(vault.Uid, Signers[0]);
                // A report over its budget: the payment is kept, matched to fixed rows only.
                // With the block's budget spent too, the pass after the report holds the row instead of matching it.
                BtcWithdrawals.ReportBudgetForTests = 0;
                if (blockBudgetSpent) BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                var pay = Spending(bigCoin, (Destination, 10_000L - 500), (vault.Script, bigCoin.ValueSats - 10_000));
                try { await MineAndReport(pay); }
                finally { (BtcWithdrawals.ReportBudgetForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null); }
                if (ahead > 0)
                {
                    var untouched = Row(mine, vault.Uid);
                    Assert.Equal(VaultWithdrawalState.Waiting, untouched.State);
                    Assert.Null(BtcWithdrawals.HeldSince(untouched));
                    Assert.Equal(row.WaitingReason, untouched.WaitingReason);
                }
                else if (blockBudgetSpent) Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(mine, vault.Uid).WaitingReason);
                var shortAfterPayment = BtcWithdrawals.ShortfallSatsOf(vault.Uid, Tip + 1);
                // The next block cancels it, or is past its window.
                if (!windowEnds)
                {
                    var cancel = Cancel(Signers[0], vault.Uid, mine.Hash);
                    var at = Next(retry: false);
                    var (ok, _) = await Verify(cancel, at);
                    // With the block's budget spent at its start too, the held row is not tried before its cancel.
                    if (blockBudgetSpent) BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                    if (ahead > 0) Assert.True(ok);
                    try { if (ok) await ValidThenApply(at, cancel); }
                    finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; }
                    if (blockBudgetSpent) Assert.Equal(VaultWithdrawalState.Waiting, Row(mine, vault.Uid).State);
                    if (ahead > 0) Assert.Equal(at, Row(mine, vault.Uid).CancelRequestedAtVfxHeight);
                }
                for (var blocks = 0; blocks < 4 && Row(mine, vault.Uid).State == VaultWithdrawalState.Waiting; blocks++) await Apply(Next(retry: false));
                row = Row(mine, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(pay.GetHash().ToString(), row.SettledTxid);
                Assert.Equal(spendable, await SpendableOf(vault.Uid, Signers[0])); // nothing refunded
                Assert.Equal(shortAfterPayment, BtcWithdrawals.ShortfallSatsOf(vault.Uid, Tip + 1));
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACancelOfARowNotHeld_ClosesAtOnce_ThoughItsVaultHasAKeptPayment_WhichWasMatchedToItBefore(bool fromTheHeight)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[0]));
                // A payment of the vault's key that pays nothing open: kept.
                await MineAndReport(Pay(vault.Script, 50_000));
                var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 50_000);
                await MineAndReport(Spending(coin, (Elsewhere(), 49_000L))); // nothing left free for the request
                Assert.Single(BtcAttestStore.PaymentsOf(vault.Uid));
                BudgetFrom(fromTheHeight);
                var mine = RequestBy(Signers[0], vault.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), mine);
                Assert.NotEqual(BtcWithdrawals.PinBudgetWaitingReason, Row(mine, vault.Uid).WaitingReason);
                var spendable = await SpendableOf(vault.Uid, Signers[0]);
                var at = Next(retry: false);
                var cancel = Cancel(Signers[0], vault.Uid, mine.Hash);
                Assert.True((await Verify(cancel, at)).Ok);
                await ValidThenApply(at, cancel);
                // Not held, it was matched to every kept payment when it was last tried: closed at once, refunded, nothing recorded.
                var row = Row(mine, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Cancelled, row.State);
                Assert.Null(row.CancelRequestedAtVfxHeight);
                Assert.Equal(spendable + 0.0001M, await SpendableOf(vault.Uid, Signers[0]));
            }
            finally { RestoreBudgetHeights(prior); }
        }
    }
}
