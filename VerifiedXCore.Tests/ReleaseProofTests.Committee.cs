using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Who judges a release proof, and where a proof is kept: rule D spec 7.2 tests 4 (a committee change at the height
    /// below) and 10 (the election probe's trim), the judges failing closed when the block's attestors are not its record's
    /// members, a held answer counted only from a member the block's certificate counts, and the attestation store keeping
    /// a copy whose proof passes over one handed in first whose proof does not.
    /// </summary>
    public partial class ReleaseProofTests
    {
        /// <summary>
        /// Spec 7.2 test 4: the block at h-1 carries a promotion from three members to four. The committee field, the record
        /// and the quorum of a block at h are the new record's (q goes from 2 to 3), and a claim at h-1 never reaches h: the
        /// caster that signed at h-1 signs at h naming nothing. A re-sign at h is proven by three of the new record's members;
        /// two (the old quorum) do not prove it.
        /// </summary>
        [Fact]
        public async Task ACommitteeChangeAtTheHeightBelow_IsTheCommitteeOfTheNext_AndAClaimThereNeverReachesIt()
        {
            await StartTheChain(3);
            InsertAccounts();
            var added = Casters[3];
            var self = _members[0];
            var promotion = Next(_anchor, _members.Append(added), "Promotion", added.Address, Tip + 1);
            var carrier = NextBlock(null, new List<CasterMembershipRecord> { promotion });
            var signed = new List<SignedText>();
            var mine = SignAs(self, carrier, signed)!;
            Assert.Equal(Committee, Parsed(mine.Text).Committee);
            Certify(carrier, new[] { Entry(self, mine.Text), Entry(_members[1], Says(carrier)) });
            Assert.True(await Take(carrier));

            _members = _members.Append(added).ToList();
            InsertAccounts();
            var field = promotion.RecordHash.ToLowerInvariant();
            var y = At(1);
            var z = At(3);
            Assert.Equal(field, AttestationV2.ExpectedFor(z)!.Committee);
            var judges = Judges(z);
            Assert.Equal(4, judges.Record.Count);
            Assert.True(judges.Countable.SetEquals(judges.Record));
            Assert.Equal(3, judges.Required);

            // The claim at h-1 is not one at h.
            var next = SignAs(self, z, signed)!;
            Assert.Empty(Parsed(next.Text).GaveUp);
            Assert.Equal(field, Parsed(next.Text).Committee);

            var s = _members[1];
            var resign = Says(z, null, new[] { (y.Hash, y.Timestamp) }, committee: field);
            var three = new[] { 0, 2, 3 }.Select(i => Witness(_members[i], Says(z, null, Array.Empty<(string, long)>(), committee: field))).ToList();
            Assert.True(ReleaseProof.Check(Parsed(resign), s.Address, three, judges));
            Assert.False(ReleaseProof.Check(Parsed(resign), s.Address, three.Take(2), judges));

            // Texts under the old committee count for nothing at h; under the new one with the proof, the block is taken.
            Certify(z, new[] { Entry(self, next.Text), Entry(_members[2], Says(z)), Entry(s, Says(z, null, (y, y.Timestamp)), three) });
            Assert.Equal(1, ForkChoiceUtility.CountValidCertWeight(z));
            Certify(z, new[] { Entry(self, next.Text), Entry(_members[2], Says(z, null, Array.Empty<(string, long)>(), committee: field)), Entry(s, resign, three.Take(2).ToList()) });
            Assert.Equal(2, ForkChoiceUtility.CountValidCertWeight(z));
            Certify(z, new[] { Entry(self, next.Text), Entry(_members[2], Says(z, null, Array.Empty<(string, long)>(), committee: field)), Entry(s, resign, three) });
            Assert.Equal(3, ForkChoiceUtility.CountValidCertWeight(z));
            Assert.True(await Take(z));
        }

        /// <summary>
        /// The block's attestors are not its record's members when an elected committee is past its term (none): no named
        /// text is judged then, and the resolver gives no block up, whatever witnesses it holds. Before, every member counted
        /// as against the block without a text and a block was given up on none.
        /// </summary>
        [Fact]
        public async Task AfterAnElectedCommitteesTerm_NoReleaseProofIsJudged_AndNothingIsGivenUp()
        {
            var priorVree = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;
            try
            {
                await StartTheChain(5, lapsedAfterItsBlock: true);
                InsertAccounts();
                var x = At(2);
                var z = At(6);
                Assert.Empty(ConsensusCertificateVerifier.AttestorSetFor(x));
                using (ConsensusCertificateVerifier.JudgingFromV2(x))
                    Assert.Null(ReleaseProof.JudgesFor(x, AttestationV2.ExpectedFor(x)!.Committee));

                var self = _members[0];
                var claims = _members.ToDictionary(m => m.Address, m => (string?)(m == self ? x.Hash : z.Hash), StringComparer.Ordinal);
                var witnesses = _members.Skip(1).Select(m => Witness(m, Says(z))).ToList();
                var (dead, own) = HeldClaimResolver.WitnessedDead(self.Address, claims, new Dictionary<string, VfxBlock> { [x.Hash] = x, [z.Hash] = z },
                    witnesses, x.Height);
                Assert.Empty(dead);
                Assert.Null(own);
                (dead, _) = HeldClaimResolver.WitnessedDead(self.Address, claims, new Dictionary<string, VfxBlock> { [x.Hash] = x, [z.Hash] = z },
                    Array.Empty<AttestationWitness>(), x.Height);
                Assert.Empty(dead);
            }
            finally { Globals.VreeActivationHeight = priorVree; }
        }

        /// <summary>
        /// A held answer is a claim only from a member the block's certificate counts (spec 3.5): an answer with a valid
        /// signature over a text that names the block, from a key outside the block's attestors, proves nothing.
        /// </summary>
        [Fact]
        public async Task AHeldAnswer_FromAKeyTheBlocksCertificateDoesNotCount_ProvesNothing()
        {
            await StartTheChain(4);
            var z = At(2);
            var text = Says(z);
            HeldClaimResolver.Answer From(V m) => new() { Height = z.Height, Hash = z.Hash, Block = z, Text = text, Signature = SignatureService.CreateSignature(text, m.Key, m.Pub) };
            var outsider = Casters[4];
            Assert.DoesNotContain(outsider.Address, ConsensusCertificateVerifier.AttestorSetFor(z));
            Assert.Null(HeldClaimResolver.Proven(outsider.Address, From(outsider), z.Height, Globals.LastBlock));
            Assert.Equal(z.Hash, HeldClaimResolver.Proven(_members[1].Address, From(_members[1]), z.Height, Globals.LastBlock));
        }

        /// <summary>
        /// Spec 7.2 test 10: a certificate longer than an election probe carries (16 entries) goes in the probe with only the
        /// entries that count, through VreeService's own trim; the re-signer's entry keeps its proof, and the probe verifies.
        /// Without the proof the trimmed probe does not.
        /// </summary>
        [Fact]
        public async Task AProbeOfACertificateOverSixteenEntries_KeepsEachKeptEntrysProof_AndVerifies()
        {
            await StartTheChain(5);
            var (_, z) = ReSigned(Proof.Valid);
            var s = _members[0];
            var resign = z.ConsensusCertificate!.Attestations.Single(a => a.CasterAddress == s.Address);
            var proof = resign.Proof!.Select(w => w.Text).ToList();
            var padding = Enumerable.Range(0, 18).Select(_ => Entry(NewKey(), Says(z))).ToList();
            z.ConsensusCertificate.Attestations = padding.Concat(z.ConsensusCertificate.Attestations).ToList();
            Assert.True(z.ConsensusCertificate.Attestations.Count > 16);

            var probe = VreeService.ProbeCertificate(z)!;
            Assert.Equal(Quorum, probe.Attestations.Count);
            Assert.Equal(proof, probe.Attestations.Single(a => a.CasterAddress == s.Address).Proof!.Select(w => w.Text));
            var header = Header(z);
            header.ConsensusCertificate = probe;
            Assert.True(ConsensusCertificateVerifier.HasValidProbeCertificate(header));

            probe.Attestations.Single(a => a.CasterAddress == s.Address).Proof = null;
            Assert.False(ConsensusCertificateVerifier.HasValidProbeCertificate(header));
        }

        /// <summary>
        /// A certificate another caster passed on is kept as received. One longer than a probe carries, with entries that
        /// are empty or name nobody among its padding, goes in the probe with only the entries that count: the caster
        /// that holds it goes on probing, and its seat check reads the certificate too.
        /// </summary>
        [Fact]
        public async Task AProbeOfAPaddedCertificateWithEntriesThatNameNobody_CarriesTheEntriesThatCount()
        {
            await StartTheChain(5);
            var (_, z) = ReSigned(Proof.Valid);
            var counted = z.ConsensusCertificate!.Attestations.Select(a => a.CasterAddress).ToList();
            var padding = Enumerable.Range(0, 18).Select(_ => Entry(NewKey(), Says(z))).ToList();
            padding[3] = null!;
            padding[7] = new CasterAttestation { CasterAddress = null!, Signature = "sig" };
            z.ConsensusCertificate.Attestations = padding.Concat(z.ConsensusCertificate.Attestations).ToList();
            Assert.True(z.ConsensusCertificate.Attestations.Count > 16);

            var probe = VreeService.ProbeCertificate(z)!;

            Assert.Equal(Quorum, probe.Attestations.Count);
            Assert.All(probe.Attestations, a => Assert.Contains(a.CasterAddress, counted));
            var header = Header(z);
            header.ConsensusCertificate = probe;
            Assert.True(ConsensusCertificateVerifier.HasValidProbeCertificate(header));

            // The seat check reads the stored certificate as received: an entry that is empty is nobody's.
            var (active, detail) = CasterSeatService.ChainAbsence(_members[0].Address, z.Height, _ => z, 0, 60);
            Assert.True(active, detail);
        }

        /// <summary>
        /// The witnesses an entry carries are not signed, so whoever holds a re-signer's text can hand it in first with a proof
        /// that proves nothing. Where the block is in hand, the copy with a proof that passes replaces it, and is what the
        /// store serves; a later copy that does not pass changes nothing. Without the block, or below ReleaseProofHeight
        /// (no proof is read there), the first copy stays as before.
        /// </summary>
        [Fact]
        public async Task ACopyOfAReSignWhoseProofPasses_ReplacesOneHandedInFirstWhoseProofDoesNot()
        {
            await StartTheChain(5);
            var (_, z) = ReSigned(Proof.Valid);
            var s = _members[0];
            var resign = z.ConsensusCertificate!.Attestations.Single(a => a.CasterAddress == s.Address);
            ActionResult<string> Submit(List<AttestationWitness>? proof) => Route().SubmitAttestation(new SubmitAttestationRequest
            {
                BlockHeight = z.Height, BlockHash = z.Hash, WinnerAddress = z.Validator, PrevHash = z.PrevHash,
                CasterAddress = s.Address, Signature = resign.Signature, Text = resign.Text, Proof = proof,
            });
            List<AttestationWitness>? Served() => ConsensusAttestationStore.GetForHeight(z.Height, z.Hash).Single(a => a.CasterAddress == s.Address).Proof;
            var good = resign.Proof!;
            var junk = good.Take(Quorum - 1).ToList();

            // Not in hand: the first copy stays.
            Assert.IsType<OkResult>(Submit(junk).Result);
            Assert.IsType<ConflictObjectResult>(Submit(good).Result);
            Assert.Equal(junk.Count, Served()!.Count);

            // In hand (staged): the copy that passes replaces it; one that does not, after it, changes nothing.
            Assert.True(BlockStaging.TryStageGossip(Relayed(z), "10.0.0.9"));
            Assert.IsType<OkResult>(Submit(good).Result);
            Assert.Equal(good.Select(w => w.Text), Served()!.Select(w => w.Text));
            Assert.IsType<ConflictObjectResult>(Submit(junk).Result);
            Assert.Equal(good.Count, Served()!.Count);

            // Below the gate no proof is read: the first copy stays.
            ConsensusAttestationStore.Prune(long.MaxValue);
            Globals.ReleaseProofHeight = z.Height + 1;
            Assert.IsType<OkResult>(Submit(junk).Result);
            Assert.IsType<ConflictObjectResult>(Submit(good).Result);
            Assert.Equal(junk.Count, Served()!.Count);
        }
    }
}
