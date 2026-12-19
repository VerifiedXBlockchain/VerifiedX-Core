using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BridgeBurnOutcomeHeight a refund is judged on what the seats attested for the burn's own exit, never on the
    /// refund's own word: the destination it names must be the attested one and its reason is judged on that destination,
    /// so a committee majority cannot refund an exit to a valid address as "unpayable". A refund claim alone no longer
    /// suffices. An exit attested to a blank destination (as Base allows) is refunded on that row.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task FromTheHeight_ARefundIsJudgedOnTheBurnsAttestedExit()
        {
            var prior = (Globals.BridgeUnpayableBurnRefundHeight, Globals.BridgeBurnOutcomeHeight);
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
                using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
                Globals.BridgeBurnOutcomeHeight = Tip + 1;
                const long sats = 400_000;
                BurnAttestations.Claim ExitClaim(string burn, string destination) => new()
                {
                    BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = sats, Destination = destination, Burner = SeatBurner,
                };

                // Attested to a valid address: no "unpayable" refund, whatever destination the refund names.
                var payable = NewBurn();
                await Mine(Attested(ExitClaim(payable, BtcDest), Signers.Take(3)));
                await RefusedInBlock(RefundNaming(payable, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, ""), $"to {BtcDest}, not ");
                await RefusedInBlock(RefundNaming(payable, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, BtcDest), "the burn can be paid by an exit");

                // Attested to a destination no exit pays, or to a blank one: refunded on that row.
                foreach (var destination in new[] { "not-a-bitcoin-address-at-all", "" })
                {
                    var unpayable = NewBurn();
                    await Mine(Attested(ExitClaim(unpayable, destination), Signers.Take(3)));
                    var (ok, why) = await Verify(RefundNaming(unpayable, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, destination), Tip + 1);
                    Assert.True(ok, why);
                }

                // An exit attested with a least payout is refunded all the same: a refund pays none, so none is compared.
                var withMinimum = NewBurn();
                await Mine(Attested(new BurnAttestations.Claim
                {
                    BurnHash = withMinimum, BurnType = BurnAttestations.BtcExit, AmountSats = sats, Destination = "not-a-bitcoin-address-at-all", Burner = SeatBurner, MinPayoutSats = 390_000,
                }, Signers.Take(3)));
                var (minOk, minWhy) = await Verify(RefundNaming(withMinimum, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, "not-a-bitcoin-address-at-all"), Tip + 1);
                Assert.True(minOk, minWhy);

                // A caster's refund round asks the seats for the same exit claim an exit round asks for.
                var record = BtcExitRecord(NewBurn(), sats, BtcDest);
                Assert.Equal(BurnAttestations.BtcExit, BurnExitConsensusService.ClaimOf(record, refund: true, Globals.BridgeBurnOutcomeHeight).BurnType);
                Assert.Equal(BurnAttestations.Refund, BurnExitConsensusService.ClaimOf(record, refund: true, Globals.BridgeBurnOutcomeHeight - 1).BurnType);

                // A refund claim alone, with no attested exit: refused.
                var refundOnly = NewBurn();
                Globals.BridgeBurnOutcomeHeight = long.MaxValue;
                await Mine(Attested(new BurnAttestations.Claim { BurnHash = refundOnly, BurnType = BurnAttestations.Refund, AmountSats = sats, Burner = SeatBurner }, Signers.Take(3)));
                Globals.BridgeBurnOutcomeHeight = Tip + 1;
                await RefusedInBlock(RefundNaming(refundOnly, sats, VBTCBridgeRefundState.UnpayableBtcDestinationReason, "not-a-bitcoin-address-at-all"), "is not attested");
            }
            finally { (Globals.BridgeUnpayableBurnRefundHeight, Globals.BridgeBurnOutcomeHeight) = prior; }
        }
    }
}
