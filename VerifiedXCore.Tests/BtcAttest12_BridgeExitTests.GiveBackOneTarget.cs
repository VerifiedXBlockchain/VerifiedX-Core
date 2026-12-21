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
    /// From Globals.BridgeGiveBackMinimumHeight one exit's give-backs on a vault that are each too small to reopen their
    /// own lock are added up and given to locks of that vault in turn, each up to what it has drawn: other open locks free
    /// of exits able to give back first, then the exit's own locks, which reopen. Every lock but the last is whole again,
    /// so at most one is left below the minimum, also for an exit drawing a satoshi-sized amount from each of many locks
    /// (its allocations are its sender's choice) and when another open exit drew the rest of them. A later give-back that
    /// finds less drawn on its lock than it returns passes the rest to the vault's other locks, so the pool stays whole.
    /// Below the height each lock reopens holding its own give-back, as before. Driven through block application only.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static int OpenLocksBelowTheMinimum(string vault) =>
            VBTCBridgeLockState.OpenLocksOf(vault).Count(l => l.RemainingAmount >= 0.00000001M && l.RemainingAmount < BtcVaultLedger.MinPositionBtc);

        private VerifiedXCore.Models.Transaction PoolUnlock(string vault, params (string LockId, decimal Amount)[] draws)
        {
            var total = draws.Sum(d => d.Amount);
            return SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
            {
                Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = _holder.Address,
                TotalAmount = total, TotalAmountSats = (long)(total * 100_000_000M),
                Allocations = draws.Select(d => new PoolUnlockAllocation { LockId = d.LockId, SmartContractUID = vault, UnlockAmount = d.Amount }).ToList(),
            }, free: true);
        }

        /// <summary>
        /// Three locks of 0.0006; one exit (never pinned) draws 0.00002 of each, a pool unlock draws the other 0.00058 of
        /// each. A fourth lock of 0.002 is drawn 0.001 by a pool unlock when <paramref name="spareDrawn"/>.
        /// </summary>
        private async Task<(string Burn, string[] Locks, string Spare, string Vault, long Mined, decimal PoolBefore)> AnExitDrawsALittleOfManyLocks(bool spareDrawn)
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var locks = new[] { await Lock(vault.Uid, 0.0006M), await Lock(vault.Uid, 0.0006M), await Lock(vault.Uid, 0.0006M) };
            var spare = await Lock(vault.Uid, 0.002M);
            await Mine(Request(vault.Uid, 0.001M)); // holds the vault's only coin, so the exit is never pinned
            if (spareDrawn) await Apply(Tip + 1, PoolUnlock(vault.Uid, (spare, 0.001M)));
            var burn = NewBurn();
            await Apply(Tip + 1, Exit(burn, BtcDest, locks.Select(l => (l, vault.Uid, 0.00002M)).ToArray()));
            var mined = Tip;
            await Apply(Tip + 1, PoolUnlock(vault.Uid, locks.Select(l => (l, 0.00058M)).ToArray()));
            Assert.All(locks, l => Assert.True(VBTCBridgeLockState.GetByLockId(l)!.IsUnlocked));
            return (burn, locks, spare, vault.Uid, mined, VaultLocksHold(vault.Uid));
        }

        [Fact]
        public async Task FromTheHeight_AnExitsSmallGiveBacksOnManyLocks_AllGoToOneOfItsOwnLocks()
        {
            try
            {
                var (burn, locks, spare, vault, mined, poolBefore) = await AnExitDrawsALittleOfManyLocks(spareDrawn: false);
                Globals.BridgeGiveBackMinimumHeight = mined + 1;
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
                var first = locks.OrderBy(l => l, System.StringComparer.Ordinal).First();
                Assert.Equal(0.00006M, VBTCBridgeLockState.GetByLockId(first)!.RemainingAmount); // holds all three give-backs
                Assert.All(locks.Where(l => l != first), l => Assert.True(VBTCBridgeLockState.GetByLockId(l)!.IsUnlocked));
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(spare)!.UnlockedAmount);    // had nothing drawn to take it
                Assert.Equal(1, OpenLocksBelowTheMinimum(vault));
                Assert.Equal(poolBefore + 0.00006M, VaultLocksHold(vault));                  // all the exit drew, back
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }

        [Fact]
        public async Task FromTheHeight_AnExitsSmallGiveBacksOnManyLocks_GoTogetherToAnotherDrawnLock()
        {
            try
            {
                var (burn, locks, spare, vault, mined, poolBefore) = await AnExitDrawsALittleOfManyLocks(spareDrawn: true);
                Globals.BridgeGiveBackMinimumHeight = mined + 1;
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
                Assert.All(locks, l => Assert.True(VBTCBridgeLockState.GetByLockId(l)!.IsUnlocked)); // none reopened
                Assert.Equal(0.001M - 0.00006M, VBTCBridgeLockState.GetByLockId(spare)!.UnlockedAmount);
                Assert.Equal(0, OpenLocksBelowTheMinimum(vault));
                Assert.Equal(poolBefore + 0.00006M, VaultLocksHold(vault));
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }

        [Fact]
        public async Task BelowTheHeight_AnExitsSmallGiveBacksOnManyLocks_EachReopensItsOwnLock_AsBefore()
        {
            try
            {
                var (burn, locks, spare, vault, mined, poolBefore) = await AnExitDrawsALittleOfManyLocks(spareDrawn: true);
                Globals.BridgeGiveBackMinimumHeight = long.MaxValue;
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
                Assert.All(locks, l => Assert.Equal(0.00002M, VBTCBridgeLockState.GetByLockId(l)!.RemainingAmount));
                Assert.Equal(0.001M, VBTCBridgeLockState.GetByLockId(spare)!.UnlockedAmount);
                Assert.Equal(3, OpenLocksBelowTheMinimum(vault));
                Assert.Equal(poolBefore + 0.00006M, VaultLocksHold(vault));
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }

        /// <summary>
        /// The exit's give-backs add up to more than any one lock has drawn: three locks of 0.0002 drawn 0.00009 each and two
        /// of 0.00012 drawn 0.00002 each, the rest of each drawn by a pool unlock. They fill the exit's own locks in turn, each
        /// up to what it has drawn, so at most one is left below the minimum, and the pool gets back all the exit drew.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AnExitsSmallGiveBacksAboveAnyOneLocksDraw_FillItsLocksInTurn_LeavingAtMostOneBelowTheMinimum()
        {
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var large = new[] { await Lock(vault.Uid, 0.0002M), await Lock(vault.Uid, 0.0002M), await Lock(vault.Uid, 0.0002M) };
                var small = new[] { await Lock(vault.Uid, 0.00012M), await Lock(vault.Uid, 0.00012M) };
                await Mine(Request(vault.Uid, 0.001M)); // holds the vault's only coin, so the exit is never pinned
                var burn = NewBurn();
                await Apply(Tip + 1, Exit(burn, BtcDest, large.Select(l => (l, vault.Uid, 0.00009M)).Concat(small.Select(l => (l, vault.Uid, 0.00002M))).ToArray()));
                var mined = Tip;
                await Apply(Tip + 1, PoolUnlock(vault.Uid, large.Select(l => (l, 0.00011M)).Concat(small.Select(l => (l, 0.0001M))).ToArray()));
                var poolBefore = VaultLocksHold(vault.Uid);
                Globals.BridgeGiveBackMinimumHeight = mined + 1;
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);

                Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
                Assert.True(OpenLocksBelowTheMinimum(vault.Uid) <= 1, $"{OpenLocksBelowTheMinimum(vault.Uid)} locks below the minimum");
                Assert.Equal(poolBefore + 0.00031M, VaultLocksHold(vault.Uid));
                // Every reopened lock but one is whole again.
                var reopened = large.Concat(small).Select(l => VBTCBridgeLockState.GetByLockId(l)!).Where(l => !l.IsUnlocked).ToList();
                Assert.True(reopened.Count(l => l.UnlockedAmount > 0) <= 1);
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }

        /// <summary>
        /// The rest of the exit's locks is drawn by a second exit that is still open, not by a pool unlock, so no lock is free
        /// of exits able to give back. The first exit's give-backs still go to one of its own locks, which reopens holding
        /// both; the second exit, failing in turn, finds less drawn there than it gives back, and passes the rest to the other
        /// lock, which has it drawn. The pool holds all both drew.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AnExitsOwnLocksDrawnByAnOpenExit_StillTakeItsGiveBacksTogether_AndThePoolIsWhole()
        {
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var locks = new[] { await Lock(vault.Uid, 0.0006M), await Lock(vault.Uid, 0.0006M) };
                await Lock(vault.Uid, 0.002M);
                await Mine(Request(vault.Uid, 0.001M)); // holds the vault's only coin, so neither exit is pinned
                var locked = VaultLocksHold(vault.Uid);
                var first = NewBurn();
                await Apply(Tip + 1, Exit(first, BtcDest, locks.Select(l => (l, vault.Uid, 0.00002M)).ToArray()));
                var firstMined = Tip;
                var second = NewBurn();
                await Apply(Tip + 1, Exit(second, BtcDest, locks.Select(l => (l, vault.Uid, 0.00058M)).ToArray()));
                var secondMined = Tip;
                Globals.BridgeGiveBackMinimumHeight = firstMined + 1;

                await Apply(firstMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(first).BtcTxHash);
                var byId = locks.OrderBy(l => l, System.StringComparer.Ordinal).ToArray();
                Assert.Equal(0.00004M, VBTCBridgeLockState.GetByLockId(byId[0])!.RemainingAmount);
                Assert.True(VBTCBridgeLockState.GetByLockId(byId[1])!.IsUnlocked);
                Assert.Equal(1, OpenLocksBelowTheMinimum(vault.Uid));
                Assert.Equal(locked - 0.00116M, VaultLocksHold(vault.Uid));

                await Apply(secondMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(second).BtcTxHash);
                Assert.All(locks, l => Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(l)!.UnlockedAmount));
                Assert.Equal(locked, VaultLocksHold(vault.Uid));
            }
            finally { Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum; }
        }
    }
}
