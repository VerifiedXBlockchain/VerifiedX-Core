using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using VerifiedXCore.Beacon;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A beacon's hub on this machine, standing in for the beacon an NFT names. It counts the connections opened to it and
    /// closed, answers each call with yes or holds it unanswered, and can push messages to each connection it takes.
    /// </summary>
    internal sealed class FakeBeacon : IDisposable
    {
        public static FakeBeacon? Current;

        private readonly IWebHost _host;
        public readonly int Port;
        public int Connects;
        public int Disconnects;
        public readonly ConcurrentDictionary<string, HubCallerContext> Open = new();
        public readonly ConcurrentDictionary<string, int> Calls = new();
        /// <summary>Whether a call, by the host it was addressed to and its method, is held unanswered.</summary>
        public Func<string, string, bool> Hold = (_, _) => false;
        /// <summary>How long a call, by its method and its payload, is answered after.</summary>
        public Func<string, string, TimeSpan> Delay = (_, _) => TimeSpan.Zero;
        /// <summary>What a call is answered with, by its method and its payload.</summary>
        public Func<string, string, bool> Answers = (_, _) => true;
        public int PushMessages;
        public int PushMessageLength;
        public TimeSpan NegotiateDelay = TimeSpan.Zero;

        private readonly int _priorPort = Globals.Port;
        private readonly string? _priorRef = Globals.BeaconReference.Reference;
        private readonly Action<Microsoft.AspNetCore.Http.Connections.Client.HttpConnectionOptions> _priorRule = P2PClient.BeaconHostRule;
        private readonly TimeSpan _priorConnect = P2PClient.BeaconConnectTimeout;
        private readonly TimeSpan _priorCall = P2PClient.BeaconCallTimeout;

        public FakeBeacon()
        {
            Current = this;
            _host = new WebHostBuilder()
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(); })
                .Configure(app =>
                {
                    app.Use(async (context, next) =>
                    {
                        if (context.Request.Path.Value?.EndsWith("/negotiate") == true && NegotiateDelay > TimeSpan.Zero)
                            await Task.Delay(NegotiateDelay);
                        await next();
                    });
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapHub<FakeBeaconHub>("/beacon"));
                })
                .Build();
            _host.Start();
            Port = new Uri(_host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            // The node reaches a beacon's hub on the node port, and here on this machine.
            Globals.Port = Port;
            Globals.BeaconReference.Reference = "test-beacon-reference";
            P2PClient.BeaconHostRule = options => options.StayAtItsHost();
            P2PClient.BeaconConnectTimeout = TimeSpan.FromSeconds(3);
            P2PClient.BeaconCallTimeout = TimeSpan.FromSeconds(1);
        }

        public int OpenNow => Volatile.Read(ref Connects) - Volatile.Read(ref Disconnects);
        public int CallsOf(string method, string host = "127.0.0.1") => Calls.TryGetValue(method + "@" + host, out var n) ? n : 0;

        public static Beacons BeaconAt(string host) => new() { IPAddress = host, Name = "test", BeaconUID = "test-" + host, Port = Current!.Port };

        public static string LocatorOf(string host) =>
            JsonConvert.SerializeObject(new BeaconInfo.BeaconInfoJson { IPAddress = host, Port = Current!.Port, Name = "test", BeaconUID = "test-" + host }).ToBase64();

        public static async Task Until(Func<bool> condition, TimeSpan within)
        {
            var end = DateTime.UtcNow + within;
            while (!condition() && DateTime.UtcNow < end)
                await Task.Delay(50);
        }

        public void Dispose()
        {
            foreach (var host in new[] { "127.0.0.1", "203.0.113.9", "203.0.113.7" })
            {
                if (Globals.Beacon.TryRemove(host, out var held) && held.Connection != null)
                    try { held.Connection.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5)); } catch { }
                Globals.Beacons.TryRemove(host, out _);
            }
            Globals.Port = _priorPort;
            Globals.BeaconReference.Reference = _priorRef;
            P2PClient.BeaconHostRule = _priorRule;
            P2PClient.BeaconConnectTimeout = _priorConnect;
            P2PClient.BeaconCallTimeout = _priorCall;
            _host.Dispose();
            Current = null;
        }
    }

    public sealed class FakeBeaconHub : Hub
    {
        private readonly IHubContext<FakeBeaconHub> _hub;
        public FakeBeaconHub(IHubContext<FakeBeaconHub> hub) => _hub = hub;

        private static FakeBeacon B => FakeBeacon.Current!;

        public override Task OnConnectedAsync()
        {
            var beacon = B;
            Interlocked.Increment(ref beacon.Connects);
            beacon.Open[Context.ConnectionId] = Context;
            if (beacon.PushMessages > 0)
            {
                var id = Context.ConnectionId;
                var hub = _hub;
                _ = Task.Run(async () =>
                {
                    var text = new string('f', beacon.PushMessageLength);
                    for (var i = 0; i < beacon.PushMessages && beacon.Open.ContainsKey(id); i++)
                        try { await hub.Clients.Client(id).SendAsync("GetBeaconData", "send", text); } catch { return; }
                });
            }
            return Task.CompletedTask;
        }

        public override Task OnDisconnectedAsync(Exception? exception)
        {
            Interlocked.Increment(ref B.Disconnects);
            B.Open.TryRemove(Context.ConnectionId, out _);
            return Task.CompletedTask;
        }

        private async Task<bool> Answer(string method, string data = "")
        {
            var host = Context.GetHttpContext()?.Request.Host.Host ?? "";
            B.Calls.AddOrUpdate(method + "@" + host, 1, (_, n) => n + 1);
            B.Calls.AddOrUpdate(method + "#" + data, 1, (_, n) => n + 1);
            if (B.Hold(host, method))
                await Task.Delay(Timeout.Infinite, Context.ConnectionAborted);
            var delay = B.Delay(method, data);
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, Context.ConnectionAborted);
            return B.Answers(method, data);
        }

        public Task<bool> ReceiveDownloadRequest(BeaconData.BeaconDownloadData bdd) => Answer(nameof(ReceiveDownloadRequest));
        public Task<bool> BeaconIsFileReady(string data) => Answer(nameof(BeaconIsFileReady), data);
        public Task<bool> BeaconFileIsDownloaded(string data) => Answer(nameof(BeaconFileIsDownloaded), data);
        public Task<bool> BeaconDataIsReady(string data) => Answer(nameof(BeaconDataIsReady), data);
    }

    /// <summary>
    /// A connection this node opens to an NFT's beacon, whose address the NFT's sender names, holds nothing the beacon
    /// can grow: it takes a bounded total of bytes and messages from the beacon and ends past it, it is closed when it does
    /// not open in time (whenever the beacon answers), when it is lost (no reconnecting), when another replaces it, and
    /// after the call it was opened for. A connection an upload opened is used and left open. Driven over a real socket
    /// against a beacon hub on this machine.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftBeaconConnectionTests : IDisposable
    {
        private readonly FakeBeacon _beacon = new();
        private const string Host = "127.0.0.1";

        public NftBeaconConnectionTests()
        {
            Globals.Beacons[Host] = FakeBeacon.BeaconAt(Host);
        }

        public void Dispose() => _beacon.Dispose();

        [Theory]
        [InlineData(2_000, 10)]        // more messages than a connection takes, each small
        [InlineData(40, 64 * 1024)]    // fewer messages, more bytes than a connection takes
        public async Task ABeaconThatKeepsSending_HasItsConnectionEnded(int messages, int length)
        {
            _beacon.PushMessages = messages;
            _beacon.PushMessageLength = length;

            // The connection may already have ended by the time the call returns, so its answer is not judged.
            await P2PClient.ConnectBeacon_New($"http://{Host}:{_beacon.Port}/beacon", FakeBeacon.BeaconAt(Host), "y");
            Assert.Equal(1, _beacon.Connects);

            await FakeBeacon.Until(() => _beacon.OpenNow == 0, TimeSpan.FromSeconds(10));
            Assert.Equal(0, _beacon.OpenNow);
            Assert.False(Globals.Beacon.TryGetValue(Host, out var held) && held.IsConnected);
        }

        [Fact]
        public async Task ABeaconThatKeepsSendingMessagesOfAnUnknownKind_HasItsConnectionEnded()
        {
            // A hub written by hand: it opens the connection as SignalR does, then sends messages of a kind the protocol
            // reads and drops without handing them on.
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sent = 0;
            using var host = new WebHostBuilder()
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                .Configure(app =>
                {
                    app.UseWebSockets();
                    app.Run(async context =>
                    {
                        if (context.Request.Path.Value!.EndsWith("/negotiate"))
                        {
                            context.Response.ContentType = "application/json";
                            await context.Response.WriteAsync("{\"connectionId\":\"c1\",\"negotiateVersion\":0,\"availableTransports\":[{\"transport\":\"WebSockets\",\"transferFormats\":[\"Text\",\"Binary\"]}]}");
                            return;
                        }
                        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
                        using var socket = await context.WebSockets.AcceptWebSocketAsync();
                        var buffer = new byte[4096];
                        await socket.ReceiveAsync(buffer, CancellationToken.None); // the handshake request
                        await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes("{}\u001e"), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                        var reading = Task.Run(async () =>
                        {
                            try
                            {
                                while (true)
                                {
                                    var r = await socket.ReceiveAsync(buffer, CancellationToken.None);
                                    if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                                }
                            }
                            catch { }
                            closed.TrySetResult();
                        });
                        var unknown = System.Text.Encoding.UTF8.GetBytes("{\"type\":99}\u001e");
                        try
                        {
                            for (var i = 0; i < 2_000 && !closed.Task.IsCompleted; i++)
                            {
                                await socket.SendAsync(unknown, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                                sent++;
                            }
                        }
                        catch { }
                        await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(10)));
                    });
                })
                .Build();
            host.Start();
            var port = new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First()).Port;

            await P2PClient.ConnectBeacon_New($"http://{Host}:{port}/beacon", FakeBeacon.BeaconAt(Host), "y");

            await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(8)));
            Assert.True(closed.Task.IsCompleted, $"the connection stayed open after {sent} messages");
        }

        /// <summary>A hub written by hand, answering every request with <paramref name="serve"/>.</summary>
        private static (IWebHost Host, int Port) HandWrittenHub(RequestDelegate serve)
        {
            var host = new WebHostBuilder()
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                .Configure(app => { app.UseWebSockets(); app.Run(serve); })
                .Build();
            host.Start();
            return (host, new Uri(host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First()).Port);
        }

        private const string NegotiateAnswer = "{\"connectionId\":\"c1\",\"negotiateVersion\":0,\"availableTransports\":[{\"transport\":\"WebSockets\",\"transferFormats\":[\"Text\",\"Binary\"]}]}";

        /// <summary>What a hand-written hub saw of one answer: bytes written, whether all were, whether the node cut it.</summary>
        private sealed class Answer
        {
            public long Sent;
            public bool Finished;
            public readonly TaskCompletionSource Cut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        [Fact]
        public async Task ALongNegotiateAnswer_IsNotReadPastItsBound()
        {
            var answer = new Answer();
            var (host, port) = HandWrittenHub(async context =>
            {
                context.RequestAborted.Register(() => answer.Cut.TrySetResult());
                var chunk = new byte[64 * 1024];
                Array.Fill(chunk, (byte)' ');
                try
                {
                    for (var i = 0; i < 1024; i++) // 64 MiB
                    {
                        await context.Response.Body.WriteAsync(chunk, context.RequestAborted);
                        Interlocked.Add(ref answer.Sent, chunk.Length);
                    }
                    answer.Finished = true;
                }
                catch { answer.Cut.TrySetResult(); }
            });
            using var _ = host;

            Assert.False(await P2PClient.ConnectBeacon_New($"http://{Host}:{port}/beacon", FakeBeacon.BeaconAt(Host), "n", "y"));

            await Task.WhenAny(answer.Cut.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(answer.Cut.Task.IsCompleted, $"the answer was not cut ({answer.Sent} bytes sent)");
            Assert.False(answer.Finished);
            Assert.True(Interlocked.Read(ref answer.Sent) < 32L * 1024 * 1024, $"{answer.Sent} bytes sent");
        }

        [Fact]
        public async Task ASlowNegotiateAnswer_IsNotReadPastTheConnectLimit()
        {
            var answer = new Answer();
            var (host, port) = HandWrittenHub(async context =>
            {
                context.RequestAborted.Register(() => answer.Cut.TrySetResult());
                try
                {
                    // Well under the answer's bound, but never ending: 100 bytes every tenth of a second for a minute.
                    for (var i = 0; i < 600; i++)
                    {
                        await context.Response.Body.WriteAsync(new byte[100], context.RequestAborted);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                        await Task.Delay(100, context.RequestAborted);
                    }
                    answer.Finished = true;
                }
                catch { answer.Cut.TrySetResult(); }
            });
            using var _ = host;
            var clock = System.Diagnostics.Stopwatch.StartNew();

            Assert.False(await P2PClient.ConnectBeacon_New($"http://{Host}:{port}/beacon", FakeBeacon.BeaconAt(Host), "n", "y"));

            await Task.WhenAny(answer.Cut.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(answer.Cut.Task.IsCompleted, "the answer was still being read");
            Assert.True(clock.Elapsed < P2PClient.BeaconConnectTimeout + TimeSpan.FromSeconds(3), $"cut after {clock.Elapsed}");
        }

        [Fact]
        public async Task AHandshakeAnswerThatDoesNotEnd_IsNotReadWhole()
        {
            var answer = new Answer();
            var (host, port) = HandWrittenHub(async context =>
            {
                if (context.Request.Path.Value!.EndsWith("/negotiate"))
                {
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(NegotiateAnswer);
                    return;
                }
                if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await socket.ReceiveAsync(new byte[4096], CancellationToken.None); // the handshake request
                context.RequestAborted.Register(() => answer.Cut.TrySetResult());
                // A handshake answer with no end: 32 MiB of text in one message, never the record separator.
                var chunk = new byte[64 * 1024];
                Array.Fill(chunk, (byte)'a');
                try
                {
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                    stop.CancelAfter(TimeSpan.FromSeconds(15));
                    for (var i = 0; i < 512 && !answer.Cut.Task.IsCompleted; i++)
                    {
                        await socket.SendAsync(chunk, System.Net.WebSockets.WebSocketMessageType.Text, endOfMessage: false, stop.Token);
                        Interlocked.Add(ref answer.Sent, chunk.Length);
                    }
                    answer.Finished = !answer.Cut.Task.IsCompleted;
                }
                catch { }
                answer.Cut.TrySetResult();
            });
            using var _ = host;

            Assert.False(await P2PClient.ConnectBeacon_New($"http://{Host}:{port}/beacon", FakeBeacon.BeaconAt(Host), "n", "y"));

            await Task.WhenAny(answer.Cut.Task, Task.Delay(TimeSpan.FromSeconds(20)));
            Assert.False(answer.Finished);
            Assert.True(Interlocked.Read(ref answer.Sent) < 16L * 1024 * 1024, $"{answer.Sent} bytes sent");
        }

        [Fact]
        public async Task AHubMessageLongerThanABeaconSends_EndsTheConnectionAtOnce()
        {
            _beacon.PushMessages = 1;
            _beacon.PushMessageLength = 40 * 1024;
            var clock = System.Diagnostics.Stopwatch.StartNew();

            await P2PClient.ConnectBeacon_New($"http://{Host}:{_beacon.Port}/beacon", FakeBeacon.BeaconAt(Host), "y");

            await FakeBeacon.Until(() => _beacon.OpenNow == 0, TimeSpan.FromSeconds(10));
            Assert.Equal(0, _beacon.OpenNow);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"ended after {clock.Elapsed}");
        }

        [Fact]
        public async Task ANegotiateAnswerMovingToHttpsOnTheSameHost_LeavesNoConnectionOpen()
        {
            // A beacon written over a plain socket: an HTTP request gets a negotiate answer naming the same host and port over
            // https; a connection opened for TLS is held, never answered.
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var open = 0;
            var tlsAttempts = 0;
            using var stop = new CancellationTokenSource();
            var serve = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var socket = await listener.AcceptSocketAsync(stop.Token);
                    Interlocked.Increment(ref open);
                    _ = Task.Run(async () =>
                    {
                        using (socket)
                        {
                            try
                            {
                                var buffer = new byte[8192];
                                var n = await socket.ReceiveAsync(buffer, System.Net.Sockets.SocketFlags.None);
                                if (n > 0 && buffer[0] == 0x16)
                                {
                                    // A TLS handshake begun: held, read until the node closes it.
                                    Interlocked.Increment(ref tlsAttempts);
                                    while (await socket.ReceiveAsync(buffer, System.Net.Sockets.SocketFlags.None) > 0) { }
                                }
                                else if (n > 0)
                                {
                                    var body = "{\"url\":\"https://127.0.0.1:" + port + "/beacon\"}";
                                    await socket.SendAsync(System.Text.Encoding.ASCII.GetBytes(
                                        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n" + body),
                                        System.Net.Sockets.SocketFlags.None);
                                    while (await socket.ReceiveAsync(buffer, System.Net.Sockets.SocketFlags.None) > 0) { }
                                }
                            }
                            catch { }
                        }
                        Interlocked.Decrement(ref open);
                    });
                }
            });
            try
            {
                Assert.False(await P2PClient.ConnectBeacon_New($"http://{Host}:{port}/beacon", FakeBeacon.BeaconAt(Host), "n", "y"));

                await FakeBeacon.Until(() => Volatile.Read(ref open) == 0, TimeSpan.FromSeconds(8));
                Assert.Equal(0, Volatile.Read(ref open));
                Assert.Equal(0, Volatile.Read(ref tlsAttempts));
            }
            finally
            {
                stop.Cancel();
                listener.Stop();
                try { await serve; } catch { }
            }
        }

        [Fact]
        public async Task ABeaconThatSendsLittle_KeepsAnUploadsConnection()
        {
            _beacon.PushMessages = 20;
            _beacon.PushMessageLength = 100;

            Assert.True(await P2PClient.ConnectBeacon_New($"http://{Host}:{_beacon.Port}/beacon", FakeBeacon.BeaconAt(Host), "y"));
            await Task.Delay(1500);

            Assert.Equal(1, _beacon.OpenNow);
            Assert.True(Globals.Beacon[Host].IsConnected);
        }

        [Fact]
        public async Task AConnectionThatDoesNotOpenInTime_IsClosed_WhenTheBeaconAnswersLate()
        {
            _beacon.NegotiateDelay = TimeSpan.FromSeconds(5);

            Assert.False(await P2PClient.ConnectBeacon_New($"http://{Host}:{_beacon.Port}/beacon", FakeBeacon.BeaconAt(Host), "n", "y"));

            // Past the beacon's late answer: no connection was left open by it.
            await Task.Delay(TimeSpan.FromSeconds(4));
            await FakeBeacon.Until(() => _beacon.OpenNow == 0, TimeSpan.FromSeconds(5));
            Assert.Equal(0, _beacon.OpenNow);
            Assert.False(Globals.Beacon.ContainsKey(Host));
        }

        [Fact]
        public async Task ALostConnection_IsNotOpenedAgainOnItsOwn()
        {
            Assert.True(await P2PClient.ConnectBeacon_New($"http://{Host}:{_beacon.Port}/beacon", FakeBeacon.BeaconAt(Host), "y"));
            Assert.Equal(1, _beacon.Connects);

            foreach (var context in _beacon.Open.Values)
                context.Abort();
            await Task.Delay(TimeSpan.FromSeconds(3));

            Assert.Equal(1, Volatile.Read(ref _beacon.Connects));
            Assert.Equal(0, _beacon.OpenNow);
            Assert.False(Globals.Beacon.ContainsKey(Host));
        }

        [Fact]
        public async Task AReplacedConnection_IsClosed()
        {
            Assert.True(await P2PClient.ConnectBeacon_New($"http://{Host}:{_beacon.Port}/beacon", FakeBeacon.BeaconAt(Host), "y"));
            Assert.True(await P2PClient.ConnectBeacon_New($"http://{Host}:{_beacon.Port}/beacon", FakeBeacon.BeaconAt(Host), "y"));

            await FakeBeacon.Until(() => _beacon.OpenNow == 1, TimeSpan.FromSeconds(5));
            Assert.Equal(2, _beacon.Connects);
            Assert.Equal(1, _beacon.OpenNow);
            Assert.True(Globals.Beacon[Host].IsConnected);
        }

        [Fact]
        public async Task AConnectionOpenedForADownloadCall_IsClosedAfterIt_AndTheCallIsAnswered()
        {
            var locator = FakeBeacon.LocatorOf(Host);

            Assert.True(await P2PClient.BeaconFileReadyCheck("sc:1", "art.png", locator));
            Assert.True(await P2PClient.BeaconFileIsDownloaded("sc:1", "art.png", locator));

            await FakeBeacon.Until(() => _beacon.OpenNow == 0, TimeSpan.FromSeconds(5));
            Assert.Equal(1, _beacon.CallsOf("BeaconIsFileReady"));
            Assert.Equal(1, _beacon.CallsOf("BeaconFileIsDownloaded"));
            Assert.Equal(0, _beacon.OpenNow);
            Assert.False(Globals.Beacon.TryGetValue(Host, out var held) && held.IsConnected);
        }

        [Fact]
        public async Task ABeaconNamedOtherThanByAnIPv4Address_IsNotConnectedTo()
        {
            Assert.False(await P2PClient.ConnectBeacon_New($"http://localhost:{_beacon.Port}/beacon", FakeBeacon.BeaconAt("localhost"), "y"));
            Assert.False(await P2PClient.BeaconFileReadyCheck("sc:1", "art.png", FakeBeacon.LocatorOf("localhost")));

            Assert.Equal(0, _beacon.Connects);
            Globals.Beacons.TryRemove("localhost", out _);
        }

        [Fact]
        public async Task AnUploadsOpenConnection_IsUsedForADownloadCall_AndLeftOpen()
        {
            Assert.True(await P2PClient.ConnectBeacon_New($"http://{Host}:{_beacon.Port}/beacon", FakeBeacon.BeaconAt(Host), "y"));

            Assert.True(await P2PClient.BeaconFileReadyCheck("sc:1", "art.png", FakeBeacon.LocatorOf(Host)));
            await Task.Delay(500);

            Assert.Equal(1, _beacon.Connects);
            Assert.Equal(1, _beacon.OpenNow);
            Assert.True(Globals.Beacon[Host].IsConnected);
        }
    }
}
