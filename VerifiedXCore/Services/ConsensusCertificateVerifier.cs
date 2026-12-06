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
        /// </summary>
        public static HashSet<string> AttestorSetForHeight(long height)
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
        /// does not have yet. A block past an elected committee's term has no attestors.
        /// </summary>
        public static HashSet<string> AttestorSetFor(Block block)
        {
            var carried = VreeElection.CarriedCommittee(block);
            if (carried != null) return carried;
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
                    counted[a.CasterAddress] = a;
            }
        }

        /// <summary>
        /// Adds to <paramref name="counted"/> the attestations of <paramref name="list"/> that count for <paramref name="block"/>
        /// as its verifier counts them at its height, until <paramref name="need"/> are counted. From
        /// <see cref="Globals.CertificateCheckBoundHeight"/> that is <see cref="CountAttestations"/>; before it, an attestor's
        /// entry counts when its signature verifies, wherever it stands in the list.
        /// </summary>
        public static void CountAttestationsAsAt(Block block, IEnumerable<CasterAttestation>? list, int need, IDictionary<string, CasterAttestation> counted)
        {
            var attestors = AttestorSetFor(block);
            var message = ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash);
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
                    counted[a.CasterAddress] = a;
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

        /// <summary>True if certificate is not required, or present and valid (M-of-N caster ECDSA on §12.1 payload).</summary>
        public static bool VerifyOrNotRequired(Block block)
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

            // From the height: one signature check per committee member at most, stopping once enough have verified. Before
            // it, every entry naming a member was checked, so a copy padded with that member's name cost a check per entry.
            if (block.Height >= Globals.CertificateCheckBoundHeight)
            {
                var counted = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
                CountAttestations(cert.Attestations, casterSet,
                    ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash), need, counted);
                return counted.Count >= need;
            }

            foreach (var a in cert.Attestations)
            {
                if (string.IsNullOrEmpty(a.CasterAddress) || string.IsNullOrEmpty(a.Signature))
                    continue;
                if (!casterSet.Contains(a.CasterAddress))
                    continue;

                var msg = ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash);
                if (!SignatureService.VerifySignature(a.CasterAddress, msg, a.Signature))
                    continue;

                validSigners.Add(a.CasterAddress);
            }

            return validSigners.Count >= need;
        }

        /// <summary>
        /// Whether a block at its height needs a certificate: from the height the membership record's genesis arms, and on
        /// every node from the membership chain's start, whose committee every node reads from the chain whether or not it
        /// holds a record (a node without one took the next block uncertified: mainnet, 23 October 2026).
        /// </summary>
        public static bool Required(Block block) =>
            ConsensusCertificateRules.SupportsConsensusCertificate(block.Version)
            && (block.Height >= Globals.CertEnforceHeight || MembershipChain.ActiveAt(block.Height));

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
