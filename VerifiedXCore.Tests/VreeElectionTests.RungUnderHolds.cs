using System.Linq;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From MembershipUncarriedReplaceHeight a later rung of a stall replaces an earlier rung that never started even when the
    /// earlier rung's members signed a maintenance hold over it: the sibling rules judge the record under the holds, and the
    /// holds go with the rung they were signed over. Below it the hold was the head, the later rung was a "stale seq", and no
    /// rung after the first could ever be installed. Through CasterMembershipStore.TryAppend, as VreeService installs a rung.
    /// </summary>
    public partial class VreeElectionTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AHigherRung_ReplacesAnUnstartedRungUnderAHold_AndTheHoldGoesWithIt_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.MembershipUncarriedReplaceHeight;
            try
            {
                Globals.MembershipUncarriedReplaceHeight = fromTheHeight ? 0 : long.MaxValue;
                var rung0 = Ratified(0);
                Assert.True(CasterMembershipStore.TryAppend(rung0, out _));
                StallAt(H, 700);
                var rung3 = Ratified(3);
                // The first rung's members hold over it; it never produces its first block.
                var hold = Ordinary(rung0.RecordSeq + 1, H + 1, rung0.RecordHash, Members(rung0), VreeElection.MaintenanceHoldChangeType);
                Store(hold);
                Assert.Equal(hold.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);

                Globals.ValidatorAddress = rung3.Casters.First().Address;
                var installed = CasterMembershipStore.TryAppend(rung3, out var why);

                if (fromTheHeight)
                {
                    Assert.True(installed, why);
                    Assert.Equal(rung3.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                    Assert.Null(CasterMembershipStore.GetBySeq(hold.RecordSeq));
                    // And the old rung cannot come back over it.
                    Assert.False(CasterMembershipStore.TryAppend(rung0, out _));
                    Assert.Equal(rung3.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                }
                else
                {
                    Assert.False(installed);
                    Assert.Contains("stale seq", why);
                    Assert.Equal(hold.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                }
            }
            finally { Globals.MembershipUncarriedReplaceHeight = prior; }
        }
    }
}
