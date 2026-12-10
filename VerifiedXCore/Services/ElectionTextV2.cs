using System.Globalization;
using System.Text;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The V2 election text: the exact bytes an elector signs for an emergency election or the rotation that ends its term,
    /// when the record takes effect at or above <see cref="Globals.SlashableMessageV2Height"/>. The record's hash is the
    /// SHA-256 of this text. Thirteen fields joined by twelve '|', ASCII only, no whitespace:
    /// <c>VFX_ELECT_V2|chain|seq|effective|prev|type|epoch|rung|scheme|lapse|hold|replaced|casters</c>.
    /// It holds every field the chain acts on and nothing else: the casters by address only, in address order, never a peer
    /// IP or a key (from this height those are the chain registry's, VreeElection.ContentRefusal), so the same election is
    /// the same bytes whatever IPs a copy carries. The replaced members keep the record's own order, the rank order
    /// validation holds them to (VreeElection.ReplacedRefusal). Every variable field has a closed alphabet and every
    /// integer one spelling, so a text reads one way only. <see cref="Build"/> throws on a record outside the grammar, and
    /// CasterMembershipStore.FieldHoldingTheSeparator refuses such a record before anything hashes it.
    /// </summary>
    public static class ElectionTextV2
    {
        public const string Tag = "VFX_ELECT_V2";
        private const int MaxAddressChars = 64;

        /// <summary>Whether <paramref name="r"/> is signed and hashed as this text: an election or rotation record in force from the V2 height.</summary>
        public static bool AppliesTo(CasterMembershipRecord? r) =>
            VreeElection.IsElectionRecord(r) && ConsensusMessageFormatter.NamesTheChainAt(r!.EffectiveFromHeight);

        /// <summary>The text of <paramref name="r"/>, naming this node's chain with its epoch at the record's effective height.</summary>
        public static string Build(CasterMembershipRecord r)
        {
            if (r == null) throw new ArgumentNullException(nameof(r));
            return Build(ConsensusMessageFormatter.ChainIdAt(r.EffectiveFromHeight), r);
        }

        /// <summary>The text of <paramref name="r"/> on <paramref name="chain"/>. Throws when any field is outside the grammar; nothing is trimmed, padded or re-cased.</summary>
        internal static string Build(string chain, CasterMembershipRecord r)
        {
            if (r == null) throw new ArgumentNullException(nameof(r));
            if (!AttestationV2.IsChain(chain)) throw new ArgumentException("Not a V2 election text: the chain is not network:genesis:epoch.", nameof(chain));
            if (RecordRefusal(r) is { } why) throw new ArgumentException($"Not a V2 election text: {why}.", nameof(r));
            var sb = new StringBuilder(512);
            sb.Append(Tag).Append('|')
              .Append(chain).Append('|')
              .Append(r.RecordSeq.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(r.EffectiveFromHeight.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(r.PrevRecordHash).Append('|')
              .Append(r.ChangeType).Append('|')
              .Append(r.EpochHash).Append('|')
              .Append(r.Rung.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(r.SchemeVersion.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(r.LapseHeight.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(r.HoldSeconds.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(string.Join(",", r.Replaced ?? new List<string>())).Append('|')
              .Append(string.Join(",", SortedAddresses(r)));
            return sb.ToString();
        }

        /// <summary>
        /// Why the fields of <paramref name="r"/> are outside the grammar, or null. Read only for a record this text applies
        /// to; the chain comes from this node, not from the record, and is not checked here.
        /// </summary>
        internal static string? RecordRefusal(CasterMembershipRecord r)
        {
            if (!VreeElection.IsElectionRecord(r)) return "it is not an election or rotation record";
            if (r.RecordSeq <= 0) return "the sequence is not positive";
            if (r.EffectiveFromHeight <= 0) return "the effective height is not positive";
            if (!AttestationV2.IsHash64(r.PrevRecordHash)) return "the previous record hash is not 64 lower-case hex characters";
            if (!AttestationV2.IsHash64(r.EpochHash)) return "the epoch hash is not 64 lower-case hex characters";
            if (r.Rung < 0) return "the rung is negative";
            if (r.SchemeVersion <= 0) return "the scheme is not positive";
            if (r.LapseHeight < 0) return "the lapse is negative";
            if (r.HoldSeconds < 0) return "the hold is negative";
            // Outside the text, so an election record has none: a value there would be a field nobody signed.
            if (!string.IsNullOrEmpty(r.ChangedAddress)) return "an election record names a changed address";
            foreach (var a in r.Replaced ?? new List<string>())
                if (!IsAddress(a)) return $"a replaced member is not 1 to {MaxAddressChars} letters and digits";
            if (r.Casters == null || r.Casters.Count == 0) return "there are no casters";
            if (r.Casters.Any(c => c == null || !IsAddress(c.Address))) return $"a caster's address is not 1 to {MaxAddressChars} letters and digits";
            var sorted = SortedAddresses(r);
            for (var i = 1; i < sorted.Count; i++)
                if (string.CompareOrdinal(sorted[i - 1], sorted[i]) == 0) return "a caster is listed twice";
            return null;
        }

        private static List<string> SortedAddresses(CasterMembershipRecord r) =>
            r.Casters.Select(c => c.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();

        private static bool IsAddress(string? s) =>
            s != null && s.Length >= 1 && s.Length <= MaxAddressChars && s.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'));
    }
}
