using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Maintains rotating snapshots of ALL chain-derived state in <c>rsrvsnapshot.db</c> so fork
    /// and crash recovery can restore state from a near-tip snapshot and replay a handful of
    /// blocks instead of wiping everything and replaying the entire chain from genesis
    /// (ResetTreis, ~45 min on mainnet).
    ///
    /// Design:
    /// - 3 slots, refreshed every <see cref="SnapshotCadence"/> blocks (steady state heights
    ///   H, H-10, H-20). Forks are bounded at depth ≤10, so the H-10/H-20 slots always cover a
    ///   fork target even when the newest slot is fork-tainted or mid-update.
    /// - The two big treis (account state, SC state) are diff-copied via their
    ///   <c>LastModifiedHeight</c> stamp (see StateTreiStampExtensions) plus deletion tombstones;
    ///   every other chain-derived collection is small (&lt;1 MB) and fully re-copied each cycle.
    /// - A delayed reserve row is copied on creation and again if marked as waiting. Status changes reach the slot as small records
    ///   (ReserveStatusChange) kept beside the rows and applied when the slot is restored.
    /// - From the block path, a slot that must be retaken whole (empty, invalid, left mid-cycle, or its anchor block
    ///   replaced) is copied by a background task while blocks go on; a later cycle brings it to its own block by the
    ///   rows changed since the copy began, so no block waits for a whole copy.
    /// - From the block path, a slot is also rolled forward off it: the block only waits for a read of every store to be
    ///   opened, and the copy reads the state as it stood at that block while later blocks go on (<see cref="HandOver"/>).
    /// - Crash safety without transactions: a slot is marked Updating (checkpointed) BEFORE data
    ///   is written and marked Valid with its new height (checkpointed) as the LAST step. A crash
    ///   mid-cycle leaves that slot Updating (= unusable, rebuilt by full copy next cycle) while
    ///   the other slots stay Valid.
    /// </summary>
    public static class StateSnapshotService
    {
        public const int SnapshotCadence = 10;
        private const long MinSnapshotHeight = 30;
        private static volatile bool _isSnapshotting = false;

        public static bool IsSnapshotting => _isSnapshotting;

        private sealed class SnapColl
        {
            public string Tag = "";
            public Func<LiteDatabase?> SourceDb = () => null;
            public string SourceColl = "";
            /// <summary>Diff-tracked via LastModifiedHeight; otherwise fully re-copied each cycle.</summary>
            public bool DiffTracked;
            /// <summary>Record key field used to apply deletion tombstones (diff-tracked only).</summary>
            public string? KeyField;
            /// <summary>Tombstone source tag (StateTombstone.SourceColl) for this collection.</summary>
            public string? TombstoneTag;
        }

        /// <summary>
        /// The definitive snapshot set — every chain-derived collection wiped by
        /// BlockRollbackUtility.WipeChainDerivedState must be represented here, or a restore
        /// would leave it empty with only the replayed tail re-populated.
        /// Local/secret collections (wallets, keys, FROST material, arbiter shares, bridge
        /// mint tracking, shielded wallets, reserve account keys) are deliberately absent.
        /// </summary>
        /// <summary>The collections every snapshot copies (tests).</summary>
        internal static IEnumerable<string> SourceCollectionNames => Specs.Select(s => s.SourceColl);

        private const string CheckpointCommitmentTag = "fncommit";
        private const string VaultRecordsTag = "vbtcv2c";

        /// <summary>The open store whose vault records were all found in their small form since it was opened and last restored into. Every write keeps it.</summary>
        private static LiteDatabase? _smallVaultRecords;

        /// <summary>
        /// The collections a finality checkpoint's state commitment covers (CheckpointCommitment): only those whose every
        /// field is the chain's, the same on every node that applied the same blocks. Several snapshot collections carry a
        /// node's own fields beside chain data (a withdrawal request's local signing attempts and sessions, a consumed
        /// burn's local clock time), and hashing those would split honest nodes. A collection joins this list only once
        /// it is checked to hold nothing node-local; a test names the list.
        /// </summary>
        internal static readonly string[] CommittedTags =
        {
            "astate", "scstate", "vledger",
            "btchdr", "btcscript", "btccoin", "btctotal", "btcmeta", "btcsigners", "btcwd", "btcpay",
            "valbond", "valseat", "valseatset", "valevid", "burnatt",
            "fnvotes", "fnckpt",
        };

        internal static IEnumerable<(string Tag, Func<LiteDatabase?> Db, string Coll)> CommittedSources => Sources.Where(s => CommittedTags.Contains(s.Tag));

        /// <summary>Every collection the blocks make, with those outside the state commitment (GenesisRules.StateRefusal asks them all).</summary>
        internal static IEnumerable<(string Tag, Func<LiteDatabase?> Db, string Coll)> Sources => Specs.Select(s => (s.Tag, s.SourceDb, s.SourceColl));

        private static readonly SnapColl[] Specs =
        {
            new SnapColl { Tag = "astate", SourceDb = () => DbContext.DB_AccountStateTrei, SourceColl = DbContext.RSRV_ASTATE_TREI, DiffTracked = true, KeyField = "Key", TombstoneTag = StateTombstone.COLL_ASTATE },
            new SnapColl { Tag = "scstate", SourceDb = () => DbContext.DB_SmartContractStateTrei, SourceColl = DbContext.RSRV_SCSTATE_TREI, DiffTracked = true, KeyField = "SmartContractUID", TombstoneTag = StateTombstone.COLL_SCSTATE },
            new SnapColl { Tag = "scretired", SourceDb = () => DbContext.DB_SmartContractStateTrei, SourceColl = RetiredContractUid.CollectionName },
            // Contracts' ledgers once they have moved (Globals.VaultLedgerHeight): one entry a holder, copied by stamp. An
            // entry is never deleted (a deleted contract's entries are set to zero), so no tombstones are needed. Left out
            // of a slot, a restored node would read every holder at zero.
            new SnapColl { Tag = "vledger", SourceDb = () => DbContext.DB_SmartContractStateTrei, SourceColl = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.CollectionName, DiffTracked = true },
            // The holder count's open claims and each vault's claimants at zero (Globals.VaultFiguresHeight). Rows are never
            // deleted (a count goes to zero), so no tombstones are needed.
            new SnapColl { Tag = "vclaims", SourceDb = () => DbContext.DB_SmartContractStateTrei, SourceColl = VerifiedXCore.Bitcoin.Attestation.VaultClaims.CollectionName, DiffTracked = true },
            new SnapColl { Tag = "wstate", SourceDb = () => DbContext.DB_WorldStateTrei, SourceColl = DbContext.RSRV_WSTATE_TREI },
            new SnapColl { Tag = "decshop", SourceDb = () => DbContext.DB_DecShopStateTrei, SourceColl = DbContext.RSRV_DECSHOPSTATE_TREI },
            new SnapColl { Tag = "dnr", SourceDb = () => DbContext.DB_DNR, SourceColl = DbContext.RSRV_DNR },
            new SnapColl { Tag = "btcdnr", SourceDb = () => DbContext.DB_DNR, SourceColl = DbContext.RSRV_BITCOIN_ADNR },
            new SnapColl { Tag = "topic", SourceDb = () => DbContext.DB_TopicTrei, SourceColl = DbContext.RSRV_TOPIC_TREI },
            new SnapColl { Tag = "vote", SourceDb = () => DbContext.DB_Vote, SourceColl = DbContext.RSRV_VOTE },
            new SnapColl { Tag = "tokenvote", SourceDb = () => DbContext.DB_Wallet, SourceColl = DbContext.RSRV_TOKEN_VOTE },
            // Delayed reserve sends: a row is kept after it settles (only its status changes), so the collection only grows.
            // Copied by stamp, not whole. A row is never deleted on its own, so no tombstones are needed.
            // A row's later status changes are not stamps on it: they reach a slot apart (ReserveStatusChange, ReserveStatusTag).
            new SnapColl { Tag = ReserveRowsTag, SourceDb = () => DbContext.DB_Reserve, SourceColl = DbContext.RSRV_RESERVE_TRANSACTIONS, DiffTracked = true },
            // How far each recovery of more than a block has come (Globals.BlockWriteLimitHeight). Rows are never deleted: no tombstones.
            new SnapColl { Tag = "rsrvrecover", SourceDb = () => DbContext.DB_Reserve, SourceColl = ReserveRecovery.CollectionName, DiffTracked = true },
            new SnapColl { Tag = "rsrvtxcb", SourceDb = () => DbContext.DB_Reserve, SourceColl = DbContext.RSRV_RESERVE_TRANSACTIONS_CALLED_BACK },
            new SnapColl { Tag = "tokwd", SourceDb = () => DbContext.DB_TokenizedWithdrawals, SourceColl = DbContext.RSRV_TOKENIZED_WITHDRAWALS },
            new SnapColl { Tag = "vbtcwd", SourceDb = () => DbContext.DB_VBTCWithdrawalRequests, SourceColl = DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS },
            // The bridge's locks, exits, redeemed burns and refunds: kept for good, so copied by stamp, not whole. Only a
            // failed exit's record is ever deleted (when its burn is exited again), so only exits have tombstones.
            new SnapColl { Tag = "bridgelocks", SourceDb = () => DbContext.DB_VBTCWithdrawalRequests, SourceColl = VBTCBridgeLockState.CollectionName, DiffTracked = true },
            new SnapColl { Tag = "bridgeexits", SourceDb = () => DbContext.DB_VBTCWithdrawalRequests, SourceColl = VBTCBridgeBtcExitState.CollectionName, DiffTracked = true, KeyField = "_id", TombstoneTag = StateTombstone.COLL_BRIDGE_EXITS },
            new SnapColl { Tag = "bridgeburns", SourceDb = () => DbContext.DB_VBTCWithdrawalRequests, SourceColl = VBTCBridgeConsumedBurn.CollectionName, DiffTracked = true },
            new SnapColl { Tag = "bridgerefunds", SourceDb = () => DbContext.DB_VBTCWithdrawalRequests, SourceColl = VBTCBridgeRefundState.CollectionName, DiffTracked = true },
            new SnapColl { Tag = VaultRecordsTag, SourceDb = () => DbContext.DB_vBTC, SourceColl = DbContext.RSRV_VBTC_V2_CONTRACTS },
            new SnapColl { Tag = "vbtcv2x", SourceDb = () => DbContext.DB_vBTC, SourceColl = DbContext.RSRV_VBTC_V2_CANCELLATIONS },
            // Bitcoin facts in consensus. These grow with the number of vaults and deposits, so they are copied by
            // stamp, not whole. Their rows are never deleted (a status changes instead), so no tombstones are needed.
            new SnapColl { Tag = "btchdr", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Headers, DiffTracked = true },
            new SnapColl { Tag = "btcscript", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts, DiffTracked = true },
            new SnapColl { Tag = "btccoin", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Coins, DiffTracked = true },
            new SnapColl { Tag = "btctotal", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Totals, DiffTracked = true },
            new SnapColl { Tag = "btcmeta", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Meta },
            new SnapColl { Tag = "btcsigners", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.SignerSets, DiffTracked = true },
            new SnapColl { Tag = "btcwd", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Withdrawals, DiffTracked = true },
            new SnapColl { Tag = "btcpay", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Payments, DiffTracked = true },
            // What each Bitcoin block credited to vaults, and the marker that these totals are built (Globals.VaultFiguresHeight).
            // Rows are never deleted (a total goes to zero), so no tombstones are needed.
            new SnapColl { Tag = "btccredit", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.VaultFigures.BlockCredits, DiffTracked = true },
            // A watched vault's completed withdrawals, in all (Globals.VaultFiguresHeight). Rows are never deleted.
            new SnapColl { Tag = "btccompleted", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.VaultFigures.Completed, DiffTracked = true },
            // The last paid withdrawals' fee rates, one row (Globals.SweepRateRingHeight). Never deleted.
            new SnapColl { Tag = "btcsweeprate", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.VaultFigures.SweepRates, DiffTracked = true },
            // Validator bonds: small, rows never deleted.
            new SnapColl { Tag = "valbond", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = ValidatorBond.Collection, DiffTracked = true },
            // The seats and the sets taken at their change points: small, rows never deleted.
            new SnapColl { Tag = "valseat", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = ValidatorSeats.Collection, DiffTracked = true },
            new SnapColl { Tag = "valseatset", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = ValidatorSeats.SetsCollection, DiffTracked = true },
            // Evidence recorded against validators: small. A row is deleted only by a fast rollback, which removes the rows
            // recorded above its target and marks every slot above it unusable, so no slot's diff misses a deletion.
            new SnapColl { Tag = "valevid", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = SlashingEvidence.Collection, DiffTracked = true },
            // The slashing digest's entries, written and removed with the evidence rows (and, from B5, the corrections): the
            // same rule. Without them a restored node would sign D_0 and its certificates would count for nothing.
            new SnapColl { Tag = "slashdig", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = SlashDigest.Collection, DiffTracked = true },
            // Burns the seats attested: small, rows never deleted.
            new SnapColl { Tag = "burnatt", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Services.BurnAttestations.Collection, DiffTracked = true },
            // The seeds the committees are drawn with: one small row a change point, never deleted.
            new SnapColl { Tag = "cmseed", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = CommitteeSeed.Collection, DiffTracked = true },
            new SnapColl { Tag = "cmemseed", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = CommitteeSeed.EmergencyCollection, DiffTracked = true },
            // The finality checkpoints' state commitments: one small row a checkpoint, never deleted.
            new SnapColl { Tag = CheckpointCommitmentTag, SourceDb = () => DbContext.DB_BtcAttest, SourceColl = CheckpointCommitment.Collection, DiffTracked = true },
            // Finality's votes and checkpoints: rows never deleted. In the state commitment like any other chain state.
            new SnapColl { Tag = "fnvotes", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = Finality.VotesCollection, DiffTracked = true },
            new SnapColl { Tag = "fnckpt", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = Finality.CheckpointsCollection, DiffTracked = true },
            // Stalled Bitcoin reports and the seats suspended for an attestation outage (BtcReportOutage): a few rows, deleted as
            // the attested state moves on, so copied whole. Derived from blocks; outside the state commitment.
            new SnapColl { Tag = "btcstalled", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.StalledReports },
            new SnapColl { Tag = "btcattsusp", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.Suspended },
            // Holders' controls of their exits (Globals.ExitHolderControlHeight): one row a burn, never deleted. Outside the
            // state commitment.
            new SnapColl { Tag = "exitctl", SourceDb = () => DbContext.DB_BtcAttest, SourceColl = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitControlCollection, DiffTracked = true },
            // Shielded pool chain state (~229 KB today). CommitmentRecord mutates (IsSpent), so
            // full-copy is required for correctness anyway; promote to diff-tracking if the pool
            // ever grows into the tens of MB.
            new SnapColl { Tag = "privcomm", SourceDb = () => DbContext.DB_Privacy, SourceColl = PrivacyDbContext.PRIV_COMMITMENTS },
            new SnapColl { Tag = "privnull", SourceDb = () => DbContext.DB_Privacy, SourceColl = PrivacyDbContext.PRIV_NULLIFIERS },
            new SnapColl { Tag = "privpool", SourceDb = () => DbContext.DB_Privacy, SourceColl = PrivacyDbContext.PRIV_POOL_STATE },
            new SnapColl { Tag = "privmerkle", SourceDb = () => DbContext.DB_Privacy, SourceColl = PrivacyDbContext.PRIV_MERKLE_NODES },
        };

        /// <summary>The open stores that hold chain state, each once.</summary>
        internal static IEnumerable<LiteDatabase> StateStores() => Specs.Select(x => x.SourceDb()).OfType<LiteDatabase>().Distinct();

        private static string SlotCollName(int slot, string tag) => $"s{slot}_{tag}";

        private const string ReserveRowsTag = "rsrvtx";
        /// <summary>A slot's reserve row statuses changed since the row was copied in: one small document a row (_id = row id).</summary>
        private const string ReserveStatusTag = "rsrvtxst";

        // ── Manifest ────────────────────────────────────────────────────────────────────────

        /// <summary>Returns all slot manifests, creating Empty entries on first use.</summary>
        public static List<SnapshotManifest> GetSlots()
        {
            var col = SnapshotManifest.GetManifest();
            if (col == null) return new List<SnapshotManifest>();

            var slots = col.FindAll().ToList();
            for (int i = 1; i <= SnapshotManifest.SlotCount; i++)
            {
                if (slots.All(x => x.SlotId != i))
                {
                    var slot = new SnapshotManifest { SlotId = i, Height = 0, Status = SnapshotSlotStatus.Empty, UpdatedUtc = DateTime.UtcNow };
                    col.Upsert(slot);
                    slots.Add(slot);
                }
            }
            return slots.OrderBy(x => x.SlotId).ToList();
        }

        public static bool HasValidSlot() => GetSlots().Any(IsUsable);

        private static bool IsUsable(SnapshotManifest slot) =>
            slot.Status == SnapshotSlotStatus.Valid && slot.SchemaVersion == SnapshotManifest.CurrentSchemaVersion;

        /// <summary>Newest usable slot at or below the rollback target, or null (caller falls back to ResetTreis).</summary>
        public static SnapshotManifest? PickSlotForRestore(long targetHeight) =>
            GetSlots().Where(x => IsUsable(x) && x.Height <= targetHeight)
                      .OrderByDescending(x => x.Height)
                      .FirstOrDefault();

        /// <summary>
        /// FORK-TAINT GUARD: True when the slot's recorded block hash matches the block currently
        /// in the local store at the slot's height. Height comparison alone cannot detect a
        /// snapshot taken on a fork branch that ran deeper than the rollback target — the hash
        /// anchor can. A legacy slot without a hash is usable only while chain selection is open.
        /// </summary>
        public static bool VerifySlotAnchor(SnapshotManifest slot)
        {
            try
            {
                return AnchorMatches(slot);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[Snapshot] Anchor verification failed for slot {slot.SlotId}: {ex.Message}", "StateSnapshotService.VerifySlotAnchor");
                return false; // can't prove it's clean → don't use it
            }
        }

        // A different hash proves a slot is stale. A failed read proves nothing about it.
        private static bool AnchorMatches(SnapshotManifest slot) =>
            string.IsNullOrEmpty(slot.BlockHash) ? !GenesisRules.Selected : BlockchainData.StoredBlockHashAt(slot.Height) == slot.BlockHash;

        /// <summary>
        /// Newest usable slot at or below the target whose block-hash anchor matches the local
        /// block store. Slots that fail anchor verification are marked Invalid (they were taken
        /// on a fork branch) and the next-older slot is tried. Null → caller falls back to ResetTreis.
        /// </summary>
        public static SnapshotManifest? PickVerifiedSlotForRestore(long targetHeight)
        {
            var candidates = GetSlots()
                .Where(x => IsUsable(x) && x.Height <= targetHeight)
                .OrderByDescending(x => x.Height);

            var manifest = SnapshotManifest.GetManifest();
            foreach (var slot in candidates)
            {
                var anchored = VerifySlotAnchor(slot);
                if (anchored && SlotHoldsItsRows(slot))
                    return slot;

                LogUtility.Log(anchored
                    ? $"[Snapshot] Slot {slot.SlotId} (height {slot.Height}) does not hold the rows it was marked valid with: its file lost a write. Invalidating and trying an older slot."
                    : $"[Snapshot] Slot {slot.SlotId} (height {slot.Height}) failed block-hash anchor check — " +
                      $"snapshot was taken on a fork branch. Invalidating and trying an older slot.",
                    "StateSnapshotService.PickVerifiedSlotForRestore");
                slot.Status = SnapshotSlotStatus.Invalid;
                slot.UpdatedUtc = DateTime.UtcNow;
                manifest?.Upsert(slot);
            }
            TryCheckpoint();
            return null;
        }

        /// <summary>
        /// Marks slots above the given height Invalid (their state includes rolled-back blocks) and drops the deletion
        /// records above it. Those deletions happened on the discarded blocks; a later diff cycle applying one would remove
        /// a row that is live on the chain that replaced them. Records at or below the height stay: valid slots diff from them.
        /// </summary>
        public static void InvalidateAbove(long height)
        {
            lock (Marking) // a roll marks its slot either before this (and it is invalidated here) or not at all
            {
                Interlocked.Increment(ref _stateGeneration); // a slot being rebuilt or rolled read state this call is replacing
                var col = SnapshotManifest.GetManifest();
                if (col == null) return;
                foreach (var slot in GetSlots().Where(x => x.Status == SnapshotSlotStatus.Valid && x.Height > height))
                {
                    slot.Status = SnapshotSlotStatus.Invalid;
                    slot.UpdatedUtc = DateTime.UtcNow;
                    col.Upsert(slot);
                }
                DropDeletionRecordsAbove(height);
                TryCheckpoint();
            }
        }

        /// <summary>
        /// On the first start of a build whose snapshot format is newer than a valid slot's: invalidates every slot (each is
        /// rebuilt by a full copy anyway) and drops every deletion record. Records written before this build may be left
        /// from a rollback that never dropped them, and no record is needed once no slot is usable. Later starts find no
        /// older slot and do nothing.
        /// </summary>
        public static void ResetAfterFormatChange()
        {
            if (!GetSlots().Any(x => x.Status == SnapshotSlotStatus.Valid && x.SchemaVersion < SnapshotManifest.CurrentSchemaVersion))
                return;
            InvalidateAbove(-1);
            LogUtility.Log("[Snapshot] Slots from an older snapshot format were invalidated and their deletion records dropped; the next cycles rebuild them.", "StateSnapshotService");
        }

        /// <summary>
        /// Drops the deletion records above <paramref name="height"/>. Called with the stored tip at startup too: no deletion
        /// happens above the tip, so any record there is left from a rollback that did not finish dropping it. The block lock is
        /// held there from the read of the tip on: a block applied in between would lose the records it made.
        /// </summary>
        public static void DropDeletionRecordsAbove(long height)
        {
            StateTombstone.GetTombstones()?.DeleteMany(x => x.Height > height);
            ReserveStatusChange.GetChanges()?.DeleteMany(x => x.Height > height);
        }

        // ── Snapshot creation ───────────────────────────────────────────────────────────────

        /// <summary>A rebuild runs, or one began, while this slot was copied.</summary>
        private static bool RebuildOverlapped(long height, long rebuildsBefore) =>
            WithdrawalStoreBeingRebuilt(height) || VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.RebuildsStarted != rebuildsBefore;

        /// <summary>
        /// While the withdrawal-store rebuild runs, a row it has put back reads "requested" until the rebuild brings it to
        /// how its withdrawal ended: a snapshot then would keep it open, and a restore of it bring it back so. Asked when a
        /// cycle starts, and again before its slot is marked valid (a rebuild may have started while it copied).
        /// </summary>
        private static bool WithdrawalStoreBeingRebuilt(long height)
        {
            if (!VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsRunning) return false;
            LogUtility.Log($"[Snapshot] Skipped cycle at {height}: the withdrawal store is being rebuilt.", "StateSnapshotService");
            return true;
        }

        // On anchor heights a fine cycle can take the anchor's turn. Both decisions belong to the same block.
        private sealed record Rotation(List<SnapshotManifest> Slots, int? Kept);

        /// <summary>
        /// The block path's snapshot work (BlockValidatorService), off the path on every node: the block waits only for a copy's reads
        /// to be opened. A node that catches up takes no fine cycle, so a slot copied in the background is finished, and an anchor's
        /// turn that found a copy under way is taken, at its next block.
        /// </summary>
        internal static Task UpdateDueCycleAsync(long height, string? blockHash)
        {
            if (height % SnapshotCadence == 0)
            {
                var anchor = AnchorDue(height, out var rotation);
                if (!anchor.HasValue) return Task.CompletedTask;
                if (anchor.Value != 0)
                    return UpdateAnchorCycleAsync(height, blockHash, anchor.Value, true, rotation);
                if (Globals.IsChainSynced) return UpdateCycleAsync(height, blockHash, true, rotation);
            }
            if (FinishDueAtThisBlock) return FinishCaughtUp(height, blockHash);
            if (PendingAnchorDueAtThisBlock && Interlocked.Exchange(ref _anchorPending, 0) is var pending && pending != 0)
                return UpdateAnchorCycleAsync(height, blockHash, pending, true, null, deferred: true);
            return Task.CompletedTask;
        }

        /// <summary>Whether the block path has snapshot work at a block that is not a cycle's (BlockValidatorService).</summary>
        internal static bool WorkDueAtThisBlock => FinishDueAtThisBlock || PendingAnchorDueAtThisBlock;

        private static bool PendingAnchorDueAtThisBlock =>
            !Globals.IsChainSynced && Volatile.Read(ref _anchorPending) != 0 && !RollUnderWay && !_isSnapshotting;

        /// <summary>
        /// Per-cadence roll-forward, called synchronously from the block commit path (inside the
        /// block-processing lock, so no UpdateTreis can run concurrently). Rolls the oldest slot
        /// forward to <paramref name="height"/> — a diff cycle when the slot is usable, a full
        /// copy when it is Empty/Invalid/stale-schema.
        /// </summary>
        /// <param name="rebuildInBackground">From the block path: a slot to be retaken whole is copied by a background task
        /// (and finished by a later cycle) instead of here, and the oldest usable slot is rolled forward meanwhile.</param>
        public static Task UpdateCycleAsync(long height, string? blockHash = null, bool rebuildInBackground = false) =>
            UpdateCycleAsync(height, blockHash, rebuildInBackground, null);

        private static Task UpdateCycleAsync(long height, string? blockHash, bool rebuildInBackground, Rotation? rotation)
        {
            // An anchor cycle that went to finishing another slot is this cycle's work instead.
            if (rebuildInBackground && !_isSnapshotting && !RollUnderWay && Interlocked.Exchange(ref _anchorPending, 0) is var pendingAnchor && pendingAnchor != 0)
                return UpdateAnchorCycleAsync(height, blockHash, pendingAnchor, true, rotation, deferred: true);
            if (_isSnapshotting) return Task.CompletedTask;
            if (RollUnderWay)
            {
                // One roll at a time: the slots stay as they are until a later cycle.
                LogUtility.Log($"[Snapshot] Skipped cycle at {height}: the slot rolled forward at an earlier block is still being copied.", "StateSnapshotService");
                return Task.CompletedTask;
            }
            if (height < MinSnapshotHeight) return Task.CompletedTask;
            if (DbContext.DB_Snapshot == null)
            {
                // A missing snapshot DB means the entire fast-recovery layer is inert (every
                // recovery falls back to the 45-min ResetTreis). This must never be silent —
                // it hid a bug where Initialize() didn't open the DB at all.
                ErrorLogUtility.LogError(
                    $"[Snapshot] SNAPSHOTS DISABLED: DbContext.DB_Snapshot is null at height {height} — " +
                    $"rsrvsnapshot.db was never opened (DbContext.Initialize?). Fast fork/crash recovery is unavailable.",
                    "StateSnapshotService.UpdateCycleAsync");
                LogUtility.Log($"[Snapshot] SNAPSHOTS DISABLED: snapshot DB not open — see error log.", "StateSnapshotService");
                return Task.CompletedTask;
            }

            if (Globals.TreisUpdating)
            {
                // Should be impossible from the commit-path call site; never copy mid-mutation.
                LogUtility.Log($"[Snapshot] Skipped cycle at {height}: TreisUpdating was true.", "StateSnapshotService");
                return Task.CompletedTask;
            }
            var rebuildsBefore = VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.RebuildsStarted;
            if (WithdrawalStoreBeingRebuilt(height))
                return Task.CompletedTask;

            // Never snapshot state that is flagged dirty/incomplete — a snapshot of corrupt
            // state would just make recovery restore the corruption. A MISSING record is clean:
            // any wallet with blocks and no/failed record is forced through restore/ResetTreis by
            // the startup integrity gate before live blocks flow, so a null record on a synced,
            // running node can only mean the state was built by full block validation from
            // genesis (fresh sync) — as trustworthy as a replay. Only an explicit
            // IsSynced=false (improper shutdown, incomplete state apply, failed rebuild) blocks.
            var treiStatus = StateTreiStatusService.GetStatus();
            if (treiStatus != null && !treiStatus.IsSynced)
            {
                LogUtility.Log($"[Snapshot] Skipped cycle at {height}: state trei flagged not synced ({treiStatus.LastFailureReason ?? "unknown"}).", "StateSnapshotService");
                return Task.CompletedTask;
            }

            _isSnapshotting = true;
            try
            {
                // A slot copied in the background since an earlier cycle is finished first: that is this cycle's work.
                var manifests = rotation?.Slots ?? GetSlots();
                if (rebuildInBackground && FinishRebuild(height, blockHash, manifests))
                    return Task.CompletedTask;

                // Wave 5: anchor slots (ids > SlotCount) have their own cadence — the fine
                // 10-block rotation only cycles slots 1..SlotCount.
                var slots = manifests.Where(x => x.SlotId <= SnapshotManifest.SlotCount).ToList();

                // Prefer rebuilding a broken/stale slot; otherwise roll the oldest forward.
                var kept = rotation == null ? KeptForTheLastFinalBlock(height, manifests) : rotation.Kept;
                var slot = slots.FirstOrDefault(x => !IsUsable(x))
                        ?? slots.Where(x => kept.HasValue && x.SlotId != kept).OrderBy(x => x.Height).FirstOrDefault();
                if (slot == null) return Task.CompletedTask;

                // A slot whose anchor block is gone or replaced (a fast rollback across its height) holds a dead branch's
                // state: a diff from its height would keep that state and re-anchor it to the canonical block. Rebuild it.
                var fullCopy = NeedsFullCopy(slot);
                if (fullCopy && rebuildInBackground)
                {
                    StartRebuild(slot, height);
                    if (!kept.HasValue) return Task.CompletedTask;
                    // Meanwhile the oldest slot that can be rolled forward is, while a newer one stays below it: a fork
                    // into the last cycle's blocks still finds a slot at or below its target.
                    var rebuilding = slot.SlotId;
                    var rollable = slots.Where(x => x.SlotId != rebuilding && !NeedsFullCopy(x)).OrderBy(x => x.Height).ToList();
                    if (rollable.Count < 2) return Task.CompletedTask;
                    slot = rollable.First(x => x.SlotId != kept);
                    fullCopy = false;
                }
                else if (rebuildInBackground && _rebuild == null)
                {
                    // An anchor slot whose own cycle found a rebuild running is retaken from here, so it is not left empty.
                    var anchor = manifests.FirstOrDefault(x => x.SlotId > SnapshotManifest.SlotCount && x.SlotId != kept && NeedsFullCopy(x));
                    if (anchor != null) StartRebuild(anchor, height);
                }
                var previousHeight = slot.Height;
                Roll(new SlotRoll
                {
                    Slot = slot, Manifests = manifests, Height = height, BlockHash = blockHash, SinceHeight = previousHeight, FullCopy = fullCopy,
                    WithdrawalRebuildsBefore = rebuildsBefore, Prune = true, Digests = SlotDigests.Of(slot),
                    Done = ms => $"[Snapshot] Slot {slot.SlotId} {(fullCopy ? "full-copied" : $"rolled forward from {previousHeight}")} to height {height} in {ms} ms.",
                }, rebuildInBackground);
            }
            catch (Exception ex)
            {
                // Snapshotting must never break block processing. The slot stays Updating and
                // will be rebuilt via full copy on the next cycle.
                ErrorLogUtility.LogError($"[Snapshot] Update cycle at height {height} failed: {ex}", "StateSnapshotService.UpdateCycleAsync");
            }
            finally
            {
                _isSnapshotting = false;
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// The slot no cycle takes anew, 0 when none is needed, or null when the choice could not be read. A node may have to go back to any block from the last final one on (Finality.RollbackRefusal),
        /// however late it learns so and whatever became final meanwhile, and only a slot at or below that block takes it to each of
        /// them (SnapshotRestoreUtility). The others go on in turn. It is the 1000-block slot until its next turn; then, or when that one is above the last
        /// final block, the newest one at or below it; and while there is none, the oldest, which that block reaches first.
        /// </summary>
        private static int? KeptForTheLastFinalBlock(long height, List<SnapshotManifest> manifests)
        {
            if (height + 1 < Globals.FinalityEnforceHeight) return 0;
            try
            {
                if (Finality.FinalThrough() is not long final) return null;
                if (final < 0) return 0;
                var slots = manifests.Where(x => IsUsable(x) && AnchorMatches(x)).OrderBy(x => x.Height).ToList();
                var below = slots.FindAll(x => x.Height <= final);
                var kept = below.Find(x => x.SlotId == SnapshotManifest.AnchorSlot1000 && height - x.Height < SnapshotManifest.AnchorCadence1000);
                return (kept ?? below.LastOrDefault() ?? slots.FirstOrDefault())?.SlotId ?? 0;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[Snapshot] Which slot to keep at height {height} could not be read: {ex.Message}", "StateSnapshotService.KeptForTheLastFinalBlock");
                return null;
            }
        }

        /// <summary>
        /// The anchor slot to take at a height, or 0: every hundredth block, the 1000-block slot when it is that old and the 100-block slot otherwise.
        /// <list type="bullet">
        /// <item>From the finality enforce height also while the node catches up, each once in 1000 blocks: it has no other slots then, and
        /// the last final block moves away from those it had.</item>
        /// <item>The kept slot (<see cref="KeptForTheLastFinalBlock"/>) is not taken. When that is the 1000-block slot and its turn has come, the 100-block
        /// slot stays for up to 1000 blocks as well, so that the last final block reaches it and the older one is free. Otherwise
        /// it could be ahead of that block at every turn, and the kept one would fall further and further behind.</item>
        /// </list>
        /// </summary>
        public static int AnchorDue(long height) => AnchorDue(height, out _) ?? 0;

        private static int? AnchorDue(long height, out Rotation? rotation)
        {
            rotation = null;
            if (height % SnapshotManifest.AnchorCadence100 != 0) return 0;
            var turn = height % SnapshotManifest.AnchorCadence1000 == 0;
            if (height < Globals.FinalityEnforceHeight) return !Globals.IsChainSynced ? 0 : turn ? SnapshotManifest.AnchorSlot1000 : SnapshotManifest.AnchorSlot100;

            List<SnapshotManifest> slots;
            try { slots = GetSlots(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[Snapshot] Cannot read slots at {height}: {ex.Message}", "StateSnapshotService.AnchorDue");
                return null;
            }
            if (slots.Count == 0) return null;
            // Null for one to be taken whole.
            long? Age(int slotId) => slots.Find(x => x.SlotId == slotId && IsUsable(x)) is { } slot ? height - slot.Height : null;
            var kept = KeptForTheLastFinalBlock(height, slots);
            rotation = new Rotation(slots, kept);
            if (!kept.HasValue)
            {
                if (turn && Age(SnapshotManifest.AnchorSlot1000) == null) return SnapshotManifest.AnchorSlot1000;
                if (Age(SnapshotManifest.AnchorSlot100) == null) return SnapshotManifest.AnchorSlot100;
                return 0; // a fine cycle may still fill an empty slot from this same decision
            }
            var deep = turn || Age(SnapshotManifest.AnchorSlot1000) >= SnapshotManifest.AnchorCadence1000;
            if (deep && kept != SnapshotManifest.AnchorSlot1000) return SnapshotManifest.AnchorSlot1000;
            var stays = (deep || !Globals.IsChainSynced) && Age(SnapshotManifest.AnchorSlot100) < SnapshotManifest.AnchorCadence1000;
            return stays || kept == SnapshotManifest.AnchorSlot100 ? 0 : SnapshotManifest.AnchorSlot100;
        }

        /// <summary>
        /// Wave 5 deep anchors: refreshes a DEDICATED anchor slot (H-100 / H-1000 cadence) so a
        /// fork deeper than the rotating slots still restores in minutes. Same crash-safety and
        /// dirty-state guards as the fine cycle; after the first full copy each refresh is a
        /// cheap diff (LastModifiedHeight-tracked collections diff across any gap).
        /// </summary>
        public static Task UpdateAnchorCycleAsync(long height, string? blockHash, int anchorSlotId, bool rebuildInBackground = false) =>
            UpdateAnchorCycleAsync(height, blockHash, anchorSlotId, rebuildInBackground, null);

        private static Task UpdateAnchorCycleAsync(long height, string? blockHash, int anchorSlotId, bool rebuildInBackground, Rotation? rotation, bool deferred = false)
        {
            if (_isSnapshotting) return Task.CompletedTask;
            if (RollUnderWay)
            {
                if (rebuildInBackground) Volatile.Write(ref _anchorPending, anchorSlotId); // taken by the first cycle after the roll
                return Task.CompletedTask;
            }
            if (height < MinSnapshotHeight) return Task.CompletedTask;
            if (DbContext.DB_Snapshot == null) return Task.CompletedTask;
            if (Globals.TreisUpdating) return Task.CompletedTask;
            var rebuildsBefore = VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.RebuildsStarted;
            if (WithdrawalStoreBeingRebuilt(height)) return Task.CompletedTask;

            var treiStatus = StateTreiStatusService.GetStatus();
            if (treiStatus != null && !treiStatus.IsSynced)
                return Task.CompletedTask;

            _isSnapshotting = true;
            try
            {
                var col = SnapshotManifest.GetManifest();
                if (col == null) return Task.CompletedTask;
                var manifests = rotation?.Slots ?? GetSlots();
                // A scheduled turn also satisfies a pending request for the same anchor.
                Interlocked.CompareExchange(ref _anchorPending, 0, anchorSlotId);
                var finishing = _rebuild?.SlotId;
                if (rebuildInBackground && FinishRebuild(height, blockHash, manifests))
                {
                    if (finishing != anchorSlotId) Volatile.Write(ref _anchorPending, anchorSlotId);
                    return Task.CompletedTask;
                }

                var slot = manifests.FirstOrDefault(x => x.SlotId == anchorSlotId);
                // A deferred turn was chosen in an earlier block. Recheck before replacing a usable copy.
                if (deferred && slot != null && IsUsable(slot))
                {
                    var kept = rotation == null ? KeptForTheLastFinalBlock(height, manifests) : rotation.Kept;
                    if (!kept.HasValue)
                    {
                        Volatile.Write(ref _anchorPending, anchorSlotId);
                        // A deferred turn must leave room for a fresh copy while the mark stays unreadable.
                        var empty = manifests.FirstOrDefault(x => x.SlotId <= SnapshotManifest.SlotCount && !IsUsable(x));
                        if (empty != null) StartRebuild(empty, height);
                        return Task.CompletedTask;
                    }
                    if (kept == anchorSlotId) return Task.CompletedTask;
                }
                if (slot == null)
                {
                    slot = new SnapshotManifest { SlotId = anchorSlotId, Height = 0, Status = SnapshotSlotStatus.Empty, UpdatedUtc = DateTime.UtcNow };
                    col.Upsert(slot);
                }

                // A slot whose anchor block is gone or replaced (a fast rollback across its height) holds a dead branch's
                // state: a diff from its height would keep that state and re-anchor it to the canonical block. Rebuild it.
                var fullCopy = NeedsFullCopy(slot);
                if (fullCopy && rebuildInBackground)
                {
                    // A node that catches up has no fine cycle to retake it later: its turn waits for the copy under way.
                    if (_rebuild != null && !Globals.IsChainSynced) Volatile.Write(ref _anchorPending, anchorSlotId);
                    StartRebuild(slot, height);
                    return Task.CompletedTask;
                }
                var previousHeight = slot.Height;
                Roll(new SlotRoll
                {
                    Slot = slot, Manifests = manifests, Height = height, BlockHash = blockHash, SinceHeight = previousHeight, FullCopy = fullCopy,
                    WithdrawalRebuildsBefore = rebuildsBefore, Digests = SlotDigests.Of(slot),
                    Done = ms => $"[Snapshot] ANCHOR slot {slot.SlotId} {(fullCopy ? "full-copied" : $"rolled forward from {previousHeight}")} to height {height} in {ms} ms.",
                }, rebuildInBackground);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[Snapshot] Anchor cycle (slot {anchorSlotId}) at height {height} failed: {ex}", "StateSnapshotService.UpdateAnchorCycleAsync");
            }
            finally
            {
                _isSnapshotting = false;
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// One-time full copy into a slot when no usable slot exists (first run after upgrade, or
        /// right after a successful ResetTreis so the genesis-replay work is never repeated).
        /// Gated on StateTreiStatus being synced. No-op when a usable slot already exists.
        /// Startup can be taking blocks already, so the block lock is held only to choose the slot and to hand its finish over: the slot
        /// is copied in pages in the background from the tip, then finished from reads opened at the tip of that moment, so the slot and
        /// its anchor describe the same block.
        /// </summary>
        public static async Task BootstrapAsync()
        {
            if (DbContext.DB_vBTC is { } vaults) KeepVaultRecordsSmall(vaults); // before the copy, as a write would join a held read
            var gate = BlockValidatorService.ValidateBlockSemaphore;
            Task<bool>? copy;
            await gate.WaitAsync();
            try
            {
                if (HasValidSlot()) return;
                var tip = Globals.LastBlock;
                if (tip.Height < MinSnapshotHeight || _isSnapshotting || RollUnderWay || DbContext.DB_Snapshot == null) return;
                if (Globals.TreisUpdating || StateTreiStatusService.GetStatus() is { IsSynced: false } || WithdrawalStoreBeingRebuilt(tip.Height)) return;
                if (_rebuild is { } left && left.Copy.IsCompleted && RebuildIsStale(left)) _rebuild = null; // of stores no longer open
                if (_rebuild == null) // otherwise the slot being retaken is the one finished here
                {
                    var slot = GetSlots().FirstOrDefault(x => x.SlotId <= SnapshotManifest.SlotCount && !IsUsable(x));
                    if (slot == null) return;
                    LogUtility.Log($"[Snapshot] Bootstrapping first snapshot slot at height {tip.Height}...", "StateSnapshotService");
                    StartRebuild(slot, tip.Height);
                }
                copy = _rebuild?.Copy;
            }
            finally { gate.Release(); }
            if (copy == null || !await copy) return;

            await gate.WaitAsync();
            try { await FinishCaughtUp(Globals.LastBlock.Height, Globals.LastBlock.Hash, anyRebuild: true); }
            finally { gate.Release(); }
            if (RollCopy is { } roll) await roll;
        }

        // ── Rebuilds off the block path ──────────────────────────────────────────────────────

        /// <summary>A slot is retaken whole when it is not usable, has no anchor, or its anchor block was replaced.</summary>
        private static bool NeedsFullCopy(SnapshotManifest slot) =>
            !IsUsable(slot) || slot.Height <= 0 || string.IsNullOrEmpty(slot.BlockHash) || !AnchorMatches(slot);

        /// <summary>
        /// A slot being retaken off the block path. Its stamped collections are copied by a background task while blocks go
        /// on; every row written after <see cref="BaseHeight"/> carries a later stamp (or deletion or status record), so a
        /// cycle that copies those over the result and the small collections whole holds the state at its own block.
        /// </summary>
        private sealed class SlotRebuild
        {
            public int SlotId;
            public long BaseHeight;
            public int Generation;
            public LiteDatabase Store = null!;
            public long WithdrawalRebuildsBefore;
            public Task<bool> Copy = Task.FromResult(false);
            /// <summary>Caught up in pages by a roll (<see cref="CatchUp"/>): finished at the next block, not the next cycle.</summary>
            public bool CaughtUp;
            /// <summary>What the slot's tables hold so far; null when not known (a slot marked before the digests).</summary>
            public SlotDigests? Digests;
        }

        private static volatile SlotRebuild? _rebuild;
        /// <summary>An anchor slot whose cycle finished another slot instead, taken by the next cycle (0: none).</summary>
        private static int _anchorPending;
        /// <summary>Moved by every replacement of the state outside a block's apply (InvalidateAbove): a copy that overlapped one is discarded.</summary>
        private static int _stateGeneration;

        /// <summary>The most rows, and about the most bytes, a copy in pages (<see cref="Page"/>) reads and writes at a time, each in its own short transaction.</summary>
        private const int RebuildPageRows = 500;
        private const int RebuildPageBytes = 4 * 1024 * 1024;

        /// <summary>The background copy of the slot being retaken, if any (tests wait on it).</summary>
        internal static Task<bool>? RebuildCopy => _rebuild?.Copy;

        private static bool RebuildIsStale(SlotRebuild rebuild) =>
            rebuild.Generation != Volatile.Read(ref _stateGeneration) || !ReferenceEquals(rebuild.Store, DbContext.DB_Snapshot);

        /// <summary>Starts retaking <paramref name="slot"/> in the background from the state at <paramref name="height"/>, unless a slot is being retaken already.</summary>
        private static void StartRebuild(SnapshotManifest slot, long height)
        {
            if (_rebuild != null || DbContext.DB_Snapshot == null) return;
            MarkSlot(slot, SnapshotSlotStatus.Updating, slot.Height, slot.BlockHash);
            var rebuild = new SlotRebuild
            {
                SlotId = slot.SlotId,
                Digests = new SlotDigests(slot.SlotId),
                BaseHeight = height,
                Generation = Volatile.Read(ref _stateGeneration),
                Store = DbContext.DB_Snapshot,
                WithdrawalRebuildsBefore = VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.RebuildsStarted,
            };
            rebuild.Copy = OffTheBlock(() => CopyStampedCollections(rebuild));
            _rebuild = rebuild;
            LogUtility.Log($"[Snapshot] Slot {slot.SlotId} is being retaken in the background from height {height}.", "StateSnapshotService");
        }

        /// <summary>Test seam: runs on the background task once it has copied the slot it is given.</summary>
        internal static Action<int>? BackgroundCopyDoneForTests;

        /// <summary>
        /// Before the stores close: a background copy is told to stop (it is dropped, and its slot retaken after the next
        /// start) and waited for, so none of its reads is left open on a closed store.
        /// </summary>
        public static void StopRebuild()
        {
            StopRoll();
            var rebuild = _rebuild;
            if (rebuild == null) return;
            Interlocked.Increment(ref _stateGeneration);
            try
            {
                if (!rebuild.Copy.Wait(TimeSpan.FromSeconds(30)))
                    ErrorLogUtility.LogError($"[Snapshot] Background copy of slot {rebuild.SlotId} did not stop within 30 s.", "StateSnapshotService.StopRebuild");
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"[Snapshot] Background copy of slot {rebuild.SlotId} ended with {ex.Message}.", "StateSnapshotService.StopRebuild"); }
        }

        /// <summary>Tests: forgets a rebuild left by an earlier test's stores.</summary>
        internal static void ForgetRebuildForTests()
        {
            StopRoll();
            _roll = null;
            _rebuild = null;
            _anchorPending = 0;
        }

        private static bool CopyStampedCollections(SlotRebuild rebuild)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _digestsHere = rebuild.Digests;
            try
            {
                foreach (var spec in Specs.Where(x => x.DiffTracked))
                {
                    if (!CopyInPages(spec, rebuild))
                        return false;
                }
                _digestsHere = null;
                try { rebuild.Store.Checkpoint(); } catch { }
                BackgroundCopyDoneForTests?.Invoke(rebuild.SlotId);
                LogUtility.Log($"[Snapshot] Slot {rebuild.SlotId} copied in the background in {sw.ElapsedMilliseconds} ms; the next cycle finishes it.", "StateSnapshotService");
                FinishAtOnceWhileCatchingUp(rebuild);
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[Snapshot] Background copy of slot {rebuild.SlotId} failed: {ex}", "StateSnapshotService.CopyStampedCollections");
                return false;
            }
            finally { _digestsHere = null; }
        }

        /// <summary>A whole collection into the rebuilt slot, a page at a time in the order of its ids, so no transaction holds a lock for long.</summary>
        private static bool CopyInPages(SnapColl spec, SlotRebuild rebuild)
        {
            var sourceDb = spec.SourceDb();
            if (sourceDb == null) return true; // as FullCopy: a store that is not open has nothing to copy
            var source = sourceDb.GetCollection(spec.SourceColl);
            bool Stopped() => RebuildIsStale(rebuild);
            var dest = rebuild.Store.GetCollection(SlotCollName(rebuild.SlotId, spec.Tag));
            if (!EmptyInPages(dest, Stopped)) return false;
            DigestsOf(rebuild.SlotId)?.Empty(spec.Tag);
            if (spec.Tag == ReserveRowsTag)
            {
                if (!EmptyInPages(rebuild.Store.GetCollection(SlotCollName(rebuild.SlotId, ReserveStatusTag)), Stopped)) return false;
                DigestsOf(rebuild.SlotId)?.Empty(ReserveStatusTag);
            }
            EnsureDeletionIndex(spec, dest);
            return FillInPages(source, dest, Stopped, DigestsOf(rebuild.SlotId), spec.Tag);
        }

        private static bool FillInPages(ILiteCollection<BsonDocument> source, ILiteCollection<BsonDocument> dest, Func<bool> stopped,
            SlotDigests? digests = null, string? tag = null)
        {
            BsonValue? after = null;
            while (true)
            {
                if (stopped()) return false;
                var page = Page(after == null ? source.Query() : source.Query().Where(DbQuery.GT("_id", after)));
                if (page.Count == 0) return true;
                dest.Insert(page);
                if (digests != null) foreach (var row in page) digests.Add(tag!, row);
                after = page[^1]["_id"];
            }
        }

        /// <summary>Empties a collection a page at a time, so no transaction holds all of its rows. False when it was stopped before the end.</summary>
        private static bool EmptyInPages(ILiteCollection<BsonDocument> col, Func<bool> stopped)
        {
            while (true)
            {
                if (stopped()) return false;
                var ids = Page(col.Query()).Select(x => x["_id"]).ToArray();
                if (ids.Length == 0) return true;
                col.DeleteMany(DbQuery.In("_id", ids));
            }
        }

        /// <summary>
        /// Empties the wallet's vault records, or a slot's copy of them, one at a time, as one can be long. The first id alone is read, so
        /// a record damaged on disk goes with the others, and never the next ones: a damaged pointer in the id index can lead back, and a
        /// read through all of them would then not end. From the first the store cannot delete, what is left goes as in any other collection,
        /// and again as long as rows go: with a damaged key in the index the store finds some only once others are gone.
        /// </summary>
        internal static void EmptyVaultRecords(ILiteCollection<BsonDocument> col)
        {
            try { while (col.Query().Select("{ _id }").Limit(1).ToList() is { Count: > 0 } first && col.Delete(first[0]["_id"])) { } }
            catch { } // the next line says so if the store cannot go on
            while (col.DeleteAll() > 0) { }
        }

        /// <summary>The next rows in the order of their ids, up to a page's rows or bytes (at least one row); the read ends with it.</summary>
        private static List<BsonDocument> Page(ILiteQueryable<BsonDocument> query)
        {
            var page = new List<BsonDocument>();
            long bytes = 0;
            foreach (var doc in query.OrderBy("_id").Limit(RebuildPageRows).ToEnumerable())
            {
                page.Add(doc);
                bytes += BsonSerializer.Serialize(doc).Length;
                if (bytes >= RebuildPageBytes) break;
            }
            return page;
        }

        /// <summary>
        /// When the background copy has ended: brings its slot to <paramref name="height"/> (the rows changed since the copy
        /// began, the small collections whole) and marks it valid. A copy that failed or overlapped a replacement of the state
        /// is dropped, and the slot is retaken again. True when a slot was finished.
        /// </summary>
        private static bool FinishRebuild(long height, string? blockHash, List<SnapshotManifest> manifests, SlotRebuild? copiedNow = null)
        {
            var rebuild = _rebuild;
            if (rebuild == null || (copiedNow == null ? !rebuild.Copy.IsCompleted : !ReferenceEquals(rebuild, copiedNow))) return false;
            _rebuild = null;

            var slot = manifests.FirstOrDefault(x => x.SlotId == rebuild.SlotId);
            var copied = copiedNow != null || (rebuild.Copy.Status == TaskStatus.RanToCompletion && rebuild.Copy.Result);
            if (!copied || RebuildIsStale(rebuild) || slot == null || slot.Status != SnapshotSlotStatus.Updating || height < rebuild.BaseHeight)
            {
                LogUtility.Log($"[Snapshot] Background copy of slot {rebuild.SlotId} from height {rebuild.BaseHeight} was dropped; the slot is retaken again.", "StateSnapshotService");
                return false;
            }

            if (!Roll(new SlotRoll
            {
                Slot = slot, Manifests = manifests, Height = height, BlockHash = blockHash, SinceHeight = rebuild.BaseHeight,
                WithdrawalRebuildsBefore = rebuild.WithdrawalRebuildsBefore, Prune = true, Digests = rebuild.Digests,
                Done = ms => $"[Snapshot] Slot {slot.SlotId} retaken from height {rebuild.BaseHeight} and finished at {height} in {ms} ms.",
            }, offTheBlock: true))
                _rebuild = rebuild; // its copy is kept: a later cycle finishes it
            return true;
        }

        // ── Rolling a slot forward off the block path ─────────────────────────────────────────

        /// <summary>
        /// A slot brought to the state at <see cref="Height"/>: the rows changed since <see cref="SinceHeight"/> (every row for a whole
        /// copy) and the small collections whole, then marked. From the block path this runs on a thread of its own (<see cref="HandOver"/>).
        /// </summary>
        private sealed class SlotRoll
        {
            public SnapshotManifest Slot = null!;
            public List<SnapshotManifest> Manifests = null!;
            public long Height;
            public string? BlockHash;
            public long SinceHeight;
            public bool FullCopy;
            public long WithdrawalRebuildsBefore;
            /// <summary>Drops the deletion records no slot needs any more, once the slot is marked.</summary>
            public bool Prune;
            public Func<long, string> Done = _ => "";

            // Off the block path only.
            public LiteDatabase? Store;
            public int Generation;
            public volatile bool StopAsked;
            /// <summary>The last deletion record and reserve status change when the reads were opened: later ones are of later blocks.</summary>
            public long DeletionsThrough = long.MaxValue, StatusChangesThrough = long.MaxValue;
            /// <summary>0 while the reads are being opened, 1 once the roll has them, 2 when it was given up before that.</summary>
            public int Handover;
            public Task Copy = Task.CompletedTask;
            /// <summary>Copying with no read held: each page of rows is read on its own (<see cref="ChangedRowsInPages"/>).</summary>
            public bool CatchingUp;
            /// <summary>Rows copied from the held reads (tests).</summary>
            public long HeldRows;
            /// <summary>What the slot's tables hold, kept as they are written; null when not known (a slot marked before the digests).</summary>
            public SlotDigests? Digests;

            public bool Stopped => Store != null && (StopAsked || Generation != Volatile.Read(ref _stateGeneration)
                || !ReferenceEquals(Store, DbContext.DB_Snapshot) || DbBackgroundWork.CloseRequested);
        }

        private static volatile SlotRoll? _roll;
        [ThreadStatic] private static SlotRoll? _rollHere;
        /// <summary>Held while a slot is marked valid after a roll, and while slots are invalidated: no roll marks state that was replaced meanwhile.</summary>
        private static readonly object Marking = new();

        /// <summary>How long a block waits at most for a roll to have its reads; past it the slot is left as it was until a later cycle. (Tests change it.)</summary>
        internal static int HandOverMs = 2_000;

        /// <summary>The copy of the slot being rolled forward off the block path, the last one if none is (tests wait on it).</summary>
        internal static Task? RollCopy => _roll?.Copy;

        private static bool RollUnderWay => _roll is { } roll && !roll.Copy.IsCompleted;

        /// <summary>Rows the last roll copied from its held reads (tests).</summary>
        internal static long LastRollHeldRowsForTests => _roll?.HeldRows ?? 0;

        private static void CopiedFromHeldReads(int rows)
        {
            if (_rollHere is { Store: not null, CatchingUp: false } roll) roll.HeldRows += rows;
        }

        /// <summary>Whether the roll under way was told to stop (tests).</summary>
        internal static bool RollStopAskedForTests => _roll?.StopAsked == true;

        /// <summary>Test seam: runs on a roll's thread with "opening" and "opened", then each collection's tag once it is copied, then "marking"; or "catching up", then "caught up a pass" after each.</summary>
        internal static Action<string>? RollStepForTests;

        /// <summary>A copy on a thread of its own, not one of the pool's: a block waits for a roll to begin, so it must not queue behind other work.</summary>
        private static Task<bool> OffTheBlock(Func<bool> work) =>
            Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        /// <summary>False when a roll off the block path did not begin: the slot is as it was.</summary>
        private static bool Roll(SlotRoll roll, bool offTheBlock)
        {
            if (offTheBlock) return HandOver(roll);
            CopySlot(roll, null);
            return true;
        }

        /// <summary>
        /// Starts the roll on a thread of its own and waits only until that thread has begun a read of every store the slot is copied
        /// from, each collection touched, and noted the last deletion and status records: the copy then holds the state as it stood at
        /// this block, while later blocks go on. A copy from the snapshot store itself is made here, as its writes would join that read.
        /// </summary>
        private static bool HandOver(SlotRoll roll)
        {
            if (DbContext.DB_Snapshot is not { } store || Specs.Any(s => ReferenceEquals(s.SourceDb(), store)))
            {
                CopySlot(roll, null);
                return true;
            }
            roll.Store = store;
            roll.Generation = Volatile.Read(ref _stateGeneration);
            var opened = new ManualResetEventSlim(false);
            roll.Copy = OffTheBlock(() => RollOffTheBlock(roll, opened));
            _roll = roll;
            if (!opened.Wait(HandOverMs)) Interlocked.CompareExchange(ref roll.Handover, 2, 0);
            if (Volatile.Read(ref roll.Handover) == 1) return true;
            LogUtility.Log($"[Snapshot] Slot {roll.Slot.SlotId} was not rolled to height {roll.Height}: its copy did not have its reads of the state within {HandOverMs} ms.", "StateSnapshotService");
            return false;
        }

        private static bool RollOffTheBlock(SlotRoll roll, ManualResetEventSlim opened)
        {
            var held = new List<LiteDatabase>();
            var entered = DbBackgroundWork.TryEnter(); // the stores' close waits for it, and it stops when that begins
            _rollHere = roll;
            try
            {
                if (!entered) return false;
                RollStepForTests?.Invoke("opening");
                // Each collection is read as it stood when the read first touched it: all of them now, while the block waits.
                foreach (var spec in Specs)
                {
                    if (spec.SourceDb() is not { } db) continue;
                    if (!held.Contains(db))
                    {
                        if (!StoreRoom.BeginHeldRead(db)) return false;
                        held.Add(db);
                    }
                    db.GetCollection(spec.SourceColl).FindById(BsonValue.MinValue);
                }
                roll.DeletionsThrough = StateTombstone.GetTombstones()?.Query().OrderByDescending(x => x.Id).Select(x => x.Id).FirstOrDefault() ?? 0;
                roll.StatusChangesThrough = ReserveStatusChange.GetChanges()?.Query().OrderByDescending(x => x.Id).Select(x => x.Id).FirstOrDefault() ?? 0;
                if (Interlocked.CompareExchange(ref roll.Handover, 1, 0) != 0) return false;
                opened.Set();
                RollStepForTests?.Invoke("opened");
                var exact = roll.FullCopy || RowsToCopyAtMost(roll.SinceHeight, HeldReadRows);
                if (exact) CopySlot(roll, held);
                else
                {
                    foreach (var db in held) StoreRoom.EndHeldRead(db);
                    held.Clear();
                    CatchUp(roll);
                }
                if (DbContext.DB_vBTC is { } vaults) KeepVaultRecordsSmall(vaults); // with every read ended, as its writes would join one
                return exact;
            }
            catch (OperationCanceledException)
            {
                LogUtility.Log($"[Snapshot] Roll of slot {roll.Slot.SlotId} to height {roll.Height} stopped: the state was replaced or the stores close. The slot is retaken.", "StateSnapshotService");
                return false;
            }
            catch (Exception ex)
            {
                // The slot stays Updating and is retaken whole by a later cycle.
                ErrorLogUtility.LogError($"[Snapshot] Roll of slot {roll.Slot.SlotId} to height {roll.Height} failed: {ex}", "StateSnapshotService.RollOffTheBlock");
                return false;
            }
            finally
            {
                Interlocked.CompareExchange(ref roll.Handover, 2, 0);
                opened.Set();
                foreach (var db in held)
                {
                    try { StoreRoom.EndHeldRead(db); } catch { }
                }
                _rollHere = null;
                _digestsHere = null;
                if (entered) DbBackgroundWork.Leave();
            }
        }

        /// <summary>
        /// The most rows a roll copies while its reads are held: past it, the reads are ended and the slot is caught up in short pages
        /// instead (<see cref="CatchUp"/>). A held read keeps its stores' logs from moving, so it lasts only for so much. (Tests lower it.)
        /// </summary>
        internal static int HeldReadRows = 20_000;

        /// <summary>
        /// Whether a copy from held reads stays within <paramref name="limit"/> rows: the rows of the collections copied whole, then those
        /// of the stamped collections changed since <paramref name="sinceHeight"/>; counted no further than the limit. The collections
        /// copied whole have no stamps and are copied whole whatever their size, as the slot must hold them as they stood: past the limit
        /// on their own, the changed rows are still let in up to a tenth of it, or no copy would ever end.
        /// </summary>
        private static bool RowsToCopyAtMost(long sinceHeight, int limit)
        {
            var whole = 0;
            foreach (var spec in Specs.Where(x => !x.DiffTracked))
            {
                if (spec.SourceDb() is not { } db) continue;
                whole += db.GetCollection(spec.SourceColl).Query().Limit(limit - whole + 1).ToEnumerable().Count();
                if (whole > limit) break;
            }
            var left = Math.Max(limit - whole, limit / 10);
            foreach (var spec in Specs.Where(x => x.DiffTracked))
            {
                if (spec.SourceDb() is not { } db) continue;
                left -= db.GetCollection(spec.SourceColl).Query().Where(DbQuery.GT("LastModifiedHeight", sinceHeight)).Limit(left + 1).ToEnumerable().Count();
                if (left < 0) return false;
            }
            return true;
        }

        /// <summary>
        /// Too many rows changed since the slot's height for one held read. With no read held, the stamped collections' changed rows are
        /// copied into the slot a page at a time, each page read on its own, in passes: each pass from the block the one before began at,
        /// until the rows left fit in a held read. The slot is then finished from that block as a retaken one, at the next block
        /// (<see cref="FinishDueAtThisBlock"/>): every row written after a pass began carries a later stamp, so the finish copies it again
        /// from its own held reads. When a slot is being retaken already, this one is left as it was.
        /// </summary>
        private static void CatchUp(SlotRoll roll)
        {
            var slot = roll.Slot;
            StopIfAsked();
            RollStepForTests?.Invoke("catching up");
            if (_rebuild != null)
            {
                LogUtility.Log($"[Snapshot] Slot {slot.SlotId} was not rolled to height {roll.Height}: more than {HeldReadRows} rows changed, and another slot is being retaken.", "StateSnapshotService");
                return;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            MarkSlot(slot, SnapshotSlotStatus.Updating, slot.Height, slot.BlockHash);
            roll.CatchingUp = true;
            _digestsHere = roll.Digests;
            // The live state is copied, not the one the reads were opened at: so are all the deletion and status records there are. A
            // pass takes every record above the height it copies from, and the next pass takes again those of the blocks applied
            // meanwhile; the finish takes the ones above the height reached.
            roll.DeletionsThrough = roll.StatusChangesThrough = long.MaxValue;
            var since = roll.SinceHeight;
            var reached = roll.Height; // every row written after the reads were opened is stamped above it
            var passes = 0;
            do
            {
                foreach (var spec in Specs.Where(x => x.DiffTracked))
                {
                    StopIfAsked();
                    DiffCopy(spec, slot.SlotId, since);
                }
                passes++;
                RollStepForTests?.Invoke("caught up a pass");
                since = reached;
                // The block applied before this pass may still be writing: its rows are taken again.
                reached = Math.Max(since, (Globals.LastBlock?.Height ?? since) - 1);
            }
            while (!RowsToCopyAtMost(since, HeldReadRows));
            lock (Marking)
            {
                StopIfAsked();
                _rebuild = new SlotRebuild
                {
                    SlotId = slot.SlotId, BaseHeight = since, Generation = roll.Generation, Store = roll.Store!,
                    WithdrawalRebuildsBefore = roll.WithdrawalRebuildsBefore, Copy = Task.FromResult(true), CaughtUp = true, Digests = roll.Digests,
                };
            }
            LogUtility.Log($"[Snapshot] Slot {slot.SlotId}: more than {HeldReadRows} rows changed since {roll.SinceHeight}; caught up in {passes} pass(es) in pages in {sw.ElapsedMilliseconds} ms, finished from {since} at the next block.", "StateSnapshotService");
        }

        /// <summary>Between cycles: a block finishes a slot caught up in pages, from its own held reads, and does nothing else.</summary>
        private static Task FinishCaughtUp(long height, string? blockHash, bool anyRebuild = false, SlotRebuild? copiedNow = null)
        {
            if (!anyRebuild && copiedNow == null && !FinishDueAtThisBlock) return Task.CompletedTask;
            if (_isSnapshotting || RollUnderWay || DbContext.DB_Snapshot == null || Globals.TreisUpdating) return Task.CompletedTask;
            if (StateTreiStatusService.GetStatus() is { IsSynced: false } || WithdrawalStoreBeingRebuilt(height)) return Task.CompletedTask;
            _isSnapshotting = true;
            try { FinishRebuild(height, blockHash, GetSlots(), copiedNow); }
            catch (Exception ex) { ErrorLogUtility.LogError($"[Snapshot] Finishing a caught-up slot at height {height} failed: {ex}", "StateSnapshotService.FinishCaughtUp"); }
            finally { _isSnapshotting = false; }
            return Task.CompletedTask;
        }

        /// <summary>
        /// On a node that catches up, a slot copied in the background is finished as soon as its copy ends, if no block was taken
        /// meanwhile and none is being taken: it then holds the state at the block it was due at, as when that block copied it. The block
        /// lock is taken only if free, and held only for the hand-over of the finish. Otherwise the node's next block finishes it.
        /// </summary>
        private static void FinishAtOnceWhileCatchingUp(SlotRebuild rebuild)
        {
            if (Globals.IsChainSynced || RebuildIsStale(rebuild)) return;
            var gate = BlockValidatorService.ValidateBlockSemaphore;
            if (!gate.Wait(0)) return;
            try
            {
                if (Globals.LastBlock is { } tip && tip.Height == rebuild.BaseHeight)
                    FinishCaughtUp(tip.Height, tip.Hash, copiedNow: rebuild);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"[Snapshot] Slot {rebuild.SlotId} could not be finished at once: {ex.Message}", "StateSnapshotService.FinishAtOnceWhileCatchingUp"); }
            finally { gate.Release(); }
        }

        /// <summary>
        /// A slot caught up in pages, or on a node that catches up any slot copied in the background, waits for its exact copy: the next
        /// block applied hands it over, whatever its height (BlockValidatorService).
        /// </summary>
        internal static bool FinishDueAtThisBlock => _rebuild is { } rebuild && (rebuild.CaughtUp || !Globals.IsChainSynced)
            && rebuild.Copy.IsCompleted && !RollUnderWay && !_isSnapshotting;

        /// <summary>On a roll's thread: stops it once the state was replaced, or it was asked to stop. Its slot is left unusable.</summary>
        private static void StopIfAsked()
        {
            if (_rollHere is { Stopped: true }) throw new OperationCanceledException("The snapshot roll was stopped.");
        }

        private static void CopySlot(SlotRoll roll, List<LiteDatabase>? held)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var slot = roll.Slot;
            StopIfAsked();
            if (roll.FullCopy) roll.Digests = new SlotDigests(slot.SlotId); // every table is emptied first
            _digestsHere = roll.Digests;
            MarkSlot(slot, SnapshotSlotStatus.Updating, slot.Height, slot.BlockHash);

            for (var i = 0; i < Specs.Length; i++)
            {
                var spec = Specs[i];
                StopIfAsked();
                if (roll.FullCopy || !spec.DiffTracked)
                    FullCopy(spec, slot.SlotId);
                else
                    DiffCopy(spec, slot.SlotId, roll.SinceHeight);
                if (held == null) continue;
                // A store no later collection is copied from is let go: its checkpoints need not wait for the rest.
                foreach (var db in held.Where(db => !Specs.Skip(i + 1).Any(s => ReferenceEquals(s.SourceDb(), db))).ToList())
                {
                    held.Remove(db);
                    StoreRoom.EndHeldRead(db);
                }
                RollStepForTests?.Invoke(spec.Tag);
            }

            // Anchor the slot to the block it was taken at so restore can detect a snapshot
            // taken on a fork branch (see VerifySlotAnchor). Best-effort when the caller
            // didn't pass the hash — a null anchor just means restore skips the hash check.
            var anchorHash = roll.BlockHash;
            if (anchorHash == null)
            {
                try { anchorHash = BlockchainData.StoredBlockHashAt(roll.Height); } catch { }
            }
            var status = RebuildOverlapped(roll.Height, roll.WithdrawalRebuildsBefore) ? SnapshotSlotStatus.Invalid : SnapshotSlotStatus.Valid;
            // A slot marked before the digests is read whole once, its reads ended, from the rows it now holds.
            var digests = roll.Digests ?? ReadDigests(slot.SlotId);
            if (held != null) RollStepForTests?.Invoke("marking");
            lock (Marking)
            {
                StopIfAsked();
                MarkSlot(slot, status, roll.Height, anchorHash, digests);
            }
            _digestsHere = null;
            if (roll.Prune) PruneTombstones(roll.Manifests);
            LogUtility.Log(roll.Done(sw.ElapsedMilliseconds), "StateSnapshotService");
        }

        /// <summary>
        /// Before the stores close: a roll under way is told to stop (its slot is retaken later) and waited for, so none of its reads is
        /// left open. Before a rollback or a restore it is let finish (<paramref name="letFinish"/>): its slot then holds its block's
        /// state, which the recovery keeps or invalidates as any other slot.
        /// </summary>
        internal static void StopRoll(bool letFinish = false)
        {
            var roll = _roll;
            if (roll == null || roll.Copy.IsCompleted) return;
            if (!letFinish) roll.StopAsked = true;
            try
            {
                if (!roll.Copy.Wait(TimeSpan.FromSeconds(30)))
                    ErrorLogUtility.LogError($"[Snapshot] Roll of slot {roll.Slot.SlotId} did not stop within 30 s.", "StateSnapshotService.StopRoll");
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"[Snapshot] Roll of slot {roll.Slot.SlotId} ended with {ex.Message}.", "StateSnapshotService.StopRoll"); }
        }

        /// <summary>The deletion records a copy applies: on a roll's thread only those there were when its reads were opened.</summary>
        private sealed class DeletionRecords
        {
            private readonly ILiteCollection<StateTombstone> _all;
            private readonly long _through;
            public DeletionRecords(ILiteCollection<StateTombstone> all, long through) => (_all, _through) = (all, through);
            public IEnumerable<StateTombstone> Find(System.Linq.Expressions.Expression<Func<StateTombstone, bool>> predicate) =>
                _all.Find(predicate).Where(x =>
                {
                    StopIfAsked();
                    return x.Id <= _through;
                });
        }

        private static DeletionRecords? DeletionRecordsForThisCopy() =>
            StateTombstone.GetTombstones() is { } all ? new DeletionRecords(all, _rollHere?.DeletionsThrough ?? long.MaxValue) : null;

        // ── Copy primitives (raw BSON so schema changes never break the snapshot layer) ──────

        /// <summary>
        /// What each of a slot's tables holds, by tag: the sum of a hash of each row, the same in whatever order rows were written, and
        /// kept as rows are added, replaced and taken away. Marked with the slot; a restore uses the slot only if its tables give the same.
        /// </summary>
        internal sealed class SlotDigests
        {
            public readonly int SlotId;
            private readonly Dictionary<string, (ulong A, ulong B)> _sums = new(StringComparer.Ordinal);
            public SlotDigests(int slotId) => SlotId = slotId;

            public void Empty(string tag) => _sums[tag] = default;
            public void Add(string tag, IEnumerable<BsonDocument> rows) { foreach (var row in rows) Add(tag, row); }
            public void Add(string tag, BsonDocument row) => Move(tag, row, +1);
            public void Remove(string tag, IEnumerable<BsonDocument> rows) { foreach (var row in rows.ToList()) Move(tag, row, -1); }
            public void Replace(string tag, BsonDocument? old, BsonDocument row)
            {
                if (old != null) Move(tag, old, -1);
                Move(tag, row, +1);
            }

            private void Move(string tag, BsonDocument row, int sign)
            {
                var hash = System.Security.Cryptography.SHA256.HashData(BsonSerializer.Serialize(row));
                var (a, b) = (BitConverter.ToUInt64(hash, 0), BitConverter.ToUInt64(hash, 8));
                var (x, y) = _sums.GetValueOrDefault(tag);
                _sums[tag] = sign > 0 ? (unchecked(x + a), unchecked(y + b)) : (unchecked(x - a), unchecked(y - b));
            }

            public Dictionary<string, string> ToRecord() => SlotTags.ToDictionary(tag => tag, tag => _sums.GetValueOrDefault(tag) is var (a, b) ? $"{a:x16}{b:x16}" : "");

            /// <summary>The digests a usable slot was marked with, to go on from; null for one marked without them.</summary>
            public static SlotDigests? Of(SnapshotManifest slot)
            {
                if (!IsUsable(slot) || slot.RowDigests is not { } record || SlotTags.Any(tag => !record.ContainsKey(tag))) return null;
                var digests = new SlotDigests(slot.SlotId);
                foreach (var tag in SlotTags)
                {
                    var text = record[tag];
                    if (text.Length != 32) return null;
                    digests._sums[tag] = (Convert.ToUInt64(text[..16], 16), Convert.ToUInt64(text[16..], 16));
                }
                return digests;
            }
        }

        /// <summary>Every table a slot has: one a collection it copies, and the reserve rows' later statuses.</summary>
        private static readonly string[] SlotTags = Specs.Select(s => s.Tag).Append(ReserveStatusTag).ToArray();

        /// <summary>The digests of the slot being written on this thread, when it is this slot.</summary>
        [ThreadStatic] private static SlotDigests? _digestsHere;
        private static SlotDigests? DigestsOf(int slotId) => _digestsHere is { } digests && digests.SlotId == slotId ? digests : null;

        /// <summary>The digests of a slot's tables as they stand, read a page at a time.</summary>
        private static SlotDigests ReadDigests(int slotId)
        {
            var digests = new SlotDigests(slotId);
            foreach (var tag in SlotTags)
            {
                digests.Empty(tag);
                var table = DbContext.DB_Snapshot!.GetCollection(SlotCollName(slotId, tag));
                BsonValue? after = null;
                while (Page(after == null ? table.Query() : table.Query().Where(DbQuery.GT("_id", after))) is { Count: > 0 } page)
                {
                    digests.Add(tag, page);
                    after = page[^1]["_id"];
                }
            }
            return digests;
        }

        internal static bool SlotHoldsItsRowsForTests(SnapshotManifest slot) => SlotHoldsItsRows(slot);

        /// <summary>
        /// Whether each slot table that deletion records are applied through reaches every row through its key index as through its ids: a
        /// key index that lost an entry would let a later deletion miss its row in the table and in the digest alike.
        /// </summary>
        private static bool KeyIndexesWhole(int slotId)
        {
            foreach (var spec in Specs.Where(s => s.TombstoneTag != null && s.KeyField != null && s.KeyField != "_id"))
            {
                var name = SlotCollName(slotId, spec.Tag);
                var table = DbContext.DB_Snapshot!.GetCollection(name);
                var key = "$." + spec.KeyField;
                // Read in the order of the key index only where there is one: otherwise the read would sort the whole table.
                if (!DbContext.DB_Snapshot.GetCollection("$indexes").Find(DbQuery.EQ("collection", name)).Any(index => index["expression"].AsString == key)) continue;
                var byIds = table.Query().Select("{ _id }").ToEnumerable().LongCount();
                var byKey = table.Query().OrderBy(key).Select("{ _id }").ToEnumerable().LongCount();
                if (byIds != byKey) return false;
            }
            return true;
        }

        /// <summary>Whether a slot's tables hold the rows it was marked valid with. A slot marked without digests is taken as it is.</summary>
        private static bool SlotHoldsItsRows(SnapshotManifest slot)
        {
            if (slot.RowDigests is not { } marked) return true;
            try
            {
                var now = ReadDigests(slot.SlotId).ToRecord();
                return marked.Count == now.Count && marked.All(kv => now.TryGetValue(kv.Key, out var digest) && digest == kv.Value) && KeyIndexesWhole(slot.SlotId);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[Snapshot] Slot {slot.SlotId} could not be read whole: {ex.Message}", "StateSnapshotService.SlotHoldsItsRows");
                return false;
            }
        }

        /// <summary>The rows stamped above <paramref name="sinceHeight"/>, from pages of the whole collection in the order of their ids, each page read on its own.</summary>
        private static IEnumerable<BsonDocument> ChangedRowsInPages(ILiteCollection<BsonDocument> source, long sinceHeight)
        {
            BsonValue? after = null;
            while (true)
            {
                StopIfAsked();
                var page = Page(after == null ? source.Query() : source.Query().Where(DbQuery.GT("_id", after)));
                if (page.Count == 0) yield break;
                after = page[^1]["_id"];
                foreach (var doc in page)
                    if (doc["LastModifiedHeight"].CompareTo(new BsonValue(sinceHeight)) > 0) yield return doc;
            }
        }

        private static void KeepVaultRecordsSmall(LiteDatabase sourceDb)
        {
            if (_smallVaultRecords == sourceDb) return;
            _smallVaultRecords = null; // the next one looks again when there was anything to do
            try { if (VBTCContractV2.KeepAllBounded()) _smallVaultRecords = sourceDb; }
            catch (Exception ex) { ErrorLogUtility.LogError($"The wallet's vault records go into the snapshot as they are: {ex.Message}", "StateSnapshotService.FullCopy()"); }
        }

        private static void FullCopy(SnapColl spec, int slotId)
        {
            var sourceDb = spec.SourceDb();
            if (sourceDb == null || DbContext.DB_Snapshot == null) return;

            // An earlier build's records are whole texts. A slot can be taken before the start pass, or after a restore brought them back.
            // A roll does this once its reads are ended: a write on its thread would join its read of the store.
            if (spec.Tag == VaultRecordsTag && _rollHere == null)
                KeepVaultRecordsSmall(sourceDb);

            var source = sourceDb.GetCollection(spec.SourceColl);
            var dest = DbContext.DB_Snapshot.GetCollection(SlotCollName(slotId, spec.Tag));

            // A vault's record keeps the texts of its past withdrawals, so a batch by number alone could be of any size.
            if (spec.Tag == VaultRecordsTag)
            {
                EmptyVaultRecords(dest);
                DigestsOf(slotId)?.Empty(spec.Tag);
                FillInPages(source, dest, static () => _rollHere is { Stopped: true }, DigestsOf(slotId), spec.Tag);
                return;
            }

            dest.DeleteAll();
            var digests = DigestsOf(slotId);
            digests?.Empty(spec.Tag);
            EnsureDeletionIndex(spec, dest);
            // Batch inserts keep LiteDB's per-operation memory bounded on the big treis.
            var batch = new List<BsonDocument>(2000);
            foreach (var doc in source.FindAll())
            {
                batch.Add(doc);
                if (batch.Count >= 2000)
                {
                    StopIfAsked();
                    dest.Insert(batch);
                    CopiedFromHeldReads(batch.Count);
                    digests?.Add(spec.Tag, batch);
                    batch.Clear();
                }
            }
            if (batch.Count > 0)
                dest.Insert(batch);
            CopiedFromHeldReads(batch.Count);
            digests?.Add(spec.Tag, batch);

            // The rows just copied carry their statuses as they stand.
            if (spec.Tag == ReserveRowsTag)
            {
                DbContext.DB_Snapshot.GetCollection(SlotCollName(slotId, ReserveStatusTag)).DeleteAll();
                digests?.Empty(ReserveStatusTag);
            }
        }

        // Upgrade existing slots at store open, before any blocks run. A new or retaken table
        // gets the same index while it is empty, before the first batch of its whole copy.
        internal static void EnsureDeletionIndexes(LiteDatabase store)
        {
            for (int slot = 1; slot <= SnapshotManifest.AnchorSlot1000; slot++)
                foreach (var spec in Specs)
                {
                    if (spec.TombstoneTag == null) continue;
                    var table = SlotCollName(slot, spec.Tag);
                    try { EnsureDeletionIndex(spec, store.GetCollection(table)); }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"The snapshot store holds copies only. Could not index {table} at startup. Deletions in this slot may be slower. {ex.Message}",
                            "StateSnapshotService.EnsureDeletionIndexes()");
                    }
                }
        }

        private static void EnsureDeletionIndex(SnapColl spec, ILiteCollection<BsonDocument> dest)
        {
            // Accounts never record deletions, so indexing their keys only slows snapshot writes.
            if (spec.Tag == "astate") return;
            // Bridge exits already use the primary index.
            if (spec.TombstoneTag != null && spec.KeyField != null && spec.KeyField != "_id")
                dest.EnsureIndex(spec.KeyField, "$." + spec.KeyField);
        }

        private static void DiffCopy(SnapColl spec, int slotId, long sinceHeight)
        {
            var sourceDb = spec.SourceDb();
            if (sourceDb == null || DbContext.DB_Snapshot == null) return;

            var source = sourceDb.GetCollection(spec.SourceColl);
            var dest = DbContext.DB_Snapshot.GetCollection(SlotCollName(slotId, spec.Tag));
            var digests = DigestsOf(slotId);

            // Deletions first: a key deleted and re-created inside the window has a fresh record
            // in the diff below; applying tombstones after the upsert would wrongly remove it.
            var tombstones = DeletionRecordsForThisCopy();
            if (tombstones != null && spec.KeyField != null && spec.TombstoneTag != null)
            {
                foreach (var ts in tombstones.Find(x => x.SourceColl == spec.TombstoneTag && x.Height > sinceHeight))
                {
                    if (digests != null) digests.Remove(spec.Tag, dest.Find(DbQuery.EQ("$." + spec.KeyField, ts.Key)));
                    dest.DeleteMany(DbQuery.EQ("$." + spec.KeyField, ts.Key));
                }
            }

            foreach (var doc in _rollHere is { CatchingUp: true } ? ChangedRowsInPages(source, sinceHeight) : source.Find(DbQuery.GT("LastModifiedHeight", sinceHeight)))
            {
                StopIfAsked();
                if (digests != null) digests.Replace(spec.Tag, dest.FindById(doc["_id"]), doc);
                dest.Upsert(doc);
                CopiedFromHeldReads(1);
            }

            // Finality votes are pruned from below (Finality.PruneVotesBelow) with no tombstone: a vote the slot holds under
            // the lowest target the source still holds was pruned there, so it goes from the slot too. Otherwise each slot
            // kept every vote ever carried and a restore brought them back.
            if (spec.Tag == "fnvotes" && source.Query().OrderBy(nameof(FinalityVoteRow.TargetEpoch)).Limit(1).FirstOrDefault() is { } lowest)
            {
                var below = DbQuery.LT(nameof(FinalityVoteRow.TargetEpoch), lowest[nameof(FinalityVoteRow.TargetEpoch)]);
                if (digests != null) digests.Remove(spec.Tag, dest.Find(below));
                dest.DeleteMany(below);
            }

            if (spec.Tag == ReserveRowsTag)
                CopyReserveStatusChanges(slotId, sinceHeight);
        }

        /// <summary>The reserve rows' status changes since <paramref name="sinceHeight"/>, the latest of each row kept beside the slot's rows.</summary>
        private static void CopyReserveStatusChanges(int slotId, long sinceHeight)
        {
            if (DbContext.DB_Snapshot == null || ReserveStatusChange.GetChanges() == null) return;
            var through = _rollHere?.StatusChangesThrough ?? long.MaxValue; // later ones are of later blocks
            var changes = DbContext.DB_Snapshot.GetCollection(DbContext.RSRV_RESERVE_STATUS_CHANGES)
                .Find(DbQuery.GT("Height", sinceHeight)).Where(x => x["_id"].AsInt64 <= through).ToList()
                .OrderBy(x => x["Height"].AsInt64).ThenBy(x => x["_id"].AsInt64);
            var statuses = DbContext.DB_Snapshot.GetCollection(SlotCollName(slotId, ReserveStatusTag));
            var digests = DigestsOf(slotId);
            foreach (var change in changes)
            {
                var status = new BsonDocument { ["_id"] = change["RowId"], ["Status"] = change["Status"] };
                if (digests != null) digests.Replace(ReserveStatusTag, statuses.FindById(status["_id"]), status);
                statuses.Upsert(status);
            }
        }

        private static void MarkSlot(SnapshotManifest slot, SnapshotSlotStatus status, long height, string? blockHash, SlotDigests? digests = null)
        {
            var col = SnapshotManifest.GetManifest();
            if (col == null) return;
            slot.RowDigests = status == SnapshotSlotStatus.Valid ? digests?.ToRecord() : null;
            slot.Status = status;
            slot.Height = height;
            slot.BlockHash = blockHash;
            slot.UpdatedUtc = DateTime.UtcNow;
            slot.SchemaVersion = SnapshotManifest.CurrentSchemaVersion;
            col.Upsert(slot);
            // Durability ordering is the crash-safety mechanism: Updating must hit disk before
            // slot data changes, Valid only after they are all written.
            TryCheckpoint();
        }

        private static void PruneTombstones(List<SnapshotManifest> manifests)
        {
            try
            {
                var tombstones = StateTombstone.GetTombstones();
                if (tombstones == null) return;
                var usable = manifests.Where(IsUsable).ToList();
                if (usable.Count < SnapshotManifest.SlotCount) return; // every slot must consume a tombstone before it can go
                var minHeight = usable.Min(x => x.Height);
                var rebuild = _rebuild; // a slot being retaken still needs every record above the height its copy began at
                if (rebuild != null) minHeight = Math.Min(minHeight, rebuild.BaseHeight);
                tombstones.DeleteMany(x => x.Height <= minHeight);
                ReserveStatusChange.GetChanges()?.DeleteMany(x => x.Height <= minHeight);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[Snapshot] Tombstone prune failed: {ex.Message}", "StateSnapshotService.PruneTombstones");
            }
        }

        internal static void TryCheckpoint()
        {
            try { DbContext.DB_Snapshot?.Checkpoint(); } catch { }
        }

        // ── Restore-side access (used by SnapshotRestoreUtility) ─────────────────────────────

        /// <summary>Copies every snapshot collection of the given slot back into its live source
        /// collection. Caller is responsible for wiping live chain-derived state first and for
        /// all guard flags. Returns false if any source DB handle is unavailable.</summary>
        public static bool RestoreSlotToLive(int slotId)
        {
            if (DbContext.DB_Snapshot == null || !GenesisRules.MayReplay()) return false;
            if (GenesisRules.Selected)
            {
                var slot = SnapshotManifest.GetManifest()?.FindById(slotId);
                if (slot == null || !IsUsable(slot) || !VerifySlotAnchor(slot)) return false;
            }
            try
            {
                VerifiedXCore.Bitcoin.Attestation.FixedFigures.NoteAllWorkedOut(false);
                if (!CopySlotToLive(slotId)) return false;
                VerifiedXCore.Bitcoin.Attestation.FixedFigures.WorkOutAll(DbContext.DB_BtcAttest); // kept beside the rows, in no slot
                return true;
            }
            finally
            {
                VerifiedXCore.Bitcoin.Attestation.KeptFixedRows.Forget(); // the rows changed even if the copy did not end
                try { VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.RebuildKeyCoins(); }
                finally
                {
                    // The copied rows changed even if a local table could not be rebuilt.
                    try { VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.RebuildHeldByKey(); }
                    finally
                    {
                        try { VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.RebuildPaymentSizes(); }
                        finally
                        {
                            try { VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.NoteScriptsWritten(); }
                            finally { VBTCBridgeLockState.NoteChanged(); }
                        }
                    }
                }
            }
        }

        private static bool CopySlotToLive(int slotId)
        {
            foreach (var spec in Specs)
            {
                var sourceDb = spec.SourceDb();
                if (sourceDb == null)
                {
                    ErrorLogUtility.LogError($"[Snapshot] Restore aborted: live DB for '{spec.Tag}' unavailable.", "StateSnapshotService.RestoreSlotToLive");
                    return false;
                }

                var snap = DbContext.DB_Snapshot.GetCollection(SlotCollName(slotId, spec.Tag));
                var live = sourceDb.GetCollection(spec.SourceColl);
                if (spec.Tag == VaultRecordsTag)
                {
                    PutVaultRecordsBack(snap, live);
                    continue;
                }
                var statuses = spec.Tag == ReserveRowsTag ? ReserveStatusesOf(slotId) : null;

                var batch = new List<BsonDocument>(2000);
                foreach (var doc in snap.FindAll())
                {
                    if (statuses != null && doc["_id"].IsGuid && statuses.TryGetValue(doc["_id"].AsGuid, out var status))
                        doc["ReserveTransactionStatus"] = status;
                    batch.Add(doc);
                    if (batch.Count >= 2000)
                    {
                        live.Insert(batch);
                        batch.Clear();
                    }
                }
                if (batch.Count > 0)
                    live.Insert(batch);
            }
            return true;
        }

        /// <summary>
        /// The wallet's own records of vaults, one at a time: a slot an earlier build filled holds them whole. Each is brought to the form a
        /// record keeps, as at the start, and one under an id too long for any contract on the chain is not put back. The wallet's background
        /// work can write records after the wipe: one made meanwhile gives way, whether it has the number of one that is put back or is for the
        /// same vault.
        /// </summary>
        private static void PutVaultRecordsBack(ILiteCollection<BsonDocument> snap, ILiteCollection<BsonDocument> live)
        {
            _smallVaultRecords = null;
            var putBack = new HashSet<BsonValue>();
            foreach (var id in WalletRecordPage.AllIds(snap))
            {
                if (snap.FindById(id) is not { } record || !VBTCContractV2.CutStored(record)) continue;
                live.Upsert(record);
                putBack.Add(id);
            }
            VBTCContractV2.DropMadeBeside(putBack);
        }

        /// <summary>A slot's reserve rows' statuses changed since each was copied in, by row id.</summary>
        private static Dictionary<Guid, BsonValue> ReserveStatusesOf(int slotId)
        {
            var statuses = new Dictionary<Guid, BsonValue>();
            foreach (var doc in DbContext.DB_Snapshot!.GetCollection(SlotCollName(slotId, ReserveStatusTag)).FindAll())
            {
                if (doc["_id"].IsGuid)
                    statuses[doc["_id"].AsGuid] = doc["Status"];
            }
            return statuses;
        }
    }
}
