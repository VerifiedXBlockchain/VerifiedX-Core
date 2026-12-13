using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Attestation.Net;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Report signers are to run their own validating Bitcoin node (BtcNodeRpc); this step stops nobody. A signer without a
    /// working one is warned and asks the public explorers. One whose node is on another network or still on its first sync
    /// does not use it, and is told why. From BtcOwnNodeRequiredHeight (not set on any network yet) a signer without a working
    /// own node asks nobody and signs no report. Driven through the signer's tick, as the other tests here.
    /// </summary>
    public partial class BtcAttest28_ValidatingNodeTests
    {
        /// <summary>An own node the test controls: a validating node, and the answer to whether it can be used.</summary>
        private sealed class OwnNode : IBtcOwnNode
        {
            private readonly FullNode _node;
            public string? Problem;
            public int Checks;
            public OwnNode(FullNode node) { _node = node; }
            public string Name => "own node test";
            public Task<BtcMainChainAnswer?> MainChainAtAsync(long height, CancellationToken ct) => _node.MainChainAtAsync(height, ct);
            public Task<string?> ProblemAsync(long checkpointHeight, string checkpointHash, CancellationToken ct) { Checks++; return Task.FromResult(Problem); }
        }

        private BtcLightClient NewClient(IReadOnlyList<Peer> peers, IBtcOwnNode? ownNode, params IBtcValidatingSource[] explorers)
        {
            Assert.True(BtcCheckpoint.TryParse(Checkpoint, string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint)), out var checkpoint, out var why), why);
            var endpoints = peers.Select((_, i) => new IPEndPoint(IPAddress.Parse($"10.9.0.{i + 1}"), 8333)).ToList();
            return new BtcLightClient(Network.Main, new BtcHeaderChain(checkpoint!, BtcChainRules.Regtest), _blockDir,
                connect: (_, endpoint) => peers[endpoints.FindIndex(e => e.Equals(endpoint))],
                discover: _ => Task.FromResult(endpoints.ToList()),
                fallbacks: new List<IBtcSource>(),
                validators: () => new List<IBtcSource>(),
                validating: explorers.ToList(),
                ownNode: ownNode) { ValidatingRound = TimeSpan.Zero, OwnNodeRecheck = TimeSpan.Zero, OwnNodeRetry = TimeSpan.Zero };
        }

        private async Task<long> DepositBuried()
        {
            var vault = await CreateVault(H1 + 1);
            var real = _btc.Mine(Pay(new[] { Funded(200_000) }, (vault.Script, 150_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            return real;
        }

        [Fact]
        public async Task WithNoOwnNode_TheSignerIsWarned_AndStillSignsThroughTheExplorers()
        {
            await Start();
            var real = await DepositBuried();
            var explorer = new FullNode("explorer", () => new[] { _btc });
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, null, explorer);

            Assert.Contains(await Ticks(client), r => r.BlockHeight == real);
            Assert.Equal(BtcOwnNodeState.None, client.OwnNodeState);
            Assert.Equal("None", BtcReportService.Status.OwnBitcoinNode);
            Assert.Contains("BtcNodeRpc", BtcReportService.Status.OwnBitcoinNodeWarning);
            Assert.Contains("a coming release", BtcReportService.Status.OwnBitcoinNodeWarning);
        }

        [Fact]
        public async Task AnOwnNodeThatCannotBeUsed_IsNotAsked_AndOnceItCanBe_ItAloneIs()
        {
            await Start();
            var real = await DepositBuried();
            var explorer = new FullNode("explorer", () => new[] { _btc });
            var own = new OwnNode(new FullNode("own", () => new[] { _btc })) { Problem = "own node test is still on its first sync (initial block download)" };
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, own, explorer);

            Assert.Contains(await Ticks(client), r => r.BlockHeight == real);              // through the explorer meanwhile
            Assert.Equal(BtcOwnNodeState.Unusable, client.OwnNodeState);
            Assert.Contains("first sync", BtcReportService.Status.OwnBitcoinNodeWarning);
            Assert.True(explorer.Asks > 0);

            own.Problem = null;
            _btc.MineEmpty(1);
            var asked = explorer.Asks;
            await Ticks(client, 2);
            Assert.Equal(BtcOwnNodeState.Working, client.OwnNodeState);
            Assert.Null(BtcReportService.Status.OwnBitcoinNodeWarning);
            Assert.Equal(asked, explorer.Asks);                                           // the own node alone is asked
            Assert.Equal(_btc.Tip, client.TipHeight);
        }

        [Fact]
        public async Task FromTheRequiredHeight_ASignerWithoutAWorkingOwnNode_SignsNothing_UntilItHasOne()
        {
            var prior = Globals.BtcOwnNodeRequiredHeight;
            try
            {
                await Start();
                var real = await DepositBuried();
                Globals.BtcOwnNodeRequiredHeight = Globals.LastBlock.Height + 1;
                var explorer = new FullNode("explorer", () => new[] { _btc });
                var own = new OwnNode(new FullNode("own", () => new[] { _btc })) { Problem = "own node test does not answer" };
                using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, own, explorer);

                Assert.Empty(await Ticks(client));
                Assert.Equal(0, explorer.Asks);
                Assert.Equal(Checkpoint, client.TipHeight);
                Assert.Contains("signs no Bitcoin report", client.LastProblem);
                Assert.Contains("signs no Bitcoin report", BtcReportService.Status.OwnBitcoinNodeWarning);

                own.Problem = null;
                Assert.Contains(await Ticks(client), r => r.BlockHeight == real);
                Assert.Equal(0, explorer.Asks);
            }
            finally { Globals.BtcOwnNodeRequiredHeight = prior; }
        }

        /// <summary>
        /// Crossing the required height while running: what the explorers confirmed before it is not read after it, so nothing
        /// is signed from it (a pending part or a backfill included).
        /// </summary>
        [Fact]
        public async Task AtTheRequiredHeight_WhatTheExplorersConfirmedBefore_IsNoLongerRead()
        {
            var prior = Globals.BtcOwnNodeRequiredHeight;
            try
            {
                await Start();
                var real = await DepositBuried();
                var explorer = new FullNode("explorer", () => new[] { _btc });
                using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, null, explorer);
                Assert.Contains(await Ticks(client), r => r.BlockHeight == real);
                Assert.Equal(_btc.Tip, client.TipHeight);

                Globals.BtcOwnNodeRequiredHeight = Globals.LastBlock.Height + 1;
                Assert.Empty(await Ticks(client, 2));
                Assert.Equal(Checkpoint, client.TipHeight);
                Assert.Null(client.BlockAt(real));
            }
            finally { Globals.BtcOwnNodeRequiredHeight = prior; }
        }

        /// <summary>
        /// When the own node starts to work, what the explorers confirmed no longer counts: the own node is asked about the chain
        /// at once, and a branch it does not hold is not read though the explorers confirmed it.
        /// </summary>
        [Fact]
        public async Task WhenTheOwnNodeStartsToWork_TheExplorersConfirmationsNoLongerCount()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var coin = Funded(200_000);
            var other = _btc.ForkAfter(_btc.Tip);
            other.MineEmpty(BtcAttestRules.Depth + 6);
            var real = _btc.Mine(Pay(new[] { coin }, (vault.Script, 150_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var explorer = new FullNode("explorer", () => new[] { _btc });
            var own = new OwnNode(new FullNode("own", () => new[] { other })) { Problem = "own node test is still on its first sync (initial block download)" };
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, own, explorer);
            await Ticks(client);
            Assert.Equal(_btc.Tip, client.TipHeight);                                     // the explorers' word, meanwhile

            own.Problem = null;
            var offered = await Ticks(client, 1);

            Assert.Equal(BtcOwnNodeState.Working, client.OwnNodeState);
            Assert.True(client.TipHeight < real, $"confirmed through {client.TipHeight}");
            Assert.Null(client.BlockAt(real));
            Assert.DoesNotContain(offered, r => r.BlockHeight == real);
        }

        /// <summary>
        /// The own node is checked over JSON-RPC: getblockchaininfo says whether it is still on its first sync, and its block at
        /// the checkpoint height whether it is of this network.
        /// </summary>
        [Fact]
        public async Task TheOwnNodesCheck_FindsAFirstSync_AnotherNetwork_AndANodeThatCanBeUsed()
        {
            var good = new string('b', 64);
            async Task<string?> ProblemWhen(bool syncing, string hashAtCheckpoint)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var serving = Task.Run(async () =>
                {
                    for (var i = 0; i < 2; i++)
                    {
                        using var client = await listener.AcceptTcpClientAsync();
                        using var stream = client.GetStream();
                        var buffer = new byte[8192];
                        var text = "";
                        while (!text.Contains("\r\n\r\n") || text.Length < text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4 + ContentLength(text))
                            text += Encoding.UTF8.GetString(buffer, 0, await stream.ReadAsync(buffer));
                        var body = text.Contains("getblockchaininfo")
                            ? "{\"result\":{\"chain\":\"main\",\"blocks\":4100,\"initialblockdownload\":" + (syncing ? "true" : "false") + ",\"pruned\":true},\"error\":null,\"id\":\"vfx\"}"
                            : "{\"result\":\"" + hashAtCheckpoint + "\",\"error\":null,\"id\":\"vfx\"}";
                        await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
                        if (syncing) break;
                    }
                });
                try
                {
                    Assert.True(BtcCoreRpcSource.TryCreate($"http://vfx:secret@127.0.0.1:{port}", out var node));
                    return await node!.ProblemAsync(Checkpoint, good, CancellationToken.None);
                }
                finally { listener.Stop(); }
            }

            Assert.Contains("first sync", await ProblemWhen(syncing: true, good));
            Assert.Contains("another network", await ProblemWhen(syncing: false, new string('c', 64)));
            Assert.Null(await ProblemWhen(syncing: false, good));
        }
    }
}
