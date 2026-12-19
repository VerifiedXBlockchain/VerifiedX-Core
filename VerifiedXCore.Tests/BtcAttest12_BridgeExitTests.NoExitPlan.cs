using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BridgeBurnOutcomeHeight an exit to Bitcoin that no plan on the committed locks can pay is refunded once the seats'
    /// attestation of its burn is NoPlanRefundWaitBlocks old (NO_EXIT_PLAN): an exit to the deposit address of the only
    /// vault holding locks was neither paid nor refunded. Before the wait it waits; while any plan can pay it, it is not
    /// refunded. The casters choose the reason by the same rule.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task FromTheHeight_AnExitNoPlanCanPay_IsRefundedOnceItsAttestationIsOldEnough()
        {
            var prior = (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight);
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                await Lock(vault.Uid, 0.004M);
                using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
                const long sats = 400_000;
                var burn = NewBurn();
                await Mine(Attested(new BurnAttestations.Claim
                {
                    BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = sats, Destination = vault.Address, Burner = SeatBurner,
                }, Signers.Take(3)));
                VerifiedXCore.Models.Transaction Refund() => RefundNaming(burn, sats, VBTCBridgeRefundState.NoExitPlanReason, vault.Address);
                var record = BtcExitRecord(burn, sats, vault.Address);

                await RefusedInBlock(Refund(), "not refunded for the reason");                  // below the height
                Globals.BridgeBurnOutcomeHeight = Tip + 1;
                Globals.NoPlanRefundWaitBlocks = 3;
                await RefusedInBlock(Refund(), "blocks old");                                     // before the wait
                Assert.Null(BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
                for (var i = 0; i < 3; i++) await Apply(Tip + 1);
                var (ok, why) = await Verify(Refund(), Tip + 1);
                Assert.True(ok, why);
                Assert.Equal(VBTCBridgeRefundState.NoExitPlanReason, BurnExitConsensusService.RefundReasonFor(record, Tip + 1));

                // Another vault's lock can pay it: not refunded, and the casters make an exit round instead.
                var other = await CreateVault(Tip + 1);
                await Deposit(other.Script, 1_000_000);
                await Lock(other.Uid, 0.004M);
                await RefusedInBlock(Refund(), "can pay");
                Assert.Null(BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
            }
            finally { (Globals.BridgeBurnOutcomeHeight, Globals.NoPlanRefundWaitBlocks, Globals.BridgeUnpayableBurnRefundHeight) = prior; }
        }
    }
}
