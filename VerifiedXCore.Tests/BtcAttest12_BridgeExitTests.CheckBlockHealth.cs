using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block whose start counts each vault key's holders (BtcVaultKeys.IsHealthCheckBlock) stores the new count before its
    /// transactions are applied, while block validation and the casters' plans read the count stored by the check before.
    /// From Globals.CheckBlockHealthHeight they judge such a block on its own count (BtcVaultKeys.HealthyHoldersAt): a pool
    /// unlock, an exit, a bridge lock and a withdrawal request on a key that falls below its signers in that block are refused
    /// there, and the plans leave the vault out. In any other block, and below the height, the stored count decides as before.
    /// Driven through VerifyTX at a block's height, the plans at the next block, and UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>
        /// Two vaults with a lock each, the weak one first in the queue. The weak vault's key is held by four validators that
        /// are not casters, the sound one's by the four casters; the check at block 200 counts them all. Before block 300, a check block, enough of them leave the
        /// registry that its key cannot sign (or, <paramref name="byBondExit"/>, the bonds start at block 250 and enough of them
        /// send their bond's exit at block 260), and the tip is at 299. The bridge-allocation rule is live; the new rule is unset.
        /// </summary>
        private async Task<((string Uid, string Address, NBitcoin.Script Script) Weak, (string Uid, string Address, NBitcoin.Script Script) Sound,
            string WeakLock, string SoundLock, int Threshold)> AKeyThatFallsBelowItsSignersAtBlock300(bool byBondExit = false, bool secondLocks = false)
        {
            await Start();
            SeatTheCommittee();
            Globals.BridgeBurnBindingHeight = 1;
            Globals.BridgeAllocationsSignableHeight = 1;
            Globals.CheckBlockHealthHeight = long.MaxValue;
            var holders = Enumerable.Range(0, 4).Select(_ => NewKey()).ToList();
            var at = 40L;
            foreach (var v in holders)
            {
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });   // the validator balance
                BlockchainData.GetBlocks().InsertSafe(new Block
                {
                    Height = at, Hash = $"h{at}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx>
                    {
                        new VfxTx
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "r" + at,
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.1", FrostPublicKey = v.Pub, IsS3C = false }),
                        },
                    },
                });
                at++;
            }
            var weak = await CreateVault(Tip + 1, keyHolders: holders);
            var sound = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(weak.Script, 1_000_000);
            await Deposit(sound.Script, 1_000_000);
            var weakLock = await Lock(weak.Uid, 0.005M);
            var soundLock = await Lock(sound.Uid, 0.005M);
            if (secondLocks)
            {
                _secondWeakLock = await Lock(weak.Uid, 0.002M);
                _secondSoundLock = await Lock(sound.Uid, 0.002M);
                InQueueOrder(weakLock, soundLock, _secondWeakLock, _secondSoundLock);
            }
            else
                InQueueOrder(weakLock, soundLock);
            var key = BtcAttestStore.ScriptRowForVault(weak.Uid)!;
            var threshold = BtcVaultKeys.MinSigners(key);
            Assert.InRange(threshold, 1, 4);

            await Apply(200);
            Assert.Equal(4, BtcAttestStore.ScriptRowForVault(weak.Uid)!.HealthyHolders);   // all count at the check before
            Assert.Equal(4, BtcAttestStore.ScriptRowForVault(sound.Uid)!.HealthyHolders);

            var leaving = holders.Take(4 - threshold + 1).ToList();                         // one more than the key can spare
            if (byBondExit)
            {
                Globals.ValidatorBondHeight = 250;
                await Apply(250);                                                           // every active validator is bonded here
                await Apply(260);
                foreach (var v in leaving)
                {
                    var bond = ValidatorBond.Row(v.Address)!;                               // as the bond exit mined at 260 left it
                    bond.ExitHeight = 260;
                    DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(bond);
                }
            }
            else
                BlockchainData.GetBlocks().InsertSafe(new Block
                {
                    Height = 250, Hash = $"h250-{Guid.NewGuid():N}",
                    Transactions = leaving.Select((v, i) => new VfxTx
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, FromAddress = v.Address, ToAddress = v.Address, Hash = "x" + i,
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address }),
                    }).ToList(),
                });
            await Apply(299);
            Assert.True(BtcVaultKeys.IsHealthCheckBlock(300));
            Assert.Null(BtcVaultKeys.CannotSignRefusal(weak.Uid));                          // the stored count: still signs
            Assert.Equal(threshold - 1, BtcVaultKeys.HealthyHoldersAt(key, 300));            // block 300's own count: cannot
            return (weak, sound, weakLock, soundLock, threshold);
        }

        private readonly long _priorBondHeight = Globals.ValidatorBondHeight;
        private string _secondWeakLock = "", _secondSoundLock = "";

        private void RestoreCheckBlockGates(long binding, long signable, long checkBlock)
        {
            Globals.ValidatorBondHeight = _priorBondHeight;
            Globals.BridgeBurnBindingHeight = binding;
            Globals.BridgeAllocationsSignableHeight = signable;
            Globals.CheckBlockHealthHeight = checkBlock;
            StateData.BlockStartStepForTests = null;
        }

        [Fact]
        public async Task AtACheckBlock_APoolUnlockOnAKeyThatFallsBelowItsSignersThere_IsRefusedFromTheHeight_AndAcceptedBelowIt()
        {
            var (binding, signable, checkBlock) = (Globals.BridgeBurnBindingHeight, Globals.BridgeAllocationsSignableHeight, Globals.CheckBlockHealthHeight);
            try
            {
                var (weak, _, weakLock, _, _) = await AKeyThatFallsBelowItsSignersAtBlock300();

                // Unset, and below the height: judged on the count of the check before, as today.
                var (ok, why) = await Verify(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M)), 300);
                Assert.True(ok, why);
                Globals.CheckBlockHealthHeight = 301;
                (ok, why) = await Verify(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M)), 300);
                Assert.True(ok, why);

                // At the height and above, on block 300's own count (and at the next check block on its own).
                Globals.CheckBlockHealthHeight = 300;
                await RefusedInBlock(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M)), "needs to sign", 300);
                Globals.CheckBlockHealthHeight = 1;
                await RefusedInBlock(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M)), "needs to sign", 400);
            }
            finally { RestoreCheckBlockGates(binding, signable, checkBlock); }
        }

        [Fact]
        public async Task AtACheckBlock_ThePlansAndBlockValidationAgree_OnExitsUnlocksLocksAndWithdrawals()
        {
            var (binding, signable, checkBlock) = (Globals.BridgeBurnBindingHeight, Globals.BridgeAllocationsSignableHeight, Globals.CheckBlockHealthHeight);
            try
            {
                var (weak, sound, weakLock, soundLock, _) = await AKeyThatFallsBelowItsSignersAtBlock300();

                // Below the height the plans for the next block draw the weak vault first, and validation takes that.
                var exitPlan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.002M, null, Tip + 1)!;
                Assert.Equal(weakLock, Assert.Single(exitPlan).LockId);
                Assert.Equal(weakLock, Assert.Single(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.002M, Tip + 1, Minter.Address)!).LockId);
                var (ok, why) = await Verify(VotedExit((weakLock, weak.Uid, 0.002M)), Tip + 1);
                Assert.True(ok, why);

                // From it the plans leave the weak vault out, and validation refuses what they no longer offer.
                Globals.CheckBlockHealthHeight = Tip + 1;
                exitPlan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.002M, null, Tip + 1)!;
                Assert.Equal(soundLock, Assert.Single(exitPlan).LockId);
                (ok, why) = await Verify(VotedExit(exitPlan.Select(a => (a.LockId, a.SmartContractUID, a.UnlockAmount)).ToArray()), Tip + 1);
                Assert.True(ok, why);
                await RefusedInBlock(VotedExit((weakLock, weak.Uid, 0.002M)), "needs to sign", Tip + 1);
                var unlockPlan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.002M, Tip + 1, Minter.Address)!;
                Assert.Equal(soundLock, Assert.Single(unlockPlan).LockId);
                (ok, why) = await Verify(VotedPoolUnlock(Minter, unlockPlan.Select(a => (a.LockId, a.SmartContractUID, a.UnlockAmount)).ToArray()), Tip + 1);
                Assert.True(ok, why);

                // A bridge lock and a withdrawal request on the weak vault: refused in the block and at admission (the next
                // block); on the sound vault taken.
                VfxTx BridgeLock(string vault) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                    new { Function = "VBTCBridgeLock()", ContractUID = vault, LockId = Guid.NewGuid().ToString("N"), Amount = 0.001M, AmountSats = 100_000L, EvmDestination = "0x" + new string('a', 40) });
                await RefusedInBlock(BridgeLock(weak.Uid), "needs to sign", Tip + 1);
                var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(BridgeLock(weak.Uid));
                Assert.False(admitted, "admitted");
                Assert.Contains("needs to sign", admittedWhy);
                (ok, why) = await Verify(BridgeLock(sound.Uid), Tip + 1);
                Assert.True(ok, why);
                await RefusedInBlock(Request(weak.Uid, 0.001M), "needs to sign", Tip + 1);
                Assert.Contains("needs to sign", BtcWithdrawals.Refusal(Request(weak.Uid, 0.001M)));
                (ok, why) = await Verify(Request(sound.Uid, 0.001M), Tip + 1);
                Assert.True(ok, why);
                // Requests that waited in the pool meanwhile: the producer's quick check says the same.
                Assert.Contains("needs to sign", new ProposalPrecheck(Tip + 1).DeadReason(Request(weak.Uid, 0.001M)));
                Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(Request(sound.Uid, 0.001M)));
                Globals.CheckBlockHealthHeight = long.MaxValue;
                Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(Request(weak.Uid, 0.001M)));
            }
            finally { RestoreCheckBlockGates(binding, signable, checkBlock); }
        }

        /// <summary>
        /// The same when the holders leave through their bonds: an exit sent before the check block counts there on both sides,
        /// and the block's apply stores the count validation judged it on.
        /// </summary>
        [Fact]
        public async Task AtACheckBlock_HoldersWhoseBondsExitedBeforeIt_AreCountedAsGoneByValidationAndApplyAlike()
        {
            var (binding, signable, checkBlock) = (Globals.BridgeBurnBindingHeight, Globals.BridgeAllocationsSignableHeight, Globals.CheckBlockHealthHeight);
            try
            {
                var (weak, _, weakLock, _, threshold) = await AKeyThatFallsBelowItsSignersAtBlock300(byBondExit: true);
                var (ok, why) = await Verify(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M)), 300);
                Assert.True(ok, why);                                                       // unset: as today
                Globals.CheckBlockHealthHeight = 300;
                await RefusedInBlock(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M)), "needs to sign", 300);
                await Apply(300);
                Assert.Equal(threshold - 1, BtcAttestStore.ScriptRowForVault(weak.Uid)!.HealthyHolders);
            }
            finally { RestoreCheckBlockGates(binding, signable, checkBlock); }
        }

        /// <summary>
        /// A plan drawing on several locks of one vault, judged with the holders counted once for the transaction, gets the
        /// verdict each lock gets alone; one judge for an operation answers each vault as a fresh judge does.
        /// </summary>
        [Fact]
        public async Task AtACheckBlock_SeveralLocksOfOneVault_AreJudgedAsEachLockAlone()
        {
            var (binding, signable, checkBlock) = (Globals.BridgeBurnBindingHeight, Globals.BridgeAllocationsSignableHeight, Globals.CheckBlockHealthHeight);
            try
            {
                var (weak, sound, weakLock, soundLock, _) = await AKeyThatFallsBelowItsSignersAtBlock300(secondLocks: true);
                Globals.CheckBlockHealthHeight = 300;
                await RefusedInBlock(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M)), "needs to sign", 300);
                await RefusedInBlock(VotedPoolUnlock(Minter, (_secondWeakLock, weak.Uid, 0.002M)), "needs to sign", 300);
                await RefusedInBlock(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M), (_secondWeakLock, weak.Uid, 0.002M)), "needs to sign", 300);
                await RefusedInBlock(VotedPoolUnlock(Minter, (soundLock, sound.Uid, 0.002M), (weakLock, weak.Uid, 0.002M)), "needs to sign", 300);
                var (ok, why) = await Verify(VotedPoolUnlock(Minter, (soundLock, sound.Uid, 0.002M), (_secondSoundLock, sound.Uid, 0.002M)), 300);
                Assert.True(ok, why);

                var judge = new BtcVaultKeys.CannotSignAt(300);
                foreach (var vault in new[] { weak.Uid, sound.Uid, weak.Uid, sound.Uid })
                    Assert.Equal(BtcVaultKeys.CannotSignRefusal(vault, 300), judge.Refusal(vault));
                Assert.NotNull(judge.Refusal(weak.Uid));
                Assert.Null(judge.Refusal(sound.Uid));
            }
            finally { RestoreCheckBlockGates(binding, signable, checkBlock); }
        }

        /// <summary>
        /// Between checks the stored count decides, with the height set: the holders that left before block 251 change
        /// nothing there. The check block's apply stores the count validation judged it on, and from the next block the stored
        /// count refuses as before.
        /// </summary>
        [Fact]
        public async Task OutsideACheckBlock_TheStoredCountDecides_AndTheCheckBlockStoresTheCountItWasJudgedOn()
        {
            var (binding, signable, checkBlock) = (Globals.BridgeBurnBindingHeight, Globals.BridgeAllocationsSignableHeight, Globals.CheckBlockHealthHeight);
            try
            {
                var (weak, _, weakLock, _, threshold) = await AKeyThatFallsBelowItsSignersAtBlock300();
                Globals.CheckBlockHealthHeight = 1;
                Assert.False(BtcVaultKeys.IsHealthCheckBlock(251));
                var (ok, why) = await Verify(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M)), 251);
                Assert.True(ok, why);
                Assert.Null(BtcVaultKeys.CannotSignRefusal(weak.Uid, 251));

                await Apply(300);
                Assert.Equal(threshold - 1, BtcAttestStore.ScriptRowForVault(weak.Uid)!.HealthyHolders);
                Globals.CheckBlockHealthHeight = long.MaxValue;
                await RefusedInBlock(VotedPoolUnlock(Minter, (weakLock, weak.Uid, 0.002M)), "needs to sign", 301);
            }
            finally { RestoreCheckBlockGates(binding, signable, checkBlock); }
        }

        /// <summary>
        /// Validation counts a check block's holders from the parent's state, which is what the block's apply counts only while
        /// the count runs before the steps that change the bonds and the seats (ValidatorBond.OnBlockStart, then
        /// ValidatorSeats.OnBlockStart, which runs after it). Pinned here: when the bonds' step of block 300 runs, the count is
        /// already stored.
        /// </summary>
        [Fact]
        public async Task AtACheckBlock_TheHoldersAreCountedBeforeTheBondsAndSeatsStepsOfTheBlock()
        {
            var (binding, signable, checkBlock) = (Globals.BridgeBurnBindingHeight, Globals.BridgeAllocationsSignableHeight, Globals.CheckBlockHealthHeight);
            try
            {
                var (weak, _, _, _, threshold) = await AKeyThatFallsBelowItsSignersAtBlock300();
                var seenAtTheBondsStep = new List<(long Height, int Healthy, long CheckedAt)>();
                StateData.BlockStartStepForTests = height =>
                {
                    var key = BtcAttestStore.ScriptRowForVault(weak.Uid)!;
                    seenAtTheBondsStep.Add((height, key.HealthyHolders, key.HealthCheckedAtVfxHeight));
                };
                await Apply(300);
                Assert.Equal((300L, threshold - 1, 300L), Assert.Single(seenAtTheBondsStep));
            }
            finally { RestoreCheckBlockGates(binding, signable, checkBlock); }
        }
    }
}
