using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace VerifiedXCore.Services
{
    public static class SignatureService
    {
        public static string CreateSignature(string message, PrivateKey PrivKey, string pubKey)
        {
            try
            {                
                //1. Get signature with message and private key
                Signature signature = SignDeterministic(message, PrivKey);

                //2. Base64 the outputted signature
                var sigBase64 = signature.toBase64();

                //3. Base58 public key and remove '04' if it was appended.
                var pubKeyEncoded = Base58Utility.Base58Encode(HexByteUtility.HexToByte(pubKey.Remove(0, 2)));

                //4. Concat the base64 sig and the base58 public with a period '.'
                var sigScript = sigBase64 + "." + pubKeyEncoded;

                //5. validate new signature
                var sigScriptArray = sigScript.Split('.', 2);
                var pubKeyDecoded = SignatureSpelling.KeyHexAsRead(HexByteUtility.ByteToHex(Base58Utility.Base58Decode(sigScriptArray[1])));

                var pubKeyByte = HexByteUtility.HexToByte(pubKeyDecoded);
                var publicKey = PublicKey.fromString(pubKeyByte);
                var verifyCheck = Ecdsa.verify(message, Signature.fromBase64(sigScriptArray[0]), publicKey);

                if (verifyCheck != true)
                    return "ERROR";
                return sigScript;
            }
            catch(Exception ex)
            {
                ErrorLogUtility.LogError($"Error with sig signing. Message: {ex.ToString()}", "SignatureService.CreateSignature");
                return "ERROR";
            }
        }

        /// <summary>
        /// ECDSA over SHA-256 of the UTF-8 message, the same digest <see cref="Ecdsa.verify"/> checks, signed by libsecp256k1's
        /// constant-time code with an RFC 6979 nonce. s is the low form; verifiers take either form. The key is used as
        /// <see cref="Ecdsa.sign"/> uses it, reduced modulo the curve order.
        /// </summary>
        public static Signature SignDeterministic(string message, PrivateKey privKey)
        {
            if (privKey.curve != Curves.secp256k1)
                throw new ArgumentException("only secp256k1 keys are signed here");

            var secret = EllipticCurve.Integer.modulo(privKey.secret, privKey.curve.N);
            if (secret.IsZero)
                throw new ArgumentException("private key is zero modulo the curve order");

            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(message));
            var secretBytes = secret.ToByteArray(isUnsigned: true, isBigEndian: true);
            var key32 = new byte[32];
            try
            {
                secretBytes.CopyTo(key32, 32 - secretBytes.Length);
                if (!NBitcoin.Secp256k1.ECPrivKey.TryCreate(key32, out var key) || key == null)
                    throw new ArgumentException("private key is out of range");
                using (key)
                {
                    var sig = key.SignECDSARFC6979(digest);
                    var compact = new byte[64];
                    sig.WriteCompactToSpan(compact);
                    var r = new BigInteger(compact.AsSpan(0, 32), isUnsigned: true, isBigEndian: true);
                    var s = new BigInteger(compact.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
                    return new Signature(r, s);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key32);
                CryptographicOperations.ZeroMemory(secretBytes);
            }
        }

        /// <summary>Test seam: called on each signature verification, to count what a path costs.</summary>
        internal static Action? BeforeVerifyForTests;
        /// <summary>Test seam: called on each signature verification with the address it is verified for.</summary>
        internal static Action<string>? BeforeVerifyOfForTests;

        public static bool VerifySignature(string address, string message, string sigScript)
        {
            BeforeVerifyForTests?.Invoke();
            BeforeVerifyOfForTests?.Invoke(address);
            try
            {
                if (sigScript == null)
                    return false;

                var sigScriptArray = sigScript.Split('.', 2);
                if (sigScriptArray.Length < 2)
                    return false;
                // From CanonicalSignatureHeight a signature is taken in its one spelling only (SignatureSpelling).
                if (SignatureSpelling.StrictNow() && !SignatureSpelling.IsCanonical(sigScriptArray[0], sigScriptArray[1]))
                    return false;
                var pubKeyDecoded = SignatureSpelling.KeyHexAsRead(HexByteUtility.ByteToHex(Base58Utility.Base58Decode(sigScriptArray[1])));

                var pubKeyByte = HexByteUtility.HexToByte(pubKeyDecoded);
                var publicKey = PublicKey.fromString(pubKeyByte);

                var _PublicKey = "04" + ByteToHex(publicKey.toString());
                var _Address = address.StartsWith("xRBX") ? ReserveAccount.GetHumanAddress(_PublicKey) : AccountData.GetHumanAddress(_PublicKey);

                if (address != _Address)
                {
                    return false;
                }

                return Ecdsa.verify(message, Signature.fromBase64(sigScriptArray[0]), publicKey);
            }
            catch(Exception ex)
            {
                ErrorLogUtility.LogError($"Error with sig verify. Message: {ex.ToString()}", "SignatureService.VerifySignature");
                return false;
            }
            
        }
        /// <summary>
        /// The address of the key that a signature carries, read as <see cref="VerifySignature"/> reads it, or null. It says whose the signature
        /// claims to be, before anything is checked: not that it is. <paramref name="orOf"/> where the key is that Reserve account's.
        /// </summary>
        public static string? ClaimedSigner(string? sigScript, string? orOf = null)
        {
            try
            {
                var halves = (sigScript ?? "").Split('.', 2);
                if (halves.Length < 2 || halves[1].Length == 0) return null;
                var key = "04" + SignatureSpelling.KeyHexAsRead(HexByteUtility.ByteToHex(BoundedDecode.Base58(halves[1], maxBytes: 65)));
                if (key.Length != 130) return null;
                return orOf?.StartsWith("xRBX") == true && ReserveAccount.GetHumanAddress(key) == orOf ? orOf : AccountData.GetHumanAddress(key);
            }
            catch { return null; }
        }

        private static string ByteToHex(byte[] pubkey)
        {
            return Convert.ToHexString(pubkey).ToLower();
        }

        public static string ValidatorSignature(string message)
        {
            var validatorAccount = AccountData.GetSingleAccount(Globals.ValidatorAddress);

            BigInteger b1 = BigInteger.Parse(validatorAccount.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            return SignatureService.CreateSignature(message, privateKey, validatorAccount.PublicKey);
        }

        /// <summary>
        /// Sign a message using any local wallet address (not just validators).
        /// Used by unified MPC ceremony coordination so any wallet owner can act as leader.
        /// Falls back to ValidatorSignature if the address matches the validator address.
        /// </summary>
        public static string AddressSignature(string address, string message)
        {
            // Fast path: if this is the validator address, use existing method
            if (!string.IsNullOrEmpty(Globals.ValidatorAddress) && address == Globals.ValidatorAddress)
                return ValidatorSignature(message);

            var account = AccountData.GetSingleAccount(address);
            if (account == null)
            {
                ErrorLogUtility.LogError($"Account not found for address: {address}", "SignatureService.AddressSignature");
                return "ERROR";
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            return SignatureService.CreateSignature(message, privateKey, account.PublicKey);
        }

        public static string AdjudicatorSignature(string message)
        {
            var account = Globals.AdjudicateAccount;            
            return SignatureService.CreateSignature(message, Globals.AdjudicatePrivateKey, account.PublicKey);
        }
    }
    /// <summary>
    /// The one spelling of a signature. A signature is "Base64 of its DER (r, s)" "." "Base58 of the signer's 64-byte key",
    /// and neither the transaction hash nor the block hash covers it. The reader took many spellings of one signature: any
    /// number of leading "1"s in the key half, whitespace and stray bits in the Base64, longer DER lengths and zero-padded
    /// integers. Anyone forwarding a block could rewrite them, so nodes stored different bytes under one hash, and a
    /// transaction padded past the size limit made a certified block's copy invalid where it arrived.
    ///
    /// From <see cref="Globals.CanonicalSignatureHeight"/> the verifier takes only the spelling the signer writes: the sig
    /// half exactly as its decoded DER encodes again, the key half exactly as its key encodes (a key whose first byte is
    /// zero may also be written without its leading "1", as some wallets do and the verifier has always accepted). The
    /// height judged is the block's being validated or applied; with none, the next block's. Low s is not part of the
    /// spelling, which is also held to signatures made before any signer wrote it; from <see cref="Globals.CanonicalReadsHeight"/>
    /// a transaction's own signature has it (<see cref="HasLowS"/>), as every wallet and the node now write it.
    /// </summary>
    public static class SignatureSpelling
    {
        private static readonly AsyncLocal<long?> _judgedHeight = new();

        /// <summary>Marks this flow as judging the block at <paramref name="height"/> until the result is disposed.</summary>
        public static IDisposable Judging(long height)
        {
            var prior = _judgedHeight.Value;
            _judgedHeight.Value = height;
            return new Restore(prior);
        }

        private sealed class Restore : IDisposable
        {
            private readonly long? _prior;
            public Restore(long? prior) => _prior = prior;
            public void Dispose() => _judgedHeight.Value = _prior;
        }

        /// <summary>The height a signature is judged at in this flow: the block being judged, or the next block.</summary>
        public static long JudgedHeight() =>
            _judgedHeight.Value ?? MembershipChain.JudgedHeight ?? (Globals.LastBlock?.Height ?? 0) + 1;

        public static bool StrictAt(long height) => height >= Globals.CanonicalSignatureHeight;

        public static bool StrictNow() => StrictAt(JudgedHeight());

        /// <summary>
        /// The signer's key, as hex, the way the verifier reads it from the Base58 decode, which drops every leading zero byte.
        /// One dropped byte was always put back; from <see cref="Globals.CanonicalReadsHeight"/> (judged as
        /// <see cref="JudgedHeight"/>) every one is, so a key whose first two or more bytes are zero (about one in 65,536)
        /// reads as its 64 bytes and can sign. Below the height a key is read as before.
        /// </summary>
        public static string KeyHexAsRead(string decodedHex)
        {
            if (decodedHex.Length < 128 && JudgedHeight() >= Globals.CanonicalReadsHeight)
                return decodedHex.PadLeft(128, '0');
            return decodedHex.Length / 2 == 63 ? "00" + decodedHex : decodedHex;
        }

        /// <summary>
        /// Whether the signature half's s is the low one of its two forms, (r, s) and (r, n - s), which verify alike under one
        /// hash. False when it does not read.
        /// </summary>
        public static bool HasLowS(string? sigScript)
        {
            try
            {
                var sigHalf = (sigScript ?? "").Split('.', 2)[0];
                if (sigHalf.Length == 0) return false;
                var s = Signature.fromBase64(sigHalf).s;
                return s.Sign > 0 && s <= Curves.secp256k1.N / 2;
            }
            catch { return false; }
        }

        /// <summary>
        /// A signature as the node writes it: the low form of s, its DER in its one encoding, and the signer's whole 64-byte
        /// key (each leading zero byte a leading "1"). The same signature by the same key over the same hash, so it verifies
        /// wherever the one given does. Unchanged when it does not read.
        /// </summary>
        public static string NodeForm(string? sigScript)
        {
            try
            {
                var halves = (sigScript ?? "").Split('.', 2);
                if (halves.Length != 2 || halves[0].Length == 0) return sigScript ?? "";
                var sig = Signature.fromBase64(halves[0]);
                var n = Curves.secp256k1.N;
                // The verifier reads past any number of leading "1"s: they are put back below, one for each leading zero byte.
                var key = BoundedDecode.Base58(halves[1].TrimStart('1'), 64);
                if (key.Length > 64) return sigScript!;
                var whole = new byte[64];
                key.CopyTo(whole, 64 - key.Length);
                return new Signature(sig.r, sig.s > n / 2 ? n - sig.s : sig.s).toBase64() + "." + Base58Utility.Base58Encode(whole);
            }
            catch { return sigScript ?? ""; }
        }

        /// <summary>
        /// Whether a signature reads as one, its signature half as a DER signature and its key half as a key's 64 bytes (or 63,
        /// as <see cref="IsCanonical"/> takes them), but is not their one spelling. One that does not read is not a signature in
        /// another spelling but no signature, which its signer's check refuses. Never throws.
        /// </summary>
        public static bool IsMisspelt(string? sigScript)
        {
            try
            {
                var halves = (sigScript ?? "").Split('.', 2);
                if (halves.Length != 2 || halves[0].Length == 0 || halves[1].Length == 0) return false;
                Signature.fromBase64(halves[0]);
                if (BoundedDecode.Base58(halves[1], 64).Length is not (63 or 64)) return false;
                return !IsCanonical(halves[0], halves[1]);
            }
            catch { return false; }
        }

        /// <summary>Whether the two halves are the one spelling of what they decode to. Never throws.</summary>
        public static bool IsCanonical(string sigHalf, string keyHalf)
        {
            try
            {
                if (string.IsNullOrEmpty(sigHalf) || string.IsNullOrEmpty(keyHalf)) return false;
                if (!string.Equals(Signature.fromBase64(sigHalf).toBase64(), sigHalf, StringComparison.Ordinal)) return false;
                // Read as written: a leading "1" is a zero byte. The key's 64 bytes, or 63 for a key whose first byte is zero
                // written without it; nothing longer, and each in the one spelling its bytes have.
                var key = BoundedDecode.Base58(keyHalf, 64);
                if (key.Length != 64 && !(key.Length == 63 && key[0] != 0)) return false;
                return string.Equals(Base58Utility.Base58Encode(key), keyHalf, StringComparison.Ordinal);
            }
            catch { return false; }
        }
    }
}
