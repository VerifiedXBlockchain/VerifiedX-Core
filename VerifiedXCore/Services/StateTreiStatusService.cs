using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Reads and writes the StateTreiStatus flag in DB_AccountStateTrei.
    /// 
    /// This flag tracks whether the state trie is fully built and consistent.
    /// It lives in the same DB as the state trie itself, so it:
    /// - Travels with snapshots (restored snapshot = IsSynced=true)
    /// - Is kept when ResetTreis wipes the state trie, and set to IsSynced=false before the wipe
    /// - Is set to true ONLY after a successful full rebuild
    /// </summary>
    public static class StateTreiStatusService
    {
        private const string COLLECTION_NAME = "state_trei_status";

        /// <summary>
        /// Gets the current StateTreiStatus. Returns null if no record exists
        /// (meaning state trie was wiped or never built).
        /// </summary>
        public static StateTreiStatus? GetStatus()
        {
            try
            {
                var db = DbContext.DB_AccountStateTrei;
                if (db == null) return null;

                var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
                return col.FindOne(x => true);
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[StateTreiStatusService] Error reading status: {ex.Message}", "StateTreiStatusService.GetStatus");
                return null;
            }
        }

        /// <summary>
        /// Returns true if the state trie is verified as synced.
        /// Returns false if the record is missing, null, or IsSynced=false.
        /// </summary>
        public static bool IsSynced()
        {
            var status = GetStatus();
            return status?.IsSynced == true;
        }

        /// <summary>
        /// Marks the state trie as fully synced after a successful rebuild.
        /// Called at the END of ResetTreis() after all blocks have been replayed.
        /// </summary>
        public static void SetSynced(long height)
        {
            try
            {
                var db = DbContext.DB_AccountStateTrei;
                if (db == null) return;

                var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
                
                // Delete any existing record first
                col.DeleteAll();

                var status = new StateTreiStatus
                {
                    Id = 1,
                    IsSynced = true,
                    LastSyncedHeight = height,
                    LastSyncTime = DateTime.UtcNow,
                    LastFailureReason = null
                };

                col.Insert(status);
                db.Checkpoint();

                LogUtility.Log(
                    $"[StateTreiStatusService] State trie marked as SYNCED at height {height}.",
                    "StateTreiStatusService.SetSynced");
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[StateTreiStatusService] Error setting synced status: {ex.Message}", "StateTreiStatusService.SetSynced");
            }
        }

        /// <summary>
        /// Marks the state trie as NOT synced due to a failure.
        /// This is called when ResetTreis fails, so the next startup knows to retry.
        /// Note: Usually the record is already gone because ResetTreis wipes the DB.
        /// This method handles the edge case where the DB wasn't fully wiped.
        /// </summary>
        /// <summary>Records or clears <see cref="StateTreiStatus.RestoreDestroyed"/> on the current (unsynced) status.</summary>
        public static void SetRestoreDestroyed(bool destroyed)
        {
            var db = DbContext.DB_AccountStateTrei;
            if (db == null) return;
            var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
            var status = col.FindOne(x => true) ?? new StateTreiStatus { Id = 1, IsSynced = false, LastSyncTime = DateTime.UtcNow };
            status.RestoreDestroyed = destroyed;
            col.Upsert(status);
            db.Checkpoint();
        }

        /// <summary>
        /// Marks a rebuild as started, durably and before anything is destroyed: IsSynced=false with
        /// <see cref="StateTreiStatus.RebuildInProgress"/> set, keeping any restore stop. Only the rebuild's end clears it.
        /// </summary>
        public static void SetRebuildStarted()
        {
            var db = DbContext.DB_AccountStateTrei;
            if (db == null) return;
            var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
            var status = new StateTreiStatus
            {
                Id = 1,
                IsSynced = false,
                LastSyncedHeight = Globals.LastBlock?.Height ?? 0,
                LastSyncTime = DateTime.UtcNow,
                LastFailureReason = "A state rebuild started and did not complete.",
                RestoreDestroyed = col.FindOne(x => true)?.RestoreDestroyed,
                RebuildInProgress = true,
            };
            col.Upsert(status);
            col.DeleteMany(x => x.Id != 1);
            db.Checkpoint();
        }

        /// <summary>
        /// Marks the state unsynced with a reason. Keeps a restore stop and a rebuild in progress: a fault reported while
        /// a rebuild replays (a reserve settlement, the withdrawal store) used to clear the rebuild's durable stop
        /// mid-replay. Only the rebuild's end decides it (<see cref="EndRebuildWithFailures"/>).
        /// </summary>
        public static void SetFailed(string reason)
        {
            try
            {
                var db = DbContext.DB_AccountStateTrei;
                if (db == null) return;

                var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
                var existing = col.FindOne(x => true);
                var restoreDestroyed = existing?.RestoreDestroyed; // a later failure does not lift the restore stop

                var status = new StateTreiStatus
                {
                    Id = 1,
                    IsSynced = false,
                    LastSyncedHeight = Globals.LastBlock?.Height ?? 0,
                    LastSyncTime = DateTime.UtcNow,
                    LastFailureReason = reason,
                    RestoreDestroyed = restoreDestroyed,
                    RebuildInProgress = existing?.RebuildInProgress,
                    IncompleteApply = existing?.IncompleteApply, // a later failure does not repair the omitted writes
                    SlashDigestOutvoted = existing?.SlashDigestOutvoted, // nor make this node's slashing state the chain's
                    SlashDigestOutvotedAt = existing?.SlashDigestOutvotedAt,
                    BurnCutOff = existing?.BurnCutOff,
                };

                // One write replaces the record: a delete then an insert left no record (and no restore stop) if
                // interrupted between them.
                col.Upsert(status);
                col.DeleteMany(x => x.Id != 1);
                db.Checkpoint();

                LogUtility.Log(
                    $"[StateTreiStatusService] State trie marked as FAILED: {reason}",
                    "StateTreiStatusService.SetFailed");
            }
            catch (Exception ex)
            {
                // If we can't even write the failure status, just log it.
                // The missing record will trigger a rebuild on next startup anyway.
                LogUtility.Log($"[StateTreiStatusService] Error setting failed status: {ex.Message}", "StateTreiStatusService.SetFailed");
            }
        }

        /// <summary>
        /// A block was committed with some of its state writes not applied: the state is marked failed, and
        /// <see cref="StateTreiStatus.IncompleteApply"/> keeps probation from marking it synced until a rebuild or a snapshot
        /// restore repairs the omitted writes.
        /// </summary>
        public static void SetIncompleteApply(string reason) => MarkIncomplete(reason, burnCutOff: false);

        /// <summary>
        /// As <see cref="SetIncompleteApply"/>, for a burn a stop cut off between its writes, and with
        /// <see cref="StateTreiStatus.BurnCutOff"/> set in the same write: this node then judges no block until a rebuild or a
        /// snapshot restore repairs the state (<see cref="HeldForBurnRepair"/>). Returns whether both marks were written.
        /// </summary>
        public static bool SetBurnCutOff(string reason) => MarkIncomplete(reason, burnCutOff: true);

        /// <summary>Whether a burn a stop cut off left the state missing writes, and no rebuild or restore has repaired it since.</summary>
        public static bool HeldForBurnRepair() => GetStatus() is { IncompleteApply: true, BurnCutOff: true };

        private static bool MarkIncomplete(string reason, bool burnCutOff)
        {
            SetFailed(reason);
            try
            {
                var db = DbContext.DB_AccountStateTrei;
                if (db == null) return false;
                var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
                var status = col.FindOne(x => true);
                if (status == null) return false;
                status.IncompleteApply = true;
                if (burnCutOff) status.BurnCutOff = true;
                col.Upsert(status);
                db.Checkpoint();
                ErrorLogUtility.LogError($"{reason} Blocks that apply cleanly afterwards do not restore the writes it omitted: run rebuildstate, or restore a snapshot, to repair the state.",
                    "StateTreiStatusService.SetIncompleteApply");
                return !burnCutOff || HeldForBurnRepair();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not record the incomplete state application: {ex.Message}", "StateTreiStatusService.SetIncompleteApply");
                return false;
            }
        }

        /// <summary>Whether the state is missing writes that only a rebuild or a snapshot restore repairs.</summary>
        public static bool NeedsRepair() => GetStatus()?.IncompleteApply == true;

        /// <summary>
        /// Records, durably, that this node was outvoted on the slashing digest at block <paramref name="height"/>
        /// (<see cref="StateTreiStatus.SlashDigestOutvoted"/>): the state is marked failed with <paramref name="reason"/>, so
        /// no snapshot is taken of it and a restart restores it, and the mark stays until a rebuild or a restore. False when
        /// the same mark was already there (nothing written or logged again), or when it could not be written.
        /// </summary>
        public static bool SetSlashDigestOutvoted(long height, string reason)
        {
            var existing = GetStatus();
            if (existing?.SlashDigestOutvoted == reason) return false;
            SetFailed(reason);
            try
            {
                var db = DbContext.DB_AccountStateTrei;
                if (db == null) return false;
                var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
                var status = col.FindOne(x => true);
                if (status == null) return false;
                status.SlashDigestOutvoted = reason;
                status.SlashDigestOutvotedAt = height;
                col.Upsert(status);
                db.Checkpoint();
                ErrorLogUtility.LogError($"{reason} Until the state is rebuilt ('rebuildstate') or restored from a snapshot, this node judges no block, signs nothing and its caster sits out; nothing is rolled back.",
                    "StateTreiStatusService.SetSlashDigestOutvoted");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not record that this node was outvoted on the slashing digest: {ex.Message}", "StateTreiStatusService.SetSlashDigestOutvoted");
                return false;
            }
        }

        /// <summary>The outvoted mark (<see cref="StateTreiStatus.SlashDigestOutvoted"/>), or null when this node's slashing state was never outvoted since its last rebuild or restore.</summary>
        public static string? SlashDigestOutvoted() => GetStatus()?.SlashDigestOutvoted;

        /// <summary>
        /// A rebuild ended with replay failures. With a fault of this node's own storage among them the rebuilt state is
        /// not the chain's, and replaying the same store again cannot repair it: the durable rebuild stop stays (no
        /// validation, no probation, no snapshot) and the operator is told to resync. Failures the chain itself causes
        /// strand no node: the stop is lifted, and the node continues on probation as before.
        /// </summary>
        public static void EndRebuildWithFailures(string reason, bool nodeLocalFault)
        {
            SetFailed(reason);
            if (nodeLocalFault)
            {
                ErrorLogUtility.LogError($"{reason} This node's storage failed during the rebuild: resync the node (a fresh block store), then run rebuildstate.", "StateTreiStatusService.EndRebuildWithFailures");
                return;
            }
            var db = DbContext.DB_AccountStateTrei;
            if (db == null) return;
            var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
            var status = col.FindOne(x => true);
            if (status == null) return;
            status.RebuildInProgress = null;
            col.Upsert(status);
            db.Checkpoint();
        }
    }
}
