using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a Bitcoin report's payments cost: from WithdrawalMatchBudgetHeight matching a report's transactions to open rows and
    /// settling rows by them count for a budget of the report's own, and once it is spent a transaction is kept as a payment for the
    /// passes after it; a settlement counts its coins for the block's budget in a pass, and a vault's kept payments count by their
    /// size. At any height: a payment kept by an earlier coin of the report is not read again for each coin, a settlement looks each
    /// script up once, and a payment of many coins that settled a row does not read it again for each coin. Below the height, the
    /// same results as before.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private static OutPoint OutPointOf(VaultCoinRow coin)
        {
            var split = coin.Outpoint.LastIndexOf(':');
            return new OutPoint(uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..]));
        }

        private (long Match, long Value, long Pin, int? Budget, int? Report) BudgetHeights() =>
            (Globals.WithdrawalMatchBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.ReportBudgetForTests);

        private static void RestoreBudgetHeights((long Match, long Value, long Pin, int? Budget, int? Report) prior) =>
            (Globals.WithdrawalMatchBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.ReportBudgetForTests) = prior;

        private static void BudgetFrom(bool fromTheHeight, int? reportBudget = null, int? blockBudget = null)
        {
            (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (1, 1);
            Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
            BtcWithdrawals.ReportBudgetForTests = reportBudget;
            BtcWithdrawals.PinCoinReadBudgetForTests = blockBudget;
        }

        /// <summary>
        /// The reviewer's shape for a short vault, scaled: the owner asks for <paramref name="held"/> withdrawals each fixed on a coin
        /// of its own and <paramref name="waiting"/> more to the same address that nothing pays, and passes the rest of its vBTC on to
        /// another account of its own; then one Bitcoin transaction of the vault's key spends every held coin, sending dust to that address and
        /// the rest elsewhere, so the vault holds less than it owes. The report's rows matched and kept payments read, and the outcome.
        /// </summary>
        private async Task<(long RowsMatched, long PaymentReads, string Outcome)> APaymentSpendingHeldCoinsOfAShortVault(int held, int waiting, int dustOutputs)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 200_000_000));
            await MineAndReport(Pay(null, Enumerable.Range(0, held).Select(_ => (vault.Script, 20_000L)).ToArray()));
            await ValidThenApply(Tip + 1, Request(vault.Uid, 40_000_000, BtcCanonicalWithdrawal.MaxFeeRate));
            var fixedOnes = Enumerable.Range(0, held).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray();
            await ValidThenApply(Tip + 1, fixedOnes);
            var requests = Enumerable.Range(0, waiting).Select(n => Request(vault.Uid, 10_000, 2 + n % 48)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
            // What the owner has left goes to another account of its own: nothing of the owner's covers what the payment takes.
            await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5949M, Signers[0]));
            var coins = fixedOnes.Select(r => BtcAttestStore.Coin(Row(r, vault.Uid).Pins.Single().Inputs.Single())!).ToList();
            var outputs = Enumerable.Range(0, dustOutputs).Select(i => (Destination, 546L + i % 7)).ToList();
            outputs.Add((Elsewhere(), held * 20_000L - outputs.Sum(o => o.Item2) - 2_000));
            var tx = Pay(coins.Select(OutPointOf), outputs.ToArray());
            var (rows, reads) = (BtcWithdrawals.RowsMatchedForTests, BtcAttestStore.PaymentReadsForTests);
            await MineAndReport(tx);
            (rows, reads) = (BtcWithdrawals.RowsMatchedForTests - rows, BtcAttestStore.PaymentReadsForTests - reads);
            Assert.True(BtcWithdrawals.ShortfallSatsOf(vault.Uid, Tip + 1) > 0, "the vault is not short");
            var outcome = string.Join("\n", fixedOnes.Concat(requests).Select(r => Row(r, vault.Uid)).Select(r => $"{r.State}|{r.ShortfallShareSats}|{r.SettledTxid != null}"))
                + $"\nkept {BtcAttestStore.PaymentsOf(vault.Uid).Count}";
            return (rows, reads, outcome);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AReportOfOnePayment_HoldsTheFixedRequests_AndCountsThePaymentOnce(bool fromTheHeight)
        {
            var budget = BudgetHeights();
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight);
            try
            {
                await Start();
                BudgetFrom(fromTheHeight);
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1, 1);

                async Task<(long Figures, long Read, string Outcome)> Report(int count)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script);
                    await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (vault.Script, 20_000L)).ToArray()));
                    var requests = Enumerable.Range(0, count).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray();
                    await ValidThenApply(Next(retry: false), requests);
                    var coins = requests.Select(t => BtcAttestStore.Coin(Row(t, vault.Uid).Pins.Single().Inputs.Single())!).ToList();
                    // Pays the requested amount with its fee, below the fixed payout. It awaits booking.
                    var tx = Pay(coins.Select(OutPointOf), (Destination, 10_000L), (vault.Script, coins.Sum(c => c.ValueSats) - 15_000));
                    var figures = BtcWithdrawals.OwnerFigureReads;
                    var read = BtcWithdrawals.AwaitedRowsReadForTests;
                    await MineAndReport(tx);
                    figures = BtcWithdrawals.OwnerFigureReads - figures;
                    read = BtcWithdrawals.AwaitedRowsReadForTests - read;
                    var txid = tx.GetHash().ToString();
                    var rows = requests.Select(t => Row(t, vault.Uid)).ToList();
                    Assert.All(rows, row =>
                    {
                        Assert.Equal(VaultWithdrawalState.Held, row.State);
                        Assert.Equal(txid, row.HeldForTxid);
                    });
                    var awaiting = BtcWithdrawals.AwaitedPayments(vault.Uid, Tip + 1, null);
                    Assert.Single(awaiting);
                    Assert.Equal(15_000L, awaiting[txid]);
                    return (figures, read, string.Join("\n", rows.Select(r => $"{r.State}|{r.ShortfallShareSats}|{r.SettledTxid}")));
                }

                var few = await Report(3);
                var more = await Report(18);
                Assert.True(more.Figures <= few.Figures + 1, $"Owner reads grew from {few.Figures} to {more.Figures}");
                Assert.True(more.Read <= 6 * (few.Read + 3), $"Held rows read grew from {few.Read} to {more.Read}");
                BtcWithdrawals.PaymentIndexOffForTests = true;
                Assert.Equal(more.Outcome, (await Report(18)).Outcome);
            }
            finally
            {
                BtcWithdrawals.PaymentIndexOffForTests = false;
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = prior;
                RestoreBudgetHeights(budget);
            }
        }

        [Fact]
        public async Task AnOutputOutsideThePayableRange_NeedsNoKeyLookup()
        {
            await Start();
            var row = new VaultWithdrawalRow
            {
                Ref = "amount", SmartContractUID = "vault", State = VaultWithdrawalState.Waiting,
                DestinationScriptHex = Destination.ToHex(), AmountSats = 10_000,
            };
            var outputs = new List<BtcTxOutput> { new() { ScriptHex = row.DestinationScriptHex, Sats = 12_000 } };
            var before = BtcAttestStore.ScriptRowCallsForTests;
            Assert.Null(BtcWithdrawals.PaidOutput(row, outputs, 12_500, Tip + 1, null));
            Assert.Equal(before, BtcAttestStore.ScriptRowCallsForTests);
            var matching = new List<BtcTxOutput> { new() { ScriptHex = row.DestinationScriptHex, Sats = 9_500 } };
            Assert.Same(matching[0], BtcWithdrawals.PaidOutput(row, matching, 10_000, Tip + 1, null));
            Assert.Equal(before + 1, BtcAttestStore.ScriptRowCallsForTests);
            var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { row.DestinationScriptHex.ToUpperInvariant() };
            Assert.Null(BtcWithdrawals.PaidOutput(row, matching, 10_000, Tip + 1, null, own));
            Assert.Equal(before + 1, BtcAttestStore.ScriptRowCallsForTests);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReportBudget_CanRunOutWithinOnePayment_AndThePassStillSettlesTheSameRequest(bool fromTheHeight)
        {
            const int waiting = 12;
            var prior = BudgetHeights();
            try
            {
                await Start();
                // The holder check, its void and the first match leave room for two waiting rows.
                BudgetFrom(fromTheHeight, reportBudget: BtcWithdrawals.PinFixCharge + 2 * BtcWithdrawals.PinMatchCharge + 2);
                var (rows, outcome, kept, paid, txid, claimedBy) = await PaymentsEachSpendingAHeldCoin(2, waiting);
                Assert.Equal(VaultWithdrawalState.Settled, paid.State);
                Assert.Equal(txid, paid.SettledTxid);
                Assert.Single(outcome.Split('\n').Where(l => l == "Settled|True"));
                Assert.Equal(1, kept);
                if (fromTheHeight)
                {
                    Assert.Equal(paid.Ref, claimedBy);
                    Assert.Equal(2, rows);
                }
                else
                {
                    Assert.Null(claimedBy);
                    Assert.True(rows >= waiting);
                }
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APaymentSpendingHeldCoinsOfAShortVault_FromTheHeight_IsMatchedNoMoreThanTheReportsBudget_AndBelowItAsBefore(bool fromTheHeight)
        {
            const int held = 20, waiting = 60, budget = 300;
            var prior = DevnetMatchHeights();
            var priorBudget = BudgetHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                BudgetFrom(fromTheHeight, reportBudget: budget);
                var once = await APaymentSpendingHeldCoinsOfAShortVault(held, waiting, 40);
                var report = (once.RowsMatched, once.PaymentReads);
                BtcWithdrawals.PaymentIndexOffForTests = true;
                var asBefore = await APaymentSpendingHeldCoinsOfAShortVault(held, waiting, 40);
                BtcWithdrawals.PaymentIndexOffForTests = false;
                // Kept by its first coin, the payment is not read again for each further coin (and its whole text with it).
                Assert.True(report.PaymentReads <= 2, $"the kept payment was read {report.PaymentReads} times");
                if (fromTheHeight)
                    // Each coin's void changes the short vault's figures, so each coin matched the payment to every open row again. Once
                    // the budget is spent only the fixed rows are, for each coin (a fixed row it pays would be paid again otherwise).
                    Assert.True(report.RowsMatched <= budget + held + waiting + held * held, $"{report.RowsMatched} rows matched, budget {budget}");
                else
                {
                    Assert.Equal(asBefore.Outcome, once.Outcome);
                    Assert.True(report.RowsMatched > held * waiting / 2, $"only {report.RowsMatched} rows matched: the vault is not short");
                }
            }
            finally { BtcWithdrawals.PaymentIndexOffForTests = false; RestoreBudgetHeights(priorBudget); RestoreMatchHeights(prior); }
        }

        /// <summary>
        /// Withdrawals of 15,000 sats each fixed on a coin of their own and requests waiting for the same address, one of them for
        /// 12,000 sats (no fixed one is owed that); then one report of a Bitcoin transaction for each held coin, each sending dust to
        /// that address, the last paying the 12,000-sat request too. The rows the report matched, what became of the requests, the
        /// payments kept, and the 12,000-sat request, the last transaction and the kept payment that request claimed (if any).
        /// </summary>
        private async Task<(long RowsMatched, string Outcome, int Kept, VaultWithdrawalRow Paid, string PayingTxid, string? ClaimedBy)> PaymentsEachSpendingAHeldCoin(int held, int waiting)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, held).Select(_ => (vault.Script, 20_000L)).ToArray()));
            var fixedOnes = Enumerable.Range(0, held).Select(_ => Request(vault.Uid, 15_000, 10)).ToArray();
            await ValidThenApply(Tip + 1, fixedOnes);
            // The 12,000-sat one at a higher fee rate: tried first in the pass after the report, before the vault's share can be spent.
            var requests = Enumerable.Range(0, waiting).Select(i => i == waiting / 2 ? Request(vault.Uid, 12_000, 3) : Request(vault.Uid, 10_000, 2)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
            var coins = fixedOnes.Select(r => BtcAttestStore.Coin(Row(r, vault.Uid).Pins.Single().Inputs.Single())!).ToList();
            var txs = coins.Select((c, i) => i < coins.Count - 1
                ? Pay(new[] { OutPointOf(c) }, (Destination, 546L), (Elsewhere(), c.ValueSats - 546 - 1_000))
                : Pay(new[] { OutPointOf(c) }, (Destination, 12_000L - 500), (Elsewhere(), c.ValueSats - 12_000))).ToArray();
            var rows = BtcWithdrawals.RowsMatchedForTests;
            await MineAndReport(txs);
            rows = BtcWithdrawals.RowsMatchedForTests - rows;
            var outcome = string.Join("\n", fixedOnes.Concat(requests).Select(r => Row(r, vault.Uid)).Select(r => $"{r.State}|{r.SettledTxid != null}"));
            var payingTxid = txs[^1].GetHash().ToString();
            return (rows, outcome, BtcAttestStore.PaymentsOf(vault.Uid).Count(p => p.ClaimedByRef == null), Row(requests[waiting / 2], vault.Uid), payingTxid,
                BtcAttestStore.Payment(payingTxid, vault.Uid)?.ClaimedByRef);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ManyPaymentsOfOneReport_FromTheHeight_AreMatchedNoMoreThanItsBudget_AndKeptForThePassesAfterIt(bool fromTheHeight)
        {
            const int held = 16, waiting = 50, budget = 300;
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(fromTheHeight, reportBudget: budget);
                var (rows, outcome, kept, paid, payingTxid, claimedBy) = await PaymentsEachSpendingAHeldCoin(held, waiting);
                // The 12,000-sat request is paid by the last payment either way, and nothing else is: in the report below the height,
                // from it by the pass after the report, which claims the payment the report kept.
                Assert.Single(outcome.Split('\n').Where(l => l == "Settled|True"));
                Assert.Equal(VaultWithdrawalState.Settled, paid.State);
                Assert.Equal(payingTxid, paid.SettledTxid);
                if (fromTheHeight)
                {
                    Assert.Equal(paid.Ref, claimedBy);
                    Assert.Equal(held - 1, kept);
                    // Once the budget is spent each payment is matched to the fixed rows only.
                    Assert.True(rows <= budget + waiting + held * held, $"{rows} rows matched, budget {budget}");
                }
                else
                {
                    Assert.Null(claimedBy); // settled in the report: never kept
                    Assert.Equal(held - 1, kept);
                    Assert.True(rows >= (held - 1) * waiting, $"{rows} rows matched"); // each payment on every open row at its address
                }
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task ARequestAKeptPaymentOfManyOutputsSettles_LooksUpEachScriptOnce_WithTheSameChange()
        {
            const int strangers = 150, dustHome = 40;
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(vault.Script, 200_000));
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
            var outputs = new List<(Script, long)> { (Destination, 10_000L - 500) };
            for (var i = 0; i < strangers; i++) outputs.Add((Elsewhere(), 546L));
            for (var i = 0; i < dustHome; i++) outputs.Add((vault.Script, 600L));
            outputs.Add((vault.Script, coin.ValueSats - 500 - outputs.Sum(o => o.Item2)));
            await MineAndReport(Pay(new[] { OutPointOf(coin) }, outputs.ToArray()));
            Assert.Single(BtcAttestStore.PaymentsOf(vault.Uid));

            var request = Request(vault.Uid, 10_000, 2);
            var lookups = BtcAttestStore.ScriptRowCallsForTests;
            await ValidThenApply(Next(retry: false), request);
            lookups = BtcAttestStore.ScriptRowCallsForTests - lookups;
            var row = Row(request, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Settled, row.State);
            // The change is what the payment sent back to the vault's key, as looking each output up gives.
            Assert.Equal(outputs.Skip(1).Where(o => o.Item1 == vault.Script).Sum(o => o.Item2), row.Pins.Single(p => p.Txid == row.SettledTxid).ChangeSats);
            Assert.True(lookups < 20, $"{lookups} script lookups for a payment of {outputs.Count} outputs");
        }

        /// <summary>
        /// A waiting request of 60,000 sats on a vault of 1,000-sat coins (a withdrawal may spend at most 50), and one Bitcoin
        /// transaction that spends <paramref name="coins"/> of them and pays it. The rows read in that report, and what became of it.
        /// </summary>
        private async Task<(long Reads, string Outcome)> APaymentOfManyCoinsSettlesOneRequest(int coins)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, coins).Select(_ => (vault.Script, 1_000L)).ToArray()));
            var request = Request(vault.Uid, 60_000, 2);
            await ValidThenApply(Next(retry: false), request);
            Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);
            var free = BtcAttestStore.FreeCoinsOf(vault.Uid).ToList();
            var tx = Pay(free.Select(OutPointOf), (Destination, 60_000L - 500), (vault.Script, free.Sum(c => c.ValueSats) - 60_000));
            var reads = BtcAttestStore.WithdrawalReadsForTests;
            await MineAndReport(tx);
            reads = BtcAttestStore.WithdrawalReadsForTests - reads;
            var row = Row(request, vault.Uid);
            var outcome = $"{row.State}|{row.SettledTxid == tx.GetHash().ToString()}|{row.Pins.Count}|"
                + string.Join(",", free.Select(c => BtcAttestStore.Coin(c.Outpoint)!).Select(c => $"{c.Status}:{c.PinnedToRef == row.Ref}:{c.AlsoPinnedTo?.Count ?? 0}"));
            return (reads, outcome);
        }

        [Fact]
        public async Task APaymentOfManyCoinsThatSettledARequest_DoesNotReadItAgainForEachCoin_WithTheSameResults()
        {
            const int coins = 120;
            await Start();
            var once = await APaymentOfManyCoinsSettlesOneRequest(coins);
            BtcWithdrawals.SettledAloneOffForTests = true;
            try
            {
                var asBefore = await APaymentOfManyCoinsSettlesOneRequest(coins);
                Assert.Equal(asBefore.Outcome, once.Outcome);
                Assert.StartsWith("Settled|True|", once.Outcome);
                // Each further coin read the settled row as its holder and once for each state a row can be in, about nine times a
                // coin. Passing over the row the transaction settled alone saves those reads, and so do the reads of rows kept within
                // the report's step (BtcWithdrawals.RowReads), each without the other: both modes read the settled row a few times.
                Assert.True(once.Reads <= 2, $"{once.Reads} rows read for {coins} coins");
                Assert.True(asBefore.Reads <= 12, $"{asBefore.Reads} rows read for {coins} coins without passing over the settled row");
            }
            finally { BtcWithdrawals.SettledAloneOffForTests = false; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task KeptPaymentsOfManyCoins_FromTheHeight_CountTheCoinsTheySettleWith_ForTheBlocksBudget(bool fromTheHeight)
        {
            const int coinsEach = 60;
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Range(0, 2 * coinsEach).Select(_ => (vault.Script, 1_000L)).ToArray()));
                var free = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
                // Two payments of 60 coins each, each paying 30,000 sats (less its fee) to the address: kept, nothing is open.
                await MineAndReport(Enumerable.Range(0, 2).Select(i => free.Skip(i * coinsEach).Take(coinsEach).ToList())
                    .Select(part => Pay(part.Select(OutPointOf), (Destination, 30_000L - 500), (vault.Script, part.Sum(c => c.ValueSats) - 30_000))).ToArray());
                Assert.Equal(2, BtcAttestStore.PaymentsOf(vault.Uid).Count);
                // A budget one settlement of 60 coins spends (125 + 20 for each coin) from the height.
                BudgetFrom(fromTheHeight, blockBudget: 1_000);
                var requests = new[] { Request(vault.Uid, 30_000, 3), Request(vault.Uid, 30_000, 2) };
                await ValidThenApply(Next(retry: false), requests);
                var states = requests.Select(r => Row(r, vault.Uid)).ToList();
                Assert.Equal(VaultWithdrawalState.Settled, states[0].State);
                if (fromTheHeight)
                {
                    Assert.True(BtcWithdrawals.PinBudgetUsedForTests >= BtcWithdrawals.PinFixCharge + BtcWithdrawals.PinCoinWriteCharge * coinsEach, $"{BtcWithdrawals.PinBudgetUsedForTests} counted");
                    Assert.Equal(VaultWithdrawalState.Waiting, states[1].State);
                    Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, states[1].WaitingReason);
                    await Apply(Tip + 1);
                    Assert.Equal(VaultWithdrawalState.Settled, Row(requests[1], vault.Uid).State); // tried first at the next block's start
                }
                else Assert.Equal(VaultWithdrawalState.Settled, states[1].State);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task KeptPaymentsOfManyOutputs_FromTheHeight_CountForTheBlocksBudgetByTheirSize(bool fromTheHeight)
        {
            const int payments = 5, outputsEach = 200;
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 300_000L)).ToArray()));
                // Payments of the vault's key with many outputs that pay nothing open.
                await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c =>
                {
                    var outputs = Enumerable.Range(0, outputsEach).Select(_ => (Elsewhere(), 546L)).ToList();
                    outputs.Add((vault.Script, c.ValueSats - 2_000 - outputs.Sum(o => o.Item2)));
                    return Pay(new[] { OutPointOf(c) }, outputs.ToArray());
                }).ToArray());
                Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
                BudgetFrom(fromTheHeight);
                await ValidThenApply(Next(retry: false), Request(vault.Uid, 10_000, 2));
                // Counted for the vault's share: one for each payment and one for each OutputsPerUnit of their outputs; nothing below the height.
                var used = BtcWithdrawals.VaultMatchUsedForTests(vault.Uid);
                var size = payments + payments * (outputsEach + 2) / BtcWithdrawals.OutputsPerUnit;
                if (fromTheHeight) Assert.True(used >= size, $"{used} counted for {payments} payments of {outputsEach} outputs");
                else Assert.Equal(0, used);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// A fixed withdrawal R of vault V1, and a Bitcoin transaction of V1's key that pays R's destination its amount from a free
        /// coin R does not hold (signed on a chain this node has left). Earlier in the same report, payments of many small coins of
        /// vault V2 that each settle a waiting request of V2, whose settlements spend the report's budget. R is settled by that
        /// transaction on both sides of the height, its own transaction given up: fixed rows are matched once the budget is spent.
        /// </summary>
        [Theory]
        [InlineData(false, 80, 300)]
        [InlineData(true, 80, 300)]
        [InlineData(true, 2_500, null)] // the block's own budget: two payments of 1,250 coins spend it
        public Task AFixedRowAPaymentOfOtherCoinsPays_IsSettledByIt_ThoughTheReportsBudgetIsSpent(bool fromTheHeight, int smallCoins, int? reportBudget) =>
            OtherCoinsPayFixedRow(fromTheHeight, smallCoins, reportBudget, split: false);

        [Fact]
        public Task AFixedRowAPaymentOfOtherCoinsPays_IsSettledAcrossTheScannersTwoReports() =>
            OtherCoinsPayFixedRow(true, 2_500, null, split: true);

        private async Task OtherCoinsPayFixedRow(bool fromTheHeight, int smallCoins, int? reportBudget, bool split)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(fromTheHeight, reportBudget: reportBudget);
                var destR = Elsewhere();
                var destW = Elsewhere();
                var v1 = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(v1.Uid, v1.Script);
                await MineAndReport(Pay(null, (v1.Script, 20_000L), (v1.Script, 20_000L)));
                var r = Request(v1.Uid, 15_000, 10, destR.GetDestinationAddress(Network.Main)!.ToString());
                await ValidThenApply(Next(retry: false), r);
                var row = Row(r, v1.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, row.State);
                var ownTx = row.Pins.Single().Txid;
                var other = BtcAttestStore.FreeCoinsOf(v1.Uid).Single();

                var v2 = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(v2.Uid, v2.Script);
                for (var left = smallCoins; left > 0; left -= 500)
                    await MineAndReport(Pay(null, Enumerable.Range(0, Math.Min(500, left)).Select(_ => (v2.Script, 1_000L)).ToArray()));
                var w = new[] { Request(v2.Uid, 60_000, 2, destW.GetDestinationAddress(Network.Main)!.ToString()), Request(v2.Uid, 60_000, 2, destW.GetDestinationAddress(Network.Main)!.ToString()) };
                await ValidThenApply(Next(retry: false), w);
                Assert.All(w, x => Assert.Equal(VaultWithdrawalState.Waiting, Row(x, v2.Uid).State));
                var free2 = BtcAttestStore.FreeCoinsOf(v2.Uid).ToList();
                var halves = new[] { free2.Take(free2.Count / 2).ToList(), free2.Skip(free2.Count / 2).ToList() };
                var spenders = halves.Select(h => Pay(h.Select(OutPointOf), (destW, 60_000L - 500), (v2.Script, h.Sum(c => c.ValueSats) - 60_000))).ToList();
                var foreign = Pay(new[] { OutPointOf(other) }, (destR, 15_000L - 500), (v1.Script, other.ValueSats - 15_000));
                var height = _btc.Mine(new[] { spenders[0], spenders[1], foreign });
                _btc.MineEmpty(BtcAttestRules.Depth);
                var headers = _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, height + BtcAttestRules.Depth);
                var parts = BtcBlockScanner.BuildForward(_btc.Block(height), height, headers, BtcAttestRules.EpochOf(Tip + 1));
                Assert.Equal(smallCoins == 2_500 ? 2 : 1, parts.Count);
                if (!split && parts.Count == 2)
                {
                    // The scanner splits at 1,500 coins. A verifier still accepts one report with these ordered events,
                    // so both payments can spend the same budget before the payment of the fixed row.
                    parts[0].Events.AddRange(parts[1].Events);
                    parts[0].Final = true;
                    parts.RemoveAt(1);
                }
                foreach (var part in parts)
                {
                    var report = Signed(part);
                    var (ok, why) = await Verify(report, Tip + 1);
                    Assert.True(ok, why);
                    await Apply(Tip + 1, report);
                    if (split) Assert.True(BtcWithdrawals.ReportBudgetUsedForTests < BtcWithdrawals.PinCoinReadBudget);
                }

                if (fromTheHeight && !split) Assert.True(BtcWithdrawals.ReportBudgetUsedForTests >= (reportBudget ?? BtcWithdrawals.PinCoinReadBudget), "the report's budget was not spent");
                Assert.All(w, x => Assert.Equal(VaultWithdrawalState.Settled, Row(x, v2.Uid).State));
                var after = Row(r, v1.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, after.State);
                Assert.Equal(foreign.GetHash().ToString(), after.SettledTxid);
                Assert.True(after.Pins.Single(p => p.Txid == ownTx).Dead); // its own transaction given up: nobody signs it
                Assert.Null(BtcAttestStore.Coin(row.Pins.Single(p => p.Txid == ownTx).Inputs.Single())!.PinnedToRef);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ManyPaymentsOfOneReport_OnceItsBudgetIsSpent_WalkOnlyTheFixedRowsAtTheirAddress(bool fromTheHeight)
        {
            const int held = 16, waiting = 400, budget = 300;
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(fromTheHeight, reportBudget: budget);
                var walked = BtcWithdrawals.RowsWalkedForTests;
                var (_, outcome, kept, paid, payingTxid, claimedBy) = await PaymentsEachSpendingAHeldCoin(held, waiting);
                walked = BtcWithdrawals.RowsWalkedForTests - walked;
                Assert.True(payingTxid == paid.SettledTxid, $"{paid.State}|{paid.WaitingReason}|kept {kept}|claimed by {claimedBy}");
                Assert.Single(outcome.Split('\n').Where(l => l == "Settled|True"));
                // Below the height every payment walks every open row at the address it pays; once the report's budget is spent only
                // the fixed ones there (one fixed withdrawal made each payment walk all the waiting ones too).
                if (fromTheHeight) Assert.True(walked <= budget + 2 * (waiting + held) + held * held, $"{walked} rows walked");
                else Assert.True(walked >= (held - 1) * waiting, $"{walked} rows walked");
            }
            finally { RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// Withdrawals each fixed on many 1,000-sat coins of a vault, a waiting request no 50 coins can pay, and one Bitcoin
        /// transaction that spends every held coin and pays the waiting one: the rows read in that report, and what became of all.
        /// </summary>
        private async Task<(long Reads, string Outcome)> APaymentOfManyHeldCoinsSettlesOneRequest(int fixedOnes)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, fixedOnes * 40).Select(_ => (vault.Script, 1_000L)).ToArray()));
            var holders = Enumerable.Range(0, fixedOnes).Select(_ => Request(vault.Uid, 35_000, 2)).ToArray();
            await ValidThenApply(Next(retry: false), holders);
            Assert.All(holders, h => Assert.Equal(VaultWithdrawalState.Pinned, Row(h, vault.Uid).State));
            var big = Request(vault.Uid, 200_000, 2);
            await ValidThenApply(Next(retry: false), big);
            Assert.Equal(VaultWithdrawalState.Waiting, Row(big, vault.Uid).State);
            var coins = holders.SelectMany(h => Row(h, vault.Uid).Pins.Single().Inputs).Select(o => BtcAttestStore.Coin(o)!).ToList();
            var tx = Pay(coins.Select(OutPointOf), (Destination, 200_000L - 500), (vault.Script, coins.Sum(c => c.ValueSats) - 200_000));
            var reads = BtcAttestStore.WithdrawalReadsForTests;
            await MineAndReport(tx);
            reads = BtcAttestStore.WithdrawalReadsForTests - reads;
            var row = Row(big, vault.Uid);
            // Every row and coin, with each withdrawal named by its place (the settled one as R): two runs have other references.
            var names = holders.Select((h, i) => (Row(h, vault.Uid).Ref, $"H{i}")).Append((row.Ref, "R")).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
            string Name(string? reference) => reference == null ? "-" : names.TryGetValue(reference, out var name) ? name : "?";
            string Of(VaultWithdrawalRow r) => $"{r.State}|{r.SettledTxid == tx.GetHash().ToString()}|{System.Text.RegularExpressions.Regex.Replace(r.WaitingReason ?? "", "[0-9a-f]{64}(:[0-9]+)?", "#")}|{r.ShortfallShareSats}|{r.Pins.Count}|{string.Join("/", r.Pins.Select(p => $"{p.Dead}:{p.Inputs.Count}"))}";
            var outcome = Of(row) + "\n" + string.Join("\n", holders.Select(h => Of(Row(h, vault.Uid))))
                + "\n" + string.Join(",", coins.Select(c => BtcAttestStore.Coin(c.Outpoint)!).Select(c => $"{c.Status}:{Name(c.PinnedToRef)}:{string.Join("+", (c.AlsoPinnedTo ?? new List<string>()).Select(Name))}"))
                + $"\ntotals {BtcAttestStore.Total(vault.Uid).UnspentSats}|{BtcAttestStore.Total(vault.Uid).PinnedSats}";
            return (reads, outcome);
        }

        [Fact]
        public async Task APaymentOfManyHeldCoinsThatSettledARequest_DoesNotReadItAgainForEachCoin_WithTheSameResults()
        {
            const int fixedOnes = 8;
            await Start();
            var once = await APaymentOfManyHeldCoinsSettlesOneRequest(fixedOnes);
            BtcWithdrawals.SettledAloneOffForTests = true;
            try
            {
                var asBefore = await APaymentOfManyHeldCoinsSettlesOneRequest(fixedOnes);
                // Every row, every coin and the vault's totals the same.
                Assert.Equal(asBefore.Outcome, once.Outcome);
                Assert.StartsWith("Settled|True|", once.Outcome);
                // Each further coin read the settled row as a holder and once for each state a row can be in. Passing over the row the
                // transaction settled alone saves those reads, and so do the reads of rows kept within the report's step
                // (BtcWithdrawals.RowReads), each without the other.
                Assert.True(once.Reads <= 18, $"{once.Reads} rows read for {fixedOnes} fixed rows");
                Assert.True(asBefore.Reads <= 27, $"{asBefore.Reads} rows read for {fixedOnes} fixed rows without passing over the settled row");
            }
            finally { BtcWithdrawals.SettledAloneOffForTests = false; }
        }

        [Fact]
        public async Task FromTheHeight_AReportSpendingAHeldCoinOfEachOfManyVaults_CountsTheirVoids()
        {
            const int vaults = 12;
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                var coins = new List<VaultCoinRow>();
                for (var v = 0; v < vaults; v++)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await MineAndReport(Pay(vault.Script, 20_000));
                    var request = Request(vault.Uid, 15_000, 10);
                    await ValidThenApply(Tip + 1, request);
                    coins.Add(BtcAttestStore.Coin(Row(request, vault.Uid).Pins.Single().Inputs.Single())!);
                }
                await MineAndReport(Pay(coins.Select(OutPointOf), (Elsewhere(), vaults * 20_000L - 5_000)));
                Assert.True(BtcWithdrawals.ReportBudgetUsedForTests >= vaults * BtcWithdrawals.PinFixCharge, $"{BtcWithdrawals.ReportBudgetUsedForTests} counted");
            }
            finally { RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// A vault whose kept payments of its key hold many outputs that pay nothing, with many requests waiting on it (none of its
        /// coins free), and the payments counted for more than the vault's share of the block's budget. Then those requests again,
        /// and another vault's withdrawal that a free coin of its own pays, at a lower fee rate, in the same block.
        /// </summary>
        private async Task<(VfxTx[] Theirs, string Vault, VfxTx Other, string OtherVault)> OneVaultsHeavyKeptPaymentsAndManyRequests(int payments, int outputsEach, int requests)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 2_000_000L)).ToArray()));
            // Each in a Bitcoin block of its own: a report part carries so much of them.
            foreach (var c in BtcAttestStore.FreeCoinsOf(vault.Uid).ToList())
            {
                var outputs = Enumerable.Range(0, outputsEach).Select(_ => (Elsewhere(), 546L)).ToList();
                outputs.Add((Elsewhere(), c.ValueSats - 2_000 - outputs.Sum(o => o.Item2))); // nothing stays in the vault
                await MineAndReport(Pay(new[] { OutPointOf(c) }, outputs.ToArray()));
            }
            Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
            var second = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(second.Script, 200_000));
            var theirs = Enumerable.Range(0, requests).Select(i => Request(vault.Uid, 10_000, 5 + i % 40)).ToArray();
            var other = Request(second.Uid, 10_000, 2);
            await ValidThenApply(Next(retry: false), theirs.Append(other).ToArray());
            return (theirs, vault.Uid, other, second.Uid);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneVaultsKeptPayments_HoldBackOnlyThatVaultsRequests_NotAnotherVaultsWithdrawal(bool fromTheHeight)
        {
            const int payments = 6, outputsEach = 1_500, requests = 60, budget = 2_000;
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(fromTheHeight, blockBudget: budget);
                var (theirs, vault, other, otherVault) = await OneVaultsHeavyKeptPaymentsAndManyRequests(payments, outputsEach, requests);
                // The other vault's withdrawal is fixed in its own block, whatever the first vault's kept payments cost.
                Assert.Equal(VaultWithdrawalState.Pinned, Row(other, otherVault).State);
                var held = theirs.Count(t => Row(t, vault).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason);
                // From the height the first vault's own requests after its read are held back, by its share; below it nothing is.
                if (fromTheHeight) Assert.True(held >= requests - 2, $"{held} of the vault's requests held back");
                else Assert.Equal(0, held);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task FromTheHeight_KeptPaymentsTheRetryPassHolds_AreNotCountedAgainAfterEachFix()
        {
            const int payments = 20, outputsEach = 200, requests = 30;
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 400_000L)).ToArray()));
                await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c =>
                {
                    var outputs = Enumerable.Range(0, outputsEach).Select(_ => (Elsewhere(), 546L)).ToList();
                    outputs.Add((Elsewhere(), c.ValueSats - 2_000 - outputs.Sum(o => o.Item2)));
                    return Pay(new[] { OutPointOf(c) }, outputs.ToArray());
                }).ToArray());
                await MineAndReport(Pay(null, Enumerable.Range(0, requests).Select(_ => (vault.Script, 20_000L)).ToArray()));
                // A share (a tenth of the budget) that counting the kept payments again at every fix would spend within a few fixes.
                BudgetFrom(true, blockBudget: 10_000);
                var txs = Enumerable.Range(0, requests).Select(i => Request(vault.Uid, 10_000, 2 + i)).ToArray();
                await ValidThenApply(Next(retry: false), txs);
                Assert.All(txs, t => Assert.Equal(VaultWithdrawalState.Pinned, Row(t, vault.Uid).State));
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACancelCheckedForABlock_WhoseStartHoldsItsRequestBack_StillCancelsIt(bool fromTheHeight)
        {
            const int payments = 6, outputsEach = 1_500;
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 2_000_000L)).ToArray()));
                await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c =>
                {
                    var outputs = Enumerable.Range(0, outputsEach).Select(_ => (Elsewhere(), 546L)).ToList();
                    outputs.Add((Elsewhere(), c.ValueSats - 2_000 - outputs.Sum(o => o.Item2)));
                    return Pay(new[] { OutPointOf(c) }, outputs.ToArray());
                }).ToArray());
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[0]));
                BudgetFrom(fromTheHeight, blockBudget: 2_000);
                var first = Request(vault.Uid, 10_000, 40);
                var mine = RequestBy(Signers[0], vault.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), first, mine);
                // At the next 30th block's start every waiting request is tried again: the first spends the vault's share, and holds mine back.
                var height = Next(retry: true);
                while (Tip + 1 < height) await Apply(Tip + 1);
                Assert.NotEqual(BtcWithdrawals.PinBudgetWaitingReason, Row(mine, vault.Uid).WaitingReason);
                var cancel = Cancel(Signers[0], vault.Uid, mine.Hash);
                var (ok, why) = await Verify(cancel, height);
                Assert.True(ok, why);
                await Apply(height, cancel);
                // From the height the block's start held it back: its cancel is taken, and closes it at its vault's next turn.
                if (fromTheHeight)
                {
                    Assert.Equal(height, Row(mine, vault.Uid).CancelRequestedAtVfxHeight);
                    for (var blocks = 0; blocks < 3 && Row(mine, vault.Uid).State == VaultWithdrawalState.Waiting; blocks++) await Apply(Next(retry: false));
                }
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(mine, vault.Uid).State);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// Withdrawals of different amounts each fixed on a coin of its own to one address, then one report of many Bitcoin
        /// transactions of the vault's key to that address, of an amount that pays none of them, and one that pays one: the rows
        /// walked in that report, and what became of the withdrawals.
        /// </summary>
        private async Task<(long Walked, string Outcome)> PaymentsAgainstManyFixedWithdrawals(int fixedOnes, int payments)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, fixedOnes).Select(_ => (vault.Script, 100_000L)).ToArray()));
            // Amounts a thousand sats apart: the paying transaction is accepted by one of them only, whatever order they are matched in.
            var fixedTxs = Enumerable.Range(0, fixedOnes).Select(i => Request(vault.Uid, 15_000 + 1_000 * i, 2 + i % 40)).ToArray();
            await ValidThenApply(Next(retry: false), fixedTxs);
            Assert.All(fixedTxs, t => Assert.Equal(VaultWithdrawalState.Pinned, Row(t, vault.Uid).State));
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 60_000L)).ToArray()));
            var free = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
            var paidOne = fixedOnes / 2;
            var txs = free.Select((c, i) => i < free.Count - 1
                ? PaysTheAddress(c, vault.Script, 5_000)
                : PaysTheAddress(c, vault.Script, 15_000 + 1_000 * paidOne)).ToArray();
            var walked = BtcWithdrawals.RowsWalkedForTests;
            await MineAndReport(txs);
            walked = BtcWithdrawals.RowsWalkedForTests - walked;
            var outcome = string.Join("\n", fixedTxs.Select(t => Row(t, vault.Uid)).Select(r => $"{r.State}|{r.SettledTxid}"));
            return (walked, outcome.Replace(txs[^1].GetHash().ToString(), "paying"));
        }

        [Fact]
        public async Task PaymentsOfAReport_AreMatchedToTheFixedWithdrawalsThatAcceptTheirAmount_WithTheSameResults()
        {
            const int fixedOnes = 60, payments = 30;
            await Start();
            var byAmount = await PaymentsAgainstManyFixedWithdrawals(fixedOnes, payments);
            BtcWithdrawals.PaymentIndexOffForTests = true;
            try
            {
                var asBefore = await PaymentsAgainstManyFixedWithdrawals(fixedOnes, payments);
                Assert.Equal(asBefore.Outcome, byAmount.Outcome);
                Assert.Single(byAmount.Outcome.Split('\n').Where(l => l == "Settled|paying"));
                // Each payment was tried on every fixed withdrawal at the address: payments x withdrawals.
                Assert.True(asBefore.Walked >= (long)(payments - 1) * fixedOnes, $"{asBefore.Walked} rows walked as before");
                Assert.True(byAmount.Walked * 5 < asBefore.Walked, $"{byAmount.Walked} rows walked by amount, {asBefore.Walked} as before");
            }
            finally { BtcWithdrawals.PaymentIndexOffForTests = false; }
        }

        /// <summary>
        /// One vault with kept payments of many outputs and no free coin. A single read costs more than
        /// the vault's share, so each block begins with requests still held for it.
        /// </summary>
        private async Task<string> PrepareVaultOfHeavyKeptPayments(int payments, int outputsEach)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 100_000L)).ToArray()));
            await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c =>
            {
                var outputs = Enumerable.Range(0, outputsEach).Select(_ => (Script.Empty, 0L)).ToList();
                outputs.Add((Elsewhere(), c.ValueSats - 2_000));
                return Pay(new[] { OutPointOf(c) }, outputs.ToArray());
            }).ToArray());
            Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
            return vault.Uid;
        }

        [Fact]
        public async Task FromTheHeight_AVaultsHeldRequests_DoNotReadItsKeptPaymentsAgainInEveryBlock_WithTheSameResults()
        {
            const int payments = 50, outputsEach = 1_000, requests = 20, blocks = 5;
            var prior = BudgetHeights();
            var priorOff = KeptPaymentsCache.OffForTests;
            try
            {
                await Start();
                BudgetFrom(true, blockBudget: 10_000);
                var vault = await PrepareVaultOfHeavyKeptPayments(payments, outputsEach);
                var txs = Enumerable.Range(0, requests).Select(i => Request(vault, 10_000, 2 + i % 40)).ToArray();
                var heights = txs.Select(t => t.Height).ToArray();
                var before = Globals.LastBlock;
                await VerifiedXCore.Services.StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = VerifiedXCore.Services.StateSnapshotService.GetSlots().First(x => x.Height == Tip);

                // Each run starts with the same vault and no requests left over from another run.
                async Task<(long Reads, string Outcome)> Run(bool off)
                {
                    VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                    Assert.True(VerifiedXCore.Services.StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                    Globals.LastBlock = before;
                    BtcWithdrawals.ForgetNodeMemoryForTests();
                    KeptPaymentsCache.ClearForTests();
                    KeptPaymentsCache.OffForTests = off;
                    // Applying a block writes its height into the transactions.
                    for (var i = 0; i < txs.Length; i++) txs[i].Height = heights[i];
                    var reads = KeptPaymentsCache.StoreReadsForTests;
                    var history = new List<string>();
                    for (var b = 0; b <= blocks; b++)
                    {
                        if (b == 0) await ValidThenApply(Next(retry: false), txs);
                        else await Apply(Next(retry: false));
                        // Keep request order and compare every block, including all waiting reasons.
                        var rows = txs.Select(t => Row(t, vault)).ToArray();
                        Assert.All(rows, row => Assert.NotNull(row));
                        if (b == blocks)
                            Assert.Contains(rows, row => row.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason);
                        history.Add(Newtonsoft.Json.JsonConvert.SerializeObject(rows));
                    }
                    return (KeptPaymentsCache.StoreReadsForTests - reads, string.Join("\n", history));
                }

                var kept = await Run(false);
                var readEachTime = await Run(true);
                var readFirst = await Run(true);
                var keptSecond = await Run(false);
                Assert.Equal(readEachTime.Outcome, kept.Outcome);
                Assert.Equal(readFirst.Outcome, keptSecond.Outcome);
                Assert.Equal(kept.Outcome, keptSecond.Outcome);
                foreach (var reads in new[] { readEachTime.Reads, readFirst.Reads })
                    Assert.True(reads >= blocks, $"{reads} reads without keeping them");
                foreach (var reads in new[] { kept.Reads, keptSecond.Reads })
                    Assert.True(reads <= 1, $"{reads} reads of the vault's kept payments over {blocks + 1} blocks");
            }
            finally { KeptPaymentsCache.OffForTests = priorOff; RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// Kept payments of a vault's key with many outputs of less than dust (elsewhere and to the vault itself) beside outputs of
        /// dust and more to the requests' address, some paying a request, and then requests: what became of each request (its share,
        /// the payment that settled it, the change and fee its settlement counts) and each payment.
        /// </summary>
        private async Task<string> KeptPaymentsWithOutputsUnderDust(int payments, int underDust)
        {
            var random = new Random(7);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 300_000L)).ToArray()));
            var txids = new List<string>();
            foreach (var coin in BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList())
            {
                const long fee = 600;
                var outputs = new List<(Script, long)>();
                for (var i = 0; i < underDust; i++) outputs.Add(i % 3 == 0 ? (vault.Script, random.Next(0, 545)) : i % 3 == 1 ? (Script.Empty, 0L) : (Elsewhere(), random.Next(0, 545)));
                for (var i = 0; i < 4; i++) outputs.Add((Destination, 546L + random.Next(0, 40)));
                if (txids.Count % 2 == 0) outputs.Add((Destination, 10_000L - fee - random.Next(0, 300)));
                // Outputs under dust to the requests' address that would together pay one, were they one output: they pay nobody.
                else for (var i = 0; i < 20; i++) outputs.Add((Destination, 470L));
                outputs = outputs.OrderBy(_ => random.Next()).ToList();
                outputs.Add((vault.Script, coin.ValueSats - fee - outputs.Sum(o => o.Item2)));
                var tx = Spending(coin, outputs.ToArray());
                txids.Add(tx.GetHash().ToString());
                await MineAndReport(tx);
            }
            Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
            var txs = Enumerable.Range(0, payments).Select(i => Request(vault.Uid, 10_000, 2 + i)).ToArray();
            await ValidThenApply(Next(retry: false), txs);
            await Apply(Next(retry: true)); // and tried again, matched to the payments as kept
            var byTxid = BtcAttestStore.PaymentsOf(vault.Uid).ToDictionary(p => p.Txid, StringComparer.Ordinal);
            var refs = txs.Select(t => Row(t, vault.Uid).Ref).ToList();
            return string.Join("\n", txs.Select(t => Row(t, vault.Uid)).Select(r =>
            {
                var pin = r.SettledTxid == null ? null : r.Pins.Single(p => p.Txid == r.SettledTxid);
                return $"{r.State}|{r.ShortfallShareSats}|{(r.SettledTxid is { } settled ? txids.IndexOf(settled) : -1)}|{pin?.ChangeSats}|{pin?.FeeSats}|{pin?.DestinationSats}|{pin?.TxHex?.Length}";
            }).Concat(txids.Select(t => $"payment {txids.IndexOf(t)}: {(byTxid[t].ClaimedByRef is { } by ? refs.IndexOf(by) : -1)}|{byTxid[t].Outputs.Count}|{byTxid[t].TxHex.Length}")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task KeptPaymentsMatchedAsKeptInMemory_SettleAsReadFromTheStore(bool fromTheHeight)
        {
            const int payments = 6, underDust = 300;
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(fromTheHeight);
                var kept = await KeptPaymentsWithOutputsUnderDust(payments, underDust);
                KeptPaymentsCache.OffForTests = true;
                var read = await KeptPaymentsWithOutputsUnderDust(payments, underDust);
                KeptPaymentsCache.OffForTests = false;
                Assert.Equal(read, kept);
                Assert.Contains("Settled|", kept);
            }
            finally { KeptPaymentsCache.OffForTests = false; RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TenVaultsWhoseKeptPaymentsSpendTheirShares_DoNotHoldBackAWithdrawalOfAnotherVault(bool fromTheHeight)
        {
            const int vaults = 10, payments = 6, outputsEach = 1_500, requests = 20, budget = 2_000;
            var prior = BudgetHeights();
            try
            {
                await Start();
                var heavy = new List<(string Uid, VfxTx[] Requests)>();
                for (var v = 0; v < vaults; v++)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script);
                    await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 2_000_000L)).ToArray()));
                    await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c =>
                    {
                        var outputs = Enumerable.Range(0, outputsEach).Select(_ => (Elsewhere(), 546L)).ToList();
                        outputs.Add((Elsewhere(), c.ValueSats - 2_000 - outputs.Sum(o => o.Item2)));
                        return Pay(new[] { OutPointOf(c) }, outputs.ToArray());
                    }).ToArray());
                    heavy.Add((vault.Uid, Enumerable.Range(0, requests).Select(i => Request(vault.Uid, 10_000, 5 + i % 40)).ToArray()));
                }
                var honest = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(honest.Script, 200_000));
                var plain = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(plain.Script, 200_000));
                var plainRequest = Request(plain.Uid, 10_000, 1);
                // The plain request fits in the reserved room. A request requiring another
                // whole window still waits for its turn, even at a higher fee rate.
                var later = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(later.Script, 200_000));
                var laterRequest = Request(later.Uid, 10_000, 2);
                KeptWideOn(later.Uid, payments * outputsEach, vaults);
                Assert.True(1 + payments * outputsEach / BtcWithdrawals.OutputsPerUnit > BtcWithdrawals.PinFixCharge);
                BudgetFrom(fromTheHeight, blockBudget: budget);
                await ValidThenApply(Next(retry: false), heavy.SelectMany(h => h.Requests).Append(laterRequest).Append(plainRequest).ToArray());
                if (fromTheHeight)
                {
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(plainRequest, plain.Uid).State);
                    Assert.NotNull(BtcWithdrawals.HeldSince(Row(laterRequest, later.Uid)));
                }
                var held = heavy.Sum(h => h.Requests.Count(r => Row(r, h.Uid).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason));
                if (fromTheHeight) Assert.True(held > vaults * requests / 2, $"{held} of their requests held back");
                // The next block: their held requests are tried again at its start, and another vault's withdrawal comes in it.
                var mine = Request(honest.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), mine);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(mine, honest.Uid).State);
                // The held vaults still get a full window, but cannot count on taking the whole half.
                if (fromTheHeight)
                {
                    Assert.InRange(BtcWithdrawals.StartWorkUsedForTests, budget / 4L, budget / 2L);
                    // Allow one ordinary block for each older row and the intervening periodic retries.
                    var bound = held + held / (BtcAttestRules.TakeRetryBlocks - 1) + 2;
                    for (var i = 0; i < bound && Row(laterRequest, later.Uid).State != VaultWithdrawalState.Pinned; i++)
                    {
                        Assert.NotNull(BtcWithdrawals.HeldSince(Row(laterRequest, later.Uid)));
                        await Apply(Tip + 1);
                    }
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(laterRequest, later.Uid).State);
                }
                Assert.Equal(VaultWithdrawalState.Pinned, Row(plainRequest, plain.Uid).State);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// A vault with kept payments of many outputs and requests that each a coin of its own pays, in one block at a budget whose vault
        /// share counting the payments again would spend: what the vault's matching counted, and what became of the requests.
        /// </summary>
        private async Task<(long Counted, string Outcome)> RequestsOfAVaultWithKeptPaymentsInOneBlock(int payments, int outputsEach, int requests)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 400_000L)).ToArray()));
            await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c =>
            {
                var outputs = Enumerable.Range(0, outputsEach).Select(_ => (Elsewhere(), 546L)).ToList();
                outputs.Add((Elsewhere(), c.ValueSats - 2_000 - outputs.Sum(o => o.Item2)));
                return Pay(new[] { OutPointOf(c) }, outputs.ToArray());
            }).ToArray());
            await MineAndReport(Pay(null, Enumerable.Range(0, requests).Select(_ => (vault.Script, 20_000L)).ToArray()));
            var txs = Enumerable.Range(0, requests).Select(i => Request(vault.Uid, 10_000, 2 + i)).ToArray();
            await ValidThenApply(Next(retry: false), txs);
            return (BtcWithdrawals.VaultMatchUsedForTests(vault.Uid), string.Join("\n", txs.Select(t => Row(t, vault.Uid)).Select(r => $"{r.State}|{r.WaitingReason}")));
        }

        [Fact]
        public async Task WhatAPassCountsForAVaultsKeptPayments_DoesNotDependOnWhatTheNodeKeptOfThem()
        {
            const int payments = 20, outputsEach = 200, requests = 12;
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true, blockBudget: 4_000); // a share of 400: counting the payments (about 120) again at every row would spend it
                var kept = await RequestsOfAVaultWithKeptPaymentsInOneBlock(payments, outputsEach, requests);
                BtcWithdrawals.DropKeptBetweenRowsForTests = true;
                var dropped = await RequestsOfAVaultWithKeptPaymentsInOneBlock(payments, outputsEach, requests);
                BtcWithdrawals.DropKeptBetweenRowsForTests = false;
                Assert.Equal(kept.Counted, dropped.Counted);
                Assert.Equal(kept.Outcome, dropped.Outcome);
                Assert.DoesNotContain(BtcWithdrawals.PinBudgetWaitingReason, kept.Outcome);
            }
            finally { BtcWithdrawals.DropKeptBetweenRowsForTests = false; RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task ARowHeldBackBeforeTheHeight_IsHeldFromIt_ForItsVaultAndItsTurn_AndItsCancelIsTaken()
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Range(0, 20).Select(_ => (vault.Script, 20_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[0]));
                // Below the height: a budget that fixes a few of them and holds the rest back, with no height written on them.
                BudgetFrom(false, blockBudget: 600);
                var txs = Enumerable.Range(0, 10).Select(i => RequestBy(Signers[0], vault.Uid, 10_000, 2 + i)).ToArray();
                await ValidThenApply(Next(retry: false), txs);
                var held = txs.Select(t => Row(t, vault.Uid)).First(r => r.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason);
                Assert.Null(held.HeldSinceVfxHeight);
                var activation = Tip + 1;
                Globals.WithdrawalMatchBudgetHeight = activation;
                // Held since the height, and cancellable in every block from it: its cancel is taken (and the pool keeps no cancel back).
                Assert.Equal(activation, BtcWithdrawals.HeldSince(held));
                var cancel = Cancel(Signers[0], vault.Uid, txs.Single(t => Row(t, vault.Uid).Ref == held.Ref).Hash);
                Assert.True((await Verify(cancel, activation)).Ok);
                var (ok, why) = await Verify(cancel, activation + 1);
                Assert.True(ok, why);
                cancel.TransactionRating = TransactionRating.A;
                VerifiedXCore.Extensions.DbExtensions.InsertSafe(VerifiedXCore.Data.TransactionData.GetPool(), cancel);
                var lastBlock = Globals.LastBlock;
                try
                {
                    Globals.LastBlock = new VerifiedXCore.Models.Block { Height = activation, Hash = lastBlock.Hash, Timestamp = lastBlock.Timestamp };
                    Assert.Contains(await VerifiedXCore.Data.TransactionData.ProcessTxPool(), t => t.Hash == cancel.Hash);
                }
                finally { Globals.LastBlock = lastBlock; }
                VerifiedXCore.Data.TransactionData.GetPool().DeleteAll();
            }
            finally { RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// Fixed withdrawals of amounts a sat apart and of many fee rates to one address, whose accepted amounts all overlap, then one
        /// report of many Bitcoin transactions of the vault's key to that address that none accepts (an output under every row's own
        /// payout, with a fee that brings it into their range) and one that some accept. The rows walked in that report.
        /// </summary>
        private async Task<long> PaymentsAgainstOverlappingFixedWithdrawals(int fixedOnes, int payments)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, fixedOnes).Select(_ => (vault.Script, 40_000L)).ToArray()));
            var fixedTxs = Enumerable.Range(0, fixedOnes).Select(i => Request(vault.Uid, 15_000 + i, 2 + i % 40)).ToArray();
            await ValidThenApply(Next(retry: false), fixedTxs);
            Assert.All(fixedTxs, t => Assert.Equal(VaultWithdrawalState.Pinned, Row(t, vault.Uid).State));
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 60_000L)).ToArray()));
            var free = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
            var txs = free.Select((c, i) => i < free.Count - 1
                ? Spending(c, (Destination, 1_000L), (vault.Script, c.ValueSats - 15_100)) // fee 14,100: in every range, under every payout
                : PaysTheAddress(c, vault.Script, 15_000 + fixedOnes / 2)).ToArray();
            var walked = BtcWithdrawals.RowsWalkedForTests;
            await MineAndReport(txs);
            return BtcWithdrawals.RowsWalkedForTests - walked;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PaymentsOfAReport_FindTheOldestFixedWithdrawalThatAcceptsThem_ThoughTheirRangesOverlap(bool payoutBound)
        {
            const int fixedOnes = 300, payments = 30;
            var priorBound = Globals.TakeoverPayoutBoundHeight;
            // With the payout bound an output under a row's own payout pays it not; without it, it does, and settles the oldest.
            Globals.TakeoverPayoutBoundHeight = payoutBound ? 1 : long.MaxValue;
            await Start();
            BtcWithdrawals.CheckFixedByAmountForTests = true;
            BtcWithdrawals.FixedByAmountMismatchesForTests.Clear();
            var checks = BtcWithdrawals.FixedByAmountChecksForTests;
            try
            {
                var walked = await PaymentsAgainstOverlappingFixedWithdrawals(fixedOnes, payments);
                BtcWithdrawals.CheckFixedByAmountForTests = false;
                // The same first fixed row paid as trying every one, in the same report.
                Assert.Empty(BtcWithdrawals.FixedByAmountMismatchesForTests);
                Assert.True(BtcWithdrawals.FixedByAmountChecksForTests - checks >= payments, "too few checked");
                // Each payment walked every fixed row at the address (payments x rows, and as many sets).
                Assert.True(walked * 10 < (long)payments * fixedOnes, $"{walked} rows walked for {payments} payments and {fixedOnes} fixed rows");
            }
            finally { BtcWithdrawals.CheckFixedByAmountForTests = false; Globals.TakeoverPayoutBoundHeight = priorBound; }
        }

        [Fact]
        public async Task FromTheHeight_OneVaultsReadLargerThanTheBlocksBudget_CountsInFull_AndAnotherVaultsWithdrawalIsFixed()
        {
            const int payments = 17, outputsEach = 2_500, requests = 5, budget = 1_000;
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true, blockBudget: budget);
                // One whole read of the first vault's kept payments exceeds this block's test budget.
                var (theirs, vault, other, otherVault) = await OneVaultsHeavyKeptPaymentsAndManyRequests(payments, outputsEach, requests);
                Assert.True(BtcWithdrawals.VaultMatchUsedForTests(vault) > budget, $"{BtcWithdrawals.VaultMatchUsedForTests(vault)} counted for the vault");
                Assert.True(BtcWithdrawals.PinBudgetUsedForTests >= BtcWithdrawals.VaultMatchUsedForTests(vault));
                Assert.Equal(VaultWithdrawalState.Pinned, Row(other, otherVault).State);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task FromTheHeight_ACancelOfARowHeldBackInItsBlock_IsSettledAtItsVaultsTurnByAPaymentKeptInThatBlock_NotRefunded()
        {
            const int payments = 6, outputsEach = 1_500;
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                var bigCoin = BtcAttestStore.CoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000_000);
                await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 2_000_000L)).ToArray()));
                await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c =>
                {
                    var outputs = Enumerable.Range(0, outputsEach).Select(_ => (Elsewhere(), 546L)).ToList();
                    outputs.Add((Elsewhere(), c.ValueSats - 2_000 - outputs.Sum(o => o.Item2)));
                    return Pay(new[] { OutPointOf(c) }, outputs.ToArray());
                }).ToArray());
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[0]));
                BudgetFrom(true, blockBudget: 2_000);
                BtcWithdrawals.ReportBudgetForTests = 0; // the report keeps the payment unmatched; the pass after it holds the row
                var first = Request(vault.Uid, 10_000, 40);
                var mine = RequestBy(Signers[0], vault.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), first, mine);
                var height = Next(retry: true);
                while (Tip + 1 < height) await Apply(Tip + 1);
                var cancel = Cancel(Signers[0], vault.Uid, mine.Hash);
                Assert.True((await Verify(cancel, height)).Ok);
                // In that 30th block: its start holds mine back (the first spends the vault's share), then a report keeps a payment of the
                // vault's key that pays mine, and then mine's cancel.
                var pay = Spending(bigCoin, (Destination, 10_000L - 500), (vault.Script, bigCoin.ValueSats - 10_000));
                var at = _btc.Mine(pay);
                _btc.MineEmpty(BtcAttestRules.Depth);
                var headers = _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, at + BtcAttestRules.Depth);
                var report = Signed(BtcBlockScanner.BuildForward(_btc.Block(at), at, headers, BtcAttestRules.EpochOf(height)).Single());
                Assert.True((await Verify(report, height)).Ok);
                var spendable = (await VerifiedXCore.Bitcoin.Services.VBTCService.TryGetAvailableTransparentVbtcBalance(vault.Uid, Signers[0].Address)).availableBalance;
                await Apply(height, report, cancel);
                // Its cancel is taken; at its vault's next turn it is matched first, and the payment settles it.
                Assert.Equal(height, Row(mine, vault.Uid).CancelRequestedAtVfxHeight);
                for (var blocks = 0; blocks < 3 && Row(mine, vault.Uid).State == VaultWithdrawalState.Waiting; blocks++) await Apply(Next(retry: false));
                var row = Row(mine, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(pay.GetHash().ToString(), row.SettledTxid);
                Assert.Equal(spendable, (await VerifiedXCore.Bitcoin.Services.VBTCService.TryGetAvailableTransparentVbtcBalance(vault.Uid, Signers[0].Address)).availableBalance); // not refunded
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task KeptPaymentsKeptInMemory_AreReadAgainAfterARollbackARestoreOrAWipe()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(vault.Script, 200_000));
            await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c => PaysTheAddress(c, vault.Script, 10_000)).ToArray());
            var from = Tip + 1 - BtcAttestRules.RememberedPaymentBlocks;
            Assert.Single(KeptPaymentsCache.SeenSince(vault.Uid, from, Tip + 1, null)); // read, and kept
            var reads = KeptPaymentsCache.StoreReadsForTests;
            Assert.Single(KeptPaymentsCache.SeenSince(vault.Uid, from, Tip + 1, null));
            Assert.Equal(reads, KeptPaymentsCache.StoreReadsForTests); // from memory
            static string? ClaimOf(List<VaultPaymentRow> rows) => rows.Single().ClaimedByRef;
            // A claim written in a block's writes that are then taken back (DbContext.Rollback): the claim is gone from what is kept too.
            BtcAttestStore.Db.BeginTrans();
            var claimed = BtcAttestStore.PaymentsOf(vault.Uid).Single();
            claimed.ClaimedByRef = "taken-back";
            BtcAttestStore.SavePayment(claimed);
            Assert.Equal("taken-back", ClaimOf(KeptPaymentsCache.SeenSince(vault.Uid, from, Tip + 1, null)));
            VerifiedXCore.Data.DbContext.Rollback("test", "a block's writes taken back");
            Assert.Null(ClaimOf(KeptPaymentsCache.SeenSince(vault.Uid, from, Tip + 1, null)));
            Assert.Null(BtcAttestStore.PaymentsOf(vault.Uid).Single().ClaimedByRef);
            // A snapshot restore, as the node makes one (SnapshotRestoreUtility: the chain's state wiped, then the slot copied back): a
            // claim written after the snapshot is gone from what is kept too.
            await VerifiedXCore.Services.StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = VerifiedXCore.Services.StateSnapshotService.GetSlots().First(x => x.Height == Tip);
            var later = BtcAttestStore.PaymentsOf(vault.Uid).Single();
            later.ClaimedByRef = "after-the-snapshot";
            BtcAttestStore.SavePayment(later);
            Assert.Equal("after-the-snapshot", ClaimOf(KeptPaymentsCache.SeenSince(vault.Uid, from, Tip + 1, null)));
            VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(VerifiedXCore.Services.StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Assert.Null(ClaimOf(KeptPaymentsCache.SeenSince(vault.Uid, from, Tip + 1, null)));
            // The vaults' payment sums, not in the slot, are built again from what was copied back; and kept in step through the rollback.
            var (keptSizes, countedSizes) = BtcAttestStore.PaymentSizesForTests();
            Assert.Equal(countedSizes, keptSizes);
            Assert.NotEmpty(keptSizes);
            // And a wipe.
            await MineAndReport(Pay(vault.Script, 200_000));
            await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c => PaysTheAddress(c, vault.Script, 10_000)).ToArray());
            Assert.NotEmpty(KeptPaymentsCache.SeenSince(vault.Uid, from, Tip + 1, null));
            BtcAttestStore.WipeAll();
            Assert.Empty(KeptPaymentsCache.SeenSince(vault.Uid, from, Tip + 1, null));
            Assert.Equal("", BtcAttestStore.PaymentSizesForTests().Kept);
        }

        [Fact]
        public async Task APaymentKeptForManyVaults_HasItsOutputsKeptOnceInMemory()
        {
            const int vaults = 10;
            await Start();
            KeptPaymentsCache.ClearForTests();
            var made = new List<(string Uid, Script Script)>();
            for (var v = 0; v < vaults; v++)
            {
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(vault.Script, 100_000));
                made.Add((vault.Uid, vault.Script));
            }
            // One Bitcoin transaction that spends a free coin of each vault: kept for every one of them.
            var coins = made.Select(m => BtcAttestStore.FreeCoinsOf(m.Uid).Single()).ToList();
            var outputs = Enumerable.Range(0, 500).Select(_ => (Elsewhere(), 1_000L)).ToList();
            outputs.Add((Elsewhere(), coins.Sum(c => c.ValueSats) - 5_000 - outputs.Sum(o => o.Item2)));
            await MineAndReport(Pay(coins.Select(OutPointOf), outputs.ToArray()));
            var from = Tip + 1 - BtcAttestRules.RememberedPaymentBlocks;
            foreach (var m in made) Assert.Single(KeptPaymentsCache.SeenSince(m.Uid, from, Tip + 1, null));
            Assert.Equal(1, KeptPaymentsCache.SizeForTests.Transactions);
            // Each vault's views of it are made when asked (matching makes them for one destination at a time), from the one packed copy.
            Assert.All(made, m => Assert.Equal(501, KeptPaymentsCache.SeenSince(m.Uid, from, Tip + 1, null).Single().Outputs.Count));
            Assert.Equal(1, KeptPaymentsCache.SizeForTests.Transactions);
        }

        [Fact]
        public async Task FromTheHeight_ABlocksStartReadsNoMoreHeldRowsThanItsBudgetCanTry_TheLongestHeldFirst()
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true, blockBudget: 400); // 100 tries a block
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0 || (Tip + 2) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                var rng = new Random(5);
                var rows = Enumerable.Range(0, 300).Select(i => new VaultWithdrawalRow
                {
                    Ref = $"{rng.Next():x8}{i:x4}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                    AmountSats = 50_000_000, FeeRate = 5, RequestVfxHeight = Tip - 1 - rng.Next(10), State = VaultWithdrawalState.Waiting,
                    WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = Tip - 1 - rng.Next(20),
                    DestinationScriptHex = "0014" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant(),
                }).ToList();
                foreach (var row in rows) BtcAttestStore.SaveWithdrawal(row);
                // The age page breaks equal heights by the stored tag, using the ref for rows without a tag.
                var order = rows.OrderBy(r => r.HeldSinceVfxHeight).ThenBy(r => r.RequestVfxHeight)
                    .ThenBy(r => r.OrderTag, StringComparer.Ordinal).ThenBy(r => r.Ref, StringComparer.Ordinal).Select(r => r.Ref).ToList();
                Assert.Equal(order.Take(100), BtcAttestStore.HeldInOrder(100).Select(r => r.Ref));
                var read = BtcAttestStore.HeldRowsReadForTests;
                await Apply(Tip + 1);
                Assert.InRange(BtcAttestStore.HeldRowsReadForTests - read, 1, 100);
                var tried = rows.Where(r => BtcAttestStore.Withdrawal(r.Ref) is { } now && (now.WaitingReason != r.WaitingReason || now.HeldSinceVfxHeight != r.HeldSinceVfxHeight)).Select(r => r.Ref).ToList();
                Assert.NotEmpty(tried);
                Assert.All(tried, r => Assert.True(order.IndexOf(r) < 100, $"{r} tried, at {order.IndexOf(r)} of the held order"));
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task APaymentWithOutputsToTwoFixedRows_SettlesTheOlderOfThem()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, (vault.Script, 40_000L), (vault.Script, 40_000L)));
            var older = Request(vault.Uid, 20_000, 2);
            await ValidThenApply(Next(retry: false), older);
            var younger = Request(vault.Uid, 15_000, 2);
            await ValidThenApply(Next(retry: false), younger);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(older, vault.Uid).State);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(younger, vault.Uid).State);
            // One transaction of the vault's key, from a free coin, with an output that pays each of them (with its 500-sat fee).
            await MineAndReport(Pay(vault.Script, 60_000));
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
            var pay = Spending(coin, (Destination, 14_500L), (Destination, 19_500L), (vault.Script, coin.ValueSats - 34_000 - 500));
            await MineAndReport(pay);
            // Matched in age order, the older is the first it pays: settled by it; one transaction pays one.
            Assert.Equal(pay.GetHash().ToString(), Row(older, vault.Uid).SettledTxid);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(younger, vault.Uid).State);
        }

        [Fact]
        public void HeldRowsWithoutAHeight_AreTakenAsHeldSinceTheHeight_InTheLongestHeldOrder()
        {
            var prior = Globals.WithdrawalMatchBudgetHeight;
            try
            {
                const long activation = 200;
                Globals.WithdrawalMatchBudgetHeight = activation;
                // One held back before the height (no height written on it), requested at 100; one requested earlier, at 80, held back
                // only at the height. Held since the height both, the older request first.
                var before = new VaultWithdrawalRow { Ref = "b", SmartContractUID = "v", State = VaultWithdrawalState.Waiting, WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, RequestVfxHeight = 100 };
                var atTheHeight = new VaultWithdrawalRow { Ref = "a", SmartContractUID = "v", State = VaultWithdrawalState.Waiting, WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, RequestVfxHeight = 80, HeldSinceVfxHeight = activation };
                Assert.Equal(activation, BtcWithdrawals.HeldSince(before));
                Assert.Same(atTheHeight, BtcWithdrawals.HeldInTurn(new[] { before, atTheHeight }, activation + 1).First());
            }
            finally { Globals.WithdrawalMatchBudgetHeight = prior; }
        }

        [Fact]
        public async Task RowsHeldBackBeforeTheHeight_MakeTheirVaultOneWithHeldRows_AfterIt()
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(vault.Script, 200_000));
                await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c => PaysTheAddress(c, vault.Script, 1_000)).ToArray()); // a kept payment
                await MineAndReport(Pay(null, Enumerable.Range(0, 30).Select(_ => (vault.Script, 20_000L)).ToArray()));
                // Below the height: a budget that fixes a few and holds the rest back, with no height written on them.
                BudgetFrom(false, blockBudget: 1_000);
                var txs = Enumerable.Range(0, 30).Select(i => Request(vault.Uid, 10_000, 2 + i)).ToArray();
                await ValidThenApply(Next(retry: false), txs);
                Assert.Contains(txs, t => Row(t, vault.Uid).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason && Row(t, vault.Uid).HeldSinceVfxHeight == null);
                // The height comes; at the block after it their vault is one with rows held from an earlier block.
                var activation = Next(retry: false);
                Globals.WithdrawalMatchBudgetHeight = activation;
                while (Tip + 1 < activation) await Apply(Tip + 1);
                await Apply(activation);
                var after = Tip + 1;
                Assert.NotEqual(0, after % BtcAttestRules.TakeRetryBlocks);
                Assert.Contains(txs, t => Row(t, vault.Uid).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason);
                await Apply(after);
                Assert.True(BtcWithdrawals.StartWorkUsedForTests > 0, "the vault's matching was not counted as a held vault's");
            }
            finally { RestoreBudgetHeights(prior); }
        }
    }
}
