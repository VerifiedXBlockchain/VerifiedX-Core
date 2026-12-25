using System.Runtime.CompilerServices;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A pass over contracts stops after a set time and goes on with the next answer. On a loaded test machine a few contracts
    /// can take that long, so the clocks of those passes stand still for the whole test assembly; the tests of the limits
    /// (PassesOverContractsTests) move them.
    /// </summary>
    internal static class TestPassClocks
    {
        [ModuleInitializer]
        internal static void StandStill() => VBTCChainView.PassShare.ClockMs = VaultKeyDirectory.ClockMs = VBTCService.BackfillClockMs = () => 0;
    }
}
