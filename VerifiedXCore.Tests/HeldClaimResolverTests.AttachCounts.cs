using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The certificate a caster builds (the attach, after signing, and the top-up) holds only entries counted as its verifier
    /// counts them. From Globals.SlashableMessageV2Height this node's own entry is counted as a peer's is, so the attach never
    /// reports a quorum the block's validation would refuse. Below that height every entry is kept without a text or
    /// witnesses, whatever a peer's answer carried.
    /// </summary>
    public partial class HeldClaimResolverTests
    {
        private static readonly string OtherCommittee = new('3', 64);

        /// <summary>Caster <paramref name="i"/>'s V2 entry for <paramref name="b"/>, naming <paramref name="committee"/>.</summary>
        private CasterAttestation V2Entry(int i, Block b, string committee = AttestationV2.None)
        {
            var text = AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(b.Height), b.Height, b.Hash, b.Validator, b.PrevHash,
                b.Timestamp, committee, new List<GaveUpEntry>(), AttestationV2.None));
            return new CasterAttestation { CasterAddress = _casters[i].Address, Signature = SignatureService.CreateSignature(text, _casters[i].Key, _casters[i].Pub), Text = text };
        }

        private void PeersServe(Block b, System.Func<int, CasterAttestation> entry, params int[] peers)
        {
            _storedByIp.Clear();
            foreach (var i in peers)
                _storedByIp[_casters[i].Ip] = new List<CasterAttestation> { entry(i) };
        }

        /// <summary>A block whose certificate this node judges: certificates are required at its height.</summary>
        private static System.IDisposable CertificatesRequired() => new GlobalRestore(() => Globals.CertEnforceHeight, v => Globals.CertEnforceHeight = v, H);

        private sealed class GlobalRestore : System.IDisposable
        {
            private readonly long _prior;
            private readonly System.Action<long> _set;
            public GlobalRestore(System.Func<long> get, System.Action<long> set, long value) { _prior = get(); _set = set; set(value); }
            public void Dispose() => _set(_prior);
        }

        [Fact]
        public async Task AtTheV2Height_TheAttach_CountsItsOwnSignatureAndThePeersAlike()
        {
            using var state = new SigningRecordState();
            using var gate = AtTheV2Height();
            using var required = CertificatesRequired();
            AttestationGuard.ResetForTests();
            ConsensusAttestationStore.Prune(long.MaxValue);
            var a = NextBlock(3, 1_000);
            PeersServe(a, i => V2Entry(i, a), 1, 2);

            Assert.True(await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1));
            Assert.Equal(new[] { 0, 1, 2 }.Select(i => _casters[i].Address).OrderBy(x => x), a.ConsensusCertificate!.Attestations.Select(e => e.CasterAddress).OrderBy(x => x));
            Assert.All(a.ConsensusCertificate.Attestations, e => Assert.True(AttestationV2.TryParse(e.Text, out _)));
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(a));
        }

        /// <summary>
        /// This node's stored text for a block names it otherwise than the block's verifier reads it (here, another committee
        /// field, as a text signed before the block's committee changed would). With two peers that is not a quorum, and the
        /// attach says so; with three it is, without this node's entry.
        /// </summary>
        [Fact]
        public async Task AtTheV2Height_AStoredTextThatDoesNotNameTheBlockAsItsVerifierReadsIt_IsNotCountedByTheAttach()
        {
            using var state = new SigningRecordState();
            using var gate = AtTheV2Height();
            using var required = CertificatesRequired();
            var store = AttestationGuard.ResetForTests();
            ConsensusAttestationStore.Prune(long.MaxValue);
            var a = NextBlock(3, 1_000);
            var mine = V2Entry(0, a, OtherCommittee);
            Assert.True(store.Save(new AttestationGuard.SignedHeight
            {
                Id = H, Hash = a.Hash, Timestamp = a.Timestamp,
                Claims = new List<AttestationGuard.Claim> { new() { Hash = a.Hash, Time = a.Timestamp, PrevHash = a.PrevHash, Committee = OtherCommittee, Text = mine.Text!, Signature = mine.Signature } },
            }, replace: false));
            Assert.Equal(mine.Text, AttestationGuard.SignFor(a, out _)!.Text);

            PeersServe(a, i => V2Entry(i, a), 1, 2);
            Assert.False(await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1));
            Assert.Null(a.ConsensusCertificate);

            PeersServe(a, i => V2Entry(i, a), 1, 2, 3);
            Assert.True(await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1));
            Assert.DoesNotContain(_casters[0].Address, a.ConsensusCertificate!.Attestations.Select(e => e.CasterAddress));
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(a));
        }

        /// <summary>
        /// Below the V2 height a peer's answer can carry a text and witnesses beside a good V1 signature: the certificate the
        /// attach and the top-up build keeps neither, so it is written as before.
        /// </summary>
        [Fact]
        public async Task BelowTheV2Height_TheAttachAndTheTopUp_KeepNoTextOrWitnessesFromAPeersAnswer()
        {
            using var state = new SigningRecordState();
            using var required = CertificatesRequired();
            AttestationGuard.ResetForTests();
            ConsensusAttestationStore.Prune(long.MaxValue);
            Assert.False(ConsensusMessageFormatter.NamesTheChainAt(H));
            var a = NextBlock(3, 1_000);
            CasterAttestation Padded(int i) => new()
            {
                CasterAddress = _casters[i].Address, Signature = SignedBy(i, a), Text = new string('x', 50_000),
                Proof = Enumerable.Range(0, 200).Select(k => new AttestationWitness { CasterAddress = _casters[i].Address, Text = new string('y', 1_000), Signature = $"w{k}" }).ToList(),
            };
            PeersServe(a, Padded, 1, 2, 3, 4);

            Assert.True(await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1));
            Assert.True(a.ConsensusCertificate!.Attestations.Count >= 3);
            Assert.All(a.ConsensusCertificate.Attestations, e => Assert.True(e.Text == null && e.Proof == null));

            var topped = NextBlock(3, 1_000);
            Assert.Equal(a.Hash, topped.Hash);
            ConsensusAttestationStore.Prune(long.MaxValue);   // only the peers' answers to complete it from
            await ConsensusCertificateHelper.TryCompleteCertificateAsync(topped);
            Assert.True(topped.ConsensusCertificate!.Attestations.Count >= 3);
            Assert.All(topped.ConsensusCertificate.Attestations, e => Assert.True(e.Text == null && e.Proof == null));
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(topped));
        }
    }
}
