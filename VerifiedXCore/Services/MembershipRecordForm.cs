using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// What a node keeps of a caster membership record. A record's hash covers its signed texts; its signatures, and the
    /// election fields of a record whose type does not sign them, can be added to by whoever passes it on. Each way a record
    /// comes in (an announce, a pull, a probe, a block) keeps only this: the signed texts as they are, and the signatures of
    /// those who may sign it, once each, in the one spelling a signature has. None of it changes a record's hash, or which
    /// records are valid. A record is never altered in place: the node's own are shared by everything that reads them.
    /// </summary>
    internal static class MembershipRecordForm
    {
        /// <summary>The longest text a record signs. The longest an honest one has is a public key of 130 characters.</summary>
        public const int MaxTextChars = 256;

        /// <summary>
        /// Which of the texts <paramref name="r"/> signs is longer than <see cref="MaxTextChars"/>, or null. Asked before a record
        /// is signed and when one is announced as it is made. It refuses no block: the chain's own records are kept as they are.
        /// </summary>
        public static string? LongText(CasterMembershipRecord r) =>
            TextThat(r, text => text.Length > MaxTextChars) is { } name ? $"its {name} holds a text of more than {MaxTextChars} characters" : null;

        /// <summary>
        /// Which of the texts <paramref name="r"/> signs is longer than a peer's records may hold one
        /// (<see cref="CasterDiscoveryService.MembershipReplyShape"/>), or null. Asked of a record this node's peers hold already: refused for
        /// <see cref="MaxTextChars"/>, it kept this node from every record after it. Counted as the reader counts it, in bytes as this node
        /// writes them, so what is taken can be passed on: an answer with a longer one is refused whole.
        /// </summary>
        public static string? UnreadableText(CasterMembershipRecord r)
        {
            var most = CasterDiscoveryService.MembershipReplyShape.MaxStringBytes;
            // A character is written in six bytes at most, so an ordinary text is not written out to be counted.
            bool Unreadable(string text) => text.Length > most || (text.Length > most / 6 && Encoding.UTF8.GetByteCount(JsonConvert.ToString(text)) - 2 > most);
            return TextThat(r, Unreadable) is { } name ? $"its {name} holds a text of more than {most} bytes" : null;
        }

        /// <summary>The name of the first signed text of <paramref name="r"/> that is <paramref name="tooLong"/>, or null.</summary>
        private static string? TextThat(CasterMembershipRecord r, Func<string, bool> tooLong)
        {
            bool Long(string? text) => text != null && tooLong(text);
            return Long(r.PrevRecordHash) ? "previous record's hash" : Long(r.RecordHash) ? "hash" : Long(r.ChangeType) ? "change type"
                : Long(r.ChangedAddress) ? "changed address" : r.SignsEpochHash() && Long(r.EpochHash) ? "epoch hash"
                : r.Casters?.Any(c => Long(c?.Address) || Long(c?.PeerIP) || Long(c?.PublicKey)) == true ? "list of casters"
                : r.SignsReplaced() && r.Replaced?.Any(Long) == true ? "list of replaced members" : null;
        }

        /// <summary>
        /// Why <paramref name="r"/> is larger than a genuine record can be, or null: a long text, or more entries in a list than
        /// its readers take. For a record this node cannot judge.
        /// </summary>
        public static string? TooLarge(CasterMembershipRecord r) => LongText(r)
            ?? (r.Casters?.Count > BoundedJson.CommitteeItems ? "it lists too many casters"
                : r.Signatures?.Count > BoundedJson.ValidatorItems || (r.SignsReplaced() && r.Replaced?.Count > BoundedJson.ValidatorItems) ? "it lists too many electors" : null);

        /// <summary>
        /// <paramref name="r"/> without what nothing signs and without texts no signature can have: the fields its type does not
        /// sign, and entries too long for a signature in its one spelling. No signature is checked. The record itself when there is nothing to leave out.
        /// </summary>
        public static CasterMembershipRecord Cut(CasterMembershipRecord r) =>
            r.Signatures?.All(s => s == null || Fits(s)) != false ? WithoutUnsignedFields(r)
            // An empty entry stays: a record that holds one is refused as a record.
            : Copy(r, r.Signatures.Select(s => s == null || Fits(s) ? s! : InOneSpelling(s)).Where(s => s == null || Fits(s)).ToList());

        /// <summary>
        /// <paramref name="r"/> without the fields its type does not sign, its signatures as they are: a block's hash covers those of the
        /// records in its run. The record itself when it has none of those fields.
        /// </summary>
        public static CasterMembershipRecord WithoutUnsignedFields(CasterMembershipRecord r) =>
            (r.SignsEpochHash() || string.IsNullOrEmpty(r.EpochHash)) && (r.SignsReplaced() || r.Replaced is not { Count: > 0 }) ? r : Copy(r, r.Signatures);

        /// <summary>
        /// A copy of <paramref name="r"/> as it is stored: <see cref="Cut"/>, and of the signatures one for each of
        /// <paramref name="signers"/> that verifies. With null (an election, whose signers are judged with it) one for each signer, unchecked.
        /// </summary>
        public static CasterMembershipRecord Stored(CasterMembershipRecord r, IReadOnlyCollection<string>? signers)
        {
            var payload = signers == null ? null : CasterMembershipStore.CanonicalPayload(r);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<RecordSignature>();
            foreach (var s in r.Signatures ?? new List<RecordSignature>())
            {
                if (string.IsNullOrEmpty(s?.SignerAddress) || string.IsNullOrEmpty(s.Signature) || seen.Contains(s.SignerAddress)) continue;
                if (signers?.Contains(s.SignerAddress) == false) continue;
                var own = InOneSpelling(s);
                if (!Fits(own) || (payload != null && !SignatureService.VerifySignature(own.SignerAddress, payload, own.Signature))) continue;
                seen.Add(own.SignerAddress);
                kept.Add(own);
            }
            return Copy(r, kept);
        }

        /// <summary>
        /// Who may sign <paramref name="r"/>: the seeds for a genesis record or a seed reset, else the members of the record before
        /// it. Null for an election (its electors are judged with it, and it carries no other entry) and when that record is not known.
        /// </summary>
        public static IReadOnlyCollection<string>? SignersOf(CasterMembershipRecord r, CasterMembershipRecord? prev) =>
            VreeElection.IsElectionRecord(r) ? null
            : r.RecordSeq == 0 || r.ChangeType == CasterMembershipStore.BootstrapResetChangeType ? Globals.BootstrapCasterAddresses
            : prev?.Casters?.Where(c => !string.IsNullOrEmpty(c?.Address)).Select(c => c.Address).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// From Globals.MembershipRunFormHeight, why a block may not carry <paramref name="r"/> in its membership run, or null: a run's
        /// signatures are part of the block's hash, so what is added to them stays with every node. Each entry is a signature that
        /// verifies by one of <paramref name="signers"/>, each of them once; for an election (null) the length alone is judged here, the
        /// rest with the election. A member whose role has ended may still be listed: its signature counts for nothing, as before.
        /// </summary>
        public static string? RunRefusal(CasterMembershipRecord r, IReadOnlyCollection<string>? signers)
        {
            if (LongText(r) is { } tooLong) return tooLong;
            var payload = signers == null ? null : CasterMembershipStore.CanonicalPayload(r);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in r.Signatures ?? new List<RecordSignature>())
            {
                if (string.IsNullOrEmpty(s?.SignerAddress) || string.IsNullOrEmpty(s.Signature)) return "a signature entry is empty";
                if (!Fits(s)) return "a signature entry is longer than a signature";
                if (!seen.Add(s.SignerAddress)) return $"two signatures by {s.SignerAddress}";
                if (signers == null) continue;
                if (!signers.Contains(s.SignerAddress)) return $"a signature by {s.SignerAddress}, which does not sign this record";
                if (!SignatureService.VerifySignature(s.SignerAddress, payload!, s.Signature)) return $"an invalid signature by {s.SignerAddress}";
            }
            return null;
        }

        /// <summary>The records from the first on that a message of <paramref name="maxBytes"/> can carry: without any whose text a peer would not read (<see cref="UnreadableText"/>), up to the one that no longer fits.</summary>
        public static List<CasterMembershipRecord> Fitting(IEnumerable<CasterMembershipRecord> records, int maxBytes)
        {
            var fitting = new List<CasterMembershipRecord>();
            long bytes = 0;
            foreach (var r in records)
            {
                if (UnreadableText(r) != null) continue;
                if ((bytes += Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(r))) > maxBytes) break;
                fitting.Add(r);
            }
            return fitting;
        }

        /// <summary><paramref name="r"/> without its signatures, for the record a chain starts from: its hash is pinned, and nothing reads them.</summary>
        public static CasterMembershipRecord Unsigned(CasterMembershipRecord r) => Copy(r, new List<RecordSignature>());

        private static bool Fits(RecordSignature s) => (s.SignerAddress?.Length ?? 0) <= BlockStaging.MaxAttestationAddressChars
            && (s.Signature?.Length ?? 0) <= BlockStaging.MaxAttestationSignatureChars;

        private static RecordSignature InOneSpelling(RecordSignature s) => new() { SignerAddress = s.SignerAddress, Signature = SignatureSpelling.NodeForm(s.Signature) };

        /// <summary><paramref name="r"/> with other signatures.</summary>
        public static CasterMembershipRecord Copy(CasterMembershipRecord r, List<RecordSignature>? signatures)
        {
            var copy = new CasterMembershipRecord
            {
                RecordSeq = r.RecordSeq, EffectiveFromHeight = r.EffectiveFromHeight, Casters = r.Casters, PrevRecordHash = r.PrevRecordHash,
                RecordHash = r.RecordHash, ChangeType = r.ChangeType, ChangedAddress = r.ChangedAddress, Signatures = signatures!,
                EpochHash = r.EpochHash, Rung = r.Rung, SchemeVersion = r.SchemeVersion, LapseHeight = r.LapseHeight,
                HoldSeconds = r.HoldSeconds, Replaced = r.Replaced,
            };
            copy.KeepSignedElectionFields();
            return copy;
        }
    }
}
