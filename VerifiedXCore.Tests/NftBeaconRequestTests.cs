using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http;
using System.Threading;
using Microsoft.AspNetCore.SignalR.Client;
using Newtonsoft.Json;
using VerifiedXCore.Beacon;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A download request tries at most <see cref="P2PClient.MaxBeaconsPerRequest"/> of the beacon addresses a transfer's
    /// locators name; the rest are left alone. Driven through P2PClient.BeaconDownloadRequest with a contract and a beacon
    /// reference in a database of its own.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftBeaconRequestTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly FakeBeacon _beacon;
        private readonly string _contract = Guid.NewGuid().ToString("N") + ":1790000000";

        public NftBeaconRequestTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"beaconreq_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            BeaconReference.SaveBeaconReference(new BeaconReference { Reference = "test-beacon-reference", CreateDate = DateTime.UtcNow });
            SmartContractStateTrei.GetSCST().Insert(new SmartContractStateTrei { SmartContractUID = _contract, OwnerAddress = "xOwner" });
            _beacon = new FakeBeacon();
            ClientCallService.ForgetTurns();
            P2PClient.BeaconConnectTimeout = TimeSpan.FromSeconds(0.5);
        }

        public void Dispose()
        {
            _beacon.Dispose();
            for (var i = 1; i <= 8; i++)
                Globals.Beacons.TryRemove($"203.0.113.{i}", out _);
            Globals.Beacons.TryRemove("127.0.0.1", out _);
            DbContext.CloseDB();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public async Task ADownloadRequest_TriesNoMoreThanThreeBeaconAddresses()
        {
            // Eight addresses where nothing answers, each costing the connect limit when tried.
            var locators = Enumerable.Range(1, 8).Select(i => FakeBeacon.LocatorOf($"203.0.113.{i}")).ToList();
            var clock = Stopwatch.StartNew();

            var sent = await P2PClient.BeaconDownloadRequest(locators, new List<string> { "art.png" }, _contract, "sig");

            Assert.False(sent);
            // Three tried at the 0.5 s connect limit each, not eight (which take at least 4 s).
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3.5), $"took {clock.Elapsed}");
        }

        /// <summary>Answers every asset file request with a small file.</summary>
        private sealed class Files : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) });
        }

        /// <summary>
        /// One pass of the asset timer with a download request naming <paramref name="requestHosts"/> (as locators, in that
        /// order) and another sender's accepted download from a beacon of its own; each host is reached over an open
        /// connection to the local hub, whose download-request answers take <paramref name="requestAnswer"/>.
        /// Returns whether the other download was saved in the pass.
        /// </summary>
        private async Task<bool> OnePass(IReadOnlyList<string> requestHosts, TimeSpan requestAnswer)
        {
            var priorTotal = P2PClient.BeaconPassTotal;
            var priorCall = P2PClient.BeaconCallTimeout;
            var priorClient = BeaconClient.AssetDownloadClient;
            var priorMaxStored = BeaconClient.MaxStoredAssetBytes;
            var priorMinFree = BeaconClient.MinFreeDiskBytes;
            var priorRequest = ClientCallService.RequestDownload;
            P2PClient.BeaconPassTotal = TimeSpan.FromSeconds(3);
            P2PClient.BeaconCallTimeout = TimeSpan.FromSeconds(3);
            BeaconClient.AssetDownloadClient = new HttpClient(new Files());
            BeaconClient.MaxStoredAssetBytes = long.MaxValue / 4;
            BeaconClient.MinFreeDiskBytes = 0;
            AssetStorage.ForgetCount();
            // The request as the asset timer sends it, less building the contract from its data.
            ClientCallService.RequestDownload = async (scUID, locators, _, _) =>
                await P2PClient.BeaconDownloadRequest(locators.Split(",").ToList(), new List<string> { "art.png" }, scUID, "sig") ? "Success" : "Fail";
            const string otherHost = "203.0.113.40";
            var hosts = requestHosts.Distinct().Append(otherHost).ToList();
            var connections = new List<HubConnection>();
            var other = Guid.NewGuid().ToString("N") + ":1790000000";
            try
            {
                foreach (var host in hosts)
                {
                    var connection = new HubConnectionBuilder().WithBoundedReplies()
                        .WithUrl($"http://127.0.0.1:{_beacon.Port}/beacon", options => options.StayAtItsHost()).Build();
                    await connection.StartAsync();
                    connections.Add(connection);
                    Globals.Beacon[host] = new BeaconNodeInfo { Connection = connection, IPAddress = host, Beacons = FakeBeacon.BeaconAt(host) };
                    Globals.Beacons[host] = FakeBeacon.BeaconAt(host);
                }
                _beacon.Delay = (method, _) => method == "ReceiveDownloadRequest" ? requestAnswer : TimeSpan.Zero;
                var queue = AssetQueue.GetAssetQueue()!;
                queue.Insert(new AssetQueue
                {
                    SmartContractUID = _contract, AssetTransferType = AssetQueue.TransferType.Download, FromAddress = "", ToAddress = "xTo",
                    Locator = string.Join(",", requestHosts.Select(FakeBeacon.LocatorOf)), MD5List = "",
                    MediaListJson = JsonConvert.SerializeObject(new List<string> { "art.png" }),
                    IsComplete = false, SubmitDate = DateTime.UtcNow, LastAttempt = DateTime.UtcNow, NextAttempt = DateTime.UtcNow.AddSeconds(-1),
                });
                var row = new AssetQueue
                {
                    SmartContractUID = other, AssetTransferType = AssetQueue.TransferType.Download, FromAddress = "", ToAddress = "xTo",
                    Locator = FakeBeacon.LocatorOf(otherHost), MD5List = "",
                    MediaListJson = JsonConvert.SerializeObject(new List<string> { "art.png" }),
                    IsComplete = true, SubmitDate = DateTime.UtcNow, LastAttempt = DateTime.UtcNow, NextAttempt = DateTime.UtcNow.AddSeconds(-1),
                };
                queue.Insert(row);

                await ClientCallService.DoAssetPassAsync().WaitAsync(TimeSpan.FromSeconds(60));

                return queue.FindById(row.Id).IsDownloaded;
            }
            finally
            {
                P2PClient.BeaconPassTotal = priorTotal;
                P2PClient.BeaconCallTimeout = priorCall;
                BeaconClient.AssetDownloadClient = priorClient;
                BeaconClient.MaxStoredAssetBytes = priorMaxStored;
                BeaconClient.MinFreeDiskBytes = priorMinFree;
                ClientCallService.RequestDownload = priorRequest;
                AssetStorage.ForgetCount();
                foreach (var host in hosts) { Globals.Beacon.TryRemove(host, out _); Globals.Beacons.TryRemove(host, out _); }
                foreach (var connection in connections) await connection.DisposeAsync();
                if (NFTAssetFileUtility.TryResolveAssetPath("x", other, false, out var path))
                    try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task ADownloadRequestNamingOneSlowBeaconManyTimes_AsksItOnce_AndAnotherDownloadRunsInTheSamePass()
        {
            var downloaded = await OnePass(Enumerable.Repeat("203.0.113.31", 10).ToList(), TimeSpan.FromSeconds(0.9));

            Assert.Equal(1, _beacon.CallsOf("ReceiveDownloadRequest"));
            Assert.True(downloaded);
        }

        [Fact]
        public async Task DownloadRequestsToSlowBeacons_LeaveTheDownloadsTheirShareOfThePass()
        {
            // Three addresses, each answering after 1.2 s: 3.6 s, more than the whole pass of 3 s.
            var downloaded = await OnePass(new[] { "203.0.113.32", "203.0.113.33", "203.0.113.34" }, TimeSpan.FromSeconds(1.2));

            Assert.True(downloaded);
        }

        [Fact]
        public async Task ADownloadRequest_NamingItsBeaconFirst_IsSent()
        {
            var locators = new List<string> { FakeBeacon.LocatorOf("127.0.0.1") };
            locators.AddRange(Enumerable.Range(1, 8).Select(i => FakeBeacon.LocatorOf($"203.0.113.{i}")));

            var sent = await P2PClient.BeaconDownloadRequest(locators, new List<string> { "art.png" }, _contract, "sig");

            Assert.True(sent);
            Assert.Equal(1, _beacon.CallsOf("ReceiveDownloadRequest"));
        }

        /// <summary>
        /// A reserve account's download waits for more room than its file takes. Its owner asks for it again: the wait is over, and the next pass
        /// of the asset timer gets the file.
        /// </summary>
        [Fact]
        public async Task AReservesDownloadThatWaitsForRoom_ArrivesOnceItsOwnerAsksForItAgain()
        {
            var prior = (BeaconClient.AssetDownloadClient, BeaconClient.MaxStoredAssetBytes, BeaconClient.MinFreeDiskBytes, ClientCallService.BeaconFileReady);
            (BeaconClient.AssetDownloadClient, BeaconClient.MaxStoredAssetBytes, BeaconClient.MinFreeDiskBytes) = (new HttpClient(new Files()), long.MaxValue / 4, 0);
            ClientCallService.BeaconFileReady = (_, _, _) => Task.FromResult(true);
            AssetStorage.ForgetCount();
            try
            {
                var reserve = ReserveAccount.CreateNewReserveAccount("password");
                SmartContractMain.SmartContractData.GetSCs().Insert(new SmartContractMain { SmartContractUID = _contract });
                var queue = AssetQueue.GetAssetQueue()!;
                var row = new AssetQueue
                {
                    SmartContractUID = _contract, AssetTransferType = AssetQueue.TransferType.Download, FromAddress = "", ToAddress = reserve.Address,
                    Locator = FakeBeacon.LocatorOf("127.0.0.1"), MD5List = "art.png::1", MediaListJson = JsonConvert.SerializeObject(new List<string> { "art.png" }),
                    IsComplete = true, SubmitDate = DateTime.UtcNow, LastAttempt = DateTime.UtcNow, NextAttempt = DateTime.UtcNow, RoomNeeded = long.MaxValue / 2,
                };
                queue.Insert(row);
                await ClientCallService.DownloadAcceptedAssetsAsync(queue, DateTime.UtcNow);
                Assert.False(queue.FindById(row.Id).IsDownloaded);

                var answer = await new RSV1Controller().GetReserveAccountNFTAssets(new() { SmartContractUID = _contract, Address = reserve.Address, Password = "password" });

                Assert.True((bool)Newtonsoft.Json.Linq.JObject.Parse(answer)["Success"]!, answer);
                await ClientCallService.DownloadAcceptedAssetsAsync(queue, DateTime.UtcNow);
                Assert.True(queue.FindById(row.Id).IsDownloaded);
            }
            finally
            {
                (BeaconClient.AssetDownloadClient, BeaconClient.MaxStoredAssetBytes, BeaconClient.MinFreeDiskBytes, ClientCallService.BeaconFileReady) = prior;
                AssetStorage.ForgetCount();
                if (NFTAssetFileUtility.TryResolveAssetPath("x", _contract, false, out var path))
                    try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
            }
        }
    }
}
