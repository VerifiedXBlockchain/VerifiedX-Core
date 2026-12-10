using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SlashBurnHeight a seat slashed before the block takes no part in a key ceremony: a ceremony naming it is refused,
    /// and participation is counted against the seats that are not slashed, so the re-key an ejection causes never hands the
    /// ejected validator a new share. Below the gate the same ceremony is taken. Driven through VerifyTX at a block height.
    /// </summary>
    public partial class NEW26_DkgAttestationTests
    {
        [Fact]
        public async Task FromTheBurnHeight_ASlashedSeat_TakesNoPartInACeremony()
        {
            var prior = Globals.SlashBurnHeight;
            using var gates = new SeatGates(roles: 100);
            try
            {
                SeatsInForce(_public.Select(v => v.Address));
                var slashed = _public[9];
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = slashed.Address, BondedAtHeight = 1, SlashedAtHeight = 70 });

                // Below the gate the slash is never read: all ten are seats and take part.
                Globals.SlashBurnHeight = long.MaxValue;
                var below = NewUid();
                var (belowOk, belowWhy) = await Verify(CreateFor(below, _public, Proof(below, _public)));
                Assert.True(belowOk, belowWhy);

                Globals.SlashBurnHeight = 60;
                var withIt = NewUid();
                var (ok, why) = await Verify(CreateFor(withIt, _public, Proof(withIt, _public)));
                Assert.False(ok);
                Assert.Contains($"{slashed.Address} is not an eligible validator", why);

                // The other nine are every eligible seat: enough on their own.
                var nine = _public.Take(9).ToList();
                var without = NewUid();
                var (nineOk, nineWhy) = await Verify(CreateFor(without, nine, Proof(without, nine)));
                Assert.True(nineOk, nineWhy);
            }
            finally { Globals.SlashBurnHeight = prior; }
        }
    }
}
