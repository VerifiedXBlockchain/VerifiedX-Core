using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VaultFeesBookedHeight the Bitcoin fees of a vault's sweeps fall on its owner, not on its holders: the owner's
    /// spendable figure keeps them back while the sweep is fixed or still to be fixed, so the owner cannot spend them first
    /// and leave every later payment cut. And an exit part whose transaction paid its own vault has that fee booked and
    /// taken off what it gives back (its lock, its burner's refund), not left on the owner.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private static decimal Btc(long sats) => sats / 100_000_000M;

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASweepsFee_IsKeptBackFromTheOwnersFigure_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.VaultFeesBookedHeight;
            Globals.VaultFeesBookedHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                var (vault, _, _) = await ReKeyedWithCoinsUnderTheOldKey();
                var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
                var fee = sweep.Pins.Last(p => !p.Dead).FeeSats;
                Assert.Equal(fromTheHeight ? fee : 0, BtcWithdrawals.SweepFeesAhead(vault) * (fromTheHeight ? 1 : 0));
                Assert.Equal(0.002M - (fromTheHeight ? Btc(fee) : 0M), await Spendable(vault, Minter));

                // Once the sweep is paid the fee has left the vault and nothing is kept back: the owner's figure is where it was.
                await SignAndConfirm(sweep.Pins.Last(p => !p.Dead));
                Assert.Equal(0, BtcWithdrawals.SweepFeesAhead(vault));
                Assert.Equal(0.002M - Btc(fee), await Spendable(vault, Minter));
            }
            finally { Globals.VaultFeesBookedHeight = prior; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AKeyDueForReplacement_KeepsBackTheFeeOfSweepingItsCoins_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.VaultFeesBookedHeight;
            Globals.VaultFeesBookedHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                var (vault, _, _, _) = await DueWithCeremonies(1);
                var oneCoin = BtcCanonicalWithdrawal.VSize(1) * BtcWithdrawals.SweepFeeRate;
                Assert.Equal(oneCoin, BtcWithdrawals.SweepFeesAhead(vault));
                Assert.Equal(0.002M - (fromTheHeight ? Btc(oneCoin) : 0M), await Spendable(vault, Minter));
            }
            finally { Globals.VaultFeesBookedHeight = prior; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnExitPartPaidToItsOwnVault_HasItsFeeBookedAndTakenOffWhatItGivesBack_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.VaultFeesBookedHeight);
            (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight) = (H1, H1, H1);
            Globals.VaultFeesBookedHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                await WithATwoVaultExitToTheNextKey(true, async e =>
                {
                    BtcAttestRules.ExitReopenBurialBlocksOverride = 0; // reset in Dispose
                    await SignAndConfirm(e.YPin);
                    var ownerBefore = await Spendable(e.X, Minter);
                    await SignAndConfirm(e.XPin);                                            // pays X's own new key
                    var fee = e.XPin.FeeSats;
                    Assert.True(fee > 0);
                    var x = Part(e.XRef);
                    Assert.Equal(VaultWithdrawalState.Void, x.State);
                    var refund = VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(e.Burn, e.X))!;
                    var xLock = VBTCBridgeLockState.GetByLockId(e.XLock)!;
                    if (fromTheHeight)
                    {
                        Assert.Equal(fee, x.OwnVaultFeeSats);
                        Assert.Equal(fee, BtcAttestStore.Total(e.X).SettledExitSats);       // booked: the owner does not bear it
                        // Its change went back to X's replaced key and is fixed on a sweep, whose fee is kept back: less that, the
                        // owner's figure is where it was.
                        Assert.Equal(ownerBefore, await Spendable(e.X, Minter) + Btc(BtcWithdrawals.SweepFeesAhead(e.X)));
                        Assert.Equal(200_000 - fee, xLock.RemainingAmountSats);              // the lock comes back less the fee
                        Assert.Equal(200_000 - fee, refund.AmountSats);                      // and so does the burner's refund
                    }
                    else
                    {
                        Assert.Equal(0, BtcAttestStore.Total(e.X).SettledExitSats);
                        Assert.Equal(ownerBefore - Btc(fee), await Spendable(e.X, Minter));  // the owner bore it
                        Assert.Equal(200_000, xLock.RemainingAmountSats);
                        Assert.Equal(200_000, refund.AmountSats);
                    }
                }, burner: Burner549);
            }
            finally { (Globals.ExitPartTakeoverHeight, Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.VaultFeesBookedHeight) = prior; }
        }
    }
}
