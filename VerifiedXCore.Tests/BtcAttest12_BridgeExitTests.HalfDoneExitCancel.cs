using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A held exit's cancel by its holder, while its part on a large vault is in the vault's pass, not yet matched to every kept payment
    /// (a half-done mark): the cancel is taken, but the exit is neither cancelled nor its burn refunded, block after block, a 30th one
    /// among them, until the pass has matched the part.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task AHeldExitsCancel_WaitsWhileItsPartIsHalfWayThroughItsVaultsPass()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride);
            try
            {
                BtcWithdrawalSigner.SettleBlocksOverride = 10;
                var (vault, lockId, burn) = await AHoldersBurn();
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitCancelBeforePinHeight, Globals.VreeActivationHeight) = (1, 1, 1, 1);
                Globals.WithdrawalMatchBudgetHeight = 1;
                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3) || IsLook(Tip + 4)) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000; // held
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                var cancel = Control(burn, BtcWithdrawals.CancelAction);
                var (ok, why) = await Verify(cancel, Tip + 1);
                Assert.True(ok, why);
                await Mine(cancel);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                // The vault large, the part half way through its pass (out of the turns here, so no part moves it on).
                BtcWithdrawals.LargeVaultUnitsForTests = -1; // large whatever it keeps
                var part = Part(burn, vault);
                Assert.NotNull(part.CancelRequestedAtVfxHeight);
                part.TurnKey = null;
                part.MatchMark = new MatchMark { Height = Tip, Pass = Tip, KeyRows = BtcAttestStore.ScriptRowsForVault(vault).Count, Since = Tip };
                BtcAttestStore.SaveWithdrawal(part);
                for (var b = 0; b < BtcAttestRules.TakeRetryBlocks + 2; b++) await Apply(Tip + 1);
                var now = Part(burn, vault);
                Assert.Equal(VaultWithdrawalState.Waiting, now.State);
                Assert.True(now.MatchMark is { Pass: > 0 }, "the half-done mark is kept");
                Assert.Empty(now.Pins);
                Assert.False(Record(burn).IsFailedRecord);
                Assert.False((await Verify(Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason), Tip + 1)).Ok);
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.LargeVaultUnitsForTests) = (null, null);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                    Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride) = prior;
            }
        }
    }
}
