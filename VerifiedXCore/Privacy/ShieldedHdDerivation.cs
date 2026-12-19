using System.Security.Cryptography;
using System.Text;
using NBitcoin;

namespace VerifiedXCore.Privacy
{
    /// <summary>
    /// Shielded HD derivation using the same BIP32 engine as transparent accounts (<see cref="BIP32"/> — hardened numeric paths only).
    /// Hierarchy: BIP32 spending scalar → viewing digest (32 B) → encryption secp256k1 keypair; <c>zfx_</c> encodes the encryption pubkey.
    /// </summary>
    public static class ShieldedHdDerivation
    {
        private static readonly byte[] ViewingDomain = Encoding.UTF8.GetBytes("VFX/shielded/viewing/v1");
        private static readonly byte[] EncPrivDomain = Encoding.UTF8.GetBytes("VFX/shielded/enc-priv/v1");
        private static readonly byte[] SpendFixDomain = Encoding.UTF8.GetBytes("VFX/shielded/spend-scalar/v1");

        /// <summary>
        /// Full hardened path: <c>m/44'/{coinType}'/0'/1'/{addressIndex}'</c>.
        /// Chain <c>1'</c> is the shielded external branch (parallel to transparent <c>0'</c> in common BIP44 wording).
        /// </summary>
        public static string FormatDerivationPath(uint coinType, uint addressIndex)
        {
            if (coinType >= 0x8000_0000)
                throw new ArgumentOutOfRangeException(nameof(coinType), "Coin type must be a non-hardened BIP44 index (< 2^31).");
            if (addressIndex >= 0x8000_0000)
                throw new ArgumentOutOfRangeException(nameof(addressIndex), "Address index must be a non-hardened BIP44 index (< 2^31).");

            return $"m/44'/{coinType}'/0'/1'/{addressIndex}'";
        }

        /// <summary>32-byte secret from HD wallet seed hex (same storage as <see cref="Models.HDWallet.WalletSeed"/>).</summary>
        public static byte[] DerivePrivateKeyBytes(string walletSeedHex, uint coinType, uint addressIndex)
        {
            if (string.IsNullOrWhiteSpace(walletSeedHex))
                throw new ArgumentException("Wallet seed hex is required.", nameof(walletSeedHex));

            var path = FormatDerivationPath(coinType, addressIndex);
            var bip = new global::VerifiedXCore.BIP32.BIP32();
            return bip.DerivePath(path, walletSeedHex).Key;
        }

        /// <summary>Full shielded key bundle for <paramref name="addressIndex"/>.</summary>
        public static ShieldedKeyMaterial DeriveShieldedKeyMaterial(string walletSeedHex, uint coinType, uint addressIndex)
        {
            var rawSpend = DerivePrivateKeyBytes(walletSeedHex, coinType, addressIndex);
            var spendingKey = ToValidNbitcoinKey(rawSpend, SpendFixDomain);
            var spendBytes = spendingKey.ToBytes();

            var vbuf = new byte[ViewingDomain.Length + 32];
            ViewingDomain.CopyTo(vbuf, 0);
            Buffer.BlockCopy(spendBytes, 0, vbuf, ViewingDomain.Length, 32);
            var viewing = SHA256.HashData(vbuf);

            var encPriv = DeriveValidPrivateKeyScalar(viewing, EncPrivDomain);
            var encKey = new Key(encPriv);
            var pub33 = encKey.PubKey.ToBytes();
            var zfx = ShieldedAddressCodec.Encode(pub33, ShieldedKeyMaterial.OwnerPkFromViewingKey(viewing)); // v2: carries the owner key (stage 3)

            return new ShieldedKeyMaterial
            {
                SpendingKey32 = spendBytes,
                ViewingKey32 = viewing,
                EncryptionPrivateKey32 = encPriv,
                EncryptionPublicKey33 = pub33,
                ZfxAddress = zfx
            };
        }

