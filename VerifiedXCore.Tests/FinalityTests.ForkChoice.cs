using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From FinalityEnforceHeight fork choice refuses a branch that parts from this one at or below its last final
    /// checkpoint before certificate weight, election rungs or a stalled majority are weighed: the shared crossing rule
    /// the fork detector and every reorg path ask.
    /// </summary>
    public partial class FinalityTests
    {
        [Fact]
        public async Task ABranchPartingAtOrBelowTheLastFinalCheckpoint_LosesBeforeAnythingIsWeighed()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                Assert.Contains("block 610 is final", ForkDetectionService.CrossingRefusalAt(610, 632, null));
                Assert.Contains("block 610 is final", ForkDetectionService.CrossingRefusalAt(605, 632, null));
                Assert.DoesNotContain("final", ForkDetectionService.CrossingRefusalAt(611, 632, null) ?? "");

                Globals.FinalityEnforceHeight = long.MaxValue;
                Assert.DoesNotContain("final", ForkDetectionService.CrossingRefusalAt(605, 632, null) ?? "");
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }
    }
}
