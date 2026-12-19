using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The default vBTC logo is kept once, outside the per-contract asset folders: associating it with a vault writes
    /// nothing into that vault's folder (whose bytes count towards the room every asset download shares), and the asset
    /// path of a vBTC contract's logo is the shared copy. A contract that is not a vBTC contract does not get it, and a copy
    /// an earlier build wrote into a vault's folder is still found first.
    /// </summary>
    [Collection("DbContextSequential")]
    public class VbtcDefaultLogoTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly string _unique = Guid.NewGuid().ToString("N");

        public VbtcDefaultLogoTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vbtclogo_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            NFTAssetFileUtility.AssetRootForTests = _tempRoot;   // the contracts' asset folders too, not the node's own
            DbContext.Initialize();
        }

        public void Dispose()
        {
            NFTAssetFileUtility.AssetRootForTests = null;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private string Uid(int i) => $"{_unique}{i:x4}:1790800000";

        /// <summary>The asset folder of contract <paramref name="i"/> (the folder is made to find its path, and removed).</summary>
        private static string FolderOf(string uid)
        {
            var probe = NFTAssetFileUtility.CreateNFTAssetPath("probe.png", uid);
            var folder = Path.GetDirectoryName(probe)!;
            return folder;
        }

        private System.Collections.Generic.IEnumerable<string> Folders()
        {
            var probe = NFTAssetFileUtility.CreateNFTAssetPath("probe.png", "probe" + _unique);
            var root = Directory.GetParent(Path.GetDirectoryName(probe)!)!.FullName;
            return Directory.GetDirectories(root).Where(d => Path.GetFileName(d).StartsWith(_unique, StringComparison.Ordinal) || Path.GetFileName(d) == "probe" + _unique);
        }

        [Fact]
        public async Task ManyVaults_ShareOneLogo_AndNoneOfThemWritesIntoItsAssetFolder()
        {
            for (var i = 0; i < 10; i++)
            {
                var uid = Uid(i);
                VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = "xOwner", DepositAddress = "bc1pvault" + i });
                Assert.True(await NFTAssetFileUtility.AssociateDefaultVBTCLogo(uid));
            }

            var shared = NFTAssetFileUtility.GetvBTCDefaultLogoLocation();
            Assert.True(File.Exists(shared));
            Assert.Equal(Convert.FromBase64String(NFTAssetFileUtility.DefaultVBTCLogo()), File.ReadAllBytes(shared));
            for (var i = 0; i < 10; i++)
            {
                var uid = Uid(i);
                Assert.Equal(shared, NFTAssetFileUtility.NFTAssetPath(NFTAssetFileUtility.DefaultVBTCLogoName, uid));
                // The checksum a vault's media list carries for the logo.
                Assert.Equal("defaultvBTC.png::150b90aa9d06f7e4fc5703ca6d7f01db", MD5Utility.MD5ListCreator(new() { NFTAssetFileUtility.DefaultVBTCLogoName }, uid));
            }
            Assert.DoesNotContain(Folders(), f => Directory.EnumerateFileSystemEntries(f).Any());
        }

        /// <summary>A vBTC token's thumbnail is made from the shared logo, as it was from the copy in its folder.</summary>
        [Fact]
        public async Task AVaultsThumbnail_IsMadeFromTheSharedLogo()
        {
            var priorValidator = Globals.ValidatorAddress;
            Globals.ValidatorAddress = "";   // a wallet node: validators make no thumbnails
            try
            {
                var uid = Uid(5);
                SmartContractMain.SmartContractData.SaveSmartContract(new SmartContractMain
                {
                    SmartContractUID = uid, Name = "vBTC", MinterAddress = "xOwner", MinterName = "xOwner",
                    SmartContractAsset = new SmartContractAsset { Name = NFTAssetFileUtility.DefaultVBTCLogoName, Extension = ".png", FileSize = 46056 },
                    Features = new() { new SmartContractFeatures { FeatureName = FeatureName.TokenizationV2 } },
                }, null);
                Assert.True(await NFTAssetFileUtility.AssociateDefaultVBTCLogo(uid));

                await NFTAssetFileUtility.GenerateThumbnails(uid);
                var thumbs = Path.Combine(FolderOf(uid), "thumbs");
                Assert.NotEmpty(Directory.EnumerateFiles(thumbs));
                Assert.DoesNotContain(Directory.EnumerateFiles(FolderOf(uid)), f => true);   // the logo itself is not copied in
            }
            finally { Globals.ValidatorAddress = priorValidator; }
        }

        [Fact]
        public async Task AContractThatIsNotAVbtcContract_DoesNotGetTheLogo()
        {
            var vault = Uid(1);
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = vault, OwnerAddress = "xOwner", DepositAddress = "bc1pvault" });
            Assert.True(await NFTAssetFileUtility.AssociateDefaultVBTCLogo(vault));

            Assert.Equal("NA", NFTAssetFileUtility.NFTAssetPath(NFTAssetFileUtility.DefaultVBTCLogoName, Uid(2)));
            Assert.Equal("NA", NFTAssetFileUtility.NFTAssetPath(NFTAssetFileUtility.DefaultVBTCLogoName, vault, getThumbs: true));
            Assert.Equal("NA", NFTAssetFileUtility.NFTAssetPath("other.png", vault));
        }

        [Fact]
        public async Task ACopyAnEarlierBuildWroteIntoAVaultsFolder_IsLeftAndFoundFirst()
        {
            var uid = Uid(3);
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = "xOwner", DepositAddress = "bc1pvault" });
            var earlierCopy = NFTAssetFileUtility.CreateNFTAssetPath(NFTAssetFileUtility.DefaultVBTCLogoName, uid);
            File.WriteAllBytes(earlierCopy, Convert.FromBase64String(NFTAssetFileUtility.DefaultVBTCLogo()));

            Assert.True(await NFTAssetFileUtility.AssociateDefaultVBTCLogo(uid));
            Assert.True(File.Exists(earlierCopy));
            Assert.Equal(earlierCopy, NFTAssetFileUtility.NFTAssetPath(NFTAssetFileUtility.DefaultVBTCLogoName, uid));
            Assert.Single(Directory.EnumerateFileSystemEntries(FolderOf(uid)), f => !f.EndsWith("probe.png", StringComparison.Ordinal));
        }
    }
}
