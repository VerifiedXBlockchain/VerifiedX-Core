using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Models
{
    /// <summary>
    /// A delayed reserve row's status change, kept for the snapshot slots. A row's body never changes once written: it is
    /// copied into a slot once, and when it settles (or is called back or recovered) a slot takes the new status from here
    /// instead of copying the row and its data again. Stored in the snapshot DB beside the deletion records and dropped
    /// with them: above a rollback's target, and once every slot has passed it.
    /// </summary>
    public class ReserveStatusChange
    {
        public long Id { get; set; }
        public Guid RowId { get; set; }
        public ReserveTransactionStatus Status { get; set; }
        /// <summary>The block the change belongs to (StateWriteContext.StatusHeight).</summary>
        public long Height { get; set; }

        private static LiteDB.LiteDatabase? _indexedIn;

        public static LiteDB.ILiteCollection<ReserveStatusChange>? GetChanges()
        {
            var db = DbContext.DB_Snapshot;
            if (db == null) return null;
            var col = db.GetCollection<ReserveStatusChange>(DbContext.RSRV_RESERVE_STATUS_CHANGES);
            if (!ReferenceEquals(_indexedIn, db))
            {
                col.EnsureIndex(x => x.Height); // the snapshot reads the changes above a slot's height
                _indexedIn = db;
            }
            return col;
        }

        /// <summary>
        /// Records the row's status as it was just written. A change that cannot be recorded would leave every slot with the
        /// row's old status. If marking the slots unusable also fails, count a missed write in the block or its settlement.
        /// </summary>
        public static void Record(ReserveTransactions row)
        {
            try
            {
                var col = GetChanges();
                if (col == null) return;
                col.Insert(new ReserveStatusChange { RowId = row.Id, Status = row.ReserveTransactionStatus, Height = StateWriteContext.StatusHeight });
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to record the status of reserve row {row.Id}: {ex.Message}; every snapshot slot is retaken.", "ReserveStatusChange.Record");
                try { Services.StateSnapshotService.InvalidateAbove(-1); }
                catch (Exception invalidateEx)
                {
                    DbExtensions.NoteFailure(DbContext.RSRV_RESERVE_TRANSACTIONS);
                    ErrorLogUtility.LogError($"Snapshot slots could not be invalidated: {invalidateEx.Message}", "ReserveStatusChange.Record");
                }
            }
        }
    }
}
