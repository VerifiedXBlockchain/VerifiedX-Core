using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Beacon;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The asset timer downloads the assets of every NFT sent to the node in one loop, from beacons the senders name. Each
    /// call to a beacon has a time limit, a beacon that does not answer is not asked again in the same pass, so a beacon
    /// that holds its calls unanswered delays the downloads from other beacons by one time limit at most, and a queued
    /// download request is counted as an attempt before the beacon is asked. Driven against a beacon hub on this machine,
    /// with the asset files' HTTP answers stood in for.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftBeaconCallTimeLimitTests : IDisposable
    {
        private readonly FakeBeacon _beacon = new();
        private readonly string _dbPath;
        private readonly LiteDatabase? _priorDb = DbContext.DB_AssetQueue;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string _tempRoot;
        private readonly HttpClient _priorClient = BeaconClient.AssetDownloadClient;
        private readonly long _priorMaxStored = BeaconClient.MaxStoredAssetBytes;
        private readonly long _priorMinFree = BeaconClient.MinFreeDiskBytes;
        private readonly Func<string, string, string, Task<bool>> _priorReady = ClientCallService.BeaconFileReady;
        private readonly Func<string, string, string, string, Task<string>> _priorRequest = ClientCallService.RequestDownload;
        private readonly Files _files = new();
        private readonly List<string> _contracts = new();

        /// <summary>Answers every asset file request with a small file.</summary>
        private sealed class Files : HttpMessageHandler
        {
            public int Requests;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) });
            }
        }

        public NftBeaconCallTimeLimitTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"assetqueue_calls_{Guid.NewGuid():N}.db");
            DbContext.DB_AssetQueue = new LiteDatabase(new ConnectionString { Filename = _dbPath, Connection = ConnectionType.Direct });
            DbContext.DB_AssetQueue.Pragma("UTC_DATE", true);
            _tempRoot = Path.Combine(Path.GetTempPath(), $"assetcalls_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            BeaconClient.AssetDownloadClient = new HttpClient(_files);
            BeaconClient.MaxStoredAssetBytes = long.MaxValue / 4;
            BeaconClient.MinFreeDiskBytes = 0;
            AssetStorage.ForgetCount();
            ClientCallService.BeaconFileReady = P2PClient.BeaconFileReadyCheck;
            foreach (var host in new[] { "127.0.0.1", "203.0.113.9" })
                Globals.Beacons[host] = FakeBeacon.BeaconAt(host);
        }

        public void Dispose()
        {
            ClientCallService.BeaconFileReady = _priorReady;
            ClientCallService.RequestDownload = _priorRequest;
            BeaconClient.AssetDownloadClient = _priorClient;
            BeaconClient.MaxStoredAssetBytes = _priorMaxStored;
            BeaconClient.MinFreeDiskBytes = _priorMinFree;
            AssetStorage.ForgetCount();
            _beacon.Dispose();
            Globals.CustomPath = _priorCustomPath;
            try { DbContext.DB_AssetQueue?.Dispose(); } catch { }
            DbContext.DB_AssetQueue = _priorDb;
            try { File.Delete(_dbPath); } catch { }
            foreach (var contract in _contracts)
            {
                if (!NFTAssetFileUtility.TryResolveAssetPath("x", contract, false, out var path)) continue;
                try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
            }
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static ILiteCollection<AssetQueue> Queue() => AssetQueue.GetAssetQueue()!;
        private static AssetQueue Row(int id) => Queue().FindById(id);

        /// <summary>A queued download from the beacon at the host, accepted (its request sent) or not yet.</summary>
        private (int Id, string Contract) Queued(string host, bool accepted, params string[] assets)
        {
            var contract = Guid.NewGuid().ToString("N") + ":1790000000";
            _contracts.Add(contract);
            var row = new AssetQueue
            {
                SmartContractUID = contract,
                AssetTransferType = AssetQueue.TransferType.Download,
                FromAddress = "",
                ToAddress = "xTo",
                Locator = FakeBeacon.LocatorOf(host),
                MD5List = "",
                MediaListJson = JsonConvert.SerializeObject(new List<string>(assets)),
                IsComplete = accepted,
                IsDownloaded = false,
                Attempts = 0,
                SubmitDate = DateTime.UtcNow,
                LastAttempt = DateTime.UtcNow,
                NextAttempt = DateTime.UtcNow.AddSeconds(-1),
            };
            Queue().Insert(row);
            return (row.Id, contract);
        }

        [Theory]
        [InlineData("BeaconIsFileReady")]
        [InlineData("BeaconFileIsDownloaded")]
        public async Task ACallTheBeaconDoesNotAnswer_IsGivenUpAtItsTimeLimit(string method)
        {
            _beacon.Hold = (_, m) => m == method;
            var locator = FakeBeacon.LocatorOf("127.0.0.1");
            var clock = Stopwatch.StartNew();

            var answered = method == "BeaconIsFileReady"
                ? await P2PClient.BeaconFileReadyCheck("sc:1", "art.png", locator).WaitAsync(TimeSpan.FromSeconds(20))
                : await P2PClient.BeaconFileIsDownloaded("sc:1", "art.png", locator).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.False(answered);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
            Assert.Equal(1, _beacon.CallsOf(method));
            // The connection opened for the call is closed with it.
            await FakeBeacon.Until(() => _beacon.OpenNow == 0, TimeSpan.FromSeconds(5));
            Assert.Equal(0, _beacon.OpenNow);
        }

        [Fact]
        public async Task ABeaconThatDoesNotAnswer_IsAskedOnceAPass_WhateverItsDownloadsName()
        {
            // One sender's beacon holds every call; its two NFTs name four assets, each of which would be asked about.
            _beacon.Hold = (_, _) => true;
            var (first, _) = Queued("127.0.0.1", accepted: true, "a.png", "b.png", "c.png");
            var (second, _) = Queued("127.0.0.1", accepted: true, "d.png");
            var clock = Stopwatch.StartNew();

            await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"took {clock.Elapsed}");
            Assert.Equal(1, _beacon.CallsOf("BeaconIsFileReady"));
            Assert.Equal(1, Row(first).Attempts);
            Assert.Equal(1, Row(second).Attempts);
            Assert.Equal(0, _files.Requests);
        }

        [Fact]
        public async Task ABeaconThatCannotBeReached_DoesNotHoldTheDownloadsFromOtherBeacons()
        {
            // The first download's beacon is at an address nothing answers at; it names three assets.
            P2PClient.BeaconConnectTimeout = TimeSpan.FromSeconds(1);
            var (held, _) = Queued("203.0.113.9", accepted: true, "a.png", "b.png", "c.png");
            var (honest, honestContract) = Queued("127.0.0.1", accepted: true, "art.png");
            var clock = Stopwatch.StartNew();

            await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(30));

            // Tried once in the pass, not once for each asset.
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.5), $"took {clock.Elapsed}");
            Assert.Equal(1, Row(held).Attempts);
            Assert.False(Row(held).IsDownloaded);
            // The other sender's download went ahead.
            Assert.True(Row(honest).IsDownloaded);
            Assert.True(File.Exists(NFTAssetFileUtility.NFTAssetPath("art.png", honestContract)));
            Assert.Equal(1, _files.Requests);
            Assert.Equal(1, _beacon.CallsOf("BeaconIsFileReady"));
        }

        [Fact]
        public async Task ABeaconThatDidNotAnswer_IsAskedAgainInTheNextPass()
        {
            _beacon.Hold = (_, _) => true;
            var (held, _) = Queued("127.0.0.1", accepted: true, "a.png");

            await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(30));
            _beacon.Hold = (_, _) => false;
            await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(2, _beacon.CallsOf("BeaconIsFileReady"));
            Assert.True(Row(held).IsDownloaded);
        }

        [Fact]
        public async Task AQueuedDownloadRequest_IsCountedBeforeTheBeaconIsAsked()
        {
            var (id, _) = Queued("127.0.0.1", accepted: false, "art.png");
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            ClientCallService.RequestDownload = (_, _, _, _) => { asked.TrySetResult(); return answer.Task; };

            var pass = ClientCallService.DoAssetPassAsync();
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // While the beacon has not answered, as after a restart in the meantime, the attempt is already saved.
            Assert.Equal(1, Row(id).Attempts);
            Assert.False(Row(id).IsComplete);

            answer.SetResult("Success");
            await pass.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(Row(id).IsComplete);
        }
    }
}
