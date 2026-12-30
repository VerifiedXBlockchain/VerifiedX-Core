using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Models
{
    /// <summary>
    /// Records the deletion of a diff-tracked state record (currently only SmartContractStateTrei —
    /// AccountStateTrei records are never deleted) so StateSnapshotService can propagate the
    /// deletion into snapshot slots. A "changed since height X" query cannot see deleted records;
    /// without tombstones a snapshot would resurrect them on restore.
    /// Stored in the snapshot DB; pruned once every valid slot has passed the tombstone height.
    /// </summary>
    public class StateTombstone
    {
        public long Id { get; set; }
        /// <summary>Source collection tag, e.g. "scstate".</summary>
        public string SourceColl { get; set; }
        /// <summary>Record key within the source collection (e.g. SmartContractUID).</summary>
        public string Key { get; set; }
        /// <summary>Block height at which the deletion occurred (StateWriteContext.StampHeight).</summary>
        public long Height { get; set; }

        public const string COLL_SCSTATE = "scstate";
        public const string COLL_ASTATE = "astate";
        /// <summary>A bridge exit record (VBTCBridgeBtcExitState), keyed by its id: a failed exit's record is deleted when the burn is exited again.</summary>
        public const string COLL_BRIDGE_EXITS = "bridgeexits";

        public static LiteDB.ILiteCollection<StateTombstone>? GetTombstones()
        {
            return DbContext.DB_Snapshot?.GetCollection<StateTombstone>(DbContext.RSRV_STATE_TOMBSTONES);
        }

        /// <summary>Restore validation cannot tell that a deletion was missed. If its record
        /// cannot be saved, every slot needs a full copy. If that mark also fails, replay the block.</summary>
        public static void Record(string sourceColl, string key)
        {
            try
            {
                var col = GetTombstones();
                if (col == null) return;
                var id = col.InsertSafe(new StateTombstone
                {
                    SourceColl = sourceColl,
                    Key = key,
                    Height = StateWriteContext.WriteHeight
                });
                if (id == null || id.IsNull) throw new System.IO.IOException("The deletion record was not saved.");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Failed to record tombstone {sourceColl}/{key}: {ex.Message}", "StateTombstone.Record");
                try { Services.StateSnapshotService.InvalidateAbove(-1); }
                catch (Exception invalidateEx)
                {
                    StateData.NoteApplyStepFailed(StateWriteContext.StampHeight, new System.IO.IOException("The deletion and snapshot invalidation were not recorded.", invalidateEx));
                    ErrorLogUtility.LogError($"Snapshot slots could not be invalidated: {invalidateEx.Message}", "StateTombstone.Record");
                }
            }
        }
    }
}
