using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A give-back too small to reopen its own lock is not moved onto a lock that a paid exit drew on: a Bitcoin rewind can
    /// take that payment back, and the exit, voided afterwards, then gives back all it drew there. Had the lock taken the
    /// moved amount, what was left drawn on it would be less than that give-back, and the pool would be short by the moved
    /// amount. Every give-back here goes through block application (UpdateTreis): the exit's expiry, the rewind, the void
    /// and the second expiry.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static decimal VaultLocksHold(string vault) =>
            VBTCBridgeLockState.GetCollection().Find(x => x.SmartContractUID == vault).Sum(x => x.RemainingAmount);

        /// <param name="takeover">The voided part waits for its voiding spend's burial and then fails by expiry (the devnet's
        /// rules, Globals.ExitPartTakeoverHeight); or it gives back its locks as it is voided.</param>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AGiveBackIsNotMovedOntoAPaidExitsLock_SoARewindAndVoidOfThatExitLeaveThePoolWhole(bool takeover)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.BridgeVoidKeepsLocksHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            try
            {
                // The rules live on the devnet for these paths.
                Globals.ExitPartTakeoverHeight = takeover ? 1 : long.MaxValue;
                Globals.BridgeVoidKeepsLocksHeight = 1;
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1);
                var witness = await CreateVault(H1 + 2); // its deposits only move the Bitcoin view on
                var coin = await Deposit(vault.Script, 1_000_000);
                var paidLock = await Lock(vault.Uid, 0.004M);
                var small = await Lock(vault.Uid, 0.0006M);
                var locked = VaultLocksHold(vault.Uid);

                // An exit draws half of one lock, is pinned on the vault's coin, and Bitcoin shows it paid.
                var paid = NewBurn();
                await Mine(Exit(paid, BtcDest, (paidLock, vault.Uid, 0.002M)));
                var beforePaid = _btc.Tip;
                await SignAndConfirm(Part(paid, vault.Uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, Part(paid, vault.Uid).State);
                Assert.True(Record(paid).IsComplete);
                await Mine(Request(vault.Uid, 0.001M)); // holds the change coin, so the next exit is never pinned

                // A second exit draws a little of the other lock, a pool unlock draws the rest, and the exit expires.
                var expiring = NewBurn();
                await Apply(Tip + 1, Exit(expiring, BtcDest, (small, vault.Uid, 0.00005M)));
                var expiringMined = Tip;
                await Apply(Tip + 1, SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = _holder.Address,
                    TotalAmount = 0.00055M, TotalAmountSats = 55_000L,
                    Allocations = new List<PoolUnlockAllocation> { new() { LockId = small, SmartContractUID = vault.Uid, UnlockAmount = 0.00055M } },
                }, free: true));
                Assert.True(VBTCBridgeLockState.GetByLockId(small)!.IsUnlocked);
                Globals.BridgeGiveBackMinimumHeight = expiringMined + 1;
                await Apply(expiringMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(expiring).BtcTxHash);
                var paidLockDrawnAfterExpiry = VBTCBridgeLockState.GetByLockId(paidLock)!.UnlockedAmount;

                // Bitcoin drops the paid exit's transaction; the vault's coin is then spent elsewhere, voiding its part.
                await Reorganise(beforePaid);
                Assert.Equal(VaultWithdrawalState.Pinned, Part(paid, vault.Uid).State);
                Assert.False(Record(paid).IsComplete);
                await Report(_btc.Mine(Pay(new[] { new OutPoint(coin.GetHash(), 0) }, (Elsewhere(), 990_000))));
                if (takeover)
                {
                    Assert.Equal(VaultWithdrawalState.Waiting, Part(paid, vault.Uid).State);
                    // Once the voiding spend is buried and the vault has no coin to pay it, the exit fails and gives back its draw.
                    await Deposit(witness.Script, 100_000);
                    await Deposit(witness.Script, 100_000);
                    await Apply(Tip + 1);
                }
                else Assert.Equal(VaultWithdrawalState.Void, Part(paid, vault.Uid).State);
                Assert.StartsWith("FAILED:", Record(paid).BtcTxHash);

                // Both exits gave back all they drew: the locks hold all that was locked less the pool unlock paid on VFX.
                Assert.Equal(locked - 0.00055M, VaultLocksHold(vault.Uid));
                Assert.Equal(0.002M, paidLockDrawnAfterExpiry);                       // the small give-back did not land here
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(paidLock)!.UnlockedAmount);
            }
            finally
            {
                (Globals.ExitPartTakeoverHeight, Globals.BridgeVoidKeepsLocksHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }

        /// <summary>
        /// An exit's sender can choose its allocations: exit E draws a little of two locks of a vault (and part of a lock on a
        /// second vault whose coin is held, so E is never pinned), and a second exit draws the rest of both locks and is paid
        /// by Bitcoin. No lock of the vault is then free of an exit able to give back. From the height E's give-backs still
        /// go together to one of its own locks, so one lock, not two, reopens below the minimum; below it each reopens with
        /// its own. A Bitcoin rewind then unsettles the paid exit and a spend voids it: it fails and gives back all it drew,
        /// finds less drawn on the lock that took E's give-backs than it returns there, and passes the rest to the other lock.
        /// The vault's locks hold all that was locked throughout.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitWhoseLocksAPaidExitAlsoDrew_ReopensAtMostOneBelowTheMinimum_AndARewindAndVoidLeaveThePoolWhole(bool fromTheHeight)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.BridgeVoidKeepsLocksHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            try
            {
                Globals.ExitPartTakeoverHeight = 1;
                Globals.BridgeVoidKeepsLocksHeight = 1;
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1);
                var held = await CreateVault(H1 + 2);
                var witness = await CreateVault(H1 + 3);
                var coin = await Deposit(vault.Script, 1_000_000);
                await Deposit(held.Script, 1_000_000);
                var locks = new[] { await Lock(vault.Uid, 0.0006M), await Lock(vault.Uid, 0.0006M) };
                var heldLock = await Lock(held.Uid, 0.001M);
                await Mine(Request(held.Uid, 0.001M)); // holds the second vault's only coin: E is never pinned
                var locked = VaultLocksHold(vault.Uid);

                var e = NewBurn();
                await Apply(Tip + 1, Exit(e, BtcDest, (locks[0], vault.Uid, 0.00002M), (locks[1], vault.Uid, 0.00002M), (heldLock, held.Uid, 0.0005M)));
                var eMined = Tip;
                var paid = NewBurn();
                await Mine(Exit(paid, BtcDest, locks.Select(l => (l, vault.Uid, 0.00058M)).ToArray()));
                var beforePaid = _btc.Tip;
                await SignAndConfirm(Part(paid, vault.Uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, Part(paid, vault.Uid).State);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(e, vault.Uid).State);
                Assert.All(locks, l => Assert.True(VBTCBridgeLockState.GetByLockId(l)!.IsUnlocked));

                Globals.BridgeGiveBackMinimumHeight = fromTheHeight ? eMined + 1 : long.MaxValue;
                await Apply(eMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(e).BtcTxHash);
                Assert.Equal(fromTheHeight ? 1 : 2, OpenLocksBelowTheMinimum(vault.Uid));
                Assert.Equal(locked - 0.00116M, VaultLocksHold(vault.Uid));                     // E's 0.00004 back, the paid 0.00116 out
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(heldLock)!.UnlockedAmount);  // the other vault's lock given back whole

                // Bitcoin drops the paid exit's transaction; the vault's coin is then spent elsewhere, voiding its part.
                await Reorganise(beforePaid);
                Assert.Equal(VaultWithdrawalState.Pinned, Part(paid, vault.Uid).State);
                await Report(_btc.Mine(Pay(new[] { new OutPoint(coin.GetHash(), 0) }, (Elsewhere(), 990_000))));
                Assert.Equal(VaultWithdrawalState.Waiting, Part(paid, vault.Uid).State);
                await Deposit(witness.Script, 100_000);
                await Deposit(witness.Script, 100_000);
                await Apply(Tip + 1);
                Assert.StartsWith("FAILED:", Record(paid).BtcTxHash);

                Assert.Equal(locked, VaultLocksHold(vault.Uid));
                Assert.All(locks, l => Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(l)!.UnlockedAmount));
                Assert.Equal(0, OpenLocksBelowTheMinimum(vault.Uid));
            }
            finally
            {
                (Globals.ExitPartTakeoverHeight, Globals.BridgeVoidKeepsLocksHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }

        /// <summary>
        /// The same as <see cref="AGiveBackIsNotMovedOntoAPaidExitsLock_SoARewindAndVoidOfThatExitLeaveThePoolWhole"/> with
        /// every exit judged by block validation (VerifyTX) and every part at least the smallest exit part: the expiring exit
        /// draws 0.000095 (just under a position) of each of three locks, 28,500 sats on the vault.
        /// </summary>
        [Fact]
        public async Task AtTheExitMinimums_AGiveBackIsNotMovedOntoAPaidExitsLock_AndARewindAndVoidLeaveThePoolWhole()
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.BridgeVoidKeepsLocksHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            try
            {
                Globals.ExitPartTakeoverHeight = 1;
                Globals.BridgeVoidKeepsLocksHeight = 1;
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1);
                var witness = await CreateVault(H1 + 2);
                var coin = await Deposit(vault.Script, 1_000_000);
                var paidLock = await Lock(vault.Uid, 0.004M);
                var small = new[] { await Lock(vault.Uid, 0.000215M), await Lock(vault.Uid, 0.000215M), await Lock(vault.Uid, 0.000215M) };
                var locked = VaultLocksHold(vault.Uid);

                var paid = NewBurn();
                await Mine(Exit(paid, BtcDest, (paidLock, vault.Uid, 0.002M)));
                var beforePaid = _btc.Tip;
                await SignAndConfirm(Part(paid, vault.Uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, Part(paid, vault.Uid).State);
                await Mine(Request(vault.Uid, 0.001M)); // holds the change coin, so the next exit is never pinned

                var expiring = NewBurn();
                await Mine(Exit(expiring, BtcDest, small.Select(l => (l, vault.Uid, 0.000095M)).ToArray()));
                var expiringMined = Tip;
                await Apply(Tip + 1, PoolUnlock(vault.Uid, small.Select(l => (l, 0.00012M)).ToArray()));
                Globals.BridgeGiveBackMinimumHeight = expiringMined + 1;
                await Apply(expiringMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(expiring).BtcTxHash);
                Assert.Equal(0.002M, VBTCBridgeLockState.GetByLockId(paidLock)!.UnlockedAmount);  // not placed on the paid exit's lock
                Assert.True(OpenLocksBelowTheMinimum(vault.Uid) <= 1);

                await Reorganise(beforePaid);
                await Report(_btc.Mine(Pay(new[] { new OutPoint(coin.GetHash(), 0) }, (Elsewhere(), 990_000))));
                await Deposit(witness.Script, 100_000);
                await Deposit(witness.Script, 100_000);
                await Apply(Tip + 1);
                Assert.StartsWith("FAILED:", Record(paid).BtcTxHash);

                Assert.Equal(locked - 0.00036M, VaultLocksHold(vault.Uid));                         // only the pool unlock left
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(paidLock)!.UnlockedAmount);
            }
            finally
            {
                (Globals.ExitPartTakeoverHeight, Globals.BridgeVoidKeepsLocksHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }

        /// <summary>
        /// A rewind deeper than the window. Exit X is paid by Bitcoin and Bitcoin is reported well past the rewind window
        /// (BtcAttestRules.RewindWindowBlocks, set here to 20 blocks: a rewind deeper than the real 500 would need more than
        /// the 500 headers a rewind may carry, BtcReportVerifier.VerifyRewind). X's lock then counts as one no exit can give
        /// back on, and another exit's small give-back is placed on it. A rewind deeper than the window unsettles X, a spend
        /// voids it, and X fails, giving back all it drew there: its lock has that much less drawn, and passes on what it took
        /// in (VBTCBridgeLockState.MovedInSats). The vault's locks hold all that was locked less the pool unlock.
        /// </summary>
        [Fact]
        public async Task AGiveBackPlacedOnAPaidExitsLockPastTheWindow_IsPassedOn_WhenADeeperRewindUndoesThatPayment()
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.BridgeVoidKeepsLocksHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            BtcAttestRules.RewindWindowBlocksOverride = 20;
            try
            {
                Globals.ExitPartTakeoverHeight = 1;
                Globals.BridgeVoidKeepsLocksHeight = 1;
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1);
                var witness = await CreateVault(H1 + 2);
                var coin = await Deposit(vault.Script, 1_000_000);
                var paidLock = await Lock(vault.Uid, 0.004M);
                var small = await Lock(vault.Uid, 0.0006M);
                var locked = VaultLocksHold(vault.Uid);

                var paid = NewBurn();
                await Mine(Exit(paid, BtcDest, (paidLock, vault.Uid, 0.002M)));
                var beforePaid = _btc.Tip;
                await SignAndConfirm(Part(paid, vault.Uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, Part(paid, vault.Uid).State);
                await Mine(Request(vault.Uid, 0.001M)); // holds the change coin, so the next exit is never pinned
                await PastTheRewindWindow(witness.Script);                           // Bitcoin reported past the window
                Assert.True(BtcAttestStore.GetMeta()!.TipHeight - beforePaid > BtcAttestRules.RewindWindowBlocks);

                var expiring = NewBurn();
                await Apply(Tip + 1, Exit(expiring, BtcDest, (small, vault.Uid, 0.00005M)));
                var expiringMined = Tip;
                await Apply(Tip + 1, PoolUnlock(vault.Uid, (small, 0.00055M)));
                Globals.BridgeGiveBackMinimumHeight = expiringMined + 1;
                await Apply(expiringMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(expiring).BtcTxHash);
                var onPaid = VBTCBridgeLockState.GetByLockId(paidLock)!;
                Assert.Equal(0.002M - 0.00005M, onPaid.UnlockedAmount);                        // placed on the paid exit's lock
                Assert.Equal(5_000, onPaid.MovedInSats);
                Assert.Equal(locked - 0.002M - 0.00055M, VaultLocksHold(vault.Uid));

                // A rewind deeper than the window drops X's payment; a spend voids X, which then fails.
                await Reorganise(beforePaid);
                Assert.Equal(VaultWithdrawalState.Pinned, Part(paid, vault.Uid).State);
                await Report(_btc.Mine(Pay(new[] { new OutPoint(coin.GetHash(), 0) }, (Elsewhere(), 990_000))));
                await Deposit(witness.Script, 100_000);
                await Deposit(witness.Script, 100_000);
                await Apply(Tip + 1);
                Assert.StartsWith("FAILED:", Record(paid).BtcTxHash);

                Assert.Equal(locked - 0.00055M, VaultLocksHold(vault.Uid));                    // nothing lost: only the pool unlock left
                Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(paidLock)!.UnlockedAmount);
                Assert.Equal(0, VBTCBridgeLockState.GetByLockId(paidLock)!.MovedInSats);
                Assert.True(OpenLocksBelowTheMinimum(vault.Uid) <= 1);
            }
            finally
            {
                (Globals.ExitPartTakeoverHeight, Globals.BridgeVoidKeepsLocksHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                BtcAttestRules.RewindWindowBlocksOverride = null;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }
    }
}
