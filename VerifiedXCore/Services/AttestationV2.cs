using System.Text;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    /// <summary>A block this signer signed at a height and then gave up, with that block's own time.</summary>
    public readonly record struct GaveUpEntry(string Hash, long Time);

    /// <summary>The ten fields of a V2 block attestation (<see cref="AttestationV2"/>).</summary>
    public sealed record AttestationV2Fields(
        string Chain,
        long Height,
        string Block,
        string Winner,
        string Prev,
        long Time,
        string Committee,
        IReadOnlyList<GaveUpEntry> GaveUp,
        string Digest)
    {
        public bool Equals(AttestationV2Fields? other) =>
            other is not null
            && Chain == other.Chain && Height == other.Height && Block == other.Block && Winner == other.Winner
            && Prev == other.Prev && Time == other.Time && Committee == other.Committee && Digest == other.Digest
            && GaveUp.SequenceEqual(other.GaveUp);

        public override int GetHashCode() => HashCode.Combine(Chain, Height, Block, Winner, Prev, Time, Committee, Digest);
    }

    /// <summary>
    /// What a verifier knows of the block a V2 attestation must name (rule D spec 3.5): the chain at its height on this node,
    /// the height, hash, producer, parent, time, committee field and slashing digest. A null <see cref="Time"/> is not
    /// compared: the election probe holds no block time, and reads it from the texts. <see cref="Digest"/> is '-' below
    /// <see cref="Globals.EvidenceRecordHeight"/>, and from it this node's digest as of the block's parent
    /// (<see cref="SlashDigest.ForBlock"/>); null where this node does not hold that parent (the probe, a block above its
    /// tip or on another branch), and then any digest but '-' is taken.
    /// </summary>
    public sealed record AttestationV2Expected(string Chain, long Height, string Block, string Winner, string Prev, long? Time, string Committee,
        string? Digest = AttestationV2.None);

    /// <summary>
    /// The V2 block attestation: the exact bytes a caster signs from <see cref="Globals.SlashableMessageV2Height"/>, and the
    /// one way to read them back. Ten fields joined by nine '|', ASCII only, no whitespace:
    /// <c>VFX_ATTEST_V2|chain|height|block|winner|prev|time|committee|gaveup|digest</c>.
    /// Every variable field has a closed alphabet and every integer one spelling, so a string is read one way only, and
    /// <see cref="Build"/> and <see cref="TryParse"/> are inverse: TryParse(Build(f)) == f, and Build(TryParse(s)) == s.
    /// A verifier parses the text a signer carried and never rebuilds it.
    /// </summary>
    public static class AttestationV2
    {
        public const string Tag = "VFX_ATTEST_V2";
        /// <summary>The value of the committee or digest field when there is none.</summary>
        public const string None = "-";
        /// <summary>The most blocks a signer may name as given up at one height: it signs at most five texts there.</summary>
        public const int MaxGaveUp = 4;
        /// <summary>The longest legal text is under 900 bytes; anything longer is not read.</summary>
        public const int MaxTextBytes = 1024;
        /// <summary>
        /// The most witnesses a certificate entry keeps beside its text: <see cref="MaxGaveUp"/> for each seat of the largest
        /// committee (<see cref="CasterDiscoveryService.MaxCasters"/>), at least the MaxGaveUp × (n − 1) a release proof reads.
        /// </summary>
        public const int MaxProofWitnesses = MaxGaveUp * CasterDiscoveryService.MaxCasters;
        private const int FieldCount = 10;
        private const int MaxWinnerChars = 64;
        private const int MaxNetworkSuffixChars = 32;

        /// <summary>The text for <paramref name="f"/>. Throws when any field is outside its grammar; nothing is trimmed, padded or re-cased.</summary>
        public static string Build(AttestationV2Fields f)
        {
            if (f == null) throw new ArgumentNullException(nameof(f));
            if (FieldsRefusal(f) is { } why) throw new ArgumentException($"Not a V2 attestation: {why}.", nameof(f));
            var sb = new StringBuilder(256);
            sb.Append(Tag).Append('|')
              .Append(f.Chain).Append('|')
              .Append(f.Height).Append('|')
              .Append(f.Block).Append('|')
              .Append(f.Winner).Append('|')
              .Append(f.Prev).Append('|')
              .Append(f.Time).Append('|')
              .Append(f.Committee).Append('|')
              .Append(string.Join(",", f.GaveUp.Select(e => $"{e.Hash}@{e.Time}"))).Append('|')
              .Append(f.Digest);
            return sb.ToString();
        }

        /// <summary>The fields of <paramref name="text"/> when it is a V2 attestation in exactly the form <see cref="Build"/> makes.</summary>
        public static bool TryParse(string? text, out AttestationV2Fields? fields)
        {
            fields = null;
            if (text == null || text.Length == 0 || text.Length > MaxTextBytes) return false;
            foreach (var c in text)
                if (c < 0x21 || c > 0x7E) return false;   // printable ASCII, no space

            var parts = text.Split('|');
            if (parts.Length != FieldCount || parts[0] != Tag) return false;
            if (!TryUint(parts[2], out var height) || !TryPosint(parts[6], out var time)) return false;
            if (!TryGaveUp(parts[8], out var gaveUp)) return false;

            var parsed = new AttestationV2Fields(parts[1], height, parts[3], parts[4], parts[5], time, parts[7], gaveUp!, parts[9]);
            if (FieldsRefusal(parsed) != null) return false;
            fields = parsed;
            return true;
        }

        /// <summary>
        /// What a V2 attestation of <paramref name="block"/> must say, from this node's chain: its chain at the height, the
        /// block's own fields and its committee field (<see cref="MembershipChain.TryCommitteeField"/>, read as block validation
        /// reads it). Null when that committee cannot be judged here: nothing counts for the block then.
        /// </summary>
        public static AttestationV2Expected? ExpectedFor(Block block) =>
            MembershipChain.TryCommitteeField(block, out var committee, parentHere: false)
                ? new AttestationV2Expected(ConsensusMessageFormatter.ChainIdAt(block.Height), block.Height, ConsensusMessageFormatter.NormalizeHash(block.Hash),
                    block.Validator ?? "", ConsensusMessageFormatter.NormalizeHash(block.PrevHash), block.Timestamp, committee, SlashDigest.ForBlock(block))
                : null;

        /// <summary>
        /// What a V2 attestation of the tip an election probe names must say (rule D spec 3.5). The probe carries the block's
        /// header without its time or the record it carried, and the tip may not be on this node's chain: the time and the
        /// slashing digest are read from the texts ('-' below the evidence height, any other digest from it), and the committee
        /// is the record this node holds for the height ('-' where the chain does not judge it).
        /// </summary>
        public static AttestationV2Expected ExpectedForProbe(Block header)
        {
            var before = MembershipChain.ChainBefore(header.Height);
            var committee = before == null || before.Count == 0 ? None
                : (CasterMembershipStore.GetForHeight(header.Height)?.RecordHash ?? before[^1].RecordHash).ToLowerInvariant();
            return new AttestationV2Expected(ConsensusMessageFormatter.ChainIdAt(header.Height), header.Height, ConsensusMessageFormatter.NormalizeHash(header.Hash),
                header.Validator ?? "", ConsensusMessageFormatter.NormalizeHash(header.PrevHash), null, committee,
                SlashDigest.Active(header.Height) ? null : None);
        }

        /// <summary>
        /// Whether <paramref name="t"/> names exactly the block <paramref name="e"/> describes: every field the verifier knows,
        /// the slashing digest included ('-' below the evidence height; from it this node's digest as of the block's parent,
        /// or any digest but '-' where this node does not hold that parent). A text whose digest is not this node's counts
        /// for nothing here, as one with a bad signature does (slashing design v1 §8).
        /// </summary>
        public static bool Names(AttestationV2Fields t, AttestationV2Expected e) =>
            NamesBlock(t, e) && (e.Digest == null ? t.Digest != None : t.Digest == e.Digest);

        /// <summary><see cref="Names"/> without the digest: what the odd-one-out check counts texts by before it groups them by their digest.</summary>
        internal static bool NamesBlock(AttestationV2Fields t, AttestationV2Expected e) =>
            t.Chain == e.Chain && t.Height == e.Height && t.Block == e.Block && t.Winner == e.Winner && t.Prev == e.Prev
            && (e.Time == null || t.Time == e.Time) && t.Committee == e.Committee;

        /// <summary>Why <paramref name="f"/> is outside the grammar, or null.</summary>
        private static string? FieldsRefusal(AttestationV2Fields f)
        {
            if (!IsChain(f.Chain)) return "the chain is not network:genesis:epoch";
            if (f.Height < 0) return "the height is negative";
            if (!IsHash64(f.Block)) return "the block is not 64 lower-case hex characters";
            if (!IsWinner(f.Winner)) return $"the winner is not 1 to {MaxWinnerChars} letters and digits";
            if (!IsHash64(f.Prev)) return "the parent is not 64 lower-case hex characters";
            if (f.Time <= 0) return "the time is not positive";
            if (f.Committee != None && !IsHash64(f.Committee)) return "the committee is neither a record hash nor '-'";
            if (f.Digest != None && !IsHash64(f.Digest)) return "the digest is neither a hash nor '-'";
            if (f.GaveUp == null) return "the given-up list is missing";
            if (f.GaveUp.Count > MaxGaveUp) return $"more than {MaxGaveUp} blocks are given up";
            for (var i = 0; i < f.GaveUp.Count; i++)
            {
                var e = f.GaveUp[i];
                if (!IsHash64(e.Hash)) return "a given-up block is not 64 lower-case hex characters";
                if (e.Hash == f.Block) return "the block signed is named as given up";
                if (e.Time <= 0 || e.Time >= f.Time) return "a given-up block's time is not positive and below this block's";
                if (i > 0 && string.CompareOrdinal(f.GaveUp[i - 1].Hash, e.Hash) >= 0) return "the given-up blocks are not in strictly ascending order";
            }
            return null;
        }

        private static bool TryGaveUp(string s, out List<GaveUpEntry>? entries)
        {
            entries = new List<GaveUpEntry>();
            if (s.Length == 0) return true;
            foreach (var item in s.Split(','))
            {
                var at = item.IndexOf('@');
                if (at < 0 || item.IndexOf('@', at + 1) >= 0) { entries = null; return false; }
                if (!TryPosint(item[(at + 1)..], out var time)) { entries = null; return false; }
                entries.Add(new GaveUpEntry(item[..at], time));
            }
            return true;
        }

        /// <summary>network ":" hash64 ":" uint, where network is mainnet, testnet, or testnet- and 1 to 32 of [a-z0-9-].</summary>
        internal static bool IsChain(string? s)
        {
            if (s == null) return false;
            var parts = s.Split(':');
            return parts.Length == 3 && IsNetwork(parts[0]) && IsHash64(parts[1]) && TryUint(parts[2], out _);
        }

        internal static bool IsNetwork(string s)
        {
            if (s == "mainnet" || s == "testnet") return true;
            if (!s.StartsWith("testnet-", StringComparison.Ordinal)) return false;
            var name = s["testnet-".Length..];
            return name.Length >= 1 && name.Length <= MaxNetworkSuffixChars && name.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-');
        }

        internal static bool IsHash64(string? s) =>
            s != null && s.Length == 64 && s.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        private static bool IsWinner(string? s) =>
            s != null && s.Length >= 1 && s.Length <= MaxWinnerChars && s.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'));

        /// <summary>"0", or a digit 1-9 then digits, at most 19 digits and at most Int64.MaxValue.</summary>
        internal static bool TryUint(string s, out long value)
        {
            value = 0;
            if (s.Length == 0 || s.Length > 19 || !s.All(c => c >= '0' && c <= '9')) return false;
            if (s.Length > 1 && s[0] == '0') return false;
            return long.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        private static bool TryPosint(string s, out long value) => TryUint(s, out value) && value > 0;
    }
}
