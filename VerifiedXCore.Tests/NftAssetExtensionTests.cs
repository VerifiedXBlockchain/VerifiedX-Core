using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Beacon;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node that receives an NFT downloads its asset files only when the file's extension is not on the reject list,
    /// whatever case the extension is written in, and the list a new install starts with names the file types the
    /// desktop systems run when opened. Driven through the download itself (BeaconClient.Receive_New) with the list a
    /// default configuration builds.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftAssetExtensionTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly ConcurrentBag<string> _priorRejected = Globals.RejectAssetExtensionTypes;
        private readonly HttpClient _priorClient = BeaconClient.AssetDownloadClient;
        // Downloads here are judged on what they are, not on room: the asset folder and the disk are the machine's own.
        private readonly long _priorMaxStored = BeaconClient.MaxStoredAssetBytes;
        private readonly long _priorMinFree = BeaconClient.MinFreeDiskBytes;
        private readonly Beacon _beacon = new();

        /// <summary>Stands in for the beacon: answers every request with a small file and counts the requests.</summary>
        private sealed class Beacon : HttpMessageHandler
        {
            public int Requests;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 }) });
            }
        }

        public NftAssetExtensionTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"assetext_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            // The reject list of a node with no list of its own in its configuration.
            File.WriteAllLines(GetPathUtility.GetConfigPath() + "config.txt", new[] { "Port=3338" });
            Globals.RejectAssetExtensionTypes = new ConcurrentBag<string>(Config.Config.ReadConfigFile().RejectAssetExtensionTypes);
            BeaconClient.AssetDownloadClient = new HttpClient(_beacon);
            BeaconClient.MaxStoredAssetBytes = long.MaxValue / 4;
            BeaconClient.MinFreeDiskBytes = 0;
        }

        public void Dispose()
        {
            BeaconClient.AssetDownloadClient = _priorClient;
            BeaconClient.MaxStoredAssetBytes = _priorMaxStored;
            BeaconClient.MinFreeDiskBytes = _priorMinFree;
            Globals.RejectAssetExtensionTypes = _priorRejected;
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


        [Theory]
        [InlineData("sample.exe")]
        [InlineData("sample.EXE")]
        [InlineData("sample.Exe")]
        [InlineData("sample.hta")]
        [InlineData("sample.HTA")]
        [InlineData("sample.terminal")]
        [InlineData("sample.TERMINAL")]
        [InlineData("sample.command")]
        [InlineData("sample.pkg")]
        [InlineData("sample.exe.")]
        [InlineData("sample")]
        public async Task FileOfARejectedType_IsNotDownloaded_AndTheBeaconIsNeverAsked(string fileName)
        {
            var contract = Contract();

            var answer = await BeaconClient.Receive_New(fileName, "203.0.113.9", 13338, contract);

            Assert.Equal(-1, answer.Status);
            Assert.Equal("Bad Extension Type", answer.Description);
            Assert.Equal(0, _beacon.Requests);
            Assert.Empty(Directory.EnumerateFiles(_tempRoot, "sample*", SearchOption.AllDirectories));
        }

        [Theory]
        [InlineData("art.png")]
        [InlineData("art.PNG")]
        [InlineData("clip.mp4")]
        [InlineData("notes.txt")]
        public async Task FileOfAnOrdinaryType_IsDownloadedAndSaved(string fileName)
        {
            var contract = Contract();

            var answer = await BeaconClient.Receive_New(fileName, "203.0.113.9", 13338, contract);

            Assert.Equal(1, answer.Status);
            Assert.Equal(1, _beacon.Requests);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(NFTAssetFileUtility.CreateNFTAssetPath(fileName, contract)));
        }

        [Fact]
        public void DefaultRejectList_NamesWhatTheDesktopSystemsRunWhenOpened()
        {
            foreach (var type in new[] { ".exe", ".hta", ".terminal", ".command", ".tool", ".workflow", ".action", ".pkg", ".mpkg", ".dmg", ".inetloc", ".fileloc", ".desktop" })
                Assert.Contains(type, Globals.RejectAssetExtensionTypes);
        }

        [Fact]
        public void TypeAllowedByTheOperator_IsDownloadedInAnyCase()
        {
            File.WriteAllLines(GetPathUtility.GetConfigPath() + "config.txt", new[] { "Port=3338", "AllowedExtensionsTypes=.ZIP" });
            Globals.RejectAssetExtensionTypes = new ConcurrentBag<string>(Config.Config.ReadConfigFile().RejectAssetExtensionTypes);

            Assert.True(BeaconPaths.ExtensionAllowed("bundle.zip"));
            Assert.True(BeaconPaths.ExtensionAllowed("bundle.Zip"));
            Assert.False(BeaconPaths.ExtensionAllowed("bundle.rar"));
        }
    }
}
