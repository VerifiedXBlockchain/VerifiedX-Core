using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.Protocol;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Attestation.Net;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Bitcoin peer's "headers" message carries at most 2,000 headers. A longer one is refused before any of its
    /// headers is converted, and the peer that sent it is dropped and avoided. Driven through the peer protocol itself:
    /// the node's own peer source connects to a peer the test runs on the loopback interface.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcPeerHeadersLimitTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly string _blockDir = Path.Combine(Path.GetTempPath(), $"btcblocks_{Guid.NewGuid():N}");

        public BtcPeerHeadersLimitTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
        }

        public override void Dispose()
        {
            base.Dispose();
            try { Directory.Delete(_blockDir, recursive: true); } catch { }
        }

        /// <summary>A Bitcoin peer on the loopback interface that answers every "getheaders" with what the test gives it.</summary>
        private sealed class Peer : IDisposable
        {
            private readonly NodeServer _server;
            public IPEndPoint Endpoint { get; }
            public int Connections;
            public int HeaderRequests;

            public Peer(Func<IEnumerable<BlockHeader>> answer)
            {
                int port;
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();

                Endpoint = new IPEndPoint(IPAddress.Loopback, port);
                _server = new NodeServer(Network.RegTest, internalPort: port) { LocalEndpoint = Endpoint };
                _server.InboundNodeConnectionParameters.Services = NodeServices.Network;
                _server.NodeAdded += (_, added) =>
                {
                    Interlocked.Increment(ref Connections);
                    added.MessageReceived += (node, message) =>
                    {
                        if (message.Message.Payload is not GetHeadersPayload) return;
                        Interlocked.Increment(ref HeaderRequests);
                        var payload = new HeadersPayload();
                        payload.Headers.AddRange(answer());
                        node.SendMessageAsync(payload);
                    };
                };
                _server.Listen();
            }

            public void Dispose() => _server.Dispose();
        }

        /// <summary>Headers that are well formed and nothing more: enough for a message's count, not for a chain.</summary>
        private static List<BlockHeader> AnyHeaders(int count) =>
            Enumerable.Range(0, count).Select(i =>
            {
                var header = Network.RegTest.Consensus.ConsensusFactory.CreateBlockHeader();
                header.Nonce = (uint)i;
                return header;
            }).ToList();

        private List<BlockHeader> ChainHeaders(long first, long last) =>
            Enumerable.Range(0, (int)(last - first + 1)).Select(i => BlockHeader.Parse(_btc.Header(first + i).Hex, Network.RegTest)).ToList();

        private static BtcPeerSource Connected(Peer peer)
        {
            var source = BtcPeerSource.Connect(Network.RegTest, peer.Endpoint, TimeSpan.FromSeconds(10));
            Assert.NotNull(source);
            return source!;
        }

        private static readonly string[] SomeLocator = { new string('0', 64) };

        [Fact]
        public async Task AFullHeadersMessage_IsRead()
        {
            using var peer = new Peer(() => AnyHeaders(BtcPeerSource.MaxHeadersPerMessage));
            using var source = Connected(peer);

            var headers = await source.GetHeadersAsync(SomeLocator, CancellationToken.None);

            Assert.NotNull(headers);
            Assert.Equal(2000, headers!.Count);
            Assert.Null(source.Offence);
            Assert.True(source.IsAlive);
        }

        [Fact]
        public async Task AHeadersMessageLongerThanBitcoinSends_IsRefused_AndThePeerIsLetGo()
        {
            using var peer = new Peer(() => AnyHeaders(BtcPeerSource.MaxHeadersPerMessage + 1));
            using var source = Connected(peer);

            var headers = await source.GetHeadersAsync(SomeLocator, CancellationToken.None);

            Assert.Null(headers);
            Assert.Contains("2001 headers", source.Offence);
            Assert.False(source.IsAlive);
        }

        private BtcLightClient NewClient(Peer peer)
        {
            Assert.True(BtcCheckpoint.TryParse(Checkpoint, string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint)), out var checkpoint, out var why), why);
            return new BtcLightClient(Network.RegTest, new BtcHeaderChain(checkpoint!, BtcChainRules.Regtest), _blockDir,
                connect: (network, endpoint) => BtcPeerSource.Connect(network, endpoint, TimeSpan.FromSeconds(10)),
                discover: _ => Task.FromResult(new List<IPEndPoint> { peer.Endpoint }),
                fallbacks: new List<IBtcSource>());
        }

        [Fact]
        public async Task TheLightClient_FollowsAPeerThatKeepsToTheProtocol()
        {
            _btc.MineEmpty(4);
            using var peer = new Peer(() => ChainHeaders(Checkpoint + 1, _btc.Tip));
            using var client = NewClient(peer);

            await client.RunOnceAsync(CancellationToken.None);

            Assert.Equal(_btc.Tip, client.TipHeight);
            Assert.Equal(1, client.PeerCount);
        }

        [Fact]
        public async Task TheLightClient_DropsAPeerThatSendsTooManyHeaders_AndDoesNotReturnToIt()
        {
            _btc.MineEmpty(4);
            // The chain's own next headers come first, so only the count is wrong with the message.
            using var peer = new Peer(() => ChainHeaders(Checkpoint + 1, _btc.Tip).Concat(AnyHeaders(BtcPeerSource.MaxHeadersPerMessage)));
            using var client = NewClient(peer);

            await client.RunOnceAsync(CancellationToken.None);

            Assert.Equal(0, client.PeerCount);
            Assert.Equal(Checkpoint, client.TipHeight); // none of its headers was taken
            Assert.Contains("headers in one message", client.LastProblem ?? "");

            await client.RunOnceAsync(CancellationToken.None);
            await client.RunOnceAsync(CancellationToken.None);
            Assert.Equal(1, peer.Connections);
            Assert.Equal(1, peer.HeaderRequests);
        }
    }
}
