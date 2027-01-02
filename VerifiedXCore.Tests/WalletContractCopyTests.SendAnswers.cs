using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Engines;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The routes that send a contract wait for their send and answer what came of it. They answered "has been started" and sent afterwards,
    /// whatever became of it. The files go to a beacon on this machine, over a real connection.
    /// </summary>
    public partial class WalletContractCopyTests
    {
        /// <summary>A beacon that takes every upload once <see cref="LetUploadsIn"/> is done, and peers that answer <see cref="Peers"/>.</summary>
        private sealed class ABeaconAndPeers : IAsyncDisposable, IHttpClientFactory
        {
            private const string Here = "127.0.0.1";
            private readonly (int, Func<Transaction, Task<P2PClient.RelayAnswers>>, IHttpClientFactory, TimeSpan, string?) _prior =
                (Globals.Port, TransactionData.HearPeers, Globals.HttpClientFactory, SmartContractService.UploadPatience, Globals.BeaconReference.Reference);
            private readonly KeyValuePair<string, Beacons>[] _priorBeacons = Globals.Beacons.ToArray();
            private readonly IWebHost _host;
            private HubConnection _connection = null!;

            public readonly ConcurrentQueue<Transaction> Asked = new();
            public P2PClient.RelayAnswers Peers = new(0, 2, 0); // every peer refuses
            public Task LetUploadsIn = Task.CompletedTask;
            public int UploadStatus = 200;
            public int Uploads;

            public sealed class BeaconHub : Hub
            {
                public Task<bool> ReceiveUploadRequest(BeaconData.BeaconSendData _) => Task.FromResult(true);
            }

            private ABeaconAndPeers()
            {
                _host = new WebHostBuilder()
                    .UseKestrel(o => o.Listen(IPAddress.Loopback, 0))
                    .ConfigureServices(s => { s.AddRouting(); s.AddSignalR(); })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(e =>
                        {
                            e.MapHub<BeaconHub>("/beacon");
                            e.MapPost("/upload/{**uid}", async http =>
                            {
                                await http.Request.Body.CopyToAsync(Stream.Null);
                                System.Threading.Interlocked.Increment(ref Uploads);
                                await LetUploadsIn;
                                http.Response.StatusCode = UploadStatus;
                            });
                        });
                    }).Build();
            }

            public HttpClient CreateClient(string name) => new();

            public static async Task<ABeaconAndPeers> Start()
            {
                var made = new ABeaconAndPeers();
                await made._host.StartAsync();
                var port = new Uri(made._host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
                made._connection = new HubConnectionBuilder().WithUrl($"http://{Here}:{port}/beacon").Build();
                await made._connection.StartAsync();
                var beacon = new Beacons
                {
                    IPAddress = Here, Port = port, Name = "b", BeaconUID = "b",
                    BeaconLocator = JsonConvert.SerializeObject(new BeaconInfo.BeaconInfoJson { IPAddress = Here, Port = port, Name = "b", BeaconUID = "b" }).ToBase64(),
                };
                Globals.Port = port;
                Globals.HttpClientFactory = made;
                BeaconReference.SaveBeaconReference(new BeaconReference { Reference = "a-reference", CreateDate = DateTime.UtcNow });
                Globals.BeaconReference.Reference = "a-reference";
                Globals.Beacons[Here] = beacon;
                Globals.Beacon[Here] = new BeaconNodeInfo { Connection = made._connection, IPAddress = Here, Beacons = beacon };
                TransactionData.HearPeers = tx => { made.Asked.Enqueue(tx); return Task.FromResult(made.Peers); };
                return made;
            }

            public async ValueTask DisposeAsync()
            {
                Globals.Beacon.TryRemove(Here, out _);
                Globals.Beacons.Clear();
                foreach (var prior in _priorBeacons) Globals.Beacons[prior.Key] = prior.Value;
                (Globals.Port, TransactionData.HearPeers, Globals.HttpClientFactory, SmartContractService.UploadPatience, Globals.BeaconReference.Reference) = _prior;
                await _connection.DisposeAsync();
                await _host.StopAsync();
                _host.Dispose();
            }
        }

        private const int Places = 200; // more than any sender may have waiting

        /// <summary>A contract of an address here, in the wallet and on the chain, with its file on this node.</summary>
        private async Task<string> ContractOf(string owner)
        {
            var uid = NewUid();
            State(uid, Plain(uid), owner);
            await AccountData.RestoreSmartContractsForAddress(owner);
            WaitForBackgroundSaves();
            var copy = SmartContractMain.SmartContractData.GetSmartContract(uid)!;
            Assert.True(NFTAssetFileUtility.TryResolveAssetPath(copy.SmartContractAsset.Name, uid, false, out var file));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "the picture");
            return uid;
        }

        /// <summary>This node's own mempool takes no more of the address's transactions.</summary>
        private static void OwnMempoolIsFullOf(string address) => TransactionData.GetPool().InsertBulkSafe(Enumerable.Range(0, Places).Select(i => new Transaction
        {
            Hash = $"waiting{i}", FromAddress = address, ToAddress = "xSomeone", Nonce = 1_000 + i, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(),
        }));

        private static async Task<JObject> Marked(string controller, string action, Func<Task<string>> route) => JObject.Parse((string)((ObjectResult)
            await WalletSendPeerAnswerTests.ThroughTheApiFilter(controller, action, async () => new ObjectResult(await route()))).Value!);

        private static int QueuedUploads(string uid) => AssetQueue.GetAssetQueue()!.Count(x => x.SmartContractUID == uid && x.AssetTransferType == AssetQueue.TransferType.Upload && !x.IsComplete);

        private static Transaction[] Waiting(string owner) => TransactionData.GetPool().Find(x => x.FromAddress == owner).Where(x => !x.Hash.StartsWith("waiting")).ToArray();

        /// <summary>The fixed routes that send a contract: what each answers (Success or Result), driven as the API drives it.</summary>
        private static async Task<(JObject Answer, bool Ok)> Transferred(string route, string uid, string to)
        {
            var answer = route == "TransferNFT"
                ? await Marked("SCV1", route, () => new SCV1Controller().TransferNFT(uid, to))
                : await Marked("SCV1", route, () => new SCV1Controller().TransferSale(uid, to, 1M));
            return (answer, route == "TransferNFT" ? (string?)answer["Result"] == "Success" : (bool)answer["Success"]!);
        }

        [Theory]
        [InlineData("TransferNFT")]
        [InlineData("TransferSale")]
        public async Task ATransferRoute_AnswersWithWhatItSent_AndSaysWhenNoPeerTookIt(string route)
        {
            await using var net = await ABeaconAndPeers.Start();
            var owner = FundedAddressHere().Address;

            var (answer, ok) = await Transferred(route, await ContractOf(owner), AnotherAddress());

            Assert.True(ok, answer.ToString());
            var sent = Assert.Single(Waiting(owner));
            Assert.Equal(sent.Hash, (string?)answer["Hash"]);
            Assert.Equal(1, net.Uploads);
            Assert.Equal("Refused", (string?)answer["RelayStatus"]);
            Assert.Equal((string?)answer["Warning"], (string?)answer["Message"]);

            net.Peers = new P2PClient.RelayAnswers(1, 0, 0);
            var another = FundedAddressHere().Address;
            (answer, ok) = await Transferred(route, await ContractOf(another), AnotherAddress());
            Assert.True(ok, answer.ToString());
            Assert.Null(answer["Relayed"]);
            Assert.EndsWith("transaction has been sent.", (string)answer["Message"]!);
            Assert.Equal(Assert.Single(Waiting(another)).Hash, (string?)answer["Hash"]);
        }

        /// <summary>A transfer that was not sent is answered as failed, with why, and leaves no upload queued that would refuse the next one.</summary>
        [Theory]
        [InlineData("TransferNFT", true)]
        [InlineData("TransferNFT", false)]
        [InlineData("TransferSale", true)]
        [InlineData("TransferSale", false)]
        public async Task ATransferThatWasNotSent_IsAnsweredAsFailed_WithWhy_AndCanBeMadeAgain(string route, bool full)
        {
            await using var net = await ABeaconAndPeers.Start();
            var owner = FundedAddressHere().Address;
            var uid = await ContractOf(owner);
            if (full) OwnMempoolIsFullOf(owner);
            else
            {
                var funds = StateData.GetAccountStateTrei().FindOne(x => x.Key == owner);
                funds.Balance = 0M;
                StateData.GetAccountStateTrei().UpdateSafe(funds);
            }

            var (answer, ok) = await Transferred(route, uid, AnotherAddress());

            Assert.False(ok, answer.ToString());
            Assert.Contains(full ? "waiting to be mined" : "has 0", (string)answer["Message"]!);
            Assert.Empty(Waiting(owner));
            Assert.Empty(net.Asked); // no peer was given it
            Assert.Equal(0, QueuedUploads(uid));
            // The one that was made is named: refused by the mempool, or as the wallet lists it when it was kept as failed (a sale's is not kept).
            var kept = TransactionData.GetAll().FindAll().SingleOrDefault(x => x.FromAddress == owner && x.TransactionStatus == TransactionStatus.Failed);
            Assert.Equal(!full && route == "TransferNFT", kept != null);
            if (kept != null) Assert.Equal(kept.Hash, (string?)answer["Hash"]);
            if (!full && kept == null) Assert.Null(answer["RelayStatus"]);
            else Assert.Equal((false, "NotSent", 64), ((bool)answer["WaitsInMempool"]!, (string)answer["RelayStatus"]!, ((string)answer["Hash"]!).Length));
        }

        /// <summary>
        /// Files that take longer than the route waits: it says the transfer is not sent yet, and names no transaction. The transfer goes on, and
        /// is sent once they are up.
        /// </summary>
        [Fact]
        public async Task ATransferWhoseFilesTakeLong_IsAnsweredAsStillUploading_AndSentAfterwards()
        {
            await using var net = await ABeaconAndPeers.Start();
            var uploaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            net.LetUploadsIn = uploaded.Task;
            SmartContractService.UploadPatience = TimeSpan.FromMilliseconds(500);
            var owner = FundedAddressHere().Address;

            var (answer, ok) = await Transferred("TransferNFT", await ContractOf(owner), AnotherAddress());

            Assert.True(ok);
            Assert.Equal(SmartContractService.StillUploadingWords, (string?)answer["Message"]);
            Assert.Equal((false, "Uploading"), ((bool)answer["Relayed"]!, (string)answer["RelayStatus"]!));
            Assert.Null(answer["Hash"]);
            Assert.Empty(Waiting(owner));

            uploaded.SetResult();
            Assert.True(await Eventually(() => net.Asked.Any(t => t.FromAddress == owner)), "the transfer was not sent once its files were up");
            Assert.Single(Waiting(owner));
        }

        /// <summary>The same of a reserve account's transfer, which answers through a method of its own.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AReserveAccountsTransfer_AnswersWithWhatItSent_OrWhyNot(bool funded)
        {
            await using var net = await ABeaconAndPeers.Start();
            const string password = "reserve pw 1234";
            var reserve = ReserveAccount.CreateNewReserveAccount(password);
            Assert.True(await Eventually(() => ReserveAccount.GetReserveAccountSingle(reserve.Address) != null));
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve.Address, Balance = funded ? 1_000M : 0M, Nonce = 0, RecoveryAccount = reserve.RecoveryAddress });
            var uid = await ContractOf(reserve.Address);

            var answer = await Marked("RSV1", "ReserveTransferNFT", () => new RSV1Controller().ReserveTransferNFT(JsonConvert.SerializeObject(new ReserveAccount.SendNFTTransferPayload
            {
                FromAddress = reserve.Address, ToAddress = AnotherAddress(), SmartContractUID = uid, DecryptPassword = password, UnlockDelayHours = 24, BackupURL = "",
            })));

            Assert.True(funded == (bool)answer["Success"]!, answer.ToString());
            if (funded)
            {
                Assert.Equal(Assert.Single(Waiting(reserve.Address)).Hash, (string?)answer["Hash"]);
                Assert.Equal("Refused", (string?)answer["RelayStatus"]);
                Assert.Equal((string?)answer["Warning"], (string?)answer["Message"]);
            }
            else
            {
                Assert.Contains("was not sent", (string)answer["Message"]!);
                Assert.Equal((Assert.Single(TransactionData.GetAll().FindAll(), x => x.FromAddress == reserve.Address).Hash, "NotSent"), ((string?)answer["Hash"], (string?)answer["RelayStatus"]));
                Assert.Empty(Waiting(reserve.Address));
                Assert.Equal(0, QueuedUploads(uid));
            }
        }

        /// <summary>A vault's transfer by its owner, with its files and without (default assets only).</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AVaultsTransfer_AnswersWithWhatItSent(bool defaultAssets)
        {
            var prior = Globals.VBTCDefaultAssetOnly;
            await using var net = await ABeaconAndPeers.Start();
            try
            {
                Globals.VBTCDefaultAssetOnly = defaultAssets;
                var owner = FundedAddressHere().Address;
                var uid = NewUid();
                State(uid, VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture"), owner);
                await AccountData.RestoreSmartContractsForAddress(owner);
                WaitForBackgroundSaves();
                var copy = SmartContractMain.SmartContractData.GetSmartContract(uid)!;
                Assert.True(NFTAssetFileUtility.TryResolveAssetPath(copy.SmartContractAsset.Name, uid, false, out var file));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "the picture");

                var answer = await Marked("VBTC", "TransferOwnership", () => VBTCService.TransferOwnership(uid, AnotherAddress()));

                Assert.True((bool)answer["Success"]!, answer.ToString());
                Assert.Equal(Assert.Single(Waiting(owner)).Hash, (string?)answer["Hash"]);
                Assert.Equal("Refused", (string?)answer["RelayStatus"]);
                Assert.Equal((string?)answer["Warning"], (string?)answer["Message"]);
                Assert.Equal(defaultAssets ? 0 : 1, net.Uploads);
            }
            finally { Globals.VBTCDefaultAssetOnly = prior; }
        }

        /// <summary>A mint is answered in plain text: the text itself says that no peer took it. One a peer took is answered word for word as before (the desktop wallet compares it).</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AMintsPlainAnswer_SaysWhenNoPeerTookIt(bool taken)
        {
            await using var net = await ABeaconAndPeers.Start();
            if (taken) net.Peers = new P2PClient.RelayAnswers(1, 0, 0);
            var minter = FundedAddressHere().Address;
            var uid = NewUid();
            var written = new SmartContractMain
            {
                SmartContractUID = uid, Name = "Fixture", Description = "fixture", MinterAddress = minter, MinterName = "fixture", IsPublic = true, SCVersion = Globals.SCVersion,
                IsMinter = true, IsPublished = false, SmartContractAsset = new SmartContractAsset { Name = "fixture_asset", Location = "default", AssetAuthorName = "fixture", FileSize = 0 },
            };
            SmartContractMain.SmartContractData.SaveSmartContract(written, null);

            var result = await WalletSendPeerAnswerTests.ThroughTheApiFilter("SCV1", "MintSmartContract", async () => new ObjectResult(await new SCV1Controller().MintSmartContract(uid)));

            var text = (string)((ObjectResult)result).Value!;
            var sent = Assert.Single(Waiting(minter));
            Assert.Equal(taken ? "Smart contract has been published to mempool" : NotRelayedAnswer.Warning(TransactionData.NotRelayedNoteFor(sent.Hash)!), text);
        }

        // ── A shop's sale ───────────────────────────────────────────────────────────────────────────────────────

        private async Task<(Listing Listing, Bid Bid, string Owner)> ASoldListing()
        {
            var owner = FundedAddressHere().Address;
            var listing = new Listing
            {
                SmartContractUID = await ContractOf(owner), AddressOwner = owner, PurchaseKey = Guid.NewGuid().ToString("N"), IsAuctionStarted = true, IsAuctionEnded = true,
                WinningAddress = AnotherAddress(), FinalPrice = 1M, StartDate = DateTime.UtcNow.AddDays(-2), EndDate = DateTime.UtcNow.AddDays(-1), CollectionId = 1,
            };
            Listing.GetListingDb()!.InsertSafe(listing);
            return (listing, new Bid { Id = Guid.NewGuid(), BidAddress = listing.WinningAddress, BidAmount = 1M, BidSignature = "manual", ListingId = listing.Id, CollectionId = 1 }, owner);
        }

        private static Listing Stored(Listing listing) => Listing.GetSingleListing(listing.Id)!;
        private static Task<Transaction?> Sell(Listing l, Bid bid) => SmartContractService.StartSaleSmartContractTX(l.SmartContractUID, l.WinningAddress!, 1M, Stored(l), bid);
        private static async Task<JObject> Retry(Listing l) => JObject.Parse(await new DSTV1Controller().RetrySale(l.Id));

        /// <summary>
        /// A sale is stored as complete only when a peer took its transaction. One no peer took is kept as sent: no second one is made beside it,
        /// by the shop or by a retry, and it is complete once mined, or free to be tried again once it has left the mempool unmined.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AShopSaleNoPeerTook_IsNotComplete_UntilItIsMined_AndCanBeRetriedOnceItIsGone(bool mined)
        {
            var priorRule = Globals.SaleStartBidRulesHeight;
            Globals.SaleStartBidRulesHeight = long.MaxValue; // a sale made by hand, without a bid to sign
            await using var net = await ABeaconAndPeers.Start();
            try
            {
                var (listing, bid, owner) = await ASoldListing();

                var tx = await Sell(listing, bid);

                Assert.NotNull(tx);
                var stored = Stored(listing);
                Assert.Equal((true, false, tx!.Hash, false), (stored.IsSaleTXSent, stored.IsSaleComplete, stored.SaleTXHash, stored.SaleHasFailed));
                AuctionEngine.ProcessSales();
                Assert.Single(Waiting(owner));
                var waits = await Retry(listing);
                Assert.False((bool)waits["Success"]!);
                Assert.Equal(tx.Hash, (string?)waits["Hash"]);
                Assert.True(Stored(listing).IsSaleTXSent);

                TransactionData.GetPool().DeleteManySafe(x => x.Hash == tx.Hash);
                if (mined)
                {
                    var state = SmartContractStateTrei.GetSmartContractState(listing.SmartContractUID)!;
                    (state.NextOwner, state.IsLocked) = (listing.WinningAddress, true); // as a block that carries it leaves it
                    SmartContractStateTrei.GetSCST().UpdateSafe(state);
                }
                AuctionEngine.SettleWaitingSales();

                stored = Stored(listing);
                Assert.Equal((mined, !mined, mined), (stored.IsSaleComplete, stored.SaleHasFailed, stored.IsSaleTXSent));
                Assert.Equal(!mined, (bool)(await Retry(listing))["Success"]!);
                Assert.Equal((mined, false), (Stored(listing).IsSaleComplete, Stored(listing).SaleHasFailed));
            }
            finally { Globals.SaleStartBidRulesHeight = priorRule; }
        }

        [Theory]
        [InlineData("taken")]
        [InlineData("own mempool")]
        [InlineData("upload")]
        public async Task AShopSale_IsStoredAsWhatCameOfIt(string what)
        {
            var priorRule = Globals.SaleStartBidRulesHeight;
            Globals.SaleStartBidRulesHeight = long.MaxValue;
            await using var net = await ABeaconAndPeers.Start();
            try
            {
                var (listing, bid, owner) = await ASoldListing();
                if (what == "taken") net.Peers = new P2PClient.RelayAnswers(1, 0, 0);
                if (what == "own mempool") OwnMempoolIsFullOf(owner);
                if (what == "upload") net.UploadStatus = 403;

                var tx = await Sell(listing, bid);

                Assert.Equal(what == "taken", tx != null);
                var stored = Stored(listing);
                Assert.Equal((tx != null, tx != null, tx?.Hash), (stored.IsSaleTXSent, stored.IsSaleComplete, stored.SaleTXHash));
                Assert.Equal(0, QueuedUploads(listing.SmartContractUID)); // nothing left to refuse the next attempt
                if (what == "taken") return;

                // Once what was in the way is gone, the same sale goes through.
                TransactionData.GetPool().DeleteAllSafe();
                (net.UploadStatus, net.Peers) = (200, new P2PClient.RelayAnswers(1, 0, 0));
                Assert.NotNull(await Sell(listing, bid));
                Assert.True(Stored(listing).IsSaleComplete);
            }
            finally { Globals.SaleStartBidRulesHeight = priorRule; }
        }

        // ── A withdrawal's completion ───────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The Bitcoin of a withdrawal is out and its completion is recorded on the chain. Refused by this node's own mempool it was still
        /// answered as completed, with the hash of a transaction nobody had, and the withdrawal stayed open. It is answered as not recorded, and
        /// completing it again records it.
        /// </summary>
        [Fact]
        public async Task AWithdrawalWhoseCompletionTheOwnMempoolRefuses_IsNotAnsweredAsCompleted()
        {
            await using var net = await ABeaconAndPeers.Start();
            var owner = FundedAddressHere().Address;
            var uid = NewUid();
            State(uid, VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture"), owner);
            var (request, bitcoin) = (new string('c', 64), new string('d', 64));
            var row = new VBTCWithdrawalRequest
            {
                RequestorAddress = owner, OriginalRequestTime = TimeUtil.GetTime(), OriginalUniqueId = "u1", Timestamp = TimeUtil.GetTime(), SmartContractUID = uid,
                Amount = 0.01M, BTCDestination = "tb1qdestination", FeeRate = 10, TransactionHash = request, Status = VBTCWithdrawalStatus.Requested,
            };
            Assert.True(VBTCWithdrawalRequest.Save(row));
            OwnMempoolIsFullOf(owner);
            async Task<(bool Success, string VfxTxHash, string BtcTxHash, string Error)> Record()
            {
                var made = (Task)typeof(VBTCService).GetMethod("SubmitWithdrawalCompletion", BindingFlags.NonPublic | BindingFlags.Static)!
                    .Invoke(null, new object?[] { uid, request, row, row.Amount, row.BTCDestination, bitcoin, null })!;
                await made;
                var said = (System.Runtime.CompilerServices.ITuple)made.GetType().GetProperty("Result")!.GetValue(made)!;
                return ((bool)said[0]!, (string)said[1]!, (string)said[2]!, (string)said[3]!);
            }

            var refused = await Record();

            Assert.False(refused.Success);
            Assert.Equal(("", bitcoin), (refused.VfxTxHash, refused.BtcTxHash));
            Assert.Contains($"Bitcoin transaction {bitcoin} was sent, but its completion is not recorded", refused.Error);
            Assert.Contains("Complete the withdrawal again", refused.Error);
            Assert.Empty(Waiting(owner));
            Assert.DoesNotContain(TransactionData.GetAll().FindAll(), t => t.FromAddress == owner && t.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE);

            TransactionData.GetPool().DeleteAllSafe();
            var recorded = await Record();
            Assert.True(recorded.Success, recorded.Error);
            Assert.Equal(recorded.VfxTxHash, Assert.Single(Waiting(owner)).Hash);
            Assert.NotNull(TransactionData.NotRelayedNoteFor(recorded.VfxTxHash)); // no peer took it: the route's answer says so
        }
    }
}
