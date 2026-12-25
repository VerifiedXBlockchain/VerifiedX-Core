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
    /// The startup sync check (StartupService.CatchUpAtStart, run by DownloadBlocksOnStart) lets a node be marked synced,
    /// which lets it cast and start its validator. It measures against the network height (P2PClient.NetworkHeight, the
    /// second-highest report), unchanged; with a tip 90 s old or more, a testnet node or caster also needs 3 or more peers
    /// reporting a height, or 1 or 2 reporting for the wait straight, after which it goes back to the plain rule and logs
    /// that once. A mainnet node that is no caster still needs a fresh tip. The loop is driven against peers' hubs that answer
    /// the height probe as a node does. Lag eviction and the choice of a download source keep the network height.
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

        /// <summary>Console lines written while it is set, kept and passed on.</summary>
        private sealed class ConsoleTap : TextWriter
        {
            private readonly TextWriter _inner;
            public readonly System.Collections.Concurrent.ConcurrentQueue<string> Lines = new();
            public ConsoleTap(TextWriter inner) => _inner = inner;
            public override System.Text.Encoding Encoding => _inner.Encoding;
            public override void Write(char value) => _inner.Write(value);
            public override void WriteLine(string? value) { Lines.Enqueue(value ?? ""); _inner.WriteLine(value); }
        }

        private const string FewPeersNotice = "measuring against the network height alone";

        /// <summary>
        /// A node whose startup sync loop runs against peers' hubs: <see cref="Set"/> sets the peers (adding, changing and
        /// dropping them while the loop runs), <see cref="Start"/> starts the loop, <see cref="Synced"/> waits for it to find
        /// the node at the network's height. Disposing stops it as a resync would and puts every global back.
        /// </summary>
        private sealed class SyncRun : IAsyncDisposable
        {
            private readonly Microsoft.AspNetCore.Hosting.IWebHost _host;
            private readonly int _port;
            private readonly Dictionary<string, HubConnection> _connections = new();
            private readonly KeyValuePair<string, NodeInfo>[] _priorNodes = Globals.Nodes.ToArray();
            private readonly Block _priorTip = Globals.LastBlock;
            private readonly long _priorMax = P2PClient.MaxHeight();
            private readonly bool _priorResyncing = Globals.IsResyncing, _priorTestNet = Globals.IsTestNet, _priorCaster = Globals.IsBlockCaster;
            private readonly long _priorWait = StartupService.FewPeersWaitSeconds;
            private readonly TextWriter _priorOut = Console.Out;
            public readonly ConsoleTap Tap;
            private Task? _loop;
            public readonly System.Diagnostics.Stopwatch Watch = new();

            public SyncRun(long tip, long tipAgeSeconds, bool testNet, long waitSeconds)
            {
                HeightPeerHub.Heights.Clear();
                _host = new WebHostBuilder()
                    .UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0))
                    .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(o => o.MaximumParallelInvocationsPerClient = 200); })
                    .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<HeightPeerHub>("/blockchain")); })
                    .Build();
                _host.Start();
                _port = new Uri(_host.ServerFeatures.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First()).Port;
                Globals.Nodes.Clear();
                Globals.LastBlock = new Block { Height = tip, Hash = "tip", Timestamp = TimeUtil.GetTime() - tipAgeSeconds };
                Globals.IsTestNet = testNet;
                Globals.IsBlockCaster = false;
                Globals.IsResyncing = false;
                BlockDownloadService.BlockDict.Clear();
                StartupService.FewPeersWaitSeconds = waitSeconds;
                Tap = new ConsoleTap(_priorOut);
                Console.SetOut(Tap);
            }

            /// <summary>The peers by height: a peer not named is dropped, a new one dialled as the node dials (P2PClient.Connect).</summary>
            public async Task Set(params long[] heights)
            {
                var wanted = heights.Select((h, i) => (ip: $"10.0.1.{i + 1}", h)).ToList();
                foreach (var (ip, h) in wanted)
                {
                    HeightPeerHub.Heights[ip] = h;
                    if (_connections.ContainsKey(ip)) continue;
                    var connection = new HubConnectionBuilder().WithBoundedReplies()
                        .WithUrl($"http://127.0.0.1:{_port}/blockchain?peer={ip}", options =>
                        {
                            options.Transports = HubTransports.Allowed;
                            options.StayAtItsHost();
                        })
                        .Build();
                    await connection.StartAsync();
                    _connections[ip] = connection;
                    // P2PClient.Connect probes a peer's height before it adds it.
                    Globals.Nodes[ip] = new NodeInfo { NodeIP = ip, NodeHeight = h, Connection = connection };
                }
                foreach (var ip in _connections.Keys.Except(wanted.Select(w => w.ip)).ToList())
                {
                    Globals.Nodes.TryRemove(ip, out _);
                    await _connections[ip].DisposeAsync();
                    _connections.Remove(ip);
                }
                // As the height-check loop sets it from the peers' reports (Program.BlockHeightCheckLoop).
                if (heights.Length > 0) P2PClient.UpdateMaxHeight(heights.Max());
            }

            /// <summary>Every peer's connection closes, as when they go away; the node drops them itself.</summary>
            public async Task Drop()
            {
                foreach (var connection in _connections.Values) await connection.DisposeAsync();
                _connections.Clear();
            }

            public void Start()
            {
                Watch.Start();
                _loop = StartupService.CatchUpAtStart();
            }

            /// <summary>Whether the loop found the node at the network's height within <paramref name="within"/>.</summary>
            public async Task<bool> Synced(TimeSpan within) => await Task.WhenAny(_loop!, Task.Delay(within)) == _loop;

            public int Notices => Tap.Lines.Count(l => l.Contains(FewPeersNotice));

            public async ValueTask DisposeAsync()
            {
                try
                {
                    Globals.IsResyncing = true;
                    BlockDownloadService.RequestAbort();
                    if (_loop != null)
                        await _loop.WaitAsync(TimeSpan.FromSeconds(60));
                }
                finally
                {
                    Console.SetOut(_priorOut);
                    try
                    {
                        foreach (var connection in _connections.Values) await connection.DisposeAsync();
                        await _host.StopAsync(TimeSpan.FromSeconds(2));
                    }
                    finally
                    {
                        _host.Dispose();
                        BlockDownloadService.BlockDict.Clear();
                        try
                        {
                            // A validation the loop started and did not wait for is over before the database is closed.
                            await BlockValidatorService.ValidateBlocks(true);
                        }
                        finally
                        {
                            Globals.Nodes.Clear();
                            foreach (var (ip, node) in _priorNodes) Globals.Nodes[ip] = node;
                            Globals.LastBlock = _priorTip;
                            Globals.IsResyncing = _priorResyncing;
                            Globals.IsTestNet = _priorTestNet;
                            Globals.IsBlockCaster = _priorCaster;
                            StartupService.FewPeersWaitSeconds = _priorWait;
                            P2PClient.UpdateMaxHeight(_priorMax);
                        }
                    }
                }
            }
        }

        private const long Tip = 10_000;
        private const long OldTip = 3_600; // an hour: a node that was down, or a halted chain
        private static readonly TimeSpan Settles = TimeSpan.FromSeconds(30);

        [Theory]
        [InlineData(new long[] { Tip, Tip })]
        [InlineData(new long[] { Tip + 1, Tip + 2_000 })] // a sibling restarted with the node, and a running peer far ahead
        [InlineData(new long[] { Tip })]
        public async Task With_one_or_two_peers_and_an_old_tip_the_node_waits_then_goes_back_to_the_network_height_and_logs_it_once(long[] reports)
        {
            const long wait = 3;
            await using var run = new SyncRun(Tip, OldTip, testNet: true, waitSeconds: wait);
            await run.Set(reports);
            run.Start();
            // Not before the wait.
            Assert.False(await run.Synced(TimeSpan.FromSeconds(wait - 1.5)));
            Assert.Equal(0, run.Notices);
            Assert.True(await run.Synced(Settles));
            Assert.True(run.Watch.Elapsed >= TimeSpan.FromSeconds(wait - 1), $"synced after {run.Watch.Elapsed}");
            Assert.Equal(1, run.Notices);
        }

        [Fact]
        public async Task The_notice_that_the_wait_is_over_is_logged_once_while_the_node_stays_behind()
        {
            await using var run = new SyncRun(Tip, OldTip, testNet: true, waitSeconds: 1);
            await run.Set(Tip + 10, Tip + 10); // two peers agree on a height 10 above the node
            run.Start();
            Assert.False(await run.Synced(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, run.Notices);
        }

        [Theory]
        [InlineData(new long[] { Tip, Tip, Tip + 1 })]
        [InlineData(new long[] { Tip, Tip + 1, Tip + 2, Tip + 5_000_000 })] // one peer far above the rest is passed over
        public async Task Three_or_more_peers_reporting_settle_it_on_the_plain_rule_without_waiting(long[] reports)
        {
            await using var run = new SyncRun(Tip, OldTip, testNet: true, waitSeconds: 3_600);
            await run.Set(reports);
            run.Start();
            Assert.True(await run.Synced(Settles));
            Assert.Equal(0, run.Notices);
        }

        [Fact]
        public async Task Three_or_more_peers_two_agreeing_on_more_are_believed()
        {
            await using var run = new SyncRun(Tip, OldTip, testNet: true, waitSeconds: 1);
            await run.Set(Tip, Tip + 10, Tip + 10);
            run.Start();
            Assert.False(await run.Synced(TimeSpan.FromSeconds(4)));
        }

        [Theory]
        [InlineData(new long[] { Tip, Tip + 1 })]
        [InlineData(new long[] { Tip, Tip + 5_000 })] // one peer alone claiming more does not hold it
        public async Task A_fresh_tip_is_synced_at_once(long[] reports)
        {
            await using var run = new SyncRun(Tip, 5, testNet: true, waitSeconds: 3_600);
            await run.Set(reports);
            run.Start();
            Assert.True(await run.Synced(Settles));
        }

        [Fact]
        public async Task The_wait_starts_again_when_a_third_peer_reports()
        {
            const long wait = 4;
            await using var run = new SyncRun(Tip, OldTip, testNet: true, waitSeconds: wait);
            await run.Set(Tip + 10, Tip + 10); // behind both: the wait runs, the node is not synced
            run.Start();
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            // A third peer reports: the wait for one or two is off, and the node is still behind.
            await run.Set(Tip + 10, Tip + 10, Tip + 10);
            Assert.False(await run.Synced(TimeSpan.FromSeconds(4)));
            // Two peers again, now at the node's height: the wait starts again from here.
            var back = run.Watch.Elapsed;
            await run.Set(Tip + 10, Tip + 10);
            await run.Set(Tip, Tip);
            Assert.True(await run.Synced(Settles));
            Assert.True(run.Watch.Elapsed - back >= TimeSpan.FromSeconds(wait - 1), $"synced {run.Watch.Elapsed - back} after the third peer left");
            Assert.Equal(1, run.Notices);
        }

        [Fact]
        public async Task The_wait_starts_again_when_every_peer_drops()
        {
            const long wait = 4;
            await using var run = new SyncRun(Tip, OldTip, testNet: true, waitSeconds: wait);
            await run.Set(Tip, Tip); // at the node's height: nothing to download, the wait runs
            run.Start();
            Assert.False(await run.Synced(TimeSpan.FromSeconds(1.5)));
            await run.Drop();
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Empty(Globals.Nodes); // the loop dropped the closed connections
            // The first wait would be over by now; after the drop it starts again.
            var back = run.Watch.Elapsed;
            await run.Set(Tip, Tip);
            Assert.True(await run.Synced(Settles));
            Assert.True(run.Watch.Elapsed - back >= TimeSpan.FromSeconds(wait - 1), $"synced {run.Watch.Elapsed - back} after the peers came back");
        }

        [Theory]
        [InlineData(new long[] { Tip, Tip })]
        [InlineData(new long[] { Tip, Tip, Tip })]
        public async Task A_mainnet_node_that_is_no_caster_with_an_old_tip_still_waits(long[] reports)
        {
            await using var run = new SyncRun(Tip, OldTip, testNet: false, waitSeconds: 1);
            await run.Set(reports);
            run.Start();
            Assert.False(await run.Synced(TimeSpan.FromSeconds(4)));
            Assert.Equal(0, run.Notices);
        }

        [Fact]
        public async Task A_mainnet_caster_with_an_old_tip_and_two_peers_waits_then_goes_back_to_the_network_height()
        {
            const long wait = 3;
            await using var run = new SyncRun(Tip, OldTip, testNet: false, waitSeconds: wait);
            Globals.IsBlockCaster = true; // put back by the run
            await run.Set(Tip, Tip);
            run.Start();
            Assert.False(await run.Synced(TimeSpan.FromSeconds(wait - 1.5)));
            Assert.True(await run.Synced(Settles));
            Assert.Equal(1, run.Notices);
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void Lag_eviction_and_the_download_source_keep_the_network_height()
        {
            // The network height is the second-highest report, or the only one.
            Assert.Equal(Tip + 2, P2PClient.NetworkHeight(new long[] { Tip, Tip + 2, Tip + 3 }));
            Assert.Equal(Tip, P2PClient.NetworkHeight(new long[] { Tip, Tip + 2_000 }));

            // The download source: the highest holder at or below the network height, not the one alone above it.
            var holders = new List<NodeInfo>
            {
                new() { NodeIP = "10.0.1.1", NodeHeight = Tip + 2 },
                new() { NodeIP = "10.0.1.2", NodeHeight = Tip + 3 },
            };
            Assert.Equal("10.0.1.1", BlockDownloadService.CorroboratedSource(holders[1], holders, P2PClient.NetworkHeight(new long[] { Tip, Tip + 2, Tip + 3 })).NodeIP);

            // Lag eviction in both height-check loops reads the network height just before it drops a peer.
            foreach (var (file, peers) in new[] { (new[] { "Program.cs" }, "Globals.Nodes.Values"), (new[] { "Services", "ValidatorService.cs" }, "Globals.ValidatorNodes.Values") })
            {
                var source = Source(file);
                var eviction = source.IndexOf("if (node.NodeHeight < MaxHeight - 3)", StringComparison.Ordinal);
                var measure = source.LastIndexOf($"var MaxHeight = Math.Max(Globals.LastBlock.Height, P2PClient.NetworkHeight({peers}.Select(x => x.NodeHeight)));", eviction, StringComparison.Ordinal);
                Assert.True(eviction > 0 && measure > 0 && eviction - measure < 400, $"{string.Join('/', file)}: the eviction's height is the network height");
            }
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
