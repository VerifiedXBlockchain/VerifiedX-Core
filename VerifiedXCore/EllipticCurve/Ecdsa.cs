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

            if (!ReferenceEquals(curve, Curves.secp256k1))
            {
                return OwnAnswer(numberMessage, sigR, sigS, publicKey);
            }

            byte[]? inputs = InputsOf(numberMessage, sigR, sigS, publicKey.point);
            if (inputs != null && IsKnownRight(inputs))
            {
                return true;
            }
            bool answer = (inputs == null ? null : LibraryAnswer(inputs)) ?? OwnAnswer(numberMessage, sigR, sigS, publicKey);
            if (answer && inputs != null)
            {
                KeepAsRight(inputs);
            }
            return answer;
        }

        /// <summary>
        /// Everything the answer depends on, for r and s of 1 to N-1 and a key on secp256k1: key x, key y, r, s and the hash, 32
        /// bytes each. s and N-s sign alike (the sum of the two products is negated, its x stays), and the library takes only the
        /// low one, so that one is written for both. Never written to again. Null when a number does not fit, which no caller sends.
        /// </summary>
        private static byte[]? InputsOf(BigInteger numberMessage, BigInteger r, BigInteger s, Point key)
        {
            try
            {
                BigInteger order = Curves.secp256k1.N;
                byte[] inputs = new byte[InputLength];
                WriteNumber(key.x, inputs.AsSpan(0, 32));
                WriteNumber(key.y, inputs.AsSpan(32, 32));
                WriteNumber(r, inputs.AsSpan(64, 32));
                WriteNumber(s > order / 2 ? order - s : s, inputs.AsSpan(96, 32));
                WriteNumber(numberMessage, inputs.AsSpan(128, 32));
                return inputs;
            }
            catch (Exception ex)
            {
                LogOnce(ref LibraryFailureLogged, "The inputs of a signature check could not be written for the secp256k1 library; the node's own arithmetic answers.", ex);
                return null;
            }
        }

        // ── Signatures found right ───────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A node checks a payment's signature when it arrives, when it is picked for a block, and each time the block is checked.
        /// The calculation is the same each time, so the inputs it answered "right" for are kept, and found again when all 160
        /// bytes are equal. Only the calculation is saved: how the signature is spelled, whose key it is and every rule that
        /// depends on a height are judged each time, outside. A refusal is not kept; it is calculated each time.
        /// In a class of its own: were it ever not made, only reading and adding would fail, and each check is calculated. As a
        /// field of <see cref="Ecdsa"/> it would take the whole type with it. So no static field there has a starting value.
        /// </summary>
        private static class Kept
        {
            internal static readonly TwoGenerationCache<byte[], bool> Right = new(RightKeptPerHalf, new WholeInputs());
        }

        /// <summary>
        /// Signatures kept in each of the two halves: more than a full pool (10,000) and the largest block (3,000) together, so
        /// a payment's is still there at commit. About 7 MB when both halves are full. When more right signatures than that come
        /// in between, a check is calculated again.
        /// </summary>
        internal const int RightKeptPerHalf = 16_384;
        private const int InputLength = 160;

        private sealed class WholeInputs : IEqualityComparer<byte[]>
        {
            public bool Equals(byte[]? a, byte[]? b) => a.AsSpan().SequenceEqual(b);

            /// <summary>Seeded anew in each process, so no one can choose signatures that share a code.</summary>
            public int GetHashCode(byte[] inputs)
            {
                HashCode code = new();
                code.AddBytes(inputs);
                return code.ToHashCode();
            }
        }

        private static bool IsKnownRight(byte[] inputs)
        {
            try
            {
                BeforeKeptForTests?.Invoke();
                return Kept.Right.TryGet(inputs, out _);
            }
            catch (Exception ex)
            {
                LogOnce(ref KeptFailureLogged, KeptFailure, ex);
                return false; // not known: it is calculated
            }
        }

        private static void KeepAsRight(byte[] inputs)
        {
            try
            {
                BeforeKeptForTests?.Invoke();
                Kept.Right.Set(inputs, true);
            }
            catch (Exception ex)
            {
                LogOnce(ref KeptFailureLogged, KeptFailure, ex);
            }
        }

        private const string KeptFailure = "The signatures found right could not be read or added to; each check is calculated.";

        /// <summary>Test seam: called each time the signatures found right are read or added to.</summary>
        internal static Action? BeforeKeptForTests;
        /// <summary>1 once a failure of the signatures found right has been logged.</summary>
        internal static int KeptFailureLogged;
        /// <summary>Tests only: forgets every signature found right, as a node just started.</summary>
        internal static void ForgetRightForTests() => Kept.Right.Clear();
        /// <summary>Tests only: how many signatures the two halves hold; one that is in both counts twice.</summary>
        internal static int RightKeptForTests => Kept.Right.ValuesForTests().Count;

        // ── The calculation ──────────────────────────────────────────────────────────────────────────────────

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
        private static bool? LibraryAnswer(byte[] inputs)
        {
            try
            {
                BeforeLibraryForTests?.Invoke();
                return AskLibrary(inputs);
            }
            catch (Exception ex)
            {
                LogOnce(ref LibraryFailureLogged, "The secp256k1 library failed; what it cannot check is checked by the node's own arithmetic.", ex);
                return null;
            }
        }

        private static void LogOnce(ref int logged, string what, Exception ex)
        {
            if (Interlocked.Exchange(ref logged, 1) == 0)
            {
                ErrorLogUtility.LogError($"{what} {ex}", "Ecdsa.verify");
            }
        }

        /// <summary>
        /// The key is on the curve and r and s are 1 to N-1: the caller has checked both, and the library's reader of a raw key
        /// does not check the curve. Its tables are made once, by the first check, while any other check waits for them, and only
        /// read after that, so checks may run side by side.
        /// A method of its own, not inlined: when the library cannot be loaded, the call fails, inside the caller's try.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool AskLibrary(ReadOnlySpan<byte> inputs)
        {
            if (!Secp.ECPubKey.TryCreateRawFormat(inputs.Slice(0, 64), Secp.Context.Instance, out var publicKey)
                || !Secp.SecpECDSASignature.TryCreateFromCompact(inputs.Slice(64, 64), out var signature))
            {
                throw new InvalidOperationException("The library did not read a key on the curve, or an r and s in range.");
            }
            return publicKey.SigVerify(signature, inputs.Slice(128, 32));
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
