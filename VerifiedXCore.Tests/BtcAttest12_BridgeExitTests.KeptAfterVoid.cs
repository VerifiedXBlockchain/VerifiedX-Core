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
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task AReportWithManyExitParts_BoundsTheHandoffAndResumesTheExitPass(bool smallNextBlock, bool neverPinned)
        {
            var depth = Globals.DepthAtCreditHeight;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
                Globals.VreeActivationHeight, Globals.ExitPartRefundHeight);
            try
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
                    Globals.VreeActivationHeight, Globals.ExitPartRefundHeight) = (1, 1, 1, 1, 1);
                string burn, vault;
                NBitcoin.Transaction pay;
                if (neverPinned)
                {
                    Globals.DepthAtCreditHeight = long.MaxValue;
                    Globals.ExitMinPayoutHeight = H1;
                    var exit = await AnExitMadePayingByARememberedPayment(minPayoutSats: 796_920);
                    (burn, vault) = (exit.Burn, exit.B);
                    var inputs = BtcAttestStore.FreeCoinsOf(vault).Select(c =>
                    {
                        var at = c.Outpoint.LastIndexOf(':');
                        return new OutPoint(uint256.Parse(c.Outpoint[..at]), uint.Parse(c.Outpoint[(at + 1)..]));
                    }).ToArray();
                    Assert.Equal(2, inputs.Length);
                    Assert.Empty(Part(burn, vault).Pins);
                    pay = Pay(inputs, (ScriptOf(BtcDest), 398_460L), (exit.BScript, 200_000L));
                }
                else
                {
                    (burn, vault, _, _) = await ASplitExitWhoseSecondVaultCannotPay();
                    BtcAttestRules.ExitReopenBurialBlocksOverride = 200;
                    var coin = await Deposit(_unpaidVault, 1_000_000);
                    var pin = Assert.Single(Part(burn, vault).Pins);
                    pay = Pay(new[] { new OutPoint(coin.GetHash(), 0) },
                        (ScriptOf(BtcDest), pin.DestinationSats), (_unpaidVault, 600_000L));
                }
                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3)) await Apply(Tip + 1);
                var part = Part(burn, vault);
                Assert.Null(BtcWithdrawals.HeldSince(part));
                // More than one page at the same destination. Only the original part can take this amount.
                StateWriteContext.SetHeight(Tip);
                try
                {
                    for (var i = 0; i < 80; i++)
                    {
                        var id = $"!earlier{i:D3}";
                        BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                        {
                            Ref = BtcWithdrawals.ExitRefOf(id, Tip, vault), SmartContractUID = vault, RequestHash = id,
                            Requester = "", AmountSats = 900_000, MinPayoutShareSats = 800_000, FeeRate = part.FeeRate + 1,
                            RequestVfxHeight = Tip, State = VaultWithdrawalState.Waiting, IsBridgeExit = true,
                            DestinationScriptHex = part.DestinationScriptHex, ReopenedAtBitcoinHeight = part.ReopenedAtBitcoinHeight,
                        });
                    }
                }
                finally { StateWriteContext.Clear(); }
                var txid = pay.GetHash().ToString();
                BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                BtcWithdrawals.ReportBudgetForTests = 0;
                // A small allowance on the next block leaves the saved cursor partway through the pass.
                if (smallNextBlock) BtcWithdrawals.PinCoinReadBudgetForTests = 320;
                await Report(_btc.Mine(pay));
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null);
                var waiting = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting);
                Assert.Equal(81, waiting.Count);
                Assert.Equal(32, waiting.Count(w => BtcWithdrawals.HeldSince(w) != null));
                Assert.Null(BtcWithdrawals.HeldSince(Part(burn, vault)));
                Assert.Equal(txid, BtcWithdrawals.KeptPaymentThatPaysForTests(Part(burn, vault), Tip));
                Assert.Equal("0", BtcAttestStore.GetMeta()!.RetryPassAfter);

                await Apply(Tip + 1);
                if (smallNextBlock)
                {
                    Assert.StartsWith("0|", BtcAttestStore.GetMeta()!.RetryPassAfter);
                    Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);
                    BtcWithdrawals.PinCoinReadBudgetForTests = null;
                    await Apply(Tip + 1);
                }
                Assert.Null(BtcAttestStore.GetMeta()!.RetryPassAfter);
                part = Part(burn, vault);
                Assert.Equal(VaultWithdrawalState.Settled, part.State);
                Assert.Equal(txid, part.SettledTxid);
                Assert.Equal(part.Ref, BtcAttestStore.Payment(txid, vault)!.ClaimedByRef);
                Assert.Equal(0, part.ExitRefundedAtVfxHeight);
                Assert.True(Record(burn).IsComplete);
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests, BtcWithdrawals.PinCoinReadBudgetForTests) = (null, null, null);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
                    Globals.VreeActivationHeight, Globals.ExitPartRefundHeight) = prior;
                Globals.DepthAtCreditHeight = depth;
                ResetRememberedPaymentGlobals(prior.VreeActivationHeight);
            }
        }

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