        /// <summary>
        /// Derives the 32-byte encryption private key from a 32-byte viewing key.
        /// This allows note decryption (scanning) without needing the spending key password.
        /// </summary>
        public static byte[] DeriveEncryptionPrivateKeyFromViewingKey(byte[] viewingKey32)
        {
            if (viewingKey32 == null || viewingKey32.Length != 32)
                throw new ArgumentException("Viewing key must be 32 bytes.", nameof(viewingKey32));
            return DeriveValidPrivateKeyScalar(viewingKey32, EncPrivDomain);
        }

        /// <summary>33-byte compressed secp256k1 encryption pubkey (same bytes as inside <c>zfx_</c>).</summary>
        public static byte[] DeriveZfxEncryptionKeyMaterial33(string walletSeedHex, uint coinType, uint addressIndex) =>
            DeriveShieldedKeyMaterial(walletSeedHex, coinType, addressIndex).EncryptionPublicKey33;

        public static string DeriveZfxAddress(string walletSeedHex, uint coinType, uint addressIndex) =>
            DeriveShieldedKeyMaterial(walletSeedHex, coinType, addressIndex).ZfxAddress;

        /// <summary>
        /// Derive shielded key material directly from an account's private key (hex).
        /// Works for both single accounts and HD-derived accounts — no HD wallet seed required.
        /// The key is read as a 32-byte scalar whatever its stored spelling (HD accounts store a sign byte,
        /// "00" + 64 hex; a leading zero can be dropped), so one key has one shielded identity on every install.
        /// </summary>
        public static ShieldedKeyMaterial DeriveFromPrivateKey(string privateKeyHex) =>
            FromAccountKeyBytes(NormalizeAccountKey(AccountKeyBytes(privateKeyHex)));

        /// <summary>
        /// The identities earlier builds could have derived from this key, other than its current one. They derived from
        /// the stored bytes as they were, and a spelling other than exactly 32 bytes took the rehash fallback. Every
        /// spelling Core stores a key in is tried, not only the one stored here, because an export and import changes
        /// it: an account (and a restore) stores the key's BigInteger hex, which drops leading zero bytes and adds a
        /// "00" sign byte when the top bit is set; BIP32 serialises a child key the same way and an HD account stores
        /// "00" + that; an account an older wallet mis-imported stores a negative number. The wallet keeps a row for each so
        /// notes paid to them stay visible and spendable.
        /// </summary>
        public static List<ShieldedKeyMaterial> DeriveLegacyIdentities(string privateKeyHex)
        {
            var raw = AccountKeyBytes(privateKeyHex);
            var key = NormalizeAccountKey(raw);
            var spellings = new List<byte[]> { raw };
            // The spellings Core stores a 32-byte key in: an account's BigInteger hex and, as a BIP32 child key is at most 32
            // bytes as serialised (a longer one is trimmed to 32), an HD account's "00" + that.
            void StoredSpellingsOf(byte[] key32)
            {
                var account = AccountKeyBytes(new System.Numerics.BigInteger(key32, isUnsigned: true, isBigEndian: true).ToString("x"));
                spellings.Add(account);
                if (account.Length <= 32)
                    spellings.Add(new byte[] { 0 }.Concat(account).ToArray());
            }
            if (key.Length == 32)
                StoredSpellingsOf(key);
            // An account an older wallet mis-imported stores its key as a negative number (the key's value less the curve
            // order); exported and imported again it is stored as the value. Both are tried, read from the key's value as
            // the node signs with it: the value in each spelling Core stores a key in (what an install that imported the
            // export derives from) and the negative number (what earlier builds derived from on the mis-imported record). A
            // key read as negative is at least -2^255, so a value below n - 2^255 has no negative spelling and gains no row
            // for one.
            if (VerifiedXCore.Utilities.KeyParsing.SigningKeyBytesFromStored(privateKeyHex) is { } value)
            {
                spellings.Add(value);
                StoredSpellingsOf(value);
                var negative = new System.Numerics.BigInteger(value, isUnsigned: true, isBigEndian: true) - VerifiedXCore.Utilities.KeyParsing.CurveOrder;
                if (negative >= -(System.Numerics.BigInteger.One << 255))
                    spellings.Add(AccountKeyBytes(negative.ToString("x")));
            }

            var current = FromAccountKeyBytes(key).ZfxAddress;
            var seen = new HashSet<string>(StringComparer.Ordinal) { current };
            var legacy = new List<ShieldedKeyMaterial>();
            foreach (var spelling in spellings)
            {
                if (spelling.Length == 0)
                    continue;
                var material = FromAccountKeyBytes(spelling);
                if (seen.Add(material.ZfxAddress))
                    legacy.Add(material);
            }
            return legacy;
        }

