using System.Runtime.CompilerServices;

namespace VerifiedXCore.Tests
{
    internal static class TestGenesis
    {
        // Fixtures create their own chains. Tests of network selection explicitly apply the network settings.
        [ModuleInitializer]
        internal static void ClearSelection() => Globals.ExpectedGenesisHash = "";
    }
}
