using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.Protocol;
using VerifiedXCore.Bitcoin.Attestation.Net;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// While the node waits for a Bitcoin peer's answer (headers, or the block it asked for), whatever else the peer
    /// sends is let go as it arrives. Only the answer is kept, so a peer that sends a great deal of something else
    /// before it answers does not fill the node's memory. Driven through the peer protocol itself: the node's own
    /// peer source talks to a peer the test runs on the loopback interface.
    /// </summary>
    public class BtcPeerUnaskedMessagesTests
    {
        /// <summary>Messages sent before the answer, about a megabyte each.</summary>
        private const int Unasked = 16;
        /// <summary>What the node may still hold once all of them are read; far less than they take parsed.</summary>
        private const long MostKeptBytes = 16L * 1024 * 1024;

        /// <summary>
        /// A Bitcoin peer on the loopback interface. On a request it sends the unasked messages, then a ping; once the
        /// node's pong shows it has read everything before it, the peer waits for the test's word and answers.
        /// </summary>
        private sealed class Peer : IDisposable
        {
            private readonly NodeServer _server;
            public IPEndPoint Endpoint { get; }
            public readonly TaskCompletionSource AllRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Peer(IReadOnlyList<Payload> unasked, Func<Payload, Payload?> answerTo)
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();

                Endpoint = new IPEndPoint(IPAddress.Loopback, port);
                _server = new NodeServer(Network.RegTest, internalPort: port) { LocalEndpoint = Endpoint };
                _server.InboundNodeConnectionParameters.Services = NodeServices.Network;
                _server.NodeAdded += (server, added) =>
                {
                    ulong? pingNonce = null;
                    added.MessageReceived += (node, message) =>
                    {
                        if (message.Message.Payload is PongPayload pong && pong.Nonce == pingNonce)
                        {
                            AllRead.TrySetResult();
                            return;
                        }
                        if (answerTo(message.Message.Payload) is not { } answer) return;
                        // Off the peer's receive thread: the pong has to come in while this waits.
                        _ = Task.Run(async () =>
                        {
                            foreach (var payload in unasked) node.SendMessage(payload);
                            var ping = new PingPayload();
                            pingNonce = ping.Nonce;
                            node.SendMessage(ping);
                            await Answer.Task;
                            node.SendMessage(answer);
                        });
                    };
                };
                _server.Listen();
            }

            public void Dispose() => _server.Dispose();
        }

        private static Transaction SmallTx(int i)
        {
            var tx = Network.RegTest.CreateTransaction();
            tx.Inputs.Add(new TxIn(new OutPoint(uint256.One, (uint)i)));
            tx.Outputs.Add(new TxOut(Money.Zero, Script.Empty));
            return tx;
        }

        /// <summary>A block of about a megabyte of the smallest transactions: many times that once parsed.</summary>
        private static Block BigBlock()
        {
            var block = Network.RegTest.Consensus.ConsensusFactory.CreateBlock();
            for (var i = 0; i < 16_000; i++) block.Transactions.Add(SmallTx(i));
            block.UpdateMerkleRoot();
            return block;
        }

        /// <summary>A transaction of about a megabyte of inputs.</summary>
        private static Transaction BigTx()
        {
            var tx = Network.RegTest.CreateTransaction();
            for (var i = 0; i < 24_000; i++) tx.Inputs.Add(new TxIn(new OutPoint(uint256.One, (uint)i)));
            tx.Outputs.Add(new TxOut(Money.Zero, Script.Empty));
            return tx;
        }

        private static BtcPeerSource Connected(Peer peer)
        {
            var source = BtcPeerSource.Connect(Network.RegTest, peer.Endpoint, TimeSpan.FromSeconds(10));
            Assert.NotNull(source);
            return source!;
        }

        /// <summary>How much more the process holds once the peer has sent everything and the node has read it.</summary>
        private static async Task<long> HeldOnceAllIsRead(Peer peer, long before)
        {
            await peer.AllRead.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var held = GC.GetTotalMemory(forceFullCollection: true) - before;
            peer.Answer.SetResult();
            return held;
        }

        [Fact]
        public async Task WhileHeadersAreWaitedFor_WhatElseThePeerSends_IsNotKept()
        {
            var block = BigBlock();
            var unasked = Enumerable.Range(0, Unasked).Select(i => i % 2 == 0 ? (Payload)new BlockPayload(block) : new TxPayload(BigTx())).ToList();
            var answer = new HeadersPayload();
            answer.Headers.Add(Network.RegTest.GetGenesis().Header);
            using var peer = new Peer(unasked, p => p is GetHeadersPayload ? answer : null);
            using var source = Connected(peer);
            var before = GC.GetTotalMemory(forceFullCollection: true);

            var asked = source.GetHeadersAsync(new[] { new string('0', 64) }, CancellationToken.None);
            var held = await HeldOnceAllIsRead(peer, before);
            var headers = await asked;

            Assert.True(held < MostKeptBytes, $"the node held {held / (1024 * 1024)} MB more while it waited");
            Assert.NotNull(headers);                       // the answer is still taken
            Assert.Single(headers!);
            Assert.Equal(Network.RegTest.GetGenesis().GetHash().ToString(), headers![0].Hash);
            Assert.True(source.IsAlive);
        }

        [Fact]
        public async Task WhileABlockIsWaitedFor_WhatElseThePeerSends_IsNotKept()
        {
            var wanted = Network.RegTest.Consensus.ConsensusFactory.CreateBlock();
            wanted.Transactions.Add(SmallTx(1));
            wanted.UpdateMerkleRoot();
            var other = BigBlock();
            var unasked = Enumerable.Range(0, Unasked).Select(i => i % 2 == 0 ? (Payload)new BlockPayload(other) : new TxPayload(BigTx())).ToList();
            using var peer = new Peer(unasked, p => p is GetDataPayload ? new BlockPayload(wanted) : null);
            using var source = Connected(peer);
            var before = GC.GetTotalMemory(forceFullCollection: true);

            var asked = source.GetBlockAsync(wanted.GetHash().ToString(), CancellationToken.None);
            var held = await HeldOnceAllIsRead(peer, before);
            var block = await asked;

            Assert.True(held < MostKeptBytes, $"the node held {held / (1024 * 1024)} MB more while it waited");
            Assert.NotNull(block);                         // the block asked for is still taken, and no other
            Assert.Equal(wanted.GetHash(), block!.GetHash());
            Assert.True(source.IsAlive);
        }
    }
}
