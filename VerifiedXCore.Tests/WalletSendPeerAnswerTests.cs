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
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A wallet endpoint that sends a transaction says it was sent only when a peer took it. When every peer refuses it, does
    /// not answer in time, or none is connected, the endpoint says it was not sent, and that it waits in this node's mempool.
    /// The wallet connects to a local hub over a real connection (P2PClient.ManualConnectToPeers), which answers as a peer does.
    /// </summary>
    [Collection("DbContextSequential")]
    public class WalletSendPeerAnswerTests : IAsyncLifetime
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

        [Fact]
        public async Task TheOnlyPeerRefusesTheSend_TheEndpointSaysItWasNotSent_AndThatItWaitsHere()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var answer = await Send();

            Assert.Equal("Fail", (string?)answer["Result"]);
            var hash = (string)answer["Hash"]!;
            Assert.Equal(hash, PeerHub.Got.Single().Hash);
            var message = (string)answer["Message"]!;
            Assert.StartsWith($"Transaction {hash} was not sent", message);
            Assert.Contains("1 refused it", message);
            Assert.EndsWith("It waits in this node's mempool only.", message);
            Assert.True(Pooled(hash));
        }

        [Fact]
        public async Task ThePeerDoesNotAnswerInTime_TheEndpointSaysSo_WithinTheLimit()
        {
            await ConnectPeer();
            PeerHub.Answer = null;
            P2PClient.RelayAnswerLimit = TimeSpan.FromSeconds(1);

            var watch = Stopwatch.StartNew();
            var answer = await Send();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"the endpoint waited {watch.Elapsed}");
            Assert.Equal("Fail", (string?)answer["Result"]);
            Assert.Contains("1 did not answer", (string)answer["Message"]!);
        }

        [Fact]
        public async Task NoPeerIsConnected_TheEndpointSaysTheSendWentNowhere()
        {
            var answer = await Send();

            Assert.Equal("Fail", (string?)answer["Result"]);
            Assert.Contains("no peer is connected", (string)answer["Message"]!);
            Assert.True(Pooled((string)answer["Hash"]!));
        }

        [Fact]
        public async Task TheBrowserWalletSend_IsNotReportedAsSent_WhenEveryPeerRefusedIt()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var (success, message) = await WalletVfxService.SendVFX(_sender.Address, _recipient, 1M);

            Assert.False(success, message);
            Assert.Contains("was not sent", message);
        }

        [Fact]
        public async Task ARawTransactionEveryPeerRefuses_IsNotReportedAsBroadcast()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var tx = SignedTransfer();

            var answer = JObject.Parse(await new TXV1Controller().SendRawTransaction(RawBody(tx)));

            Assert.Equal("Fail", (string?)answer["Result"]);
            Assert.Equal(tx.Hash, (string?)answer["Hash"]);
            Assert.Contains("1 refused it", (string)answer["Message"]!);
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
        public async Task AnOwnTransactionSubmittedForAnEndpoint_SaysNoPeerTookIt_AndABackgroundOneIsUnchanged()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var forEndpoint = SignedTransfer();

            var why = await TransactionData.SubmitOwnTransaction(forEndpoint, _sender.Address, forEndpoint.Fee + forEndpoint.Amount, waitForAPeer: true);

            Assert.Equal(TransactionData.NotSentMessage(forEndpoint, "none of the 1 peers asked took it (1 refused it, 0 did not answer within 5 seconds). It waits in this node's mempool only"), why);
            Assert.True(Pooled(forEndpoint.Hash));

            TransactionData.GetPool().DeleteManySafe(x => x.Hash == forEndpoint.Hash);
            var background = SignedTransfer();
            Assert.Null(await TransactionData.SubmitOwnTransaction(background, _sender.Address, background.Fee + background.Amount));
            Assert.True(Pooled(background.Hash));
        }

        [Fact]
        public async Task ANameRequestEveryPeerRefuses_IsNotReportedAsSent()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var (tx, message) = await Adnr.CreateAdnrTx(_sender.Address, "walletsendanswer");

            Assert.Null(tx);
            Assert.StartsWith($"Transaction {PeerHub.Got.Single().Hash} was not sent", message);
            Assert.True(Pooled(PeerHub.Got.Single().Hash));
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

        [Fact]
        public async Task ASendThisNodesMempoolDidNotTakeEither_IsNotSaidToWaitHere()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var why = await TransactionData.RelayOwn(SignedTransfer(), pooled: false);

            Assert.EndsWith("1 refused it, 0 did not answer within 5 seconds), and this node's mempool did not take it either", why);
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
        public async Task AReserveSendEveryPeerRefuses_TheEndpointSaysItWasNotSent()
        {
            var reserve = await NewFundedReserve();
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var answer = await SendFromReserve(reserve);

            Assert.False((bool)answer["Success"]!, (string?)answer["Message"]);
            Assert.StartsWith($"Transaction {PeerHub.Got.Single().Hash} was not sent", (string)answer["Message"]!);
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
