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
    /// <item>the node was outvoted on the slashing digest (StateTreiStatusService.SetSlashDigestOutvoted): its slashing
    /// state is not the chain's, and it signs nothing until a rebuild or a snapshot restore clears the mark.</item>
    /// </list>
    /// Node-local: nothing here changes what a block or a record means to anyone else. Heartbeats are not slashable and
    /// are never held back here.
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
        }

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

        /// <summary>
        /// Production start-up (StartupService.StartupDatabase), once the databases are open: takes the one-writer lock
        /// beside the databases, and notes whether the record was there when they opened.
        /// </summary>
        internal static void OnStart(bool recordExisted, string databasePath)
        {
            AssertRetentionCoversEvidenceWindow();
            lock (Mut)
            {
                _noRecordAtStart = false;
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
                    _noRecordAtStart = !(TryRead(out var row) && SaveUnsafe(row?.SilencedThrough ?? 0, row?.Reason ?? "", pendingNoRecord: true) != null);
                }
            }
        }

        /// <summary>Why this node may not make a slashable signature at <paramref name="height"/>; null when it may.</summary>
        public static string? Refusal(long height)
        {
            if (StateTreiStatusService.SlashDigestOutvoted() is { } outvoted)
                return $"this node was outvoted on the slashing digest until its state is rebuilt or restored: {outvoted}";
            lock (Mut)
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
                    // One write sets the silence and ends the pending wait, so neither is ever without the other.
                    row = through > (row?.SilencedThrough ?? 0)
                        ? SaveUnsafe(through, "no signing record at start", pendingNoRecord: false)
                        : SaveUnsafe(row?.SilencedThrough ?? 0, row?.Reason ?? "", pendingNoRecord: false);
                    if (row == null) return "the signing record cannot be written";
                    _noRecordAtStart = false;
                }

                return row != null && height <= row.SilencedThrough
                    ? $"silenced through height {row.SilencedThrough}: {row.Reason}"
                    : null;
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
                if (row != null && row.SilencedThrough >= through) return row.SilencedThrough;
                return SaveUnsafe(through, reason, row?.PendingNoRecord == true)?.SilencedThrough ?? -1;
            }
        }

        /// <summary>The height silenced through, 0 when none.</summary>
        public static long SilencedThrough()
        {
            lock (Mut)
            {
                return TryRead(out var row) ? row?.SilencedThrough ?? 0 : 0;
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

        private static SilenceRow? SaveUnsafe(long through, string reason, bool pendingNoRecord)
        {
            var row = new SilenceRow { Id = 1, SilencedThrough = through, Reason = reason, SetAtUnix = TimeUtil.GetTime(), PendingNoRecord = pendingNoRecord };
            if (_memory) _memoryRow = row;
            else
            {
                try
                {
                    var col = Collection();
                    if (col == null) return null;
                    col.Upsert(row);
                }
                catch { return null; }
            }
            if (through > 0)
                CasterLogUtility.Log($"SIGNING-RECORD: nothing slashable is signed through height {through} ({reason}).", "CERT");
            return row;
        }

        private static LiteDB.ILiteCollection<SilenceRow>? Collection() => DbContext.DB_Config?.GetCollection<SilenceRow>(COLLECTION_NAME);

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
                try { Collection()?.DeleteAll(); } catch { }
            }
        }

        /// <summary>Test hook: keep the silence in memory (true) or in the config database, as production does (false).</summary>
        internal static void UseMemoryForTests(bool memory)
        {
            lock (Mut) { _memory = memory; _memoryRow = null; if (memory) { _noRecordAtStart = false; _anotherWriter = false; } }
        }
    }
}
