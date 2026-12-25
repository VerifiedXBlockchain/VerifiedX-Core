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
    /// A taken cancel resolved by a payment Bitcoin showed (the row or part settled by it), then Bitcoin drops that payment's block. The
    /// cancel is spent with the settlement: the row is pinned again and may be signed, the dropped payment settles it again if it
    /// confirms again, and an exit whose payment's coin is then spent elsewhere is never cancelled as a whole with its burn consumed. Its
    /// part is fixed again once the voiding spend is buried, and a second part refunded by rule stays refunded once.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>The other rules for withdrawals and exits Marigold runs, from block 1; returns what puts them back.</summary>
        private static Action MarigoldExitRulesFromOne()
        {
            var names = "ExitShareGivenBackHeight ExitReopenFromVoidingBlockHeight ShownPaymentHoldsItsCoinsHeight RewindMustDivergeHeight VaultShortfallSharedFromStartHeight VaultFiguresHeight SharedCoinReplacementHeight VaultBlockTotalExactHeight TakeoverPayoutBoundHeight CoinBacksHeight DepthAtCreditHeight ReplacedKeyCoinsHeight VaultFeesBookedHeight SweepRateRingHeight RekeyFloorStepHeight ExpiredExitRefundHeight HeldRowsTurnHeight WithdrawalOwnScriptAttributionHeight StoredReadOncePerBlockHeight BridgeGiveBackMinimumHeight BackingFourInputsHeight VaultRemainderMinimumHeight ExitPartRefundHeight ExitPartUnpaidRefundHeight ExitPartTakeoverHeight".Split(' ');
            var back = new List<Action>();
            foreach (var name in names)
            {
                var field = typeof(Globals).GetField(name);
                var property = typeof(Globals).GetProperty(name);
                if (field != null) { var was = field.GetValue(null); field.SetValue(null, 1L); back.Add(() => field.SetValue(null, was)); }
                else if (property != null) { var was = property.GetValue(null); property.SetValue(null, 1L); back.Add(() => property.SetValue(null, was)); }
                else throw new InvalidOperationException(name);
            }
            return () => back.ForEach(b => b());
        }

        [Theory]
        [InlineData(1, "spentElsewhere")]
        [InlineData(2, "spentElsewhere")]
        [InlineData(1, "confirmsAgainAtOnce")]
        [InlineData(2, "confirmsAgainLater")]
        [InlineData(1, "neither")]
        public async Task AHeldExitsCancelSettledByAPayment_ThenThePaymentDropped_LeavesTheHolderPaidOrRefunded_NeverNeither(int over, string after)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride);
            var marigold = MarigoldExitRulesFromOne();
            try
            {
                BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
                BtcWithdrawalSigner.SettleBlocksOverride = 2;
                await Start();
                if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)
                    VerifiedXCore.Data.BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new List<VfxTx>() });
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                var vaults = new List<(string Uid, Script Script, string Lock)>();
                for (var v = 0; v < over; v++)
                {
                    var created = await CreateVault(Tip + 1);
                    await Deposit(created.Script, 1_000_000); await Deposit(created.Script, 1_000_000);
                    vaults.Add((created.Uid, created.Script, await Lock(created.Uid, 0.004M / over)));
                }
                var a = vaults[0];
                var each = 400_000L / over;
                var burn = NewBurn();
                AttestHoldersBurn(burn);
                Globals.ExitHolderControlHeight = Tip + 1;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitCancelBeforePinHeight, Globals.VreeActivationHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1, 1, 1);
                // A payment of part A made before the exit (kept), then the exit held, its cancel taken, and its turn: A settled by it.
                var coin = BtcAttestStore.FreeCoinsOf(a.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).First();
                var split = coin.Outpoint.LastIndexOf(':');
                var at = new OutPoint(uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..]));
                var pay = Pay(new[] { at }, (BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey, each - 1_000), (a.Script, coin.ValueSats - each));
                var paidIn = _btc.Mine(pay);
                await Report(paidIn);
                while (Enumerable.Range(1, 6).Any(i => IsLook(Tip + i))) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                await Mine(HoldersExit(burn, vaults.Select(v => (v.Lock, v.Uid, 0.004M / over)).ToArray()));
                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Settled, Part(burn, a.Uid).State);
                Assert.All(vaults, v => Assert.Null(Part(burn, v.Uid).CancelRequestedAtVfxHeight)); // spent with the settlement
                if (over == 2) Assert.True(Part(burn, vaults[1].Uid).ExitRefundedAtVfxHeight > 0, "part B is not refunded by rule");

                // Bitcoin drops the payment's block: A is pinned by it again, and nothing refuses to sign it for a cancel.
                await Reorganise(paidIn - 1);
                for (var i = 0; i < 4; i++) await Apply(Tip + 1);
                var reopened = Part(burn, a.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, reopened.State);
                Assert.Null(reopened.CancelRequestedAtVfxHeight);
                Assert.DoesNotContain("cancel is taken", BtcWithdrawals.MaySignExit(Record(burn), a.Uid, pay.GetHash().ToString()).Reason);

                if (after == "spentElsewhere")
                {
                    // Another transaction spends the payment's coin: A is voided and, once that spend is buried, fixed again on other coins.
                    await Report(_btc.Mine(Pay(new[] { at }, (a.Script, coin.ValueSats - 2_000))));
                    Assert.NotEqual(VaultWithdrawalState.Cancelled, Part(burn, a.Uid).State);
                    for (var i = 0; i < 5; i++) await Deposit(a.Script, 50_000);
                    for (var i = 0; i < 31; i++) await Apply(Tip + 1);
                    var fixedAgain = Part(burn, a.Uid);
                    Assert.Equal(VaultWithdrawalState.Pinned, fixedAgain.State);
                    var live = Assert.Single(fixedAgain.Pins, p => !p.Dead);
                    Assert.NotEqual(pay.GetHash().ToString(), live.Txid);
                    Assert.True(BtcWithdrawals.MaySignExit(Record(burn), a.Uid, live.Txid).Ok, BtcWithdrawals.MaySignExit(Record(burn), a.Uid, live.Txid).Reason);
                }
                else if (after.StartsWith("confirmsAgain"))
                {
                    if (after.EndsWith("Later")) for (var i = 0; i < 30; i++) await Apply(Tip + 1);
                    await Report(_btc.Mine(pay)); // the same transaction, mined again on the longer branch
                    var settled = Part(burn, a.Uid);
                    Assert.Equal(VaultWithdrawalState.Settled, settled.State);
                    Assert.Equal(pay.GetHash().ToString(), settled.SettledTxid);
                }
                // Never cancelled as a whole (its burn consumed), never refunded twice, and the whole burn not refundable.
                Assert.All(vaults, v => Assert.NotEqual(VaultWithdrawalState.Cancelled, Part(burn, v.Uid).State));
                Assert.False(Record(burn).IsFailedRecord && Record(burn).BtcTxHash?.Contains("cancelled") == true, "the exit was cancelled with its burn consumed");
                Assert.False((await Verify(Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason), Tip + 1)).Ok);
                if (over == 2)
                    Assert.Single(VBTCBridgeRefundState.GetCollection().FindAll(), r => r.RefundId == VBTCBridgeRefundState.PartRefundId(Record(burn).BaseBurnTxHash, vaults[1].Uid));
            }
            finally
            {
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                BtcAttestRules.ExitReopenBurialBlocksOverride = null;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                    Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride) = prior;
                marigold();
            }
        }

        [Theory]
        [InlineData("neither")]
        [InlineData("confirmsAgainAtOnce")]
        [InlineData("confirmsAgainLater")]
        public async Task AWithdrawalsTakenCancelSettledByAPayment_ThenThePaymentDropped_IsPinnedAgainAndMayBeSigned(string after)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride);
            var marigold = MarigoldExitRulesFromOne();
            try
            {
                BtcWithdrawalSigner.SettleBlocksOverride = 2;
                await Start();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000); await Deposit(vault.Script, 1_000_000);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight) = (1, 1, 1, 1);
                var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).First();
                var split = coin.Outpoint.LastIndexOf(':');
                var pay = Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) },
                    (BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey, 199_000), (vault.Script, coin.ValueSats - 200_000));
                while (Enumerable.Range(1, 6).Any(i => IsLook(Tip + i))) await Apply(Tip + 1);
                // Held, a payment of it kept (the report over its budget), its cancel taken, and its turn: settled by the payment.
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                var request = await Mine(Request(vault.Uid, 0.002M));
                BtcWithdrawals.ReportBudgetForTests = 0;
                var paidIn = _btc.Mine(pay);
                await Report(paidIn);
                BtcWithdrawals.ReportBudgetForTests = null;
                await Mine(SignedBy(Minter, Minter.Address, VerifiedXCore.Models.TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, new { Function = "VBTCWithdrawalCancel()", ContractUID = vault.Uid, WithdrawalRequestHash = request.Hash }));
                Assert.NotNull(WithdrawalRow(request, vault.Uid).CancelRequestedAtVfxHeight);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                await Apply(Tip + 1);
                var row = WithdrawalRow(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Null(row.CancelRequestedAtVfxHeight);

                await Reorganise(paidIn - 1);
                for (var i = 0; i < 4; i++) await Apply(Tip + 1);
                row = WithdrawalRow(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, row.State);
                Assert.Null(row.CancelRequestedAtVfxHeight);
                Assert.DoesNotContain("cancel is taken", BtcWithdrawals.MaySign(request.Hash, vault.Uid, row.Pins.Last(p => !p.Dead).Txid).Reason);
                if (after.StartsWith("confirmsAgain"))
                {
                    if (after.EndsWith("Later")) for (var i = 0; i < 30; i++) await Apply(Tip + 1);
                    await Report(_btc.Mine(pay));
                    row = WithdrawalRow(request, vault.Uid);
                    Assert.Equal(VaultWithdrawalState.Settled, row.State);
                    Assert.Equal(pay.GetHash().ToString(), row.SettledTxid);
                }
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                    Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride) = prior;
                marigold();
            }
        }
    }
}
