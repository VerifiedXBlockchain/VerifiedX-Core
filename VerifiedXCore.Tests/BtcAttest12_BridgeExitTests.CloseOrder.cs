using System.Collections.Generic;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight a held exit's taken cancel and a held withdrawal's on the same vault are closed in one order, by how
    /// long each cancel has waited: exits are not closed before plain withdrawals. An allowance with room for one close closes the one that
    /// waited longest, and the other in the next block; the exit's close counts its own charge.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AHeldExitsCancelAndAWithdrawalsCancel_CloseInTheOrderTheirCancelsCame(bool withdrawalCancelledFirst)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride);
            try
            {
                BtcWithdrawalSigner.SettleBlocksOverride = 10;
                var (vault, lockId, burn) = await AHoldersBurn();
                var other = (Uid: vault, Script: (NBitcoin.Script?)null); // the same vault: within a vault the cancel that waited longest is closed first
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitCancelBeforePinHeight, Globals.VreeActivationHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1, 1, 1);
                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3) || IsLook(Tip + 4) || IsLook(Tip + 5) || IsLook(Tip + 6)) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000; // held, both
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                var request = await Mine(Request(other.Uid, 0.002M));
                VfxTx WithdrawalCancel() => SignedBy(Minter, Minter.Address, VerifiedXCore.Models.TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                    new { Function = "VBTCWithdrawalCancel()", ContractUID = other.Uid, WithdrawalRequestHash = request.Hash });
                // Both cancels must wait for a match. Without a payment in the window the
                // ordinary withdrawal now gets its refund as soon as the cancel is mined.
                BtcAttestStore.SavePayment(new VaultPaymentRow
                {
                    Txid = Hash64(), SmartContractUID = vault, TxHex = "00", BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                    Inputs = new List<string> { Hash64() + ":0" }, InputSats = 2_000,
                    Outputs = new List<BtcTxOutput> { new() { ScriptHex = "51", Sats = 1_000 } },
                });
                // The second cancel's block closes nothing at its start (its allowance spent): both wait, the first cancel the longer.
                var (cancelFirst, cancelSecond) = withdrawalCancelledFirst ? (WithdrawalCancel(), Control(burn, BtcWithdrawals.CancelAction)) : (Control(burn, BtcWithdrawals.CancelAction), WithdrawalCancel());
                await Mine(cancelFirst);
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                await Mine(cancelSecond);
                Assert.NotNull(Part(burn, vault).CancelRequestedAtVfxHeight);
                Assert.NotNull(WithdrawalRow(request, other.Uid).CancelRequestedAtVfxHeight);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;

                // Room for one close: the cancel that came first is closed, the other waits for the next block.
                var start = BtcWithdrawals.CloseAllowance - 1;
                BtcWithdrawals.ClosesStartUsedForTests = start;
                await Apply(Tip + 1);
                BtcWithdrawals.ClosesStartUsedForTests = null;
                var (exitPart, withdrawal) = (Part(burn, vault), WithdrawalRow(request, other.Uid));
                if (withdrawalCancelledFirst)
                {
                    Assert.Equal(VaultWithdrawalState.Cancelled, withdrawal.State);
                    Assert.Equal(VaultWithdrawalState.Waiting, exitPart.State);
                    Assert.NotNull(exitPart.CancelRequestedAtVfxHeight);
                }
                else
                {
                    Assert.Equal(VaultWithdrawalState.Cancelled, exitPart.State);
                    Assert.Equal(VaultWithdrawalState.Waiting, withdrawal.State);
                    Assert.True(BtcWithdrawals.ClosesUsedForTests - start >= BtcWithdrawals.CloseCharge, $"the exit's close counted {BtcWithdrawals.ClosesUsedForTests - start}");
                }
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Cancelled, Part(burn, vault).State);
                Assert.Equal(VaultWithdrawalState.Cancelled, WithdrawalRow(request, other.Uid).State);
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests) = (null, null);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                    Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride) = prior;
            }
        }
    }
}
