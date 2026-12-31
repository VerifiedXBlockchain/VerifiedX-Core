using VerifiedXCore.Data;

namespace VerifiedXCore.Models
{
    /// <summary>
    /// One record per snapshot slot (0..2) in the snapshot DB. Slots hold rotating copies of all
    /// chain-derived state, spaced one snapshot cadence apart (steady state: H, H-10, H-20), so a
    /// fork of up to the max fork depth (10) always has an untainted slot at or below its target.
    ///
    /// Update-cycle ordering guarantees crash safety: a slot is marked <see cref="SnapshotSlotStatus.Updating"/>
    /// (and checkpointed) BEFORE any data is copied, and only marked <see cref="SnapshotSlotStatus.Valid"/>
    /// with its new height as the LAST step. A crash mid-cycle leaves the slot Updating (= unusable)
    /// while the other slots stay Valid.
    /// </summary>
    public class SnapshotManifest
    {
        /// <summary>Slot id, 1..SlotCount. Also the LiteDB _id — must never be 0, which LiteDB
        /// treats as "unassigned" and replaces with an auto-generated id.</summary>
        [LiteDB.BsonId]
        public int SlotId { get; set; }

        /// <summary>Block height this slot's state is consistent with (inclusive).</summary>
        public long Height { get; set; }

        /// <summary>Hash of the block at <see cref="Height"/> when the snapshot was taken. Restore
        /// verifies this against the local block store — a mismatch means the snapshot was taken
        /// on a fork branch (or the block store was rewound past it) and the slot must not be used.</summary>
        public string? BlockHash { get; set; }

        public SnapshotSlotStatus Status { get; set; } = SnapshotSlotStatus.Empty;

        /// <summary>
        /// A digest of each of the slot's tables, by tag, as the slot was marked valid with them; compared before a restore uses the
        /// slot (StateSnapshotService). Null for a slot marked without them, which is used as before.
        /// </summary>
        public Dictionary<string, string>? RowDigests { get; set; }

        public DateTime UpdatedUtc { get; set; }

        /// <summary>Bumped when the snapshot layout/collection set changes; mismatched slots are rebuilt.</summary>
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        /// <remarks>
        /// 2 (two branches, each on its own): a slot taken by an older build may hold the withdrawal store copied while one
        /// of its rebuilds ran (rows put back open before the rebuild closed them), and slots from before the anchor check on
        /// every cycle could have been re-anchored to a block they do not hold the state of (a dead branch diffed forward after
        /// a fast rollback). 3: the build with both, so a slot written by a build with only one of them is retaken too.
        /// 4: slots hold the contracts' ledger entries (Globals.VaultLedgerHeight), so a slot taken without them is retaken.
        /// 5: the reserve transaction rows are copied by stamp. Rows written by an older build carry none, so a slot that
        /// was last updated by one could miss their changes on its next cycle: every slot is retaken whole once.
        /// 6: slots hold the validator seats and the sets taken at their change points, so a slot taken without them is retaken.
        /// 7: a reserve row's later status changes are kept beside the slot's rows and applied on restore, not copied into
        /// the row. An older build would restore such a slot's rows with the statuses they had when copied in, so it must not
        /// take a slot of this build (and this build retakes the older slots once).
        /// 8: the bridge's lock, exit, redeemed-burn and refund rows are copied by stamp. Rows written by an older build carry
        /// none, so a slot last updated by one could miss their changes on its next cycle: every slot is retaken whole once.
        /// </remarks>
        public const int CurrentSchemaVersion = 8;
        public const int SlotCount = 3;

        /// <summary>Wave 5 deep anchors: dedicated slots refreshed on coarse cadences (~H-100 and
        /// ~H-1000) so a fork deeper than the rotating slots (~20 blocks) still restores in
        /// minutes — the hours-long genesis rebuild is never part of fork recovery. Anchor slots
        /// share the manifest, so restore selection/anchoring/invalidation include them for free;
        /// only the fine 10-block rotation excludes them.</summary>
        public const int AnchorSlot100 = 4;
        public const int AnchorSlot1000 = 5;
        public const int AnchorCadence100 = 100;
        public const int AnchorCadence1000 = 1000;

        public static LiteDB.ILiteCollection<SnapshotManifest>? GetManifest()
        {
            return DbContext.DB_Snapshot?.GetCollection<SnapshotManifest>(DbContext.RSRV_SNAPSHOT_MANIFEST);
        }
    }

    public enum SnapshotSlotStatus
    {
        Empty = 0,
        Updating = 1,
        Valid = 2,
        Invalid = 3
    }
}
