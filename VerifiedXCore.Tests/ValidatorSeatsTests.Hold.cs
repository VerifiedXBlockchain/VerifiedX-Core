using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// With seats active a seat's exit is its exit point, the change point that serves its request: from SlashBurnHeight its
    /// roles end there (one exit height, no second one), and its stake is held through the evidence window after it.
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        [Fact]
        public async Task FromTheBurnHeight_ASeatsRolesEndAtItsExitPoint_AndItsStakeIsHeldThroughTheEvidenceWindow()
        {
            var (priorGate, priorRecord) = (Globals.SlashBurnHeight, Globals.SigningRecordBlocks);
            try
            {
                Globals.SlashBurnHeight = 650;
                Globals.SigningRecordBlocks = Globals.SigningRecordStandardBlocks;
                Globals.SeatLeaveWindowBlocks = 100;
                await EightSeats();
                var leaving = _old[1];
                await Apply(640, LifecycleTx(leaving, TransactionType.VBTC_V2_VALIDATOR_EXIT));
                Assert.Equal(0, ValidatorBond.Row(leaving.Address)!.ExitHeight);
                Assert.Empty(ValidatorBond.DepartedAmong(new[] { leaving.Address }, 700));      // a full seat until its exit point

                await Apply(700, Heartbeats(_old.Take(8)));
                var row = ValidatorBond.Row(leaving.Address)!;
                Assert.Equal(700, row.ExitHeight);
                Assert.Equal(700, ValidatorSeats.Row(leaving.Address)!.ExitPointHeight);
                Assert.Empty(ValidatorBond.DepartedAmong(new[] { leaving.Address }, 700));
                Assert.Equal(new[] { leaving.Address }, ValidatorBond.DepartedAmong(new[] { leaving.Address }, 701));
                Assert.Equal(700 + ValidatorBond.HoldBlocks, ValidatorBond.UnlockHeight(row));

                // It may not come back before the hold ends.
                var (back, why) = await Verify(LifecycleTx(leaving, TransactionType.VBTC_V2_VALIDATOR_REGISTER), 700 + ValidatorBond.ExitWaitBlocks);
                Assert.False(back);
                Assert.Contains($"from block {700 + ValidatorBond.HoldBlocks}", why);

                // Below the gate: 1,200 blocks, and nothing reads the exit for a role.
                Globals.SlashBurnHeight = long.MaxValue;
                Assert.Equal(700 + ValidatorBond.ExitWaitBlocks, ValidatorBond.UnlockHeight(row));
                Assert.Empty(ValidatorBond.DepartedAmong(new[] { leaving.Address }, 701));
            }
            finally
            {
                (Globals.SlashBurnHeight, Globals.SigningRecordBlocks) = (priorGate, priorRecord);
            }
        }
    }
}
