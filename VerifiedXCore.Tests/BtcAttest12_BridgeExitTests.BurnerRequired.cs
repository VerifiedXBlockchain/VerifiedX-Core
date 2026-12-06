using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A part of an exit that can never be paid (its destination is its own vault's) or that its vault cannot pay is
    /// refunded to the Base address that burned, which the exit names in BaseBurner. The field was optional: an exit
    /// without it completed on its other parts, and that part's share went to nobody. From Globals.ExitBurnerRequiredHeight
    /// an exit names it.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private readonly long _priorBurnerRequired = Globals.ExitBurnerRequiredHeight;

        [Fact]
        public async Task FromTheHeight_AnExitThatDoesNotNameItsBurner_IsRefused_AndOneThatDoesRecordsIt()
        {
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                var burn = NewBurn();
                var unnamed = Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M));

                Globals.ExitBurnerRequiredHeight = Tip + 2;
                var (below, belowWhy) = await Verify(unnamed, Tip + 1);              // below the height: as before
                Assert.True(below, belowWhy);

                Globals.ExitBurnerRequiredHeight = Tip + 1;
                await RefusedInBlock(unnamed, "BaseBurner");

                await Mine(ExitWithBurner(burn, (lockId, vault.Uid, 0.004M)));
                Assert.Equal(Burner, Record(burn).BaseBurner);
            }
            finally { Globals.ExitBurnerRequiredHeight = _priorBurnerRequired; }
        }
    }
}
