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
    /// A mark this node makes counts from before its write on, also when its storage refuses the write (<see cref="Mark"/>).
    /// </summary>
    public static class StateTreiStatusService
    {
        private const string COLLECTION_NAME = "state_trei_status";

        /// <summary>A record as this process knows it, of the state database it belongs to. Unread: made while the stored one could not be read, so what that holds is not in it.</summary>
        private sealed record Known(LiteDB.LiteDatabase Db, StateTreiStatus? Status, bool Unread = false);

        /// <summary>The record with a mark that is not written: held while its write is made, and after one that failed until a later one succeeds.</summary>
        private static Known? _held;

        /// <summary>The stored record as it was last read or written.</summary>
        private static Known? _lastRead;

        /// <summary>Taken by whatever changes the record, for all of the change: one mark does not write over another made beside it. Never by a reader.</summary>
        private static readonly object _marking = new();

        private static Known? Held(LiteDB.LiteDatabase? db) => Volatile.Read(ref _held) is { } held && ReferenceEquals(held.Db, db) ? held : null;

        /// <summary>
        /// Gets the current StateTreiStatus: the one held in this process while it is not written, else the stored one. Returns null if no
        /// record exists (meaning state trie was wiped or never built). A record that cannot be read now is answered as it was last read, and
        /// one this process never read as one that waits for a repair (<see cref="NotRead"/>): a fault of this node's storage lifts no mark.
        /// Not to be changed by the caller.
        /// </summary>
        public static StateTreiStatus? GetStatus()
        {
            var db = DbContext.DB_AccountStateTrei;
            if (db == null) return null;
            var (status, unread) = Held(db) is { } held ? (held.Status, held.Unread) : (Stored(db, out var failed), failed);
            return unread ? NotRead(status) : status;
        }

        /// <summary>The stored record, or as it was last read where it cannot be read now. <paramref name="unread"/>: nor was it ever, so nothing is known of it.</summary>
        private static StateTreiStatus? Stored(LiteDB.LiteDatabase db, out bool unread)
        {
            unread = false;
            var before = Volatile.Read(ref _lastRead);
            using var own = NodeStateFaultException.ReadingOwnRecord();
            try
            {
                var status = Record(db);
                Interlocked.CompareExchange(ref _lastRead, new Known(db, status), before); // (never over what was written meanwhile)
                return status;
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[StateTreiStatusService] Error reading status: {ex.Message}", "StateTreiStatusService.GetStatus");
                if (Volatile.Read(ref _lastRead) is { } last && ReferenceEquals(last.Db, db)) return last.Status;
                unread = true;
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
            // The watch follows the task. The scope for a read answered here is local to each thread.
            var ownRecord = NodeStateFaultException.IsReadingOwnRecord;
            var beside = Task.Factory.StartNew(() =>
            {
                using var unit = DbBackgroundWork.Enter();              // it may go on after its caller gave it up: a close waits for it
                if (!unit.Entered) throw new InvalidOperationException("the stores are being closed");
                if (!ownRecord) return work();
                using var own = NodeStateFaultException.ReadingOwnRecord();
                return work();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (Task.WaitAny(new Task[] { beside }, BesideWait) < 0) throw new TimeoutException("the state's record could not be reached in time");
            return beside.GetAwaiter().GetResult();
        }

        /// <summary>
        /// The answer while the stored record cannot be read and never was: it may hold any mark, so the state counts as one that misses writes,
        /// with the marks <paramref name="made"/> since. Never written: once the record reads, it is what counts.
        /// </summary>
        private static StateTreiStatus NotRead(StateTreiStatus? made)
        {
            var status = FailedRecord(made, made?.LastFailureReason ?? "This node's record of its state could not be read.");
            status.IncompleteApply = true;
            return status;
        }

        /// <summary>
        /// Whether nothing is known of what the stored record says: this process could never read it. A mark made meanwhile is tried to be
        /// written first, which reads it. While it is so nothing is restored, and what the state is applied through stays open.
        /// </summary>
        internal static bool CannotBeRead()
        {
            var db = DbContext.DB_AccountStateTrei;
            if (db == null) return false;
            if (Held(db) is { Unread: true } made)
                lock (_marking)
                {
                    try { if (ReferenceEquals(_held, made)) Write(made); }
                    catch (Exception) { } // it stays held, and is tried again
                }
            if (Held(db) is { } held) return held.Unread;
            Stored(db, out var unread);
            return unread;
        }

        /// <summary>How long after a read of the record at the start that failed the next is made, in milliseconds. (Tests lower it.)</summary>
        internal static int ReadAgainMs = 500;

        /// <summary>At the start: a record that cannot be read is asked for a few times more, as the storage may fail for a moment alone.</summary>
        internal static async Task WaitForTheRecordAsync()
        {
            for (var i = 0; i < 10 && CannotBeRead(); i++) await Task.Delay(ReadAgainMs);
        }

        /// <summary>
        /// The start could not restore a state it had marked as failed (an improper stop), as the record cannot be read. Enough clean blocks
        /// would lift that mark once it reads: the state counts as one that misses writes instead, until the next start restores it.
        /// </summary>
        internal static void KeepFailureForTheNextStart()
        {
            if (Held(DbContext.DB_AccountStateTrei) is { Status: { IsSynced: false } made }) SetIncompleteApply(made.LastFailureReason ?? "The state is marked as failed.");
        }

        /// <summary>The state database is being closed: a read of it from here on fails, which says nothing of the record.</summary>
        internal static void NoteClosing(LiteDB.LiteDatabase? db)
        {
            if (db == null || (Volatile.Read(ref _lastRead) is { } last && ReferenceEquals(last.Db, db))) return;
            Volatile.Write(ref _lastRead, new Known(db, null));
        }

        /// <summary>The stored record is <paramref name="status"/> now, and holds whatever was held. Under <see cref="_marking"/>.</summary>
        private static void Written(LiteDB.LiteDatabase db, StateTreiStatus status)
        {
            Volatile.Write(ref _lastRead, new Known(db, status));
            Volatile.Write(ref _held, null);
        }

        /// <summary>
        /// Marks the state failed for <paramref name="reason"/> (<see cref="FailedRecord"/>, with what <paramref name="also"/> sets) and
        /// writes the record. The mark is made most often when this node's storage has just failed, which is when its write fails too: so it
        /// is held before the write, and every reader is told it from there on. When the write fails that is thrown, the mark stays held, and
        /// it is written once the storage takes it. A rebuild or a restore lifts a held mark as it lifts a written one.
        /// </summary>
        private static void Mark(LiteDB.LiteDatabase db, string reason, Action<StateTreiStatus>? also = null)
        {
            lock (_marking)
            {
                var (before, unread) = (Held(db), false);
                var status = FailedRecord(before != null ? before.Status : Stored(db, out unread), reason);
                also?.Invoke(status);
                HoldAndWrite(new Known(db, status, before?.Unread ?? unread));
            }
        }

        /// <summary>Makes <paramref name="record"/> the one that counts, and writes it: now, or once the storage takes it, and then what refused it is thrown. Under <see cref="_marking"/>.</summary>
        private static void HoldAndWrite(Known record, TimeSpan? wait = null)
        {
            Volatile.Write(ref _held, record);
            try { Write(record, wait); }
            catch
            {
                _ = WriteOnceItCanAsync(record);
                throw;
            }
        }

        /// <summary>Writes the held record, which is then no longer held. Under <see cref="_marking"/>.</summary>
        private static void Write(Known held, TimeSpan? wait = null)
        {
            using var own = NodeStateFaultException.ReadingOwnRecord(); // one that cannot be written stays held, and is what counts
            var status = held.Status!;
            if (held.Unread) KeepStops(status, Record(held.Db));
            BeforeMarkWriteForTests?.Invoke(status);
            ReplaceRecord(held.Db, status, wait);
            Written(held.Db, status);
        }

        /// <summary>How long after a write of a record that failed the next is tried, in milliseconds. (Tests lower it.)</summary>
        internal static int WriteAgainMs = 30_000;

        /// <summary>Writes a record whose write failed, so that a restart does not forget it: tried until it is written, lifted, or taken up in a later one.</summary>
        private static async Task WriteOnceItCanAsync(Known held)
        {
            for (var over = false; !over;)
            {
                await Task.Delay(WriteAgainMs).ConfigureAwait(false);
                DbBackgroundWork.Run(() => // (a close of the stores waits for it)
                {
                    lock (_marking)
                    {
                        over = !ReferenceEquals(_held, held) || !ReferenceEquals(held.Db, DbContext.DB_AccountStateTrei);
                        if (over) return;
                        try { Write(held); }
                        catch (Exception) { return; }
                        over = true;
                    }
                    LogUtility.Log($"[StateTreiStatusService] The record that could not be written is: {held.Status!.LastFailureReason ?? "synced"}", "StateTreiStatusService.WriteOnceItCanAsync");
                });
            }
        }

        /// <summary>
        /// As the node stops: writes a record that is still held in this process alone. False when the storage does not take a mark: the next start
        /// would read the older record, so the stop is not noted as a good one (<see cref="NodeShutdown"/>), and that start
        /// does not go by the state, as after a crash.
        /// </summary>
        public static bool WriteBeforeStop()
        {
            var db = DbContext.DB_AccountStateTrei;
            if (Held(db) == null) return true;
            lock (_marking)
            {
                if (Held(db) is not { } held) return true;
                try
                {
                    Write(held);
                    return true;
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"The record of the state could not be written before the node stops ({ex.Message}): {held.Status!.LastFailureReason ?? "synced"}", "StateTreiStatusService.WriteBeforeStop");
                    return held.Status!.IsSynced;
                }
            }
        }

        /// <summary>
        /// The state is being rebuilt or restored, or waits for that after one that failed: what is on chain may not be in it. Marked before
        /// the first row is removed, so ask after what was read.
        /// </summary>
        internal static bool IsBeingReplaced() => GetStatus() is { } status && (status.RebuildInProgress == true || status.RestoreDestroyed == true || status.WriterFailed == true);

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
        /// it (the peers, say) may go on writing. False when that is not known after <paramref name="wait"/>: the state stays marked as
        /// it was. From there on it counts also when the record itself cannot be written yet, as a mark does: a repaired node does not
        /// wait for another repair.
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

                // The marks a rebuild or restore lifts are gone with it, those held in this process too, and the state is applied
                // through the height it was marked synced at.
                try
                {
                    lock (_marking)
                        HoldAndWrite(new Known(db, new StateTreiStatus { Id = 1, IsSynced = true, LastSyncedHeight = height, LastSyncTime = DateTime.UtcNow }), wait);
                }
                finally { StateData.RaiseStateAppliedThroughOnRepair(height); }

                LogUtility.Log(
                    $"[StateTreiStatusService] State trie marked as SYNCED at height {height}.",
                    "StateTreiStatusService.SetSynced");
                return true;
            }
            catch (Exception ex)
            {
                var counts = Held(DbContext.DB_AccountStateTrei)?.Status?.IsSynced == true;
                ErrorLogUtility.LogError(counts
                    ? $"The state at height {height} counts as synced, which could not be written yet ({ex.Message}). It is written once the storage takes it."
                    : $"The state at height {height} is not marked synced: {ex.Message}", "StateTreiStatusService.SetSynced");
                return counts;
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
            lock (_marking)
            {
                var now = GetStatus() ?? new StateTreiStatus { IsSynced = false };
                var status = KeepStops(new() { Id = 1, IsSynced = now.IsSynced, LastSyncedHeight = now.LastSyncedHeight, LastSyncTime = DateTime.UtcNow, LastFailureReason = now.LastFailureReason }, now);
                status.RestoreDestroyed = destroyed;
                ReplaceRecord(db, status, StoreCheckpoint.RepairWait);
                Written(db, status);
            }
        }

        /// <summary>
        /// Marks a rebuild as started, durably and before anything is destroyed: IsSynced=false with
        /// <see cref="StateTreiStatus.RebuildInProgress"/> set, keeping any restore stop. Only the rebuild's end clears it. A record that
        /// cannot be read may hold one, and counts as one that does: the rebuild then has to find a block of every height.
        /// </summary>
        public static void SetRebuildStarted()
        {
            var db = DbContext.DB_AccountStateTrei;
            if (db == null) return;
            lock (_marking)
            {
                var status = new StateTreiStatus
                {
                    Id = 1,
                    IsSynced = false,
                    LastSyncedHeight = Globals.LastBlock?.Height ?? 0,
                    LastSyncTime = DateTime.UtcNow,
                    LastFailureReason = "A state rebuild started and did not complete.",
                    RestoreDestroyed = CannotBeRead() ? true : GetStatus()?.RestoreDestroyed,
                    RebuildInProgress = true,
                };
                ReplaceRecord(db, status, StoreCheckpoint.RepairWait);
                Written(db, status); // a rebuild starts a new record: the marks held in this process go with the old one
            }
        }

        /// <summary>
        /// Marks the state unsynced with a reason. Keeps a restore stop and a rebuild in progress: a fault reported while
        /// a rebuild replays (a reserve settlement, the withdrawal store) used to clear the rebuild's durable stop
        /// mid-replay. Only the rebuild's end decides it (<see cref="EndRebuildWithFailures"/>).
        /// </summary>
        public static void SetFailed(string reason) => SetFailed(reason, null);

        private static void SetFailed(string reason, Action<StateTreiStatus>? also)
        {
            try
            {
                var db = DbContext.DB_AccountStateTrei;
                if (db == null) return;

                Mark(db, reason, also);

                LogUtility.Log(
                    $"[StateTreiStatusService] State trie marked as FAILED: {reason}",
                    "StateTreiStatusService.SetFailed");
            }
            catch (Exception ex)
            {
                // The mark is held in this process all the same (Mark).
                ErrorLogUtility.LogError($"Could not write that the state failed ({ex.Message}). {reason} This process goes by it, and writes it once its storage lets it.", "StateTreiStatusService.SetFailed");
            }
        }

        /// <summary>
        /// The record a failure writes: unsynced with <paramref name="reason"/>, keeping every stop the current record holds
        /// (a restore stop, a rebuild in progress, missing writes, the outvoted mark, a burn cut off).
        /// </summary>
        private static StateTreiStatus FailedRecord(StateTreiStatus? existing, string reason) => KeepStops(new()
        {
            Id = 1,
            IsSynced = false,
            LastSyncedHeight = Globals.LastBlock?.Height ?? 0,
            LastSyncTime = DateTime.UtcNow,
            LastFailureReason = reason,
        }, existing);

        /// <summary>Adds the stops <paramref name="existing"/> holds to <paramref name="status"/>, which keeps its own.</summary>
        private static StateTreiStatus KeepStops(StateTreiStatus status, StateTreiStatus? existing)
        {
            status.RestoreDestroyed ??= existing?.RestoreDestroyed; // a later failure does not lift the restore stop
            status.RebuildInProgress ??= existing?.RebuildInProgress;
            status.WriterFailed ??= existing?.WriterFailed;
            status.IncompleteApply ??= existing?.IncompleteApply; // a later failure does not repair the omitted writes
            if (status.SlashDigestOutvoted == null) // nor make this node's slashing state the chain's
                (status.SlashDigestOutvoted, status.SlashDigestOutvotedAt) = (existing?.SlashDigestOutvoted, existing?.SlashDigestOutvotedAt);
            status.BurnCutOff ??= existing?.BurnCutOff;
            return status;
        }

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
        /// outvoted on the slashing digest.
        /// </summary>
        public static bool HoldsStateAppliedThroughDown() =>
            GetStatus() is { } status && (status.IncompleteApply == true || status.SlashDigestOutvoted != null);

        private const string WriterFailure = "state_writer_failure";

        /// <summary>The account store may be the one that failed. The settings log survives a stop without a checkpoint.</summary>
        internal static void NoteWriterFailure(string name)
        {
            var settings = DbContext.DB_Settings;
            settings.GetCollection(WriterFailure).Upsert(new LiteDB.BsonDocument { ["_id"] = 1, ["Store"] = name });
            if (StoreCheckpoint.OnDisk(settings) is { } why) throw new IOException(why);
        }

        /// <summary>At open, move the stop to the state record. Leave the first copy until the second one is durable.</summary>
        internal static void RecallWriterFailure()
        {
            var marks = DbContext.DB_Settings.GetCollection(WriterFailure);
            if (marks.FindById(1) is not { } mark) return;
            StateData.HoldStateAppliedThroughBelowTip();
            var reason = $"The log writer of {mark["Store"].AsString} failed. A block may be missing state writes.";
            Mark(DbContext.DB_AccountStateTrei, reason, status =>
            {
                status.IncompleteApply = true;
                status.WriterFailed = true;
            });
            marks.Delete(1);
            StoreCheckpoint.Require(DbContext.DB_Settings);
        }

        /// <summary>
        /// A block was committed with some of its state writes not applied: the state is marked failed, and
        /// <see cref="StateTreiStatus.IncompleteApply"/> keeps probation from marking it synced until a rebuild or a snapshot
        /// restore repairs the omitted writes.
        /// </summary>
        public static void SetIncompleteApply(string reason) => MarkIncomplete(reason, burnCutOff: false);

        /// <summary>
        /// As <see cref="SetIncompleteApply"/>, for a burn or a correction a stop cut off between its writes, and with
        /// <see cref="StateTreiStatus.BurnCutOff"/> set in the same write: this node then judges no block until a rebuild or a
        /// snapshot restore repairs the state (<see cref="HeldForBurnRepair"/>). Returns whether both marks were written; they hold in this
        /// process also when they were not.
        /// </summary>
        public static bool SetBurnCutOff(string reason) => MarkIncomplete(reason, burnCutOff: true);

        /// <summary>Whether a burn or a correction a stop cut off left the state missing writes, and no rebuild or restore has repaired it since.</summary>
        public static bool HeldForBurnRepair() => GetStatus() is { IncompleteApply: true, BurnCutOff: true };

        /// <summary>A state write never committed. Do not judge blocks after restart until the state is repaired.</summary>
        internal static void SetUnfinishedWrite(string reason) => MarkIncomplete(reason, burnCutOff: false, writerFailed: true);

        private static bool MarkIncomplete(string reason, bool burnCutOff, bool writerFailed = false)
        {
            StateData.HoldStateAppliedThroughBelowTip(); // the tip's writes may be among the missing ones: its digest is not read
            try
            {
                var db = DbContext.DB_AccountStateTrei;
                if (db == null) return false;
                // One write: a failure recorded without the missing writes would be cleared by clean blocks.
                Mark(db, reason, status =>
                {
                    status.IncompleteApply = true;
                    if (burnCutOff) status.BurnCutOff = true;
                    if (writerFailed) status.WriterFailed = true;
                });
                LogUtility.Log($"[StateTreiStatusService] State trie marked as FAILED: {reason}", "StateTreiStatusService.SetIncompleteApply");
                ErrorLogUtility.LogError($"{reason} Blocks that apply cleanly afterwards do not restore the writes it omitted: run rebuildstate, or restore a snapshot, to repair the state.",
                    "StateTreiStatusService.SetIncompleteApply");
                return !burnCutOff || HeldForBurnRepair();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not record the incomplete state application ({ex.Message}). {reason} This process goes by it, and writes it once its storage lets it: run rebuildstate, or restore a snapshot, to repair the state.",
                    "StateTreiStatusService.SetIncompleteApply");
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
            if (GetStatus()?.SlashDigestOutvoted == reason && Held(DbContext.DB_AccountStateTrei) == null) return false;
            try
            {
                var db = DbContext.DB_AccountStateTrei ?? throw new InvalidOperationException("the state database is not open");
                // (No newer block raises the applied-through height once the mark is held.)
                Mark(db, reason, status =>
                {
                    status.SlashDigestOutvoted = reason;
                    status.SlashDigestOutvotedAt = height;
                });
                LogUtility.Log($"[StateTreiStatusService] State trie marked as FAILED: {reason}", "StateTreiStatusService.SetSlashDigestOutvoted");
                ErrorLogUtility.LogError($"{reason} Until the state is rebuilt ('rebuildstate') or restored from a snapshot, this node judges no block, signs nothing and its caster sits out; nothing is rolled back.",
                    "StateTreiStatusService.SetSlashDigestOutvoted");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"FATAL: could not record durably that this node was outvoted on the slashing digest ({ex.Message}). {reason} This process judges no block, signs nothing and its caster sits out; " +
                    "a restart before it could be written would forget the mark: rebuild the state ('rebuildstate') or restore a snapshot before running this node again.",
                    "StateTreiStatusService.SetSlashDigestOutvoted");
                return false;
            }
        }

        /// <summary>Test seam: runs with the record just before a mark is written; a throw stands for a write that fails.</summary>
        internal static Action<StateTreiStatus>? BeforeMarkWriteForTests;

        /// <summary>
        /// The outvoted mark (<see cref="StateTreiStatus.SlashDigestOutvoted"/>, also when it could not be written), or null when
        /// this node's slashing state was never outvoted since its last rebuild or restore.
        /// </summary>
        public static string? SlashDigestOutvoted() => GetStatus()?.SlashDigestOutvoted;

        /// <summary>
        /// A rebuild ended with replay failures. With a fault of this node's own storage among them the rebuilt state is
        /// not the chain's, and replaying the same store again cannot repair it: the durable rebuild stop stays (no
        /// validation, no probation, no snapshot) and the operator is told to resync. Failures the chain itself causes
        /// strand no node: the stop is lifted, a restore's with it (every height was replayed), and the node continues on
        /// probation as before.
        /// </summary>
        public static void EndRebuildWithFailures(string reason, bool nodeLocalFault)
        {
            if (nodeLocalFault)
            {
                SetFailed(reason);
                ErrorLogUtility.LogError($"{reason} This node's storage failed during the rebuild: resync the node (a fresh block store), then run rebuildstate.", "StateTreiStatusService.EndRebuildWithFailures");
                return;
            }
            SetFailed(reason, status => status.RebuildInProgress = status.RestoreDestroyed = null);
            SnapshotRestoreUtility.ClearStateDestroyed();
        }
    }
}
