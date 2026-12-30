using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task AReportCountsNewHoldsInTheShortfallWithoutReadingThemAllAgainForEachCoin()
        {
            var budget = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight,
                Globals.TakeoverPayoutBoundHeight, BtcWithdrawals.PaymentIndexOffForTests);
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1, 1);

                async Task<(long Reads, long Lookups, string Outcome)> Report(int count)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script);
                    await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (vault.Script, 20_000L)).ToArray()));
                    var requests = Enumerable.Range(0, count).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray();
                    await ValidThenApply(Next(retry: false), requests);
                    var waiting = Request(vault.Uid, 50_000, 2);
                    await ValidThenApply(Next(retry: false), waiting);
                    Assert.Equal(VaultWithdrawalState.Waiting, Row(waiting, vault.Uid).State);
                    var coins = requests.Select(t => BtcAttestStore.Coin(Row(t, vault.Uid).Pins.Single().Inputs.Single())!).ToList();
                    var tx = Pay(coins.Select(OutPointOf), (Destination, 10_000L), (vault.Script, coins.Sum(c => c.ValueSats) - 15_000));
                    var reads = BtcWithdrawals.AwaitedRowsReadForTests;
                    var lookups = BtcWithdrawals.HeldLookupsForTests;
                    var observed = new System.Collections.Generic.List<int>();
                    BtcWithdrawals.ReportHoldsForTests = observed.Add;
                    try { await MineAndReport(tx); }
                    finally { BtcWithdrawals.ReportHoldsForTests = null; }
                    if (!BtcWithdrawals.PaymentIndexOffForTests)
                        Assert.Equal(Enumerable.Range(1, count), observed.Distinct());
                    reads = BtcWithdrawals.AwaitedRowsReadForTests - reads;
                    var rows = requests.Select(t => Row(t, vault.Uid)).ToList();
                    Assert.All(rows, r => { Assert.Equal(VaultWithdrawalState.Held, r.State); Assert.Equal(tx.GetHash().ToString(), r.HeldForTxid); });
                    var kept = Assert.Single(BtcWithdrawals.AwaitedPayments(vault.Uid, Tip + 1, null));
                    Assert.Equal(tx.GetHash().ToString(), kept.Key);
                    Assert.Equal(15_000, kept.Value);
                    return (reads, BtcWithdrawals.HeldLookupsForTests - lookups, string.Join(",", rows.Append(Row(waiting, vault.Uid)).Select(r => $"{r.State}/{r.ShortfallShareSats}/{r.SettledTxid}")));
                }

                var small = await Report(6);
                var large = await Report(24);
                BtcWithdrawals.PaymentIndexOffForTests = true;
                var plain = await Report(24);
                Assert.Equal(plain.Outcome, large.Outcome);
                Console.WriteLine($"Counts held documents {small.Reads}, {large.Reads}, plain {plain.Reads}. Lookups {small.Lookups}, {large.Lookups}, plain {plain.Lookups}");
                Assert.True(large.Lookups <= small.Lookups + 1);
                Assert.True(large.Reads < plain.Reads);
                Assert.True(large.Reads <= 4 * (small.Reads + 2), $"Held rows read grew from {small.Reads} to {large.Reads}");
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight,
                    Globals.TakeoverPayoutBoundHeight, BtcWithdrawals.PaymentIndexOffForTests) = prior;
                RestoreBudgetHeights(budget);
            }
        }
    }
}
