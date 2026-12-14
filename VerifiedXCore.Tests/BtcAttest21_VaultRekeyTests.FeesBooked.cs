using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VaultFeesBookedHeight the Bitcoin fees of a vault's sweeps fall on its owner, not on its holders: the owner's
    /// spendable figure keeps them back while the sweep is fixed or still to be fixed, so the owner cannot spend them first
    /// and leave every later payment cut. And an exit part whose transaction paid its own vault has that fee booked and
    /// taken off what it gives back (its lock, its burner's refund), not left on the owner.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private static decimal Btc(long sats) => sats / 100_000_000M;

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASweepsFee_IsKeptBackFromTheOwnersFigure_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.VaultFeesBookedHeight;
            Globals.VaultFeesBookedHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                var (vault, _, _) = await ReKeyedWithCoinsUnderTheOldKey();
                var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
                var fee = sweep.Pins.Last(p => !p.Dead).FeeSats;
                Assert.Equal(fromTheHeight ? fee : 0, BtcWithdrawals.SweepFeesAhead(vault) * (fromTheHeight ? 1 : 0));
                Assert.Equal(0.002M - (fromTheHeight ? Btc(fee) : 0M), await Spendable(vault, Minter));

                // Once the sweep is paid the fee has left the vault and nothing is kept back: the owner's figure is where it was.
                await SignAndConfirm(sweep.Pins.Last(p => !p.Dead));
                Assert.Equal(0, BtcWithdrawals.SweepFeesAhead(vault));
                Assert.Equal(0.002M - Btc(fee), await Spendable(vault, Minter));
            }
            finally { Globals.VaultFeesBookedHeight = prior; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AKeyDueForReplacement_KeepsBackTheFeeOfSweepingItsCoins_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.VaultFeesBookedHeight;
            Globals.VaultFeesBookedHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                var (vault, _, _, _) = await DueWithCeremonies(1);
                var oneCoin = BtcCanonicalWithdrawal.VSize(1) * BtcWithdrawals.SweepFeeRate;
                Assert.Equal(oneCoin, BtcWithdrawals.SweepFeesAhead(vault));
                Assert.Equal(0.002M - (fromTheHeight ? Btc(oneCoin) : 0M), await Spendable(vault, Minter));
                // Block validation judges an owner's transfer by the same figure: the whole 0.002 is refused from the height.
                var holder = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
                var all = SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = 0.002M });
                var (ok, why) = await Verify(all, Tip + 1);
                Assert.True(ok == !fromTheHeight, why);
                // A withdrawal fixed on that coin returns its change to the due key, which a sweep then moves: still kept back.
                var request = await Mine(Request(vault, 0.0005M));
                Assert.Equal(VaultWithdrawalState.Pinned, Row(request, vault).State);
                Assert.Equal(oneCoin, BtcWithdrawals.SweepFeesAhead(vault));

                // A delayed vBTC send judged as the reserve settles it: the rule's height is the block's, not "every height".
                var spendable = await Spendable(vault, Minter);
                Assert.True(VerifiedXCore.Data.StateData.DeferredVbtcTransferStillCovered(vault, Minter.Address, spendable, Tip + 1));   // not less below the height
                Assert.False(VerifiedXCore.Data.StateData.DeferredVbtcTransferStillCovered(vault, Minter.Address, spendable + Btc(1), Tip + 1));
            }
            finally { Globals.VaultFeesBookedHeight = prior; }
        }

        /// <summary>
        /// An owner's debit judged in the mempool is judged at the block it would enter (the tip + 1), as the block itself
        /// judges it. With the owner's figure read at the tip, a debit of the whole figure was admitted the block before the
        /// fee rule started and then refused in the block that carries it, the first block of the rule.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnOwnersDebit_GetsTheSameVerdictInTheMempoolAsInTheBlock_AtTheFeesHeight(bool nextBlockIsTheHeight)
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.V2TransferMultiHeight);
            Globals.V2TransferMultiHeight = 1;
            try
            {
                var (vault, _, _, _) = await DueWithCeremonies(1);
                Globals.VaultFeesBookedHeight = nextBlockIsTheHeight ? Tip + 1 : Tip + 2;
                var holder = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
                var debits = new[]
                {
                    SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                        new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = 0.002M }),
                    SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                        new { Function = VerifiedXCore.Bitcoin.Services.VBTCService.MultiTransferFunction, FromAddress = Minter.Address, ToAddress = holder.Address, TotalAmount = 0.002M,
                            Inputs = new[] { new { SCUID = vault, Amount = 0.002M } } }),
                    Request(vault, 0.002M),
                    SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                        new { Function = VerifiedXCore.Bitcoin.Services.VBTCService.MultiWithdrawalFunction, BTCAddress = BtcDest, TotalAmount = 0.002M, FeeRate = 10, UniqueId = System.Guid.NewGuid().ToString("N"),
                            Inputs = new[] { new { SCUID = vault, Amount = 0.002M } } }),
                    SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                        new { Function = "VBTCBridgeLock()", ContractUID = vault, LockId = System.Guid.NewGuid().ToString("N"), Amount = 0.002M, AmountSats = 200_000L, EvmDestination = "0x" + new string('a', 40) }),
                };
                foreach (var debit in debits)
                {
                    var (inMempool, whyMempool) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(debit);
                    var (inBlock, whyBlock) = await Verify(debit, Tip + 1);
                    Assert.True(inBlock == !nextBlockIsTheHeight, $"{debit.TransactionType} in the block: {whyBlock}");
                    Assert.True(inMempool == inBlock, $"{debit.TransactionType}: mempool {inMempool} ({whyMempool}), block {inBlock} ({whyBlock})");
                    if (!inMempool) Assert.Contains("Insufficient vBTC balance", whyMempool);
                }
            }
            finally { (Globals.VaultFeesBookedHeight, Globals.V2TransferMultiHeight) = prior; }
        }

        /// <summary>
        /// An owner's shield of vBTC into the private pool is judged in the mempool at the block it would enter (the tip + 1),
        /// as the block judges it and as the owner's other debits are. With the owner's spendable figure read at the tip, a
        /// shield of the whole figure was admitted the block before the fee rule started and refused in the block carrying it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnOwnersShield_GetsTheSameVerdictInTheMempoolAsInTheBlock_AtTheFeesHeight(bool nextBlockIsTheHeight)
        {
            var prior = Globals.VaultFeesBookedHeight;
            try
            {
                var (vault, _, _, _) = await DueWithCeremonies(1);
                Globals.VaultFeesBookedHeight = nextBlockIsTheHeight ? Tip + 1 : Tip + 2;
                var shield = VbtcShield(Minter, vault, 0.002M, Tip + 1);

                var (inMempool, whyMempool) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(shield);
                var (inBlock, whyBlock) = await Verify(shield, Tip + 1);
                Assert.True(inBlock == !nextBlockIsTheHeight, $"in the block: {whyBlock}");
                Assert.True(inMempool == inBlock, $"mempool {inMempool} ({whyMempool}), block {inBlock} ({whyBlock})");
                if (!inMempool) Assert.Contains("Insufficient transparent vBTC for shield", whyMempool);
            }
            finally { Globals.VaultFeesBookedHeight = prior; }
        }

        /// <summary>A vBTC shield signed by <paramref name="signer"/> for the block at <paramref name="judgedAt"/> (a private transaction's hash carries its height).</summary>
        private static Transaction VbtcShield(V signer, string vault, decimal amount, long judgedAt)
        {
            var sats = (ulong)(amount * 100_000_000M);
            var blinding = VerifiedXCore.Privacy.PrivacyField.RandomCanonical();
            var commitment = new byte[VerifiedXCore.Privacy.PlonkNative.G1CompressedSize];
            VerifiedXCore.Privacy.PlonkNative.pedersen_commit(sats, blinding, commitment);
            var payload = new VerifiedXCore.Models.Privacy.PrivateTxPayload
            {
                Version = 1, Kind = "shield", Asset = "VBTC:" + vault, VbtcContractUid = vault, VbtcTransparentAmount = amount, TransparentInput = signer.Address,
                Outs = { new VerifiedXCore.Models.Privacy.PrivateShieldedOutput { Index = 0, CommitmentB64 = System.Convert.ToBase64String(commitment), NoteHashB64 = System.Convert.ToBase64String(VerifiedXCore.Privacy.PoseidonV1.NoteHash(sats, blinding)) } },
            };
            var tx = new Transaction
            {
                FromAddress = signer.Address, ToAddress = VerifiedXCore.Privacy.PrivacyConstants.ShieldedPoolAddress, Amount = VerifiedXCore.Services.LedgerIntegrityRules.AsWrittenInABlock(0M), Fee = VerifiedXCore.Services.LedgerIntegrityRules.AsWrittenInABlock(0.00001M), Nonce = 0,
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), TransactionType = TransactionType.VBTC_V2_SHIELD, Data = VerifiedXCore.Privacy.PrivateTxPayloadCodec.SerializeToJson(payload),
            };
            tx.BuildPrivate(judgedAt);
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        /// <summary>
        /// A one-part exit whose transaction paid its own vault. From the height, with its burner known, the part counts as
        /// paid less its fee: what it still owes is refunded to the burner and the exit completes, so the burn is not exited
        /// again in full from locks the fee left short. Below the height the exit fails and its lock comes back in full.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AOnePartExitPaidToItsOwnVault_IsRefundedLessItsFee_NotFailed_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.VaultFeesBookedHeight,
                Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight, Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight);
            (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight) = (H1, H1, H1);
            (Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight, Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight) = (H1, H1, 1, 1);
            Globals.VaultFeesBookedHeight = fromTheHeight ? 1 : long.MaxValue;
            var caster = Signers[0];
            Globals.BootstrapCasterAddresses.Add(caster.Address);
            try
            {
                BtcAttestRules.ExitReopenBurialBlocksOverride = 0; // reset in Dispose
                await Start();
                var x = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(x.Script, 1_000_000);
                var lockId = System.Guid.NewGuid().ToString("N");
                await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                    new { Function = "VBTCBridgeLock()", ContractUID = x.Uid, LockId = lockId, Amount = 0.002M, AmountSats = 200_000L, EvmDestination = "0x" + new string('a', 40) }));
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(x.Uid, stillHere, 2, caster.Address);
                var burn = "0x" + System.Guid.NewGuid().ToString("N") + System.Guid.NewGuid().ToString("N");
                var exit = SignedBy(caster, caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
                {
                    Function = "VBTCBridgeExitToBTC()", ContractUID = x.Uid, LockId = lockId,
                    Amount = 0.002M, AmountSats = 200_000L, TotalAmount = 0.002M, TotalAmountSats = 200_000L,
                    BtcDestination = ceremony.Address, BaseBurnTxHash = burn, BaseBurner = Burner549,
                    Allocations = new System.Collections.Generic.List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = x.Uid, UnlockAmount = 0.002M } },
                });
                exit.Fee = 0; exit.Build(); exit.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(exit.Hash, caster.Key, caster.Pub);
                await Mine(exit);
                var partRef = BtcWithdrawals.ExitRefOf(VBTCBridgeBtcExitState.GetByBurnHash(burn)!, x.Uid);
                var pin = Assert.Single(Part(partRef).Pins);
                await Mine(RekeyTx(x.Uid, ceremony.Proof));                                  // the part's destination is now X's own key
                await SignAndConfirm(pin);

                var record = VBTCBridgeBtcExitState.GetByBurnHash(burn)!;
                var xLock = VBTCBridgeLockState.GetByLockId(lockId)!;
                var refund = VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, x.Uid));
                var state = $"exit complete={record.IsComplete} failed={record.IsFailedRecord} btc={record.BtcTxHash}; lock remaining={xLock.RemainingAmountSats}; refund={refund?.AmountSats}";
                Assert.Equal(VaultWithdrawalState.Void, Part(partRef).State);
                Assert.True(record.IsComplete, state);
                if (!fromTheHeight)
                {
                    Assert.True(record.IsFailedRecord, state);                                  // made again in full elsewhere
                    Assert.True(200_000 == xLock.RemainingAmountSats, state);
                    Assert.True(0 == BtcAttestStore.Total(x.Uid).SettledExitSats, state);
                    return;
                }
                Assert.False(record.IsFailedRecord, state);
                Assert.True(refund != null && refund.AmountSats == 200_000 - pin.FeeSats, state);
                Assert.True(200_000 - pin.FeeSats == xLock.RemainingAmountSats, state);
                Assert.Equal(pin.FeeSats, BtcAttestStore.Total(x.Uid).SettledExitSats);
            }
            finally
            {
                (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.VaultFeesBookedHeight,
                    Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight, Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight) = prior;
                Globals.BootstrapCasterAddresses.Remove(caster.Address);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitPartPaidToItsOwnVault_HasItsFeeBookedAndTakenOffWhatItGivesBack_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.VaultFeesBookedHeight);
            (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight) = (H1, H1, H1);
            Globals.VaultFeesBookedHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                await WithATwoVaultExitToTheNextKey(true, async e =>
                {
                    BtcAttestRules.ExitReopenBurialBlocksOverride = 0; // reset in Dispose
                    await SignAndConfirm(e.YPin);
                    var ownerBefore = await Spendable(e.X, Minter);
                    var keptBackBefore = BtcWithdrawals.SweepFeesAhead(e.X);
                    await SignAndConfirm(e.XPin);                                            // pays X's own new key
                    var fee = e.XPin.FeeSats;
                    Assert.True(fee > 0);
                    var x = Part(e.XRef);
                    Assert.Equal(VaultWithdrawalState.Void, x.State);
                    var refund = VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(e.Burn, e.X))!;
                    var xLock = VBTCBridgeLockState.GetByLockId(e.XLock)!;
                    if (fromTheHeight)
                    {
                        Assert.Equal(fee, x.OwnVaultFeeSats);
                        Assert.Equal(fee, BtcAttestStore.Total(e.X).SettledExitSats);       // booked: the owner does not bear it
                        // Its change went back to X's replaced key and is fixed on a sweep, whose fee is kept back: less that, the
                        // owner's figure is where it was.
                        Assert.Equal(ownerBefore + Btc(keptBackBefore), await Spendable(e.X, Minter) + Btc(BtcWithdrawals.SweepFeesAhead(e.X)));
                        Assert.Equal(200_000 - fee, xLock.RemainingAmountSats);              // the lock comes back less the fee
                        Assert.Equal(200_000 - fee, refund.AmountSats);                      // and so does the burner's refund
                    }
                    else
                    {
                        Assert.Equal(0, BtcAttestStore.Total(e.X).SettledExitSats);
                        Assert.Equal(ownerBefore - Btc(fee), await Spendable(e.X, Minter));  // the owner bore it
                        Assert.Equal(200_000, xLock.RemainingAmountSats);
                        Assert.Equal(200_000, refund.AmountSats);
                    }
                }, burner: Burner549);
            }
            finally { (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.VaultFeesBookedHeight) = prior; }
        }
    }
}
