using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.BrowserWalletServices;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR.Client;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A wallet endpoint that sends a transaction says it was sent only when a peer took it. When every peer refuses it, does
    /// not answer in time, or none is connected, the endpoint says it was not sent, and that it waits in this node's mempool.
    /// The wallet connects to a local hub over a real connection (P2PClient.ManualConnectToPeers), which answers as a peer does.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class WalletSendPeerAnswerTests : IAsyncLifetime
    {
        /// <summary>A peer that answers every relayed transaction with <see cref="Answer"/>, or holds it when that is null.</summary>
        public class PeerHub : Hub
        {
            public static volatile string? Answer = "ATMP";
            public static readonly ConcurrentQueue<Transaction> Got = new();
            public static TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<long> SendBlockHeight() => Task.FromResult(Globals.LastBlock?.Height ?? 0);
            public Task<bool> GetValidatorStatus() => Task.FromResult(false);
            public Task<string> GetWalletVersion() => Task.FromResult("11.0.0.1806-beta");
            public Task<string> PingBackPeer() => Task.FromResult("HelloBackPeer");

            public async Task<string> SendTxToMempool(Transaction tx)
            {
                Got.Enqueue(tx);
                if (Answer is { } answer) return answer;
                await Release.Task;
                return "ATMP";
            }

            /// <summary>The validator hub's method: what a validator is asked when this node is a validator.</summary>
            public Task<string> SendTxToMempoolVals(Transaction tx)
            {
                GotAsValidator.Enqueue(tx);
                return Task.FromResult(Answer ?? "ATMP");
            }

            public static readonly ConcurrentQueue<Transaction> GotAsValidator = new();
        }

        private readonly int _priorPort = Globals.Port;
        private readonly KeyValuePair<string, NodeInfo>[] _priorNodes = Globals.Nodes.ToArray();
        private readonly KeyValuePair<string, int>[] _priorSkipPeers = Globals.SkipPeers.ToArray();
        private readonly IHubContext<P2PAdjServer> _priorHub = ClientCallService.HubContext;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly TimeSpan _priorLimit = P2PClient.RelayAnswerLimit;
        private IWebHost _host = null!;
        private string _tempRoot = "";
        private Account _sender = null!;
        private string _recipient = "";

        public async Task InitializeAsync()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"wallet_send_answer_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 1000 };
            Globals.ValidatorAddress = "";
            MempoolEvictionUtility.InvalidateAdmissionStats();

            PeerHub.Answer = "ATMP";
            while (PeerHub.Got.TryDequeue(out _)) { }
            while (PeerHub.GotAsValidator.TryDequeue(out _)) { }
            PeerHub.Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Globals.Nodes.Clear();
            Globals.SkipPeers.Clear();
            // What the node's service sets at start (no client is connected to this wallet).
            var clients = new Mock<IHubClients>();
            clients.Setup(x => x.All).Returns(new Mock<IClientProxy>().Object);
            var hub = new Mock<IHubContext<P2PAdjServer>>();
            hub.Setup(x => x.Clients).Returns(clients.Object);
            ClientCallService.HubContext = hub.Object;

            _host = new WebHostBuilder()
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(o => o.MaximumParallelInvocationsPerClient = 200); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<PeerHub>("/blockchain")); })
                .Build();
            await _host.StartAsync();
            Globals.Port = new Uri(_host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First()).Port;

            _sender = AccountData.CreateNewAccount()!;
            Assert.True(await Within(10, () => AccountData.GetSingleAccount(_sender.Address) != null), "the sender's account was not saved");
            _recipient = AccountData.CreateNewAccount(skipSave: true)!.Address;
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _sender.Address, Balance = 1000M, Nonce = 0 });
        }

        public async Task DisposeAsync()
        {
            PeerHub.Release.TrySetResult();
            foreach (var node in Globals.Nodes.Values) await NodeInfo.DisposeQuietly(node.Connection);
            Globals.Nodes.Clear();
            foreach (var prior in _priorNodes) Globals.Nodes[prior.Key] = prior.Value;
            Globals.SkipPeers.Clear();
            foreach (var prior in _priorSkipPeers) Globals.SkipPeers[prior.Key] = prior.Value;
            Globals.Port = _priorPort;
            ClientCallService.HubContext = _priorHub;
            P2PClient.RelayAnswerLimit = _priorLimit;
            Globals.ValidatorAddress = _priorValidator;
            Globals.LastBlock = _priorLastBlock;
            await _host.StopAsync();
            _host.Dispose();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static async Task<bool> Within(int seconds, Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (watch.Elapsed.TotalSeconds > seconds) return false;
                await Task.Delay(20);
            }
            return true;
        }

        private static async Task ConnectPeer()
        {
            await P2PClient.ManualConnectToPeers(new Peers { PeerIP = "127.0.0.1", IsOutgoing = true });
            Assert.True(await Within(10, () => Globals.Nodes.Values.Any(n => n.IsConnected)), "the wallet did not connect to the peer");
        }

        /// <summary>The wallet's send endpoint (TXV1Controller.SendTransaction, WalletService.SendTXOut).</summary>
        private async Task<JObject> Send() => JObject.Parse(await new TXV1Controller().SendTransaction(_sender.Address, _recipient, "1"));

        private bool Pooled(string hash) => TransactionData.GetPool().FindOne(x => x.Hash == hash) != null;

        /// <summary>A transfer signed outside the node, as a raw submission carries it.</summary>
        private Transaction SignedTransfer()
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _sender.Address, ToAddress = _recipient, Amount = LedgerIntegrityRules.SpellForNextBlock(1M, legacy: 1M + 0.0M), // as the wallet spells it
                Nonce = AccountStateTrei.GetNextNonce(_sender.Address), TransactionType = TransactionType.TX,
            };
            // More than the fee asked, in a spelling the raw route reads back as it was signed (it reads numbers as doubles).
            tx.Fee = Math.Max(0.0001M, FeeCalcService.CalculateTXFee(tx));
            tx.Build();
            var key = new PrivateKey("secp256k1", BigInteger.Parse(_sender.GetKey, NumberStyles.AllowHexSpecifier));
            tx.Signature = SignatureService.CreateSignature(tx.Hash, key, _sender.PublicKey);
            return tx;
        }

        /// <summary>The body of a raw submission as the API reads it.</summary>
        private static object RawBody(Transaction tx) => System.Text.Json.JsonSerializer.Deserialize<object>(JsonConvert.SerializeObject(tx),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        [Fact]
        public async Task APeerTakesTheSend_TheEndpointSaysItWasBroadcast()
        {
            await ConnectPeer();

            var answer = await Send();

            Assert.Equal("Success", (string?)answer["Result"]);
            var hash = (string)answer["Hash"]!;
            Assert.Equal(new[] { hash }, PeerHub.Got.Select(t => t.Hash).ToArray());
            Assert.True(Pooled(hash));
        }

        /// <summary>
        /// The only peer refuses the send: it stays in this node's mempool and wallet (a peer may refuse and still keep it),
        /// and the answer is the route's accepted one, marked with the peers' answers and not to send it again.
        /// </summary>
        [Fact]
        public async Task TheOnlyPeerRefusesTheSend_ItIsAccepted_AndWaitsHere_MarkedWithTheRefusal()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var answer = await SendThroughTheApi();

            Assert.Equal("Success", (string?)answer["Result"]);
            var hash = (string)answer["Hash"]!;
            Assert.Equal(hash, PeerHub.Got.Single().Hash);
            Assert.False((bool)answer["Relayed"]!);
            Assert.True((bool)answer["WaitsInMempool"]!);
            Assert.Equal(0, (int)answer["PeersAccepted"]!);
            Assert.Equal(1, (int)answer["PeersRefused"]!);
            Assert.Equal(0, (int)answer["PeersSilent"]!);
            var warning = (string)answer["Warning"]!;
            Assert.Contains("every peer that answered refused it", warning);
            Assert.Contains("it waits in this node's mempool until it expires", warning);
            Assert.EndsWith("do not send it again.", warning);
            Assert.True(Pooled(hash));
            Assert.Equal(TransactionStatus.Pending, TransactionData.GetAll().FindOne(x => x.Hash == hash).TransactionStatus);
        }

        [Fact]
        public async Task ThePeerDoesNotAnswerInTime_TheSendIsAccepted_AndWaitsHere_WithinTheLimit()
        {
            await ConnectPeer();
            PeerHub.Answer = null;
            P2PClient.RelayAnswerLimit = TimeSpan.FromSeconds(1);

            var watch = Stopwatch.StartNew();
            var answer = await Send();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"the endpoint waited {watch.Elapsed}");
            Assert.Equal("Success", (string?)answer["Result"]);
            Assert.True(Pooled((string)answer["Hash"]!));
        }

        [Fact]
        public async Task NoPeerIsConnected_TheSendIsAccepted_AndWaitsHere()
        {
            var answer = await Send();

            Assert.Equal("Success", (string?)answer["Result"]);
            Assert.True(Pooled((string)answer["Hash"]!));
        }

        [Fact]
        public async Task TheBrowserWalletSendEveryPeerRefused_IsAccepted_AsItWaitsHere()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var (success, message) = await WalletVfxService.SendVFX(_sender.Address, _recipient, 1M);

            Assert.True(success, message);
            Assert.True(Pooled(PeerHub.Got.Single().Hash));
        }

        [Fact]
        public async Task ARawTransactionEveryPeerRefuses_IsAccepted_AndStaysPooled()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var tx = SignedTransfer();

            var answer = JObject.Parse(await new TXV1Controller().SendRawTransaction(RawBody(tx)));

            Assert.Equal("Success", (string?)answer["Result"]);
            Assert.Equal(tx.Hash, (string?)answer["Hash"]);
            Assert.True(Pooled(tx.Hash));
        }

        [Fact]
        public async Task ARawTransactionAPeerTakes_IsReportedAsBroadcast()
        {
            await ConnectPeer();
            var tx = SignedTransfer();

            var answer = JObject.Parse(await new TXV1Controller().SendRawTransaction(RawBody(tx)));

            Assert.Equal("Success", (string?)answer["Result"]);
            Assert.Equal(tx.Hash, PeerHub.Got.Single().Hash);
        }

        [Fact]
        public async Task AnOwnTransactionSubmittedForAnEndpoint_EveryPeerRefused_IsAccepted_AsABackgroundOneIs()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var forEndpoint = SignedTransfer();

            Assert.Null(await TransactionData.SubmitOwnTransaction(forEndpoint, _sender.Address, forEndpoint.Fee + forEndpoint.Amount, waitForAPeer: true));
            Assert.True(Pooled(forEndpoint.Hash));

            TransactionData.GetPool().DeleteManySafe(x => x.Hash == forEndpoint.Hash);
            var background = SignedTransfer();
            Assert.Null(await TransactionData.SubmitOwnTransaction(background, _sender.Address, background.Fee + background.Amount));
            Assert.True(Pooled(background.Hash));
        }

        [Fact]
        public async Task ANameRequestEveryPeerRefuses_IsAccepted_AndStaysPooled()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var (tx, message) = await Adnr.CreateAdnrTx(_sender.Address, "walletsendanswer");

            Assert.True(tx != null, message);
            Assert.Equal("Success", message);
            Assert.True(Pooled(tx!.Hash));
        }

        [Fact]
        public async Task ANameRequestAPeerTakes_IsReportedAsSent()
        {
            await ConnectPeer();

            var (tx, message) = await Adnr.CreateAdnrTx(_sender.Address, "walletsendanswer");

            Assert.True(tx != null, message);
            Assert.Equal("Success", message);
            Assert.Equal(tx!.Hash, PeerHub.Got.Single().Hash);
        }

        /// <summary>
        /// A send this node's mempool refuses (here a sender past the most vBTC transfers it may have waiting) is not
        /// relayed to any peer, so no peer can have it, the wallet's send step says why, and it is neither recorded in the
        /// wallet nor charged.
        /// </summary>
        [Fact]
        public async Task ASendThisNodesMempoolRefuses_IsNotRelayed_AndSaysWhy()
        {
            await ConnectPeer();
            for (var i = 0; i < MempoolEvictionUtility.MaxPendingVbtcTransfersPerSender; i++)
                TransactionData.GetPool().InsertSafe(new Transaction { Hash = $"waiting{i}", FromAddress = _sender.Address, ToAddress = _recipient, TransactionType = TransactionType.VBTC_V2_TRANSFER, Timestamp = TimeUtil.GetTime(), Nonce = i });
            var tx = new Transaction { Timestamp = TimeUtil.GetTime(), FromAddress = _sender.Address, ToAddress = _recipient, Amount = 0M, Nonce = 99, TransactionType = TransactionType.VBTC_V2_TRANSFER };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();

            var balance = AccountData.GetSingleAccount(_sender.Address)!.Balance;

            var why = await WalletService.SendTransaction(tx, AccountData.GetSingleAccount(_sender.Address)!);

            Assert.StartsWith(TransactionData.NotPooledWords, why);
            Assert.Contains($"already has {MempoolEvictionUtility.MaxPendingVbtcTransfersPerSender} vBTC transfers waiting", why); // which limit kept it out
            Assert.False(Pooled(tx.Hash));
            Assert.Null(TransactionData.GetAll().FindOne(x => x.Hash == tx.Hash));
            Assert.Equal(balance, AccountData.GetSingleAccount(_sender.Address)!.Balance);
            await Task.Delay(200);
            Assert.Empty(PeerHub.Got);
        }

        /// <summary>
        /// The send is mined while the peers are asked, so they refuse it as already in a block: the answer is the accepted
        /// one, says it is no longer waiting here (check the chain before sending again), and the wallet row the block set
        /// to Success stays Success.
        /// </summary>
        [Fact]
        public async Task ASendMinedDuringTheWait_IsAccepted_AndItsSuccessRowIsKept()
        {
            var priorHear = TransactionData.HearPeers;
            TransactionData.HearPeers = async tx =>
            {
                TransactionData.GetPool().DeleteManySafe(x => x.Hash == tx.Hash);   // what block apply does
                await TransactionData.UpdateTxStatusAndHeight(tx, TransactionStatus.Success, 1001);
                return new P2PClient.RelayAnswers(0, 1, 0);
            };
            try
            {
                var answer = await SendThroughTheApi();

                Assert.Equal("Success", (string?)answer["Result"]);
                var hash = (string)answer["Hash"]!;
                Assert.Equal(TransactionStatus.Success, TransactionData.GetAll().FindOne(x => x.Hash == hash).TransactionStatus);
                Assert.False((bool)answer["WaitsInMempool"]!);
                Assert.Contains("check the chain before sending it again", (string)answer["Warning"]!);
            }
            finally { TransactionData.HearPeers = priorHear; }
        }

        /// <summary>
        /// A loaded peer that takes the send but answers after the limit: the endpoint answers it as accepted, marked not
        /// relayed and waiting here, so no second send is made. The peer has it, and the sender has one spend waiting.
        /// </summary>
        [Fact]
        public async Task ASlowPeerTakesTheSend_TheAnswerIsAccepted_AndNoSecondSpendIsMade()
        {
            await ConnectPeer();
            PeerHub.Answer = null;
            P2PClient.RelayAnswerLimit = TimeSpan.FromSeconds(1);

            var first = await SendThroughTheApi();

            Assert.Equal("Success", (string?)first["Result"]);
            Assert.False((bool)first["Relayed"]!);
            Assert.True((bool)first["WaitsInMempool"]!);
            Assert.Equal(1, (int)first["PeersSilent"]!);
            Assert.EndsWith("this node sends it to its peers again while it does: do not send it again.", (string)first["Warning"]!);
            PeerHub.Release.TrySetResult(); // the peer answers ATMP: it had it all along
            var hash = (string)first["Hash"]!;
            Assert.Contains(hash, PeerHub.Got.Select(t => t.Hash));
            Assert.Equal(new[] { hash }, TransactionData.GetPool().Find(x => x.FromAddress == _sender.Address).Select(x => x.Hash).ToArray());
        }

        /// <summary>Every peer refuses the send: nothing of it is taken back, so the one spend waits and nothing invites a second.</summary>
        [Fact]
        public async Task ASendEveryPeerRefused_IsNotTakenBack()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var answer = await Send();

            var hash = (string)answer["Hash"]!;
            Assert.Equal("Success", (string?)answer["Result"]);
            Assert.Equal(new[] { hash }, TransactionData.GetPool().Find(x => x.FromAddress == _sender.Address).Select(x => x.Hash).ToArray());
            Assert.Equal(TransactionStatus.Pending, TransactionData.GetAll().FindOne(x => x.Hash == hash).TransactionStatus);
            Assert.True(AccountData.GetSingleAccount(_sender.Address)!.Balance < 1000M); // still debited for the waiting send
        }

        /// <summary>
        /// An ordinary node pushes its send to the adjudicator hub's clients, which it does not count: an inbound ordinary
        /// peer is not counted as reached, and with no peer it connects to the answer says it was sent to nobody (accepted,
        /// it waits here). The push itself still goes out.
        /// </summary>
        [Fact]
        public async Task AnOrdinaryNodesInboundPeer_IsNotCountedAsReached()
        {
            var pushed = new ConcurrentQueue<string>();
            var proxy = new Mock<IClientProxy>();
            proxy.Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<System.Threading.CancellationToken>()))
                .Callback<string, object?[], System.Threading.CancellationToken>((m, a, _) => pushed.Enqueue($"{m}:{a[0]}"))
                .Returns(Task.CompletedTask);
            var clients = new Mock<IHubClients>();
            clients.Setup(x => x.All).Returns(proxy.Object);
            var hub = new Mock<IHubContext<P2PAdjServer>>();
            hub.Setup(x => x.Clients).Returns(clients.Object);
            ClientCallService.HubContext = hub.Object;
            Globals.P2PPeerDict["198.51.100.7"] = new Mock<HubCallerContext>().Object;
            try
            {
                var answer = await SendThroughTheApi();

                Assert.Equal("Success", (string?)answer["Result"]);
                Assert.Equal(0, (int)answer["PushedToInbound"]!);
                Assert.Contains("sent to nobody", (string)answer["Warning"]!);
                Assert.True(await Within(5, () => pushed.Contains("GetMessage:7777")));
            }
            finally { Globals.P2PPeerDict.TryRemove("198.51.100.7", out _); }
        }

        /// <summary>
        /// A validator's send goes to the validators it connects to by the validator hub's method over a real connection, and
        /// is pushed to the validators connected in to it, which the answer counts as pushed to (not as reached).
        /// </summary>
        [Fact]
        public async Task AValidatorsSend_AsksItsValidators_AndCountsItsInboundValidatorsAsPushedTo()
        {
            var priorHubContext = ValidatorNode.HubContext;
            var validatorPushes = new ConcurrentQueue<string>();
            var proxy = new Mock<IClientProxy>();
            proxy.Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<System.Threading.CancellationToken>()))
                .Callback<string, object?[], System.Threading.CancellationToken>((m, a, _) => validatorPushes.Enqueue(m))
                .Returns(Task.CompletedTask);
            var clients = new Mock<IHubClients>();
            clients.Setup(x => x.All).Returns(proxy.Object);
            var hub = new Mock<IHubContext<P2PValidatorServer>>();
            hub.Setup(x => x.Clients).Returns(clients.Object);
            ValidatorNode.HubContext = hub.Object;
            var connection = new HubConnectionBuilder().WithUrl($"http://127.0.0.1:{Globals.Port}/blockchain").Build();
            await connection.StartAsync();
            Globals.ValidatorNodes["198.51.100.10"] = new NodeInfo { Connection = connection, NodeIP = "198.51.100.10" };
            Globals.P2PValDict["198.51.100.11"] = new Mock<HubCallerContext>().Object;
            Globals.ValidatorAddress = "xValidatorOfThisNode";
            PeerHub.Answer = "TFVP";
            try
            {
                var tx = SignedTransfer();
                var answers = await P2PClient.SendTXMempoolAndHear(tx);

                Assert.Equal(tx.Hash, PeerHub.GotAsValidator.Single().Hash);
                Assert.Equal(new P2PClient.RelayAnswers(0, 1, 0, 1), answers);
                Assert.True(answers.EveryAnswerRefused);
                Assert.True(await Within(5, () => validatorPushes.Contains("GetValMessage")));
            }
            finally
            {
                Globals.ValidatorAddress = "";
                Globals.ValidatorNodes.TryRemove("198.51.100.10", out _);
                Globals.P2PValDict.TryRemove("198.51.100.11", out _);
                await NodeInfo.DisposeQuietly(connection);
                ValidatorNode.HubContext = priorHubContext;
            }
        }

        /// <summary>One peer takes the send at once and another holds it: the endpoint answers when the first takes it.</summary>
        [Fact]
        public async Task OnePeerTakesTheSend_TheEndpointAnswers_WithoutWaitingForASilentOne()
        {
            await ConnectPeer();
            var silentHost = new WebHostBuilder()
                .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
                .ConfigureServices(services => { services.AddRouting(); services.AddSignalR(); })
                .Configure(app => { app.UseRouting(); app.UseEndpoints(endpoints => endpoints.MapHub<SilentHub>("/blockchain")); })
                .Build();
            await silentHost.StartAsync();
            var silentPort = new Uri(silentHost.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            var silent = new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder().WithUrl($"http://127.0.0.1:{silentPort}/blockchain").Build();
            await silent.StartAsync();
            Globals.Nodes["198.51.100.8"] = new NodeInfo { Connection = silent, NodeIP = "198.51.100.8" };
            try
            {
                var watch = Stopwatch.StartNew();
                var answer = await Send();

                Assert.Equal("Success", (string?)answer["Result"]);
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"the endpoint waited {watch.Elapsed} for the silent peer");
            }
            finally
            {
                Globals.Nodes.TryRemove("198.51.100.8", out _);
                await NodeInfo.DisposeQuietly(silent);
                await silentHost.StopAsync();
                silentHost.Dispose();
            }
        }

        /// <summary>A peer that never answers a relayed transaction.</summary>
        public class SilentHub : Hub
        {
            public async Task<string> SendTxToMempool(Transaction tx)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), Context.ConnectionAborted); }
                catch (OperationCanceledException) { }
                return "ATMP";
            }
        }

        /// <summary>
        /// Runs an action as the wallet API does, inside the filter every wallet controller carries
        /// (ActionFilterController), and returns the answer it writes.
        /// </summary>
        internal static async Task<IActionResult> ThroughTheApiFilter(string controller, string action, Func<Task<IActionResult>> run)
        {
            var context = new ActionContext(new DefaultHttpContext(), new RouteData(), new ControllerActionDescriptor { ControllerName = controller, ActionName = action });
            var filter = new ActionFilterController();
            var executing = new ActionExecutingContext(context, new List<IFilterMetadata>(), new Dictionary<string, object?>(), controller: new object());
            filter.OnActionExecuting(executing);
            Assert.Null(executing.Result); // not refused by the filter's checks
            var executed = new ActionExecutedContext(context, new List<IFilterMetadata>(), controller: new object()) { Result = await run() };
            filter.OnActionExecuted(executed);
            return executed.Result!;
        }

        private async Task<JObject> SendThroughTheApi()
        {
            var answer = await ThroughTheApiFilter("TXV1", "SendTransaction", async () => new ObjectResult(await new TXV1Controller().SendTransaction(_sender.Address, _recipient, "1")));
            return JObject.Parse((string)((ObjectResult)answer).Value!);
        }

        [Fact]
        public async Task ASendEveryPeerRefusesAndOneIsSilent_IsAccepted_WithTheCounts()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var priorHear = TransactionData.HearPeers;
            TransactionData.HearPeers = async tx => (await P2PClient.SendTXMempoolAndHear(tx)) with { Unanswered = 1 }; // a second peer stayed silent
            try
            {
                var answer = await SendThroughTheApi();

                Assert.Equal("Success", (string?)answer["Result"]);
                Assert.False((bool)answer["Relayed"]!);
                Assert.True((bool)answer["WaitsInMempool"]!);
                Assert.Equal(1, (int)answer["PeersRefused"]!);
                Assert.Equal(1, (int)answer["PeersSilent"]!);
                Assert.Contains("every peer that answered refused it (1 answered TFVP, which a peer also answers when it is too busy to judge it; 1 did not answer)", (string)answer["Warning"]!);
                Assert.True(Pooled((string)answer["Hash"]!));
            }
            finally { TransactionData.HearPeers = priorHear; }
        }

        [Fact]
        public async Task ASendAPeerTakes_IsAnsweredAsBefore_WithoutTheFields()
        {
            await ConnectPeer();

            var answer = await SendThroughTheApi();

            Assert.Equal("Success", (string?)answer["Result"]);
            Assert.Null(answer["Relayed"]);
            Assert.Null(answer["WaitsInMempool"]);
            Assert.Null(answer["Warning"]);
        }

        [Fact]
        public async Task OnTheApiHost_ASendEveryPeerRefuses_IsAnsweredWithTheFields()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var (priorApi, priorToken) = (Startup.APIEnabled, Globals.APIToken);
            Startup.APIEnabled = true;
            Globals.APIToken = null;
            try
            {
                using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<Startup>());
                var text = await server.CreateClient().GetStringAsync($"/txapi/TXV1/SendTransaction/{_sender.Address}/{_recipient}/1");

                var answer = JObject.Parse(text);
                Assert.Equal("Success", (string?)answer["Result"]);
                Assert.False((bool)answer["Relayed"]!);
                Assert.True((bool)answer["WaitsInMempool"]!);
                Assert.Equal(PeerHub.Got.Single().Hash, (string?)answer["Hash"]);
            }
            finally { (Startup.APIEnabled, Globals.APIToken) = (priorApi, priorToken); }
        }

        [Fact]
        public async Task TheBrowserWalletsSendEveryPeerRefuses_IsAnsweredWithTheFieldsInItsOwnNames()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var result = await ThroughTheApiFilter("Wallet", "SendVFX", () => new WalletController().SendVFX(new SendRequest { From = _sender.Address, To = _recipient, Amount = "1" }));

            var answer = JObject.Parse(((System.Text.Json.Nodes.JsonObject)((ObjectResult)result).Value!).ToJsonString());
            Assert.True((bool)answer["success"]!);
            Assert.False((bool)answer["relayed"]!);
            Assert.True((bool)answer["waitsInMempool"]!);
            Assert.Contains("do not send it again", (string)answer["warning"]!);
            Assert.Equal(PeerHub.Got.Single().Hash, (string?)answer["hash"]);
        }

        [Fact]
        public async Task TheShieldedRoutesBroadcastStep_NoPeerTookYet_KeepsItsSuccessAnswer_WithTheFieldsAndAWarning()
        {
            await ConnectPeer();
            PeerHub.Answer = null;
            P2PClient.RelayAnswerLimit = TimeSpan.FromSeconds(1);
            var tx = SignedTransfer();

            // The broadcast step every shielded route ends with (PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync), driven with
            // a transparent transfer: building a shielded proof is outside these tests, and the step treats both alike.
            var result = await ThroughTheApiFilter("PrivacyV1", "PrivateTransfer", async () => new ObjectResult((await VerifiedXCore.Privacy.PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx)).json));

            var answer = JObject.Parse((string)((ObjectResult)result).Value!);
            Assert.True((bool)answer["Success"]!);
            Assert.Equal(tx.Hash, (string?)answer["Hash"]);
            Assert.False((bool)answer["Relayed"]!);
            Assert.True((bool)answer["WaitsInMempool"]!);
            Assert.Equal(1, (int)answer["PeersSilent"]!);
            Assert.Contains("do not send it again", (string)answer["Warning"]!);
            Assert.True(Pooled(tx.Hash));
        }

        /// <summary>Every peer refuses a shielded send: its success answer is kept (so its route does not roll the spend back) and it stays pooled.</summary>
        [Fact]
        public async Task TheShieldedRoutesBroadcastStep_EveryPeerRefuses_KeepsItsSuccessAnswer_AndStaysPooled()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var tx = SignedTransfer();

            var (ok, json) = await VerifiedXCore.Privacy.PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx);

            Assert.True(ok, json);
            Assert.True(Pooled(tx.Hash));
        }

        [Fact]
        public async Task TheShieldedRoutesBroadcastStep_APeerTakes_IsAnsweredAsBefore()
        {
            await ConnectPeer();
            var tx = SignedTransfer();

            var result = await ThroughTheApiFilter("PrivacyV1", "PrivateTransfer", async () => new ObjectResult((await VerifiedXCore.Privacy.PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx)).json));

            var answer = JObject.Parse((string)((ObjectResult)result).Value!);
            Assert.True((bool)answer["Success"]!);
            Assert.Null(answer["Relayed"]);
            Assert.Null(answer["Warning"]);
            Assert.Equal(tx.Hash, PeerHub.Got.Single().Hash);
        }

        [Fact]
        public void APlainNotSentMessage_BecomesAFailAnswerWithTheFields_AndOtherTextIsFollowedByTheWarning()
        {
            var hash = new string('a', 64);
            var notRelayed = new List<TransactionData.NotRelayedNote> { new(hash, false, new P2PClient.RelayAnswers(0, 0, 0)) };

            var marked = JObject.Parse(NotRelayedAnswer.MarkText($"Transaction {hash} was not sent: no peer is connected, so it was sent to nobody, and this node's mempool did not take it either.", notRelayed));

            Assert.False((bool)marked["Success"]!);
            Assert.False((bool)marked["Relayed"]!);
            Assert.False((bool)marked["WaitsInMempool"]!);
            Assert.Equal(hash, (string?)marked["Hash"]);
            Assert.Null(marked["Warning"]);
            Assert.Equal($"Smart contract {hash} has been published. {NotRelayedAnswer.Warning(notRelayed[0])}", NotRelayedAnswer.MarkText($"Smart contract {hash} has been published", notRelayed));
            Assert.Equal(NotRelayedAnswer.Warning(notRelayed[0]), NotRelayedAnswer.MarkText(hash, notRelayed)); // a bare hash: the warning names it
            Assert.Equal($"[\"{hash}\"]", NotRelayedAnswer.MarkText($"[\"{hash}\"]", notRelayed)); // a list: the headers say it
            // A route that answers a failure with no transaction of its own: the one that was made is named all the same.
            Assert.Equal(hash, (string?)JObject.Parse(NotRelayedAnswer.MarkText("{\"Success\":false,\"Message\":\"refused\",\"Hash\":null}", notRelayed))["Hash"]);
            Assert.Equal(hash, (string?)JObject.Parse(NotRelayedAnswer.MarkText("{\"success\":false,\"message\":\"refused\",\"hash\":null}", notRelayed))["hash"]);
            // A JSON answer of the request that sent it is marked though it names no hash (the request's own note).
            var unnamed = JObject.Parse(NotRelayedAnswer.MarkText("{\"Success\":true}", notRelayed));
            Assert.Equal(hash, (string?)unnamed["Hash"]);
            Assert.False((bool)unnamed["Relayed"]!);
        }

        [Fact]
        public async Task AnAnswerOfARequestThatSentNothing_IsLeftAsItIs_ThoughItNamesAnotherSendNoPeerTook()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var earlier = SignedTransfer();
            Assert.NotNull(await TransactionData.RelayOwn(earlier, pooled: false));
            await Task.Delay(20);

            var result = await ThroughTheApiFilter("TXV1", "GetTxByHash", () => Task.FromResult<IActionResult>(new ObjectResult(JsonConvert.SerializeObject(new { Hash = earlier.Hash }))));

            Assert.Equal(JsonConvert.SerializeObject(new { Hash = earlier.Hash }), (string)((ObjectResult)result).Value!);
        }

        /// <summary>
        /// A request that overlaps another's send and answers with that send's hash (a history read, say) is left as it is:
        /// only the request that sent it is marked.
        /// </summary>
        [Fact]
        public async Task ARequestOverlappingAnothersSend_IsNotMarkedWithIt()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var sendDone = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reading = ThroughTheApiFilter("TXV1", "GetAllLocalTX", async () =>
                new ObjectResult(JsonConvert.SerializeObject(new { Hash = await sendDone.Task })));

            var sent = await SendThroughTheApi();
            sendDone.SetResult((string)sent["Hash"]!);
            var read = (string)((ObjectResult)await reading).Value!;

            Assert.False((bool)sent["Relayed"]!);
            Assert.Equal(JsonConvert.SerializeObject(new { Hash = (string)sent["Hash"]! }), read);
        }

        /// <summary>An answer that names another transaction than the request's not-relayed one is not marked with it.</summary>
        [Fact]
        public void AnAnswerNamingAnotherTransaction_IsNotMarkedWithTheRequestsNote()
        {
            var notRelayed = new List<TransactionData.NotRelayedNote> { new(new string('a', 64), true, new P2PClient.RelayAnswers(0, 1, 0)) };
            var aboutAnother = JsonConvert.SerializeObject(new { Result = "Success", Hash = new string('b', 64) });

            Assert.Equal(aboutAnother, NotRelayedAnswer.MarkText(aboutAnother, notRelayed));
        }

        /// <summary>Every send handler of the bundled browser wallet shows the not-relayed warning, and keeps its button off.</summary>
        [Fact]
        public void TheBundledBrowserWallet_ShowsTheWarning_ForASendNoPeerTook()
        {
            var page = BrowserUIService.GetHtml();

            Assert.Contains("function relayNote(d)", page);
            foreach (var message in new[] { "br-msg", "s-msg", "wd-msg", "vbtc-tx-msg", "sh-msg", "ush-msg", "ptx-msg", "shvbtc-msg", "ushvbtc-msg", "ptxvbtc-msg" })
                Assert.Contains($"if(d.relayed===false){{showMsg('{message}',relayNote(d),'err');btn.disabled=true;", page);
            Assert.Contains("if(d.relayed===false){showMsg('wdc-msg',msg+' | '+relayNote(d),'err');btn.disabled=true;", page);
            Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(page, @"alert\(d\.success&&d\.relayed===false\?relayNote\(d\)").Count);
        }

        private const string ReservePassword = "reserve pw 1234";

        private async Task<string> NewFundedReserve()
        {
            var info = ReserveAccount.CreateNewReserveAccount(ReservePassword);
            Assert.True(await Within(10, () => ReserveAccount.GetReserveAccountSingle(info.Address) != null), "the reserve account was not saved");
            var reserve = ReserveAccount.GetReserveAccountSingle(info.Address)!;
            reserve.AvailableBalance = 1000M;
            await ReserveAccount.SaveReserveAccount(reserve);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = info.Address, Balance = 1000M, Nonce = 0, RecoveryAccount = info.RecoveryAddress });
            return info.Address;
        }

        private async Task<JObject> SendFromReserve(string reserve) => JObject.Parse(await new RSV1Controller().SendReserveTransaction(
            JsonConvert.SerializeObject(new ReserveAccount.SendTransactionPayload { FromAddress = reserve, ToAddress = _recipient, Amount = 1M, DecryptPassword = ReservePassword })));

        [Fact]
        public async Task AReserveSendEveryPeerRefuses_IsAccepted_AndStaysPooled()
        {
            var reserve = await NewFundedReserve();
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var answer = await SendFromReserve(reserve);

            Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
            Assert.True(Pooled(PeerHub.Got.Single().Hash));
        }

        [Fact]
        public async Task AReserveSendAPeerTakes_TheEndpointSaysItWasSent()
        {
            var reserve = await NewFundedReserve();
            await ConnectPeer();

            var answer = await SendFromReserve(reserve);

            Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
            Assert.Equal($"Success! TX ID: {PeerHub.Got.Single().Hash}", (string)answer["Message"]!);
        }
    }
}
