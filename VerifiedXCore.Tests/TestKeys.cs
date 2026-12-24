using System;
using System.Numerics;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Random keys for tests. Below <see cref="Globals.CanonicalReadsHeight"/> a key whose first two bytes are zero (about one
    /// in 65,536) cannot sign: a test that happened to draw one failed for no reason of its own. Such a key is drawn again, at
    /// any height, as a test may move the height after it made its keys. What the rule does for such a key has its own test
    /// (<see cref="CanonicalReadsSignatureTests"/>).
    /// </summary>
    internal static class TestKeys
    {
        internal static PrivateKey New()
        {
            while (true)
            {
                var key = new PrivateKey("secp256k1");
                if (SignsAtAnyHeight(key)) return key;
            }
        }

        internal static bool SignsAtAnyHeight(PrivateKey key)
        {
            var bytes = key.publicKey().toString();
            return bytes[0] != 0 || bytes[1] != 0;
        }
    }

    [Collection("DbContextSequential")]
    public class TestKeysTests
    {
        [Theory]
        [InlineData(44_629, false)] // two zero bytes first
        [InlineData(44_628, true)]
        [InlineData(44_630, true)]
        public void AKeyIsDrawnAgain_WhenItCannotSignBelowTheHeight(int secret, bool signs)
        {
            var prior = Globals.CanonicalReadsHeight;
            try
            {
                Globals.CanonicalReadsHeight = long.MaxValue;
                var key = new PrivateKey("secp256k1", new BigInteger(secret));
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                Assert.Equal(signs, TestKeys.SignsAtAnyHeight(key));
                Assert.Equal(signs, SignatureService.CreateSignature("m", key, pub) != "ERROR");
            }
            finally { Globals.CanonicalReadsHeight = prior; }
        }
    }
}
