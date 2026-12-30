using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>A paying exit on vaults that spent many coins lately: it waits as a whole for the turn of its vaults (BtcWithdrawals.TurnsForCoinReads). Through UpdateTreis.</summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>
        /// The block of the retry reads no such vault. An exit on two of them mined in it is held, both parts, and the next block fixes both. Before
        /// the height its own block fixes it.
        /// </summary>
        [Theory]
        [InlineData(true, 200)]
        [InlineData(true, BtcWithdrawals.FewCoins)]
        [InlineData(false, 200)]
        public async Task AnExitOnVaultsThatSpentManyCoins_InABlockOfTheRetry_IsFixedByTheNextBlock(bool from, int spent)
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules).At(1, nameof(Globals.WithdrawalMatchBudgetHeight)), "waits").At(from ? 1 : long.MaxValue, nameof(Globals.CoinWaitsCountedHeight));
            await Start();
            var vaults = Enumerable.Range(0, 2).Select(_ => WatchedVaultWithALock()).ToList();
            foreach (var (vault, _) in vaults) BtcAttest19_EscapeTests.SeedChange(vault, payments: 1, spent, made: 2, sats: 100_000);
            await AdvanceTo(Looks(Tip + 1) - 1);

            var burn = await AnExitOn(vaults);

            var held = from && spent > BtcWithdrawals.FewCoins;
            Assert.All(vaults, v => Assert.Equal((held ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Pinned, held ? true : (bool?)null, held ? Tip : (long?)null),
                (Part(burn, v.Vault).State, Part(burn, v.Vault).WaitsForCoinReads, Part(burn, v.Vault).HeldSinceVfxHeight)));
            if (!held) return;
            await Apply(Tip + 1);
            Assert.All(vaults, v => Assert.Equal((VaultWithdrawalState.Pinned, (bool?)null), (Part(burn, v.Vault).State, Part(burn, v.Vault).WaitsForCoinReads)));
            Assert.Equal(2 * (1 + spent), BtcWithdrawals.CoinWaitsReadForTests);
        }
    }
}
