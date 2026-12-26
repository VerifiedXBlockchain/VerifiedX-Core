using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(true, 0, true)]
        [InlineData(true, 40, true)]
        [InlineData(true, 40, false)]
        [InlineData(false, 0, true)]
        public async Task AReportAfterAVoid_HoldsThePartItMayHavePaidUntilItCanBeMatched(bool fromHeight, int ahead, bool pays)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
                Globals.VreeActivationHeight, Globals.ExitPartRefundHeight);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VreeActivationHeight, Globals.ExitPartRefundHeight) = (1, 1, 1, 1);
                Globals.WithdrawalMatchBudgetHeight = fromHeight ? 1 : long.MaxValue;
                var (burn, vault, _, _) = await ASplitExitWhoseSecondVaultCannotPay();
                // Leave the second part open. The deposit gives it a coin but the voiding spend is not buried yet.
                BtcAttestRules.ExitReopenBurialBlocksOverride = 200;
                var coin = await Deposit(_unpaidVault, 1_000_000);
                while (IsLook(Tip + 1) || IsLook(Tip + 2)) await Apply(Tip + 1);
                var part = Part(burn, vault);
                Assert.Equal(VaultWithdrawalState.Waiting, part.State);
                Assert.True(part.ReopenedAtBitcoinHeight > 0);
                Assert.Null(BtcWithdrawals.HeldSince(part));
                var pin = Assert.Single(part.Pins);
                Assert.True(pin.Dead);
                if (ahead > 0)
                {
                    StateWriteContext.SetHeight(Tip);
                    try
                    {
                        for (var i = 0; i < ahead; i++)
                            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                            {
                                Ref = $"{i:D4}|{vault}", SmartContractUID = vault, RequestHash = Guid.NewGuid().ToString("N"),
                                Requester = Signers[1].Address, AmountSats = 50_000, FeeRate = part.FeeRate + 1, RequestVfxHeight = Tip,
                                State = VaultWithdrawalState.Waiting, WaitingReason = "coins", DestinationScriptHex = _unpaidVault.ToHex(),
                            });
                    }
                    finally { StateWriteContext.Clear(); }
                    var page = BtcAttestStore.ReportRetryPage(vault, null, 32, null);
                    Assert.Equal(32, page.Count);
                    Assert.DoesNotContain(page, item => item.Row.Ref == part.Ref);
                }

                var pay = Pay(new[] { new OutPoint(coin.GetHash(), 0) },
                    (pays ? ScriptOf(BtcDest) : Elsewhere(), pin.DestinationSats), (_unpaidVault, 600_000L));
                var txid = pay.GetHash().ToString();
                BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                BtcWithdrawals.ReportBudgetForTests = 0;
                await Report(_btc.Mine(pay));
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null);
                part = Part(burn, vault);
                if (!pays)
                {
                    Assert.Equal(VaultWithdrawalState.Waiting, part.State);
                    Assert.Null(BtcWithdrawals.KeptPaymentThatPaysForTests(part, Tip));
                    Assert.Null(BtcWithdrawals.HeldSince(part));
                    return;
                }
                if (fromHeight)
                {
                    Assert.Equal(VaultWithdrawalState.Waiting, part.State);
                    Assert.Equal(txid, BtcWithdrawals.KeptPaymentThatPaysForTests(part, Tip));
                    Assert.Equal(Tip, BtcWithdrawals.HeldSince(part));
                    await Apply(Tip + 1);
                    part = Part(burn, vault);
                    Assert.Equal(part.Ref, BtcAttestStore.Payment(txid, vault)!.ClaimedByRef);
                }
                Assert.Equal(VaultWithdrawalState.Settled, part.State);
                Assert.Equal(txid, part.SettledTxid);
                Assert.Equal(0, part.ExitRefundedAtVfxHeight);
                Assert.True(Record(burn).IsComplete);
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
                    Globals.VreeActivationHeight, Globals.ExitPartRefundHeight) = prior;
                ResetPartRefundGlobals();
            }
        }
    }
}
