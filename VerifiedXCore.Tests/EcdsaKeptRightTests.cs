using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A signature found right is calculated once: <see cref="Ecdsa.verifyHash"/> keeps the inputs it answered "right" for. What is
    /// kept is the calculation alone, whole and bounded, and every rule around it is judged each time.
    /// </summary>
    [Collection("DbContextSequential")]
    public class EcdsaKeptRightTests : IDisposable
    {
        private static readonly CurveFp Curve = Curves.secp256k1;
        private static readonly BigInteger N = Curve.N, P = Curve.P;
        /// <summary>A cube root of one: (BETA x, y) is on the curve when (x, y) is.</summary>
        private static readonly BigInteger Beta = BinaryAscii.numberFromHex("7ae96a2b657c07106e64479eac3434e99cf0497512f58995c1396c28719501ee");

        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ecdsa_kept_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly long _priorSpelling = Globals.CanonicalSignatureHeight;
        private readonly PrivateKey _key = TestKeys.New();
        private readonly ITestOutputHelper _out;
        private int _calculated;

        public EcdsaKeptRightTests(ITestOutputHelper output)
        {
            _out = output;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Ecdsa.LibraryFailureLogged = Ecdsa.KeptFailureLogged = 0;
            Ecdsa.ForgetRightForTests();
            Ecdsa.BeforeLibraryForTests = () => Interlocked.Increment(ref _calculated);
        }

        public void Dispose()
        {
            Ecdsa.BeforeLibraryForTests = null;
            Ecdsa.BeforeOwnArithmeticForTests = null;
            Ecdsa.BeforeKeptForTests = null;
            Ecdsa.LibraryFailureLogged = Ecdsa.KeptFailureLogged = 0;
            Ecdsa.ForgetRightForTests();
            Globals.CanonicalSignatureHeight = _priorSpelling;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { } // a log line may still be on its way
        }

        private static BigInteger HashOf(string message) => new(SHA256.HashData(Encoding.UTF8.GetBytes(message)), true, true);

        /// <summary>The answer, and how many times it was calculated for it.</summary>
        private (bool Right, int Calculated) Check(BigInteger hash, BigInteger r, BigInteger s, Point key)
        {
            var before = _calculated;
            var right = Ecdsa.verifyHash(hash, new Signature(r, s), new PublicKey(key, Curve));
            return (right, _calculated - before);
        }

        [Fact]
        public void TheSameSignatureAgain_IsNotCalculatedAgain_InEitherFormOfItsS()
        {
            var signature = SignatureService.SignDeterministic("m", _key);
            var key = _key.publicKey().point;
            Assert.Equal((true, 1), Check(HashOf("m"), signature.r, signature.s, key));
            Assert.Equal((true, 0), Check(HashOf("m"), signature.r, signature.s, key));
            Assert.Equal((true, 0), Check(HashOf("m"), signature.r, N - signature.s, key));
            Assert.Equal(1, Ecdsa.RightKeptForTests);

            // The high form first is the same.
            Ecdsa.ForgetRightForTests();
            Assert.Equal((true, 1), Check(HashOf("m"), signature.r, N - signature.s, key));
            Assert.Equal((true, 0), Check(HashOf("m"), signature.r, signature.s, key));
        }

        [Fact]
        public void AnyOneInputChanged_IsCalculatedAgain_AndRefused()
        {
            var hash = HashOf("m");
            var signature = SignatureService.SignDeterministic("m", _key);
            BigInteger r = signature.r, s = signature.s;
            var key = _key.publicKey().point;
            Assert.Equal((true, 1), Check(hash, r, s, key));

            for (var bit = 0; bit < 256; bit++)
            {
                var turned = BigInteger.One << bit;
                Assert.Equal((false, 1), Check(hash ^ turned, r, s, key));
                foreach (var (r2, s2) in new[] { (r ^ turned, s), (r, s ^ turned) })
                {
                    var inRange = r2 >= 1 && r2 < N && s2 >= 1 && s2 < N;
                    Assert.Equal((false, inRange ? 1 : 0), Check(hash, r2, s2, key));
                }
                // A key with one bit turned is off the curve: refused before.
                Assert.Equal((false, 0), Check(hash, r, s, new Point(key.x ^ turned, key.y)));
                Assert.Equal((false, 0), Check(hash, r, s, new Point(key.x, key.y ^ turned)));
            }
            // The keys on the curve that differ in x alone, or in y alone.
            Assert.Equal((false, 1), Check(hash, r, s, new Point(Beta * key.x % P, key.y)));
            Assert.Equal((false, 1), Check(hash, r, s, new Point(Beta * Beta * key.x % P, key.y)));
            Assert.Equal((false, 1), Check(hash, r, s, new Point(key.x, P - key.y)));
            Assert.Equal(1, Ecdsa.RightKeptForTests);
            Assert.Equal((true, 0), Check(hash, r, s, key));
        }

        [Fact]
        public void InputsAreFoundAgain_OnlyWhenEveryByteIsEqual()
        {
            var inputs = RandomNumberGenerator.GetBytes(160);
            Keep(inputs);
            Assert.True(IsKept((byte[])inputs.Clone()));
            for (var bit = 0; bit < 160 * 8; bit++)
            {
                var other = (byte[])inputs.Clone();
                other[bit / 8] ^= (byte)(1 << (bit % 8));
                Assert.False(IsKept(other), $"bit {bit}");
            }
        }

        [Fact]
        public void InputsThatShareACode_AreToldApartByTheirBytes()
        {
            var comparer = (IEqualityComparer<byte[]>)Activator.CreateInstance(typeof(Ecdsa).GetNestedType("WholeInputs", BindingFlags.NonPublic)!, true)!;
            var byCode = new Dictionary<int, int>();
            for (var i = 0; ; i++) // a code has 32 bits: two of some 80,000 inputs share one
            {
                var inputs = Drawn(i);
                if (byCode.TryAdd(comparer.GetHashCode(inputs), i)) continue;
                var other = Drawn(byCode[comparer.GetHashCode(inputs)]);
                Keep(other);
                Assert.True(IsKept((byte[])other.Clone()));
                Assert.False(IsKept(inputs));
                return;
            }
        }

        private static byte[] Drawn(int i)
        {
            var inputs = new byte[160];
            SHA256.HashData(BitConverter.GetBytes(i)).CopyTo(inputs, 0);
            return inputs;
        }

        [Fact]
        public void WhatIsKeptForASignature_IsNotChangedByLaterChecks()
        {
            var inputsOf = typeof(Ecdsa).GetMethod("InputsOf", BindingFlags.NonPublic | BindingFlags.Static)!;
            var key = _key.publicKey();
            var signed = Enumerable.Range(0, 50).Select(i => (Hash: HashOf($"m{i}"), Signature: SignatureService.SignDeterministic($"m{i}", _key))).ToList();
            var inputs = signed.Select(s => (byte[])((byte[])inputsOf.Invoke(null, new object[] { s.Hash, s.Signature.r, s.Signature.s, key.point })!).Clone()).ToList();
            foreach (var (hash, signature) in signed) Assert.True(Ecdsa.verifyHash(hash, signature, key));
            Assert.All(inputs, i => Assert.True(IsKept(i)));
        }

        [Fact]
        public void ARefusedSignature_IsNotKept()
        {
            var signature = SignatureService.SignDeterministic("m", _key);
            var key = _key.publicKey().point;
            for (var i = 0; i < 3; i++)
                Assert.Equal((false, 1), Check(HashOf("another"), signature.r, signature.s, key));
            Assert.Equal(0, Ecdsa.RightKeptForTests);
        }

        [Fact]
        public void AnAnswerOfTheOwnArithmetic_IsKeptToo()
        {
            var own = 0;
            Ecdsa.BeforeLibraryForTests = () => throw new DllNotFoundException("no library");
            Ecdsa.BeforeOwnArithmeticForTests = () => own++;
            var signature = SignatureService.SignDeterministic("m", _key);
            var key = _key.publicKey();
            for (var i = 0; i < 3; i++) Assert.True(Ecdsa.verify("m", signature, key));
            Assert.Equal(1, own);
            for (var i = 0; i < 3; i++) Assert.False(Ecdsa.verify("another", signature, key));
            Assert.Equal(4, own);
        }

        // ── The rules around the calculation ─────────────────────────────────────────────────────────────────

        [Fact]
        public void ASignatureFoundRightBelowTheHeight_IsStillRefusedFromIt_ForItsSpelling()
        {
            const long height = 1_000;
            Globals.CanonicalSignatureHeight = height;
            var pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            var address = AccountData.GetHumanAddress(pub);
            var signature = SignatureService.CreateSignature("m", _key, pub);
            var respelled = signature.Split('.')[0] + ".11" + signature.Split('.')[1];

            for (var i = 0; i < 2; i++) // the second time as the first
            {
                using (SignatureSpelling.Judging(height - 1)) Assert.True(SignatureService.VerifySignature(address, "m", respelled));
                using (SignatureSpelling.Judging(height)) Assert.False(SignatureService.VerifySignature(address, "m", respelled));
                using (SignatureSpelling.Judging(height)) Assert.True(SignatureService.VerifySignature(address, "m", signature));
            }
            Assert.Equal(1, _calculated);
        }

        [Fact]
        public void ASignatureFoundRight_IsStillRefusedForAnotherAddressOrMessage()
        {
            var pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            var signature = SignatureService.CreateSignature("m", _key, pub);
            Assert.True(SignatureService.VerifySignature(AccountData.GetHumanAddress(pub), "m", signature));
            var other = "04" + Convert.ToHexString(TestKeys.New().publicKey().toString()).ToLowerInvariant();
            Assert.False(SignatureService.VerifySignature(AccountData.GetHumanAddress(other), "m", signature));
            Assert.False(SignatureService.VerifySignature(AccountData.GetHumanAddress(pub), "n", signature));
        }

        // ── The bound, threads and failures ──────────────────────────────────────────────────────────────────

        private static void Keep(byte[] inputs) => typeof(Ecdsa).GetMethod("KeepAsRight", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { inputs });
        private static bool IsKept(byte[] inputs) => (bool)typeof(Ecdsa).GetMethod("IsKnownRight", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { inputs })!;

        private static byte[] Numbered(int i)
        {
            var inputs = new byte[160];
            BitConverter.TryWriteBytes(inputs.AsSpan(156), i);
            return inputs;
        }

        [Fact]
        public void NoMoreThanTwoHalvesAreKept_AndTheNewestHalfAlwaysIs()
        {
            const int half = Ecdsa.RightKeptPerHalf;
            Assert.True(half >= Globals.MaxMempoolEntries + Globals.MaxTransactionsPerBlock);
            var before = GC.GetTotalMemory(true);
            var most = 0;
            for (var i = 0; i < 5 * half + 100; i++)
            {
                Keep(Numbered(i));
                if (i % 4_096 == 0 || i == 2 * half - 1) most = Math.Max(most, Ecdsa.RightKeptForTests);
                if (i == 2 * half - 1)
                {
                    var bytes = GC.GetTotalMemory(true) - before;
                    _out.WriteLine($"{2 * half} signatures kept: {bytes} bytes");
                    Assert.InRange(bytes, 1_000_000, 8_000_000);
                }
            }
            Assert.Equal(2 * half, most);
            Assert.All(Enumerable.Range(4 * half + 100, half), i => Assert.True(IsKept(Numbered(i))));
            Assert.False(IsKept(Numbered(0)));
        }

        [Fact]
        public void ManyThreads_GetTheRightAnswerEachTime_WhileTheHalvesTurn()
        {
            var signed = Enumerable.Range(0, 200).Select(i => (Hash: HashOf($"m{i}"), Signature: SignatureService.SignDeterministic($"m{i}", _key))).ToArray();
            var key = _key.publicKey();
            var wrong = 0;
            var next = 0;
            Parallel.For(0, 20_000, i =>
            {
                var (hash, signature) = signed[i % signed.Length];
                if (!Ecdsa.verifyHash(hash, signature, key)) Interlocked.Increment(ref wrong);
                if (i % 5 == 0 && Ecdsa.verifyHash(signed[(i + 1) % signed.Length].Hash, signature, key)) Interlocked.Increment(ref wrong);
                for (var n = 0; n < 5; n++) Keep(Numbered(Interlocked.Increment(ref next)));
            });
            Assert.Equal(0, wrong);
            Assert.InRange(Ecdsa.RightKeptForTests, 1, 2 * Ecdsa.RightKeptPerHalf);
        }

        [Fact]
        public void NothingIsMadeWhenTheTypeStarts_SoItsStartCannotFail()
        {
            // A type whose start fails throws at every use until the process ends, and each signature would be refused.
            Assert.Null(typeof(Ecdsa).TypeInitializer);
        }

        [Fact]
        public async Task WhenWhatIsKeptCannotBeReadOrAddedTo_EachCheckIsCalculated_AndItIsLoggedOnce()
        {
            var signature = SignatureService.SignDeterministic("m", _key);
            var key = _key.publicKey().point;
            Ecdsa.BeforeKeptForTests = () => throw new InvalidOperationException("not now");
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal((true, 1), Check(HashOf("m"), signature.r, signature.s, key));
                Assert.Equal((false, 1), Check(HashOf("another"), signature.r, signature.s, key));
            }
            Ecdsa.BeforeKeptForTests = null;
            Assert.Equal(0, Ecdsa.RightKeptForTests);
            Assert.Equal(0, Ecdsa.LibraryFailureLogged);

            var lines = 0;
            for (var i = 0; i < 100 && lines == 0; i++)
            {
                await Task.Delay(50);
                lines = Directory.GetFiles(_tempRoot, "errorlog.txt", SearchOption.AllDirectories)
                    .Sum(f => File.ReadLines(f).Count(l => l.Contains("signatures found right could not be read", StringComparison.Ordinal)));
            }
            Assert.Equal(1, lines);
        }
    }

    /// <summary>A full block of plain payments, from the pool to the chain of the node that makes it.</summary>
    [Collection("DbContextSequential")]
    public class EcdsaKeptRightBlockTests : MembershipChainTestBase
    {
        private const int Payments = 1_588;
        private readonly ITestOutputHelper _out;
        private int _calculated, _own;
        private readonly Func<long> _priorClock = TransactionData.ProposalMilliseconds;

        public EcdsaKeptRightBlockTests(ITestOutputHelper output) => _out = output;

        public override void Dispose()
        {
            TransactionData.ProposalMilliseconds = _priorClock;
            Ecdsa.BeforeLibraryForTests = null;
            Ecdsa.BeforeOwnArithmeticForTests = null;
            Ecdsa.ForgetRightForTests();
            base.Dispose();
        }

        private static VfxTx[] NewPayments()
        {
            var now = TimeUtil.GetTime();
            var keys = new (V From, V To)[Payments];
            Parallel.For(0, Payments, i => keys[i] = (NewKey(), NewKey()));
            foreach (var (from, _) in keys)
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = from.Address, Balance = 10M, Nonce = 0 });
            return keys.Select(k =>
            {
                var tx = new VfxTx { Timestamp = now, FromAddress = k.From.Address, ToAddress = k.To.Address, Amount = 1.0M, Nonce = 0, TransactionType = TransactionType.TX };
                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, k.From.Key, k.From.Pub);
                return tx;
            }).ToArray();
        }

        [Fact]
        public async Task EachPaymentsSignature_IsCalculatedOnce_FromThePoolToTheChain()
        {
            await Start();
            AccountData.GetAccounts().InsertSafe(new Account { Address = Producer.Address, PublicKey = Producer.Pub, PrivateKey = "0" + Producer.Key.secret.ToString("x") });
            Globals.ValidatorAddress = Producer.Address;
            foreach (var payment in NewPayments())
            {
                payment.TransactionRating = TransactionRating.A;
                TransactionData.GetPool().InsertSafe(payment);
            }
            Ecdsa.ForgetRightForTests(); // they were signed here; a node they come to has not seen them
            Ecdsa.BeforeLibraryForTests = () => Interlocked.Increment(ref _calculated);
            Ecdsa.BeforeOwnArithmeticForTests = () => Interlocked.Increment(ref _own);
            // The proposal's clock stands still: on a loaded machine its 4 s of full checks would end before a block of payments is full.
            TransactionData.ProposalMilliseconds = () => 0;

            var height = Tip + 1;
            var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
            var (block, building) = await CountingChecks(() => BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true));
            Assert.NotNull(block);
            var carried = block!.Transactions.Count - 1; // a producer takes 1 MB from the pool: now and then one payment is left
            Assert.InRange(carried, Payments - 10, Payments);
            var (signs, beforeSigning) = await CountingChecks(() => ConsensusCertificateHelper.TakesAtTip(Relayed(block)));
            Assert.True(signs);
            var (taken, atCommit) = await CountingChecks(() => BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.True(taken);
            Assert.Equal(height, Tip);

            _out.WriteLine($"{carried} payments; signatures judged: {building} building, {beforeSigning} before signing, {atCommit} at commit; calculated: {_calculated}");
            // Each payment is judged five times, by all the rules, and the block's own signature three times.
            Assert.Equal(5 * carried + 3, building + beforeSigning + atCommit);
            Assert.Equal(carried + 1, _calculated);
            Assert.Equal(0, _own); // the library answered each one

            // And the block's state was applied whole: every payment left its sender and reached its receiver.
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(height, StateData.StateAppliedThrough);
            foreach (var payment in block.Transactions.Where(t => t.FromAddress != "Coinbase_BlkRwd"))
            {
                var from = StateData.GetSpecificAccountStateTrei(payment.FromAddress)!;
                Assert.Equal((10M - payment.Amount - payment.Fee, 1L), (from.Balance, from.Nonce));
                Assert.Equal(payment.Amount, StateData.GetSpecificAccountStateTrei(payment.ToAddress)!.Balance);
            }
        }
    }
}
