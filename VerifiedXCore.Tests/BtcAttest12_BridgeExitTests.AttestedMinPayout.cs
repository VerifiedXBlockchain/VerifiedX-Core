using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BridgeBurnOutcomeHeight an exit to Bitcoin is held to the least payout the seats attested for its burn, whether
    /// or not it names one: left out it counts as 0 (what its votes and apply use), and the attested row decides. Optional,
    /// a committee could leave it out and pay a holder below it.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_AnExitWithoutItsLeastPayout_IsHeldToTheAttestedOne(bool rule)
        {
            var prior = (Globals.BridgeBurnOutcomeHeight, Globals.ExitMinPayoutHeight);
            try
            {
                await Start();
                SeatTheCommittee();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                var burn = NewBurn();
                using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
                Globals.ExitMinPayoutHeight = 1;
                await Mine(Attested(new BurnAttestations.Claim
                {
                    BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner, MinPayoutSats = 399_000,
                }, Signers.Take(3)));
                Globals.BridgeBurnOutcomeHeight = rule ? Tip + 1 : long.MaxValue;

                var bare = ExitWithBurner(burn, (lockId, vault.Uid, 0.004M));               // names no least payout
                if (rule) await RefusedInBlock(bare, "least payout of 399000");
                else
                {
                    var (ok, why) = await Verify(bare, Tip + 1);
                    Assert.True(ok, why);
                }
                var carrying = ExitWithBurner(burn, 399_000, (lockId, vault.Uid, 0.004M));
                var (carried, carriedWhy) = await Verify(carrying, Tip + 1);
                Assert.True(carried, carriedWhy);
            }
            finally { (Globals.BridgeBurnOutcomeHeight, Globals.ExitMinPayoutHeight) = prior; }
        }
    }
}
