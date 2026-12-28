using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The release proof (rule D spec 3.2 and 3.3). From Globals.ReleaseProofHeight a certificate entry whose text names blocks
    /// its signer gave up at the height counts only when the witnesses it carries prove each of them can never be certified:
    /// texts of other countable members of the block's committee record, signed at the height on this chain, for another
    /// block made at the given-up block's time or later, that do not name it; members the certificate does not count are
    /// against it without a text. Below the height such an entry counts as it is (the fallback). Every path that counts a
    /// certificate agrees, a proof counts the same before and after a certificate keeps it, the guard signs a re-sign only
    /// when its certificate would count it, and a caster gives its block up only on witnesses that pass the same check.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class ReleaseProofTests : MembershipChainTestBase
    {
        private readonly long _priorV2 = Globals.SlashableMessageV2Height;
        private readonly long _priorProof = Globals.ReleaseProofHeight;
        private CasterMembershipRecord _anchor = null!;
        private List<V> _members = new();
        private long _base;
        private long _baseHeight = -1;
        private int _variant;

        public ReleaseProofTests()
        {
            ConsensusMessageFormatter.UseGenesisForTests(new string('5', 64));
            ConsensusAttestationStore.Prune(long.MaxValue);   // attestations other tests left at these heights
        }

        public override void Dispose()
        {
            Globals.SlashableMessageV2Height = _priorV2;
            Globals.ReleaseProofHeight = _priorProof;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            AttestationGuard.ResetForTests();
            SigningRecord.ResetForTests();
            base.Dispose();
        }

        /// <summary>The membership chain started from a record of <paramref name="size"/> casters; V2 texts and the release proof from the next height.</summary>
        private async Task StartTheChain(int size, bool lapsedAfterItsBlock = false)
        {
            await Start();
            _members = Casters.Take(size).ToList();
            _anchor = Record(3, 50, "prev", _members, "Promotion", _members.Last().Address);
            if (lapsedAfterItsBlock)
            {
                // An elected committee whose term (and handover) ends with the block that starts the chain.
                _anchor.ChangeType = VreeElection.EmergencyElectionChangeType;
                _anchor.ChangedAddress = "";
                _anchor.LapseHeight = Tip + 1 - VreeElection.HandoverBlocks;
                _anchor.RecordHash = CasterMembershipStore.ComputeRecordHash(_anchor);
            }
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
            Globals.BlockCasters = new ConcurrentBag<Peers>(_members.Select(m => new Peers { ValidatorAddress = m.Address, PeerIP = "" }));
            Globals.CertEnforceHeight = Tip + 1;
            Globals.SlashableMessageV2Height = Tip + 1;
            Globals.ReleaseProofHeight = Tip + 1;
            AttestationGuard.ResetForTests();
        }

        private static async Task<bool> Take(VfxBlock block) => await BlockValidatorService.ValidateBlock(Relayed(block), false);

        private int Quorum => ConsensusQuorum.Required(_members.Count);

        private string Committee => _anchor.RecordHash.ToLowerInvariant();

        /// <summary>
        /// A block on the tip made <paramref name="offset"/> seconds after a base fixed for its height. With
        /// <paramref name="variant"/> it differs from any other made at that time (by a field block validation would refuse).
        /// </summary>
        private VfxBlock At(long offset, bool variant = false)
        {
            var b = NextBlock(null, null);
            if (_baseHeight != b.Height) (_base, _baseHeight) = (Math.Max(b.Timestamp, Globals.LastBlock.Timestamp), b.Height);
            b.Timestamp = _base + offset;
            if (variant) b.ValidatorAnswer += "-" + (++_variant);
            b.Hash = b.GetBlockHash();
            b.ValidatorSignature = SignatureService.CreateSignature(b.Hash, Producer.Key, Producer.Pub);
            Assert.True(AttestationGuard.TimeIsBound(b));
            return b;
        }

        /// <summary>The V2 text of <paramref name="b"/> under the chain's committee, at its time unless another is named, naming <paramref name="gaveUp"/>.</summary>
        private string Says(VfxBlock b, long? time = null, params (VfxBlock Block, long Time)[] gaveUp) => Says(b, time, gaveUp.Select(g => (g.Block.Hash, g.Time)));

        private string Says(VfxBlock b, long? time, IEnumerable<(string Hash, long Time)> gaveUp, string? chain = null, long? height = null, string? committee = null) =>
            AttestationV2.Build(new AttestationV2Fields(chain ?? ConsensusMessageFormatter.ChainIdAt(b.Height), height ?? b.Height, b.Hash, b.Validator, b.PrevHash,
                time ?? b.Timestamp, committee ?? Committee, gaveUp.Select(g => new GaveUpEntry(g.Hash, g.Time)).OrderBy(e => e.Hash, StringComparer.Ordinal).ToList(), AttestationV2.None));

        private static AttestationWitness Witness(V m, string text, V? signedBy = null) =>
            new() { CasterAddress = m.Address, Text = text, Signature = SignatureService.CreateSignature(text, (signedBy ?? m).Key, (signedBy ?? m).Pub) };

        private static CasterAttestation Entry(V m, string text, List<AttestationWitness>? proof = null) =>
            new() { CasterAddress = m.Address, Signature = SignatureService.CreateSignature(text, m.Key, m.Pub), Timestamp = TimeUtil.GetTime(), Text = text, Proof = proof };

        private static void Certify(VfxBlock b, IEnumerable<CasterAttestation> entries) => b.ConsensusCertificate = new ConsensusCertificate
        {
            BlockHeight = b.Height, BlockHash = b.Hash, WinnerAddress = b.Validator, PrevHash = b.PrevHash, Attestations = entries.ToList(),
        };

        private static AttestationV2Fields Parsed(string? text)
        {
            Assert.True(AttestationV2.TryParse(text, out var f));
            return f!;
        }

        private static ValidatorController Route() => new() { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        private static VfxBlock Header(VfxBlock b) => new()
        {
            Height = b.Height, Hash = b.Hash, PrevHash = b.PrevHash, Validator = b.Validator, Version = b.Version, ConsensusCertificate = b.ConsensusCertificate,
        };

        /// <summary>
        /// The count each path that counts a certificate gives <paramref name="b"/>'s: exact where the path counts every
        /// entry, else its verdict as the quorum or one short. Block validation goes last, as it commits the block.
        /// </summary>
        private async Task<Dictionary<string, int>> CountsOnEveryPath(VfxBlock b)
        {
            var q = Quorum;
            int Verdict(bool ok) => ok ? q : q - 1;
            var entries = b.ConsensusCertificate!.Attestations;
            var counts = new Dictionary<string, int>
            {
                ["fork choice weight"] = ForkChoiceUtility.CountValidCertWeight(b),
                ["election probe"] = Verdict(ConsensusCertificateVerifier.HasValidProbeCertificate(Header(b))),
                ["VerifyOrNotRequired"] = Verdict(ConsensusCertificateVerifier.VerifyOrNotRequired(b)),
                ["attach (carried certificate)"] = Verdict(await ConsensusCertificateHelper.TryAttachCertificateAsync(Relayed(b), b.Validator, maxPollRounds: 0)),
                ["held-claim answers (Proven)"] = entries.Count(a => HeldClaimResolver.Proven(a.CasterAddress,
                    new HeldClaimResolver.Answer { Height = b.Height, Hash = b.Hash, Block = b, Signature = a.Signature, Text = a.Text, Proof = a.Proof }, b.Height, Globals.LastBlock) == b.Hash),
            };
            var trimmed = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            ConsensusCertificateVerifier.CountAttestationsAsAt(b, entries, int.MaxValue, trimmed);
            counts["election probe trim"] = trimmed.Count;

            foreach (var a in entries)
                Route().SubmitAttestation(new SubmitAttestationRequest
                {
                    BlockHeight = b.Height, BlockHash = b.Hash, WinnerAddress = b.Validator, PrevHash = b.PrevHash,
                    CasterAddress = a.CasterAddress, Signature = a.Signature, Text = a.Text, Proof = a.Proof,
                });
            counts["majority poll"] = Verdict(await ConsensusCertificateHelper.TryGetMajorityAttestationsAsync(b, maxPollRounds: 0));
            var topped = Relayed(b);
            topped.ConsensusCertificate = null;
            await ConsensusCertificateHelper.TryCompleteCertificateAsync(topped);
            counts["top-up from the store"] = topped.ConsensusCertificate?.Attestations.Count ?? q - 1;

            counts["block validation"] = Verdict(await Take(b));
            return counts;
        }

        // ── The certificate ─────────────────────────────────────────────────────────────────────────

        public enum Proof
        {
            None, Valid, OneShort,
            /// <summary>The last prover's text names the given-up block (review M-2): it is no prover.</summary>
            WitnessNamesTheGivenUpBlock,
            /// <summary>The re-signer's own text as the last prover.</summary>
            TheResignerItself,
            /// <summary>A text over the given-up block itself.</summary>
            WitnessOfTheGivenUpBlock,
            /// <summary>A block made before the given-up one.</summary>
            OlderBlock,
            /// <summary>Another block made at the given-up block's time: it counts.</summary>
            SameTime,
            NotAMember, ForgedSignature, OtherHeight, OtherChainEpoch,
            /// <summary>Valid, behind three witnesses longer than an entry keeps and 13 that do not prove anything.</summary>
            ValidAfterJunk,
        }

        private static bool Proves(Proof p) => p is Proof.Valid or Proof.SameTime or Proof.ValidAfterJunk;

        /// <summary>
        /// Z's certificate: the re-signer's entry naming X at X's time with <paramref name="kind"/> of proof, and the quorum's
        /// other entries over Z, plain. The provers are members 1 to q; the last is replaced as <paramref name="kind"/> says.
        /// </summary>
        private (VfxBlock X, VfxBlock Z) ReSigned(Proof kind)
        {
            var q = Quorum;
            var x = At(2);
            var z = At(6);
            var s = _members[0];
            var provers = _members.Skip(1).Take(q).ToList();
            var proof = provers.Take(q - 1).Select(m => Witness(m, Says(z))).ToList();
            var last = provers[^1];
            AttestationWitness? lastWitness = kind switch
            {
                Proof.Valid or Proof.ValidAfterJunk => Witness(last, Says(z)),
                Proof.WitnessNamesTheGivenUpBlock => Witness(last, Says(z, null, (x, x.Timestamp))),
                Proof.TheResignerItself => Witness(s, Says(At(4))),
                Proof.WitnessOfTheGivenUpBlock => Witness(last, Says(x)),
                Proof.OlderBlock => Witness(last, Says(At(1))),
                Proof.SameTime => Witness(last, Says(At(2, variant: true))),
                Proof.NotAMember => Witness(NewKey(), Says(z)),
                Proof.ForgedSignature => Witness(last, Says(z), signedBy: s),
                Proof.OtherHeight => Witness(last, Says(z, null, Array.Empty<(string, long)>(), height: z.Height + 1)),
                Proof.OtherChainEpoch => Witness(last, Says(z, null, Array.Empty<(string, long)>(),
                    chain: ConsensusMessageFormatter.ChainIdAt(z.Height)[..ConsensusMessageFormatter.ChainIdAt(z.Height).LastIndexOf(':')] + ":1")),
                _ => null,
            };
            if (lastWitness != null) proof.Add(lastWitness);
            if (kind == Proof.ValidAfterJunk)
            {
                // Three witnesses a certificate does not keep, then as many that prove nothing as leave the provers last in what is read.
                var unkept = Enumerable.Range(0, 3).Select(_ => new AttestationWitness { CasterAddress = provers[0].Address, Text = new string('a', AttestationV2.MaxTextBytes + 1), Signature = "s" });
                var older = Witness(provers[0], Says(At(1)));
                proof = unkept.Concat(Enumerable.Repeat(older, Judges(z).MaxProofItems - proof.Count)).Concat(proof).ToList();
            }
            Certify(z, _members.Skip(1).Take(q - 1).Select(m => Entry(m, Says(z)))
                .Append(Entry(s, Says(z, null, (x, x.Timestamp)), kind == Proof.None ? null : proof)));
            return (x, z);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task FromTheGate_AReSignCounts_OnlyWithAProofThatItsGivenUpBlockCanNeverBeCertified_OnEveryPath(int size)
        {
            await StartTheChain(size);
            foreach (var kind in Enum.GetValues<Proof>())
            {
                ConsensusAttestationStore.Prune(long.MaxValue);
                var (_, z) = ReSigned(kind);
                Assert.True(z.Height >= Globals.ReleaseProofHeight);
                var expected = Proves(kind) ? Quorum : Quorum - 1;
                var counts = await CountsOnEveryPath(z);
                Assert.True(counts.Values.All(c => c == expected),
                    $"{kind}, committee of {size}: expected {expected} on every path, got " + string.Join("; ", counts.Select(kv => $"{kv.Key} {kv.Value}")));
                Assert.Equal(Proves(kind) ? z.Height : z.Height - 1, Tip);
            }
        }

        /// <summary>Below ReleaseProofHeight a named, ordered re-sign counts without a proof, and with one that would not prove it (spec 6).</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(5)]
        public async Task BelowTheGate_ANamedOrderedReSignCountsAsItIs_OnEveryPath(int size)
        {
            await StartTheChain(size);
            foreach (var kind in new[] { Proof.None, Proof.OneShort, Proof.WitnessNamesTheGivenUpBlock })
            {
                Globals.ReleaseProofHeight = Tip + 2;
                ConsensusAttestationStore.Prune(long.MaxValue);
                var (_, z) = ReSigned(kind);
                var counts = await CountsOnEveryPath(z);
                Assert.True(counts.Values.All(c => c == Quorum), $"{kind}, committee of {size}: " + string.Join("; ", counts.Select(kv => $"{kv.Key} {kv.Value}")));
                Assert.Equal(z.Height, Tip);
            }
        }

        /// <summary>
        /// A certificate keeps at most MaxProofWitnesses of an entry's witnesses, less any longer than an entry's fields may be.
        /// The proof is read as kept, so a proof whose provers sit behind such witnesses counts before it is kept (fork choice,
        /// the verifier, on a peer's block as it arrived) and after (staged, validated and stored).
        /// </summary>
        [Fact]
        public async Task AProof_CountsTheSameBeforeAndAfterACertificateKeepsIt()
        {
            await StartTheChain(5);
            var (_, z) = ReSigned(Proof.ValidAfterJunk);
            var resign = z.ConsensusCertificate!.Attestations.Single(a => a.CasterAddress == _members[0].Address);
            Assert.Equal(19, resign.Proof!.Count);
            Assert.True(ReleaseProof.Check(Parsed(resign.Text), resign.CasterAddress, resign.Proof, Judges(z)));
            // As it arrived: the first 16 witnesses read raw would be junk only.
            Assert.Equal(Quorum, ForkChoiceUtility.CountValidCertWeight(z));
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(z));

            var relayed = Relayed(z);
            Assert.True(BlockStaging.TryStageGossip(relayed, "10.0.0.9"));
            var staged = BlockDownloadService.BlockDict[z.Height].Single(x => x.block.Hash == z.Hash).block;
            Assert.Equal(16, staged.ConsensusCertificate!.Attestations.Single(a => a.CasterAddress == _members[0].Address).Proof!.Count);
            Assert.True(await BlockValidatorService.ValidateBlock(staged, false));
            var stored = BlockchainData.GetBlockByHeight(z.Height)!;
            Assert.Equal(Quorum, ForkChoiceUtility.CountValidCertWeight(stored));
        }

        private ReleaseProof.Judges Judges(VfxBlock b)
        {
            using (ConsensusCertificateVerifier.JudgingFromV2(b))
                return ReleaseProof.JudgesFor(b, AttestationV2.ExpectedFor(b)!.Committee)!;
        }

        /// <summary>
        /// Members the certificate does not count (slashed or exited, once a later release takes them out of a certificate's
        /// count) are against every given-up block without a text, and their texts prove nothing (spec 3.2, 7.2 test 8). No
        /// path in this build counts fewer members than the record, so this is the check itself, with five members and q = 3.
        /// </summary>
        [Fact]
        public async Task MembersTheCertificateDoesNotCount_AreAgainstWithoutAText_AndTheirTextsProveNothing()
        {
            await StartTheChain(5);
            var x = At(2);
            var z = At(6);
            var s = _members[0];
            var text = Parsed(Says(z, null, (x, x.Timestamp)));
            var record = _members.Select(m => m.Address).ToHashSet(StringComparer.Ordinal);
            ReleaseProof.Judges Without(params int[] gone) =>
                new(record, _members.Where((_, i) => !gone.Contains(i)).Select(m => m.Address).ToHashSet(StringComparer.Ordinal), 3);
            List<AttestationWitness> By(params int[] who) => who.Select(i => Witness(_members[i], Says(z))).ToList();

            Assert.True(ReleaseProof.Check(text, s.Address, By(1, 2, 3), Without()));
            Assert.False(ReleaseProof.Check(text, s.Address, By(1, 2), Without()));
            // One uncountable: two provers suffice, one does not, and the uncountable member's own text is not a prover.
            Assert.True(ReleaseProof.Check(text, s.Address, By(1, 2), Without(4)));
            Assert.False(ReleaseProof.Check(text, s.Address, By(1), Without(4)));
            Assert.False(ReleaseProof.Check(text, s.Address, By(1, 4), Without(4)));
            // Two uncountable: one prover suffices; none does not.
            Assert.True(ReleaseProof.Check(text, s.Address, By(1), Without(3, 4)));
            Assert.False(ReleaseProof.Check(text, s.Address, By(3, 4), Without(3, 4)));
            // A re-signer outside the record never re-signs; a text naming nothing needs no proof; below the gate none is read.
            Assert.False(ReleaseProof.Check(text, NewKey().Address, By(1, 2, 3), Without()));
            Assert.True(ReleaseProof.Check(Parsed(Says(z)), s.Address, null, null));
            Globals.ReleaseProofHeight = z.Height + 1;
            Assert.True(ReleaseProof.Check(text, s.Address, null, null));
            // Under the committee field '-' a named text never counts, on either side of the gate.
            var dash = Parsed(AttestationV2.Build(text with { Committee = AttestationV2.None }));
            Assert.False(ReleaseProof.Check(dash, s.Address, By(1, 2, 3), Without()));
            Globals.ReleaseProofHeight = z.Height;
            Assert.False(ReleaseProof.Check(dash, s.Address, By(1, 2, 3), Without()));
        }

        // ── Regression traces from the rule D model (review-codex-model-v3.md) ────────────────────

        /// <summary>
        /// review-fable B2, model v3 "B2/D": five members, Byzantine s (member 4). Y, X and Z made at 7, 10 and 12. Members 0
        /// and 1 sign Z; 2 signs Y; 3 and s sign X; s then signs Z naming X at 5, a time X was not made at. Member 2 gives Y up
        /// on 0's and 1's Z and 3's X and signs X naming Y. Both X and Z count from the gate: s's lie about X's time is proven
        /// by texts made after 5. The fork is accountable: s's X and Z texts are slashable (the naming is not valid), and no
        /// honest member's pair is.
        /// </summary>
        [Fact]
        public async Task TheB2Trace_CertifiesBothBlocks_AndOnlyTheLiarIsSlashable()
        {
            await StartTheChain(5);
            InsertAccounts();
            var y = At(7);
            var x = At(10);
            var z = At(12);
            var s = _members[4];
            var signed = new List<SignedText>();
            Assert.NotNull(SignAs(_members[0], z, signed));
            Assert.NotNull(SignAs(_members[1], z, signed));
            Assert.NotNull(SignAs(_members[2], y, signed));
            Assert.NotNull(SignAs(_members[3], x, signed));
            signed.Add(Byzantine(s, x, x.Timestamp));
            var lie = Byzantine(s, z, z.Timestamp, (x.Hash, x.Timestamp - 5));
            signed.Add(lie);

            // Member 2 follows the resolver on what it holds: Y is proven dead, so it gives Y up and signs X.
            Resolve(_members[2], new[] { y, x, z }, signed, Witnesses(signed, 0, 1, 3));
            Assert.True(AttestationGuard.ReleasedAt(y.Height));
            var resign = SignAs(_members[2], x, signed)!;
            Assert.Equal(new[] { new GaveUpEntry(y.Hash, y.Timestamp) }, Parsed(resign.Text).GaveUp);

            Certify(x, new[] { Entry(_members[2], resign.Text, resign.Proof), Entry(_members[3], Says(x)), EntryOf(signed.First(t => t.Signer == s && t.Fields.Block == x.Hash)) });
            Certify(z, new[] { Entry(_members[0], Says(z)), Entry(_members[1], Says(z)),
                EntryOf(lie, new List<AttestationWitness> { WitnessOf(signed, 0, z), WitnessOf(signed, 1, z), WitnessOf(signed, 2, y) }) });
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(x));
            Assert.Equal(3, ForkChoiceUtility.CountValidCertWeight(x));
            Assert.Equal(3, ForkChoiceUtility.CountValidCertWeight(z));
            Assert.True(await Take(z));

            Assert.Equal(new[] { s.Address }, TemporarySlashableSigners(signed));
        }

        /// <summary>
        /// Model v3 "M2-spec": five members, Byzantine s and p (members 3 and 4). Honest 0 signs X; honest 1 and 2 sign the later
        /// Z; s and p sign X and then Z naming X at its time. s's Z entry carries 1's and 2's Z and p's Z as witnesses. p's Z
        /// names X, so it is no prover: from the gate s's entry does not count, Z has two of three, and no path takes it.
        /// Below the gate (the fallback) Z counts, both blocks are certified, and nobody is slashable: the gap the gate closes.
        /// </summary>
        [Fact]
        public async Task TheM2Trace_IsRefusedFromTheGate_AndIsTheUnaccountableForkBelowIt()
        {
            await StartTheChain(5);
            InsertAccounts();
            var x = At(1);
            var z = At(2);
            var (s, p) = (_members[3], _members[4]);
            var signed = new List<SignedText>();
            Assert.NotNull(SignAs(_members[0], x, signed));
            Assert.NotNull(SignAs(_members[1], z, signed));
            Assert.NotNull(SignAs(_members[2], z, signed));
            foreach (var m in new[] { s, p })
            {
                signed.Add(Byzantine(m, x, x.Timestamp));
                signed.Add(Byzantine(m, z, z.Timestamp, (x.Hash, x.Timestamp)));
            }
            Certify(x, new[] { _members[0], s, p }.Select(m => EntryOf(signed.First(t => t.Signer == m && t.Fields.Block == x.Hash))));
            var sOnZ = signed.Single(t => t.Signer == s && t.Fields.Block == z.Hash);
            var pOnZ = signed.Single(t => t.Signer == p && t.Fields.Block == z.Hash);
            Certify(z, new[] { Entry(_members[1], Says(z)), Entry(_members[2], Says(z)),
                EntryOf(sOnZ, new List<AttestationWitness> { WitnessOf(signed, 1, z), WitnessOf(signed, 2, z), new() { CasterAddress = p.Address, Text = pOnZ.Text, Signature = pOnZ.Signature } }) });

            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(x));
            Assert.Equal(2, ForkChoiceUtility.CountValidCertWeight(z));
            Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(z));
            Assert.False(await Take(z));
            Assert.Empty(TemporarySlashableSigners(signed));

            Globals.ReleaseProofHeight = z.Height + 1;
            Assert.Equal(3, ForkChoiceUtility.CountValidCertWeight(z));
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(z));
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(x));
            Assert.Empty(TemporarySlashableSigners(signed));
        }

        // ── The guard ───────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// From the gate the guard signs a later block only when the witnesses kept with the given-up one prove it as the
        /// certificate will (rule D spec 1.6 step 6): none or witnesses that do not suffice, refused; a quorum of them, signed,
        /// and the entry counts. Below the gate it signs without them (unchanged).
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task FromTheGate_TheGuardSignsALaterBlock_OnlyWithAProofItsCertificateCounts(int size)
        {
            await StartTheChain(size);
            InsertAccounts();
            var self = _members[0];
            var x = At(2);
            var y = At(6);
            var signed = new List<SignedText>();
            Assert.NotNull(SignAs(self, x, signed));
            Assert.True(AttestationGuard.Release(x.Height, x.Hash));
            string? why = null;
            Assert.Null(AttestationGuard.SignFor(y, out why));
            Assert.Contains("release proof", why);

            // Late witnesses, one short and one a text that names X: still refused (they are kept only once, so a second claim height).
            var proof = _members.Skip(1).Take(Quorum - 1).Select(m => Witness(m, Says(y))).Append(Witness(_members[Quorum], Says(y, null, (x, x.Timestamp)))).ToList();
            Assert.True(AttestationGuard.Release(x.Height, x.Hash, proof));
            Assert.Null(AttestationGuard.SignFor(y, out why));
            Assert.Contains("release proof", why);

            Globals.ReleaseProofHeight = y.Height + 1;                                         // below the gate: signed as before
            var below = AttestationGuard.SignFor(y, out why);
            Assert.True(below != null, why);
            Assert.Single(Parsed(below!.Text).GaveUp);

            // The next height, from the gate, with a quorum of witnesses kept.
            Certify(y, _members.Take(Quorum).Select(m => m == self ? Entry(m, below.Text, below.Proof) : Entry(m, Says(y))));
            Assert.True(await Take(y));
            Globals.ReleaseProofHeight = Tip + 1;
            var x2 = At(2);
            var y2 = At(6);
            Assert.NotNull(SignAs(self, x2, signed));
            var quorum = _members.Skip(1).Take(Quorum).Select(m => Witness(m, Says(y2))).ToList();
            Assert.True(AttestationGuard.Release(x2.Height, x2.Hash, quorum));
            var resign = AttestationGuard.SignFor(y2, out why);
            Assert.True(resign != null, why);
            Assert.Equal(quorum.Select(w => w.Text), resign!.Proof!.Select(w => w.Text));
            Certify(y2, _members.Take(Quorum).Select(m => m == self ? Entry(m, resign.Text, resign.Proof) : Entry(m, Says(y2))));
            Assert.True(await Take(y2));
        }

        // ── The resolver ────────────────────────────────────────────────────────────────────────────

        public enum Answers { AQuorumAgainst, OneMissing, OneNamesTheGivenUpBlock, OneOnlyInAPeersProof }

        /// <summary>
        /// The split of HeldClaimResolverTests at a V2 height, through HeldClaimResolver.ResolveAsync: five members, three
        /// needed; this caster and member 1 hold B, members 2 and 3 hold C (made later), member 4 holds D (later still). B is
        /// given up only when this caster holds texts of three other members, made at B's time or later, that do not name it;
        /// those texts are kept and carried by its text for C, which names B, and C is certified, committed and validated,
        /// from the gate and below it. A missing answer, or one whose text names B, leaves the claim where it is. A text found
        /// only among the witnesses a peer's answer carries is taken by what it says, whatever stands before it.
        /// </summary>
        [Theory]
        [InlineData(Answers.AQuorumAgainst, true)]
        [InlineData(Answers.AQuorumAgainst, false)]
        [InlineData(Answers.OneMissing, true)]
        [InlineData(Answers.OneNamesTheGivenUpBlock, true)]
        [InlineData(Answers.OneOnlyInAPeersProof, true)]
        public async Task TheResolver_GivesABlockUpOnlyOnWitnessesThatProveIt_AndItsNextTextCarriesThem(Answers kind, bool proofRequired)
        {
            await StartTheChain(5);
            if (!proofRequired) Globals.ReleaseProofHeight = long.MaxValue;
            InsertAccounts();
            var priorAsk = HeldClaimResolver.AskPeer;
            var priorCommit = HeldClaimResolver.Commit;
            var priorTakes = ConsensusCertificateHelper.TakesAtTip;
            var priorFactory = Globals.HttpClientFactory;
            try
            {
                Globals.BlockCasters = new ConcurrentBag<Peers>(_members.Select((m, i) => new Peers { ValidatorAddress = m.Address, PeerIP = $"10.9.1.{i + 1}" }));
                Globals.IsBlockCaster = true;
                var b = At(1);
                var c = At(3);
                var d = At(5);
                var self = _members[0];
                var signed = new List<SignedText>();
                Assert.NotNull(SignAs(self, b, signed));
                HeldClaimResolver.Answer Holding(int i, VfxBlock block, string? text = null)
                {
                    var t = text ?? Says(block);
                    return new HeldClaimResolver.Answer { Height = block.Height, Hash = block.Hash, Block = Relayed(block), Text = t, Signature = SignatureService.CreateSignature(t, _members[i].Key, _members[i].Pub) };
                }
                var answers = new Dictionary<string, HeldClaimResolver.Answer?>
                {
                    [_members[1].Address] = Holding(1, b), [_members[2].Address] = Holding(2, c), [_members[3].Address] = Holding(3, c), [_members[4].Address] = Holding(4, d),
                };
                if (kind == Answers.OneMissing) answers[_members[4].Address] = null;
                if (kind == Answers.OneNamesTheGivenUpBlock) answers[_members[4].Address] = Holding(4, d, Says(d, null, (b, b.Timestamp)));
                if (kind == Answers.OneOnlyInAPeersProof)
                {
                    answers[_members[4].Address] = null;
                    var real = Holding(4, d);
                    answers[_members[3].Address]!.Proof = new List<AttestationWitness>
                    {
                        new() { CasterAddress = _members[4].Address, Text = new string('a', AttestationV2.MaxTextBytes + 1), Signature = "s" },
                        Witness(_members[4], Says(d), signedBy: _members[2]),
                        new() { CasterAddress = _members[4].Address, Text = real.Text!, Signature = real.Signature! },
                    };
                }
                HeldClaimResolver.AskPeer = (peer, height, _) => Task.FromResult(answers.TryGetValue(peer.ValidatorAddress!, out var a) ? a : null);
                var served = new Dictionary<string, List<CasterAttestation>>
                {
                    ["10.9.1.3"] = new() { Entry(_members[2], Says(c)) }, ["10.9.1.4"] = new() { Entry(_members[3], Says(c)) },
                };
                Globals.HttpClientFactory = new Routes(served);
                ConsensusCertificateHelper.TakesAtTip = _ => Task.FromResult(true);
                var committed = new List<VfxBlock>();
                HeldClaimResolver.Commit = blk => { committed.Add(blk); return Task.CompletedTask; };

                ActAs(self);
                await HeldClaimResolver.ResolveAsync(b.Height);

                if (kind is Answers.OneMissing or Answers.OneNamesTheGivenUpBlock)
                {
                    Assert.Empty(committed);
                    Assert.Equal(b.Hash, AttestationGuard.SignedAt(b.Height));
                    Assert.False(AttestationGuard.ReleasedAt(b.Height));
                    return;
                }
                // With member 4's text known only from a peer's witnesses, three members are free: B is given up, and the
                // round's next block, not C, is left to win. The text this caster signs next carries the same proof.
                VfxBlock? taken = null;
                string text;
                List<AttestationWitness>? proof;
                if (kind == Answers.OneOnlyInAPeersProof)
                {
                    Assert.Empty(committed);
                    Assert.True(AttestationGuard.ReleasedAt(b.Height));
                    var next = AttestationGuard.SignFor(c, out var why);
                    Assert.True(next != null, why);
                    (text, proof) = (next!.Text, next.Proof);
                }
                else
                {
                    taken = Assert.Single(committed);
                    Assert.Equal(c.Hash, taken.Hash);
                    var mine = taken.ConsensusCertificate!.Attestations.Single(a => a.CasterAddress == self.Address);
                    (text, proof) = (mine.Text!, mine.Proof);
                }
                Assert.Equal(new[] { new GaveUpEntry(b.Hash, b.Timestamp) }, Parsed(text).GaveUp);
                // Exactly the three texts that prove B, one per member, each as its member signed it.
                Assert.Equal(new[] { 2, 3, 4 }.Select(i => _members[i].Address).OrderBy(x => x, StringComparer.Ordinal), proof!.Select(w => w.CasterAddress).OrderBy(x => x, StringComparer.Ordinal));
                Assert.All(proof!, w => Assert.True(SignatureService.VerifySignature(w.CasterAddress, w.Text, w.Signature)));
                if (taken == null) return;
                Globals.IsBlockCaster = false;                                                    // judged as any validator judges it
                Assert.True(await Take(taken));
                Assert.Equal(c.Height, Tip);
            }
            finally
            {
                HeldClaimResolver.AskPeer = priorAsk;
                HeldClaimResolver.Commit = priorCommit;
                ConsensusCertificateHelper.TakesAtTip = priorTakes;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>The casters' GetAttestations route serves what each signed; every other request gets an empty list.</summary>
        private sealed class Routes : System.Net.Http.IHttpClientFactory
        {
            private readonly Dictionary<string, List<CasterAttestation>> _byIp;
            public Routes(Dictionary<string, List<CasterAttestation>> byIp) => _byIp = byIp;
            public System.Net.Http.HttpClient CreateClient(string name) => new(new Handler(_byIp));

            private sealed class Handler : System.Net.Http.HttpMessageHandler
            {
                private readonly Dictionary<string, List<CasterAttestation>> _byIp;
                public Handler(Dictionary<string, List<CasterAttestation>> byIp) => _byIp = byIp;
                protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
                {
                    var body = request.RequestUri!.AbsolutePath.Contains("/GetAttestations/") && _byIp.TryGetValue(request.RequestUri.Host, out var list)
                        ? Newtonsoft.Json.JsonConvert.SerializeObject(list) : "[]";
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(body) });
                }
            }
        }

        // ── Helpers for casters signing in turn ───────────────────────────────────────────────────

        private sealed record SignedText(V Signer, string Text, string Signature, AttestationV2Fields Fields, bool Honest, List<AttestationWitness>? Proof);

        private readonly Dictionary<string, AttestationGuard.MemoryStore> _stores = new(StringComparer.Ordinal);

        private void InsertAccounts()
        {
            var accounts = AccountData.GetAccounts();
            foreach (var m in _members.Where(m => accounts.FindOne(a => a.Address == m.Address) == null))
                accounts.InsertSafe(new Account { Address = m.Address, PublicKey = m.Pub, PrivateKey = m.Key.secret.ToString("x"), IsValidating = false });
        }

        /// <summary>This node becomes member <paramref name="m"/>: its key is the validator's, its claims are its own store's.</summary>
        private void ActAs(V m)
        {
            var accounts = AccountData.GetAccounts();
            foreach (var a in accounts.FindAll().ToList())
            {
                var mine = a.Address == m.Address;
                if (a.IsValidating == mine) continue;
                a.IsValidating = mine;
                accounts.UpdateSafe(a);
            }
            Globals.ValidatorAddress = m.Address;
            if (!_stores.TryGetValue(m.Address, out var store)) _stores[m.Address] = store = new AttestationGuard.MemoryStore();
            AttestationGuard.UseStoreForTests(store);
        }

        /// <summary>Member <paramref name="m"/> signs <paramref name="b"/> through the guard; the text is added to <paramref name="signed"/> when new.</summary>
        private AttestationGuard.SignedAttestation? SignAs(V m, VfxBlock b, List<SignedText> signed)
        {
            ActAs(m);
            var att = AttestationGuard.SignFor(b, out _);
            if (att == null) return null;
            Assert.True(SignatureService.VerifySignature(m.Address, att.Text, att.Signature));
            if (!signed.Any(t => t.Signer == m && t.Text == att.Text))
                signed.Add(new SignedText(m, att.Text, att.Signature, Parsed(att.Text), true, att.Proof));
            return att;
        }

        private SignedText Byzantine(V m, VfxBlock b, long time, params (string Hash, long Time)[] gaveUp)
        {
            var text = Says(b, time, gaveUp);
            return new SignedText(m, text, SignatureService.CreateSignature(text, m.Key, m.Pub), Parsed(text), false, null);
        }

        private static CasterAttestation EntryOf(SignedText t, List<AttestationWitness>? proof = null) =>
            new() { CasterAddress = t.Signer.Address, Signature = t.Signature, Text = t.Text, Timestamp = TimeUtil.GetTime(), Proof = proof ?? t.Proof };

        private AttestationWitness WitnessOf(List<SignedText> signed, int member, VfxBlock b)
        {
            var t = signed.First(x => x.Signer == _members[member] && x.Fields.Block == b.Hash);
            return new AttestationWitness { CasterAddress = t.Signer.Address, Text = t.Text, Signature = t.Signature };
        }

        private List<AttestationWitness> Witnesses(List<SignedText> signed, params int[] members) =>
            signed.Where(t => members.Select(i => _members[i]).Contains(t.Signer))
                .Select(t => new AttestationWitness { CasterAddress = t.Signer.Address, Text = t.Text, Signature = t.Signature }).ToList();

        /// <summary>
        /// Member <paramref name="m"/> runs the resolver's decision on <paramref name="delivered"/> (the members' texts it
        /// holds): each member's claim is the block of its latest delivered text that names its block as signed, and the
        /// witnesses are the texts themselves. It gives its block up when the decision says so, with the witnesses chosen.
        /// </summary>
        private HeldClaimResolver.Decision Resolve(V m, IReadOnlyList<VfxBlock> blocks, List<SignedText> signed, IReadOnlyCollection<AttestationWitness> delivered,
            Func<V, string?>? claimOf = null, int unknown = 0)
        {
            ActAs(m);
            var height = blocks[0].Height;
            var mine = AttestationGuard.SignedAt(height);
            var claims = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var member in _members)
            {
                if (member == m) { claims[member.Address] = mine ?? ""; continue; }
                var claim = claimOf != null ? claimOf(member)
                    : signed.LastOrDefault(t => t.Signer == member && delivered.Any(w => w.Text == t.Text) && NamesItsBlock(t.Fields, blocks))?.Fields.Block;
                if (claim != null) claims[member.Address] = claim;
            }
            var bodies = blocks.ToDictionary(b => b.Hash, StringComparer.Ordinal);
            var stamps = blocks.ToDictionary(b => b.Hash, b => b.Timestamp, StringComparer.Ordinal);
            var (dead, own) = HeldClaimResolver.WitnessedDead(m.Address, claims, bodies, delivered, height);
            var decision = HeldClaimResolver.Decide(m.Address, claims, unknown + _members.Count - claims.Count, Quorum,
                new HashSet<string>(bodies.Keys, StringComparer.Ordinal), stamps, null, dead);
            if (decision.ReleaseOwn && !string.IsNullOrEmpty(mine))
                AttestationGuard.Release(height, mine, own);
            return decision;
        }

        /// <summary>A text that names one of <paramref name="blocks"/> as it was made: what a counted entry or a proven answer says.</summary>
        private bool NamesItsBlock(AttestationV2Fields t, IReadOnlyList<VfxBlock> blocks) =>
            blocks.Any(b => b.Hash == t.Block && b.Timestamp == t.Time && b.PrevHash == t.Prev) && t.Committee == Committee;

        // ── TEMPORARY: the evidence predicate (rule D spec 4.1), as these tests read it ───────────────

        /// <summary>
        /// TEMPORARY, test-local: stands in for the production evidence predicate (E1 to E7, on another branch) until it lands
        /// here; every I-1/I-2 assertion of these tests then moves to it. E1 to E7 over two texts of one signer, with E3 (signatures), E5 (membership) and E6 (bond, order, burn) taken as
        /// given: the texts are this test's own, signed by members of the one record. Slashable unless one names the other,
        /// they share parent and committee (not '-'), and every naming between them is at the named text's own time.
        /// </summary>
        internal static bool TemporarySlashable(AttestationV2Fields a, AttestationV2Fields b)
        {
            if (a.Height != b.Height || a.Chain != b.Chain || a.Block == b.Block) return false;
            static bool Names(AttestationV2Fields t, AttestationV2Fields o) => t.GaveUp.Any(e => e.Hash == o.Block);
            static bool Valid(AttestationV2Fields t, AttestationV2Fields o) => t.GaveUp.Where(e => e.Hash == o.Block).All(e => e.Time == o.Time);
            var exempt = a.Prev == b.Prev && a.Committee == b.Committee && a.Committee != AttestationV2.None
                && (Names(a, b) || Names(b, a)) && Valid(a, b) && Valid(b, a);
            return !exempt;
        }

        private static List<string> TemporarySlashableSigners(IEnumerable<SignedText> signed) =>
            signed.GroupBy(t => t.Signer.Address).Where(g => g.SelectMany(a => g.Select(b => (a, b))).Any(p => TemporarySlashable(p.a.Fields, p.b.Fields)))
                .Select(g => g.Key).ToList();

        [Fact]
        public void TheEvidencePredicate_ReadsAsTheSpecsTable()
        {
            var chain = "testnet:" + new string('1', 64) + ":0";
            AttestationV2Fields T(char block, long time, char prev = 'p', char committee = 'c', (char Block, long Time)? gaveUp = null) => new(chain, 10, new string(block, 64), "xW",
                new string(prev, 64), time, committee == '-' ? AttestationV2.None : new string(committee, 64),
                gaveUp is { } g ? new List<GaveUpEntry> { new(new string(g.Block, 64), g.Time) } : new List<GaveUpEntry>(), AttestationV2.None);
            var a = T('a', 5);
            Assert.True(TemporarySlashable(a, T('b', 7)));                                                  // neither names the other
            Assert.False(TemporarySlashable(a, T('b', 7, gaveUp: ('a', 5))));                                // B names A at A's time
            Assert.False(TemporarySlashable(T('b', 7, gaveUp: ('a', 5)), a));                                // in either order
            Assert.True(TemporarySlashable(a, T('b', 7, gaveUp: ('a', 4))));                                 // B names A at another time (B2)
            Assert.True(TemporarySlashable(a, T('b', 7, prev: 'q', gaveUp: ('a', 5))));                      // another parent
            Assert.True(TemporarySlashable(a, T('b', 7, committee: 'd', gaveUp: ('a', 5))));                 // another committee
            Assert.True(TemporarySlashable(T('a', 5, committee: '-'), T('b', 7, committee: '-', gaveUp: ('a', 5))));
            Assert.True(TemporarySlashable(T('a', 8, gaveUp: ('b', 6)), T('b', 7, gaveUp: ('a', 5))));       // mutual naming: never both valid
            Assert.False(TemporarySlashable(a, T('a', 5, committee: 'd')));                                  // same hash: not evidence
        }
    }
}
