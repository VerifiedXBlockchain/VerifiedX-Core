using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A held bridge exit's cancel by its holder: from WithdrawalMatchBudgetHeight it is taken while a part is held and the exit is
    /// closed at its turn, its waiting parts matched first to the payments Bitcoin shows for their vaults. A part a payment pays is
    /// settled by it and the burn is not refunded; with no payment the exit is cancelled and the burn refunded, as before. Below the
    /// height the exit is matched when it is tried, and the cancel of a paid exit is refused.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(false, false, true)]
        [InlineData(true, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, true, true)]
        [InlineData(true, false, false)]
        public async Task AHeldExitsCancel_IsMatchedFirst_SoAPaidPartIsSettled_AndOnlyAnUnpaidExitIsRefunded(bool fromTheHeight, bool paymentAfterTheExit, bool paid)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride);
            try
            {
                BtcWithdrawalSigner.SettleBlocksOverride = 10;
                var (vault, lockId, burn) = await AHoldersBurn();
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitCancelBeforePinHeight, Globals.VreeActivationHeight) = (1, 1, 1, 1);
                Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
                var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
                var destination = NBitcoin.BitcoinAddress.Create(BtcDest, NBitcoin.Network.Main).ScriptPubKey;
                string? payTxid = null;
                async Task PayIt()
                {
                    // A payment of the vault's key to the exit's destination for its part (an S3C owner's, or one signed elsewhere).
                    var coin = BtcAttestStore.FreeCoinsOf(vault).OrderByDescending(c => c.ValueSats).First();
                    var split = coin.Outpoint.LastIndexOf(':');
                    var pay = Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) },
                        (destination, 399_000L), (script, coin.ValueSats - 400_000));
                    payTxid = pay.GetHash().ToString();
                    await Report(_btc.Mine(pay));
                }
                if (paid && !paymentAfterTheExit) await PayIt();
                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3) || IsLook(Tip + 4)) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000; // others' work spent the blocks' budgets
                if (paymentAfterTheExit) BtcWithdrawals.ReportBudgetForTests = 0;
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                if (paid && paymentAfterTheExit) await PayIt();
                var cancel = Control(burn, BtcWithdrawals.CancelAction);
                var (ok, why) = await Verify(cancel, Tip + 1);
                if (!fromTheHeight && paid)
                {
                    // Below the height nothing held it unmatched: paid, and its cancel refused.
                    Assert.False(ok);
                    Assert.Contains("has been paid", why);
                }
                else
                {
                    Assert.True(ok, why);
                    await Mine(cancel);
                    // Taken, the exit still held: it stands, nothing of it is signed, and the burn is not refunded yet.
                    var taken = Part(burn, vault);
                    Assert.Equal(VaultWithdrawalState.Waiting, taken.State);
                    Assert.Equal(Tip, taken.CancelRequestedAtVfxHeight);
                    Assert.False(Record(burn).IsFailedRecord);
                    Assert.False((await Verify(Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason), Tip + 1)).Ok);
                    Assert.False((await Verify(Control(burn, BtcWithdrawals.CancelAction), Tip + 1)).Ok); // and once only
                }
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null);
                await Apply(Tip + 1); await Apply(Tip + 1); // its turn
                var part = Part(burn, vault);
                var refund = Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason);
                var (refundOk, refundWhy) = await Verify(refund, Tip + 1);
                if (paid)
                {
                    Assert.Equal(VaultWithdrawalState.Settled, part.State);
                    Assert.Equal(payTxid, part.SettledTxid);
                    Assert.False(refundOk, "the burn of a paid exit is refunded");
                    Assert.DoesNotContain(BtcAttestStore.PaymentsOf(vault), p => p.ClaimedByRef == null && !p.Dropped);
                }
                else
                {
                    Assert.Equal(VaultWithdrawalState.Cancelled, part.State);
                    Assert.True(Record(burn).IsFailedRecord);
                    Assert.True(refundOk, refundWhy);
                }
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                    Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride) = prior;
            }
        }

        [Fact]
        public async Task FromTheHeight_AHeldExitsCancel_WithOnePartPaid_SettlesIt_AndRefundsOnlyTheOtherPart()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride);
            var refundHeight = Globals.ExitPartRefundHeight;
            try
            {
                Globals.ExitPartRefundHeight = 1; // the exit records its burner, whom a part is refunded to by rule
                BtcWithdrawalSigner.SettleBlocksOverride = 10;
                await Start();
                if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)
                    VerifiedXCore.Data.BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new System.Collections.Generic.List<VerifiedXCore.Models.Transaction>() });
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                var a = await CreateVault(Tip + 1);
                var b = await CreateVault(Tip + 1);
                await Deposit(a.Script, 1_000_000);
                await Deposit(b.Script, 1_000_000);
                var lockA = await Lock(a.Uid, 0.002M);
                var lockB = await Lock(b.Uid, 0.002M);
                var burn = NewBurn();
                AttestHoldersBurn(burn);
                Globals.ExitHolderControlHeight = Tip + 1;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitCancelBeforePinHeight, Globals.VreeActivationHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1, 1, 1);
                // A payment of vault A's key for its part, kept before the exit.
                var coin = BtcAttestStore.FreeCoinsOf(a.Uid).OrderByDescending(c => c.ValueSats).First();
                var split = coin.Outpoint.LastIndexOf(':');
                var pay = Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) },
                    (NBitcoin.BitcoinAddress.Create(BtcDest, NBitcoin.Network.Main).ScriptPubKey, 199_000L), (a.Script, coin.ValueSats - 200_000));
                await Report(_btc.Mine(pay));
                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3) || IsLook(Tip + 4)) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                await Mine(HoldersExit(burn, (lockA, a.Uid, 0.002M), (lockB, b.Uid, 0.002M)));
                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                Assert.All(new[] { a.Uid, b.Uid }, v => Assert.NotNull(Part(burn, v).CancelRequestedAtVfxHeight));
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                await Apply(Tip + 1); await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Settled, Part(burn, a.Uid).State);
                Assert.Equal(pay.GetHash().ToString(), Part(burn, a.Uid).SettledTxid);
                Assert.Equal(VaultWithdrawalState.Void, Part(burn, b.Uid).State);
                Assert.True(Part(burn, b.Uid).ExitRefundedAtVfxHeight > 0, "the other part is not refunded by rule");
                Assert.False(Record(burn).IsFailedRecord);
                Assert.False((await Verify(Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason), Tip + 1)).Ok); // not the whole burn
            }
            finally
            {
                Globals.ExitPartRefundHeight = refundHeight;
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                    Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride) = prior;
            }
        }
    }
}
