using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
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
            // The databases open under the temp folder; a test then sets the data path its asset paths need.
            Globals.CustomPath = _tempRoot + Path.DirectorySeparatorChar;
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
        public async Task RawMint_AnyNamedUid_IsRefused_AndTheNodeNamesIt()
        {
            Globals.CustomPath = "";
            var uid = Guid.NewGuid().ToString("N") + ":1790000000";

            try
            {
                var answer = await new TXV1Controller().GetSCMintDeployData(Mint(uid, "art.txt"));

                Assert.False((bool?)JToken.Parse(answer).SelectToken("Success") ?? true);
                Assert.Equal("NA", NFTAssetFileUtility.NFTAssetPath("art.txt", uid));
            }
            finally { RemoveAssetFolder(uid); }
        }

        [Fact]
        public async Task NodeMint_ANodeShapedUid_IsKept()
        {
            // The node's own mints (vBTC, tokenization) name their UID before writing the contract.
            Globals.CustomPath = "";
            var uid = Guid.NewGuid().ToString("N") + ":1790000000";
            var scMain = JsonConvert.DeserializeObject<SmartContractMain>(Mint(uid, "art.txt"))!;

            try
            {
                var written = await VerifiedXCore.Services.SmartContractWriterService.WriteSmartContract(scMain);

                Assert.Equal(uid, written.Item2.SmartContractUID);
                Assert.NotEqual("NA", NFTAssetFileUtility.NFTAssetPath("art.txt", uid));
            }
            finally { RemoveAssetFolder(uid); }
        }

        /// <summary>
        /// A file the node can read that is not in the temp folder, standing in for its wallet or a key. The data
        /// folder holds the node's own files; a runner may point the temp folder at a folder inside it, never the
        /// other way round.
        /// </summary>
        private static string NodeFile()
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"nodefile_{Guid.NewGuid():N}");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "wallet.db");
            File.WriteAllText(file, "private keys");
            Assert.False(Path.GetFullPath(file).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase));
            return file;
        }

        [Fact]
        public async Task RawMint_AnAssetFromOutsideTheTempFolder_IsNotCopied()
        {
            Globals.CustomPath = "";
            var nodeFile = NodeFile();
            try
            {
                var mint = JObject.Parse(Mint(null, "loot.png"));
                mint["SmartContractAsset"]!["Location"] = nodeFile;

                var answer = await new TXV1Controller().GetSCMintDeployData(mint.ToString());

                Assert.False((bool?)JToken.Parse(answer).SelectToken("Success") ?? true);
            }
            finally { try { Directory.Delete(Path.GetDirectoryName(nodeFile)!, true); } catch { } }
        }

        [Fact]
        public void ForARawCaller_MoveAsset_CopiesNothingFromOutsideTheTempFolder()
        {
            Globals.CustomPath = "";
            var nodeFile = NodeFile();
            var uid = Guid.NewGuid().ToString("N") + ":1790000000";
            try
            {
                using (NFTAssetFileUtility.RawCallerScope())
                    Assert.False(NFTAssetFileUtility.MoveAsset(nodeFile, "loot.png", uid));
                Assert.Equal("NA", NFTAssetFileUtility.NFTAssetPath("loot.png", uid));

                // Outside a raw request (the owner's own wallet) the same file is copied as before.
                Assert.False(NFTAssetFileUtility.ForRawCaller);
                Assert.True(NFTAssetFileUtility.MoveAsset(nodeFile, "loot.png", uid));
                Assert.NotEqual("NA", NFTAssetFileUtility.NFTAssetPath("loot.png", uid));
            }
            finally
            {
                var asset = NFTAssetFileUtility.NFTAssetPath("loot.png", uid);
                if (asset != "NA") try { Directory.Delete(Path.GetDirectoryName(asset)!, true); } catch { }
                try { Directory.Delete(Path.GetDirectoryName(nodeFile)!, true); } catch { }
            }
        }

        [Fact]
        public void ARawCallerSource_IsAFileOfItsOwnInTheTempFolder()
        {
            var nodeFile = NodeFile();
            try
            {
                Assert.True(NFTAssetFileUtility.IsRawCallerSource(_source));
                Assert.False(NFTAssetFileUtility.IsRawCallerSource(Path.Combine(_tempRoot, "missing.txt")));
                Assert.False(NFTAssetFileUtility.IsRawCallerSource(_tempRoot));
                Assert.False(NFTAssetFileUtility.IsRawCallerSource(Path.GetTempPath()));
                Assert.False(NFTAssetFileUtility.IsRawCallerSource(Path.Combine(Path.GetTempPath(), "..", "wallet.db")));
                Assert.False(NFTAssetFileUtility.IsRawCallerSource(nodeFile));
                Assert.False(NFTAssetFileUtility.IsRawCallerSource(""));
            }
            finally { try { Directory.Delete(Path.GetDirectoryName(nodeFile)!, true); } catch { } }
        }

        [Fact]
        public void ARawCallerSource_ReachedThroughALink_IsRefused()
        {
            var nodeFile = NodeFile();
            var link = Path.Combine(_tempRoot, "link.png");
            var linkedDir = Path.Combine(_tempRoot, "linkdir");
            try
            {
                try
                {
                    File.CreateSymbolicLink(link, nodeFile);
                    Directory.CreateSymbolicLink(linkedDir, Path.GetDirectoryName(nodeFile)!);
                }
                catch (Exception) { return; } // this machine does not allow links to be made
                Assert.False(NFTAssetFileUtility.IsRawCallerSource(link));
                Assert.False(NFTAssetFileUtility.IsRawCallerSource(Path.Combine(linkedDir, "wallet.db")));
            }
            finally { try { Directory.Delete(Path.GetDirectoryName(nodeFile)!, true); } catch { } }
        }

        /// <summary>Where this node saves a contract's source, as SaveSCLocaly builds it.</summary>
        private static string SourceFile(string scUID)
        {
            var folder = Globals.IsTestNet != true ? "SmartContracts" : "SmartContractsTestNet";
            var root = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "rbx")
                : System.Diagnostics.Debugger.IsAttached
                    ? Path.Combine(Directory.GetCurrentDirectory(), "DBs")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Globals.IsTestNet != true ? "RBX" : "RBXTest");
            // A node run from a folder of its own (this class's temp folder) keeps it there.
            if (!string.IsNullOrEmpty(Globals.CustomPath))
                root = Globals.CustomPath + (Globals.IsTestNet != true ? "RBX" : "RBXTest");
            return Path.Combine(root, folder, scUID.Replace(':', '_') + ".trlm"); // named by the whole id
        }

        /// <summary>A contract's source as a block carries it, naming the given UID.</summary>
        private static string ContractDataNaming(string scUID)
        {
            var made = Guid.NewGuid().ToString("N") + ":1790000000";
            var data = VbtcTestContracts.BuildContractData(made, "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC", null);
            var text = System.Text.Encoding.Unicode.GetString(SmartContractUtility.Decompress(data.FromBase64ToByteArray()));
            return System.Text.Encoding.Unicode.GetBytes(text.Replace(made, scUID)).ToCompress().ToBase64();
        }

        [Fact]
        public async Task ContractFromABlock_WhoseUidClimbsOutOfTheSourceFolder_SavesNoSourceThere()
        {
            var uid = Climb(Path.Combine(_outside, "planted")) + ":1790000000";
            var data = ContractDataNaming(uid);

            SmartContractMain.SmartContractData.CreateSmartContract(data);
            // The contract is written off the block's thread: its row is stored first, then its source.
            for (var i = 0; i < 100 && SmartContractMain.SmartContractData.GetSmartContract(uid) == null; i++) await Task.Delay(50);
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(uid));
            await Task.Delay(500);

            Assert.False(AnythingOutside());
        }

        [Fact]
        public async Task ContractFromABlock_WithANodeShapedUid_StillSavesItsSource()
        {
            var uid = Guid.NewGuid().ToString("N") + ":1790000000";
            var data = ContractDataNaming(uid);
            var source = SourceFile(uid);
            try
            {
                SmartContractMain.SmartContractData.CreateSmartContract(data);
                for (var i = 0; i < 50 && !File.Exists(source); i++) await Task.Delay(100);

                Assert.True(File.Exists(source));
            }
            finally { try { File.Delete(source); } catch { } }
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
