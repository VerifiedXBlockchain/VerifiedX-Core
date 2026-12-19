using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A height only one peer reports is not taken as the network's: lag eviction and the startup sync measure against
    /// the highest height at least two peers report. A block at the tip's next height goes first to a peer whose height
    /// another peer also reports, and asked for again to each such peer that has it in turn, in an order drawn per node;
    /// the download loop is driven against peers' hubs to show it. An operator's ban that the node does not carry out
    /// says so.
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
        public void A_block_asked_for_again_goes_to_each_corroborated_peer_in_turn_and_then_to_one_that_alone_claims_more()
        {
            var lone = Peer("10.0.0.9", 5_000_000); // reports far more than any other peer
            var top = Peer("10.0.0.5", 1_002);
            var holders = new List<NodeInfo> { lone, top, Peer("10.0.0.1", 1_001), Peer("10.0.0.2", 1_001) };
            var network = P2PClient.NetworkHeight(holders.Select(x => x.NodeHeight).Append(1_002));
            var usual = BlockDownloadService.CorroboratedSource(lone, holders, network);
            Assert.Same(top, usual);

            // Asked for 1, 2, ... times before: the values the download loop sends after the first fetch.
            var asked = Enumerable.Range(1, 6).Select(refetch => BlockDownloadService.TipRefetchSource(refetch, usual, holders, network).NodeIP).ToList();

            // The other two corroborated holders first, then the one that alone claims more, then the usual source again.
            Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, asked.Take(2).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal("10.0.0.9", asked[2]);
            Assert.Equal("10.0.0.5", asked[3]);
            Assert.Equal(asked.Take(2), asked.Skip(4).Take(2));
        }

        [Fact]
        public void The_one_honest_peer_ahead_of_a_peer_that_keeps_serving_refused_copies_is_still_asked()
        {
            // The node is at 1,000: an honest peer at 2,000 and another at 1,500. The network height is 1,500, so the
            // peer at 1,500 is asked first; asked again, the block goes to the honest peer.
            var honest = Peer("10.0.0.1", 2_000);
            var other = Peer("10.0.0.2", 1_500);
            var holders = new List<NodeInfo> { honest, other };
            var network = P2PClient.NetworkHeight(holders.Select(x => x.NodeHeight));
            var usual = BlockDownloadService.CorroboratedSource(honest, holders, network);

            Assert.Same(other, usual);
            Assert.Same(honest, BlockDownloadService.TipRefetchSource(1, usual, holders, network));
            Assert.Same(other, BlockDownloadService.TipRefetchSource(2, usual, holders, network));
        }

        [Fact]
        public void A_block_asked_for_the_first_time_or_with_no_other_holder_goes_to_the_usual_source()
        {
            var usual = Peer("10.0.0.9", 1_001);
            // 0: not asked for before (the download loop's first fetch of a height).
            Assert.Same(usual, BlockDownloadService.TipRefetchSource(0, usual, new[] { usual, Peer("10.0.0.1", 1_001) }, 1_001));
            Assert.Same(usual, BlockDownloadService.TipRefetchSource(3, usual, Array.Empty<NodeInfo>(), 1_001));
            Assert.Equal("10.0.0.9", BlockDownloadService.TipRefetchSource(3, usual, new[] { usual }, 1_001).NodeIP);
            // Only a peer that alone claims more has it: it is still asked.
            var lone = Peer("10.0.0.8", 5_000_000);
            Assert.Equal("10.0.0.8", BlockDownloadService.TipRefetchSource(1, usual, new[] { lone }, 1_000).NodeIP);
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
        public void Among_peers_at_the_same_height_the_source_is_not_the_lowest_address_but_drawn_per_node()
        {
            var saved = BlockDownloadService.PeerOrderSalt;
            try
            {
                var holders = new List<NodeInfo> { Peer("10.0.0.1", 1_005), Peer("10.0.0.2", 1_005), Peer("10.0.0.3", 1_005) };
                var picked = new HashSet<string>();
                for (var draw = 0; draw < 64; draw++)
                {
                    BlockDownloadService.PeerOrderSalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
                    var first = BlockDownloadService.CorroboratedSource(null!, holders, 1_005).NodeIP;
                    // The same on every call while the node runs, whatever order the peers are listed in.
                    Assert.Equal(first, BlockDownloadService.CorroboratedSource(null!, Enumerable.Reverse(holders).ToList(), 1_005).NodeIP);
                    picked.Add(first);
                }
                Assert.Equal(3, picked.Count);
            }
            finally
            {
                BlockDownloadService.PeerOrderSalt = saved;
            }
        }

        // ── The download loop itself ─────────────────────────────────────────────────────────────

        /// <summary>
        /// A peer's /blockchain hub as the download loop asks it: every request is noted with the peer it was sent to (the
        /// connection's <c>peer</c> query). The tip's next block is answered at once with a copy this node refuses (its
        /// previous hash is "0", ValidateBlock()-1); any other height waits until the test lets it go.
        /// </summary>
        public sealed class BlockPeerHub : Microsoft.AspNetCore.SignalR.Hub
        {
            public static readonly System.Collections.Concurrent.ConcurrentQueue<(string Peer, long Height)> Asked = new();
            public static long AnsweredAtOnce;
            public static TaskCompletionSource Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
            /// <summary>A peer that answers the tip's next block correctly but only after <see cref="SlowBy"/>.</summary>
            public static string? Slow;
            public static TimeSpan SlowBy;
            /// <summary>The Size the answered block claims for itself (0: none).</summary>
            public static long ClaimedSize;
            /// <summary>When set, what each peer answers for a height instead (after <see cref="Delay"/>).</summary>
            public static Func<string, long, Block>? Answer;
            public static TimeSpan Delay;

            /// <summary>When set, the blocks a peer's block list holds for a span (the list path, GetAllBlocksV2).</summary>
            public static Func<string, long, long, List<Block>>? ListAnswer;

            public long? SendBlockSpan(long start, long buffer) => ListAnswer == null ? null : start;

            public string SendBlockList(long start, long end)
            {
                var peer = Microsoft.AspNetCore.SignalR.GetHttpContextExtensions.GetHttpContext(Context)!.Request.Query["peer"].ToString();
                Asked.Enqueue((peer, start));
                var blocks = ListAnswer?.Invoke(peer, start, end);
                return blocks == null || blocks.Count == 0 ? "0" : Newtonsoft.Json.JsonConvert.SerializeObject(blocks).ToCompress();
            }

            public async Task<Block> SendBlock(long previous)
            {
                var peer = Microsoft.AspNetCore.SignalR.GetHttpContextExtensions.GetHttpContext(Context)!.Request.Query["peer"].ToString();
                var height = previous + 1;
                Asked.Enqueue((peer, height));
                if (Answer != null)
                {
                    await Task.Delay(Delay);
                    return Answer(peer, height);
                }
                if (height != AnsweredAtOnce)
                    await Held.Task;
                else if (peer == Slow)
                    await Task.Delay(SlowBy);
                return new Block { Height = height, Hash = $"refused-{peer}-{Guid.NewGuid():N}", PrevHash = "0", ChainRefId = "x", Size = ClaimedSize, Transactions = new List<Transaction>() };
            }
        }

        [Fact]
        public async Task The_download_loop_asks_a_corroborated_peer_first_then_the_others_in_turn_and_a_lone_higher_peer_last()
        {
            const long tip = 1_000;
            var priorNodes = Globals.Nodes.ToArray();
            var priorTip = Globals.LastBlock;
            var priorMax = P2PClient.MaxHeight();
            var priorSynced = Globals.IsChainSynced;
            BlockPeerHub.Asked.Clear();
            BlockPeerHub.AnsweredAtOnce = tip + 1;
            BlockPeerHub.Held = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var host = new Microsoft.AspNetCore.Hosting.WebHostBuilder()
                .UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0))
                // A peer answers many of one connection's calls at once, as the node's own hub does (StartupP2P).
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(o => o.MaximumParallelInvocationsPerClient = 200); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<BlockPeerHub>("/blockchain")); })
                .Build();
            host.Start();
            var port = new Uri(host.ServerFeatures.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First()).Port;
            var connections = new List<HubConnection>();
            try
            {
                async Task<NodeInfo> Connected(string ip, long height)
                {
                    // As the node dials a peer (P2PClient.Connect).
                    var connection = new HubConnectionBuilder().WithBoundedReplies()
                        .WithUrl($"http://127.0.0.1:{port}/blockchain?peer={ip}", options =>
                        {
                            options.Transports = HubTransports.Allowed;
                            options.StayAtItsHost();
                        })
                        .Build();
                    await connection.StartAsync();
                    connections.Add(connection);
                    return new NodeInfo { NodeIP = ip, NodeHeight = height, Connection = connection };
                }

                // Two peers agree on 1,005; one is at 1,001 (the lowest, so the first batch used to send it the tip's next
                // block); one alone claims 1,006.
                var peers = new[]
                {
                    await Connected("10.0.0.1", tip + 5),
                    await Connected("10.0.0.2", tip + 5),
                    await Connected("10.0.0.3", tip + 1),
                    await Connected("10.0.0.4", tip + 6),
                };
                Globals.Nodes.Clear();
                foreach (var peer in peers) Globals.Nodes[peer.NodeIP] = peer;
                Globals.LastBlock = new Block { Height = tip, Hash = "tip" };
                Globals.IsChainSynced = false;
                BlockDownloadService.BlockDict.Clear();
                P2PClient.UpdateMaxHeight(tip + 6);

                var download = BlockDownloadService.GetAllBlocks();
                await download.WaitAsync(TimeSpan.FromSeconds(60));

                var tipAsks = BlockPeerHub.Asked.Where(a => a.Height == tip + 1).Select(a => a.Peer).ToList();

                // The loop gave up on the refused block after its cap, each fetch counted once.
                Assert.Equal(BlockDownloadService.MAX_TIP_REFETCHES_WITHOUT_PROGRESS, tipAsks.Count);
                // First to a peer whose height another also reports, at the highest such height.
                Assert.Contains(tipAsks[0], new[] { "10.0.0.1", "10.0.0.2" });
                // Then to each other corroborated holder in turn, and only then to the peer that alone claims more.
                Assert.Equal(new[] { "10.0.0.1", "10.0.0.2", "10.0.0.3" }, tipAsks.Take(3).OrderBy(x => x, StringComparer.Ordinal));
                Assert.Equal("10.0.0.4", tipAsks[3]);
                for (var i = 4; i < tipAsks.Count; i++)
                    Assert.Equal(tipAsks[i % 4], tipAsks[i]);
            }
            finally
            {
                BlockPeerHub.Held.TrySetResult();
                foreach (var connection in connections) await connection.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
                host.Dispose();
                BlockDownloadService.BlockDict.Clear();
                // A validation the loop started and did not wait for is over before the database is closed.
                await BlockValidatorService.ValidateBlocks(true);
                Globals.Nodes.Clear();
                foreach (var (ip, node) in priorNodes) Globals.Nodes[ip] = node;
                Globals.LastBlock = priorTip;
                Globals.IsChainSynced = priorSynced;
                P2PClient.UpdateMaxHeight(priorMax);
            }
        }

        [Fact]
        public void A_peer_whose_last_answer_was_slow_is_passed_over_while_another_holder_is_not()
        {
            var slow = Peer("10.0.0.5", 1_002);
            slow.SlowAnswerUntil = VerifiedXCore.Utilities.TimeUtil.GetTime() + 60;
            var holders = new List<NodeInfo> { slow, Peer("10.0.0.1", 1_002), Peer("10.0.0.2", 1_001) };

            var usual = BlockDownloadService.CorroboratedSource(slow, holders, 1_002);
            Assert.Equal("10.0.0.1", usual.NodeIP); // not the slow peer at the same height
            var asked = Enumerable.Range(1, 6).Select(refetch => BlockDownloadService.TipRefetchSource(refetch, usual, holders, 1_002).NodeIP).ToList();
            Assert.DoesNotContain("10.0.0.5", asked);

            // When every holder answered slowly, they are still asked.
            foreach (var holder in holders) holder.SlowAnswerUntil = slow.SlowAnswerUntil;
            Assert.Contains(BlockDownloadService.CorroboratedSource(null!, holders, 1_002).NodeIP, new[] { "10.0.0.5", "10.0.0.1" });
            Assert.NotNull(BlockDownloadService.TipRefetchSource(1, usual, holders, 1_002));
        }

        [Fact]
        public async Task The_download_loop_passes_over_a_corroborated_source_that_answers_just_under_the_timeout()
        {
            const long tip = 2_000;
            var priorNodes = Globals.Nodes.ToArray();
            var priorTip = Globals.LastBlock;
            var priorMax = P2PClient.MaxHeight();
            var priorSynced = Globals.IsChainSynced;
            var priorSalt = BlockDownloadService.PeerOrderSalt;
            var priorTimeout = P2PClient.BlockRequestTimeoutMs;
            BlockPeerHub.Asked.Clear();
            BlockPeerHub.AnsweredAtOnce = tip + 1;
            BlockPeerHub.Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
            BlockPeerHub.Slow = "10.0.0.1";
            BlockPeerHub.SlowBy = TimeSpan.FromMilliseconds(700);
            P2PClient.BlockRequestTimeoutMs = 1_000; // the slow answer comes in under it, past its half

            var host = new Microsoft.AspNetCore.Hosting.WebHostBuilder()
                .UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0))
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(o => o.MaximumParallelInvocationsPerClient = 200); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<BlockPeerHub>("/blockchain")); })
                .Build();
            host.Start();
            var port = new Uri(host.ServerFeatures.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First()).Port;
            var connections = new List<HubConnection>();
            try
            {
                async Task<NodeInfo> Connected(string ip, long height)
                {
                    var connection = new HubConnectionBuilder().WithBoundedReplies()
                        .WithUrl($"http://127.0.0.1:{port}/blockchain?peer={ip}", options =>
                        {
                            options.Transports = HubTransports.Allowed;
                            options.StayAtItsHost();
                        })
                        .Build();
                    await connection.StartAsync();
                    connections.Add(connection);
                    return new NodeInfo { NodeIP = ip, NodeHeight = height, Connection = connection };
                }

                var peers = new[] { await Connected("10.0.0.1", tip + 5), await Connected("10.0.0.2", tip + 5), await Connected("10.0.0.3", tip + 1) };
                // A salt that makes the slow peer the first one asked.
                do BlockDownloadService.PeerOrderSalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
                while (BlockDownloadService.CorroboratedSource(null!, peers, tip + 5).NodeIP != "10.0.0.1");

                Globals.Nodes.Clear();
                foreach (var peer in peers) Globals.Nodes[peer.NodeIP] = peer;
                Globals.LastBlock = new Block { Height = tip, Hash = "tip" };
                Globals.IsChainSynced = false;
                BlockDownloadService.BlockDict.Clear();
                P2PClient.UpdateMaxHeight(tip + 5);

                await BlockDownloadService.GetAllBlocks().WaitAsync(TimeSpan.FromSeconds(60));

                var tipAsks = BlockPeerHub.Asked.Where(a => a.Height == tip + 1).Select(a => a.Peer).ToList();
                Assert.Equal(BlockDownloadService.MAX_TIP_REFETCHES_WITHOUT_PROGRESS, tipAsks.Count);
                Assert.Equal("10.0.0.1", tipAsks[0]);
                // After its slow answer it is not asked again while the others answer at once.
                Assert.Equal(1, tipAsks.Count(a => a == "10.0.0.1"));
                Assert.True(BlockDownloadService.AnsweredSlowly(peers[0]));
            }
            finally
            {
                BlockPeerHub.Held.TrySetResult();
                BlockPeerHub.Slow = null;
                P2PClient.BlockRequestTimeoutMs = priorTimeout;
                BlockDownloadService.PeerOrderSalt = priorSalt;
                foreach (var connection in connections) await connection.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
                host.Dispose();
                BlockDownloadService.BlockDict.Clear();
                // A validation the loop started and did not wait for is over before the database is closed.
                await BlockValidatorService.ValidateBlocks(true);
                Globals.Nodes.Clear();
                foreach (var (ip, node) in priorNodes) Globals.Nodes[ip] = node;
                Globals.LastBlock = priorTip;
                Globals.IsChainSynced = priorSynced;
                P2PClient.UpdateMaxHeight(priorMax);
            }
        }

        /// <summary>Peers' hubs on one loopback port (<see cref="BlockPeerHub"/>), and a way to dial one as the node does.</summary>
        internal static (Microsoft.AspNetCore.Hosting.IWebHost Host, Func<string, long, Task<NodeInfo>> Connect, List<HubConnection> Connections) BlockPeers()
        {
            var host = new Microsoft.AspNetCore.Hosting.WebHostBuilder()
                .UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0))
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(o => o.MaximumParallelInvocationsPerClient = 200); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<BlockPeerHub>("/blockchain")); })
                .Build();
            host.Start();
            var port = new Uri(host.ServerFeatures.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First()).Port;
            var connections = new List<HubConnection>();
            async Task<NodeInfo> Connect(string ip, long height)
            {
                var connection = new HubConnectionBuilder().WithBoundedReplies()
                    .WithUrl($"http://127.0.0.1:{port}/blockchain?peer={ip}", options =>
                    {
                        options.Transports = HubTransports.Allowed;
                        options.StayAtItsHost();
                    })
                    .Build();
                await connection.StartAsync();
                connections.Add(connection);
                return new NodeInfo { NodeIP = ip, NodeHeight = height, Connection = connection };
            }
            return (host, Connect, connections);
        }

        [Fact]
        public async Task A_downloaded_block_counts_once_judged_by_its_measured_length_not_by_the_size_it_claims()
        {
            BlockPeerHub.AnsweredAtOnce = 3_001;
            BlockPeerHub.ClaimedSize = 2_000_000;
            var priorNodes = Globals.Nodes.ToArray();
            var (host, connect, connections) = BlockPeers();
            try
            {
                Globals.Nodes.Clear();
                var node = await connect("10.0.0.1", 3_001);
                Globals.Nodes[node.NodeIP] = node;
                var block = await P2PClient.GetBlock(3_001, node);
                var refused = await P2PClient.GetBlock(3_001, node);

                Assert.NotNull(block);
                Assert.Equal(2_000_000, block.Size);
                // Each answer's time counts when it comes; no bytes before the block is judged.
                Assert.Equal(0, node.TotalDataSent);
                var time = node.SendingBlockTime;
                Assert.True(time > 0);

                // Accepted: its length as measured here, and no more time; refused: nothing more.
                P2PClient.JudgedDownload(block, node.NodeIP, accepted: true);
                Assert.Equal(BlockStaging.LocalSize(block), node.TotalDataSent);
                Assert.True(node.TotalDataSent < 10_000);
                P2PClient.JudgedDownload(refused, node.NodeIP, accepted: false);
                Assert.Equal(BlockStaging.LocalSize(block), node.TotalDataSent);
                Assert.Equal(time, node.SendingBlockTime);
                // Judged once.
                P2PClient.JudgedDownload(block, node.NodeIP, accepted: true);
                Assert.Equal(BlockStaging.LocalSize(block), node.TotalDataSent);
            }
            finally
            {
                Globals.Nodes.Clear();
                foreach (var (ip, n) in priorNodes) Globals.Nodes[ip] = n;
                BlockPeerHub.ClaimedSize = 0;
                foreach (var connection in connections) await connection.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
                host.Dispose();
            }
        }

        [Fact]
        public async Task With_an_odd_number_of_peers_sampled_the_one_below_half_the_median_bandwidth_is_dropped()
        {
            var priorNodes = Globals.Nodes.ToArray();
            var (host, connect, connections) = BlockPeers();
            try
            {
                Globals.Nodes.Clear();
                // Bandwidth as GetBlock accumulates it: bytes received over the milliseconds the answers took.
                foreach (var (ip, bytes) in new[] { ("10.0.0.1", 10_000_000L), ("10.0.0.2", 12_000_000L), ("10.0.0.3", 1_000_000L) })
                {
                    var node = await connect(ip, 1_000);
                    node.SendingBlockTime = 61_000;
                    node.TotalDataSent = bytes;
                    Globals.Nodes[ip] = node;
                }

                await P2PClient.DropLowBandwidthPeers();

                Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, Globals.Nodes.Keys.OrderBy(x => x, StringComparer.Ordinal));
            }
            finally
            {
                Globals.Nodes.Clear();
                foreach (var (ip, node) in priorNodes) Globals.Nodes[ip] = node;
                foreach (var connection in connections) await connection.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
                host.Dispose();
            }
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
