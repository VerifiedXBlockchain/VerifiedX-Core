using System.Numerics;
using System.Text;
using Nethereum.Signer;
using Nethereum.Util;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Derives a deterministic Base (Ethereum) address from the validator's existing secp256k1 private key
    /// and produces Ethereum personal_sign / ecrecover-compatible signatures for bridge attestations.
    /// </summary>
    public static class ValidatorEthKeyService
    {
        /// <summary>Derive Base address from raw 32-byte secp256k1 private key.</summary>
        public static string DeriveBaseAddress(byte[] privateKeyBytes)
        {
            var key = new EthECKey(privateKeyBytes, true);
            return key.GetPublicAddress();
        }

        /// <summary>Derive Base address from the validator VFX account stored on this node.</summary>
        public static string DeriveBaseAddressFromAccount(string validatorAddress)
        {
            var account = AccountData.GetSingleAccount(validatorAddress);
            if (account == null)
                return string.Empty;

            // The Base address depends only on the public key, which the account stores in the clear, so it is derived
            // from that - the same address, EIP-55 cased like EthECKey.GetPublicAddress(). Through the private key it failed
            // whenever the wallet was encrypted and locked: GetKey then returns the encrypted record, which is not hex
            // (tester: "Transfer to Base" preflight FormatException on a locked wallet).
            var fromPublicKey = DeriveBaseAddressFromVfxPublicKey(account.PublicKey);
            if (!string.IsNullOrEmpty(fromPublicKey))
                return Nethereum.Util.AddressUtil.Current.ConvertToChecksumAddress(fromPublicKey);

            var bytes = KeyParsing.SigningKeyBytesFromStored(account.GetKey);
            if (bytes == null)
                return string.Empty;
            return DeriveBaseAddress(bytes);
        }

        /// <summary>Derive Base address from uncompressed VFX public key hex (with optional 0x04 prefix).</summary>
        public static string DeriveBaseAddressFromVfxPublicKey(string publicKeyHex)
        {
            try
            {
                var hex = (publicKeyHex ?? "").Trim();
                if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    hex = hex[2..];
                if (!hex.StartsWith("04", StringComparison.OrdinalIgnoreCase))
                    hex = "04" + hex;
                var pubBytes = HexByteUtility.HexToByte(hex);
                if (pubBytes.Length != 65)
                    return string.Empty;
                var body = pubBytes.AsSpan(1, 64).ToArray();
                var hash = Sha3Keccack.Current.CalculateHash(body);
                var addrBytes = hash.AsSpan(12, 20).ToArray();
                return "0x" + BitConverter.ToString(addrBytes).Replace("-", "", StringComparison.Ordinal);
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>Sign a 32-byte keccak digest with Ethereum EIP-191 personal prefix for a 32-byte payload.</summary>
        public static byte[] EthSign(byte[] messageHash32, byte[] privateKeyBytes)
        {
            if (messageHash32 == null || messageHash32.Length != 32)
                throw new ArgumentException("messageHash32 must be 32 bytes", nameof(messageHash32));
            var signingHash = ToEthereumSignedMessageHash32(messageHash32);
            var ethKey = new EthECKey(privateKeyBytes, true);
            var sig = ethKey.SignAndCalculateV(signingHash);
            return SignatureTo65(sig);
        }

        public static string EthSignMessageHex(byte[] messageHash32, byte[] privateKeyBytes)
        {
            var sig = EthSign(messageHash32, privateKeyBytes);
            return "0x" + BitConverter.ToString(sig).Replace("-", "", StringComparison.Ordinal);
        }

        /// <summary>Sign a 32-byte EIP-712 digest as is (no personal-message prefix): 0x + r || s || v.</summary>
        public static string SignDigestHex(byte[] digest32, byte[] privateKeyBytes)
        {
            if (digest32 == null || digest32.Length != 32)
                throw new ArgumentException("digest32 must be 32 bytes", nameof(digest32));
            var sig = SignatureTo65(new EthECKey(privateKeyBytes, true).SignAndCalculateV(digest32));
            return "0x" + Convert.ToHexString(sig).ToLowerInvariant();
        }

        /// <summary>secp256k1's order.</summary>
        private static readonly BigInteger CurveOrder = BigInteger.Parse("0FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141", System.Globalization.NumberStyles.HexNumber);
        /// <summary>The highest s the vBTC.b contract counts: half the order, as ECDSA.tryRecover has it.</summary>
        private static readonly BigInteger HighestCountedS = BigInteger.Parse("07FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF5D576E7357A4501DDFE92F46681B20A0", System.Globalization.NumberStyles.HexNumber);

        /// <summary>
        /// The address the vBTC.b contract recovers from a signature over <paramref name="hash32"/>, or null when it would
        /// not count the signature as it stands: as an EIP-712 digest when <paramref name="personalMessage"/> is false,
        /// under the EIP-191 32-byte prefix when true. The contract (ECDSA.tryRecover) takes 65 bytes with v of 27 or 28
        /// and s in the lower half of the curve order, and the text is sent as it is kept, so it must be those 65 bytes in
        /// hex (0x optional) with nothing around them. Every signature gathered for the contract is kept only on this
        /// answer, so one it would skip or refuse is never counted towards a threshold.
        /// </summary>
        public static string? RecoverSigner(byte[] hash32, string? signatureHex, bool personalMessage)
        {
            try
            {
                var hex = signatureHex ?? "";
                if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
                var sig = Convert.FromHexString(hex);
                if (hash32 == null || hash32.Length != 32 || sig.Length != 65) return null;
                if (sig[64] is not (27 or 28)) return null;
                var r = new BigInteger(sig.AsSpan(0, 32), isUnsigned: true, isBigEndian: true);
                var s = new BigInteger(sig.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
                if (r.IsZero || r >= CurveOrder || s.IsZero || s > HighestCountedS) return null;
                var signed = personalMessage ? ToEthereumSignedMessageHash32(hash32) : hash32;
                var ecdsa = EthECDSASignatureFactory.FromComponents(sig.AsSpan(0, 32).ToArray(), sig.AsSpan(32, 32).ToArray(), new[] { sig[64] });
                return EthECKey.RecoverFromSignature(ecdsa, signed).GetPublicAddress();
            }
            catch
            {
                return null;
            }
        }

        public static bool VerifyEthSignature(string baseAddress, byte[] messageHash32, byte[] signature65)
        {
            try
            {
                if (string.IsNullOrEmpty(baseAddress) || messageHash32.Length != 32 || signature65.Length != 65)
                    return false;
                var signingHash = ToEthereumSignedMessageHash32(messageHash32);
                var r = signature65.AsSpan(0, 32).ToArray();
                var s = signature65.AsSpan(32, 32).ToArray();
                var v = new[] { signature65[64] };
                var sig = EthECDSASignatureFactory.FromComponents(r, s, v);
                var recovered = EthECKey.RecoverFromSignature(sig, signingHash);
                return string.Equals(recovered.GetPublicAddress(), baseAddress, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Proof for heartbeat/register: EthSign(keccak256(abi.encodePacked(timestamp, blockHeight))).</summary>
        public static string CreateBaseProofSignature(long timestamp, long blockHeight, byte[] privateKeyBytes)
        {
            var hash = HashBaseProofPayload(timestamp, blockHeight);
            return EthSignMessageHex(hash, privateKeyBytes);
        }

        public static byte[] HashBaseProofPayload(long timestamp, long blockHeight)
        {
            var packed = LongToUint256BigEndian(timestamp).Concat(LongToUint256BigEndian(blockHeight)).ToArray();
            return Sha3Keccack.Current.CalculateHash(packed);
        }

        public static void TryInitializeGlobalsValidatorBaseAddress()
        {
            try
            {
                if (string.IsNullOrEmpty(Globals.ValidatorAddress))
                {
                    Globals.ValidatorBaseAddress = string.Empty;
                    return;
                }
                Globals.ValidatorBaseAddress = DeriveBaseAddressFromAccount(Globals.ValidatorAddress) ?? string.Empty;
                LogUtility.Log("Validator Base Address: " + Globals.ValidatorBaseAddress, "ValidatorEthKeyService.TryInitializeGlobalsValidatorBaseAddress");
                LogMovedSenderAddressOnce();
            }
            catch
            {
                Globals.ValidatorBaseAddress = string.Empty;
            }
        }

        private static readonly object MovedSenderLock = new();
        private static readonly HashSet<string> MovedSenderLogged = new(StringComparer.Ordinal);

        /// <summary>
        /// The Base address builds before this one sent this key's own Base transactions from (gas paid there), when it is
        /// not the address the key now sends from; null when they are the same or the text is not a stored key. Those builds
        /// read the stored hex as raw key bytes; an account an older wallet mis-imported stores its key as a negative number,
        /// whose hex read that way is another key.
        /// </summary>
        public static string? PreviousSenderAddress(string? storedKeyHex)
        {
            try
            {
                var current = KeyParsing.SigningKeyBytesFromStored(storedKeyHex);
                if (current == null) return null;
                var hex = storedKeyHex!.Trim();
                if (hex.Length % 2 != 0) hex = "0" + hex;
                var previous = new EthECKey(BoundedDecode.Hex(hex, 33), true).GetPublicAddress();
                return string.Equals(previous, DeriveBaseAddress(current), StringComparison.OrdinalIgnoreCase) ? null : previous;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Once per validator address in a run: when the validator's stored key is in a spelling earlier builds sent Base
        /// transactions from another address for, logs both addresses and which one needs ETH for gas now. Returns the line
        /// logged, or null.
        /// </summary>
        internal static string? LogMovedSenderAddressOnce()
        {
            var validator = Globals.ValidatorAddress;
            if (string.IsNullOrEmpty(validator)) return null;
            var account = AccountData.GetSingleAccount(validator);
            if (account == null || PreviousSenderAddress(account.GetKey) is not { } previous) return null;
            var current = KeyParsing.SigningKeyBytesFromStored(account.GetKey) is { } key ? DeriveBaseAddress(key) : null;
            if (current == null) return null;
            lock (MovedSenderLock)
                if (!MovedSenderLogged.Add(validator)) return null;
            var line = $"[vBTC Bridge V2] This validator's Base sender address is now {current}, the address listed for it: fund {current} with ETH for gas. "
                + $"Builds before this one sent from {previous} instead, because of the way this key is stored; this node no longer sends from {previous}, and ETH left there stays there.";
            LogUtility.Log(line, "ValidatorEthKeyService.LogMovedSenderAddressOnce");
            Console.WriteLine(line);
            return line;
        }

        /// <summary>
        /// Ensures <see cref="Globals.ValidatorBaseAddress"/> is populated before sending
        /// on-chain TXs that include the Base address. If it's still empty (e.g. due to a
        /// startup timing issue), this retries the derivation from the validator's private key.
        /// Call this from heartbeat / registration / reactivation TX builders.
        /// </summary>
        public static void EnsureBaseAddressInitialized()
        {
            if (!string.IsNullOrEmpty(Globals.ValidatorBaseAddress))
                return;

            if (string.IsNullOrEmpty(Globals.ValidatorAddress))
                return;

            try
            {
                var derived = DeriveBaseAddressFromAccount(Globals.ValidatorAddress);
                if (!string.IsNullOrEmpty(derived))
                {
                    Globals.ValidatorBaseAddress = derived;
                    LogUtility.Log($"Lazy-initialized Validator Base Address: {derived}",
                        "ValidatorEthKeyService.EnsureBaseAddressInitialized");
                }
                else
                {
                    LogUtility.Log("Validator Base Address derivation returned empty — private key may not be available yet",
                        "ValidatorEthKeyService.EnsureBaseAddressInitialized");
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to lazy-initialize Validator Base Address: {ex.Message}",
                    "ValidatorEthKeyService.EnsureBaseAddressInitialized");
            }
        }

        private static byte[] LongToUint256BigEndian(long v)
        {
            unchecked
            {
                var b = new byte[32];
                ulong uv = (ulong)v;
                for (var i = 31; i >= 0; i--)
                {
                    b[i] = (byte)(uv & 0xff);
                    uv >>= 8;
                }
                return b;
            }
        }

        private static byte[] ToEthereumSignedMessageHash32(byte[] keccak256Hash32)
        {
            var sb = new List<byte> { 0x19 };
            sb.AddRange(Encoding.UTF8.GetBytes("Ethereum Signed Message:\n32"));
            sb.AddRange(keccak256Hash32);
            return Sha3Keccack.Current.CalculateHash(sb.ToArray());
        }

        private static byte[] SignatureTo65(EthECDSASignature sig)
        {
            var r = Pad32(sig.R);
            var s = Pad32(sig.S);
            var vb = sig.V;
            var v = vb != null && vb.Length > 0 ? vb[0] : (byte)27;
            var result = new byte[65];
            Array.Copy(r, 0, result, 0, 32);
            Array.Copy(s, 0, result, 32, 32);
            result[64] = v;
            return result;
        }

        private static byte[] Pad32(byte[] value)
        {
            var out32 = new byte[32];
            if (value == null || value.Length == 0)
                return out32;
            var len = Math.Min(32, value.Length);
            Array.Copy(value, value.Length - len, out32, 32 - len, len);
            return out32;
        }
    }
}
