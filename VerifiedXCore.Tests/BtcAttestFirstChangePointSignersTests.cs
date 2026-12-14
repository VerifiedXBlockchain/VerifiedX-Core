using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Bitcoin-report signer epoch that starts at the seats' first change point, with the seats' roles on from there. The
    /// epoch is drawn at its first block before the seats' own step of that block stores the first set
    /// (StateData.UpdateTreis), so no set is in force. From Globals.TrustModelRepairHeight it is drawn by the rule before the
    /// seats rather than left with no signers for the whole epoch; below it, as before, it has none. Blocks are applied with
    /// StateData.UpdateTreis.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcAttestFirstChangePointSignersTests : BtcAttestTestBase
    {
        private readonly (long, long, long, long) _prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.TrustModelRepairHeight);

        public BtcAttestFirstChangePointSignersTests() : base(realMainnetRules: false) { }

        public override void Dispose()
        {
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.TrustModelRepairHeight) = _prior;
            base.Dispose();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnEpochStartingAtTheSeatsFirstChangePoint_HasSigners_FromTheRepairHeight(bool repaired)
        {
            var epoch1 = H1 + BtcAttestRules.EpochBlocks;
            Globals.SeatPopulationHeight = epoch1;
            Globals.SeatRolesHeight = epoch1;
            Globals.SeatChangePointBlocks = 100;
            Globals.TrustModelRepairHeight = repaired ? 0 : long.MaxValue;
            await Start();
            var before = BtcAttestStore.SignerSet(0)!.Addresses;
            Assert.NotEmpty(before);

            await AdvanceTo(epoch1);
            Assert.Null(ValidatorSeats.SetInForceAt(epoch1));
            var signers = BtcAttestStore.SignerSet(1)!.Addresses;
            if (repaired) Assert.Equal(before.OrderBy(a => a, StringComparer.Ordinal), signers.OrderBy(a => a, StringComparer.Ordinal));
            else Assert.Empty(signers);
        }
    }
}
