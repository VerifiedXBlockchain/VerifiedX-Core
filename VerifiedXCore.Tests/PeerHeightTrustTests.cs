using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A height only one peer reports is not taken as the network's: lag eviction and the startup sync measure against
    /// the highest height at least two peers report. A block at the tip's next height that is asked for again goes to
    /// each peer that has it in turn, not always to the one reporting the highest height. An operator's ban that the
    /// node does not carry out says so.
    /// </summary>
    [Collection("DbContextSequential")]
    public class PeerHeightTrustTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Peers>? _priorBanned = Globals.BannedIPs;

        public PeerHeightTrustTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"peer_height_trust_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.BannedIPs = new();
        }

        public void Dispose()
        {
            Globals.BannedIPs = _priorBanned!;
            DbContext.CloseDB();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Source(params string[] path)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(new[] { dir.FullName, "VerifiedXCore" }.Concat(path).ToArray())))
                dir = dir.Parent;
            Assert.NotNull(dir);
            return File.ReadAllText(Path.Combine(new[] { dir!.FullName, "VerifiedXCore" }.Concat(path).ToArray()));
        }

        [Fact]
        public void One_peer_reporting_far_more_does_not_move_the_network_height()
        {
            Assert.Equal(1_000, P2PClient.NetworkHeight(new long[] { 1_000, 1_000, 999, 5_000_000 }));
            Assert.Equal(1_000, P2PClient.NetworkHeight(new long[] { 5_000_000, 1_000 }));
            // Two peers that agree on more are the network's height.
            Assert.Equal(1_005, P2PClient.NetworkHeight(new long[] { 1_000, 1_005, 1_005 }));
        }

        [Fact]
        public void A_lone_peer_is_the_network_height_and_failed_probes_count_for_nothing()
        {
            Assert.Equal(1_000, P2PClient.NetworkHeight(new long[] { 1_000 }));
            Assert.Equal(1_000, P2PClient.NetworkHeight(new long[] { -1, 1_000, -1 }));
            Assert.Equal(-1, P2PClient.NetworkHeight(new long[] { -1, -1 }));
            Assert.Equal(-1, P2PClient.NetworkHeight(Array.Empty<long>()));
        }

        [Theory]
        [InlineData("Program.cs", "Globals.Nodes.Values")]
        [InlineData("Services/ValidatorService.cs", "Globals.ValidatorNodes.Values")]
        public void Lag_eviction_measures_against_the_network_height(string file, string peers)
        {
            var source = Source(file.Split('/'));
            var eviction = source.IndexOf("if (node.NodeHeight < MaxHeight - 3)", StringComparison.Ordinal);
            var measure = source.LastIndexOf($"var MaxHeight = Math.Max(Globals.LastBlock.Height, P2PClient.NetworkHeight({peers}.Select(x => x.NodeHeight)));", eviction, StringComparison.Ordinal);
            Assert.True(eviction > 0 && measure > 0 && eviction - measure < 400, "the eviction's height is the network height, read just before it");
        }

        [Fact]
        public void The_startup_sync_measures_against_the_network_height()
        {
            var source = Source("Services", "StartupService.cs");
            Assert.Contains("var networkHeight = P2PClient.NetworkHeight(Globals.Nodes.Values.Select(x => x.NodeHeight));", source);
            Assert.Contains("(lastBlock.Height + 2 >= networkHeight)", source);
            Assert.Contains("if ((lastBlock.Height - 5) > networkHeight)", source);
            Assert.DoesNotContain("highestReportedBlock?.NodeHeight", source);
        }

        private static NodeInfo Peer(string ip, long height) => new() { NodeIP = ip, NodeHeight = height };

        [Fact]
        public void A_block_asked_for_again_goes_to_each_peer_that_has_it_in_turn()
        {
            var high = Peer("10.0.0.9", 5_000_000); // reports far more than the others, and is the usual source
            var holders = new List<NodeInfo> { high, Peer("10.0.0.1", 1_001), Peer("10.0.0.2", 1_001) };

            var asked = Enumerable.Range(1, 6).Select(refetch => BlockDownloadService.TipRefetchSource(refetch, high, holders).NodeIP).ToList();

            // Every holder is asked, the usual source no more often than the others.
            Assert.Equal(new[] { "10.0.0.1", "10.0.0.2", "10.0.0.9" }, asked.Distinct().OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal(2, asked.Count(ip => ip == "10.0.0.9"));
            Assert.NotEqual("10.0.0.9", asked[0]); // the first time it is asked again, another peer is asked
        }

        [Fact]
        public void A_block_asked_for_the_first_time_or_with_no_other_holder_goes_to_the_usual_source()
        {
            var usual = Peer("10.0.0.9", 1_001);
            Assert.Same(usual, BlockDownloadService.TipRefetchSource(0, usual, new[] { usual, Peer("10.0.0.1", 1_001) }));
            Assert.Same(usual, BlockDownloadService.TipRefetchSource(3, usual, Array.Empty<NodeInfo>()));
            Assert.Equal("10.0.0.9", BlockDownloadService.TipRefetchSource(3, usual, new[] { usual }).NodeIP);
        }

        [Fact]
        public void A_block_goes_to_a_peer_whose_height_another_reports_before_one_that_alone_claims_more()
        {
            var high = Peer("10.0.0.9", 5_000_000);
            var holders = new List<NodeInfo> { high, Peer("10.0.0.1", 1_010), Peer("10.0.0.2", 1_012) };
            var network = P2PClient.NetworkHeight(holders.Select(x => x.NodeHeight).Append(1_012));

            Assert.Equal("10.0.0.2", BlockDownloadService.CorroboratedSource(high, holders, network).NodeIP);
            // A block only the high peer has is still asked of it.
            Assert.Same(high, BlockDownloadService.CorroboratedSource(high, new[] { high }, network));
        }

        [Fact]
        public void The_download_loop_asks_corroborated_peers_first_and_the_tip_block_again_in_turn()
        {
            var source = Source("Services", "BlockDownloadService.cs");
            Assert.Contains("var source = CorroboratedSource(AvailableNode, holders, P2PClient.NetworkHeight(Globals.Nodes.Values.Select(x => x.NodeHeight)));", source);
            Assert.Contains("CarriedRecordCompletion.PreferSource(heightToDownload, TipRefetchSource(tipRefetches, source, holders), holders)", source);
            Assert.Contains("taskDict[heightToDownload] = (P2PClient.GetBlock(heightToDownload, source),", source);
        }

        [Fact]
        public async Task An_operators_ban_on_a_validator_IP_says_it_did_nothing()
        {
            const string validatorIp = "198.51.100.77";
            var validator = new NetworkValidator { Address = "xPeerHeightTrustValidator", IPAddress = validatorIp };
            Globals.NetworkValidators[validator.Address] = validator;
            try
            {
                var controller = new V1Controller();

                var refused = await controller.BanPeer(validatorIp);
                Assert.Contains("not banned", refused);
                Assert.False(Globals.BannedIPs.ContainsKey(validatorIp));

                var banned = await controller.BanPeer("198.51.100.78");
                Assert.Equal("Peer(198.51.100.78) Banned!", banned);
                Assert.True(Globals.BannedIPs.ContainsKey("198.51.100.78"));
            }
            finally
            {
                Globals.NetworkValidators.TryRemove(validator.Address, out _);
            }
        }
    }
}
