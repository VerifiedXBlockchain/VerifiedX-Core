using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Beacon;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The beacon an accepted NFT download comes from is named by whoever sent the NFT, so the node does not retry that
    /// download for ever: each pass is one attempt, saved with a growing wait before the next, and after
    /// AssetQueue.MaxDownloadAttempts passes, or as soon as the node refuses the asset itself (too long, no room), the
    /// download is parked. An honest download completes as before. Driven through ClientCallService.DownloadAcceptedAssetsAsync,
    /// the loop the asset timer runs, with the beacon's ready check and its HTTP answers stood in for.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftAssetDownloadRetryTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly LiteDatabase? _priorDb = DbContext.DB_AssetQueue;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string _tempRoot;
        private readonly HttpClient _priorClient = BeaconClient.AssetDownloadClient;
        private readonly long _priorMaxAsset = BeaconClient.MaxAssetBytes;
        private readonly long _priorMaxStored = BeaconClient.MaxStoredAssetBytes;
        private readonly long _priorMinFree = BeaconClient.MinFreeDiskBytes;
        private readonly Func<string, string, string, Task<bool>> _priorReady = ClientCallService.BeaconFileReady;
        private readonly Beacon _beacon = new();
        private readonly List<string> _contracts = new();

        /// <summary>Stands in for the beacon: fails, or answers with a body of the set length (announced or not).</summary>
        private sealed class Beacon : HttpMessageHandler
        {
            public bool Fail;
            public int Length = 3;
            public bool Announced = true;
            public int Requests;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Requests);
                if (Fail)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                var body = new byte[Length];
                Array.Fill(body, (byte)'a');
                var content = Announced ? (HttpContent)new ByteArrayContent(body) : new StreamContent(new UnannouncedStream(body));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        }

        /// <summary>A body whose length the response does not announce.</summary>
        private sealed class UnannouncedStream : MemoryStream
        {
            public UnannouncedStream(byte[] body) : base(body) { }
            public override bool CanSeek => false;
        }

        public NftAssetDownloadRetryTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"assetqueue_retry_{Guid.NewGuid():N}.db");
            OpenDb();
            _tempRoot = Path.Combine(Path.GetTempPath(), $"assetretry_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            BeaconClient.AssetDownloadClient = new HttpClient(_beacon);
            BeaconClient.MaxStoredAssetBytes = long.MaxValue / 4;
            BeaconClient.MinFreeDiskBytes = 0;
            AssetStorage.ForgetCount();
            ClientCallService.BeaconFileReady = (_, _, _) => Task.FromResult(true);
        }

        public void Dispose()
        {
            ClientCallService.BeaconFileReady = _priorReady;
            BeaconClient.AssetDownloadClient = _priorClient;
            BeaconClient.MaxAssetBytes = _priorMaxAsset;
            BeaconClient.MaxStoredAssetBytes = _priorMaxStored;
            BeaconClient.MinFreeDiskBytes = _priorMinFree;
            AssetStorage.ForgetCount();
            Globals.CustomPath = _priorCustomPath;
            // Finishing a download tells the beacon it was taken, which remembers the beacon the test made up.
            Globals.Beacons.TryRemove("203.0.113.9", out _);
            Globals.Beacon.TryRemove("203.0.113.9", out _);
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

        private void OpenDb()
        {
            DbContext.DB_AssetQueue = new LiteDatabase(new ConnectionString { Filename = _dbPath, Connection = ConnectionType.Direct });
            DbContext.DB_AssetQueue.Pragma("UTC_DATE", true);
        }

        /// <summary>Closes the queue's database and opens it again, as a node restart does.</summary>
        private void Restart()
        {
            DbContext.DB_AssetQueue!.Dispose();
            OpenDb();
        }

        private static ILiteCollection<AssetQueue> Queue() => AssetQueue.GetAssetQueue()!;

        /// <summary>An accepted download of one asset, due now, as the first stage of the asset timer leaves it.</summary>
        private (int Id, string Contract) Accepted()
        {
            var contract = Guid.NewGuid().ToString("N") + ":1790000000";
            _contracts.Add(contract);
            var locator = JsonConvert.SerializeObject(new BeaconInfo.BeaconInfoJson { IPAddress = "203.0.113.9", Port = 13338, Name = "b", BeaconUID = "b" }).ToBase64();
            var row = new AssetQueue
            {
                SmartContractUID = contract,
                AssetTransferType = AssetQueue.TransferType.Download,
                FromAddress = "",
                ToAddress = "xTo",
                Locator = locator,
                MD5List = "",
                MediaListJson = JsonConvert.SerializeObject(new List<string> { "art.png" }),
                IsComplete = true,
                IsDownloaded = false,
                Attempts = 0,
                SubmitDate = DateTime.UtcNow,
                LastAttempt = DateTime.UtcNow,
                NextAttempt = DateTime.UtcNow,
            };
            Queue().Insert(row);
            return (row.Id, contract);
        }

        private static AssetQueue Row(int id) => Queue().FindById(id);

        /// <summary>One pass of the loop at a time far enough ahead that every download not parked is due.</summary>
        private static Task PassWhenDue() => ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1));

        [Fact]
        public async Task ADownloadThatKeepsFailing_IsAttemptedFiveTimes_WithGrowingWaits_ThenParked()
        {
            _beacon.Fail = true;
            var (id, _) = Accepted();
            var waits = new List<TimeSpan>();

            for (var pass = 0; pass < 12; pass++)
            {
                await PassWhenDue();
                var row = Row(id);
                if (pass < AssetQueue.MaxDownloadAttempts)
                    waits.Add(row.NextAttempt!.Value - row.LastAttempt);
            }

            Assert.Equal(AssetQueue.MaxDownloadAttempts, _beacon.Requests);
            Assert.Equal(AssetQueue.MaxDownloadAttempts, Row(id).Attempts);
            Assert.False(Row(id).IsDownloaded);
            for (var i = 1; i < AssetQueue.MaxDownloadAttempts - 1; i++)
                Assert.True(waits[i] > waits[i - 1], $"wait {i} ({waits[i]}) is not longer than wait {i - 1} ({waits[i - 1]})");
        }

        [Fact]
        public async Task AFailedDownload_IsNotAttemptedAgainBeforeItsWaitIsOver()
        {
            _beacon.Fail = true;
            var (id, _) = Accepted();

            await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow);
            Assert.Equal(1, _beacon.Requests);
            Assert.True(Row(id).NextAttempt > DateTime.UtcNow);

            for (var pass = 0; pass < 5; pass++)
                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow);

            Assert.Equal(1, _beacon.Requests);
            Assert.Equal(1, Row(id).Attempts);
        }

        [Fact]
        public async Task AnAssetLongerThanTheNodeDownloads_ParksTheDownloadAtOnce()
        {
            BeaconClient.MaxAssetBytes = 1024;
            _beacon.Length = 4096;
            _beacon.Announced = false;
            var (id, contract) = Accepted();

            await PassWhenDue();
            Assert.Equal(AssetQueue.MaxDownloadAttempts, Row(id).Attempts);

            for (var pass = 0; pass < 5; pass++)
                await PassWhenDue();

            Assert.Equal(1, _beacon.Requests);
            Assert.False(Row(id).IsDownloaded);
            Assert.False(File.Exists(NFTAssetFileUtility.CreateNFTAssetPath("art.png", contract)));
        }

        /// <summary>
        /// With no room to keep the asset the beacon is not asked, and the download is not parked: it waits for room, is tried
        /// again later without counting an attempt, and completes once room is freed. Parked, it stayed parked after the room
        /// was freed.
        /// </summary>
        [Fact]
        public async Task NoRoomToKeepTheAsset_WaitsForRoomWithoutAskingTheBeacon_AndCompletesOnceRoomIsFreed()
        {
            BeaconClient.MaxStoredAssetBytes = 0;
            AssetStorage.ForgetCount();
            var (id, contract) = Accepted();

            for (var pass = 0; pass < AssetQueue.MaxDownloadAttempts + 2; pass++)
                await PassWhenDue();

            Assert.Equal(0, Row(id).Attempts);                                           // never counted, never parked
            Assert.True(Row(id).NextAttempt > DateTime.UtcNow.AddMinutes(20));
            Assert.False(Row(id).IsDownloaded);
            Assert.Equal(0, _beacon.Requests);

            BeaconClient.MaxStoredAssetBytes = long.MaxValue / 4;                        // room freed
            AssetStorage.ForgetCount();
            await PassWhenDue();
            Assert.Equal(1, _beacon.Requests);
            Assert.True(File.Exists(NFTAssetFileUtility.CreateNFTAssetPath("art.png", contract)));
        }

        /// <summary>
        /// A pass is left uncounted only when every asset still missing was refused for want of room: one asset with no room
        /// and another that fails otherwise (the beacon never has it ready) count each pass, and the download is parked
        /// after the usual attempts instead of asking again forever.
        /// </summary>
        [Fact]
        public async Task NoRoomForOneAsset_AndAnotherFailingOtherwise_CountsEachPass_AndParksAtTheLimit()
        {
            BeaconClient.MaxStoredAssetBytes = 0;
            AssetStorage.ForgetCount();
            var (id, _) = Accepted();
            var row = Row(id);
            row.MediaListJson = JsonConvert.SerializeObject(new List<string> { "art.png", "late.png" });
            Queue().Update(row);
            ClientCallService.BeaconFileReady = (_, asset, _) => Task.FromResult(asset != "late.png");

            for (var pass = 0; pass < AssetQueue.MaxDownloadAttempts + 2; pass++)
                await PassWhenDue();

            Assert.Equal(AssetQueue.MaxDownloadAttempts, Row(id).Attempts);              // counted, and parked at the limit
            Assert.False(Row(id).IsDownloaded);
        }

        [Fact]
        public async Task ARefusedAsset_StillLetsTheOtherAssetsOfTheNftDownloadInThatPass()
        {
            var (id, contract) = Accepted();
            var row = Row(id);
            row.MediaListJson = JsonConvert.SerializeObject(new List<string> { "noextension", "art.png" });
            Queue().Update(row);

            await PassWhenDue();

            Assert.Equal(1, _beacon.Requests);
            Assert.True(File.Exists(NFTAssetFileUtility.CreateNFTAssetPath("art.png", contract)));
            Assert.Equal(AssetQueue.MaxDownloadAttempts, Row(id).Attempts);
            Assert.False(Row(id).IsDownloaded);
        }

        [Fact]
        public async Task AnHonestDownload_Completes_AndIsNotAskedForAgain()
        {
            _beacon.Length = 3;
            var (id, contract) = Accepted();

            await PassWhenDue();
            await PassWhenDue();

            Assert.Equal(1, _beacon.Requests);
            Assert.True(Row(id).IsDownloaded);
            Assert.True(File.Exists(NFTAssetFileUtility.CreateNFTAssetPath("art.png", contract)));
        }

        [Fact]
        public async Task AnHonestDownload_ThatFailsOnce_CompletesOnALaterAttempt()
        {
            _beacon.Fail = true;
            var (id, _) = Accepted();
            await PassWhenDue();
            Assert.False(Row(id).IsDownloaded);

            _beacon.Fail = false;
            await PassWhenDue();

            Assert.Equal(2, _beacon.Requests);
            Assert.True(Row(id).IsDownloaded);
        }

        [Fact]
        public async Task AttemptsAndTheNextAttempt_AreKeptAcrossARestart_AndAParkedDownloadStaysParked()
        {
            _beacon.Fail = true;
            var (id, _) = Accepted();
            for (var pass = 0; pass < 3; pass++)
                await PassWhenDue();
            var before = Row(id);

            Restart();

            var after = Row(id);
            Assert.Equal(3, after.Attempts);
            Assert.Equal(before.NextAttempt!.Value.ToUniversalTime(), after.NextAttempt!.Value.ToUniversalTime());
            await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow);
            Assert.Equal(3, _beacon.Requests);

            for (var pass = 0; pass < 6; pass++)
                await PassWhenDue();
            Assert.Equal(AssetQueue.MaxDownloadAttempts, _beacon.Requests);

            Restart();

            for (var pass = 0; pass < 6; pass++)
                await PassWhenDue();
            Assert.Equal(AssetQueue.MaxDownloadAttempts, _beacon.Requests);
            Assert.Equal(AssetQueue.MaxDownloadAttempts, Row(id).Attempts);
        }
    }
}
