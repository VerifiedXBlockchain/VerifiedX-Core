using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The wallet's Recover endpoint (RSV1Controller.RecoverReserveAccountTx) says it sent a reserve's Recover() only when a
    /// peer took it, and otherwise says why not: the peers refused it, did not answer, or none is connected. The wallet
    /// connects to a local hub over a real connection (P2PClient.ManualConnectToPeers), which answers as a peer does.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ReserveRecoverWalletAnswerTests : IAsyncLifetime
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

        private const string Password = "reserve pw 1234";
        private const long Gate = 1000;
        private readonly int _priorPort = Globals.Port;
        private readonly KeyValuePair<string, NodeInfo>[] _priorNodes = Globals.Nodes.ToArray();
        private readonly IHubContext<P2PAdjServer> _priorHub = ClientCallService.HubContext;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorGate = Globals.ReserveRecoverRulesHeight;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly TimeSpan _priorLimit = P2PClient.RelayAnswerLimit;
        private IWebHost _host = null!;
        private string _tempRoot = "";
        private string _address = "", _restoreCode = "";
        private (VerifiedXCore.EllipticCurve.PrivateKey Key, string Pub) _vault;

        public async Task InitializeAsync()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"recover_wallet_answer_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ReserveRecoverRulesHeight = Gate;
            Globals.LastBlock = new Block { Height = Gate + 1 };
            Globals.ValidatorAddress = "";
            MempoolEvictionUtility.InvalidateAdmissionStats();

            PeerHub.Answer = "ATMP";
            PeerHub.Got.Clear();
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

            var info = ReserveAccount.CreateNewReserveAccount(Password);
            ReserveAccount? account = null;
            for (var i = 0; i < 200 && account == null; i++)
            {
                account = ReserveAccount.GetReserveAccountSingle(info.Address);
                if (account == null) await Task.Delay(20);
            }
            Assert.NotNull(account);
            _address = info.Address;
            _restoreCode = $"{info.PrivateKey}//{info.RecoveryPrivateKey}".ToBase64();
            _vault = (ReserveAccount.GetPrivateKey(info.PrivateKey)!, account!.PublicKey);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _address, Balance = 1000M, Nonce = 0, RecoveryAccount = info.RecoveryAddress });
        }

        public async Task DisposeAsync()
        {
            PeerHub.Release.TrySetResult();
            foreach (var node in Globals.Nodes.Values) await NodeInfo.DisposeQuietly(node.Connection);
            Globals.Nodes.Clear();
            foreach (var prior in _priorNodes) Globals.Nodes[prior.Key] = prior.Value;
            Globals.SkipPeers.Clear();
            Globals.Port = _priorPort;
            ClientCallService.HubContext = _priorHub;
            P2PClient.RelayAnswerLimit = _priorLimit;
            Globals.ValidatorAddress = _priorValidator;
            Globals.ReserveRecoverRulesHeight = _priorGate;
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

        private async Task<JObject> Endpoint() => JObject.Parse(await new RSV1Controller().RecoverReserveAccountTx(new() { RestoreCode = _restoreCode, Address = _address, Password = Password }));

        private Transaction ReserveSend()
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _address, ToAddress = "xRBXrecipient", Amount = 0.0001M, Nonce = 0,
                TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _vault.Key, _vault.Pub);
            return tx;
        }

        [Fact]
        public async Task APeerTakesTheRecover_TheEndpointSaysItWasSent_AndItTookTheWaitingSendsPlaceHere()
        {
            await ConnectPeer();
            var send = ReserveSend();
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(send, TransactionData.GetPool()));

            var answer = await Endpoint();

            Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
            var hash = (string)answer["Hash"]!;
            Assert.Equal(new[] { hash }, PeerHub.Got.Select(t => t.Hash).ToArray());
            Assert.Equal(new[] { hash }, TransactionData.GetPool().Find(x => x.FromAddress == _address).Select(x => x.Hash).ToArray());
        }

        /// <summary>It is sent, not done: the answer says so, and what stays on the reserve as things stand; its receipt is there from then on.</summary>
        [Fact]
        public async Task ARecoverThatWasSent_IsSaidToBeInNoBlockYet_WithWhatWouldStay()
        {
            await ConnectPeer();
            var priorHeights = (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight);
            (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight) = (Gate, Gate);
            try
            {
                var accounts = StateData.GetAccountStateTrei();
                var row = accounts.FindOne(x => x.Key == _address);
                row.TokenAccounts = new() { TokenAccount.CreateTokenAccount("token:1", "T", "T", 5M, 0, 0) };
                accounts.UpdateSafe(row);
                accounts.InsertSafe(new AccountStateTrei { Key = row.RecoveryAccount, TokenAccounts = Enumerable.Range(0, LedgerIntegrityRules.MaxTokenAccounts).Select(i => TokenAccount.CreateTokenAccount($"dust:{i}", "D", "D", 1M, 0, 0)).ToList() });

                var answer = await Endpoint();

                Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
                Assert.StartsWith($"The Recover() was sent and is not in a block yet. TX ID: {answer["Hash"]}. ", (string?)answer["Message"]);
                Assert.DoesNotContain("Success", (string?)answer["Message"]);
                var stays = Assert.Single(answer["ExpectedToStay"]!);
                Assert.Equal(("token:1", 5M, "Stayed", "RecoveryAddressFull"), ((string?)stays["Id"], (decimal)stays["Amount"]!, (string?)stays["Outcome"], (string?)stays["Reason"]));
                foreach (var by in new[] { (string)answer["Hash"]!, _address })
                    Assert.Equal("NotInBlock", (string?)JObject.Parse(await new RSV1Controller().GetRecoveryReceipt(by))["Status"]);
            }
            finally { (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight) = priorHeights; }
        }

        /// <summary>Where a token stops the whole recovery, the answer says so and what to do.</summary>
        [Fact]
        public async Task ARecoverThatATokenWillStop_IsSent_AndTheAnswerWarns()
        {
            await ConnectPeer();
            var priorHeights = (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight);
            (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight) = (Gate, Gate, long.MaxValue);
            try
            {
                var accounts = StateData.GetAccountStateTrei();
                var row = accounts.FindOne(x => x.Key == _address);
                row.TokenAccounts = new() { TokenAccount.CreateTokenAccount("big:1", "T", "T", 5M, 0, 0) };
                accounts.UpdateSafe(row);
                accounts.InsertSafe(new AccountStateTrei { Key = row.RecoveryAccount, TokenAccounts = new() { TokenAccount.CreateTokenAccount("big:1", "T", "T", decimal.MaxValue, 0, 0) } });
                var answer = await Endpoint();
                Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
                Assert.Contains("the rest stays on the reserve. Send some of that token on from the recovery address first.", (string?)answer["Message"]);
                Assert.Equal(new[] { "SumTooLarge", "Stopped" }, answer["ExpectedToStay"]!.Select(i => (string?)i["Reason"]).OrderBy(r => r == "Stopped"));
            }
            finally { (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight) = priorHeights; }
        }

        [Fact]
        public async Task TheOnlyPeerRefusesTheRecover_TheEndpointSaysSo()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";

            var answer = await Endpoint();

            Assert.Single(PeerHub.Got);
            Assert.False((bool)answer["Success"]!);
            Assert.Contains($"Recover() {PeerHub.Got.Single().Hash} was not sent", (string)answer["Message"]!);
            Assert.Contains("1 refused it", (string)answer["Message"]!);
        }

        [Fact]
        public async Task ThePeerDoesNotAnswerInTime_TheEndpointSaysSo()
        {
            await ConnectPeer();
            PeerHub.Answer = null;
            P2PClient.RelayAnswerLimit = TimeSpan.FromSeconds(1);

            var watch = Stopwatch.StartNew();
            var answer = await Endpoint();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"the endpoint waited {watch.Elapsed}");
            Assert.False((bool)answer["Success"]!);
            Assert.Contains("1 did not answer", (string)answer["Message"]!);
        }

        [Fact]
        public async Task ARecoverThisNodesMempoolDoesNotTake_IsNotSaidToWaitThere_AndNothingIsSentOrRecorded()
        {
            await ConnectPeer();
            var recover = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = 0,
                TransactionType = TransactionType.RESERVE, Data = "{\"Function\":\"Recover()\"}",
            };
            recover.Fee = FeeCalcService.CalculateTXFee(recover);
            recover.Build();
            recover.Signature = SignatureService.CreateSignature(recover.Hash, _vault.Key, _vault.Pub);
            Assert.True(TransactionData.GetPool().InsertSafe(recover) != null); // its row is taken: a second insert of it fails

            var why = await TransactionData.SubmitOwnRecover(recover);

            Assert.Equal("this node's mempool did not take it", why);
            Assert.Empty(PeerHub.Got);
            Assert.Null(TransactionData.GetAll().FindOne(x => x.Hash == recover.Hash));
        }

        [Fact]
        public async Task ARecoverNoPeerTook_IsSaidToWaitInThisNodesMempool_WhereItIs()
        {
            var answer = await Endpoint();

            var message = (string)answer["Message"]!;
            Assert.EndsWith("It waits in this node's mempool only.", message);
            Assert.Single(TransactionData.GetPool().Find(x => x.FromAddress == _address && x.TransactionType == TransactionType.RESERVE));
        }

        /// <summary>A second CallBack() of a payment, which every peer refuses while the first waits, is not kept, recorded or sent, and the wallet says so.</summary>
        [Fact]
        public async Task ASecondCallBackOfOnePayment_IsSaidNotToBeSent()
        {
            await ConnectPeer();
            var payment = new string('a', 64);
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = payment, FromAddress = _address, ToAddress = "RpayeeA111111111111111111111111111", Amount = 1M, TransactionType = TransactionType.TX,
                ReserveTransactionStatus = ReserveTransactionStatus.Pending, ConfirmTimestamp = TimeUtil.GetTime() + 100_000,
            });
            async Task<JObject> CallBack() => JObject.Parse(await new RSV1Controller().CallBackReserveAccountTx(new() { Hash = payment, Password = Password }));
            string[] Recorded() => TransactionData.GetAll().Find(x => x.FromAddress == _address).Select(x => x.Hash).ToArray();

            var first = await CallBack();
            Assert.True((bool)first["Success"]!, (string?)first["Message"]);
            var sent = new[] { (string)first["Hash"]! };
            await Task.Delay(1_100);                                            // a time of its own, and so another hash

            var second = await CallBack();
            Assert.False((bool)second["Success"]!, (string?)second["Message"]);
            Assert.Contains("already waiting to be mined", (string)second["Message"]!);
            Assert.True(await Within(10, () => PeerHub.Got.Count > 0));
            Assert.Equal(sent, PeerHub.Got.Select(t => t.Hash).ToArray());
            Assert.Equal(sent, TransactionData.GetPool().FindAll().Select(x => x.Hash).ToArray());
            Assert.Equal(sent, Recorded());
        }

        /// <summary>The wallet of a reserve with next to nothing left takes a payment back that brings enough with it, and says why it does not take back one that does not.</summary>
        [Theory]
        [InlineData("5", true)]
        [InlineData("0.0000001", false)]
        public async Task ACallBackOfAReserveWithLittleLeft_IsSent_WhenItBringsEnoughBack(string amount, bool sent)
        {
            await ConnectPeer();
            var row = StateData.GetSpecificAccountStateTrei(_address)!;
            row.Balance = 0.0100001M;
            StateData.GetAccountStateTrei().UpdateSafe(row);
            var payment = new string('c', 64);
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = payment, FromAddress = _address, ToAddress = "RpayeeA111111111111111111111111111", Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture),
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending, ConfirmTimestamp = TimeUtil.GetTime() + 100_000,
            });
            var answer = JObject.Parse(await new RSV1Controller().CallBackReserveAccountTx(new() { Hash = payment, Password = Password }));
            Assert.True(sent == (bool)answer["Success"]!, (string?)answer["Message"]);
            if (!sent) Assert.Contains("leaves its Reserve Account at least 0.01 VFX", (string)answer["Message"]!);
            Assert.Equal(sent ? 1 : 0, TransactionData.GetPool().Count(x => x.FromAddress == _address));
        }

        /// <summary>One whose payment gets another CallBack() into the mempool while it is made: the mempool refuses it, and it is not recorded or sent.</summary>
        [Fact]
        public async Task ACallBackTheMempoolRefuses_IsSaidNotToBeSent()
        {
            await ConnectPeer();
            var payment = new string('b', 64);
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = payment, FromAddress = _address, ToAddress = "RpayeeA111111111111111111111111111", Amount = 1M, TransactionType = TransactionType.TX,
                ReserveTransactionStatus = ReserveTransactionStatus.Pending, ConfirmTimestamp = TimeUtil.GetTime() + 100_000,
            });
            Task<string> made;
            lock (MempoolEvictionUtility.AdmitLock)
            {
                made = Task.Run(() => new RSV1Controller().CallBackReserveAccountTx(new() { Hash = payment, Password = Password }));
                Thread.Sleep(4_000);                                            // it is rated and checked by then, and waits for the lock
                TransactionData.GetPool().InsertSafe(new Transaction
                {
                    Hash = "another", FromAddress = _address, ToAddress = "Reserve_Base", Nonce = 0, TransactionType = TransactionType.RESERVE, TransactionRating = TransactionRating.A,
                    Timestamp = TimeUtil.GetTime(), Signature = "s", Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = payment }),
                });
            }
            var answer = JObject.Parse(await made);
            Assert.False((bool)answer["Success"]!, (string?)answer["Message"]);
            Assert.Contains("already waiting to be mined", (string)answer["Message"]!);
            Assert.Equal("another", Assert.Single(TransactionData.GetPool().FindAll()).Hash);
            Assert.Empty(TransactionData.GetAll().Find(x => x.FromAddress == _address));
            Assert.Empty(PeerHub.Got);
        }

        [Fact]
        public async Task NoPeerIsConnected_TheEndpointSaysTheRecoverWentNowhere()
        {
            var answer = await Endpoint();

            Assert.False((bool)answer["Success"]!);
            Assert.Contains("no peer is connected", (string)answer["Message"]!);
            Assert.Empty(PeerHub.Got);
        }
    }
}
