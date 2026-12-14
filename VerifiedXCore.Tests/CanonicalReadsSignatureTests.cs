using System;
using System.IO;
using System.Numerics;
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
    /// Two reads of a transaction's signature took more than one form of one thing. Every ECDSA signature (r, s) has a twin
    /// (r, n - s) that verifies alike under the same hash, so a relay could store other signature bytes under it; from
    /// CanonicalReadsHeight a transaction's signature has the low form of s. And the signer's key was read from a Base58
    /// decode that drops every leading zero byte with only one put back, so a key whose first two bytes are zero could
    /// never sign and what was sent to it stayed there; from the height the key reads as its 64 bytes. Judged at the
    /// height of the block (through VerifyTX at a height) and at admission; below it every verdict is as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CanonicalReadsSignatureTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorSpelling = Globals.CanonicalSignatureHeight;
        private readonly long _priorReads = Globals.CanonicalReadsHeight;
        private const long Height = 1000;

        public CanonicalReadsSignatureTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"canonical_reads_sig_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Height - 1 };
            Globals.CanonicalSignatureHeight = 0; // the one-spelling rule on, as on the live testnet
        }

        public void Dispose()
        {
            Globals.CanonicalSignatureHeight = _priorSpelling;
            Globals.CanonicalReadsHeight = _priorReads;
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) KeyOf(BigInteger secret)
        {
            var key = new PrivateKey("secp256k1", secret);
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static void Fund(string address) =>
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = 100M, Nonce = 0 });

        /// <summary>A send from <paramref name="from"/>, built and hashed, not signed.</summary>
        private static Transaction Unsigned(string from, decimal amount = 1.0M, decimal? fee = null)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = from, ToAddress = NewKey().Address, Amount = amount, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.TX,
            };
            tx.Fee = fee ?? FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            return tx;
        }

        private static Transaction WithSignature(Transaction tx, string signature) => new()
        {
            Hash = tx.Hash, Timestamp = tx.Timestamp, FromAddress = tx.FromAddress, ToAddress = tx.ToAddress, Amount = tx.Amount, Fee = tx.Fee,
            Nonce = tx.Nonce, TransactionType = tx.TransactionType, Data = tx.Data, UnlockTime = tx.UnlockTime, Signature = signature,
        };

        /// <summary>The other form of a signature: (r, n - s), in its one spelling, with the same key half.</summary>
        private static string Twin(string signature)
        {
            var halves = signature.Split('.');
            var sig = Signature.fromBase64(halves[0]);
            return new Signature(sig.r, Curves.secp256k1.N - sig.s).toBase64() + "." + halves[1];
        }

        [Fact]
        public async Task FromTheHeight_ATransactionsSignatureHasTheLowFormOfS_AndBelowItBothFormsAreTaken()
        {
            var owner = NewKey();
            Fund(owner.Address);
            var tx = Unsigned(owner.Address, 1.5M, 0.0002M); // an amount and fee whose spelling the raw route keeps
            tx.Signature = SignatureService.CreateSignature(tx.Hash, owner.Key, owner.Pub);
            Assert.True(SignatureSpelling.HasLowS(tx.Signature));

            // The twin is the same signature in its other form: the one spelling, by the same key, of the same hash.
            var twin = WithSignature(tx, Twin(tx.Signature));
            Assert.Equal(tx.Hash, twin.Hash);
            Assert.False(SignatureSpelling.HasLowS(twin.Signature));
            var halves = twin.Signature.Split('.');
            Assert.True(SignatureSpelling.IsCanonical(halves[0], halves[1]));
            Assert.True(SignatureService.VerifySignature(owner.Address, twin.Hash, twin.Signature));

            // Below the height: both forms are taken, as before.
            Globals.CanonicalReadsHeight = Height + 1;
            var (below, whyBelow) = await TransactionValidatorService.VerifyTX(twin, blockHeight: Height);
            Assert.True(below, whyBelow);
            Assert.True((await TransactionValidatorService.VerifyTX(twin)).Item1);

            // From it: only the low form, in a block and at admission.
            Globals.CanonicalReadsHeight = Height;
            var (from, whyFrom) = await TransactionValidatorService.VerifyTX(twin, blockHeight: Height);
            Assert.False(from);
            Assert.Equal(TransactionValidatorService.HighSReason, whyFrom);
            Assert.Equal(TransactionValidatorService.HighSReason, (await TransactionValidatorService.VerifyTX(twin)).Item2);
            var (honest, whyHonest) = await TransactionValidatorService.VerifyTX(tx, blockHeight: Height);
            Assert.True(honest, whyHonest);

            // A signer that writes the high form is still taken through the raw-transaction route: the node keeps the low form.
            var verified = Newtonsoft.Json.Linq.JObject.Parse(await new VerifiedXCore.Controllers.TXV1Controller().VerifyRawTransaction(Newtonsoft.Json.Linq.JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(twin))));
            Assert.True((string?)verified["Result"] == "Success", verified.ToString());
            Assert.Equal(tx.Signature, SignatureSpelling.NodeForm(twin.Signature));

            // A block below the height is judged by its own height, whatever the tip.
            Globals.LastBlock = new Block { Height = Height + 50 };
            using (SignatureSpelling.Judging(Height - 1))
                Assert.Null(TransactionValidatorService.SignatureError(twin));
            Assert.Equal(TransactionValidatorService.HighSReason, TransactionValidatorService.SignatureError(twin));
        }

        /// <summary>Every signature the node writes has the low form of s, so nothing the node signs is refused by the rule.</summary>
        [Fact]
        public void EverySignatureTheNodeWrites_HasTheLowFormOfS()
        {
            Globals.CanonicalReadsHeight = 0;
            for (var i = 0; i < 200; i++)
            {
                var signer = NewKey();
                var signature = SignatureService.CreateSignature("message " + i, signer.Key, signer.Pub);
                Assert.True(SignatureSpelling.HasLowS(signature), signature);
                Assert.True(SignatureService.VerifySignature(signer.Address, "message " + i, signature));
            }
        }

        [Fact]
        public async Task FromTheHeight_AKeyWhoseFirstTwoBytesAreZero_Signs_AndNoOtherKeysVerdictChanges()
        {
            // 44,629 G has an x-coordinate below 2^240: its key's first two bytes are zero (about one key in 65,536).
            var zeroLed = KeyOf(new BigInteger(44_629));
            Assert.StartsWith("040000", zeroLed.Pub, StringComparison.Ordinal);
            Fund(zeroLed.Address);
            var tx = Unsigned(zeroLed.Address);
            // The key's one spelling: its 64 bytes, each leading zero byte a leading "1".
            var keyHalf = Base58Utility.Base58Encode(Convert.FromHexString(zeroLed.Pub[2..]));
            Assert.StartsWith("11", keyHalf, StringComparison.Ordinal);
            tx.Signature = SignatureService.SignDeterministic(tx.Hash, zeroLed.Key).toBase64() + "." + keyHalf;

            // Below the height: as before, its node cannot sign for it and no transaction from it verifies.
            Globals.CanonicalReadsHeight = Height + 1;
            Assert.Equal("ERROR", SignatureService.CreateSignature(tx.Hash, zeroLed.Key, zeroLed.Pub));
            Assert.False((await TransactionValidatorService.VerifyTX(tx, blockHeight: Height)).Item1);
            Assert.False((await TransactionValidatorService.VerifyTX(tx)).Item1);

            // From the height: the key reads as its 64 bytes, its node signs for it, and what was sent to it can move.
            Globals.CanonicalReadsHeight = Height;
            Assert.Equal(tx.Signature, SignatureService.CreateSignature(tx.Hash, zeroLed.Key, zeroLed.Pub));
            var (from, whyFrom) = await TransactionValidatorService.VerifyTX(tx, blockHeight: Height);
            Assert.True(from, whyFrom);
            var (admitted, whyAdmitted) = await TransactionValidatorService.VerifyTX(tx);
            Assert.True(admitted, whyAdmitted);
            // In its one spelling only: written without its leading "1"s it is refused, as any other respelling is.
            Assert.False(SignatureService.VerifySignature(zeroLed.Address, tx.Hash, tx.Signature.Split('.')[0] + "." + keyHalf[2..]));
            Assert.False(SignatureService.VerifySignature(zeroLed.Address, tx.Hash, tx.Signature.Split('.')[0] + "." + keyHalf[1..]));

            // Every other key reads as before on both sides of the height: a key with one zero byte first (written with and
            // without its "1"), and one with none.
            var secret = new BigInteger(1_000_000);
            (PrivateKey Key, string Pub, string Address) oneZero;
            do { secret += 1; oneZero = KeyOf(secret); }
            while (!oneZero.Pub.StartsWith("0400", StringComparison.Ordinal) || oneZero.Pub.StartsWith("040000", StringComparison.Ordinal));
            var plain = NewKey();
            foreach (var at in new[] { Height + 1, Height })
            {
                Globals.CanonicalReadsHeight = at;
                var withOne = SignatureService.CreateSignature("m", oneZero.Key, oneZero.Pub);
                Assert.StartsWith("1", withOne.Split('.')[1], StringComparison.Ordinal);
                Assert.True(SignatureService.VerifySignature(oneZero.Address, "m", withOne));
                Assert.True(SignatureService.VerifySignature(oneZero.Address, "m", withOne.Split('.')[0] + "." + withOne.Split('.')[1][1..]));
                Assert.True(SignatureService.VerifySignature(plain.Address, "m", SignatureService.CreateSignature("m", plain.Key, plain.Pub)));
                Assert.False(SignatureService.VerifySignature(plain.Address, "m", SignatureService.CreateSignature("other", plain.Key, plain.Pub)));
                Assert.False(SignatureService.VerifySignature(oneZero.Address, "m", SignatureService.CreateSignature("m", plain.Key, plain.Pub)));
            }
        }
    }
}
