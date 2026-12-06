using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Neither a transaction's hash nor a block's covers its signatures, and the verifier took many spellings of one
    /// signature: leading "1"s in the key half, whitespace and stray bits in the Base64, longer DER lengths, padded integers.
    /// Anyone forwarding a block could rewrite them, so nodes stored different bytes under one hash, and a signature padded
    /// past the size limit made a certified block's copy invalid where it arrived. From CanonicalSignatureHeight only the one
    /// spelling is taken, judged at the height of the block being validated or applied (through VerifyTX at a height).
    /// </summary>
    [Collection("DbContextSequential")]
    public class SignatureSpellingTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorHeight = Globals.CanonicalSignatureHeight;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private const long Height = 1000;

        public SignatureSpellingTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"sigspelling_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Height - 1 };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 100M, Nonce = 0 });
        }

        public void Dispose()
        {
            Globals.CanonicalSignatureHeight = _priorHeight;
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private Transaction Send(Func<string, string>? respell = null)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = NewKey().Address, Amount = 1.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.TX,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            if (respell != null) tx.Signature = respell(tx.Signature);
            return tx;
        }

        private static string Sig(string s) => s.Split('.')[0];
        private static string Key(string s) => s.Split('.')[1];

        /// <summary>Other spellings of one valid signature, each of which the old reader takes.</summary>
        private static readonly (string Name, Func<string, string> Respell)[] Respellings =
        {
            ("leading 1s in the key", s => Sig(s) + ".111" + Key(s)),
            ("a long-form DER length", s => Respelled(s, der => new byte[] { der[0], 0x81 }.Concat(der.Skip(1)).ToArray())),
            ("a zero-padded integer", s => Respelled(s, der => new byte[] { der[0], (byte)(der[1] + 1), der[2], (byte)(der[3] + 1), 0x00 }.Concat(der.Skip(4)).ToArray())),
            ("whitespace in the Base64", s => Sig(s).Insert(4, " ") + "\n." + Key(s)),
        };

        /// <summary>The signature with its DER rewritten by <paramref name="rewrite"/>.</summary>
        private static string Respelled(string s, Func<byte[], byte[]> rewrite) =>
            Convert.ToBase64String(rewrite(Convert.FromBase64String(Sig(s)))) + "." + Key(s);

        [Fact]
        public async Task FromTheHeight_OnlyASignaturesOneSpellingIsTaken_AndBelowItEveryOneThatWasTakenStillIs()
        {
            Assert.True((await TransactionValidatorService.VerifyTX(Send(), blockHeight: Height)).Item1);

            foreach (var (name, respell) in Respellings)
            {
                Globals.CanonicalSignatureHeight = long.MaxValue;
                var tx = Send(respell);
                Assert.True(SignatureService.VerifySignature(_owner.Address, tx.Hash, tx.Signature), $"{name}: the old reader took it");

                Globals.CanonicalSignatureHeight = Height + 1;                       // below the height: as before
                var (below, whyBelow) = await TransactionValidatorService.VerifyTX(tx, blockHeight: Height);
                Assert.True(below, $"{name}: {whyBelow}");

                Globals.CanonicalSignatureHeight = Height;                           // from it: refused, at admission and in a block
                Assert.False((await TransactionValidatorService.VerifyTX(tx, blockHeight: Height)).Item1, name);
                Assert.False((await TransactionValidatorService.VerifyTX(tx)).Item1, name);
                // The same transaction in its one spelling is taken: it was the spelling, not the signature.
                tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
                Assert.True((await TransactionValidatorService.VerifyTX(tx, blockHeight: Height)).Item1, name);
            }

            // A block below the height is judged by its own height, whatever the tip.
            Globals.CanonicalSignatureHeight = Height;
            Globals.LastBlock = new Block { Height = Height + 50 };
            var old = Send(Respellings[0].Respell);
            using (SignatureSpelling.Judging(Height - 1))
                Assert.True(SignatureService.VerifySignature(_owner.Address, old.Hash, old.Signature));
            Assert.False(SignatureService.VerifySignature(_owner.Address, old.Hash, old.Signature));
        }

        /// <summary>Every signature the node writes is in its one spelling.</summary>
        [Fact]
        public void EverySignatureTheNodeWrites_IsInItsOneSpelling()
        {
            Globals.CanonicalSignatureHeight = 0;
            for (var i = 0; i < 200; i++)
            {
                var signer = NewKey();
                var signature = SignatureService.CreateSignature("message " + i, signer.Key, signer.Pub);
                Assert.True(SignatureSpelling.IsCanonical(Sig(signature), Key(signature)), signature);
                Assert.True(SignatureService.VerifySignature(signer.Address, "message " + i, signature));
            }
        }

        /// <summary>
        /// A key whose first byte is zero is written with one leading "1" by the node, and without it by some wallets; both
        /// are taken, and no more "1"s than that.
        /// </summary>
        [Fact]
        public void AKeyStartingWithAZeroByte_IsTakenWithOrWithoutItsOne_AndNoMore()
        {
            Globals.CanonicalSignatureHeight = 0;
            // The first secret from a fixed start whose public key begins with a zero byte (about one in 256).
            var secret = new System.Numerics.BigInteger(1_000_000);
            PrivateKey key;
            string pub;
            do
            {
                secret += 1;
                key = new PrivateKey("secp256k1", secret);
                pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            } while (!pub.StartsWith("0400", StringComparison.Ordinal));
            var address = AccountData.GetHumanAddress(pub);

            var signature = SignatureService.CreateSignature("zero-led", key, pub);
            Assert.StartsWith("1", Key(signature));
            Assert.False(Key(signature).StartsWith("11", StringComparison.Ordinal));
            Assert.True(SignatureService.VerifySignature(address, "zero-led", signature));                          // as the node writes it
            Assert.True(SignatureService.VerifySignature(address, "zero-led", Sig(signature) + "." + Key(signature)[1..]));  // as some wallets do
            Assert.False(SignatureService.VerifySignature(address, "zero-led", Sig(signature) + ".1" + Key(signature)));     // one "1" more
        }
    }
}
