using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A large vault's turn (from WithdrawalMatchBudgetHeight) reads the vault's key rows and figures once, not once for each row it matches:
    /// in one chain, three large vaults of eight keys each, with 5 rows, 50 rows, and 50 rows matched reading them again for every row.
    /// The key rows a turn reads are the same for 5 rows as for 50, on a vault short or not; reading them for every row reads more and
    /// decides the same.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ALargeVaultsTurn_ReadsItsKeyRowsOnce_WhateverTheNumberOfRows_AndDecidesAsReadingThemForEachRow(bool shortVault)
        {
            const int keys = 8;
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var shapes = new[] { (Rows: 5, Afresh: false), (Rows: 50, Afresh: false), (Rows: 50, Afresh: true) };
                var vaults = new List<((string Uid, Script Script) Vault, VfxTx[] Requests)>();
                foreach (var shape in shapes)
                {
                    var vault = await VaultOfKeys(keys);
                    await MineAndReport(Pay(vault.Script, 200_000_000));
                    await MineAndReport(Pay(vault.Script, 10_000_000));
                    await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5M, Signers[0]));
                    // A kept payment of nothing open (the vault large above one unit); for a short vault, 1 BTC of it sent elsewhere.
                    var big = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000_000);
                    var away = shortVault ? 100_000_000L : 10_000L;
                    await MineAndReport(Spending(big, (Elsewhere(), away), (vault.Script, big.ValueSats - away - 1_000)));
                    Assert.Equal(shortVault, BtcWithdrawals.ShortfallSatsOf(vault.Uid, Tip + 1) > 0);
                    // A payment of one row kept before the rows are asked for: the turn settles one row and marks the rest.
                    var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 10_000_000);
                    await MineAndReport(Spending(coin, (Destination, 100_000L - 1_000 - 100), (vault.Script, coin.ValueSats - 100_000 + 100)));
                    vaults.Add((vault, Array.Empty<VfxTx>()));
                }
                vaults = vaults.OrderBy(v => v.Vault.Uid, StringComparer.Ordinal)
                    .Select((v, i) => (v.Vault, Enumerable.Range(0, shapes[i].Rows).Select(_ => RequestBy(Signers[0], v.Vault.Uid, 100_000, 5)).ToArray())).ToList();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                // Every vault's rows held in one block (its budget spent): their turns come one a block, in that order.
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                await ValidThenApply(Next(retry: false), vaults.SelectMany(v => v.Requests).ToArray());
                BtcWithdrawals.LargeTurnsForTests = new();
                var read = new (long KeyRows, string Outcome)[shapes.Length];
                for (var turn = 0; turn < shapes.Length; turn++)
                {
                    // The vault of the first row in the turns has the next part.
                    var next = BtcAttestStore.FirstInTurns(1).Single().SmartContractUID;
                    var i = vaults.FindIndex(v => v.Vault.Uid == next);
                    BtcWithdrawals.LargeTurnReadsAfreshForTests = shapes[i].Afresh;
                    var counts = CountedAttestStore.Install();
                    await Apply(Next(retry: false)); // the budget still spent: nothing but the turn reads a vault for its rows
                    var keyRows = counts.Documents(BtcAttestStore.Scripts);
                    BtcWithdrawals.LargeTurnReadsAfreshForTests = false;
                    var (vault, requests) = vaults[i];
                    Assert.Equal(vault.Uid, BtcWithdrawals.LargeTurnsForTests!.Last().Vault);
                    Assert.Equal(1, requests.Count(r => Row(r, vault.Uid).State == VaultWithdrawalState.Settled));
                    Assert.Equal(requests.Length - 1, requests.Count(r => Row(r, vault.Uid).MatchMark != null));
                    read[i] = (keyRows, string.Join("\n", requests.Select(r => Row(r, vault.Uid)).Select(r =>
                        $"{r.State}|{r.ShortfallShareSats}|{r.MatchMark?.ShortSats}|{r.MatchMark?.BackingSats}|{r.MatchMark?.KeyRows}|{r.MatchMark?.GivenBackSats}").OrderBy(x => x, StringComparer.Ordinal)));
                }
                Assert.True(read[0].KeyRows == read[1].KeyRows, $"{read[0].KeyRows} key rows read in the turn of 5 rows, {read[1].KeyRows} in the turn of 50");
                Assert.True(read[2].KeyRows > read[1].KeyRows, $"read again for every row, {read[2].KeyRows} key rows; held for the turn, {read[1].KeyRows}");
                Assert.Equal(read[1].Outcome, read[2].Outcome);
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests, BtcWithdrawals.LargeVaultUnitsForTests) = (null, null, null);
                RestoreMatchHeights(prior);
            }
        }
    }
}
