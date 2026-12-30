using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A row whose large vault's pass has not matched it to every kept payment (a half-done mark) is held on every route: not fixed on
    /// coins though its vault has them, its taken cancel not closed, not closed past its window. Once the pass completes it goes on.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData("fix")]
        [InlineData("cancel")]
        [InlineData("window")]
        public async Task AHalfDoneMark_HoldsTheRow_OnEveryRoute(string route)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 50_000_000));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.4M, Signers[0]));
                // A kept payment of the vault's key: the vault large (above one unit).
                await MineAndReport(Pay(vault.Script, 20_000));
                var small = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 20_000);
                await MineAndReport(Spending(small, (Elsewhere(), 5_000L), (vault.Script, 14_000L)));
                Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null));
                var request = RequestBy(Signers[0], vault.Uid, 100_000, 5);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                await ValidThenApply(Tip + 1, request);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                // In a pass that never gets its part here (out of the turns): matched to no kept payment yet.
                var row = Row(request, vault.Uid);
                row.TurnKey = null;
                row.MatchMark = new MatchMark { Height = Tip, Pass = Tip, KeyRows = BtcAttestStore.ScriptRowsForVault(vault.Uid).Count, Since = Tip };
                if (route == "cancel") row.CancelRequestedAtVfxHeight = Tip;
                if (route == "window") row.RequestVfxHeight = Tip - VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS - 5;
                BtcAttestStore.SaveWithdrawal(row);
                for (var b = 0; b < BtcAttestRules.TakeRetryBlocks + 2; b++) await Apply(Tip + 1);
                var now = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, now.State);
                Assert.True(now.MatchMark is { Pass: > 0 }, "the half-done mark is kept");
                Assert.Empty(now.Pins);
            }
            finally { (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null); RestoreMatchHeights(prior); }
        }
    }
}
