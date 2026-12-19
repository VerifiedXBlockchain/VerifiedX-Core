using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The account record an older wallet's import stored for a key: the key's value less the curve order, a negative
    /// number, in hex. The node signs its VFX transactions with the value that record reads as; the same address and
    /// public key. For a key whose value is n - 2^255 or more, <see cref="AccountData.RestoreAccountLegacy"/> stores exactly
    /// this (<see cref="LegacyStoredKeyTests"/>); for a smaller one no import wrote it, but every path reads it the same way.
    /// </summary>
    internal static class LegacyStoredKey
    {
        public static string Spelling(BigInteger secret) =>
            (EllipticCurve.Integer.modulo(secret, KeyParsing.CurveOrder) - KeyParsing.CurveOrder).ToString("x");

        /// <summary>Rewrites the stored key of the account at <paramref name="address"/> in that spelling; its address and public key stay.</summary>
        public static void Store(string address)
        {
            var accounts = AccountData.GetAccounts();
            var account = accounts.FindOne(a => a.Address == address);
            Assert.NotNull(account);
            var secret = account.GetPrivKey!.secret;
            account.PrivateKey = Spelling(secret);
            Assert.True(accounts.UpdateSafe(account));
            var stored = AccountData.GetSingleAccount(address)!;
            Assert.True(BigInteger.Parse(stored.GetKey, NumberStyles.AllowHexSpecifier).Sign < 0);
            Assert.Equal(EllipticCurve.Integer.modulo(secret, KeyParsing.CurveOrder),
                EllipticCurve.Integer.modulo(stored.GetPrivKey!.secret, KeyParsing.CurveOrder));
        }
    }

    /// <summary>
    /// Every stored spelling of an account's key gives the same raw key, the one its public key is made from: Base
    /// signing, the block VRF and opening key shares read it through KeyParsing.SigningKeyBytesFromStored.
    /// </summary>
    [Collection("DbContextSequential")]
    public class LegacyStoredKeyTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public LegacyStoredKeyTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"legacykey_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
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

        /// <summary>64 random hex digits, the first 8 or more: the keys an older wallet's import read as negative.</summary>
        private static string HighDigitKey()
        {
            var bytes = RandomNumberGenerator.GetBytes(32);
            bytes[0] |= 0x80;
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        [Fact]
        public async Task A_legacy_import_stores_the_spelling_the_other_tests_store()
        {
            for (var i = 0; i < 5; i++)
            {
                var account = await AccountData.RestoreAccountLegacy(HighDigitKey(), skipSave: true);
                Assert.NotNull(account);
                Assert.True(BigInteger.Parse(account!.PrivateKey, NumberStyles.AllowHexSpecifier).Sign < 0);
                Assert.Equal(LegacyStoredKey.Spelling(account.GetPrivKey!.secret), account.PrivateKey);
            }
        }

        [Fact]
        public async Task A_legacy_imported_account_signs_on_Base_as_the_address_its_public_key_lists()
        {
            for (var i = 0; i < 20; i++)
            {
                var account = await AccountData.RestoreAccountLegacy(HighDigitKey(), skipSave: true);
                var listed = ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(account!.PublicKey);
                var key = KeyParsing.SigningKeyBytesFromStored(account.PrivateKey);
                Assert.NotNull(key);
                Assert.Equal(32, key!.Length);
                Assert.Equal(listed, ValidatorEthKeyService.DeriveBaseAddress(key), StringComparer.OrdinalIgnoreCase);
                // The key the node signs VFX transactions with is the same key.
                Assert.Equal(EllipticCurve.Integer.modulo(account.GetPrivKey!.secret, KeyParsing.CurveOrder), new BigInteger(key, isUnsigned: true, isBigEndian: true));
            }
        }

        [Fact]
        public void Every_spelling_of_a_correctly_stored_key_gives_the_key_unchanged()
        {
            for (var i = 0; i < 20; i++)
            {
                var key = new PrivateKey("secp256k1");
                var value = key.secret.ToByteArray(isUnsigned: true, isBigEndian: true);
                var expected = new byte[32];
                value.CopyTo(expected, 32 - value.Length);
                var generated = key.secret.ToString("x");                                      // a wallet-generated account
                var hd = "00" + Convert.ToHexString(expected).ToLowerInvariant();              // an HD account
                var hdShort = "00" + Convert.ToHexString(value).ToLowerInvariant();            // an HD account without its leading zero bytes
                foreach (var spelling in new[] { generated, hd, hdShort, LegacyStoredKey.Spelling(key.secret) })
                    Assert.Equal(expected, KeyParsing.SigningKeyBytesFromStored(spelling));
            }
        }

        /// <summary>
        /// A user's own mint is sent from the Base address checked for its gas (derived from the public key), whether its
        /// account is stored as an older wallet's import stored it or correctly.
        /// </summary>
        [Fact]
        public async Task A_users_own_mint_is_sent_from_the_address_checked_for_gas_whatever_the_key_spelling()
        {
            var priorEncrypted = Globals.IsWalletEncrypted;
            Globals.IsWalletEncrypted = false;
            try
            {
                var legacy = await AccountData.RestoreAccountLegacy(HighDigitKey(), skipSave: true);
                var correct = AccountData.CreateNewAccount(skipSave: true);
                foreach (var account in new[] { legacy!, correct })
                {
                    AccountData.GetAccounts().InsertSafe(account);
                    Assert.True(UserBridgeMintService.MintKeyReady(account.Address));
                    var payer = ValidatorEthKeyService.DeriveBaseAddressFromAccount(account.Address);
                    Assert.Equal(payer, UserBridgeMintService.OwnerBaseKey(AccountData.GetSingleAccount(account.Address)!)!.GetPublicAddress(), StringComparer.OrdinalIgnoreCase);
                }
            }
            finally { Globals.IsWalletEncrypted = priorEncrypted; }
        }

        /// <summary>
        /// A refund to a user's Base address (derived from its public key) is sent from the local account it belongs to,
        /// whether that account is stored as an older wallet's import stored it or correctly.
        /// </summary>
        [Fact]
        public async Task A_refund_to_a_users_Base_address_finds_its_account_whatever_the_key_spelling()
        {
            var legacy = await AccountData.RestoreAccountLegacy(HighDigitKey(), skipSave: true);
            var correct = AccountData.CreateNewAccount(skipSave: true);
            foreach (var account in new[] { legacy!, correct })
            {
                AccountData.GetAccounts().InsertSafe(account);
                var baseAddress = ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(account.PublicKey);
                Assert.Equal(account.Address, UserBridgeRefundService.AccountForBaseAddress(baseAddress)?.Address);
            }
        }

        [Fact]
        public void Text_that_is_not_a_stored_key_gives_no_key()
        {
            Assert.Null(KeyParsing.SigningKeyBytesFromStored(null));
            Assert.Null(KeyParsing.SigningKeyBytesFromStored(""));
            Assert.Null(KeyParsing.SigningKeyBytesFromStored("bm90IGEga2V5"));                  // a locked wallet's encrypted record
            Assert.Null(KeyParsing.SigningKeyBytesFromStored("0"));
            Assert.Null(KeyParsing.SigningKeyBytesFromStored(KeyParsing.CurveOrder.ToString("x"))); // zero modulo the curve order
            Assert.Null(KeyParsing.SigningKeyBytesFromStored(new string('1', 67)));
        }
    }
}
