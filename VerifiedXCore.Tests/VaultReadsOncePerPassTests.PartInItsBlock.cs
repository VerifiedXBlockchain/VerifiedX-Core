using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A part of a large vault's pass ends before the payments written in its own block: a 30th block's retry claims two payments before the
    /// part, and a report later in that block keeps a payment of a row of the pass, its place in the change index before or after those two. The row is settled by
    /// it, never fixed on the vault's coins (paid twice) nor cancelled and refunded though paid.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public async Task ARowPaidByAReportInTheBlockOfItsPart_IsSettledByIt_WhereverItsPlaceFalls(bool placeBeforeTheClaimed, bool cancel)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            BtcWithdrawals.CheckFixesAgainstKeptForTests = true;
            BtcWithdrawals.FixMismatchesForTests.Clear();
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests) = (1, 2);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, (vault.Script, 100_000_000L), (vault.Script, 99_900L), (vault.Script, 99_900L)));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.9M, Signers[0]));
                for (var n = 0; n < 8; n++) KeptAtHeight(vault.Uid, n, Tip, "0014" + new string('b', 40), 5_000 + n); // the vault's older payments
                async Task OverItsBudget(Func<Task> step) { BtcWithdrawals.ReportBudgetForTests = 0; try { await step(); } finally { BtcWithdrawals.ReportBudgetForTests = null; } }
                // Withdrawals fixed on the vault's coins; A1 and A2 then wait for coins.
                var fixedOnes = new[] { 60_000_000L, 99_000L, 99_000L }.Select(v => RequestTo(Signers[0], vault.Uid, v, 5, AnyAddress())).ToArray();
                await ValidThenApply(Tip + 1, fixedOnes);
                while (fixedOnes.Any(f => Row(f, vault.Uid).State == VaultWithdrawalState.Waiting)) await Apply(Tip + 1);
                var addresses = new[] { AnyAddress(), AnyAddress() };
                while (Tip % 30 != 2) await Apply(Tip + 1);
                var a = addresses.Select(x => RequestTo(Signers[0], vault.Uid, 100_000, 30, x)).ToArray();
                await ValidThenApply(Tip + 1, a);
                while (Tip % 30 != 20) await Apply(Tip + 1);
                var to = AnyAddress();
                var r = RequestTo(Signers[0], vault.Uid, 60_000, 30, to);
                await ValidThenApply(Tip + 1, r);
                while (Tip % 30 != 27) await Apply(Tip + 1);
                // 28, 29: a key holder pays A1 and A2 from the coins of the fixed ones, in busy blocks (their budgets spent elsewhere).
                var coins = BtcAttestStore.CoinsOf(vault.Uid).Where(c => c.ValueSats == 99_900).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
                var paysA = a.Select((x, k) => Spending(coins[k], (ScriptOf(addresses[k]), 100_000 - 500))).ToArray();
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                foreach (var pay in paysA) await OverItsBudget(() => MineAndReport(pay));
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                // 30: the retry claims A1's and A2's payments, R's part runs, and then the block's report shows a payment of R.
                // Their places in the change index (the block's height, then each payment's tag): R's payment before both, or after both.
                string Place(BtcTx tx) => BtcAttestStore.OrderTagOf(VaultPaymentRow.IdOf(tx.GetHash().ToString(), vault.Uid));
                var ids = paysA.Select(Place).OrderBy(t => t, StringComparer.Ordinal).ToArray();
                var from = BtcAttestStore.CoinsOf(vault.Uid).Single(c => c.ValueSats == 100_000_000);
                BtcTx payR;
                // Keep the payment within the allowed shortfall. If all those amounts have been tried,
                // vary the transaction lock time (the input is final) instead of making the payment too small to match.
                var variant = 0L;
                do
                {
                    var less = Math.Min(variant, BtcCanonicalWithdrawal.DustSats);
                    payR = Spending(from, (ScriptOf(to), 60_000 - 500 - less), (vault.Script, from.ValueSats - 60_000 + less));
                    payR.LockTime = new NBitcoin.LockTime((uint)(variant - less));
                    variant++;
                }
                while (placeBeforeTheClaimed ? string.CompareOrdinal(Place(payR), ids[0]) > 0 : string.CompareOrdinal(Place(payR), ids[1]) < 0);
                await OverItsBudget(() => MineAndReport(payR));
                var txid = payR.GetHash().ToString();
                Assert.NotNull(BtcAttestStore.Payment(txid, vault.Uid));
                // Its requester's cancel, while it waits (settled already, it is refused: right, as it is paid).
                if (cancel && Row(r, vault.Uid).State == VaultWithdrawalState.Waiting) await ValidThenApply(Tip + 1, Cancel(Signers[0], vault.Uid, r.Hash));
                for (var b = 0; b < 8; b++) await Apply(Tip + 1);
                var row = Row(r, vault.Uid);
                Assert.True(row.State == VaultWithdrawalState.Settled, $"{row.State} with {row.Pins.Count} pins while its payment is kept, claimed by {BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef ?? "nobody"}; {string.Join("; ", BtcWithdrawals.FixMismatchesForTests)}");
                Assert.Equal(txid, row.SettledTxid);
                Assert.Empty(BtcWithdrawals.FixMismatchesForTests);
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests, BtcWithdrawals.ReportBudgetForTests, BtcWithdrawals.CheckFixesAgainstKeptForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null, null, false, null);
                RestoreMatchHeights(prior);
            }
        }
    }
}