        private static byte[] AccountKeyBytes(string privateKeyHex)
        {
            if (string.IsNullOrWhiteSpace(privateKeyHex))
                throw new ArgumentException("Private key hex is required.", nameof(privateKeyHex));

            // Ensure even-length hex string (leading zero may be dropped by BigInteger.ToString("x"))
            if (privateKeyHex.Length % 2 != 0)
                privateKeyHex = "0" + privateKeyHex;

            return Convert.FromHexString(privateKeyHex);
        }

        /// <summary>
        /// The big-endian 32-byte form of a key: leading zero bytes beyond 32 dropped, a shorter key left-padded.
        /// A key with non-zero bytes beyond 32 is returned as it is (it is no secp256k1 scalar; the fallback rehashes it).
        /// </summary>
        public static byte[] NormalizeAccountKey(byte[] raw)
        {
            var start = 0;
            while (raw.Length - start > 32 && raw[start] == 0)
                start++;
            if (raw.Length - start > 32)
                return raw;
            var key = new byte[32];
            Buffer.BlockCopy(raw, start, key, 32 - (raw.Length - start), raw.Length - start);
            return key;
        }

        private static ShieldedKeyMaterial FromAccountKeyBytes(byte[] rawBytes)
        {
            var spendingKey = ToValidNbitcoinKey(rawBytes, SpendFixDomain);
            var spendBytes = spendingKey.ToBytes();

            var vbuf = new byte[ViewingDomain.Length + 32];
            ViewingDomain.CopyTo(vbuf, 0);
            Buffer.BlockCopy(spendBytes, 0, vbuf, ViewingDomain.Length, 32);
            var viewing = SHA256.HashData(vbuf);

            var encPriv = DeriveValidPrivateKeyScalar(viewing, EncPrivDomain);
            var encKey = new Key(encPriv);
            var pub33 = encKey.PubKey.ToBytes();
            var zfx = ShieldedAddressCodec.Encode(pub33, ShieldedKeyMaterial.OwnerPkFromViewingKey(viewing)); // v2: carries the owner key (stage 3)

            return new ShieldedKeyMaterial
            {
                SpendingKey32 = spendBytes,
                ViewingKey32 = viewing,
                EncryptionPrivateKey32 = encPriv,
                EncryptionPublicKey33 = pub33,
                ZfxAddress = zfx
            };
        }

        private static Key ToValidNbitcoinKey(byte[] candidate32, ReadOnlySpan<byte> fixDomain)
        {
            try
            {
                return new Key(candidate32);
            }
            catch
            {
                var fixedScalar = DeriveValidPrivateKeyScalar(candidate32, fixDomain);
                return new Key(fixedScalar);
            }
        }

        private static byte[] DeriveValidPrivateKeyScalar(ReadOnlySpan<byte> parentMaterial, ReadOnlySpan<byte> labelUtf8)
        {
            var seed = parentMaterial.ToArray();
            for (var round = 0; round < 128; round++)
            {
                var buf = new byte[labelUtf8.Length + seed.Length + 1];
                labelUtf8.CopyTo(buf);
                Buffer.BlockCopy(seed, 0, buf, labelUtf8.Length, seed.Length);
                buf[^1] = (byte)round;
                seed = SHA256.HashData(buf);
                try
                {
                    _ = new Key(seed);
                    return seed;
                }
                catch
                {
                    // try next round
                }
            }

            throw new InvalidOperationException("Could not derive valid secp256k1 private key for shielded branch.");
        }
    }
}
