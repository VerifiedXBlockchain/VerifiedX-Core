using System;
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
        }

        public void Dispose()
        {
            BeaconClient.AssetDownloadClient = _priorClient;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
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
            var contract = Guid.NewGuid().ToString("N") + ":1790000000";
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
