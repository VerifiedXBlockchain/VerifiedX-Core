using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A test built on <see cref="MembershipChainTestBase"/> starts with no peer heads observed, whatever an earlier class
    /// left: a pull of an earlier class can finish after that class ended, and its heads made this node wait for a record its
    /// peers hold and refuse every block of a later test.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MembershipChainTestBaseStartTests : MembershipChainTestBase
    {
        // A field initializer runs before the base constructor: the heads an earlier class's pull left behind.
        private readonly bool _left = LeaveHeads();

        private static bool LeaveHeads()
        {
            CasterDiscoveryService.SetObservedPeerHeadsForTests(7, 7, 7);
            return true;
        }

        [Fact]
        public void HeadsAnEarlierClassLeft_DoNotMakeThisNodeWaitForARecord()
        {
            Assert.True(_left);
            Assert.Empty(CasterDiscoveryService.LastObservedPeerHeads);
            Assert.False(CasterMembershipStore.MissingWhilePeersHaveOne());
        }
    }
}
