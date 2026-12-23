using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using Microsoft.AspNetCore.SignalR.Client;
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
        private readonly TimeSpan _priorConnect = P2PClient.BeaconConnectTimeout;
        private readonly TimeSpan _priorCall = P2PClient.BeaconCallTimeout;
        private readonly TimeSpan _priorBudget = P2PClient.BeaconPassBudget;
        private readonly Files _files = new();
        private readonly List<string> _contracts = new();

        /// <summary>Answers every asset file request with a small file.</summary>
        private sealed class Files : HttpMessageHandler
        {
            public int Requests;
            /// <summary>How long a request is answered after, by the host it went to.</summary>
            public Func<string, TimeSpan> Delay = _ => TimeSpan.Zero;
            /// <summary>Whether a request, by the host it went to, is answered with a server error.</summary>
            public Func<string, bool> Fails = _ => false;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Requests);
                var delay = Delay(request.RequestUri!.Host);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken);
                if (Fails(request.RequestUri!.Host))
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) };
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
            ClientCallService.ForgetTurns();
            ClientCallService.BeaconFileReady = P2PClient.BeaconFileReadyCheck;
            foreach (var host in new[] { "127.0.0.1", "203.0.113.9", "203.0.113.7" })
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
            P2PClient.BeaconConnectTimeout = _priorConnect;
            P2PClient.BeaconCallTimeout = _priorCall;
            P2PClient.BeaconPassBudget = _priorBudget;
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
            // The second was not asked about in this pass: not counted, and due again in the next.
            Assert.Equal(0, Row(second).Attempts);
            Assert.True(Row(second).NextAttempt <= DateTime.UtcNow);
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
        public async Task ABeaconThatAnswersSlowly_DoesNotHoldTheDownloadsFromOtherBeacons()
        {
            // The first sender's beacon answers each call and serves each file just within the time limits; its NFT names
            // six assets, its second NFT one more. The other sender's beacon, at another address, answers at once (over an
            // upload's connection already open to it, which here reaches the same hub).
            var priorBudget = P2PClient.BeaconPassBudget;
            P2PClient.BeaconPassBudget = TimeSpan.FromSeconds(2);
            P2PClient.BeaconCallTimeout = TimeSpan.FromSeconds(1.5);
            await using var otherBeacon = new HubConnectionBuilder().WithBoundedReplies()
                .WithUrl($"http://127.0.0.1:{_beacon.Port}/beacon", options => options.StayAtItsHost()).Build();
            await otherBeacon.StartAsync();
            Globals.Beacon["203.0.113.7"] = new BeaconNodeInfo { Connection = otherBeacon, IPAddress = "203.0.113.7", Beacons = FakeBeacon.BeaconAt("203.0.113.7") };
            try
            {
                var (slow, slowContract) = Queued("127.0.0.1", accepted: true, "a.png", "b.png", "c.png", "d.png", "e.png", "f.png");
                var (slowSecond, _) = Queued("127.0.0.1", accepted: true, "g.png");
                var (honest, honestContract) = Queued("203.0.113.7", accepted: true, "art.png");
                _beacon.Delay = (method, data) => method == "BeaconIsFileReady" && !data.Contains(honestContract) ? TimeSpan.FromSeconds(0.7) : TimeSpan.Zero;
                _files.Delay = host => host == "127.0.0.1" ? TimeSpan.FromSeconds(0.7) : TimeSpan.Zero;
                var clock = Stopwatch.StartNew();

                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(30));

                // Asking about and taking all seven assets would take about ten seconds; the beacon's two are used up after two.
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
                Assert.True(_beacon.CallsOf("BeaconIsFileReady") < 7, $"asked {_beacon.CallsOf("BeaconIsFileReady")} times");
                Assert.False(Row(slow).IsDownloaded);
                Assert.True(File.Exists(NFTAssetFileUtility.NFTAssetPath("a.png", slowContract)));
                // An asset of it was saved in this pass: not counted.
                Assert.Equal(0, Row(slow).Attempts);
                // Not asked about in this pass: not counted.
                Assert.Equal(0, Row(slowSecond).Attempts);
                // The other sender's download went ahead.
                Assert.True(Row(honest).IsDownloaded);
                Assert.True(File.Exists(NFTAssetFileUtility.NFTAssetPath("art.png", honestContract)));

                // The next pass gives the slow beacon its time again, and its download goes on where it stopped.
                _beacon.Delay = (_, _) => TimeSpan.Zero;
                _files.Delay = _ => TimeSpan.Zero;
                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(Row(slow).IsDownloaded);
                Assert.True(Row(slowSecond).IsDownloaded);
            }
            finally
            {
                P2PClient.BeaconPassBudget = priorBudget;
                Globals.Beacon.TryRemove("203.0.113.7", out _);
            }
        }

        [Fact]
        public async Task ADownloadWhoseLocatorDoesNotRead_IsCountedEachPass_AndParked()
        {
            // A beacon's locator followed by a second entry that is not one: the list as a whole does not read.
            var (id, _) = Queued("127.0.0.1", accepted: true, "art.png");
            var row = Row(id);
            row.Locator = FakeBeacon.LocatorOf("127.0.0.1") + ",x";
            Queue().Update(row);

            for (var pass = 0; pass < AssetQueue.MaxDownloadAttempts + 2; pass++)
                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(AssetQueue.MaxDownloadAttempts, Row(id).Attempts);
            Assert.False(Row(id).IsDownloaded);
        }

        [Fact]
        public async Task AQueuedDownloadRequest_WhoseBeaconFailedEarlierInThePass_IsNotAskedOrCounted()
        {
            // The first request to a beacon fails; the second, to the same beacon, waits for the next pass uncounted; a
            // request to another beacon is still sent.
            var (first, _) = Queued("203.0.113.9", accepted: false, "a.png");
            var (second, _) = Queued("203.0.113.9", accepted: false, "b.png");
            var (other, _) = Queued("127.0.0.1", accepted: false, "c.png");
            var sent = new List<int>();
            ClientCallService.RequestDownload = (scUID, locator, _, _) =>
            {
                var row = Queue().FindOne(x => x.SmartContractUID == scUID);
                sent.Add(row.Id);
                if (locator.Contains(FakeBeacon.LocatorOf("203.0.113.9")))
                {
                    P2PClient.NoteBeaconFailed("203.0.113.9");
                    return Task.FromResult("Fail");
                }
                return Task.FromResult("Success");
            };

            await ClientCallService.DoAssetPassAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(new List<int> { first, other }, sent);
            Assert.Equal(1, Row(first).Attempts);
            Assert.Equal(0, Row(second).Attempts);
            Assert.True(Row(second).NextAttempt <= DateTime.UtcNow);
            Assert.True(Row(other).IsComplete);

            // In the next pass the beacon is asked again.
            sent.Clear();
            ClientCallService.RequestDownload = (scUID, _, _, _) => { sent.Add(Queue().FindOne(x => x.SmartContractUID == scUID).Id); return Task.FromResult("Fail"); };
            await ClientCallService.DoAssetPassAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains(second, sent);
            Assert.Equal(1, Row(second).Attempts);
        }

        [Fact]
        public async Task ADownloadOfManyAssets_OneSavedAPassWithinTheBeaconsTime_Finishes()
        {
            // Seven assets; the beacon answers slowly enough that its time in a pass covers one asset, and the call about
            // the next one is cut off when that time runs out. One asset is saved a pass: more passes than a download has
            // attempts.
            P2PClient.BeaconPassBudget = TimeSpan.FromSeconds(1.5);
            P2PClient.BeaconCallTimeout = TimeSpan.FromSeconds(3);
            _beacon.Delay = (method, _) => method == "BeaconIsFileReady" ? TimeSpan.FromSeconds(1) : TimeSpan.Zero;
            _files.Delay = _ => TimeSpan.FromSeconds(0.2);
            var (id, _) = Queued("127.0.0.1", accepted: true, "a.png", "b.png", "c.png", "d.png", "e.png", "f.png", "g.png");

            for (var pass = 0; pass < 12 && !Row(id).IsDownloaded; pass++)
                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(Row(id).IsDownloaded, $"parked at {Row(id).Attempts} attempts after {_files.Requests} files");
            Assert.Equal(7, _files.Requests);
        }

        [Fact]
        public async Task TheBeaconIsToldOfACompletedDownload_ThoughItsTimeInThePassRanOut()
        {
            // The one file takes longer than the beacon's time in the pass; the notice that it was taken still goes out.
            P2PClient.BeaconPassBudget = TimeSpan.FromSeconds(0.3);
            _files.Delay = _ => TimeSpan.FromSeconds(0.5);
            var (id, _) = Queued("127.0.0.1", accepted: true, "art.png");

            await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(Row(id).IsDownloaded);
            Assert.Equal(1, _beacon.CallsOf("BeaconFileIsDownloaded"));
        }

        [Fact]
        public async Task ABeaconTakingNoticesSlowly_HoldsAPassNoLongerThanItsAllowance_AndGetsEveryNoticeInTime()
        {
            // Six assets, each notice that it was taken answered after half a second; notices may take 1.2 s of a pass.
            var priorAllowance = P2PClient.BeaconNoticeAllowance;
            P2PClient.BeaconNoticeAllowance = TimeSpan.FromSeconds(1.2);
            try
            {
                var assets = new[] { "a.png", "b.png", "c.png", "d.png", "e.png", "f.png" };
                var (id, contract) = Queued("127.0.0.1", accepted: true, assets);
                _beacon.Delay = (method, _) => method == "BeaconFileIsDownloaded" ? TimeSpan.FromSeconds(0.5) : TimeSpan.Zero;
                bool Noticed(string asset) => _beacon.Calls.Keys.Any(k => k.StartsWith("BeaconFileIsDownloaded#") && k.Contains(contract) && k.Contains(asset));

                var clock = Stopwatch.StartNew();
                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(30));
                var first = clock.Elapsed;

                Assert.True(Row(id).IsDownloaded);
                // Six notices would take three seconds; the pass gave them 1.2 (plus the downloads and opening connections).
                Assert.True(first < TimeSpan.FromSeconds(2.5), $"took {first}");
                Assert.NotNull(Row(id).NoticesPendingJson);
                Assert.Contains(assets, a => !Noticed(a));

                for (var pass = 0; pass < 8 && Row(id).NoticesPendingJson != null; pass++)
                {
                    clock.Restart();
                    await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow).WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.5), $"pass took {clock.Elapsed}");
                }

                Assert.Null(Row(id).NoticesPendingJson);
                Assert.All(assets, a => Assert.True(Noticed(a), $"{a} was never noticed"));
            }
            finally
            {
                P2PClient.BeaconNoticeAllowance = priorAllowance;
            }
        }

        [Fact]
        public async Task ManySlowBeacons_DoNotHoldAPassPastItsTime_AndEveryDownloadIsReachedInTurn()
        {
            // Six NFTs, each from a beacon of its own that answers slowly and never serves the file; then another sender's,
            // from a beacon that answers at once. Each beacon is reached over an open connection to the same local hub.
            var priorTotal = P2PClient.BeaconPassTotal;
            P2PClient.BeaconPassTotal = TimeSpan.FromSeconds(1.5);
            P2PClient.BeaconCallTimeout = TimeSpan.FromSeconds(3);
            var hosts = Enumerable.Range(1, 7).Select(i => $"203.0.113.{20 + i}").ToList();
            var connections = new List<HubConnection>();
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
                var slow = hosts.Take(6).Select(h => Queued(h, accepted: true, "art.png")).ToList();
                var (honest, honestContract) = Queued(hosts[6], accepted: true, "art.png");
                _beacon.Delay = (method, data) => method == "BeaconIsFileReady" && !data.Contains(honestContract) ? TimeSpan.FromSeconds(0.6) : TimeSpan.Zero;
                _files.Fails = host => host != hosts[6];

                var passes = 0;
                var clock = new Stopwatch();
                while (!Row(honest).IsDownloaded && passes < 8)
                {
                    clock.Restart();
                    await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));
                    passes++;
                    // Six slow beacons take 3.6 s at least; the pass stops at its time, with the call under way.
                    Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.8), $"pass {passes} took {clock.Elapsed}");
                    if (passes == 1)
                        Assert.Contains(slow, s => Row(s.Id).Attempts == 0); // not reached, not counted
                }

                // Each pass starts where the last stopped: the other sender's download is reached in turn, not starved.
                Assert.True(Row(honest).IsDownloaded, $"not downloaded after {passes} passes");
                Assert.True(passes <= 4, $"took {passes} passes");
            }
            finally
            {
                P2PClient.BeaconPassTotal = priorTotal;
                foreach (var host in hosts) { Globals.Beacon.TryRemove(host, out _); Globals.Beacons.TryRemove(host, out _); }
                foreach (var connection in connections) await connection.DisposeAsync();
            }
        }

        [Fact]
        public async Task AStreamOfNewSlowDownloads_DoesNotKeepAnOlderDownloadWaiting()
        {
            // An older download whose first try fails, then two new NFTs before every pass, each from a beacon of its own that
            // answers slowly and never serves the file: about as many as a pass reaches.
            var priorTotal = P2PClient.BeaconPassTotal;
            P2PClient.BeaconPassTotal = TimeSpan.FromSeconds(1.5);
            P2PClient.BeaconCallTimeout = TimeSpan.FromSeconds(3);
            var connections = new List<HubConnection>();
            var hosts = new List<string>();
            async Task<string> NewHost()
            {
                var host = $"203.0.113.{100 + hosts.Count}";
                var connection = new HubConnectionBuilder().WithBoundedReplies()
                    .WithUrl($"http://127.0.0.1:{_beacon.Port}/beacon", options => options.StayAtItsHost()).Build();
                await connection.StartAsync();
                connections.Add(connection);
                hosts.Add(host);
                Globals.Beacon[host] = new BeaconNodeInfo { Connection = connection, IPAddress = host, Beacons = FakeBeacon.BeaconAt(host) };
                Globals.Beacons[host] = FakeBeacon.BeaconAt(host);
                return host;
            }
            try
            {
                var honestHost = await NewHost();
                var (honest, honestContract) = Queued(honestHost, accepted: true, "art.png");
                var honestTries = 0;
                _files.Fails = host => host != honestHost || Interlocked.Increment(ref honestTries) == 1;
                _beacon.Delay = (method, data) => method == "BeaconIsFileReady" && !data.Contains(honestContract) ? TimeSpan.FromSeconds(0.6) : TimeSpan.Zero;
                // More slow NFTs queued already than one pass reaches.
                for (var i = 0; i < 3; i++)
                    Queued(await NewHost(), accepted: true, "art.png");

                var passes = 0;
                while (!Row(honest).IsDownloaded && passes < 8)
                {
                    for (var i = 0; i < 2; i++)
                        Queued(await NewHost(), accepted: true, "art.png");
                    await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));
                    passes++;
                }

                Assert.True(Row(honest).IsDownloaded, $"not downloaded after {passes} passes");
                Assert.True(passes <= 3, $"took {passes} passes");
            }
            finally
            {
                P2PClient.BeaconPassTotal = priorTotal;
                foreach (var host in hosts) { Globals.Beacon.TryRemove(host, out _); Globals.Beacons.TryRemove(host, out _); }
                foreach (var connection in connections) await connection.DisposeAsync();
            }
        }

        [Fact]
        public async Task ADownloadBehindOneThatEndsJustBeforeItsStageRunsOut_IsNotCounted_AndIsReachedInTheNextPass()
        {
            // A pass of 3 s gives downloads 2 s; the first sender's file takes 1.85 s and then fails, leaving too little for
            // the next download's beacon, which answers in 0.2 s.
            var priorTotal = P2PClient.BeaconPassTotal;
            P2PClient.BeaconPassTotal = TimeSpan.FromSeconds(3);
            P2PClient.BeaconCallTimeout = TimeSpan.FromSeconds(3);
            const string senderHost = "203.0.113.50", honestHost = "203.0.113.51";
            var connections = new List<HubConnection>();
            try
            {
                foreach (var host in new[] { senderHost, honestHost })
                {
                    var connection = new HubConnectionBuilder().WithBoundedReplies()
                        .WithUrl($"http://127.0.0.1:{_beacon.Port}/beacon", options => options.StayAtItsHost()).Build();
                    await connection.StartAsync();
                    connections.Add(connection);
                    Globals.Beacon[host] = new BeaconNodeInfo { Connection = connection, IPAddress = host, Beacons = FakeBeacon.BeaconAt(host) };
                    Globals.Beacons[host] = FakeBeacon.BeaconAt(host);
                }
                var (sender, _) = Queued(senderHost, accepted: true, "art.png");
                var (honest, honestContract) = Queued(honestHost, accepted: true, "art.png");
                _beacon.Delay = (method, data) => method == "BeaconIsFileReady" && data.Contains(honestContract) ? TimeSpan.FromSeconds(0.2) : TimeSpan.Zero;
                _files.Delay = host => host == senderHost ? TimeSpan.FromSeconds(1.85) : TimeSpan.Zero;
                _files.Fails = host => host == senderHost;

                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));

                Assert.Equal(1, Row(sender).Attempts);
                Assert.Equal(0, Row(honest).Attempts);
                Assert.False(Row(honest).IsDownloaded);

                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));

                Assert.True(Row(honest).IsDownloaded);
            }
            finally
            {
                P2PClient.BeaconPassTotal = priorTotal;
                foreach (var host in new[] { senderHost, honestHost }) { Globals.Beacon.TryRemove(host, out _); Globals.Beacons.TryRemove(host, out _); }
                foreach (var connection in connections) await connection.DisposeAsync();
            }
        }

        [Fact]
        public async Task ADownloadFromABeaconWhoseTimeAnotherNftUsedUp_IsNotCounted_AndIsReachedInTheNextPass()
        {
            // Another sender's NFT names the same beacon and forty assets the beacon answers "not ready" for, each in
            // 45 ms: together they use nearly all of the beacon's 2 s in the pass. The honest download's beacon answers in
            // 0.3 s.
            P2PClient.BeaconPassBudget = TimeSpan.FromSeconds(2);
            P2PClient.BeaconCallTimeout = TimeSpan.FromSeconds(3);
            const string host = "203.0.113.60";
            var connection = new HubConnectionBuilder().WithBoundedReplies()
                .WithUrl($"http://127.0.0.1:{_beacon.Port}/beacon", options => options.StayAtItsHost()).Build();
            await connection.StartAsync();
            Globals.Beacon[host] = new BeaconNodeInfo { Connection = connection, IPAddress = host, Beacons = FakeBeacon.BeaconAt(host) };
            Globals.Beacons[host] = FakeBeacon.BeaconAt(host);
            try
            {
                var (sender, senderContract) = Queued(host, accepted: true, Enumerable.Range(0, 40).Select(i => $"a{i}.png").ToArray());
                var (honest, honestContract) = Queued(host, accepted: true, "art.png");
                _beacon.Delay = (method, data) => method != "BeaconIsFileReady" ? TimeSpan.Zero
                    : data.Contains(honestContract) ? TimeSpan.FromSeconds(0.3) : TimeSpan.FromMilliseconds(45);
                _beacon.Answers = (method, data) => !(method == "BeaconIsFileReady" && data.Contains(senderContract));

                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));

                Assert.Equal(1, Row(sender).Attempts);
                Assert.Equal(0, Row(honest).Attempts);
                Assert.False(Row(honest).IsDownloaded);

                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));

                Assert.True(Row(honest).IsDownloaded);
            }
            finally
            {
                Globals.Beacon.TryRemove(host, out _);
                Globals.Beacons.TryRemove(host, out _);
                await connection.DisposeAsync();
            }
        }

        [Fact]
        public async Task AnNftWhoseOwnAssetsUseUpItsBeaconsTime_DoesNotKeepALaterDownloadFromBeingReached()
        {
            // A pass of 3 s gives downloads 2 s. The first NFT names twenty assets, each read in 0.3 s from its beacon, which
            // has 2 s of the pass: its own reads use the download stage up. Another sender's download, from a beacon of its
            // own, is queued after it.
            var priorTotal = P2PClient.BeaconPassTotal;
            P2PClient.BeaconPassTotal = TimeSpan.FromSeconds(3);
            P2PClient.BeaconPassBudget = TimeSpan.FromSeconds(2);
            P2PClient.BeaconCallTimeout = TimeSpan.FromSeconds(3);
            const string bigHost = "203.0.113.70", otherHost = "203.0.113.71";
            var connections = new List<HubConnection>();
            try
            {
                foreach (var host in new[] { bigHost, otherHost })
                {
                    var connection = new HubConnectionBuilder().WithBoundedReplies()
                        .WithUrl($"http://127.0.0.1:{_beacon.Port}/beacon", options => options.StayAtItsHost()).Build();
                    await connection.StartAsync();
                    connections.Add(connection);
                    Globals.Beacon[host] = new BeaconNodeInfo { Connection = connection, IPAddress = host, Beacons = FakeBeacon.BeaconAt(host) };
                    Globals.Beacons[host] = FakeBeacon.BeaconAt(host);
                }
                var (big, _) = Queued(bigHost, accepted: true, Enumerable.Range(0, 20).Select(i => $"a{i}.png").ToArray());
                var (other, _) = Queued(otherHost, accepted: true, "art.png");
                _files.Delay = host => host == bigHost ? TimeSpan.FromSeconds(0.3) : TimeSpan.Zero;

                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(Row(big).IsDownloaded);
                var otherFirstPass = Row(other).IsDownloaded;

                await ClientCallService.DownloadAcceptedAssetsAsync(Queue(), DateTime.UtcNow.AddDays(1)).WaitAsync(TimeSpan.FromSeconds(30));

                // Reached in the first pass or, at the latest, ahead of the first NFT in the next.
                Assert.True(otherFirstPass || Row(other).IsDownloaded, "the later download was not reached in two passes");
            }
            finally
            {
                P2PClient.BeaconPassTotal = priorTotal;
                foreach (var host in new[] { bigHost, otherHost }) { Globals.Beacon.TryRemove(host, out _); Globals.Beacons.TryRemove(host, out _); }
                foreach (var connection in connections) await connection.DisposeAsync();
            }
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
