using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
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
using Integer = VerifiedXCore.EllipticCurve.Integer;
using Secp = NBitcoin.Secp256k1;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// <see cref="Ecdsa.verify"/> asks the secp256k1 library, and gives for every input the answer <see cref="EcdsaMath"/>
    /// gives. Every node must judge a signature alike, so each input here is judged both ways.
    /// </summary>
    [Collection("DbContextSequential")]
    public class EcdsaLibraryCheckTests : IDisposable
    {
        private static readonly CurveFp Curve = Curves.secp256k1;
        private static readonly BigInteger N = Curve.N, P = Curve.P;
        private static readonly BigInteger TwoTo256 = BigInteger.One << 256;
        /// <summary>The library multiplies by it in place of a full product (x becomes a cube root of one times x).</summary>
        private static readonly BigInteger Lambda = BinaryAscii.numberFromHex("5363ad4cc05c30e0a5261c028812645a122e22ea20816678df02967c1b23bd72");

        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ecdsa_library_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private int _library, _own;

        public EcdsaLibraryCheckTests()
        {
            // A failure of the library is logged: into this folder, not the node's own.
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Ecdsa.LibraryFailureLogged = 0;
            Ecdsa.ForgetRightForTests();
            Ecdsa.BeforeLibraryForTests = () => Interlocked.Increment(ref _library);
            Ecdsa.BeforeOwnArithmeticForTests = () => Interlocked.Increment(ref _own);
        }

        public void Dispose()
        {
            Ecdsa.BeforeLibraryForTests = null;
            Ecdsa.BeforeOwnArithmeticForTests = null;
            Ecdsa.LibraryFailureLogged = 0;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { } // a log line may still be on its way
        }

        private sealed record Input(string Kind, BigInteger Hash, BigInteger R, BigInteger S, Point Key)
        {
            public override string ToString() => $"{Kind}: hash {Hash:x} r {R:x} s {S:x} key {Key.x:x} {Key.y:x}";
        }

        /// <summary>The answer by the node's own arithmetic alone, after the same checks of the key, r and s.</summary>
        private static bool Own(Input i) =>
            Curve.contains(i.Key) && i.R >= 1 && i.R < N && i.S >= 1 && i.S < N && Ecdsa.OwnAnswer(i.Hash, i.R, i.S, new PublicKey(i.Key, Curve));

        private static bool Checked(Input i) => Ecdsa.verifyHash(i.Hash, new Signature(i.R, i.S), new PublicKey(i.Key, Curve));

        /// <summary>Judges every input both ways, side by side; how many of each kind there were and how many were accepted.</summary>
        private Dictionary<string, (int All, int Accepted)> SameBothWays(IEnumerable<Input> inputs)
        {
            var seen = new ConcurrentBag<(string Kind, bool Accepted)>();
            var differ = new ConcurrentQueue<string>();
            var asked = 0;
            _library = 0;
            // A signature found right is kept, for either form of its s. Each form has a pass of its own, and each input one turn
            // in it, so that the library answers for every one.
            foreach (var form in inputs.DistinctBy(i => (i.Hash, i.R, i.S, i.Key.x, i.Key.y)).ToLookup(i => i.S > N / 2))
            {
                Ecdsa.ForgetRightForTests();
                Parallel.ForEach(form, i =>
                {
                    var own = Own(i);
                    if (Checked(i) != own) differ.Enqueue($"{i}: own arithmetic says {own}");
                    if (Curve.contains(i.Key) && i.R >= 1 && i.R < N && i.S >= 1 && i.S < N) Interlocked.Increment(ref asked);
                    seen.Add((i.Kind, own));
                });
            }
            Assert.True(differ.IsEmpty, string.Join("\n", differ.Take(5)));
            Assert.Equal(asked, _library);
            Assert.Equal(0, Ecdsa.LibraryFailureLogged);
            return seen.GroupBy(s => s.Kind).ToDictionary(g => g.Key, g => (g.Count(), g.Count(s => s.Accepted)));
        }

        // ── Points, by the library: only to make inputs quickly ──────────────────────────────────────────────

        private static byte[] Bytes32(BigInteger v)
        {
            var bytes = v.ToByteArray(isUnsigned: true, isBigEndian: true);
            return new byte[32 - bytes.Length].Concat(bytes).ToArray();
        }

        private static Point Read(Secp.ECPubKey key)
        {
            var bytes = key.ToBytes(false);
            return new Point(new BigInteger(bytes.AsSpan(1, 32), true, true), new BigInteger(bytes.AsSpan(33, 32), true, true));
        }

        private static Secp.ECPubKey Write(Point p)
        {
            Assert.True(Secp.ECPubKey.TryCreateRawFormat(Bytes32(p.x).Concat(Bytes32(p.y)).ToArray(), Secp.Context.Instance, out var key));
            return key!;
        }

        private static BigInteger ModN(BigInteger v) => Integer.modulo(v, N);
        private static BigInteger Inverse(BigInteger v) => BigInteger.ModPow(ModN(v), N - 2, N);
        private static Point TimesG(BigInteger k) => Read(Secp.ECPrivKey.Create(Bytes32(ModN(k))).CreatePubKey());
        private static Point Times(Point p, BigInteger k) => Read(Write(p).GetSharedPubkey(Secp.ECPrivKey.Create(Bytes32(ModN(k)))));

        private static Point Sum(Point a, Point b)
        {
            Assert.True(Secp.ECPubKey.TryCombine(Secp.Context.Instance, new[] { Write(a), Write(b) }, out var sum));
            return Read(sum!);
        }

        /// <summary>The point with this x and an even y, or null when the curve has none.</summary>
        private static Point? AtX(BigInteger x)
        {
            var square = Integer.modulo(x * x * x + 7, P);
            var y = BigInteger.ModPow(square, (P + 1) / 4, P);
            return y * y % P == square ? new Point(x, y.IsEven ? y : P - y) : null;
        }

        private static BigInteger HashOf(string message) => new(SHA256.HashData(Encoding.UTF8.GetBytes(message)), true, true);

        // ── Known vectors ────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void EveryKnownVector_GetsTheAnswerOfTheOwnArithmetic()
        {
            var vectors = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "secp256k1-signature-vectors.txt"))
                .Where(l => !l.StartsWith('#')).Select(l => l.Split('|')).ToList();
            Assert.Equal(1_192, vectors.Count);
            var read = new List<(string Id, string Says, Input Input)>();
            foreach (var v in vectors)
            {
                var signature = Convert.FromHexString(v[5]);
                Signature sig;
                try
                {
                    sig = v[1] == "der" ? Signature.fromDer(signature)
                        : signature.Length == 64 ? new Signature(new BigInteger(signature.AsSpan(0, 32), true, true), new BigInteger(signature.AsSpan(32), true, true))
                        : throw new FormatException("not 64 bytes");
                }
                catch (Exception) { Assert.Equal("invalid", v[2]); continue; } // refused while it is read, before the check
                var message = Encoding.UTF8.GetString(Convert.FromHexString(v[4]));
                var key = PublicKey.fromString(Convert.FromHexString(v[3]));
                var input = new Input(v[0], HashOf(message), sig.r, sig.s, key.point);
                Assert.Equal(Own(input), Ecdsa.verify(message, sig, key));
                read.Add((v[0], v[2], input));
            }
            Assert.Equal(754, read.Count);
            SameBothWays(read.Select(r => r.Input));
            Assert.All(read.Where(r => r.Says == "valid"), r => Assert.True(Checked(r.Input), r.Id));
            // Taken today and marked invalid: a DER spelling this reader is loose about, or the high of the two forms of s.
            Assert.Equal(18, read.Count(r => r.Says == "invalid" && Checked(r.Input)));
        }

        // ── Values at the edges ──────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void ValuesAtTheEdges_InEveryCombination_GetTheAnswerOfTheOwnArithmetic()
        {
            var g = Curve.G;
            var hashes = new[] { 0, N - 1, N, TwoTo256 - 1, g.x };
            var inRange = new[] { 1, 2, N / 2, N / 2 + 1, P - N, N - 1, g.x, ModN(-g.x) };
            var keys = new[] { g, new Point(g.x, P - g.y), TimesG(2), TimesG(Lambda), Enumerable.Range(1, 20).Select(x => AtX(x)).First(p => p != null)! };
            var counts = SameBothWays(from key in keys from hash in hashes from r in inRange from s in inRange select new Input("edge", hash, r, s, key));
            Assert.Equal(5 * 5 * 8 * 8, counts["edge"].All);
            Assert.True(counts["edge"].Accepted > 0);
        }

        [Fact]
        public void AnROrSOutOfRange_OrAKeyOffTheCurve_IsRefused_BeforeEitherIsAsked()
        {
            var g = Curve.G;
            var hash = HashOf("m");
            var secret = new BigInteger(12345);
            var r = ModN(TimesG(777).x);
            var s = ModN((hash + r * secret) * Inverse(777));
            var key = TimesG(secret);
            Assert.True(Checked(new Input("right", hash, r, s, key)));
            _library = _own = 0;

            foreach (var outside in new[] { -N, -1, 0, N, N + 1, N + 2, P, TwoTo256 - 1, TwoTo256, TwoTo256 * TwoTo256 })
            {
                Assert.False(Checked(new Input("r", hash, outside, s, key)));
                Assert.False(Checked(new Input("s", hash, r, outside, key)));
            }
            Assert.False(Checked(new Input("r+N", hash, r + N, s, key)));
            Assert.False(Checked(new Input("s+N", hash, r, s + N, key)));
            var small = Enumerable.Range(1, 20).Select(x => AtX(x)).First(p => p != null)!;
            foreach (var off in new[]
            {
                new Point(0, 0), new Point(0, 1), new Point(1, 0), new Point(key.x, key.y + 1), new Point(key.y, key.x), new Point(key.x, -key.y), new Point(key.x, P), new Point(P, key.y),
                new Point(key.x + P, key.y), new Point(key.x, key.y + P), new Point(key.x - P, key.y), new Point(small.x + P, small.y), new Point(TwoTo256 - 1, TwoTo256 - 1), new Point(TwoTo256, g.y),
            })
                Assert.False(Checked(new Input("key", hash, r, s, off)));
            Assert.Equal((0, 0), (_library, _own));
        }

        // ── Generated inputs, the same on every run ──────────────────────────────────────────────────────────

        private static BigInteger Scalar(Random random)
        {
            while (true)
            {
                var bytes = new byte[32];
                random.NextBytes(bytes);
                var v = new BigInteger(bytes, true, true);
                if (v > 0 && v < N) return v;
            }
        }

        /// <summary>A multiplier of a kind that takes the arithmetic through its rare steps, or a random one.</summary>
        private static BigInteger OddScalar(Random random) => random.Next(5) switch
        {
            0 => random.Next(1, 40),
            1 => N - random.Next(1, 40),
            2 => (BigInteger.One << random.Next(1, 256)) % N,
            3 => ModN(Lambda * random.Next(1, 40) + random.Next(-40, 40)),
            _ => Scalar(random),
        };

        private static Input Generate(int seed)
        {
            var random = new Random(seed);
            BigInteger Either(BigInteger s) => random.Next(2) == 0 ? s : N - s;
            var hash = HashOf($"message {seed}");
            switch (seed % 8)
            {
                case 0: case 1: case 2: // a signature, its s in either form; then with one bit of one part turned
                {
                    var secret = Scalar(random);
                    var nonce = Scalar(random);
                    var r = ModN(TimesG(nonce).x);
                    var right = new Input("signed", hash, r, Either(ModN((hash + r * secret) * Inverse(nonce))), TimesG(secret));
                    if (seed % 8 == 0) return right;
                    var bit = BigInteger.One << random.Next(256);
                    return random.Next(5) switch
                    {
                        0 => right with { Kind = "changed", Hash = right.Hash ^ bit },
                        1 => right with { Kind = "changed", R = right.R ^ bit },
                        2 => right with { Kind = "changed", S = right.S ^ bit },
                        3 => right with { Kind = "changed", Key = new Point(right.Key.x, P - right.Key.y) },
                        _ => right with { Kind = "changed", Key = new Point(right.Key.x ^ bit, right.Key.y) },
                    };
                }
                case 3: case 4: // chosen multipliers of G and of the key; the hash follows from them
                {
                    while (true)
                    {
                        BigInteger ofG = OddScalar(random), ofKey = OddScalar(random), secret = OddScalar(random);
                        if (ModN(ofG + ofKey * secret).IsZero) continue;
                        var r = ModN(TimesG(ofG + ofKey * secret).x);
                        var s = ModN(r * Inverse(ofKey));
                        var fromS = ModN(ofG * s);
                        return new Input("chosen", fromS + N < TwoTo256 ? fromS + N : fromS, r, Either(s), TimesG(secret));
                    }
                }
                case 5: // the sum's x is N or more, so r is that x less N
                {
                    while (true)
                    {
                        BigInteger r = random.Next(1, 1_000_000_000), s = Scalar(random);
                        if (AtX(N + r) is not { } sum) continue;
                        return new Input("x above N", hash, r, s, Sum(Times(sum, s * Inverse(r)), TimesG(-hash * Inverse(r))));
                    }
                }
                case 6: // the two products are the same point: the last addition is a doubling
                {
                    var half = Scalar(random);
                    var r = ModN(TimesG(2 * half).x);
                    return new Input("doubling", hash, r, Either(ModN(hash * Inverse(half))), TimesG(hash * Inverse(r)));
                }
                default: // the two products cancel: the sum is the point at infinity, which signs nothing
                {
                    var r = Scalar(random);
                    return new Input("infinity", hash, r, Scalar(random), TimesG(-hash * Inverse(r)));
                }
            }
        }

        [Fact]
        public void GeneratedInputs_GetTheAnswerOfTheOwnArithmetic()
        {
            var counts = SameBothWays(Enumerable.Range(0, 2_400).Select(Generate));
            foreach (var accepted in new[] { "signed", "chosen", "x above N", "doubling" })
                Assert.True(counts[accepted].Accepted == counts[accepted].All, $"{accepted}: {counts[accepted]}");
            Assert.Equal(0, counts["infinity"].Accepted);
            Assert.Equal((600, 0), counts["changed"]);
        }

        // ── Which of the two answers ─────────────────────────────────────────────────────────────────────────

        [Fact]
        public void ANewSignature_AndANewAccountsKey_AreCheckedByTheLibrary()
        {
            var key = new PrivateKey("secp256k1", new BigInteger(987654321));
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var signature = SignatureService.CreateSignature("hello", key, pub);
            Assert.NotEqual("ERROR", signature);
            Assert.True(SignatureService.VerifySignature(AccountData.GetHumanAddress(pub), "hello", signature));
            Assert.Equal((1, 0), (_library, _own)); // when it was made; it is known since
            Ecdsa.ForgetRightForTests();
            Assert.True(SignatureService.VerifySignature(AccountData.GetHumanAddress(pub), "hello", signature));
            Assert.Equal((2, 0), (_library, _own));

            Assert.NotNull(AccountData.CreateNewAccount(skipSave: true));
            Assert.Equal((3, 0), (_library, _own));
        }

        [Fact]
        public void AnotherCurve_IsCheckedByTheOwnArithmetic()
        {
            var key = new PrivateKey("prime256v1");
            var signature = Ecdsa.sign("hello", key);
            Assert.True(Ecdsa.verify("hello", signature, key.publicKey()));
            Assert.False(Ecdsa.verify("hallo", signature, key.publicKey()));
            Assert.Equal((0, 2), (_library, _own));
        }
    }

    /// <summary>The signature checks of a block of payments: all by the library, and with the same verdict when it fails.</summary>
    [Collection("DbContextSequential")]
    public class EcdsaLibraryCheckBlockTests : MembershipChainTestBase
    {
        private const int Payments = 120;
        private int _library, _own;

        public EcdsaLibraryCheckBlockTests()
        {
            Ecdsa.BeforeLibraryForTests = () => Interlocked.Increment(ref _library);
            Ecdsa.BeforeOwnArithmeticForTests = () => Interlocked.Increment(ref _own);
        }

        public override void Dispose()
        {
            Ecdsa.BeforeLibraryForTests = null;
            Ecdsa.BeforeOwnArithmeticForTests = null;
            Ecdsa.LibraryFailureLogged = 0;
            base.Dispose();
        }

        private static VfxTx[] NewPayments()
        {
            var now = TimeUtil.GetTime();
            return Enumerable.Range(0, Payments).Select(_ =>
            {
                var from = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = from.Address, Balance = 10M, Nonce = 0 });
                var tx = new VfxTx { Timestamp = now, FromAddress = from.Address, ToAddress = NewKey().Address, Amount = 1.0M, Nonce = 0, TransactionType = TransactionType.TX };
                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
                return tx;
            }).ToArray();
        }

        /// <summary>Whether the block is taken, with how many signature checks, and how many each of the two was asked for, on a node that has seen none of them.</summary>
        private async Task<(bool Taken, int Checks, int Library, int Own)> Take(Block block)
        {
            _library = _own = 0;
            Ecdsa.ForgetRightForTests(); // the payments were signed here; a node they come to has not seen them
            var (taken, checks) = await CountingChecks(() => BlockValidatorService.ValidateBlock(Relayed(block), false));
            return (taken, checks, _library, _own);
        }

        [Fact]
        public async Task EverySignatureOfABlock_IsCheckedByTheLibrary()
        {
            await Start();
            var block = NextBlock(null, null, NewPayments());
            var (taken, checks, library, own) = await Take(block);
            Assert.True(taken);
            Assert.Equal(block.Height, Tip);
            Assert.True(checks > Payments, $"{checks} checks");
            Assert.Equal((checks, 0), (library, own));
        }

        [Fact]
        public async Task ANodeWhoseLibraryFails_TakesAndRefusesTheSameBlocks_AndLogsItOnce()
        {
            await Start();
            var right = NextBlock(null, null, NewPayments());
            var wrong = Relayed(right);
            wrong.ValidatorSignature = SignatureService.CreateSignature("another hash", Producer.Key, Producer.Pub);
            Assert.False((await Take(wrong)).Taken);

            Ecdsa.BeforeLibraryForTests = () => { Interlocked.Increment(ref _library); throw new DllNotFoundException("no library"); };
            var refused = await Take(wrong);
            Assert.False(refused.Taken);
            Assert.True(refused.Own > 0);
            var (taken, checks, library, own) = await Take(right);
            Assert.True(taken);
            Assert.Equal(right.Height, Tip);
            Assert.Equal((checks, checks), (library, own));

            Assert.Equal(1, Ecdsa.LibraryFailureLogged);
            var lines = 0;
            for (var i = 0; i < 100 && lines == 0; i++)
            {
                await Task.Delay(50);
                lines = Directory.GetFiles(Globals.CustomPath!, "errorlog.txt", SearchOption.AllDirectories)
                    .Sum(f => File.ReadLines(f).Count(l => l.Contains("The secp256k1 library failed", StringComparison.Ordinal)));
            }
            Assert.Equal(1, lines);
        }
    }
}
