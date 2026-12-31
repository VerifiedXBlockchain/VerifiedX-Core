using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task SweepTurn_ARekeyAndALaterReportBothWaitForTheRetryBlock()
        {
            var heights = (Globals.CoinsInValueOrderHeight, Globals.SweepsInTurnHeight);
            try
            {
                Globals.CoinsInValueOrderHeight = Globals.SweepsInTurnHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                var first = await Deposit(vault.Script, 100_000);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
                await Mine(RekeyTx(vault.Uid, ceremony.Proof));
                VaultWithdrawalRow[] Fixed() => BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned)
                    .Where(w => w.IsSweep).OrderBy(w => w.RequestVfxHeight).ToArray();
                long NextTurn() => Tip + BtcAttestRules.TakeRetryBlocks - Tip % BtcAttestRules.TakeRetryBlocks;
                Assert.Empty(Fixed());
                await AdvanceTo(NextTurn());
                var sweep = Assert.Single(Fixed());
                Assert.Equal(Tip, sweep.RequestVfxHeight);
                Assert.Equal(BtcAttestStore.OutpointKey(first.GetHash().ToString(), 0), Assert.Single(Assert.Single(sweep.Pins).Inputs));

                var later = await Deposit(vault.Script, 150_000);
                Assert.Single(Fixed());
                await AdvanceTo(NextTurn());
                var both = Fixed();
                Assert.Equal(2, both.Length);
                Assert.Equal(Tip, both[1].RequestVfxHeight);
                Assert.Equal(BtcAttestStore.OutpointKey(later.GetHash().ToString(), 0), Assert.Single(Assert.Single(both[1].Pins).Inputs));
            }
            finally { (Globals.CoinsInValueOrderHeight, Globals.SweepsInTurnHeight) = heights; }
        }

        [Fact]
        public async Task SweepTurn_StillTakesAnOldPaymentAtTwiceItsRateWhenItStops()
        {
            var heights = (Globals.CoinsInValueOrderHeight, Globals.SweepsInTurnHeight);
            try
            {
                Globals.CoinsInValueOrderHeight = Globals.SweepsInTurnHeight = 1;
                await AWithdrawalOnTheOldKeyThatNeverConfirms_GivesItsCoinsToASweep();
            }
            finally { (Globals.CoinsInValueOrderHeight, Globals.SweepsInTurnHeight) = heights; }
        }
    }
}
