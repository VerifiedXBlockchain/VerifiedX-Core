using System.Runtime.CompilerServices;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The tests' made-up casters and validators have addresses on private networks (10.x, 192.168.x) or on this machine,
    /// which a node refuses for a peer. The test-only switch that lets them through is on for the whole test assembly;
    /// the tests of the rule itself (PeerAddressTests) turn it off and put it back.
    /// </summary>
    internal static class TestPeerAddresses
    {
        [ModuleInitializer]
        internal static void AllowLocalPeers() => InputValidationHelper.PeersOnLocalAddressesForTests = true;
    }
}
