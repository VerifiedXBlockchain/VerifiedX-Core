using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The one gate in front of every signature a validator can be held to: a block attestation
    /// (<see cref="AttestationGuard"/>) and an emergency election record (<see cref="CasterMembershipStore.TryMarkElectionSigned"/>).
    /// What each signed is kept by those two stores for <see cref="Globals.SigningRecordBlocks"/> heights; this class
    /// decides when the node may not sign at all, because it cannot be sure of what it signed:
    /// <list type="bullet">
    /// <item>another process holds the same data (one writer only);</item>
    /// <item>the operator asked to clear the record: the record is kept, and the node signs nothing slashable for the
    /// window instead;</item>
    /// <item>the node started with no record at all (its config database was missing, as after a wiped data folder): once
    /// synced it signs nothing slashable for the window, counted from its tip. On a chain younger than the window
    /// nothing is waited, or a new network could never start: every height it may have signed is at or below that tip,
    /// and a block there is already certified.</item>
    /// <item>the node started (every start, from <see cref="Globals.SlashableMessageV2Height"/>): it signs nothing slashable
    /// at or below its count tip + <see cref="RestartFloorBlocks"/>, the count tip being the larger of its tip when the
    /// databases opened and its tip when it synced. A disk restored by up to 12 blocks, or a record that lost its last
    /// writes, cannot then sign a height again. Kept in memory only: every start sets it again. Only the operator's resume
    /// statement (<see cref="ResumeAfterRestart"/>) lifts it early.</item>
    /// <item>the node was outvoted on the slashing digest (StateTreiStatusService.SetSlashDigestOutvoted): its slashing
    /// state is not the chain's, and it signs nothing until a rebuild or a snapshot restore clears the mark.</item>
    /// <item>the node saw a text by its own key that the record lacks (<see cref="OwnKeyAlarm"/>): it signs nothing slashable
    /// through that height + <see cref="RestartFloorBlocks"/> in that height's chain epoch (<see cref="Extend"/>), stored beside
    /// any other silence and never in place of it.</item>
    /// </list>
    /// Node-local: nothing here changes what a block or a record means to anyone else. Heartbeats are not slashable and
    /// are never held back here. What the record holds is on disk before the signature over it is made (<see cref="Durable"/>).
    /// </summary>
    public static class SigningRecord
    {
        internal const string COLLECTION_NAME = "rsrv_signing_record";
        internal const string LockFileName = "rsrvsigning.lock";

        /// <summary>Heights at or below <see cref="SilencedThrough"/> are not signed (Id = 1).</summary>
        public class SilenceRow
        {
            public int Id { get; set; } = 1;
            public long SilencedThrough { get; set; }
            public string Reason { get; set; } = "";
            public long SetAtUnix { get; set; }
            /// <summary>
            /// The node started with no record and has not yet counted its silence (it counts it once synced). Kept here, not
            /// only in memory: the start creates the config database, so a node stopped before counting would otherwise start
            /// next time as one whose record was always there.
            /// </summary>
            public bool PendingNoRecord { get; set; }
            /// <summary>
            /// For the silence counted because the node started with no record: the chain epoch in force at the tip it was
            /// counted from. A height of a later epoch (<see cref="ChainEpochs"/>) is outside it, since nothing signed
            /// before the count names that epoch. Null for every other silence, which covers every epoch.
            /// </summary>
            public long? CountedInEpoch { get; set; }
            /// <summary>
            /// The own-key alarm's silence (<see cref="Extend"/>), kept beside the one above so neither widens or replaces the
            /// other: heights through it of chain epoch <see cref="AlarmEpoch"/> or an earlier one are not signed (0: none).
            /// </summary>
            public long AlarmThrough { get; set; }
            /// <summary>The chain epoch of the latest text the alarm silenced for: a height of a later epoch is outside it.</summary>
            public long AlarmEpoch { get; set; }
            public string AlarmReason { get; set; } = "";
        }

        /// <summary>What <see cref="Extend"/> did.</summary>
        public enum ExtendOutcome
        {
            /// <summary>The alarm's silence was written through the height asked.</summary>
            Extended,
            /// <summary>A silence in force already covers the heights asked, in their epoch: nothing written.</summary>
            AlreadyCovered,
            /// <summary>The missing-record wait is not yet counted: the record is known to be incomplete, nothing written.</summary>
            RecordPending,
            /// <summary>The record could not be read or written.</summary>
            Unwritable,
        }

        /// <summary>What <see cref="Extend"/> did, and the silence that covers the heights asked.</summary>
        /// <param name="Outcome">What was done.</param>
        /// <param name="Through">The height the covering silence reaches (-1 when unwritable).</param>
        /// <param name="AlarmWasInForce">The alarm's own silence was already above the tip before the call.</param>
        public readonly record struct Extension(ExtendOutcome Outcome, long Through, bool AlarmWasInForce);

        /// <summary>
        /// The restart floor: 1 (the next height) + 10 (ForkChoiceUtility.MAX_REORG_DEPTH) + 2 (the sync slack). A node signs
        /// only at its tip or the next height, so a disk restored by k ≤ 12 blocks has signed nothing above its count tip + 13.
        /// </summary>
        public const long RestartFloorBlocks = 13;

        /// <summary>The phrase a resume must carry verbatim (<see cref="ResumeAfterRestart"/>), so it is never made by accident.</summary>
        public const string ResumeStatementPhrase = "not-restored-or-copied";

        /// <summary>What the operator states by resuming.</summary>
        public const string ResumeStatement =
            "This node's disk was not restored from a snapshot or backup, and no other copy of this node's key or signing record exists that may have signed.";

        private static readonly object Mut = new();

        /// <summary>
        /// Evidence can name any height inside <see cref="SlashingEvidence.WindowBlocks"/> of a block, so the attestation guard
        /// must remember at least that many heights, or a node could sign again at a height it has forgotten while evidence of
        /// the first signature still counts. Checked at every start: a build that breaks it does not run.
        /// </summary>
        internal static void AssertRetentionCoversEvidenceWindow()
        {
            if (AttestationGuard.RetainHeights < SlashingEvidence.WindowBlocks)
                throw new InvalidOperationException(
                    $"The attestation guard keeps {AttestationGuard.RetainHeights} heights, fewer than the evidence window of {SlashingEvidence.WindowBlocks}.");
        }
        private static FileStream? _writerLock;
        private static bool _anotherWriter;
        /// <summary>The pending wait, when it could not be written at start: held for this process at least.</summary>
        private static bool _noRecordAtStart;
        /// <summary>Tests on AttestationGuard's memory store keep the silence in memory too (no database open).</summary>
        private static bool _memory;
        private static SilenceRow? _memoryRow;
        /// <summary>Set at every start: the floor is not yet counted, so nothing slashable from the V2 height is signed.</summary>
        private static bool _floorPending;
        /// <summary>The tip when the databases opened, part of the count tip (-1: none).</summary>
        private static long _tipAtOpen = -1;
        /// <summary>Heights from the V2 height at or below this are not signed (0: no floor).</summary>
        private static long _floorThrough;
        /// <summary>The chain epoch in force at the count tip: a height of a later epoch is outside the floor.</summary>
        private static long _floorEpoch;
        /// <summary>
        /// The own-key alarm's silence held in this process (<see cref="Extend"/>): set before its write and kept until a write
        /// that covers it is on disk, so a write that fails leaves the node refusing through the same heights and epoch scope
        /// in this process. A restart forgets it; the alarm writes it again at the text's next sighting.
        /// </summary>
        private static HeldAlarm? _alarmInProcess;

        private sealed record HeldAlarm(long Through, long Epoch, string Reason);

        /// <summary>
        /// Production start-up (StartupService.StartupDatabase), once the databases are open: takes the one-writer lock
        /// beside the databases, notes whether the record was there when they opened, and sets the restart floor pending
        /// with the tip they opened at (<paramref name="tipAtOpen"/>).
        /// </summary>
        internal static void OnStart(bool recordExisted, string databasePath, long tipAtOpen)
        {
            AssertRetentionCoversEvidenceWindow();
            lock (Mut)
            {
                _noRecordAtStart = false;
                _floorPending = true;
                _floorThrough = 0;
                _tipAtOpen = tipAtOpen;
                CasterLogUtility.Log($"SIGNING-RECORD: started at tip {tipAtOpen}; once synced, nothing slashable is signed for {RestartFloorBlocks} blocks from the V2 height.", "CERT");
                try
                {
                    _writerLock?.Dispose();
                    _writerLock = new FileStream(Path.Combine(databasePath, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    _anotherWriter = false;
                }
                catch (Exception ex)
                {
                    _writerLock = null;
                    _anotherWriter = true;
                    ErrorLogUtility.LogError($"SIGNING-RECORD: another process holds {LockFileName} ({ex.Message}); this node signs nothing slashable.", "SigningRecord.OnStart");
                }
                if (!recordExisted)
                {
                    CasterLogUtility.Log($"SIGNING-RECORD: no signing record at start; once synced, nothing slashable is signed for {Globals.SigningRecordBlocks} blocks.", "CERT");
                    // Kept in the record, so a stop before it is counted does not lose it; in memory only if that fails.
                    _noRecordAtStart = !(TryRead(out var row) && SaveUnsafe(row, row?.SilencedThrough ?? 0, row?.Reason ?? "", pendingNoRecord: true, row?.CountedInEpoch) != null);
                }
            }
        }

        /// <summary>
        /// Production start-up, where the node first counts as synced (StartupService.DownloadBlocksOnStart): counts the
        /// restart floor from <paramref name="tip"/> at once, so an elector that is not a caster is not floored only when it
        /// is first asked for a rung. Not counted during a resync or a fork recovery; the next signing question counts it then.
        /// </summary>
        internal static void OnSynced(long tip)
        {
            lock (Mut) CountFloorUnsafe(tip);
        }

        /// <summary>The restart floor through the count tip + <see cref="RestartFloorBlocks"/>, once synced and not resyncing.</summary>
        private static void CountFloorUnsafe(long tip)
        {
            if (!_floorPending) return;
            // A tip read while catching up, resyncing or recovering may be one the node is about to leave.
            if (!Globals.IsChainSynced || Globals.IsResyncing || ForkRecoveryUtility.IsRecoveryInProgress) return;
            var countTip = Math.Max(_tipAtOpen, tip);
            _floorThrough = countTip + RestartFloorBlocks;
            _floorEpoch = ChainEpochs.EpochAt(Globals.ChainEpochList, countTip);
            _floorPending = false;
            CasterLogUtility.Log($"SIGNING-RECORD: restart floor counted at tip {countTip} (tip at open {_tipAtOpen}, synced tip {tip}): nothing slashable from height {Globals.SlashableMessageV2Height} is signed through height {_floorThrough}.", "CERT");
        }

        /// <summary>Whether <paramref name="height"/> is of a later chain epoch than <paramref name="epoch"/>: from the V2 height only, where texts name it.</summary>
        private static bool LaterEpoch(long height, long epoch) =>
            height >= Globals.SlashableMessageV2Height && ChainEpochs.EpochAt(Globals.ChainEpochList, height) > epoch;

        /// <summary>
        /// Why this node may not make a slashable block attestation at <paramref name="height"/>; null when it may. The record's
        /// reasons first, then the restart floor.
        /// </summary>
        public static string? Refusal(long height)
        {
            if (StateTreiStatusService.SlashDigestOutvoted() is { } outvoted)
                return $"this node was outvoted on the slashing digest until its state is rebuilt or restored: {outvoted}";
            lock (Mut)
                return RecordRefusalUnsafe(height, textNamesEpoch: true) ?? FloorRefusalUnsafe(height);
        }

        /// <summary>
        /// Why this node may not sign an election record (keyed by its epoch and rung, not a height); null when it may. A node
        /// outvoted on the slashing digest signs none, as it makes no attestation (<see cref="Refusal"/>). The record's reasons
        /// at <paramref name="tipHeight"/> + 1 as before; then, when the record takes effect (<paramref name="effectiveHeight"/>)
        /// from the V2 height, the restart floor: refused while the election's first
        /// signable tip (<paramref name="firstSignableTip"/>: the stalled tip, or a rotation's lapse) is at or below it, and
        /// whenever <paramref name="tipHeight"/> is not this node's committed tip (an election is signed at the node's own tip).
        /// An election text does not name the chain epoch, so no later epoch is outside either.
        /// </summary>
        public static string? ElectionRefusal(long tipHeight, long effectiveHeight, long firstSignableTip)
        {
            if (StateTreiStatusService.SlashDigestOutvoted() is { } outvoted)
                return $"this node was outvoted on the slashing digest until its state is rebuilt or restored: {outvoted}";
            lock (Mut)
            {
                if (RecordRefusalUnsafe(tipHeight + 1, textNamesEpoch: false) is { } refusal) return refusal;
                var tip = Globals.LastBlock?.Height ?? -1;
                CountFloorUnsafe(tip);
                if (effectiveHeight < Globals.SlashableMessageV2Height) return null;
                if (tipHeight != tip) return $"the election is read at tip {tipHeight}, not this node's tip {tip}";
                if (_floorPending) return "waiting to sync before the restart floor is counted";
                return firstSignableTip <= _floorThrough
                    ? $"restart floor through height {_floorThrough}: this election's first signable tip {firstSignableTip} is at or below it"
                    : null;
            }
        }

        /// <summary>The restart floor at <paramref name="height"/> (from the V2 height only), counting it first when it can be.</summary>
        private static string? FloorRefusalUnsafe(long height)
        {
            CountFloorUnsafe(Globals.LastBlock?.Height ?? -1);
            if (height < Globals.SlashableMessageV2Height) return null;
            if (_floorPending) return "waiting to sync before the restart floor is counted";
            return height <= _floorThrough && !LaterEpoch(height, _floorEpoch) ? $"restart floor through height {_floorThrough}" : null;
        }

        /// <summary>The record's own reasons: another writer, an unreadable record, the missing-record wait, the stored silence.</summary>
        private static string? RecordRefusalUnsafe(long height, bool textNamesEpoch)
        {
            if (_anotherWriter)
                return "another process holds this node's signing record";
            if (!TryRead(out var row))
                return "the signing record cannot be read";

            if (_noRecordAtStart || row?.PendingNoRecord == true)
            {
                // Measured from the synced tip: a tip taken while catching up would end the silence too early.
                if (!Globals.IsChainSynced)
                    return "no signing record at start; waiting to sync before the silence is counted";
                var tip = Math.Max(height - 1, Globals.LastBlock?.Height ?? 0);
                var through = tip > Globals.SigningRecordBlocks ? tip + Globals.SigningRecordBlocks : 0;
                // Never narrower than a silence already stored: one with no epoch limit (an operator's) keeps none, and an
                // earlier count keeps the later of the two epochs.
                var counted = ChainEpochs.EpochAt(Globals.ChainEpochList, tip);
                long? scope = row is { SilencedThrough: > 0 } prior ? (prior.CountedInEpoch is { } earlier ? Math.Max(earlier, counted) : null) : counted;
                // One write sets the silence and ends the pending wait, so neither is ever without the other.
                row = through > (row?.SilencedThrough ?? 0)
                    ? SaveUnsafe(row, through, "no signing record at start", pendingNoRecord: false, scope)
                    : SaveUnsafe(row, row?.SilencedThrough ?? 0, row?.Reason ?? "", pendingNoRecord: false, row?.CountedInEpoch);
                if (row == null) return "the signing record cannot be written";
                _noRecordAtStart = false;
            }

            if (row != null && height <= row.SilencedThrough && !(textNamesEpoch && row.CountedInEpoch is { } epoch && LaterEpoch(height, epoch)))
                return $"silenced through height {row.SilencedThrough}: {row.Reason}";
            if (row != null && height <= row.AlarmThrough && !(textNamesEpoch && LaterEpoch(height, row.AlarmEpoch)))
                return $"silenced through height {row.AlarmThrough}: {row.AlarmReason}";
            return _alarmInProcess is { } held && height <= held.Through && !(textNamesEpoch && LaterEpoch(height, held.Epoch))
                ? $"silenced through height {held.Through} (held in this process until the signing record is written): {held.Reason}"
                : null;
        }

        /// <summary>
        /// What Health reports as SilencedThrough: the height through which this node signs nothing slashable, from the
        /// stored silence or the restart floor (only one that reaches the V2 height), 0 when none or when it has passed the
        /// tip. Unknown is reported long: long.MaxValue while the record is held by another writer, cannot be read, or waits
        /// to be counted.
        /// </summary>
        public static long SilencedThroughReported()
        {
            lock (Mut)
            {
                var tip = Globals.LastBlock?.Height ?? -1;
                _ = RecordRefusalUnsafe(tip + 1, textNamesEpoch: false);   // counts the missing-record wait once synced, as signing would
                if (_anotherWriter || !TryRead(out var row)) return long.MaxValue;
                if (_noRecordAtStart || row?.PendingNoRecord == true) return long.MaxValue;
                // Only what still holds back the next block: a silence or floor counted in an earlier chain epoch does not, once
                // the next height is in a later one.
                var next = tip + 1;
                var through = row != null && !(row.CountedInEpoch is { } epoch && LaterEpoch(next, epoch)) ? row.SilencedThrough : 0;
                if (row != null && !LaterEpoch(next, row.AlarmEpoch)) through = Math.Max(through, row.AlarmThrough);
                if (_alarmInProcess is { } held && !LaterEpoch(next, held.Epoch)) through = Math.Max(through, held.Through);
                CountFloorUnsafe(tip);
                if (_floorPending)
                {
                    if (Globals.SlashableMessageV2Height != long.MaxValue) return long.MaxValue;
                }
                else if (_floorThrough >= Globals.SlashableMessageV2Height && !LaterEpoch(next, _floorEpoch))
                    through = Math.Max(through, _floorThrough);
                return through > tip ? through : 0;
            }
        }

        /// <summary>
        /// The operator's resume statement (<see cref="ResumeStatement"/>, carrying <see cref="ResumeStatementPhrase"/>
        /// verbatim): lifts the restart floor of this process, counted or pending. Only on a synced node and only while a
        /// floor is in force; otherwise it says why it did nothing. It never lifts the missing-record silence, another
        /// writer, an unreadable record or an operator's clear: those say the record is incomplete, which the statement
        /// cannot change. A false statement can burn only this operator's own bond.
        /// </summary>
        public static (bool Resumed, string Message) ResumeAfterRestart(string? statement)
        {
            lock (Mut)
            {
                if (!string.Equals(statement?.Trim(), ResumeStatementPhrase, StringComparison.Ordinal))
                    return (false, $"Not resumed: the statement must carry the phrase '{ResumeStatementPhrase}' verbatim. By making it you state: {ResumeStatement}");
                if (!Globals.IsChainSynced)
                    return (false, "Not resumed: this node is not synced yet; the restart floor is counted, and can be lifted, only once it is.");
                var tip = Globals.LastBlock?.Height ?? -1;
                CountFloorUnsafe(tip);
                var inForce = _floorPending || (_floorThrough > tip && _floorThrough >= Globals.SlashableMessageV2Height);
                if (!inForce)
                    return (false, $"Not resumed: no restart floor is in force at tip {tip}.");
                var cleared = _floorPending ? "pending (not yet counted)" : $"through height {_floorThrough}";
                _floorPending = false;
                _floorThrough = 0;
                var message = $"SIGNING-RECORD: RESUME AFTER RESTART at {DateTime.UtcNow:O} UTC, tip {tip}: the operator stated '{ResumeStatement}' and the restart floor {cleared} was lifted. Any stored silence still holds.";
                CasterLogUtility.Log(message, "CERT");
                ErrorLogUtility.LogError(message, "SigningRecord.ResumeAfterRestart");
                var still = RecordRefusalUnsafe(tip + 1, textNamesEpoch: true);
                return (true, still == null ? $"Resumed: the restart floor {cleared} was lifted at tip {tip}." : $"Resumed: the restart floor {cleared} was lifted at tip {tip}; the node still signs nothing: {still}.");
            }
        }

        /// <summary>
        /// Signs nothing slashable through <paramref name="through"/> (never shortens a silence already set). Returns the
        /// height silenced through, or -1 when the record cannot be written.
        /// </summary>
        public static long Silence(long through, string reason)
        {
            lock (Mut)
            {
                if (!TryRead(out var row)) return -1;
                // An operator's silence holds in every chain epoch: a stored height that is already long enough keeps it, but
                // loses any epoch limit it carried.
                if (row != null && row.SilencedThrough >= through)
                    return row.CountedInEpoch == null ? row.SilencedThrough
                        : SaveUnsafe(row, row.SilencedThrough, reason, row.PendingNoRecord)?.SilencedThrough ?? -1;
                return SaveUnsafe(row, through, reason, row?.PendingNoRecord == true)?.SilencedThrough ?? -1;
            }
        }

        /// <summary>
        /// The own-key alarm's silence (<see cref="OwnKeyAlarm"/>): nothing slashable through <paramref name="through"/> at
        /// heights of chain epoch <paramref name="epoch"/> or an earlier one, as the restart floor is limited to the epoch it
        /// was counted in. It is kept beside any other silence and never replaces it: an operator's or a missing record's
        /// silence keeps its height, its reason and its epoch scope. Only raises: the alarm's saved height and epoch are never
        /// lowered, even once the tip has passed them (a rollback can bring those heights back). Nothing is written when a
        /// silence in force already covers <paramref name="through"/> in that epoch, or while the missing-record wait is still to be counted (that
        /// record is known to be incomplete, and its silence covers the whole window once counted). The operator's clear
        /// keeps <see cref="Silence"/>. The silence is held in this process before it is written and until a write covering
        /// it is on disk; while one is held nothing counts as already covered, so the next call writes it with its own.
        /// </summary>
        public static Extension Extend(long through, long epoch, string reason)
        {
            lock (Mut)
            {
                var tip = Globals.LastBlock?.Height ?? -1;
                _ = RecordRefusalUnsafe(tip + 1, textNamesEpoch: false);   // counts the missing-record wait once synced, as signing would
                // A silence held or stored is always carried, its height and epoch never lowered: a tip that passed it can be
                // rolled back below it. Whether one is above the tip says only whether an alarm already waits for it.
                var held = _alarmInProcess;
                var heldInForce = held != null && held.Through > tip;
                if (!TryRead(out var row))
                {
                    HoldAlarmUnsafe(held, through, epoch, reason);
                    ErrorLogUtility.LogError($"SIGNING-RECORD: the own-key alarm's silence through height {through} could not be written (the record cannot be read); this process signs nothing slashable through it until it is written.", "SigningRecord.Extend");
                    return new Extension(ExtendOutcome.Unwritable, -1, heldInForce);
                }
                var storedInForce = row != null && row.AlarmThrough > tip;
                var inForce = storedInForce || heldInForce;
                if (_noRecordAtStart || row?.PendingNoRecord == true) return new Extension(ExtendOutcome.RecordPending, row?.SilencedThrough ?? 0, inForce);
                if (held == null)
                {
                    if (row != null && row.SilencedThrough >= through && (row.CountedInEpoch is not { } counted || counted >= epoch))
                        return new Extension(ExtendOutcome.AlreadyCovered, row.SilencedThrough, inForce);
                    if (storedInForce && row!.AlarmThrough >= through && row.AlarmEpoch >= epoch)
                        return new Extension(ExtendOutcome.AlreadyCovered, row.AlarmThrough, inForce);
                }
                // Held before the write: signing refuses these heights whatever the write does.
                var asked = HoldAlarmUnsafe(held, through, epoch, reason);
                var next = new SilenceRow
                {
                    Id = 1, SilencedThrough = row?.SilencedThrough ?? 0, Reason = row?.Reason ?? "", SetAtUnix = row?.SetAtUnix ?? 0,
                    PendingNoRecord = false, CountedInEpoch = row?.CountedInEpoch,
                    AlarmThrough = Math.Max(row?.AlarmThrough ?? 0, asked.Through),
                    AlarmEpoch = Math.Max(row?.AlarmEpoch ?? 0, asked.Epoch),
                    AlarmReason = reason,
                };
                if (WriteUnsafe(next, next.AlarmThrough, reason) == null)
                {
                    ErrorLogUtility.LogError($"SIGNING-RECORD: the own-key alarm's silence through height {asked.Through} could not be written; this process signs nothing slashable through it until it is written.", "SigningRecord.Extend");
                    return new Extension(ExtendOutcome.Unwritable, -1, inForce);
                }
                _alarmInProcess = null;   // on disk now: the record holds it
                return new Extension(ExtendOutcome.Extended, next.AlarmThrough, inForce);
            }
        }

        /// <summary>Holds the alarm's silence through <paramref name="through"/> in <paramref name="epoch"/> in this process, with <paramref name="held"/>'s.</summary>
        private static HeldAlarm HoldAlarmUnsafe(HeldAlarm? held, long through, long epoch, string reason)
        {
            var next = new HeldAlarm(Math.Max(held?.Through ?? 0, through), Math.Max(held?.Epoch ?? 0, epoch), reason);
            _alarmInProcess = next;
            return next;
        }

        /// <summary>
        /// The height silenced through (the stored silence, the alarm's or the alarm's held in this process, whichever reaches
        /// higher), 0 when none.
        /// </summary>
        public static long SilencedThrough()
        {
            lock (Mut)
            {
                var stored = TryRead(out var row) && row != null ? Math.Max(row.SilencedThrough, row.AlarmThrough) : 0;
                return Math.Max(stored, _alarmInProcess?.Through ?? 0);
            }
        }

        /// <summary>The stored silence (null when none); false when the record cannot be read.</summary>
        private static bool TryRead(out SilenceRow? row)
        {
            row = null;
            if (_memory) { row = _memoryRow; return true; }
            try
            {
                var col = Collection();
                if (col == null) return false;
                row = col.FindById(1);
                return true;
            }
            catch { return false; }
        }

        /// <summary>The stored silence set to <paramref name="through"/>; the own-key alarm's part is carried over from <paramref name="prior"/>.</summary>
        private static SilenceRow? SaveUnsafe(SilenceRow? prior, long through, string reason, bool pendingNoRecord, long? countedInEpoch = null) =>
            WriteUnsafe(new SilenceRow
            {
                Id = 1, SilencedThrough = through, Reason = reason, SetAtUnix = TimeUtil.GetTime(), PendingNoRecord = pendingNoRecord, CountedInEpoch = countedInEpoch,
                AlarmThrough = prior?.AlarmThrough ?? 0, AlarmEpoch = prior?.AlarmEpoch ?? 0, AlarmReason = prior?.AlarmReason ?? "",
            }, through, reason);

        private static SilenceRow? WriteUnsafe(SilenceRow row, long through, string reason)
        {
            if (_memory) _memoryRow = row;
            else
            {
                try
                {
                    var col = Collection();
                    if (col == null) return null;
                    BeforeWriteForTests?.Invoke(row);
                    col.Upsert(row);
                    if (!Durable()) return null;
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"SIGNING-RECORD: the signing record could not be written ({ex.Message}); nothing is signed over the write.", "SigningRecord.WriteUnsafe");
                    return null;
                }
            }
            if (through > 0)
                CasterLogUtility.Log($"SIGNING-RECORD: nothing slashable is signed through height {through} ({reason}).", "CERT");
            return row;
        }

        private static LiteDB.ILiteCollection<SilenceRow>? Collection() => DbContext.DB_Config?.GetCollection<SilenceRow>(COLLECTION_NAME);

        /// <summary>
        /// Puts what was just written to the config database on disk before anything is signed over it. The vendored LiteDB
        /// (5.0.15) commits a write to its log through a queue a background task drains: an insert has returned before its
        /// pages are written, and a crash or power cut then loses it. A checkpoint waits for that queue, writes the log into
        /// the data file and flushes it. False when it cannot: the caller then signs nothing.
        /// </summary>
        internal static bool Durable()
        {
            if (DurableForTests is { } forced) return forced();
            try
            {
                var db = DbContext.DB_Config;
                if (db == null) return false;
                db.Checkpoint();
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"SIGNING-RECORD: the config database could not be flushed ({ex.Message}); nothing is signed over the write.", "SigningRecord.Durable");
                return false;
            }
        }

        /// <summary>Tests: what a flush returns (null: the real checkpoint).</summary>
        internal static Func<bool>? DurableForTests;

        /// <summary>Test seam: runs with the row just before it is written to the database; a throw stands for a write that fails.</summary>
        internal static Action<SilenceRow>? BeforeWriteForTests;

        /// <summary>Test hook: no silence, no lock, record present.</summary>
        internal static void ResetForTests()
        {
            lock (Mut)
            {
                _writerLock?.Dispose();
                _writerLock = null;
                _anotherWriter = false;
                _noRecordAtStart = false;
                _memoryRow = null;
                _alarmInProcess = null;
                ResetFloorUnsafe();
                try { Collection()?.DeleteAll(); } catch { }
            }
        }

        /// <summary>Test hook: keep the silence in memory (true) or in the config database, as production does (false).</summary>
        internal static void UseMemoryForTests(bool memory)
        {
            lock (Mut) { _memory = memory; _memoryRow = null; _alarmInProcess = null; if (memory) { _noRecordAtStart = false; _anotherWriter = false; ResetFloorUnsafe(); } }
        }

        private static void ResetFloorUnsafe()
        {
            _floorPending = false;
            _floorThrough = 0;
            _floorEpoch = 0;
            _tipAtOpen = -1;
        }
    }
}
