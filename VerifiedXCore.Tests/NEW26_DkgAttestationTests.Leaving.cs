using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Models.SmartContracts;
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

        /// <summary>
        /// From CeremonyStopCountsLeavingHeight the stop on a new vault's key counts the seats that asked to leave as gone.
        /// They take part in no new key and participation is counted against the seats that stay, so counted as present
        /// they let a small part of P make a key while many seats waited to leave. A re-key is not stopped by them: it moves
        /// keys off the seats that are leaving. Below the gate the same ceremony is taken.
        /// </summary>
        [Fact]
        public async Task FromItsHeight_TheCeremonyStopCountsSeatsThatAskedToLeave_ForANewVaultsKeyOnly()
        {
            var prior = (Globals.MigrateFirstHeight, Globals.CeremonyStopCountsLeavingHeight);
            using var gates = new SeatGates(roles: 100);
            try
            {
                Globals.MigrateFirstHeight = 60;
                SeatsInForce(_public.Select(v => v.Address));                 // ten seats, reference ten
                var seats = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
                foreach (var leaving in _public.Skip(8))
                    seats.Upsert(new ValidatorSeatRow { Address = leaving.Address, State = SeatState.Seat, LeaveRequestedAtHeight = 70 });
                var eight = _public.Take(8).ToList();

                // Below the gate the two leaving seats count as present: ten of ten, and the eight that stay make a key.
                Globals.CeremonyStopCountsLeavingHeight = long.MaxValue;
                var below = NewUid();
                var (belowOk, belowWhy) = await Verify(CreateFor(below, eight, Proof(below, eight)));
                Assert.True(belowOk, belowWhy);

                // From it: eight of ten is below 90%, and no new vault's key is taken, nor is a wallet told to run one.
                Globals.CeremonyStopCountsLeavingHeight = 100;
                var from = NewUid();
                var (ok, why) = await Verify(CreateFor(from, eight, Proof(from, eight)));
                Assert.False(ok);
                Assert.Equal(FrostDkgAttestation.CeremoniesStoppedReason, why);
                Assert.Equal(FrostDkgAttestation.CeremoniesStoppedReason, FrostDkgAttestation.PreCeremonyShortfall(8, isS3C: false, s3cPoolSize: 0));
                Assert.True(ValidatorSeats.CeremoniesStoppedAt(100, countLeaving: true));

                // A re-key is not stopped by them, at the leader or in consensus: the eight that stay re-key a vault.
                Assert.Null(FrostDkgAttestation.PreCeremonyShortfall(8, isS3C: false, s3cPoolSize: 0, rekey: true));
                Assert.False(ValidatorSeats.CeremoniesStoppedAt(100));
                var rekeyUid = NewUid();
                var vault = NewUid();
                var addresses = eight.Select(p => p.Address).ToList();
                var t = FrostDkgAttestation.RekeyThreshold(addresses.Count);
                var attestations = eight.Select(v => new FrostDkgAttestation.Attestation
                {
                    ValidatorAddress = v.Address,
                    Signature = SignatureService.CreateSignature(FrostDkgAttestation.Message(rekeyUid, _groupKey, _address, _minter.Address, t, addresses, rekeyOf: vault), v.Key, v.Pub),
                });
                var rekey = new TokenizationV2Feature
                {
                    DepositAddress = _address, FrostGroupPublicKey = _groupKey, ValidatorAddressesSnapshot = addresses,
                    DKGProof = FrostDkgAttestation.BuildProof(rekeyUid, _groupKey, _address, _minter.Address, t, addresses, attestations),
                };
                Assert.Null(FrostDkgAttestation.Validate(rekey, rekeyUid, _minter.Address,
                    () => VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidatorsAt(99), rekeyOf: vault, judgedAt: 100));

                // One seat leaving leaves nine of ten: 90% exactly, and the nine make a key.
                seats.Upsert(new ValidatorSeatRow { Address = _public[8].Address, State = SeatState.Seat });
                var nine = _public.Take(9).ToList();
                var one = NewUid();
                var (oneOk, oneWhy) = await Verify(CreateFor(one, nine, Proof(one, nine)));
                Assert.True(oneOk, oneWhy);
            }
            finally { (Globals.MigrateFirstHeight, Globals.CeremonyStopCountsLeavingHeight) = prior; }
        }
    }
}
