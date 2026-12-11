using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Beacon;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node downloads a received NFT's assets without being asked, and a wallet then displays them. A WebP image is
    /// kept only in its plain lossy form; the lossless, alpha, animated and extended forms are not written to disk,
    /// whatever the file is called. Every other file is saved as it arrives. Driven through BeaconClient.Receive_New.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftAssetWebPTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly HttpClient _priorClient = BeaconClient.AssetDownloadClient;
        private readonly long _priorMaxAssetBytes = BeaconClient.MaxAssetBytes;
        // Downloads here are judged on what they are, not on room: the asset folder and the disk are the machine's own.
        private readonly long _priorMaxStored = BeaconClient.MaxStoredAssetBytes;
        private readonly long _priorMinFree = BeaconClient.MinFreeDiskBytes;
        private byte[] _file = Array.Empty<byte>();

        private sealed class Beacon : HttpMessageHandler
        {
            private readonly Func<byte[]> _file;
            public Beacon(Func<byte[]> file) => _file = file;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_file()) });
        }

        public NftAssetWebPTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"assetwebp_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            BeaconClient.AssetDownloadClient = new HttpClient(new Beacon(() => _file));
            BeaconClient.MaxStoredAssetBytes = long.MaxValue / 4;
            BeaconClient.MinFreeDiskBytes = 0;
        }

        public void Dispose()
        {
            BeaconClient.AssetDownloadClient = _priorClient;
            BeaconClient.MaxAssetBytes = _priorMaxAssetBytes;
            BeaconClient.MaxStoredAssetBytes = _priorMaxStored;
            BeaconClient.MinFreeDiskBytes = _priorMinFree;
            Globals.CustomPath = _priorCustomPath;
            RemoveContractFolders();
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // The asset folder is under the node's own data folder whatever CustomPath says, so each contract a test
        // makes up is remembered and its folder removed afterwards.
        private readonly List<string> _contracts = new();
        private string Contract()
        {
            var contract = Guid.NewGuid().ToString("N") + ":1790000000";
            _contracts.Add(contract);
            return contract;
        }
        private void RemoveContractFolders()
        {
            foreach (var contract in _contracts)
            {
                if (!NFTAssetFileUtility.TryResolveAssetPath("x", contract, false, out var path)) continue;
                try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
            }
        }

        /// <summary>A RIFF/WEBP file whose first chunk is <paramref name="chunk"/>, followed by some payload.</summary>
        private static byte[] WebP(string chunk, int payload = 64)
        {
            var body = Encoding.ASCII.GetBytes("WEBP" + chunk).Concat(BitConverter.GetBytes(payload)).Concat(Enumerable.Repeat((byte)0x2f, payload)).ToArray();
            return Encoding.ASCII.GetBytes("RIFF").Concat(BitConverter.GetBytes(body.Length)).Concat(body).ToArray();
        }

        private async Task<(BeaconResponse Answer, string Path)> Download(string fileName, byte[] file)
        {
            _file = file;
            var contract = Contract();
            var answer = await BeaconClient.Receive_New(fileName, "203.0.113.9", 13338, contract);
            return (answer, NFTAssetFileUtility.CreateNFTAssetPath(fileName, contract));
        }

        [Theory]
        [InlineData("VP8L", "art.webp")]   // lossless
        [InlineData("VP8X", "art.webp")]   // extended: alpha, animation or lossless frames inside
        [InlineData("ALPH", "art.webp")]
        [InlineData("ANIM", "art.webp")]
        [InlineData("VP8L", "art.png")]    // a WebP under another name is still a WebP to whatever displays it
        [InlineData("VP8L", "art.WEBP")]
        [InlineData("VP8L", "notes.txt")]
        public async Task WebPThatIsNotPlainLossy_IsNotWritten(string firstChunk, string fileName)
        {
            var (answer, path) = await Download(fileName, WebP(firstChunk));

            Assert.Equal(-1, answer.Status);
            Assert.Contains("WebP", answer.Description);
            Assert.False(File.Exists(path));
        }

        /// <summary>A body that counts what is read from it.</summary>
        private sealed class CountingContent : HttpContent
        {
            private readonly byte[] _file;
            public long Served;
            public CountingContent(byte[] file) => _file = file;
            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                for (var at = 0; at < _file.Length; at += 4096)
                {
                    var n = Math.Min(4096, _file.Length - at);
                    await stream.WriteAsync(_file.AsMemory(at, n));
                    Served += n;
                }
            }
            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new CountingStream(this));
            protected override bool TryComputeLength(out long length) { length = _file.Length; return true; }

            private sealed class CountingStream : MemoryStream
            {
                private readonly CountingContent _owner;
                public CountingStream(CountingContent owner) : base(owner._file, writable: false) => _owner = owner;
                public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                {
                    var n = await base.ReadAsync(buffer, cancellationToken);
                    _owner.Served += n;
                    return n;
                }
            }
        }

        private sealed class CountingBeacon : HttpMessageHandler
        {
            public readonly CountingContent Content;
            public CountingBeacon(byte[] file) => Content = new CountingContent(file);
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Content });
        }

        [Fact]
        public async Task RefusedWebP_IsNotDownloadedPastItsFirstBytes()
        {
            var beacon = new CountingBeacon(WebP("VP8L", payload: 5_000_000));
            BeaconClient.AssetDownloadClient = new HttpClient(beacon);

            var answer = await BeaconClient.Receive_New("art.webp", "203.0.113.9", 13338, Contract());

            Assert.Equal(-1, answer.Status);
            Assert.True(beacon.Content.Served <= 16, $"{beacon.Content.Served} bytes were read from the beacon");
        }

        // ---------------------------------------------------------------- the longest asset a node downloads

        /// <summary>A body of a given length that says, or does not say, how long it is, and counts what is read from it.</summary>
        private sealed class LongBody : HttpContent
        {
            private readonly long _length;
            private readonly bool _announced;
            public long Served;
            public LongBody(long length, bool announced) { _length = length; _announced = announced; }
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Body(this));
            protected override bool TryComputeLength(out long length) { length = _length; return _announced; }

            private sealed class Body : Stream
            {
                private readonly LongBody _owner;
                public Body(LongBody owner) => _owner = owner;
                public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                {
                    var n = (int)Math.Min(buffer.Length, _owner._length - _owner.Served);
                    buffer.Span.Slice(0, n).Fill((byte)'a');
                    _owner.Served += n;
                    return ValueTask.FromResult(n);
                }
                public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
                public override bool CanRead => true;
                public override bool CanSeek => false;
                public override bool CanWrite => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
                public override void Flush() { }
                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            }
        }

        private sealed class LongBeacon : HttpMessageHandler
        {
            public readonly LongBody Body;
            public LongBeacon(long length, bool announced) => Body = new LongBody(length, announced);
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Body });
        }

        private async Task<(BeaconResponse Answer, string Path, LongBody Body)> DownloadOfLength(long length, bool announced)
        {
            var beacon = new LongBeacon(length, announced);
            BeaconClient.AssetDownloadClient = new HttpClient(beacon);
            var contract = Contract();
            var answer = await BeaconClient.Receive_New("film.bin", "203.0.113.9", 13338, contract);
            return (answer, NFTAssetFileUtility.CreateNFTAssetPath("film.bin", contract), beacon.Body);
        }

        private static void AssertNothingKept(string path)
        {
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*", SearchOption.AllDirectories)); // no partial file either
        }

        [Fact]
        public void TheLongestAssetANodeDownloads_IsWhatABeaconTakes()
        {
            Assert.Equal(152L * 1024 * 1024, BeaconClient.MaxAssetBytes);
        }

        [Fact]
        public async Task AnAssetAnnouncedAsLongerThanANodeDownloads_IsRefusedUnread()
        {
            BeaconClient.MaxAssetBytes = 1_000_000;

            var (answer, path, body) = await DownloadOfLength(BeaconClient.MaxAssetBytes + 1, announced: true);

            Assert.Equal(-1, answer.Status);
            Assert.Contains("longer than this node downloads", answer.Description);
            Assert.Equal(0, body.Served);
            AssertNothingKept(path);
        }

        [Fact]
        public async Task AnAssetThatRunsPastTheBoundWithoutSayingSo_IsStoppedThere_AndItsPartialFileDeleted()
        {
            BeaconClient.MaxAssetBytes = 1_000_000;

            // Fifty times the bound, sent without a length.
            var (answer, path, body) = await DownloadOfLength(50_000_000, announced: false);

            Assert.Equal(-1, answer.Status);
            Assert.Contains("longer than this node downloads", answer.Description);
            Assert.InRange(body.Served, BeaconClient.MaxAssetBytes + 1, BeaconClient.MaxAssetBytes + 200_000); // read no further than a buffer past the bound
            AssertNothingKept(path);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnAssetExactlyAsLongAsANodeDownloads_IsSaved(bool announced)
        {
            BeaconClient.MaxAssetBytes = 1_000_000;

            var (answer, path, _) = await DownloadOfLength(BeaconClient.MaxAssetBytes, announced);

            Assert.Equal(1, answer.Status);
            Assert.Equal(BeaconClient.MaxAssetBytes, new FileInfo(path).Length);
        }

        /// <summary>A body that gives its first bytes and then breaks off, or never gives another byte.</summary>
        private sealed class BrokenBody : HttpContent
        {
            private readonly byte[] _start;
            private readonly bool _stall;
            public BrokenBody(byte[] start, bool stall) { _start = start; _stall = stall; }
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new IOException("the connection broke off");
            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Body(_start, _stall));
            protected override bool TryComputeLength(out long length) { length = _start.Length + 1_000_000; return true; }

            private sealed class Body : MemoryStream
            {
                private readonly bool _stall;
                public Body(byte[] start, bool stall) : base(start, writable: false) => _stall = stall;
                public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                {
                    var n = await base.ReadAsync(buffer, cancellationToken);
                    if (n > 0) return n;
                    if (!_stall) throw new IOException("the connection broke off");
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return 0;
                }
                public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) => CopyAsync(destination, cancellationToken);
                private async Task CopyAsync(Stream destination, CancellationToken cancellationToken)
                {
                    var buffer = new byte[4096];
                    int n;
                    while ((n = await ReadAsync(buffer, cancellationToken)) > 0)
                        await destination.WriteAsync(buffer.AsMemory(0, n), cancellationToken);
                }
            }
        }

        private sealed class BrokenBeacon : HttpMessageHandler
        {
            private readonly bool _stall;
            public BrokenBeacon(bool stall) => _stall = stall;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new BrokenBody(Encoding.ASCII.GetBytes(new string('p', 3000)), _stall) });
        }

        [Theory]
        [InlineData(false)] // the connection breaks off part way
        [InlineData(true)]  // the beacon stops sending and holds the connection open
        public async Task DownloadThatDoesNotFinish_LeavesNoFile_AndEndsWithinTheClientsTimeout(bool stall)
        {
            BeaconClient.AssetDownloadClient = new HttpClient(new BrokenBeacon(stall)) { Timeout = TimeSpan.FromSeconds(2) };
            var contract = Contract();

            var download = BeaconClient.Receive_New("art.png", "203.0.113.9", 13338, contract);
            Assert.Same(download, await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(20))));

            Assert.Equal(-1, (await download).Status);
            var path = NFTAssetFileUtility.CreateNFTAssetPath("art.png", contract);
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!));

            // The asset is not taken for downloaded: the next try fetches it.
            _file = new byte[] { 1, 2, 3 };
            BeaconClient.AssetDownloadClient = new HttpClient(new Beacon(() => _file));
            Assert.Equal(1, (await BeaconClient.Receive_New("art.png", "203.0.113.9", 13338, contract)).Status);
            Assert.Equal(_file, File.ReadAllBytes(path));
        }

        [Fact]
        public async Task ADownload_TouchesNoOtherAssetOfTheContract_HoweverItIsNamed()
        {
            var contract = Contract();
            _file = new byte[] { 9, 9, 9 };
            Assert.Equal(1, (await BeaconClient.Receive_New("art.png.part", "203.0.113.9", 13338, contract)).Status);
            var other = NFTAssetFileUtility.CreateNFTAssetPath("art.png.part", contract);

            _file = new byte[] { 1, 2, 3 };
            Assert.Equal(1, (await BeaconClient.Receive_New("art.png", "203.0.113.9", 13338, contract)).Status);
            BeaconClient.AssetDownloadClient = new HttpClient(new BrokenBeacon(stall: false)) { Timeout = TimeSpan.FromSeconds(2) };
            Assert.Equal(-1, (await BeaconClient.Receive_New("art2.png", "203.0.113.9", 13338, contract)).Status);

            Assert.Equal(new byte[] { 9, 9, 9 }, File.ReadAllBytes(other));
            Assert.Equal(new[] { "art.png", "art.png.part" }, Directory.EnumerateFiles(Path.GetDirectoryName(other)!).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));
        }

        [Fact]
        public async Task AnAssetWhoseNameIsAsLongAsAFileNameMayBe_IsSaved()
        {
            var contract = Contract();
            var name = new string('a', 251) + ".png"; // 255 bytes: the most one file name holds on the usual file systems
            _file = new byte[] { 4, 5, 6 };

            Assert.Equal(1, (await BeaconClient.Receive_New(name, "203.0.113.9", 13338, contract)).Status);

            Assert.Equal(_file, File.ReadAllBytes(NFTAssetFileUtility.CreateNFTAssetPath(name, contract)));
        }

        [Fact]
        public async Task WebPCutShortBeforeItsFirstChunk_IsNotWritten()
        {
            var (answer, path) = await Download("art.webp", WebP("VP8 ").Take(14).ToArray());

            Assert.Equal(-1, answer.Status);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public async Task PlainLossyWebP_IsSavedWhole()
        {
            var file = WebP("VP8 ", payload: 200_000);

            var (answer, path) = await Download("art.webp", file);

            Assert.Equal(1, answer.Status);
            Assert.Equal(file, File.ReadAllBytes(path));
        }

        [Theory]
        [InlineData("art.png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 })]
        [InlineData("sound.wav", new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 4, 0, 0, 0, (byte)'W', (byte)'A', (byte)'V', (byte)'E', 1, 2, 3, 4, 5 })]
        [InlineData("tiny.txt", new byte[] { 1, 2, 3 })]
        [InlineData("empty.txt", new byte[0])]
        public async Task FileThatIsNotWebP_IsSavedAsItArrives(string fileName, byte[] file)
        {
            var (answer, path) = await Download(fileName, file);

            Assert.Equal(1, answer.Status);
            Assert.Equal(file, File.ReadAllBytes(path));
        }
    }
}
