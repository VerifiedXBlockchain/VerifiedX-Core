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

        /// <summary>
        /// One round of the download loop for the tip's next block, with <paramref name="peers"/> as the node's peers,
        /// the first of them asked first.
        /// </summary>
        private static async Task DownloadNextAsync(IReadOnlyList<NodeInfo> peers)
        {
            var tip = Tip;
            foreach (var peer in peers) peer.NodeHeight = tip + 1;
            if (peers.Count > 1)
                do BlockDownloadService.PeerOrderSalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
                while (BlockDownloadService.CorroboratedSource(null!, peers, tip + 1).NodeIP != peers[0].NodeIP);
            Globals.Nodes.Clear();
            foreach (var peer in peers) Globals.Nodes[peer.NodeIP] = peer;
            BlockDownloadService.BlockDict.Clear();
            P2PClient.UpdateMaxHeight(tip + 1);
            await BlockDownloadService.GetAllBlocks().WaitAsync(TimeSpan.FromSeconds(60));
        }

        /// <summary>The same block as <paramref name="block"/> one second later: valid, with another hash.</summary>
        private VfxBlock OneSecondLater(VfxBlock block)
        {
            var later = Relayed(block);
            later.Timestamp += 1;
            later.Hash = later.GetBlockHash();
            later.ValidatorSignature = SignatureService.CreateSignature(later.Hash, Producer.Key, Producer.Pub);
            return later;
        }

        private sealed class Scene : IAsyncDisposable
        {
            private readonly KeyValuePair<string, NodeInfo>[] _priorNodes = Globals.Nodes.ToArray();
            private readonly long _priorMax = P2PClient.MaxHeight();
            private readonly byte[] _priorSalt = BlockDownloadService.PeerOrderSalt;
            private readonly long _priorFloor = P2PClient.BandwidthSampleFloorMs;
            private readonly bool _priorSynced = Globals.IsChainSynced;
            private readonly bool _priorV2 = Globals.UseV2BlockDownload;
            public readonly IWebHost Host;
            public readonly Func<string, long, Task<NodeInfo>> Connect;
            private readonly List<Microsoft.AspNetCore.SignalR.Client.HubConnection> _connections;

            public Scene()
            {
                PeerHeightTrustTests.BlockPeerHub.Asked.Clear();
                PeerHeightTrustTests.BlockPeerHub.Delay = TimeSpan.FromMilliseconds(20);
                Globals.IsChainSynced = false;
                (Host, Connect, _connections) = PeerHeightTrustTests.BlockPeers();
            }

            public async ValueTask DisposeAsync()
            {
                PeerHeightTrustTests.BlockPeerHub.Answer = null;
                PeerHeightTrustTests.BlockPeerHub.ListAnswer = null;
                PeerHeightTrustTests.BlockPeerHub.Delay = TimeSpan.Zero;
                P2PClient.BandwidthSampleFloorMs = _priorFloor;
                BlockDownloadService.PeerOrderSalt = _priorSalt;
                Globals.IsChainSynced = _priorSynced;
                Globals.UseV2BlockDownload = _priorV2;
                foreach (var connection in _connections) await connection.DisposeAsync();
                await Host.StopAsync(TimeSpan.FromSeconds(2));
                Host.Dispose();
                BlockDownloadService.BlockDict.Clear();
                await BlockValidatorService.ValidateBlocks(true);
                Globals.Nodes.Clear();
                foreach (var (ip, node) in _priorNodes) Globals.Nodes[ip] = node;
                P2PClient.UpdateMaxHeight(_priorMax);
            }
        }

        [Fact]
        public async Task A_peer_whose_answers_staging_refuses_builds_samples_and_is_dropped()
        {
            await Start();
            await using var scene = new Scene();
            // Every peer but the refused one answers with the next block, which this node accepts.
            PeerHeightTrustTests.BlockPeerHub.Answer = (peer, height) => peer == "10.0.0.4"
                ? new VfxBlock { Height = height, Hash = "", PrevHash = "0", ChainRefId = "test-chain", Transactions = new List<Transaction>() }
                : Relayed(NextBlock(null, null));
            var a = await scene.Connect("10.0.0.1", Tip + 1);
            var b = await scene.Connect("10.0.0.2", Tip + 1);
            var c = await scene.Connect("10.0.0.3", Tip + 1);
            var refused = await scene.Connect("10.0.0.4", Tip + 1);

            await DownloadNextAsync(new[] { a });
            await DownloadNextAsync(new[] { b });
            // Its answer is the right height but has no hash: staging takes nothing, and the block goes to the other peer.
            var before = Tip;
            await DownloadNextAsync(new[] { refused, c });
            Assert.Equal(before + 1, Tip);
            Assert.Contains(PeerHeightTrustTests.BlockPeerHub.Asked, x => x.Peer == "10.0.0.4");

            Assert.True(refused.SendingBlockTime > 0);
            Assert.Equal(0, refused.TotalDataSent);
            Assert.All(new[] { a, b, c }, p => Assert.True(p.TotalDataSent > 0));

            Globals.Nodes.Clear();
            foreach (var peer in new[] { a, b, c, refused }) Globals.Nodes[peer.NodeIP] = peer;
            P2PClient.BandwidthSampleFloorMs = 0;
            await P2PClient.DropLowBandwidthPeers();
            Assert.Equal(new[] { "10.0.0.1", "10.0.0.2", "10.0.0.3" }, Globals.Nodes.Keys.OrderBy(x => x, StringComparer.Ordinal));
        }

        [Fact]
        public async Task An_honest_peer_whose_block_loses_to_a_competing_one_is_not_dropped_for_that_alone()
        {
            await Start();
            await using var scene = new Scene();
            VfxBlock? servedByB = null;
            PeerHeightTrustTests.BlockPeerHub.Answer = (peer, height) => servedByB != null && peer == "10.0.0.2"
                ? Relayed(servedByB)
                : Relayed(NextBlock(null, null));
            var a = await scene.Connect("10.0.0.1", Tip + 1);
            var b = await scene.Connect("10.0.0.2", Tip + 1);
            var c = await scene.Connect("10.0.0.3", Tip + 1);
            foreach (var peer in new[] { a, b, c, a, b, c })
                await DownloadNextAsync(new[] { peer });

            // A competing valid block for the next height is already staged (as a block passed on by a caster would be),
            // with the lower hash; the block B serves loses the fork choice to it.
            var first = NextBlock(null, null);
            var second = OneSecondLater(first);
            var (winner, loser) = string.CompareOrdinal(first.Hash, second.Hash) < 0 ? (first, second) : (second, first);
            Assert.True(BlockStaging.Stage(Relayed(winner), "10.0.0.9"));
            servedByB = loser;
            var bytesBefore = b.TotalDataSent;
            var before = Tip;
            Globals.Nodes.Clear();
            Globals.Nodes[b.NodeIP] = b;
            b.NodeHeight = Tip + 1;
            P2PClient.UpdateMaxHeight(Tip + 1);
            await BlockDownloadService.GetAllBlocks().WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(before + 1, Tip);
            Assert.Equal(winner.Hash, Globals.LastBlock.Hash);
            Assert.Equal(bytesBefore, b.TotalDataSent); // the losing copy's bytes do not count, its time does

            Globals.Nodes.Clear();
            foreach (var peer in new[] { a, b, c }) Globals.Nodes[peer.NodeIP] = peer;
            P2PClient.BandwidthSampleFloorMs = 0;
            await P2PClient.DropLowBandwidthPeers();
            Assert.True(Globals.Nodes.ContainsKey("10.0.0.2"));
        }

        [Fact]
        public async Task On_the_block_list_path_each_answers_time_counts_and_its_blocks_bytes_only_once_accepted()
        {
            await Start();
            await using var scene = new Scene();
            VfxBlock? listed = null;
            PeerHeightTrustTests.BlockPeerHub.ListAnswer = (peer, start, end) => peer == "10.0.0.1"
                ? new List<Block> { Relayed(listed ??= NextBlock(null, null)) }
                : new List<Block> { new VfxBlock { Height = start, Hash = $"padded-{Guid.NewGuid():N}", PrevHash = "0", ChainRefId = "test-chain",
                    ValidatorAnswer = new string('p', 200_000), Transactions = new List<Transaction>() } };
            var honest = await scene.Connect("10.0.0.1", Tip + 1);
            var padder = await scene.Connect("10.0.0.2", Tip + 1);
            Globals.Nodes.Clear();
            Globals.Nodes[honest.NodeIP] = honest;
            Globals.Nodes[padder.NodeIP] = padder;
            P2PClient.UpdateMaxHeight(Tip + 1);
            var before = Tip;
            Globals.UseV2BlockDownload = true;

            await BlockDownloadService.GetAllBlocksV2().WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(before + 1, Tip);
            Assert.Equal(listed!.Hash, Globals.LastBlock.Hash);
            Assert.All(new[] { honest, padder }, p => Assert.True(p.SendingBlockTime > 0));
            Assert.Equal(BlockStaging.LocalSize(Relayed(listed)), honest.TotalDataSent);
            Assert.Equal(0, padder.TotalDataSent);
        }

        /// <summary>The next block, valid, with a certificate padded by one attestation whose signature is far too long.</summary>
        private VfxBlock PaddedCertificate()
        {
            var block = Relayed(NextBlock(null, null));
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = new List<CasterAttestation> { new() { CasterAddress = Casters[0].Address, Signature = new string('s', 300_000) } },
            };
            return block;
        }

        [Fact]
        public async Task Two_peers_serving_accepted_blocks_with_a_padded_certificate_do_not_get_the_honest_peer_dropped()
        {
            await Start();
            await using var scene = new Scene();
            PeerHeightTrustTests.BlockPeerHub.Answer = (peer, height) => peer == "10.0.0.1" ? Relayed(NextBlock(null, null)) : PaddedCertificate();
            var honest = await scene.Connect("10.0.0.1", Tip + 1);
            var padders = new[] { await scene.Connect("10.0.0.2", Tip + 1), await scene.Connect("10.0.0.3", Tip + 1) };
            var start = Tip;
            foreach (var peer in new[] { honest, padders[0], honest, padders[1] })
                await DownloadNextAsync(new[] { peer });
            Assert.Equal(start + 4, Tip); // every block was taken, the padded ones too

            // Each block counts as what staging kept: the padded attestation was cut off, so no padder counts its 300 KB.
            Assert.All(padders, p => Assert.InRange(p.TotalDataSent, 1, 50_000));
            Assert.InRange(honest.TotalDataSent, 1, 100_000);

            Globals.Nodes.Clear();
            foreach (var peer in padders.Prepend(honest)) Globals.Nodes[peer.NodeIP] = peer;
            P2PClient.BandwidthSampleFloorMs = 0;
            await P2PClient.DropLowBandwidthPeers();
            Assert.True(Globals.Nodes.ContainsKey("10.0.0.1"));
        }

        [Fact]
        public async Task A_blocks_bytes_go_to_the_peer_record_that_carried_its_request_not_to_a_newer_one_for_that_address()
        {
            await Start();
            await using var scene = new Scene();
            PeerHeightTrustTests.BlockPeerHub.Answer = (peer, height) => Relayed(NextBlock(null, null));
            var asked = await scene.Connect("10.0.0.1", Tip + 1);
            var block = await P2PClient.GetBlock(Tip + 1, asked);
            Assert.NotNull(block);

            // The peer reconnects before the block is judged: a new record takes its address.
            var reconnected = await scene.Connect("10.0.0.1", Tip + 1);
            Globals.Nodes.Clear();
            Globals.Nodes[reconnected.NodeIP] = reconnected;
            Assert.True(BlockStaging.Stage(block, "10.0.0.1"));
            await BlockValidatorService.ValidateBlocks(true);

            Assert.Equal(block.Height, Tip);
            Assert.Equal(BlockStaging.StagedSize(block.Hash), asked.TotalDataSent);
            Assert.Equal(0, reconnected.TotalDataSent);
        }
    }
}
