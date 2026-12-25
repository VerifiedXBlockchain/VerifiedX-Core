using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A large vault's turn (from WithdrawalMatchBudgetHeight) reads the vault's key rows and figures once, not once for each row it matches:
    /// the key rows a turn reads are the same for 5 rows and for 50, on a vault short or not. And what it decides is what reading them
    /// again for every row decides.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private static readonly ConcurrentDictionary<string, (long KeyRows, string Outcome)> LargeTurnReads = new();

        [Theory]
        [InlineData(5, false, false)]
        [InlineData(50, false, false)]
        [InlineData(5, true, false)]
        [InlineData(50, true, false)]
        [InlineData(50, false, true)]
        [InlineData(50, true, true)]
        public async Task ALargeVaultsTurn_ReadsItsKeyRowsOnce_WhateverTheNumberOfRows_AndDecidesAsReadingThemForEachRow(int rows, bool shortVault, bool afresh)
        {
            const int keys = 8;
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var vault = await VaultOfKeys(keys);
                await MineAndReport(Pay(vault.Script, 200_000_000));
                await MineAndReport(Pay(vault.Script, 10_000_000));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5M, Signers[0]));
                // A kept payment of nothing open (the vault large above one unit); for a short vault, 1 BTC of it sent elsewhere.
                var big = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000_000);
                var away = shortVault ? 100_000_000L : 10_000L;
                await MineAndReport(Spending(big, (Elsewhere(), away), (vault.Script, big.ValueSats - away - 1_000)));
                Assert.Equal(shortVault, BtcWithdrawals.ShortfallSatsOf(vault.Uid, Tip + 1) > 0);
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null));
                // A payment of one row kept before the rows are asked for; the rows held: the turn settles one row and marks the rest.
                var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 10_000_000);
                await MineAndReport(Spending(coin, (Destination, 100_000L - 1_000 - 100), (vault.Script, coin.ValueSats - 100_000 + 100))); // kept: nothing asks yet
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                var requests = Enumerable.Range(0, rows).Select(_ => RequestBy(Signers[0], vault.Uid, 100_000, 5)).ToArray();
                await ValidThenApply(Next(retry: false), requests);
                Assert.All(requests, r => Assert.NotNull(BtcWithdrawals.HeldSince(Row(r, vault.Uid))));

                // Its turn, in a block whose budget is spent: nothing but the turn reads the vault for its rows.
                BtcWithdrawals.LargeTurnsForTests = new();
                BtcWithdrawals.LargeTurnReadsAfreshForTests = afresh;
                var counts = CountedAttestStore.Install();
                await Apply(Next(retry: false));
                var keyRows = counts.Documents(BtcAttestStore.Scripts);
                BtcWithdrawals.LargeTurnReadsAfreshForTests = false;
                Assert.Single(BtcWithdrawals.LargeTurnsForTests!);
                var outcome = string.Join("\n", requests.Select(r => Row(r, vault.Uid)).Select(r =>
                    $"{r.State}|{r.ShortfallShareSats}|{r.MatchMark?.ShortSats}|{r.MatchMark?.BackingSats}|{r.MatchMark?.KeyRows}|{r.MatchMark?.GivenBackSats}").OrderBy(x => x, StringComparer.Ordinal));
                Assert.Equal(1, requests.Count(r => Row(r, vault.Uid).State == VaultWithdrawalState.Settled));
                Assert.Equal(rows - 1, requests.Count(r => Row(r, vault.Uid).MatchMark != null));
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "large-turn-reads.log"), $"{rows} rows, short {shortVault}, afresh {afresh}: {keyRows} key rows read in the turn's block\n");
                LargeTurnReads[$"{rows}|{shortVault}|{afresh}"] = (keyRows, outcome);
                // Once both sizes have run: the same key rows for 5 rows as for 50; and reading afresh for every row decides the same.
                if (!afresh && LargeTurnReads.TryGetValue($"{(rows == 5 ? 50 : 5)}|{shortVault}|False", out var other))
                    Assert.True(other.KeyRows == keyRows, $"{keyRows} key rows read for {rows} rows, {other.KeyRows} for the other size");
                if (rows == 50 && LargeTurnReads.TryGetValue($"50|{shortVault}|{!afresh}", out var otherWay))
                {
                    Assert.Equal(otherWay.Outcome, outcome);
                    if (afresh) Assert.True(keyRows > otherWay.KeyRows, $"read afresh for every row, {keyRows} key rows; held for the turn, {otherWay.KeyRows}");
                }
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null);
                RestoreMatchHeights(prior);
            }
        }
    }
}
