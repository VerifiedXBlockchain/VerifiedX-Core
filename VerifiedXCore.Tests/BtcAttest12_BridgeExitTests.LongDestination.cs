using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A burn whose destination is longer than any address (Base takes any length past its minimum): to Bitcoin, refunded as a
    /// destination no exit pays; to VFX, a destination that names no VFX address, which no unlock can credit, from
    /// BridgeBurnOutcomeHeight refunded as one no unlock plan pays once its attestation is old enough (a name may be
    /// registered meanwhile). Such a burn was neither paid nor refunded. The casters choose the same reason.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static readonly string OverLong = "bc1q" + new string('q', 200);

        [Fact]
        public async Task ABitcoinExitToAnOverLongDestination_IsRefundedAsUnpayable()
        {
            var prior = (Globals.BridgeUnpayableBurnRefundHeight, Globals.BridgeBurnOutcomeHeight);
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                Globals.BridgeBurnOutcomeHeight = Tip + 1;                                       // a refund is judged on the attested exit
                using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
                const long sats = 400_000;
                var burn = NewBurn();
                await Mine(Attested(new BurnAttestations.Claim
                {
                    BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = sats, Destination = OverLong, Burner = SeatBurner,
                }, Signers.Take(3)));
                Assert.Equal(VBTCBridgeRefundState.UnpayableBtcDestinationReason,
                    BurnExitConsensusService.RefundReasonFor(BtcExitRecord(burn, sats, OverLong), Tip + 1));
                var (ok, why) = await Verify(RefundNaming(burn, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, OverLong), Tip + 1);
                Assert.True(ok, why);
            }
            finally { (Globals.BridgeUnpayableBurnRefundHeight, Globals.BridgeBurnOutcomeHeight) = prior; }
        }

        [Theory]
        [InlineData(false)]   // longer than any address
        [InlineData(true)]    // short, and no address and no registered name
        public async Task FromTheHeight_AnExitToVfxToADestinationNamingNoAddress_IsRefundedOnceItsAttestationIsOldEnough(bool shortName)
        {
            var prior = (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight,
                Globals.UnplannableBurnRefundHeight, Globals.VaultMinimumPositionHeight, Globals.PoolUnlockCreditsAddressHeight);
            Globals.PoolUnlockCreditsAddressHeight = 1;                                          // an unlock credits the address the destination names
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                (Globals.BridgeUnpayableBurnRefundHeight, Globals.UnplannableBurnRefundHeight, Globals.VaultMinimumPositionHeight) = (Tip + 1, Tip + 1, Tip + 1);
                using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
                var destination = shortName ? "no-such-name.vfx" : "x" + new string('y', 200);
                var sats = BridgeBurnRefundRules.SmallestPositionSats * 4;
                var burn = NewBurn();
                await Mine(Attested(new BurnAttestations.Claim
                {
                    BurnHash = burn, BurnType = BurnAttestations.PoolExit, AmountSats = sats, Destination = destination, Burner = SeatBurner,
                }, Signers.Take(3)));
                VerifiedXCore.Models.Transaction Refund() => RefundNaming(burn, sats, VBTCBridgeRefundState.NoUnlockPlanReason, destination);
                BurnExitConsensusService.ProcessedBurnRecord Record() => VfxExitRecord(burn, sats, destination);

                await RefusedInBlock(Refund(), "names the VFX destination");                   // below the height
                Assert.Null(BurnExitConsensusService.RefundReasonFor(Record(), Tip + 1));
                Globals.BridgeBurnOutcomeHeight = Tip + 1;
                Globals.NoPlanRefundWaitBlocks = 3;
                await RefusedInBlock(Refund(), "blocks old");                                    // before the wait
                Assert.Null(BurnExitConsensusService.RefundReasonFor(Record(), Tip + 1));
                for (var i = 0; i < 3; i++) await Apply(Tip + 1);
                var (ok, why) = await Verify(Refund(), Tip + 1);
                Assert.True(ok, why);
                Assert.Equal(VBTCBridgeRefundState.NoUnlockPlanReason, BurnExitConsensusService.RefundReasonFor(Record(), Tip + 1));
            }
            finally
            {
                (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight,
                    Globals.UnplannableBurnRefundHeight, Globals.VaultMinimumPositionHeight, Globals.PoolUnlockCreditsAddressHeight) = prior;
            }
        }
    }
}
