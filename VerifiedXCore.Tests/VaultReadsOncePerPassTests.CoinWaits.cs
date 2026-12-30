using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What tells how long a vault's coins wait, beside a block's other work: a settlement, and the sweeps of a replaced key. The coins come from
    /// Bitcoin reports, and the requests pass validation before their block is applied.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private const int CoinsSpent = 400;

        /// <summary>A payment of the vault that spends <see cref="CoinsSpent"/> of its coins and makes 60 new ones, and <paramref name="besides"/>. Not mined yet.</summary>
        private async Task<BtcTx> OnePaymentMakesItsCoins(Script script, params (Script Script, long Sats)[] besides)
        {
            var deposit = Pay(null, Enumerable.Range(0, CoinsSpent).Select(_ => (script, 10_100L)).ToArray());
            await MineAndReport(deposit);
            return Pay(Enumerable.Range(0, CoinsSpent).Select(i => new OutPoint(deposit, i)).ToArray(), Enumerable.Range(0, 60).Select(_ => (script, 60_000L)).Concat(besides).ToArray());
        }

        /// <summary>
        /// Three requests in a block: the second is paid by a payment the vault made before anyone asked, and settles. That says nothing of how long
        /// the other coins wait: what the first request read of them is not read again for the third.
        /// </summary>
        [Fact]
        public async Task ARequestSettledBetweenTwoOthers_HasNothingReadAgainOfHowLongCoinsWait()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1, 1, 1, 1, 1);
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(vault.Script, 100_000));
                await MineAndReport(Spending(BtcAttestStore.FreeCoinsOf(vault.Uid).Single(), (Destination, 14_500), (vault.Script, 85_000)));
                await MineAndReport(await OnePaymentMakesItsCoins(vault.Script));
                var (first, paid, last) = (Request(vault.Uid, 40_000, 30), Request(vault.Uid, 15_000, 20), Request(vault.Uid, 40_000, 10));
                foreach (var request in new[] { first, paid, last }) Assert.True((await Verify(request, Next(retry: false))).Ok);
                using var counts = CountedAttestStore.Install();

                await Apply(Next(retry: false), first, paid, last);

                Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Settled, VaultWithdrawalState.Pinned),
                    (Row(first, vault.Uid).State, Row(paid, vault.Uid).State, Row(last, vault.Uid).State));
                Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, 1 + CoinsSpent, CoinsSpent + 10);
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), CoinsSpent, 2 * CoinsSpent - 1);
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = prior; }
        }

        /// <summary>A transfer writes both holders' ledger entries. What is kept of a vault's figures is read again after it; how long its coins wait is not.</summary>
        [Fact]
        public async Task ATransfer_LeavesWhatIsKeptOfTheCoins_AndNothingElse()
        {
            var prior = Globals.VaultLedgerHeight;
            try
            {
                await Start();
                Globals.VaultLedgerHeight = Tip + 1;
                await Apply(Tip + 1);
                Assert.True(VaultLedgerStore.MovedInThisState());
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 200_000));
                var transfer = TransferTo(vault.Uid, 0.001M, NewKey());
                Assert.True((await Verify(transfer, Next(retry: false))).Ok);
                var (ledger, coins, held, all) = (BtcAttestStore.LedgerWrites, BtcAttestStore.CoinsVersion, BtcAttestStore.HeldCoinsVersion, BtcAttestStore.WritesVersion);

                await Apply(Next(retry: false), transfer);

                Assert.Equal(ledger + 2, BtcAttestStore.LedgerWrites);
                Assert.Equal(coins, BtcAttestStore.CoinsVersion);
                Assert.True(BtcAttestStore.HeldCoinsVersion >= held + 2);
                Assert.True(BtcAttestStore.WritesVersion >= all + 2);
            }
            finally { Globals.VaultLedgerHeight = prior; }
        }

        /// <summary>
        /// The largest coins of a vault were made by one payment of many coins, and the smallest coin that covers a request by another. The one
        /// request reads what both spent, each more than half of the block's budget: the other half stays for the next vault's request all the same.
        /// </summary>
        [Fact]
        public async Task ARequestThatReadsWhatTwoPaymentsSpent_LeavesTheOtherVaultsHalfOfTheBudget()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1, 1, 1, 1, 1);
                await Start();
                var (many, other) = (await CreateVault(Tip + 1, keyHolders: Signers), await CreateVault(Tip + 1, keyHolders: Signers));
                foreach (var vault in new[] { many, other }) await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(other.Script, 60_000));
                await MineAndReport(await OnePaymentMakesItsCoins(many.Script));
                var deposit = Pay(null, Enumerable.Range(0, CoinsSpent).Select(_ => (many.Script, 10_100L)).ToArray());
                await MineAndReport(deposit);
                await MineAndReport(Pay(Enumerable.Range(0, CoinsSpent).Select(i => new OutPoint(deposit, i)).ToArray(), (many.Script, 50_000)));
                var (first, second) = (Request(many.Uid, 40_000, 20), Request(other.Uid, 40_000, 10));
                foreach (var request in new[] { first, second }) Assert.True((await Verify(request, Next(retry: false))).Ok);
                BtcWithdrawals.PinCoinReadBudgetForTests = 700; // each payment's 400 coins are more than half of it

                await Apply(Next(retry: false), first, second);

                Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, 1 + 2 * CoinsSpent, 2 * CoinsSpent + 10);
                Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), (Row(first, many.Uid).State, Row(second, other.Uid).State));
            }
            finally
            {
                BtcWithdrawals.PinCoinReadBudgetForTests = null;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = prior;
            }
        }

        /// <summary>
        /// A payment made coins under a vault's replaced key and under its present one. The block with its report plans the sweep of the first and then
        /// fixes a request on the second: what the request reads counts for the block's budget, though the sweep has read the same.
        /// </summary>
        [Fact]
        public async Task ARequestAfterASweepInItsBlock_CountsWhatItReadsOfHowLongCoinsWait()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1, 1, 1, 1, 1);
                await Start();
                var vault = await VaultOfKeys(2);
                var replaced = Script.FromHex(BtcAttestStore.ScriptRowsForVault(vault.Uid)[0].ScriptHex);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                var height = _btc.Mine(await OnePaymentMakesItsCoins(vault.Script, (replaced, 50_000)));
                _btc.MineEmpty(BtcAttestRules.Depth);
                var report = Signed(BtcBlockScanner.BuildForward(_btc.Block(height), height, _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, height + BtcAttestRules.Depth), BtcAttestRules.EpochOf(Tip + 1)).Single());
                var request = Request(vault.Uid, 40_000, 10);

                await ValidThenApply(Next(retry: false), report, request);

                Assert.Contains(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned), r => r.IsSweep);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(request, vault.Uid).State);
                Assert.Equal(1 + CoinsSpent, BtcWithdrawals.CoinWaitsReadForTests);
                Assert.True(BtcWithdrawals.PinBudgetUsedForTests > CoinsSpent, $"{BtcWithdrawals.PinBudgetUsedForTests}");
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = prior; }
        }
    }
}
