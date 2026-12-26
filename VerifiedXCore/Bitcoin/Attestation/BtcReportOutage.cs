using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// A Bitcoin report needs two thirds of its signer set, and from SeatRolesHeight that set is P. A seat is suspended only for
    /// missing heartbeats (ValidatorSeats), so seats that heartbeat on time and never sign a report kept their places for
    /// good: more than a third of P doing so stopped every report. From <see cref="Globals.AttestationOutageSuspendHeight"/>
    /// such seats are removed, by evidence the chain can check.
    /// <list type="bullet">
    /// <item><b>A stalled report.</b> Any signer of a report's epoch may mine the report with the signatures it has, fewer than
    /// the quorum (<see cref="TransactionType.VBTC_V2_BTC_STALLED_REPORT"/>). It is verified as a report is, all but the
    /// count: it extends the attested state, its headers have their work and burial, every event its Merkle proof. A
    /// made-up hash cannot pass. It changes no coin; it is recorded under the state it extends.</item>
    /// <item><b>An outage.</b> A stalled report recorded on the attested state as it still stands (nothing mined since), at
    /// least <see cref="Globals.AttestationOutageBlocks"/> ago.</item>
    /// <item><b>Taking part.</b> A seat's signature over a recorded stalled report of the outage, carried in the record or
    /// endorsed in a heartbeat at or after the outage began. A record is incomplete, and earns nothing, when another record on
    /// the same state carries a vault event (with its proof) in a Bitcoin block it says held none: the same block, on its own
    /// branch. Two records can extend the state on different branches above the attested tip; a block of another branch is
    /// not one it said anything about.</item>
    /// <item><b>Suspension.</b> At a seats change point in an outage, a seat that took part in nothing is suspended (ValidatorSeats),
    /// out of P with nothing burned, unless fewer than <see cref="BtcAttestRules.MinSigners"/> seats took part (a fault every
    /// node shares must not empty P). It comes back only once a report signature of its own is on chain again.</item>
    /// </list>
    /// The tables here are derived from blocks alone, kept outside what a checkpoint commits. All of it ends at
    /// <see cref="Globals.BtcEventProofHeight"/> (<see cref="Active"/>).
    /// </summary>
    public static class BtcReportOutage
    {
        public const string StalledReports = "btc_stalled_reports";
        public const string Suspended = "btc_attestation_suspended";

        /// <summary>
        /// What a stalled report covers on the state it extends: its block and part (or the quiet range, block 0) and the block
        /// hash it names. One record each: a report that differs only in its headers or its signers covers the same, and is not
        /// recorded again. A cap per epoch instead would let withholders fill it with reports that skip a block and keep the
        /// true one out; distinct coverings need distinct Bitcoin blocks with vault events.
        /// </summary>
        public static string CoverageKey(AttestationMetaRow meta, BtcReport report) =>
            $"{BaseKey(meta)}|{report.BlockHeight}|{report.Part}|{report.BlockHash}";

        /// <summary>One recorded stalled report.</summary>
        public sealed class StalledReportRow
        {
            /// <summary>The report's hash.</summary>
            [BsonId] public string Id { get; set; } = "";
            public long Epoch { get; set; }
            public long AtVfxHeight { get; set; }
            /// <summary>The attested state it extends (<see cref="BaseKey"/>).</summary>
            public string BaseKey { get; set; } = "";
            /// <summary>What it covers there (<see cref="CoverageKey"/>).</summary>
            public string CoverageKey { get; set; } = "";
            /// <summary>The signers its transaction carried.</summary>
            public List<string> Signers { get; set; } = new();
            /// <summary>The Bitcoin block whose vault events it carries; 0 for none.</summary>
            public long EventBlock { get; set; }
            /// <summary>The Bitcoin blocks it says held no vault event (DoneFrom..DoneTo); none when DoneTo is below DoneFrom.</summary>
            public long DoneFrom { get; set; }
            public long DoneTo { get; set; }
            /// <summary>The hash of the block it names (<see cref="BtcReport.BlockHash"/>).</summary>
            public string? BlockHash { get; set; }
            /// <summary>
            /// Its branch above the attested tip: the hashes of the headers it carries from <see cref="BranchFrom"/> (the attested
            /// tip's next height) through its done range. Below <see cref="BranchFrom"/> every record on the state shares the attested headers.
            /// </summary>
            public long BranchFrom { get; set; }
            public List<string> BranchHashes { get; set; } = new();
            /// <summary>Another record on the same state shows a vault event in a block of this one's branch that this one says held none.</summary>
            public bool Incomplete { get; set; }
            /// <summary>From Globals.MarkedReportCountsOnHeight: the block that marked it incomplete (<see cref="Counts"/>). Null otherwise, so rows below the height stay as they were.</summary>
            public long? IncompleteAt { get; set; }
            /// <summary>The transaction that recorded it.</summary>
            public string TxHash { get; set; } = "";
            public long LastModifiedHeight { get; set; }
            /// <summary>Recorded under the evidence rule (<see cref="EvidenceRule"/>); only such records count for an outage from its height.</summary>
            public bool V2 { get; set; }
            /// <summary>The Bitcoin block the report names (0 for a quiet range).</summary>
            public long BlockHeight { get; set; }
            /// <summary>The positions of every event it carries.</summary>
            public List<long> Positions { get; set; } = new();
            /// <summary>The positions it covers in its block: above <see cref="After"/> through <see cref="Through"/>.</summary>
            public long After { get; set; }
            public long Through { get; set; }
            /// <summary>
            /// Its events carried as whole transactions, whose effect on vault coins the verifier read from their bytes: the only
            /// events that show another record left one out. Each with the earliest block from which a record could have known
            /// the event touched a vault (its vaults' and keys' registration; 0 for a coin recorded before this state).
            /// </summary>
            public List<ProvenEvent> Proven { get; set; } = new();
            /// <summary>The block each signer added to the record after it was made joined it (a later copy of the same report).</summary>
            public Dictionary<string, long>? AddedAt { get; set; }
        }

        /// <summary>An event of a record carried as a whole transaction (<see cref="StalledReportRow.Proven"/>).</summary>
        public sealed class ProvenEvent
        {
            public long Position { get; set; }
            public long Since { get; set; }
        }

        /// <summary>A seat suspended for an attestation outage, at the change point it was suspended.</summary>
        public sealed class SuspendedRow
        {
            [BsonId] public string Id { get; set; } = "";
            public long SuspendedAtHeight { get; set; }
            /// <summary>A report signature of its own reached the chain since it was suspended: it returns at its next sign of life
            /// whatever becomes of the stalled report it signed (<see cref="KeepEarnedReturns"/>).</summary>
            public bool Earned { get; set; }
            public long LastModifiedHeight { get; set; }
        }

        private static ILiteCollection<StalledReportRow> Rows(LiteDatabase? db) => (db ?? BtcAttestStore.Db).GetCollection<StalledReportRow>(StalledReports);
        private static ILiteCollection<SuspendedRow> SuspendedRows(LiteDatabase? db) => (db ?? BtcAttestStore.Db).GetCollection<SuspendedRow>(Suspended);

        /// <summary>The attested state a forward report extends: the events-through height and the part of a block still due.</summary>
        public static string BaseKey(AttestationMetaRow meta) => $"{meta.EventsThroughHeight}|{meta.PendingPartBlockHeight}|{meta.PendingNextPart}";

        /// <summary>
        /// Whether stalled reports are recorded and an outage suspends seats. Not from <see cref="Globals.BtcEventProofHeight"/>: the
        /// chain shows which seats have signed, not which had something to sign (one whose Bitcoin branch has nothing to report
        /// has not). A report short of its quorum then waits until enough seats sign, and a seat is suspended for missing
        /// heartbeats or for a finality outage.
        /// </summary>
        public static bool Active(long vfxHeight) => vfxHeight >= Globals.AttestationOutageSuspendHeight && !Ended(vfxHeight);

        /// <summary>
        /// From <see cref="Globals.BtcEventProofHeight"/>. The stalled reports recorded before it stay in their table and no rule reads
        /// them. The record of a seat suspended before it counts until the seat leaves that suspension: the Base signer list
        /// keeps such a seat, and new seats wait for it (ValidatorSeats.KeptOnBaseListOutsideP, Globals.KeptSeatsHoldJoinsHeight).
        /// </summary>
        private static bool Ended(long vfxHeight) => vfxHeight >= Globals.BtcEventProofHeight;

        /// <summary>
        /// From <see cref="Globals.StalledReportEvidenceHeight"/>: no record keeps another out. Every distinct stalled report that
        /// brings a signer of its epoch with no credit yet in the outage is recorded; one that a record already on the state shows
        /// leaving out an event is refused; a record is incomplete when another shows, from a whole transaction in a block it
        /// says held nothing or in its own block among the positions it covers, a vault event it left out, judged against the
        /// vaults and keys registered before it was recorded. Before it the first record of a covering refused every later one,
        /// so a few signers who recorded first (an incomplete report, a respelled one) left the honest seats no way to take part.
        /// </summary>
        public static bool EvidenceRule(long vfxHeight) => Active(vfxHeight) && vfxHeight >= Globals.StalledReportEvidenceHeight;

        /// <summary>
        /// How long a record that another one marks incomplete goes on counting for its signers, about an hour. Their nodes file the
        /// corrected report from the block that marks it: the marked one's credit is no longer in its way (<see cref="Fresh"/>), and
        /// it waits at most the ten minutes any stalled report does (BtcReportService.StalledAfter).
        /// </summary>
        public const long MarkedCountsOnBlocks = 300;

        /// <summary>
        /// Whether a record counts for its signers at <paramref name="height"/>: a complete one, and from
        /// <see cref="Globals.MarkedReportCountsOnHeight"/> one marked incomplete less than <see cref="MarkedCountsOnBlocks"/> ago. A record
        /// is judged against the vaults registered before the block that recorded it, and was signed before that block: a vault
        /// registered in between, with a payment in a Bitcoin block the report covers, makes a report that was true when it was
        /// signed incomplete, and shown so a block before the change point it had its signers suspended.
        /// </summary>
        private static bool Counts(StalledReportRow r, long height) =>
            !r.Incomplete || (r.IncompleteAt is long at && height - at < MarkedCountsOnBlocks);

        private static void Mark(StalledReportRow r, long vfxHeight)
        {
            r.Incomplete = true;
            if (vfxHeight >= Globals.MarkedReportCountsOnHeight) r.IncompleteAt = vfxHeight;
        }

        /// <summary>From <see cref="Globals.OutageRowsBoundHeight"/>: a seat's record speaks only for the suspension it was written at.</summary>
        public static bool RowsBound(long vfxHeight) => vfxHeight >= Globals.OutageRowsBoundHeight;

        // ── Recording ───────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Why a stalled report is refused in the block at <paramref name="vfxHeight"/>, or null. Below the height every one is.
        /// A forward report only (not a backfill, a header replacement or a rewind), one per covering of the state it extends
        /// (<see cref="CoverageKey"/>), and valid as a report in everything but the count of its signatures.
        /// </summary>
        public static string? Refusal(BtcReport report, long vfxHeight, long reportTime, LiteDatabase? db = null) =>
            Judge(report, vfxHeight, reportTime, db, out _);

        private static string? Judge(BtcReport report, long vfxHeight, long reportTime, LiteDatabase? db, out BtcReportOutcome? outcome)
        {
            outcome = null;
            if (Ended(vfxHeight)) return "stalled Bitcoin reports are no longer recorded";
            if (!Active(vfxHeight)) return "stalled Bitcoin reports are not recorded before their height";
            if (report.Rewind != null || report.ReplaceAbove != 0 || report.Scope != BtcReport.ScopeAll)
                return "a stalled report is a forward report";
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return "the Bitcoin view has not started";
            if (EvidenceRule(vfxHeight))
            {
                // What state alone refuses, before the report is verified (cheap work first).
                var hash = report.Hash();
                var existing = Rows(db).FindById(hash);
                if (existing != null && (!existing.V2 || existing.Incomplete)) return "a stalled report of this block is recorded already on this state";
                if (Fresh(report, meta, existing, vfxHeight, db).Count == 0)
                    return existing != null ? "a stalled report of this block is recorded already on this state" : "every signer of this stalled report has taken part already in this outage";
                if (existing == null)
                {
                    var claim = Claim(meta, report, vfxHeight);
                    if (Rows(db).Find(r => r.BaseKey == claim.BaseKey && r.V2).ToList().Any(other => Omits(claim, other)))
                        return "this stalled report leaves out a vault event another record on this state proves";
                }
            }
            else
            {
                var coverage = CoverageKey(meta, report);
                if (Rows(db).Exists(r => r.CoverageKey == coverage)) return "a stalled report of this block is recorded already on this state";
            }
            outcome = BtcReportVerifier.Verify(report, vfxHeight, reportTime, db, stalled: true);
            return outcome.Ok ? null : outcome.Error;
        }

        /// <summary>
        /// The signers a stalled report brings that count for the outage and have no credit yet: members of its epoch's set, not
        /// slashed, not among the signers of a complete record on the attested state as it stands, nor of the record of this
        /// same report. Each record needs one, so the records of an outage are bounded by the seats.
        /// </summary>
        private static List<string> Fresh(BtcReport report, AttestationMetaRow meta, StalledReportRow? existing, long vfxHeight, LiteDatabase? db)
        {
            var set = BtcAttestStore.SignerSet(report.SignerEpoch, db);
            if (set == null) return new List<string>();
            var members = new HashSet<string>(set.Addresses, StringComparer.Ordinal);
            members.ExceptWith(ValidatorBond.SlashedAmong(set.Addresses, vfxHeight, db));
            var key = BaseKey(meta);
            var credited = new HashSet<string>(Rows(db).Find(r => r.BaseKey == key && r.V2 && !r.Incomplete).SelectMany(r => r.Signers), StringComparer.Ordinal);
            if (existing != null) credited.UnionWith(existing.Signers);
            return (report.Signatures ?? new List<BtcReportSignature>()).Select(s => s.ValidatorAddress)
                .Where(a => !string.IsNullOrEmpty(a) && members.Contains(a) && !credited.Contains(a))
                .Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
        }

        /// <summary>How many signers a stalled report brings that count for the outage and have no credit yet (see <see cref="Fresh"/>).</summary>
        public static int FreshSignerCount(BtcReport report, long vfxHeight, LiteDatabase? db = null)
        {
            var meta = BtcAttestStore.GetMeta(db);
            return meta == null ? 0 : Fresh(report, meta, Rows(db).FindById(report.Hash()), vfxHeight, db).Count;
        }

        /// <summary>What a stalled report says on the state it extends, as a record (before its proof is read).</summary>
        private static StalledReportRow Claim(AttestationMetaRow meta, BtcReport report, long vfxHeight)
        {
            var row = new StalledReportRow
            {
                Id = report.Hash(), Epoch = report.SignerEpoch, AtVfxHeight = vfxHeight, BaseKey = BaseKey(meta), CoverageKey = CoverageKey(meta, report),
                BlockHeight = report.BlockHeight, V2 = true, BlockHash = report.BlockHash, BranchFrom = meta.TipHeight + 1,
                Positions = report.Events.Select(e => e.Position).Distinct().OrderBy(p => p).ToList(),
                Signers = (report.Signatures ?? new List<BtcReportSignature>()).Select(s => s.ValidatorAddress).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList(),
            };
            row.After = meta.PendingNextPart != 0 ? meta.PendingLastPosition : -1;
            row.Through = report.Final ? long.MaxValue : (row.Positions.Count > 0 ? row.Positions[^1] : row.After);
            (row.EventBlock, row.DoneFrom, row.DoneTo) = Range(meta, report);
            for (var h = row.BranchFrom; h <= row.DoneTo && h - row.BranchFrom < report.Headers.Count; h++)
                row.BranchHashes.Add(BtcHeader.TryParse(report.Headers[(int)(h - row.BranchFrom)], out var header) && header != null ? header.Hash : "");
            return row;
        }

        /// <summary>The block whose events a report carries, and the blocks it says held none (none when DoneTo is below DoneFrom).</summary>
        private static (long EventBlock, long DoneFrom, long DoneTo) Range(AttestationMetaRow meta, BtcReport report)
        {
            if (meta.PendingNextPart != 0) return (report.BlockHeight, 1, 0); // the next part of a block: it says nothing of other blocks
            if (report.BlockHeight > 0) return (report.Events.Count > 0 ? report.BlockHeight : 0, meta.EventsThroughHeight + 1, report.BlockHeight - 1);
            return (0, meta.EventsThroughHeight + 1, meta.EventsThroughHeight + BtcAttestRules.QuietBlocks);
        }

        /// <summary>
        /// The events of a verified report carried as whole transactions, with the earliest block from which a record could have
        /// known each touched a vault: the registration of the vault key a new coin pays, 0 for a coin recorded before this state,
        /// and for a coin made earlier in the same report that event's. A position takes the earliest of its effects.
        /// </summary>
        private static List<ProvenEvent> ProvenEvents(BtcReport report, BtcReportOutcome outcome, LiteDatabase? db)
        {
            var made = new Dictionary<string, long>(StringComparer.Ordinal);
            var result = new List<ProvenEvent>();
            foreach (var ev in report.Events.OrderBy(e => e.Position))
            {
                if (string.IsNullOrEmpty(ev.TxHex)) continue; // a spend-only event names its coins on the signers' word
                string txid;
                try { txid = BtcMerkle.TxidOfStripped(VerifiedXCore.Utilities.BoundedDecode.Hex(ev.TxHex, BtcTxInclusion.MaxTxBytes)); }
                catch (FormatException) { continue; }
                long? since = null;
                foreach (var effect in outcome.Effects.Where(e => e.Txid == txid && !e.IsFreeze))
                {
                    long at;
                    if (effect.IsSpend) at = made.TryGetValue(effect.Outpoint, out var madeAt) ? madeAt : 0;
                    else at = BtcAttestStore.ScriptRow(effect.ScriptHex, db)?.CreatedAtVfxHeight ?? long.MaxValue;
                    since = since == null ? at : Math.Min(since.Value, at);
                }
                if (since == null) continue;
                foreach (var effect in outcome.Effects.Where(e => e.Txid == txid && !e.IsSpend && !e.IsFreeze))
                    made[effect.Outpoint] = since.Value;
                result.Add(new ProvenEvent { Position = ev.Position, Since = since.Value });
            }
            return result;
        }

        /// <summary>
        /// Applies a mined stalled report (StateData.UpdateTreis): verified again against the state it lands on, then recorded
        /// with what it covers, and each record on the same state marked incomplete when the other shows it left an event out.
        /// </summary>
        public static void Apply(Transaction tx, long vfxHeight, LiteDatabase? db = null)
        {
            if (!BtcReport.TryParse(tx?.Data, out var report, out _) || report == null) return;
            var refusal = Judge(report, vfxHeight, tx!.Timestamp, db, out var outcome);
            if (refusal != null)
            {
                ErrorLogUtility.LogError($"Stalled Bitcoin report {tx.Hash} at block {vfxHeight} was not recorded: {refusal}", "BtcReportOutage.Apply()");
                return;
            }
            var meta = BtcAttestStore.GetMeta(db)!;
            if (EvidenceRule(vfxHeight))
            {
                ApplyWithEvidence(report, tx, outcome!, meta, vfxHeight, db);
                return;
            }
            var row = new StalledReportRow
            {
                Id = report.Hash(), Epoch = report.SignerEpoch, AtVfxHeight = vfxHeight, BaseKey = BaseKey(meta), CoverageKey = CoverageKey(meta, report), TxHash = tx.Hash,
                Signers = (report.Signatures ?? new List<BtcReportSignature>()).Select(s => s.ValidatorAddress).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList(),
                LastModifiedHeight = StateWriteContext.WriteHeight,
            };
            if (meta.PendingNextPart != 0)
                (row.EventBlock, row.DoneFrom, row.DoneTo) = (report.BlockHeight, 1, 0); // the next part of a block: it says nothing of other blocks
            else if (report.BlockHeight > 0)
                (row.EventBlock, row.DoneFrom, row.DoneTo) = (report.Events.Count > 0 ? report.BlockHeight : 0, meta.EventsThroughHeight + 1, report.BlockHeight - 1);
            else
                (row.EventBlock, row.DoneFrom, row.DoneTo) = (0, meta.EventsThroughHeight + 1, meta.EventsThroughHeight + BtcAttestRules.QuietBlocks);
            row.BlockHash = report.BlockHash;
            row.BranchFrom = meta.TipHeight + 1;
            // The verifier accepted these headers as extending the attested tip, in order.
            for (var h = row.BranchFrom; h <= row.DoneTo && h - row.BranchFrom < report.Headers.Count; h++)
                row.BranchHashes.Add(BtcHeader.TryParse(report.Headers[(int)(h - row.BranchFrom)], out var header) && header != null ? header.Hash : "");

            var col = Rows(db);
            // Records on a state the chain has left say nothing any more (a return a suspended seat earned by one is kept).
            var stale = col.Find(r => r.BaseKey != row.BaseKey).ToList();
            if (stale.Count > 0) KeepEarnedReturns(vfxHeight, db);
            foreach (var s in stale) col.Delete(s.Id);
            foreach (var other in col.Find(r => r.BaseKey == row.BaseKey).ToList())
            {
                if (Omits(row, other)) row.Incomplete = true;
                if (!other.Incomplete && Omits(other, row))
                {
                    other.Incomplete = true;
                    other.LastModifiedHeight = StateWriteContext.WriteHeight;
                    col.Update(other);
                }
            }
            col.Upsert(row);
            LogUtility.Log($"Stalled Bitcoin report {row.Id} recorded at block {vfxHeight}: {row.Signers.Count} signature(s) of epoch {row.Epoch}{(row.Incomplete ? ", incomplete" : "")}.", "BtcReportOutage.Apply()");
        }

        /// <summary>
        /// Records a stalled report under the evidence rule: a report already recorded takes the new signers it brings; a new one
        /// is recorded with what it covers and the events it proves, and every record on the same state it shows leaving out an
        /// event is marked incomplete.
        /// </summary>
        private static void ApplyWithEvidence(BtcReport report, Transaction tx, BtcReportOutcome outcome, AttestationMetaRow meta, long vfxHeight, LiteDatabase? db)
        {
            var col = Rows(db);
            var existing = col.FindById(report.Hash());
            if (existing != null)
            {
                var added = Fresh(report, meta, existing, vfxHeight, db);
                existing.Signers = existing.Signers.Concat(added).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
                // When each joined: a seat suspended after the record was made earns its return by a signature added since.
                existing.AddedAt ??= new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var a in added) existing.AddedAt[a] = vfxHeight;
                existing.LastModifiedHeight = StateWriteContext.WriteHeight;
                col.Update(existing);
                LogUtility.Log($"Stalled Bitcoin report {existing.Id}: {added.Count} more signature(s) at block {vfxHeight}.", "BtcReportOutage.Apply()");
                return;
            }
            var row = Claim(meta, report, vfxHeight);
            row.TxHash = tx.Hash;
            row.Proven = ProvenEvents(report, outcome, db);
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            var stale = col.Find(r => r.BaseKey != row.BaseKey).ToList();
            if (stale.Count > 0) KeepEarnedReturns(vfxHeight, db);
            foreach (var s in stale) col.Delete(s.Id);
            foreach (var other in col.Find(r => r.BaseKey == row.BaseKey && r.V2).ToList())
            {
                if (Omits(row, other)) row.Incomplete = true;
                if (!other.Incomplete && Omits(other, row))
                {
                    Mark(other, vfxHeight);
                    other.LastModifiedHeight = StateWriteContext.WriteHeight;
                    col.Update(other);
                }
            }
            col.Upsert(row);
            LogUtility.Log($"Stalled Bitcoin report {row.Id} recorded at block {vfxHeight}: {row.Signers.Count} signature(s) of epoch {row.Epoch}{(row.Incomplete ? ", incomplete" : "")}.", "BtcReportOutage.Apply()");
        }

        /// <summary>
        /// From the height, a report or rewind reached its quorum and was applied: every stalled report recorded before it is
        /// dropped. Attestation was not stopped, and a rewind can bring the attested state back to the one an earlier stalled
        /// report was recorded on (the same <see cref="BaseKey"/>): its age and signers must not count again for a state the
        /// chain left and came back to. The seats suspended for an outage stay suspended until they sign.
        /// </summary>
        public static void OnReportMined(long vfxHeight, LiteDatabase? db = null)
        {
            if (!Active(vfxHeight)) return;
            KeepEarnedReturns(vfxHeight, db);
            Rows(db).DeleteAll();
        }

        /// <summary>
        /// Before stalled reports are dropped: each suspended seat whose report signature on chain names one of them keeps the
        /// return it earned (<see cref="SuspendedRow.Earned"/>), which would otherwise go with the record it signed.
        /// </summary>
        private static void KeepEarnedReturns(long vfxHeight, LiteDatabase? db)
        {
            var col = SuspendedRows(db);
            // From OutageRowsBoundHeight a record whose seat has left the suspension it records (one left before the height) goes.
            if (RowsBound(vfxHeight))
                foreach (var left in col.FindAll().ToList().Where(r => !IsSuspended(r.Id, vfxHeight, db)))
                    col.Delete(left.Id);
            foreach (var row in col.Find(r => !r.Earned).ToList())
            {
                if (HeldBack(row.Id, row.SuspendedAtHeight, vfxHeight, db)) continue;
                row.Earned = true;
                row.LastModifiedHeight = StateWriteContext.WriteHeight;
                col.Update(row);
            }
        }

        /// <summary>
        /// Whether <paramref name="r"/> says a Bitcoin block held no vault event that <paramref name="by"/> shows one in: the same
        /// block, not one at the same height on another branch. A record on a branch the other signers did not follow, with an
        /// event in one of its own blocks (one block of work on mainnet), would otherwise make every honest record that says its
        /// own block at that height was empty incomplete, and suspend the seats that signed it.
        /// </summary>
        private static bool Omits(StalledReportRow r, StalledReportRow by)
        {
            if (!r.V2 || !by.V2)
                return by.EventBlock > 0 && r.DoneFrom <= by.EventBlock && by.EventBlock <= r.DoneTo && OnBranchOf(r, by.EventBlock, by.BlockHash);
            // Under the evidence rule: only an event read from a whole transaction, and one whose vault was known when r was
            // recorded (a vault or key registered later, watched from a block below, says nothing of what r could see).
            var evidence = by.Proven.Where(e => e.Since < r.AtVfxHeight).ToList();
            if (evidence.Count == 0 || by.BlockHeight <= 0) return false;
            if (r.DoneFrom <= by.BlockHeight && by.BlockHeight <= r.DoneTo && OnBranchOf(r, by.BlockHeight, by.BlockHash)) return true;
            // The same block (same state, so the same part): an event among the positions r covers that r does not carry.
            return r.BlockHeight == by.BlockHeight && string.Equals(r.BlockHash, by.BlockHash, StringComparison.Ordinal)
                && evidence.Any(e => e.Position > r.After && e.Position <= r.Through && !r.Positions.Contains(e.Position));
        }

        /// <summary>
        /// Whether the block at <paramref name="height"/> with <paramref name="hash"/> is the one on <paramref name="r"/>'s branch. Below
        /// the attested tip's next height both are the attested header (the verifier holds each report to it). Above it, the header
        /// <paramref name="r"/> carries there; when it carries none there it said nothing of another block there either.
        /// </summary>
        private static bool OnBranchOf(StalledReportRow r, long height, string? hash)
        {
            if (height < r.BranchFrom) return true;
            var at = height - r.BranchFrom;
            return at < r.BranchHashes.Count && string.Equals(r.BranchHashes[(int)at], hash, StringComparison.Ordinal);
        }

        /// <summary>
        /// Whether a stalled report is recorded with every one of <paramref name="signers"/> already: under the evidence rule a
        /// record takes the signers a later copy of the same report brings, so a node holding more sends them.
        /// </summary>
        public static bool RecordedWithAll(string reportHash, IEnumerable<string> signers, long vfxHeight, LiteDatabase? db = null)
        {
            var row = Rows(db).FindById(reportHash);
            if (row == null) return false;
            if (!EvidenceRule(vfxHeight) || !row.V2 || row.Incomplete) return true;
            return signers.All(a => row.Signers.Contains(a, StringComparer.Ordinal));
        }

        /// <summary>Whether a report hash is one of a recorded stalled report.</summary>
        public static bool IsRecorded(string reportHash, LiteDatabase? db = null) => Rows(db).FindById(reportHash) != null;

        /// <summary>The recorded stalled reports on the attested state as it stands, complete ones only.</summary>
        public static List<StalledReportRow> OnTheCurrentState(LiteDatabase? db = null)
        {
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return new List<StalledReportRow>();
            var key = BaseKey(meta);
            return Rows(db).Find(r => r.BaseKey == key && !r.Incomplete).OrderBy(r => r.AtVfxHeight).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
        }

        // ── The outage ──────────────────────────────────────────────────────────────────────────────────────

        /// <summary>An attestation outage: since when, and who took part in it.</summary>
        public sealed record Outage(long Since, HashSet<string> TookPart);

        /// <summary>
        /// The outage at the block at <paramref name="height"/>, or null: a stalled report recorded on the attested state as it
        /// still stands, at least <see cref="Globals.AttestationOutageBlocks"/> before. Any report or rewind mined since moved
        /// the state, and there is none.
        /// </summary>
        public static Outage? At(long height, LiteDatabase? db = null)
        {
            if (!Active(height)) return null;
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return null;
            var key = BaseKey(meta);
            // From the evidence rule only records made under it count: one made under the old rule may have kept others out.
            var all = EvidenceRule(height) ? Rows(db).Find(r => r.BaseKey == key && r.V2).ToList() : Rows(db).Find(r => r.BaseKey == key).ToList();
            if (all.Count == 0) return null;
            var since = all.Min(r => r.AtVfxHeight);
            if (height - since < Globals.AttestationOutageBlocks) return null;
            var tookPart = new HashSet<string>(StringComparer.Ordinal);
            var complete = all.Where(r => Counts(r, height)).ToList();
            var hashes = complete.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var r in complete) tookPart.UnionWith(r.Signers);
            if (EvidenceRule(height))
            {
                // An endorsement counts under the record's own epoch only: there it is a signature the report could carry.
                foreach (var r in complete) tookPart.UnionWith(EndorsersUnder(r.Epoch, r.Id, since, db));
                return new Outage(since, tookPart);
            }
            foreach (var (address, entry) in EndorsementsFrom(since, height, db))
                if (hashes.Contains(entry.ReportHash)) tookPart.Add(address);
            return new Outage(since, tookPart);
        }

        /// <summary>The addresses whose heartbeats endorsed <paramref name="reportHash"/> under <paramref name="epoch"/>'s set, from <paramref name="fromHeight"/>.</summary>
        private static IEnumerable<string> EndorsersUnder(long epoch, string reportHash, long fromHeight, LiteDatabase? db)
        {
            var set = BtcAttestStore.SignerSet(epoch, db);
            if (set?.Endorsements == null) yield break;
            foreach (var (address, entries) in set.Endorsements)
                if (entries.Any(e => e.ReportHash == reportHash && e.AtVfxHeight >= fromHeight)) yield return address;
        }

        /// <summary>The endorsements heartbeats carried from <paramref name="fromHeight"/> on, under the epochs since then.</summary>
        private static IEnumerable<(string Address, ReportEndorsementEntry Entry)> EndorsementsFrom(long fromHeight, long height, LiteDatabase? db)
        {
            for (var epoch = Math.Max(0, BtcAttestRules.EpochOf(fromHeight) - 1); epoch <= BtcAttestRules.EpochOf(height); epoch++)
            {
                var set = BtcAttestStore.SignerSet(epoch, db);
                if (set?.Endorsements == null) continue;
                foreach (var (address, entries) in set.Endorsements)
                    foreach (var entry in entries.Where(e => e.AtVfxHeight >= fromHeight))
                        yield return (address, entry);
            }
        }

        // ── Suspension and return ───────────────────────────────────────────────────────────────────────────

        /// <summary>Records that a seat was suspended for an attestation outage at this change point.</summary>
        public static void NoteSuspended(string address, long height, LiteDatabase? db = null) =>
            SuspendedRows(db).Upsert(new SuspendedRow { Id = address, SuspendedAtHeight = height, LastModifiedHeight = StateWriteContext.WriteHeight });

        /// <summary>Whether this address is a seat suspended for an attestation outage (its endorsements are taken, so it can come back).</summary>
        public static bool IsSuspended(string? address, LiteDatabase? db = null) =>
            !string.IsNullOrEmpty(address) && SuspendedRows(db).FindById(address) != null;

        /// <summary>
        /// <see cref="IsSuspended(string?, LiteDatabase?)"/> as judged at <paramref name="vfxHeight"/>. From
        /// <see cref="Globals.OutageRowsBoundHeight"/> only while the address's seat is still in the suspension its record was
        /// written at: a record an earlier suspension left says nothing of a later one.
        /// </summary>
        public static bool IsSuspended(string? address, long vfxHeight, LiteDatabase? db = null)
        {
            if (!RowsBound(vfxHeight)) return IsSuspended(address, db);
            var seat = VerifiedXCore.Services.ValidatorSeats.Row(address, db);
            return seat is { State: VerifiedXCore.Services.SeatState.Suspended, SuspendedForFinality: false } && SuspendedAt(seat.Address, seat.SuspendedAtHeight, db);
        }

        /// <summary>Whether this address holds a record of an attestation-outage suspension made at <paramref name="suspendedAt"/>.</summary>
        public static bool SuspendedAt(string address, long suspendedAt, LiteDatabase? db = null) =>
            SuspendedRows(db).FindById(address) is { } row && row.SuspendedAtHeight == suspendedAt;

        /// <summary>
        /// Whether a seat suspended at <paramref name="suspendedAt"/> must stay out though it has shown a sign of life: it was
        /// suspended for an attestation outage, and no report signature of its own is on chain since (a heartbeat endorsement of
        /// a mined or recorded report, or its signature in a recorded stalled report). A heartbeat alone would bring it back
        /// to stall again. From <see cref="Globals.BtcEventProofHeight"/> none is held back: a heartbeat brings it back as any other.
        /// </summary>
        public static bool HeldBack(string address, long suspendedAt, long height, LiteDatabase? db = null)
        {
            var row = SuspendedRows(db).FindById(address);
            if (row == null || row.SuspendedAtHeight != suspendedAt || row.Earned || Ended(height)) return false;
            var counted = Rows(db).FindAll().Where(r => Counts(r, height)).ToList();
            if (counted.Any(r => r.AtVfxHeight >= suspendedAt && r.Signers.Contains(address, StringComparer.Ordinal))) return false;
            // A signature added to a record made before the suspension, at or after it.
            if (counted.Where(r => r.AddedAt != null).Any(r => r.AddedAt!.TryGetValue(address, out var at) && at >= suspendedAt)) return false;
            if (EvidenceRule(height))
            {
                // An endorsement under the report's own epoch: a complete recorded one's, or the epoch whose set records it mined.
                if (counted.Any(r => EndorsersUnder(r.Epoch, r.Id, suspendedAt, db).Contains(address, StringComparer.Ordinal))) return false;
                for (var epoch = Math.Max(0, BtcAttestRules.EpochOf(suspendedAt) - 1); epoch <= BtcAttestRules.EpochOf(height); epoch++)
                {
                    var set = BtcAttestStore.SignerSet(epoch, db);
                    if (set?.Endorsements == null || set.MinedReports == null || !set.Endorsements.TryGetValue(address, out var entries)) continue;
                    if (entries.Any(e => e.AtVfxHeight >= suspendedAt && set.MinedReports.Contains(e.ReportHash, StringComparer.Ordinal))) return false;
                }
                return true;
            }
            foreach (var (endorser, entry) in EndorsementsFrom(suspendedAt, height, db))
            {
                if (endorser != address) continue;
                // A complete recorded stalled report or a mined one: an incomplete record earns nothing, here as in At().
                if (Rows(db).FindById(entry.ReportHash) is { Incomplete: false } || Mined(entry.ReportHash, suspendedAt, height, db)) return false;
            }
            return true;
        }

        /// <summary>The seat came back (or left): it is no longer held to the attestation rule.</summary>
        public static void Forget(string address, LiteDatabase? db = null) => SuspendedRows(db).Delete(address);

        private static bool Mined(string reportHash, long fromHeight, long height, LiteDatabase? db)
        {
            for (var epoch = Math.Max(0, BtcAttestRules.EpochOf(fromHeight) - 1); epoch <= BtcAttestRules.EpochOf(height); epoch++)
                if (BtcAttestStore.SignerSet(epoch, db)?.MinedReports?.Contains(reportHash, StringComparer.Ordinal) == true) return true;
            return false;
        }
    }
}
