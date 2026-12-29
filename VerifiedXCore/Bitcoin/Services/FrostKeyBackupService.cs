using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Peer-distributed encrypted FROST key backup and recovery service.
    /// 
    /// After every DKG ceremony, each validator encrypts their FROST key material using a key
    /// derived from their VFX private key and distributes the encrypted blob to all peer validators.
    /// On recovery, a wiped validator authenticates to peers, retrieves its encrypted backups,
    /// decrypts with its VFX private key, and restores the FrostValidatorKeyStore records.
    /// 
    /// Security: AES-256-GCM provides authenticated encryption — peers hold ciphertext they cannot
    /// decrypt, and any modification is detected at the decryption step via the GCM auth tag.
    /// </summary>
    public static class FrostKeyBackupService
    {
        // A store or check is answered with a few fields; a recovery's answer is read as a stream, to its own limit.
        private static HttpClient _backupHttpClient = VerifiedXCore.Bitcoin.FROST.FrostPeerHttp.ForShortRequests(TimeSpan.FromSeconds(15),
            VerifiedXCore.Bitcoin.FROST.FrostPeerHttp.ShortAnswerBytes);

        /// <summary>Tests only: the client the backup requests go through.</summary>
        internal static HttpClient BackupHttpForTests { get => _backupHttpClient; set => _backupHttpClient = value; }

        /// <summary>The longest encrypted blob sent to a peer: what a peer keeps (<see cref="FrostPeerKeyBackup.MaxBlobChars"/>).</summary>
        private const int MAX_BLOB_SIZE = FrostPeerKeyBackup.MaxBlobChars;

        /// <summary>Backup format version</summary>
        private const int BACKUP_VERSION = 1;

        /// <summary>
        /// The store request signature must cover the encrypted blob itself. Signing only
        /// owner/contract/timestamp let a replayed request (within the freshness window) swap in a
        /// garbage blob and overwrite the honest backup on every peer.
        /// </summary>
        public static string BuildStoreSignMessage(string ownerAddress, string smartContractUID, long timestamp,
            int version, string? groupPublicKey, string? plaintextHash, string encryptedBlob, string? ceremonyLeader)
        {
            var message = BuildStoreSignMessage(ownerAddress, smartContractUID, timestamp, version, groupPublicKey, plaintextHash, encryptedBlob);
            return string.IsNullOrEmpty(ceremonyLeader) ? message : $"{StoreWithLeaderPrefix}|{ceremonyLeader}|{message}";
        }

        /// <summary>
        /// What begins the signed message of a store request that names its ceremony's leader. A request without one is
        /// signed over the message alone, which begins with the owner's address: with this prefix and its bars, neither
        /// message can be read as the other, and a leader cannot be added to or taken from a signed request.
        /// </summary>
        public const string StoreWithLeaderPrefix = "vfx-frost-backup-store-led";

        /// <summary>
        /// The leader of the ceremony a share was made in, as the owner's node names it in a store request: from this
        /// node's own session of that ceremony, while it holds it and while no contract is on chain under the id (a
        /// peer sets an unbound backup aside for its leader; a vault's own backup has no use for one). Null otherwise,
        /// and the request is then sent in the form without a leader.
        /// </summary>
        internal static string? CeremonyLeaderToName(string ownerAddress, string smartContractUID, FrostValidatorKeyStore? keyStore) =>
            NotOnChainYet(smartContractUID)
                ? VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.CeremonyLeaderOf(smartContractUID, ownerAddress, keyStore?.GroupPublicKey, finishedOnly: true)
                : null;

        /// <summary>
        /// Sends a store request to one peer. A request naming its ceremony's leader (<paramref name="namingLeader"/>) is
        /// sent first when there is one; a peer that refuses it as not allowed (a build that knows only the request
        /// without a leader finds its signature invalid) is sent <paramref name="plain"/>, which every build takes.
        /// </summary>
        private static async Task<HttpResponseMessage> PostStoreAsync(string url, string plain, string? namingLeader)
        {
            if (namingLeader != null)
            {
                var first = await _backupHttpClient.PostAsync(url, new StringContent(namingLeader, Encoding.UTF8, "application/json"));
                if (first.StatusCode != System.Net.HttpStatusCode.Forbidden) return first;
                first.Dispose();
            }
            return await _backupHttpClient.PostAsync(url, new StringContent(plain, Encoding.UTF8, "application/json"));
        }

        /// <summary>The store request naming <paramref name="ceremonyLeader"/>, signed by the owner; null when there is no leader to name or it cannot be signed.</summary>
        private static string? StoreRequestNamingLeader(string? ceremonyLeader, string ownerAddress, string smartContractUID, long timestamp, string? groupPublicKey, string plaintextHash, string encryptedBlob)
        {
            if (string.IsNullOrEmpty(ceremonyLeader)) return null;
            var signature = VerifiedXCore.Services.SignatureService.AddressSignature(ownerAddress,
                BuildStoreSignMessage(ownerAddress, smartContractUID, timestamp, BACKUP_VERSION, groupPublicKey, plaintextHash, encryptedBlob, ceremonyLeader));
            if (string.IsNullOrEmpty(signature) || signature == "ERROR") return null;
            return JsonConvert.SerializeObject(new
            {
                OwnerAddress = ownerAddress, SmartContractUID = smartContractUID, EncryptedBlob = encryptedBlob, PlaintextHash = plaintextHash,
                Version = BACKUP_VERSION, GroupPublicKey = groupPublicKey ?? "", CeremonyLeader = ceremonyLeader, Timestamp = timestamp, Signature = signature,
            });
        }

        public static string BuildStoreSignMessage(string ownerAddress, string smartContractUID, long timestamp,
            int version, string? groupPublicKey, string? plaintextHash, string encryptedBlob)
        {
            // Every field the peer stores is covered: an on-path change to GroupPublicKey (which
            // gates future overwrites), PlaintextHash (which older owners' check-skip reads) or Version would
            // otherwise ride on a valid signature.
            var blobHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(encryptedBlob ?? string.Empty))).ToLowerInvariant();
            return $"{ownerAddress}.{smartContractUID}.{timestamp}.{version}.{(groupPublicKey ?? string.Empty).Trim().ToLowerInvariant()}.{(plaintextHash ?? string.Empty).Trim().ToLowerInvariant()}.{blobHash}";
        }

        /// <summary>
        /// What a validator signs to ask one peer for its key backups: the peer's address is in it, so the request is
        /// answered by that peer alone, and it has a prefix of its own and no dots, so it is no other message a node
        /// verifies (a key ceremony's start is signed over "{session}.{leader}.{timestamp}"). With <paramref name="nonce"/>
        /// (<see cref="NewRecoveryNonce"/>) the request is one a peer answers once: the message has a prefix of its own
        /// then, so it is never the message of a request without one.
        /// </summary>
        public static string BuildRecoverySignMessage(string requesterAddress, string peerAddress, long timestamp, string? nonce = null) =>
            string.IsNullOrEmpty(nonce)
                ? $"vfx-frost-backup-recover|{requesterAddress}|{peerAddress}|{timestamp}"
                : $"vfx-frost-backup-recover-once|{requesterAddress}|{peerAddress}|{timestamp}|{nonce}";

        /// <summary>A recovery request's nonce: 16 random bytes in lower-case hex (<see cref="FrostPeerKeyBackup.RecoveryNonceChars"/> characters).</summary>
        public static string NewRecoveryNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(FrostPeerKeyBackup.RecoveryNonceChars / 2)).ToLowerInvariant();

        #region Encryption / Decryption

        /// <summary>
        /// Encrypt a FrostValidatorKeyStore into an AES-256-GCM blob.
        /// The encryption key is derived deterministically from the validator's VFX private key.
        /// </summary>
        /// <returns>
        /// (base64EncryptedBlob, blobHash) or (null, null) on failure. The second value is a SHA-256 of the encrypted blob,
        /// sent in the field where builds before this one sent a SHA-256 of the backed-up key package: that gave every peer
        /// a value derived from the secret share. A hash of the blob tells a peer nothing the blob does not, and peers on
        /// older builds still find a hash in the field.
        /// </returns>
        public static (string? encryptedBlob, string? plaintextHash) EncryptKeyPackage(
            string validatorAddress, string smartContractUID, FrostValidatorKeyStore keyStore)
        {
            try
            {
                // A share still sealed under the wallet password (read while the wallet was locked) is not the share:
                // backed up, it would be restored as one nothing can sign with.
                if (VerifiedXCore.Services.KeystoreCrypto.IsSealed(keyStore.KeyPackage))
                {
                    ErrorLogUtility.LogError("Key share is sealed (wallet locked); not backed up", "FrostKeyBackupService.EncryptKeyPackage");
                    return (null, null);
                }

                // Serialize the key store components to JSON
                var plaintextObj = new
                {
                    keyStore.KeyPackage,
                    keyStore.PubkeyPackage,
                    keyStore.GroupPublicKey,
                    keyStore.ParticipantOrderJson
                };
                var plaintextJson = JsonConvert.SerializeObject(plaintextObj);
                var plaintextBytes = Encoding.UTF8.GetBytes(plaintextJson);

                // Derive encryption key from VFX private key
                var encryptionKey = DeriveEncryptionKey(validatorAddress);
                if (encryptionKey == null)
                {
                    ErrorLogUtility.LogError("Failed to derive encryption key", "FrostKeyBackupService.EncryptKeyPackage");
                    return (null, null);
                }

                // A fresh random nonce for every encryption, kept with the blob. The nonce used to be derived from the key and
                // the contract UID alone, so two encryptions under one UID (a UID used again for another key) reused it:
                // the two ciphertexts then gave away each other's plaintext, and the key that authenticates them.
                var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(NonceBytes);
                var ciphertext = new byte[plaintextBytes.Length];
                var tag = new byte[16]; // GCM tag is 16 bytes

                // CrossPlatformAesGcm: AesGcm is not supported on macOS under .NET 6; the managed fallback writes the same format.
                VerifiedXCore.Privacy.CrossPlatformAesGcm.Encrypt(encryptionKey, nonce, plaintextBytes, ciphertext, tag, BlobBinding(smartContractUID));

                // nonce, tag, ciphertext; marked as this form so a blob of the earlier form is still read as before
                var combined = new byte[nonce.Length + tag.Length + ciphertext.Length];
                Buffer.BlockCopy(nonce, 0, combined, 0, nonce.Length);
                Buffer.BlockCopy(tag, 0, combined, nonce.Length, tag.Length);
                Buffer.BlockCopy(ciphertext, 0, combined, nonce.Length + tag.Length, ciphertext.Length);

                var encryptedBlob = RandomNonceBlobPrefix + Convert.ToBase64String(combined);

                // Clear sensitive data
                Array.Clear(encryptionKey, 0, encryptionKey.Length);

                return (encryptedBlob, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(encryptedBlob))).ToLower());
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Encryption failed: {ex.Message}", "FrostKeyBackupService.EncryptKeyPackage");
                return (null, null);
            }
        }

        /// <summary>
        /// Decrypt an AES-256-GCM encrypted backup blob and return the key store components.
        /// Returns null if decryption fails (wrong key, tampered data, etc.)
        /// </summary>
        public static FrostKeyBackupPlaintext? DecryptKeyPackage(
            string validatorAddress, string smartContractUID, string encryptedBlob)
        {
            // The key a backup is written under now first, then the keys earlier builds wrote it under: a backup a peer
            // kept from before still opens, whichever way this node's account spells the same private key.
            var keys = DeriveDecryptionKeys(validatorAddress);
            if (keys == null)
            {
                ErrorLogUtility.LogError("Failed to derive encryption key for decryption", "FrostKeyBackupService.DecryptKeyPackage");
                return null;
            }
            try
            {
                foreach (var encryptionKey in keys)
                {
                    try { return DecryptWithKey(encryptionKey, smartContractUID, encryptedBlob); }
                    catch (CryptographicException) { } // this key does not open it: the next one is tried
                }
                // GCM auth tag mismatch under every key — data was tampered with or wrong key
                LogUtility.Log("[FROST Backup] Decryption failed: GCM authentication tag mismatch (tampered or wrong key)",
                    "FrostKeyBackupService.DecryptKeyPackage");
                return null;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Decryption failed: {ex.Message}", "FrostKeyBackupService.DecryptKeyPackage");
                return null;
            }
            finally
            {
                foreach (var k in keys) Array.Clear(k, 0, k.Length);
            }
        }

        /// <summary>Opens a blob of either form under one key; throws <see cref="CryptographicException"/> when the key does not open it.</summary>
        private static FrostKeyBackupPlaintext? DecryptWithKey(byte[] encryptionKey, string smartContractUID, string encryptedBlob)
        {
            if (encryptedBlob.StartsWith(RandomNonceBlobPrefix, StringComparison.Ordinal))
                return DecryptRandomNonceBlob(encryptionKey, smartContractUID, encryptedBlob.Substring(RandomNonceBlobPrefix.Length));

            // A blob of the earlier form: its nonce is derived from the key and the contract UID.
            var combined = Convert.FromBase64String(encryptedBlob);
            if (combined.Length < 17) // minimum: 16-byte tag + 1 byte ciphertext
            {
                ErrorLogUtility.LogError("Encrypted blob too short", "FrostKeyBackupService.DecryptKeyPackage");
                return null;
            }

            // Extract tag and ciphertext
            var tag = new byte[16];
            var ciphertext = new byte[combined.Length - 16];
            Buffer.BlockCopy(combined, 0, tag, 0, 16);
            Buffer.BlockCopy(combined, 16, ciphertext, 0, ciphertext.Length);

            // Derive deterministic nonce from encryption key + contract UID
            var nonce = DeriveNonce(encryptionKey, smartContractUID);

            // Decrypt with AES-256-GCM (will throw if tag doesn't match = tampered data or another key)
            var plaintext = new byte[ciphertext.Length];
            VerifiedXCore.Privacy.CrossPlatformAesGcm.Decrypt(encryptionKey, nonce, ciphertext, tag, plaintext, null);

            // Deserialize the plaintext
            var plaintextJson = Encoding.UTF8.GetString(plaintext);
            return JsonConvert.DeserializeObject<FrostKeyBackupPlaintext>(plaintextJson);
        }

        private const string EncryptionKeyDomain = "frost-key-backup-v1";

        /// <summary>
        /// Derive AES-256 encryption key from the validator's VFX private key.
        /// Key = HMAC-SHA256(the key's 32-byte value, "frost-key-backup-v1"). The value is the scalar the node signs with,
        /// as an export writes it (<see cref="VerifiedXCore.Utilities.KeyParsing.CanonicalKeyHexFromStored"/>), so one
        /// private key gives one backup key however its account spells it: an HD account stores "00" before the hex, an
        /// imported key does not, and an account an older wallet mis-imported stores a negative number that its export
        /// writes reduced.
        /// </summary>
        private static byte[]? DeriveEncryptionKey(string validatorAddress)
        {
            var keys = DeriveDecryptionKeys(validatorAddress);
            if (keys == null) return null;
            foreach (var older in keys.Skip(1)) Array.Clear(older, 0, older.Length);
            return keys[0];
        }

        /// <summary>
        /// The key backups are written under (first), then each other key an earlier build could have written one under:
        /// it derived from the stored hex as it was, so every spelling Core stores this private key in is tried. Null when
        /// the account is not in this wallet or its key cannot be read.
        /// </summary>
        private static List<byte[]>? DeriveDecryptionKeys(string validatorAddress)
        {
            try
            {
                var account = AccountData.GetSingleAccount(validatorAddress);
                if (account == null)
                {
                    ErrorLogUtility.LogError($"Account not found for address: {validatorAddress}",
                        "FrostKeyBackupService.DeriveEncryptionKey");
                    return null;
                }

                var privateKeyHex = account.GetKey;
                var value = AccountKeyValue(privateKeyHex);
                var keys = new List<byte[]> { BackupKeyFrom(value) };

                // An account stores the key's BigInteger hex (no leading zero digits, a "0" before a top digit of 8 or
                // more, so its length can be odd); an HD account stores "00" and the key's bytes in hex, without leading
                // zero bytes (BIP32), or as given to it. Earlier builds read each as given, an odd length cut short.
                var spellings = new List<string> { privateKeyHex };
                if (value.Length == 32)
                {
                    var bigIntegerHex = new BigInteger(value, isUnsigned: true, isBigEndian: true).ToString("x");
                    spellings.Add(bigIntegerHex);
                    spellings.Add("00" + Convert.ToHexString(value).ToLowerInvariant());
                    spellings.Add("00" + Convert.ToHexString(value.SkipWhile(b => b == 0).ToArray()).ToLowerInvariant());
                    spellings.Add("00" + bigIntegerHex);
                    // An account an older wallet mis-imported stores its secret as a negative number (the key's value
                    // less the curve order); exported and imported again it is stored as the value.
                    var curveOrder = VerifiedXCore.Utilities.KeyParsing.CurveOrder;
                    spellings.Add((new BigInteger(value, isUnsigned: true, isBigEndian: true) - curveOrder).ToString("x"));
                }
                foreach (var spelling in spellings)
                {
                    var spelled = HexToBytes(spelling);
                    var legacy = BackupKeyFrom(spelled);
                    Array.Clear(spelled, 0, spelled.Length);
                    if (!keys.Any(k => k.AsSpan().SequenceEqual(legacy))) keys.Add(legacy);
                }
                Array.Clear(value, 0, value.Length);
                return keys;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Key derivation failed: {ex.Message}",
                    "FrostKeyBackupService.DeriveEncryptionKey");
                return null;
            }
        }

        /// <summary>HMAC-SHA256 with the key bytes as key and the domain separator as data: 32 bytes, an AES-256 key.</summary>
        private static byte[] BackupKeyFrom(byte[] keyBytes)
        {
            using var hmac = new HMACSHA256(keyBytes);
            return hmac.ComputeHash(Encoding.UTF8.GetBytes(EncryptionKeyDomain));
        }

        /// <summary>
        /// The private key's value as 32 big-endian bytes, whatever the spelling of its hex: the stored hex read as the
        /// node reads it to sign (a signed number), reduced into [1, n-1].
        /// </summary>
        private static byte[] AccountKeyValue(string privateKeyHex)
        {
            var hex = privateKeyHex.Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                hex = hex.Substring(2);
            return VerifiedXCore.Utilities.BoundedDecode.Hex(VerifiedXCore.Utilities.KeyParsing.CanonicalKeyHexFromStored(hex), 32);
        }

        /// <summary>Marks a blob written with a random nonce: <c>v2:</c> then base64 of nonce, tag and ciphertext.</summary>
        public const string RandomNonceBlobPrefix = "v2:";
        private const int NonceBytes = 12;

        /// <summary>What a blob is bound to besides its key: the contract it backs up, so it decrypts under no other UID.</summary>
        private static byte[] BlobBinding(string smartContractUID) => Encoding.UTF8.GetBytes("vfx-frost-backup|" + smartContractUID);

        private static FrostKeyBackupPlaintext? DecryptRandomNonceBlob(byte[] encryptionKey, string smartContractUID, string base64)
        {
            var combined = Convert.FromBase64String(base64);
            if (combined.Length < NonceBytes + 16 + 1) return null;
            var nonce = combined.AsSpan(0, NonceBytes).ToArray();
            var tag = combined.AsSpan(NonceBytes, 16).ToArray();
            var ciphertext = combined.AsSpan(NonceBytes + 16).ToArray();
            var plaintext = new byte[ciphertext.Length];
            VerifiedXCore.Privacy.CrossPlatformAesGcm.Decrypt(encryptionKey, nonce, ciphertext, tag, plaintext, BlobBinding(smartContractUID));
            return JsonConvert.DeserializeObject<FrostKeyBackupPlaintext>(Encoding.UTF8.GetString(plaintext));
        }

        /// <summary>
        /// The nonce of a blob of the earlier form: the first 12 bytes of HMAC-SHA256(encryption key, contract UID). It is
        /// only read now: two encryptions under one UID reused it.
        /// </summary>
        private static byte[] DeriveNonce(byte[] encryptionKey, string smartContractUID)
        {
            using (var hmac = new HMACSHA256(encryptionKey))
            {
                var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(smartContractUID));
                var nonce = new byte[12]; // AES-GCM nonce is 12 bytes
                Buffer.BlockCopy(hash, 0, nonce, 0, 12);
                return nonce;
            }
        }

        private static byte[] HexToBytes(string hex)
        {
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                hex = hex.Substring(2);

            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            }
            return bytes;
        }

        #endregion

        #region Broadcast

        /// <summary>
        /// Whether the chain holds nothing under this id: a ceremony's id before its vault is minted, or a re-key's
        /// before its key is recorded (a vault's later key is filed under an id of its own, which is no contract).
        /// False when that cannot be read.
        /// </summary>
        private static bool NotOnChainYet(string smartContractUID)
        {
            try { if (VerifiedXCore.Models.SmartContractStateTrei.GetSmartContractHeader(smartContractUID) != null) return false; }
            catch { return false; }
            try
            {
                var key = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(smartContractUID);
                return !(key != null && key.Generation > 0 && string.Equals(key.KeyUID, smartContractUID, StringComparison.Ordinal));
            }
            catch { return true; } // no key can be read under it: as an id with no contract
        }

        /// <summary>
        /// The holders of a key, as its ceremony recorded them with the share. They are who a backup goes to while the
        /// chain holds no contract for it, and so no snapshot to read: the set the vault's snapshot is made from. Empty
        /// for a share kept without its holders (an older ceremony's), which is sent as before.
        /// </summary>
        private static VerifiedXCore.Utilities.JsonShape HolderList =>
            new(MaxDepth: 1, MaxItems: VerifiedXCore.Utilities.BoundedJson.ValidatorItems, MaxContainers: 1, MaxStringBytes: 128);

        private static HashSet<string> KeyHolders(FrostValidatorKeyStore? keyStore)
        {
            var holders = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(keyStore?.ParticipantOrderJson)) return holders;
            try
            {
                foreach (var holder in VerifiedXCore.Utilities.BoundedJson.Parse(keyStore.ParticipantOrderJson, HolderList))
                    if (holder.Type == Newtonsoft.Json.Linq.JTokenType.String && (string?)holder is { Length: > 0 } address) holders.Add(address);
            }
            catch (JsonException) { }
            return holders;
        }

        /// <summary>
        /// Count the queued work before the save returns. The registry and broadcast setup read the stores.
        /// Once setup has handed the requests to the peers, a close need not wait for their replies.
        /// </summary>
        internal static async Task BackupAfterSaveAsync(FrostValidatorKeyStore share, Func<List<VBTCValidator>> readValidators, bool relabeled = false)
        {
            try
            {
                Task? sending = null;
                using (var reads = DbBackgroundWork.Enter())
                {
                    if (!reads.Entered) return;
                    await Task.Run(() =>
                    {
                        var validators = readValidators();
                        if (validators is { Count: > 0 })
                            sending = StartBroadcast(share.ValidatorAddress, share.SmartContractUID, share, validators);
                    }).ConfigureAwait(false);
                }
                if (sending != null) await sending.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (relabeled)
                    ErrorLogUtility.LogError($"Backup re-broadcast after SCUID update failed: {ex.Message}", "FrostValidatorKeyStore.UpdateSmartContractUID");
                else
                    ErrorLogUtility.LogError($"Backup broadcast failed: {ex.Message}", "FrostValidatorKeyStore.SaveKeyPackage");
            }
        }

        /// <summary>
        /// Encrypt and broadcast a single key package backup to all peer validators.
        /// Called immediately after SaveKeyPackage() and after UpdateSmartContractUID().
        /// </summary>
        public static Task<(int successCount, int failCount)> BroadcastBackupToValidators(
            string validatorAddress, string smartContractUID,
            FrostValidatorKeyStore keyStore, List<VBTCValidator> validators)
        {
            using var reads = DbBackgroundWork.Enter();
            if (!reads.Entered) return Task.FromResult((0, validators.Count));
            return StartBroadcast(validatorAddress, smartContractUID, keyStore, validators);
        }

        // All store reads run synchronously before the first await. Only the peer requests may outlive the scope.
        private static async Task<(int successCount, int failCount)> StartBroadcast(
            string validatorAddress, string smartContractUID,
            FrostValidatorKeyStore keyStore, List<VBTCValidator> validators)
        {
            try
            {
                if (FrostValidatorKeyStore.IsBesideTheRightOne(keyStore)) return (0, 0); // the right one is sent
                // S3C §8: residency — broadcast a contract's backup ONLY to its DKG snapshot
                // members. Public contracts have public-only snapshots (behavior-preserving);
                // legacy no-snapshot → leave as-is.
                var snapAddrs = VBTCService.ResolveContractSnapshot(smartContractUID);
                if (snapAddrs.Count > 0)
                {
                    var snapSet = new HashSet<string>(snapAddrs);
                    validators = validators.Where(v => snapSet.Contains(v.ValidatorAddress)).ToList();
                }
                else if (NotOnChainYet(smartContractUID) && KeyHolders(keyStore) is { Count: > 0 } holders)
                {
                    // A ceremony's backup is sent before its vault is on chain, with no snapshot to go by: only the key's holders.
                    validators = validators.Where(v => holders.Contains(v.ValidatorAddress)).ToList();
                }

                // Encrypt the key package
                var (encryptedBlob, plaintextHash) = EncryptKeyPackage(validatorAddress, smartContractUID, keyStore);
                if (string.IsNullOrEmpty(encryptedBlob) || string.IsNullOrEmpty(plaintextHash))
                {
                    ErrorLogUtility.LogError("Failed to encrypt key package for backup broadcast",
                        "FrostKeyBackupService.BroadcastBackupToValidators");
                    return (0, validators.Count);
                }

                // Check blob size
                if (encryptedBlob.Length > MAX_BLOB_SIZE)
                {
                    ErrorLogUtility.LogError($"Encrypted blob exceeds max size: {encryptedBlob.Length} > {MAX_BLOB_SIZE}",
                        "FrostKeyBackupService.BroadcastBackupToValidators");
                    return (0, validators.Count);
                }

                // Sign the backup request
                var timestamp = TimeUtil.GetTime();
                var signMessage = BuildStoreSignMessage(validatorAddress, smartContractUID, timestamp, BACKUP_VERSION, keyStore?.GroupPublicKey, plaintextHash, encryptedBlob);
                var signature = VerifiedXCore.Services.SignatureService.AddressSignature(validatorAddress, signMessage);
                if (signature == "ERROR")
                {
                    ErrorLogUtility.LogError("Failed to sign backup request",
                        "FrostKeyBackupService.BroadcastBackupToValidators");
                    return (0, validators.Count);
                }

                var requestPayload = JsonConvert.SerializeObject(new
                {
                    OwnerAddress = validatorAddress,
                    SmartContractUID = smartContractUID,
                    EncryptedBlob = encryptedBlob,
                    PlaintextHash = plaintextHash,
                    Version = BACKUP_VERSION,
                    GroupPublicKey = keyStore?.GroupPublicKey ?? "",
                    Timestamp = timestamp,
                    Signature = signature
                });

                var namingLeader = StoreRequestNamingLeader(CeremonyLeaderToName(validatorAddress, smartContractUID, keyStore),
                    validatorAddress, smartContractUID, timestamp, keyStore?.GroupPublicKey, plaintextHash, encryptedBlob);

                // Compute expected hash for verification
                var expectedStoredHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(encryptedBlob))).ToLower();

                // Send to all peers in parallel (exclude self)
                var successCount = 0;
                var failCount = 0;
                var tasks = new List<Task>();

                foreach (var validator in validators)
                {
                    if (validator.ValidatorAddress == validatorAddress) continue;
                    if (string.IsNullOrEmpty(validator.IPAddress)) continue;

                    var v = validator; // capture for closure
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            var url = $"http://{v.IPAddress}:{Globals.FrostValidatorPort}/frost/backup/store";
                            var response = await PostStoreAsync(url, requestPayload, namingLeader);

                            if (response.IsSuccessStatusCode)
                            {
                                var responseBody = await response.Content.ReadAsStringAsync();
                                var responseObj = JsonConvert.DeserializeAnonymousType(responseBody,
                                    new { Success = false, StoredHash = "" });

                                if (responseObj?.Success == true && responseObj.StoredHash == expectedStoredHash)
                                {
                                    Interlocked.Increment(ref successCount);
                                }
                                else
                                {
                                    LogUtility.Log($"[FROST Backup] Peer {v.ValidatorAddress} stored backup but hash mismatch",
                                        "FrostKeyBackupService.BroadcastBackupToValidators");
                                    Interlocked.Increment(ref failCount);
                                }
                            }
                            else
                            {
                                Interlocked.Increment(ref failCount);
                            }
                        }
                        catch (Exception ex)
                        {
                            LogUtility.Log($"[FROST Backup] Failed to send backup to {v.ValidatorAddress}: {ex.Message}",
                                "FrostKeyBackupService.BroadcastBackupToValidators");
                            Interlocked.Increment(ref failCount);
                        }
                    }));
                }

                await Task.WhenAll(tasks);

                LogUtility.Log($"[FROST Backup] Broadcast complete for contract {smartContractUID}: " +
                    $"{successCount} success, {failCount} failed out of {validators.Count - 1} peers",
                    "FrostKeyBackupService.BroadcastBackupToValidators");

                return (successCount, failCount);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Broadcast failed: {ex.Message}",
                    "FrostKeyBackupService.BroadcastBackupToValidators");
                return (0, validators.Count);
            }
        }

        /// <summary>
        /// Broadcast all existing local key packages as encrypted backups to peers.
        /// Used for retroactive backup of keys from already-completed DKG ceremonies.
        /// </summary>
        public static async Task<(int totalSuccess, int totalFail)> BroadcastAllExistingBackups(
            string validatorAddress, List<VBTCValidator> validators)
        {
            try
            {
                var allKeys = FrostValidatorKeyStore.GetAllKeyPackages();
                if (allKeys.Count == 0)
                {
                    LogUtility.Log("[FROST Backup] No local key packages found for retroactive broadcast",
                        "FrostKeyBackupService.BroadcastAllExistingBackups");
                    return (0, 0);
                }

                var totalSuccess = 0;
                var totalFail = 0;

                LogUtility.Log($"[FROST Backup] Starting retroactive broadcast of {allKeys.Count} key packages",
                    "FrostKeyBackupService.BroadcastAllExistingBackups");

                foreach (var keyStore in allKeys)
                {
                    var (success, fail) = await BroadcastBackupToValidators(
                        validatorAddress, keyStore.SmartContractUID, keyStore, validators);
                    totalSuccess += success;
                    totalFail += fail;

                    // Brief delay to avoid overwhelming peers
                    await Task.Delay(500);
                }

                LogUtility.Log($"[FROST Backup] Retroactive broadcast complete: {totalSuccess} total successes, {totalFail} total failures across {allKeys.Count} contracts",
                    "FrostKeyBackupService.BroadcastAllExistingBackups");

                return (totalSuccess, totalFail);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Retroactive broadcast failed: {ex.Message}",
                    "FrostKeyBackupService.BroadcastAllExistingBackups");
                return (0, 0);
            }
        }

        /// <summary>
        /// Periodic re-broadcast to the contract's peers. It used to ask each peer first whether its copy matched a hash
        /// of the plaintext and skip it if so; no value derived from the plaintext is sent to peers now, and each
        /// encryption has a fresh nonce, so nothing a peer holds can match: each peer is sent the backup itself
        /// and keeps it in place of its copy. The skip count stays for callers.
        /// </summary>
        public static Task<(int successCount, int skipCount, int failCount)> SmartBroadcastBackupToValidators(
            string validatorAddress, string smartContractUID,
            FrostValidatorKeyStore keyStore, List<VBTCValidator> validators)
        {
            using var reads = DbBackgroundWork.Enter();
            if (!reads.Entered) return Task.FromResult((0, 0, validators.Count));
            return StartSmartBroadcast(validatorAddress, smartContractUID, keyStore, validators);
        }

        // All store reads run synchronously before the first await. Only the peer requests may outlive the scope.
        private static async Task<(int successCount, int skipCount, int failCount)> StartSmartBroadcast(
            string validatorAddress, string smartContractUID,
            FrostValidatorKeyStore keyStore, List<VBTCValidator> validators)
        {
            try
            {
                if (FrostValidatorKeyStore.IsBesideTheRightOne(keyStore)) return (0, 0, 0); // the right one is sent
                // S3C §8: residency — broadcast a contract's backup ONLY to its DKG snapshot members.
                var snapAddrs = VBTCService.ResolveContractSnapshot(smartContractUID);
                if (snapAddrs.Count > 0)
                {
                    var snapSet = new HashSet<string>(snapAddrs);
                    validators = validators.Where(v => snapSet.Contains(v.ValidatorAddress)).ToList();
                }
                else if (NotOnChainYet(smartContractUID) && KeyHolders(keyStore) is { Count: > 0 } holders)
                {
                    // A ceremony's backup is sent before its vault is on chain, with no snapshot to go by: only the key's holders.
                    validators = validators.Where(v => holders.Contains(v.ValidatorAddress)).ToList();
                }

                var (encryptedBlob, plaintextHash) = EncryptKeyPackage(validatorAddress, smartContractUID, keyStore);
                if (string.IsNullOrEmpty(encryptedBlob) || string.IsNullOrEmpty(plaintextHash))
                    return (0, 0, validators.Count);

                // A blob no peer keeps is not sent, as in the broadcast after a ceremony.
                if (encryptedBlob.Length > MAX_BLOB_SIZE)
                {
                    ErrorLogUtility.LogError($"Encrypted blob for {smartContractUID} exceeds max size: {encryptedBlob.Length} > {MAX_BLOB_SIZE}",
                        "FrostKeyBackupService.SmartBroadcastBackupToValidators");
                    return (0, 0, validators.Count);
                }

                var successCount = 0;
                var skipCount = 0;
                var failCount = 0;
                var tasks = new List<Task>();

                // Sign backup request once (reused for all peers)
                var timestamp = TimeUtil.GetTime();
                var signMessage = BuildStoreSignMessage(validatorAddress, smartContractUID, timestamp, BACKUP_VERSION, keyStore?.GroupPublicKey, plaintextHash, encryptedBlob);
                var signature = VerifiedXCore.Services.SignatureService.AddressSignature(validatorAddress, signMessage);
                if (signature == "ERROR") return (0, 0, validators.Count);
                var namingLeader = StoreRequestNamingLeader(CeremonyLeaderToName(validatorAddress, smartContractUID, keyStore),
                    validatorAddress, smartContractUID, timestamp, keyStore?.GroupPublicKey, plaintextHash, encryptedBlob);

                var expectedStoredHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(encryptedBlob))).ToLower();

                foreach (var validator in validators)
                {
                    if (validator.ValidatorAddress == validatorAddress) continue;
                    if (string.IsNullOrEmpty(validator.IPAddress)) continue;

                    var v = validator;
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            var storeUrl = $"http://{v.IPAddress}:{Globals.FrostValidatorPort}/frost/backup/store";
                            var storePayload = JsonConvert.SerializeObject(new
                            {
                                OwnerAddress = validatorAddress,
                                SmartContractUID = smartContractUID,
                                EncryptedBlob = encryptedBlob,
                                PlaintextHash = plaintextHash,
                                Version = BACKUP_VERSION,
                                GroupPublicKey = keyStore?.GroupPublicKey ?? "",
                                Timestamp = timestamp,
                                Signature = signature
                            });
                            var storeResponse = await PostStoreAsync(storeUrl, storePayload, namingLeader);

                            if (storeResponse.IsSuccessStatusCode)
                            {
                                var storeBody = await storeResponse.Content.ReadAsStringAsync();
                                var storeResult = JsonConvert.DeserializeAnonymousType(storeBody,
                                    new { Success = false, StoredHash = "" });

                                if (storeResult?.Success == true && storeResult.StoredHash == expectedStoredHash)
                                    Interlocked.Increment(ref successCount);
                                else
                                    Interlocked.Increment(ref failCount);
                            }
                            else
                            {
                                Interlocked.Increment(ref failCount);
                            }
                        }
                        catch
                        {
                            Interlocked.Increment(ref failCount);
                        }
                    }));
                }

                await Task.WhenAll(tasks);
                return (successCount, skipCount, failCount);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Smart broadcast failed: {ex.Message}",
                    "FrostKeyBackupService.SmartBroadcastBackupToValidators");
                return (0, 0, validators.Count);
            }
        }

        #endregion

        #region Recovery

        /// <summary>
        /// Recover FROST key packages from peer validators.
        /// Signs a recovery request, sends it to peers, decrypts returned blobs,
        /// and restores the local FrostValidatorKeyStore records. With <paramref name="onlyMissing"/> a contract whose
        /// share this node already holds is left as it is, and only the shares it does not hold are restored.
        /// A copy is restored only as this validator's share of the key the chain records (<see cref="FrostShareCheck"/>):
        /// one that opens and names the right group key can still be of a peer's making, and what is restored takes a held
        /// share's place and is sent out as the new backup.
        /// </summary>
        public static async Task<PeerRecoveryResult> RecoverKeysFromPeers(
            string validatorAddress, List<VBTCValidator> validators, bool onlyMissing = false)
        {
            var result = new PeerRecoveryResult();
            try
            {
                LogUtility.Log($"[FROST Backup] Starting key recovery for {validatorAddress} from {validators.Count} peers",
                    "FrostKeyBackupService.RecoverKeysFromPeers");

                // Every peer is asked, several at once and in an order no peer chooses, each with a request signed for it
                // alone: a request signed once was accepted for five minutes, so one peer that answered slowly made it
                // expire for every peer asked after it. A copy is opened as it is read from its peer and is not kept: the
                // copies of every peer together are as long as the peers make them, so what this node holds is the keys
                // it restored, a hash of each copy it has tried, and the one copy being opened. Of a copy of a key whose
                // public package the chain does not name, the key package is kept too (FrostShareCheck.MaxKeyPackageChars at most).
                var toAskFor = new Dictionary<(string Uid, string? OtherUid, string GroupKey), (FrostShareCheck.ChainKey Key, HashSet<string> KeyPackages)>();
                var blobsByContract = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                var merge = new object();
                var peers = validators.Where(v => v.ValidatorAddress != validatorAddress && !string.IsNullOrEmpty(v.IPAddress))
                    .OrderBy(_ => System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue)).ToList();
                using var asking = new SemaphoreSlim(PeersAskedAtOnce);
                await Task.WhenAll(peers.Select(async validator =>
                {
                    await asking.WaitAsync();
                    try
                    {
                        var requestPayload = SignedRecoveryRequest(validatorAddress, validator.ValidatorAddress);
                        if (requestPayload == null) { lock (merge) { result.PeersAsked++; result.PeersFailed++; } return; }
                        var fromThisPeer = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var answer = await FetchBackupsFromPeer(validator, requestPayload, backup =>
                        {
                            if (backup == null || string.IsNullOrEmpty(backup.SmartContractUID) || backup.EncryptedBlob == null) return;
                            if (!fromThisPeer.Add(backup.SmartContractUID)) return; // a peer keeps one backup a contract for an owner
                            lock (merge)
                            {
                                // One copy a contract from each peer (the reader hands on no more), distinct copies compared
                                // by a hash of the blob: no peer can take the places of another peer's copy.
                                if (!blobsByContract.TryGetValue(backup.SmartContractUID, out var seen))
                                    blobsByContract[backup.SmartContractUID] = seen = new HashSet<string>(StringComparer.Ordinal);
                                if (seen.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(backup.EncryptedBlob)))))
                                    RestoreCopy(backup, validatorAddress, onlyMissing, result, toAskFor);
                            }
                        });
                        var backups = answer?.Items;
                        lock (merge)
                        {
                            result.PeersAsked++;
                            if (backups == null) { result.PeersFailed++; return; }
                            if (!answer!.Complete) result.PeersIncomplete.Add(validator.ValidatorAddress);
                            result.FromPeer[validator.ValidatorAddress] = backups.Count;
                        }
                        LogUtility.Log($"[FROST Backup] Peer {validator.ValidatorAddress} returned {backups?.Count ?? 0} backup(s)", "FrostKeyBackupService.RecoverKeysFromPeers");
                    }
                    finally { asking.Release(); }
                }));

                if (blobsByContract.Count == 0)
                {
                    LogUtility.Log($"[FROST Backup] No backups recovered from any peer ({result.PeersAsked} asked, {result.PeersFailed} failed)",
                        "FrostKeyBackupService.RecoverKeysFromPeers");
                    return result;
                }

                var answers = await Task.WhenAll(toAskFor.Values.Where(copies => !result.RestoredContracts.Contains(copies.Key.Uid)).Select(async copies =>
                {
                    await asking.WaitAsync();
                    string? package = null;
                    try { package = await PackageOfTheHoldersAsync(copies.Key, validatorAddress, validators); }
                    catch (Exception ex) { ErrorLogUtility.LogError($"Asking the holders of {copies.Key.Uid} failed: {ex.Message}", "FrostKeyBackupService.RecoverKeysFromPeers"); }
                    finally { asking.Release(); }
                    return (copies.Key, copies.KeyPackages, Package: package);
                }));
                foreach (var (key, copies, package) in answers)
                {
                    if (result.RestoredContracts.Contains(key.Uid)) continue;
                    if (package == null) result.Unconfirmed.Add(key.Uid);
                    else if (copies.FirstOrDefault(k => FrostShareCheck.Refusal(key, validatorAddress, k, package) == null) is { } share)
                        Restore(key, validatorAddress, share, package, result);
                    else
                        LogUtility.Log($"[FROST Backup] Not restoring a backup for {key.Uid}: no copy is this validator's share of the key its other holders have", "FrostKeyBackupService.RecoverKeysFromPeers");
                }
                result.Unconfirmed.ExceptWith(result.RestoredContracts);
                if (result.Unconfirmed.Count > 0)
                    LogUtility.Log($"[FROST Backup] {result.Unconfirmed.Count} key package(s) not restored yet: the chain does not record their key, too few of its other holders answered to check them by, or they could not be saved (see the error log). The peers keep the copies.",
                        "FrostKeyBackupService.RecoverKeysFromPeers");

                LogUtility.Log($"[FROST Backup] Recovery complete: {result.RestoredContracts.Count}/{blobsByContract.Count} key packages restored from {result.PeersAsked - result.PeersFailed} of {result.PeersAsked} peers",
                    "FrostKeyBackupService.RecoverKeysFromPeers");

                return result;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Recovery failed: {ex.Message}",
                    "FrostKeyBackupService.RecoverKeysFromPeers");
                return result;
            }
        }

        /// <summary>
        /// Decrypts one copy and restores its key, unless its contract is restored already: the first copy of a contract
        /// that decrypts, that is this validator's share of the key the chain records, and that the key store takes is the
        /// one restored. Any other changes nothing, for this contract or for a later copy. Where the chain does not have the
        /// hash of the key's public key package, the copy goes to <paramref name="toAskFor"/>: the key's other holders are asked.
        /// Everything goes by the key the copy is of (<see cref="FrostShareCheck.ChainKey.Uid"/>), not by the id it came under:
        /// a share of one vault that a peer returns under another's ceremony id takes nothing from that other vault.
        /// </summary>
        private static void RestoreCopy(BackupRecoveryItem backup, string validatorAddress, bool onlyMissing, PeerRecoveryResult result,
            Dictionary<(string Uid, string? OtherUid, string GroupKey), (FrostShareCheck.ChainKey Key, HashSet<string> KeyPackages)> toAskFor)
        {
            var contract = backup.SmartContractUID;
            bool Settled(string uid) => result.RestoredContracts.Contains(uid) || (onlyMissing && FrostValidatorKeyStore.GetKeyPackage(uid, validatorAddress) != null);
            // Said of a ceremony's id only once the key is known: a peer can return a share of another key under it.
            if (FrostShareCheck.IsAKeysOwn(contract) && Settled(contract)) return;
            try
            {
                var plaintext = DecryptKeyPackage(validatorAddress, contract, backup.EncryptedBlob);
                if (plaintext == null)
                {
                    LogUtility.Log($"[FROST Backup] Failed to decrypt backup for contract {contract} — skipping (may be tampered)",
                        "FrostKeyBackupService.RecoverKeysFromPeers");
                    return;
                }

                FrostShareCheck.ChainKey? key = null;
                try { key = FrostShareCheck.KeyFiledUnder(contract, plaintext.GroupPublicKey); }
                catch (Exception ex) { LogUtility.Log($"[FROST Backup] The key of {contract} cannot be read from chain state now: {ex.Message}", "FrostKeyBackupService.RecoverKeysFromPeers"); }
                bool IsHeldAs(string uid) => FrostValidatorKeyStore.GetKeyPackage(uid, validatorAddress) is { } held && held.KeyPackage == plaintext.KeyPackage && held.PubkeyPackage == plaintext.PubkeyPackage;
                if (key == null)
                {
                    if (!Settled(contract) && !IsHeldAs(contract)) result.Unconfirmed.Add(contract);
                    return;
                }

                if (key.OtherUid != null)
                {
                    // Of an older ceremony. It goes where this node has a share of that key already, if it has one: under the vault
                    // (an operator may have bound it there), or still under the ceremony's id.
                    var groupKey = FrostKeyShareBinding.NormalizeKey(key.GroupKey);
                    bool HoldsTheKeyUnder(string uid) => FrostKeyShareBinding.NormalizeKey(FrostValidatorKeyStore.GetKeyPackage(uid, validatorAddress)?.GroupPublicKey) == groupKey;
                    var vault = key.Uid == contract ? key.OtherUid : key.Uid;
                    var filedUnder = HoldsTheKeyUnder(vault) ? vault : HoldsTheKeyUnder(contract) ? contract : key.Uid;
                    key = key with { Uid = filedUnder, OtherUid = filedUnder == contract ? vault : contract };
                }
                if (Settled(key.Uid)) return;

                // The hash a peer returns with a copy is not compared: it is the peer's word, and a hash of the plaintext only in
                // copies written by builds before this one.
                var isTheKeys = key.IsTheHashOf(plaintext.PubkeyPackage);
                var refusal = !isTheKeys && key.HashAttested ? "its public key package is not the one the key's holders attested"
                    : FrostShareCheck.Refusal(key, validatorAddress, plaintext.KeyPackage, isTheKeys ? plaintext.PubkeyPackage : null);
                if (refusal != null)
                {
                    LogUtility.Log($"[FROST Backup] Not restoring a backup for {contract}: {refusal}", "FrostKeyBackupService.RecoverKeysFromPeers");
                    return;
                }
                if (isTheKeys) { Restore(key, validatorAddress, plaintext.KeyPackage, plaintext.PubkeyPackage, result); return; }
                if (IsHeldAs(key.Uid)) return; // nothing to ask for

                // Two keys can come under one ceremony's id, and one key under several: each is asked about by itself.
                var asked = (key.Uid, key.OtherUid, FrostKeyShareBinding.NormalizeKey(key.GroupKey));
                if (!toAskFor.TryGetValue(asked, out var copies)) toAskFor[asked] = copies = (key, new HashSet<string>(StringComparer.Ordinal));
                copies.KeyPackages.Add(plaintext.KeyPackage);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to restore backup for contract {contract}: {ex.Message}",
                    "FrostKeyBackupService.RecoverKeysFromPeers");
            }
        }

        /// <summary>
        /// Saves a share that was checked against <paramref name="key"/>. The rest of the record comes from the chain, not from
        /// the copy: a signing looks the share up by its group key and gives each holder its place by their order.
        /// </summary>
        private static void Restore(FrostShareCheck.ChainKey key, string validatorAddress, string keyPackage, string pubkeyPackage, PeerRecoveryResult result)
        {
            var contract = key.Uid;
            // A share this node did not hold is marked restored: its signing records were not in the backups, and it gives
            // no share for a payment opened before now.
            var held = FrostValidatorKeyStore.GetKeyPackage(contract, validatorAddress);
            var keyStoreRecord = new FrostValidatorKeyStore
            {
                SmartContractUID = contract,
                ValidatorAddress = validatorAddress,
                KeyPackage = keyPackage,
                PubkeyPackage = pubkeyPackage,
                GroupPublicKey = key.GroupKey,
                ParticipantOrderJson = JsonConvert.SerializeObject(key.Holders),
                CreatedTimestamp = TimeUtil.GetTime(),
                RestoredFromPeersAt = held != null ? held.RestoredFromPeersAt : TimeUtil.GetTime(),
            };
            if (!FrostValidatorKeyStore.SaveKeyPackage(keyStoreRecord, isTheHoldersShare: true))
            {
                ErrorLogUtility.LogError($"[FROST Backup] Restore of {contract}: the key store did not take the checked share (its reason is above).", "FrostKeyBackupService.RecoverKeysFromPeers");
                result.Unconfirmed.Add(contract); // not restored, and the peers still have it
                return;
            }
            result.RestoredContracts.Add(contract);
            LogUtility.Log($"[FROST Backup] Restored key package for contract {contract}, GroupPubKey={key.GroupKey.Substring(0, Math.Min(16, key.GroupKey.Length))}...",
                "FrostKeyBackupService.RecoverKeysFromPeers");
        }

        /// <summary>The longest answer read to a request for a key's public key package: about 150 characters a holder, for as many as a ceremony takes.</summary>
        private const int MaxPackageAnswerBytes = 512 * 1024;
        private static readonly JsonShape PackageAnswer = new(MaxDepth: 2, MaxItems: 16, MaxContainers: 4, MaxStringBytes: MaxPackageAnswerBytes, ObjectRoot: true);
        /// <summary>How long the key's other holders have, all asked at once, to give their public key package.</summary>
        private static readonly TimeSpan PackageDeadline = TimeSpan.FromSeconds(15);

        /// <summary>
        /// The public key package that more than half of a key's other holders have, or null when no such number of them gave the
        /// same one. Every holder keeps the package it finished the key ceremony with, the same text for all. Fewer than that say
        /// nothing: a peer that alters a copy can hold a share itself, and answer here too.
        /// </summary>
        private static async Task<string?> PackageOfTheHoldersAsync(FrostShareCheck.ChainKey key, string validatorAddress, List<VBTCValidator> known)
        {
            var others = key.Holders.Where(h => h != validatorAddress).ToHashSet(StringComparer.Ordinal);
            var needed = others.Count / 2 + 1;
            var asked = known.Where(v => others.Contains(v.ValidatorAddress) && !string.IsNullOrEmpty(v.IPAddress)).GroupBy(v => v.ValidatorAddress).Select(g => g.First()).ToList();
            asked.AddRange(FrostHolderEndpoints.OfInactive(others, asked)); // one that no longer validates may still hold its share
            if (asked.Count < needed) return null;

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            string? agreed = null;
            await PeerAsk.AskAsync(asked, async (holder, ct) =>
            {
                if (await PackageOfAsync(holder, key, ct) is not { } package) return false;
                var hash = FrostDkgAttestation.KeyPackageHash(package);
                lock (counts)
                {
                    counts[hash] = counts.GetValueOrDefault(hash) + 1;
                    if (counts[hash] >= needed) agreed ??= package;
                    return agreed != null;
                }
            }, haveEnough => haveEnough, enough: 1, perPeer: PackageDeadline, grace: TimeSpan.Zero);
            lock (counts) return agreed;
        }

        /// <summary>The public key package one holder has for a key; null when it gives none that carries the key's group key.</summary>
        private static async Task<string?> PackageOfAsync(VBTCValidator holder, FrostShareCheck.ChainKey key, CancellationToken ct)
        {
            // The shares of an older ceremony: some holders have theirs under the vault, others still under the ceremony's id.
            foreach (var uid in key.OtherUid == null ? new[] { key.Uid } : new[] { key.Uid, key.OtherUid })
            {
                var url = $"http://{holder.IPAddress}:{Globals.FrostValidatorPort}/frost/key/pubkey/{Uri.EscapeDataString(uid)}";
                using var response = await _backupHttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode) continue;
                await using var body = new BoundedReadStream(await response.Content.ReadAsStreamAsync(ct), MaxPackageAnswerBytes, ct);
                using var text = new StreamReader(body, Encoding.UTF8);
                var package = (string?)BoundedJson.Parse(await text.ReadToEndAsync(), PackageAnswer)["PubkeyPackage"];
                if (FrostKeyShareBinding.NormalizeKey(FrostMPCService.GroupKeyOf(package)) == FrostKeyShareBinding.NormalizeKey(key.GroupKey)) return package;
            }
            return null;
        }

        /// <summary>
        /// Recovers as <see cref="RecoverKeysFromPeers"/> does, and asks every peer once more when any did not answer: a
        /// share only that peer holds would otherwise be left unrecovered with nothing said. The result joins both runs.
        /// </summary>
        public static async Task<PeerRecoveryResult> RecoverKeysFromPeersWithRetry(string validatorAddress, List<VBTCValidator> validators, bool onlyMissing = false)
        {
            var first = await RecoverKeysFromPeers(validatorAddress, validators, onlyMissing);
            if (first.PeersIncomplete.Count > 0)
                ErrorLogUtility.LogError($"[FROST Backup] {first.PeersIncomplete.Count} peer(s) sent answers longer than any honest one; they were read only in part: {string.Join(", ", first.PeersIncomplete)}",
                    "FrostKeyBackupService.RecoverKeysFromPeersWithRetry");
            if (first.PeersFailed == 0 && first.PeersIncomplete.Count == 0) return first;
            LogUtility.Log($"[FROST Backup] {first.PeersFailed} of {first.PeersAsked} peers did not answer; asking every peer once more",
                "FrostKeyBackupService.RecoverKeysFromPeersWithRetry");
            var second = await RecoverKeysFromPeers(validatorAddress, validators, onlyMissing);
            second.RestoredContracts.UnionWith(first.RestoredContracts);
            second.Unconfirmed.UnionWith(first.Unconfirmed); // a peer that returned such a copy may leave it out the second time
            second.Unconfirmed.ExceptWith(second.RestoredContracts);
            foreach (var (peer, count) in first.FromPeer) second.FromPeer.TryAdd(peer, count);
            return second;
        }

        /// <summary>Stands in for a peer's /frost/backup/recover answer in tests: the backups it returns, or null for no answer.</summary>
        internal static Func<VBTCValidator, Task<List<BackupRecoveryItem>?>>? FetchFromPeerForTests;

        /// <summary>The backups a peer holds for the requester, an empty list when it holds none, null when it did not answer.</summary>
        /// <summary>Peers asked at once during a recovery.</summary>
        public const int PeersAskedAtOnce = 4;
        /// <summary>
        /// Items read from one peer's answer, counted whether kept or not: at least this many, and as many as an honest
        /// answer can hold (<see cref="HonestAnswerItems"/>), so a validator with shares in many vaults is never cut short.
        /// </summary>
        public const int MinItemsPerAnswer = 20_000;
        /// <summary>Bytes read from one peer's answer: at least this, and an honest answer's most at the longest rows.</summary>
        public const long MinAnswerBytes = 32L * 1024 * 1024;
        private const long MaxItemBytes = FrostPeerKeyBackup.MaxBlobChars + 4 * 1024;
        /// <summary>
        /// Bytes the stream may give while one item is read: an honest item is under <see cref="MaxItemBytes"/>, but the
        /// JSON reader reads ahead to fill a buffer it doubles for the longest token, up to about 500 KB for an honest
        /// blob of the longest length. This window is several times that, and is what one item can make the node hold.
        /// </summary>
        internal const long ItemWindowBytes = 4L * 1024 * 1024;

        /// <summary>
        /// The most items an honest answer holds: a peer keeps one backup a contract for an owner, so one for each contract on
        /// chain and each key of a watched vault, and the unbound ones.
        /// </summary>
        internal static int HonestAnswerItems()
        {
            long contracts = 0, keys = 0;
            try { contracts = VerifiedXCore.Models.SmartContractStateTrei.GetSCST()?.Count() ?? 0; } catch { }
            try { keys = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts).Count(); } catch { }
            return (int)Math.Min(int.MaxValue, contracts + keys + MaxUnboundItemsPerAnswer + 64);
        }

        public static int MaxItemsPerAnswer => Math.Max(MinItemsPerAnswer, HonestAnswerItems());
        public static long MaxAnswerBytes => Math.Max(MinAnswerBytes, (long)MaxItemsPerAnswer * MaxItemBytes);

        /// <summary>One peer's answer as read: the items kept, and whether the whole answer was read.</summary>
        public sealed record RecoveryAnswer(List<BackupRecoveryItem> Items, bool Complete);
        /// <summary>How long one peer has to answer in full: the request, and every read of its body.</summary>
        public static readonly TimeSpan AnswerDeadline = TimeSpan.FromSeconds(60);
        /// <summary>
        /// Items one answer may carry under ids that name no contract on chain (a ceremony's id before its vault exists):
        /// as many as a peer keeps for one owner, the recent ones and those it keeps for each ceremony leader. Read up to
        /// the recent ones only, an answer could leave out a backup the peer held and still be taken as complete.
        /// </summary>
        public const int MaxUnboundItemsPerAnswer = VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace
            + VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxReservedLeaders * VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxReservedBackupsPerLeader;

        /// <summary>
        /// A recovery request signed now for one peer, which it names (<see cref="BuildRecoverySignMessage"/>); null when
        /// this node cannot sign. Each request carries a nonce of its own under the signature, so a peer answers it once
        /// and two requests made in the same second are different requests. A peer on a build before this one verifies
        /// the old message, and refuses it.
        /// </summary>
        private static string? SignedRecoveryRequest(string validatorAddress, string peerAddress)
        {
            var timestamp = TimeUtil.GetTime();
            var nonce = NewRecoveryNonce();
            var signature = VerifiedXCore.Services.SignatureService.AddressSignature(validatorAddress, BuildRecoverySignMessage(validatorAddress, peerAddress, timestamp, nonce));
            if (signature == "ERROR")
            {
                ErrorLogUtility.LogError("Failed to sign recovery request", "FrostKeyBackupService.RecoverKeysFromPeers");
                return null;
            }
            return JsonConvert.SerializeObject(new { RequesterAddress = validatorAddress, PeerAddress = peerAddress, Timestamp = timestamp, Nonce = nonce, Signature = signature });
        }

        /// <summary>
        /// One peer's answer, read item by item as it arrives, within <see cref="MaxAnswerBytes"/> and
        /// <see cref="MaxItemsPerAnswer"/> items (every item counted, kept or not), each with fields no longer than an
        /// owner's node writes. A peer keeps one backup a contract for an owner, so the first item for a contract is kept
        /// and any later one for it is not; items under ids that name no contract on chain are kept up to
        /// <see cref="MaxUnboundItemsPerAnswer"/>. What is kept is therefore one item a contract, whatever the peer sends.
        /// </summary>
        /// <remarks>
        /// An id is plain ASCII and is counted once in any letter case: the look-up that tells whether an id names a
        /// contract goes through the database's collation, which takes every spelling of an id for the id. With
        /// <paramref name="taken"/>, each kept item is handed on as it is read and only its id stays in the answer.
        /// </remarks>
        internal static async Task<RecoveryAnswer?> ReadRecoveryAnswerAsync(Stream body, CancellationToken deadline = default, Func<string, bool>? namesAContract = null,
            int? maxItems = null, long? maxBytes = null, Action<BackupRecoveryItem>? taken = null)
        {
            var itemLimit = maxItems ?? MaxItemsPerAnswer;
            namesAContract ??= uid => !string.IsNullOrEmpty(VerifiedXCore.Bitcoin.FROST.FrostDkgGuard.ResolveOnChainGroupPublicKey(uid));
            var items = new List<BackupRecoveryItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unbound = 0;
            var skippedUnbound = false;
            var read = 0;
            using var limited = new BoundedReadStream(body, maxBytes ?? MaxAnswerBytes, deadline);
            using var text = new StreamReader(limited, Encoding.UTF8);
            using var json = new JsonTextReader(text) { MaxDepth = 8 };
            var serializer = JsonSerializer.CreateDefault();
            bool? success = null;
            // Every token is read within the window, at any level: a long string anywhere in the answer, under a name read
            // or skipped, ends the answer before it is held.
            async Task<bool> Next()
            {
                limited.BeginItem(ItemWindowBytes);
                try { return await json.ReadAsync(deadline); }
                finally { limited.EndItem(); }
            }
            async Task<bool?> NextBoolean()
            {
                limited.BeginItem(ItemWindowBytes);
                try { return await json.ReadAsBooleanAsync(deadline); }
                finally { limited.EndItem(); }
            }
            try
            {
                while (await Next())
                {
                    if (json.TokenType != JsonToken.PropertyName || json.Depth != 1) continue;
                    var name = (string?)json.Value;
                    if (string.Equals(name, "Success", StringComparison.OrdinalIgnoreCase)) { success = await NextBoolean(); continue; }
                    if (!string.Equals(name, "Backups", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!await Next() || json.TokenType != JsonToken.StartArray) continue;
                    while (await Next() && json.TokenType != JsonToken.EndArray)
                    {
                        if (++read > itemLimit) return new RecoveryAnswer(items, Complete: false);
                        // Each item is read token by token, with the deadline, and within a window no honest item comes
                        // near: one longer than that ends the answer before it is held, whatever field it is in.
                        limited.BeginItem(ItemWindowBytes);
                        var token = await JToken.ReadFromAsync(json, deadline);
                        limited.EndItem();
                        BackupRecoveryItem? item;
                        try { item = token is JObject obj ? obj.ToObject<BackupRecoveryItem>(serializer) : null; }
                        catch (JsonException) { continue; }
                        if (item == null || string.IsNullOrEmpty(item.SmartContractUID)) continue;
                        if (item.SmartContractUID.Length > VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxIdChars
                            || item.EncryptedBlob.Length > VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxBlobChars + RandomNonceBlobPrefix.Length + 64
                            || (item.PlaintextHash?.Length ?? 0) > VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.PlaintextHashChars) continue;
                        if (!IsPlainId(item.SmartContractUID)) continue;
                        if (!seen.Add(item.SmartContractUID)) continue; // one a contract from one peer
                        if (!namesAContract(item.SmartContractUID) && ++unbound > MaxUnboundItemsPerAnswer) { skippedUnbound = true; continue; }
                        if (taken == null) { items.Add(item); continue; }
                        items.Add(new BackupRecoveryItem { SmartContractUID = item.SmartContractUID, Version = item.Version });
                        taken(item);
                    }
                }
            }
            catch (BoundedReadStream.LimitReached) { return new RecoveryAnswer(items, Complete: false); } // longer than any honest one: what came first is kept
            // More under ids that name no contract than a peer keeps: those past the count were left out, so the answer is not whole.
            return success == false ? null : new RecoveryAnswer(items, Complete: !skippedUnbound);
        }

        /// <summary>Whether an id is written in printable ASCII with no space, as every contract's and ceremony's id is.</summary>
        internal static bool IsPlainId(string id)
        {
            foreach (var c in id)
                if (c < 0x21 || c > 0x7E) return false;
            return true;
        }

        /// <summary>A stream that ends with <see cref="LimitReached"/> once more than its limit has been read.</summary>
        private sealed class BoundedReadStream : Stream
        {
            public sealed class LimitReached : IOException { public LimitReached() : base("The answer is longer than any honest one.") { } }
            private readonly Stream _inner;
            private readonly long _limit;
            private readonly CancellationToken _deadline;
            private long _read;
            private long _itemEnd = long.MaxValue;
            /// <param name="deadline">Applies to every read: the reader above passes no token of its own down to the stream.</param>
            public BoundedReadStream(Stream inner, long limit, CancellationToken deadline) { _inner = inner; _limit = limit; _deadline = deadline; }
            /// <summary>From here at most <paramref name="window"/> more bytes are read until <see cref="EndItem"/>.</summary>
            public void BeginItem(long window) => _itemEnd = _read + window;
            public void EndItem() => _itemEnd = long.MaxValue;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _read; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count)
            {
                _deadline.ThrowIfCancellationRequested(); // a read under way is ended by the caller closing the body at the deadline
                return Count(_inner.Read(buffer, offset, count));
            }
            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _deadline);
                return Count(await _inner.ReadAsync(buffer, offset, count, both.Token));
            }
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _deadline);
                return Count(await _inner.ReadAsync(buffer, both.Token));
            }
            private int Count(int n)
            {
                _read += n;
                if (_read > _limit || _read > _itemEnd) throw new LimitReached();
                return n;
            }
        }

        private static async Task<RecoveryAnswer?> FetchBackupsFromPeer(VBTCValidator validator, string requestPayload, Action<BackupRecoveryItem> taken)
        {
            if (FetchFromPeerForTests != null)
            {
                if (await FetchFromPeerForTests(validator) is not { } given) return null;
                foreach (var backup in given) taken(backup);
                return new RecoveryAnswer(given, Complete: true);
            }
            try
            {
                var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/backup/recover";
                // One deadline for the request and every read of its body: a peer that sends its headers and then holds
                // the body open is given up on at the deadline.
                using var deadline = new CancellationTokenSource(AnswerDeadline);
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(requestPayload, Encoding.UTF8, "application/json") };
                using var response = await _backupHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (!response.IsSuccessStatusCode) return null;
                await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
                // Whatever read is under way at the deadline, closing the body ends it.
                using var closeAtDeadline = deadline.Token.Register(() => { try { response.Dispose(); } catch { } });
                return await ReadRecoveryAnswerAsync(body, deadline.Token, taken: taken);
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[FROST Backup] Recovery request to {validator.ValidatorAddress} failed: {ex.Message}",
                    "FrostKeyBackupService.RecoverKeysFromPeers");
                return null;
            }
        }

        /// <summary>What a recovery from peers did: the contracts restored, and how many peers answered.</summary>
        public sealed class PeerRecoveryResult
        {
            public HashSet<string> RestoredContracts { get; } = new(StringComparer.Ordinal);
            public int Restored => RestoredContracts.Count;
            /// <summary>
            /// Ids whose copies could not be checked now, and are not restored: the chain does not record their key (yet), or it
            /// has no hash of the key's public package and too few of the key's other holders answered. And those whose checked share
            /// the key store did not take.
            /// </summary>
            public HashSet<string> Unconfirmed { get; } = new(StringComparer.Ordinal);
            public int PeersAsked { get; set; }
            public int PeersFailed { get; set; }
            /// <summary>
            /// Peers whose answer was longer than any honest one and was read only in part: what they hold past that may be
            /// missing. The recovery reports it and asks again.
            /// </summary>
            public HashSet<string> PeersIncomplete { get; } = new(StringComparer.Ordinal);
            /// <summary>Backups each answering peer returned.</summary>
            public Dictionary<string, int> FromPeer { get; } = new(StringComparer.Ordinal);
        }

        #endregion

        #region Background Services

        /// <summary>
        /// Periodic re-broadcast loop. Runs every 6 hours to ensure new validators
        /// that joined after original DKG also hold copies of peer backups.
        /// Each backup is sent in full (see <see cref="SmartBroadcastBackupToValidators"/>).
        /// </summary>
        public static async Task PeriodicRebroadcastLoop()
        {
            // Initial delay to let the validator fully start up
            await Task.Delay(TimeSpan.FromMinutes(10));

            while (true)
            {
                try
                {
                    await RebroadcastOnceAsync(delayBetweenContracts: TimeSpan.FromSeconds(1)); // 1s between contracts to avoid flooding
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Periodic re-broadcast error: {ex.Message}",
                        "FrostKeyBackupService.PeriodicRebroadcastLoop");
                }

                await Task.Delay(TimeSpan.FromHours(6));
            }
        }

        /// <summary>
        /// The ids whose shares a re-broadcast sends: those whose vault is on chain, and those of ceremonies made within
        /// <see cref="AwaitVaultSeconds"/>, whose vault may yet be minted. A ceremony's vault is minted soon after it or
        /// never: the records of older ones that never were stay on disk, but are not opened or sent every six hours, so
        /// ceremonies that are led and abandoned no longer add to every re-broadcast. Read without opening any share.
        /// </summary>
        internal static List<string> RebroadcastIds(long nowSeconds) =>
            FrostValidatorKeyStore.RecordsAfter(0)
                .Where(r => nowSeconds - r.CreatedTimestamp <= AwaitVaultSeconds || !NotOnChainYet(r.Uid))
                .Select(r => r.Uid).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>One re-broadcast (<see cref="PeriodicRebroadcastLoop"/>): each share of <see cref="RebroadcastIds"/> to its peers. Returns the shares sent.</summary>
        internal static async Task<int> RebroadcastOnceAsync(long? nowSeconds = null, TimeSpan? delayBetweenContracts = null)
        {
            var me = VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.Current; // a holder that has stopped validating keeps its backups current
            if (!Globals.IsFrostValidator || string.IsNullOrEmpty(me)) return 0;
            var ids = RebroadcastIds(nowSeconds ?? TimeUtil.GetTime());
            if (ids.Count == 0) return 0;
            var validators = VerifiedXCore.Bitcoin.FROST.UnlistedSeats.WithListed();
            if (validators == null || validators.Count <= 1) return 0;
            LogUtility.Log($"[FROST Backup] Periodic re-broadcast: key packages of {ids.Count} contracts to {validators.Count} peers",
                "FrostKeyBackupService.PeriodicRebroadcastLoop");

            var sent = 0;
            foreach (var uid in ids)
            {
                foreach (var keyStore in FrostValidatorKeyStore.KeyPackagesFiledUnder(uid))
                {
                    var (success, skip, fail) = await SmartBroadcastBackupToValidators(
                        me, keyStore.SmartContractUID, keyStore, validators);
                    sent++;

                    if (success > 0 || fail > 0)
                    {
                        LogUtility.Log($"[FROST Backup] Re-broadcast for {keyStore.SmartContractUID}: {success} new, {skip} already had, {fail} failed",
                            "FrostKeyBackupService.PeriodicRebroadcastLoop");
                    }
                }
                if (delayBetweenContracts is { } delay) await Task.Delay(delay);
            }
            return sent;
        }

        /// <summary>How often a key's backup is checked for a vault that has come on chain (<see cref="SendBackupsOfVaultsNowOnChainAsync"/>).</summary>
        internal const int OnChainCheckSeconds = 120;

        /// <summary>
        /// How long a share whose vault is on chain is tried for before it is left to the six-hourly re-broadcast
        /// (<see cref="PeriodicRebroadcastLoop"/>), which sends it by then.
        /// </summary>
        internal const int OnChainResendGiveUpSeconds = 6 * 3600;

        /// <summary>
        /// How long after a share was made its id is looked up for a vault come on chain. A ceremony's vault is minted
        /// soon after it or never; past this the share is left to the six-hourly re-broadcast, so the shares followed are
        /// those of the last day's ceremonies, however many records of earlier ones are held.
        /// </summary>
        internal const int AwaitVaultSeconds = 24 * 3600;

        /// <summary>
        /// This node's shares followed for their send once their vault is on chain. <c>OwedSince</c> is 0 while no
        /// contract is on chain under the id, then the time it was first found on chain and still owed; a share is
        /// followed no longer once a peer stored it (or it was left to the re-broadcast). <c>LookAt</c> is when an id not
        /// on chain is next looked up: every look in its first hour, then at intervals that grow with its age.
        /// </summary>
        private static readonly ConcurrentDictionary<string, (long OwedSince, long Created, long LookAt)> _awaitingVault = new(StringComparer.Ordinal);
        private static long _lastOnChainLook;
        /// <summary>The newest key record a look has read: the next reads only those added after it.</summary>
        private static long _lastKeyRecordSeen;

        /// <summary>How many shares are followed now.</summary>
        internal static int AwaitingVaultCount => _awaitingVault.Count;

        /// <summary>
        /// One look over this node's shares. Only the records added since the look before are read (the first look reads
        /// all of them once). A share whose id names no contract on chain is followed; one followed that
        /// has since come on chain, or one saved since the last look whose vault is already on chain (saved and minted
        /// between two looks), has its backup sent now, to its vault's snapshot, rather than at the next six-hourly
        /// re-broadcast. A peer holds a backup sent before the mint as unbound, where junk ceremonies of the same owner can
        /// push it out (FrostPeerKeyBackup.TrimUnbound); one sent after the mint it holds as the vault's, outside those limits.
        /// A share stays owed until a peer stores it (none reachable, or every one refusing, is tried again at the next
        /// look), for at most <see cref="OnChainResendGiveUpSeconds"/>. Returns how many were sent.
        /// </summary>
        internal static async Task<int> SendBackupsOfVaultsNowOnChainAsync(long? nowSeconds = null)
        {
            if (!Globals.IsFrostValidator || string.IsNullOrEmpty(Globals.ValidatorAddress)) return 0;
            var now = nowSeconds ?? TimeUtil.GetTime();
            var since = _lastOnChainLook == 0 ? now : _lastOnChainLook;
            _lastOnChainLook = now;
            foreach (var (id, uid, created) in FrostValidatorKeyStore.RecordsAfter(_lastKeyRecordSeen))
            {
                _lastKeyRecordSeen = Math.Max(_lastKeyRecordSeen, id);
                if (created < since && now - created > AwaitVaultSeconds) continue; // an old ceremony's: not followed, on chain or not
                if (_awaitingVault.ContainsKey(uid)) continue;
                if (NotOnChainYet(uid)) _awaitingVault[uid] = (0, created, now);
                else if (created >= since) _awaitingVault[uid] = (now, created, now); // made and minted since the last look
            }
            var cameOnChain = new List<string>();
            foreach (var (uid, followed) in _awaitingVault.ToList())
            {
                var owedSince = followed.OwedSince;
                if (owedSince == 0)
                {
                    if (followed.LookAt > now) continue;
                    var age = now - followed.Created;
                    if (NotOnChainYet(uid))
                    {
                        if (age > AwaitVaultSeconds) _awaitingVault.TryRemove(uid, out _);
                        else _awaitingVault[uid] = (0, followed.Created, age <= 3600 ? now : now + age / 30);
                        continue;
                    }
                    _awaitingVault[uid] = (owedSince = now, followed.Created, now);
                }
                if (now - owedSince > OnChainResendGiveUpSeconds) { _awaitingVault.TryRemove(uid, out _); continue; }
                cameOnChain.Add(uid);
            }
            if (cameOnChain.Count == 0) return 0;

            var validators = VerifiedXCore.Bitcoin.FROST.UnlistedSeats.WithListed();
            if (validators == null || validators.Count <= 1) return 0;
            var sent = 0;
            foreach (var uid in cameOnChain)
            {
                var keyStore = FrostValidatorKeyStore.GetKeyPackage(uid, Globals.ValidatorAddress);
                if (keyStore == null) { _awaitingVault.TryRemove(uid, out _); continue; }
                var (success, _, fail) = await SmartBroadcastBackupToValidators(Globals.ValidatorAddress, uid, keyStore, validators);
                if (success == 0) continue;
                _awaitingVault.TryRemove(uid, out _);
                sent++;
                LogUtility.Log($"[FROST Backup] {uid} is now on chain: its backup was sent to {success} peer(s), {fail} failed.",
                    "FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync");
            }
            return sent;
        }

        /// <summary>Sends a key's backup again as soon as its vault is on chain (<see cref="SendBackupsOfVaultsNowOnChainAsync"/>).</summary>
        public static async Task SendBackupsOnceVaultsAreOnChainLoop()
        {
            while (true)
            {
                try { await SendBackupsOfVaultsNowOnChainAsync(); }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"On-chain backup send error: {ex.Message}", "FrostKeyBackupService.SendBackupsOnceVaultsAreOnChainLoop");
                }
                await Task.Delay(TimeSpan.FromSeconds(OnChainCheckSeconds));
            }
        }

        internal static void ResetAwaitingVaultForTests() { _awaitingVault.Clear(); _lastOnChainLook = 0; _lastKeyRecordSeen = 0; }

        /// <summary>
        /// How long after a ceremony made its share, and after the time its vault's UID names, the share is kept when nothing on chain
        /// records its key. Longer than the chain takes a vault after that time (<see cref="VerifiedXCore.Services.LedgerIntegrityRules.VaultUidFreshSeconds"/>).
        /// </summary>
        internal const int AbandonedShareDays = 30;

        /// <summary>
        /// Deletes this node's shares of ceremonies made over <see cref="AbandonedShareDays"/> days before
        /// <paramref name="nowSeconds"/> whose key the chain does not know: no contract or vault key under the share's id,
        /// and its group key (in any spelling) is no recorded vault key's, current or retired, no vault contract's on chain,
        /// no kept vault contract row's, and named in the text of no contract on chain (<see cref="VerifiedXCore.Bitcoin.FROST.KeysNamedOnChain"/>):
        /// a vault whose code cannot be run now says its key there only. When in doubt the share is kept: a deleted share cannot be had back.
        /// A ceremony's vault is minted soon after it or never, so these are the shares of ceremonies led and abandoned; a share of any key
        /// the chain records is never deleted. Nor is one of a key the chain may yet record: a re-key's ceremony, whose id begins as the chain
        /// fixed it for the successor of a vault's key (<see cref="VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.SuccessorHexes"/>), or a key
        /// recorded in a block a rewind removed (<see cref="VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.HeldKeys"/>). Only on a node synced with the chain, whose vault keys can be read. The contracts' text is
        /// read only when there is a share to delete, a step at a time with a rest after each, for <see cref="MostTextMs"/> at most: the next
        /// run goes on from there (<see cref="_textPass"/>). While the vaults' keys are still being read
        /// (contracts made since they were last asked for) it asks again every <paramref name="askAgainMs"/>. Returns how many ids' shares were deleted.
        /// </summary>
        internal static async Task<int> DeleteAbandonedKeyPackagesAsync(long nowSeconds, int askAgainMs = 5_000)
        {
            int? Step()
            {
                if (_textPass is not { } pass)
                {
                    var abandoned = AbandonedShares(nowSeconds, out var vaults);
                    if (abandoned.Count == 0) return 0;
                    _textPass = pass = (new(abandoned.SelectMany(share => share.GroupKeys)), vaults!);
                }
                var named = pass.Named;
                if (!named.Step()) return null;
                var stillAbandoned = AbandonedShares(nowSeconds, out _); // asked again: a vault or a key can have come since
                if (!named.Step()) return null; // and the text of those that came is read before anything is deleted
                _textPass = null;
                pass.Vaults.SameState(); // after the last list: throws when the state was taken back or emptied since it began, so not every contract was read
                var deleted = 0;
                foreach (var share in stillAbandoned)
                {
                    if (DbBackgroundWork.CloseRequested) break;
                    if (!share.GroupKeys.All(named.NamedByNone)) continue;
                    FrostValidatorKeyStore.DeleteKeyPackages(share.Uid);
                    deleted++;
                }
                return deleted;
            }

            long? textUntil = null;
            for (var waits = 0; ;)
            {
                try
                {
                    int? deleted = null;
                    if (!DbBackgroundWork.Run(() => deleted = Step())) return 0;
                    if (deleted != null) return deleted.Value;
                    var now = VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.ClockMs();
                    if (now >= (textUntil ??= now + MostTextMs)) return 0;
                    await Task.Delay(VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.RestFactor * VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.StepMs);
                }
                catch (VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.NotReadYetException) when (waits++ < MostWaitsForVaultKeys) { await Task.Delay(askAgainMs); }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"[FROST Backup] The contracts on chain and their vault keys could not all be read; no share is deleted: {ex.Message}", "FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync");
                    return 0;
                }
            }
        }

        /// <summary>How often <see cref="DeleteAbandonedKeyPackagesAsync"/> asks again while the vaults' keys are still being read: for an hour.</summary>
        private const int MostWaitsForVaultKeys = 720;

        /// <summary>
        /// How long one run of <see cref="DeleteAbandonedKeyPackagesAsync"/> goes on with the contracts' text, its rests included: the clean-up
        /// of the peers' backups comes after it.
        /// </summary>
        internal const int MostTextMs = 3_600_000;

        /// <summary>
        /// How far <see cref="DeleteAbandonedKeyPackagesAsync"/> is with the contracts' text, for the shares there were to delete as it began, and
        /// the vaults read then; null once it has read all of it. A share that became one to delete since is looked for from the next beginning on.
        /// </summary>
        private static (VerifiedXCore.Bitcoin.FROST.KeysNamedOnChain Named, VerifiedXCore.Bitcoin.FROST.VaultKeys Vaults)? _textPass;

        /// <summary>
        /// The ids whose shares are old enough and are of no key the chain is known to have a vault by, with their group keys: those
        /// <see cref="DeleteAbandonedKeyPackagesAsync"/> deletes unless a contract names one. <paramref name="vaults"/>: the vaults read for it, if any had to be.
        /// Throws when the vault keys cannot be read.
        /// </summary>
        private static List<(string Uid, List<string> GroupKeys)> AbandonedShares(long nowSeconds, out VerifiedXCore.Bitcoin.FROST.VaultKeys? vaults)
        {
            vaults = null;
            var abandoned = new List<(string Uid, List<string> GroupKeys)>();
            var attest = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db;
            if (!Globals.IsChainSynced || Globals.IsResyncing || attest == null) return abandoned;
            // Days of the chain as this node has it: a vault made after its last block is not known here, however long ago that was.
            var before = Math.Min(nowSeconds, Globals.LastBlock?.Timestamp ?? 0) - AbandonedShareDays * 24L * 3600;
            // Nor one whose vault's UID is dated later than that, whenever its ceremony ran: the chain takes a vault by that time, read as
            // it is here. (A re-key's UID has six digits after its time, which makes it a number no block's time comes near.)
            const long noBlocksTime = 10_000_000_000; // the year 2286
            bool DatedLater(string uid) => VerifiedXCore.Services.LedgerIntegrityRules.VaultUidMadeAt(uid) is { } made && made >= before && made < noBlocksTime;
            var candidates = FrostValidatorKeyStore.FiledBefore(before)
                .Where(r => !string.IsNullOrEmpty(r.Uid) && !DatedLater(r.Uid)).ToList();
            if (candidates.Count == 0) return abandoned;
            // Every group key the chain knows a vault by: the recorded vault keys (current or retired), every vault contract
            // on chain, and the vault contract rows kept before keys were recorded. A key in any of them is kept, also one
            // several contracts carry (left for an operator to bind). Any of them that cannot be read: nothing is deleted.
            var recordedKeys = new HashSet<string>(StringComparer.Ordinal);
            var successors = new HashSet<string>(StringComparer.Ordinal); // how the id of a re-key's ceremony begins, for each recorded key and each held one
            var generations = new Dictionary<string, int>(StringComparer.Ordinal); // the highest recorded of each vault
            vaults = VerifiedXCore.Bitcoin.FROST.FrostKeyShareBinding.OnChainVaultKeys();
            recordedKeys.UnionWith(vaults.All()); // the keys themselves: a state wiped meanwhile for a restore takes none out
            foreach (var key in attest.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts).FindAll())
            {
                recordedKeys.Add(VerifiedXCore.Bitcoin.FROST.FrostKeyShareBinding.NormalizeKey(VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.GroupKey(key)));
                successors.UnionWith(VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.SuccessorHexes(key));
                generations[key.SmartContractUID] = Math.Max(key.Generation, generations.GetValueOrDefault(key.SmartContractUID));
            }
            foreach (var contract in DbContext.DB_vBTC.GetCollection<VBTCContractV2>(DbContext.RSRV_VBTC_V2_CONTRACTS).FindAll())
                recordedKeys.Add(VerifiedXCore.Bitcoin.FROST.FrostKeyShareBinding.NormalizeKey(VBTCContractV2.RecordedText(contract.FrostGroupPublicKey)));
            // Read after the recorded keys and before each id is looked up on chain: a rewind holds its re-keys before it takes
            // their keys off the chain, and one is let go only once its key is recorded, so a key that moves meanwhile is in one.
            var heldIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ofVault in VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.HeldKeys().GroupBy(k => k.Vault, StringComparer.Ordinal))
            {
                heldIds.UnionWith(ofVault.Select(k => k.Uid));
                recordedKeys.UnionWith(ofVault.Select(k => VerifiedXCore.Bitcoin.FROST.FrostKeyShareBinding.NormalizeKey(k.GroupKey)));
                successors.UnionWith(VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.SuccessorHexes(ofVault.Key, generations.GetValueOrDefault(ofVault.Key), ofVault.Count()));
            }
            recordedKeys.Remove("");
            bool Recorded(string groupKey) => recordedKeys.Contains(VerifiedXCore.Bitcoin.FROST.FrostKeyShareBinding.NormalizeKey(groupKey));
            foreach (var records in candidates.GroupBy(r => r.Uid, StringComparer.Ordinal))
            {
                if (DbBackgroundWork.CloseRequested) break;
                var uid = records.Key;
                if (heldIds.Contains(uid) || (VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.IsRekeyUidForm(uid) && successors.Contains(uid[..32]))) continue;
                // Every record under the id old enough, each with a group key no recorded vault key has.
                if (records.Any(r => string.IsNullOrWhiteSpace(r.GroupKey) || Recorded(r.GroupKey))) continue;
                if (FrostValidatorKeyStore.FiledUnder(uid).Count() != records.Count()) continue;
                if (!NotOnChainYet(uid) || VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(uid) != null) continue;
                abandoned.Add((uid, records.Select(r => r.GroupKey).ToList()));
            }
            return abandoned;
        }

        /// <summary>
        /// Periodic cleanup loop. Runs every 24 hours (<see cref="UntilNextCleanUp"/>) to remove backups for validators
        /// no longer in the active set, preventing unbounded storage growth.
        /// </summary>
        public static async Task StaleBackupCleanupLoop()
        {
            // Initial delay
            await Task.Delay(TimeSpan.FromMinutes(30));

            while (true)
            {
                try
                {
                    if (Globals.IsFrostValidator)
                    {
                        var deleted = await DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime());
                        if (deleted > 0)
                            LogUtility.Log($"[FROST Backup] Deleted the shares of {deleted} ceremonies never recorded on chain (made over {AbandonedShareDays} days ago)",
                                "FrostKeyBackupService.StaleBackupCleanupLoop");
                        var validators = VerifiedXCore.Bitcoin.FROST.UnlistedSeats.WithListed();
                        if (validators != null && validators.Count > 0)
                        {
                            // A holder of a recorded key that still holds coins keeps its backups after it stops validating.
                            var activeAddresses = validators.Select(v => v.ValidatorAddress)
                                .Union(VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.LiveHolders(), StringComparer.Ordinal).ToList();
                            FrostPeerKeyBackup.DeleteBackupsOutsideSnapshot();
                            var removedCount = FrostPeerKeyBackup.DeleteStaleBackups(activeAddresses);
                            if (removedCount > 0)
                            {
                                LogUtility.Log($"[FROST Backup] Stale cleanup removed {removedCount} backups for inactive validators",
                                    "FrostKeyBackupService.StaleBackupCleanupLoop");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Stale backup cleanup error: {ex.Message}",
                        "FrostKeyBackupService.StaleBackupCleanupLoop");
                }

                await Task.Delay(UntilNextCleanUp);
            }
        }

        /// <summary>
        /// How long <see cref="StaleBackupCleanupLoop"/> waits after a run: a day, and ten minutes while the contracts' text is not read to the end,
        /// so that contracts made meanwhile do not keep the end away.
        /// </summary>
        internal static TimeSpan UntilNextCleanUp => _textPass == null ? TimeSpan.FromHours(24) : TimeSpan.FromMinutes(10);

        #endregion

        #region DTOs

        /// <summary>
        /// Deserialized plaintext from a decrypted backup blob
        /// </summary>
        public class FrostKeyBackupPlaintext
        {
            public string KeyPackage { get; set; } = string.Empty;
            public string PubkeyPackage { get; set; } = string.Empty;
            public string GroupPublicKey { get; set; } = string.Empty;
            public string ParticipantOrderJson { get; set; } = string.Empty;
        }

        /// <summary>
        /// Individual backup item in recovery response
        /// </summary>
        public class BackupRecoveryItem
        {
            public string SmartContractUID { get; set; } = string.Empty;
            public string EncryptedBlob { get; set; } = string.Empty;
            public string PlaintextHash { get; set; } = string.Empty;
            public int Version { get; set; } = 1;
        }

        /// <summary>
        /// Response from /frost/backup/recover endpoint
        /// </summary>
        public class BackupRecoveryResponse
        {
            public bool Success { get; set; }
            public List<BackupRecoveryItem> Backups { get; set; } = new List<BackupRecoveryItem>();
        }

        #endregion
    }
}
