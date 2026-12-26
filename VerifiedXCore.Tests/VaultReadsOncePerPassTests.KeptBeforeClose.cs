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
    /// only), then the request is cancelled in the next block, or its window ends. A request beyond the report page can still need
    /// matching at closure, including a payment kept before the request when the backing has changed.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private void PutRequestsAhead(string uid, string target, int ahead)
        {
            var own = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            StateWriteContext.SetHeight(Tip);
            try
            {
                for (var i = 0; i < ahead; i++)
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = $"{i:D4}|{uid}", SmartContractUID = uid, RequestHash = Guid.NewGuid().ToString("N"),
                        Requester = Signers[1].Address, AmountSats = 50_000, FeeRate = 10, RequestVfxHeight = Tip,
                        State = VaultWithdrawalState.Waiting, WaitingReason = "coins", DestinationScriptHex = own,
                    });
            }
            finally { StateWriteContext.Clear(); }
            var page = BtcAttestStore.ReportRetryPage(uid, null, 32, null);
            Assert.Equal(32, page.Count);
            Assert.DoesNotContain(page, x => x.Row.Ref == target);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, true, true)]
        [InlineData(true, true, true)]
        public async Task AnOlderPaymentIsCheckedAgainstCurrentBackingBeforeRefund(bool expires, bool closesSpent, bool retrySpent = false)
        {
            var prior = BudgetHeights();
            var share = Globals.VaultShortfallSharedFromStartHeight;
            try
            {
                await Start();
                BudgetFrom(true);
                Globals.VaultShortfallSharedFromStartHeight = 1;
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                var fixedRow = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned));
                var bigCoin = BtcAttestStore.Coin(fixedRow.Pins.Single().Inputs.Single())!;
                await MineAndReport(Pay(vault.Script, 8_000));
                var small = Assert.Single(BtcAttestStore.FreeCoinsOf(vault.Uid));
                var payment = Spending(small, (Destination, 7_500L));
                await MineAndReport(payment);
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5M, Signers[0]));
                var request = RequestBy(Signers[0], vault.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), request);
                var waiting = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, waiting.State);
                Assert.Null(BtcWithdrawals.HeldSince(waiting));
                Assert.Null(BtcWithdrawals.KeptPaymentThatPaysForTests(waiting, Tip));
                if (expires)
                    while (Tip + 1 < waiting.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS) await Apply(Tip + 1);
                PutRequestsAhead(vault.Uid, waiting.Ref, 40);
                var balance = await SpendableOf(vault.Uid, Signers[0]);
                // The pinned request settles. The backing changes without adding a kept payment.
                BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                try { await MineAndReport(Spending(bigCoin, (Destination, 39_999_500L), (Elsewhere(), 160_000_000L))); }
                finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; }
                Assert.Equal(VaultWithdrawalState.Settled, BtcAttestStore.Withdrawal(fixedRow.Ref)!.State);
                var kept = Assert.Single(BtcAttestStore.PaymentsOf(vault.Uid));
                Assert.True(kept.SeenAtVfxHeight < waiting.RequestVfxHeight);
                Assert.Equal(payment.GetHash().ToString(), kept.Txid);
                var later = Row(request, vault.Uid);
                Assert.Null(BtcWithdrawals.HeldSince(later));
                Assert.Equal(kept.Txid, BtcWithdrawals.KeptPaymentThatPaysForTests(later, Tip));
                if (closesSpent) BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                if (retrySpent) BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                if (expires) await Apply(Next(retry: false));
                else await ValidThenApply(Next(retry: false), Cancel(Signers[0], vault.Uid, request.Hash));
                // The ordinary pass can still settle a newly held expiry in this block. A cancel
                // arrives after that pass, so it waits for the next one when closes are spent.
                if (closesSpent && (!expires || retrySpent))
                {
                    var held = Row(request, vault.Uid);
                    Assert.Equal(VaultWithdrawalState.Waiting, held.State);
                    Assert.NotNull(BtcWithdrawals.HeldSince(held));
                    Assert.Empty(held.Pins);
                    Assert.Equal(balance, await SpendableOf(vault.Uid, Signers[0]));
                    (BtcWithdrawals.ClosesStartUsedForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null);
                }
                else Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
                for (var i = 0; i < 4 && Row(request, vault.Uid).State == VaultWithdrawalState.Waiting; i++)
                    await Apply(Next(retry: false));
                var settled = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, settled.State);
                Assert.Equal(kept.Txid, settled.SettledTxid);
                Assert.Equal(settled.Ref, BtcAttestStore.Payment(kept.Txid, vault.Uid)!.ClaimedByRef);
                Assert.Equal(balance, await SpendableOf(vault.Uid, Signers[0]));
            }
            finally
            {
                (BtcWithdrawals.ClosesStartUsedForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null);
                Globals.VaultShortfallSharedFromStartHeight = share;
                RestoreBudgetHeights(prior);
            }
        }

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
                if (ahead > 0) PutRequestsAhead(vault.Uid, row.Ref, ahead);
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
