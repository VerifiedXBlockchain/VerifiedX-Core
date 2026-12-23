using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Beacon;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Which beacon this node's own upload connects to: a beacon saved because an NFT sent to this node named it is never
    /// tried for an upload, while a beacon the owner added is still tried first. Driven through
    /// <see cref="BeaconUtility.EstablishBeaconConnection"/> against a beacon hub on this machine; the addresses each
    /// connection is opened to are recorded in the order they are tried.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftUploadBeaconChoiceTests : IDisposable
    {
        private const string Here = "127.0.0.1";       // the beacon hub on this machine
        private const string Away = "203.0.113.9";     // an address nothing answers on
        private readonly FakeBeacon _beacon = new();
        private readonly string _dbPath;
        private readonly LiteDatabase? _priorBeaconDb = DbContext.DB_Beacon;
        private readonly Beacons? _priorSelf = Globals.SelfBeacon;
        private readonly KeyValuePair<string, Beacons>[] _priorBeacons = Globals.Beacons.ToArray();
        private readonly ConcurrentQueue<string> _tried = new();

        public NftUploadBeaconChoiceTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"upload_beacons_{Guid.NewGuid():N}.db");
            DbContext.DB_Beacon = new LiteDatabase(new ConnectionString { Filename = _dbPath, Connection = ConnectionType.Direct });
            Globals.SelfBeacon = null;
            Globals.Beacons.Clear();
            P2PClient.BeaconConnectTimeout = TimeSpan.FromSeconds(1);
            P2PClient.BeaconHostRule = options => { _tried.Enqueue(options.Url!.Host); options.StayAtItsHost(); };
        }

        public void Dispose()
        {
            _beacon.Dispose();
            Globals.Beacons.Clear();
            foreach (var entry in _priorBeacons) Globals.Beacons[entry.Key] = entry.Value;
            Globals.SelfBeacon = _priorSelf;
            try { DbContext.DB_Beacon?.Dispose(); } catch { }
            DbContext.DB_Beacon = _priorBeaconDb!;
            try { File.Delete(_dbPath); } catch { }
        }

        private void AddDefault(string host) =>
            Globals.Beacons[host] = new Beacons { IPAddress = host, Name = "default", BeaconUID = "default-" + host, Port = _beacon.Port, DefaultBeacon = true, Region = 1 };

        private static string? Connected() => Globals.Beacon.Values.Where(x => x.IsConnected).Select(x => x.IPAddress).SingleOrDefault();

        /// <summary>The addresses the upload's connection was opened to, in order.</summary>
        private async Task<string[]> Upload()
        {
            _tried.Clear();
            Assert.True(await BeaconUtility.EstablishBeaconConnection(true, false));
            return _tried.ToArray();
        }

        [Fact]
        public async Task A_beacon_saved_for_an_nfts_download_is_not_tried_for_an_upload_while_a_default_answers()
        {
            AddDefault(Here);
            await P2PClient.BeaconFileReadyCheck("sc:1", "art.png", FakeBeacon.LocatorOf(Away));
            Assert.True(Globals.Beacons[Away].Learned);
            Assert.True(Beacons.GetBeacons()!.FindOne(x => x.IPAddress == Away).Learned);

            Assert.Equal(new[] { Here }, await Upload());
            Assert.Equal(Here, Connected());
        }

        [Fact]
        public async Task Each_route_that_saves_an_nfts_beacon_marks_it_as_saved_for_that_nft()
        {
            await P2PClient.BeaconFileIsReady("sc:1", "art.png", FakeBeacon.LocatorOf(Away));
            Assert.True(Globals.Beacons.TryRemove(Away, out var first) && first.Learned);
            Beacons.GetBeacons()!.DeleteAll();

            await P2PClient.BeaconFileIsDownloaded("sc:1", "art.png", FakeBeacon.LocatorOf(Away));
            Assert.True(Globals.Beacons.TryRemove(Away, out var second) && second.Learned);
            Assert.True(Beacons.GetBeacons()!.FindOne(x => x.IPAddress == Away).Learned);
        }

        [Fact]
        public async Task A_beacon_saved_for_an_nft_before_the_flag_existed_is_not_tried_either()
        {
            AddDefault(Here);
            // The values the download path has always given a beacon it saves; no Learned flag.
            Globals.Beacons[Away] = new Beacons
            {
                IPAddress = Away, Name = "test", BeaconUID = "test", Port = _beacon.Port, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2,
                BeaconLocator = FakeBeacon.LocatorOf(Away),
            };

            Assert.Equal(new[] { Here }, await Upload());
        }

        [Fact]
        public async Task A_beacon_saved_for_an_nft_is_not_used_for_an_upload_even_when_no_default_answers()
        {
            AddDefault(Away);
            Assert.True(await P2PClient.BeaconFileReadyCheck("sc:1", "art.png", FakeBeacon.LocatorOf(Here)));

            _tried.Clear();
            Assert.False(await BeaconUtility.EstablishBeaconConnection(true, false));
            Assert.Equal(new[] { Away }, _tried.ToArray());
            Assert.Null(Connected());
        }

        [Fact]
        public async Task A_beacon_the_owner_added_is_still_tried_before_the_defaults()
        {
            AddDefault(Away);
            new BCV1Controller().AddBeacon("mine", Here, _beacon.Port);
            Assert.False(Globals.Beacons[Here].Learned);

            Assert.Equal(new[] { Here }, await Upload());
            Assert.Equal(Here, Connected());
        }

        [Fact]
        public async Task A_beacon_an_nft_named_that_the_owner_then_adds_is_the_owners()
        {
            AddDefault(Away);
            Assert.True(await P2PClient.BeaconFileReadyCheck("sc:1", "art.png", FakeBeacon.LocatorOf(Here)));
            new BCV1Controller().AddBeacon("mine", Here, _beacon.Port);
            Assert.False(Beacons.GetBeacons()!.FindOne(x => x.IPAddress == Here).Learned);

            Assert.Equal(new[] { Here }, await Upload());
        }
    }

    /// <summary>
    /// The upload of an asset to a beacon (<see cref="BeaconClient.Send_New"/>) uses only the status of the beacon's
    /// answer: none of the answer's body is read, and none of it is written to the console.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftUploadAnswerTests : IDisposable
    {
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly TextWriter _priorConsole = Console.Out;
        private readonly string _file = Path.Combine(Path.GetTempPath(), $"upload_{Guid.NewGuid():N}.png");

        public NftUploadAnswerTests() => File.WriteAllBytes(_file, new byte[] { 1, 2, 3, 4 });

        public void Dispose()
        {
            Console.SetOut(_priorConsole);
            Globals.HttpClientFactory = _priorFactory;
            try { File.Delete(_file); } catch { }
        }

        /// <summary>A body of <see cref="Size"/> bytes, made as it is read, counting what is read of it.</summary>
        private sealed class CountedBody : Stream
        {
            public long Size = 64L * 1024 * 1024;
            public long ReadBytes;
            public override int Read(byte[] buffer, int offset, int count)
            {
                var n = (int)Math.Min(count, Size - ReadBytes);
                if (n <= 0) return 0;
                Array.Fill(buffer, (byte)'x', offset, n);
                ReadBytes += n;
                return n;
            }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => ReadBytes; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class Beacon : HttpMessageHandler
        {
            public HttpStatusCode Status = HttpStatusCode.OK;
            public readonly CountedBody Body = new();
            public int Uploads;
            public long UploadBytes;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                Interlocked.Increment(ref Uploads);
                UploadBytes = (await request.Content!.ReadAsByteArrayAsync(cancel)).Length;
                return new HttpResponseMessage(Status) { Content = new StreamContent(Body) };
            }
        }

        private sealed class Factory : IHttpClientFactory
        {
            private readonly HttpMessageHandler _handler;
            public Factory(HttpMessageHandler handler) => _handler = handler;
            public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
        }

        private async Task<(BeaconResponse Answer, string Console)> Upload(Beacon beacon)
        {
            Globals.HttpClientFactory = new Factory(beacon);
            var console = new StringWriter();
            Console.SetOut(console);
            try { return (await BeaconClient.Send_New(_file, "203.0.113.9", 80, "sc:1"), console.ToString()); }
            finally { Console.SetOut(_priorConsole); }
        }

        [Fact]
        public async Task A_successful_upload_reads_none_of_the_beacons_answer()
        {
            var beacon = new Beacon();

            var (answer, console) = await Upload(beacon);

            Assert.Equal(1, answer.Status);
            Assert.Equal(1, beacon.Uploads);
            Assert.True(beacon.UploadBytes > 4);
            Assert.Equal(0, beacon.Body.ReadBytes);
            Assert.DoesNotContain("xxxx", console);
        }

        [Fact]
        public async Task A_refused_upload_reads_none_of_the_beacons_answer()
        {
            var beacon = new Beacon { Status = HttpStatusCode.InternalServerError };

            var (answer, console) = await Upload(beacon);

            Assert.Equal(-1, answer.Status);
            Assert.Equal(0, beacon.Body.ReadBytes);
            Assert.DoesNotContain("xxxx", console);
        }
    }
}
