using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From MigrateFirstHeight a seat that asked to leave takes no part in a key ceremony: a ceremony naming it is refused by
    /// the consensus check, and participation is counted against the seats that stay, so the key that replaces one it holds
    /// never hands it a new share. Below the gate the same ceremony is taken. Driven through VerifyTX at a block height.
    /// </summary>
    public partial class NEW26_DkgAttestationTests
    {
        [Fact]
        public async Task FromTheMigrateFirstHeight_ASeatThatAskedToLeave_TakesNoPartInACeremony()
        {
            var prior = Globals.MigrateFirstHeight;
            using var gates = new SeatGates(roles: 100);
            try
            {
                SeatsInForce(_public.Select(v => v.Address));
                var leaving = _public[9];
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                    .Upsert(new ValidatorSeatRow { Address = leaving.Address, State = SeatState.Seat, LeaveRequestedAtHeight = 70 });

                // Below the gate the request is not read here: all ten are seats and take part.
                Globals.MigrateFirstHeight = long.MaxValue;
                var below = NewUid();
                var (belowOk, belowWhy) = await Verify(CreateFor(below, _public, Proof(below, _public)));
                Assert.True(belowOk, belowWhy);

                Globals.MigrateFirstHeight = 60;
                var withIt = NewUid();
                var (ok, why) = await Verify(CreateFor(withIt, _public, Proof(withIt, _public)));
                Assert.False(ok);
                Assert.Contains($"{leaving.Address} is not an eligible validator", why);

                // The other nine are every eligible seat: enough on their own.
                var nine = _public.Take(9).ToList();
                var without = NewUid();
                var (nineOk, nineWhy) = await Verify(CreateFor(without, nine, Proof(without, nine)));
                Assert.True(nineOk, nineWhy);
            }
            finally { Globals.MigrateFirstHeight = prior; }
        }
    }
}
