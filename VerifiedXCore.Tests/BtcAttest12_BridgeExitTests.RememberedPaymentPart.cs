using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A split exit made paying by a payment the chain remembered (VerifiedX-Issues#550). When the exit is applied, its part
    /// on vault A claims a payment A's signers already made to the exit's destination (ClaimRememberedPayment) and settles,
    /// so the exit is paying; its part on vault B, whose vault has no free coin, is never pinned and waits. The exit then
    /// never fails by rule (ExpireExit leaves an exit with a part that is not waiting), and the refund by rule takes only
    /// parts reopened after a void. B's part must still end: refunded to the burner once its vault cannot pay it, its lock
    /// given back, and the exit complete.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact(Skip = "reproduces VerifiedX-Issues#550 until fixed")]
        public async Task AnExitMadePayingByARememberedPayment_RefundsItsPartThatWasNeverPinned()
        {
            var priorVree = Globals.VreeActivationHeight;
            try
            {
                Globals.VreeActivationHeight = 1;          // payments are attributed by destination
                Globals.ExitPartTakeoverHeight = H1;       // the gates as on testnet from 261,100 (restored in Dispose / below)
                Globals.ExitPartRefundHeight = H1;
                BtcAttestRules.ExitReopenBurialBlocksOverride = 1;
                BtcAttestRules.ExitPartRefundBlocksOverride = 1;
                await Start();
                var a = await CreateVault(H1 + 1);
                var b = await CreateVault(H1 + 2);
                _paidVault = a.Script;
                var aDeposit = await Deposit(a.Script, 1_000_000);
                var bDeposit = await Deposit(b.Script, 1_000_000);
                var aLock = await Lock(a.Uid, 0.004M);
                var bLock = await Lock(b.Uid, 0.004M);

                // A's signers already paid A's part (signed on a chain the node has left): 400,000 less a 1,540-sat fee to the
                // exit's destination, the rest back to A. Nothing is open on A, so the payment is kept.
                var paid = Pay(new[] { new OutPoint(aDeposit.GetHash(), 0) }, (ScriptOf(BtcDest), 400_000 - 1_540), (a.Script, 600_000));
                await Report(_btc.Mine(paid));
                var paidTxid = paid.GetHash().ToString();
                Assert.NotNull(BtcAttestStore.Payment(paidTxid, a.Uid));
                // B's only coin leaves in another transaction: B's vault has no free coin.
                await Report(_btc.Mine(Pay(new[] { new OutPoint(bDeposit.GetHash(), 0) }, (Elsewhere(), 999_000))));

                var burn = NewBurn();
                await Mine(ExitWithBurner(burn, (aLock, a.Uid, 0.004M), (bLock, b.Uid, 0.004M)));
                Assert.Equal(Burner, Record(burn).BaseBurner);
                Assert.Equal(VaultWithdrawalState.Settled, Part(burn, a.Uid).State);       // claimed the remembered payment
                Assert.Equal(paidTxid, Part(burn, a.Uid).SettledTxid);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, b.Uid).State);       // never pinned
                Assert.Empty(Part(burn, b.Uid).Pins);
                Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));

                // Well past every window: Bitcoin past the burial and the refund wait, VFX past the exit's 360 blocks and
                // through several of the 30-block looks.
                for (var i = 0; i < BtcAttestRules.ExitReopenBurialBlocks + BtcAttestRules.ExitPartRefundBlocks + 3; i++)
                    await Deposit(_paidVault, 10_000);
                var through = Part(burn, b.Uid).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 4 * BtcAttestRules.TakeRetryBlocks;
                for (var look = Looks(Tip + 1); look <= through; look += BtcAttestRules.TakeRetryBlocks)
                    await AdvanceTo(look);

                var partB = Part(burn, b.Uid);
                var record = Record(burn);
                var refund = VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, b.Uid));
                var state = $"A={Part(burn, a.Uid).State}; B={partB.State} (pins={partB.Pins.Count}, reopenedAt={partB.ReopenedAtBitcoinHeight}, refundedAt={partB.ExitRefundedAtVfxHeight}, why={partB.WaitingReason}); " +
                            $"exit complete={record.IsComplete} failed={record.IsFailedRecord}; burn consumed={VBTCBridgeConsumedBurn.IsConsumed(burn)}; " +
                            $"A lock drawn={VBTCBridgeLockState.GetByLockId(aLock)!.UnlockedAmountSats}; B lock drawn={VBTCBridgeLockState.GetByLockId(bLock)!.UnlockedAmountSats}; " +
                            $"refunds={VBTCBridgeRefundState.GetCollection().Count()}; tip={Tip}, B requested at {partB.RequestVfxHeight}";

                // The correct outcome: B's part is refunded to the burner, its lock given back once, the exit complete.
                Assert.True(partB.State == VaultWithdrawalState.Void && partB.ExitRefundedAtVfxHeight > 0, "B's part was not resolved: " + state);
                Assert.True(refund != null, "no refund recorded for B's part: " + state);
                Assert.Equal(Burner, refund!.BaseBurner);
                Assert.Equal(400_000, refund.AmountSats);
                Assert.True(0 == VBTCBridgeLockState.GetByLockId(bLock)!.UnlockedAmountSats, state);
                Assert.True(record.IsComplete && !record.IsFailedRecord, state);
            }
            finally
            {
                Globals.VreeActivationHeight = priorVree;
                BtcAttestRules.ExitReopenBurialBlocksOverride = null;
                ResetPartRefundGlobals();
            }
        }
    }
}
