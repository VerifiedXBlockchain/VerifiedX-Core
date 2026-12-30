using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        // A payment the vault fixed, whose row another payment already settled. Only AsSigned needs the last link.
        private string SettledByAnother(string vault, string txid, string coin, int links)
        {
            using var write = StateWriteContext.WritingAt(Tip);
            for (int i = 0; i < links; i++)
            {
                var next = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    SmartContractUID = vault, Ref = "paid-" + txid, State = VaultWithdrawalState.Settled,
                    SettledTxid = next, AmountSats = 15_000, DestinationScriptHex = Destination.ToHex(),
                    Pins = new()
                    {
                        new VaultPin { Txid = txid, Inputs = new() { coin }, DestinationSats = 10_000 },
                        new VaultPin { Txid = next, ByUnfixedPayment = true, DestinationSats = 10_000 }
                    }
                });
                txid = next;
            }
            return txid;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task AReplacementCountsAnOlderMissBeforeDecidingWhetherToTryAWaitingRow(int room)
        {
            var budget = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, BtcWithdrawals.PinBudgetStartsUsedForTests,
                BtcWithdrawals.PaymentIndexOffForTests);
            try
            {
                await Start();
                Globals.SignedPaymentSettlesHeight = 1;
                BudgetFrom(true, reportBudget: BtcWithdrawals.PinMatchCharge + room);
                async Task<(VaultWithdrawalState State, long Charge)> Run(bool plain)
                {
                    BtcWithdrawals.PaymentIndexOffForTests = plain;
                    BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script);
                    await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[0]));
                    BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                    var request = RequestBy(Signers[0], vault.Uid, 15_000, 2);
                    await ValidThenApply(Next(retry: false), request);
                    await MineAndReport(Pay(vault.Script, 60_000));
                    var coin = Assert.Single(BtcAttestStore.FreeCoinsOf(vault.Uid));
                    var tx = Spending(coin, (Destination, 10_000L), (vault.Script, 45_000L));
                    SettledByAnother(vault.Uid, tx.GetHash().ToString(), coin.Outpoint, 2);
                    await MineAndReport(tx);
                    var row = Row(request, vault.Uid);
                    if (room == 2) Assert.Equal(tx.GetHash().ToString(), row.SettledTxid);
                    return (row.State, BtcWithdrawals.ReportBudgetUsedForTests);
                }

                var indexed = await Run(false);
                Assert.Equal(await Run(true), indexed);
                Assert.Equal(room == 1 ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Settled, indexed.State);
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, BtcWithdrawals.PinBudgetStartsUsedForTests,
                    BtcWithdrawals.PaymentIndexOffForTests) = prior;
                RestoreBudgetHeights(budget);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AReportFindsTheFirstReplacementByAmountAndLeavesTheLastLinkForSigning(bool exitsEligible)
        {
            var budget = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.SignedExitPaymentSettlesHeight,
                Globals.TakeoverPayoutBoundHeight, BtcWithdrawals.PaymentIndexOffForTests);
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.SignedPaymentSettlesHeight, Globals.SignedExitPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight)
                    = (1, exitsEligible ? 1 : long.MaxValue, 1);

                async Task<(long Reads, long Walk, long Matched, long Charge, string Outcome)> Report(int count, int links)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script);
                    await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (vault.Script, 40_000L)).ToArray()));
                    var requests = Enumerable.Range(0, count).Select(_ => Request(vault.Uid, 15_000, 2)).ToArray();
                    await ValidThenApply(Next(retry: false), requests);
                    var rows = requests.Select(t => Row(t, vault.Uid)).OrderBy(r => r.Ref, StringComparer.Ordinal).ToArray();
                    Assert.All(rows, r => Assert.True(r.Pins.Single().DestinationSats > 10_000));
                    using (StateWriteContext.WritingAt(Tip))
                    {
                        // Oldest exit needs more than the output. The second accepts exactly the share.
                        for (int i = 0; i < 2; i++)
                        {
                            rows[i].IsBridgeExit = true;
                            rows[i].MinPayoutShareSats = 10_001 - i;
                            BtcAttestStore.SaveWithdrawal(rows[i]);
                        }
                    }
                    await MineAndReport(Pay(null, Enumerable.Range(0, 6).Select(_ => (vault.Script, 60_000L)).ToArray()));
                    var free = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
                    var txs = free.Select((c, i) => Spending(c, (Destination, 10_000L), (vault.Script, c.ValueSats - (i == 5 ? 15_000 : 20_000)))).ToArray();
                    var last = txs.Select((tx, i) => SettledByAnother(vault.Uid, tx.GetHash().ToString(), free[i].Outpoint, links)).ToList();
                    var reads = BtcAttestStore.WithdrawalReadsForTests;
                    var walked = BtcWithdrawals.RowsWalkedForTests;
                    var matched = BtcWithdrawals.RowsMatchedForTests;
                    await MineAndReport(txs);
                    reads = BtcAttestStore.WithdrawalReadsForTests - reads;
                    walked = BtcWithdrawals.RowsWalkedForTests - walked;
                    matched = BtcWithdrawals.RowsMatchedForTests - matched;
                    var after = rows.Select(r => BtcAttestStore.Withdrawal(r.Ref)!).ToArray();
                    var settled = Assert.Single(after.Where(r => r.State == VaultWithdrawalState.Settled));
                    Assert.Equal(rows[exitsEligible ? 1 : 2].Ref, settled.Ref);
                    Assert.Equal(txs[5].GetHash().ToString(), settled.SettledTxid);
                    var payment = new VaultPaymentRow { SmartContractUID = vault.Uid, Txid = txs[0].GetHash().ToString() };
                    Assert.Equal(last[0], BtcWithdrawals.AsSigned(payment, Tip).Txid);
                    return (reads, walked, matched, BtcWithdrawals.ReportBudgetUsedForTests, string.Join(",", after.Select(r => $"{r.State}/{Array.FindIndex(txs, tx => tx.GetHash().ToString() == r.SettledTxid)}")));
                }

                var small = await Report(16, 4);
                var longer = await Report(16, 16);
                var large = await Report(64, 16);
                BtcWithdrawals.PaymentIndexOffForTests = true;
                var plain = await Report(64, 16);
                Assert.Equal(large.Outcome, plain.Outcome);
                Assert.Equal(plain.Charge, large.Charge);
                Console.WriteLine($"Counts first link {small.Reads}/{longer.Reads}, walked {longer.Walk}/{large.Walk}, matched {longer.Matched}/{large.Matched}, plain {plain.Walk}/{plain.Matched}");
                Assert.Equal(small.Reads, longer.Reads);
                Assert.True(large.Matched < plain.Matched / 4);
                Assert.True(large.Walk < 3 * longer.Walk);
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, Globals.SignedExitPaymentSettlesHeight,
                    Globals.TakeoverPayoutBoundHeight, BtcWithdrawals.PaymentIndexOffForTests) = prior;
                RestoreBudgetHeights(budget);
            }
        }
    }
}
