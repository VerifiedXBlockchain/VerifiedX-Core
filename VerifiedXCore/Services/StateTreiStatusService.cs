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

                return Record(db);
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[StateTreiStatusService] Error reading status: {ex.Message}", "StateTreiStatusService.GetStatus");
                return null;
            }
        }

        private static StateTreiStatus? Record(LiteDB.LiteDatabase db) => Beside(db, () => db.GetCollection<StateTreiStatus>(COLLECTION_NAME).FindOne(x => true));

        /// <summary>How long a write or a read of the record on a thread of its own is waited for.</summary>
        private static readonly TimeSpan BesideWait = TimeSpan.FromSeconds(20);

        /// <summary>
        /// Does this on a thread of its own when this thread has a write to the store open: one that a block's apply left would take the
        /// record in and be lost with it at the end of the process. It holds the collections it wrote to, not the record's.
        /// </summary>
        private static T Beside<T>(LiteDB.LiteDatabase db, Func<T> work)
        {
            if (!StoreCheckpoint.HasWriteOpenHere(db)) return work();
            var beside = Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (Task.WaitAny(new Task[] { beside }, BesideWait) < 0) throw new TimeoutException("the state's record could not be reached in time");
            return beside.GetAwaiter().GetResult();
        }

        /// <summary>
        /// The state is being rebuilt or restored, or waits for that after one that failed: what is on chain may not be in it. Marked before
        /// the first row is removed, so ask after what was read.
        /// </summary>
        internal static bool IsBeingReplaced() => GetStatus() is { } status && (status.RebuildInProgress == true || status.RestoreDestroyed == true);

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
        ///
        /// Only once what the state's stores were given is on disk: the record is kept in one of them, and a node that ended while
        /// another still owed writes would come back with a state marked whole that lacks them. A store with nothing of the state in
        /// it (the peers, say) may go on writing. False when that is not known
        /// after <paramref name="wait"/>, or when the record could not be written: the state stays marked as it was.
        /// </summary>
        public static bool SetSynced(long height, TimeSpan? wait = null)
        {
            try
            {
                var db = DbContext.DB_AccountStateTrei;
                if (db == null) return false;
                if (StoreCheckpoint.AllOnDisk(wait ?? StoreCheckpoint.DurableWait, StateSnapshotService.StateStores.Append(DbContext.DB)) is { } why)
                {
                    ErrorLogUtility.LogError($"The state at height {height} is not marked synced: {why}.", "StateTreiStatusService.SetSynced");
                    return false;
                }

                var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
                var before = col.FindOne(x => true);
                var status = new StateTreiStatus
                {
                    Id = 1,
                    IsSynced = true,
                    LastSyncedHeight = height,
                    LastSyncTime = DateTime.UtcNow,
                    LastFailureReason = null
                };

                try { ReplaceRecord(db, status, wait); }
                catch
                {
                    // What this process reads, and what a failure recorded after this copies its stops from, is the earlier
                    // record. A node that ends before that reaches the disk comes back synced, as the state is.
                    if (before == null) col.Delete(status.Id);
                    else
                    {
                        col.Upsert(before);
                        col.DeleteMany(x => x.Id != before.Id);
                    }
                    throw;
                }
                // The marks a rebuild or restore lifts are gone: so is the in-process outvoted mark, and the state is applied
                // through the height it was marked synced at.
                Volatile.Write(ref _outvotedInProcess, null);
                StateData.RaiseStateAppliedThroughOnRepair(height);

                LogUtility.Log(
                    $"[StateTreiStatusService] State trie marked as SYNCED at height {height}.",
                    "StateTreiStatusService.SetSynced");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[StateTreiStatusService] Error setting synced status: {ex.Message}", "StateTreiStatusService.SetSynced");
                return false;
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
            StoreCheckpoint.Require(db, StoreCheckpoint.RepairWait);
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
            StoreCheckpoint.Require(db, StoreCheckpoint.RepairWait);
            Volatile.Write(ref _outvotedInProcess, null); // a rebuild starts a new record: the outvoted mark goes with the old one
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

                ReplaceRecord(db, FailedRecord(Record(db), reason));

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
        /// The record a failure writes: unsynced with <paramref name="reason"/>, keeping every stop the current record holds
        /// (a restore stop, a rebuild in progress, missing writes, the outvoted mark, a burn cut off).
        /// </summary>
        private static StateTreiStatus FailedRecord(StateTreiStatus? existing, string reason) => new()
        {
            Id = 1,
            IsSynced = false,
            LastSyncedHeight = Globals.LastBlock?.Height ?? 0,
            LastSyncTime = DateTime.UtcNow,
            LastFailureReason = reason,
            RestoreDestroyed = existing?.RestoreDestroyed, // a later failure does not lift the restore stop
            RebuildInProgress = existing?.RebuildInProgress,
            IncompleteApply = existing?.IncompleteApply, // a later failure does not repair the omitted writes
            SlashDigestOutvoted = existing?.SlashDigestOutvoted, // nor make this node's slashing state the chain's
            SlashDigestOutvotedAt = existing?.SlashDigestOutvotedAt,
            BurnCutOff = existing?.BurnCutOff,
        };

        /// <summary>
        /// One write replaces the record, made durable before it returns: a delete then an insert left no record (and no
        /// restore stop) if interrupted between them.
        /// </summary>
        private static void ReplaceRecord(LiteDB.LiteDatabase db, StateTreiStatus status, TimeSpan? wait = null) => Beside(db, () =>
        {
            var col = db.GetCollection<StateTreiStatus>(COLLECTION_NAME);
            col.Upsert(status);
            col.DeleteMany(x => x.Id != 1);
            StoreCheckpoint.Require(db, wait);
            return true;
        });

        /// <summary>
        /// Whether the state waits for a rebuild or a restore before it may count as applied through any newer block: it is
        /// missing writes (<see cref="StateTreiStatus.IncompleteApply"/>, a burn cut off among them), or this node was
        /// outvoted on the slashing digest (durably, or in this process when that mark could not be written).
        /// </summary>
        public static bool HoldsStateAppliedThroughDown() =>
            Volatile.Read(ref _outvotedInProcess) != null
            || GetStatus() is { } status && (status.IncompleteApply == true || status.SlashDigestOutvoted != null);

        /// <summary>
        /// A block was committed with some of its state writes not applied: the state is marked failed, and
        /// <see cref="StateTreiStatus.IncompleteApply"/> keeps probation from marking it synced until a rebuild or a snapshot
        /// restore repairs the omitted writes.
        /// </summary>
        public static void SetIncompleteApply(string reason) => MarkIncomplete(reason, burnCutOff: false);

        /// <summary>
        /// As <see cref="SetIncompleteApply"/>, for a burn or a correction a stop cut off between its writes, and with
        /// <see cref="StateTreiStatus.BurnCutOff"/> set in the same write: this node then judges no block until a rebuild or a
        /// snapshot restore repairs the state (<see cref="HeldForBurnRepair"/>). Returns whether both marks were written.
        /// </summary>
        public static bool SetBurnCutOff(string reason) => MarkIncomplete(reason, burnCutOff: true);

        /// <summary>Whether a burn or a correction a stop cut off left the state missing writes, and no rebuild or restore has repaired it since.</summary>
        public static bool HeldForBurnRepair() => GetStatus() is { IncompleteApply: true, BurnCutOff: true };

        private static bool MarkIncomplete(string reason, bool burnCutOff)
        {
            StateData.HoldStateAppliedThroughBelowTip(); // the tip's writes may be among the missing ones: its digest is not read
            try
            {
                var db = DbContext.DB_AccountStateTrei;
                if (db == null) return false;
                // One write: a failure recorded without the missing writes would be cleared by clean blocks.
                var status = FailedRecord(Record(db), reason);
                status.IncompleteApply = true;
                if (burnCutOff) status.BurnCutOff = true;
                ReplaceRecord(db, status);
                LogUtility.Log($"[StateTreiStatusService] State trie marked as FAILED: {reason}", "StateTreiStatusService.SetIncompleteApply");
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
        /// (<see cref="StateTreiStatus.SlashDigestOutvoted"/>): in ONE write the state is marked failed with
        /// <paramref name="reason"/> (so no snapshot is taken of it) together with the mark and its height, so a stop can
        /// never leave the failure without the mark (a restart would then restore on its own, where only the operator may
        /// recover). The mark is held in this process before the write and kept if the write fails, so the node judges no
        /// block and signs nothing in any case; a failed write is logged as fatal. The mark stays until a rebuild or a
        /// restore. False when the same mark was already there (nothing written or logged again), or when it could not be
        /// written.
        /// </summary>
        public static bool SetSlashDigestOutvoted(long height, string reason)
        {
            var existing = GetStatus();
            if (existing?.SlashDigestOutvoted == reason) return false;
            Volatile.Write(ref _outvotedInProcess, reason); // no newer block raises the applied-through height from here on
            try
            {
                var db = DbContext.DB_AccountStateTrei ?? throw new InvalidOperationException("the state database is not open");
                var status = FailedRecord(Record(db), reason);
                status.SlashDigestOutvoted = reason;
                status.SlashDigestOutvotedAt = height;
                BeforeOutvotedWriteForTests?.Invoke(status);
                ReplaceRecord(db, status);
                Volatile.Write(ref _outvotedInProcess, null); // durable now: the record holds the mark
                LogUtility.Log($"[StateTreiStatusService] State trie marked as FAILED: {reason}", "StateTreiStatusService.SetSlashDigestOutvoted");
                ErrorLogUtility.LogError($"{reason} Until the state is rebuilt ('rebuildstate') or restored from a snapshot, this node judges no block, signs nothing and its caster sits out; nothing is rolled back.",
                    "StateTreiStatusService.SetSlashDigestOutvoted");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"FATAL: could not record durably that this node was outvoted on the slashing digest ({ex.Message}). {reason} This process judges no block, signs nothing and its caster sits out; " +
                    "a restart would forget the mark: rebuild the state ('rebuildstate') or restore a snapshot before running this node again.",
                    "StateTreiStatusService.SetSlashDigestOutvoted");
                return false;
            }
        }

        /// <summary>The outvoted mark, held in this process while its write is made and after a write that failed.</summary>
        private static string? _outvotedInProcess;

        /// <summary>Test seam: runs with the record just before the outvoted write; a throw stands for a write that fails.</summary>
        internal static Action<StateTreiStatus>? BeforeOutvotedWriteForTests;

        /// <summary>
        /// The outvoted mark (<see cref="StateTreiStatus.SlashDigestOutvoted"/>, or the one held in this process when it
        /// could not be written), or null when this node's slashing state was never outvoted since its last rebuild or restore.
        /// </summary>
        public static string? SlashDigestOutvoted() => Volatile.Read(ref _outvotedInProcess) ?? GetStatus()?.SlashDigestOutvoted;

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
            StoreCheckpoint.Require(db, StoreCheckpoint.RepairWait);
        }
    }
}
