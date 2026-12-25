using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node with no peer still runs its stall watchdog and says that it has no peer. Both height loops waited for a peer
    /// before anything else, so a node that lost its last one logged nothing at all while it stood still.
    /// </summary>
    public class NoPeerWatchdogTests
    {
        [Fact]
        public void NoPeers_IsSaidOnceItLasts_ThenOnACadence_AndAfreshAfterAPeer()
        {
            var p = new ChainProgressWatchdog.Peerless();
            const long t = 1_000_000;

            Assert.False(ChainProgressWatchdog.NoPeersDue(p, t));
            Assert.False(ChainProgressWatchdog.NoPeersDue(p, t + ChainProgressWatchdog.WarnAfterSeconds - 1));
            Assert.True(ChainProgressWatchdog.NoPeersDue(p, t + ChainProgressWatchdog.WarnAfterSeconds));
            Assert.False(ChainProgressWatchdog.NoPeersDue(p, t + ChainProgressWatchdog.WarnAfterSeconds + 1));
            Assert.True(ChainProgressWatchdog.NoPeersDue(p, t + ChainProgressWatchdog.WarnAfterSeconds + ChainProgressWatchdog.RepeatEverySeconds));

            ChainProgressWatchdog.PeersSeen(p);
            Assert.False(ChainProgressWatchdog.NoPeersDue(p, t + 10_000));
            Assert.False(ChainProgressWatchdog.NoPeersDue(p, t + 10_000 + ChainProgressWatchdog.WarnAfterSeconds - 1));
            Assert.True(ChainProgressWatchdog.NoPeersDue(p, t + 10_000 + ChainProgressWatchdog.WarnAfterSeconds));
        }

        [Fact]
        public async Task APassWithNoPeer_StillRunsTheStallWatchdog()
        {
            var prior = Globals.LastBlock;
            try
            {
                var height = 900_000_000L + new Random().Next(1, 1_000_000);
                Globals.LastBlock = new Block { Height = height, Hash = "ab" + height };

                await ChainProgressWatchdog.NoPeersTickAsync(new ChainProgressWatchdog.Peerless(), "NoPeerWatchdogTests", "P2P");

                Assert.Equal(height, ChainProgressWatchdog.TrackedHeight);
            }
            finally { Globals.LastBlock = prior; }
        }

        /// <summary>Both height loops: no wait for a peer that skips the rest of the pass, and the no-peer tick in its place.</summary>
        [Theory]
        [Trait("Category", "CodeRules")]
        [InlineData("Program.cs", "Globals.Nodes", "NoP2PPeers")]
        [InlineData("Services/ValidatorService.cs", "Globals.ValidatorNodes", "NoValidatorPeers")]
        public void TheHeightLoops_TickTheWatchdogWithNoPeer_InsteadOfWaitingForOne(string file, string peers, string clock)
        {
            var source = Source(file);
            var loop = source[source.IndexOf("Task BlockHeightCheckLoop()", StringComparison.Ordinal)..];
            loop = loop[..loop.IndexOf("#endregion", StringComparison.Ordinal)];

            Assert.DoesNotMatch(new Regex(@"while\s*\(\s*!\s*" + Regex.Escape(peers) + @"\.Any\(\)\s*\)"), loop);
            Assert.Contains($"ChainProgressWatchdog.NoPeersTickAsync(ChainProgressWatchdog.{clock}", loop);
            Assert.Contains($"ChainProgressWatchdog.PeersSeen(ChainProgressWatchdog.{clock})", loop);
        }

        private static string Source(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "VerifiedXCore.csproj")))
                dir = dir.Parent;
            return File.ReadAllText(Path.Combine(dir!.FullName, "VerifiedXCore", relative));
        }
    }
}
