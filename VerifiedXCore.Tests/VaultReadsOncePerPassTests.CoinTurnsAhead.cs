using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The turns of vaults that spent many coins lately, some of them with many kept payments to match (BtcWithdrawals.TurnsForCoinReads): those with few go on behind one with
    /// many, and the round stays as it was. A budget of 5,000: a vault that spent more than ten coins waits for its turn, and 1,300 units of payments end a block's turns.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private const int AheadBudget = 5_000, ManyUnits = AheadBudget * 26 / 100;

        /// <summary>Kept payments that pay nobody and count <paramref name="units"/> to match (one for the payment, one for every sixteen times 32 bytes).</summary>
        private static void KeepPayments(string vault, int units, int payments = 1)
        {
            for (var n = 0; n < payments; n++)
            {
                var kept = BookingPayment(vault, 7_000 + n, 1, Tip, (BookingAddress(78), 1_000));
                kept.TxHex = new string('0', (units / payments - 1) * 16 * 64);
                BtcAttestStore.SavePayment(kept);
            }
        }

        /// <summary>Vaults in the order of the round, each of which spent <paramref name="spent"/> coins; the first <paramref name="many"/> have many kept payments.</summary>
        private async Task<List<string>> VaultsOfTheRound(int count, int many, int spent = 11, int units = ManyUnits, int payments = 1)
        {
            var vaults = new List<string>();
            for (var v = 0; v < count; v++) vaults.Add(await VaultThatSpent(spent, 40, 100_000));
            vaults = InTheRound(vaults);
            foreach (var vault in vaults.Take(many)) KeepPayments(vault, units, payments);
            return vaults;
        }

        private static VaultWithdrawalState StateOf(string vault, string name) => BtcAttestStore.Withdrawal($"{vault}|{name}")!.State;

        private async Task<int> BlocksUntilFixed(string vault, string name, int most)
        {
            var since = Tip;
            while (StateOf(vault, name) == VaultWithdrawalState.Waiting && Tip - since < most) await Apply(Tip + 1);
            Assert.Equal(VaultWithdrawalState.Pinned, StateOf(vault, name));
            return (int)(Tip - since);
        }

        /// <summary>
        /// A request on a vault with few kept payments behind twelve vaults with many: it is fixed in the first block, or the second or third while exits on two other vaults take
        /// every second one. The twelve have a turn in each block as before, in their order. The same with more held rows than a block's page.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ARequest_DoesNotWaitForEachVaultWithManyKeptPaymentsBeforeIt(bool exits, bool page)
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = await VaultsOfTheRound(13, 12);
                var withExits = new List<string>();
                for (var v = 0; exits && v < 2; v++) withExits.Add(await VaultThatSpent(AheadBudget / 2 + 1, 80, 100_000));
                await BeforeARetry(20);
                var rows = vaults.Select(v => HeldForItsTurn(v, "one", Tip - 5)).ToList();
                rows.AddRange(withExits.SelectMany(v => Enumerable.Range(0, 60).Select(n => AsAnExit(HeldForItsTurn(v, $"exit{n}", Tip - 5)))));
                if (page) rows.AddRange(Enumerable.Range(0, AheadBudget / BtcWithdrawals.PinTryCharge + 50).Select(n => HeldForItsTurn(vaults[11], $"more{n}", Tip - 5)));
                BtcAttestStore.SaveWithdrawals(rows, null);
                BtcWithdrawals.PinCoinReadBudgetForTests = AheadBudget;

                Assert.InRange(await BlocksUntilFixed(vaults[12], "one", 6), 1, exits ? 3 : 1);

                Assert.InRange(BtcWithdrawals.StartWorkUsedForTests, ManyUnits, AheadBudget / 2);
                while (vaults.Take(12).Count(v => StateOf(v, "one") == VaultWithdrawalState.Pinned) is var had && had < 5)
                {
                    Assert.All(vaults.Take(had), v => Assert.Equal(VaultWithdrawalState.Pinned, StateOf(v, "one")));
                    var before = Tip;
                    await Apply(Tip + 1);
                    if (exits) await Apply(Tip + 1);
                    Assert.Equal(VaultWithdrawalState.Pinned, StateOf(vaults[had], "one")); // the next one in the round
                }
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// Between the vaults with many kept payments and a single request is one that spent a block's allowance and has another request in every block. Those that go on have a
        /// place of their own, so it has one turn, and the single request the next.
        /// </summary>
        [Fact]
        public async Task TheVaultsThatGoOn_HaveAPlaceOfTheirOwn_SoOneWithARequestInEveryBlockHoldsUpNobody()
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var large = await VaultThatSpent(AheadBudget / 2 + 1, 80, 100_000);
                var round = InTheRound((await VaultsOfTheRound(11, 0)).Append(large));
                var at = round.IndexOf(large) + 2; // the round starts so that the single request's vault is the last, right behind the large one
                var vaults = Enumerable.Range(0, 12).Select(n => round[(at + n) % 12]).ToList();
                foreach (var vault in vaults.Take(10)) KeepPayments(vault, ManyUnits);
                await BeforeARetry(20);
                var meta = BtcAttestStore.GetMeta()!;
                meta.CoinTurnsAfter = BtcAttestStore.OrderTagOf(vaults[11]);
                BtcAttestStore.SaveMeta(meta);
                BtcAttestStore.SaveWithdrawals(vaults.Where((_, n) => n != 10).Select(v => HeldForItsTurn(v, "one", Tip - 5)).ToList(), null);
                BtcWithdrawals.PinCoinReadBudgetForTests = AheadBudget;
                for (var i = 0; i < 2; i++)
                {
                    BtcAttestStore.SaveWithdrawals(new List<VaultWithdrawalRow> { HeldForItsTurn(vaults[10], $"more{i}", Tip - 5) }, null);
                    await Apply(Tip + 1);
                }
                Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), (StateOf(vaults[10], "more0"), StateOf(vaults[11], "one")));
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// A block looks up five vaults of the round, those that go on included: a request behind eighteen with many kept payments is reached within a few blocks all the same.
        /// </summary>
        [Fact]
        public async Task TheVaultsThatGoOn_GoFurtherInEachBlock_WhenABlockLooksUpAPartOfTheRound()
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = await VaultsOfTheRound(19, 18);
                await BeforeARetry(25);
                BtcAttestStore.SaveWithdrawals(vaults.Select(v => HeldForItsTurn(v, "one", Tip - 5))
                    .Concat(Enumerable.Range(0, AheadBudget / BtcWithdrawals.PinTryCharge + 50).Select(n => HeldForItsTurn(vaults[17], $"more{n}", Tip - 5))).ToList(), null);
                (BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.TurnVaultsForTests) = (AheadBudget, 5);

                Assert.InRange(await BlocksUntilFixed(vaults[18], "one", 12), 5, 7); // three further in each block
            }
            finally { (BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.TurnVaultsForTests) = (null, null); }
        }

        /// <summary>A vault with many kept payments among seven with few that get a request in every block: it has its turn after at most one block for each of them.</summary>
        [Fact]
        public async Task AVaultWithManyKeptPayments_HasItsTurn_AmongOthersWithARequestInEveryBlock()
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = await VaultsOfTheRound(8, 0);
                KeepPayments(vaults[7], ManyUnits);
                await BeforeARetry(20);
                BtcAttestStore.SaveWithdrawals(new List<VaultWithdrawalRow> { HeldForItsTurn(vaults[7], "one", Tip) }, null);
                BtcWithdrawals.PinCoinReadBudgetForTests = AheadBudget;
                var since = Tip;
                while (StateOf(vaults[7], "one") == VaultWithdrawalState.Waiting && Tip - since < 10)
                {
                    BtcAttestStore.SaveWithdrawals(vaults.Take(7).Select(v => HeldForItsTurn(v, $"at{Tip}", Tip)).ToList(), null);
                    await Apply(Tip + 1);
                }
                Assert.Equal(VaultWithdrawalState.Pinned, StateOf(vaults[7], "one"));
                Assert.InRange(Tip - since, 1, 7);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// Many vaults with few kept payments go on behind one with many: they take half of what it left of the start's share, and requests held on two vaults that spent few coins
        /// have their try in the same block.
        /// </summary>
        [Fact]
        public async Task TheVaultsThatGoOn_LeaveTheOtherHeldRowsTheirShare()
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = await VaultsOfTheRound(26, 2);
                var others = new[] { await VaultThatSpent(2, 40, 100_000), await VaultThatSpent(2, 40, 100_000) };
                await BeforeARetry(20);
                BtcAttestStore.SaveWithdrawals(vaults.Select(v => HeldForItsTurn(v, "one", Tip - 5)).Concat(others.Select(v =>
                {
                    var held = HeldForItsTurn(v, "one", Tip - 5);
                    held.WaitsForCoinReads = null;
                    return held;
                })).ToList(), null);
                BtcWithdrawals.PinCoinReadBudgetForTests = AheadBudget;

                await Apply(Tip + 1);

                var wentOn = vaults.Skip(2).Count(v => StateOf(v, "one") == VaultWithdrawalState.Pinned);
                Assert.InRange(wentOn, 1, 10);
                Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Waiting), (StateOf(vaults[0], "one"), StateOf(vaults[1], "one")));
                Assert.All(others, v => Assert.Equal(VaultWithdrawalState.Pinned, StateOf(v, "one")));
                Assert.InRange(BtcWithdrawals.StartWorkUsedForTests, ManyUnits, AheadBudget / 2 + 250); // the start's share and one try
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>The same at a block's real budget: vaults that each count more than a quarter of it to match, and one with few behind them.</summary>
        [Fact]
        public async Task AtTheRealBudget_ARequestIsFixedInTheBlockOfTheFirstVaultsTurn()
        {
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            var vaults = await VaultsOfTheRound(4, 3, BtcWithdrawals.FewCoins + 1, 16_500, 3);
            await BeforeARetry(20);
            BtcAttestStore.SaveWithdrawals(vaults.Select(v => HeldForItsTurn(v, "one", Tip - 5)).ToList(), null);

            await Apply(Tip + 1);

            Assert.Equal(new[] { VaultWithdrawalState.Pinned, VaultWithdrawalState.Waiting, VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned }, vaults.Select(v => StateOf(v, "one")));
            Assert.InRange(BtcWithdrawals.StartWorkUsedForTests, 16_500, BtcWithdrawals.StartShare);
        }
    }
}
