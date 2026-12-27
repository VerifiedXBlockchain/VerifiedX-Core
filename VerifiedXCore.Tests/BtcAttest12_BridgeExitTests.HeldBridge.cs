using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What Base already rests on when a rewind removes it here: a bridge lock whose vBTC.b was minted, a refund whose burn was
    /// given back, and the seats' attestation that a cancellation and a refund are judged by. Every node holds them and puts
    /// them back, and until a refund is back no caster pays its burn as well.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>One pass of what a validator holds; what it puts back is mined, one block each.</summary>
        private async Task<TransactionType[]> PutBackAndMined()
        {
            var types = new List<TransactionType>();
            foreach (var hash in await SignedRequestCarry.ResubmitDueAsync())
            {
                var tx = TransactionData.GetPool().FindOne(x => x.Hash == hash)!;
                await Mine(tx);
                TransactionData.GetPool().DeleteManySafe(x => x.Hash == hash);                      // as applying its block does
                types.Add(tx.TransactionType);
            }
            return types.ToArray();
        }

        /// <summary>Blocks until the validators sign on Base for what this branch carries, and the time they take.</summary>
        private async Task DeepEnoughForBase()
        {
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);
            foreach (var block in AppliedBlocks) block.Timestamp -= BaseBridgeAttestationService.MintAttestationDepth * Globals.BlockTime / 1000;
        }

        /// <summary>What the new chain has put back is as deep now as what the rewind removed was: the blocks are stored, and old enough.</summary>
        private static void AsDeepAgain()
        {
            foreach (var block in AppliedBlocks)
            {
                block.Timestamp -= BaseBridgeAttestationService.MintAttestationDepth * Globals.BlockTime / 1000;
                BlockchainData.GetBlocks().InsertSafe(block);
            }
            AppliedBlocks.Clear();
        }

        /// <summary>A transaction of <paramref name="signer"/>'s as it was signed <paramref name="age"/> seconds ago.</summary>
        private static void SignedAgo(VfxTx tx, V signer, long age)
        {
            tx.Timestamp -= age;
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
        }

        private static void AWalletOf(V owner) =>
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = "0" + owner.Key.secret.ToString("x"), Balance = 100M });

        /// <summary>
        /// The lock's vBTC.b is minted on Base, and a rewind gives its owner the vBTC here again. Put back, the lock takes it
        /// once more, under the same id: Base mints an id once. Left off, the same Bitcoin counts twice.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ALock_ThatARewindRemoves_IsPutBack_AndItsVbtcIsNotFreeHereAsWell(bool putBack)
        {
            using var node = new Carrying(this);
            await Start();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = "";
            await ARestoreRemoves(async () =>
            {
                lockId = await Lock(vault.Uid, 0.004M);
                await DeepEnoughForBase();
                Assert.False(BaseBridgeAttestationService.InsideReorgWindow(VBTCBridgeLockState.GetByLockId(lockId)!));
            });
            Assert.Null(VBTCBridgeLockState.GetByLockId(lockId));
            Assert.Equal(0.01M, await Spendable(vault.Uid, Minter));
            if (putBack)
            {
                Assert.Equal(new[] { TransactionType.VBTC_V2_BRIDGE_LOCK }, await PutBackAndMined());
                Assert.Equal((Minter.Address, 400_000L), (VBTCBridgeLockState.GetByLockId(lockId)!.OwnerAddress, VBTCBridgeLockState.GetByLockId(lockId)!.AmountSats));
                AsDeepAgain();
                Assert.Empty(await PutBackAndMined());
                Assert.Empty(SignedRequestCarry.Held());
            }
            var (taken, _) = await Verify(Transfer(vault.Uid, 0.01M), Tip + 1);
            Assert.Equal(!putBack, taken);
        }

        /// <summary>
        /// Two hours after it was signed a block takes the lock no more. Its owner's wallet makes it again under the same id, on a node
        /// that validates and on one that does not; without that wallet the operator is told, and it stays held.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task ALockTooOldForABlock_IsMadeAgainByItsOwnersWallet(bool wallet, bool validates)
        {
            using var node = new Carrying(this);
            await Start();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            if (wallet) AWalletOf(Minter);
            var lockId = "";
            await ARestoreRemoves(async () =>
            {
                lockId = await Lock(vault.Uid, 0.004M);
                SignedAgo(Assert.Single(AppliedBlocks.Last().Transactions), Minter, 7_200);
                await DeepEnoughForBase();
            });
            if (validates) await SignedRequestCarry.ResubmitDueAsync(); else await SignedRequestCarry.OwnPassAsync();
            if (!wallet)
            {
                Assert.True(Assert.Single(SignedRequestCarry.Held()).Reported);
                Assert.Empty(TransactionData.GetPool().FindAll());
                return;
            }
            var made = Assert.Single(await TransactionData.ProcessTxPool());
            await Mine(made);
            TransactionData.GetPool().DeleteAll();
            Assert.Equal(made.Hash, VBTCBridgeLockState.GetByLockId(lockId)!.LockTxHash);
            AsDeepAgain();
            await SignedRequestCarry.OwnPassAsync();
            Assert.Empty(SignedRequestCarry.Held());
        }

        /// <summary>
        /// The lock is back, one block deep, when another rewind takes that block as well. A block so young is not held for Base,
        /// so the lock is still held from the first rewind: it is let go only once a rewind would hold it again.
        /// </summary>
        [Fact]
        public async Task ALockPutBack_IsHeldUntilItIsDeepAgain_SoASecondRewindDoesNotLoseIt()
        {
            using var node = new Carrying(this);
            await Start();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = "";
            await ARestoreRemoves(async () =>
            {
                lockId = await Lock(vault.Uid, 0.004M);
                await DeepEnoughForBase();
            });
            await ARestoreRemoves(async () =>
            {
                Assert.Single(await PutBackAndMined());
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
                Assert.Empty(await PutBackAndMined());                                              // it stands: nothing is sent
                Assert.Single(SignedRequestCarry.Held());
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == block.Height);
            });
            Assert.Null(VBTCBridgeLockState.GetByLockId(lockId));
            Assert.Single(await PutBackAndMined());
            Assert.NotNull(VBTCBridgeLockState.GetByLockId(lockId));
        }

        /// <summary>
        /// The validators signed for a lock by its depth alone, and then finality came into force: that the lock's block is not final
        /// yet does not say that nobody signed.
        /// </summary>
        [Fact]
        public async Task ALockSignedForBeforeFinalityIsEnforced_IsHeldAfterIt()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks);
            var final = DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);
            try
            {
                using var node = new Carrying(this);
                await Start();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                var height = Tip;
                await DeepEnoughForBase();
                (Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks) = (Tip + 2, 1);
                final.Upsert(new FinalityCheckpointRow { Epoch = height - 1, Hash = "f1", Justified = true, Final = true });
                Assert.False(BaseBridgeAttestationService.InsideReorgWindow(VBTCBridgeLockState.GetByLockId(lockId)!));
                await Apply(Tip + 1);
                Assert.NotNull(Finality.BitcoinActRefusal(height));
                Assert.Equal(1, SignedRequestCarry.Hold(AppliedBlocks.Where(b => b.Height == height)));
            }
            finally
            {
                (Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks) = prior;
                final.DeleteAll();
            }
        }

        /// <summary>
        /// The owner gave the vBTC to another on the new chain. Vbtc that comes to it later is locked by its wallet for the old lock
        /// within days of the rewind, and after that only when Base has minted for that lock.
        /// </summary>
        [Theory]
        [InlineData(1, null, true)]
        [InlineData(60, null, false)]
        [InlineData(60, false, false)]
        [InlineData(60, true, true)]
        public async Task AnOldLock_IsMadeAgainOnlyWhereBaseHasMintedForIt(int days, bool? minted, bool made)
        {
            var prior = UserBridgeMintService.LockMintedOnBaseForTests;
            try
            {
                using var node = new Carrying(this);
                await Start();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                AWalletOf(Minter);
                var lockId = "";
                await ARestoreRemoves(async () =>
                {
                    lockId = await Lock(vault.Uid, 0.004M);
                    SignedAgo(Assert.Single(AppliedBlocks.Last().Transactions), Minter, 7_200);
                    await DeepEnoughForBase();
                });
                await Mine(Transfer(vault.Uid, 0.01M));
                await SignedRequestCarry.OwnPassAsync();
                Assert.Empty(TransactionData.GetPool().FindAll());                                  // nothing to lock
                await Mine(Transfer(vault.Uid, 0.005M, from: _holder, to: Minter));
                var rows = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
                var row = Assert.Single(rows.FindAll().ToList());
                row.HeldAt -= days * 86_400L;
                rows.Update(row);
                UserBridgeMintService.LockMintedOnBaseForTests = id => Task.FromResult(id == lockId ? minted : null);
                await SignedRequestCarry.OwnPassAsync();
                Assert.Equal(made ? 1 : 0, TransactionData.GetPool().Count(t => t.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK));
            }
            finally { UserBridgeMintService.LockMintedOnBaseForTests = prior; }
        }

        /// <summary>Where finality is enforced validators sign on Base only for a final block: a lock or a refund in one that is not is not held.</summary>
        [Fact]
        public async Task ALock_IsNotHeldFromABlockThatIsNotFinal_WhereFinalityIsEnforced()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks);
            var final = DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);
            try
            {
                using var node = new Carrying(this);
                await Start();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                await Lock(vault.Uid, 0.004M);
                var height = Tip;
                await DeepEnoughForBase();
                (Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks) = (1, 1);
                final.Upsert(new FinalityCheckpointRow { Epoch = height - 1, Hash = "f1", Justified = true, Final = true });
                Assert.Equal(0, SignedRequestCarry.Hold(AppliedBlocks.Where(b => b.Height == height)));
                final.Upsert(new FinalityCheckpointRow { Epoch = height, Hash = "f2", Justified = true, Final = true });
                Assert.Equal(1, SignedRequestCarry.Hold(AppliedBlocks.Where(b => b.Height == height)));
            }
            finally
            {
                (Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks) = prior;
                final.DeleteAll();
            }
        }

        /// <summary>
        /// A lock of the last minutes was signed for by nobody: it is its owner's to send again. One whose id another lock has taken
        /// on the new chain does not stand by it: it stays held, and the operator is told at once.
        /// </summary>
        [Fact]
        public async Task ALock_IsHeldOnceBaseMayRestOnIt_AndNoOtherLockUnderItsIdStandsForIt()
        {
            using var node = new Carrying(this);
            await Start();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            await ARestoreRemoves(async () =>
            {
                await Lock(vault.Uid, 0.004M);
                for (var i = 0; i < 5; i++) await Apply(Tip + 1);
            });
            Assert.Empty(SignedRequestCarry.Held());

            var lockId = "";
            await ARestoreRemoves(async () =>
            {
                lockId = await Lock(vault.Uid, 0.004M);
                await DeepEnoughForBase();
            });
            await Lock(vault.Uid, 0.001M, id: lockId);
            Assert.Empty(await PutBackAndMined());
            Assert.True(Assert.Single(SignedRequestCarry.Held()).Reported);
        }

        /// <summary>The seats of <see cref="SeatsInForce"/> as a state built with them has them: a restore keeps it.</summary>
        private SeatsInForce SeatsOfTheState()
        {
            var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(new ValidatorSeatRow { Address = "#seeded", EnteredAtHeight = Globals.SeatPopulationHeight });
            return seats;
        }

        /// <summary>A burn to the deposit address of the only vault that holds locks: refunded for want of a plan, and the refund removed by a rewind.</summary>
        private async Task<(string Burn, string Destination, VfxTx Refund)> ARefundRemoved(string? burner = null)
        {
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Globals.BridgeUnpayableBurnRefundHeight = Globals.BridgeBurnOutcomeHeight = Tip + 1;
            Globals.NoPlanRefundWaitBlocks = 3;
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            await Mine(Attested(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = vault.Address, Burner = burner ?? SeatBurner }, Signers.Take(3)));
            for (var i = 0; i < 3; i++) await Apply(Tip + 1);
            var refund = RefundNaming(burn, 400_000, VBTCBridgeRefundState.NoExitPlanReason, vault.Address, burner: burner);
            await ARestoreRemoves(async () =>
            {
                await Mine(refund);
                Assert.True(VBTCBridgeRefundState.IsBurnRefunded(burn));
                await DeepEnoughForBase();
            });
            Assert.False(VBTCBridgeRefundState.IsBurnRefunded(burn));
            return (burn, vault.Address, refund);
        }

        /// <summary>Another vault's lock, which can pay the burn, and the exit that draws on it.</summary>
        private async Task<VfxTx> AnExitThatNowHasAPlan(string burn, string destination)
        {
            var other = await CreateVault(Tip + 1);
            await Deposit(other.Script, 1_000_000);
            var lockId = await Lock(other.Uid, 0.004M);
            var data = Newtonsoft.Json.Linq.JObject.Parse(Exit(burn, destination, (lockId, other.Uid, 0.004M)).Data);
            data["BaseBurner"] = SeatBurner;
            return SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true);
        }

        /// <summary>
        /// The burn was given back on Base for want of a plan, and a rewind removes the refund. On the new chain a lock comes that can
        /// pay it. Put back before, the refund keeps the exit out; left off, the exit is taken and paid as well.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARefund_ThatARewindRemoves_IsPutBack_AndItsBurnIsNotPaidAsWell(bool putBack)
        {
            var prior = (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight);
            try
            {
                using var node = new Carrying(this);
                await Start();
                using var seats = SeatsOfTheState();
                var (burn, destination, _) = await ARefundRemoved();
                if (putBack)
                {
                    Assert.Equal(new[] { TransactionType.VBTC_V2_BRIDGE_BURN_REFUND }, await PutBackAndMined());
                    Assert.True(VBTCBridgeRefundState.IsBurnRefunded(burn));
                    Assert.Empty(await PutBackAndMined());
                    Assert.Single(SignedRequestCarry.Held());                                      // one block deep: a second rewind would not hold it
                    AsDeepAgain();
                    Assert.Empty(await PutBackAndMined());
                    Assert.Empty(SignedRequestCarry.Held());
                }
                var (taken, why) = await Verify(await AnExitThatNowHasAPlan(burn, destination), Tip + 1);
                Assert.True(taken == !putBack, why);
            }
            finally { (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight) = prior; }
        }

        private static Task ARoundOf(string burn) =>
            (Task)typeof(BurnExitConsensusService).GetMethod("RunConsensusRound", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { burn })!;

        /// <summary>
        /// The lock that can pay the burn is there before the refund, whose reason holds no more. The refund was final, so no caster
        /// follows the burn: the one that holds the refund takes it up, and proposes, votes for and sends no payout. Once no plan can
        /// pay it again, it proposes the refund. A caster that holds nothing goes on with the exit.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARefundWhoseReasonHoldsNoMore_KeepsTheCastersFromPayingItsBurn(bool held)
        {
            var prior = (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight, Globals.IsBlockCaster);
            var burn = "";
            try
            {
                using var node = new Carrying(this);
                await Start();
                using var seats = SeatsOfTheState();
                (burn, var destination, _) = await ARefundRemoved();
                var destinationsVault = Assert.Single(VBTCBridgeLockState.GetAvailableLocksFIFO()).SmartContractUID;
                await AnExitThatNowHasAPlan(burn, destination);
                await AsTheHandler(async () =>
                {
                    Globals.IsBlockCaster = true;
                    BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == burn && !vfxExit
                        ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = destination, Burner = SeatBurner }, "")
                        : (false, null, "No matching burn event emitted by the bridge contract");
                    Assert.Empty(await PutBackAndMined());
                    Assert.Contains("can pay", Assert.Single(SignedRequestCarry.Held()).LastRefusal);
                    var record = TrackedBurns[burn];
                    Assert.Null(RefundReasonFor(record, Tip + 1));
                    if (!held) DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName).DeleteAll();

                    await ARoundOf(burn);
                    Assert.Equal(held ? "" : Caster.Address, record.HandlerCasterAddress);
                    Assert.Equal((BurnExitStatus.Pending, 1), (record.Status, record.FailedRounds));    // alone it reaches no agreement
                    HoldVotesForTheRoundNow(record);
                    await ExecuteExitTransaction(record);
                    Assert.Equal(held, record.SentPlan == null);
                    if (!held) return true;
                    Assert.False(SignedRequestCarry.HoldsGivenBack(NewBurn()));

                    // The lock is drawn on elsewhere: no plan pays the burn, and the round is for its refund.
                    Assert.True(VBTCBridgeLockState.BlacklistLock(Assert.Single(VBTCBridgeLockState.GetAvailableLocksFIFO(), l => l.SmartContractUID != destinationsVault).LockId, 0, 0, "test"));
                    Assert.Equal(VBTCBridgeRefundState.NoExitPlanReason, RefundReasonFor(record, Tip + 1));
                    await ARoundOf(burn);
                    Assert.Equal((Caster.Address, 3), (record.HandlerCasterAddress, record.FailedRounds));
                    Assert.Equal(new[] { TransactionType.VBTC_V2_BRIDGE_BURN_REFUND }, await PutBackAndMined());
                    Assert.True(VBTCBridgeRefundState.IsBurnRefunded(burn));
                    return true;
                });
            }
            finally
            {
                TrackedBurns.TryRemove(burn, out _);
                (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight, Globals.IsBlockCaster) = prior;
            }
        }

        /// <summary>
        /// The round starts while the refund is due. During the wait for the proposals a lock comes that can pay the burn: the vote the
        /// caster would sign now is for the payout, and it signs none.
        /// </summary>
        [Fact]
        public async Task ACasterThatHoldsARefund_SignsNoVoteForAPayout_ThatComesDueDuringItsRound()
        {
            var prior = (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight, Globals.IsBlockCaster);
            var burn = "";
            try
            {
                using var node = new Carrying(this);
                await Start();
                using var seats = SeatsOfTheState();
                (burn, var destination, var refund) = await ARefundRemoved();
                await AsTheHandler(async () =>
                {
                    Globals.IsBlockCaster = true;
                    BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == burn && !vfxExit
                        ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = destination, Burner = SeatBurner }, "")
                        : (false, null, "No matching burn event emitted by the bridge contract");
                    await TakeUpAgain(BridgeBurnRefundRules.Read(refund, Tip).Refund!);
                    var record = TrackedBurns[burn];
                    Assert.Equal(VBTCBridgeRefundState.NoExitPlanReason, RefundReasonFor(record, Tip + 1));
                    var round = ARoundOf(burn);
                    await Task.Delay(2_000);
                    await AnExitThatNowHasAPlan(burn, destination);
                    Assert.Null(RefundReasonFor(record, Tip + 1));
                    await round;
                    var votes = (System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentDictionary<string, BurnExitConsensusService.BurnExitConfirmation>>)
                        typeof(BurnExitConsensusService).GetField("_confirmations", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
                    Assert.False(votes.TryGetValue(burn, out var given) && given.ContainsKey(Caster.Address));
                    var again = new System.Collections.Concurrent.ConcurrentDictionary<string, BurnExitConsensusService.BurnExitConfirmation>();
                    await (Task)typeof(BurnExitConsensusService).GetMethod("NoteStillQueued", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { record, again })!;
                    Assert.Empty(again);                                                            // nor while it waits for its turn
                    Assert.Equal((BurnExitStatus.Pending, 1), (record.Status, record.FailedRounds));
                    return true;
                });
            }
            finally
            {
                TrackedBurns.TryRemove(burn, out _);
                (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight, Globals.IsBlockCaster) = prior;
            }
        }

        /// <summary>
        /// The exit waited for coins when its holder cancelled it, and the burn was given back. The rewind goes back to the waiting exit,
        /// and coins come before the cancellation is back: the exit is fixed on them, and the cancellation and the refund go in no
        /// more. A validator that holds the refund gives no share for its payment; for a held cancellation alone it does, as nothing
        /// was given back then.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitWhoseRefundIsHeld_IsNotSigned(bool refunded)
        {
            var prior = (Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride, Globals.BridgeUnpayableBurnRefundHeight);
            try
            {
                using var node = new Carrying(this);
                var (vault, lockId, burn) = await AHoldersBurn();
                Globals.ExitCancelBeforePinHeight = Tip + 1;
                await Mine(Request(vault, 0.001M));                                                 // holds the vault's only coin
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                await ARestoreRemoves(async () =>
                {
                    await Mine(Control(burn, BtcWithdrawals.CancelAction));
                    if (refunded) await Mine(Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason));
                    await DeepEnoughForBase();
                });
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);
                await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 500_000);
                Assert.Empty(await PutBackAndMined());
                await AdvanceTo(Tip + BtcWithdrawalSigner.SettleBlocks);
                var (may, why) = BtcWithdrawals.MaySignExit(Record(burn), vault, Part(burn, vault).Pins.Single().Txid);
                Assert.True(may == !refunded, why);
                if (!refunded) return;
                Assert.Contains("removed the refund", why);
                Assert.Contains("removed the refund", FrostSigningAuthorization.ExitNotSettled(Record(burn)));      // a vault the chain does not watch
                Assert.True(SignedRequestCarry.Held().Single(h => h.TxJson.Contains(BridgeBurnRefundRules.Function)).Reported);
            }
            finally { (Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride, Globals.BridgeUnpayableBurnRefundHeight) = prior; }
        }

        /// <summary>
        /// A refund whose reason holds no more waits, and its burn is not paid meanwhile. It does not wait for good: its holder cancels the
        /// exit, which makes the refund due again, and the burn is refunded under the same id, which Base refunds once.
        /// </summary>
        [Fact]
        public async Task ABurnWhoseRefundWaits_IsRefundedOnceItsHolderCancelsItsExit()
        {
            var prior = (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight, Globals.IsBlockCaster);
            var burn = "";
            try
            {
                using var node = new Carrying(this);
                await Start();
                using var seats = SeatsOfTheState();
                Globals.ExitHolderControlHeight = Tip + 1;
                (burn, var destination, _) = await ARefundRemoved(HolderAddress);
                await AnExitThatNowHasAPlan(burn, destination);
                Assert.Empty(await PutBackAndMined());
                var record = new ProcessedBurnRecord { BaseBurnTxHash = burn, ExitType = BurnExitType.BtcExit, Amount = 0.004M, BtcDestination = destination, BurnerAddress = HolderAddress };
                Assert.Null(RefundReasonFor(record, Tip + 1));
                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                Assert.Equal(VBTCBridgeRefundState.HolderCancelledReason, RefundReasonFor(record, Tip + 1));
                await Mine(Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason));
                Assert.True(VBTCBridgeRefundState.IsBurnRefunded(burn));
            }
            finally { (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight, Globals.IsBlockCaster) = prior; }
        }

        /// <summary>
        /// The holder cancelled its exit and the burn was given back on Base for that. A rewind removes the seats' attestation, the
        /// cancellation and the refund. Each is judged by the one before it, so they go back in that order; without the attestation
        /// neither of the others can.
        /// </summary>
        [Fact]
        public async Task AnAttestation_ThatARewindRemoves_IsPutBack_AndTheCancellationAndTheRefundAfterIt()
        {
            var prior = (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight);
            try
            {
                using var node = new Carrying(this);
                var (vault, lockId, _) = await AHoldersBurn();
                using var seats = SeatsOfTheState();
                Globals.BridgeBurnOutcomeHeight = Tip + 1;
                var burn = NewBurn();
                await ARestoreRemoves(async () =>
                {
                    await Mine(Attested(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = HolderAddress }, Signers.Take(3)));
                    await Mine(Control(burn, BtcWithdrawals.CancelAction));
                    await Mine(Refund(burn, 400_000, burner: HolderAddress, reason: VBTCBridgeRefundState.HolderCancelledReason));
                    await DeepEnoughForBase();
                });
                Assert.Null(BurnAttestations.Row(burn, BurnAttestations.BtcExit));
                Assert.False((await Verify(Control(burn, BtcWithdrawals.CancelAction), Tip + 1)).Ok);

                Assert.Equal(new[] { TransactionType.VBTC_V2_BURN_ATTESTATION }, await PutBackAndMined());
                Assert.Equal(new[] { TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL }, await PutBackAndMined());
                Assert.Equal(new[] { TransactionType.VBTC_V2_BRIDGE_BURN_REFUND }, await PutBackAndMined());
                Assert.True(VBTCBridgeRefundState.IsBurnRefunded(burn));
                AsDeepAgain();
                Assert.Empty(await PutBackAndMined());
                Assert.Empty(SignedRequestCarry.Held());
                Assert.False((await Verify(HoldersExit(burn, (lockId, vault, 0.004M)), Tip + 1)).Ok);
            }
            finally { (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight) = prior; }
        }

        /// <summary>Other seats are in force by the time it could go back: no block takes the held attestation any more, and it is let go.</summary>
        [Fact]
        public async Task AnAttestationOfEarlierSeats_IsHeldNoLonger()
        {
            using var node = new Carrying(this);
            await Start();
            using var seats = SeatsOfTheState();
            await ARestoreRemoves(() => Mine(Attested(new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, Signers.Take(3))));
            Assert.Single(SignedRequestCarry.Held());
            Globals.SeatChangePointBlocks = Tip - 1;
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow { ChangePointHeight = Tip, Members = Signers.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = Signers.Count });
            Assert.Empty(await PutBackAndMined());
            Assert.Empty(SignedRequestCarry.Held());
        }
    }
}
