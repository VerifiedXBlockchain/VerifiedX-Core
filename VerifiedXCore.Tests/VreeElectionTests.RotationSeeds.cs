using System;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Where each committee rotation's seed came from is reported, read from chain state: a rotation that draws without its
    /// Bitcoin seed (VreeElection.RotationSeed) causes no stall, so the readouts and the alarm are what show it. Change points
    /// every 100 blocks, the drawn gate at H, so the drawn terms lapse at H + 100, H + 200, ..., and each rotation opens (its
    /// seed is decided) 30 blocks before its lapse.
    /// </summary>
    public partial class VreeElectionTests
    {
        private const string BitcoinTermSeed = "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1";

        [Fact]
        public void TheReadout_GivesTheLastDecidedRotationsSource_AndCountsTheMissesInARow()
        {
            using var gates = new DrawnGates(H);
            Globals.TrustModelRepairHeight = H;
            SeedFor(H + 100, BitcoinTermSeed);        // the first term's rotation had its Bitcoin seed
            EmergencySeedFor(H + 170, new string('e', 64)); // the next ones draw with the emergency seed

            Assert.Null(VreeElection.RotationSeeds(H - 2));

            // The rotation at H + 200 opened at H + 170; the one at H + 300 opens at H + 270, not reached.
            var before = VreeElection.RotationSeeds(H + 269)!;
            Assert.Equal(H + 200, before.LastLapseHeight);
            Assert.Equal("Emergency", before.LastSource);
            Assert.Equal(1, before.MissedBitcoinInARow);
            Assert.Equal(H + 300, before.NextLapseHeight);

            var after = VreeElection.RotationSeeds(H + 270)!;
            Assert.Equal(H + 300, after.LastLapseHeight);
            Assert.Equal(2, after.MissedBitcoinInARow);
            Assert.Equal(H + 400, after.NextLapseHeight);

            // A rotation with its Bitcoin seed ends the run.
            SeedFor(H + 300, BitcoinTermSeed);
            var back = VreeElection.RotationSeeds(H + 270)!;
            Assert.Equal("Bitcoin", back.LastSource);
            Assert.Equal(0, back.MissedBitcoinInARow);

            // Before the first rotation opens there is no last one.
            var first = VreeElection.RotationSeeds(H + 10)!;
            Assert.Null(first.LastLapseHeight);
            Assert.Equal(H + 100, first.NextLapseHeight);
        }

        [Fact]
        public void TheAlarm_IsToldAtTheBlockARotationOpensWithoutItsBitcoinSeed_AndOnlyThen()
        {
            using var gates = new DrawnGates(H);
            Globals.TrustModelRepairHeight = H;
            EmergencySeedFor(H + 70, new string('e', 64));

            var alarm = SeatNotices.RotationSeedAlarm(H + 70);
            Assert.NotNull(alarm);
            Assert.Contains("ALARM", alarm);
            Assert.Contains($"rotation at {H + 100}", alarm);
            Assert.Contains("emergency seed", alarm);

            Assert.Null(SeatNotices.RotationSeedAlarm(H + 69));
            Assert.Null(SeatNotices.RotationSeedAlarm(H + 71));

            SeedFor(H + 100, BitcoinTermSeed);
            Assert.Null(SeatNotices.RotationSeedAlarm(H + 70));

            // Below the repair height no Bitcoin seed means no rotation: the term lapses, and the alarm says so.
            DbContext.DB_BtcAttest.GetCollection<VerifiedXCore.Services.CommitteeSeedRow>(CommitteeSeed.Collection).Delete(H + 100);
            Globals.TrustModelRepairHeight = long.MaxValue;
            Assert.Contains("no rotation", SeatNotices.RotationSeedAlarm(H + 70));
        }

        [Fact]
        public void TheElectorateAndTheSecurityFigures_CarryTheRotationSeeds()
        {
            using var gates = new DrawnGates(H);
            Globals.TrustModelRepairHeight = H;
            SeatsForTheDrawnTerm();
            EmergencySeedFor(H + 70, new string('e', 64));
            StallAt(H + 80, 5);
            VreeService.ForgetRotationSeedsForTests();

            var electorate = JsonConvert.SerializeObject(VreeService.Electorate());
            Assert.Contains("\"RotationSeeds\":{", electorate);
            Assert.Contains("\"LastSource\":\"Emergency\"", electorate);

            var figures = SecurityFigures.Compute();
            Assert.Equal(H + 100, figures.RotationSeeds!.LastLapseHeight);
            Assert.Equal(1, figures.RotationSeeds.MissedBitcoinInARow);

            // Read once a tip: polling the same tip reads nothing again, so a seed row written meanwhile shows at the next tip.
            SeedFor(H + 100, BitcoinTermSeed);
            Assert.Contains("\"LastSource\":\"Emergency\"", JsonConvert.SerializeObject(VreeService.Electorate()));
            StallAt(H + 81, 5);
            Assert.Contains("\"LastSource\":\"Bitcoin\"", JsonConvert.SerializeObject(VreeService.Electorate()));
        }

        /// <summary>
        /// A read while a block is validated or applied (the tip is already set, its state not yet in) is served but not kept:
        /// the next read at the same tip, once the block is in, gives the state the block left.
        /// </summary>
        [Fact]
        public void AReadWhileABlockIsApplied_IsNotKeptForTheTip()
        {
            using var gates = new DrawnGates(H);
            Globals.TrustModelRepairHeight = H;
            SeatsForTheDrawnTerm();
            EmergencySeedFor(H + 70, new string('e', 64));
            StallAt(H + 80, 5);
            VreeService.ForgetRotationSeedsForTests();

            BlockValidatorService.ValidateBlockSemaphore.Wait();
            try
            {
                Assert.Contains("\"LastSource\":\"Emergency\"", JsonConvert.SerializeObject(VreeService.Electorate()));
                SeedFor(H + 100, BitcoinTermSeed); // the block's state lands
            }
            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }

            Assert.Contains("\"LastSource\":\"Bitcoin\"", JsonConvert.SerializeObject(VreeService.Electorate()));
        }
    }
}
