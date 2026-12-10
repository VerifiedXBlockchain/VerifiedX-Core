using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The V2 block attestation's bytes (rule D spec 1.1, 1.2, 1.4): ten fields, one spelling, and a builder and a parser
    /// that are each other's inverse. Golden vectors pin the exact bytes, so a second implementation (the drill signer)
    /// can be checked against them.
    /// </summary>
    public class AttestationV2Tests
    {
        private const string Genesis = "8b2c7e0f4a1d9e3b5c6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d";
        private const string Block = "1111111111111111111111111111111111111111111111111111111111111111";
        private const string Prev = "2222222222222222222222222222222222222222222222222222222222222222";
        private const string Committee = "3333333333333333333333333333333333333333333333333333333333333333";
        private const string GaveA = "0aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string GaveB = "0bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        private const string Digest = "4444444444444444444444444444444444444444444444444444444444444444";
        private const string Winner = "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC";

        private static AttestationV2Fields Fields(
            string chain = "mainnet:" + Genesis + ":0", long height = 7_600_000, string block = Block, string winner = Winner,
            string prev = Prev, long time = 1_797_000_000, string committee = Committee, IReadOnlyList<GaveUpEntry>? gaveUp = null,
            string digest = AttestationV2.None) =>
            new(chain, height, block, winner, prev, time, committee, gaveUp ?? Array.Empty<GaveUpEntry>(), digest);

        // ── Golden vectors ─────────────────────────────────────────────────────────────────────────

        [Fact]
        public void Golden_FirstSignature_NoneGivenUp_NoDigest()
        {
            Assert.Equal(
                "VFX_ATTEST_V2|mainnet:" + Genesis + ":0|7600000|" + Block + "|" + Winner + "|" + Prev + "|1797000000|" + Committee + "||-",
                AttestationV2.Build(Fields()));
        }

        [Fact]
        public void Golden_ReSign_TwoGivenUp_SortedByHash_WithDigest_OnACustomTestnetEpoch()
        {
            var text = AttestationV2.Build(Fields(
                chain: "testnet-marigold:" + Genesis + ":2", height: 61_234, time: 1_797_000_090,
                gaveUp: new[] { new GaveUpEntry(GaveA, 1_797_000_030), new GaveUpEntry(GaveB, 1_797_000_060) }, digest: Digest));
            Assert.Equal(
                "VFX_ATTEST_V2|testnet-marigold:" + Genesis + ":2|61234|" + Block + "|" + Winner + "|" + Prev + "|1797000090|" + Committee
                + "|" + GaveA + "@1797000030," + GaveB + "@1797000060|" + Digest,
                text);
        }

        /// <summary>The golden texts written out in full, for a second implementation to compare against byte for byte.</summary>
        [Fact]
        public void Golden_Literal_ParsesToItsFields_AndRebuildsToItself()
        {
            const string text = "VFX_ATTEST_V2|testnet-marigold:8b2c7e0f4a1d9e3b5c6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d:2|61234|1111111111111111111111111111111111111111111111111111111111111111|xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC|2222222222222222222222222222222222222222222222222222222222222222|1797000090|3333333333333333333333333333333333333333333333333333333333333333|0aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa@1797000030,0bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb@1797000060|4444444444444444444444444444444444444444444444444444444444444444";
            Assert.True(AttestationV2.TryParse(text, out var f));
            Assert.Equal("testnet-marigold:" + Genesis + ":2", f!.Chain);
            Assert.Equal(61_234, f.Height);
            Assert.Equal(1_797_000_090, f.Time);
            Assert.Equal(new[] { new GaveUpEntry(GaveA, 1_797_000_030), new GaveUpEntry(GaveB, 1_797_000_060) }, f.GaveUp);
            Assert.Equal(Digest, f.Digest);
            Assert.Equal(text, AttestationV2.Build(f));
        }

        /// <summary>
        /// Law 2 on strings Build did not make: random edits of a legal text (a character changed, inserted or removed). Every
        /// edit that still parses rebuilds to exactly itself, so no two spellings read as the same fields.
        /// </summary>
        [Fact]
        public void EveryEditThatStillParses_RebuildsToItself()
        {
            var seed = AttestationV2.Build(Fields(gaveUp: new[] { new GaveUpEntry(GaveA, 7), new GaveUpEntry(GaveB, 9) }, digest: Digest));
            const string alphabet = "0123456789abcdefABCDEF|:@,-_ xVFtesnmai";
            var rng = new Random(9);
            var parsed = 0;
            for (var i = 0; i < 50_000; i++)
            {
                var s = seed.ToCharArray().ToList();
                for (var k = rng.Next(1, 4); k > 0; k--)
                {
                    var at = rng.Next(s.Count);
                    switch (rng.Next(3))
                    {
                        case 0: s[at] = alphabet[rng.Next(alphabet.Length)]; break;
                        case 1: s.Insert(at, alphabet[rng.Next(alphabet.Length)]); break;
                        default: if (s.Count > 1) s.RemoveAt(at); break;
                    }
                }
                var edited = new string(s.ToArray());
                if (!AttestationV2.TryParse(edited, out var f)) continue;
                parsed++;
                Assert.Equal(edited, AttestationV2.Build(f!));
            }
            Assert.True(parsed > 100, $"only {parsed} edits parsed: the test is not reaching legal texts");
        }

        [Fact]
        public void Golden_NoCommittee_IsADash()
        {
            Assert.Equal(
                "VFX_ATTEST_V2|testnet:" + Genesis + ":0|5|" + Block + "|" + Winner + "|" + Prev + "|1797000000|-||-",
                AttestationV2.Build(Fields(chain: "testnet:" + Genesis + ":0", height: 5, committee: AttestationV2.None)));
        }

        // ── The two laws ─────────────────────────────────────────────────────────────────────────────

        public static IEnumerable<object[]> LegalFields()
        {
            var rng = new Random(20261209);
            string Hex() => string.Concat(Enumerable.Range(0, 64).Select(_ => "0123456789abcdef"[rng.Next(16)]));
            string Alnum(int n) => string.Concat(Enumerable.Range(0, n).Select(_ => "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"[rng.Next(62)]));
            var networks = new[] { "mainnet", "testnet", "testnet-marigold", "testnet-a", "testnet-" + new string('z', 32), "testnet-a-1" };
            for (var i = 0; i < 200; i++)
            {
                var time = (long)rng.Next(10, int.MaxValue) + (i % 3 == 0 ? (long)int.MaxValue * 4 : 0);
                var n = rng.Next(0, AttestationV2.MaxGaveUp + 1);
                var gave = Enumerable.Range(0, n).Select(_ => new GaveUpEntry(Hex(), rng.Next(1, (int)Math.Min(time - 1, int.MaxValue)) + 0L))
                    .GroupBy(e => e.Hash).Select(g => g.First()).OrderBy(e => e.Hash, StringComparer.Ordinal).ToArray();
                yield return new object[] { new AttestationV2Fields(
                    $"{networks[i % networks.Length]}:{Hex()}:{(i % 4 == 0 ? 0 : rng.Next(0, 1000))}",
                    i % 7 == 0 ? long.MaxValue : rng.Next(0, int.MaxValue),
                    Hex(), Alnum(rng.Next(1, 65)), Hex(), time,
                    i % 5 == 0 ? AttestationV2.None : Hex(), gave, i % 2 == 0 ? AttestationV2.None : Hex()) };
            }
        }

        [Theory]
        [MemberData(nameof(LegalFields))]
        public void ParseOfBuild_IsTheFields_AndBuildOfParse_IsTheText(AttestationV2Fields f)
        {
            var text = AttestationV2.Build(f);
            Assert.True(text.Length <= AttestationV2.MaxTextBytes);
            Assert.True(AttestationV2.TryParse(text, out var parsed));
            Assert.Equal(f, parsed);
            Assert.Equal(text, AttestationV2.Build(parsed!));
        }

        [Fact]
        public void TheLongestLegalText_IsUnderTheLimit()
        {
            var four = Enumerable.Range(0, 4).Select(i => new GaveUpEntry(new string((char)('a' + i), 64), long.MaxValue - 10 + i)).ToArray();
            var text = AttestationV2.Build(Fields(chain: "testnet-" + new string('z', 32) + ":" + Genesis + ":" + long.MaxValue,
                height: long.MaxValue, winner: new string('W', 64), time: long.MaxValue, gaveUp: four, digest: Digest));
            Assert.True(text.Length < 900, $"{text.Length} bytes");
        }

        // ── Build refuses what the grammar does not allow ────────────────────────────────────────────

        public static IEnumerable<object[]> IllegalFields() => new[]
        {
            new object[] { Fields(chain: "mainnet:" + Genesis) },                                  // no epoch
            new object[] { Fields(chain: "Mainnet:" + Genesis + ":0") },                           // network spelling
            new object[] { Fields(chain: "testnet-:" + Genesis + ":0") },                          // empty custom name
            new object[] { Fields(chain: "testnet-Marigold:" + Genesis + ":0") },                  // upper case
            new object[] { Fields(chain: "testnet-" + new string('z', 33) + ":" + Genesis + ":0") },
            new object[] { Fields(chain: "mainnet:" + Genesis + ":01") },                          // leading zero
            new object[] { Fields(chain: "mainnet:" + Genesis.ToUpperInvariant() + ":0") },
            new object[] { Fields(height: -1) },
            new object[] { Fields(block: GaveA.ToUpperInvariant()) },                         // upper-case hex
            new object[] { Fields(block: Block[..63]) },
            new object[] { Fields(prev: " " + Prev[1..]) },
            new object[] { Fields(winner: "") },
            new object[] { Fields(winner: new string('W', 65)) },
            new object[] { Fields(winner: "xM|pa") },
            new object[] { Fields(time: 0) },
            new object[] { Fields(committee: "") },
            new object[] { Fields(committee: Committee[..10]) },
            new object[] { Fields(digest: "") },
            new object[] { Fields(gaveUp: new[] { new GaveUpEntry(GaveB, 1), new GaveUpEntry(GaveA, 1) }) },     // not sorted
            new object[] { Fields(gaveUp: new[] { new GaveUpEntry(GaveA, 1), new GaveUpEntry(GaveA, 2) }) },     // repeated
            new object[] { Fields(gaveUp: new[] { new GaveUpEntry(Block, 1) }) },                                 // the block itself
            new object[] { Fields(gaveUp: new[] { new GaveUpEntry(GaveA, 1_797_000_000) }) },                    // not earlier
            new object[] { Fields(gaveUp: new[] { new GaveUpEntry(GaveA, 0) }) },
            new object[] { Fields(gaveUp: Enumerable.Range(0, 5).Select(i => new GaveUpEntry(new string((char)('a' + i), 64), 1)).ToArray()) },
        };

        [Theory]
        [MemberData(nameof(IllegalFields))]
        public void Build_Throws_OnAFieldOutsideItsGrammar(AttestationV2Fields f)
        {
            Assert.Throws<ArgumentException>(() => AttestationV2.Build(f));
        }

        // ── TryParse refuses every other spelling ─────────────────────────────────────────────────────

        public static IEnumerable<object[]> Malformed()
        {
            var good = AttestationV2.Build(Fields(gaveUp: new[] { new GaveUpEntry(GaveA, 5) }));
            return new[]
            {
                null, "", good + "|", good + " ", " " + good, good + "\n", good.Replace("|", "||"),
                good.Replace("VFX_ATTEST_V2", "VFX_ATTEST_V1"), good.Replace("|7600000|", "|07600000|"), good.Replace("|7600000|", "|+7600000|"),
                good.Replace("|1797000000|", "|01797000000|"), good.Replace("@5", "@05"), good.Replace("@5", "@"), good.Replace("@5", "@5@6"),
                good.Replace("@5", ""), good.Replace(GaveA + "@5", GaveA + "@5,"), good.Replace(GaveA, GaveA.ToUpperInvariant()),
                good.Replace("|7600000|", "|99999999999999999999|"), good.Replace("|1797000000|", "|9223372036854775808|"),
                good[..^2] + "é", "VFX_ATTEST_V2|" + new string('a', AttestationV2.MaxTextBytes),
                // The given-up rules, read from the text: more than four, time not below the block's, the block itself, unsorted.
                good.Replace(GaveA + "@5", string.Join(",", Enumerable.Range(0, 5).Select(i => new string((char)('a' + i), 64) + "@5"))),
                good.Replace("@5", "@1797000000"),
                good.Replace(GaveA + "@5", Block + "@5"),
                good.Replace(GaveA + "@5", GaveB + "@5," + GaveA + "@6"),
                good.Replace(GaveA + "@5", GaveA + "@5," + GaveA + "@6"),
            }.Select(s => new object?[] { s }).ToArray()!;
        }

        [Theory]
        [MemberData(nameof(Malformed))]
        public void TryParse_Refuses_AnythingButTheOneSpelling(string? text)
        {
            Assert.False(AttestationV2.TryParse(text, out var fields));
            Assert.Null(fields);
        }

        // ── The chain and its epoch ───────────────────────────────────────────────────────────────────

        [Fact]
        public void EpochAt_IsTheLastEntryAtOrBelowTheHeight_AndZeroWithoutOne()
        {
            var epochs = ChainEpochs.Parse("1000:1,5000:3");
            Assert.Equal(0, ChainEpochs.EpochAt(epochs, 999));
            Assert.Equal(1, ChainEpochs.EpochAt(epochs, 1000));
            Assert.Equal(1, ChainEpochs.EpochAt(epochs, 4999));
            Assert.Equal(3, ChainEpochs.EpochAt(epochs, 5000));
            Assert.Equal(3, ChainEpochs.EpochAt(epochs, long.MaxValue));
            Assert.Equal(0, ChainEpochs.EpochAt(ChainEpochs.Parse(null), 5000));
            Assert.Equal(0, ChainEpochs.EpochAt(ChainEpochs.Parse(""), 5000));
        }

        [Theory]
        [InlineData("1000:1,1000:2")]      // heights not increasing
        [InlineData("1000:2,2000:1")]      // numbers not increasing
        [InlineData("1000:0")]             // epoch 0 is the chain's own start
        [InlineData("1000")]
        [InlineData("1000:1,")]
        [InlineData("-5:1")]
        [InlineData("1000:1;2000:2")]
        [InlineData(" 1000:1")]
        public void ChainEpochs_RefusesAListThatIsNotStrictlyIncreasing(string text)
        {
            Assert.Throws<FormatException>(() => ChainEpochs.Parse(text));
        }
    }

    /// <summary>The chain a V2 text names, with its epoch (rule D spec 1.3). Sequential: it sets the node's genesis.</summary>
    [Collection("DbContextSequential")]
    public class ChainIdAtTests
    {
        private const string Genesis = "8b2c7e0f4a1d9e3b5c6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d";

        [Fact]
        public void ChainIdAt_NamesTheNetworkGenesisAndEpoch_AndIsAChainField()
        {
            var priorEpochs = Globals.ChainEpochList;
            try
            {
                ConsensusMessageFormatter.UseGenesisForTests(Genesis);
                Globals.ChainEpochList = ChainEpochs.Parse("100:1,200:2");
                Assert.EndsWith(":" + Genesis + ":0", ConsensusMessageFormatter.ChainIdAt(99));
                Assert.EndsWith(":" + Genesis + ":1", ConsensusMessageFormatter.ChainIdAt(150));
                Assert.EndsWith(":" + Genesis + ":2", ConsensusMessageFormatter.ChainIdAt(200));
                Assert.True(AttestationV2.IsChain(ConsensusMessageFormatter.ChainIdAt(200)));
                Assert.StartsWith(ConsensusMessageFormatter.ChainId + ":", ConsensusMessageFormatter.ChainIdAt(1));
            }
            finally
            {
                Globals.ChainEpochList = priorEpochs;
                ConsensusMessageFormatter.ForgetGenesisForTests();
            }
        }
    }
}
