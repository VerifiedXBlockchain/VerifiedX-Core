using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VerifiedXCore.Arbiter;
using VerifiedXCore.Beacon;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A connection keeps its place on a port until its socket is closed, and leaves nothing behind in the system: on the
    /// six ports as the node builds them, over real sockets. What the server still holds is read from the system's own list
    /// of connections, so those tests run on Linux, where the system says how much of an answer has arrived.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ConnectionEndTests : IDisposable
    {
        private const string ValidatorIp = "198.51.100.7";
        private const int Mb = 1024 * 1024;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly ConcurrentDictionary<string, VerifiedXCore.Models.Peers>? _priorBanned = Globals.BannedIPs;
        private readonly ConcurrentDictionary<int, IPAddress> _comesFrom = new();
        /// <summary>What the system may hold of a port's connection before its guard has it.</summary>
        private readonly ConcurrentDictionary<int, int> _whenAccepted = new();
        private readonly ConcurrentBag<Socket> _clients = new();
        private readonly List<IHost> _hosts = new();
        private volatile string[] _validators = { ValidatorIp };

        public ConnectionEndTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"connection_end_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.BannedIPs = new();
            Globals.ValidatorAddress = "xTestValidator";
        }

        public void Dispose()
        {
            ConnectionEnd.SystemKnowsWhatArrived = OperatingSystem.IsLinux();
            foreach (var client in _clients) client.Dispose();
            Task.WhenAll(_hosts.Select(h => h.StopAsync(TimeSpan.FromSeconds(2)))).GetAwaiter().GetResult();
            foreach (var host in _hosts) host.Dispose();
            Globals.BannedIPs = _priorBanned!;
            Globals.ValidatorAddress = _priorValidator!;
            DbContext.CloseDB();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // ── The ports ────────────────────────────────────────────────────────────────────────────

        /// <summary>A port as the node builds it, with the number of connections its limits count.</summary>
        private sealed record Port(string Name, int Number, Func<int> Counted, IHost Host);

        /// <summary>Answers <c>/test/answer?bytes=N</c> on every port, as a request of that port, with N bytes counted up from 0 to 250.</summary>
        private sealed class TestAnswers : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (HttpContext context, RequestDelegate go) =>
                {
                    if (context.Request.Path == "/test/socket")
                    {
                        var socket = context.Features.Get<IConnectionSocketFeature>()!.Socket;
                        var window = new byte[4];
                        socket.GetRawSocketOption(6, 10, window); // TCP_WINDOW_CLAMP
                        await context.Response.WriteAsync($"{socket.SendBufferSize} {socket.ReceiveBufferSize} {BitConverter.ToInt32(window)} {socket.LingerState!.Enabled}");
                        return;
                    }
                    if (context.Request.Path != "/test/answer") { await go(context); return; }
                    await FrostConnectionLimits.TrackRequest(context, async () =>
                    {
                        var answer = Answer(int.Parse(context.Request.Query["bytes"]));
                        if (context.Request.Query.ContainsKey("ceremony")) { await FrostStartup.WriteCeremonyAnswerAsync(context, new string('z', answer.Length)); return; }
                        context.Response.ContentLength = answer.Length;
                        await context.Response.Body.WriteAsync(answer);
                    });
                });
                next(app);
            };
        }

        private static readonly byte[] _longestAnswer = Enumerable.Range(0, 8 * Mb).Select(i => (byte)(i % 251)).ToArray();
        private static byte[] Answer(int bytes) => _longestAnswer[..bytes];

        private async Task<Port> StartAsync<TStartup>(string name, Action<KestrelServerOptions, int> configure, Func<int> counted) where TStartup : class
        {
            for (var attempt = 1; ; attempt++)
            {
                var port = FrostConnectionLimitsTests.FreePortPair();
                var host = new HostBuilder().ConfigureWebHost(web => web
                    .UseKestrel(options =>
                    {
                        options.ConfigureEndpointDefaults(listen => listen.Use(next => connection =>
                        {
                            var from = (IPEndPoint)connection.RemoteEndPoint!;
                            _whenAccepted[port] = connection.Features.Get<IConnectionSocketFeature>()!.Socket.ReceiveBufferSize;
                            if (_comesFrom.TryGetValue(from.Port, out var ip)) connection.RemoteEndPoint = new IPEndPoint(ip, from.Port);
                            return next(connection);
                        }));
                        configure(options, port);
                    })
                    .ConfigureServices(services => services.AddTransient<IStartupFilter, TestAnswers>())
                    .UseStartup<TStartup>()
                    .ConfigureTestServices(services =>
                    {
                        // Without the node's background work; the server itself is a hosted service too.
                        foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.Namespace?.StartsWith("VerifiedXCore") == true).ToList())
                            services.Remove(hosted);
                    })).Build();
                try { await host.StartAsync(); }
                catch (IOException) when (attempt < 5) { host.Dispose(); continue; }
                lock (_hosts) _hosts.Add(host);
                return new Port(name, port, counted, host);
            }
        }

        private Task<Port> P2PAsync(P2PConnectionLimits limits) =>
            StartAsync<StartupP2P>("P2P", (o, port) => P2PConnectionLimits.ConfigureKestrel(o, port, limits), () => limits.HeldCount() + limits.ClosingCount());

        private Task<Port> ValidatorHubAsync(P2PConnectionLimits limits) =>
            StartAsync<StartupP2PValidator>("validator hub", (o, port) => ValidatorService.ConfigureValidatorPort(o, port, limits), () => limits.HeldCount() + limits.ClosingCount());

        private Task<Port> FrostAsync(FrostConnectionLimits limits) =>
            StartAsync<FrostStartup>("FROST", (o, port) => FrostServer.ConfigureKestrel(o, port, limits), () => limits.Counts().Held);

        private Task<Port> ApiAsync(FrostConnectionLimits limits) =>
            StartAsync<StartupP2PCaster>("validator API", (o, port) => ValidatorService.CasterApiKestrel(o, port, limits), () => limits.Counts().Held);

        private Task<Port> BeaconAsync(FrostConnectionLimits limits) =>
            StartAsync<BeaconStartup>("beacon", (o, port) => BeaconServerFast.ConfigureKestrel(o, port, limits), () => limits.Counts().Held);

        private Task<Port> ArbiterAsync(FrostConnectionLimits limits) =>
            StartAsync<ArbiterStartup>("arbiter", (o, port) => ArbiterServer.ConfigureKestrel(o, port, limits), () => limits.Counts().Held);

        private static P2PConnectionLimits HubLimits(int perSource = 64) => new(perSource, 4 * perSource, 512, 512);
        private FrostConnectionLimits FrostLimits() => Read(new FrostConnectionLimits(() => _validators));
        private FrostConnectionLimits ApiLimits() => Read(FrostConnectionLimits.ForCasterApi(() => _validators));
        private static FrostConnectionLimits Read(FrostConnectionLimits limits) { limits.ReadValidators(); return limits; }

        /// <summary>All six ports, each with limits as it has them in the node.</summary>
        private async Task<Port[]> AllPortsAsync() => new[]
        {
            await P2PAsync(HubLimits()), await ValidatorHubAsync(HubLimits()), await FrostAsync(FrostLimits()), await ApiAsync(ApiLimits()),
            await BeaconAsync(FrostConnectionLimits.ForPublicPort(FrostConnectionLimits.BeaconRoom)),
            await ArbiterAsync(FrostConnectionLimits.ForPublicPort(FrostConnectionLimits.ArbiterRoom)),
        };

        // ── The callers ──────────────────────────────────────────────────────────────────────────

        /// <param name="smallWindow">Whether it takes only a few KB before it has read any.</param>
        private async Task<Socket> ConnectAsync(Port port, string? from = null, bool smallWindow = true)
        {
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            _clients.Add(client);
            if (smallWindow) client.ReceiveBufferSize = 2048;
            client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            if (from != null) _comesFrom[((IPEndPoint)client.LocalEndPoint!).Port] = IPAddress.Parse(from);
            await client.ConnectAsync(IPAddress.Loopback, port.Number);
            return client;
        }

        private static byte[] Get(string path, bool last = true) =>
            Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: node\r\n{(last ? "Connection: close\r\n" : "")}\r\n");

        private async Task<Socket> AskAsync(Port port, int bytes, string? from = null, bool last = true, string more = "")
        {
            var client = await ConnectAsync(port, from);
            await client.SendAsync(Get($"/test/answer?bytes={bytes}{more}", last), SocketFlags.None);
            return client;
        }

        /// <summary>Reads what the server sends, up to <paramref name="upTo"/> bytes: all there is when none is given. Throws when the connection is cut off.</summary>
        private static async Task<byte[]> ReadAsync(Socket client, int upTo = int.MaxValue)
        {
            using var got = new MemoryStream();
            var buffer = new byte[64 * 1024];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (got.Length < upTo)
            {
                var read = await client.ReceiveAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, upTo - got.Length)), SocketFlags.None, timeout.Token);
                if (read == 0) break;
                got.Write(buffer, 0, read);
            }
            return got.ToArray();
        }

        private static void AssertWhole(int bytes, params byte[][] parts)
        {
            var got = parts.SelectMany(p => p).ToArray();
            var body = got.AsSpan().IndexOf(Encoding.ASCII.GetBytes("\r\n\r\n")) + 4;
            Assert.Equal(bytes, got.Length - body);
            Assert.True(got.AsSpan(body).SequenceEqual(Answer(bytes)));
        }

        private static async Task EventuallyAsync(Func<bool> so, string what, int withinMs = 5000)
        {
            var clock = Stopwatch.StartNew();
            while (!so())
            {
                Assert.True(clock.ElapsedMilliseconds < withinMs, what);
                await Task.Delay(20);
            }
        }

        /// <summary>
        /// The port's connections the system has: those whose socket the server holds, and those it has closed that still have
        /// data to deliver. With the most data waiting for the caller of one of them, and the most one sent that the server has not read.
        /// </summary>
        private static (int Connections, long MostWaiting, long MostUnread) InTheSystem(Port port)
        {
            var end = ":" + port.Number.ToString("X4");
            var waiting = new[] { "/proc/net/tcp", "/proc/net/tcp6" }.SelectMany(File.ReadLines)
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(c => c.Length > 9 && c[1].EndsWith(end, StringComparison.Ordinal) && c[3] != "0A") // 0A: the listener
                .Select(c => (Waiting: Convert.ToInt64(c[4].Split(':')[0], 16), Unread: Convert.ToInt64(c[4].Split(':')[1], 16), HasSocket: c[9] != "0"))
                .Where(c => c.HasSocket || c.Waiting > 1).ToList(); // the end of the connection itself counts as one byte
            return (waiting.Count, waiting.Select(c => c.Waiting).DefaultIfEmpty().Max(), waiting.Select(c => c.Unread).DefaultIfEmpty().Max());
        }

        /// <summary>
        /// Until the port holds none: every connection the system has is one the limits count, and there is none left after
        /// <paramref name="withinMs"/>, although nobody has read anything or closed a connection. A socket that is being closed
        /// may be in the system's list for a moment more, so only a difference that lasts counts.
        /// </summary>
        private static async Task AssertCountedUntilGoneAsync(Port port, int withinMs = 10_000)
        {
            var clock = Stopwatch.StartNew();
            var uncountedSince = long.MaxValue;
            while (true)
            {
                var counted = port.Counted(); // first: a connection that ends in between is still in here
                var held = InTheSystem(port).Connections;
                uncountedSince = held <= counted ? long.MaxValue : Math.Min(uncountedSince, clock.ElapsedMilliseconds);
                Assert.True(clock.ElapsedMilliseconds - uncountedSince < 500, $"The {port.Name} port counts {counted} connections, and the system has {held} after {clock.ElapsedMilliseconds} ms.");
                if (counted == 0 && held == 0) return;
                Assert.True(clock.ElapsedMilliseconds < withinMs, $"The {port.Name} port still counts {counted} connections, and the system has {held}.");
                await Task.Delay(50);
            }
        }

        // ── What nobody reads ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Callers that ask and do not read: many small answers of the port's own pipeline over one connection, or one that the
        /// system's buffer takes whole. Each keeps its place until the system has nothing of it, a few seconds later.
        /// </summary>
        [Fact]
        public async Task On_every_port_a_connection_whose_answers_are_not_read_is_counted_until_nothing_is_left_of_it()
        {
            if (!OperatingSystem.IsLinux()) return;
            await Task.WhenAll((await AllPortsAsync()).Select(async port =>
            {
                for (var i = 0; i < 3; i++)
                {
                    var client = await ConnectAsync(port);
                    await client.SendAsync(Enumerable.Repeat(Get("/nothing-here", last: false), 300).SelectMany(r => r).Concat(Get("/nothing-here")).ToArray(), SocketFlags.None);
                    await AskAsync(port, 100_000);
                }
                await EventuallyAsync(() => port.Counted() == 6, $"All are connected to the {port.Name} port.");
                await Task.Delay(500); // all their requests are answered
                Assert.Equal((port.Name, 6), (port.Name, port.Counted()));
                await AssertCountedUntilGoneAsync(port);
            }));
        }

        /// <summary>A caller that ends its own sending first, before, while or after its answer is written, leaves nothing behind either.</summary>
        [Fact]
        public async Task On_every_port_a_caller_that_ends_its_sending_first_leaves_nothing_behind()
        {
            if (!OperatingSystem.IsLinux()) return;
            await Task.WhenAll((await AllPortsAsync()).Select(async port =>
            {
                var clients = new List<Socket>();
                for (var i = 0; i < 6; i++) clients.Add(await ConnectAsync(port));
                await EventuallyAsync(() => port.Counted() == 6, $"All are connected to the {port.Name} port.");
                for (var i = 0; i < 6; i++)
                {
                    await clients[i].SendAsync(Get($"/test/answer?bytes={(i < 2 ? 8 * Mb : 100_000)}", last: i % 2 == 0), SocketFlags.None); // 8 MB: more than the buffers take
                    if (i == 3) await EventuallyAsync(() => InTheSystem(port).MostWaiting > 1000, "Answers are written.");
                }
                foreach (var client in clients) client.Shutdown(SocketShutdown.Send);
                await Task.Delay(500);
                await AssertCountedUntilGoneAsync(port);
            }));
        }

        /// <summary>
        /// An answer with more left than the buffers hold is dropped when its caller ends its sending, on every port: its request
        /// is over then, with the room it had in memory, so the rest does not wait for a caller that reads little or nothing.
        /// </summary>
        [Fact]
        public async Task On_every_port_a_long_answer_is_dropped_when_its_caller_ends_its_sending()
        {
            if (!OperatingSystem.IsLinux()) return;
            await Task.WhenAll((await AllPortsAsync()).Select(async port =>
            {
                foreach (var more in port.Name == "FROST" ? new[] { "", "&ceremony" } : new[] { "" })
                {
                    var client = await AskAsync(port, 8 * Mb, last: false, more: more);
                    await EventuallyAsync(() => InTheSystem(port).MostWaiting > 50_000, "Its answer is on its way.", 15_000);
                    await Task.Delay(300);
                    Assert.Equal((port.Name, 1), (port.Name, port.Counted()));
                    client.Shutdown(SocketShutdown.Send);
                    await EventuallyAsync(() => port.Counted() == 0 && InTheSystem(port).Connections == 0, $"The {port.Name} port has dropped it.", 2000);
                }
            }));
        }

        /// <summary>A connection the node cuts off, for a newcomer that takes its place or because its address is banned, leaves nothing of its answer in the system.</summary>
        [Fact]
        public async Task A_connection_that_is_cut_off_leaves_nothing_behind()
        {
            if (!OperatingSystem.IsLinux()) return;
            const string holder = "100.64.0.1";
            var limits = new P2PConnectionLimits(perSource: 64, perIPv6Site: 256, total: 8, knownTotal: 8);
            var port = await P2PAsync(limits);
            for (var i = 0; i < 8; i++) await AskAsync(port, 8 * Mb, holder);
            await EventuallyAsync(() => InTheSystem(port) is { Connections: 8, MostWaiting: > 10_000 }, "All answers are on their way.", 15_000);

            var newcomer = await AskAsync(port, 8 * Mb, "203.0.113.9");
            await EventuallyAsync(() => limits.HeldCount(IPAddress.Parse(holder)) == 7 && port.Counted() == 8 && InTheSystem(port).Connections == 8, "One gave its place up, and is gone.");

            limits.CloseAll(holder);
            await EventuallyAsync(() => port.Counted() == 1 && InTheSystem(port).Connections == 1, "Only the newcomer's is left.", 2000);
        }

        /// <summary>A caller that reads a little at a time keeps its connection only for as long as the slowest honest one would.</summary>
        [Fact]
        public async Task A_caller_that_hardly_reads_is_cut_off_in_the_end()
        {
            if (!OperatingSystem.IsLinux()) return;
            var ports = new[] { await P2PAsync(HubLimits()), await FrostAsync(FrostLimits()) };
            await Task.WhenAll(ports.Select(async port =>
            {
                var client = await AskAsync(port, 60_000);
                await EventuallyAsync(() => port.Counted() == 1, "It is connected.");
                var clock = Stopwatch.StartNew();
                var reading = Task.Run(async () =>
                {
                    try { while (await client.ReceiveAsync(new byte[2000], SocketFlags.None) > 0) await Task.Delay(700); }
                    catch (SocketException) { } // cut off
                });
                await EventuallyAsync(() => port.Counted() == 0, "It is cut off.", 15_000);
                Assert.InRange(clock.ElapsedMilliseconds, 6000, 12_000); // 5 s, and 60 KB at 16 KB/s
                await AssertCountedUntilGoneAsync(port, 1000);
                await reading;
            }));
        }

        // ── What an honest caller gets ───────────────────────────────────────────────────────────

        /// <summary>
        /// A caller that stops reading for three seconds, at first and again when the server has written everything, gets every
        /// byte and an orderly end, on every port; so does one of a key ceremony's answer on the FROST port.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_slow_reader_gets_its_whole_answer(bool systemKnowsWhatArrived)
        {
            ConnectionEnd.SystemKnowsWhatArrived &= systemKnowsWhatArrived;
            const int bytes = 4 * Mb;
            var ports = await AllPortsAsync();
            var frost = ports.Single(p => p.Name == "FROST");
            await Task.WhenAll(ports.Select(async port =>
            {
                var client = await AskAsync(port, bytes);
                await Task.Delay(3000);
                var most = await ReadAsync(client, bytes - 100_000);
                await Task.Delay(3000);
                AssertWhole(bytes, most, await ReadAsync(client));
            }).Append(Task.Run(async () =>
            {
                var client = await AskAsync(frost, bytes, more: "&ceremony");
                await Task.Delay(3000);
                var most = await ReadAsync(client, bytes - 100_000);
                await Task.Delay(3000);
                Assert.Equal(bytes, Encoding.ASCII.GetString(most.Concat(await ReadAsync(client)).ToArray()).Count(c => c == 'z'));
            })));
            foreach (var port in ports) await EventuallyAsync(() => port.Counted() == 0, $"Every place on the {port.Name} port is given back.");
        }

        /// <summary>A caller that ends its own sending and reads its answer only then gets all of it, on every port.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_caller_that_ends_its_sending_first_gets_its_whole_answer(bool systemKnowsWhatArrived)
        {
            ConnectionEnd.SystemKnowsWhatArrived &= systemKnowsWhatArrived;
            await Task.WhenAll((await AllPortsAsync()).SelectMany(port => new[] { true, false }.Select(async last =>
            {
                var client = await AskAsync(port, 100_000, last: last);
                await Task.Delay(1000); // it is written
                client.Shutdown(SocketShutdown.Send);
                await Task.Delay(1000);
                AssertWhole(100_000, await ReadAsync(client));
            })));
        }

        /// <summary>
        /// Once a caller has ended its sending, the server waits for it no more, neither with what it is writing nor with what it
        /// writes after that. All of it arrives.
        /// </summary>
        [Fact]
        public async Task Nothing_the_server_writes_waits_for_a_caller_that_ended_its_sending()
        {
            if (!OperatingSystem.IsLinux()) return;
            const int most = ConnectionEnd.BufferBytes + 64 * 1024, end = 5;
            var done = new TaskCompletionSource<(bool WaitedAtFirst, bool WaitedOn)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var port = await StartAsync<ArbiterStartup>("own", (options, number) => options.ListenAnyIP(number, listen => listen.Use(next => async connection =>
            {
                var its = ConnectionEnd.Begin(connection, isKnown: false);
                var output = its.Connection.Transport.Output;
                var writes = output.WriteAsync(Answer(most)).AsTask();
                await Task.Delay(500);
                var waitedAtFirst = !writes.IsCompleted;
                its.Connection.Abort(null!); // as the server does
                var rest = Task.WhenAll(writes, output.WriteAsync(new byte[end]).AsTask());
                await Task.WhenAny(rest, Task.Delay(2000));
                done.SetResult((waitedAtFirst, !rest.IsCompletedSuccessfully));
                await its.FinishAsync();
            })), () => 0);
            var client = await ConnectAsync(port);
            Assert.Equal((true, false), await done.Task);
            Assert.Equal(Answer(most).Concat(new byte[end]), await ReadAsync(client));
        }

        /// <summary>
        /// A validator whose room changes while its answer is on its way gets the whole of it, and an orderly end: one whose
        /// answer is still being written, and one whose request is done and has not read the last of it. Both keep their
        /// place until then, and only up to the second read that finds them in the wrong room.
        /// </summary>
        [Theory]
        [InlineData(8 * Mb)] // more than the buffers take: the request is still being served
        [InlineData(100_000)]
        public async Task A_validator_whose_room_changes_during_an_answer_gets_all_of_it(int bytes)
        {
            // Elsewhere the place of a request that is done is given back as soon as the system has the answer.
            if (bytes < 8 * Mb && !OperatingSystem.IsLinux()) return;
            foreach (var api in new[] { false, true })
            {
                _validators = new[] { ValidatorIp };
                var limits = api ? ApiLimits() : FrostLimits();
                var port = api ? await ApiAsync(limits) : await FrostAsync(limits);
                var reads = await AskAsync(port, bytes, ValidatorIp, last: false);
                var readsNot = await AskAsync(port, bytes, ValidatorIp, last: false);
                await EventuallyAsync(() => limits.Counts() == (2, bytes == 8 * Mb ? 2 : 0), "Both answers are on their way.");
                await Task.Delay(200);

                _validators = Array.Empty<string>();
                limits.ReadValidators();
                Assert.Equal(2, limits.Counts().Held);
                AssertWhole(bytes, await ReadAsync(reads));
                await EventuallyAsync(() => limits.Counts().Held == 1, "It gives its place back once it has it all.");

                limits.ReadValidators();
                Assert.Equal(0, limits.Counts().Held);
                await Assert.ThrowsAsync<SocketException>(() => ReadAsync(readsNot));
            }
        }

        // ── What the system holds ────────────────────────────────────────────────────────────────

        /// <summary>
        /// On every port the system takes a limited part of an answer nobody reads, and of requests the server does not read
        /// because their caller does not take the answers. That holds whoever asks, with more for a known caster's or
        /// validator's connection than for anybody else's.
        /// </summary>
        [Fact]
        public async Task The_system_holds_a_limited_part_of_what_is_not_read()
        {
            if (!OperatingSystem.IsLinux()) return;
            const string casterIp = "198.51.100.1";
            var priorCasters = Globals.BlockCasters;
            Globals.BlockCasters = new ConcurrentBag<VerifiedXCore.Models.Peers> { new() { PeerIP = casterIp, ValidatorAddress = "xCaster" } };
            try
            {
                P2PConnectionLimits Hubs() => new(64, 256, 512, 512, address => address is casterIp or ValidatorIp);
                var ports = new[] { await P2PAsync(Hubs()), await ValidatorHubAsync(Hubs()) }.Concat((await AllPortsAsync()).Skip(2)).ToArray();
                int Most(string way) => Math.Min(ConnectionEnd.KnownBufferBytes, int.Parse(File.ReadAllText($"/proc/sys/net/core/{way}mem_max")));
                var (mostSent, mostReceived) = (Most("w"), Most("r"));
                // Small requests until the answers no longer fit anywhere, then 8 MB of long ones, which the server does not get to.
                var longRequest = $"GET /nothing-here HTTP/1.1\r\nHost: node\r\n{string.Concat(Enumerable.Range(0, 7).Select(i => $"X-{i}: {new string('x', 4000)}\r\n"))}\r\n";
                var manyRequests = Enumerable.Repeat(Get("/nothing-here", last: false), 10_000).Concat(Enumerable.Repeat(Encoding.ASCII.GetBytes(longRequest), 8 * Mb / longRequest.Length))
                    .SelectMany(r => r).ToArray();
                await Task.WhenAll(ports.Select(async port =>
                {
                    foreach (var (from, known) in new[] { ("203.0.113.9", false), (ValidatorIp, port.Name is not ("beacon" or "arbiter")), (casterIp, port.Name is not ("beacon" or "arbiter" or "FROST")) })
                    {
                        var asks = await ConnectAsync(port, from);
                        await asks.SendAsync(Get("/test/socket"), SocketFlags.None);
                        var said = Encoding.ASCII.GetString(await ReadAsync(asks));
                        // Linux says what it sets aside, which is twice the size.
                        Assert.Contains($"{2 * (known ? mostSent : ConnectionEnd.BufferBytes)} {2 * (known ? mostReceived : ConnectionEnd.BufferBytes)} {(known ? ConnectionEnd.KnownBufferBytes : ConnectionEnd.BufferBytes)} False", said);
                        Assert.Equal((port.Name, 2 * ConnectionEnd.BufferBytes), (port.Name, _whenAccepted[port.Number]));
                        for (var i = 0; i < 4; i++) await AskAsync(port, 8 * Mb, from);
                        for (var i = 0; i < 4; i++)
                        {
                            var sends = await ConnectAsync(port, from);
                            _ = sends.SendAsync(manyRequests, SocketFlags.None).ContinueWith(sent => sent.Exception, TaskScheduler.Default); // stops when the server takes no more
                        }
                    }
                    await EventuallyAsync(() => InTheSystem(port) is { Connections: 24, MostWaiting: > 50_000, MostUnread: > 50_000 }, "Answers and requests wait.", 15_000);
                    await Task.Delay(1500);
                    var held = InTheSystem(port);
                    Assert.True(held.MostWaiting is > 50_000 && held.MostWaiting <= 2 * mostSent && held.MostUnread is > 50_000 && held.MostUnread <= 2 * mostReceived, $"{port.Name}: {held}");
                }));
            }
            finally { Globals.BlockCasters = priorCasters; }
        }

        // ── Without waiting ──────────────────────────────────────────────────────────────────────

        /// <summary>
        /// With the port full, clients that negotiate one after the other and never read are all answered, and none of their
        /// connections stays in the room for closing connections.
        /// </summary>
        [Fact]
        public async Task Negotiates_whose_answers_are_not_read_do_not_fill_the_room_for_closing_connections()
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 1, knownTotal: 8, closing: 4);
            var port = await P2PAsync(limits);
            var clients = new List<Socket>();
            for (var i = 0; i < 40; i++)
            {
                var client = await ConnectAsync(port);
                clients.Add(client);
                await client.SendAsync(Encoding.ASCII.GetBytes("POST /blockchain/negotiate?negotiateVersion=1 HTTP/1.1\r\nHost: node\r\nContent-Length: 0\r\n\r\n"), SocketFlags.None);
                await EventuallyAsync(() => client.Available > 100, $"Negotiate {i} is answered.");
            }
            await EventuallyAsync(() => port.Counted() == 0, "All have ended.", 2000);
            foreach (var client in clients) Assert.StartsWith("HTTP/1.1 200", Encoding.ASCII.GetString(await ReadAsync(client)));
        }

        /// <summary>A node that stops does not wait for callers that do not read, whether or not the system says what has arrived.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_node_that_stops_does_not_wait_for_them(bool systemKnowsWhatArrived)
        {
            ConnectionEnd.SystemKnowsWhatArrived &= systemKnowsWhatArrived;
            var port = await P2PAsync(HubLimits());
            for (var i = 0; i < 8; i++) await AskAsync(port, 100_000);
            await EventuallyAsync(() => port.Counted() == (ConnectionEnd.SystemKnowsWhatArrived ? 8 : 0), "Their requests are done.");
            await Task.Delay(300);
            var clock = Stopwatch.StartNew();
            await port.Host.StopAsync(TimeSpan.FromSeconds(20));
            Assert.InRange(clock.ElapsedMilliseconds, 0, 4000);
            Assert.Equal(0, port.Counted());
        }

        /// <summary>Nor for a validator's whose connection was asked to end before, because its room had changed.</summary>
        [Fact]
        public async Task A_node_that_stops_does_not_wait_for_validators_whose_room_changed_before()
        {
            if (!OperatingSystem.IsLinux()) return; // elsewhere nothing is waited for once the system has the answers
            foreach (var api in new[] { false, true })
            {
                _validators = new[] { ValidatorIp };
                var limits = api ? ApiLimits() : FrostLimits();
                var port = api ? await ApiAsync(limits) : await FrostAsync(limits);
                for (var i = 0; i < 4; i++) await AskAsync(port, 100_000, ValidatorIp, last: false);
                await EventuallyAsync(() => limits.Counts() == (4, 0), "Their requests are done.");
                await Task.Delay(200);

                _validators = Array.Empty<string>();
                limits.ReadValidators();
                Assert.Equal(4, limits.Counts().Held);
                var clock = Stopwatch.StartNew();
                await port.Host.StopAsync(TimeSpan.FromSeconds(20));
                Assert.InRange(clock.ElapsedMilliseconds, 0, 4000);
                Assert.Equal((port.Name, 0), (port.Name, port.Counted()));
            }
        }

        /// <summary>
        /// Where the system does not say what has arrived, a connection still ends in order when it is read, and is cut off
        /// after a few seconds when the server cannot hand its last answers over; both places are given back.
        /// </summary>
        [Fact]
        public async Task Where_the_system_does_not_say_what_arrived_a_connection_still_ends_and_gives_its_place_back()
        {
            if (!OperatingSystem.IsLinux()) return; // what another system takes at once is not known
            ConnectionEnd.SystemKnowsWhatArrived = false;
            var ended = new ConcurrentQueue<long>();
            var port = await StartAsync<ArbiterStartup>("own", (options, number) => options.ListenAnyIP(number, listen => listen.Use(next => async connection =>
            {
                var end = ConnectionEnd.Begin(connection, isKnown: false);
                // More than the system takes of a caller that does not read, with the server's request long done.
                _ = connection.Transport.Output.WriteAsync(new byte[6 * Mb]);
                await Task.Delay(300);
                var clock = Stopwatch.StartNew();
                await end.FinishAsync();
                ended.Enqueue(clock.ElapsedMilliseconds);
            })), () => 0);
            var client = await ConnectAsync(port);
            await EventuallyAsync(() => ended.Count == 1, "It is cut off.", 10_000);
            Assert.InRange(ended.Single(), 4500, 8000);
            Assert.Equal(0, InTheSystem(port).Connections);
            await Assert.ThrowsAsync<SocketException>(() => ReadAsync(client));
        }

        // ── Every guard ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A connection guard that gives a place back when the connection's requests are done, and not when its socket is closed,
        /// fails here: it takes the connection over with ConnectionEnd.Begin, serves the one that gives, and waits for FinishAsync before it gives
        /// the place back.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void Every_connection_guard_waits_for_the_end_of_the_connection()
        {
            var root = AppContext.BaseDirectory;
            while (!Directory.Exists(Path.Combine(root, "VerifiedXCore", "Services"))) root = Path.GetDirectoryName(root)!;
            root = Path.Combine(root, "VerifiedXCore");
            var guards = new List<string>();
            foreach (var file in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var name = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (name.StartsWith("obj/", StringComparison.Ordinal) || name.StartsWith("bin/", StringComparison.Ordinal)) continue;
                var text = File.ReadAllText(file);
                // A port with a guard limits its connections before the guard has them.
                Assert.True(Regex.Matches(text, @"\.Use\((\w+\.)?Guard\)").Count == Regex.Matches(text, @"ConnectionEnd\.LimitFromTheStart\(options\)").Count, name);
                foreach (Match guard in Regex.Matches(text, @"ConnectionDelegate \w+\(ConnectionDelegate \w+\)"))
                {
                    guards.Add(name);
                    var body = text[guard.Index..text.IndexOf("\n        }", guard.Index, StringComparison.Ordinal)];
                    var steps = new[] { @"ConnectionEnd\.Begin\(", @"await next\(end\.Connection\)", @"await \w+\.FinishAsync\(", @"Release\(|\.Dispose\(" }
                        .Select(step => Regex.Match(body, step) is { Success: true } found ? found.Index : -1).ToArray();
                    Assert.True(steps[0] >= 0 && steps.SequenceEqual(steps.OrderBy(at => at)), $"{name}: {body}");
                }
            }
            Assert.Equal(new[] { "Bitcoin/FROST/FrostConnectionLimits.cs", "P2P/P2PConnectionLimits.cs" }, guards.OrderBy(g => g, StringComparer.Ordinal));
        }
    }
}
