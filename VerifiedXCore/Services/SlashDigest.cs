using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>One step of the slashing digest (<see cref="SlashDigest"/>): what it covers, and the digest it leads to.</summary>
    public sealed class SlashDigestEntry
    {
        /// <summary>k: 1 for the first entry, then one more for each, in the order the chain applied them.</summary>
        [BsonId] public long Id { get; set; }
        /// <summary>The block that applied it: the digest a block at h is signed with reads only entries at or below h − 1.</summary>
        public long Height { get; set; }
        /// <summary>An evidence row's kind (<see cref="SlashingEvidence.AttestationKind"/>, <see cref="SlashingEvidence.ElectionKind"/>, a finality kind), or <see cref="SlashDigest.CorrectionKind"/>, <see cref="SlashDigest.HeldKind"/> or <see cref="SlashDigest.HeldBurnKind"/>.</summary>
        public string Kind { get; set; } = "";
        public string Address { get; set; } = "";
        /// <summary>The VFX it moved: an evidence row's burn (0 for one only recorded), a correction's credit.</summary>
        public decimal Amount { get; set; }
        /// <summary>What wrote it, not hashed: an evidence row's offence key (or a correction's own name), so its undo finds it.</summary>
        public string Source { get; set; } = "";
        /// <summary>hex(D_k), lower case.</summary>
        public string Digest { get; set; } = "";
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// The slashing digest (slashing design v1 §8): a running hash of every slashing fact the chain applied from
    /// <see cref="Globals.EvidenceRecordHeight"/>, signed in field 10 of the V2 attestation text, so a node whose slashing
    /// state is not the chain's cannot have its attestations counted and learns it is the odd one out.
    /// <list type="bullet">
    /// <item>D_0 = SHA256("VFX_SLASH_DIGEST_V1|" + <see cref="ConsensusMessageFormatter.ChainId"/> + "|" + the carried slashed
    /// addresses, sorted ordinally and joined by ','). The chain id is network:genesis, without the epoch: the digest is
    /// state, which a rollback undoes itself, while the epoch only parts signatures made before one from those made after.</item>
    /// <item>D_k = SHA256(hex(D_{k−1}) + "|" + kind + "|" + address + "|" + height + "|" + amount), UTF-8, with hex lower case,
    /// the height the block that applied the entry, and the amount in <see cref="AmountSpelling"/>.</item>
    /// <item>An entry for every evidence row recorded from the evidence height (amount 0 for a row that burned nothing, the
    /// burned amount for one that burned), written in the same write as its row and undone with it; and, from B5, one for
    /// every correction (<see cref="CorrectionKind"/>, through <see cref="Append"/>); from the ejection cap, one more for every
    /// held offence (<see cref="HeldKind"/>, amount 0, after the row's own of amount 0), one for every resume
    /// (<see cref="ResumeKind"/>, amount 0, at its block, the only thing its block writes) and one for every held offence a
    /// resume burned (<see cref="HeldBurnKind"/>, the amount burned, at the block after the resume's, where it takes effect).</item>
    /// <item>The digest a text at h signs is the last D_k applied at or below h − 1 (D_0 when none): the parent's.</item>
    /// </list>
    /// Below the evidence height field 10 is '-', on every node, and nothing here is read or written.
    /// </summary>
    public static class SlashDigest
    {
        public const string Collection = "slash_digest";
        public const string Domain = "VFX_SLASH_DIGEST_V1";
        /// <summary>The kind of a correction's entry (slashing design v1 §7.3, B5): applied from Globals.SlashCorrections.</summary>
        public const string CorrectionKind = "Correction";
        /// <summary>
        /// The kind of a held offence's second entry (Globals.SlashEjectionCapHeight): appended after the row's own (amount 0)
        /// in the same write, so the hold, and with it the pause, is part of what the digest covers.
        /// </summary>
        public const string HeldKind = "Held";
        /// <summary>The kind of the entry a resume's burn of a held offence appends (Globals.SlashResumes), at the block after the resume's: the VFX it burned.</summary>
        public const string HeldBurnKind = "HeldBurn";

        /// <summary>
        /// The kind of the entry every resume (Globals.SlashResumes) appends at its block, the only write of that block: no
        /// address (<see cref="ResumeAddress"/>), amount 0. A node without the resume signs another digest from the next
        /// block, where the resume takes effect, and is outvoted there before any of that block's transactions is judged.
        /// </summary>
        public const string ResumeKind = "Resume";
        /// <summary>The address field of a resume's entry, which names none (the digest's own spelling of an empty field).</summary>
        public const string ResumeAddress = "-";

        /// <summary>Whether an entry of <paramref name="kind"/> is an entry of its own (a correction, a hold, a held burn, a resume), not an evidence row's.</summary>
        public static bool IsOwnEntryKind(string? kind) => kind == CorrectionKind || kind == HeldKind || kind == HeldBurnKind || kind == ResumeKind;

        /// <summary>
        /// The addresses a new genesis carries as slashed (slashing design v1 §8, "New genesis"): they enter D_0. Empty on every
        /// network until the new genesis sets it; the genesis that does also seeds their bond rows (SlashedAtHeight 0).
        /// </summary>
        public static IReadOnlyList<string> CarriedSlashedAddresses => Globals.SlashDigestCarriedSlashed;

        private static LiteDatabase Db => DbContext.DB_BtcAttest;
        private static ILiteCollection<SlashDigestEntry> Entries(LiteDatabase db) => db.GetCollection<SlashDigestEntry>(Collection);

        /// <summary>Whether a block at <paramref name="height"/> signs a digest: from the evidence height.</summary>
        public static bool Active(long height) => height >= Globals.EvidenceRecordHeight;

        /// <summary>
        /// The digest <see cref="ForBlock"/> gives where this node holds the block's parent but its state is not yet applied
        /// through it (the parent's own apply under way or incomplete, a rebuild or a restore replaying below it, a rollback
        /// taking it back): not a digest, so no text carries it. Nothing is signed against it, and a count against it counts
        /// nothing: the count waits for the state, and is made again once it is applied.
        /// </summary>
        public const string Unsettled = "?";

        public static void EnsureIndexes(LiteDatabase db)
        {
            var entries = Entries(db);
            entries.EnsureIndex(x => x.Height);
            entries.EnsureIndex(x => x.LastModifiedHeight);
            entries.EnsureIndex(x => x.Source);
        }

        /// <summary>
        /// The one spelling of an amount in an entry: invariant culture, fixed point, '.' for the point, no sign, no exponent,
        /// no group separator, no trailing zero after the point and no point for a whole number ("0", "5000", "0.5",
        /// "1234.00000001"). Two amounts the chain holds as equal are spelled alike whatever their stored scale (5000 and
        /// 5000.00 are "5000"). A negative amount has no spelling: every entry moves VFX one way, and its kind says which.
        /// </summary>
        public static string AmountSpelling(decimal amount)
        {
            if (amount < 0M) throw new ArgumentOutOfRangeException(nameof(amount), "A slashing digest entry's amount is never negative.");
            return amount == 0M ? "0" : amount.ToString("0.############################", CultureInfo.InvariantCulture);
        }

        /// <summary>D_0 for this chain: its id and the carried slashed addresses.</summary>
        public static string Initial()
        {
            var carried = string.Join(",", CarriedSlashedAddresses.OrderBy(a => a, StringComparer.Ordinal));
            return Sha256Hex($"{Domain}|{ConsensusMessageFormatter.ChainId}|{carried}");
        }

        /// <summary>D_k from D_{k−1} (<paramref name="previous"/>, hex) and the entry's fields.</summary>
        public static string Next(string previous, string kind, string address, long height, decimal amount) =>
            Sha256Hex($"{previous}|{kind}|{address}|{height.ToString(CultureInfo.InvariantCulture)}|{AmountSpelling(amount)}");

        private static string Sha256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

        /// <summary>The last entry applied at or below <paramref name="height"/>, or null.</summary>
        private static SlashDigestEntry? LastAtOrBelow(long height, LiteDatabase d) =>
            Entries(d).Query().Where(x => x.Height <= height).OrderByDescending(x => x.Id).Limit(1).FirstOrDefault();

        /// <summary>
        /// The digest as this node's state stands after block <paramref name="height"/>: the last D_k applied at or below it, D_0
        /// when none. Only true of the chain this node holds through that height. Throws when the table cannot be read.
        /// </summary>
        public static string AsOf(long height, LiteDatabase? db = null)
        {
            var d = db ?? Db ?? throw new NodeStateFaultException("the slashing digest's table is not open");
            return LastAtOrBelow(height, d)?.Digest ?? Initial();
        }

        /// <summary>Every entry, in the order applied.</summary>
        public static List<SlashDigestEntry> AllEntries(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            return d == null ? new List<SlashDigestEntry>() : Entries(d).FindAll().OrderBy(e => e.Id).ToList();
        }

        /// <summary>
        /// The digest field a V2 text of <paramref name="block"/> must hold, as this node can tell it: '-' below the evidence
        /// height; from it the digest as of the block's parent when this node's chain holds that parent (its tip, or a block
        /// below its tip, whose hash is the block's parent hash); null when it does not (the block is above the tip, or on
        /// another branch), and the field is then not compared here (rule D spec 3.5: a site without the parent's state leaves
        /// the digest unset). The verdict that takes a block is made on the tip it extends, where the parent is held.
        /// <see cref="Unsettled"/> when it holds the parent but its state is not applied through it
        /// (<see cref="StateData.StateAppliedThrough"/>): the table may then be part-written or taken back.
        /// </summary>
        public static string? ForBlock(Block block)
        {
            if (block == null) return null;
            if (!Active(block.Height)) return AttestationV2.None;
            var parentHeight = block.Height - 1;
            if (parentHeight < 0) return Initial();
            if (!HoldsParent(block)) return null;
            if (StateData.StateAppliedThrough < parentHeight) return Unsettled;
            return AsOf(parentHeight);
        }

        /// <summary>Whether this node's chain holds <paramref name="block"/>'s parent: its tip, or the block below its tip at that height.</summary>
        private static bool HoldsParent(Block block)
        {
            var tip = Globals.LastBlock;
            var parentHeight = block.Height - 1;
            if (tip == null || tip.Height < parentHeight) return false;
            var parent = tip.Height == parentHeight ? tip : BlockchainData.GetBlockByHeight(parentHeight);
            return parent != null && !string.IsNullOrEmpty(block.PrevHash)
                && ConsensusMessageFormatter.NormalizeHash(parent.Hash) == ConsensusMessageFormatter.NormalizeHash(block.PrevHash);
        }

        /// <summary>
        /// The write that appends one entry: run inside the caller's write (<see cref="SlashingEvidence"/>'s WriteTogether, and
        /// B5's correction), so the entry lands with the fact it records or not at all. Entries are applied in block order and
        /// in transaction order within a block, so the entry must be the last at or below <paramref name="height"/>; one
        /// already above it means this node's table is not the chain's, a fault of this node.
        /// </summary>
        public static SlashDigestEntry Append(LiteDatabase d, string kind, string address, long height, decimal amount, string source)
        {
            var entries = Entries(d);
            var last = entries.Query().OrderByDescending(x => x.Id).Limit(1).FirstOrDefault();
            if (last != null && last.Height > height)
                throw new NodeStateFaultException($"the slashing digest holds an entry of block {last.Height}, above block {height} that applies a new one");
            var entry = new SlashDigestEntry
            {
                Id = (last?.Id ?? 0) + 1,
                Height = height,
                Kind = kind,
                Address = address,
                Amount = amount,
                Source = source,
                Digest = Next(last?.Digest ?? Initial(), kind, address, height, amount),
                LastModifiedHeight = StateWriteContext.StampHeight,
            };
            entries.Insert(entry);
            if (entries.FindById(entry.Id)?.Digest != entry.Digest) throw new NodeStateFaultException($"the slashing digest entry {entry.Id} of block {height} was not written");
            return entry;
        }

        /// <summary>Whether the table holds an entry <paramref name="source"/> wrote at <paramref name="height"/>.</summary>
        internal static bool HasEntry(LiteDatabase d, string source, long height) =>
            Entries(d).Exists(x => x.Source == source && x.Height == height);

        /// <summary>The write that takes off the entry <paramref name="source"/> wrote at <paramref name="height"/> (a burn whose debit failed).</summary>
        internal static void Remove(LiteDatabase d, string source, long height)
        {
            var entries = Entries(d).Find(x => x.Source == source && x.Height == height).ToList();
            foreach (var e in entries)
                if (!Entries(d).Delete(e.Id)) throw new NodeStateFaultException($"the slashing digest entry {e.Id} of block {height} was not taken off");
        }

        /// <summary>Entries above <paramref name="vfxHeight"/>, oldest first.</summary>
        internal static List<SlashDigestEntry> Above(long vfxHeight, LiteDatabase d) =>
            Entries(d).Find(x => x.Height > vfxHeight || x.LastModifiedHeight > vfxHeight).OrderBy(e => e.Id).ToList();

        /// <summary>
        /// Why the entries above <paramref name="vfxHeight"/> cannot be undone by removing them, or null: one applied at or
        /// below it and changed above it (none is ever changed), or one that moved VFX above it (a burn, a correction), whose
        /// balance a snapshot restore or a rebuild brings back with it.
        /// </summary>
        internal static string? WhyNotUndoableAbove(long vfxHeight, LiteDatabase d)
        {
            var above = Above(vfxHeight, d);
            var changed = above.FirstOrDefault(e => e.Height <= vfxHeight);
            if (changed != null) return $"The slashing digest entry {changed.Id}, applied at block {changed.Height}, was changed above block {vfxHeight}.";
            var moved = above.FirstOrDefault(e => e.Amount != 0M);
            return moved == null ? null : $"The slashing digest entry {moved.Id} ({moved.Kind}) moved {moved.Amount} VFX at block {moved.Height}, above block {vfxHeight}.";
        }

        /// <summary>The writes that remove each of <paramref name="entries"/>.</summary>
        internal static IEnumerable<Action> Removals(LiteDatabase d, IEnumerable<SlashDigestEntry> entries) =>
            entries.Select(e => (Action)(() =>
            {
                if (!Entries(d).Delete(e.Id)) throw new InvalidOperationException($"the slashing digest entry {e.Id} was not removed");
            }));

        /// <summary>The writes that put each of <paramref name="entries"/> back, field for field.</summary>
        internal static IEnumerable<Action> PutBacks(LiteDatabase d, IEnumerable<SlashDigestEntry> entries) =>
            entries.Select(e => (Action)(() =>
            {
                Entries(d).Insert(e);
                if (Entries(d).FindById(e.Id)?.Digest != e.Digest) throw new NodeStateFaultException($"the slashing digest entry {e.Id} was not put back");
            }));

        /// <summary>
        /// Whether the entries chain from D_0: each one's digest is D_k of the one before. What a rebuild, a restore and a
        /// replay must give alike; the node's own check of its table.
        /// </summary>
        public static bool Chains(LiteDatabase? db = null)
        {
            var entries = AllEntries(db);
            if (entries.Count == 0) return true;   // nothing to chain: D_0 (which needs the genesis block) is not read
            var previous = Initial();
            var k = 0L;
            foreach (var e in entries)
            {
                if (e.Id != ++k || e.Digest != Next(previous, e.Kind, e.Address, e.Height, e.Amount)) return false;
                previous = e.Digest;
            }
            return true;
        }

        /// <summary>
        /// Why the table does not match the evidence rows, or null when it does: every evidence row has its one entry (its
        /// offence key, the height that recorded it, its kind, signer and the amount it burned), every entry but a correction
        /// is some row's, and the entries chain from D_0 (<see cref="Chains"/>). What a rebuild, a restore and a replay give
        /// alike; a table written by a build without the digest, or restored from a slot without it, does not.
        /// </summary>
        public static string? MismatchWithEvidence(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return null;
            var entries = AllEntries(d);
            var rows = SlashingEvidence.AllRows(d);
            if (entries.Count == 0 && rows.Count == 0 && !ResumesCrossed().Any()) return null;
            var bySource = entries.Where(e => !IsOwnEntryKind(e.Kind)).GroupBy(e => e.Source, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            foreach (var row in rows.OrderBy(r => r.RecordedAtHeight).ThenBy(r => r.Key, StringComparer.Ordinal))
            {
                if (!bySource.TryGetValue(row.Key, out var mine) || mine.Count != 1)
                    return $"the evidence row {row.Key} recorded at block {row.RecordedAtHeight} has {(mine?.Count ?? 0)} slashing digest entries, not one ({entries.Count} entries for {rows.Count} rows).";
                var e = mine[0];
                // A held row burned nothing when recorded; what a resume later burned is an entry of its own.
                var recordedBurn = row.Held == true ? 0M : row.Burned;
                if (e.Height != row.RecordedAtHeight || e.Kind != row.Kind || e.Address != row.Address || e.Amount != recordedBurn)
                    return $"the slashing digest entry {e.Id} is not the one the evidence row {row.Key} gives (block {e.Height}/{row.RecordedAtHeight}, kind {e.Kind}/{row.Kind}, amount {e.Amount}/{recordedBurn}).";
            }
            var rowKeys = rows.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
            var orphan = entries.FirstOrDefault(e => !IsOwnEntryKind(e.Kind) && !rowKeys.Contains(e.Source));
            if (orphan != null)
                return $"the slashing digest entry {orphan.Id} of block {orphan.Height} names the evidence row {orphan.Source}, which this node does not hold.";
            if (CorrectionsMismatch(entries, rows, d) is { } corrections) return corrections;
            if (HeldMismatch(entries, rows, d) is { } held) return held;
            return Chains(d) ? null : "the slashing digest's entries do not chain from D_0.";
        }

        /// <summary>
        /// The corrections' part of <see cref="MismatchWithEvidence"/>: every corrected evidence row has its one Correction
        /// entry (the block that applied it, the signer and the amount the row burned) and is a pinned correction; every
        /// Correction entry is a corrected row's; and no pinned correction at or below the block this state is applied through
        /// should have applied and did not (a state that crossed it on a build without it).
        /// </summary>
        private static string? CorrectionsMismatch(List<SlashDigestEntry> entries, List<ValidatorEvidenceRow> rows, LiteDatabase d)
        {
            var corrections = entries.Where(e => e.Kind == CorrectionKind).GroupBy(e => e.Source, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var pinned = Globals.SlashCorrections;
            foreach (var row in rows.Where(r => r.CorrectedAtHeight != null))
            {
                var source = SlashCorrections.SourceOf(row.Key);
                if (!corrections.TryGetValue(source, out var mine) || mine.Count != 1)
                    return $"the evidence row {row.Key} corrected at block {row.CorrectedAtHeight} has {(mine?.Count ?? 0)} correction entries, not one.";
                var e = mine[0];
                if (e.Height != row.CorrectedAtHeight || e.Address != row.Address || e.Amount != row.Burned)
                    return $"the correction entry {e.Id} is not the one the evidence row {row.Key} gives (block {e.Height}/{row.CorrectedAtHeight}, amount {e.Amount}/{row.Burned}).";
                if (!pinned.Any(c => c.OffenceKey == row.Key && c.Address == row.Address && c.Height == row.CorrectedAtHeight && c.Amount == row.Burned))
                    return $"the evidence row {row.Key} was corrected at block {row.CorrectedAtHeight}, which no correction this node holds pins.";
            }
            var corrected = rows.Where(r => r.CorrectedAtHeight != null).Select(r => SlashCorrections.SourceOf(r.Key)).ToHashSet(StringComparer.Ordinal);
            var stray = entries.FirstOrDefault(e => e.Kind == CorrectionKind && !corrected.Contains(e.Source));
            if (stray != null)
                return $"the correction entry {stray.Id} of block {stray.Height} names {stray.Source}, which no corrected evidence row gives.";
            var through = StateData.StateAppliedThrough;
            foreach (var c in pinned.Where(c => c.Height <= through))
                if (SlashingEvidence.CorrectionNoOp(c, c.Height, d) == null)
                    return $"the correction of {c.OffenceKey} at block {c.Height} was not applied to this state (applied through block {through}).";
            return null;
        }

        /// <summary>
        /// The ejection cap's part of <see cref="MismatchWithEvidence"/>: every held row has its one Held entry (the block that
        /// recorded it, the signer, amount 0) and, until a resume burns it, burned nothing; every row a resume burned has its
        /// one HeldBurn entry (that block, the signer, the amount the row burned) and is a held burn of the pinned resume that
        /// takes effect at that block (pinned at the block below); every Held and HeldBurn entry is such a row's; every pinned
        /// resume at or below the block this state is applied through has its one Resume entry at its block, and every Resume
        /// entry is a pinned resume's; and no held burn of a resume that took effect at or below that block should have burned
        /// and did not (a state that crossed it on a build without it).
        /// </summary>
        private static string? HeldMismatch(List<SlashDigestEntry> entries, List<ValidatorEvidenceRow> rows, LiteDatabase d)
        {
            Dictionary<string, List<SlashDigestEntry>> Of(string kind) =>
                entries.Where(e => e.Kind == kind).GroupBy(e => e.Source, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var holds = Of(HeldKind);
            var heldBurns = Of(HeldBurnKind);
            foreach (var row in rows)
            {
                var heldSource = SlashResumes.HeldSourceOf(row.Key);
                var burnSource = SlashResumes.HeldBurnSourceOf(row.Key);
                if (row.Held != true)
                {
                    if (row.HeldBurnedAtHeight != null) return $"the evidence row {row.Key} was burned by a resume at block {row.HeldBurnedAtHeight} without being held.";
                    continue;
                }
                if (!holds.TryGetValue(heldSource, out var hold) || hold.Count != 1)
                    return $"the held evidence row {row.Key} recorded at block {row.RecordedAtHeight} has {(hold?.Count ?? 0)} hold entries, not one.";
                if (hold[0].Height != row.RecordedAtHeight || hold[0].Address != row.Address || hold[0].Amount != 0M)
                    return $"the hold entry {hold[0].Id} is not the one the held evidence row {row.Key} gives (block {hold[0].Height}/{row.RecordedAtHeight}).";
                if (row.HeldBurnedAtHeight is not long burnedAt)
                {
                    if (row.Burned != 0M) return $"the held evidence row {row.Key} burned {row.Burned} VFX with no resume.";
                    continue;
                }
                if (!heldBurns.TryGetValue(burnSource, out var burn) || burn.Count != 1)
                    return $"the evidence row {row.Key} burned by a resume at block {burnedAt} has {(burn?.Count ?? 0)} held burn entries, not one.";
                if (burn[0].Height != burnedAt || burn[0].Address != row.Address || burn[0].Amount != row.Burned)
                    return $"the held burn entry {burn[0].Id} is not the one the evidence row {row.Key} gives (block {burn[0].Height}/{burnedAt}, amount {burn[0].Amount}/{row.Burned}).";
                if (SlashResumes.TakingEffectAt(burnedAt)?.HeldBurns.Any(h => h.OffenceKey == row.Key && h.Address == row.Address) != true)
                    return $"the evidence row {row.Key} was burned by a resume at block {burnedAt}, which no resume this node holds lists to take effect there.";
            }
            var held = rows.Where(r => r.Held == true).Select(r => SlashResumes.HeldSourceOf(r.Key)).ToHashSet(StringComparer.Ordinal);
            if (entries.FirstOrDefault(e => e.Kind == HeldKind && !held.Contains(e.Source)) is { } strayHold)
                return $"the hold entry {strayHold.Id} of block {strayHold.Height} names {strayHold.Source}, which no held evidence row gives.";
            var burned = rows.Where(r => r.HeldBurnedAtHeight != null).Select(r => SlashResumes.HeldBurnSourceOf(r.Key)).ToHashSet(StringComparer.Ordinal);
            if (entries.FirstOrDefault(e => e.Kind == HeldBurnKind && !burned.Contains(e.Source)) is { } strayBurn)
                return $"the held burn entry {strayBurn.Id} of block {strayBurn.Height} names {strayBurn.Source}, which no burned held evidence row gives.";
            // One Resume entry for every resume this state crossed, at its block, and none other.
            var resumes = Of(ResumeKind);
            if (entries.FirstOrDefault(e => e.Kind == ResumeKind && (e.Address != ResumeAddress || e.Amount != 0M || e.Source != SlashResumes.ResumeSourceOf(e.Height) || SlashResumes.At(e.Height) == null)) is { } strayResume)
                return $"the resume entry {strayResume.Id} of block {strayResume.Height} is not the entry of a resume this node holds.";
            var through = StateData.StateAppliedThrough;
            foreach (var resume in ResumesCrossed())
            {
                var effective = SlashResumes.EffectiveFrom(resume.Height);
                if (effective <= through)
                    foreach (var h in resume.HeldBurns)
                        if (SlashingEvidence.HeldBurnNoOp(h, effective, d) == null)
                            return $"the held burn of {h.OffenceKey} at block {effective} (the resume of block {resume.Height}) was not applied to this state (applied through block {through}).";
                if (!resumes.TryGetValue(SlashResumes.ResumeSourceOf(resume.Height), out var mine) || mine.Count != 1 || mine[0].Height != resume.Height)
                    return $"the resume at block {resume.Height} has {(mine?.Count ?? 0)} resume entries at its block, not one (applied through block {through}).";
            }
            return null;
        }

        /// <summary>The pinned resumes at or below the block this state is applied through, from the cap height: each wrote its entry at its block (and its held burns at the next).</summary>
        private static IEnumerable<SlashResume> ResumesCrossed()
        {
            var through = StateData.StateAppliedThrough;
            return Globals.SlashResumes.Where(r => r.Height <= through && SlashingEvidence.CapActive(r.Height));
        }

        /// <summary>
        /// The node's own check of its table against its evidence rows (<see cref="MismatchWithEvidence"/>), at start: a
        /// mismatch flags the state for a restore or rebuild (StateTreiStatusService.SetIncompleteApply), as other missing
        /// writes are, before this node signs a digest no other node holds. Returns the mismatch, or null. A check that
        /// cannot be made is logged and flags nothing: it is no evidence that the table is wrong.
        /// </summary>
        public static string? CheckAgainstEvidence(string when)
        {
            string? mismatch;
            try { mismatch = MismatchWithEvidence(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The slashing digest's table could not be checked against the evidence rows {when}: {ex.Message}", "SlashDigest.CheckAgainstEvidence()");
                return null;
            }
            if (mismatch != null)
                StateTreiStatusService.SetIncompleteApply($"The slashing digest does not match the evidence rows {when}: {mismatch}");
            return mismatch;
        }

        /// <summary>
        /// The stop (slashing design v1 §8): a quorum of otherwise valid texts for the block on this node's tip agree on a
        /// digest that is not this node's as of that tip. This node's slashing state is not the chain's. It refuses the block,
        /// bans no peer and rolls nothing back; the operator rebuilds the state or restores a snapshot. Block validation
        /// records it durably (StateTreiStatusService.SetSlashDigestOutvoted), which logs it once.
        /// </summary>
        public static NodeStateFaultException OutvotedFault(Block block, string local, string theirs, int agreeing, int need) =>
            new NodeStateFaultException(
                $"slashing digest: outvoted at block {block.Height}: {agreeing} of the {need} attestations it needs sign the digest {theirs} as of block {block.Height - 1}; " +
                $"this node's is {local}. This node's slashing state is not the chain's: rebuild the state ('rebuildstate') or restore a snapshot.");
    }
}
