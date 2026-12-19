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
    /// The startup sync check (StartupService.CatchUpAtStart, run by DownloadBlocksOnStart) lets a node be marked synced, which lets it cast and start its
    /// validator. With three or more peers reporting it measures against the highest report, an outlier above the second
    /// passed over; with fewer, it needs a tip under 90 s old, or the fallback wait and the highest report. The loop is
    /// driven against peers' hubs that answer the height probe as a node does. Lag eviction and the choice of a download
    /// source keep the second-highest report.
    /// </summary>
    [Collection("DbContextSequential")]
    public class StartupSyncCheckTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Peers>? _priorBanned = Globals.BannedIPs;

        public StartupSyncCheckTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"startup_sync_check_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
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

        /// <summary>
        /// A peer's /blockchain hub: answers the height probe with the height set for it (the connection's <c>peer</c>
        /// query), and a block request at once with a copy this node refuses, so the download makes no progress.
        /// </summary>
        public sealed class HeightPeerHub : Microsoft.AspNetCore.SignalR.Hub
        {
            public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> Heights = new();

            private string Peer => Microsoft.AspNetCore.SignalR.GetHttpContextExtensions.GetHttpContext(Context)!.Request.Query["peer"].ToString();

            public long SendBlockHeight() => Heights.TryGetValue(Peer, out var height) ? height : -1;

            public Block SendBlock(long previous) =>
                new Block { Height = previous + 1, Hash = $"refused-{Peer}-{Guid.NewGuid():N}", PrevHash = "0", ChainRefId = "x", Transactions = new List<Transaction>() };
        }

        private sealed record Outcome(bool Synced, TimeSpan Elapsed);

        /// <summary>
        /// Runs the startup sync loop on a testnet node at <paramref name="tip"/>, its tip <paramref name="tipAgeSeconds"/>
        /// old, with one connected peer per entry of <paramref name="peerHeights"/> reporting that height, until it finds the
        /// node at the network's height or <paramref name="watchFor"/> passes; then stops it as a resync would.
        /// </summary>
        private static async Task<Outcome> RunStartupSync(long tip, long tipAgeSeconds, long[] peerHeights, TimeSpan watchFor, long fallbackSeconds)
        {
            var priorNodes = Globals.Nodes.ToArray();
            var priorTip = Globals.LastBlock;
            var priorMax = P2PClient.MaxHeight();
            var priorResyncing = Globals.IsResyncing;
            var priorTestNet = Globals.IsTestNet;
            var priorFallback = StartupService.SyncFallbackSeconds;
            HeightPeerHub.Heights.Clear();

            var host = new WebHostBuilder()
                .UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0))
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(o => o.MaximumParallelInvocationsPerClient = 200); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<HeightPeerHub>("/blockchain")); })
                .Build();
            host.Start();
            var port = new Uri(host.ServerFeatures.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First()).Port;
            var connections = new List<HubConnection>();
            Task? loop = null;
            try
            {
                Globals.Nodes.Clear();
                for (var i = 0; i < peerHeights.Length; i++)
                {
                    var ip = $"10.0.1.{i + 1}";
                    HeightPeerHub.Heights[ip] = peerHeights[i];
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
                    Globals.Nodes[ip] = new NodeInfo { NodeIP = ip, NodeHeight = 0, Connection = connection };
                }
                Globals.LastBlock = new Block { Height = tip, Hash = "tip", Timestamp = TimeUtil.GetTime() - tipAgeSeconds };
                Globals.IsTestNet = true;
                Globals.IsResyncing = false;
                BlockDownloadService.BlockDict.Clear();
                // As the height-check loop sets it from the peers' reports (Program.BlockHeightCheckLoop).
                P2PClient.UpdateMaxHeight(peerHeights.Max());
                StartupService.SyncFallbackSeconds = fallbackSeconds;

                var watch = System.Diagnostics.Stopwatch.StartNew();
                // The loop DownloadBlocksOnStart runs; when it returns outside a resync, the node is marked synced.
                loop = StartupService.CatchUpAtStart();
                var synced = await Task.WhenAny(loop, Task.Delay(watchFor)) == loop;
                return new Outcome(synced, watch.Elapsed);
            }
            finally
            {
                Globals.IsResyncing = true;
                BlockDownloadService.RequestAbort();
                if (loop != null)
                    await loop.WaitAsync(TimeSpan.FromSeconds(60));
                foreach (var connection in connections) await connection.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
                host.Dispose();
                BlockDownloadService.BlockDict.Clear();
                // A validation the loop started and did not wait for is over before the database is closed.
                await BlockValidatorService.ValidateBlocks(true);
                Globals.Nodes.Clear();
                foreach (var (ip, node) in priorNodes) Globals.Nodes[ip] = node;
                Globals.LastBlock = priorTip;
                Globals.IsResyncing = priorResyncing;
                Globals.IsTestNet = priorTestNet;
                StartupService.SyncFallbackSeconds = priorFallback;
                P2PClient.UpdateMaxHeight(priorMax);
            }
        }

        private const long Tip = 10_000;
        private const long OldTip = 3_600; // an hour: a node that was down, or a halted chain
        private static readonly TimeSpan Settles = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task Two_peers_one_echoing_the_nodes_own_height_do_not_make_a_node_with_an_old_tip_synced()
        {
            // One peer echoes the node's height; the other is 500 ahead. The fallback wait passes within the watch.
            var outcome = await RunStartupSync(Tip, OldTip, new[] { Tip, Tip + 500 }, TimeSpan.FromSeconds(4), fallbackSeconds: 1);
            Assert.False(outcome.Synced);
        }

        [Fact]
        public async Task Nodes_restarted_together_with_one_running_peer_and_one_stale_sibling_are_not_synced_while_far_behind()
        {
            // The sibling restarted with the node and holds about its height; the running peer is far ahead.
            var outcome = await RunStartupSync(Tip, OldTip, new[] { Tip + 1, Tip + 2_000 }, TimeSpan.FromSeconds(4), fallbackSeconds: 1);
            Assert.False(outcome.Synced);
        }

        [Fact]
        public async Task Three_honest_peers_at_the_nodes_height_make_it_synced_without_waiting()
        {
            // A fallback far longer than the watch: the three reports alone settle it.
            var outcome = await RunStartupSync(Tip, OldTip, new[] { Tip, Tip + 1, Tip + 2 }, Settles, fallbackSeconds: 3_600);
            Assert.True(outcome.Synced);
        }

        [Fact]
        public async Task With_three_peers_the_node_is_measured_against_the_highest_report_not_the_second()
        {
            // Highest 3 above the tip, second 2: the highest is no outlier, so a node 3 behind it is not synced.
            var outcome = await RunStartupSync(Tip, OldTip, new[] { Tip, Tip + 2, Tip + 3 }, TimeSpan.FromSeconds(4), fallbackSeconds: 1);
            Assert.False(outcome.Synced);
        }

        [Theory]
        [InlineData(new long[] { Tip, Tip + 1, Tip + 1_000 })]
        [InlineData(new long[] { Tip, Tip + 1, Tip + 1, Tip + 5_000_000 })]
        [InlineData(new long[] { Tip + 2, Tip + 2, Tip + 5 })]
        public async Task One_inflated_report_among_three_or_more_is_capped_at_the_second(long[] reports)
        {
            var outcome = await RunStartupSync(Tip, OldTip, reports, Settles, fallbackSeconds: 3_600);
            Assert.True(outcome.Synced);
        }

        [Theory]
        [InlineData(new long[] { Tip })]
        [InlineData(new long[] { Tip, Tip })]
        [InlineData(new long[] { Tip, Tip + 1 })]
        public async Task A_cold_start_with_few_peers_and_an_old_tip_is_synced_after_the_fallback_wait(long[] reports)
        {
            const long fallback = 3;
            var outcome = await RunStartupSync(Tip, OldTip, reports, Settles, fallbackSeconds: fallback);
            Assert.True(outcome.Synced);
            // The clock reads whole seconds, so the wait can come in up to a second short.
            Assert.True(outcome.Elapsed >= TimeSpan.FromSeconds(fallback - 1), $"synced after {outcome.Elapsed}, before the fallback wait");
        }

        [Fact]
        public async Task With_few_peers_a_fresh_tip_is_synced_at_once_and_one_peer_claiming_more_does_not_hold_it()
        {
            var outcome = await RunStartupSync(Tip, 5, new[] { Tip, Tip + 1 }, Settles, fallbackSeconds: 3_600);
            Assert.True(outcome.Synced);
            outcome = await RunStartupSync(Tip, 5, new[] { Tip, Tip + 5_000 }, Settles, fallbackSeconds: 3_600);
            Assert.True(outcome.Synced);
        }

        [Fact]
        public void The_check_counts_only_reporting_peers_and_failed_probes_do_not_make_three()
        {
            var old = new Block { Height = Tip, Timestamp = TimeUtil.GetTime() - OldTip };
            var now = TimeUtil.GetTime();
            // Two reports and a failed probe: fewer than three, old tip, the wait not over.
            Assert.False(StartupService.AtNetworkHeightAtStart(old, new long[] { Tip, Tip, -1 }, now, now));
            Assert.Equal(-1, P2PClient.SyncCheckHeight(new long[] { Tip, Tip, -1 }));
            // The wait over: measured against the highest report.
            Assert.True(StartupService.AtNetworkHeightAtStart(old, new long[] { Tip, Tip + 2, -1 }, now, now - StartupService.SyncFallbackSeconds));
            Assert.False(StartupService.AtNetworkHeightAtStart(old, new long[] { Tip, Tip + 3, -1 }, now, now - StartupService.SyncFallbackSeconds));
            // Never heard from a peer: no fallback.
            Assert.False(StartupService.AtNetworkHeightAtStart(old, new long[] { Tip }, now, -1));
            // An outlier exactly at the margin is kept; one block more is passed over.
            Assert.Equal(Tip + 2, P2PClient.SyncCheckHeight(new long[] { Tip, Tip, Tip + 2 }));
            Assert.Equal(Tip, P2PClient.SyncCheckHeight(new long[] { Tip, Tip, Tip + 3 }));
        }

        [Fact]
        public void Lag_eviction_and_the_download_source_keep_the_second_highest_report()
        {
            // Reports where the startup sync check and the network height differ.
            var reports = new long[] { Tip, Tip + 2, Tip + 3 };
            Assert.Equal(Tip + 3, P2PClient.SyncCheckHeight(reports));
            Assert.Equal(Tip + 2, P2PClient.NetworkHeight(reports));
            Assert.Equal(Tip, P2PClient.NetworkHeight(new long[] { Tip, Tip + 2_000 }));

            // The download source: the highest holder at or below the network height, not the one alone above it.
            var holders = new List<NodeInfo>
            {
                new() { NodeIP = "10.0.1.1", NodeHeight = Tip + 2 },
                new() { NodeIP = "10.0.1.2", NodeHeight = Tip + 3 },
            };
            Assert.Equal("10.0.1.1", BlockDownloadService.CorroboratedSource(holders[1], holders, P2PClient.NetworkHeight(reports)).NodeIP);

            // Lag eviction in both height-check loops reads the network height just before it drops a peer.
            foreach (var (file, peers) in new[] { (new[] { "Program.cs" }, "Globals.Nodes.Values"), (new[] { "Services", "ValidatorService.cs" }, "Globals.ValidatorNodes.Values") })
            {
                var source = Source(file);
                var eviction = source.IndexOf("if (node.NodeHeight < MaxHeight - 3)", StringComparison.Ordinal);
                var measure = source.LastIndexOf($"var MaxHeight = Math.Max(Globals.LastBlock.Height, P2PClient.NetworkHeight({peers}.Select(x => x.NodeHeight)));", eviction, StringComparison.Ordinal);
                Assert.True(eviction > 0 && measure > 0 && eviction - measure < 400, $"{string.Join('/', file)}: the eviction's height is the network height");
                Assert.DoesNotContain("SyncCheckHeight", source);
            }
            Assert.DoesNotContain("SyncCheckHeight", Source("Services", "BlockDownloadService.cs"));
        }

        private static string Source(params string[] path)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(new[] { dir.FullName, "VerifiedXCore" }.Concat(path).ToArray())))
                dir = dir.Parent;
            Assert.NotNull(dir);
            return File.ReadAllText(Path.Combine(new[] { dir!.FullName, "VerifiedXCore" }.Concat(path).ToArray()));
        }
    }
}
