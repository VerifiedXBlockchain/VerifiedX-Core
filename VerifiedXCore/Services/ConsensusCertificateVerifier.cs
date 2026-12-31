using System.Linq;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    public static class ConsensusCertificateVerifier
    {
        public static int RequiredAttestations(int activeCasterCount) =>
            activeCasterCount <= 0 ? int.MaxValue : Math.Max(1, activeCasterCount / 2 + 1);

        /// <summary>Distinct validator addresses in <see cref="Globals.BlockCasters"/>; matches <see cref="ConsensusCertificateHelper"/> quorum basis.</summary>
        public static int OperationalBlockCasterCount() =>
            Globals.BlockCasters
                .Where(p => !string.IsNullOrEmpty(p.ValidatorAddress))
                .Select(p => p.ValidatorAddress!)
                .Distinct(StringComparer.Ordinal)
                .Count();

        /// <summary>
        /// Wave 3: height-aware quorum basis — the membership committee for the height when the
        /// record era is active, else the legacy live-bag count. Attach-need and verify-need are
        /// provably identical because both call this.
        /// </summary>
        public static int OperationalBlockCasterCount(long height)
        {
            var committee = CasterMembershipStore.GetCommitteeForHeight(height);
            return committee != null ? committee.Count : OperationalBlockCasterCount();
        }

        /// <summary>
        /// Wave 3: the set of addresses whose attestations COUNT for a block at this height —
        /// the membership committee when active, else the legacy BlockCasters ∪ KnownCasters view.
        /// Wave 4: during cooperative bootstrap the agreed seeds are always eligible attestors.
        /// From Globals.SlashBurnHeight less the members slashed or exited as of the block's parent (<see cref="WithoutDeparted"/>).
        /// </summary>
        public static HashSet<string> AttestorSetForHeight(long height) => WithoutDeparted(AttestorsForHeight(height), height);

        /// <summary>
        /// From Globals.SlashBurnHeight the attestations of a member slashed, or whose bond's exit was recorded, as of the parent
        /// of <paramref name="height"/> count for nothing (its roles ended at its slash or its exit height), while the
        /// attestations needed stay the record's (<see cref="RequiredAttestationsFor"/>): with one of five gone a block needs
        /// three of the other four. Read from the bond rows as of that parent on any tip (ValidatorBond.ExitAsOf).
        /// <paramref name="set"/> itself is left as it is. The release proof reads the members it leaves out as the uncountable
        /// ones (ReleaseProof.JudgesFor).
        /// </summary>
        public static HashSet<string> WithoutDeparted(HashSet<string> set, long height)
        {
            var departed = ValidatorBond.DepartedAmong(set, height);
            return departed.Count == 0 ? set : set.Where(a => !departed.Contains(a)).ToHashSet(StringComparer.Ordinal);
        }

        /// <summary><see cref="AttestorSetForHeight"/> with every member: what the legacy era's quorum is counted over.</summary>
        internal static HashSet<string> AttestorsForHeight(long height)
        {
            var committee = CasterMembershipStore.GetCommitteeForHeight(height);
            var set = committee ?? BuildCasterAddressSet();
            if (Globals.IsBootstrapMode)
            {
                foreach (var seed in BootstrapCoordinationService.AgreedSeedAddresses)
                    if (!string.IsNullOrEmpty(seed))
                        set.Add(seed);
            }
            return set;
        }

        /// <summary>
        /// The attestors of this block. A block carrying a valid election record is judged by that record's committee,
        /// whatever this node holds: the record is what a node reorging onto the branch, or one that missed the gossip,
        /// does not have yet. A block past an elected committee's term has no attestors. From Globals.SlashBurnHeight the
        /// members slashed or exited as of its parent are not among them (<see cref="WithoutDeparted"/>).
        /// </summary>
        public static HashSet<string> AttestorSetFor(Block block)
        {
            var carried = VreeElection.CarriedCommittee(block);
            if (carried != null) return WithoutDeparted(carried, block.Height);
            var bySeq = MembershipChain.ActiveAt(block.Height) ? MembershipChain.BySeqAt(block.Height) : CasterMembershipStore.GetBySeq;
            if (VreeElection.Lapsed(CasterMembershipStore.GetForHeight(block.Height), block.Height, bySeq))
                return new HashSet<string>(StringComparer.Ordinal);
            return AttestorSetForHeight(block.Height);
        }

        /// <summary>
        /// Adds to <paramref name="counted"/> the attestations of one list (a certificate, a peer's answer, the local store)
        /// that count: an attestor's, named once, with a signature over <paramref name="message"/> that verifies. Only an
        /// attestor's first entry in the list is looked at, and the list is read only until <paramref name="need"/> are
        /// counted, so a list costs at most one signature check per attestor however long it is. A list is not trusted for
        /// its length: entries from made-up keys, repeats and empty entries count for nothing and cost nothing.
        /// </summary>
        public static void CountAttestations(IEnumerable<CasterAttestation>? list, HashSet<string> attestors, string message, int need,
            IDictionary<string, CasterAttestation> counted)
        {
            if (list == null) return;
            var looked = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in list)
            {
                if (counted.Count >= need) return;
                if (a == null || string.IsNullOrEmpty(a.CasterAddress) || string.IsNullOrEmpty(a.Signature)) continue;
                if (counted.ContainsKey(a.CasterAddress) || !attestors.Contains(a.CasterAddress) || !looked.Add(a.CasterAddress)) continue;
                if (SignatureService.VerifySignature(a.CasterAddress, message, a.Signature))
                    counted[a.CasterAddress] = WithoutV2Fields(a);
            }
        }

        /// <summary>
        /// From <see cref="Globals.SlashableMessageV2Height"/>, what <see cref="CountAttestations"/> is below it (rule D spec
        /// 3.5): adds to <paramref name="counted"/> the attestations of one list that count for the block
        /// <paramref name="expected"/> describes, until <paramref name="need"/> are counted. Only an attestor's first entry in
        /// the list is looked at. It counts when the text it carries parses, names that block in every field this node knows
        /// (<see cref="AttestationV2.Names"/>), and the signature verifies over those carried bytes: no text is ever built here.
        /// From <see cref="Globals.EvidenceRecordHeight"/> that includes the slashing digest: a text whose digest is not this
        /// node's as of the block's parent counts for nothing, as one with a bad signature does, at every count site
        /// (<see cref="ThrowIfDigestOutvoted"/> is where a node outvoted on it stops).
        /// An entry without a text counts for nothing. A text naming blocks given up at the height counts only when
        /// <see cref="ReleaseProof.Check"/> passes: below <see cref="Globals.ReleaseProofHeight"/> as it is (the fallback), from
        /// it with the witnesses it carries proving each given-up block can never be certified, judged by
        /// <paramref name="judges"/> (the block's record, its countable members and quorum; null from that height counts no
        /// such text), and never under the committee field '-'. A null <paramref name="expected"/> (the block's committee
        /// cannot be judged here) counts nothing.
        /// </summary>
        public static void CountV2(IEnumerable<CasterAttestation>? list, HashSet<string> attestors, AttestationV2Expected? expected, ReleaseProof.Judges? judges,
            int need, IDictionary<string, CasterAttestation> counted, Dictionary<(string, string, string), bool>? verified = null)
        {
            if (list == null || expected == null) return;
            var looked = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in list)
            {
                if (counted.Count >= need) return;
                if (a == null || string.IsNullOrEmpty(a.CasterAddress) || string.IsNullOrEmpty(a.Signature)) continue;
                if (counted.ContainsKey(a.CasterAddress) || !attestors.Contains(a.CasterAddress) || !looked.Add(a.CasterAddress)) continue;
                if (!AttestationV2.TryParse(a.Text, out var text) || !AttestationV2.Names(text!, expected)) continue;
                // A proof is read only for a text that carries a member's valid signature (rule D spec 3.3).
                if (SignatureService.VerifySignature(a.CasterAddress, a.Text!, a.Signature) && ReleaseProof.Check(text!, a.CasterAddress, a.Proof, judges, verified))
                {
                    KeepReadFields(a, expected.Height);
                    counted[a.CasterAddress] = a;
                }
            }
        }

        /// <summary>
        /// Cuts what <paramref name="a"/> carries beside its address and signature down to what a rule at
        /// <paramref name="height"/> reads, in place. A certificate's entries are not covered by the block's hash, so whoever
        /// passes a block on, or answers for attestations, can add to them. Below <see cref="Globals.SlashableMessageV2Height"/>
        /// no rule reads a text or witnesses: both are removed, so an entry is kept, sized and served exactly as before. From it
        /// a text longer than <see cref="AttestationV2.MaxTextBytes"/> (never read) is removed, and witnesses are kept only
        /// beside a text that names blocks given up at the height: at most <see cref="AttestationV2.MaxProofWitnesses"/>, each
        /// no longer than an entry's address, signature and text may be. Nothing removed here is counted at that height.
        /// </summary>
        public static void KeepReadFields(CasterAttestation? a, long height)
        {
            if (a == null) return;
            if (!ConsensusMessageFormatter.NamesTheChainAt(height))
            {
                WithoutV2Fields(a);
                return;
            }
            if (a.Text != null && a.Text.Length > AttestationV2.MaxTextBytes) a.Text = null;
            if (a.Proof == null) return;
            if (!AttestationV2.TryParse(a.Text, out var text) || text!.GaveUp.Count == 0)
            {
                a.Proof = null;
                return;
            }
            if (a.Proof.Count > AttestationV2.MaxProofWitnesses || !a.Proof.All(Bounded))
                a.Proof = KeptWitnesses(a.Proof).ToList();
        }

        private static bool Bounded(AttestationWitness? w) => w != null
            && (w.CasterAddress?.Length ?? 0) <= BlockStaging.MaxAttestationAddressChars
            && (w.Signature?.Length ?? 0) <= BlockStaging.MaxAttestationSignatureChars
            && (w.Text?.Length ?? 0) <= AttestationV2.MaxTextBytes;

        /// <summary>
        /// The witnesses of a proof an entry keeps (<see cref="KeepReadFields(CasterAttestation, long)"/>): the first
        /// <see cref="AttestationV2.MaxProofWitnesses"/>, less any longer than an entry's fields may be. The release proof reads
        /// them so, so a proof counts the same before and after it is kept.
        /// </summary>
        public static IEnumerable<AttestationWitness> KeptWitnesses(IEnumerable<AttestationWitness>? proof) =>
            proof == null ? Enumerable.Empty<AttestationWitness>() : proof.Take(AttestationV2.MaxProofWitnesses).Where(Bounded);

        /// <summary><see cref="KeepReadFields(CasterAttestation, long)"/> for every entry of <paramref name="block"/>'s certificate, at its height.</summary>
        public static void KeepReadFields(Block? block)
        {
            if (block?.ConsensusCertificate?.Attestations is not { } entries) return;
            foreach (var a in entries)
                KeepReadFields(a, block.Height);
        }

        /// <summary>The entry with no V2 text or witnesses, as below the V2 height it is kept: in place, written only where one was set.</summary>
        private static CasterAttestation WithoutV2Fields(CasterAttestation a)
        {
            if (a.Text != null) a.Text = null;
            if (a.Proof != null) a.Proof = null;
            return a;
        }

        /// <summary>
        /// From the V2 height, the context the committee reads of one count are made in: <paramref name="block"/>'s own, as block
        /// validation reads them (<see cref="MembershipChain.Judging"/>), so the attestors and the quorum come from the same chain
        /// record (or the election or reset the block validly carries) as the committee field its texts must name, never from a
        /// record this node merely holds for the next height. Null below that height: those reads are as they were. The block that starts
        /// the chain is read so at any height: it is certified by the committee of the record it carries, which no block below it gives.
        /// </summary>
        public static IDisposable? JudgingFromV2(Block block) =>
            ConsensusMessageFormatter.NamesTheChainAt(block.Height) || MembershipChain.AnchorStartedBy(block) != null ? MembershipChain.Judging(block) : null;

        /// <summary>
        /// What one block's attestations are counted against, fixed once where they are collected: below
        /// <see cref="Globals.SlashableMessageV2Height"/> the V1 text every signer signed (<see cref="V1Text"/>), from it what
        /// this node knows of the block (<see cref="Expected"/>, for <see cref="CountV2"/>).
        /// </summary>
        public sealed class AttestationTarget
        {
            public long Height { get; }
            public bool IsV2 { get; }
            public string? V1Text { get; }
            public AttestationV2Expected? Expected { get; }
            /// <summary>From <see cref="Globals.ReleaseProofHeight"/>, who judges the release proofs of the block's texts (<see cref="ReleaseProof.JudgesAt"/>).</summary>
            public ReleaseProof.Judges? Judges { get; }

            private AttestationTarget(long height, bool isV2, string? v1Text, AttestationV2Expected? expected, ReleaseProof.Judges? judges) =>
                (Height, IsV2, V1Text, Expected, Judges) = (height, isV2, v1Text, expected, judges);

            /// <summary>The only way to make one: the form is chosen by the block's own height, so no V1 target exists for a V2 height.</summary>
            internal static AttestationTarget For(Block block)
            {
                if (!ConsensusMessageFormatter.NamesTheChainAt(block.Height))
                    return new AttestationTarget(block.Height, false, ConsensusMessageFormatter.FormatAttestation(block.Height, block.Hash, block.Validator, block.PrevHash), null, null);
                var expected = AttestationV2.ExpectedFor(block);
                return new AttestationTarget(block.Height, true, null, expected, ReleaseProof.JudgesAt(block, expected?.Committee));
            }
        }

        /// <summary>
        /// What <paramref name="block"/>'s attestations are counted against at its height. From the V2 height it is made in the
        /// block's own judging (<see cref="JudgingFromV2"/>), where its collectors read its attestors and quorum.
        /// </summary>
        public static AttestationTarget TargetFor(Block block)
        {
            using (JudgingFromV2(block))
                return AttestationTarget.For(block);
        }

        /// <summary>
        /// From <see cref="Globals.ReleaseProofHeight"/>, whether an entry for <paramref name="block"/> carries a release proof
        /// its certificate reads as passing (<see cref="ReleaseProof.Check"/> in the block's own judging); null below it, where
        /// no proof is read. What <see cref="ConsensusAttestationStore.TryAdd"/> keeps the better of two copies of one text by.
        /// </summary>
        public static Func<CasterAttestation, bool>? ProofCountsFor(Block? block)
        {
            if (block == null || block.Height < Globals.ReleaseProofHeight || !ConsensusMessageFormatter.NamesTheChainAt(block.Height)) return null;
            // Read only when two copies of one text meet: a first copy is kept without it.
            var judges = new Lazy<ReleaseProof.Judges?>(() => TargetFor(block).Judges);
            return a => a != null && AttestationV2.TryParse(a.Text, out var t) && ReleaseProof.Check(t!, a.CasterAddress, a.Proof, judges.Value);
        }

        /// <summary>
        /// The count every collector makes of a list: <see cref="CountV2"/> from the V2 height, <see cref="CountAttestations"/> below it.
        /// Only of signatures no longer than a block is passed on with (<see cref="BlockStaging.TrimCertificate"/>): a longer one can
        /// verify too, but the certificate would lack it wherever the block arrives. What a block needs is judged as before.
        /// </summary>
        public static void Count(IEnumerable<CasterAttestation>? list, HashSet<string> attestors, AttestationTarget target, int need,
            IDictionary<string, CasterAttestation> counted)
        {
            if (target.IsV2 != ConsensusMessageFormatter.NamesTheChainAt(target.Height))
                throw new InvalidOperationException($"the attestation target for height {target.Height} is not in the form that height is counted in");
            list = list?.Where(a => a?.Signature is not { Length: > BlockStaging.MaxAttestationSignatureChars });
            if (target.IsV2)
                CountV2(list, attestors, target.Expected, target.Judges, need, counted);
            else
                CountAttestations(list, attestors, target.V1Text!, need, counted);
        }

        /// <summary>
        /// Adds to <paramref name="counted"/> the attestations of <paramref name="list"/> that count for <paramref name="block"/>
        /// as its verifier counts them at its height, until <paramref name="need"/> are counted. From
        /// <see cref="Globals.CertificateCheckBoundHeight"/> that is <see cref="CountAttestations"/>; before it, an attestor's
        /// entry counts when its signature verifies, wherever it stands in the list. From the V2 height it is <see cref="CountV2"/>.
        /// </summary>
        public static void CountAttestationsAsAt(Block block, IEnumerable<CasterAttestation>? list, int need, IDictionary<string, CasterAttestation> counted,
            Dictionary<(string, string, string), bool>? verified = null)
        {
            if (ConsensusMessageFormatter.NamesTheChainAt(block.Height))
            {
                using (MembershipChain.Judging(block))
                {
                    var expected = AttestationV2.ExpectedFor(block);
                    CountV2(list, AttestorSetFor(block), expected, ReleaseProof.JudgesAt(block, expected?.Committee), need, counted, verified);
                }
                return;
            }
            var attestors = AttestorSetFor(block);
            var message = ConsensusMessageFormatter.FormatAttestation(block.Height, block.Hash, block.Validator, block.PrevHash);
            if (block.Height >= Globals.CertificateCheckBoundHeight)
            {
                CountAttestations(list, attestors, message, need, counted);
                return;
            }
            if (list == null) return;
            foreach (var a in list)
            {
                if (counted.Count >= need) return;
                if (a == null || string.IsNullOrEmpty(a.CasterAddress) || string.IsNullOrEmpty(a.Signature)) continue;
                if (counted.ContainsKey(a.CasterAddress) || !attestors.Contains(a.CasterAddress)) continue;
                if (SignatureService.VerifySignature(a.CasterAddress, message, a.Signature))
                    counted[a.CasterAddress] = WithoutV2Fields(a);
            }
        }

        /// <summary>The attestations this block needs, for the attestors of <see cref="AttestorSetFor"/>.</summary>
        public static int RequiredAttestationsFor(Block block) =>
            VreeElection.CarriedCommittee(block) is { } carried ? ConsensusQuorum.Required(carried.Count) : RequiredAttestationsForHeight(block.Height);

        /// <summary>
        /// How many attestations a block at this height needs. ONE-QUORUM (Sep 2026): delegates to
        /// <see cref="ConsensusQuorum.RequiredForHeight"/> — the same number block-hash agreement
        /// uses. The former bootstrap branch (majority of the agreed seeds, floored at 2) is gone:
        /// only seeds evaluated it, so seeds and validators could approve DIFFERENT blocks at one
        /// height, which is how testnet 975,533 forked. Bootstrap seeds now meet the same majority.
        /// </summary>
        public static int RequiredAttestationsForHeight(long height) => ConsensusQuorum.RequiredForHeight(height);

        /// <summary>STRICT: true only when a certificate is required at this height, is present, and
        /// carries a valid M-of-N caster quorum. "Not required" is NOT a pass here. Used where the
        /// block's own certificate is the sole basis for adopting it (majority-block adoption in the
        /// caster block-fetch fallback).</summary>
        public static bool HasValidCertificate(Block? block)
        {
            if (block?.ConsensusCertificate == null)
                return false;
            if (!Required(block))
                return false;
            return VerifyOrNotRequired(block);
        }

        /// <summary>
        /// True if certificate is not required, or present and valid (M-of-N caster ECDSA on §12.1 payload). From the V2 height
        /// it is judged as block validation judges it (<see cref="JudgingFromV2"/>), wherever it is called from.
        /// </summary>
        public static bool VerifyOrNotRequired(Block block)
        {
            using (JudgingFromV2(block))
                return VerifyOrNotRequired(block, AttestationV2.ExpectedFor);
        }

        /// <summary>
        /// <see cref="HasValidCertificate"/> for the header an election probe carries: from the V2 height its texts are read
        /// against <see cref="AttestationV2.ExpectedForProbe"/>, as the header has no time and its block may not be here.
        /// </summary>
        internal static bool HasValidProbeCertificate(Block header) =>
            header?.ConsensusCertificate != null && Required(header) && VerifyOrNotRequired(header, AttestationV2.ExpectedForProbe);

        private static bool VerifyOrNotRequired(Block block, Func<Block, AttestationV2Expected?> expectedFor)
        {
            // Wave 4: bootstrap no longer skips certs — bootstrap blocks carry ≥2 seed
            // attestations (RequiredAttestationsForHeight handles the reduced quorum).
            if (!Required(block))
                return true;

            var cert = block.ConsensusCertificate;
            if (cert == null)
                return false;

            if (!NamesBlock(cert, block))
                return false;

            // Wave 3: committee for the block's height when the record era is active; legacy view otherwise.
            var casterSet = AttestorSetFor(block);
            if (casterSet.Count == 0)
                return false;

            // Wave 4: single shared need computation (matches the attach + top-up paths exactly).
            var need = RequiredAttestationsFor(block);
            var validSigners = new HashSet<string>(StringComparer.Ordinal);

            if (cert.Attestations == null)
                return false;

            // From the V2 height each entry's carried text is read; nothing is rebuilt.
            if (ConsensusMessageFormatter.NamesTheChainAt(block.Height))
            {
                var v2 = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
                var expected = expectedFor(block);
                CountV2(cert.Attestations, casterSet, expected, ReleaseProof.JudgesAt(block, expected?.Committee), need, v2);
                return v2.Count >= need;
            }

            // From the height: one signature check per committee member at most, stopping once enough have verified. Before
            // it, every entry naming a member was checked, so a copy padded with that member's name cost a check per entry.
            if (block.Height >= Globals.CertificateCheckBoundHeight)
            {
                var counted = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
                CountAttestations(cert.Attestations, casterSet,
                    ConsensusMessageFormatter.FormatAttestation(block.Height, block.Hash, block.Validator, block.PrevHash), need, counted);
                return counted.Count >= need;
            }

            foreach (var a in cert.Attestations)
            {
                if (string.IsNullOrEmpty(a.CasterAddress) || string.IsNullOrEmpty(a.Signature))
                    continue;
                if (!casterSet.Contains(a.CasterAddress))
                    continue;

                var msg = ConsensusMessageFormatter.FormatAttestation(block.Height, block.Hash, block.Validator, block.PrevHash);
                if (!SignatureService.VerifySignature(a.CasterAddress, msg, a.Signature))
                    continue;

                validSigners.Add(a.CasterAddress);
            }

            return validSigners.Count >= need;
        }

        /// <summary>
        /// The slashing digests a refused certificate's otherwise valid texts signed (slashing design v1 §8): for each digest
        /// ('-' included), how many attestors' first texts are valid in every other way (an attestor's first entry, naming
        /// the block, signed, with its release proof) and sign it. <see cref="Local"/> is this node's digest for the block
        /// (<see cref="SlashDigest.ForBlock"/>: null where it does not hold the parent, <see cref="SlashDigest.Unsettled"/>
        /// while its state is not applied through it). <see cref="Outvoting"/> is set only for the block on this node's tip
        /// (its height one above the tip, its parent hash the tip's hash) with this node's digest settled: a quorum agreeing
        /// on one digest, not '-', that is not this node's.
        /// </summary>
        public sealed record DigestTally(string? Local, int Need, IReadOnlyList<(string Digest, int Count)> Counts, (string Digest, int Count)? Outvoting)
        {
            /// <summary>"digest: count" for each digest, the most signed first, this node's marked.</summary>
            public string Describe() =>
                (Counts.Count == 0 ? "none" : string.Join(", ", Counts.Select(c => $"{c.Digest}: {c.Count}{(c.Digest == Local ? " (this node's)" : "")}")))
                + $"; this node's {Local ?? "not known here"}, {Need} needed";
        }

        /// <summary>
        /// The tally of <paramref name="block"/>'s certificate by the slashing digest its otherwise valid texts sign
        /// (<see cref="DigestTally"/>), from <see cref="Globals.EvidenceRecordHeight"/>; null below it, below the V2 height,
        /// for a block that needs no certificate or whose certificate does not name it, and where the committee cannot be
        /// judged. What block validation logs when it refuses a certificate there, and where a node outvoted stops.
        /// </summary>
        public static DigestTally? TallyDigests(Block block)
        {
            if (block == null || !SlashDigest.Active(block.Height) || !ConsensusMessageFormatter.NamesTheChainAt(block.Height)) return null;
            var cert = block.ConsensusCertificate;
            if (!Required(block) || cert?.Attestations == null || !NamesBlock(cert, block)) return null;
            using (JudgingFromV2(block))
            {
                var expected = AttestationV2.ExpectedFor(block);
                if (expected == null) return null;
                var attestors = AttestorSetFor(block);
                var need = RequiredAttestationsFor(block);
                if (attestors.Count == 0 || need <= 0 || need == int.MaxValue) return null;
                var judges = ReleaseProof.JudgesAt(block, expected.Committee);
                // Every attestor's first text, counted as it would be with any digest but '-', and again with '-'.
                var signed = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
                CountV2(cert.Attestations, attestors, expected with { Digest = null }, judges, int.MaxValue, signed);
                var dashes = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
                CountV2(cert.Attestations, attestors, expected with { Digest = AttestationV2.None }, judges, int.MaxValue, dashes);
                var counts = signed.Values.Concat(dashes.Values)
                    .Select(a => AttestationV2.TryParse(a.Text, out var t) ? t!.Digest : null)
                    .Where(d => d != null)
                    .GroupBy(d => d!, StringComparer.Ordinal)
                    .Select(g => (Digest: g.Key, Count: g.Count()))
                    .OrderByDescending(g => g.Count).ThenBy(g => g.Digest, StringComparer.Ordinal)
                    .ToList();
                var tip = Globals.LastBlock;
                var onTip = tip != null && block.Height == tip.Height + 1
                    && ConsensusMessageFormatter.NormalizeHash(block.PrevHash) == ConsensusMessageFormatter.NormalizeHash(tip.Hash);
                var settled = expected.Digest != null && expected.Digest != AttestationV2.None && expected.Digest != SlashDigest.Unsettled;
                (string Digest, int Count)? outvoting = null;
                if (onTip && settled)
                {
                    var top = counts.FirstOrDefault(g => g.Digest != AttestationV2.None && g.Digest != expected.Digest && g.Count >= need);
                    if (top.Digest != null) outvoting = top;
                }
                return new DigestTally(expected.Digest, need, counts, outvoting);
            }
        }

        /// <summary>
        /// The odd-one-out check of the slashing digest (slashing design v1 §8), for a certificate <see cref="VerifyOrNotRequired"/>
        /// refused: throws <see cref="Data.NodeStateFaultException"/>, naming both digests, when a quorum of the certificate's
        /// texts are valid in every other way and agree on one digest that is not this node's as of the block's parent
        /// (<see cref="TallyDigests"/>). Otherwise returns: texts with a wrong digest only lose their own count. Judged only for
        /// the block on this node's tip, from <see cref="Globals.EvidenceRecordHeight"/>, with this node's state applied
        /// through that tip: there the digest compared is this node's state as of exactly the block's parent, which it holds
        /// whether it is synced or catching up, so a node behind the chain, on another branch, or judging a block above its
        /// tip never reaches it. A quorum of texts signing '-' is not a digest and never stops a node. Nothing is banned and
        /// nothing rolled back; block validation records the stop durably.
        /// </summary>
        public static void ThrowIfDigestOutvoted(Block block)
        {
            var tally = TallyDigests(block);
            if (tally?.Outvoting is { } theirs)
                throw SlashDigest.OutvotedFault(block, tally.Local!, theirs.Digest, theirs.Count, tally.Need);
        }

        /// <summary>
        /// Whether a block at its height needs a certificate: from the height the membership record's genesis arms, and on
        /// every node from the membership chain's start, whose committee every node reads from the chain whether or not it
        /// holds a record (a node without one took the next block uncertified: mainnet, 23 October 2026).
        /// </summary>
        public static bool Required(Block block) =>
            ConsensusCertificateRules.SupportsConsensusCertificate(block.Version)
            && (block.Height >= Globals.CertEnforceHeight || MembershipChain.ActiveAt(block.Height) || MembershipChain.AnchorStartedBy(block) != null);

        /// <summary>Whether a certificate is for this block: its height, hash, producer and parent.</summary>
        private static bool NamesBlock(ConsensusCertificate cert, Block block) =>
            cert.BlockHeight == block.Height
            && ConsensusMessageFormatter.NormalizeHash(cert.BlockHash) == ConsensusMessageFormatter.NormalizeHash(block.Hash)
            && cert.WinnerAddress == block.Validator
            && ConsensusMessageFormatter.NormalizeHash(cert.PrevHash) == ConsensusMessageFormatter.NormalizeHash(block.PrevHash);

        /// <summary>
        /// Whether a certificate <see cref="VerifyOrNotRequired"/> refused was refused on the committee this node holds for
        /// the height (who may attest, and how many must): it is there, it is for this block and it carries attestations.
        /// That committee is read from this node's membership record, so a node whose record is newer may judge the same
        /// certificate otherwise. A missing certificate, an empty one or one for another block is refused whatever the
        /// committee.
        /// </summary>
        public static bool RefusalDependsOnCommittee(Block block) =>
            block.ConsensusCertificate is { Attestations.Count: > 0 } cert && NamesBlock(cert, block);

        internal static HashSet<string> BuildCasterAddressSet()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in Globals.BlockCasters)
            {
                if (!string.IsNullOrEmpty(p.ValidatorAddress))
                    set.Add(p.ValidatorAddress);
            }

            lock (Globals.KnownCastersLock)
            {
                foreach (var k in Globals.KnownCasters)
                {
                    if (!string.IsNullOrEmpty(k.Address))
                        set.Add(k.Address);
                }
            }

            return set;
        }
    }
}
