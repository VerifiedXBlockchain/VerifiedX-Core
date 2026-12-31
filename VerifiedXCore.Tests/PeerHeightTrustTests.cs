using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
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
    /// A height only one peer reports is not taken as the network's: lag eviction measures against the highest height at
    /// least two peers report, and so does the startup sync check (StartupSyncCheckTests). A block at the tip's next height goes first to a peer whose height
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
        [Trait("Category", "CodeRules")]
        [InlineData("Program.cs", "Globals.Nodes.Values")]
        [InlineData("Services/ValidatorService.cs", "Globals.ValidatorNodes.Values")]
        public void Lag_eviction_measures_against_the_network_height(string file, string peers)
        {
            var source = Source(file.Split('/'));
            var eviction = source.IndexOf("if (node.NodeHeight < behindBelow)", StringComparison.Ordinal);
            var measure = eviction < 0 ? -1 : source.LastIndexOf($"var behindBelow = P2PClient.BehindBelow({peers}.Select(x => x.NodeHeight));", eviction, StringComparison.Ordinal);
            Assert.True(eviction > 0 && measure > 0 && eviction - measure < 400, "the eviction's height is the network height, read just before it");
            var noted = source.IndexOf("PeerConnectionBackoff.MarkLagEvicted(node.NodeIP, probeFailed: node.NodeHeight < 0, node.NodeHeight);", eviction, StringComparison.Ordinal);
            Assert.True(noted > 0 && noted - eviction < 600, "the height of a dropped peer goes on counting (P2PClient.MayBeBehind)");
            Assert.Equal(P2PClient.NetworkHeight(new[] { long.MaxValue / 2, long.MaxValue }) - 3, P2PClient.BehindBelow(new[] { long.MaxValue / 2, long.MaxValue }));
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void The_startup_sync_waits_while_more_than_5_above_the_network_height()
        {
            // Whether it is synced is StartupSyncCheckTests'; both it and the ahead-of-the-network wait read the network height.
            var source = Source("Services", "StartupService.cs");
            Assert.Contains("var reported = Globals.Nodes.Values.Select(x => x.NodeHeight).ToList();", source);
            Assert.Contains("var networkHeight = P2PClient.NetworkHeight(reported);", source);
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
            public static int EmptyAtTheTip;
            public static string? AlwaysEmpty;

            public async Task<Block> SendBlock(long previous)
            {
                var peer = Microsoft.AspNetCore.SignalR.GetHttpContextExtensions.GetHttpContext(Context)!.Request.Query["peer"].ToString();
                var height = previous + 1;
                Asked.Enqueue((peer, height));
                if (height != AnsweredAtOnce)
                    await Held.Task;
                else if (peer == AlwaysEmpty) return null!;
                else if (EmptyAtTheTip > 0 && System.Threading.Interlocked.Decrement(ref EmptyAtTheTip) >= 0)
                    return null!;
                else if (peer == Slow)
                    await Task.Delay(SlowBy);
                return new Block { Height = height, Hash = $"refused-{peer}-{Guid.NewGuid():N}", PrevHash = "0", ChainRefId = "x", Transactions = new List<Transaction>() };
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        [InlineData(-1)]
        public async Task The_download_loop_asks_a_corroborated_peer_first_then_the_others_in_turn_and_a_lone_higher_peer_last(int emptyReplies)
        {
            BlockPeerHub.EmptyAtTheTip = emptyReplies;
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

                if (emptyReplies < 0)
                    BlockPeerHub.AlwaysEmpty = BlockDownloadService.CorroboratedSource(peers[0], peers, tip + 5).NodeIP;
                var download = BlockDownloadService.GetAllBlocks();
                await download.WaitAsync(TimeSpan.FromSeconds(60));

                var tipAsks = BlockPeerHub.Asked.Where(a => a.Height == tip + 1).Select(a => a.Peer).ToList();

                if (emptyReplies < 0)
                {
                    var silent = BlockPeerHub.AlwaysEmpty!;
                    Assert.Equal(silent, tipAsks[0]);
                    Assert.Equal(3, tipAsks.Count(ip => ip == silent));
                    Assert.NotEqual(silent, tipAsks.Last());
                    Assert.True(BlockDownloadService.AnsweredSlowly(Globals.Nodes[silent]));
                    Assert.Equal(BlockDownloadService.MAX_TIP_REFETCHES_WITHOUT_PROGRESS + 3, tipAsks.Count);
                    return;
                }
                // An empty answer is tried again at the same source. Even if both are empty,
                // neither counts as a refused block or loses the source its next turn.
                if (emptyReplies == 2)
                {
                    Assert.Equal(tipAsks[0], tipAsks[1]);
                    Assert.True(Globals.Nodes.ContainsKey(tipAsks[0]));
                    Assert.Equal(tipAsks[0], tipAsks[5]);
                    Assert.Equal(0, Globals.Nodes[tipAsks[0]].EmptyBlockAnswers);
                    Assert.Equal(BlockDownloadService.MAX_TIP_REFETCHES_WITHOUT_PROGRESS + 2, tipAsks.Count);
                    return;
                }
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
                BlockPeerHub.EmptyAtTheTip = 0;
                BlockPeerHub.AlwaysEmpty = null;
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
        public async Task The_download_loop_drops_no_peer_for_its_bandwidth()
        {
            const long tip = 4_000;
            var priorNodes = Globals.Nodes.ToArray();
            var priorTip = Globals.LastBlock;
            var priorMax = P2PClient.MaxHeight();
            var priorSynced = Globals.IsChainSynced;
            BlockPeerHub.Asked.Clear();
            BlockPeerHub.AnsweredAtOnce = tip + 1;
            BlockPeerHub.Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var (host, connect, connections) = BlockPeers();
            try
            {
                // Samples as answers build them over more than a minute each: one peer at a tenth of the others' bandwidth.
                var peers = new List<NodeInfo>();
                foreach (var (ip, bytes) in new[] { ("10.0.0.1", 10_000_000L), ("10.0.0.2", 12_000_000L), ("10.0.0.3", 11_000_000L), ("10.0.0.4", 1_000_000L) })
                {
                    var peer = await connect(ip, tip + 1);
                    peer.SendingBlockTime = 61_000;
                    peer.TotalDataSent = bytes;
                    peers.Add(peer);
                }
                Globals.Nodes.Clear();
                foreach (var peer in peers) Globals.Nodes[peer.NodeIP] = peer;
                Globals.LastBlock = new Block { Height = tip, Hash = "tip" };
                Globals.IsChainSynced = false;
                BlockDownloadService.BlockDict.Clear();
                P2PClient.UpdateMaxHeight(tip + 1);

                await BlockDownloadService.GetAllBlocks().WaitAsync(TimeSpan.FromSeconds(60));

                // The loop ran its course (every fetch of the refused block), and every peer is still there.
                Assert.Equal(BlockDownloadService.MAX_TIP_REFETCHES_WITHOUT_PROGRESS, BlockPeerHub.Asked.Count(a => a.Height == tip + 1));
                Assert.Equal(new[] { "10.0.0.1", "10.0.0.2", "10.0.0.3", "10.0.0.4" }, Globals.Nodes.Keys.OrderBy(x => x, StringComparer.Ordinal));
            }
            finally
            {
                BlockPeerHub.Held.TrySetResult();
                foreach (var connection in connections) await connection.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
                host.Dispose();
                BlockDownloadService.BlockDict.Clear();
                await BlockValidatorService.ValidateBlocks(true);
                Globals.Nodes.Clear();
                foreach (var (ip, node) in priorNodes) Globals.Nodes[ip] = node;
                Globals.LastBlock = priorTip;
                Globals.IsChainSynced = priorSynced;
                P2PClient.UpdateMaxHeight(priorMax);
            }
        }

        [Fact]
        public async Task With_the_staged_blocks_over_the_buffer_one_pending_requests_peer_is_dropped_and_the_run_ends()
        {
            const long tip = 5_000;
            var priorNodes = Globals.Nodes.ToArray();
            var priorTip = Globals.LastBlock;
            var priorMax = P2PClient.MaxHeight();
            var priorSynced = Globals.IsChainSynced;
            var priorWait = BlockDownloadService.StaleBufferWaitSeconds;
            BlockPeerHub.Asked.Clear();
            BlockPeerHub.AnsweredAtOnce = tip + 1;
            BlockPeerHub.Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var (host, connect, connections) = BlockPeers();
            try
            {
                // Blocks far above the tip, staged as downloads are, holding more than the buffer: about 10 MB each.
                BlockDownloadService.BlockDict.Clear();
                for (var i = 0; i < 6; i++)
                    Assert.True(BlockStaging.Stage(new Block { Height = tip + 50 + i, Hash = $"big-{i}", PrevHash = "0", ChainRefId = "x",
                        ValidatorAnswer = new string('p', 10_000_000), MerkleRoot = "", Transactions = new List<Transaction>() }, "10.0.0.9"));
                Assert.True(BlockStaging.StagedBytes() > BlockDownloadService.MaxDownloadBuffer);

                // Two peers at different heights: the tip's next block goes to one and is answered (refused) at once, the
                // block after it to the other and stays pending.
                var a = await connect("10.0.0.1", tip + 60);
                var b = await connect("10.0.0.2", tip + 61);
                Globals.Nodes.Clear();
                Globals.Nodes[a.NodeIP] = a;
                Globals.Nodes[b.NodeIP] = b;
                Globals.LastBlock = new Block { Height = tip, Hash = "tip" };
                Globals.IsChainSynced = false;
                P2PClient.UpdateMaxHeight(tip + 61);
                BlockDownloadService.StaleBufferWaitSeconds = -1; // over the buffer for as long as it takes

                await BlockDownloadService.GetAllBlocks().WaitAsync(TimeSpan.FromSeconds(30));

                // The peer of the one pending request was dropped, once, and the run ended: nothing more was asked.
                Assert.Equal(new[] { ("10.0.0.1", tip + 1), ("10.0.0.2", tip + 2) }, BlockPeerHub.Asked.OrderBy(x => x.Height).ToArray());
                Assert.Equal(new[] { "10.0.0.1" }, Globals.Nodes.Keys.ToArray());
                Assert.True(SpinWait.SpinUntil(() => b.Connection.State != HubConnectionState.Connected, TimeSpan.FromSeconds(5)));
                await Task.Delay(300);
                Assert.Equal(2, BlockPeerHub.Asked.Count);
            }
            finally
            {
                BlockDownloadService.StaleBufferWaitSeconds = priorWait;
                BlockPeerHub.Held.TrySetResult();
                foreach (var connection in connections) await connection.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
                host.Dispose();
                BlockDownloadService.BlockDict.Clear();
                await BlockValidatorService.ValidateBlocks(true);
                Globals.Nodes.Clear();
                foreach (var (ip, node) in priorNodes) Globals.Nodes[ip] = node;
                Globals.LastBlock = priorTip;
                Globals.IsChainSynced = priorSynced;
                P2PClient.UpdateMaxHeight(priorMax);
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
