using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Whoever asks this node for an address, or gives it a key to keep, is answered once the key is on disk: a process that
    /// ends at the answer still has it at its next start. A save that failed is answered with a failure, and with no address.
    /// </summary>
    [Collection("DbContextSequential")]
    public class KeyRowsTests : IDisposable
    {
        private const string SomeKey = "1f1e1d1c1b1a191817161514131211100f0e0d0c0b0a09080706050403020101";
        private readonly string? _priorPath = Globals.CustomPath;
        private readonly bool _priorHd = Globals.HDWallet;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly System.Security.SecureString _priorPassword = Globals.EncryptPassword;
        private readonly NBitcoin.Network? _priorNetwork = Globals.BTCNetwork;
        private readonly TimeSpan _priorWait = StoreCheckpoint.DurableWait;
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"key_rows_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;

        public KeyRowsTests()
        {
            Directory.CreateDirectory(_root);
            Globals.CustomPath = _root;
            Globals.HDWallet = Globals.IsWalletEncrypted = false;
            Globals.BTCNetwork = NBitcoin.Network.Main;
            DbContext.Initialize();
            NodeShutdown.ResetForTests();
        }

        public void Dispose()
        {
            NodeShutdown.ResetForTests();
            StoreCheckpoint.DurableWait = _priorWait;
            (Globals.HDWallet, Globals.IsWalletEncrypted, Globals.EncryptPassword) = (_priorHd, _priorEncrypted, _priorPassword);
            WalletEncryptionService.ResetPasswordChecks();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorPath;
            Globals.BTCNetwork = _priorNetwork;
            try { Directory.Delete(_root, true); } catch { }
        }

        private static FrostValidatorKeyStore Share() => new()
        {
            SmartContractUID = "sc:1", ValidatorAddress = "xMe", KeyPackage = "pkg", PubkeyPackage = "pub", GroupPublicKey = "group", CreatedTimestamp = 1,
        };

        /// <summary>One way to make or import a key: the address or id answered, null when the answer is a failure.</summary>
        private static async Task<string?> Make(string way)
        {
            string? Field(string json, string success, string field) => JObject.Parse(json) is var o && (bool)o[success]! ? (string?)o.SelectToken(field) : null;
            switch (way)
            {
                case "V1 new address":
                case "HD new address":
                {
                    var answer = await new V1Controller().GetNewAddress();
                    return answer.StartsWith("Fail") ? null : (string)JArray.Parse(answer)[0]["Address"]!;
                }
                case "V1 import":
                {
                    var answer = await new V1Controller().ImportPrivateKey(SomeKey);
                    return answer == "NAC" ? null : (string)JObject.Parse(answer)["Address"]!;
                }
                case "HD wallet": return Field(await new V1Controller().GetHDWallet(12), "Result", "Message") == null ? null : HDWallet.HDWalletData.GetHDWallet()!.WalletSeed;
                case "reserve new": return Field(await new RSV1Controller().NewReserveAddress(JObject.Parse("{\"Password\":\"pw\"}")), "Success", "ReserveAccount.Address");
                case "BTC new address": return Field(await new BTCV2Controller().GetNewAddress(), "Success", "Address");
                case "BTC import":
                    return Field(await new BTCV2Controller().ImportPrivateKey(SomeKey), "Success", "Message") == null ? null
                        : VerifiedXCore.Bitcoin.Models.BitcoinAccount.GetBitcoinAccounts()!.Single().Address;
                case "vault key share": return FrostValidatorKeyStore.SaveKeyPackage(Share()) ? "sc:1" : null;
                case "shielded address":
                {
                    var account = AccountData.GetAccounts().FindAll().First();
                    return Field(await new PrivacyV1Controller().CreateShieldedAddressFromAccount(new CreateShieldedAddressFromAccountRequest { TransparentAddress = account.Address, WalletPassword = "long enough" }), "Success", "Result.ZfxAddress");
                }
                default: throw new ArgumentException(way);
            }
        }

        private static (LiteDatabase Db, string File, string Collection, string Field) Row(string way) => way switch
        {
            "reserve new" => (DbContext.DB_Wallet, DbContext.RSRV_DB_WALLET_NAME, DbContext.RSRV_RESERVE_ACCOUNTS, "Address"),
            "HD wallet" => (DbContext.DB_HD_Wallet, DbContext.RSRV_DB_HD_WALLET_NAME, DbContext.RSRV_HD_WALLET, "WalletSeed"),
            "BTC new address" or "BTC import" => (DbContext.DB_Bitcoin, DbContext.RSRV_DB_BITCOIN, DbContext.RSRV_BITCOIN, "Address"),
            "vault key share" => (DbContext.DB_vBTC, DbContext.RSRV_DB_VBTC, "rsrv_frost_validator_keys", "SmartContractUID"),
            "shielded address" => (PrivacyDbContext.GetPrivacyDb(), DbContext.RSRV_DB_PRIVACY, PrivacyDbContext.PRIV_WALLETS, "ShieldedAddress"),
            _ => (DbContext.DB_Wallet, DbContext.RSRV_DB_WALLET_NAME, DbContext.RSRV_ACCOUNTS, "Address"),
        };

        private static void Before(string way)
        {
            if (way == "shielded address") AccountData.CreateNewAccount();
            if (way != "HD new address") return;
            Assert.True(HDWallet.HDWalletData.CreateHDWallet(12, VerifiedXCore.BIP39.BIP39Wordlist.English).Item1);
            Globals.HDWallet = true;
        }

        [Theory]
        [InlineData("V1 new address")]
        [InlineData("V1 import")]
        [InlineData("HD wallet")]
        [InlineData("HD new address")]
        [InlineData("reserve new")]
        [InlineData("BTC new address")]
        [InlineData("BTC import")]
        [InlineData("vault key share")]
        [InlineData("shielded address")]
        public async Task AKeyThatWasAnswered_IsOnDisk_AndOneThatCannotBeWritten_IsAnsweredWithAFailure(string way)
        {
            Before(way);
            var (db, file, collection, field) = Row(way);

            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(300);
            var release = NodeShutdownTests.HoldTheLogWriter(db);            // it is committed, and does not reach the disk
            Assert.Null(await Make(way));
            release();
            Assert.Null(StoreCheckpoint.Try(db));
            db.GetCollection(collection).DeleteAll();
            if (way == "HD new address") Assert.Equal(0, HDWallet.HDWalletData.GetHDWallet()!.Nonce);

            StoreCheckpoint.DurableWait = _priorWait;
            var made = await Make(way);
            Assert.False(string.IsNullOrEmpty(made));
            var files = NodeShutdownTests.CopyOfTheFiles();                   // a process that ends at the answer
            try { Assert.True(NodeShutdownTests.FromFiles(files, file, x => x.GetCollection(collection).FindAll().Any(r => r[field].AsString == made))); }
            finally { Directory.Delete(files, true); }
        }

        [Theory]
        [InlineData("V1 new address")]
        [InlineData("reserve new")]
        [InlineData("BTC new address")]
        [InlineData("vault key share")]
        public async Task OnceTheStoresAreClosing_NoKeyIsGivenOut(string way)
        {
            using (DbBackgroundWork.BeginClose()) Assert.Null(await Make(way));
            Assert.NotNull(await Make(way));
        }

        /// <summary>A query held open holds a checkpoint. It does not hold a save.</summary>
        [Fact]
        public void AReaderDoesNotHoldASave()
        {
            foreach (var _ in Enumerable.Range(0, 3)) AccountData.CreateNewAccount();
            using var open = new System.Threading.ManualResetEventSlim();
            using var end = new System.Threading.ManualResetEventSlim();
            var reader = new System.Threading.Thread(() => { foreach (var _ in AccountData.GetAccounts().FindAll()) { open.Set(); end.Wait(); } });
            reader.Start();
            Assert.True(open.Wait(10_000));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.NotNull(AccountData.CreateNewAccount());
            var took = clock.Elapsed;
            end.Set();
            reader.Join();
            Assert.True(took < TimeSpan.FromSeconds(3), $"it took {took}");
        }

        /// <summary>The records that open the sealed keys come first: a wallet whose encryption stops half-way keeps its keys.</summary>
        [Fact]
        public async Task AnEncryptionWhoseRecordsCannotBeSaved_LeavesTheKeysAsTheyWere_AndTheNextTryOpensThem()
        {
            var account = AccountData.CreateNewAccount()!;
            var key = account.GetKey;
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(300);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_Keystore);
            Assert.Equal("Fail", (string)JObject.Parse(await new V1Controller().GetEncryptWallet("pw"))["Result"]!);
            Assert.False(Globals.IsWalletEncrypted);
            Assert.Equal(key, AccountData.GetSingleAccount(account.Address)!.PrivateKey);
            release();

            // The failed try left records of its own.
            Assert.Null(StoreCheckpoint.Try(DbContext.DB_Keystore));
            Assert.NotNull(Keystore.GetKeystore()!.FindOne(x => x.Address == account.Address));
            StoreCheckpoint.DurableWait = _priorWait;
            Assert.Equal("Success", (string)JObject.Parse(await new V1Controller().GetEncryptWallet("another"))["Result"]!);
            Assert.NotEqual(key, AccountData.GetSingleAccount(account.Address)!.PrivateKey);
            Assert.Equal(key, AccountData.GetSingleAccount(account.Address)!.GetKey);
        }

        [Fact]
        public async Task AnEncryptedWallet_OpensTheKeysItHadBefore()
        {
            var account = AccountData.CreateNewAccount()!;
            var key = account.GetKey;
            Assert.Equal("Success", (string)JObject.Parse(await new V1Controller().GetEncryptWallet("pw"))["Result"]!);
            var there = AccountData.GetSingleAccount(account.Address)!;
            Assert.NotEqual(key, there.PrivateKey);
            Assert.Equal(key, there.GetKey);
        }
    }
}
