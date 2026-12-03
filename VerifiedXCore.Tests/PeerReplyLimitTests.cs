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
    /// more transactions than a block of the largest size can hold is refused before they are built. Driven over a
    /// real socket against a local hub, with connections built as the node builds them.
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
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(options => options.MaximumReceiveMessageSize = 8388608); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<PeerHub>("/blockchain")); })
                .Build();
            _host.Start();
            _url = _host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First() + "/blockchain";
            PeerHub.BlocksTaken = 0;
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

            /// <summary>Answers a block request with a block of <paramref name="height"/> + 1 listing that many empty transactions.</summary>
            public Block SendBlock(long height) => BlockOf(height + 1, (int)height);

            public bool TakeBlock(Block block) { BlocksTaken++; return block.Transactions.Count > 0; }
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

            Globals.MaxBlockSizeBytes = 0; // unset: the 10 MB default
            Assert.Equal(10_485_760, PeerReplyLimits.MaxBlockBytes);
            Assert.Equal(6L * 10_485_760, PeerReplyLimits.MaxMessageBytes);
            Assert.Equal(52_428, PeerReplyLimits.MaxBlockTransactions);
        }

        [Fact]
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
