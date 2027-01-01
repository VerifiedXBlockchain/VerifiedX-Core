using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VerifiedXCore.Data;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The P2P port holds a bounded number of connections from one source and from all sources together, closes a
    /// banned address's connections, and keeps one /blockchain hub connection per address: a newer one replaces the
    /// older, and the older one closing does not remove the newer one's entry. Driven over real sockets against the port
    /// as the node configures it (<see cref="P2PConnectionLimits.ConfigureKestrel"/> and <see cref="StartupP2P"/>).
    /// </summary>
    [Collection("DbContextSequential")]
    public class P2PConnectionLimitsTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, VerifiedXCore.Models.Peers>? _priorBanned = Globals.BannedIPs;
        private readonly int _priorPort = Globals.Port;
        private readonly VerifiedXCore.Models.Beacons? _priorBeacon = Globals.SelfBeacon;

        public P2PConnectionLimitsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"p2p_conn_limits_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.BannedIPs = new();
            Globals.P2PPeerDict.Clear();
            Globals.SelfBeacon = new() { SelfBeaconActive = true }; // a node that runs a beacon serves its hub too
        }

        public void Dispose()
        {
            Globals.P2PPeerDict.Clear();
            Globals.BannedIPs = _priorBanned!;
            Globals.Port = _priorPort;
            Globals.SelfBeacon = _priorBeacon;
            DbContext.CloseDB();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>The P2P host as the node builds it, without its background services, on <paramref name="port"/>.</summary>
        private static IHost Host(int port, P2PConnectionLimits limits) =>
            new HostBuilder()
                .ConfigureWebHost(web => web
                    .UseKestrel(options => P2PConnectionLimits.ConfigureKestrel(options, port, limits))
                    .UseStartup<StartupP2P>()
                    .ConfigureTestServices(services =>
                    {
                        foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
                            services.Remove(hosted);
                    }))
                .Build();

        private static async Task<(IHost Host, int Port)> StartAsync(P2PConnectionLimits limits)
        {
            for (var attempt = 1; ; attempt++)
            {
                var port = FrostConnectionLimitsTests.FreePortPair();
                var host = Host(port, limits);
                try { await host.StartAsync(); return (host, port); }
                catch (IOException) when (attempt < 5) { host.Dispose(); }
            }
        }

        /// <summary>Sends a request on <paramref name="client"/> and returns what came back: "" when the server closed it.</summary>
        private static async Task<string> AskAsync(TcpClient client, int port, bool connect = true)
        {
            try
            {
                if (connect) await client.ConnectAsync(IPAddress.Loopback, port);
                var stream = client.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: p2p\r\n\r\n"));
                var buffer = new byte[256];
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var read = await stream.ReadAsync(buffer, timeout.Token);
                return Encoding.ASCII.GetString(buffer, 0, read);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                return "";
            }
        }

        [Fact]
        public void The_port_is_held_to_the_limits_before_Kestrel_decides()
        {
            var options = new KestrelServerOptions { ApplicationServices = new ServiceCollection().AddOptions().BuildServiceProvider() };
            P2PConnectionLimits.ConfigureKestrel(options, 0, P2PConnectionLimits.Server);
            Assert.Equal(P2PConnectionLimits.ServerTotal, options.Limits.MaxConcurrentConnections);
            // Hubs that gave their place up and are still closing leave the known validators' places alone.
            Assert.Equal(P2PConnectionLimits.Total + P2PConnectionLimits.Closing + P2PConnectionLimits.KnownTotal, options.Limits.MaxConcurrentUpgradedConnections);
            Assert.True(P2PConnectionLimits.ServerTotal > P2PConnectionLimits.Total + P2PConnectionLimits.KnownTotal + 2 * P2PConnectionLimits.Closing);
        }

        [Fact]
        public async Task One_source_holds_at_most_its_limit_and_gets_a_place_back_when_one_closes()
        {
            var limits = new P2PConnectionLimits(perSource: 3, perIPv6Site: 12, total: 100, knownTotal: 100);
            var (host, port) = await StartAsync(limits);
            var clients = new List<TcpClient>();
            try
            {
                for (var i = 0; i < 3; i++)
                {
                    var client = new TcpClient();
                    clients.Add(client);
                    Assert.StartsWith("HTTP/1.1 ", await AskAsync(client, port));
                }

                // One more from the same source is closed before anything of it is read; the open ones still work.
                using (var extra = new TcpClient())
                    Assert.Equal("", await AskAsync(extra, port));
                Assert.StartsWith("HTTP/1.1 ", await AskAsync(clients[1], port, connect: false));
                Assert.Equal(3, limits.HeldCount(IPAddress.Loopback));

                // One closes: its place is given back, and a new connection is let in.
                clients[0].Dispose();
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount() == 2, TimeSpan.FromSeconds(5)));
                using (var next = new TcpClient())
                    Assert.StartsWith("HTTP/1.1 ", await AskAsync(next, port));
            }
            finally
            {
                foreach (var client in clients) client.Dispose();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public void Every_source_together_holds_at_most_the_total_and_an_IPv6_network_is_one_source()
        {
            var limits = new P2PConnectionLimits(perSource: 2, perIPv6Site: 100, total: 5, knownTotal: 5);

            // Addresses of one IPv6 /64 share one source's places.
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("2001:db8:1:1::1")));
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("2001:db8:1:1::2")));
            Assert.Null(limits.TryAdmit(IPAddress.Parse("2001:db8:1:1::3")));

            // IPv4 hosts are sources of their own, even in one network, until the total is reached.
            var first = limits.TryAdmit(IPAddress.Parse("198.51.100.1"));
            Assert.NotNull(first);
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("198.51.100.2")));
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("198.51.100.3")));
            Assert.Null(limits.TryAdmit(IPAddress.Parse("198.51.100.4")));
            Assert.Equal(5, limits.HeldCount());

            // A place given back is taken by the next source.
            limits.Release(first!);
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("198.51.100.4")));
        }

        [Fact]
        public void The_sources_of_one_IPv6_site_share_its_limit()
        {
            var limits = new P2PConnectionLimits(perSource: 2, perIPv6Site: 3, total: 100, knownTotal: 100);

            // Three /64s of one /48: the site's limit is reached before any one of them is at its own.
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("2001:db8:5:1::1")));
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("2001:db8:5:2::1")));
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("2001:db8:5:3::1")));
            Assert.Null(limits.TryAdmit(IPAddress.Parse("2001:db8:5:4::1")));
            // Another site, and IPv4 hosts, are not affected.
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("2001:db8:6:1::1")));
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("198.51.100.1")));
        }

        [Fact]
        public void Known_validators_and_casters_have_room_when_other_sources_fill_the_total()
        {
            var limits = new P2PConnectionLimits(perSource: 2, perIPv6Site: 100, total: 3, knownTotal: 2, isKnown: address => address == "192.0.2.7");

            for (var i = 1; i <= 3; i++)
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse($"198.51.100.{i}")));
            Assert.Null(limits.TryAdmit(IPAddress.Parse("198.51.100.9")));

            // The known address still connects, up to its own limit and the known budget.
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("192.0.2.7")));
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("::ffff:192.0.2.7")));
            Assert.Null(limits.TryAdmit(IPAddress.Parse("192.0.2.7")));
        }

        [Fact]
        public void The_running_port_gives_known_validators_their_room()
        {
            var validator = new VerifiedXCore.Models.NetworkValidator { Address = "xP2PConnLimitsValidator", IPAddress = "192.0.2.44" };
            Globals.NetworkValidators[validator.Address] = validator;
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 0, knownTotal: 8,
                isKnown: a => BanService.IsCasterIP(a) || BanService.IsValidatorIP(a));
            try
            {
                Assert.Null(limits.TryAdmit(IPAddress.Parse("192.0.2.45")));
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse("192.0.2.44")));
            }
            finally { Globals.NetworkValidators.TryRemove(validator.Address, out _); }
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void The_node_builds_its_P2P_port_with_these_limits()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "Program.cs")))
                dir = dir.Parent;
            Assert.NotNull(dir);
            var program = File.ReadAllText(Path.Combine(dir!.FullName, "VerifiedXCore", "Program.cs"));
            var host = program.IndexOf(".UseStartup<StartupP2P>()", StringComparison.Ordinal);
            var limits = program.IndexOf("P2PConnectionLimits.ConfigureKestrel(options, Globals.Port, P2PConnectionLimits.Server)", StringComparison.Ordinal);
            Assert.True(host > 0 && limits > host && limits - host < 600);
        }

        [Fact]
        public void A_connection_admitted_while_its_address_is_banned_is_refused_or_closed_by_the_ban()
        {
            // The ban is recorded and its connections closed between the address being read and the place being taken:
            // the check under the gate sees the ban, so the connection does not get a place that the ban missed.
            P2PConnectionLimits? limits = null;
            limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 100, knownTotal: 100, isKnown: address =>
            {
                Globals.BannedIPs[address] = new VerifiedXCore.Models.Peers { PeerIP = address, IsBanned = true };
                limits!.CloseAll(address);
                return false;
            });

            Assert.Null(limits.TryAdmit(IPAddress.Parse("203.0.113.20")));
            Assert.Equal(0, limits.HeldCount());
        }

        [Fact]
        public void A_banned_address_gets_no_connection()
        {
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 100, knownTotal: 100);
            Globals.BannedIPs["203.0.113.9"] = new VerifiedXCore.Models.Peers { PeerIP = "203.0.113.9", IsBanned = true };

            Assert.Null(limits.TryAdmit(IPAddress.Parse("203.0.113.9")));
            Assert.Null(limits.TryAdmit(IPAddress.Parse("::ffff:203.0.113.9")));
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("203.0.113.10")));
        }

        [Fact]
        public async Task Banning_an_address_closes_every_connection_it_holds_on_the_port()
        {
            var (host, port) = await StartAsync(P2PConnectionLimits.Server);
            var clients = new List<TcpClient>();
            try
            {
                for (var i = 0; i < 3; i++)
                {
                    var client = new TcpClient();
                    clients.Add(client);
                    Assert.StartsWith("HTTP/1.1 ", await AskAsync(client, port));
                }

                BanService.BanPeer("127.0.0.1", "test", "P2PConnectionLimitsTests");
                Assert.True(Globals.BannedIPs.ContainsKey("127.0.0.1"));

                foreach (var client in clients)
                    Assert.Equal("", await AskAsync(client, port, connect: false));
                Assert.True(SpinWait.SpinUntil(() => P2PConnectionLimits.Server.HeldCount(IPAddress.Loopback) == 0, TimeSpan.FromSeconds(5)));
            }
            finally
            {
                foreach (var client in clients) client.Dispose();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        private static Microsoft.AspNetCore.SignalR.HubCallerContext Caller(string id)
        {
            var context = new Moq.Mock<Microsoft.AspNetCore.SignalR.HubCallerContext>();
            context.Setup(x => x.ConnectionId).Returns(id);
            return context.Object;
        }

        [Fact]
        public void Replacing_an_address_entry_returns_the_one_it_replaced()
        {
            var registry = new System.Collections.Concurrent.ConcurrentDictionary<string, Microsoft.AspNetCore.SignalR.HubCallerContext>();
            var a = Caller("a");
            var b = Caller("b");
            var c = Caller("c");

            Assert.Null(P2PServer.ReplaceOnAddress(registry, "198.51.100.5", a));
            // Two that read the address's entry at the same moment each replace a different one: a, then b.
            Assert.Same(a, P2PServer.ReplaceOnAddress(registry, "198.51.100.5", b));
            Assert.Same(b, P2PServer.ReplaceOnAddress(registry, "198.51.100.5", c));
            Assert.Same(c, registry["198.51.100.5"]);
            // The entry itself again replaces nothing.
            Assert.Null(P2PServer.ReplaceOnAddress(registry, "198.51.100.5", c));
        }

        [Fact]
        public async Task Connections_from_one_address_arriving_together_leave_one_open_and_the_rest_replaced()
        {
            var registry = new System.Collections.Concurrent.ConcurrentDictionary<string, Microsoft.AspNetCore.SignalR.HubCallerContext>();
            var callers = Enumerable.Range(0, 2_000).Select(i => Caller(i.ToString())).ToList();
            var replaced = new System.Collections.Concurrent.ConcurrentBag<Microsoft.AspNetCore.SignalR.HubCallerContext>();
            using var start = new ManualResetEventSlim(false);

            var tasks = callers.Select(caller => Task.Run(() =>
            {
                start.Wait();
                if (P2PServer.ReplaceOnAddress(registry, "198.51.100.6", caller) is { } prior) replaced.Add(prior);
            })).ToList();
            start.Set();
            await Task.WhenAll(tasks);

            // Every connection but the one that holds the entry was replaced, each exactly once: none stays open untracked.
            var kept = registry["198.51.100.6"];
            Assert.Equal(callers.Count - 1, replaced.Count);
            Assert.Equal(callers.Count - 1, replaced.Distinct().Count());
            Assert.DoesNotContain(kept, replaced);
        }

        private static HubConnection Hub(int port) => new HubConnectionBuilder()
            .WithUrl($"http://127.0.0.1:{port}/blockchain", o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
            })
            .Build();

        [Fact]
        public async Task A_newer_hub_connection_from_an_address_replaces_the_older_and_keeps_its_entry()
        {
            var (host, port) = await StartAsync(new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 100, knownTotal: 100));
            Globals.Port = port; // the connect-back check a new peer gets is answered at once
            var older = Hub(port);
            var newer = Hub(port);
            try
            {
                var olderClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                older.Closed += _ => { olderClosed.TrySetResult(); return Task.CompletedTask; };

                await older.StartAsync();
                Assert.True(SpinWait.SpinUntil(() => Globals.P2PPeerDict.ContainsKey("127.0.0.1"), TimeSpan.FromSeconds(10)));
                var olderId = Globals.P2PPeerDict["127.0.0.1"].ConnectionId;

                await newer.StartAsync();

                // The older connection is closed by the server, and once it is gone the address's entry is the newer one.
                await olderClosed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(500); // the older connection's disconnect has run
                Assert.Equal(HubConnectionState.Connected, newer.State);
                Assert.True(Globals.P2PPeerDict.TryGetValue("127.0.0.1", out var entry));
                Assert.NotEqual(olderId, entry!.ConnectionId);

                // The newer one closing removes its own entry.
                await newer.StopAsync();
                Assert.True(SpinWait.SpinUntil(() => !Globals.P2PPeerDict.ContainsKey("127.0.0.1"), TimeSpan.FromSeconds(10)));
            }
            finally
            {
                await older.DisposeAsync();
                await newer.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        // ── Hub transports ───────────────────────────────────────────────────────────────────────

        /// <summary>The connection token the port hands out for <paramref name="hub"/>, and the transports it offers.</summary>
        internal static async Task<(string Token, string[] Transports)> NegotiateAsync(HttpClient http, int port, string hub)
        {
            using var answer = await http.PostAsync($"http://127.0.0.1:{port}{hub}/negotiate?negotiateVersion=1", new StringContent(""));
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            using var json = System.Text.Json.JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
            var transports = json.RootElement.GetProperty("availableTransports").EnumerateArray()
                .Select(t => t.GetProperty("transport").GetString()!).ToArray();
            return (json.RootElement.GetProperty("connectionToken").GetString()!, transports);
        }

        /// <summary>
        /// What a hub connection over long polling sends: a message posted to a negotiated connection, the poll, the
        /// event stream and the close. Each is refused, the message unread.
        /// </summary>
        internal static async Task AssertOnlyAWebSocketIsTakenAsync(int port, string hub)
        {
            using var http = new HttpClient();
            var (token, transports) = await NegotiateAsync(http, port, hub);
            Assert.Equal(new[] { "WebSockets" }, transports);

            var message = new string('a', 1_000_000) + "\u001e";
            using (var posted = await http.PostAsync($"http://127.0.0.1:{port}{hub}?id={token}", new StringContent(message)))
                Assert.Equal(HttpStatusCode.MethodNotAllowed, posted.StatusCode);
            using (var poll = await http.GetAsync($"http://127.0.0.1:{port}{hub}?id={token}"))
                Assert.Equal(HttpStatusCode.MethodNotAllowed, poll.StatusCode);
            using (var events = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}{hub}?id={token}"))
            {
                events.Headers.Accept.ParseAdd("text/event-stream");
                using var stream = await http.SendAsync(events, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.MethodNotAllowed, stream.StatusCode);
            }
            using (var closed = await http.DeleteAsync($"http://127.0.0.1:{port}{hub}?id={token}"))
                Assert.Equal(HttpStatusCode.MethodNotAllowed, closed.StatusCode);

            // The same negotiated connection is still opened as a WebSocket.
            using var socket = new System.Net.WebSockets.ClientWebSocket();
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}{hub}?id={token}"), CancellationToken.None);
            Assert.Equal(System.Net.WebSockets.WebSocketState.Open, socket.State);
        }

        [Theory]
        [InlineData(HttpTransportType.LongPolling)]
        [InlineData(HttpTransportType.ServerSentEvents)]
        public async Task A_hub_connection_that_asks_for_anything_but_a_WebSocket_is_refused(HttpTransportType transport)
        {
            var (host, port) = await StartAsync(new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 100, knownTotal: 100));
            try
            {
                foreach (var hub in new[] { "/blockchain", "/beacon" })
                {
                    await using var connection = new HubConnectionBuilder()
                        .WithUrl($"http://127.0.0.1:{port}{hub}", o => o.Transports = transport)
                        .Build();
                    await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync());
                    Assert.NotEqual(HubConnectionState.Connected, connection.State);
                }
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Theory]
        [InlineData("/blockchain")]
        [InlineData("/beacon")]
        public async Task A_peer_hub_takes_only_the_request_that_opens_a_WebSocket(string hub)
        {
            var (host, port) = await StartAsync(new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 100, knownTotal: 100));
            try
            {
                await AssertOnlyAWebSocketIsTakenAsync(port, hub);
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// A peer on the previous build negotiates and allows every transport (its /blockchain, beacon, mother and
        /// adjudicator connections) or WebSockets and long polling (its validator connections): it is offered WebSockets
        /// alone, opens one, and is connected as before. So is this node's own connection (the dial-back check).
        /// </summary>
        [Fact]
        public async Task A_previous_builds_peer_and_this_nodes_own_connection_open_a_WebSocket_and_connect()
        {
            var (host, port) = await StartAsync(new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 100, knownTotal: 100));
            Globals.Port = port;
            try
            {
                foreach (var transports in new[] { HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
                                                   HttpTransportType.WebSockets | HttpTransportType.LongPolling })
                {
                    await using var previous = new HubConnectionBuilder().WithUrl($"http://127.0.0.1:{port}/blockchain", o =>
                    {
                        o.Transports = transports;
                        o.StayAtItsHost();
                    }).Build();
                    await previous.StartAsync();
                    Assert.Equal(HubConnectionState.Connected, previous.State);
                    Assert.Equal("HelloBackPeer", await previous.InvokeAsync<string>("PingBackPeer"));
                }

                Assert.True(await P2PClient.PingBackPeer("127.0.0.1"));
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>The validator port as the node builds it (ValidatorService), without its background services.</summary>
        internal static async Task<(IHost Host, int Port)> StartValidatorPortAsync(P2PConnectionLimits? limits = null)
        {
            for (var attempt = 1; ; attempt++)
            {
                var port = FrostConnectionLimitsTests.FreePortPair();
                var host = new HostBuilder()
                    .ConfigureWebHost(web => web
                        .UseKestrel(options => ValidatorService.ConfigureValidatorPort(options, port, limits ?? P2PConnectionLimits.ValidatorPort))
                        .UseStartup<StartupP2PValidator>()
                        .ConfigureTestServices(services =>
                        {
                            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
                                services.Remove(hosted);
                        }))
                    .Build();
                try { await host.StartAsync(); return (host, port); }
                catch (IOException) when (attempt < 5) { host.Dispose(); }
            }
        }

        [Theory]
        [InlineData("/consensus")]
        [InlineData("/blockcaster")]
        public async Task A_validator_hub_takes_only_the_request_that_opens_a_WebSocket(string hub)
        {
            var (host, port) = await StartValidatorPortAsync();
            try
            {
                await AssertOnlyAWebSocketIsTakenAsync(port, hub);

                await using var connection = new HubConnectionBuilder()
                    .WithUrl($"http://127.0.0.1:{port}{hub}", o => o.Transports = HttpTransportType.LongPolling)
                    .Build();
                await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync());
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>Hub connections <paramref name="host"/>'s server holds, opened or waiting for their socket.</summary>
        private static int HubConnectionsHeldBy(IHost host)
        {
            var type = typeof(HttpConnectionDispatcherOptions).Assembly.GetType("Microsoft.AspNetCore.Http.Connections.Internal.HttpConnectionManager", throwOnError: true)!;
            var held = type.GetField("_connections", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(host.Services.GetRequiredService(type));
            return ((System.Collections.ICollection)held!).Count;
        }

        /// <summary>
        /// Negotiating holds nothing: thousands of hub connections negotiated and never opened, by one source with a few
        /// connections at a time, are all answered, and the server keeps no hub connection and no place for any of them.
        /// </summary>
        [Theory]
        [InlineData("/blockchain", 1)]
        [InlineData("/blockchain", 0)]
        [InlineData("/consensus", 1)]
        public async Task Hub_connections_negotiated_and_never_opened_leave_nothing_on_the_server(string hub, int version)
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 100, knownTotal: 100);
            var (host, port) = hub == "/consensus" ? await StartValidatorPortAsync(limits: limits) : await StartAsync(limits);
            try
            {
                using var http = new HttpClient();
                await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
                {
                    for (var i = 0; i < 750; i++)
                    {
                        using var answer = await http.PostAsync($"http://127.0.0.1:{port}{hub}/negotiate?negotiateVersion={version}", null);
                        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                        Assert.True(answer.Headers.ConnectionClose);
                    }
                })));

                Assert.Equal(0, HubConnectionsHeldBy(host));
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount() == 0, TimeSpan.FromSeconds(5)));

                // A socket that names what a negotiate handed out opens one hub connection, and gives it back as it closes.
                var (token, _) = await NegotiateAsync(http, port, hub);
                using (var socket = await OpenSocketAsync("127.0.0.1", port, $"{hub}?id={token}"))
                {
                    Assert.Equal(System.Net.WebSockets.WebSocketState.Open, socket!.State);
                    Assert.Equal(1, HubConnectionsHeldBy(host));
                }
                Assert.True(SpinWait.SpinUntil(() => HubConnectionsHeldBy(host) == 0 && limits.HeldCount() == 0, TimeSpan.FromSeconds(10)));
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>What a negotiate is answered: the shape a client of either version reads, and an error for one that is not understood.</summary>
        [Fact]
        public async Task A_negotiate_is_answered_in_the_version_asked_for_and_only_to_a_post()
        {
            var (host, port) = await StartAsync(new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 100, knownTotal: 100));
            try
            {
                using var http = new HttpClient();
                async Task<NegotiationResponse> AskAsync(string query)
                {
                    using var answer = await http.PostAsync($"http://127.0.0.1:{port}/blockchain/negotiate{query}", null);
                    Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                    Assert.Equal("application/json", answer.Content.Headers.ContentType!.MediaType);
                    return NegotiateProtocol.ParseResponse(await answer.Content.ReadAsByteArrayAsync());
                }

                foreach (var (query, version) in new[] { ("", 0), ("?negotiateVersion=0", 0), ("?negotiateVersion=1", 1), ("?negotiateVersion=7", 1) })
                {
                    var answer = await AskAsync(query);
                    Assert.Null(answer.Error);
                    Assert.Equal(version, answer.Version);
                    Assert.False(string.IsNullOrEmpty(answer.ConnectionId));
                    Assert.Equal(version == 0, string.IsNullOrEmpty(answer.ConnectionToken)); // the first version has no token
                    var transport = Assert.Single(answer.AvailableTransports!);
                    Assert.Equal("WebSockets", transport.Transport);
                    Assert.Equal(new[] { "Text", "Binary" }, transport.TransferFormats);
                }
                Assert.NotEqual((await AskAsync("")).ConnectionId, (await AskAsync("")).ConnectionId);
                foreach (var query in new[] { "?negotiateVersion=x", "?negotiateVersion=-1" })
                    Assert.False(string.IsNullOrEmpty(await http.PostAsync($"http://127.0.0.1:{port}/blockchain/negotiate{query}", null)
                        .ContinueWith(t => System.Text.Json.JsonDocument.Parse(t.Result.Content.ReadAsStringAsync().Result).RootElement.GetProperty("error").GetString())));
                using var got = await http.GetAsync($"http://127.0.0.1:{port}/blockchain/negotiate");
                Assert.Equal(HttpStatusCode.MethodNotAllowed, got.StatusCode);
                Assert.Equal(0, HubConnectionsHeldBy(host));
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public async Task A_previous_builds_client_negotiates_opens_its_socket_and_holds_one_place()
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 100, knownTotal: 100);
            var (host, port) = await StartAsync(limits);
            try
            {
                // As a previous build dials /blockchain: every transport allowed, negotiated first.
                await using var previous = new HubConnectionBuilder().WithUrl($"http://127.0.0.1:{port}/blockchain", o => o.StayAtItsHost()).Build();
                await previous.StartAsync();

                Assert.Equal(HubConnectionState.Connected, previous.State);
                Assert.False(string.IsNullOrEmpty(previous.ConnectionId)); // the node's clients give up on a connection without one
                Assert.Equal("HelloBackPeer", await previous.InvokeAsync<string>("PingBackPeer"));
                Assert.Equal(1, HubConnectionsHeldBy(host));
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount(IPAddress.Loopback) == 1, TimeSpan.FromSeconds(5)));
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>The validator port's limits with the running numbers, where <paramref name="known"/> names the known validators.</summary>
        private static P2PConnectionLimits ValidatorPortLimits(Func<string, bool> known) =>
            new(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, P2PConnectionLimits.ValidatorPortTotal,
                P2PConnectionLimits.ValidatorPortKnownTotal, known);

        [Fact]
        public void The_validator_port_is_held_to_its_limits_before_Kestrel_decides()
        {
            var options = new KestrelServerOptions { ApplicationServices = new ServiceCollection().AddOptions().BuildServiceProvider() };
            ValidatorService.ConfigureValidatorPort(options, 0, P2PConnectionLimits.ValidatorPort);
            Assert.Equal(P2PConnectionLimits.ValidatorPortTotal + P2PConnectionLimits.ValidatorPortClosing + P2PConnectionLimits.ValidatorPortKnownTotal,
                options.Limits.MaxConcurrentUpgradedConnections);
            Assert.True(options.Limits.MaxConcurrentConnections
                        > P2PConnectionLimits.ValidatorPortTotal + P2PConnectionLimits.ValidatorPortKnownTotal + 2 * P2PConnectionLimits.ValidatorPortClosing);
        }

        /// <summary>Opens a socket on <paramref name="hub"/> without negotiating, as a client that skips negotiation does.</summary>
        internal static async Task<System.Net.WebSockets.ClientWebSocket?> OpenSocketAsync(string host, int port, string hub)
        {
            var socket = new System.Net.WebSockets.ClientWebSocket();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(new Uri($"ws://{host}:{port}{hub}"), timeout.Token);
                return socket;
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or OperationCanceledException or IOException)
            {
                socket.Dispose();
                return null;
            }
        }

        [Fact]
        public async Task One_source_cannot_take_the_validator_port_and_a_known_validator_connects_while_outsiders_fill_theirs()
        {
            var limits = ValidatorPortLimits(address => address == "::1");
            var (host, port) = await StartValidatorPortAsync(limits: limits);
            var sockets = new List<System.Net.WebSockets.ClientWebSocket>();
            var fillers = new List<P2PConnectionLimits.Held>();
            try
            {
                // One address opening sockets with no negotiate gets its own share and no more.
                for (var i = 0; i < 12; i++)
                    if (await OpenSocketAsync("127.0.0.1", port, "/consensus") is { } opened) sockets.Add(opened);
                Assert.Equal(P2PConnectionLimits.PerSource, sockets.Count);

                // Other outsiders take every place left in the outsiders' total.
                for (var i = 1; limits.HeldCount() < P2PConnectionLimits.ValidatorPortTotal; i++)
                    fillers.Add(limits.TryAdmit(IPAddress.Parse($"198.51.100.{i}"))!);
                // The full total: a newcomer from the network holding the most is refused; one from a network holding
                // fewer takes a place of that network, not of the loopback source's sockets.
                Assert.Null(limits.TryAdmit(IPAddress.Parse("198.51.100.250")));
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse("203.0.113.9")));
                Assert.Equal(P2PConnectionLimits.PerSource, limits.HeldCount(IPAddress.Loopback));
                Assert.All(sockets, s => Assert.Equal(System.Net.WebSockets.WebSocketState.Open, s.State));

                // A known validator still opens its sockets, apart from them.
                using var validator = await OpenSocketAsync("[::1]", port, "/consensus");
                Assert.NotNull(validator);
                Assert.Equal(System.Net.WebSockets.WebSocketState.Open, validator!.State);
            }
            finally
            {
                foreach (var socket in sockets) socket.Dispose();
                foreach (var filler in fillers) limits.Release(filler);
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public async Task A_banned_address_reaches_no_socket_on_the_validator_port_known_validator_or_not()
        {
            var limits = ValidatorPortLimits(address => address == "::1");
            Globals.BannedIPs["::1"] = new VerifiedXCore.Models.Peers { PeerIP = "::1" };
            Globals.BannedIPs["127.0.0.1"] = new VerifiedXCore.Models.Peers { PeerIP = "127.0.0.1" };
            var (host, port) = await StartValidatorPortAsync(limits: limits);
            try
            {
                Assert.Null(await OpenSocketAsync("127.0.0.1", port, "/consensus"));
                Assert.Null(await OpenSocketAsync("[::1]", port, "/consensus"));
                Assert.Equal(0, limits.HeldCount());
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>The guard's own judgement of a connection from an address that is not this machine's.</summary>
        private static async Task<bool> GuardLetsThrough(P2PConnectionLimits limits, string remote)
        {
            var reached = false;
            var connection = new Microsoft.AspNetCore.Connections.DefaultConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Parse(remote), 40_000) };
            await limits.Guard(_ => { reached = true; return Task.CompletedTask; })(connection);
            return reached;
        }

        [Fact]
        public async Task From_a_public_address_a_banned_known_validator_is_refused_like_anyone_and_an_unbanned_one_is_admitted()
        {
            var limits = ValidatorPortLimits(address => address is "203.0.113.20" or "203.0.113.21");
            Globals.BannedIPs["203.0.113.20"] = new VerifiedXCore.Models.Peers { PeerIP = "203.0.113.20" };
            Globals.BannedIPs["198.51.100.20"] = new VerifiedXCore.Models.Peers { PeerIP = "198.51.100.20" };

            Assert.False(await GuardLetsThrough(limits, "203.0.113.20"));   // banned, known validator
            Assert.False(await GuardLetsThrough(limits, "198.51.100.20"));  // banned outsider
            Assert.True(await GuardLetsThrough(limits, "203.0.113.21"));    // known validator
            Assert.True(await GuardLetsThrough(limits, "198.51.100.21"));   // outsider
            Assert.Equal(0, limits.HeldCount()); // each place was given back when its connection ended
        }

        /// <summary>
        /// Nodes behind one address reconnect at the same moment, as many as the address has places: each negotiates over
        /// one connection and opens its socket on another, and all are let through the port (the hub itself then keeps one
        /// connection per address, as before).
        /// </summary>
        [Fact]
        public async Task Nodes_behind_one_address_reconnect_together()
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 100, knownTotal: 100);
            var (host, port) = await StartAsync(limits);
            Globals.Port = port;
            var nodes = Enumerable.Range(0, P2PConnectionLimits.PerSource).Select(_ => new HubConnectionBuilder()
                .WithUrl($"http://127.0.0.1:{port}/beacon", o => o.StayAtItsHost()).Build()).ToList();
            try
            {
                await Task.WhenAll(nodes.Select(n => n.StartAsync()));
                await Task.WhenAll(nodes.Select(n => n.StopAsync()));
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount() == 0, TimeSpan.FromSeconds(10)));
                // Each is admitted, negotiated and opened: no start is refused.
                await Task.WhenAll(nodes.Select(n => n.StartAsync())).WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally
            {
                foreach (var node in nodes) await node.DisposeAsync();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>Every hub connection the node opens asks for WebSockets only.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void Every_hub_connection_the_node_opens_asks_for_WebSockets_only()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "P2P")))
                dir = dir.Parent;
            Assert.NotNull(dir);
            var sources = Directory.GetFiles(Path.Combine(dir!.FullName, "VerifiedXCore"), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));
            var builders = 0;
            foreach (var file in sources)
            {
                var text = File.ReadAllText(file);
                for (var at = text.IndexOf("new HubConnectionBuilder()", StringComparison.Ordinal); at >= 0;
                     at = text.IndexOf("new HubConnectionBuilder()", at + 1, StringComparison.Ordinal))
                {
                    builders++;
                    var built = text.IndexOf(".Build()", at, StringComparison.Ordinal);
                    Assert.True(built > at, $"{Path.GetFileName(file)}: a hub connection that is never built");
                    var options = text.Substring(at, built - at);
                    Assert.True(options.Contains("options.Transports = HubTransports.Allowed;", StringComparison.Ordinal),
                        $"{Path.GetFileName(file)}: a hub connection that does not ask for WebSockets only");
                }
            }
            Assert.True(builders >= 8, $"found {builders} hub connections");
        }
    }
}
