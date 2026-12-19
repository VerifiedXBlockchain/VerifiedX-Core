using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.BridgeGiveBackMinimumHeight an exit failed by rule does not reopen a lock on a watched vault below the
    /// vault's smallest position: an exit draws a little of a lock, a pool unlock draws the rest, and the exit expires.
    /// What it gives back goes to another open lock of the vault that had as much drawn, and the drawn lock stays closed,
    /// its owner no longer on the vault's ledger for it. With no such lock it is reopened, as below the height, where it
    /// is reopened holding the small remainder as before. The pool holds the same either way.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private readonly long _priorGiveBackMinimum = Globals.BridgeGiveBackMinimumHeight;

        /// <summary>Lock <c>Small</c> drawn a little by an exit and the rest by a pool unlock; lock <c>Other</c>, drawn in part when <paramref name="otherDrawn"/>.</summary>
        private async Task<(string Burn, string Small, string Other, string Vault, long Mined, decimal PoolBefore)> AnExitDrawsALockAPoolUnlockEmpties(bool otherDrawn)
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var small = await Lock(vault.Uid, 0.0006M);
            var other = await Lock(vault.Uid, 0.002M);
            await Mine(Request(vault.Uid, 0.001M)); // holds the vault's only coin, so the exit is never pinned
            Transaction Unlock(string lockId, decimal amount) => SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
            {
                Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = _holder.Address,
                TotalAmount = amount, TotalAmountSats = (long)(amount * 100_000_000M),
                Allocations = new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = amount } },
            }, free: true);
            if (otherDrawn) await Apply(Tip + 1, Unlock(other, 0.001M));
            var burn = NewBurn();
            await Apply(Tip + 1, Exit(burn, BtcDest, (small, vault.Uid, 0.00005M)));
            var mined = Tip;
            await Apply(Tip + 1, Unlock(small, 0.00055M));
            Assert.True(VBTCBridgeLockState.GetByLockId(small)!.IsUnlocked);
            return (burn, small, other, vault.Uid, mined, VBTCBridgeLockState.GetTotalAvailableAmount());
        }

        private static bool AnyOpenLockBelowTheMinimum(string vault) =>
            VBTCBridgeLockState.OpenLocksOf(vault).Any(l => l.RemainingAmount >= 0.00000001M && l.RemainingAmount < BtcVaultLedger.MinPositionBtc);

        [Fact]
        public async Task FromTheHeight_AnExitFailedByRule_GivesBackToAnotherDrawnLock_RatherThanReopenALockBelowTheMinimum()
        {
            try
            {
                var (burn, small, other, vault, mined, poolBefore) = await AnExitDrawsALockAPoolUnlockEmpties(otherDrawn: true);
                Globals.BridgeGiveBackMinimumHeight = mined + 1;
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
                Assert.True(VBTCBridgeLockState.GetByLockId(small)!.IsUnlocked);                  // not reopened
                Assert.Equal(0.001M - 0.00005M, VBTCBridgeLockState.GetByLockId(other)!.UnlockedAmount); // given back here
                Assert.False(AnyOpenLockBelowTheMinimum(vault));
                Assert.Equal(poolBefore + 0.00005M, VBTCBridgeLockState.GetTotalAvailableAmount()); // the pool holds what came back
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }

        [Fact]
        public async Task FromTheHeight_WithNoOtherDrawnLock_TheLockItselfIsGivenItBack()
        {
            try
            {
                var (burn, small, other, vault, mined, poolBefore) = await AnExitDrawsALockAPoolUnlockEmpties(otherDrawn: false);
                Globals.BridgeGiveBackMinimumHeight = mined + 1;
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                var reopened = VBTCBridgeLockState.GetByLockId(small)!;
                Assert.False(reopened.IsUnlocked);
                Assert.Equal(0.00005M, reopened.RemainingAmount);
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(other)!.UnlockedAmount);
                Assert.Equal(poolBefore + 0.00005M, VBTCBridgeLockState.GetTotalAvailableAmount());
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }

        /// <summary>
        /// The other lock is drawn by an exit not yet finished, not by a pool unlock: given the small give-back, its drawn
        /// amount would fall below what that exit gives back when it fails, and the pool would come up short. It is not
        /// given it: the drawn lock is reopened, and once the second exit fails too, the pool holds all both drew.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ALockAnOpenExitDrew_IsNotGivenAnotherExitsGiveBack_AndThePoolIsWhole()
        {
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var small = await Lock(vault.Uid, 0.0006M);
                var other = await Lock(vault.Uid, 0.002M);
                await Mine(Request(vault.Uid, 0.001M)); // holds the vault's only coin, so neither exit is pinned
                var poolAtStart = VBTCBridgeLockState.GetTotalAvailableAmount();
                var first = NewBurn();
                await Apply(Tip + 1, Exit(first, BtcDest, (small, vault.Uid, 0.00005M)));
                var firstMined = Tip;
                var second = NewBurn();
                await Apply(Tip + 1, Exit(second, BtcDest, (other, vault.Uid, 0.001M)));
                var secondMined = Tip;
                await Apply(Tip + 1, SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = _holder.Address,
                    TotalAmount = 0.00055M, TotalAmountSats = 55_000L,
                    Allocations = new List<PoolUnlockAllocation> { new() { LockId = small, SmartContractUID = vault.Uid, UnlockAmount = 0.00055M } },
                }, free: true));
                Globals.BridgeGiveBackMinimumHeight = firstMined + 1;

                await Apply(firstMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(first).BtcTxHash);
                Assert.Equal(0.001M, VBTCBridgeLockState.GetByLockId(other)!.UnlockedAmount); // what the open exit drew, untouched
                Assert.Equal(0.00005M, VBTCBridgeLockState.GetByLockId(small)!.RemainingAmount);

                await Apply(secondMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(second).BtcTxHash);
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(other)!.UnlockedAmount);
                // All the pool lost is the pool unlock, paid out on VFX.
                Assert.Equal(poolAtStart - 0.00055M, VBTCBridgeLockState.GetTotalAvailableAmount());
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }

        /// <summary>
        /// One exit draws two locks: a little of one, which a pool unlock then empties, and part of the other. When it
        /// expires its first give-back would reopen the emptied lock below the minimum; the other lock, which the same exit
        /// is about to give back to, is not given it (its own give-back would then take back less than it drew). The
        /// emptied lock is reopened instead, and the pool holds all the exit drew.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AnExitWithTwoLocks_DoesNotGiveOneLocksGiveBackToItsOther_AndThePoolIsWhole()
        {
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var small = await Lock(vault.Uid, 0.0006M);
                var other = await Lock(vault.Uid, 0.002M);
                await Mine(Request(vault.Uid, 0.001M)); // holds the vault's only coin, so the exit is never pinned
                var poolAtStart = VBTCBridgeLockState.GetTotalAvailableAmount();
                var burn = NewBurn();
                await Apply(Tip + 1, Exit(burn, BtcDest, (small, vault.Uid, 0.00005M), (other, vault.Uid, 0.001M)));
                var mined = Tip;
                await Apply(Tip + 1, SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = _holder.Address,
                    TotalAmount = 0.00055M, TotalAmountSats = 55_000L,
                    Allocations = new List<PoolUnlockAllocation> { new() { LockId = small, SmartContractUID = vault.Uid, UnlockAmount = 0.00055M } },
                }, free: true));
                Assert.Equal(0.001M, VBTCBridgeLockState.GetByLockId(other)!.UnlockedAmount);
                Globals.BridgeGiveBackMinimumHeight = mined + 1;

                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(other)!.UnlockedAmount);      // given back whole
                Assert.Equal(0.00005M, VBTCBridgeLockState.GetByLockId(small)!.RemainingAmount); // reopened: nowhere else to go
                Assert.Equal(poolAtStart - 0.00055M, VBTCBridgeLockState.GetTotalAvailableAmount()); // only the pool unlock left it
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }

        [Fact]
        public async Task BelowTheHeight_AnExitFailedByRule_ReopensTheLockBelowTheMinimum_AsBefore()
        {
            try
            {
                var (burn, small, other, vault, mined, poolBefore) = await AnExitDrawsALockAPoolUnlockEmpties(otherDrawn: true);
                Globals.BridgeGiveBackMinimumHeight = long.MaxValue;
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                var reopened = VBTCBridgeLockState.GetByLockId(small)!;
                Assert.False(reopened.IsUnlocked);
                Assert.Equal(0.00005M, reopened.RemainingAmount);
                Assert.Equal(0.001M, VBTCBridgeLockState.GetByLockId(other)!.UnlockedAmount);
                Assert.True(AnyOpenLockBelowTheMinimum(vault));
                Assert.Equal(poolBefore + 0.00005M, VBTCBridgeLockState.GetTotalAvailableAmount());
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }
    }
}
