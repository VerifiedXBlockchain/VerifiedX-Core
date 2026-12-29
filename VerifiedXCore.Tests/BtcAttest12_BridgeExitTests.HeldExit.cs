using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A rewind removes a bridge exit whose Bitcoin payment may be signed. Every node holds it and puts it back, on the same vaults: made
    /// again on another, cancelled or refunded, its burn would be paid a second time once that payment confirms. Through the snapshot
    /// restore, the carry's pass, the mempool, ProcessTxPool, the casters' round and VerifyTX, as the node runs them.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static VfxTx HeldTransaction(SignedRequestCarry.Carried row) => JsonConvert.DeserializeObject<VfxTx>(row.TxJson)!;

        /// <summary>The exits held here, and the rates and cancellations their holders asked for.</summary>
        private static List<SignedRequestCarry.Carried> HeldExits() => SignedRequestCarry.Held().Where(h => HeldTransaction(h).TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC).ToList();
        private static List<SignedRequestCarry.Carried> HeldRates() => SignedRequestCarry.Held().Where(h => HeldTransaction(h).TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL).ToList();

        /// <summary>
        /// Two vaults with a lock each, a burn, and its exit on the second, which no plan made anew would choose; a rewind has removed the
        /// exit once its payment may be signed.
        /// </summary>
        private async Task<(string Vault, string LockId, string Other, string OtherLock, string Burn, VfxTx Exit, VaultPin Signed)> AnExitRemoved(long age = 0, IEnumerable<V>? keyHolders = null)
        {
            var (first, firstLock, burn) = await AHoldersBurn(keyHolders: keyHolders);
            var second = await CreateVault(Tip + 1, keyHolders: keyHolders);
            await Deposit(second.Script, 1_000_000);
            var secondLock = await Lock(second.Uid, 0.004M);
            var exit = HoldersExit(burn, (secondLock, second.Uid, 0.004M));
            VaultPin? signed = null;
            await ARestoreRemoves(async () =>
            {
                if (age > 0) SignedAgo(exit, Caster, age);
                if (age > 0) await Apply(Tip + 1, exit); else await Mine(exit);                     // no block of now takes an old one
                signed = Part(burn, second.Uid).Pins.Single();
            });
            Assert.Null(VBTCBridgeBtcExitState.GetByBurnHash(burn));
            Assert.Equal((VBTCBridgeBtcExitState.NormalizeBurn(burn), second.Uid, signed!.Txid), (HeldExits().Single().ExitBurn, HeldExits().Single().ExitParts.Single().Vault, HeldExits().Single().ExitParts.Single().Payments.Single().Txid));
            return (second.Uid, secondLock, first, firstLock, burn, exit, signed!);
        }

        /// <summary>The exit goes back as it was signed, is fixed on the same coins, and its payment settles it. It is held until then, over a second rewind too.</summary>
        [Fact]
        public async Task AnExitThatMayBeSigned_GoesBackAsItWas_AndIsLetGoOncePaid()
        {
            using var node = new Carrying(this);
            var (vault, lockId, _, _, burn, exit, signed) = await AnExitRemoved();
            await ARestoreRemoves(async () => Assert.Equal(new[] { TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC }, await PutBackAndMined()));
            Assert.Single(HeldExits());
            Assert.Null(VBTCBridgeBtcExitState.GetByBurnHash(burn));

            Assert.Equal(exit.Hash, Assert.Single(await SignedRequestCarry.ResubmitDueAsync()));
            Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());                               // it waits to be mined
            await Mine(Assert.Single(await TransactionData.ProcessTxPool()));
            TransactionData.GetPool().DeleteAll();
            Assert.Equal((exit.Hash, signed.Txid), (Record(burn).ExitTxHash, Part(burn, vault).Pins.Single().Txid));
            Assert.Empty(await PutBackAndMined());
            Assert.False(Assert.Single(HeldExits()).Reported);
            await SignAndConfirm(signed);
            Assert.True(Record(burn).IsComplete);
            Assert.Empty(await PutBackAndMined());
            Assert.Empty(SignedRequestCarry.Held());
            Assert.True(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked);
        }

        /// <summary>
        /// Validators sign once the block that fixed the transaction is deep enough and, where finality is enforced, final. An exit
        /// removed before that was signed by nobody: it is the casters' to make again on any vault.
        /// </summary>
        [Theory]
        [InlineData(9, false, false)]
        [InlineData(10, false, true)]
        [InlineData(10, true, false)]
        public async Task AnExitNobodyCanHaveSigned_IsNotHeld(int deep, bool finalOnlyBelow, bool held)
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks);
            var final = DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);
            try
            {
                using var node = new Carrying(this);
                BtcWithdrawalSigner.SettleBlocksOverride = 10;                                      // the production wait
                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                var at = Tip;
                for (var i = 0; i < deep; i++) await Apply(Tip + 1);
                if (finalOnlyBelow)
                {
                    (Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks) = (1, 1);
                    final.Upsert(new FinalityCheckpointRow { Epoch = at - 1, Hash = "f1", Justified = true, Final = true });
                }
                Assert.Equal(held ? 1 : 0, SignedRequestCarry.Hold(AppliedBlocks.Where(b => b.Height == at)));
                Assert.Equal(held ? 1 : 0, HeldExits().Count);
            }
            finally
            {
                (Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks) = prior;
                BtcWithdrawalSigner.SettleBlocksOverride = 0;
                final.DeleteAll();
            }
        }

        /// <summary>
        /// While the exit is held no node takes its cancellation, or an exit of its burn on another vault, into its mempool or a block of
        /// its own, sent through the wallet or raw. A block that carries one stays valid: only this node knows. Once Bitcoin spends a coin
        /// of the payment elsewhere nothing of that holds any more, and the exit is let go.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhileAnExitIsHeld_NoNodeTakesItsCancellation_OrItsBurnOnAnotherVault(bool cancelled)
        {
            using var node = new Carrying(this);
            var (vault, lockId, other, otherLock, burn, exit, signed) = await AnExitRemoved();
            var tx = cancelled ? Control(burn, BtcWithdrawals.CancelAction) : HoldersExit(burn, (otherLock, other, 0.004M));
            var because = cancelled ? "does not take its cancellation" : "takes the exit only with that part of it as it was";
            Assert.Contains(because, MempoolEvictionUtility.SenderLimitRefusal(tx));
            Assert.Null(MempoolEvictionUtility.SenderLimitRefusal(exit));
            Assert.Null(MempoolEvictionUtility.SenderLimitRefusal(Control(burn, BtcWithdrawals.RateAction, 50)));
            Assert.Null(MempoolEvictionUtility.SenderLimitRefusal(HoldersExit(NewBurn(), (otherLock, other, 0.004M))));
            TransactionData.GetPool().InsertSafe(tx);                                               // there before this node held the exit
            Assert.Empty(await TransactionData.ProcessTxPool());
            TransactionData.GetPool().DeleteAll();
            var (taken, why) = await Verify(tx, Tip + 1);
            Assert.True(taken, why);

            await SpentElsewhere(vault, signed.Inputs);
            Assert.Null(MempoolEvictionUtility.SenderLimitRefusal(tx));
            Assert.Empty(await PutBackAndMined());
            Assert.Empty(HeldExits());
            await Mine(tx);
        }

        /// <summary>A store that cannot be read says neither yes nor no: nothing about the exit is taken until it can be.</summary>
        [Fact]
        public async Task WhatIsHeldCannotBeRead_NothingAboutAnExitIsTaken()
        {
            using var node = new Carrying(this);
            var (vault, lockId, other, otherLock, burn, _, _) = await AnExitRemoved();
            var c = DbContext.DB_vBTC.GetCollection(SignedRequestCarry.CollectionName);
            var row = Assert.Single(c.FindAll().ToList());
            var parts = row["ExitParts"];
            row["ExitParts"] = "torn";
            c.Update(row);
            foreach (var tx in new[] { Control(burn, BtcWithdrawals.CancelAction), HoldersExit(burn, (otherLock, other, 0.004M)) })
                Assert.Contains("cannot read just now", MempoolEvictionUtility.SenderLimitRefusal(tx));
            row["ExitParts"] = parts;
            c.Update(row);
            Assert.Contains("only with that part of it as it was", MempoolEvictionUtility.SenderLimitRefusal(HoldersExit(burn, (otherLock, other, 0.004M))));
        }

        /// <summary>
        /// Two hours after it was signed a block takes the exit no more, and the casters make it again. The one that holds it takes the vault it
        /// was on, whose payment may be signed, not the first in turn; while that vault cannot give it, it waits, and agrees to no refund.
        /// A caster that holds nothing chooses as ever.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task AnExitTooOldForABlock_IsMadeAgainOnItsOwnVault(bool held, bool theVaultCan)
        {
            var prior = Globals.IsBlockCaster;
            var burn = "";
            try
            {
                using var node = new Carrying(this);
                (var vault, var lockId, var other, var otherLock, burn, _, var signed) = await AnExitRemoved(age: 7_200);
                Assert.Empty(await PutBackAndMined());
                Assert.Equal("it is too old for a block", Assert.Single(HeldExits()).LastRefusal);
                if (!held) DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName).DeleteAll();
                if (!theVaultCan) Assert.True(VBTCBridgeLockState.BlacklistLock(lockId, 0, 0, "test"));
                await AsTheHandler(async () =>
                {
                    Globals.IsBlockCaster = true;
                    var record = BtcExitRecord(burn, 400_000, BtcDest);
                    record.BurnerAddress = HolderAddress;
                    HoldVotesForTheRoundNow(record);
                    TrackedBurns[burn] = record;
                    await ExecuteExitTransaction(record);
                    if (!theVaultCan)
                    {
                        Assert.Empty(PooledFor(burn));
                        Assert.True(record.NextAttemptAt > 0);
                        return true;
                    }
                    var made = Assert.Single(PooledFor(burn));
                    Assert.Equal(held ? (lockId, vault) : (otherLock, other), (Assert.Single(AllocationsIn(made)).LockId, AllocationsIn(made)[0].SmartContractUID));
                    await Mine(Assert.Single(await TransactionData.ProcessTxPool()));
                    return true;
                });
                if (!theVaultCan || !held) return;
                await SignAndConfirm(signed);
                Assert.True(Record(burn).IsComplete);
                Assert.Empty(await PutBackAndMined());
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally
            {
                TrackedBurns.TryRemove(burn, out _);
                Globals.IsBlockCaster = prior;
            }
        }

        /// <summary>
        /// The holder cancelled the exit on the new chain, in a block of a node that held nothing: the burn is due to be given back on
        /// Base. A caster that holds the exit agrees to no refund while the signed payment can still confirm, and does once it cannot.
        /// </summary>
        [Fact]
        public async Task ABurnWhoseExitIsHeld_IsNotRefunded_UntilItsPaymentCannotConfirm()
        {
            var prior = Globals.IsBlockCaster;
            var burn = "";
            try
            {
                using var node = new Carrying(this);
                (var vault, _, _, _, burn, _, var signed) = await AnExitRemoved();
                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                await AsTheHandler(async () =>
                {
                    Globals.IsBlockCaster = true;
                    BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == burn && !vfxExit
                        ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = HolderAddress }, "")
                        : (false, null, "No matching burn event emitted by the bridge contract");
                    var record = BtcExitRecord(burn, 400_000, BtcDest);
                    record.BurnerAddress = HolderAddress;
                    TrackedBurns[burn] = record;
                    Assert.Equal(VBTCBridgeRefundState.HolderCancelledReason, RefundReasonFor(record, Tip + 1));
                    await ARoundOf(burn);
                    Assert.Equal("", record.HandlerCasterAddress);
                    HoldVotesForTheRoundNow(record);
                    await ExecuteExitTransaction(record);
                    Assert.Empty(PooledFor(burn));

                    await SpentElsewhere(vault, signed.Inputs);
                    HoldVotesForTheRoundNow(record);
                    await ExecuteExitTransaction(record);
                    Assert.Equal(TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, Assert.Single(PooledFor(burn)).TransactionType);
                    return true;
                });
            }
            finally
            {
                TrackedBurns.TryRemove(burn, out _);
                Globals.IsBlockCaster = prior;
            }
        }

        /// <summary>
        /// A node that held nothing made the exit again on another vault, and the first payment confirms or still may. No validator that
        /// held the exit signs the other vault's part, so the burn is not paid twice, and its operator is told. Once the payment cannot
        /// confirm, the other vault pays.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitMadeAgainOnAnotherVault_IsNotSigned_WhileTheFirstPaymentCanPay(bool confirms)
        {
            using var node = new Carrying(this);
            var (vault, _, other, otherLock, burn, _, signed) = await AnExitRemoved();
            await Mine(HoldersExit(burn, (otherLock, other, 0.004M)));
            var pin = Part(burn, other).Pins.Single();
            Assert.Empty(await PutBackAndMined());
            Assert.True(Assert.Single(HeldExits()).Reported);
            void NotSigned()
            {
                var (may, why) = BtcWithdrawals.MaySignExit(Record(burn), other, pin.Txid);
                Assert.False(may);
                Assert.Contains(signed.Txid, why);
            }
            NotSigned();
            if (confirms)
            {
                await SignAndConfirm(signed);
                NotSigned();
                await AdvanceTo(Tip + 400);
                NotSigned();
                Assert.Single(HeldExits());
                return;
            }
            await SpentElsewhere(vault, signed.Inputs);
            var (mayNow, still) = BtcWithdrawals.MaySignExit(Record(burn), other, pin.Txid);
            Assert.True(mayNow, still);
            Assert.Empty(await PutBackAndMined());
            Assert.Empty(HeldExits());
            await SignAndConfirm(pin);
            Assert.True(Record(burn).IsComplete);
        }

        /// <summary>
        /// An exit on two vaults: the payment of one part cannot confirm any more, that of the other can. It is held for that one, whose
        /// vault gives the same again; a chain that has it on both signs both, one that left out the second signs none.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitOnTwoVaults_IsHeldWhileOneOfItsPaymentsCanConfirm(bool onBoth)
        {
            using var node = new Carrying(this);
            var (vault, second, burn, exit) = await AHoldersBurnOnTwoVaults(0.004M);
            var third = await CreateVault(Tip + 1);
            await Deposit(third.Script, 1_000_000);
            var thirdLock = await Lock(third.Uid, 0.004M);
            var firstLock = AllocationsIn(exit).Single(a => a.SmartContractUID == vault).LockId;
            VaultPin? one = null, two = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                (one, two) = (Part(burn, vault).Pins.Single(), Part(burn, second.Uid).Pins.Single());
            });
            await SpentElsewhere(vault, one!.Inputs);
            Assert.Equal((second.Uid, 400_000L), Assert.Single(SignedRequestCarry.ExitPartsToKeep(burn)!.Select(p => (p.Key, p.Value))));
            var elsewhere = HoldersExit(burn, (firstLock, vault, 0.004M), (thirdLock, third.Uid, 0.004M));
            Assert.Contains("only with that part of it as it was", MempoolEvictionUtility.SenderLimitRefusal(elsewhere));
            if (onBoth) Assert.Equal(new[] { TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC }, await PutBackAndMined());
            else await Mine(elsewhere);
            foreach (var part in onBoth ? new[] { vault, second.Uid } : new[] { vault, third.Uid })
            {
                var (may, why) = BtcWithdrawals.MaySignExit(Record(burn), part, Part(burn, part).Pins.Single().Txid);
                Assert.True(may == onBoth, why);
            }
            if (!onBoth) return;
            await SignAndConfirm(two!);
            Assert.Single(HeldExits());
            await SignAndConfirm(Part(burn, vault).Pins.Single());
            Assert.True(Record(burn).IsComplete);
            Assert.Empty(await PutBackAndMined());
            Assert.Empty(HeldExits());
        }
    }
}
