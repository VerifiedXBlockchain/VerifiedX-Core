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
    /// Which exits count as able to give back (VBTCBridgeLockState.DrawnByReversibleExits): a part settled by a Bitcoin
    /// spend within BtcAttestRules.RewindWindowBlocks of the attested tip still counts; one past it does not. So an exit
    /// that drew on every lock of a vault stops ruling them out once its payment is past the window, and another exit's
    /// small give-backs go to one of those open locks again instead of reopening a lock below the minimum. Neither way is
    /// a closed lock of another owner reopened, nor a blacklisted lock given anything. Driven through UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SmallGiveBacks_GoToAnOpenLockAPaidExitDrew_OnceItsPaymentIsPastTheRewindWindow(bool pastTheWindow)
        {
            var prior = (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            try
            {
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                BtcAttestRules.RewindWindowBlocksOverride = pastTheWindow ? 1 : null;
                await Start();
                var vault = await CreateVault(H1 + 1);
                var held = await CreateVault(H1 + 2);
                await Deposit(vault.Script, 1_000_000);
                await Deposit(held.Script, 1_000_000);
                var locks = new[] { await Lock(vault.Uid, 0.0006M), await Lock(vault.Uid, 0.0006M) };
                var open = await Lock(vault.Uid, 0.002M);
                var closed = await Lock(vault.Uid, 0.0005M);
                var heldLock = await Lock(held.Uid, 0.001M);
                await Mine(Request(held.Uid, 0.001M)); // holds the second vault's only coin: E is never pinned
                // Another owner's lock, drawn whole by a pool unlock: closed, with all of it drawn.
                await Apply(Tip + 1, PoolUnlock(vault.Uid, (closed, 0.0005M)));

                var e = NewBurn();
                await Apply(Tip + 1, Exit(e, BtcDest, (locks[0], vault.Uid, 0.00002M), (locks[1], vault.Uid, 0.00002M), (heldLock, held.Uid, 0.0005M)));
                var eMined = Tip;
                var paid = NewBurn();
                await Mine(Exit(paid, BtcDest, (locks[0], vault.Uid, 0.00058M), (locks[1], vault.Uid, 0.00058M), (open, vault.Uid, 0.001M)));
                await SignAndConfirm(Part(paid, vault.Uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, Part(paid, vault.Uid).State);
                var before = VaultLocksHold(vault.Uid);

                Globals.BridgeGiveBackMinimumHeight = eMined + 1;
                await Apply(eMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(e).BtcTxHash);
                if (pastTheWindow)
                {
                    Assert.Equal(0.001M - 0.00004M, VBTCBridgeLockState.GetByLockId(open)!.UnlockedAmount); // the open lock took both
                    Assert.All(locks, l => Assert.True(VBTCBridgeLockState.GetByLockId(l)!.IsUnlocked));
                    Assert.Equal(0, OpenLocksBelowTheMinimum(vault.Uid));
                }
                else
                {
                    Assert.Equal(0.001M, VBTCBridgeLockState.GetByLockId(open)!.UnlockedAmount);           // ruled out: the paid exit can still give back
                    Assert.Equal(1, OpenLocksBelowTheMinimum(vault.Uid));                                // one of E's own locks holds both
                }
                var third = VBTCBridgeLockState.GetByLockId(closed)!;
                Assert.True(third.IsUnlocked);                                                          // never reopened
                Assert.Equal(0.0005M, third.UnlockedAmount);
                Assert.Equal(before + 0.00004M, VaultLocksHold(vault.Uid));
            }
            finally
            {
                (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                BtcAttestRules.RewindWindowBlocksOverride = null;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }

        /// <summary>
        /// A share paid back before Globals.ExitShareGivenBackHeight left no record on its lock, so when Bitcoin later undoes
        /// the part's payment and the part is refunded by rule, it gives back all it drew there: more than the lock has drawn
        /// by the share. That surplus was never placed by a give-back, so it is clamped on its lock as before, not passed to the
        /// vault's other locks: the open lock a pool unlock drew is left as it was.
        /// </summary>
        [Fact]
        public async Task AGiveBackBeyondWhatItsLockHolds_NotRecordedAsMovedIn_IsClamped_NotSpreadToOtherLocks()
        {
            var priorShortfall = Globals.VaultShortfallSharedFromStartHeight;
            var priorGivenBack = Globals.ExitShareGivenBackHeight;
            var priorVoidKeeps = Globals.BridgeVoidKeepsLocksHeight;
            Globals.BridgeVoidKeepsLocksHeight = 1;                    // a voided part gives its locks back for use
            Globals.VaultShortfallSharedFromStartHeight = 1;
            Globals.ExitPartRefundHeight = H1 + 1;
            Globals.ExitShareGivenBackHeight = long.MaxValue;          // the share leaves no record on its lock
            Globals.BridgeGiveBackMinimumHeight = H1;
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            BtcAttestRules.ExitReopenBurialBlocksOverride = 1;
            BtcAttestRules.ExitPartRefundBlocksOverride = 1;
            try
            {
                await Start();
                var paid = await CreateVault(H1 + 1);
                var shortVault = await CreateVault(H1 + 2);
                _paidVault = paid.Script;
                _unpaidVault = shortVault.Script;
                await Deposit(paid.Script, 1_000_000);
                var paidLock = await Lock(paid.Uid, 0.004M);
                var held = await Deposit(shortVault.Script, 200_000);
                var dropped = Pay(shortVault.Script, 100_000);
                var droppedAt = _btc.Mine(dropped);
                await Report(droppedAt);
                await Mine(Transfer(shortVault.Uid, 0.0015M));
                var shortLock = await Lock(shortVault.Uid, 0.001M);
                var other = await Lock(shortVault.Uid, 0.0005M);
                await Apply(Tip + 1, PoolUnlock(shortVault.Uid, (other, 0.0002M)));  // open, 0.0002 drawn by a pool unlock
                await Reorganise(droppedAt - 1);

                var burn = NewBurn();
                await Mine(ExitWithBurner(burn, (paidLock, paid.Uid, 0.004M), (shortLock, shortVault.Uid, 0.001M)));
                await SignAndConfirm(Part(burn, paid.Uid).Pins[0]);
                var settledAt = _btc.Mine(NBitcoin.Transaction.Parse(Part(burn, shortVault.Uid).Pins[0].TxHex, NBitcoin.Network.Main));
                await Report(settledAt);
                var share = Part(burn, shortVault.Uid).ShareReturnSats;
                Assert.True(share > 0);

                await Report(_btc.Mine(dropped));
                for (var i = 0; i < 6; i++) await Deposit(paid.Script, 10_000);
                await AdvanceTo(Looks(Tip + 1));
                Assert.True(Part(burn, shortVault.Uid).ShareReturnedAtVfxHeight > 0);
                Assert.Equal(0, BtcWithdrawals.ShareGivenBackSats(Part(burn, shortVault.Uid)));  // no record
                Assert.Equal(100_000 - share, VBTCBridgeLockState.GetByLockId(shortLock)!.UnlockedAmountSats);

                await Reorganise(settledAt - 1);
                await Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(held, 0) }, (Elsewhere(), 199_000))));
                await PastTheBurialAndTheWait();
                Assert.Equal(VaultWithdrawalState.Void, Part(burn, shortVault.Uid).State);

                Assert.Equal(0, VBTCBridgeLockState.GetByLockId(shortLock)!.UnlockedAmountSats);  // given back, the surplus clamped
                Assert.Equal(20_000, VBTCBridgeLockState.GetByLockId(other)!.UnlockedAmountSats); // nothing spread here
            }
            finally
            {
                Globals.VaultShortfallSharedFromStartHeight = priorShortfall;
                Globals.ExitShareGivenBackHeight = priorGivenBack;
                Globals.BridgeVoidKeepsLocksHeight = priorVoidKeeps;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
                BtcAttestRules.ShareReturnBlocksOverride = null;
                ResetPartRefundGlobals();
            }
        }

        /// <summary>
        /// A lock blacklisted when an exit drawing it was voided (below Globals.BridgeVoidKeepsLocksHeight, as older builds
        /// did) still has a pool unlock's draw on it. Later passes whose small give-backs find no lock free of open exits,
        /// and whose excess is passed on, never place anything on it.
        /// </summary>
        [Fact]
        public async Task ABlacklistedLock_IsGivenNothingByAnotherExitsGiveBacks()
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            try
            {
                Globals.ExitPartTakeoverHeight = long.MaxValue;   // a voided part gives its locks back at once
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1);
                var coin = await Deposit(vault.Script, 1_000_000);
                var blacklisted = await Lock(vault.Uid, 0.002M);
                var locks = new[] { await Lock(vault.Uid, 0.0006M), await Lock(vault.Uid, 0.0006M) };
                await Apply(Tip + 1, PoolUnlock(vault.Uid, (blacklisted, 0.001M)));
                var voided = NewBurn();
                await Mine(Exit(voided, BtcDest, (blacklisted, vault.Uid, 0.0005M)));
                await Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(coin.GetHash(), 0) }, (Elsewhere(), 990_000))));
                var row = VBTCBridgeLockState.GetByLockId(blacklisted)!;
                Assert.True(row.IsBlacklisted);
                Assert.Equal(0.001M, row.UnlockedAmount);

                // No coin: neither exit below is pinned. The second draws the rest of the first's locks.
                var first = NewBurn();
                await Apply(Tip + 1, Exit(first, BtcDest, locks.Select(l => (l, vault.Uid, 0.00002M)).ToArray()));
                var firstMined = Tip;
                var second = NewBurn();
                await Apply(Tip + 1, Exit(second, BtcDest, locks.Select(l => (l, vault.Uid, 0.00058M)).ToArray()));
                var secondMined = Tip;
                Globals.BridgeGiveBackMinimumHeight = firstMined + 1;
                await Apply(firstMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                await Apply(secondMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(second).BtcTxHash);

                Assert.All(locks, l => Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(l)!.UnlockedAmount));
                row = VBTCBridgeLockState.GetByLockId(blacklisted)!;
                Assert.True(row.IsBlacklisted);
                Assert.Equal(0.001M, row.UnlockedAmount);                                 // nothing placed on it
                Assert.Null(row.MovedIn);
            }
            finally
            {
                (Globals.ExitPartTakeoverHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }
    }
}
