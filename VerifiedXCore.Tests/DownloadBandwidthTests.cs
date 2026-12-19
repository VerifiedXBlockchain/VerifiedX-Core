using Microsoft.AspNetCore.Hosting;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A peer's bandwidth, which the download loop uses to drop slow peers, counts only blocks this node accepted. Two
    /// peers answering padded copies that are refused do not become the measure that drops an honest peer. Driven
    /// through the download loop against peers' hubs, with a block this node accepts.
    /// </summary>
    [Collection("DbContextSequential")]
    public class DownloadBandwidthTests : MembershipChainTestBase
    {
        [Fact]
        public async Task Padded_refused_copies_from_two_peers_do_not_get_the_honest_peer_dropped()
        {
            await Start();
            var tip = Tip;
            var valid = NextBlock(null, null);
            var priorNodes = Globals.Nodes.ToArray();
            var priorMax = P2PClient.MaxHeight();
            var priorSalt = BlockDownloadService.PeerOrderSalt;
            var priorFloor = P2PClient.BandwidthSampleFloorMs;
            var priorSynced = Globals.IsChainSynced;
            PeerHeightTrustTests.BlockPeerHub.Asked.Clear();
            PeerHeightTrustTests.BlockPeerHub.Delay = TimeSpan.FromMilliseconds(20);
            PeerHeightTrustTests.BlockPeerHub.Answer = (peer, height) => peer == "10.0.0.1"
                ? Relayed(valid)
                // Refused (its previous hash is not the tip's), and padded to look like a lot of data delivered fast.
                : new VfxBlock { Height = height, Hash = $"padded-{peer}-{Guid.NewGuid():N}", PrevHash = "0", ChainRefId = "test-chain",
                    ValidatorAnswer = new string('p', 200_000), Transactions = new List<Transaction>() };
            var (host, connect, connections) = PeerHeightTrustTests.BlockPeers();
            try
            {
                var honest = await connect("10.0.0.1", tip + 1);
                var padders = new[] { await connect("10.0.0.2", tip + 1), await connect("10.0.0.3", tip + 1) };
                var peers = padders.Prepend(honest).ToList();
                // A salt that has the two padders asked first, the honest peer last.
                do BlockDownloadService.PeerOrderSalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
                while (BlockDownloadService.CorroboratedSource(null!, peers, tip + 1).NodeIP != "10.0.0.2"
                       || BlockDownloadService.TipRefetchSource(1, padders[0], peers, tip + 1).NodeIP != "10.0.0.3");

                Globals.Nodes.Clear();
                foreach (var peer in peers) Globals.Nodes[peer.NodeIP] = peer;
                Globals.IsChainSynced = false;
                BlockDownloadService.BlockDict.Clear();
                P2PClient.UpdateMaxHeight(tip + 1);

                await BlockDownloadService.GetAllBlocks().WaitAsync(TimeSpan.FromSeconds(60));

                Assert.Equal(new[] { "10.0.0.2", "10.0.0.3", "10.0.0.1" }, PeerHeightTrustTests.BlockPeerHub.Asked.Select(a => a.Peer));
                Assert.Equal(tip + 1, Globals.LastBlock.Height); // the honest peer's block was taken
                Assert.Equal(BlockStaging.LocalSize(Relayed(valid)), honest.TotalDataSent);
                Assert.All(padders, p => Assert.Equal(0, p.TotalDataSent));
                Assert.All(peers, p => Assert.True(p.SendingBlockTime > 0));

                // Every peer has a sample; the honest one is not below half the median, and stays.
                P2PClient.BandwidthSampleFloorMs = 0;
                await P2PClient.DropLowBandwidthPeers();
                Assert.True(Globals.Nodes.ContainsKey("10.0.0.1"));
            }
            finally
            {
                PeerHeightTrustTests.BlockPeerHub.Answer = null;
                PeerHeightTrustTests.BlockPeerHub.Delay = TimeSpan.Zero;
                P2PClient.BandwidthSampleFloorMs = priorFloor;
                BlockDownloadService.PeerOrderSalt = priorSalt;
                Globals.IsChainSynced = priorSynced;
                foreach (var connection in connections) await connection.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
                host.Dispose();
                BlockDownloadService.BlockDict.Clear();
                await BlockValidatorService.ValidateBlocks(true);
                Globals.Nodes.Clear();
                foreach (var (ip, node) in priorNodes) Globals.Nodes[ip] = node;
                P2PClient.UpdateMaxHeight(priorMax);
            }
        }
    }
}
