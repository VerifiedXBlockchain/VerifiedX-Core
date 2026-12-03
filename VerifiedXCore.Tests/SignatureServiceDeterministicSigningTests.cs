using System.Numerics;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Node signatures come from libsecp256k1 with an RFC 6979 nonce and keep the format every verifier reads:
    /// Base64 DER (r, s) "." Base58 key. Signatures made the old way still verify.
    /// </summary>
    public class SignatureServiceDeterministicSigningTests
    {
        private static (PrivateKey Key, string PubKeyHex, string Address) NewAccount(BigInteger? secret = null)
        {
            var key = new PrivateKey("secp256k1", secret);
            var pubKeyHex = "04" + Convert.ToHexString(key.publicKey().toString()).ToLower();
            return (key, pubKeyHex, AccountData.GetHumanAddress(pubKeyHex));
        }

        [Fact]
        public void NewSignature_VerifiesWithTheExistingVerifier_InTheOneSpelling()
        {
            for (int i = 0; i < 25; i++)
            {
                var (key, pubKey, address) = NewAccount();
                var message = "block-or-tx-hash-" + i;

                var sigScript = SignatureService.CreateSignature(message, key, pubKey);

                Assert.NotEqual("ERROR", sigScript);
                var halves = sigScript.Split('.', 2);
                Assert.True(SignatureSpelling.IsCanonical(halves[0], halves[1]));
                Assert.True(SignatureService.VerifySignature(address, message, sigScript));
                Assert.True(Ecdsa.verify(message, Signature.fromBase64(halves[0]), key.publicKey()));
                Assert.False(SignatureService.VerifySignature(address, message + "x", sigScript));
            }
        }

        [Fact]
        public void NewSignature_IsDeterministicAndLowS()
        {
            var (key, pubKey, _) = NewAccount();

            var first = SignatureService.CreateSignature("same message", key, pubKey);
            var second = SignatureService.CreateSignature("same message", key, pubKey);
            var other = SignatureService.CreateSignature("other message", key, pubKey);

            Assert.Equal(first, second);
            Assert.NotEqual(first, other);
            var s = Signature.fromBase64(first.Split('.', 2)[0]).s;
            Assert.True(s <= Curves.secp256k1.N / 2);
        }

        [Fact]
        public void NewSignature_MatchesTheRfc6979Vector()
        {
            // secp256k1, SHA-256, key 1, "Satoshi Nakamoto": the vector other RFC 6979 libraries (and the web SDK's) produce.
            var key = new PrivateKey("secp256k1", BigInteger.One);

            var signature = SignatureService.SignDeterministic("Satoshi Nakamoto", key);

            Assert.Equal(
                "3045022100934b1ea10a4b3c1757e2b0c017d0b6143ce3c9a7e6a4a49860d7a6ab210ee3d802202442ce9d2b916064108014783e923ec36b49743e2ffa1c4496f01a512aafd9e5",
                Convert.ToHexString(signature.toDer()).ToLower());
        }

        [Fact]
        public void OldRandomNonceSignature_StillVerifies_InBothSForms()
        {
            var (key, pubKey, address) = NewAccount();
            var keyHalf = SignatureService.CreateSignature("m", key, pubKey).Split('.', 2)[1];

            var old = Ecdsa.sign("old message", key);
            var flipped = new Signature(old.r, Curves.secp256k1.N - old.s);

            Assert.True(SignatureService.VerifySignature(address, "old message", old.toBase64() + "." + keyHalf));
            Assert.True(SignatureService.VerifySignature(address, "old message", flipped.toBase64() + "." + keyHalf));
        }

        [Fact]
        public void KeyIsUsedModuloTheOrder_AsBefore()
        {
            var (key, pubKey, address) = NewAccount();
            var unreduced = new PrivateKey("secp256k1", key.secret + Curves.secp256k1.N);

            var sigScript = SignatureService.CreateSignature("m", unreduced, pubKey);

            Assert.True(SignatureService.VerifySignature(address, "m", sigScript));
            Assert.Equal(SignatureService.SignDeterministic("m", key).toBase64(), sigScript.Split('.', 2)[0]);
        }

        [Fact]
        public void ZeroKey_IsRefused()
        {
            var (_, pubKey, _) = NewAccount();
            Assert.Equal("ERROR", SignatureService.CreateSignature("m", new PrivateKey("secp256k1", Curves.secp256k1.N), pubKey));
        }
    }
}
