using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Moq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the validator hub's methods take from a peer is charged against the per-peer and global request budgets:
    /// every method that takes a text or a list of texts is refused once a budget is full, and costs nothing once it has
    /// run. The hub no longer takes a queued block from a peer, and a queued block at a height already in the chain
    /// does not mark its transactions as mined. The transaction handlers hold no second copy of a transaction.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ValidatorHubChargeTests : IDisposable
    {
        private const string Ip = "10.61.0.1";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly long _priorPeerRequestBytes = Globals.PeerRequestBytes;
        private readonly int _priorGlobalConnections = Globals.GlobalConnectionCount;
        private readonly Account? _priorAdjudicateAccount = Globals.AdjudicateAccount;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Peers>? _priorBanned = Globals.BannedIPs;
        private readonly string? _priorValidatorAddress = Globals.ValidatorAddress;
        private readonly Block _priorLastBlock = Globals.LastBlock;

        public ValidatorHubChargeTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"val_hub_charge_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.BannedIPs = new();
            Globals.MessageLocks.Clear();
            Globals.AdjNodes.Clear();
            Globals.Nodes.Clear();
            Globals.AdjudicateAccount = null;
            Globals.PeerRequestBytes = 0;
            Globals.GlobalConnectionCount = 0;
            Globals.NetworkBlockQueue.Clear();
        }

        public void Dispose()
        {
            Globals.NetworkBlockQueue.Clear();
            Globals.MessageLocks.Clear();
            Globals.PeerRequestBytes = _priorPeerRequestBytes;
            Globals.GlobalConnectionCount = _priorGlobalConnections;
            Globals.AdjudicateAccount = _priorAdjudicateAccount;
            Globals.BannedIPs = _priorBanned!;
            Globals.ValidatorAddress = _priorValidatorAddress;
            Globals.LastBlock = _priorLastBlock;
            DbContext.CloseDB();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static P2PValidatorServer Hub()
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse(Ip));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            return new P2PValidatorServer { Context = context.Object };
        }

        /// <summary>Calls the hub method <paramref name="name"/> with a text of <paramref name="length"/> characters (in a list where it takes one).</summary>
        private static Task Call(string name, int length, string fill = "x")
        {
            var method = typeof(P2PValidatorServer).GetMethod(name, BindingFlags.Public | BindingFlags.Instance)!;
            var text = length == 0 ? fill : new string('x', length);
            object argument = method.GetParameters()[0].ParameterType == typeof(string) ? text : new List<string> { text };
            return (Task)method.Invoke(Hub(), new[] { argument })!;
        }

        public static IEnumerable<object[]> TextMethods() => new[]
        {
            new object[] { "SendNetworkValidatorList", "[]" },
            new object[] { "FailedToReachConsensus", "xNobody" },
            new object[] { "SendProofList", "[]" },
            new object[] { "SendWinningProofList", "[]" },
            new object[] { "SendWinningProofVote", "{}" },
        };

        [Theory]
        [MemberData(nameof(TextMethods))]
        public async Task A_text_method_is_refused_when_the_node_wide_budget_is_full(string method, string fill)
        {
            Globals.PeerRequestBytes = Globals.MaxPeerRequestBytesAllIPs;

            await Assert.ThrowsAsync<HubException>(() => Call(method, 0, fill));
            Assert.Equal(Globals.MaxPeerRequestBytesAllIPs, Globals.PeerRequestBytes);
        }

        [Theory]
        [MemberData(nameof(TextMethods))]
        public async Task A_text_longer_than_the_peers_budget_is_refused(string method, string _)
        {
            // Two bytes a character: half the budget in characters is past it.
            await Assert.ThrowsAsync<HubException>(() => Call(method, Globals.MaxPeerRequestBytesPerIP / 2));
            Assert.Equal(0L, Globals.PeerRequestBytes);
        }

        [Theory]
        [MemberData(nameof(TextMethods))]
        public async Task A_small_text_is_taken_and_its_cost_given_back(string method, string fill)
        {
            await Call(method, 0, fill);

            Assert.Equal(0L, Globals.PeerRequestBytes);
            Assert.True(Globals.MessageLocks.TryGetValue(Ip, out var peer));
            Assert.Equal(0, peer!.BufferCost);
        }

        [Fact]
        public void A_text_costs_two_bytes_a_character_and_a_list_its_entries()
        {
            Assert.Equal(1024 + 2 * 4_000, P2PServer.TextQueueCost(new string('x', 4_000)));
            Assert.Equal(1024, P2PServer.TextQueueCost((string?)null));
            Assert.Equal(1024 + 2 * (64 + 2 * 1_000), P2PServer.TextQueueCost(new List<string?> { new string('x', 1_000), new string('y', 1_000) }));
        }

        [Fact]
        public void The_validator_hub_takes_no_queued_block_from_a_peer()
        {
            Assert.Null(typeof(P2PValidatorServer).GetMethod("ReceiveQueueBlockVal"));
        }

        private static Transaction Tx(string hash) => new() { Hash = hash, FromAddress = "xFrom", ToAddress = "xTo" };

        [Fact]
        public async Task A_queued_block_at_a_height_in_the_chain_does_not_mark_its_transactions_as_mined()
        {
            Globals.ValidatorAddress = "xValidatorChargeTests";
            Globals.LastBlock = new Block { Height = 110 };
            Globals.NetworkBlockQueue[101] = new Block { Height = 101, Transactions = new List<Transaction> { Tx("stale") } };
            Globals.NetworkBlockQueue[111] = new Block { Height = 111, Transactions = new List<Transaction> { Tx("next") } };

            Assert.False(await TransactionData.HasTxBeenCraftedIntoBlock(Tx("stale")));
            // One above the tip is still taken as in a block about to be added.
            Assert.True(await TransactionData.HasTxBeenCraftedIntoBlock(Tx("next")));
        }

        /// <summary>
        /// A hub method that takes a transaction charges it by its fields' lengths before anything else is done with it, and writes
        /// it out as text nowhere: that would be a second copy of up to a megabyte for each request that waits.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void A_peers_transaction_is_not_copied_while_it_is_handled()
        {
            var handlers = new List<string>();
            foreach (var (file, source) in PreAuthenticationDoSTests.NodeSource().Where(x => x.Key is "P2P/P2PServer.cs" or "P2P/P2PValidatorServer.cs"))
                foreach (var method in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                    .Where(m => m.Modifiers.Any(SyntaxKind.PublicKeyword) && !m.Modifiers.Any(SyntaxKind.StaticKeyword) && m.ParameterList.Parameters.Any(p => p.Type?.ToString().TrimEnd('?') == "Transaction")))
                {
                    var tx = method.ParameterList.Parameters.First(p => p.Type?.ToString().TrimEnd('?') == "Transaction").Identifier.Text;
                    var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>().OrderBy(x => x.SpanStart).Select(x => x.ToString()).ToList();
                    Assert.True(calls[0].StartsWith($"SignalRQueue(Context, TransactionQueueCost({tx}),", StringComparison.Ordinal), $"{file}, {method.Identifier.Text}: starts with {calls[0].Split('\n')[0]}");
                    Assert.DoesNotContain(calls, x => x.Contains("SerializeObject(", StringComparison.Ordinal) && x.EndsWith($"({tx})", StringComparison.Ordinal));
                    handlers.Add(method.Identifier.Text);
                }
            Assert.Contains("SendTxToMempool", handlers);
            Assert.Contains("SendTxToMempoolVals", handlers);
        }
    }
}
