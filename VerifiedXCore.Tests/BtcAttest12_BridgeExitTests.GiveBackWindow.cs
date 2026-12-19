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
    /// drew on an open lock stops ruling it out once its payment is past the window (Bitcoin reported past it), and another
    /// exit's small give-backs go to that open lock again instead of reopening one of their own locks below the minimum. Neither way is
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
                await Start();
                var vault = await CreateVault(H1 + 1);
                var held = await CreateVault(H1 + 2);
                var witness = await CreateVault(H1 + 3);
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
                await Apply(Tip + 1, PoolUnlock(vault.Uid, locks.Select(l => (l, 0.00058M)).ToArray())); // the rest of E's locks
                await Mine(Exit(paid, BtcDest, (open, vault.Uid, 0.001M)));
                await SignAndConfirm(Part(paid, vault.Uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, Part(paid, vault.Uid).State);
                if (pastTheWindow) await PastTheRewindWindow(witness.Script);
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
                    Assert.Equal(0.001M, VBTCBridgeLockState.GetByLockId(open)!.UnlockedAmount);           // ruled out first: the paid exit can still give back
                    Assert.Equal(1, OpenLocksBelowTheMinimum(vault.Uid));                                // one of E's own locks, free of such exits, holds both
                }
                var third = VBTCBridgeLockState.GetByLockId(closed)!;
                Assert.True(third.IsUnlocked);                                                          // never reopened
                Assert.Equal(0.0005M, third.UnlockedAmount);
                Assert.Equal(before + 0.00004M, VaultLocksHold(vault.Uid));
            }
            finally
            {
                (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }

        /// <summary>
        /// A share paid back before Globals.ExitShareGivenBackHeight left no record on its lock, so when Bitcoin later undoes
        /// the part's payment and the part is refunded by rule, it asks to give back all it drew there: more than it still has
        /// drawn by the share. What one exit gives back on a vault is held to what it drew there less what it gave back
        /// (BtcWithdrawals.OutstandingOnVaults): the surplus is clamped, the vault's lock total rises by what the part still
        /// had drawn and no more, and nothing is spread to the vault's other locks. With the part on two locks the surplus comes
        /// off the last of them.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AGiveBackBeyondWhatItsLockHolds_NotRecordedAsMovedIn_IsClamped_NotSpreadToOtherLocks(bool onTwoLocks)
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
                var shortLocks = onTwoLocks
                    ? new[] { await Lock(shortVault.Uid, 0.0005M), await Lock(shortVault.Uid, 0.0005M) }
                    : new[] { await Lock(shortVault.Uid, 0.001M) };
                var other = await Lock(shortVault.Uid, 0.0005M);
                await Apply(Tip + 1, PoolUnlock(shortVault.Uid, (other, 0.0002M)));  // open, 0.0002 drawn by a pool unlock
                await Reorganise(droppedAt - 1);

                var burn = NewBurn();
                await Mine(ExitWithBurner(burn, shortLocks.Select(l => (l, shortVault.Uid, 0.001M / shortLocks.Length)).Prepend((paidLock, paid.Uid, 0.004M)).ToArray()));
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
                Assert.Equal(100_000 - share, shortLocks.Sum(l => VBTCBridgeLockState.GetByLockId(l)!.UnlockedAmountSats));

                await Reorganise(settledAt - 1);
                await Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(held, 0) }, (Elsewhere(), 199_000))));
                var holdBefore = VaultLocksHold(shortVault.Uid);
                await PastTheBurialAndTheWait();
                Assert.Equal(VaultWithdrawalState.Void, Part(burn, shortVault.Uid).State);

                Assert.All(shortLocks, l => Assert.Equal(0, VBTCBridgeLockState.GetByLockId(l)!.UnlockedAmountSats)); // given back, the surplus clamped
                Assert.Equal(20_000, VBTCBridgeLockState.GetByLockId(other)!.UnlockedAmountSats); // nothing spread here
                // The vault's locks gained what the part still had drawn, not the share counted twice.
                Assert.Equal(holdBefore + (100_000 - share) / 100_000_000M, VaultLocksHold(shortVault.Uid));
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
                Assert.Equal(0, row.MovedInSats);
            }
            finally
            {
                (Globals.ExitPartTakeoverHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }

        /// <summary>
        /// A settled exit that still owes back a share of its vault's shortfall keeps its locks ruled out as takers however old
        /// its payment: its share is given back on them when the vault can pay it. Bitcoin is reported past the rewind window;
        /// another exit's small give-back then goes to its own lock, not to the open lock the paid exit drew.
        /// </summary>
        [Fact]
        public async Task APaidExitStillOwingAShare_KeepsItsLocksRuledOut_PastTheRewindWindow()
        {
            var prior = (Globals.VaultShortfallSharedFromStartHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            Globals.VaultShortfallSharedFromStartHeight = 1;
            Globals.ExitPartRefundHeight = H1 + 1;
            Globals.BridgeAllocationsDrawnHeight = 1;
            Globals.VaultRemainderMinimumHeight = 1;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var held = await CreateVault(H1 + 2);
                var witness = await CreateVault(H1 + 3);
                // The vault holds 200,000 sats against 300,000 owed, and the dropped deposit never comes back.
                await Deposit(vault.Script, 200_000);
                var droppedAt = _btc.Mine(Pay(vault.Script, 100_000));
                await Report(droppedAt);
                await Mine(Transfer(vault.Uid, 0.0004M));
                var small = await Lock(vault.Uid, 0.0006M);
                var open = await Lock(vault.Uid, 0.002M);
                await Reorganise(droppedAt - 1);
                await Deposit(held.Script, 1_000_000);
                var heldLock = await Lock(held.Uid, 0.001M);
                await Mine(Request(held.Uid, 0.001M)); // holds the second vault's only coin: E is never pinned

                var e = NewBurn();
                await Apply(Tip + 1, Exit(e, BtcDest, (small, vault.Uid, 0.00002M), (heldLock, held.Uid, 0.0005M)));
                var eMined = Tip;
                await Apply(Tip + 1, PoolUnlock(vault.Uid, (small, 0.00058M)));
                var paid = NewBurn();
                await Mine(ExitWithBurner(paid, (open, vault.Uid, 0.001M)));
                await SignAndConfirm(Part(paid, vault.Uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, Part(paid, vault.Uid).State);
                Assert.True(Part(paid, vault.Uid).ShareReturnSats > 0);
                await PastTheRewindWindow(witness.Script);
                Assert.Equal(0, Part(paid, vault.Uid).ShareReturnedAtVfxHeight);               // still owed

                Globals.BridgeGiveBackMinimumHeight = eMined + 1;
                await Apply(eMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.StartsWith("FAILED:expired@", Record(e).BtcTxHash);
                Assert.Equal(0.001M, VBTCBridgeLockState.GetByLockId(open)!.UnlockedAmount);   // ruled out
                Assert.Equal(0.00002M, VBTCBridgeLockState.GetByLockId(small)!.RemainingAmount); // E's own lock took it
            }
            finally
            {
                (Globals.VaultShortfallSharedFromStartHeight, Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
                ResetPartRefundGlobals();
            }
        }

        /// <summary>
        /// Bitcoin moves on past the rewind window (BtcAttestRules.RewindWindowBlocks) and the validators report it, in
        /// reports of about a hundred headers: small deposits to <paramref name="witness"/>, a vault nothing else uses.
        /// </summary>
        private async Task PastTheRewindWindow(NBitcoin.Script witness)
        {
            var target = BtcAttestStore.GetMeta()!.TipHeight + BtcAttestRules.RewindWindowBlocks + 1;
            while (BtcAttestStore.GetMeta()!.TipHeight < target)
            {
                _btc.MineEmpty(90);
                await Deposit(witness, 10_000);
            }
        }
    }
}
