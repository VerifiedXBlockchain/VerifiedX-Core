using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A split exit made paying by a payment the chain remembered. When the exit is applied, its part on vault A claims a
    /// payment A's signers already made to the exit's destination (ClaimRememberedPayment) and settles, so the exit is
    /// paying; its part on vault B is never pinned and waits (B has no free coin, or its coins would pay B's part below its
    /// share of the holder's minimum payout). The exit then never fails by rule (ExpireExit leaves an exit with a part that
    /// is not waiting). From Globals.ExitPartUnpaidRefundHeight B's part is refunded to the burner once it is past the exit's
    /// window and its vault still cannot pay it: its lock given back once, the exit complete. Below it B's part waits.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private readonly long _priorUnpaidRefund = Globals.ExitPartUnpaidRefundHeight;

        private sealed record RememberedPaymentExit(string Burn, string A, string B, string ALock, string BLock, string PaidTxid, NBitcoin.Script BScript);

        /// <summary>
        /// A's signers already paid A's part (signed on a chain the node has left): 400,000 less a 1,540-sat fee to the exit's
        /// destination, the rest back to A; nothing is open on A, so the payment is kept. Then the exit, 0.004 from each of A
        /// and B, is mined: A's part claims that payment, B's is never pinned. B's vault has no free coin (its only coin left in
        /// another transaction), or with <paramref name="minPayoutSats"/> two coins of 300,000, which pay B's part only below
        /// its share of that minimum.
        /// </summary>
        private async Task<RememberedPaymentExit> AnExitMadePayingByARememberedPayment(long minPayoutSats = 0)
        {
            Globals.VreeActivationHeight = 1;          // payments are attributed by destination
            Globals.ExitPartTakeoverHeight = H1;       // the gates as on testnet from 261,100 (restored in Dispose / by the caller)
            Globals.ExitPartRefundHeight = H1;
            BtcAttestRules.ExitReopenBurialBlocksOverride = 1;
            BtcAttestRules.ExitPartRefundBlocksOverride = 1;
            await Start();
            var a = await CreateVault(H1 + 1);
            var b = await CreateVault(H1 + 2);
            _paidVault = a.Script;
            var aDeposit = await Deposit(a.Script, 1_000_000);
            var bDeposit = await Deposit(b.Script, minPayoutSats > 0 ? 300_000 : 1_000_000);
            if (minPayoutSats > 0) await Deposit(b.Script, 300_000);
            var aLock = await Lock(a.Uid, 0.004M);
            var bLock = await Lock(b.Uid, 0.004M);

            var paid = Pay(new[] { new OutPoint(aDeposit.GetHash(), 0) }, (ScriptOf(BtcDest), 400_000 - 1_540), (a.Script, 600_000));
            await Report(_btc.Mine(paid));
            var paidTxid = paid.GetHash().ToString();
            Assert.NotNull(BtcAttestStore.Payment(paidTxid, a.Uid));
            if (minPayoutSats == 0)
                await Report(_btc.Mine(Pay(new[] { new OutPoint(bDeposit.GetHash(), 0) }, (Elsewhere(), 999_000)))); // B has no free coin

            var burn = NewBurn();
            await Mine(ExitWithBurner(burn, minPayoutSats, (aLock, a.Uid, 0.004M), (bLock, b.Uid, 0.004M)));
            Assert.Equal(Burner, Record(burn).BaseBurner);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, a.Uid).State);       // claimed the remembered payment
            Assert.Equal(paidTxid, Part(burn, a.Uid).SettledTxid);
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, b.Uid).State);       // never pinned
            Assert.Empty(Part(burn, b.Uid).Pins);
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));
            return new RememberedPaymentExit(burn, a.Uid, b.Uid, aLock, bLock, paidTxid, b.Script);
        }

        /// <summary>
        /// Well past every window: Bitcoin past the burial and the refund wait, VFX past the exit's 360 blocks and through
        /// several of the 30-block looks.
        /// </summary>
        private async Task WellPastTheExitsWindow(RememberedPaymentExit e)
        {
            for (var i = 0; i < BtcAttestRules.ExitReopenBurialBlocks + BtcAttestRules.ExitPartRefundBlocks + 3; i++)
                await Deposit(_paidVault, 10_000);
            var through = Part(e.Burn, e.B).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 4 * BtcAttestRules.TakeRetryBlocks;
            for (var look = Looks(Tip + 1); look <= through; look += BtcAttestRules.TakeRetryBlocks)
                await AdvanceTo(look);
        }

        private string StateOf(RememberedPaymentExit e)
        {
            var partB = Part(e.Burn, e.B);
            var record = Record(e.Burn);
            return $"A={Part(e.Burn, e.A).State}; B={partB.State} (pins={partB.Pins.Count}, reopenedAt={partB.ReopenedAtBitcoinHeight}, refundedAt={partB.ExitRefundedAtVfxHeight}, why={partB.WaitingReason}); " +
                   $"exit complete={record.IsComplete} failed={record.IsFailedRecord}; burn consumed={VBTCBridgeConsumedBurn.IsConsumed(e.Burn)}; " +
                   $"A lock drawn={VBTCBridgeLockState.GetByLockId(e.ALock)!.UnlockedAmountSats}; B lock drawn={VBTCBridgeLockState.GetByLockId(e.BLock)!.UnlockedAmountSats}; " +
                   $"refunds={VBTCBridgeRefundState.GetCollection().Count()}; tip={Tip}, B requested at {partB.RequestVfxHeight}";
        }

        private void ResetRememberedPaymentGlobals(long priorVree)
        {
            Globals.VreeActivationHeight = priorVree;
            Globals.ExitPartUnpaidRefundHeight = _priorUnpaidRefund;
            BtcAttestRules.ExitReopenBurialBlocksOverride = null;
            ResetPartRefundGlobals();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitMadePayingByARememberedPayment_RefundsItsPartThatWasNeverPinned(bool fromTheHeight)
        {
            var priorVree = Globals.VreeActivationHeight;
            try
            {
                Globals.ExitPartUnpaidRefundHeight = fromTheHeight ? H1 : long.MaxValue;
                var e = await AnExitMadePayingByARememberedPayment();
                await WellPastTheExitsWindow(e);

                var partB = Part(e.Burn, e.B);
                var record = Record(e.Burn);
                var refund = VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(e.Burn, e.B));
                var state = StateOf(e);
                if (!fromTheHeight)
                {
                    // As before: B's part waits for good, its lock drawn, nothing refunded, the exit open.
                    Assert.True(partB.State == VaultWithdrawalState.Waiting && partB.ExitRefundedAtVfxHeight == 0, state);
                    Assert.True(refund == null, state);
                    Assert.True(400_000 == VBTCBridgeLockState.GetByLockId(e.BLock)!.UnlockedAmountSats, state);
                    Assert.False(record.IsComplete, state);
                    return;
                }

                // B's part is refunded to the burner, its lock given back once, the exit complete.
                Assert.True(partB.State == VaultWithdrawalState.Void && partB.ExitRefundedAtVfxHeight > 0, "B's part was not resolved: " + state);
                Assert.True(refund != null, "no refund recorded for B's part: " + state);
                Assert.Equal($"{e.Burn}#{e.B}", refund!.RefundId);
                Assert.Equal(Burner, refund.BaseBurner);
                Assert.Equal(400_000, refund.AmountSats);
                Assert.Equal(VBTCBridgeRefundState.ExitPartUnpaidReason, refund.Reason);
                Assert.True(0 == VBTCBridgeLockState.GetByLockId(e.BLock)!.UnlockedAmountSats, state);
                Assert.True(record.IsComplete && !record.IsFailedRecord, state);
                Assert.Equal(e.PaidTxid, record.BtcTxHash);

                // Refunded, it is never also paid: B's vault gets a coin that could pay it, and nothing is fixed on it.
                await Deposit(e.BScript, 1_000_000);
                await AdvanceTo(Looks(Tip + 1) + BtcAttestRules.TakeRetryBlocks);
                partB = Part(e.Burn, e.B);
                Assert.Equal(VaultWithdrawalState.Void, partB.State);
                Assert.Empty(partB.Pins);
                Assert.Single(VBTCBridgeRefundState.GetCollection().FindAll());
                Assert.Equal(400_000, VBTCBridgeLockState.GetByLockId(e.BLock)!.RemainingAmountSats); // given back once, not twice
            }
            finally { ResetRememberedPaymentGlobals(priorVree); }
        }

        /// <summary>
        /// As above, B's vault holding two coins that pay B's part only below its share of the holder's minimum payout: B's
        /// part is never pinned, and from the height it is refunded once past the exit's window.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitMadePayingByARememberedPayment_RefundsItsPartHeldBelowItsShareOfTheMinimum(bool fromTheHeight)
        {
            var priorVree = Globals.VreeActivationHeight;
            try
            {
                Globals.ExitMinPayoutHeight = H1;                                          // restored in Dispose
                Globals.ExitPartUnpaidRefundHeight = fromTheHeight ? H1 : long.MaxValue;
                // Each part's share is 398,460: what one coin pays at 10 sat/vB (400,000 less a 1,540-sat fee).
                var e = await AnExitMadePayingByARememberedPayment(minPayoutSats: 796_920);
                Assert.Equal(398_460, Part(e.Burn, e.B).MinPayoutShareSats);
                Assert.Contains("minimum payout", Part(e.Burn, e.B).WaitingReason);
                await WellPastTheExitsWindow(e);

                var partB = Part(e.Burn, e.B);
                var state = StateOf(e);
                Assert.Empty(partB.Pins);                                                  // never fixed on the two coins
                if (!fromTheHeight)
                {
                    Assert.True(partB.State == VaultWithdrawalState.Waiting, state);
                    Assert.Equal(0, VBTCBridgeRefundState.GetCollection().Count());
                    Assert.False(Record(e.Burn).IsComplete, state);
                    return;
                }
                Assert.True(partB.State == VaultWithdrawalState.Void && partB.ExitRefundedAtVfxHeight > 0, state);
                Assert.Equal(400_000, VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(e.Burn, e.B))!.AmountSats);
                Assert.True(0 == VBTCBridgeLockState.GetByLockId(e.BLock)!.UnlockedAmountSats, state);
                Assert.True(Record(e.Burn).IsComplete && !Record(e.Burn).IsFailedRecord, state);
            }
            finally { ResetRememberedPaymentGlobals(priorVree); }
        }

        /// <summary>
        /// The never-pinned part is not refunded inside the exit's window: its vault gets a coin before the window ends, and
        /// the part is pinned and paid like any part fixed again while its exit is paying.
        /// </summary>
        [Fact]
        public async Task AnExitMadePayingByARememberedPayment_PaysItsNeverPinnedPartIfItsVaultCanWithinTheWindow()
        {
            var priorVree = Globals.VreeActivationHeight;
            try
            {
                Globals.ExitPartUnpaidRefundHeight = H1;
                var e = await AnExitMadePayingByARememberedPayment();
                await AdvanceTo(Part(e.Burn, e.B).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS - 2 * BtcAttestRules.TakeRetryBlocks);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(e.Burn, e.B).State);
                Assert.Equal(0, VBTCBridgeRefundState.GetCollection().Count());

                await Deposit(e.BScript, 1_000_000);
                var pinned = Part(e.Burn, e.B);
                Assert.Equal(VaultWithdrawalState.Pinned, pinned.State);
                await SignAndConfirm(pinned.Pins.Single());
                Assert.Equal(VaultWithdrawalState.Settled, Part(e.Burn, e.B).State);
                Assert.True(Record(e.Burn).IsComplete && !Record(e.Burn).IsFailedRecord);
                await WellPastTheExitsWindow(e);
                Assert.Equal(0, VBTCBridgeRefundState.GetCollection().Count());
            }
            finally { ResetRememberedPaymentGlobals(priorVree); }
        }

        /// <summary>
        /// A node that rebuilds its state from the blocks records the same refund for the never-pinned part, and leaves the
        /// part, its lock and the exit as the live node did.
        /// </summary>
        [Fact]
        public async Task ANeverPinnedPartsRefund_IsRebuiltRowForRow_WhenTheStateIsReplayed()
        {
            var priorVree = Globals.VreeActivationHeight;
            try
            {
                Globals.ExitPartUnpaidRefundHeight = H1;
                var e = await AnExitMadePayingByARememberedPayment();
                await WellPastTheExitsWindow(e);
                string Rows() => string.Join("|", VBTCBridgeRefundState.GetCollection().FindAll().OrderBy(r => r.RefundId, StringComparer.Ordinal)
                                     .Select(r => $"{r.RefundId} {r.BaseBurner} {r.AmountSats} {r.Reason} {r.VfxTxHash} {r.VfxHeight}"))
                    + "#" + string.Join("|", new[] { e.A, e.B }.Select(v => Part(e.Burn, v)).Select(p => $"{p.Ref} {p.State} {p.ClosedAtVfxHeight} {p.ExitRefundedAtVfxHeight} {p.Pins.Count} {p.WaitingReason}"))
                    + "#" + string.Join("|", new[] { e.ALock, e.BLock }.Select(l => VBTCBridgeLockState.GetByLockId(l)!).Select(l => $"{l.LockId} {l.UnlockedAmountSats} {l.IsUnlocked}"))
                    + "#" + $"{Record(e.Burn).IsComplete} {Record(e.Burn).BtcTxHash}";
                var live = Rows();
                Assert.Contains($"{e.Burn}#{e.B}", live);

                BlockRollbackUtility.WipeChainDerivedState();
                Assert.Equal(0, VBTCBridgeRefundState.GetCollection().Count());
                SeedAccounts();
                StateWriteContext.Clear();
                Globals.LastBlock = new VerifiedXCore.Models.Block { Height = H1 - 2 };
                foreach (var block in AppliedBlocks.ToList())
                {
                    Assert.True(await StateData.UpdateTreis(block), $"block {block.Height} did not apply on replay");
                    Globals.LastBlock = block;
                }
                Assert.Equal(live, Rows());
            }
            finally { ResetRememberedPaymentGlobals(priorVree); }
        }

        /// <summary>
        /// The validators sign the never-pinned part's refund through the path every recorded refund takes: its id
        /// "{burn}#{vault}", its burner and exactly its satoshis, the burn on Base by that burner and at least that large.
        /// </summary>
        [Fact]
        public async Task ANeverPinnedPartsRefund_IsSignedByTheValidators_ForExactlyItsSatoshis()
        {
            var priorVree = Globals.VreeActivationHeight;
            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            var priorResyncing = Globals.IsResyncing;
            var priorStopTimers = Globals.StopAllTimers;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorBurnEvents = BaseBridgeService.BurnEventsForTests;
            try
            {
                Globals.ExitPartUnpaidRefundHeight = H1;
                var e = await AnExitMadePayingByARememberedPayment();
                await WellPastTheExitsWindow(e);
                var refundId = VBTCBridgeRefundState.PartRefundId(e.Burn, e.B);
                Assert.NotNull(VBTCBridgeRefundState.Get(refundId));
                for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

                var validator = NewKey();
                AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
                const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
                var onBase = new BaseBridgeService.BurnEventInfo { AmountSats = 800_000, Destination = BtcDest, Burner = Burner };
                BaseBridgeService.BurnEventsForTests = (id, vfx) => id == e.Burn && !vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");
                Globals.ValidatorAddress = validator.Address;
                Globals.IsChainSynced = true;
                Globals.IsResyncing = false;
                Globals.StopAllTimers = false;
                BaseBridgeService.ContractAddress = configured;
                (bool Ok, string? Sig, string? Error) Ask(long sats) =>
                    BaseBridgeAttestationService.HandleRefundAttestationRequestAsync(new RefundAttestationRequest
                    {
                        RefundId = refundId, To = Burner, AmountSats = sats,
                        ChainId = Globals.BaseEvmChainId, ContractAddress = configured, MessageVersion = VbtcbTypedData.MessageVersion,
                    }).GetAwaiter().GetResult();

                Assert.Equal("Amount mismatch", Ask(800_000).Error);                         // the part, not the whole burn
                var (ok, sig, error) = Ask(400_000);
                Assert.True(ok, error);
                var digest = VbtcbTypedData.RefundDigest(Burner, 400_000, refundId, Globals.BaseEvmChainId, configured);
                Assert.Equal(ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(validator.Pub), ValidatorEthKeyService.RecoverSigner(digest, sig, personalMessage: false), StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.IsChainSynced = priorSynced;
                Globals.IsResyncing = priorResyncing;
                Globals.StopAllTimers = priorStopTimers;
                BaseBridgeService.ContractAddress = priorContract;
                BaseBridgeService.BurnEventsForTests = priorBurnEvents;
                ResetRememberedPaymentGlobals(priorVree);
            }
        }
    }
}
