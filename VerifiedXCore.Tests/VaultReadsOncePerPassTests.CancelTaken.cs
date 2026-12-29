using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight a held row's cancel is taken and closes it at its vault's turn among the held rows, matched to
    /// the vault's kept payments first: settled when one pays it, otherwise cancelled and refunded in full, once. Never fixed on coins.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task ACancelWithoutAPaymentInTheWindow_RefundsTheHeldRequestInItsOwnBlock()
        {
            var prior = BudgetHeights();
            var used = (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests);
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[1]));
                var before = await SpendableOf(vault.Uid, Signers[1]);
                BudgetFrom(true);
                BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                var request = RequestBy(Signers[1], vault.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), request);
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(request, vault.Uid)));
                Assert.False(BtcWithdrawals.HasPaymentInWindow(vault.Uid, Tip + 1, null));
                Assert.True(await SpendableOf(vault.Uid, Signers[1]) < before);
                await ValidThenApply(Next(retry: false), Cancel(Signers[1], vault.Uid, request.Hash));
                var row = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Cancelled, row.State);
                Assert.Null(row.CancelRequestedAtVfxHeight);
                Assert.Null(row.SettledTxid);
                Assert.Equal(before, await SpendableOf(vault.Uid, Signers[1]));
                await Apply(Next(retry: false));
                Assert.Equal(before, await SpendableOf(vault.Uid, Signers[1]));
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests) = used;
                RestoreBudgetHeights(prior);
            }
        }

        private static async Task<decimal> SpendableOf(string vault, V who) =>
            (await VBTCService.TryGetAvailableTransparentVbtcBalance(vault, who.Address)).availableBalance;

        private VfxTx TransferBetween(string vault, decimal amount, V from, V to)
        {
            var tx = new VfxTx
            {
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = to.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = from.Address, ToAddress = to.Address, Amount = amount }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>A vault whose requests a flood holds back, and one request of <see cref="BtcAttestTestBase.Signers"/>[1]'s held among them.</summary>
        private async Task<(string Vault, VfxTx Tracked)> AHeldRequestOnAFloodedVault()
        {
            var shape = await ShortVaultShape(60, 80, 80_000_000, () =>
            {
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (1, 1);
                Globals.WithdrawalMatchBudgetHeight = 1;
                BtcWithdrawals.PinCoinReadBudgetForTests = 20_000;
            });
            await ValidThenApply(Next(retry: false), TransferBetween(shape.Vault, 0.01M, Signers[0], Signers[1]));
            var flood = Enumerable.Range(0, 80).Select(n => RequestBy(Signers[0], shape.Vault, 10_000, 40 + n % 8)).ToList();
            var tracked = RequestBy(Signers[1], shape.Vault, 10_000, 1);
            await ValidThenApply(Next(retry: false), flood.Append(tracked).ToArray());
            Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(tracked, shape.Vault).WaitingReason);
            return (shape.Vault, tracked);
        }

        [Fact]
        public async Task FromTheHeight_AHeldRowsCancel_IsTakenOnce_AndClosesItAtItsVaultsTurn_RefundedInFullOnce()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var (vault, tracked) = await AHeldRequestOnAFloodedVault();
                var before = await SpendableOf(vault, Signers[1]);
                // The wallet's answer before it is mined says what the cancel of a held one does.
                Assert.Contains("closed at its vault's turn", BtcWithdrawals.CancelOutcome(vault, tracked.Hash));
                var cancel = Cancel(Signers[1], vault, tracked.Hash);
                var at = Next(retry: false);
                Assert.True((await Verify(cancel, at)).Ok); // held, and cancellable
                // A block whose start has no budget left for it (others' work before it): it is still held when its cancel is applied.
                BtcWithdrawals.PinBudgetStartsUsedForTests = 20_000;
                try { await ValidThenApply(at, cancel); }
                finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; }
                var row = Row(tracked, vault);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                Assert.Equal(at, row.CancelRequestedAtVfxHeight);
                Assert.Equal(before, await SpendableOf(vault, Signers[1])); // not refunded yet
                // And the escrow list shows its cancel pending.
                var listed = VerifiedXCore.Bitcoin.Services.VBTCService.DescribeEscrowedWithdrawals(Signers[1].Address, vault).Requests
                    .Select(Newtonsoft.Json.Linq.JObject.FromObject).Single(r => (string)r["RequestHash"]! == tracked.Hash);
                Assert.True((bool)listed["CancellationPending"]!);
                // A second cancel is refused by the check and changes nothing applied.
                var again = Cancel(Signers[1], vault, tracked.Hash);
                var (ok, why) = await Verify(again, Tip + 1);
                Assert.False(ok);
                Assert.Equal(BtcWithdrawals.CancelTakenMessage, why);
                BtcWithdrawals.ApplyCancel(again, Tip + 1);
                Assert.Equal(at, Row(tracked, vault).CancelRequestedAtVfxHeight);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(tracked, vault).State);
                // The flood goes on; the vault's next turn closes it, never fixed on coins.
                for (var blocks = 0; blocks < 3 && Row(tracked, vault).State == VaultWithdrawalState.Waiting; blocks++)
                {
                    await ValidThenApply(Next(retry: false), Enumerable.Range(0, 60).Select(n => RequestBy(Signers[0], vault, 10_000, 40 + n % 8)).ToArray());
                    Assert.NotEqual(VaultWithdrawalState.Pinned, Row(tracked, vault).State);
                }
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(tracked, vault).State);
                Assert.Equal(before + 0.0001M, await SpendableOf(vault, Signers[1]));
                Assert.True(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting).Count(w => w.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason) > 50, "the flood is not held");
                // Refunded once: later blocks, and the cancel again, give nothing more.
                Assert.False((await Verify(again, Tip + 1)).Ok);
                await ValidThenApply(Next(retry: false));
                await Apply(Next(retry: true));
                Assert.Equal(before + 0.0001M, await SpendableOf(vault, Signers[1]));
            }
            finally { RestoreMatchHeights(prior); }
        }

        [Fact]
        public async Task FromTheHeight_ACancelTakenAndThenRolledBack_LeavesTheRowAsItWas()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var (vault, tracked) = await AHeldRequestOnAFloodedVault();
                var cancel = Cancel(Signers[1], vault, tracked.Hash);
                Assert.True((await Verify(cancel, Tip + 1)).Ok);
                // Taken in a block's writes that are then taken back.
                BtcAttestStore.Db.BeginTrans();
                BtcWithdrawals.ApplyCancel(cancel, Tip + 1);
                Assert.NotNull(Row(tracked, vault).CancelRequestedAtVfxHeight);
                DbContext.Rollback("test", "a block's writes taken back");
                var row = Row(tracked, vault);
                Assert.Null(row.CancelRequestedAtVfxHeight);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, row.WaitingReason);
                Assert.True((await Verify(cancel, Tip + 1)).Ok); // and its cancel is taken again
            }
            finally { RestoreMatchHeights(prior); }
        }

        [Fact]
        public async Task FromTheHeight_ManyCancelsTakenOnOneVault_PutItsKeptPaymentsByDestinationOnceAtItsTurn()
        {
            const int cancels = 20;
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var (vault, _) = await AHeldRequestOnAFloodedVault();
                var held = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting)
                    .Where(w => w.Requester == Signers[0].Address && BtcWithdrawals.HeldSince(w) != null).Take(cancels).ToList();
                Assert.Equal(cancels, held.Count);
                // All taken in one block whose start has no budget left for them (they stay held).
                var at = Next(retry: false);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 20_000;
                try { await ValidThenApply(at, held.Select(w => Cancel(Signers[0], vault, w.RequestHash)).ToArray()); }
                finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; }
                Assert.All(held, w => Assert.NotNull(BtcAttestStore.Withdrawal(w.Ref)!.CancelRequestedAtVfxHeight));
                // The vault's next turn closes all of them, each a write: its payments are put by destination once, again only after a claim.
                var keys = BtcAttestStore.ScriptRowsForVault(vault).Count;
                var counts = CountedAttestStore.Install();
                var builds = BtcWithdrawals.IndexBuildsForTests;
                await Apply(Next(retry: false));
                builds = BtcWithdrawals.IndexBuildsForTests - builds;
                var keyReads = counts.Documents(BtcAttestStore.Scripts);
                var closed = held.Select(w => BtcAttestStore.Withdrawal(w.Ref)!).ToList();
                Assert.All(closed, w => Assert.NotEqual(VaultWithdrawalState.Waiting, w.State));
                var settled = closed.Count(w => w.State == VaultWithdrawalState.Settled);
                Assert.True(keyReads <= 4 * keys, $"{keyReads} key documents for {cancels} closes on a vault of {keys} keys");
                Assert.True(builds <= 2 + settled, $"{builds} builds for {cancels} closes ({settled} settled)");
            }
            finally { RestoreMatchHeights(prior); }
        }
    }
}
