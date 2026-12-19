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
