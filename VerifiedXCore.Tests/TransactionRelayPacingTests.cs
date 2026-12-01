using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node relays a transaction to the peers it dialled, one relay every 100 ms. The slot that paces them was held
    /// until every peer had answered, so one peer that took a transaction and never answered made each later relay wait
    /// that peer's whole 10 seconds: the node's transactions reached its other peers one per 10 seconds.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TransactionRelayPacingTests : IAsyncLifetime
    {
        /// <summary>A peer that takes a transaction and does not answer.</summary>
        public class SilentHub : Hub
        {
            public static readonly TaskCompletionSource Never = new();
            public async Task SendTxToMempool(Transaction tx) => await Never.Task;
            public async Task SendTxToMempoolVals(string tx) => await Never.Task;
        }

        /// <summary>A peer that answers at once, and notes what it was sent and when.</summary>
        public class AnsweringHub : Hub
        {
            public static readonly ConcurrentQueue<(string Hash, TimeSpan At)> Got = new();
            public static Stopwatch Clock = Stopwatch.StartNew();
            public Task SendTxToMempool(Transaction tx) { Got.Enqueue((tx.Hash, Clock.Elapsed)); return Task.CompletedTask; }
            public Task SendTxToMempoolVals(string tx) { Got.Enqueue((tx, Clock.Elapsed)); return Task.CompletedTask; }
        }

        private IWebHost _host = null!;
        private readonly List<HubConnection> _connections = new();
        private readonly List<string> _nodeKeys = new();
        private readonly IHubContext<P2PAdjServer> _priorHubContext = ClientCallService.HubContext;
        private readonly IHubContext<P2PBlockcasterServer> _priorCasterHubContext = VerifiedXCore.Nodes.BlockcasterNode.HubContext;

        public async Task InitializeAsync()
        {
            _host = new WebHostBuilder()
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(); })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => { endpoints.MapHub<SilentHub>("/silent"); endpoints.MapHub<AnsweringHub>("/answering"); });
                })
                .Build();
            await _host.StartAsync();
            ClientCallService.HubContext = _host.Services.GetRequiredService<IHubContext<P2PAdjServer>>();
            VerifiedXCore.Nodes.BlockcasterNode.HubContext = _host.Services.GetRequiredService<IHubContext<P2PBlockcasterServer>>();
        }

        public async Task DisposeAsync()
        {
            foreach (var key in _nodeKeys) { Globals.Nodes.TryRemove(key, out _); Globals.BlockCasterNodes.TryRemove(key, out _); }
            VerifiedXCore.Nodes.BlockcasterNode.HubContext = _priorCasterHubContext;
            foreach (var connection in _connections) await NodeInfo.DisposeQuietly(connection);
            ClientCallService.HubContext = _priorHubContext;
            await _host.StopAsync();
            _host.Dispose();
        }

        private async Task DialAsync(string path, bool asCaster = false)
        {
            var port = new Uri(_host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            var connection = new HubConnectionBuilder().WithUrl($"http://127.0.0.1:{port}{path}").Build();
            await connection.StartAsync();
            _connections.Add(connection);
            // The silent peer's key sorts first, so a relay that goes through the peers in order meets it first.
            var key = (path == "/silent" ? "0" : "1") + "-relay-pacing-test" + path;
            (asCaster ? Globals.BlockCasterNodes : Globals.Nodes)[key] = new NodeInfo { NodeIP = key, Connection = connection };
            _nodeKeys.Add(key);
        }

        [Fact]
        public async Task A_peer_that_takes_a_transaction_and_does_not_answer_holds_no_later_relay()
        {
            await DialAsync("/silent");
            await DialAsync("/answering");
            while (AnsweringHub.Got.TryDequeue(out _)) { }
            AnsweringHub.Clock = Stopwatch.StartNew();

            var hashes = Enumerable.Range(1, 5).Select(i => "relay-pacing-" + i).ToList();
            foreach (var hash in hashes)
                _ = ClientCallService.Broadcast("7777", new Transaction { Hash = hash }, "SendTxToMempool");

            // Five relays, 100 ms apart: the peer that answers has them all well inside the silent peer's 10 seconds.
            var waited = Stopwatch.StartNew();
            while (AnsweringHub.Got.Count < hashes.Count && waited.Elapsed < TimeSpan.FromSeconds(6)) await Task.Delay(50);

            Assert.Equal(hashes, AnsweringHub.Got.Select(g => g.Hash).ToList());              // all of them, in the order sent
            Assert.True(AnsweringHub.Got.Max(g => g.At) < TimeSpan.FromSeconds(6));
            // Still paced: no two relays closer than the slot allows (with room for the timer).
            var times = AnsweringHub.Got.Select(g => g.At).ToList();
            Assert.True(times[^1] - times[0] >= TimeSpan.FromMilliseconds(300), $"five relays in {(times[^1] - times[0]).TotalMilliseconds:F0} ms");
        }
        /// <summary>
        /// A caster relays a transaction it admitted to the casters it is connected to. They were sent it one after
        /// another, and the first that did not answer within its two seconds ended the relay: the casters after it were
        /// never sent the transaction.
        /// </summary>
        [Fact]
        public async Task A_caster_that_does_not_answer_does_not_keep_the_transaction_from_the_other_casters()
        {
            var others = Globals.BlockCasterNodes.ToArray();
            foreach (var other in others) Globals.BlockCasterNodes.TryRemove(other.Key, out _);
            try
            {
                await DialAsync("/silent", asCaster: true);
                await DialAsync("/answering", asCaster: true);
                while (AnsweringHub.Got.TryDequeue(out _)) { }
                AnsweringHub.Clock = Stopwatch.StartNew();

                var took = Stopwatch.StartNew();
                await VerifiedXCore.Nodes.BlockcasterNode.Broadcast("7777", "the-transaction", "SendTxToMempoolVals");   // and it does not throw
                took.Stop();

                var got = Assert.Single(AnsweringHub.Got);
                Assert.Equal("the-transaction", got.Hash);
                Assert.True(got.At < TimeSpan.FromSeconds(1), $"the caster that answers was sent it after {got.At.TotalSeconds:F1} s");
                Assert.True(took.Elapsed < TimeSpan.FromSeconds(4));                       // the silent caster's two seconds, once
            }
            finally
            {
                foreach (var other in others) Globals.BlockCasterNodes[other.Key] = other.Value;
            }
        }
    }
}
