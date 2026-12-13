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
using BtcBlock = NBitcoin.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A report proves that a transaction sits in a block under enough work, not that the block is valid Bitcoin. A signer now
    /// reports only what a validating Bitcoin node holds on its main chain. A heavier branch through a block that pays a vault
    /// out of a coin that does not exist, or more than its inputs hold, is not followed: the signer follows and reports the
    /// valid chain. With no validating node answering it reports nothing; two that disagree confirm nothing past where they
    /// part. Driven through the signer's tick (BtcReportService.PassThenStepAsync) against Bitcoin peers and validating nodes
    /// the test controls.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class BtcAttest28_ValidatingNodeTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly string _blockDir = Path.Combine(Path.GetTempPath(), $"btcblocks_{Guid.NewGuid():N}");

        public BtcAttest28_ValidatingNodeTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
        }

        public override void Dispose()
        {
            base.Dispose();
            try { Directory.Delete(_blockDir, recursive: true); } catch { }
        }

        /// <summary>A Bitcoin peer that serves one chain, its headers and its blocks.</summary>
        private sealed class Peer : IBtcSource
        {
            private readonly Func<Btc> _chain;
            public string Name { get; }
            public bool IsAlive { get; private set; } = true;
            public string? Offence => null;
            public Peer(string name, Func<Btc> chain) { Name = name + " test"; _chain = chain; }

            public Task<List<BtcHeader>?> GetHeadersAsync(IReadOnlyList<string> locator, CancellationToken ct)
            {
                var chain = _chain();
                foreach (var hash in locator)
                    for (var h = chain.Tip; h >= Checkpoint - 11; h--)
                        if (chain.Header(h).Hash == hash)
                            return Task.FromResult<List<BtcHeader>?>(Enumerable.Range(1, (int)(chain.Tip - h)).Select(i => chain.Header(h + i)).ToList());
                return Task.FromResult<List<BtcHeader>?>(new List<BtcHeader>());
            }

            public Task<BtcBlock?> GetBlockAsync(string hash, CancellationToken ct)
            {
                var chain = _chain();
                for (var h = chain.Tip; h >= Checkpoint - 11; h--)
                    if (chain.Header(h).Hash == hash) return Task.FromResult<BtcBlock?>(BtcBlock.Load(chain.Block(h).ToBytes(), Network.Main));
                return Task.FromResult<BtcBlock?>(null);
            }

            public void Dispose() { IsAlive = false; }
        }

        /// <summary>
        /// A validating Bitcoin node in miniature: of the chains it has seen, it follows the longest of those whose every
        /// transaction spends coins that exist and are unspent and pays no more than they hold. (Signatures are not its concern
        /// here.) Or, when told to, a node that names whatever chain it is given.
        /// </summary>
        private sealed class FullNode : IBtcValidatingSource
        {
            private readonly Func<IEnumerable<Btc>> _seen;
            public bool Down;
            public bool Validates = true;
            /// <summary>When set, it answers this many asks and then no more.</summary>
            public int? AnswersLeft;
            public string Name { get; }
            public FullNode(string name, Func<IEnumerable<Btc>> seen) { Name = name; _seen = seen; }
            public int Asks;

            public Task<BtcMainChainAnswer?> MainChainAtAsync(long height, CancellationToken ct)
            {
                Asks++;
                if (Down || AnswersLeft-- <= 0) return Task.FromResult<BtcMainChainAnswer?>(null);
                var main = _seen().Where(c => !Validates || Valid(c)).OrderByDescending(c => c.Tip).First();
                return Task.FromResult<BtcMainChainAnswer?>(new BtcMainChainAnswer(main.Tip, height <= main.Tip ? main.Header(height).Hash : null));
            }

            private static bool Valid(Btc chain)
            {
                var coins = new Dictionary<OutPoint, long>();
                for (var h = Checkpoint - 11; h <= chain.Tip; h++)
                    foreach (var tx in chain.Block(h).Transactions)
                    {
                        if (!tx.IsCoinBase)
                        {
                            long held = 0;
                            foreach (var input in tx.Inputs)
                            {
                                if (!coins.Remove(input.PrevOut, out var sats)) return false;  // no such coin, or spent already
                                held += sats;
                            }
                            if (tx.Outputs.Sum(o => o.Value.Satoshi) > held) return false;    // pays more than its inputs hold
                        }
                        for (var i = 0; i < tx.Outputs.Count; i++) coins[new OutPoint(tx, (uint)i)] = tx.Outputs[i].Value.Satoshi;
                    }
                return true;
            }
        }

        private BtcLightClient NewClient(IReadOnlyList<Peer> peers, params IBtcValidatingSource[] validating)
        {
            Assert.True(BtcCheckpoint.TryParse(Checkpoint, string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint)), out var checkpoint, out var why), why);
            var endpoints = peers.Select((_, i) => new IPEndPoint(IPAddress.Parse($"10.9.0.{i + 1}"), 8333)).ToList();
            return new BtcLightClient(Network.Main, new BtcHeaderChain(checkpoint!, BtcChainRules.Regtest), _blockDir,
                connect: (_, endpoint) => peers[endpoints.FindIndex(e => e.Equals(endpoint))],
                discover: _ => Task.FromResult(endpoints.ToList()),
                fallbacks: new List<IBtcSource>(),
                validators: () => new List<IBtcSource>(),
                validating: validating.ToList()) { ValidatingRound = TimeSpan.Zero };
        }

        /// <summary>The signer's ticks, as the report service runs them; the reports each offered for signing.</summary>
        private static async Task<List<BtcReport>> Ticks(BtcLightClient client, int count = 6)
        {
            var offered = new List<BtcReport>();
            Task Gossip(BtcReport report, string hash, BtcReportSignature? mine, CancellationToken ct) { offered.Add(report); return Task.CompletedTask; }
            for (var i = 0; i < count; i++) await BtcReportService.PassThenStepAsync(client, Gossip, CancellationToken.None);
            return offered;
        }

        /// <summary>A coin a miner paid itself, to fund a valid transaction later.</summary>
        private OutPoint Funded(long sats)
        {
            var at = _btc.MineWithCoinbase(new[] { (Elsewhere(), sats) });
            return new OutPoint(_btc.Block(at).Transactions[0], 1);
        }

        [Theory]
        [InlineData(false)]   // the transaction spends a coin that does not exist
        [InlineData(true)]    // it spends a real coin and pays more than the coin holds
        public async Task AHeavierBranchThatPaysAVaultCoinsThatDoNotExist_IsNotReported_AndTheValidChainIs(bool overpays)
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var coin = Funded(200_000);
            var attack = _btc.ForkAfter(_btc.Tip);
            var forged = attack.Mine(overpays ? Pay(new[] { coin }, (vault.Script, 100_000_000_000)) : Pay(vault.Script, 100_000_000_000));
            attack.MineEmpty(BtcAttestRules.Depth + 4);                                     // more work than the valid chain
            var real = _btc.Mine(Pay(new[] { coin }, (vault.Script, 150_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            Assert.Equal(forged, real);
            Assert.True(attack.Tip > _btc.Tip);

            var node = new FullNode("full node", () => new[] { _btc, attack });
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => attack), new Peer("10.9.0.2:8333", () => _btc) }, node);
            var offered = await Ticks(client);

            Assert.Equal(_btc.Header(_btc.Tip).Hash, client.Chain.Tip.Hash);              // the valid chain, though lighter
            Assert.DoesNotContain(offered, r => r.BlockHash == attack.Header(forged).Hash);
            Assert.Contains(offered, r => r.BlockHeight == real && r.BlockHash == _btc.Header(real).Hash);
        }

        [Fact]
        public async Task WithNoValidatingNodeAnswering_NothingIsReported_UntilOneDoes()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var real = _btc.Mine(Pay(new[] { Funded(200_000) }, (vault.Script, 150_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var node = new FullNode("full node", () => new[] { _btc }) { Down = true };
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, node);

            Assert.Empty(await Ticks(client));
            Assert.Equal(_btc.Tip, client.Chain.TipHeight);                                // followed, not confirmed
            Assert.Equal(Checkpoint, client.TipHeight);
            Assert.Null(client.BlockAt(real));
            Assert.Contains("no validating Bitcoin node answered", client.LastProblem);

            node.Down = false;
            Assert.Contains(await Ticks(client), r => r.BlockHeight == real);
        }

        [Fact]
        public async Task TwoValidatingNodesThatDisagree_ConfirmNothingPastWhereTheyPart_AndRefuseNothing()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var coin = Funded(200_000);
            var parted = _btc.Tip;
            var other = _btc.ForkAfter(parted);
            other.MineEmpty(BtcAttestRules.Depth + 4);
            var real = _btc.Mine(Pay(new[] { coin }, (vault.Script, 150_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var honest = new FullNode("honest node", () => new[] { _btc });
            var liar = new FullNode("lying node", () => new[] { other });
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, honest, liar);

            var offered = await Ticks(client);

            Assert.Equal(_btc.Header(_btc.Tip).Hash, client.Chain.Tip.Hash);              // not refused: one holds it
            Assert.Equal(parted, client.TipHeight);
            Assert.DoesNotContain(offered, r => r.BlockHeight == real);
        }

        /// <summary>
        /// A validating node that holds another chain and then stops answering before the parting is found still keeps what is
        /// read below where the search had got: dropping it as one that did not answer let the other node alone confirm the block.
        /// </summary>
        [Fact]
        public async Task ANodeThatDisagreesAndStopsAnsweringMidSearch_StillKeepsTheBlockUnread()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var coin = Funded(200_000);
            var other = _btc.ForkAfter(_btc.Tip);
            other.MineEmpty(BtcAttestRules.Depth + 4);
            var real = _btc.Mine(Pay(new[] { coin }, (vault.Script, 150_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var agrees = new FullNode("agreeing node", () => new[] { _btc });
            var stops = new FullNode("node that stops", () => new[] { other }) { AnswersLeft = 1 };
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, agrees, stops);

            var offered = await Ticks(client, 1);

            Assert.True(client.TipHeight < real, $"confirmed through {client.TipHeight}");
            Assert.DoesNotContain(offered, r => r.BlockHeight == real);
        }

        /// <summary>
        /// A round that confirms less than an earlier one lowers what is read: a node that answers for the first time with
        /// another chain, and stops answering before the parting is found, keeps the disputed blocks unread though an earlier
        /// round confirmed them.
        /// </summary>
        [Fact]
        public async Task ALaterRoundThatConfirmsLess_LowersWhatIsRead()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var coin = Funded(200_000);
            var other = _btc.ForkAfter(_btc.Tip);
            other.MineEmpty(BtcAttestRules.Depth + 6);
            var real = _btc.Mine(Pay(new[] { coin }, (vault.Script, 150_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var agrees = new FullNode("agreeing node", () => new[] { _btc });
            var later = new FullNode("node answering later", () => new[] { other }) { Down = true };
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, agrees, later);
            await Ticks(client, 1);
            Assert.Equal(_btc.Tip, client.TipHeight);

            later.Down = false;
            later.AnswersLeft = 1;
            _btc.MineEmpty(1);
            await Ticks(client, 1);

            Assert.True(client.TipHeight < real, $"confirmed through {client.TipHeight}");
            Assert.Null(client.BlockAt(real));
        }

        /// <summary>
        /// A node whose chain moves while it is asked (another block at the tip in its first answer, this node's block in the
        /// ones after) is asked again where it parts, and refuses nothing it now holds.
        /// </summary>
        [Fact]
        public async Task ANodeWhoseChainMovesWhileAsked_RefusesNothingItNowHolds()
        {
            await Start();
            var other = _btc.ForkAfter(_btc.Tip);
            other.MineEmpty(BtcAttestRules.Depth + 6);
            _btc.MineEmpty(BtcAttestRules.Depth + 1);
            FullNode? node = null;
            node = new FullNode("moving node", () => new[] { node!.Asks <= 1 ? other : _btc });
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, node);

            await Ticks(client, 2);

            Assert.Equal(_btc.Header(_btc.Tip).Hash, client.Chain.Tip.Hash);
            Assert.Equal(_btc.Tip, client.TipHeight);
        }

        /// <summary>A block is refused only when every validating node answered: one that did not answer may hold it.</summary>
        [Fact]
        public async Task WithOneNodeSilent_AnotherThatHoldsAnotherChain_RefusesNothing_ButKeepsTheBlockUnread()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var coin = Funded(200_000);
            var other = _btc.ForkAfter(_btc.Tip);
            other.MineEmpty(BtcAttestRules.Depth + 4);
            var real = _btc.Mine(Pay(new[] { coin }, (vault.Script, 150_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var silent = new FullNode("silent node", () => new[] { _btc }) { Down = true };
            var other1 = new FullNode("other node", () => new[] { other });
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => _btc) }, silent, other1);

            var offered = await Ticks(client);

            Assert.Equal(_btc.Header(_btc.Tip).Hash, client.Chain.Tip.Hash);
            Assert.True(client.TipHeight < real);
            Assert.DoesNotContain(offered, r => r.BlockHeight == real);
        }

        /// <summary>A block orphaned at the tip leaves the block before it confirmed, not everything back to the checkpoint.</summary>
        [Fact]
        public async Task ABlockOrphanedAtTheTip_LeavesTheOneBeforeItConfirmed()
        {
            await Start();
            _btc.MineEmpty(BtcAttestRules.Depth + 3);
            var shown = _btc;
            var node = new FullNode("full node", () => new[] { shown });
            using var client = NewClient(new[] { new Peer("10.9.0.1:8333", () => shown) }, node);
            await Ticks(client, 2);
            Assert.Equal(_btc.Tip, client.TipHeight);

            var replaced = _btc.ForkAfter(_btc.Tip - 1);
            replaced.MineEmpty(2);                                                         // the tip orphaned, more work after it
            shown = replaced;
            node.Down = true;
            await Ticks(client, 2);

            Assert.Equal(replaced.Header(replaced.Tip).Hash, client.Chain.Tip.Hash);
            Assert.Equal(_btc.Tip - 1, client.TipHeight);
        }

        /// <summary>The operator's own Bitcoin Core node: getblockcount and getblockhash over JSON-RPC, with the credentials of its URL.</summary>
        [Fact]
        public async Task TheOperatorsOwnNode_IsAskedOverJsonRpc_WithItsCredentials()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var seen = new List<string>();
            var serving = Task.Run(async () =>
            {
                for (var i = 0; i < 3; i++)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    using var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var text = "";
                    while (!text.Contains("\r\n\r\n") || text.Length < text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4 + ContentLength(text))
                        text += Encoding.UTF8.GetString(buffer, 0, await stream.ReadAsync(buffer));
                    lock (seen) seen.Add(text);
                    var body = text.Contains("getblockcount") ? "{\"result\":4100,\"error\":null,\"id\":\"vfx\"}"
                        : text.Contains("[4090]") ? "{\"result\":\"" + new string('a', 64) + "\",\"error\":null,\"id\":\"vfx\"}"
                        : "{\"result\":null,\"error\":{\"code\":-8,\"message\":\"Block height out of range\"},\"id\":\"vfx\"}";
                    var answer = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(answer));
                }
            });
            try
            {
                Assert.True(BtcCoreRpcSource.TryCreate($"http://vfx:secret@127.0.0.1:{port}", out var node));
                var at = await node!.MainChainAtAsync(4090, CancellationToken.None);
                Assert.Equal(new BtcMainChainAnswer(4100, new string('a', 64)), at);
                Assert.Equal(new BtcMainChainAnswer(4100, null), await node.MainChainAtAsync(4200, CancellationToken.None));
                Assert.All(seen, request => Assert.Contains("Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("vfx:secret")), request));
                Assert.False(BtcCoreRpcSource.TryCreate("not a url", out _));
            }
            finally { listener.Stop(); }
        }

        private static int ContentLength(string request)
        {
            foreach (var line in request.Split("\r\n"))
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) return int.Parse(line[15..].Trim());
            return 0;
        }
    }
}
