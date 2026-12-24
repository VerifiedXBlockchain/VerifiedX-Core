using System;
using System.Collections.Generic;
using System.IO;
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
        internal static PrivateKey New() => New(() => new PrivateKey("secp256k1"));

        internal static PrivateKey New(Func<PrivateKey> draw)
        {
            while (true)
            {
                var key = draw();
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
    public class TestKeysTests : IDisposable
    {
        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"testkeys_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly long _priorHeight = Globals.CanonicalReadsHeight;

        public TestKeysTests()
        {
            // A key that cannot sign is logged: into this folder, not the node's own.
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.CanonicalReadsHeight = long.MaxValue;
        }

        public void Dispose()
        {
            Globals.CanonicalReadsHeight = _priorHeight;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { } // a log line may still be on its way
        }

        [Fact]
        public void AKeyThatCannotSignBelowTheHeight_IsDrawnAgain()
        {
            var next = new PrivateKey("secp256k1", new BigInteger(44_630));
            var drawn = new Queue<PrivateKey>(new[] { new PrivateKey("secp256k1", new BigInteger(44_629)), next });
            Assert.Same(next, TestKeys.New(drawn.Dequeue));
        }

        [Theory]
        [InlineData(44_629, false)] // two zero bytes first
        [InlineData(44_628, true)]
        [InlineData(44_630, true)]
        public void WhetherAKeySignsAtAnyHeight_IsWhetherItSignsBelowIt(int secret, bool signs)
        {
            var key = new PrivateKey("secp256k1", new BigInteger(secret));
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            Assert.Equal(signs, TestKeys.SignsAtAnyHeight(key));
            Assert.Equal(signs, SignatureService.CreateSignature("m", key, pub) != "ERROR");
        }
    }
}
