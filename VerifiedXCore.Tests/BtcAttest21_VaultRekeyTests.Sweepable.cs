using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SweepAndStepAgreeHeight a retired key's coins stop the vault's bridge locks, and keep a sweep fee back from its
    /// owner, only when a sweep could move them (BtcCanonicalWithdrawal.MovableSweeps): a coin of 576 to 2,085 sats alone
    /// under a key is worth its input at 10 sat/vB, but no sweep can pay its fee and an output from it.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private const string HeldUnderRetiredKey = "under its retired key";

        [Fact]
        public void ASweep_MovesALoneCoinOnlyFrom2086Sats_AndSmallCoinsWithLargerOnes()
        {
            Assert.True(BtcCanonicalWithdrawal.WorthItsInput(576, BtcWithdrawals.SweepFeeRate));
            Assert.Empty(BtcCanonicalWithdrawal.MovableSweeps(new[] { 2_085L }, BtcWithdrawals.SweepFeeRate));
            Assert.Equal(new[] { (1, 2_086L) }, BtcCanonicalWithdrawal.MovableSweeps(new[] { 2_086L }, BtcWithdrawals.SweepFeeRate));
            // With a larger coin the small one goes along; a coin not worth its input is left out, as BuildSweep leaves it.
            Assert.Equal(new[] { (2, 101_000L) }, BtcCanonicalWithdrawal.MovableSweeps(new[] { 1_000L, 100_000L, 575L }, BtcWithdrawals.SweepFeeRate));
            // Past MaxInputs the next transaction counts only if it pays for itself.
            var many = Enumerable.Repeat(100_000L, BtcCanonicalWithdrawal.MaxInputs).Append(1_000L).ToList();
            Assert.Equal(new[] { (BtcCanonicalWithdrawal.MaxInputs, 5_000_000L) }, BtcCanonicalWithdrawal.MovableSweeps(many, BtcWithdrawals.SweepFeeRate));
        }

        /// <param name="withMore">3,000 sats more under the key: then its coins pay for their own sweep, and still stop locks.</param>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FromTheHeight_ACoinNoSweepCanMove_UnderAStrandedKey_StopsNoLock_AndKeepsNoFeeBack(bool withMore)
        {
            var prior = (Globals.CoinBacksHeight, Globals.RetiredKeyHealthHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultFeesBookedHeight);
            try
            {
                // Credited as backing, as a coin under a key before it retired is (the coin rule would leave a payment to a
                // retired key out on its own; a withdrawal's change returning to it alone is not).
                Globals.CoinBacksHeight = long.MaxValue;
                Globals.SweepAndStepAgreeHeight = long.MaxValue;
                var (vault, old, stillHere) = await ReKeyedWithCoinsUnderTheOldKey();
                await ConfirmEverySweep(vault);
                Assert.Equal(0, BtcVaultKeys.HeldUnder(BtcAttestStore.ScriptRow(old.ScriptHex)!));

                await Deposit(ScriptOf(old), 1_500);
                Assert.Equal(1_500, BtcVaultKeys.HeldUnder(BtcAttestStore.ScriptRow(old.ScriptHex)!));
                Assert.DoesNotContain(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned), w => w.IsSweep); // no sweep can be built for it

                // Below the height a sweep fee is kept back from the owner for it that no sweep will ever pay; from it, none.
                Globals.VaultFeesBookedHeight = 1;
                Assert.Equal(BtcCanonicalWithdrawal.VSize(1) * BtcWithdrawals.SweepFeeRate, BtcWithdrawals.SweepFeesAhead(vault, null, Tip + 1));
                Globals.SweepAndStepAgreeHeight = Tip + 1;
                Assert.Equal(0, BtcWithdrawals.SweepFeesAhead(vault, null, Tip + 1));
                Globals.SweepAndStepAgreeHeight = long.MaxValue;

                // Before the key strands (a report needs its signers): with more, the sweep moves both and a fee is kept back.
                if (withMore)
                {
                    await Deposit(ScriptOf(old), 3_000);
                    Assert.Contains(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned), w => w.IsSweep);
                }

                Globals.RetiredKeyHealthHeight = Tip + 1;
                await ToNextEpoch(stillHere.Take(2), leaving: stillHere.Skip(2));
                Assert.True(BtcAttestStore.ScriptRow(old.ScriptHex)!.StrandedSinceVfxHeight > 0);

                // Below the height it stops every lock, for good: no sweep takes it, and the key cannot sign.
                await Refused(LockTx(vault), HeldUnderRetiredKey);

                // From the height it does not; Bitcoin a sweep could move still does.
                Globals.SweepAndStepAgreeHeight = Tip + 1;
                if (withMore)
                    await Refused(LockTx(vault), HeldUnderRetiredKey);
                else
                {
                    var (_, why) = await Verify(LockTx(vault), Tip + 1);
                    Assert.DoesNotContain(HeldUnderRetiredKey, why ?? "");
                }
            }
            finally { (Globals.CoinBacksHeight, Globals.RetiredKeyHealthHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultFeesBookedHeight) = prior; }
        }
    }
}
