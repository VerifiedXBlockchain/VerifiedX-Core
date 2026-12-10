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
    /// a seat slashed below a change point is out of the set stored there, so every epoch that starts after that change
    /// point has it among no signers and its two thirds are of the seats left; an epoch that starts after the slash but
    /// before P drops it leaves it out as well (the signers leave out an address slashed below the epoch's first block).
    /// The bridge ceiling, which reads P, drops from the block after the change point. Below the gate the slashed seat
    /// stays a signer. Blocks are applied with StateData.UpdateTreis, the change points among them.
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

        /// <summary>
        /// A slash in the block before an epoch's first block, which is also a change point (699 and 700). The seats in force at
        /// 700 are those stored at 600, the slashed seat among them, and the ejection at 700 governs only the blocks after it:
        /// the bridge ceiling still counts the seat at 700 and drops at 701, and the set drawn at 1,300 is P without it. The
        /// set drawn at 700 leaves it out too, though P in force there still holds it: an epoch's signers leave out an address
        /// slashed by a block below its first block, whatever P says. Below the gate it signs for both epochs.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASeatSlashedJustBeforeAnEpochStartChangePoint_SignsForNeitherEpoch_AndTheCeilingDropsAfterIt(bool gateSet)
        {
            var epoch1 = H1 + BtcAttestRules.EpochBlocks;
            var epoch2 = epoch1 + BtcAttestRules.EpochBlocks;
            Globals.SeatPopulationHeight = H1;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatSuspendBlocks = 10_000;
            Globals.SeatRolesHeight = epoch1;
            Globals.SlashBurnHeight = gateSet ? H1 + 10 : long.MaxValue;
            await Start();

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

            for (var cp = 200L; cp < epoch1; cp += 100) await Apply(cp);
            var slashed = Signers[3].Address;
            await Apply(epoch1 - 1);
            ValidatorBond.MarkSlashed(slashed, epoch1 - 1, null);

            await AdvanceTo(epoch1);                                    // the change point and the epoch's first block
            Assert.Contains(slashed, ValidatorSeats.SetInForceAt(epoch1)!.Members);
            Assert.Equal(gateSet, !ValidatorSeats.SetAt(epoch1)!.Members.Contains(slashed));
            Assert.Equal(4 * BridgeLockCeiling.SatsPerSeat, BridgeLockCeiling.CeilingSats(epoch1));
            Assert.Equal((gateSet ? 3 : 4) * BridgeLockCeiling.SatsPerSeat, BridgeLockCeiling.CeilingSats(epoch1 + 1));
            var first = BtcAttestStore.SignerSet(1)!.Addresses;
            Assert.Equal(gateSet, !first.Contains(slashed));
            Assert.Equal(gateSet ? 3 : 4, first.Count);

            for (var cp = epoch1 + 100; cp < epoch2; cp += 100) await Apply(cp);
            await AdvanceTo(epoch2);
            var second = BtcAttestStore.SignerSet(2)!.Addresses;
            Assert.Equal(gateSet, !second.Contains(slashed));
            Assert.Equal(gateSet ? 3 : 4, second.Count);
            Assert.Equal(3, BtcAttestRules.RequiredSignatures(second.Count));
        }
    }
}
