using System;
using System.IO;
using System.Linq;
using System.Security;
using LiteDB;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator's FROST key share follows the wallet's encryption at rest, as its VFX and Bitcoin keys do: with an
    /// encrypted wallet the share is written sealed under the wallet password and opened only while that password is in
    /// memory. A share written while the wallet was locked, or before it was encrypted, is sealed at the next unlock.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostKeyShareAtRestTests : IDisposable
    {
        private const string Password = "correct horse 12";
        private const string Me = "xValidatorMe";
        private const string Share = "{\"header\":{\"version\":0},\"identifier\":\"01\",\"signing_share\":\"5ecre7\",\"verifying_share\":\"02ab\"}";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;

        public FrostKeyShareAtRestTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"frost_atrest_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            TestWalletKeystore.Ensure(Password);
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();
        }

        public void Dispose()
        {
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static SecureString Pw(string s) { var ss = new SecureString(); foreach (var c in s) ss.AppendChar(c); return ss; }
        private static void Unlock(string pw = Password) { Globals.IsWalletEncrypted = true; Globals.EncryptPassword = Pw(pw); }
        private static void Lock() { Globals.IsWalletEncrypted = true; Globals.EncryptPassword = new SecureString(); }

        private static FrostValidatorKeyStore Key(string sc, string group = "aa11", string share = Share) => new()
        {
            SmartContractUID = sc,
            ValidatorAddress = Me,
            KeyPackage = share,
            PubkeyPackage = "pub",
            GroupPublicKey = group,
            ParticipantOrderJson = "[\"xValidatorMe\"]",
            CreatedTimestamp = 1,
        };

        /// <summary>What a copy of the data folder shows: the key package exactly as the database file holds it.</summary>
        private static string OnDisk(string sc) =>
            DbContext.DB_vBTC.GetCollection("rsrv_frost_validator_keys").FindOne(Query.EQ("SmartContractUID", sc))["KeyPackage"].AsString;

        [Fact]
        public void EncryptedWallet_TheShareIsWrittenSealed_AndReadBackWhole()
        {
            Unlock();
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1")));

            var onDisk = OnDisk("sc-1");
            Assert.True(KeystoreCrypto.IsSealed(onDisk));
            Assert.DoesNotContain("5ecre7", onDisk);

            Assert.Equal(Share, FrostValidatorKeyStore.GetKeyPackage("sc-1", Me)!.KeyPackage);
            Assert.Equal(Share, FrostValidatorKeyStore.GetKeyPackageByGroupPublicKey("aa11", Me)!.KeyPackage);
            Assert.Equal(Share, FrostValidatorKeyStore.GetAllKeyPackages().Single().KeyPackage);
        }

        [Fact]
        public void LockedWallet_TheShareIsNotOpened()
        {
            Unlock();
            FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1"));
            Lock();

            var held = FrostValidatorKeyStore.GetKeyPackage("sc-1", Me)!;
            Assert.True(KeystoreCrypto.IsSealed(held.KeyPackage)); // still held (nothing treats it as missing), not readable
            Assert.Equal("aa11", held.GroupPublicKey);
        }

        [Fact]
        public void WrongPasswordInMemory_SealsNothingAndOpensNothing()
        {
            Unlock("not the password");
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1")));
            Assert.Equal(Share, OnDisk("sc-1")); // never sealed under an unverified password: it could not be opened again

            Unlock();
            FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked();
            Unlock("not the password");
            Assert.True(KeystoreCrypto.IsSealed(FrostValidatorKeyStore.GetKeyPackage("sc-1", Me)!.KeyPackage));
        }

        [Fact]
        public void UnencryptedWallet_TheShareIsStoredAsBefore()
        {
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1")));
            Assert.Equal(Share, OnDisk("sc-1"));
            Assert.Equal(Share, FrostValidatorKeyStore.GetKeyPackage("sc-1", Me)!.KeyPackage);
        }

        [Fact]
        public void AShareWrittenWhileLocked_IsKept_AndSealedAtTheNextUnlock()
        {
            Lock();
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1"))); // a finished ceremony's share is never dropped
            Assert.Equal(Share, OnDisk("sc-1"));

            Unlock();
            Assert.Equal(1, FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked());
            Assert.True(KeystoreCrypto.IsSealed(OnDisk("sc-1")));
            Assert.Equal(Share, FrostValidatorKeyStore.GetKeyPackage("sc-1", Me)!.KeyPackage);
            Assert.Equal(0, FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked());
        }

        [Fact]
        public void SharesFromBeforeEncryption_AreSealedOnceTheWalletIsEncrypted()
        {
            FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1"));
            FrostValidatorKeyStore.SaveKeyPackage(Key("sc-2", group: "bb22"));
            Assert.Equal(0, FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked()); // not encrypted: nothing to do

            Unlock();
            Assert.Equal(2, FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked());
            Assert.True(KeystoreCrypto.IsSealed(OnDisk("sc-1")));
            Assert.True(KeystoreCrypto.IsSealed(OnDisk("sc-2")));
        }

        [Fact]
        public void ReSavingTheSameShare_UnderEncryption_IsStillAccepted()
        {
            Unlock();
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1")));
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1"))); // a backup restore or metadata refresh
            Assert.False(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1", group: "cc33", share: "{\"other\":1}")));
            Assert.Equal(Share, FrostValidatorKeyStore.GetKeyPackage("sc-1", Me)!.KeyPackage);
        }

        [Fact]
        public void AShareWithNoGroupKey_IsReplacedOnlyByTheSameShare_WhenSealed()
        {
            Unlock();
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1", group: "")));
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1", group: ""))); // the same share: two seals differ, the share does not
            Assert.False(FrostValidatorKeyStore.SaveKeyPackage(Key("sc-1", group: "", share: "{\"other\":1}")));
        }

        [Fact]
        public void Relabelling_KeepsTheShareSealed_AndComparesShares_NotSeals()
        {
            Unlock();
            FrostValidatorKeyStore.SaveKeyPackage(Key("ceremony-1", group: ""));
            var record = FrostValidatorKeyStore.GetKeyPackage("ceremony-1", Me)!;
            Assert.True(FrostValidatorKeyStore.UpdateSmartContractUID(record.Id, "sc-real"));
            Assert.True(KeystoreCrypto.IsSealed(OnDisk("sc-real")));
            Assert.Equal(Share, FrostValidatorKeyStore.GetKeyPackage("sc-real", Me)!.KeyPackage);
        }

        [Fact]
        public void AnEncryptedInsert_GivesTheCallersRecordItsId()
        {
            Unlock();
            var record = Key("sc-1");
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(record));
            Assert.True(record.Id > 0);
            Assert.Equal(FrostValidatorKeyStore.GetKeyPackage("sc-1", Me)!.Id, record.Id);
            Assert.Equal(Share, record.KeyPackage); // the caller's copy is not the sealed row
        }

        [Fact]
        public void RelabellingOntoASealedRecord_ComparesShares_NotSeals()
        {
            Unlock();
            FrostValidatorKeyStore.SaveKeyPackage(Key("sc-real", group: ""));
            FrostValidatorKeyStore.SaveKeyPackage(Key("ceremony-1", group: ""));
            var same = FrostValidatorKeyStore.GetKeyPackage("ceremony-1", Me)!;
            Assert.True(FrostValidatorKeyStore.UpdateSmartContractUID(same.Id, "sc-real")); // the same share under two seals

            FrostValidatorKeyStore.SaveKeyPackage(Key("ceremony-2", group: "", share: "{\"other\":1}"));
            var other = FrostValidatorKeyStore.GetKeyPackage("ceremony-2", Me)!;
            Assert.False(FrostValidatorKeyStore.UpdateSmartContractUID(other.Id, "sc-real")); // a different share is still refused
        }

        /// <summary>
        /// Every place that puts a wallet password in memory (the console prompts and commands, the unlock and encrypt
        /// routes, encpass= at startup) is followed by the seal before the next such place in its file: a share kept in
        /// the clear while the wallet was locked is otherwise left that way for as long as the validator runs. The
        /// console paths read the keyboard, so this reads the source.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryPlaceThatTakesTheWalletPassword_SealsTheShares()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "VerifiedXCore.csproj")))
                dir = dir.Parent;
            var root = Path.Combine(dir!.FullName, "VerifiedXCore");
            var setsPassword = new System.Text.RegularExpressions.Regex(@"Globals\.EncryptPassword\s*=(?!=)(?>\s*)(?!new\b)");
            const string seal = "FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked()";

            var places = 0;
            var missing = new System.Collections.Generic.List<string>();
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                         .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
            {
                var lines = File.ReadAllLines(file);
                var sets = Enumerable.Range(0, lines.Length).Where(i => setsPassword.IsMatch(lines[i])).ToList();
                for (var k = 0; k < sets.Count; k++)
                {
                    places++;
                    var end = k + 1 < sets.Count ? sets[k + 1] : lines.Length;
                    if (!Enumerable.Range(sets[k] + 1, end - sets[k] - 1).Any(i => lines[i].Contains(seal)))
                        missing.Add($"{Path.GetRelativePath(root, file)}:{sets[k] + 1}");
                }
            }

            Assert.True(places >= 8, $"found only {places} places that set the wallet password");
            Assert.Empty(missing);
        }

        [Fact]
        public void APeerBackupNeverCarriesASealedShare()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var address = AccountData.GetHumanAddress(pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = address, PublicKey = pub, PrivateKey = "0" + key.secret.ToString("x") });

            var (plain, _) = FrostKeyBackupService.EncryptKeyPackage(address, "sc-1", Key("sc-1"));
            Assert.NotNull(plain); // control: the share itself is backed up

            var sealedShare = Key("sc-1", share: KeystoreCrypto.Seal(Share, Password));
            var (blob, _) = FrostKeyBackupService.EncryptKeyPackage(address, "sc-1", sealedShare);
            Assert.Null(blob); // a seal would restore as a share nothing can sign with
        }
    }
}
