using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CoinsInValueOrderHeight the exits waiting on a vault share what a retry reads of it, count for the block's budget
    /// and are held back with the withdrawals once it is spent; the next block's start tries them again. An exit is
    /// tried in the block that records it unless that has spent its budget, and fixed on every vault it draws or on none. Driven
    /// through VerifyTX and UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static bool IsLook(long height) => height % BtcAttestRules.TakeRetryBlocks == 0;

        /// <summary>A vault whose only large coin a withdrawal holds, with an exit of 30,000 sats waiting per lock.</summary>
        private async Task<(string Uid, Script Script, string[] Burns)> VaultWithWaitingExits(int exits, int smallCoins)
        {
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 2_000_000);
            var locks = new List<string>();
            for (var i = 0; i < exits; i++) locks.Add(await Lock(vault.Uid, 0.0003M));
            await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
            if (smallCoins > 0) BtcAttest19_EscapeTests.SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, smallCoins, _ => 330);
            var burns = new List<string>();
            foreach (var lockId in locks)
            {
                burns.Add(NewBurn());
                await Mine(Exit(burns[^1], BtcDest, (lockId, vault.Uid, 0.0003M)));
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burns[^1], vault.Uid).State);
            }
            return (vault.Uid, vault.Script, burns.ToArray());
        }

        /// <summary>
        /// Exits none of a vault's many small coins can pay: the retry of every waiting row reads a few of the coins, once for all
        /// of them. Before the height each exit read every free coin of the vault again.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ExitsWaitingOnAVaultOfManySmallCoins_ReadAFewOfThemBetweenThem_FromTheHeight(bool rule)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight);
            try
            {
                Globals.VaultPinBudgetHeight = Globals.DepthAtCreditHeight = 1;                                 // every waiting exit is tried again every 30th block
                Globals.CoinsInValueOrderHeight = rule ? 1 : long.MaxValue;
                await Start();
                const int coins = 1_000;
                var (vault, _, burns) = await VaultWithWaitingExits(exits: 6, smallCoins: coins);
                while (!IsLook(Tip + 1)) await Apply(Tip + 1);

                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1);
                var read = counts.Documents(BtcAttestStore.Coins);
                Assert.All(burns, b => Assert.Equal(VaultWithdrawalState.Waiting, Part(b, vault).State));
                if (rule)
                {
                    Assert.True(read < 200, $"{read} coins read for {burns.Length} waiting exits");
                    Assert.Equal(burns.Length * BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinVaultCharge + BtcCanonicalWithdrawal.MaxInputs, BtcWithdrawals.PinBudgetUsedForTests);
                }
                else Assert.True(read >= burns.Length * coins, $"{read} coins read for {burns.Length} waiting exits");
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight) = prior; }
        }

        /// <summary>
        /// Five coins arrive for five waiting exits and the block's budget is spent after two: the other three wait with the reason
        /// and the next blocks' starts fix them, on coins of their own, with no coin of the vault moving. An exit recorded in a
        /// block whose budget is spent already waits with them and has its turn.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ExitsTheBudgetHeldBack_AreFixedByTheNextBlocks_AndSoIsANewExit()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 1;
                await Start();
                var other = await CreateVault(H1 + 2);
                await Deposit(other.Script, 1_000_000);
                var otherLock = await Lock(other.Uid, 0.0003M);
                var (vault, script, burns) = await VaultWithWaitingExits(exits: 5, smallCoins: 0);
                int Fixed() => burns.Count(b => Part(b, vault).State == VaultWithdrawalState.Pinned);

                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3)) await Apply(Tip + 1);
                BtcWithdrawals.PinCoinReadBudgetForTests = 2 * BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinVaultCharge; // two tries at most
                var burn = NewBurn();
                var newExit = Exit(burn, BtcDest, (otherLock, other.Uid, 0.0003M));
                var (ok, why) = await Verify(newExit, Tip + 1);
                Assert.True(ok, why);
                var coins = Enumerable.Range(0, 5).Select(_ => Pay(script, 60_000)).ToArray();
                await ReportWith(_btc.Mine(coins), newExit);

                var after = Fixed();
                Assert.InRange(after, 1, 2);
                Assert.Equal((VaultWithdrawalState.Waiting, BtcWithdrawals.PinBudgetWaitingReason), (Part(burn, other.Uid).State, Part(burn, other.Uid).WaitingReason)); // recorded in that block, budget spent
                Assert.All(burns.Where(b => Part(b, vault).State != VaultWithdrawalState.Pinned), b => Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Part(b, vault).WaitingReason));
                Assert.Equal(burns.Length - after + 1, BtcAttestStore.WithdrawalsHeldByPinBudget().Count);

                int WithTheNew() => Fixed() + (Part(burn, other.Uid).State == VaultWithdrawalState.Pinned ? 1 : 0);
                for (var block = 0; block <= burns.Length && WithTheNew() <= burns.Length; block++)
                {
                    var before = WithTheNew();
                    await Apply(Tip + 1);
                    Assert.True(WithTheNew() > before, "no held exit was fixed by the block");
                }
                Assert.Equal(burns.Length + 1, WithTheNew());
                Assert.Equal(burns.Length, burns.SelectMany(b => Part(b, vault).Pins.Single().Inputs).Distinct().Count());
                Assert.Empty(BtcAttestStore.WithdrawalsHeldByPinBudget());
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        /// <summary>
        /// An exit over two vaults held back by the budget is held on both, tried once a pass however many of its parts wait, and
        /// fixed on both in one block, or on none.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AnExitOverTwoVaults_IsHeldBackAndFixedWhole()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = Globals.DepthAtCreditHeight = 1;
                await Start();
                var a = await CreateVault(H1 + 1);
                var b = await CreateVault(H1 + 2);
                await Deposit(a.Script, 2_000_000);
                await Deposit(b.Script, 2_000_000);
                var (aLock, bLock) = (await Lock(a.Uid, 0.0003M), await Lock(b.Uid, 0.0003M));
                await Mine(Request(a.Uid, 0.001M, feeRate: 100));
                await Mine(Request(b.Uid, 0.001M, feeRate: 100));
                var burn = NewBurn();
                await Mine(Exit(burn, BtcDest, (aLock, a.Uid, 0.0003M), (bLock, b.Uid, 0.0003M)));
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, a.Uid).State);

                // Tried once in the pass, both parts counted: neither vault holds a coin to read.
                while (!IsLook(Tip + 1)) await Apply(Tip + 1);
                await Apply(Tip + 1);
                Assert.Equal(2 * (BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinVaultCharge), BtcWithdrawals.PinBudgetUsedForTests);

                await Deposit(a.Script, 60_000);                                                                 // one vault can pay its part: none is fixed
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, a.Uid).State);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, b.Uid).State);

                while (IsLook(Tip + 1) || IsLook(Tip + 2)) await Apply(Tip + 1);
                BtcWithdrawals.PinCoinReadBudgetForTests = 0;                                                      // spent before the first try
                await Deposit(b.Script, 60_000);
                foreach (var vault in new[] { a.Uid, b.Uid })
                {
                    Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);
                    Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Part(burn, vault).WaitingReason);
                }
                BtcWithdrawals.PinCoinReadBudgetForTests = null;
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, a.Uid).State);
                Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, b.Uid).State);
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        /// <summary>
        /// An exit the block's budget holds back in the last block of its window has not been tried on the coins that came for it: it
        /// is not failed until it has been. Then it is fixed on them, or failed and its locks restored when they cannot pay it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_AnExitTheBudgetHeldBack_IsNotFailedAtItsExpiry_BeforeItIsTried(bool payable)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 1;
                await Start();
                var (vault, script, burns) = await VaultWithWaitingExits(exits: 1, smallCoins: 0);
                var last = Part(burns[0], vault).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS;
                await AdvanceTo(last - 1);
                BtcWithdrawals.PinCoinReadBudgetForTests = 0;                                                      // spent before the first try
                await Deposit(script, payable ? 60_000 : 1_000);
                Assert.Equal(last, Tip);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Part(burns[0], vault).WaitingReason);

                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burns[0], vault).State);
                BtcWithdrawals.PinCoinReadBudgetForTests = null;
                await Apply(Tip + 1);
                Assert.Equal(payable ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Waiting, Part(burns[0], vault).State);
                await Apply(Tip + 1);
                Assert.Equal(payable ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Expired, Part(burns[0], vault).State);
                Assert.Equal(!payable, VBTCBridgeBtcExitState.GetByBurnHash(burns[0])!.IsComplete);
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        /// <summary>As <see cref="Report"/>, with more transactions behind the report in its block.</summary>
        private async Task ReportWith(long bitcoinHeight, params VfxTx[] behind)
        {
            _btc.MineEmpty(BtcAttestRules.Depth);
            var headers = _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            var tx = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, BtcAttestRules.EpochOf(Tip + 1))));
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, new[] { tx }.Concat(behind).ToArray());
        }
    }
}
