using System.Security.Cryptography;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using VerifiedXCore.Utilities;
using Secp = NBitcoin.Secp256k1;

namespace VerifiedXCore.EllipticCurve
{
    public static class Ecdsa
    {

        public static Signature sign(string message, PrivateKey privateKey)
        {
            string hashMessage = sha256(message);
            BigInteger numberMessage = BinaryAscii.numberFromHex(hashMessage);
            CurveFp curve = privateKey.curve;

            while (true)
            {
                BigInteger randNum = Integer.randomBetween(BigInteger.One, curve.N - 1);
                Point randSignPoint = EcdsaMath.multiply(curve.G, randNum, curve.N, curve.A, curve.P);
                
                BigInteger r = Integer.modulo(randSignPoint.x, curve.N);
                if (r.IsZero) continue; // Retry if r = 0
                
                BigInteger s = Integer.modulo((numberMessage + r * privateKey.secret) * EcdsaMath.inv(randNum, curve.N), curve.N);
                if (s.IsZero) continue; // Retry if s = 0
                
                return new Signature(r, s); // Valid signature found
            }
        }

        public static bool verify(string message, Signature signature, PublicKey publicKey)
        {
            string hashMessage = sha256(message);
            BigInteger numberMessage = BinaryAscii.numberFromHex(hashMessage);
            return verifyHash(numberMessage, signature, publicKey);
        }

        /// <summary><see cref="verify"/> from the message's hash, read as a number, on.</summary>
        internal static bool verifyHash(BigInteger numberMessage, Signature signature, PublicKey publicKey)
        {
            CurveFp curve = publicKey.curve;
            
            // Validate that the public key point lies on the curve
            if (!curve.contains(publicKey.point)) 
            { 
                return false; 
            }
            
            BigInteger sigR = signature.r;
            BigInteger sigS = signature.s;

            if (sigR < 1 || sigR >= curve.N)
            {
                return false;
            }
            if (sigS < 1 || sigS >= curve.N)
            {
                return false;
            }

            if (ReferenceEquals(curve, Curves.secp256k1) && LibraryAnswer(numberMessage, sigR, sigS, publicKey.point) is { } answer)
            {
                return answer;
            }
            return OwnAnswer(numberMessage, sigR, sigS, publicKey);
        }

        /// <summary>Test seam: called before the library is asked. What it throws counts as thrown by the library.</summary>
        internal static Action? BeforeLibraryForTests;
        /// <summary>Test seam: called each time a signature is checked by <see cref="EcdsaMath"/>.</summary>
        internal static Action? BeforeOwnArithmeticForTests;
        /// <summary>1 once a failure of the library has been logged.</summary>
        internal static int LibraryFailureLogged;

        /// <summary>
        /// Whether (r, s) signs the hash under a secp256k1 key, by the library, some twenty times faster than
        /// <see cref="OwnAnswer"/> and with the same answer for every input. Null when the library cannot answer: the node then
        /// answers with its own arithmetic, never with a refusal other nodes would not give.
        /// </summary>
        private static bool? LibraryAnswer(BigInteger numberMessage, BigInteger r, BigInteger s, Point key)
        {
            try
            {
                BeforeLibraryForTests?.Invoke();
                return AskLibrary(numberMessage, r, s, key);
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref LibraryFailureLogged, 1) == 0)
                {
                    ErrorLogUtility.LogError($"The secp256k1 library failed; what it cannot check is checked by the node's own arithmetic. {ex}", "Ecdsa.verify");
                }
                return null;
            }
        }

        /// <summary>
        /// r and s are 1 to N-1 and the key is on the curve: the caller has checked both, and the library's reader of a raw key
        /// does not check the curve. The library takes only the low one of s and N-s, which sign alike (the sum of the two
        /// products is negated, its x stays), so it is given that one. Its tables are made once, by the first check, while any
        /// other check waits for them, and only read after that, so checks may run side by side.
        /// A method of its own, not inlined: when the library cannot be loaded, the call fails, inside the caller's try.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool AskLibrary(BigInteger numberMessage, BigInteger r, BigInteger s, Point key)
        {
            BigInteger order = Curves.secp256k1.N;
            Span<byte> bytes = stackalloc byte[160]; // key x, key y, r, s, hash: 32 bytes each
            WriteNumber(key.x, bytes.Slice(0, 32));
            WriteNumber(key.y, bytes.Slice(32, 32));
            WriteNumber(r, bytes.Slice(64, 32));
            WriteNumber(s > order / 2 ? order - s : s, bytes.Slice(96, 32));
            WriteNumber(numberMessage, bytes.Slice(128, 32));

            if (!Secp.ECPubKey.TryCreateRawFormat(bytes.Slice(0, 64), Secp.Context.Instance, out var publicKey)
                || !Secp.SecpECDSASignature.TryCreateFromCompact(bytes.Slice(64, 64), out var signature))
            {
                throw new InvalidOperationException("The library did not read a key on the curve, or an r and s in range.");
            }
            return publicKey.SigVerify(signature, bytes.Slice(128, 32));
        }

        private static void WriteNumber(BigInteger number, Span<byte> to)
        {
            to.Clear();
            int length = number.GetByteCount(isUnsigned: true);
            if (!number.TryWriteBytes(to.Slice(to.Length - length), out _, isUnsigned: true, isBigEndian: true))
            {
                throw new ArgumentException("The number does not fit.");
            }
        }

        /// <summary>
        /// The same check by <see cref="EcdsaMath"/>: for every curve but secp256k1, for what the library cannot answer, and as
        /// what the library's answers are tested against. r and s are 1 to N-1 and the key is on its curve.
        /// </summary>
        internal static bool OwnAnswer(BigInteger numberMessage, BigInteger sigR, BigInteger sigS, PublicKey publicKey)
        {
            BeforeOwnArithmeticForTests?.Invoke();
            CurveFp curve = publicKey.curve;
            BigInteger inv = EcdsaMath.inv(sigS, curve.N);

            Point u1 = EcdsaMath.multiply(
                curve.G,
                Integer.modulo((numberMessage * inv), curve.N),
                curve.N,
                curve.A,
                curve.P
            );
            Point u2 = EcdsaMath.multiply(
                publicKey.point,
                Integer.modulo((sigR * inv), curve.N),
                curve.N,
                curve.A,
                curve.P
            );
            Point v = EcdsaMath.add(
                u1,
                u2,
                curve.A,
                curve.P
            );
            if (v.isAtInfinity())
            {
                return false;
            }
            return Integer.modulo(v.x, curve.N) == sigR;
        }

        public static string sha256(string message)
        {
            byte[] bytes;

            using (SHA256 sha256Hash = SHA256.Create())
            {
                bytes = sha256Hash.ComputeHash(Encoding.UTF8.GetBytes(message));
            }

            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < bytes.Length; i++)
            {
                builder.Append(bytes[i].ToString("x2"));
            }

            return builder.ToString();
        }

    }
}
