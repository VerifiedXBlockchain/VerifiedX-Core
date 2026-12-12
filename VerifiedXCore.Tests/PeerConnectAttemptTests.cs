using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A connect attempt to a peer ends within its calls' time limit and closes its connection when the peer does not
    /// answer, only one attempt per peer runs at a time, and a peer slow to answer is not taken for an old version.
    /// The attempts are made through P2PClient.ManualConnectToPeers and P2PClient.PingBackPeer against a local hub.
    /// </summary>
    [Collection("DbContextSequential")]
    public class PeerConnectAttemptTests : IAsyncLifetime
    {
        /// <summary>A peer whose connect-time calls can be held until the test lets them go.</summary>
        public class ProbeHub : Hub
        {
            public static volatile bool HoldStatus;
            public static volatile bool HoldVersion;
            public static volatile bool HoldPing;
            public static TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public static int Open;
            public static int Opened;

            public override Task OnConnectedAsync() { Interlocked.Increment(ref Open); Interlocked.Increment(ref Opened); return base.OnConnectedAsync(); }
            public override Task OnDisconnectedAsync(Exception? exception) { Interlocked.Decrement(ref Open); return base.OnDisconnectedAsync(exception); }

            public Task<long> SendBlockHeight() => Task.FromResult(5L);
            public async Task<bool> GetValidatorStatus() { if (HoldStatus) await Release.Task; return false; }
            public async Task<string> GetWalletVersion() { if (HoldVersion) await Release.Task; return "11.0.0.1806-beta"; }
            public async Task<string> PingBackPeer() { if (HoldPing) await Release.Task; return "HelloBackPeer"; }
        }

        private IWebHost _host = null!;
        private readonly int _priorPort = Globals.Port;
        private readonly TimeSpan _priorTimeout = P2PClient.ConnectCallTimeout;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly KeyValuePair<string, NodeInfo>[] _priorNodes = Globals.Nodes.ToArray();
        private string _tempRoot = "";

        public async Task InitializeAsync()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"peer_connect_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();

            ProbeHub.HoldStatus = ProbeHub.HoldVersion = ProbeHub.HoldPing = false;
            ProbeHub.Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ProbeHub.Open = ProbeHub.Opened = 0;
            Globals.Nodes.Clear();
            Globals.SkipPeers.Clear();

            _host = new WebHostBuilder()
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                // As the node's own P2P hub (StartupP2P): 200 calls of one client may run at once, so a held call does not
                // keep the hub from seeing the client close.
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(o => o.MaximumParallelInvocationsPerClient = 200); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<ProbeHub>("/blockchain")); })
                .Build();
            await _host.StartAsync();
            Globals.Port = new Uri(_host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        }

        public async Task DisposeAsync()
        {
            ProbeHub.Release.TrySetResult();
            foreach (var node in Globals.Nodes.Values) await NodeInfo.DisposeQuietly(node.Connection);
            Globals.Nodes.Clear();
            foreach (var prior in _priorNodes) Globals.Nodes[prior.Key] = prior.Value;
            Globals.SkipPeers.Clear();
            Globals.Port = _priorPort;
            P2PClient.ConnectCallTimeout = _priorTimeout;
            await _host.StopAsync();
            _host.Dispose();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Peers Peer() => new Peers { PeerIP = "127.0.0.1", IsOutgoing = true };

        private static async Task<bool> Within(TimeSpan limit, Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (watch.Elapsed > limit) return false;
                await Task.Delay(25);
            }
            return true;
        }

        [Fact]
        public async Task AConnectToAPeerThatDoesNotAnswer_EndsAndClosesItsConnection()
        {
            P2PClient.ConnectCallTimeout = TimeSpan.FromSeconds(1);
            ProbeHub.HoldStatus = true;

            await P2PClient.ManualConnectToPeers(Peer());

            Assert.True(await Within(TimeSpan.FromSeconds(5), () => Volatile.Read(ref ProbeHub.Opened) == 1));
            // The calls had no limit: the attempt never ended and its connection stayed open for good.
            Assert.True(await Within(TimeSpan.FromSeconds(6), () => Volatile.Read(ref ProbeHub.Open) == 0), "the attempt's connection is still open");
            Assert.Empty(Globals.Nodes);
            Assert.True(Globals.SkipPeers.ContainsKey("127.0.0.1"));
        }

        [Fact]
        public async Task WhileOneAttemptIsConnecting_AnotherOpensNoConnection_AndAfterItEndsOneMay()
        {
            P2PClient.ConnectCallTimeout = TimeSpan.FromSeconds(3);
            ProbeHub.HoldStatus = true;

            await P2PClient.ManualConnectToPeers(Peer());
            Assert.True(await Within(TimeSpan.FromSeconds(5), () => Volatile.Read(ref ProbeHub.Opened) == 1));

            // The second attempt loses the lock; it used to give the lock back as it left, so the third started a second
            // connection to the same peer while the first was still waiting.
            await P2PClient.ManualConnectToPeers(Peer());
            await Task.Delay(200);
            await P2PClient.ManualConnectToPeers(Peer());
            Assert.False(await Within(TimeSpan.FromSeconds(1), () => Volatile.Read(ref ProbeHub.Opened) > 1), "a second connection was opened while the first attempt held the lock");

            // Once the first attempt has ended, the lock is free again.
            Assert.True(await Within(TimeSpan.FromSeconds(6), () => Volatile.Read(ref ProbeHub.Open) == 0));
            ProbeHub.HoldStatus = false;
            await P2PClient.ManualConnectToPeers(Peer());
            Assert.True(await Within(TimeSpan.FromSeconds(5), () => Globals.Nodes.ContainsKey("127.0.0.1")));
            Assert.Equal(2, Volatile.Read(ref ProbeHub.Opened));
        }

        [Fact]
        public async Task APeerSlowToAnswerItsVersion_IsNotTakenForAnOldOne()
        {
            P2PClient.ConnectCallTimeout = TimeSpan.FromSeconds(1);
            ProbeHub.HoldVersion = true;
            var peer = Peer();

            await P2PClient.ManualConnectToPeers(peer);

            Assert.True(await Within(TimeSpan.FromSeconds(5), () => Volatile.Read(ref ProbeHub.Opened) == 1));
            Assert.True(await Within(TimeSpan.FromSeconds(6), () => Volatile.Read(ref ProbeHub.Open) == 0), "the attempt's connection is still open");
            // A version call with no answer is a failed attempt, not the "2.1" stamp that marks a binary without the call.
            Assert.Null(peer.WalletVersion);
            Assert.Equal(1, peer.FailCount);
            Assert.Empty(Globals.Nodes);
        }

        [Fact]
        public async Task APeerThatAnswers_IsConnected()
        {
            var peer = Peer();

            await P2PClient.ManualConnectToPeers(peer);

            Assert.True(await Within(TimeSpan.FromSeconds(5), () => Globals.Nodes.ContainsKey("127.0.0.1")));
            Assert.False(string.IsNullOrEmpty(peer.WalletVersion));
            Assert.NotEqual("2.1", peer.WalletVersion);
            Assert.Equal(0, peer.FailCount);
            Assert.Equal(1, Volatile.Read(ref ProbeHub.Open));
        }

        [Fact]
        public async Task APingBack_ToAPeerThatDoesNotAnswer_EndsInTime_AndClosesItsConnection()
        {
            P2PClient.ConnectCallTimeout = TimeSpan.FromSeconds(1);
            ProbeHub.HoldPing = true;

            var watch = Stopwatch.StartNew();
            var ping = P2PClient.PingBackPeer("127.0.0.1");
            Assert.Same(ping, await Task.WhenAny(ping, Task.Delay(TimeSpan.FromSeconds(6))));
            Assert.False(await ping);
            Assert.True(await Within(TimeSpan.FromSeconds(5), () => Volatile.Read(ref ProbeHub.Open) == 0), "the ping's connection is still open");

            ProbeHub.HoldPing = false;
            Assert.True(await P2PClient.PingBackPeer("127.0.0.1"));
            Assert.True(await Within(TimeSpan.FromSeconds(5), () => Volatile.Read(ref ProbeHub.Open) == 0), "an answered ping left its connection open");
        }
    }
}
