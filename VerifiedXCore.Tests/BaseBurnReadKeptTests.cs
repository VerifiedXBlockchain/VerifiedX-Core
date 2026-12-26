using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What Base shows for a burn is read once and kept when it is final (a burn, or not a burn), however many ask and in
    /// whatever order: an anonymous route that signs refund attestations made this node read the same final burn from its
    /// providers on every request. Concurrent reads share one; "not yet" is read again.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BaseBurnReadKeptTests
    {
        private const string Burn = "0x" + "11aa22bb33cc44dd55ee66ff77aa88bb99cc00dd11aa22bb33cc44dd55ee66ff";
        private const string Other = "0x" + "aa11bb22cc33dd44ee55ff66aa77bb88cc99dd00aa11bb22cc33dd44ee55ff66";

        [Fact]
        public async Task AProposalOutOfTimeForBase_StillUsesAFinalAnswer_AndAdmissionCanStillRead()
        {
            var prior = BaseBridgeService.BurnEventsForTests;
            try
            {
                var reads = 0;
                BaseBridgeService.BurnEventsForTests = (_, _) =>
                {
                    reads++;
                    return (true, new BaseBridgeService.BurnEventInfo { AmountSats = 5_000 }, "");
                };
                var spent = new ProposalReceipts(0);
                Assert.True((await BaseBridgeService.ReadBurnAsync(Burn, false)).Ok);
                Assert.True((await BaseBridgeService.ReadBurnAsync(Burn, false, spent)).Ok);
                Assert.True((await BaseBridgeService.ReadBurnAsync(Other, false, spent)).NotYet);
                Assert.Equal(1, reads);
                Assert.True((await BaseBridgeService.ReadBurnAsync(Other, false)).Ok);
                Assert.Equal(2, reads);
            }
            finally { BaseBridgeService.BurnEventsForTests = prior; }
        }

        [Fact]
        public async Task AFinalBurnIsReadOnce_ByEveryCallerTogetherOrInTurn_AndNotYetIsReadAgain()
        {
            var prior = BaseBridgeService.BurnEventsForTests;
            var reads = 0;
            var final = true;
            try
            {
                BaseBridgeService.BurnEventsForTests = (hash, vfxExit) =>
                {
                    System.Threading.Interlocked.Increment(ref reads);
                    System.Threading.Thread.Sleep(50);
                    return final ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 5_000, Destination = "x", Burner = "0x" + new string('b', 40) }, "")
                        : (false, null, BaseBridgeService.NotYetOnBase);
                };
                var together = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => BaseBridgeService.ReadBurnAsync(Burn, vfxExit: false))));
                Assert.All(together, r => Assert.True(r.Ok));
                for (var i = 0; i < 50; i++) Assert.True((await BaseBridgeService.ReadBurnAsync(Burn, vfxExit: false)).Ok);
                Assert.Equal(1, reads);

                await BaseBridgeService.ReadBurnAsync(Other, vfxExit: false);                  // another burn: its own read
                await BaseBridgeService.ReadBurnAsync(Burn, vfxExit: true);                    // the other kind: its own read
                Assert.Equal(3, reads);

                final = false;
                var third = "0x" + new string('c', 64);
                Assert.True((await BaseBridgeService.ReadBurnAsync(third, vfxExit: false)).NotYet);
                Assert.True((await BaseBridgeService.ReadBurnAsync(third, vfxExit: false)).NotYet);
                Assert.Equal(5, reads);                                                         // "not yet" is not kept

                // The rules a read is judged by change (the path-audit height is reached): what was kept is read again.
                final = true;
                var priorRules = (Globals.PathAuditRulesHeight, Globals.LastBlock);
                try
                {
                    Globals.LastBlock = new VerifiedXCore.Models.Block { Height = 100 };
                    Globals.PathAuditRulesHeight = 50;
                    await BaseBridgeService.ReadBurnAsync(Burn, vfxExit: false);
                    Assert.Equal(6, reads);                                                     // from the rules: read again
                    await BaseBridgeService.ReadBurnAsync(Burn, vfxExit: false);
                    Assert.Equal(6, reads);                                                     // and kept under them
                }
                finally { (Globals.PathAuditRulesHeight, Globals.LastBlock) = priorRules; }
            }
            finally { BaseBridgeService.BurnEventsForTests = prior; }
        }
    }
}
