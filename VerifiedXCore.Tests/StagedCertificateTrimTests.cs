using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block's certificate is not covered by its hash, so a peer answering a block request can pad it. A block staged
    /// from a peer keeps only entries that could count, one per address and at most a fixed number: a copy padded with
    /// hundreds of thousands of empty entries is staged small enough to store, with its real attestations as they were.
    /// </summary>
    [Collection("DbContextSequential")]
    public class StagedCertificateTrimTests : IDisposable
    {
        private const long Height = 9_000_123;

        public void Dispose() => BlockDownloadService.BlockDict.TryRemove(Height, out _);

        private static Block BlockWith(List<CasterAttestation> entries) => new()
        {
            Height = Height, Hash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), PrevHash = new string('b', 64),
            Validator = "xProducer", Timestamp = TimeUtil.GetTime(), MerkleRoot = "", Transactions = new List<Transaction>(),
            ConsensusCertificate = new ConsensusCertificate { BlockHeight = Height, Attestations = entries },
        };

        private static List<CasterAttestation> Real() => Enumerable.Range(0, 3)
            .Select(i => new CasterAttestation { CasterAddress = $"xCaster{i}", Signature = $"sig{i}", Timestamp = 1 }).ToList();

        private static int CertificateBytes(Block block) => Newtonsoft.Json.JsonConvert.SerializeObject(block.ConsensusCertificate).Length;

        private static Block? Staged(string hash) =>
            BlockDownloadService.BlockDict.TryGetValue(Height, out var list) ? list.Select(b => b.block).FirstOrDefault(b => b?.Hash == hash) : null;

        [Fact]
        public void ARequestedBlockPaddedWithEmptyEntries_IsStagedWithItsRealAttestationsOnly()
        {
            var entries = Real();
            entries.AddRange(Enumerable.Range(0, 290_000).Select(_ => new CasterAttestation()));
            var block = BlockWith(entries);
            Assert.True(CertificateBytes(block) > 10_000_000);

            Assert.True(BlockStaging.Stage(block, "10.0.0.9"));

            var staged = Staged(block.Hash)!;
            Assert.Equal(Real().Select(a => a.CasterAddress), staged.ConsensusCertificate!.Attestations.Select(a => a.CasterAddress));
            Assert.True(CertificateBytes(staged) < 4 * 1024);
        }

        [Fact]
        public void AnEntryLongerThanAnAddressOrASignatureCanBe_IsCut()
        {
            var entries = Real();
            entries.Add(new CasterAttestation { CasterAddress = "xStranger", Signature = new string('s', 20_000_000) });
            entries.Add(new CasterAttestation { CasterAddress = new string('a', 20_000_000), Signature = "s" });
            var block = BlockWith(entries);

            Assert.True(BlockStaging.Stage(block, "10.0.0.9"));

            var staged = Staged(block.Hash)!;
            Assert.Equal(Real().Select(a => a.CasterAddress), staged.ConsensusCertificate!.Attestations.Select(a => a.CasterAddress));
            Assert.True(CertificateBytes(staged) < 4 * 1024);
        }

        [Fact]
        public void RepeatsAndStrangersBeyondTheLimit_AreCut_AndAnHonestCertificateIsLeftAsItIs()
        {
            var entries = Real();
            entries.AddRange(Enumerable.Range(0, 1_000).Select(_ => new CasterAttestation { CasterAddress = "xCaster0", Signature = "again" }));
            entries.AddRange(Enumerable.Range(0, 1_000).Select(i => new CasterAttestation { CasterAddress = $"xStranger{i}", Signature = "s" }));
            var padded = BlockWith(entries);
            BlockStaging.TrimCertificate(padded);
            Assert.Equal(BlockStaging.MaxCertificateEntries, padded.ConsensusCertificate!.Attestations.Count);
            Assert.Equal(padded.ConsensusCertificate.Attestations.Count, padded.ConsensusCertificate.Attestations.Select(a => a.CasterAddress).Distinct().Count());
            Assert.Equal(Real().Select(a => a.CasterAddress), padded.ConsensusCertificate.Attestations.Take(3).Select(a => a.CasterAddress));

            var honest = BlockWith(Real());
            var before = honest.ConsensusCertificate!.Attestations;
            BlockStaging.TrimCertificate(honest);
            Assert.Same(before, honest.ConsensusCertificate.Attestations);
        }
    }
}
