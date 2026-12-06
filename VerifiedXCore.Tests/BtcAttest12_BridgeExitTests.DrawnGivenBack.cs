using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An exit recorded before Globals.BridgeAllocationsArrayHeight could hold a part it did not draw: the lock was already
    /// drawn when the exit was applied, so only the parts it drew are in its DrawnAllocationsJson. Failed by rule, voided or
    /// given its share back, it gave back every part it asked for, and a lock drawn by someone else had that amount handed
    /// back to it, to be drawn again. From Globals.BridgeAllocationsDrawnHeight an exit gives back only what it drew.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private readonly long _priorDrawn = Globals.BridgeAllocationsDrawnHeight;

        /// <summary>
        /// A watched vault with two locks, a withdrawal holding its only coin (so no exit is pinned), and one block that
        /// first unlocks the smaller lock back to VFX and then records an exit asking both: the exit draws the larger lock only.
        /// </summary>
        private async Task<(string Burn, string Drawn, string Taken, long Mined)> ExitWithAPartItCouldNotDraw()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var drawn = await Lock(vault.Uid, 0.004M);
            var taken = await Lock(vault.Uid, 0.002M);
            await Mine(Request(vault.Uid, 0.001M)); // holds the vault's only coin
            var unlock = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
            {
                Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = _holder.Address,
                TotalAmount = 0.002M, TotalAmountSats = 200_000L,
                Allocations = new List<PoolUnlockAllocation> { new() { LockId = taken, SmartContractUID = vault.Uid, UnlockAmount = 0.002M } },
            }, free: true);
            var burn = NewBurn();
            await Apply(Tip + 1, unlock, Exit(burn, BtcDest, (drawn, vault.Uid, 0.004M), (taken, vault.Uid, 0.002M)));
            var mined = Tip;
            var drewOnly = JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(Record(burn).DrawnAllocationsJson!)!;
            Assert.Equal(drawn, Assert.Single(drewOnly).LockId);
            Assert.True(VBTCBridgeLockState.GetByLockId(taken)!.IsUnlocked);
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault.Uid).State);
            return (burn, drawn, taken, mined);
        }

        [Fact]
        public async Task FromTheHeight_AnExitFailedByRule_GivesBackOnlyTheLocksItDrew()
        {
            try
            {
                var (burn, drawn, taken, mined) = await ExitWithAPartItCouldNotDraw();
                Globals.BridgeAllocationsDrawnHeight = mined + 1;
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
                var given = VBTCBridgeLockState.GetByLockId(drawn)!;
                Assert.False(given.IsUnlocked);
                Assert.Equal(0M, given.UnlockedAmount);
                // The lock the unlock drew stays drawn: its vBTC was credited on VFX, and nothing of it comes back.
                var kept = VBTCBridgeLockState.GetByLockId(taken)!;
                Assert.True(kept.IsUnlocked);
                Assert.Equal(0.002M, kept.UnlockedAmount);
                Assert.Equal(0M, kept.RemainingAmount);
            }
            finally { Globals.BridgeAllocationsDrawnHeight = _priorDrawn; }
        }

        [Fact]
        public async Task BelowTheHeight_AnExitFailedByRule_GivesBackWhatItAskedFor_AsBefore()
        {
            try
            {
                var (burn, drawn, taken, mined) = await ExitWithAPartItCouldNotDraw();
                Globals.BridgeAllocationsDrawnHeight = long.MaxValue;
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(drawn)!.UnlockedAmount);
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(taken)!.UnlockedAmount);
            }
            finally { Globals.BridgeAllocationsDrawnHeight = _priorDrawn; }
        }
    }
}
