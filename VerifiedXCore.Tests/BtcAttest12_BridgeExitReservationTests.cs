using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Plans are made around the locks that pending bridge transactions in this node's mempool already draw on. Every plan
    /// used to start at the oldest lock, and consensus lets a block draw on a lock once, so concurrent small exits were paid
    /// one a block while other locks could pay them. A plan takes free locks first, then what a lock holds after its
    /// pending draws, and never draws on more vaults than the plan on committed balances would (a Bitcoin fee a vault on
    /// an exit, a separate position a vault on an unlock). A burn that can be paid is still planned when no free lock is
    /// left. Pending draws are read as consensus reads a lock (any case, trimmed) and burns as their one spelling. Through
    /// BridgePoolUnlockService.ComputeUnlockAllocationPlan and ComputeExitAllocationPlan, which the exit handler calls.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>A pool unlock for <paramref name="burn"/> waiting in this node's mempool, drawing on these locks.</summary>
        private static void PendingUnlock(string burn, params (string LockId, string Vault, decimal Amount)[] draws) =>
            TransactionData.GetPool().InsertSafe(new VfxTx
            {
                Hash = Guid.NewGuid().ToString("N"), TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, FromAddress = "xCaster", ToAddress = "xCaster",
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(),
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = burn,
                    Allocations = draws.Select(d => new PoolUnlockAllocation { LockId = d.LockId, SmartContractUID = d.Vault, UnlockAmount = d.Amount }).ToList(),
                }),
            });

        private List<PoolUnlockAllocation> UnlockPlan(decimal amount, string burn) =>
            BridgePoolUnlockService.ComputeUnlockAllocationPlan(amount, Tip + 1, _holder.Address, burn)!;

        [Fact]
        public async Task ConcurrentUnlocks_ArePlannedOnFreeLocksOfTheSameVault_AndABurnsOwnPendingUnlockReservesNothingAgainstIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 2_000_000);
            var locks = new[] { await Lock(vault.Uid, 0.003M), await Lock(vault.Uid, 0.003M), await Lock(vault.Uid, 0.003M) };
            InQueueOrder(locks);

            var planned = new List<string>();
            var burns = new[] { NewBurn(), NewBurn(), NewBurn() };
            foreach (var burn in burns)
            {
                var draw = Assert.Single(UnlockPlan(0.001M, burn));
                planned.Add(draw.LockId);
                PendingUnlock(burn, (draw.LockId, vault.Uid, draw.UnlockAmount));
            }

            Assert.Equal(locks, planned);                                                 // one lock each: all three can share a block
            Assert.Equal(locks[0], Assert.Single(UnlockPlan(0.001M, burns[0])).LockId);  // the first, remade, is not kept off its own lock
        }

        [Fact]
        public async Task ABurnThatCanBePaid_IsStillPlanned_WhenEveryLockHasAPendingDraw()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var only = await Lock(vault.Uid, 0.003M);
            PendingUnlock(NewBurn(), (only, vault.Uid, 0.002M));

            // No free lock, and what is left after the pending draw is too little: the committed plan, as before.
            var plan = Assert.Single(UnlockPlan(0.002M, NewBurn()));
            Assert.Equal(only, plan.LockId);
            Assert.Equal(0.002M, plan.UnlockAmount);
        }

        /// <summary>
        /// Every lock has a pending draw, and what they hold after it can still pay the burn: the plan takes that, drawing
        /// on each lock no more than it has left, where the committed plan would take it all from the oldest lock, which
        /// the pending draw there leaves short.
        /// </summary>
        [Fact]
        public async Task WhenEveryLockIsDrawnOn_ThePlanTakesWhatEachHasLeft()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var first = await Lock(vault.Uid, 0.003M);
            var second = await Lock(vault.Uid, 0.003M);
            InQueueOrder(first, second);
            PendingUnlock(NewBurn(), (first, vault.Uid, 0.002M));
            PendingUnlock(NewBurn(), (second, vault.Uid, 0.001M));

            var plan = UnlockPlan(0.002M, NewBurn());
            Assert.Equal(new[] { (first, 0.001M), (second, 0.001M) }, plan.Select(a => (a.LockId, a.UnlockAmount)));
        }

        /// <summary>
        /// Vault A can pay the exit alone; B and C only together. With A's lock drawn on by a pending exit, the free locks
        /// would split the exit across B and C: two Bitcoin fees where the committed plan pays one. What A holds after the
        /// pending draw still pays it alone, so that is the plan.
        /// </summary>
        [Fact]
        public async Task ABitcoinExitOneVaultCanPay_StaysOnOneVault_WhenItsLockIsReserved()
        {
            await Start();
            var a = await CreateVault(H1 + 1);
            var b = await CreateVault(H1 + 2);
            var c = await CreateVault(H1 + 3);
            await Deposit(a.Script, 1_000_000);
            await Deposit(b.Script, 1_000_000);
            await Deposit(c.Script, 1_000_000);
            var lockA = await Lock(a.Uid, 0.005M);
            var lockB = await Lock(b.Uid, 0.001M);
            var lockC = await Lock(c.Uid, 0.001M);
            InQueueOrder(lockA, lockB, lockC);
            Assert.Equal(lockA, Assert.Single(BridgePoolUnlockService.ComputeExitAllocationPlan(0.002M, null, Tip + 1, null, NewBurn())!).LockId);

            TransactionData.GetPool().InsertSafe(Exit(NewBurn(), BtcDest, (lockA, a.Uid, 0.001M)));

            var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.002M, null, Tip + 1, null, NewBurn())!;
            Assert.Equal(lockA, Assert.Single(plan).LockId);
            Assert.Equal(0.002M, plan[0].UnlockAmount);
        }

        /// <summary>The same for an unlock: each vault it draws on is a separate position the holder later withdraws at a fee a vault.</summary>
        [Fact]
        public async Task AnUnlockOneVaultCanPay_StaysOnOneVault_WhenItsLockIsReserved()
        {
            await Start();
            var a = await CreateVault(H1 + 1);
            var b = await CreateVault(H1 + 2);
            var c = await CreateVault(H1 + 3);
            await Deposit(a.Script, 1_000_000);
            await Deposit(b.Script, 1_000_000);
            await Deposit(c.Script, 1_000_000);
            var lockA = await Lock(a.Uid, 0.005M);
            var lockB = await Lock(b.Uid, 0.001M);
            var lockC = await Lock(c.Uid, 0.001M);
            InQueueOrder(lockA, lockB, lockC);
            PendingUnlock(NewBurn(), (lockA, a.Uid, 0.001M));

            var plan = UnlockPlan(0.002M, NewBurn());
            Assert.Equal(lockA, Assert.Single(plan).LockId);
            Assert.Equal(0.002M, plan[0].UnlockAmount);
        }

        [Fact]
        public async Task ALockOrABurnSpelledAnotherWayInTheMempool_IsStillTheSameOne()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var first = await Lock(vault.Uid, 0.003M);
            var second = await Lock(vault.Uid, 0.003M);
            InQueueOrder(first, second);

            // The pending unlock names the first lock in capitals and with blanks around: consensus reads it as the same lock.
            var burn = NewBurn();
            PendingUnlock(" 0X" + burn[2..].ToUpperInvariant() + " ", (" " + first.ToUpperInvariant() + " ", vault.Uid, 0.001M));

            Assert.Equal(second, Assert.Single(UnlockPlan(0.001M, NewBurn())).LockId);       // reserved, whatever its spelling
            Assert.Equal(first, Assert.Single(UnlockPlan(0.001M, burn)).LockId);             // and the burn's own, whatever its spelling
        }
    }
}
