using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight the closes of rows whose cancel is taken count for an allowance of their own, outside each vault's
    /// share and the block's budget: another holder's cancels on a vault, block after block, never keep an honest request there held.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private static void ClosesLog(string line) => File.AppendAllText(Path.Combine(Path.GetTempPath(), "closes-apart.log"), line + "\n");

        [Theory]
        [InlineData(65, 1)]
        [InlineData(200, 1)]
        [InlineData(65, 3)]
        public async Task FromTheHeight_CancelsOnVaultsEveryBlock_DoNotKeepAnHonestRequestHeld(int perBlock, int vaultCount)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var vaults = new List<string>();
                for (var v = 0; v < vaultCount; v++)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await MineAndReport(Pay(null, Enumerable.Range(0, 40).Select(_ => (vault.Script, 5_000_000L)).ToArray()));
                    await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1M, Signers[0]));
                    vaults.Add(vault.Uid);
                }
                await ValidThenApply(Tip + 1, TransferTo(vaults[0], 0.01M, Signers[1]));
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                while (Tip % BtcAttestRules.TakeRetryBlocks != 5) await Apply(Tip + 1);
                var last = vaults.ToDictionary(v => v, _ => Array.Empty<VfxTx>());
                VfxTx honest = null!;
                long honestAt = 0, worstMs = 0, worstCloses = 0, worstBudget = 0, mostCloses = 0, cancelled = 0;
                for (var i = 0; i < 10; i++)
                {
                    if (i < 2) BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000; // the first blocks' budgets spent by others: the flood is held
                    var txs = new List<VfxTx>();
                    foreach (var v in vaults)
                    {
                        txs.AddRange(last[v].Where(t => Row(t, v) is { State: VaultWithdrawalState.Waiting, CancelRequestedAtVfxHeight: null }).Select(t => Cancel(Signers[0], v, t.Hash)));
                        last[v] = Enumerable.Range(0, perBlock / vaultCount).Select(_ => RequestBy(Signers[0], v, 100_000, 300)).ToArray();
                        txs.AddRange(last[v]);
                    }
                    if (i == 5) { honest = RequestBy(Signers[1], vaults[0], 100_000, 20); txs.Add(honest); honestAt = Tip + 1; }
                    var clock = Stopwatch.StartNew();
                    await Apply(Tip + 1, txs.ToArray());
                    clock.Stop();
                    BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                    if (i > 2 && clock.ElapsedMilliseconds > worstMs) (worstMs, worstCloses, worstBudget) = (clock.ElapsedMilliseconds, BtcWithdrawals.ClosesUsedForTests, BtcWithdrawals.PinBudgetUsedForTests);
                    mostCloses = Math.Max(mostCloses, BtcWithdrawals.ClosesUsedForTests);
                    if (honest != null) break;
                }
                // Tried in its own block (fixed, or waiting for coins the flood took first), not held back behind the closes.
                var row = Row(honest, vaults[0]);
                cancelled = vaults.Sum(v => BtcAttestStore.WithdrawalsOf(v, VaultWithdrawalState.Cancelled).Count);
                ClosesLog($"{perBlock} requests and cancels a block over {vaultCount} vault(s): honest request {row.State} ({row.WaitingReason}) in its block {honestAt}; {cancelled} cancelled, closes counted at most {mostCloses} a block; worst block {worstMs} ms, closes counted {worstCloses}, budget counted {worstBudget}");
                Assert.True(cancelled > 0, "nothing was closed");
                Assert.True(row.State != VaultWithdrawalState.Waiting || row.WaitingReason != BtcWithdrawals.PinBudgetWaitingReason, $"the honest request is held: {row.WaitingReason}");
            }
            finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; RestoreMatchHeights(prior); }
        }

        [Fact]
        public async Task FromTheHeight_CancelsStartedByRequestsAlone_DoNotKeepAnHonestRequestHeld()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var own = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 700).Select(_ => (own.Script, 200_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(own.Uid, 1M, Signers[0]));
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 200).Select(_ => (vault.Script, 1_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1M, Signers[0]));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[1]));
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
                // One block of a thousand requests, nothing set by hand: most of those on the vault are held.
                var mine = Enumerable.Range(0, 600).Select(_ => RequestBy(Signers[0], own.Uid, 100_000, 400)).ToList();
                var flood = Enumerable.Range(0, 400).Select(_ => RequestBy(Signers[0], vault.Uid, 100_000, 300)).ToList();
                await Apply(Tip + 1, mine.Concat(flood).ToArray());
                VfxTx honest = null!;
                for (var n = 0; n < 4; n++)
                {
                    var txs = flood.Where(t => Row(t, vault.Uid) is { State: VaultWithdrawalState.Waiting, CancelRequestedAtVfxHeight: null }).Select(t => Cancel(Signers[0], vault.Uid, t.Hash)).ToList();
                    var more = Enumerable.Range(0, 65).Select(_ => RequestBy(Signers[0], vault.Uid, 100_000, 300)).ToList();
                    flood.AddRange(more);
                    txs.AddRange(more);
                    if (n == 3) { honest = RequestBy(Signers[1], vault.Uid, 100_000, 20); txs.Add(honest); }
                    await Apply(Tip + 1, txs.ToArray());
                }
                var row = Row(honest, vault.Uid);
                Assert.True(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Cancelled).Count > 0, "nothing was closed");
                Assert.True(row.State != VaultWithdrawalState.Waiting || row.WaitingReason != BtcWithdrawals.PinBudgetWaitingReason, $"the honest request is held: {row.WaitingReason}");
            }
            finally { RestoreMatchHeights(prior); }
        }
    }
}
