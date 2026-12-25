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
using VerifiedXCore.Extensions;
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
            Assert.Null(await Make(way));                                    // nor is it for being found there by the next try
            if (way == "BTC import") Assert.Contains("was not saved", await new BTCV2Controller().ImportPrivateKey(SomeKey));
            release();
            if (way == "HD new address") Assert.Equal(0, HDWallet.HDWalletData.GetHDWallet()!.Nonce);

            StoreCheckpoint.DurableWait = _priorWait;
            var made = await Make(way);
            if (way == "BTC import")                                         // it has it from the first try, and says so
            {
                Assert.Contains("already present", await new BTCV2Controller().ImportPrivateKey(SomeKey));
                made = VerifiedXCore.Bitcoin.Models.BitcoinAccount.GetBitcoinAccounts()!.Single().Address;
            }
            Assert.False(string.IsNullOrEmpty(made));
            var files = NodeShutdownTests.CopyOfTheFiles();                   // a process that ends at the answer
            try { Assert.True(NodeShutdownTests.FromFiles(files, file, x => x.GetCollection(collection).FindAll().Any(r => r[field].AsString == made))); }
            finally { Directory.Delete(files, true); }
        }

        /// <summary>
        /// In an encrypted wallet an import saves the record that opens the key and then the account. A try that finds either
        /// one from the try before answers once it is on disk.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnImportIntoAnEncryptedWallet_ThatIsTriedAgain_IsAnsweredOnceItsRowsAreOnDisk(bool theRecordWaits)
        {
            AccountData.CreateNewAccount();
            Assert.Equal("Success", (string)JObject.Parse(await new V1Controller().GetEncryptWallet("pw"))["Result"]!);
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(300);
            var release = NodeShutdownTests.HoldTheLogWriter(theRecordWaits ? DbContext.DB_Keystore : DbContext.DB_Wallet);
            Assert.Null(await Make("V1 import"));
            Assert.Null(await Make("V1 import"));
            release();
            StoreCheckpoint.DurableWait = _priorWait;
            var made = await Make("V1 import");
            Assert.NotNull(made);
            Restart(NodeShutdownTests.CopyOfTheFiles());
            Assert.Equal("Success", (string)JObject.Parse(await new V1Controller().GetDecryptWallet("pw"))["Result"]!);
            Assert.Equal(SomeKey, AccountData.GetSingleAccount(made!)!.GetKey.TrimStart('0'));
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

        /// <summary>
        /// A reserve account that could not be saved in time is not in the wallet, now or after the next start: its restore code
        /// and the key of its recovery account were not given out.
        /// </summary>
        [Fact]
        public async Task AReserveAccountThatWasNotSaved_IsNotThereAfterwards()
        {
            var kept = await Make("reserve new");
            Assert.NotNull(kept);
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(300);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_Wallet);
            Assert.Null(await Make("reserve new"));
            release();
            StoreCheckpoint.DurableWait = _priorWait;
            Assert.Null(StoreCheckpoint.OnDisk(DbContext.DB_Wallet));
            Assert.Equal(kept, ReserveAccount.GetReserveAccounts()!.Single().Address);
            Restart(NodeShutdownTests.CopyOfTheFiles());
            Assert.Equal(kept, ReserveAccount.GetReserveAccounts()!.Single().Address);
        }

        /// <summary>
        /// The records that open the sealed keys come first. When they cannot be saved the wallet is as it was, for this process
        /// and for the next start, and can be encrypted then.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnEncryptionWhoseRecordsCannotBeSaved_LeavesTheWalletAsItWas_AndTheNextTryEncryptsIt(bool startsAgain)
        {
            var password = Globals.EncryptPassword = new System.Security.SecureString();
            var account = AccountData.CreateNewAccount()!;
            var key = account.GetKey;
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(300);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_Keystore);
            var answer = JObject.Parse(await new V1Controller().GetEncryptWallet("pw"));
            Assert.Equal("Fail", (string)answer["Result"]!);
            Assert.Contains("The wallet is not encrypted", (string)answer["Message"]!);
            Assert.Contains("You can try again", (string)answer["Message"]!);
            Assert.False(Globals.IsWalletEncrypted);
            Assert.Equal(key, AccountData.GetSingleAccount(account.Address)!.PrivateKey);
            Assert.Same(password, Globals.EncryptPassword);
            release();
            StoreCheckpoint.DurableWait = _priorWait;
            Assert.Null(StoreCheckpoint.OnDisk(DbContext.DB_Keystore));
            if (startsAgain)
            {
                Restart(NodeShutdownTests.CopyOfTheFiles());
                Assert.False(Globals.IsWalletEncrypted);
                Assert.Equal(key, AccountData.GetSingleAccount(account.Address)!.PrivateKey);
                Assert.Equal(0, Keystore.GetKeystore()!.Count());
            }
            // A record that a try left which could not take it out again goes with the next one.
            else Keystore.SaveKeystore(new Keystore { Address = account.Address, PrivateKey = "sealed", PublicKey = "pub", Key = PasswordKeyWrap.Wrap("key", "pw") });
            Assert.Equal("Success", (string)JObject.Parse(await new V1Controller().GetEncryptWallet("another"))["Result"]!);
            Assert.NotEqual(key, AccountData.GetSingleAccount(account.Address)!.PrivateKey);
            Assert.Equal(key, AccountData.GetSingleAccount(account.Address)!.GetKey);

            // The next start knows this try's password alone, and gives out keys it opens.
            Restart(NodeShutdownTests.CopyOfTheFiles());
            Assert.True(Globals.IsWalletEncrypted);
            Assert.Equal("Fail", (string)JObject.Parse(await new V1Controller().GetDecryptWallet("pw"))["Result"]!);
            Assert.Equal("Success", (string)JObject.Parse(await new V1Controller().GetDecryptWallet("another"))["Result"]!);
            Assert.Equal(key, AccountData.GetSingleAccount(account.Address)!.GetKey);
            Assert.All(Keystore.GetKeystore()!.FindAll().Take(20), x => Assert.True(PasswordKeyWrap.TryUnwrap(x.Key, "another", out _, out _)));
            var next = await Keystore.GetNextKeystore()!;
            Assert.True(WalletEncryptionService.IsPlainKey(next!.GetKey));
        }

        /// <summary>
        /// The keys are sealed under the password the encryption was asked with, whatever happens to the one in memory
        /// meanwhile, and that one is in memory afterwards. An unlock, a lock or a second encryption is refused until then.
        /// </summary>
        [Fact]
        public async Task AnotherPasswordDuringAnEncryption_ChangesNothing()
        {
            var accounts = Enumerable.Range(0, 5).Select(_ => AccountData.CreateNewAccount()!).Select(x => (x.Address, Key: x.GetKey)).ToList();
            var api = new V1Controller();
            using (WalletEncryptionService.HoldPassword())
                Assert.Contains("Try again", (string)JObject.Parse(await api.GetEncryptWallet("right"))["Message"]!);
            Assert.False(Globals.IsWalletEncrypted);

            var encryption = Task.Run(() => api.GetEncryptWallet("right"));
            bool Runs() { using var held = WalletEncryptionService.HoldPassword(); return held == null; }
            Assert.True(System.Threading.SpinWait.SpinUntil(Runs, 60_000));
            foreach (var other in new Func<Task<string>>[] { () => api.GetDecryptWallet("other"), () => api.GetEncryptedPassword("other"), () => api.GetEncryptLock(), () => api.GetEncryptWallet("other") })
            {
                var answer = JObject.Parse(await other());
                Assert.Equal(("Fail", WalletEncryptionService.BeingEncrypted), ((string)answer["Result"]!, (string)answer["Message"]!));
            }
            Globals.EncryptPassword = "other".ToSecureString();      // as by a caller that does not ask
            await Task.Delay(100);
            Globals.EncryptPassword = new System.Security.SecureString();
            Assert.False(encryption.IsCompleted, "the encryption was over before the other calls were");

            Assert.Equal("Success", (string)JObject.Parse(await encryption)["Result"]!);
            Assert.Equal("right", Globals.EncryptPassword.ToUnsecureString());
            var records = Keystore.GetKeystore()!.FindAll().ToList();
            Assert.Equal(1005, records.Count);
            Assert.All(records.Where(x => x.IsUsed).Concat(records.Take(20)).Concat(records.TakeLast(20)), x => Assert.True(PasswordKeyWrap.TryUnwrap(x.Key, "right", out _, out _)));
            Assert.All(accounts, x =>
            {
                Assert.NotEqual(x.Key, AccountData.GetSingleAccount(x.Address)!.PrivateKey);
                Assert.Equal(x.Key, AccountData.GetSingleAccount(x.Address)!.GetKey);
            });
            Assert.Equal("Success", (string)JObject.Parse(await api.GetEncryptLock())["Result"]!);
            Assert.Equal("Success", (string)JObject.Parse(await api.GetDecryptWallet("right"))["Result"]!);
        }

        /// <summary>
        /// While the wallet is being encrypted no key is taken in, and the caller is told so. An account that is there all the
        /// same once the new keys are made is sealed with the others, and a balance written meanwhile, before the accounts are
        /// sealed or by one that read its row before and wrote it after, is kept, with the key sealed.
        /// </summary>
        [Fact]
        public async Task AccountsMadeOrChangedDuringAnEncryption_AreKept_AndSealed()
        {
            var accounts = Enumerable.Range(0, 3).Select(_ => AccountData.CreateNewAccount()!).Select(x => (x.Address, Key: x.GetKey)).ToList();
            var rows = AccountData.GetAccounts();
            StoreCheckpoint.DurableWait = TimeSpan.FromSeconds(60);
            var (records, wallet) = (NodeShutdownTests.HoldTheLogWriter(DbContext.DB_Keystore), NodeShutdownTests.HoldTheLogWriter(DbContext.DB_Wallet));
            var encryption = Task.Run(() => new V1Controller().GetEncryptWallet("right"));
            bool Runs() { using var held = WalletEncryptionService.HoldPassword(); return held == null; }
            Assert.True(System.Threading.SpinWait.SpinUntil(Runs, 60_000));

            var late = AccountData.CreateNewAccount(skipSave: true)!;
            accounts.Add((late.Address, late.PrivateKey));
            rows.Insert(late);                                       // as by a caller that does not ask
            foreach (var way in new[] { "V1 new address", "V1 import", "BTC new address", "BTC import", "HD wallet" }) Assert.Null(await Make(way));
            Assert.Contains("is being encrypted", await new V1Controller().GetNewAddress());
            Assert.Equal(4, rows.Count());
            Assert.Null(HDWallet.HDWalletData.GetHDWallet());

            Account Row(int i) => rows.FindAll().Single(x => x.Address == accounts[i].Address);
            var stale = Row(1);
            Assert.True(System.Threading.SpinWait.SpinUntil(() => Keystore.GetKeystore()!.Count() > 0, 60_000));      // the accounts were read
            var changed = Row(0);
            changed.Balance = 7M;
            Assert.True(rows.Update(changed));
            records();
            Assert.True(System.Threading.SpinWait.SpinUntil(() => !WalletEncryptionService.IsPlainKey(Row(1).PrivateKey), 60_000));
            stale.Balance = 8M;
            Assert.True(rows.Update(stale));
            wallet();
            Assert.Equal("Success", (string)JObject.Parse(await encryption)["Result"]!);

            Restart(NodeShutdownTests.CopyOfTheFiles());
            Assert.Equal("Success", (string)JObject.Parse(await new V1Controller().GetDecryptWallet("right"))["Result"]!);
            Assert.Equal(new[] { 7M, 8M, 0M, 0M }, accounts.Select(x => AccountData.GetSingleAccount(x.Address)!.Balance));
            Assert.All(accounts, x =>
            {
                Assert.False(WalletEncryptionService.IsPlainKey(AccountData.GetSingleAccount(x.Address)!.PrivateKey));
                Assert.Equal(x.Key, AccountData.GetSingleAccount(x.Address)!.GetKey);
            });
            Assert.NotNull(await Make("V1 import"));
        }

        /// <summary>
        /// The same on a disk that does not take the sealed accounts in time: the answer says so, and the key that was put back
        /// meanwhile is sealed all the same.
        /// </summary>
        [Fact]
        public async Task AnAccountPutBackWhileTheDiskIsLate_IsSealedAllTheSame()
        {
            var made = AccountData.CreateNewAccount()!;
            var (address, key, rows) = (made.Address, made.GetKey, AccountData.GetAccounts());
            var stale = AccountData.GetSingleAccount(address)!;
            Assert.Null(StoreCheckpoint.OnDisk(DbContext.DB_Wallet));
            StoreCheckpoint.DurableWait = TimeSpan.FromSeconds(3);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_Wallet);
            var encryption = Task.Run(() => new V1Controller().GetEncryptWallet("right"));
            Assert.True(System.Threading.SpinWait.SpinUntil(() => !WalletEncryptionService.IsPlainKey(AccountData.GetSingleAccount(address)!.PrivateKey), 60_000));
            stale.Balance = 8M;
            Assert.True(rows.Update(stale));
            var answer = JObject.Parse(await encryption);
            Assert.Equal("Fail", (string)answer["Result"]!);
            Assert.Contains("is encrypted with this password", (string)answer["Message"]!);
            var row = AccountData.GetSingleAccount(address)!;
            Assert.False(WalletEncryptionService.IsPlainKey(row.PrivateKey));
            Assert.Equal((8M, key), (row.Balance, row.GetKey));
            release();
        }

        /// <summary>
        /// A key that is saved while its thread has a transaction open, as one whose rollback failed leaves it, is part of that one
        /// and not committed: it is not answered as saved.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AKeySavedInsideAnOpenTransaction_IsNotAnswered(bool afterAFailedRollback)
        {
            var account = AccountData.CreateNewAccount(skipSave: true)!;
            var db = DbContext.DB_Wallet;
            var fails = afterAFailedRollback;
            WatchedStore.Over(db, (call, _) => { if (fails && call == "Rollback") throw new IOException("made to fail"); });
            Assert.True(db.BeginTrans());
            db.GetCollection("other").Insert(new BsonDocument());
            if (afterAFailedRollback) Assert.Throws<IOException>(() => db.Rollback());

            Assert.Throws<KeyNotSavedException>(() => AccountData.AddToAccount(account));
            Assert.NotNull(StoreCheckpoint.OnDisk(db));
            Assert.NotNull(StoreCheckpoint.Secure(db));
            fails = false;
            Assert.True(db.Rollback());
            Assert.Null(AccountData.GetSingleAccount(account.Address));

            AccountData.AddToAccount(account);
            Restart(NodeShutdownTests.CopyOfTheFiles());
            Assert.NotNull(AccountData.GetSingleAccount(account.Address));
        }

        /// <summary>One key that is not sealed ends the encryption before anything is written.</summary>
        [Fact]
        public async Task AKeyThatIsNotSealed_EndsTheEncryption()
        {
            var account = AccountData.CreateNewAccount()!;
            var key = account.GetKey;
            await Assert.ThrowsAsync<KeyNotSavedException>(() => Keystore.GenerateKeystoreAddresses(""));
            var (done, message) = await WalletEncryptionService.EncryptAll(new System.Security.SecureString());
            Assert.False(done);
            Assert.Contains("The wallet is not encrypted", message);
            Assert.False(Globals.IsWalletEncrypted);
            Assert.Equal(0, Keystore.GetKeystore()!.Count());
            Assert.Equal(key, AccountData.GetSingleAccount(account.Address)!.PrivateKey);
        }

        /// <summary>A stop that is asked for between the two waits until the accounts are sealed as well.</summary>
        [Fact]
        public async Task AnEncryption_IsNotCutOffByTheClose_BetweenItsRecordsAndTheAccounts()
        {
            var account = AccountData.CreateNewAccount()!;
            var key = account.GetKey;
            StoreCheckpoint.DurableWait = TimeSpan.FromSeconds(60);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_Keystore);
            var encryption = Task.Run(() => new V1Controller().GetEncryptWallet("pw"));
            Assert.True(System.Threading.SpinWait.SpinUntil(() => Keystore.GetKeystore()!.Count() > 0 || encryption.IsCompleted, 60_000));
            var close = Task.Run(() => { using (DbBackgroundWork.BeginClose(TimeSpan.FromSeconds(60), out var left)) return left; });
            Assert.True(System.Threading.SpinWait.SpinUntil(() => DbBackgroundWork.CloseRequested, 10_000));
            release();
            Assert.Equal("Success", (string)JObject.Parse(await encryption)["Result"]!);
            Assert.Equal(0, await close);
            Assert.NotEqual(key, AccountData.GetSingleAccount(account.Address)!.PrivateKey);
            Assert.Equal(key, AccountData.GetSingleAccount(account.Address)!.GetKey);
        }

        /// <summary>The node starts again on these files, and knows nothing but what is in them.</summary>
        internal static void Restart(string files)
        {
            DbContext.CloseDB();
            var folder = GetPathUtility.GetDatabasePath();
            foreach (var file in Directory.GetFiles(folder, "*.db")) File.Delete(file);
            foreach (var file in Directory.GetFiles(files)) File.Move(file, Path.Combine(folder, Path.GetFileName(file)));
            Directory.Delete(files);
            DbContext.Initialize();
            WalletEncryptionService.ResetPasswordChecks();
            Globals.HDWallet = Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new System.Security.SecureString();
            StartupService.HDWalletCheck();
            StartupService.EncryptedWalletCheck();
        }

        /// <summary>
        /// A new or restored HD wallet that could not be saved in time is not this node's: its phrase was not given out, or its
        /// addresses were not looked for. The next try makes one, and a start without another try finds none.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task AnHdWalletThatWasNotSaved_IsNotThereAfterwards(bool restored, bool startsAgain)
        {
            const string phrase = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
            async Task<(bool Done, string Message)> Ask()
            {
                if (restored) return await new V1Controller().GetRestoreHDWallet(phrase) is var answer && answer.Contains("Mnemonic Restored") ? (true, phrase) : (false, answer);
                var made = JObject.Parse(await new V1Controller().GetHDWallet(12));
                return ((bool)made["Result"]!, (string)made["Message"]!);
            }
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(300);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_HD_Wallet);
            var failed = await Ask();
            Assert.False(failed.Done);
            Assert.Contains("was not saved", failed.Message);
            Assert.False(Globals.HDWallet);
            release();
            StoreCheckpoint.DurableWait = _priorWait;
            Assert.Null(StoreCheckpoint.OnDisk(DbContext.DB_HD_Wallet));

            if (startsAgain) Restart(NodeShutdownTests.CopyOfTheFiles());
            Assert.False(Globals.HDWallet);
            Assert.Null(HDWallet.HDWalletData.GetHDWallet());

            var (done, given) = await Ask();
            Assert.True(done, given);
            Assert.Equal(new VerifiedXCore.BIP39.Mnemonic().MnemonicToSeedHex(given, ""), DbContext.DB_HD_Wallet.GetCollection<HDWallet>(DbContext.RSRV_HD_WALLET).FindAll().Single().WalletSeed);
            Restart(NodeShutdownTests.CopyOfTheFiles());
            Assert.True(Globals.HDWallet);
        }

        /// <summary>
        /// The accounts are sealed, and that is not known to be on disk: the wallet is encrypted, the answer says so, and its
        /// password opens it whichever way the next start finds the accounts. Another try changes nothing.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnEncryptionWhoseAccountsAreNotKnownToBeOnDisk_CountsAsDone_AndItsPasswordOpensTheKeys(bool reachesTheDiskLater)
        {
            var accounts = Enumerable.Range(0, 5).Select(_ => AccountData.CreateNewAccount()!).Select(x => (x.Address, Key: x.GetKey)).ToList();
            // The records before them have the usual time: where those are late, no account is sealed.
            WatchedStore.Over(DbContext.DB_Wallet, (call, _) => { if (call.StartsWith("Update")) StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(300); });
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_Wallet);
            var answer = JObject.Parse(await new V1Controller().GetEncryptWallet("pw"));
            Assert.Equal("Fail", (string)answer["Result"]!);
            Assert.Contains("is encrypted with this password", (string)answer["Message"]!);
            Assert.True(Globals.IsWalletEncrypted);

            var records = Keystore.GetKeystore()!.FindAll().Select(x => x.Key).ToList();
            answer = JObject.Parse(await new V1Controller().GetEncryptWallet("another"));
            Assert.Equal(("Fail", "Wallet is already encrypted."), ((string)answer["Result"]!, (string)answer["Message"]!));
            Assert.Equal(records, Keystore.GetKeystore()!.FindAll().Select(x => x.Key));
            Assert.All(accounts, x => Assert.Equal(x.Key, AccountData.GetSingleAccount(x.Address)!.GetKey));

            var files = reachesTheDiskLater ? "" : NodeShutdownTests.CopyOfTheFiles();
            release();
            StoreCheckpoint.DurableWait = _priorWait;
            if (reachesTheDiskLater)
            {
                Assert.Null(StoreCheckpoint.OnDisk(DbContext.DB_Wallet));
                files = NodeShutdownTests.CopyOfTheFiles();
            }
            Restart(files);
            Assert.True(Globals.IsWalletEncrypted);
            Assert.All(accounts, x => Assert.Equal(!reachesTheDiskLater, x.Key == AccountData.GetSingleAccount(x.Address)!.PrivateKey));
            Assert.Equal("Fail", (string)JObject.Parse(await new V1Controller().GetDecryptWallet("another"))["Result"]!);
            Assert.Equal("Success", (string)JObject.Parse(await new V1Controller().GetDecryptWallet("pw"))["Result"]!);
            Assert.All(accounts, x => Assert.Equal(x.Key, AccountData.GetSingleAccount(x.Address)!.GetKey));
        }

        /// <summary>A sealed key is not sealed again, whatever this process takes the wallet for, and no record goes.</summary>
        [Fact]
        public async Task AWalletWithASealedAccount_IsNotEncryptedAgain()
        {
            var account = AccountData.CreateNewAccount()!;
            var key = account.GetKey;
            Assert.Equal("Success", (string)JObject.Parse(await new V1Controller().GetEncryptWallet("pw"))["Result"]!);
            var records = Keystore.GetKeystore()!.FindAll().Select(x => x.Key).ToList();
            Globals.IsWalletEncrypted = false;
            Assert.Equal("Wallet is already encrypted.", (string)JObject.Parse(await new V1Controller().GetEncryptWallet("another"))["Message"]!);
            Assert.Equal(records, Keystore.GetKeystore()!.FindAll().Select(x => x.Key));
            Globals.IsWalletEncrypted = true;
            Assert.Equal(key, AccountData.GetSingleAccount(account.Address)!.GetKey);      // the password in memory is the wallet's still
        }

        /// <summary>A key whose account was saved and whose record could not be marked used does not keep the others from being given out.</summary>
        [Fact]
        public async Task ANewAddress_PassesOverARecordThatWasGivenOutBefore()
        {
            Keystore Of(string address) => new() { Address = address, PrivateKey = "sealed " + address, PublicKey = "pub", Key = "key" };
            foreach (var address in new[] { "xA", "xB", "xC" }) Keystore.SaveKeystore(Of(address));
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(300);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_Wallet);
            await Assert.ThrowsAsync<KeyNotSavedException>(async () => await Keystore.GetNextKeystore()!);
            release();
            StoreCheckpoint.DurableWait = _priorWait;
            Assert.NotNull(AccountData.GetSingleAccount("xA"));
            Assert.Equal(3, await Keystore.KeystoreCheck());

            Assert.Equal("xB", (await Keystore.GetNextKeystore()!).Address);
            Assert.Equal("xC", (await Keystore.GetNextKeystore()!).Address);
            Assert.Equal(0, await Keystore.KeystoreCheck());
            Assert.Null(await Keystore.GetNextKeystore()!);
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
