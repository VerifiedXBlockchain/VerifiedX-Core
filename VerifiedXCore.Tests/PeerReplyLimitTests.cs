using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A hub this node connected to is taken at its word only within bounds: a message longer than
    /// <see cref="PeerReplyLimits.MaxMessageBytes"/> ends the connection before it is parsed, and a block that lists
    /// more transactions than a block of the largest size can hold is refused before they are built. A message that
    /// holds more objects and lists than a block does is refused before any of them is built, on a hub this node
    /// connected to and on its own hubs. Driven over a real socket against a local hub, with connections built and the
    /// hub's host set up as the node does both.
    /// </summary>
    [Collection("DbContextSequential")]
    public class PeerReplyLimitTests : IDisposable
    {
        private readonly int _priorMaxBlockSize = Globals.MaxBlockSizeBytes;
        private readonly IWebHost _host;
        private readonly string _url;

        public PeerReplyLimitTests()
        {
            Globals.MaxBlockSizeBytes = 200_000; // messages up to 1.2 MB, blocks of up to 1,000 transactions
            _host = new WebHostBuilder()
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(options => options.MaximumReceiveMessageSize = 8388608).WithBoundedRequests(); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<PeerHub>("/blockchain")); })
                .Build();
            _host.Start();
            _url = _host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First() + "/blockchain";
            PeerHub.BlocksTaken = 0;
            PeerHub.LastRun = null;
            PeerHub.Answers.Clear();
        }

        public void Dispose()
        {
            _host.Dispose();
            Globals.MaxBlockSizeBytes = _priorMaxBlockSize;
        }

        public sealed class PeerHub : Microsoft.AspNetCore.SignalR.Hub
        {
            public static int BlocksTaken;

            public string Text(int length) => new string('t', length);

            /// <summary>Texts this hub answers a block request for a height with, as written.</summary>
            public static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> Answers = new();

            /// <summary>
            /// Answers a block request with a block of <paramref name="height"/> + 1 listing that many empty transactions,
            /// or with the text set for the height.
            /// </summary>
            public object SendBlock(long height) => Answers.TryGetValue(height, out var text)
                ? System.Text.Json.JsonDocument.Parse(text).RootElement
                : BlockOf(height + 1, (int)height);

            public bool TakeBlock(Block block) { BlocksTaken++; LastRun = block.MembershipRun; return block.Transactions.Count > 0; }

            /// <summary>The membership run of the block <see cref="TakeBlock"/> last took.</summary>
            public static List<CasterMembershipRecord>? LastRun;
        }

        private static Block BlockOf(long height, int transactions) => new()
        {
            Height = height, Hash = "h", PrevHash = "p", Validator = "xValidator", ChainRefId = "ref",
            Transactions = Enumerable.Range(0, transactions).Select(_ => new Transaction()).ToList(),
        };

        private async Task<HubConnection> Connect()
        {
            var connection = new HubConnectionBuilder().WithBoundedReplies().WithUrl(_url, options => options.StayAtItsHost()).Build();
            await connection.StartAsync();
            return connection;
        }

        [Fact]
        public async Task MessageWithinTheBound_IsTaken()
        {
            await using var connection = await Connect();

            var text = await connection.InvokeAsync<string>("Text", 1_000_000);

            Assert.Equal(1_000_000, text.Length);
            Assert.Equal(HubConnectionState.Connected, connection.State);
        }

        [Fact]
        public async Task MessageLongerThanTheBound_EndsTheConnection_AndIsNotGiven()
        {
            await using var connection = await Connect();
            var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Closed += error => { closed.TrySetResult(error); return Task.CompletedTask; };

            await Assert.ThrowsAnyAsync<Exception>(() => connection.InvokeAsync<string>("Text", (int)PeerReplyLimits.MaxMessageBytes + 100_000));

            var error = await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsType<InvalidDataException>(error);
            Assert.Equal(HubConnectionState.Disconnected, connection.State);
        }

        [Fact]
        public async Task BlockRequest_ReturnsABlockWithinTheBounds()
        {
            await using var connection = await Connect();
            var most = PeerReplyLimits.MaxBlockTransactions;

            var block = await P2PClient.GetBlock(most + 1, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" });

            Assert.NotNull(block);
            Assert.Equal(most, block.Transactions.Count);
        }

        [Fact]
        public async Task BlockRequest_AnsweredWithMoreTransactionsThanABlockCanHold_GivesNoBlock()
        {
            await using var connection = await Connect();
            var tooMany = PeerReplyLimits.MaxBlockTransactions + 1;

            // The message itself is well within the size bound: empty transactions are a few bytes each on the wire.
            Assert.Null(await P2PClient.GetBlock(tooMany + 1, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" }));
            await Assert.ThrowsAnyAsync<Exception>(() => connection.InvokeCoreAsync<Block>("SendBlock", new object?[] { (long)tooMany }));
        }

        [Fact]
        public async Task HubOfThisNode_RefusesABlockListingMoreTransactionsThanABlockCanHold_BeforeItsMethodRuns()
        {
            await using var connection = await Connect();

            Assert.True(await connection.InvokeAsync<bool>("TakeBlock", BlockOf(5, PeerReplyLimits.MaxBlockTransactions)));
            Assert.Equal(1, PeerHub.BlocksTaken);

            await Assert.ThrowsAnyAsync<Exception>(() => connection.InvokeAsync<bool>("TakeBlock", BlockOf(5, PeerReplyLimits.MaxBlockTransactions + 1)));
            Assert.Equal(1, PeerHub.BlocksTaken);
        }

        /// <summary>A block as a hub writes it, with a list of <paramref name="entries"/> entries of <c>{}</c> under each name.</summary>
        private static string BlockText(long height, int entries, params string[] lists) =>
            "{\"height\":" + height + ",\"hash\":\"h\",\"transactions\":[{}]"
            + string.Concat(lists.Select(list => ",\"" + list + "\":[" + string.Join(",", Enumerable.Repeat("{}", entries)) + "]")) + "}";

        private static System.Text.Json.JsonElement Written(string text) => System.Text.Json.JsonDocument.Parse(text).RootElement;

        [Fact]
        public async Task BlockRequest_AnsweredWithMoreObjectsThanABlockCanHold_GivesNoBlock_AndEndsTheConnection()
        {
            await using var connection = await Connect();
            var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Closed += error => { closed.TrySetResult(error); return Task.CompletedTask; };
            // Three bytes an entry: the answer is a fraction of the largest message, and names the height asked for.
            PeerHub.Answers[40] = BlockText(41, PeerReplyLimits.Replies.MaxContainers, "membershipRun");
            Assert.True(PeerHub.Answers[40].Length < PeerReplyLimits.MaxMessageBytes / 10);

            Assert.Null(await P2PClient.GetBlock(41, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" }));

            Assert.IsType<InvalidDataException>(await closed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public async Task BlockRequest_AnsweredWithItsListsWrittenSeveralTimes_GivesNoBlock()
        {
            await using var connection = await Connect();
            // No one list is past its bound; a text may name a list again and again, and every copy would be built.
            var each = PeerReplyLimits.MaxBlockTransactions;
            PeerHub.Answers[50] = BlockText(51, each, Enumerable.Repeat("transactions", 8).ToArray());
            Assert.True(8 * each > PeerReplyLimits.Replies.MaxContainers);

            Assert.Null(await P2PClient.GetBlock(51, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" }));
        }

        /// <summary>A block as a hub writes it, its membership record replacing <paramref name="entries"/> electors named "".</summary>
        private static string BlockReplacingText(long height, int entries) =>
            "{\"height\":" + height + ",\"hash\":\"h\",\"transactions\":[{}],\"membershipRecord\":{\"replaced\":["
            + string.Join(",", Enumerable.Repeat("\"\"", entries)) + "]}}";

        /// <summary>A block as a hub writes it, with <paramref name="records"/> run records, each replacing <paramref name="entries"/> electors named "".</summary>
        private static string BlockRunReplacingText(long height, int records, int entries) =>
            "{\"height\":" + height + ",\"hash\":\"h\",\"transactions\":[{}],\"membershipRun\":["
            + string.Join(",", Enumerable.Repeat("{\"replaced\":[" + string.Join(",", Enumerable.Repeat("\"\"", entries)) + "]}", records)) + "]}";

        [Fact]
        public async Task BlockRequest_AnsweredWithMoreTextsThanABlockCanHold_GivesNoBlock_AndEndsTheConnection()
        {
            await using var connection = await Connect();
            var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Closed += error => { closed.TrySetResult(error); return Task.CompletedTask; };
            // Three bytes a text, no object or list past its bound, and no record past its own: the answer is a fraction
            // of the largest message.
            var each = PeerReplyLimits.MaxReplacedEntries;
            var records = PeerReplyLimits.Replies.MaxValues / each + 1;
            Assert.True(records <= PeerReplyLimits.MaxMembershipRunRecords);
            PeerHub.Answers[70] = BlockRunReplacingText(71, records, each);
            Assert.True(PeerHub.Answers[70].Length < PeerReplyLimits.MaxMessageBytes / 2);

            Assert.Null(await P2PClient.GetBlock(71, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" }));

            Assert.IsType<InvalidDataException>(await closed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public async Task BlockRequest_AnsweredWithAsManyTextsAsABlockCanHold_ReturnsTheBlock()
        {
            await using var connection = await Connect();
            // Within the bound: the block's own height and hash, and the message's few, are the rest of it.
            var each = PeerReplyLimits.MaxReplacedEntries;
            var records = (PeerReplyLimits.MaxBlockValues - 4) / each;
            PeerHub.Answers[80] = BlockRunReplacingText(81, records, each);

            var block = await P2PClient.GetBlock(81, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" });

            Assert.Equal(records, block?.MembershipRun?.Count);
            Assert.All(block!.MembershipRun!, record => Assert.Equal(each, record.Replaced.Count));
            Assert.Equal(HubConnectionState.Connected, connection.State);
        }

        [Fact]
        public async Task BlockRequest_AnsweredWithARecordReplacingMoreElectorsThanItsBound_GivesNoBlock()
        {
            await using var connection = await Connect();
            PeerHub.Answers[90] = BlockReplacingText(91, PeerReplyLimits.MaxReplacedEntries + 1);
            Assert.Null(await P2PClient.GetBlock(91, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" }));
        }

        [Fact]
        public async Task BlockRequest_AnsweredWithARecordReplacingAsManyElectorsAsItsBound_ReturnsTheBlock()
        {
            await using var connection = await Connect();
            PeerHub.Answers[100] = BlockReplacingText(101, PeerReplyLimits.MaxReplacedEntries);

            var block = await P2PClient.GetBlock(101, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" });

            Assert.Equal(PeerReplyLimits.MaxReplacedEntries, block?.MembershipRecord?.Replaced.Count);
        }

        [Fact]
        public async Task BlockRequest_AnsweredWithAsManyObjectsAsABlockCanHold_ReturnsTheBlock()
        {
            await using var connection = await Connect();
            // The certificate's entries are kept as they are read; the block root, its lists and the message are the few more.
            PeerHub.Answers[60] = "{\"height\":61,\"hash\":\"h\",\"transactions\":[{}],\"consensusCertificate\":{\"attestations\":["
                + string.Join(",", Enumerable.Repeat("{}", PeerReplyLimits.MaxBlockContainers - 4)) + "]}}";

            var block = await P2PClient.GetBlock(61, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" });

            Assert.Equal(PeerReplyLimits.MaxBlockContainers - 4, block?.ConsensusCertificate?.Attestations.Count);
            Assert.Equal(HubConnectionState.Connected, connection.State);
        }

        [Theory]
        [InlineData("membershipRun")]
        [InlineData("transactions")]
        public async Task HubOfThisNode_RefusesAMessageOfMoreObjectsThanABlockHolds_BeforeItsMethodRuns(string list)
        {
            Globals.MaxBlockSizeBytes = 10_485_760;
            await using var connection = await Connect();
            var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Closed += _ => { closed.TrySetResult(null); return Task.CompletedTask; };
            // Written twice, each list within what one list of a block may hold; together past what a message may.
            var each = PeerReplyLimits.Requests.MaxContainers / 2;
            Assert.True(each <= PeerReplyLimits.MaxBlockTransactions);
            var text = BlockText(5, each, list, list);
            Assert.True(text.Length < 1_179_648, "the message fits the smallest hub's own limit");

            await Assert.ThrowsAnyAsync<Exception>(() => connection.InvokeAsync<bool>("TakeBlock", Written(text)));

            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, PeerHub.BlocksTaken);
        }

        [Fact]
        public async Task HubOfThisNode_TakesABlockOfAsManyTransactionsAsABlockCarries()
        {
            Globals.MaxBlockSizeBytes = 10_485_760;
            await using var connection = await Connect();
            // A block at the cap, every transaction with its fields and an id of its own (two objects each), and a certificate.
            var block = BlockOf(5, 0);
            block.Transactions = Enumerable.Range(0, Globals.MaxTransactionsPerBlock).Select(i => new Transaction
            {
                Id = LiteDB.ObjectId.NewObjectId(), Hash = new string('a', 64), FromAddress = new string('x', 34), ToAddress = new string('y', 34),
                Amount = 1.5M, Nonce = i, Signature = new string('s', 190), Data = "{\"Function\":\"Transfer()\"}",
            }).ToList();
            block.ConsensusCertificate = new ConsensusCertificate
            {
                Attestations = Enumerable.Range(0, 5).Select(i => new CasterAttestation { CasterAddress = "xCaster" + i, Signature = new string('s', 190) }).ToList(),
            };

            Assert.True(await connection.InvokeAsync<bool>("TakeBlock", block));

            Assert.Equal(1, PeerHub.BlocksTaken);
            Assert.Equal(HubConnectionState.Connected, connection.State);
        }

        /// <summary>A membership record as a committee signs it.</summary>
        private static CasterMembershipRecord SignedRecord(long seq) => new()
        {
            RecordSeq = seq, EffectiveFromHeight = 100 + seq, PrevRecordHash = new string('p', 64), RecordHash = new string('r', 64),
            ChangeType = "Promotion", ChangedAddress = new string('c', 34), EpochHash = new string('e', 64),
            Casters = Enumerable.Range(0, 3).Select(i => new CasterInfo { Address = "xCaster" + i, PeerIP = "10.0.0." + i, PublicKey = new string('k', 130) }).ToList(),
            Signatures = Enumerable.Range(0, 2).Select(i => new RecordSignature { SignerAddress = "xCaster" + i, Signature = new string('g', 190) }).ToList(),
        };

        private static List<CasterMembershipRecord> SignedRun(int records) => Enumerable.Range(1, records).Select(i => SignedRecord(i)).ToList();

        [Fact]
        public void TheMembershipRunBound_LeavesRoomForEveryRunABlockMayCarry()
        {
            // Validation refuses a longer run on any block (MembershipChain.RunRefusal), so no block that passes it is cut off.
            Assert.True(Services.MembershipChain.MaxActivationRunRecords <= PeerReplyLimits.MaxMembershipRunRecords);
            Assert.True(Services.MembershipChain.MaxRunRecords <= PeerReplyLimits.MaxMembershipRunRecords);
            // The same bound the block model names for the list, which the validator API holds it to.
            Assert.Equal(BoundedJson.CommitteeItems, PeerReplyLimits.MaxMembershipRunRecords);
        }

        [Fact]
        public async Task HubOfThisNode_TakesABlockCarryingAsLongARunAsABlockCarries()
        {
            await using var connection = await Connect();
            var block = BlockOf(5, 1);
            block.MembershipRun = SignedRun(Services.MembershipChain.MaxActivationRunRecords);

            Assert.True(await connection.InvokeAsync<bool>("TakeBlock", block));

            Assert.Equal(1, PeerHub.BlocksTaken);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(block.MembershipRun), System.Text.Json.JsonSerializer.Serialize(PeerHub.LastRun));
            Assert.Equal(HubConnectionState.Connected, connection.State);
        }

        [Fact]
        public async Task HubOfThisNode_RefusesABlockCarryingALongerRunThanABlockCarries_BeforeItsMethodRuns()
        {
            await using var connection = await Connect();
            var block = BlockOf(5, 1);
            block.MembershipRun = SignedRun(PeerReplyLimits.MaxMembershipRunRecords + 1);

            await Assert.ThrowsAnyAsync<Exception>(() => connection.InvokeAsync<bool>("TakeBlock", block));
            // Empty entries, a few bytes each and far fewer than a message may hold, are refused the same way.
            var empties = "{\"height\":5,\"hash\":\"h\",\"transactions\":[{}],\"membershipRun\":["
                + string.Join(",", Enumerable.Repeat("null", 100_000)) + "]}";
            Assert.True(empties.Length < 1_179_648, "the message fits the smallest hub's own limit");
            await Assert.ThrowsAnyAsync<Exception>(() => connection.InvokeAsync<bool>("TakeBlock", Written(empties)));

            Assert.Equal(0, PeerHub.BlocksTaken);
            // The block it may carry is still taken on the same connection.
            block.MembershipRun = SignedRun(PeerReplyLimits.MaxMembershipRunRecords);
            Assert.True(await connection.InvokeAsync<bool>("TakeBlock", block));
            Assert.Equal(1, PeerHub.BlocksTaken);
        }

        [Fact]
        public async Task BlockRequest_AnsweredWithALongerRunThanABlockCarries_GivesNoBlock()
        {
            await using var connection = await Connect();
            PeerHub.Answers[70] = BlockText(71, PeerReplyLimits.MaxMembershipRunRecords + 1, "membershipRun");
            PeerHub.Answers[80] = BlockText(81, PeerReplyLimits.MaxMembershipRunRecords, "membershipRun");

            var block = await P2PClient.GetBlock(81, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" });
            Assert.Equal(PeerReplyLimits.MaxMembershipRunRecords, block?.MembershipRun?.Count);

            Assert.Null(await P2PClient.GetBlock(71, new NodeInfo { Connection = connection, NodeIP = "127.0.0.1" }));
        }

        [Fact]
        public void MembershipRunOnTheWire_ReadsAndWritesAsBefore()
        {
            var block = BlockOf(7, 1);
            block.MembershipRun = SignedRun(2);

            var wire = System.Text.Json.JsonSerializer.Serialize(block);
            var back = System.Text.Json.JsonSerializer.Deserialize<Block>(wire)!;

            Assert.Contains("\"MembershipRun\":" + System.Text.Json.JsonSerializer.Serialize(block.MembershipRun), wire);
            Assert.Equal(wire, System.Text.Json.JsonSerializer.Serialize(back));
            Assert.Null(System.Text.Json.JsonSerializer.Deserialize<Block>("{\"Height\":1,\"MembershipRun\":null}")!.MembershipRun);
            Assert.Equal(2, System.Text.Json.JsonSerializer.Deserialize<Block>("{\"Height\":1,\"MembershipRun\":[null,{}]}")!.MembershipRun!.Count);
        }

        [Fact]
        public void TheNodesOwnHubs_ReadTheirMessagesWithinTheBound()
        {
            foreach (var configure in new Action<IServiceCollection>[]
            {
                services => new StartupP2P(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()).ConfigureServices(services),
                services => new StartupP2PValidator(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()).ConfigureServices(services),
            })
            {
                // The services as the node's hosts register them, without a host: none of the node's own services start.
                var services = new ServiceCollection();
                services.AddLogging();
                configure(services);
                using var provider = services.BuildServiceProvider();

                var json = provider.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubProtocolResolver>().GetProtocol("json", null);

                Assert.IsType<PeerReplyLimits.BoundedJsonHubProtocol>(json);
            }
        }

        [Fact]
        public void BlockOnTheWire_ReadsAndWritesAsBefore()
        {
            var block = BlockOf(7, 3);
            block.Transactions[1] = new Transaction { Hash = "tx", FromAddress = "xFrom", ToAddress = "xTo", Amount = 1.5M, Data = "{\"k\":\"ñ <b> + 'q'\"}", Nonce = 4 };

            var wire = System.Text.Json.JsonSerializer.Serialize(block);
            var listAlone = System.Text.Json.JsonSerializer.Serialize(block.Transactions.ToList());
            var back = System.Text.Json.JsonSerializer.Deserialize<Block>(wire)!;

            Assert.Contains("\"Transactions\":" + listAlone, wire);
            Assert.Equal(wire, System.Text.Json.JsonSerializer.Serialize(back));
            Assert.Null(System.Text.Json.JsonSerializer.Deserialize<Block>("{\"Height\":1,\"Transactions\":null}")!.Transactions);
        }

        [Fact]
        public void TheBoundsLeaveRoomForEveryBlockThatPassesTheSizeCheck()
        {
            // The least a transaction takes in a block's measured size: more than the 200 bytes the count bound allows it.
            var one = Services.BlockStaging.LocalSize(BlockOf(1, 1)) - Services.BlockStaging.LocalSize(BlockOf(1, 0));
            Assert.True(one > 200, $"an empty transaction measures {one} bytes");

            // Every object and list of a block takes at least the 30 bytes of its measured size the count bound allows it.
            static Block With(Action<Block> more) { var block = BlockOf(1, 0); more(block); return block; }
            var bare = Services.BlockStaging.LocalSize(BlockOf(1, 0));
            long Each(int containers, Action<Block> more) => (Services.BlockStaging.LocalSize(With(more)) - bare) / containers;
            var record = new CasterMembershipRecord();
            Assert.True(Each(2, b => b.Transactions.Add(new Transaction { Id = LiteDB.ObjectId.Empty })) >= 30);
            Assert.True(Each(2, b => b.ConsensusCertificate = new ConsensusCertificate()) >= 30);
            var certificate = Services.BlockStaging.LocalSize(With(b => b.ConsensusCertificate = new ConsensusCertificate()));
            long InCertificate(CasterAttestation entry) =>
                Services.BlockStaging.LocalSize(With(b => b.ConsensusCertificate = new ConsensusCertificate { Attestations = { entry, entry } })) - certificate;
            Assert.True(InCertificate(new CasterAttestation()) / 2 >= 30);
            Assert.True(InCertificate(new CasterAttestation { Proof = new List<AttestationWitness>() }) / 4 >= 30);
            Assert.True((InCertificate(new CasterAttestation { Proof = new List<AttestationWitness> { new(), new() } })
                - InCertificate(new CasterAttestation { Proof = new List<AttestationWitness>() })) / 4 >= 30);
            // A record with its three lists, and an entry of each.
            Assert.True(Each(4, b => b.MembershipRecord = record) >= 30);
            Assert.True(Each(5, b => b.MembershipRun = new List<CasterMembershipRecord> { record }) >= 30);
            var withRecord = Services.BlockStaging.LocalSize(With(b => b.MembershipRecord = record));
            Assert.True(Services.BlockStaging.LocalSize(With(b => b.MembershipRecord = new CasterMembershipRecord { Signatures = { new RecordSignature() } })) - withRecord >= 30);
            Assert.True(Services.BlockStaging.LocalSize(With(b => b.MembershipRecord = new CasterMembershipRecord { Casters = { new CasterInfo() } })) - withRecord >= 30);

            Globals.MaxBlockSizeBytes = 0; // unset: the 10 MB default
            Assert.Equal(10_485_760, PeerReplyLimits.MaxBlockBytes);
            Assert.Equal(6L * 10_485_760, PeerReplyLimits.MaxMessageBytes);
            Assert.Equal(52_428, PeerReplyLimits.MaxBlockTransactions);
            Assert.Equal(349_525, PeerReplyLimits.MaxBlockContainers);
            // Both forms of a transaction, with an id of its own and without, fit at the most a block lists.
            Assert.True(2 * PeerReplyLimits.MaxBlockTransactions < PeerReplyLimits.Replies.MaxContainers);
            Assert.True(2 * BoundedJson.BlockTransactionItems + 4096 < PeerReplyLimits.Requests.MaxContainers);
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryHubConnectionTheNodeBuilds_BoundsItsReplies()
        {
            var root = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, "VerifiedXCore");
            var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                .ToList();
            static int Count(string text, string what) => text.Split(what).Length - 1;

            var unbounded = files.Select(f => (f, text: File.ReadAllText(f)))
                .Where(x => Count(x.text, "new HubConnectionBuilder()") != Count(x.text, "new HubConnectionBuilder().WithBoundedReplies()"))
                .Select(x => Path.GetFileName(x.f))
                .ToList();

            Assert.NotEmpty(files);
            Assert.Empty(unbounded);
        }

        private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    }
}
