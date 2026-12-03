using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block's certificate is not covered by its hash, so any peer can add entries to it. The attach and completion
    /// paths count only the attestations in it that verify from committee members: a certificate padded with entries
    /// from made-up keys is neither taken as complete nor kept from being completed, and a padded answer costs one
    /// signature check per committee member at most.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CertificateCountsWhatVerifiesTests : IDisposable
    {
        private const long Height = 50;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorCertEnforce = Globals.CertEnforceHeight;
        private readonly ConcurrentBag<Peers> _priorBag = Globals.BlockCasters;
        private readonly bool _priorIsCaster = Globals.IsBlockCaster;
        private readonly List<(PrivateKey Key, string Pub, string Address)> _members = new();

        public CertificateCountsWhatVerifiesTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"cert_counts_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            CasterMembershipStore.InvalidateCache();
            Globals.CertEnforceHeight = 1;
            Globals.IsBlockCaster = false;
            Globals.LastBlock = new Block { Height = Height - 1, Timestamp = TimeUtil.GetTime() };
            Globals.BlockCasters = new ConcurrentBag<Peers>();
            for (var i = 0; i < 3; i++)
            {
                var m = NewKey();
                _members.Add(m);
                Globals.BlockCasters.Add(new Peers { ValidatorAddress = m.Address, PeerIP = "" });
            }
        }

        public void Dispose()
        {
            Globals.LastBlock = _priorLastBlock;
            Globals.CertEnforceHeight = _priorCertEnforce;
            Globals.BlockCasters = _priorBag;
            Globals.IsBlockCaster = _priorIsCaster;
            CasterMembershipStore.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static Block NewBlock() => new()
        {
            Height = Height, Version = ConsensusCertificateRules.MinBlockVersion, Hash = new string('a', 64), PrevHash = new string('b', 64),
            Validator = "xProducer", Timestamp = TimeUtil.GetTime(),
        };

        private static CasterAttestation Signed(Block block, (PrivateKey Key, string Pub, string Address) by) => new()
        {
            CasterAddress = by.Address, Timestamp = TimeUtil.GetTime(),
            Signature = SignatureService.CreateSignature(
                ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash), by.Key, by.Pub),
        };

        private static ConsensusCertificate Cert(Block block, IEnumerable<CasterAttestation> entries) => new()
        {
            BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash, Attestations = entries.ToList(),
        };

        /// <summary>Entries signed, validly, by keys that are not on the committee: as many as the committee has members and more.</summary>
        private static List<CasterAttestation> MadeUp(Block block, int count) =>
            Enumerable.Range(0, count).Select(_ => Signed(block, NewKey())).ToList();

        [Fact]
        public void APaddedCertificate_IsNotTakenAsComplete_AndIsCompletedFromTheAttestationsThisNodeHolds()
        {
            var block = NewBlock();
            block.ConsensusCertificate = Cert(block, MadeUp(block, 10));
            Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(block));

            foreach (var m in _members)
                Assert.True(ConsensusAttestationStore.TryAdd(Height, m.Address, Signed(block, m), out _));

            ConsensusCertificateHelper.TryCompleteCertificateAsync(block).GetAwaiter().GetResult();

            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(block));
            Assert.All(block.ConsensusCertificate!.Attestations, a => Assert.Contains(a.CasterAddress, _members.Select(m => m.Address)));
        }

        [Fact]
        public void APaddedCertificate_DoesNotMakeAttachingReportACertifiedBlock()
        {
            var block = NewBlock();
            block.ConsensusCertificate = Cert(block, MadeUp(block, 10));
            Assert.False(ConsensusCertificateHelper.TryAttachCertificateAsync(block).GetAwaiter().GetResult());

            var real = NewBlock();
            real.ConsensusCertificate = Cert(real, _members.Select(m => Signed(real, m)));
            Assert.True(ConsensusCertificateHelper.TryAttachCertificateAsync(real).GetAwaiter().GetResult());
        }

        [Fact]
        public void ACommitteeMembersEntries_CostOneCheckEach_AndRepeatsAndStrangersCountForNothing()
        {
            var block = NewBlock();
            var attestors = _members.Select(m => m.Address).ToHashSet(StringComparer.Ordinal);
            var msg = ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash);

            // A member's first entry is the one looked at: a bad one ahead of its good one counts for nothing in that list.
            var bad = new CasterAttestation { CasterAddress = _members[0].Address, Signature = Signed(NewBlock(), NewKey()).Signature };
            var list = new List<CasterAttestation> { bad, Signed(block, _members[0]), new() { CasterAddress = "", Signature = "x" } };
            list.AddRange(MadeUp(block, 5));
            list.Add(Signed(block, _members[1]));
            list.Add(Signed(block, _members[1]));

            var counted = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            ConsensusCertificateVerifier.CountAttestations(list, attestors, msg, 3, counted);
            Assert.Equal(new[] { _members[1].Address }, counted.Keys.ToArray());

            // Another list (another peer's answer) is looked at afresh, and reading stops once enough are counted.
            ConsensusCertificateVerifier.CountAttestations(new[] { Signed(block, _members[0]), Signed(block, _members[2]) }, attestors, msg, 2, counted);
            Assert.Equal(2, counted.Count);
            Assert.Contains(_members[0].Address, counted.Keys);
        }
    }
}
