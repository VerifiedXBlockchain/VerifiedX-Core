using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An exit Bitcoin paid, whose payment a reorganisation then dropped and whose coin another transaction spent, so its burn stays
    /// consumed (Globals.ConsumedBurnExitRefundHeight). From the height it is never failed when its window ends: a part its vault cannot
    /// pay again is refunded to the burner once, after the voiding spend is buried and the refund wait is over; a part paid again stays
    /// paid; and an exit recorded without a burner keeps waiting. Below the height the exit is failed, as before.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private NBitcoin.Script _bystander = NBitcoin.Script.Empty;

        private sealed record DroppedExit(string Burn, List<(string Uid, NBitcoin.Script Script)> Vaults, NBitcoin.Transaction[] Payments, long VoidedAt);

        /// <summary>
        /// An exit over <paramref name="over"/> vaults with a coin each: every part fixed, its transaction confirmed and reported (the
        /// burn consumed), then dropped by a reorganisation deeper than the reporting depth, and each coin spent by another transaction,
        /// so that every part is voided and reopened, its vault left with no coin.
        /// </summary>
        private async Task<DroppedExit> AnExitWhosePaymentBitcoinDropped(int over = 1, bool withBurner = true)
        {
            await Start();
            _bystander = (await CreateVault(Tip + 1)).Script;
            var vaults = new List<(string Uid, NBitcoin.Script Script, NBitcoin.Transaction Coin, string Lock)>();
            for (var v = 0; v < over; v++)
            {
                var created = await CreateVault(Tip + 1);
                var coin = await Deposit(created.Script, 1_000_000);
                vaults.Add((created.Uid, created.Script, coin, await Lock(created.Uid, 0.004M / over)));
            }
            var burn = NewBurn();
            var allocations = vaults.Select(v => (v.Lock, v.Uid, 0.004M / over)).ToArray();
            await Mine(withBurner ? ExitWithBurner(burn, allocations) : Exit(burn, BtcDest, allocations));
            var payments = vaults.Select(v => NBitcoin.Transaction.Parse(Assert.Single(Part(burn, v.Uid).Pins).TxHex, Network.Main)).ToArray();

            var paidIn = _btc.Mine(payments);
            await Report(paidIn);
            Assert.All(vaults, v => Assert.Equal(VaultWithdrawalState.Settled, Part(burn, v.Uid).State));
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));

            await Reorganise(paidIn - 1);
            Assert.All(vaults, v => Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, v.Uid).State));
            Assert.False(Record(burn).IsComplete);
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));                            // kept consumed on purpose

            var voidedAt = _btc.Mine(vaults.Select(v => Pay(new[] { new OutPoint(v.Coin.GetHash(), 0) }, (Elsewhere(), 999_000L))).ToArray());
            await Report(voidedAt);
            Assert.All(vaults, v =>
            {
                var part = Part(burn, v.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, part.State);
                Assert.True(part.ReopenedAtBitcoinHeight > 0);
            });
            Assert.Empty(BtcAttestStore.FreeCoinsOf(vaults[0].Uid));
            return new DroppedExit(burn, vaults.Select(v => (v.Uid, v.Script)).ToList(), payments, voidedAt);
        }

        /// <summary>Bitcoin moves on (deposits to a vault outside the exit) until the voiding spend is buried.</summary>
        private async Task UntilTheVoidingSpendIsBuried(DroppedExit exit)
        {
            while ((BtcAttestStore.GetMeta()!.EventsThroughHeight) < Part(exit.Burn, exit.Vaults[0].Uid).ReopenedAtBitcoinHeight + BtcAttestRules.ExitReopenBurialBlocks)
                await Deposit(_bystander, 10_000);
        }

        /// <summary>Bitcoin moves on until a part reopened at <paramref name="reopenedAt"/> may be refunded.</summary>
        private async Task UntilTheRefundWaitIsOver(long reopenedAt)
        {
            while (BtcAttestStore.GetMeta()!.EventsThroughHeight < reopenedAt + BtcAttestRules.ExitReopenBurialBlocks + BtcAttestRules.ExitPartRefundBlocks)
                await Deposit(_bystander, 10_000);
        }

        /// <summary>The chain passes the exit's window, to a block that looks at waiting parts.</summary>
        private async Task PastTheWindow(DroppedExit exit) =>
            await AdvanceTo(Looks(Math.Max(Tip + 1, Part(exit.Burn, exit.Vaults[0].Uid).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1)));

        private async Task<T> WithConsumedBurnRules<T>(bool fromHeight, int refundBlocks, Func<Task<T>> run)
        {
            var priorRule = Globals.ConsumedBurnExitRefundHeight;
            var marigold = MarigoldExitRulesFromOne();
            try
            {
                Globals.ConsumedBurnExitRefundHeight = fromHeight ? 1 : long.MaxValue;
                BtcAttestRules.ExitReopenBurialBlocksOverride = 1;
                BtcAttestRules.ExitPartRefundBlocksOverride = refundBlocks;
                return await run();
            }
            finally
            {
                BtcAttestRules.ExitPartRefundBlocksOverride = null;
                BtcAttestRules.ExitReopenBurialBlocksOverride = null;
                Globals.ConsumedBurnExitRefundHeight = priorRule;
                marigold();
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task AnExitWhosePaymentWasDropped_AndCannotBePaidAgain_IsRefundedOnceFromTheHeight_AndFailedBelowIt(bool fromHeight) =>
            WithConsumedBurnRules(fromHeight, refundBlocks: 1, async () =>
            {
                var exit = await AnExitWhosePaymentBitcoinDropped();
                var (vault, _) = exit.Vaults[0];
                await UntilTheRefundWaitIsOver(Part(exit.Burn, vault).ReopenedAtBitcoinHeight);
                await PastTheWindow(exit);

                var part = Part(exit.Burn, vault);
                if (!fromHeight)
                {
                    // Below the height: failed by rule with its burn consumed; the holder is neither paid nor refunded.
                    Assert.True(Record(exit.Burn).IsFailedRecord);
                    Assert.Equal(0, part.ExitRefundedAtVfxHeight);
                    Assert.Equal(0, VBTCBridgeRefundState.GetCollection().Count());
                    return 0;
                }
                Assert.Equal(VaultWithdrawalState.Void, part.State);
                Assert.True(part.ExitRefundedAtVfxHeight > 0);
                var refund = Assert.Single(VBTCBridgeRefundState.GetCollection().FindAll());
                Assert.Equal(VBTCBridgeRefundState.PartRefundId(Record(exit.Burn).BaseBurnTxHash, vault), refund.RefundId);
                Assert.Equal(Burner, refund.BaseBurner);
                Assert.Equal(400_000, refund.AmountSats);
                Assert.True(Record(exit.Burn).IsComplete);
                Assert.False(Record(exit.Burn).IsFailedRecord);

                // Nothing more later: not refunded twice, and the burn is not refunded as a whole.
                await AdvanceTo(Tip + 2 * BtcAttestRules.TakeRetryBlocks);
                Assert.Single(VBTCBridgeRefundState.GetCollection().FindAll());
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                await RefusedInBlock(Refund(exit.Burn, BelowSmallestExit), "already redeemed");

                // A rewind past the voiding spend now leaves the refunded part closed: its earlier transaction is not revived.
                await Reorganise(exit.VoidedAt - 1);
                Assert.Equal(VaultWithdrawalState.Void, Part(exit.Burn, vault).State);
                Assert.True(Part(exit.Burn, vault).Pins.All(p => p.Dead));
                await AdvanceTo(Looks(Tip + 1));
                Assert.Single(VBTCBridgeRefundState.GetCollection().FindAll());
                return 0;
            });

        /// <summary>
        /// Two vaults, both parts voided after the dropped payment, and the exit's window over before either vault has a coin. One vault
        /// then gets a coin: its part is fixed again and paid, and the other part is refunded, once.
        /// </summary>
        [Fact]
        public Task TwoPartsDropped_OnePaidAgainAfterTheWindow_StaysPaid_AndTheOtherIsRefundedOnce() =>
            WithConsumedBurnRules(fromHeight: true, refundBlocks: 40, async () =>
            {
                var exit = await AnExitWhosePaymentBitcoinDropped(over: 2);
                var (a, aScript) = exit.Vaults[0];
                var (b, _) = exit.Vaults[1];
                await UntilTheVoidingSpendIsBuried(exit);
                await PastTheWindow(exit);
                Assert.False(Record(exit.Burn).IsComplete);                                   // not failed with its burn consumed
                Assert.All(exit.Vaults, v => Assert.Equal(VaultWithdrawalState.Waiting, Part(exit.Burn, v.Uid).State));

                await Deposit(aScript, 1_000_000);
                await AdvanceTo(Looks(Tip + 1));
                var fixedAgain = Part(exit.Burn, a);
                Assert.Equal(VaultWithdrawalState.Pinned, fixedAgain.State);
                var live = Assert.Single(fixedAgain.Pins, p => !p.Dead);
                Assert.NotEqual(exit.Payments[0].GetHash().ToString(), live.Txid);
                await SignAndConfirm(live);
                Assert.Equal(VaultWithdrawalState.Settled, Part(exit.Burn, a).State);

                await UntilTheRefundWaitIsOver(Part(exit.Burn, b).ReopenedAtBitcoinHeight);
                await AdvanceTo(Looks(Tip + 1));
                await AdvanceTo(Tip + 2 * BtcAttestRules.TakeRetryBlocks);
                Assert.Equal(VaultWithdrawalState.Settled, Part(exit.Burn, a).State);
                Assert.Equal(live.Txid, Part(exit.Burn, a).SettledTxid);
                Assert.Equal(0, Part(exit.Burn, a).ExitRefundedAtVfxHeight);
                var refunded = Part(exit.Burn, b);
                Assert.Equal(VaultWithdrawalState.Void, refunded.State);
                Assert.True(refunded.ExitRefundedAtVfxHeight > 0);
                var refund = Assert.Single(VBTCBridgeRefundState.GetCollection().FindAll());
                Assert.Equal(VBTCBridgeRefundState.PartRefundId(Record(exit.Burn).BaseBurnTxHash, b), refund.RefundId);
                Assert.Equal(200_000, refund.AmountSats);
                Assert.True(Record(exit.Burn).IsComplete);
                Assert.False(Record(exit.Burn).IsFailedRecord);
                Assert.Equal(live.Txid, Record(exit.Burn).BtcTxHash);
                return 0;
            });

        /// <summary>
        /// The dropped payment confirms again (a further rewind drops the spend that voided it), before the exit's window ends or after
        /// it: the part is paid by it, once, and nothing is refunded.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task TheDroppedPaymentConfirmingAgain_PaysThePartOnce_AndNothingIsRefunded(bool afterTheWindow) =>
            WithConsumedBurnRules(fromHeight: true, refundBlocks: 40, async () =>
            {
                var exit = await AnExitWhosePaymentBitcoinDropped();
                var (vault, _) = exit.Vaults[0];
                if (afterTheWindow)
                {
                    await UntilTheVoidingSpendIsBuried(exit);
                    await PastTheWindow(exit);
                    Assert.False(Record(exit.Burn).IsComplete);
                    Assert.Equal(VaultWithdrawalState.Waiting, Part(exit.Burn, vault).State);
                }
                await Reorganise(exit.VoidedAt - 1);                                          // the voiding spend is gone
                Assert.Equal(VaultWithdrawalState.Pinned, Part(exit.Burn, vault).State);
                await Report(_btc.Mine(exit.Payments[0]));                                     // the same payment, mined again
                Assert.Equal(VaultWithdrawalState.Settled, Part(exit.Burn, vault).State);

                if (!afterTheWindow) await PastTheWindow(exit);
                await UntilTheRefundWaitIsOver(exit.VoidedAt + 1);
                await AdvanceTo(Looks(Tip + 1));
                await AdvanceTo(Tip + 2 * BtcAttestRules.TakeRetryBlocks);
                var part = Part(exit.Burn, vault);
                Assert.Equal(VaultWithdrawalState.Settled, part.State);
                Assert.Equal(exit.Payments[0].GetHash().ToString(), part.SettledTxid);
                Assert.Equal(0, part.ExitRefundedAtVfxHeight);
                Assert.Equal(0, VBTCBridgeRefundState.GetCollection().Count());
                Assert.True(Record(exit.Burn).IsComplete);
                Assert.False(Record(exit.Burn).IsFailedRecord);
                return 0;
            });

        /// <summary>An exit recorded without a burner has nobody to refund: it keeps waiting past its window, and is paid once its vault has a coin.</summary>
        [Fact]
        public Task AnExitWithoutABurner_WhosePaymentWasDropped_KeepsWaiting_AndIsPaidOnceItsVaultCanPay() =>
            WithConsumedBurnRules(fromHeight: true, refundBlocks: 1, async () =>
            {
                var exit = await AnExitWhosePaymentBitcoinDropped(withBurner: false);
                var (vault, script) = exit.Vaults[0];
                Assert.Null(Record(exit.Burn).BaseBurner);
                await UntilTheRefundWaitIsOver(Part(exit.Burn, vault).ReopenedAtBitcoinHeight);
                await PastTheWindow(exit);
                await AdvanceTo(Tip + 2 * BtcAttestRules.TakeRetryBlocks);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(exit.Burn, vault).State);
                Assert.False(Record(exit.Burn).IsComplete);
                Assert.Equal(0, VBTCBridgeRefundState.GetCollection().Count());

                await Deposit(script, 1_000_000);
                await AdvanceTo(Looks(Tip + 1));
                var live = Assert.Single(Part(exit.Burn, vault).Pins, p => !p.Dead);
                await SignAndConfirm(live);
                Assert.Equal(VaultWithdrawalState.Settled, Part(exit.Burn, vault).State);
                Assert.True(Record(exit.Burn).IsComplete);
                Assert.False(Record(exit.Burn).IsFailedRecord);
                return 0;
            });
    }
}
