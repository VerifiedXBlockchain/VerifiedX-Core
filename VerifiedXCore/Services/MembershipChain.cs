using System.Collections.Concurrent;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The caster committee as the chain carries it. Membership records reach a node apart from the blocks, so two nodes at
    /// one tip could hold different committees and give one block two verdicts. From Globals.MembershipChainHeight every
    /// record rides on a block: promotions, demotions, departures and holds in the block's hashed run
    /// (<see cref="Block.MembershipRun"/>, in force from the next block), elections and seed resets in its carried record
    /// (<see cref="Block.MembershipRecord"/>, in force from that block, tied to it by the new committee's certificate). The
    /// committee for a height is then read from the blocks below it, the same on every node that holds them.
    ///
    /// The chain starts at the first block at or after the height whose run begins with the pinned anchor record
    /// (Globals.MembershipAnchorRecordHash); until then, and for every height up to that block, the records this node
    /// holds decide as before.
    ///
    /// What the chain carried is kept in a small collection next to the blocks, one row per carrying block. A row is
    /// believed only while the block store holds the block it names, so a rollback, a reorg or a restore needs no step of
    /// its own here: a row for a block that is gone is not read, and a block written at that height
    /// replaces it.
    /// </summary>
    public static class MembershipChain
    {
        private const string COLLECTION_NAME = "rsrv_membership_chain";

        /// <summary>How many blocks past its effective height a record may still be carried. Signers keep their mark on it for
        /// as long (CasterMembershipStore.SignedMarkReleaseMarginBlocks), so a record whose signers have let go of it can
        /// no longer land, and two differently signed records at one sequence are never both carryable.</summary>
        public const int CarryWindowBlocks = 30;

        /// <summary>
        /// How many blocks past Globals.MembershipChainHeight the chain must have started by (from
        /// Globals.MembershipChainStartRequiredHeight, <see cref="NotStartedRefusal"/>). Every producer that holds the anchor
        /// carries it on the first block it makes at or after the height (<see cref="AttachPending"/>).
        /// </summary>
        public const long StartWindowBlocks = 1_000;

        /// <summary>The most records an ordinary block carries.</summary>
        public const int MaxRunRecords = 8;

        /// <summary>The most records the block that starts the chain carries (the anchor and the records signed after it).</summary>
        public const int MaxActivationRunRecords = 64;

        /// <summary>The records a run may carry. Elections and seed resets go in the carried record.</summary>
        public static bool IsRunType(string? changeType) =>
            changeType is "Promotion" or "Demotion" or "Departure" or VreeElection.MaintenanceHoldChangeType;

        /// <summary>
        /// Whether a block at <paramref name="height"/> may still carry <paramref name="record"/> by its effective height:
        /// at most <see cref="CarryWindowBlocks"/> after it. Only while the chain's rules judge that height.
        /// </summary>
        public static bool MayStillCarry(CasterMembershipRecord record, long height) =>
            record != null && ActiveAt(height) && height <= record.EffectiveFromHeight + CarryWindowBlocks;

        /// <summary>The records a block carries in its carried record (Block.MembershipRecord), in force from that block.</summary>
        public static bool IsCarriedType(string? changeType) =>
            changeType is VreeElection.EmergencyElectionChangeType or VreeElection.ScheduledRotationChangeType or CasterMembershipStore.BootstrapResetChangeType;

        /// <summary>One block that carried records.</summary>
        public class ChainRow
        {
            /// <summary>The block's height.</summary>
            public long Id { get; set; }
            public string BlockHash { get; set; } = "";
            /// <summary>True for a run (in force from the next block); false for a carried election or reset (in force from this block).</summary>
            public bool IsRun { get; set; }
            public List<CasterMembershipRecord> Records { get; set; } = new();
        }

        /// <summary>The answers kept, each with the tip it was read at: the block itself, as in <see cref="RowsUpTo"/>.</summary>
        private static readonly ConcurrentDictionary<string, (Block? Tip, List<CasterMembershipRecord>? Records)> _cache = new(StringComparer.Ordinal);

        /// <summary>The block whose validation is running in this flow (BlockValidatorService), or null.</summary>
        private static readonly AsyncLocal<Block?> _judged = new();

        /// <summary>Whether a block is being judged in this flow: committee reads then come from the chain and that block only.</summary>
        public static bool IsJudging => _judged.Value != null;

        /// <summary>The height of the block being judged in this flow, or null.</summary>
        public static long? JudgedHeight => _judged.Value?.Height;

        /// <summary>The block being judged in this flow, or null.</summary>
        internal static Block? JudgedBlock => _judged.Value;

        /// <summary>
        /// From Globals.ReportV3RemainderRulesHeight, the anchor shipped in the release when <paramref name="block"/> is the block
        /// that starts the chain by carrying it (no chain below it, its run beginning with the anchor); else null. That block's
        /// certificate is the anchor committee's: the casters the anchor names are the ones producing at the chain's start, so
        /// it is judged by them, downloaded or not. Before, it was the one block a downloaded chain took with no certificate.
        /// </summary>
        public static CasterMembershipRecord? AnchorStartedBy(Block? block)
        {
            if (block == null || !Configured || block.Height < Globals.ReportV3RemainderRulesHeight || block.Height < Globals.MembershipChainHeight)
                return null;
            if (block.MembershipRun is not { Count: > 0 } run || run[0] == null
                || !string.Equals(run[0].RecordHash, Globals.MembershipAnchorRecordHash, StringComparison.OrdinalIgnoreCase))
                return null;
            if (ShippedAnchor() is not { } anchor || ChainBefore(block.Height) != null) return null;
            return anchor;
        }

        /// <summary>
        /// Marks this flow as judging <paramref name="block"/> until the result is disposed. Every committee read inside it
        /// (the certificate, the transactions' votes and senders) then reads the chain's record, or the election or reset
        /// the block itself carries, and never a record this node holds that the block does not carry.
        /// </summary>
        public static IDisposable Judging(Block? block)
        {
            var prior = _judged.Value;
            _judged.Value = block;
            return new Restore(prior);
        }

        private sealed class Restore : IDisposable
        {
            private readonly Block? _prior;
            public Restore(Block? prior) => _prior = prior;
            public void Dispose() => _judged.Value = _prior;
        }

        /// <summary>
        /// The election or reset the block being judged carries, when it is valid, takes effect at <paramref name="height"/>
        /// (the block's own) and extends <paramref name="onChain"/>; else null.
        /// </summary>
        public static CasterMembershipRecord? CarriedByJudgedBlock(long height, CasterMembershipRecord onChain)
        {
            var block = _judged.Value;
            if (block == null || block.Height != height || block.MembershipRecord is not { } carried || !IsCarriedType(carried.ChangeType)) return null;
            if (carried.RecordSeq != onChain.RecordSeq + 1 || !string.Equals(carried.PrevRecordHash, onChain.RecordHash, StringComparison.OrdinalIgnoreCase)) return null;
            return VreeElection.JudgeCarried(block) == VreeElection.CarriedVerdict.Valid ? carried : null;
        }
        private const int CacheSize = 512;

        private static LiteDB.ILiteCollection<ChainRow>? Collection() => DbContext.DB?.GetCollection<ChainRow>(COLLECTION_NAME);

        /// <summary>Whether the chain's rules can start at all on this network.</summary>
        public static bool Configured => Globals.MembershipChainHeight != long.MaxValue && !string.IsNullOrEmpty(Globals.MembershipAnchorRecordHash);

        // ── Reads ────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The chain's records in force for a block at <paramref name="height"/>, oldest first: the anchor, then every record
        /// the blocks from the chain's first block carried, a run up to the block before <paramref name="height"/> and a
        /// carried record up to <paramref name="height"/> itself. Null when the chain's rules do not judge that height (the
        /// chain has not started below it): the records this node holds decide there.
        /// </summary>
        public static List<CasterMembershipRecord>? ChainAt(long height) => Cached(height, carriedAtHeight: true);

        /// <summary>As <see cref="ChainAt"/>, without what the block at <paramref name="height"/> itself carries: the records a
        /// carried election or reset at that height must extend.</summary>
        public static List<CasterMembershipRecord>? ChainBefore(long height) => Cached(height, carriedAtHeight: false);

        /// <summary>
        /// The committee field of a V2 attestation of <paramref name="block"/> (rule D spec 2.2), from chain data only: '-'
        /// where the chain does not judge the block's height; the election or reset the block validly carries; else the last
        /// record the chain has in force before the block. Read as block validation reads it (inside <see cref="Judging"/>),
        /// never from a record this node merely holds. False when the block is not on this node's chain (its parent is not
        /// the block this node holds below it) or carries a record that cannot be judged yet: nothing is signed then, since
        /// the records before the block depend on its parent. A verifier (<paramref name="parentHere"/> false) reads the field
        /// for a block whose parent it does not hold as it reads that block's attestors, from the chain it holds.
        /// </summary>
        public static bool TryCommitteeField(Block block, out string field, bool parentHere = true)
        {
            field = AttestationV2.None;
            if (parentHere && block.Height > 0)
            {
                var tip = Globals.LastBlock;
                var parentHash = tip != null && tip.Height == block.Height - 1 ? tip.Hash : BlockchainData.StoredBlockHashAt(block.Height - 1);
                if (parentHash != block.PrevHash) return false;
            }
            var before = ChainBefore(block.Height);
            if (before == null || before.Count == 0) return true;
            if (block.MembershipRecord is { } carried && IsCarriedType(carried.ChangeType))
            {
                using (Judging(block))
                {
                    var verdict = VreeElection.JudgeCarried(block);
                    if (verdict == VreeElection.CarriedVerdict.CannotJudge) return false;
                    if (verdict == VreeElection.CarriedVerdict.Valid)
                    {
                        field = carried.RecordHash.ToLowerInvariant();
                        return true;
                    }
                }
            }
            field = before[^1].RecordHash.ToLowerInvariant();
            return true;
        }

        private static List<CasterMembershipRecord>? Cached(long height, bool carriedAtHeight)
        {
            if (!Configured || height <= Globals.MembershipChainHeight) return null;
            var tip = Globals.LastBlock;
            var key = $"{height}|{carriedAtHeight}|{tip?.Height}|{tip?.Hash}";
            // Read as the next block came in, an answer may hold that block's records. A rollback can bring this tip back, read from the
            // store again, so the answer is another tip's then, whenever it was kept.
            if (_cache.TryGetValue(key, out var known) && ReferenceEquals(known.Tip, tip)) return known.Records;
            var result = Compute(carriedAtHeight ? height : height - 1, height);
            if (_cache.Count >= CacheSize) _cache.Clear();
            if (ReferenceEquals(Globals.LastBlock, tip)) _cache[key] = (tip, result);
            return result;
        }

        /// <summary>The records of the rows up to <paramref name="upTo"/>, a run only below <paramref name="height"/>.</summary>
        private static List<CasterMembershipRecord>? Compute(long upTo, long height)
        {
            if (upTo < Globals.MembershipChainHeight || Collection() == null) return null;
            var records = new List<CasterMembershipRecord>();
            var started = false;
            foreach (var row in HeldRows(Globals.MembershipChainHeight, upTo))
            {
                if (row.IsRun && row.Id >= height) continue; // a run is in force from the block after it
                if (!started)
                {
                    if (!row.IsRun || row.Records.Count == 0 || !string.Equals(row.Records[0].RecordHash, Globals.MembershipAnchorRecordHash, StringComparison.OrdinalIgnoreCase))
                        continue; // only a run that begins with the anchor starts the chain
                    started = true;
                }
                records.AddRange(row.Records);
            }
            return started ? records : null;
        }

        /// <summary>The rows up to a tip that are believed (<see cref="Holds"/>), as read at that tip.</summary>
        private sealed record RowsAtTip(Block Tip, long Height, List<ChainRow> Rows);
        private static volatile RowsAtTip? _rowsAtTip;

        /// <summary>
        /// The rows of blocks <paramref name="from"/> to <paramref name="to"/> that are believed (<see cref="Holds"/>), oldest
        /// first. Peers name the heights they ask about, so a height costs no read of its own: the rows up to the tip are read
        /// and checked once for that tip. A row above it (its block is stored and not the tip yet, or was rolled back) is
        /// checked each time.
        /// </summary>
        private static IEnumerable<ChainRow> HeldRows(long from, long to)
        {
            var tip = Globals.LastBlock;
            if (tip == null) return ReadRows(from, to);
            var height = tip.Height;
            var rows = RowsUpTo(tip, height).Where(r => r.Id >= from && r.Id <= to);
            return to <= height ? rows : rows.Concat(ReadRows(Math.Max(from, height + 1), to));
        }

        /// <summary>
        /// The believed rows up to <paramref name="tip"/>. Its hash names every block below it, so they stay the same while it
        /// is the tip, and the next block adds only its own. The tip is known by the block itself, not by its hash: a rollback
        /// reads the new tip from the store, so what was read while blocks were being removed is not used once they are back.
        /// Rows are kept only in place of the ones this reading began with: a late reading replaces no newer one.
        /// </summary>
        private static List<ChainRow> RowsUpTo(Block tip, long height)
        {
            var kept = _rowsAtTip;
            if (kept != null && ReferenceEquals(kept.Tip, tip) && kept.Height == height) return kept.Rows;
            List<ChainRow> rows;
            if (kept != null && kept.Height == height - 1 && !string.IsNullOrEmpty(tip.PrevHash) && string.Equals(kept.Tip.Hash, tip.PrevHash, StringComparison.Ordinal))
                rows = ReadRows(height, height) is { Count: > 0 } added ? kept.Rows.Concat(added).ToList() : kept.Rows;
            else
                rows = ReadRows(0, height);
            if (ReferenceEquals(Globals.LastBlock, tip)) Interlocked.CompareExchange(ref _rowsAtTip, new RowsAtTip(tip, height, rows), kept);
            return rows;
        }

        private static List<ChainRow> ReadRows(long from, long to) =>
            Collection()?.Query().Where(x => x.Id >= from && x.Id <= to).OrderBy(x => x.Id).ToList().Where(Holds).ToList() ?? new List<ChainRow>();

        /// <summary>
        /// Whether the block store holds the block a row names. A row for a block that is not there (rolled back, replaced,
        /// or not written yet: its row is written first) is not read, and a read never removes it: a read between a row's
        /// write and its block's would otherwise take the row away from the block about to be stored. Only the write at a
        /// height replaces or removes the row there (<see cref="WriteRow"/>).
        /// </summary>
        private static bool Holds(ChainRow row) => string.Equals(BlockchainData.GetBlockHashByHeight(row.Id), row.BlockHash, StringComparison.Ordinal);

        /// <summary>
        /// The heights in (<paramref name="from"/>, <paramref name="to"/>] at which the chain's record in force changes: the
        /// block after one that carried a run, and a block that carried an election or reset. A record's effective height
        /// is only the earliest it may be carried, so reading the record in force at these heights (and at
        /// <paramref name="from"/>) finds every committee that governed a block of the span.
        /// </summary>
        public static List<long> ChangeHeights(long from, long to)
        {
            if (!Configured || Collection() == null || to <= from) return new List<long>();
            return HeldRows(from, to)
                .Select(row => row.IsRun ? row.Id + 1 : row.Id)
                .Where(h => h > from && h <= to)
                .ToList();
        }

        /// <summary>The record in force for a block at <paramref name="height"/>, or null when the chain does not judge it.</summary>
        public static CasterMembershipRecord? RecordFor(long height) => ChainAt(height)?.LastOrDefault();

        /// <summary>Whether the chain's rules judge a block at <paramref name="height"/>.</summary>
        public static bool ActiveAt(long height) => ChainAt(height) != null;

        /// <summary>The chain's record at a sequence number as of a block at <paramref name="height"/>, or null (below the anchor too).</summary>
        public static Func<long, CasterMembershipRecord?> BySeqAt(long height)
        {
            var chain = ChainAt(height) ?? new List<CasterMembershipRecord>();
            return seq => BySeq(chain, seq);
        }

        /// <summary>
        /// The record of <paramref name="chain"/> at a sequence number, or null; the last one where it is there twice. The chain's records
        /// are in the order of their numbers (each extends the one before it, <see cref="RunRefusal"/>), so the list is halved, not gone
        /// through: a term is walked back one record at a time (VreeElection.TermOf), at any height a peer names.
        /// </summary>
        internal static CasterMembershipRecord? BySeq(IReadOnlyList<CasterMembershipRecord> chain, long seq)
        {
            var (from, to) = (0, chain.Count); // the last record numbered seq or less is before "to"
            while (from < to)
            {
                var middle = from + (to - from) / 2;
                if (chain[middle].RecordSeq <= seq) from = middle + 1;
                else to = middle;
            }
            return from > 0 && chain[from - 1] is { } last && last.RecordSeq == seq ? last : null;
        }

        // ── Judging a run ────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// From Globals.MembershipChainStartRequiredHeight, why a block more than <see cref="StartWindowBlocks"/> past
        /// Globals.MembershipChainHeight is refused because the membership chain has not started: neither below it nor with
        /// its own run (which then begins with the anchor; <see cref="RunRefusal"/> judges the rest). Until the chain starts a
        /// downloaded block needs no caster certificate (BlockValidatorService.DownloadNeedsCertificate), so a chain that never
        /// carried the anchor kept a node that synced it on blocks any producer key could make. The anchor is pinned by hash:
        /// a chain that carries it is governed by its committee from the block after.
        /// </summary>
        public static string? NotStartedRefusal(Block block)
        {
            if (!Configured) return null;
            // From Globals.ReportV3RemainderRulesHeight, with the anchor shipped in the release so every producer can carry it,
            // there is no window: a block at the chain's height or past it follows the anchor or carries it. Downloaded
            // blocks of a window were taken without a certificate, and a peer feeding a fresh node could make them.
            var noWindow = block.Height >= Globals.ReportV3RemainderRulesHeight && ShippedAnchor() != null;
            if (noWindow ? block.Height < Globals.MembershipChainHeight
                    : block.Height < Globals.MembershipChainStartRequiredHeight || block.Height - Globals.MembershipChainHeight <= StartWindowBlocks)
                return null;
            if (ChainBefore(block.Height) != null) return null;
            if (block.MembershipRun is { Count: > 0 } run && run[0] != null
                && string.Equals(run[0].RecordHash, Globals.MembershipAnchorRecordHash, StringComparison.OrdinalIgnoreCase))
                return null;
            return noWindow
                ? $"the membership chain has not started: a block from block {Globals.MembershipChainHeight} follows the anchor record, or carries it"
                : $"the membership chain has not started {StartWindowBlocks} blocks after block {Globals.MembershipChainHeight}: a block past that follows the anchor record, or carries it";
        }

        /// <summary>
        /// The anchor record shipped in the release (Globals.MembershipAnchorRecordJson), when it is there and hashes to the
        /// pinned anchor hash; else null. A release constant: the same on every node of a release.
        /// </summary>
        public static CasterMembershipRecord? ShippedAnchor()
        {
            var json = Globals.MembershipAnchorRecordJson;
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(Globals.MembershipAnchorRecordHash)) return null;
            try
            {
                var record = BoundedJson.Parse(json, BoundedJson.ValidatorApi).ToObject<CasterMembershipRecord>();
                return record != null && string.Equals(record.RecordHash, Globals.MembershipAnchorRecordHash, StringComparison.OrdinalIgnoreCase)
                    && CasterMembershipStore.ComputeRecordHash(record) == record.RecordHash ? record : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// The height of the block that has to start the chain by carrying <paramref name="first"/>, where that is the first record of all
        /// and the release ships it (<see cref="NotStartedRefusal"/> takes no other block there); null where the chain begins otherwise.
        /// </summary>
        internal static long? StartingWith(CasterMembershipRecord first) =>
            Configured && first.RecordSeq == 0 && string.Equals(first.RecordHash, Globals.MembershipAnchorRecordHash, StringComparison.OrdinalIgnoreCase)
                && ShippedAnchor() != null ? Math.Max(Globals.MembershipChainHeight, Globals.ReportV3RemainderRulesHeight) : null;

        /// <summary>
        /// Whether this node can judge the records <paramref name="block"/> carries now (<see cref="Judging"/>, <see cref="RunRefusal"/>): the block
        /// is on its tip, whose state is complete, and the records in force before it are here, unless its run begins with the anchor.
        /// </summary>
        public static bool CanJudge(Block block)
        {
            var tip = Globals.LastBlock;
            return Configured && block.Height >= Globals.MembershipChainHeight
                && tip != null && block.Height == tip.Height + 1 && block.PrevHash == tip.Hash && StateData.StateAppliedThrough >= tip.Height
                && (ChainBefore(block.Height) != null
                    || string.Equals(block.MembershipRun?.FirstOrDefault()?.RecordHash, Globals.MembershipAnchorRecordHash, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Why the run <paramref name="block"/> carries is not one this chain can take at its height, or null. Reads the
        /// block, the blocks below it and nothing else: no clock, no tip, no record this node holds.
        /// </summary>
        public static string? RunRefusal(Block block)
        {
            if (NotStartedRefusal(block) is { } notStarted) return notStarted;
            var run = block.MembershipRun;
            if (run == null || run.Count == 0) return null;
            if (block.Height < Globals.MembershipChainHeight) return null; // not the block's below the height (dropped)
            if (!Configured) return "this network has no membership chain";
            if (block.MembershipRecord != null) return "a block carries either a run or a carried record, not both";
            if (run.Any(r => r == null)) return "an empty entry in the run";

            var governing = RecordFor(block.Height);
            var activation = governing == null;
            if (run.Count > (activation ? MaxActivationRunRecords : MaxRunRecords))
                return $"{run.Count} records, more than the {(activation ? MaxActivationRunRecords : MaxRunRecords)} a block carries";

            CasterMembershipRecord prev;
            var from = 0;
            if (activation)
            {
                // The chain starts here: the run begins with the pinned anchor, trusted by its pin, not by its signatures.
                var anchor = run[0];
                if (!string.Equals(anchor.RecordHash, Globals.MembershipAnchorRecordHash, StringComparison.OrdinalIgnoreCase))
                    return "the chain has not started, and the run does not begin with the anchor record";
                if (CasterMembershipStore.FieldHoldingTheSeparator(anchor) is { } f) return $"the anchor's {f} holds the payload separator";
                if (CasterMembershipStore.ComputeRecordHash(anchor) != anchor.RecordHash) return "the anchor's fields do not hash to its record hash";
                if (anchor.Casters == null || anchor.Casters.Count == 0) return "the anchor has no casters";
                if (block.Height >= Globals.MembershipRunFormHeight && anchor.Signatures is { Count: > 0 }) return "the anchor carries signatures, and nothing reads them";
                prev = anchor;
                from = 1;
            }
            else prev = governing!;

            var chained = new List<CasterMembershipRecord>(ChainAt(block.Height) ?? new List<CasterMembershipRecord>());
            if (activation) chained.Add(run[0]);
            CasterMembershipRecord? BySeq(long seq) => MembershipChain.BySeq(chained, seq);
            for (var i = from; i < run.Count; i++)
            {
                var r = run[i];
                if (activation && IsCarriedType(r.ChangeType))
                {
                    // An election or a seed reset that took effect before the chain started is kept, not reverted.
                    if (r.RecordSeq != prev.RecordSeq + 1 || !string.Equals(r.PrevRecordHash, prev.RecordHash, StringComparison.OrdinalIgnoreCase))
                        return $"seq {r.RecordSeq} does not extend the chain's record seq {prev.RecordSeq}";
                    if (PreChainReplacementRefusal(r, prev, block.Height, BySeq) is { } notKept) return $"seq {r.RecordSeq}: {notKept}";
                    if (FormRefusal(r, prev) is { } form) return form;
                    chained.Add(r);
                    prev = r;
                    continue;
                }
                if (!IsRunType(r.ChangeType)) return $"seq {r.RecordSeq}: a {r.ChangeType} record is not carried in a run";
                if (r.RecordSeq != prev.RecordSeq + 1 || !string.Equals(r.PrevRecordHash, prev.RecordHash, StringComparison.OrdinalIgnoreCase))
                    return $"seq {r.RecordSeq} does not extend the chain's record seq {prev.RecordSeq}";
                if (r.EffectiveFromHeight > block.Height) return $"seq {r.RecordSeq} takes effect at {r.EffectiveFromHeight}, after this block";
                // Records signed before the chain started were in force already: the anchor's block carries them at any age.
                if (!activation && block.Height > r.EffectiveFromHeight + CarryWindowBlocks)
                    return $"seq {r.RecordSeq} took effect at {r.EffectiveFromHeight}; a block carries it at most {CarryWindowBlocks} blocks later";
                if (!CasterMembershipStore.ValidateSuccessor(prev, r, out var why, bySeq: BySeq, atHeight: block.Height - 1))
                    return $"seq {r.RecordSeq}: {why}";
                if (FormRefusal(r, prev) is { } notItsForm) return notItsForm;
                chained.Add(r);
                prev = r;
            }
            return null;

            string? FormRefusal(CasterMembershipRecord r, CasterMembershipRecord before) => block.Height < Globals.MembershipRunFormHeight ? null
                : MembershipRecordForm.RunRefusal(r, MembershipRecordForm.SignersOf(r, before)) is { } refusal ? $"seq {r.RecordSeq}: {refusal}" : null;
        }

        /// <summary>
        /// Why an election or seed reset in the run that starts the chain is not one that took effect before it, or null. An
        /// election rode on the block at its effective height, which this chain holds: that block must carry exactly this
        /// record. A seed reset rode on no block before the chain: it must be the hard-coded seed set with two seed
        /// signatures (each seed checked the stall on its own clock before signing). Either took effect before this block.
        /// </summary>
        private static string? PreChainReplacementRefusal(CasterMembershipRecord r, CasterMembershipRecord prev, long height, Func<long, CasterMembershipRecord?> bySeq)
        {
            if (CasterMembershipStore.FieldHoldingTheSeparator(r) is { } f) return $"its {f} holds the payload separator";
            if (CasterMembershipStore.ComputeRecordHash(r) != r.RecordHash) return "its fields do not hash to its record hash";
            if (r.EffectiveFromHeight >= height) return $"it takes effect at {r.EffectiveFromHeight}, not before this block";
            if (r.EffectiveFromHeight <= prev.EffectiveFromHeight) return "effective height not advancing";
            // As a carried record is judged at the block it rode on (VreeElection.JudgeCarried); none can below the burn height.
            if (CasterMembershipStore.SeatsDepartedRefusal(prev, r, r.EffectiveFromHeight) is { } seatsSlashed) return seatsSlashed;
            if (r.ChangeType == CasterMembershipStore.BootstrapResetChangeType)
                return CasterMembershipStore.ValidateBootstrapReset(r, long.MaxValue, out var why) ? null : why;
            // An election is judged on its own, against the record before it as this run carries it, on this chain's
            // blocks: never on the stored copy's carried record or certificate, both outside the block hash (a node that
            // downloaded the block without them must reach the same verdict as one that has them).
            return VreeElection.PreChainElectionRefusal(r, prev, bySeq);
        }

        /// <summary>
        /// A caster's refusal to certify the block that starts the chain when its run would put in force a committee older
        /// than an election or seed reset this node holds: that record cannot be carried later (it rides only on the block at
        /// its effective height), so the chain would start with a committee that may no longer have live signers. The
        /// certifying committee holds what replaced it, so a run that leaves it out is not certified. Null otherwise.
        /// Caster side only (ConsensusCertificateHelper, ConsensusAttestationPublisher): no block verdict reads it.
        /// </summary>
        public static string? ActivationSigningRefusal(Block block)
        {
            if (block?.MembershipRun is not { Count: > 0 } run || !Configured || block.Height < Globals.MembershipChainHeight) return null;
            if (ChainBefore(block.Height) != null) return null; // not the block that starts the chain
            var last = run[^1];
            var held = CasterMembershipStore.HeldForHeight(block.Height);
            // Nor a start that puts in force an election or reset this node does not hold as in force: a ratified rung
            // that never produced its block is valid by its signatures, and only the committee in force can tell.
            foreach (var r in run.Skip(1).Where(r => IsCarriedType(r.ChangeType)))
                if (held == null || held.RecordSeq < r.RecordSeq
                    || !string.Equals(CasterMembershipStore.GetBySeq(r.RecordSeq)?.RecordHash, r.RecordHash, StringComparison.OrdinalIgnoreCase))
                    return $"the run that starts the membership chain puts in force the {r.ChangeType} seq {r.RecordSeq}, which is not in force here";
            if (held == null || held.RecordSeq <= last.RecordSeq) return null;
            for (var seq = last.RecordSeq + 1; seq <= held.RecordSeq; seq++)
                if (CasterMembershipStore.GetBySeq(seq) is { } skipped && IsCarriedType(skipped.ChangeType))
                    return $"the run that starts the membership chain ends at seq {last.RecordSeq} and leaves out the {skipped.ChangeType} seq {skipped.RecordSeq} in force here";
            return null;
        }

        // ── Producing ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Puts on a block being crafted the records this node holds that extend the chain's record and that the block may
        /// carry (before the chain starts: the anchor and the records after it). Each is judged as a verifier judges it
        /// (<see cref="RunRefusal"/>), and the run stops at the first that would not pass, so the producer never builds a
        /// block its own validation refuses. Nothing held, or nothing that may go yet: no run.
        /// </summary>
        public static void AttachPending(Block block)
        {
            if (block == null) return;
            block.MembershipRun = null;
            if (!Configured || block.Height < Globals.MembershipChainHeight || block.MembershipRecord != null) return;
            try
            {
                var head = RecordFor(block.Height);
                CasterMembershipRecord? prev;
                var run = new List<CasterMembershipRecord>();
                if (head == null)
                {
                    prev = CasterMembershipStore.GetSince(-1).FirstOrDefault(r => string.Equals(r.RecordHash, Globals.MembershipAnchorRecordHash, StringComparison.OrdinalIgnoreCase))
                        ?? ShippedAnchor(); // the copy the release ships, for a node that never received it
                    if (prev == null) return; // this node does not hold the anchor: another producer starts the chain
                    run.Add(block.Height >= Globals.MembershipRunFormHeight ? MembershipRecordForm.Unsigned(prev) : prev);
                    block.MembershipRun = run;
                    if (RunRefusal(block) != null) { block.MembershipRun = null; return; }
                }
                else prev = head;

                var cap = head == null ? MaxActivationRunRecords : MaxRunRecords;
                while (run.Count < cap && CasterMembershipStore.GetBySeq(prev.RecordSeq + 1) is { } next)
                {
                    run.Add(MembershipRecordForm.Stored(next, MembershipRecordForm.SignersOf(next, prev))); // also one an earlier build stored
                    block.MembershipRun = run;
                    if (RunRefusal(block) != null) { run.RemoveAt(run.Count - 1); break; }
                    prev = next;
                }
                block.MembershipRun = run.Count > 0 ? run : null;
            }
            catch (Exception ex)
            {
                block.MembershipRun = null;
                ErrorLogUtility.LogError($"Could not put the pending membership records on block {block.Height}: {ex.Message}", "MembershipChain.AttachPending()");
            }
        }

        // ── Writes ───────────────────────────────────────────────────────────────────────────────

        /// <summary>A block's records could not be noted: the block is not written (BlockchainData.AddBlock).</summary>
        public sealed class RowWriteException : Exception
        {
            public RowWriteException(long height, Exception inner) : base($"the membership records of block {height} could not be noted: {inner.Message}", inner) { }
        }

        /// <summary>Tests only: makes the next row writes fail, as a full disk or a closed store would.</summary>
        internal static Func<bool>? FailRowWriteForTests;

        /// <summary>Tests only: runs once a block's row is written, before the block is (another reader in that gap).</summary>
        internal static Action<Block>? AfterRowWrittenForTests;

        /// <summary>
        /// Called before a block is written to the store, which only follows if this returns: the records the block carries
        /// are noted for its height, or a row left at that height by a block no longer there is dropped. Written first, so a
        /// stored block always has its row. A crash between the two leaves a row naming a block the store does not hold,
        /// which is never read (<see cref="Holds"/>). Throws <see cref="RowWriteException"/> when the row cannot be written:
        /// the block is then not written either and is judged again. The block was judged first (<see cref="RunRefusal"/>,
        /// VreeElection.PrepareBlockRecord).
        /// </summary>
        public static void WriteRow(Block block)
        {
            if (block == null || block.Height < Globals.MembershipChainHeight || !Configured) return;
            try
            {
                if (FailRowWriteForTests?.Invoke() == true) throw new IOException("row write failed (test)");
                var col = Collection() ?? throw new InvalidOperationException("the block store is not open");
                if (block.MembershipRun is { Count: > 0 } run)
                    col.Upsert(new ChainRow { Id = block.Height, BlockHash = block.Hash, IsRun = true, Records = run.ToList() });
                else if (block.MembershipRecord != null && ActiveAt(block.Height) && VreeElection.JudgeCarried(block) == VreeElection.CarriedVerdict.Valid)
                    col.Upsert(new ChainRow { Id = block.Height, BlockHash = block.Hash, IsRun = false, Records = new List<CasterMembershipRecord> { block.MembershipRecord } });
                else
                    col.Delete(block.Height);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not note the membership records of block {block.Height}: {ex.Message}; the block is not written.", "MembershipChain.WriteRow()");
                throw new RowWriteException(block.Height, ex);
            }
            finally { _cache.Clear(); }
            AfterRowWrittenForTests?.Invoke(block);
        }

        /// <summary>
        /// Called once a block is written to the store: this node's own records follow what the chain now holds, and the
        /// casters it works with follow the committee the block's run puts in force from the next block, or the one that
        /// stays in office when the chain went on without a record this node held. Both are brought to the chain again after
        /// every block, so a crash before this runs leaves nothing the next block does not fix.
        /// </summary>
        public static void AfterCommit(Block block)
        {
            if (block == null || block.Height < Globals.MembershipChainHeight || !Configured) return;
            _cache.Clear();
            try
            {
                if (ChainAt(block.Height + 1) is { } chain)
                {
                    var changed = CasterMembershipStore.FollowChain(chain, block.Height + 1);
                    if (block.MembershipRun is { Count: > 0 } || (changed && Globals.IsChainSynced))
                        CasterMembershipService.ReconcileBlockCastersToRecord(chain[^1]);
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not bring this node's membership records to the chain at block {block.Height}: {ex.Message}", "MembershipChain.AfterCommit()");
            }
        }

        /// <summary>Tests only: forgets cached answers.</summary>
        internal static void ResetForTests()
        {
            _cache.Clear();
            _rowsAtTip = null;
        }
    }
}
