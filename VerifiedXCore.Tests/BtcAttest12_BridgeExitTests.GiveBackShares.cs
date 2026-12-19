using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A share of a vault's shortfall paid back on the locks of a settled exit part, after another exit's give-backs were
    /// placed on those locks (Globals.BridgeGiveBackMinimumHeight): the share is refunded to the burner in full and given
    /// back on the vault's locks, what the locks took in for others going back to those others. Below the height each lock
    /// gives back what it has drawn now and the rest lapses, as before. Driven through VerifyTX and UpdateTreis only: the
    /// exits are judged as block validation judges them, with parts of at least the smallest exit part.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>
        /// Seven locks of 0.000215 on a vault holding a third of what it owes. Exit E draws 0.000095 of each (and part of a
        /// lock on a vault whose coin is held, so it is never pinned); exit S, naming its burner, draws the other 0.00012 of
        /// each, is pinned owing about two thirds of its part as the vault's shortfall share, and is paid. E then expires: its
        /// seven give-backs are each too small to reopen their lock, and every lock is drawn by S, so they fill E's own locks in
        /// turn. Returns S's burn, the vault and its locks, the vault's lock total after E's expiry, and the dropped deposit.
        /// </summary>
        private async Task<(string Settled, string Vault, string[] Locks, decimal LocksHold, NBitcoin.Transaction Dropped)> ASharePartWhoseLocksTookAnotherExitsGiveBacks(bool fromTheHeight)
        {
            Globals.VaultShortfallSharedFromStartHeight = 1;
            Globals.ExitPartRefundHeight = H1 + 1;                     // the exit names the Base address that burned
            Globals.ExitShareGivenBackHeight = 1;
            Globals.VaultRemainderMinimumHeight = 1;
            Globals.BridgeAllocationsDrawnHeight = 1;
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            await Start();
            var vault = await CreateVault(H1 + 1);
            var held = await CreateVault(H1 + 2);
            var witness = await CreateVault(H1 + 3);
            _paidVault = witness.Script;

            // The vault holds 100,000 sats against 300,000 owed: 120,000 to the holder, 150,500 locked, the rest its owner's.
            await Deposit(vault.Script, 100_000);
            var dropped = Pay(vault.Script, 200_000);
            var droppedAt = _btc.Mine(dropped);
            await Report(droppedAt);
            await Mine(Transfer(vault.Uid, 0.0012M));
            var locks = new string[7];
            for (var i = 0; i < locks.Length; i++) locks[i] = await Lock(vault.Uid, 0.000215M);
            await Reorganise(droppedAt - 1);
            await Deposit(held.Script, 1_000_000);
            var heldLock = await Lock(held.Uid, 0.001M);
            await Mine(Request(held.Uid, 0.001M)); // holds the second vault's only coin: E is never pinned

            var e = NewBurn();
            await Mine(Exit(e, BtcDest, locks.Select(l => (l, vault.Uid, 0.000095M)).Append((heldLock, held.Uid, 0.0005M)).ToArray()));
            var eMined = Tip;
            var settled = NewBurn();
            await Mine(ExitWithBurner(settled, locks.Select(l => (l, vault.Uid, 0.00012M)).ToArray()));
            Assert.True(Part(settled, vault.Uid).ShortfallShareSats > 50_000);
            await SignAndConfirm(Part(settled, vault.Uid).Pins[0]);
            Assert.Equal(VaultWithdrawalState.Settled, Part(settled, vault.Uid).State);
            Assert.Equal(VaultWithdrawalState.Waiting, Part(e, vault.Uid).State);

            Globals.BridgeGiveBackMinimumHeight = fromTheHeight ? eMined + 1 : long.MaxValue;
            await Apply(eMined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
            Assert.StartsWith("FAILED:expired@", Record(e).BtcTxHash);
            Assert.True(OpenLocksBelowTheMinimum(vault.Uid) <= (fromTheHeight ? 1 : 7));
            return (settled, vault.Uid, locks, VaultLocksHold(vault.Uid), dropped);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AShareOwedOnLocksThatTookAnotherExitsGiveBacks_IsRefundedInFull_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.VaultShortfallSharedFromStartHeight, Globals.ExitShareGivenBackHeight, Globals.VaultRemainderMinimumHeight, Globals.BridgeAllocationsDrawnHeight);
            try
            {
                var (settled, vault, locks, locksHold, dropped) = await ASharePartWhoseLocksTookAnotherExitsGiveBacks(fromTheHeight);
                var owed = Part(settled, vault).ShareReturnSats;
                Assert.True(owed > 50_000);

                // The dropped deposit confirms again and is buried: the vault holds more than it owes, and the share is paid back.
                await Report(_btc.Mine(dropped));
                for (var i = 0; i < 6; i++) await Deposit(_paidVault, 10_000);
                await AdvanceTo(Looks(Tip + 1));

                var part = Part(settled, vault);
                Assert.True(part.ShareReturnedAtVfxHeight > 0);
                var refunded = VBTCBridgeRefundState.Get(BtcWithdrawals.ShareRefundId(settled, vault))!.AmountSats;
                Assert.All(locks, l => Assert.True(VBTCBridgeLockState.GetByLockId(l)!.UnlockedAmountSats >= 0));
                if (fromTheHeight)
                {
                    Assert.Equal(owed, refunded);                                          // the burner gets all of it
                    Assert.Equal(owed, BtcWithdrawals.ShareGivenBackSats(part));
                    Assert.Equal(locksHold + owed / 100_000_000M, VaultLocksHold(vault)); // and the locks back exactly that
                }
                else
                {
                    Assert.True(refunded <= owed);                                        // as before: what the locks could take
                    Assert.Equal(locksHold + refunded / 100_000_000M, VaultLocksHold(vault));
                }
            }
            finally
            {
                (Globals.VaultShortfallSharedFromStartHeight, Globals.ExitShareGivenBackHeight, Globals.VaultRemainderMinimumHeight, Globals.BridgeAllocationsDrawnHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
                BtcAttestRules.ShareReturnBlocksOverride = null;
                ResetPartRefundGlobals();
            }
        }
    }
}
