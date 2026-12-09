using System;
using System.IO;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A public vault is described as validator-secured and only an S3C vault as self-custodial (trust model of 3 December
    /// 2026, section 1). Read from the vault in chain state, as the vault view the API serves reads it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CustodyModelTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public CustodyModelTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"custody_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Vault(string uid, bool isS3C) =>
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, MinterAddress = "xMinter", OwnerAddress = "xMinter",
                ContractData = VbtcTestContracts.VaultContractData(uid, "xMinter", "bc1qexample", isS3C: isS3C),
            });

        [Fact]
        public void APublicVault_IsValidatorSecured_AndAnS3CVault_IsSelfCustodial()
        {
            Vault("public:1", isS3C: false);
            Vault("s3c:1", isS3C: true);
            Assert.Equal(BtcVaultView.ValidatorSecured, BtcVaultView.CustodyModelOf("public:1"));
            Assert.Equal(BtcVaultView.SelfCustodial, BtcVaultView.CustodyModelOf("s3c:1"));
            Assert.Equal("validator-secured", BtcVaultView.ValidatorSecured);
            Assert.Equal("self-custodial", BtcVaultView.SelfCustodial);
        }

        /// <summary>
        /// The label is part of the vault kind every vault route returns, so a route shows it for any vault, watched or not:
        /// here GetVaultBitcoin for two vaults the chain does not watch, which before carried no label at all.
        /// </summary>
        [Fact]
        public async System.Threading.Tasks.Task EveryVaultRoute_SaysHowTheVaultsBitcoinIsHeld()
        {
            Vault("public:2", isS3C: false);
            Vault("s3c:2", isS3C: true);
            Assert.Equal(BtcVaultView.ValidatorSecured, BtcVaultView.KindOf("public:2").CustodyModel);
            Assert.Equal(BtcVaultView.SelfCustodial, BtcVaultView.KindOf("s3c:2").CustodyModel);
            foreach (var (uid, model) in new[] { ("public:2", BtcVaultView.ValidatorSecured), ("s3c:2", BtcVaultView.SelfCustodial) })
            {
                var api = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
                var reply = Newtonsoft.Json.Linq.JObject.Parse(await api.GetVaultBitcoin(uid));
                Assert.Equal(model, reply["Vault"]!["CustodyModel"]!.ToString());
                var status = Newtonsoft.Json.Linq.JObject.Parse(await api.GetWithdrawalStatus(uid));
                Assert.Equal(model, status["CustodyModel"]!.ToString());
                var pin = Newtonsoft.Json.Linq.JObject.Parse(await api.GetWithdrawalPin(uid, "no-such-request"));
                Assert.Equal(model, pin["Vault"]!["CustodyModel"]!.ToString());
            }
        }
    }
}
