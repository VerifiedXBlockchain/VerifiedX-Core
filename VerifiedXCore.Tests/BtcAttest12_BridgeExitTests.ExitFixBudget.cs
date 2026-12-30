using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Exits fixed in a report's retry, between tries of waiting requests on the same vault that read the coins of its fixed
    /// withdrawals (the retry goes by fee rate: one request above the exits' rate, two below): what the block's budgets count,
    /// and what becomes of every exit part and request, is the same as when nothing is kept across an exit's fix, and the tries
    /// after a fix read the vault's key rows fewer times.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>A new vault with six waiting exits and three waiting requests; then a report of coins that fix the exits.</summary>
        private async Task<(long Used, long HeldRows, string Outcome, long KeyLists, long EndReads)> ExitsFixedBetweenTriesOfTheSameVault(bool tight)
        {
            var (vault, script, burns) = await VaultWithWaitingExits(exits: 6, smallCoins: 0);
            // Waiting requests on the same vault that nothing free pays: each try reads the coins of its fixed withdrawals. One pays
            // more than the exits' rate and is tried before them, two pay less and are tried after their fixes.
            Assert.Equal(10L, BtcWithdrawals.ExitFeeRate);
            var big = new System.Collections.Generic.List<string>();
            foreach (var feeRate in new[] { 50, 5, 4 })
            {
                var tx = Request(vault, 0.004M, feeRate: feeRate);
                big.Add(tx.Hash);
                await Mine(tx);
            }
            await AdvanceTo(Tip + BtcAttestRules.StuckPinBlocks + 1);
            while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3)) await Apply(Tip + 1);
            var coins = Enumerable.Range(0, burns.Length).Select(_ => Pay(script, 60_000)).ToArray();
            var lists = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            var ends = BtcAttestStore.EndKeyCallsForTests;
            await ReportWith(_btc.Mine(coins));
            lists = BtcAttestStore.ScriptRowsForVaultCallsForTests - lists;
            ends = BtcAttestStore.EndKeyCallsForTests - ends;
            var used = (BtcWithdrawals.PinBudgetUsedForTests, BtcWithdrawals.HeldRowsUsedForTests);
            var rows = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting).Concat(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned))
                .OrderBy(r => r.RequestVfxHeight).ThenBy(r => r.IsBridgeExit).ThenBy(r => r.FeeRate)
                .Select(r => $"{r.IsBridgeExit}|{r.State}|{r.WaitingReason}|{string.Join(",", r.LiveCoins().Select(o => BtcAttestStore.Coin(o)!.ValueSats))}");
            return (used.Item1, used.Item2, string.Join("\n", rows), lists, ends);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExitsFixedInAPass_CountForTheBlocksBudgetAsWithNothingKept_AndEndTheSame(bool tight)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.HeldRowsBudgetForTests);
            BtcAttestRules.StuckPinBlocksOverride = 40;
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = (1, 1);
                if (tight) (BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.HeldRowsBudgetForTests) = (900, 3);
                await Start();
                var kept = BtcWithdrawals.KeptAcrossSettlements;
                var keeping = await ExitsFixedBetweenTriesOfTheSameVault(tight);
                var keptCount = BtcWithdrawals.KeptAcrossSettlements - kept;
                BtcWithdrawals.KeepAcrossWritesOffForTests = true;
                var readingAgain = await ExitsFixedBetweenTriesOfTheSameVault(tight);
                BtcWithdrawals.KeepAcrossWritesOffForTests = false;
                Assert.True(keptCount > 0, "nothing was kept across an exit's fix");
                Assert.Equal(readingAgain.Outcome, keeping.Outcome);
                Assert.Equal((readingAgain.Used, readingAgain.HeldRows), (keeping.Used, keeping.HeldRows));
                // Only a request for the current key is repeated when the pass discards its reads.
                // Neither mode should fetch a full history per exit.
                Assert.InRange(keeping.KeyLists, 0, 1);
                Assert.InRange(readingAgain.KeyLists, 0, 1);
                Assert.True(keeping.EndReads > 0 && keeping.EndReads < readingAgain.EndReads,
                    $"{keeping.EndReads} end reads kept, {readingAgain.EndReads} read again");
            }
            finally
            {
                BtcWithdrawals.KeepAcrossWritesOffForTests = false;
                BtcAttestRules.StuckPinBlocksOverride = null;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.HeldRowsBudgetForTests) = prior;
            }
        }
    }
}
