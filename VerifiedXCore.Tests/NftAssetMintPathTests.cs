using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A mint request names its contract's UID and its asset's file name, and both name files on this node: the
    /// asset folder and the saved contract source. Neither may lead out of the node's own folders, on the raw mint
    /// route or the local one.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftAssetMintPathTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string _outside;
        private readonly string _source;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public NftAssetMintPathTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"mintpath_{Guid.NewGuid():N}");
            _outside = Path.Combine(_tempRoot, "outside");
            Directory.CreateDirectory(_outside);
            _source = Path.Combine(_tempRoot, "upload.txt");
            File.WriteAllText(_source, "ssh-ed25519 AAAA planted");
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>Climbs from any folder to the file system's root, then down to the given folder.</summary>
        private static string Climb(string folder)
        {
            var root = Path.GetPathRoot(folder)!;
            var below = folder.Substring(root.Length).Replace('\\', '/').Replace(":", "");
            return string.Concat(Enumerable.Repeat("../", 40)) + below;
        }

        private string Mint(string? scUID, string assetName) => JsonConvert.SerializeObject(new
        {
            Name = "Path test",
            Description = "Path test",
            MinterAddress = "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC",
            MinterName = "tester",
            SmartContractUID = scUID,
            SmartContractAsset = new
            {
                AssetId = Guid.NewGuid(),
                AssetAuthorName = "tester",
                Name = assetName,
                Location = _source,
                Extension = Path.GetExtension(assetName),
                FileSize = new FileInfo(_source).Length,
            },
        });

        private bool AnythingOutside() => Directory.EnumerateFileSystemEntries(_outside, "*", SearchOption.AllDirectories).Any();

        [Fact]
        public async Task RawMint_AContractUidThatClimbsOutOfTheAssetFolder_WritesNothingThere()
        {
            Globals.CustomPath = ""; // the UID names the asset folder only on the default data path

            var answer = await new TXV1Controller().GetSCMintDeployData(Mint(Climb(_outside), "authorized_keys2"));

            Assert.False(AnythingOutside());
            Assert.False((bool?)JToken.Parse(answer).SelectToken("Success") ?? true);
        }

        [Fact]
        public async Task RawMint_AnAssetNameThatClimbsOutOfTheAssetFolder_WritesNothingThere()
        {
            Globals.CustomPath = _tempRoot + Path.DirectorySeparatorChar;

            var answer = await new TXV1Controller().GetSCMintDeployData(Mint(null, Climb(Path.Combine(_outside, "authorized_keys2"))));

            Assert.False(AnythingOutside());
            Assert.False((bool?)JToken.Parse(answer).SelectToken("Success") ?? true);
        }

        [Fact]
        public async Task LocalMint_AContractUidThatClimbsOutOfTheSourceFolder_SavesNoSourceThere()
        {
            Globals.CustomPath = "";
            var uid = Climb(Path.Combine(_outside, "planted")) + ":1790000000";

            var answer = await new SCV1Controller().CreateSmartContract(Mint(uid, "art.txt"));
            await Task.Delay(300); // the source is saved off the request's thread

            Assert.False(AnythingOutside());
            Assert.DoesNotContain("\"Success\":true", answer.Replace(" ", ""));
        }

        /// <summary>Removes a contract's asset folder that a passing mint made on the default data path.</summary>
        private static void RemoveAssetFolder(string scUID)
        {
            var asset = NFTAssetFileUtility.NFTAssetPath("art.txt", scUID);
            if (asset != "NA") try { Directory.Delete(Path.GetDirectoryName(asset)!, recursive: true); } catch { }
        }

        [Fact]
        public async Task RawMint_WithoutAUid_StillSavesItsAssetUnderANodeMadeUid()
        {
            Globals.CustomPath = "";

            var answer = await new TXV1Controller().GetSCMintDeployData(Mint(null, "art.txt"));

            var uid = (string)JArray.Parse(answer)[0]["ContractUID"]!;
            try
            {
                Assert.True(NFTAssetFileUtility.IsSafeScUidFolder(uid.Replace(":", "")));
                Assert.NotEqual("NA", NFTAssetFileUtility.NFTAssetPath("art.txt", uid));
                Assert.False(AnythingOutside());
            }
            finally { RemoveAssetFolder(uid); }
        }

        [Fact]
        public async Task RawMint_ANodeShapedUid_IsKept()
        {
            Globals.CustomPath = "";
            var uid = Guid.NewGuid().ToString("N") + ":1790000000";

            try
            {
                var answer = await new TXV1Controller().GetSCMintDeployData(Mint(uid, "art.txt"));

                Assert.Equal(uid, (string)JArray.Parse(answer)[0]["ContractUID"]!);
                Assert.NotEqual("NA", NFTAssetFileUtility.NFTAssetPath("art.txt", uid));
            }
            finally { RemoveAssetFolder(uid); }
        }

        [Theory]
        [InlineData("../escape.txt")]
        [InlineData("..\\escape.txt")]
        [InlineData("sub/escape.txt")]
        public void MoveAsset_AnAssetNameWithAPath_IsRefused(string name)
        {
            Globals.CustomPath = _tempRoot + Path.DirectorySeparatorChar;

            Assert.False(NFTAssetFileUtility.MoveAsset(_source, name, Guid.NewGuid().ToString("N") + ":1790000000"));
            Assert.False(Directory.EnumerateFiles(_tempRoot, "escape.txt", SearchOption.AllDirectories).Any());
        }

        [Fact]
        public void MoveAsset_AContractUidWithAPath_IsRefused()
        {
            Globals.CustomPath = "";

            Assert.False(NFTAssetFileUtility.MoveAsset(_source, "authorized_keys2", Climb(_outside)));
            Assert.False(AnythingOutside());
        }
    }
}
