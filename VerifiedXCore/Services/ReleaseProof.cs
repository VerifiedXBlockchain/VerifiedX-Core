using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The release proof (rule D spec 3.1 to 3.3). A V2 text that names blocks its signer gave up at the height counts in a
    /// certificate, from <see cref="Globals.ReleaseProofHeight"/>, only when the witnesses it carries prove that each of those
    /// blocks can never be certified: other members' signed texts at the height, for blocks made at or after the given-up
    /// block's time, that do not name it. A member never signs a block made before, or as old as, one it signed, and names
    /// every block it gave up, so such a member never signs the given-up block. Once a quorum of the committee is so ruled
    /// out (members the certificate no longer counts among them), the block cannot gather a certificate, and the two
    /// certificates of one height under one record would need a member that signed both, which is evidence.
    ///
    /// The same check decides, from the V2 height, when a caster gives up its own block (<see cref="HeldClaimResolver"/>) and
    /// whether the guard signs a later one (<see cref="AttestationGuard.SignFor"/>), so a caster never signs a text the
    /// certificate would not count. Pure but for signature checks; the committee is read from chain data by the caller.
    /// </summary>
    public static class ReleaseProof
    {
        /// <summary>
        /// Who judges a block's release proofs: R, the members of the record its committee field names; U, those of them its
        /// certificate counts; and q, the attestations it needs. U is R less the members slashed or past their exit as of the
        /// block's parent (rule D spec 3.2; from Globals.SlashBurnHeight, <see cref="ConsensusCertificateVerifier.WithoutDeparted"/>),
        /// and q is the full record's.
        /// </summary>
        public sealed record Judges(IReadOnlySet<string> Record, IReadOnlySet<string> Countable, int Required)
        {
            /// <summary>Members of the record the certificate does not count: each is against every given-up block without a text.</summary>
            public int Uncountable => Record.Count(m => !Countable.Contains(m));

            /// <summary>The most witnesses of a proof that are read: <see cref="AttestationV2.MaxGaveUp"/> for each other member.</summary>
            public int MaxProofItems => AttestationV2.MaxGaveUp * Math.Max(0, Record.Count - 1);
        }

        /// <summary>
        /// The judges of <paramref name="block"/> whose texts name <paramref name="committee"/>, in the committee context the
        /// caller is in (a block's own judging, <see cref="ConsensusCertificateVerifier.JudgingFromV2"/>, everywhere but the
        /// election probe). The record is the one whose content hashes to the field: the chain's record before the height, the
        /// record this node reads for the height, or the record the block carries. Null for '-' or a field none of them has,
        /// and null (no named text counts, nothing is given up) unless the block's attestors are exactly that record's
        /// members less those slashed or exited as of the block's parent: a committee past its term (no attestors), seeds added
        /// in bootstrap, or attestors read from another record than the field's never judge a proof, so a release never rests on
        /// attestors other nodes do not read. The uncountable members are only that explicit slashed or exited set.
        /// </summary>
        public static Judges? JudgesFor(Block block, string committee)
        {
            if (block == null || string.IsNullOrEmpty(committee) || committee == AttestationV2.None) return null;
            var before = MembershipChain.ChainBefore(block.Height);
            var candidates = new[] { before is { Count: > 0 } ? before[^1] : null, CasterMembershipStore.GetForHeight(block.Height), block.MembershipRecord };
            var record = candidates.FirstOrDefault(r => r != null && CasterMembershipStore.ComputeRecordHash(r) == committee);
            if (record == null) return null;
            var members = record.Casters.Where(c => !string.IsNullOrEmpty(c.Address)).Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            var countable = ConsensusCertificateVerifier.WithoutDeparted(members, block.Height);
            if (members.Count == 0 || !ConsensusCertificateVerifier.AttestorSetFor(block).SetEquals(countable)) return null;
            return new Judges(members, countable, ConsensusCertificateVerifier.RequiredAttestationsFor(block));
        }

        /// <summary>
        /// <see cref="JudgesFor"/> where a certificate reads them: from <see cref="Globals.ReleaseProofHeight"/>, at the block's
        /// own height, for the committee field the block's texts must name. Null below it (no proof is read there) or without a field.
        /// </summary>
        public static Judges? JudgesAt(Block block, string? committee) =>
            committee == null || block == null || block.Height < Globals.ReleaseProofHeight ? null : JudgesFor(block, committee);

        /// <summary>
        /// Rule D spec 3.3: whether a text <paramref name="t"/> signed by <paramref name="signer"/>, already matched to its block
        /// by the caller (chain at the height included), may be counted with the witnesses <paramref name="proof"/> it carries.
        /// A text that names no given-up block always may. One that does never may under the committee field '-'. Below
        /// <see cref="Globals.ReleaseProofHeight"/> it may without a proof (the fallback, spec 6). From it, the signer must be a
        /// member of the record and every block it names must be proven by the first <see cref="Judges.MaxProofItems"/>
        /// witnesses of the proof as a certificate keeps it (<see cref="ConsensusCertificateVerifier.KeptWitnesses"/>).
        /// <paramref name="verified"/>: the witnesses' signatures this or an earlier read checked, for a caller that reads them again.
        /// </summary>
        public static bool Check(AttestationV2Fields t, string signer, IEnumerable<AttestationWitness>? proof, Judges? judges,
            Dictionary<(string, string, string), bool>? verified = null)
        {
            if (t == null) return false;
            if (t.GaveUp.Count == 0) return true;
            if (t.Committee == AttestationV2.None) return false;
            if (t.Height < Globals.ReleaseProofHeight) return true;
            if (judges == null || string.IsNullOrEmpty(signer) || !judges.Record.Contains(signer)) return false;
            var read = Read(proof, judges);
            verified ??= new Dictionary<(string, string, string), bool>();
            return t.GaveUp.All(entry => CheckEntry(t.Chain, t.Height, signer, entry, read, judges, verified));
        }

        private static List<AttestationWitness> Read(IEnumerable<AttestationWitness>? proof, Judges judges) =>
            ConsensusCertificateVerifier.KeptWitnesses(proof).Take(judges.MaxProofItems).ToList();

        /// <summary>
        /// The witnesses of <paramref name="proof"/> that a stored certificate keeps beside the text <paramref name="t"/>: of those
        /// <see cref="Check"/> reads, one of each other member of the record for each block the text names (<see cref="Against"/>), none
        /// twice. Members the certificate does not count are among them: a node that has not applied such a member's exit or slash yet
        /// counts its text and needs one more. So whatever members a node with this record counts, the text counts with these exactly
        /// when it counts with the whole proof; and they are never more than Check reads. Null when a block is not proven here: the
        /// text does not count.
        /// </summary>
        internal static List<AttestationWitness>? Proving(AttestationV2Fields t, string signer, IEnumerable<AttestationWitness>? proof, Judges judges,
            Dictionary<(string, string, string), bool> verified)
        {
            var read = Read(proof, judges);
            var everyMember = judges with { Countable = judges.Record };
            var proving = new List<AttestationWitness>();
            var taken = new HashSet<(string, string, string)>();
            foreach (var entry in t.GaveUp)
            {
                if (!CheckEntry(t.Chain, t.Height, signer, entry, read, judges, verified)) return null;
                proving.AddRange(Against(t.Chain, t.Height, signer, entry, read, everyMember, verified).Where(w => taken.Add((w.CasterAddress, w.Text, w.Signature))));
            }
            return proving;
        }

        /// <summary>
        /// Rule D spec 3.2: whether <paramref name="witnesses"/> prove that <paramref name="entry"/>, a block
        /// <paramref name="signer"/> gave up at <paramref name="height"/>, can never be certified: the members the certificate
        /// does not count, and the distinct countable members other than the signer with a witness against it, are at least
        /// the quorum. Every witness is read; the caller bounds them.
        /// </summary>
        public static bool CheckEntry(string chain, long height, string signer, GaveUpEntry entry, IEnumerable<AttestationWitness>? witnesses, Judges judges) =>
            CheckEntry(chain, height, signer, entry, witnesses?.ToList() ?? new List<AttestationWitness>(), judges, new Dictionary<(string, string, string), bool>());

        private static bool CheckEntry(string chain, long height, string signer, GaveUpEntry entry, IReadOnlyList<AttestationWitness> witnesses, Judges judges,
            Dictionary<(string, string, string), bool> verified)
        {
            var need = judges.Required - judges.Uncountable;
            if (need <= 0) return true;
            var provers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var w in witnesses)
            {
                if (provers.Contains(w?.CasterAddress ?? "")) continue;
                if (!IsAgainst(chain, height, signer, entry, w, judges, verified)) continue;
                provers.Add(w!.CasterAddress);
                if (provers.Count >= need) return true;
            }
            return false;
        }

        /// <summary>
        /// The fewest witnesses of <paramref name="candidates"/> (one per member, in address order) that pass
        /// <see cref="CheckEntry"/> for <paramref name="entry"/>, chosen by what each says, not where it stands; null when they
        /// do not suffice. What a caster keeps to release a block, and later carries: at most a quorum of texts per block given up.
        /// </summary>
        public static List<AttestationWitness>? Select(string chain, long height, string signer, GaveUpEntry entry, IEnumerable<AttestationWitness> candidates, Judges judges)
        {
            var need = judges.Required - judges.Uncountable;
            var chosen = Against(chain, height, signer, entry, candidates, judges, new Dictionary<(string, string, string), bool>()).Take(Math.Max(0, need)).ToList();
            return chosen.Count >= need ? chosen : null;
        }

        /// <summary>
        /// Copies of the witnesses that speak against <paramref name="entry"/>, one of each countable member: its first in the order of the
        /// texts, the members in address order. Each is checked as it is asked for.
        /// </summary>
        private static IEnumerable<AttestationWitness> Against(string chain, long height, string signer, GaveUpEntry entry, IEnumerable<AttestationWitness> candidates, Judges judges,
            Dictionary<(string, string, string), bool> verified)
        {
            var provers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var w in candidates.Where(w => w != null).OrderBy(w => w.CasterAddress, StringComparer.Ordinal).ThenBy(w => w.Text, StringComparer.Ordinal))
            {
                if (provers.Contains(w.CasterAddress ?? "") || !IsAgainst(chain, height, signer, entry, w, judges, verified)) continue;
                provers.Add(w.CasterAddress);
                yield return new AttestationWitness { CasterAddress = w.CasterAddress, Text = w.Text, Signature = w.Signature };
            }
        }

        /// <summary>
        /// Rule D spec 3.2, items 1 to 6: <paramref name="w"/> is a countable member's (not the signer's) signed text on this
        /// chain at the height, for another block than the given-up one, made at its time or later, that does not name it. Its
        /// parent, committee field, digest and own given-up list are not read, and no block is needed.
        /// </summary>
        private static bool IsAgainst(string chain, long height, string signer, GaveUpEntry entry, AttestationWitness? w, Judges judges,
            Dictionary<(string, string, string), bool> verified)
        {
            if (w == null || string.IsNullOrEmpty(w.CasterAddress) || string.IsNullOrEmpty(w.Signature)) return false;
            if (w.CasterAddress == signer || !judges.Countable.Contains(w.CasterAddress) || !judges.Record.Contains(w.CasterAddress)) return false;
            if (!AttestationV2.TryParse(w.Text, out var f) || f!.Chain != chain || f.Height != height) return false;
            if (f.Block == entry.Hash || f.Time < entry.Time || f.GaveUp.Any(g => g.Hash == entry.Hash)) return false;
            var key = (w.CasterAddress, w.Text, w.Signature);
            if (!verified.TryGetValue(key, out var ok))
                verified[key] = ok = SignatureService.VerifySignature(w.CasterAddress, w.Text, w.Signature);
            return ok;
        }
    }
}
