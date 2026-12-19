using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Beacon;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Every NFT sent to a node names assets for it to download, so what it keeps of them together is bounded: a download
    /// that would take the node's asset folder past NFTAssetStorageMaxMB, or leave the disk with less free space than the
    /// floor, is refused and leaves no file; downloads within the bound are saved as before. Driven through
    /// BeaconClient.Receive_New, the one place a downloaded asset is written.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftAssetStorageBoundTests : IDisposable
    {
        private const long MiB = 1024 * 1024;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly HttpClient _priorClient = BeaconClient.AssetDownloadClient;
        private readonly long _priorMaxStored = BeaconClient.MaxStoredAssetBytes;
        private readonly long _priorMinFree = BeaconClient.MinFreeDiskBytes;
        private readonly TimeSpan _priorRecountEvery = AssetStorage.RecountEvery;
        private readonly Func<string, long> _priorFreeDisk = AssetStorage.FreeDiskBytes;
        // The disk's free space as the count reads it: fixed, so no test depends on what else is writing to the disk.
        private long _freeDisk = 1L << 40;
        private readonly Beacon _beacon = new();

        /// <summary>Stands in for the beacon: answers with a body of the asked length and counts requests and bytes read.</summary>
        private sealed class Beacon : HttpMessageHandler
        {
            public long Length = 3;
            public bool Announced = true;
            public bool Slow;           // each read waits a moment, so downloads running at once interleave
            public int Requests;
            public long Served;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new Body(this, Length, Announced) });
            }
        }

        private sealed class Body : HttpContent
        {
            private readonly Beacon _beacon;
            private readonly long _length;
            private readonly bool _announced;
            public Body(Beacon beacon, long length, bool announced) { _beacon = beacon; _length = length; _announced = announced; }
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Reader(this));
            protected override bool TryComputeLength(out long length) { length = _length; return _announced; }

            private sealed class Reader : Stream
            {
                private readonly Body _body;
                private long _at;
                public Reader(Body body) => _body = body;
                public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                {
                    if (_body._beacon.Slow) await Task.Delay(1, cancellationToken);
                    var n = (int)Math.Min(buffer.Length, _body._length - _at);
                    buffer.Span.Slice(0, n).Fill((byte)'a');
                    _at += n;
                    Interlocked.Add(ref _body._beacon.Served, n);
                    return n;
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

        public NftAssetStorageBoundTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"assetbound_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            BeaconClient.AssetDownloadClient = new HttpClient(_beacon);
            AssetStorage.FreeDiskBytes = _ => _freeDisk;
            AssetStorage.ForgetCount();
        }

        public void Dispose()
        {
            BeaconClient.AssetDownloadClient = _priorClient;
            BeaconClient.MaxStoredAssetBytes = _priorMaxStored;
            BeaconClient.MinFreeDiskBytes = _priorMinFree;
            AssetStorage.RecountEvery = _priorRecountEvery;
            AssetStorage.FreeDiskBytes = _priorFreeDisk;
            AssetStorage.ForgetCount();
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

        /// <summary>The folder every contract's asset folder is in, and what it holds now as the count counts it.</summary>
        private string AssetsFolder()
        {
            var contractFolder = Path.GetDirectoryName(NFTAssetFileUtility.CreateNFTAssetPath("x", Contract()))!;
            return Path.GetDirectoryName(contractFolder)!;
        }
        private long StoredNow() => AssetStorage.Counted(AssetsFolder());

        private async Task<(BeaconResponse Answer, string Path)> Download(long length, bool announced = true, string? contract = null, string name = "art.png")
        {
            _beacon.Length = length;
            _beacon.Announced = announced;
            _beacon.Served = 0;
            contract ??= Contract();
            var answer = await BeaconClient.Receive_New(name, "203.0.113.9", 13338, contract);
            NFTAssetFileUtility.TryResolveAssetPath(name, contract, false, out var path);
            return (answer, path);
        }

        private static void AssertRefusedForRoom(BeaconResponse answer, string path)
        {
            Assert.Equal(-1, answer.Status);
            Assert.Contains("asset storage is full", answer.Description);
            Assert.False(File.Exists(path));
            var folder = Path.GetDirectoryName(path)!;
            if (Directory.Exists(folder))
                Assert.Empty(Directory.GetFiles(folder, "*", SearchOption.AllDirectories)); // no partial file either
        }

        [Fact]
        public void TheBoundsANodeStartsWith_Are2GiBOfAssets_And1GiBOfFreeDisk()
        {
            Assert.Equal(2048, BeaconClient.DefaultStoredAssetMB);
            Assert.Equal(2048 * MiB, _priorMaxStored);
            Assert.Equal(1024 * MiB, BeaconClient.MinFreeDiskBytes);
            Assert.Equal(2048, new Config.Config().NFTAssetStorageMaxMB);
        }

        [Fact]
        public async Task NFTsSentOneAfterAnother_StopBeingDownloaded_AtTheAssetFolderBound()
        {
            BeaconClient.MinFreeDiskBytes = 0;
            // Room for three and a half assets of 4 MiB beside what the folder already holds.
            BeaconClient.MaxStoredAssetBytes = StoredNow() + 14 * MiB;

            var results = new List<(BeaconResponse Answer, string Path)>();
            for (var i = 0; i < 5; i++)
                results.Add(await Download(4 * MiB));

            foreach (var (answer, path) in results.Take(3))
            {
                Assert.Equal(1, answer.Status);
                Assert.Equal(4 * MiB, new FileInfo(path).Length);
            }
            foreach (var (answer, path) in results.Skip(3))
                AssertRefusedForRoom(answer, path);
        }

        [Fact]
        public async Task AnAssetAnnouncedAsLongerThanTheRoomLeft_IsRefusedUnread()
        {
            BeaconClient.MinFreeDiskBytes = 0;
            BeaconClient.MaxStoredAssetBytes = StoredNow() + 1 * MiB;

            var (answer, path) = await Download(8 * MiB, announced: true);

            AssertRefusedForRoom(answer, path);
            Assert.Equal(0, _beacon.Served);
        }

        [Fact]
        public async Task AnAssetThatRunsPastTheRoomLeftWithoutSayingSo_IsStoppedThere_AndItsPartialFileDeleted()
        {
            BeaconClient.MinFreeDiskBytes = 0;
            BeaconClient.MaxStoredAssetBytes = StoredNow() + 1 * MiB;

            var (answer, path) = await Download(50 * MiB, announced: false);

            AssertRefusedForRoom(answer, path);
            Assert.True(_beacon.Served < 4 * MiB, $"{_beacon.Served} bytes were read from the beacon");
        }

        [Fact]
        public async Task WhenTheAssetFolderIsFull_TheBeaconIsNotAsked()
        {
            BeaconClient.MinFreeDiskBytes = 0;
            BeaconClient.MaxStoredAssetBytes = 0;

            var (answer, path) = await Download(3);

            AssertRefusedForRoom(answer, path);
            Assert.Equal(0, _beacon.Requests);
            Assert.False(Directory.Exists(Path.GetDirectoryName(path)), "a refused download made its contract's folder");
        }

        [Fact]
        public async Task ADownloadThatWouldLeaveTooLittleFreeDisk_IsRefused_HoweverMuchTheFolderBoundAllows()
        {
            BeaconClient.MaxStoredAssetBytes = long.MaxValue / 4;
            BeaconClient.MinFreeDiskBytes = _freeDisk + 64 * MiB;

            var (answer, path) = await Download(3);

            AssertRefusedForRoom(answer, path);
            Assert.Equal(0, _beacon.Requests);
        }

        [Theory]
        [InlineData(true, 4)]
        [InlineData(false, 4)]
        [InlineData(true, 2)]
        [InlineData(false, 2)]
        public async Task AnAssetLongerThanTheFreeSpaceAboveTheFloor_IsRefused_ThoughSomeRoomIsLeft(bool announced, int assetMiB)
        {
            BeaconClient.MaxStoredAssetBytes = long.MaxValue / 4;
            // 1 MiB of free space above the floor; the asset is longer.
            BeaconClient.MinFreeDiskBytes = _freeDisk - 1 * MiB;

            var (answer, path) = await Download(assetMiB * MiB, announced);

            AssertRefusedForRoom(answer, path);
            if (announced)
                Assert.Equal(0, _beacon.Served);
        }

        /// <summary>
        /// Each file and folder fills the bound by what it occupies on disk, at least one entry, not by its length: many
        /// empty or tiny assets stop at the bound as a few long ones do. The assets that fit are saved whole.
        /// </summary>
        [Theory]
        [InlineData(0L)]
        [InlineData(1L)]
        [InlineData(100L)]
        public async Task ManyEmptyOrTinyAssets_FillTheBoundByWhatTheyOccupy_AndStopThere(long length)
        {
            BeaconClient.MinFreeDiskBytes = 0;
            BeaconClient.MaxStoredAssetBytes = StoredNow() + 1 * MiB;
            var contract = Contract();

            var answers = new List<(BeaconResponse Answer, string Path)>();
            for (var i = 0; i < 100; i++)
                answers.Add(await Download(length, contract: contract, name: $"a{i}.png"));

            // 1 MiB is 64 entries: the contract's folder and 63 assets (a few fewer if something else writes to the
            // node's asset folder meanwhile). Those that fit come first, and every one after them is refused.
            var fits = answers.TakeWhile(a => a.Answer.Status == 1).Count();
            Assert.InRange(fits, (int)(1 * MiB / AssetStorage.EntryBytes) - 4, (int)(1 * MiB / AssetStorage.EntryBytes) - 1);
            foreach (var (answer, path) in answers.Take(fits))
            {
                Assert.Equal(1, answer.Status);
                Assert.Equal(length, new FileInfo(path).Length);
            }
            foreach (var (answer, path) in answers.Skip(fits))
            {
                Assert.Equal(-1, answer.Status);
                Assert.Contains("asset storage is full", answer.Description);
                Assert.False(File.Exists(path));
            }
            Assert.Equal(fits, Directory.GetFiles(Path.GetDirectoryName(answers[0].Path)!, "*", SearchOption.AllDirectories).Length); // no partial file either
            Assert.True(StoredNow() <= BeaconClient.MaxStoredAssetBytes + AssetStorage.EntryBytes); // the folder StoredNow makes
        }

        /// <summary>
        /// An owner's request to the beacon for its assets checks their names and makes no folder: the folder is made by the
        /// download that saves an asset in it, once there is room.
        /// </summary>
        [Fact]
        public async Task AnAssetDownloadRequest_MakesNoAssetFolder_AndStillRefusesAnUnsafeName()
        {
            DbContext.Initialize();
            try
            {
                BeaconReference.SaveBeaconReference(new BeaconReference { Reference = "test-reference", CreateDate = DateTime.UtcNow });
                var contract = Contract();
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = contract, OwnerAddress = "xTestOwner" });

                await P2PClient.BeaconDownloadRequest(new List<string>(), new List<string> { "art.png", "notes.txt" }, contract, preSigned: "signed");

                NFTAssetFileUtility.TryResolveAssetPath("art.png", contract, false, out var path);
                Assert.False(Directory.Exists(Path.GetDirectoryName(path)), "the request made the contract's asset folder");
                await Assert.ThrowsAsync<ArgumentException>(() => P2PClient.BeaconDownloadRequest(new List<string>(), new List<string> { "../art.png" }, contract, preSigned: "signed"));
            }
            finally { try { DbContext.CloseDB(); } catch { } }
        }

        [Theory]
        [InlineData(0L, 16 * 1024L)]
        [InlineData(1L, 16 * 1024L)]
        [InlineData(16 * 1024L, 16 * 1024L)]
        [InlineData(16 * 1024L + 1, 20 * 1024L)]
        [InlineData(4 * 1024 * 1024L, 4 * 1024 * 1024L)]
        public void AFile_IsCountedAtItsWholeBlocks_AndAtLeastOneEntry(long length, long counted) =>
            Assert.Equal(counted, AssetStorage.Occupied(length));

        /// <summary>
        /// The disk's free space is read again at each download, so files that fill the disk faster than they are counted
        /// (a file system with larger blocks, another program) cannot take it past the floor between two readings.
        /// </summary>
        [Fact]
        public async Task TheFreeDisk_IsReadAgainAtEachDownload()
        {
            BeaconClient.MaxStoredAssetBytes = long.MaxValue / 4;
            BeaconClient.MinFreeDiskBytes = _freeDisk - 64 * MiB;

            Assert.Equal(1, (await Download(3)).Answer.Status);

            // The disk fills by other means to just above the floor: less than the next asset's entries.
            _freeDisk = BeaconClient.MinFreeDiskBytes + AssetStorage.EntryBytes;
            var (answer, path) = await Download(3);
            AssertRefusedForRoom(answer, path);
            Assert.Equal(1, _beacon.Requests);

            // Freed again, the next download is kept.
            _freeDisk = BeaconClient.MinFreeDiskBytes + 64 * MiB;
            Assert.Equal(1, (await Download(3)).Answer.Status);
        }

        [Fact]
        public async Task AnAssetWithinTheBounds_IsSavedWhole()
        {
            BeaconClient.MinFreeDiskBytes = 0;
            BeaconClient.MaxStoredAssetBytes = StoredNow() + 64 * MiB;

            var (answer, path) = await Download(2 * MiB, announced: false);

            Assert.Equal(1, answer.Status);
            Assert.Equal(2 * MiB, new FileInfo(path).Length);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DownloadsRunningAtOnce_TogetherKeepNoMoreThanTheBound(bool announced)
        {
            BeaconClient.MinFreeDiskBytes = 0;
            // Room for three and a half assets of 4 MiB; eight are downloaded at once, each read interleaved with the others.
            BeaconClient.MaxStoredAssetBytes = StoredNow() + 14 * MiB;
            _beacon.Length = 4 * MiB;
            _beacon.Announced = announced;
            _beacon.Slow = true;

            var contracts = Enumerable.Range(0, 8).Select(_ => Contract()).ToList();
            var answers = await Task.WhenAll(contracts.Select(c => BeaconClient.Receive_New("art.png", "203.0.113.9", 13338, c)));
            var paths = contracts.Select(c => NFTAssetFileUtility.CreateNFTAssetPath("art.png", c)).ToList();

            var saved = paths.Where(File.Exists).ToList();
            Assert.InRange(saved.Count, 0, 3); // without announced lengths, interleaved downloads may share the room so none finishes
            Assert.All(saved, p => Assert.Equal(4 * MiB, new FileInfo(p).Length));
            Assert.Equal(saved.Count, answers.Count(a => a.Status == 1));
            for (var i = 0; i < paths.Count; i++)
                if (answers[i].Status != 1)
                    AssertRefusedForRoom(answers[i], paths[i]);

            // What the refused downloads took is given back: the room left after the saved ones is still there.
            _beacon.Slow = false;
            var left = 14 * MiB - saved.Count * 4 * MiB;
            var (answer, path) = await Download(left - MiB);
            Assert.Equal(1, answer.Status);
            Assert.True(File.Exists(path));
        }

        [Fact]
        public async Task TheFolderIsCountedOnce_AndAgainAfterAWhile_SoFilesWrittenOtherwiseAreCountedToo()
        {
            BeaconClient.MinFreeDiskBytes = 0;
            BeaconClient.MaxStoredAssetBytes = StoredNow() + 8 * MiB;

            Assert.Equal(1, (await Download(2 * MiB)).Answer.Status);

            // A file the download path did not write (a thumbnail, a shop's file) appears in the folder.
            var other = NFTAssetFileUtility.CreateNFTAssetPath("thumb.jpg", Contract());
            File.WriteAllBytes(other, new byte[5 * MiB]);

            // The next download is judged on the count already taken, not a new walk of the folder: 2 + 2 of 8 MiB.
            Assert.Equal(1, (await Download(2 * MiB)).Answer.Status);

            // Once the count is due again the file is in it: 2 + 5 + 2 + 2 is past 8 MiB.
            AssetStorage.RecountEvery = TimeSpan.Zero;
            var (answer, path) = await Download(2 * MiB);
            AssertRefusedForRoom(answer, path);
        }

        [Theory]
        [InlineData(null, 2048L)]
        [InlineData("NFTAssetStorageMaxMB=10", 10L)]
        [InlineData("NFTAssetStorageMaxMB=8192", 8192L)]
        public void TheFolderBound_IsReadFromTheConfiguration(string? line, long expectedMB)
        {
            var lines = new List<string> { "Port=3338" };
            if (line != null) lines.Add(line);
            File.WriteAllLines(GetPathUtility.GetConfigPath() + "config.txt", lines);

            Assert.Equal(expectedMB, Config.Config.ReadConfigFile().NFTAssetStorageMaxMB);
        }
    }
}
