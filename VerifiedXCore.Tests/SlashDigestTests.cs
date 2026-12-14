using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The slashing digest's definition (slashing design v1 §8): D_0 from the chain id and the carried slashed list, D_k from
    /// D_{k−1} and an entry's kind, address, height and amount, with one spelling of the amount; how a V2 text's digest is
    /// read by a verifier that holds the parent's state, by one that does not (the election probe), and below the evidence
    /// height; and that a release proof's witnesses are counted whatever digest they carry. The digest as the chain applies,
    /// undoes, restores and checks it is driven through block validation in SlashingEvidenceTests.Digest.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SlashDigestTests : IDisposable
    {
        private const string Genesis = "9a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f9";
        private readonly (long Evidence, long V2, long ReleaseProof) _prior = (Globals.EvidenceRecordHeight, Globals.SlashableMessageV2Height, Globals.ReleaseProofHeight);
        private readonly IReadOnlyList<string> _priorCarried = Globals.SlashDigestCarriedSlashed;

        public SlashDigestTests() => ConsensusMessageFormatter.UseGenesisForTests(Genesis);

        public void Dispose()
        {
            (Globals.EvidenceRecordHeight, Globals.SlashableMessageV2Height, Globals.ReleaseProofHeight) = _prior;
            Globals.SlashDigestCarriedSlashed = _priorCarried;
            ConsensusMessageFormatter.ForgetGenesisForTests();
        }

        private static string Sha256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

        [Fact]
        public void TheAmount_HasOneSpelling_WhateverItsScaleOrTheCulture()
        {
            var prior = Thread.CurrentThread.CurrentCulture;
            try
            {
                foreach (var culture in new[] { CultureInfo.InvariantCulture, new CultureInfo("de-DE"), new CultureInfo("fr-FR") })
                {
                    Thread.CurrentThread.CurrentCulture = culture;
                    Assert.Equal("0", SlashDigest.AmountSpelling(0M));
                    Assert.Equal("0", SlashDigest.AmountSpelling(0.000M));
                    Assert.Equal("5000", SlashDigest.AmountSpelling(5000M));
                    Assert.Equal("5000", SlashDigest.AmountSpelling(5000.00M));
                    Assert.Equal("0.5", SlashDigest.AmountSpelling(0.50M));
                    Assert.Equal("1234.00000001", SlashDigest.AmountSpelling(1234.000000010M));
                    Assert.Equal("1000000", SlashDigest.AmountSpelling(1_000_000M));
                    Assert.Equal("0.0000000000000000000000000001", SlashDigest.AmountSpelling(0.0000000000000000000000000001M));
                    Assert.Equal("79228162514264337593543950335", SlashDigest.AmountSpelling(decimal.MaxValue));
                }
            }
            finally { Thread.CurrentThread.CurrentCulture = prior; }
            Assert.Throws<ArgumentOutOfRangeException>(() => SlashDigest.AmountSpelling(-1M));
        }

        /// <summary>Golden vectors: D_k = SHA256(hex(D_{k−1}) | kind | address | height | amount), UTF-8, lower-case hex.</summary>
        [Fact]
        public void EachStep_HashesThePreviousDigestAndTheEntry_GoldenVectors()
        {
            var zero = new string('0', 64);
            var d1 = SlashDigest.Next(zero, SlashingEvidence.AttestationKind, "xAddr", 100, 5000.00M);
            Assert.Equal("9bbd383383d42ef9e3d5ed7a5c080b0217c492b134917bbaeea6190e7194a36f", d1);
            Assert.Equal("fd575cbba5a9b0b57dd27c4cc7562d64ff16b82126b58707d69fc66245d7ae66", SlashDigest.Next(d1, SlashingEvidence.ElectionKind, "xOther", 101, 0M));
            Assert.Equal("1c8b3e9c11416437beda7dcc1e08b793714c7f14d4b26c666cf6bed8e2485149", SlashDigest.Next(d1, SlashDigest.CorrectionKind, "xAddr", 102, 1234.00000001M));
            // Every field moves it.
            var variants = new[]
            {
                SlashDigest.Next(d1, SlashingEvidence.AttestationKind, "xAddr", 100, 5000M),
                SlashDigest.Next(zero, SlashingEvidence.ElectionKind, "xAddr", 100, 5000M),
                SlashDigest.Next(zero, SlashingEvidence.AttestationKind, "xAdds", 100, 5000M),
                SlashDigest.Next(zero, SlashingEvidence.AttestationKind, "xAddr", 101, 5000M),
                SlashDigest.Next(zero, SlashingEvidence.AttestationKind, "xAddr", 100, 0M),
            };
            Assert.Equal(variants.Length + 1, variants.Append(d1).Distinct().Count());
        }

        /// <summary>D_0 names the chain (network and genesis, no epoch) and the carried slashed addresses, sorted: empty on every network.</summary>
        [Fact]
        public void TheStart_NamesTheChainAndTheCarriedSlashedList_Sorted()
        {
            Assert.Empty(SlashDigest.CarriedSlashedAddresses);
            Assert.Equal(Sha256Hex($"VFX_SLASH_DIGEST_V1|{ConsensusMessageFormatter.ChainId}|"), SlashDigest.Initial());
            Assert.EndsWith(":" + Genesis, ConsensusMessageFormatter.ChainId);
            var empty = SlashDigest.Initial();

            Globals.SlashDigestCarriedSlashed = new[] { "xZed", "xAlpha", "xBeta" };
            Assert.Equal(Sha256Hex($"VFX_SLASH_DIGEST_V1|{ConsensusMessageFormatter.ChainId}|xAlpha,xBeta,xZed"), SlashDigest.Initial());
            Assert.NotEqual(empty, SlashDigest.Initial());
            var sorted = SlashDigest.Initial();
            Globals.SlashDigestCarriedSlashed = new[] { "xBeta", "xZed", "xAlpha" };
            Assert.Equal(sorted, SlashDigest.Initial());
        }

        private static AttestationV2Fields Text(string digest, string block = "", long time = 1_000) => new(
            $"mainnet:{Genesis}:0", 500, block == "" ? new string('b', 64) : block, "xProducer", new string('a', 64), time, new string('c', 64), new List<GaveUpEntry>(), digest);

        private static AttestationV2Expected Expected(string? digest) => new($"mainnet:{Genesis}:0", 500, new string('b', 64), "xProducer", new string('a', 64), 1_000, new string('c', 64), digest);

        /// <summary>
        /// The digest a verifier holds is compared exactly: '-' below the evidence height, its own as of the parent from it.
        /// A verifier without the parent's state (the probe) takes any digest but '-' from the height. Every other field is
        /// still compared.
        /// </summary>
        [Fact]
        public void AText_NamesTheBlock_OnlyWithTheDigestTheVerifierHolds()
        {
            var mine = new string('d', 64);
            var other = new string('e', 64);
            Assert.True(AttestationV2.Names(Text(AttestationV2.None), Expected(AttestationV2.None)));
            Assert.False(AttestationV2.Names(Text(mine), Expected(AttestationV2.None)));
            Assert.True(AttestationV2.Names(Text(mine), Expected(mine)));
            Assert.False(AttestationV2.Names(Text(other), Expected(mine)));
            Assert.False(AttestationV2.Names(Text(AttestationV2.None), Expected(mine)));
            Assert.True(AttestationV2.Names(Text(other), Expected(null)));
            Assert.False(AttestationV2.Names(Text(AttestationV2.None), Expected(null)));
            Assert.False(AttestationV2.Names(Text(mine, block: new string('f', 64)), Expected(mine)));
            // The default is the form below the evidence height: '-'.
            Assert.Equal(AttestationV2.None, new AttestationV2Expected("c", 1, "b", "w", "p", 1, "-").Digest);

            // The probe: '-' below the evidence height, any digest from it.
            Globals.EvidenceRecordHeight = 600;
            var header = new Block { Height = 500, Hash = new string('b', 64), PrevHash = new string('a', 64), Validator = "xProducer" };
            Assert.Equal(AttestationV2.None, AttestationV2.ExpectedForProbe(header).Digest);
            Globals.EvidenceRecordHeight = 500;
            Assert.Null(AttestationV2.ExpectedForProbe(header).Digest);
        }

        /// <summary>A release proof's witnesses prove the block given up whatever digest they carry: their digest is never read.</summary>
        [Fact]
        public void AWitnessesDigest_IsNeverRead()
        {
            Globals.SlashableMessageV2Height = 0;
            Globals.ReleaseProofHeight = 0;
            Globals.EvidenceRecordHeight = 0;
            var keys = Enumerable.Range(0, 3).Select(_ =>
            {
                var key = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                return (Key: key, Pub: pub, Address: AccountData.GetHumanAddress(pub));
            }).ToList();
            var members = keys.Select(k => k.Address).ToHashSet(StringComparer.Ordinal);
            var judges = new ReleaseProof.Judges(members, members, 2);
            var chain = $"mainnet:{Genesis}:0";
            var givenUp = new GaveUpEntry(new string('1', 64), 1_000);
            AttestationWitness Witness(int i, string digest)
            {
                var text = AttestationV2.Build(new AttestationV2Fields(chain, 500, new string('2', 64), "xProducer", new string('a', 64), 1_001, new string('c', 64), new List<GaveUpEntry>(), digest));
                return new AttestationWitness { CasterAddress = keys[i].Address, Text = text, Signature = SignatureService.CreateSignature(text, keys[i].Key, keys[i].Pub) };
            }
            var witnesses = new[] { Witness(1, new string('d', 64)), Witness(2, AttestationV2.None) };
            Assert.True(ReleaseProof.CheckEntry(chain, 500, keys[0].Address, givenUp, witnesses, judges));
            Assert.True(ReleaseProof.CheckEntry(chain, 500, keys[0].Address, givenUp, new[] { Witness(1, new string('e', 64)), Witness(2, new string('f', 64)) }, judges));
            Assert.False(ReleaseProof.CheckEntry(chain, 500, keys[0].Address, givenUp, new[] { Witness(1, new string('e', 64)) }, judges));
        }
    }
}
