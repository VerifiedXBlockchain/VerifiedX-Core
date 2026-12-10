using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SeatRolesHeight the Bitcoin report signers are the seats in force at an epoch's first block. From SlashBurnHeight
    /// a seat slashed below a change point is out of the set stored there, so the first epoch that starts after that change
    /// point has it among no signers and its two thirds are of the seats left; the bridge ceiling, which reads the same P,
    /// drops from the block after the change point. Below the gate the slashed seat stays a signer. Blocks are applied with
    /// StateData.UpdateTreis, the change points among them.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcAttestEjectedSeatSignersTests : BtcAttestTestBase
    {
        private readonly (long, long, long, long, long) _prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks,
            Globals.SeatSuspendBlocks, Globals.SlashBurnHeight);

        public BtcAttestEjectedSeatSignersTests() : base(realMainnetRules: false) { }

        public override void Dispose()
        {
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.SeatSuspendBlocks, Globals.SlashBurnHeight) = _prior;
            base.Dispose();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASeatEjectedAtAChangePoint_SignsNoReportFromTheNextEpoch_AndTheCeilingFollowsP(bool gateSet)
        {
            var epoch1 = H1 + BtcAttestRules.EpochBlocks;
            Globals.SeatPopulationHeight = H1;                          // the seats start with the recording
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatSuspendBlocks = 10_000;
            Globals.SeatRolesHeight = epoch1;
            Globals.SlashBurnHeight = gateSet ? H1 + 10 : long.MaxValue;
            await Start();

            // The four funded validators are P from change point 100: bonded, aged, with a sign of life there.
            var seats = Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            foreach (var a in seats)
            {
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = a, BondedAtHeight = 20, FundedSinceHeight = 30 });
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                    .Upsert(new ValidatorSeatRow { Address = a, State = SeatState.Seat, BondFundedSinceHeight = 30, AgedAtHeight = 30, EnteredAtHeight = H1, LastSignOfLifeHeight = H1 });
            }
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = H1, Members = seats, Reference = 4 });

            var slashed = Signers[3].Address;
            await Apply(150);
            ValidatorBond.MarkSlashed(slashed, 150, null);
            Assert.Equal(4 * BridgeLockCeiling.SatsPerSeat, BridgeLockCeiling.CeilingSats(200));   // until the change point

            for (var cp = 200L; cp < epoch1; cp += 100) await Apply(cp);
            Assert.Equal(gateSet ? 3 : 4, ValidatorSeats.SetAt(200)!.Members.Count);
            Assert.Equal((gateSet ? 3 : 4) * BridgeLockCeiling.SatsPerSeat, BridgeLockCeiling.CeilingSats(201));

            await AdvanceTo(epoch1);
            var signers = BtcAttestStore.SignerSet(1)!.Addresses;
            Assert.Equal(gateSet, !signers.Contains(slashed));
            Assert.Equal(gateSet ? 3 : 4, signers.Count);
            Assert.Equal(3, BtcAttestRules.RequiredSignatures(signers.Count));
        }
    }
}
