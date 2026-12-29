using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator's key backups are encrypted under a key derived from its private key. An HD account stores that
    /// private key as "00" and its bytes in hex, an imported one as its BigInteger hex: the backup key is derived from
    /// the key's value, so a validator that re-imports its key still opens its backups, including backups written before
    /// this build, which were derived from the hex as the account spelled it (an odd length cut short). Recovery runs as
    /// the node runs it, through <see cref="FrostKeyBackupService.RecoverKeysFromPeersWithRetry"/> with peers answering.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostBackupKeySpellingTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private string _me = "";

        public FrostBackupKeySpellingTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"backupspelling_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            FrostKeyBackupService.FetchFromPeerForTests = null;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>
        /// A private key of one shape: "long" has 64 hex digits and a top digit under 8; "topbit" a top digit of 8 or more
        /// (its BigInteger hex has 65 digits); "short" a leading zero byte (its BigInteger hex has 61 digits).
        /// </summary>
        private static PrivateKey KeyOfShape(string shape)
        {
            var value = RandomNumberGenerator.GetBytes(32);
            switch (shape)
            {
                case "long": value[0] = (byte)(0x10 | (value[0] & 0x0f)); break;
                case "topbit": value[0] = (byte)(0x90 | (value[0] & 0x0f)); break;
                case "short": value[0] = 0; value[1] = (byte)(0x01 | (value[1] & 0x0f)); break;
            }
            return new PrivateKey("secp256k1", new BigInteger(value, isUnsigned: true, isBigEndian: true));
        }

        /// <summary>How an imported or created account stores the key: its BigInteger hex.</summary>
        private static string ImportedSpelling(PrivateKey key) => key.secret.ToString("x");

        /// <summary>How an HD account stores the key: "00" and the key's bytes in hex, without leading zero bytes.</summary>
        private static string HdSpelling(PrivateKey key)
        {
            var hex = key.secret.ToString("x");
            if (hex.Length % 2 != 0) hex = "0" + hex;
            if (hex.Length > 64) hex = hex.Substring(hex.Length - 64);
            return "00" + hex.HexToByteArray().SkipWhile(b => b == 0).ToArray().ToStringHex();
        }

        private void CreateAccount(PrivateKey key, string spelling)
        {
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            _me = AccountData.GetHumanAddress(pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _me, PublicKey = pub, PrivateKey = spelling });
        }

        /// <summary>The account is restored from its private key: the same address, the key spelled as given.</summary>
        private void ReimportAs(string spelling)
        {
            var accounts = AccountData.GetAccounts();
            var account = accounts.FindOne(x => x.Address == _me);
            account.PrivateKey = spelling;
            accounts.UpdateSafe(account);
        }

        private readonly Dictionary<string, TestVaultKey> _keys = new();
        private FrostValidatorKeyStore Share(string contract, string me) => TestVaultKey.ShareOnChain(_keys, contract, me);

        /// <summary>
        /// A backup as builds before this one wrote it: the key derived from the stored hex as it was spelled, read two
        /// digits at a time (an odd last digit dropped). <paramref name="markedForm"/> false writes the form before the
        /// "v2:" marker, whose nonce is derived from the key and the contract.
        /// </summary>
        internal static FrostKeyBackupService.BackupRecoveryItem WrittenBeforeThisBuild(string storedSpelling, string contract, FrostValidatorKeyStore share, bool markedForm = true)
        {
            var spelled = Enumerable.Range(0, storedSpelling.Length / 2).Select(i => Convert.ToByte(storedSpelling.Substring(i * 2, 2), 16)).ToArray();
            byte[] key;
            using (var hmac = new HMACSHA256(spelled))
                key = hmac.ComputeHash(Encoding.UTF8.GetBytes("frost-key-backup-v1"));
            var plaintextBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { share.KeyPackage, share.PubkeyPackage, share.GroupPublicKey, share.ParticipantOrderJson }));
            var ciphertext = new byte[plaintextBytes.Length];
            var tag = new byte[16];
            string blob;
            if (markedForm)
            {
                var nonce = RandomNumberGenerator.GetBytes(12);
                VerifiedXCore.Privacy.CrossPlatformAesGcm.Encrypt(key, nonce, plaintextBytes, ciphertext, tag, Encoding.UTF8.GetBytes("vfx-frost-backup|" + contract));
                blob = FrostKeyBackupService.RandomNonceBlobPrefix + Convert.ToBase64String(nonce.Concat(tag).Concat(ciphertext).ToArray());
            }
            else
            {
                byte[] nonce;
                using (var hmac = new HMACSHA256(key))
                    nonce = hmac.ComputeHash(Encoding.UTF8.GetBytes(contract)).Take(12).ToArray();
                VerifiedXCore.Privacy.CrossPlatformAesGcm.Encrypt(key, nonce, plaintextBytes, ciphertext, tag, null);
                blob = Convert.ToBase64String(tag.Concat(ciphertext).ToArray());
            }
            return new FrostKeyBackupService.BackupRecoveryItem
            {
                SmartContractUID = contract, EncryptedBlob = blob,
                PlaintextHash = Convert.ToHexString(SHA256.HashData(plaintextBytes)).ToLowerInvariant(),
            };
        }

        private FrostKeyBackupService.BackupRecoveryItem WrittenNow(string contract)
        {
            var (blob, hash) = FrostKeyBackupService.EncryptKeyPackage(_me, contract, Share(contract, _me));
            Assert.NotNull(blob);
            return new FrostKeyBackupService.BackupRecoveryItem { SmartContractUID = contract, EncryptedBlob = blob!, PlaintextHash = hash ?? "" };
        }

        private async Task<FrostKeyBackupService.PeerRecoveryResult> RecoverFromPeersHolding(params FrostKeyBackupService.BackupRecoveryItem[] held)
        {
            FrostKeyBackupService.FetchFromPeerForTests = _ => Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(new(held));
            return await FrostKeyBackupService.RecoverKeysFromPeersWithRetry(_me, new List<VBTCValidator>
            {
                new() { ValidatorAddress = "xPeerA", IPAddress = "10.0.0.1" },
                new() { ValidatorAddress = "xPeerB", IPAddress = "10.0.0.2" },
            });
        }

        [Theory]
        [InlineData("long", true)]
        [InlineData("topbit", true)]
        [InlineData("short", true)]
        [InlineData("long", false)]
        [InlineData("topbit", false)]
        [InlineData("short", false)]
        public async Task A_validator_that_reimports_its_key_in_the_other_spelling_recovers_backups_written_before_and_after_this_build(string shape, bool startsAsHdAccount)
        {
            var key = KeyOfShape(shape);
            var (first, second) = startsAsHdAccount ? (HdSpelling(key), ImportedSpelling(key)) : (ImportedSpelling(key), HdSpelling(key));
            Assert.NotEqual(first, second);
            CreateAccount(key, first);
            var before = WrittenBeforeThisBuild(first, "vault-old:1", Share("vault-old:1", _me));
            var beforeMarker = WrittenBeforeThisBuild(first, "vault-older:2", Share("vault-older:2", _me), markedForm: false);
            var now = WrittenNow("vault-new:3");

            ReimportAs(second);
            var result = await RecoverFromPeersHolding(before, beforeMarker, now);

            Assert.Equal(3, result.Restored);
            Assert.Equal(Share("vault-old:1", _me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage("vault-old:1", _me)!.KeyPackage);
            Assert.Equal(Share("vault-older:2", _me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage("vault-older:2", _me)!.KeyPackage);
            Assert.Equal(Share("vault-new:3", _me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage("vault-new:3", _me)!.KeyPackage);
        }

        [Theory]
        [InlineData("long")]
        [InlineData("topbit")]
        [InlineData("short")]
        public async Task The_same_key_spelled_either_way_writes_backups_that_open_under_both_spellings(string shape)
        {
            var key = KeyOfShape(shape);
            CreateAccount(key, HdSpelling(key));
            var hdNow = WrittenNow("vault-hd:1");
            ReimportAs(ImportedSpelling(key));
            var importedNow = WrittenNow("vault-imported:2");
            Assert.Equal(1, (await RecoverFromPeersHolding(hdNow)).Restored);
            ReimportAs(HdSpelling(key));

            var result = await RecoverFromPeersHolding(hdNow, importedNow);

            Assert.Equal(2, result.Restored);
            Assert.Equal(Share("vault-imported:2", _me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage("vault-imported:2", _me)!.KeyPackage);
        }

        [Fact]
        public async Task An_account_an_older_wallet_mis_imported_recovers_its_backups_after_it_is_exported_and_imported_again()
        {
            // An older wallet read a 64-digit key with a top digit of 8 or more as a negative number, and stored it so.
            var typed = ImportedSpelling(KeyOfShape("topbit")).Substring(1);   // the 64 digits as a user typed them
            var misImported = new PrivateKey("secp256k1", VerifiedXCore.Utilities.KeyParsing.ParseLegacy(typed));
            Assert.True(misImported.secret.Sign < 0);
            var stored = misImported.secret.ToString("x");
            CreateAccount(misImported, stored);
            var before = WrittenBeforeThisBuild(stored, "vault-old:1", Share("vault-old:1", _me));
            var now = WrittenNow("vault-new:2");

            // Exported as the key it signs with, and imported again: the same address, the key stored as its value.
            var exported = VerifiedXCore.Utilities.KeyParsing.CanonicalKeyHexFromStored(stored);
            Assert.True(VerifiedXCore.Utilities.KeyParsing.TryParseExternalPrivateKeyHex(exported, out var scalar, out _));
            var reimported = new PrivateKey("secp256k1", scalar);
            Assert.Equal(_me, AccountData.GetHumanAddress("04" + Convert.ToHexString(reimported.publicKey().toString()).ToLowerInvariant()));
            ReimportAs(reimported.secret.ToString("x"));

            var result = await RecoverFromPeersHolding(before, now);

            Assert.Equal(2, result.Restored);
            Assert.Equal(Share("vault-old:1", _me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage("vault-old:1", _me)!.KeyPackage);
            Assert.Equal(Share("vault-new:2", _me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage("vault-new:2", _me)!.KeyPackage);
        }

        [Fact]
        public async Task A_backup_written_under_another_private_key_is_not_opened_whatever_the_spelling()
        {
            var mine = KeyOfShape("long");
            CreateAccount(mine, HdSpelling(mine));
            var other = KeyOfShape("long");
            var notMine = WrittenBeforeThisBuild(HdSpelling(other), "vault-other:1", Share("vault-other:1", _me));
            var notMineEither = WrittenBeforeThisBuild(ImportedSpelling(other), "vault-other:2", Share("vault-other:2", _me));

            var result = await RecoverFromPeersHolding(notMine, notMineEither);

            Assert.Equal(0, result.Restored);
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage("vault-other:1", _me));
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage("vault-other:2", _me));
        }
    }
}
