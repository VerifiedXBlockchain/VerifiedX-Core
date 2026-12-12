using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// P/Invoke bindings for FROST FFI library
    /// Provides C# interface to Rust-based FROST threshold signatures
    /// </summary>
    public static class FrostNative
    {
        private const string DllName = "frost_ffi";

        // Error codes
        public const int SUCCESS = 0;
        public const int ERROR_NULL_POINTER = -1;
        public const int ERROR_INVALID_UTF8 = -2;
        public const int ERROR_SERIALIZATION = -3;
        public const int ERROR_CRYPTO_ERROR = -4;
        public const int ERROR_INVALID_PARAMETER = -5;
        /// <summary><see cref="frost_sign_aggregate_identify"/>: shares that do not verify; their holders are named.</summary>
        public const int ERROR_INVALID_SIGNATURE_SHARE = -6;

        /// <summary>
        /// Free a string allocated by Rust
        /// </summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void frost_free_string(IntPtr ptr);

        /// <summary>
        /// DKG Round 1: Generate commitment
        /// </summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int frost_dkg_round1_generate(
            ushort participantId,
            ushort maxSigners,
            ushort minSigners,
            out IntPtr outCommitment,
            out IntPtr outSecretPackage);

        /// <summary>
        /// DKG Round 2: Generate shares
        /// </summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int frost_dkg_round2_generate_shares(
            [MarshalAs(UnmanagedType.LPStr)] string secretPackage,
            [MarshalAs(UnmanagedType.LPStr)] string commitmentsJson,
            out IntPtr outSharesJson,
            out IntPtr outRound2Secret);

        /// <summary>
        /// DKG Round 3: Finalize and get group public key
        /// </summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int frost_dkg_round3_finalize(
            [MarshalAs(UnmanagedType.LPStr)] string round2SecretPackage,
            [MarshalAs(UnmanagedType.LPStr)] string round1PackagesJson,
            [MarshalAs(UnmanagedType.LPStr)] string round2PackagesJson,
            out IntPtr outGroupPubkey,
            out IntPtr outKeyPackage,
            out IntPtr outPubkeyPackage);

        /// <summary>
        /// Signing Round 1: Generate nonce commitments
        /// </summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int frost_sign_round1_nonces(
            [MarshalAs(UnmanagedType.LPStr)] string keyPackageJson,
            out IntPtr outNonceCommitment,
            out IntPtr outNonceSecret);

        /// <summary>
        /// Signing Round 2: Generate signature share
        /// </summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int frost_sign_round2_signature(
            [MarshalAs(UnmanagedType.LPStr)] string keyPackageJson,
            byte[] nonceSecret, // the terminated text, read where it is held: a string would be copied for the call and the copy left unwiped
            [MarshalAs(UnmanagedType.LPStr)] string nonceCommitmentsJson,
            [MarshalAs(UnmanagedType.LPStr)] string messageHashHex,
            out IntPtr outSignatureShare);

        /// <summary>
        /// Aggregate signature shares into final Schnorr signature
        /// </summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int frost_sign_aggregate(
            [MarshalAs(UnmanagedType.LPStr)] string signatureSharesJson,
            [MarshalAs(UnmanagedType.LPStr)] string nonceCommitmentsJson,
            [MarshalAs(UnmanagedType.LPStr)] string messageHashHex,
            [MarshalAs(UnmanagedType.LPStr)] string pubkeyPackageJson,
            out IntPtr outSchnorrSignature);

        /// <summary>
        /// <see cref="frost_sign_aggregate"/>, checking every share against its holder's verifying share: when any fail it
        /// returns <see cref="ERROR_INVALID_SIGNATURE_SHARE"/> and <paramref name="outCulprits"/> receives a JSON array of
        /// their FROST identifiers.
        /// </summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int frost_sign_aggregate_identify(
            [MarshalAs(UnmanagedType.LPStr)] string signatureSharesJson,
            [MarshalAs(UnmanagedType.LPStr)] string nonceCommitmentsJson,
            [MarshalAs(UnmanagedType.LPStr)] string messageHashHex,
            [MarshalAs(UnmanagedType.LPStr)] string pubkeyPackageJson,
            out IntPtr outSchnorrSignature,
            out IntPtr outCulprits);

        /// <summary>
        /// Get library version
        /// </summary>
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int frost_get_version(out IntPtr outVersion);

        /// <summary>
        /// Helper to convert IntPtr to string and free the memory
        /// </summary>
        public static string PtrToStringAndFree(IntPtr ptr) => TakeString(ptr, frost_free_string);

        /// <summary>
        /// What a text the library gave is overwritten with before it goes back. Not zero: the library finds the end of
        /// the buffer it frees by its terminator, so the terminator stays where it is and every byte before it is replaced.
        /// </summary>
        internal const byte WipedFill = 0x20;

        /// <summary>Reads the text at <paramref name="ptr"/>, then overwrites the buffer and hands it to <paramref name="release"/>.</summary>
        internal static string TakeString(IntPtr ptr, Action<IntPtr> release)
        {
            if (ptr == IntPtr.Zero)
                return string.Empty;

            try
            {
                var str = Marshal.PtrToStringAnsi(ptr);
                return str ?? string.Empty;
            }
            finally
            {
                WipeText(ptr);
                release(ptr);
            }
        }

        /// <summary>
        /// Reads a secret text at <paramref name="ptr"/> into bytes its holder can zero, terminator included, then
        /// overwrites the buffer and hands it to <paramref name="release"/>. No string is made of it: a string cannot be
        /// cleared. The array is pinned, so the collector never moves it and leaves no copy behind.
        /// </summary>
        internal static byte[] TakeSecret(IntPtr ptr, Action<IntPtr> release)
        {
            if (ptr == IntPtr.Zero)
                return Array.Empty<byte>();

            try
            {
                var length = TextLength(ptr);
                var held = GC.AllocateArray<byte>(length + 1, pinned: true);
                Marshal.Copy(ptr, held, 0, length);
                return held;
            }
            finally
            {
                WipeText(ptr);
                release(ptr);
            }
        }

        private static int TextLength(IntPtr ptr)
        {
            var length = 0;
            while (Marshal.ReadByte(ptr, length) != 0) length++;
            return length;
        }

        /// <summary>Overwrites the terminated text at <paramref name="ptr"/> with <see cref="WipedFill"/>, leaving its terminator.</summary>
        internal static void WipeText(IntPtr ptr)
        {
            for (var i = 0; Marshal.ReadByte(ptr, i) != 0; i++)
                Marshal.WriteByte(ptr, i, WipedFill);
        }

        /// <summary>
        /// Wrapper for DKG Round 2 - Generate shares from secret package and commitments
        /// </summary>
        public static (string sharesJson, string round2Secret, int errorCode) DKGRound2GenerateShares(
            string secretPackage,
            string commitmentsJson)
        {
            IntPtr sharesPtr = IntPtr.Zero;
            IntPtr round2SecretPtr = IntPtr.Zero;

            try
            {
                int result = frost_dkg_round2_generate_shares(
                    secretPackage,
                    commitmentsJson,
                    out sharesPtr,
                    out round2SecretPtr);

                if (result != SUCCESS)
                    return (string.Empty, string.Empty, result);

                var shares = PtrToStringAndFree(sharesPtr);
                var secret = PtrToStringAndFree(round2SecretPtr);

                return (shares, secret, result);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"DKGRound2GenerateShares error: {ex.Message}", "FrostNative.DKGRound2GenerateShares");
                return (string.Empty, string.Empty, ERROR_CRYPTO_ERROR);
            }
        }

        /// <summary>
        /// Wrapper for Signing Round 2 - Generate signature share. A nonce signs once: <paramref name="nonceSecret"/>
        /// (as <see cref="SignRound1Nonces"/> gave it) is zeroed when this returns, whatever the outcome.
        /// </summary>
        public static (string signatureShare, int errorCode) SignRound2Signature(
            string keyPackageJson,
            byte[] nonceSecret,
            string nonceCommitmentsJson,
            string messageHashHex)
        {
            IntPtr sharePtr = IntPtr.Zero;

            try
            {
                // The library reads the nonce up to its terminator: bytes without one are not handed to it.
                if (nonceSecret == null || nonceSecret.Length == 0 || nonceSecret[^1] != 0)
                    return (string.Empty, ERROR_INVALID_PARAMETER);

                int result = frost_sign_round2_signature(
                    keyPackageJson,
                    nonceSecret,
                    nonceCommitmentsJson,
                    messageHashHex,
                    out sharePtr);

                if (result != SUCCESS)
                    return (string.Empty, result);

                var share = PtrToStringAndFree(sharePtr);
                return (share, result);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"SignRound2Signature error: {ex.Message}", "FrostNative.SignRound2Signature");
                return (string.Empty, ERROR_CRYPTO_ERROR);
            }
            finally
            {
                if (nonceSecret != null)
                    CryptographicOperations.ZeroMemory(nonceSecret);
            }
        }

        /// <summary>
        /// Wrapper for DKG Round 1 with automatic memory management
        /// </summary>
        public static (string commitment, string secretPackage, int errorCode) DKGRound1Generate(
            ushort participantId, 
            ushort maxSigners, 
            ushort minSigners)
        {
            IntPtr commitmentPtr = IntPtr.Zero;
            IntPtr secretPtr = IntPtr.Zero;

            try
            {
                int result = frost_dkg_round1_generate(
                    participantId, 
                    maxSigners, 
                    minSigners, 
                    out commitmentPtr, 
                    out secretPtr);
                
                if (result != SUCCESS)
                    return (string.Empty, string.Empty, result);

                var commitment = PtrToStringAndFree(commitmentPtr);
                var secret = PtrToStringAndFree(secretPtr);
                
                return (commitment, secret, result);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"DKGRound1Generate error: {ex.Message}", "FrostNative.DKGRound1Generate");
                return (string.Empty, string.Empty, ERROR_CRYPTO_ERROR);
            }
        }

        /// <summary>
        /// Wrapper for DKG Round 3 with automatic memory management
        /// </summary>
        public static (string groupPubkey, string keyPackage, string pubkeyPackage, int errorCode) DKGRound3Finalize(
            string round2SecretPackage, 
            string round1PackagesJson, 
            string round2PackagesJson)
        {
            IntPtr groupPubkeyPtr = IntPtr.Zero;
            IntPtr keyPackagePtr = IntPtr.Zero;
            IntPtr pubkeyPackagePtr = IntPtr.Zero;

            try
            {
                int result = frost_dkg_round3_finalize(
                    round2SecretPackage, 
                    round1PackagesJson, 
                    round2PackagesJson, 
                    out groupPubkeyPtr, 
                    out keyPackagePtr,
                    out pubkeyPackagePtr);
                
                if (result != SUCCESS)
                    return (string.Empty, string.Empty, string.Empty, result);

                var groupPubkey = PtrToStringAndFree(groupPubkeyPtr);
                var keyPackage = PtrToStringAndFree(keyPackagePtr);
                var pubkeyPackage = PtrToStringAndFree(pubkeyPackagePtr);
                
                return (groupPubkey, keyPackage, pubkeyPackage, result);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"DKGRound3Finalize error: {ex.Message}", "FrostNative.DKGRound3Finalize");
                return (string.Empty, string.Empty, string.Empty, ERROR_CRYPTO_ERROR);
            }
        }

        /// <summary>
        /// Wrapper for Signing Round 1 with automatic memory management. The secret nonce comes back as the library's
        /// terminated text in a pinned array, for <see cref="SignRound2Signature"/>; whoever holds it zeroes it if it is
        /// never signed with.
        /// </summary>
        public static (string nonceCommitment, byte[] nonceSecret, int errorCode) SignRound1Nonces(string signingShare)
        {
            IntPtr commitmentPtr = IntPtr.Zero;
            IntPtr secretPtr = IntPtr.Zero;

            try
            {
                int result = frost_sign_round1_nonces(signingShare, out commitmentPtr, out secretPtr);
                
                if (result != SUCCESS)
                    return (string.Empty, Array.Empty<byte>(), result);

                var commitment = PtrToStringAndFree(commitmentPtr);
                var secret = TakeSecret(secretPtr, frost_free_string);
                
                return (commitment, secret, result);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"SignRound1Nonces error: {ex.Message}", "FrostNative.SignRound1Nonces");
                return (string.Empty, Array.Empty<byte>(), ERROR_CRYPTO_ERROR);
            }
        }

        /// <summary>
        /// Wrapper for signature aggregation with automatic memory management
        /// </summary>
        public static (string schnorrSignature, int errorCode) SignAggregate(
            string signatureSharesJson,
            string nonceCommitmentsJson,
            string messageHash,
            string groupPubkey)
        {
            IntPtr signaturePtr = IntPtr.Zero;

            try
            {
                int result = frost_sign_aggregate(
                    signatureSharesJson,
                    nonceCommitmentsJson,
                    messageHash,
                    groupPubkey,
                    out signaturePtr);
                
                if (result != SUCCESS)
                    return (string.Empty, result);

                var signature = PtrToStringAndFree(signaturePtr);
                
                return (signature, result);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"SignAggregate error: {ex.Message}", "FrostNative.SignAggregate");
                return (string.Empty, ERROR_CRYPTO_ERROR);
            }
        }

        /// <summary>
        /// Aggregates the shares like <see cref="SignAggregate"/>; when shares do not verify, returns
        /// <see cref="ERROR_INVALID_SIGNATURE_SHARE"/> with the FROST identifiers of their holders.
        /// </summary>
        public static (string schnorrSignature, int errorCode, List<string> culpritIdentifiers) SignAggregateIdentify(
            string signatureSharesJson,
            string nonceCommitmentsJson,
            string messageHash,
            string groupPubkey)
        {
            try
            {
                int result = frost_sign_aggregate_identify(
                    signatureSharesJson, nonceCommitmentsJson, messageHash, groupPubkey,
                    out var signaturePtr, out var culpritsPtr);
                if (result == ERROR_INVALID_SIGNATURE_SHARE)
                {
                    var json = PtrToStringAndFree(culpritsPtr);
                    var culprits = string.IsNullOrEmpty(json) ? new List<string>()
                        : Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(json) ?? new List<string>();
                    return (string.Empty, result, culprits);
                }
                if (result != SUCCESS)
                    return (string.Empty, result, new List<string>());
                return (PtrToStringAndFree(signaturePtr), result, new List<string>());
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"SignAggregateIdentify error: {ex.Message}", "FrostNative.SignAggregateIdentify");
                return (string.Empty, ERROR_CRYPTO_ERROR, new List<string>());
            }
        }

        /// <summary>
        /// Get FROST library version
        /// </summary>
        public static string GetVersion()
        {
            IntPtr versionPtr = IntPtr.Zero;

            try
            {
                int result = frost_get_version(out versionPtr);
                
                if (result != SUCCESS)
                    return "Unknown";

                return PtrToStringAndFree(versionPtr);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"GetVersion error: {ex.Message}", "FrostNative.GetVersion");
                return "Error";
            }
        }
    }
}
