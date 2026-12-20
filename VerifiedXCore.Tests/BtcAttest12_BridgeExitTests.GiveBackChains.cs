using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.BridgeGiveBackMinimumHeight: what a lock took in for other locks (VBTCBridgeLockState.MovedInSats) is
    /// passed on when its own exit later finds less drawn there, through the same placement as any give-back, so a chain of
    /// such moves loses nothing and no pass leaves more than one lock of the vault below the minimum. Driven through
    /// UpdateTreis only; no exit is pinned (the vault's coin is held by a withdrawal), each fails by expiry.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private async Task<string> AnExitThatExpires(string vault, params (string LockId, decimal Amount)[] draws)
        {
            var burn = NewBurn();
            await Apply(Tip + 1, Exit(burn, BtcDest, draws.Select(d => (d.LockId, vault, d.Amount)).ToArray()));
            return burn;
        }

        private async Task Expire(string burn, string vault, long mined, decimal expectedHold)
        {
            await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
            Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
            Assert.True(OpenLocksBelowTheMinimum(vault) <= 1, $"{OpenLocksBelowTheMinimum(vault)} locks below the minimum after {burn}");
            Assert.Equal(expectedHold, VaultLocksHold(vault));
        }

        /// <summary>
        /// E1 draws a little of four locks and part of a fifth; a second exit draws the rest of the first lock, a third the
        /// rest of the second, a pool unlock the rest of the other two. As each exit fails in turn, no pass leaves more than
        /// one lock below the minimum, and the locks hold all that was locked less the pool unlock.
        /// </summary>
        [Fact]
        public async Task ManyLocksAnExitDrewALittleOf_DrawnToTheEndByOthers_NoPassReopensMoreThanOneBelowTheMinimum()
        {
            var prior = (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            try
            {
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var s = new string[4];
                for (var i = 0; i < s.Length; i++) s[i] = await Lock(vault.Uid, 0.0006M);
                var m = await Lock(vault.Uid, 0.002M);
                await Mine(Request(vault.Uid, 0.001M));
                var locked = VaultLocksHold(vault.Uid);

                var e1 = await AnExitThatExpires(vault.Uid, s.Select(l => (l, 0.00002M)).Append((m, 0.001M)).ToArray()); var e1At = Tip;
                var e9 = await AnExitThatExpires(vault.Uid, (s[0], 0.00058M)); var e9At = Tip;
                var e10 = await AnExitThatExpires(vault.Uid, (s[1], 0.00058M)); var e10At = Tip;
                await Apply(Tip + 1, PoolUnlock(vault.Uid, (s[2], 0.00058M), (s[3], 0.00058M)));
                Assert.All(s, l => Assert.True(VBTCBridgeLockState.GetByLockId(l)!.IsUnlocked));
                Globals.BridgeGiveBackMinimumHeight = e1At + 1;

                // Drawn: E1 0.00108, E9 and E10 0.00058 each, the pool unlock 0.00116 (paid out on VFX for good).
                await Expire(e1, vault.Uid, e1At, locked - 0.00116M - 0.00116M);
                await Expire(e9, vault.Uid, e9At, locked - 0.00116M - 0.00058M);
                await Expire(e10, vault.Uid, e10At, locked - 0.00116M);
            }
            finally
            {
                (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }

        /// <summary>
        /// Two hops. E draws a little of locks A and B; E2 draws the rest of A, E3 the rest of B, E4 half of a lock D. E fails:
        /// no lock is free of open exits, so A takes both small give-backs. E2 fails and finds A short by B's: that passes on
        /// to D, the one open lock with room. E3 fails. E4 fails and finds D short by the same amount: it passes on to B, now
        /// free of open exits. Every lock ends with nothing drawn and the locks hold all that was locked.
        /// </summary>
        [Fact]
        public async Task AMovedInAmountPassedOnTwice_IsNeverLost()
        {
            var prior = (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            try
            {
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                string Id(char first) => first + System.Guid.NewGuid().ToString("N");
                var a = await Lock(vault.Uid, 0.0006M, id: Id('a'));
                var b = await Lock(vault.Uid, 0.0006M, id: Id('b'));
                var d = await Lock(vault.Uid, 0.002M, id: Id('d'));
                await Mine(Request(vault.Uid, 0.001M));
                var locked = VaultLocksHold(vault.Uid);

                var e = await AnExitThatExpires(vault.Uid, (a, 0.00002M), (b, 0.00002M)); var eAt = Tip;
                var e2 = await AnExitThatExpires(vault.Uid, (a, 0.00058M)); var e2At = Tip;
                var e3 = await AnExitThatExpires(vault.Uid, (b, 0.00058M)); var e3At = Tip;
                var e4 = await AnExitThatExpires(vault.Uid, (d, 0.001M)); var e4At = Tip;
                Globals.BridgeGiveBackMinimumHeight = eAt + 1;

                // Drawn: E 0.00004, E2 and E3 0.00058 each, E4 0.001.
                await Expire(e, vault.Uid, eAt, locked - 0.00216M);
                Assert.Equal(0.00002M, VBTCBridgeLockState.GetByLockId(a)!.MovedInSats / 100_000_000M);
                await Expire(e2, vault.Uid, e2At, locked - 0.00158M);
                Assert.Equal(2_000, VBTCBridgeLockState.GetByLockId(d)!.MovedInSats);        // the first hop
                await Expire(e3, vault.Uid, e3At, locked - 0.001M);
                await Expire(e4, vault.Uid, e4At, locked);                                     // the second hop, nothing lost
                Assert.All(new[] { a, b, d }, l => Assert.Equal(0M, VBTCBridgeLockState.GetByLockId(l)!.UnlockedAmount));
            }
            finally
            {
                (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }
    }
}
