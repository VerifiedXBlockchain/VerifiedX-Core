using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// Fast fork/crash recovery: restores all chain-derived state from the newest snapshot slot
    /// at or below the rollback target, replays the few local blocks between the snapshot height
    /// and the target through StateData.UpdateTreis, and resyncs the local wallet for the replayed
    /// range only. Seconds instead of a full genesis replay. When no usable slot covers the target
    /// this returns false and callers log a recovery-exhausted warning — the full rebuild
    /// (ResetTreis) only runs when the operator passes the 'rebuildstate' startup argument.
    /// </summary>
    public static class SnapshotRestoreUtility
    {
        private static volatile bool _isRestoreRunning = false;

        /// <summary>Public accessor so block validation can hold off while a restore is in progress.</summary>
        public static bool IsRestoreRunning => _isRestoreRunning;
        internal static void SetRestoreRunningForTests(bool running) => _isRestoreRunning = running;

        private static volatile bool _stateDestroyed = false;

        /// <summary>
        /// Set when a restore failed after it had wiped the chain-derived state (and possibly deleted the blocks above its
        /// target): the state then matches no chain, so this node must not validate or produce blocks on it until a restore
        /// succeeds or the state is rebuilt ('rebuildstate'). Callers read a failed restore as "nothing changed"; without
        /// this the node went on accepting blocks on top of the wiped state.
        /// </summary>
        public static bool StateDestroyedByFailedRestore => _stateDestroyed;

        internal static void ClearStateDestroyed() => _stateDestroyed = false;

        /// <summary>Recorded as the state status's failure reason, so the stop outlives a restart.</summary>
        public const string StateDestroyedReason = "Snapshot restore failed after wiping the state";

        /// <summary>
        /// At startup: a state a restore wiped and did not finish (it failed, or the node stopped mid-restore) stays stopped;
        /// the flag above is in memory only, the status records it. A later restore that succeeds, or a rebuild, marks the
        /// state synced and clears it.
        /// </summary>
        public static void RecallStateDestroyed()
        {
            var status = StateTreiStatusService.GetStatus();
            // A rebuild that never ended (the node stopped mid-replay) left partial state in the same way.
            // A store that lost its writer may likewise be missing part of an already stored block.
            if (status != null && !status.IsSynced && (status.RestoreDestroyed == true || status.RebuildInProgress == true || status.WriterFailed == true))
                _stateDestroyed = true;
        }

        /// <summary>
        /// The snapshot a restore to this height would start from, or null when there is none it may use: the restore is then not
        /// tried. Also asked at the start, before the disk space a restore needs is asked for.
        /// </summary>
        internal static SnapshotManifest? SlotFor(long targetHeight)
        {
            // Verified picker: a slot must not only sit at/below the rollback target, its recorded
            // block hash must match the local block store at that height. This rejects snapshots
            // taken on a fork branch that ran deeper than the detector's rollback target.
            var slot = StateSnapshotService.PickVerifiedSlotForRestore(targetHeight);
            if (slot != null && Refusal(slot.Height, targetHeight) is { } refusal)
            {
                ErrorLogUtility.LogError($"[SnapshotRestore] Refused: {refusal}.", "SnapshotRestoreUtility.TryRestoreAsync");
                return null;
            }
            if (slot == null)
            {
                LogUtility.Log($"[SnapshotRestore] No usable, anchor-verified snapshot slot at or below height {targetHeight} — caller should fall back to ResetTreis.", "SnapshotRestoreUtility");
                return null;
            }
            return slot;
        }

        /// <summary>
        /// Holds what this validator signed for in the blocks above <paramref name="targetHeight"/> (SignedRequestCarry), on disk. Null when
        /// that is done, or why not: the blocks must not be deleted then.
        /// </summary>
        internal static string? NotHeldAbove(long targetHeight)
        {
            try { VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.HoldAbove(targetHeight); return null; }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[SnapshotRestore] The signed-for withdrawal requests in the blocks above {targetHeight} could not be held ({ex.Message}); the blocks stay.", "SnapshotRestoreUtility");
                return ex.Message;
            }
        }

        /// <summary>
        /// How far below the last final block a restore may start. A slot is kept nearer than that, so one further off is what an older release or a fault left, and
        /// applying everything since is a rebuild, which only an operator starts. The blocks above the last final one do not count: they are as many as finality
        /// stood still for, and going back late is better than not at all.
        /// </summary>
        internal const long MostBelowFinal = 10 * SnapshotManifest.AnchorCadence1000;

        /// <summary>
        /// Why a restore to <paramref name="targetHeight"/> from a slot of <paramref name="slotHeight"/> does not start, or null; asked before anything
        /// is wiped. Only the blocks above the target are removed, so that is what the last final block is held against
        /// (Finality.RollbackRefusal), whatever path asked for the restore. Those from the slot up to the target are this node's own, applied again:
        /// the slot may lie below the last final block, when it is near and every block in between is held.
        /// </summary>
        private static string? Refusal(long slotHeight, long targetHeight)
        {
            if (VerifiedXCore.Services.Finality.RollbackRefusal(targetHeight) is { } belowFinal) return belowFinal;
            if (VerifiedXCore.Services.Finality.RollbackRefusal(slotHeight) == null) return null;
            if (VerifiedXCore.Services.Finality.FinalThrough() is not long final || final - slotHeight > MostBelowFinal)
                return $"the nearest snapshot is of block {slotHeight}, too far below the last final block";
            var held = Block.GetBlocks().Query().Where(DbQuery.Between(nameof(Block.Height), slotHeight + 1, targetHeight)).Select(x => x.Height).ToEnumerable().Count();
            return held == targetHeight - slotHeight ? null : $"the block store holds {held} of the {targetHeight - slotHeight} blocks from {slotHeight + 1} to {targetHeight}";
        }

        /// <summary>
        /// The stored blocks above a height up to another, in order: ten a query, as a query keeps every page it read until it ends. It ends where ten in a row
        /// are missing, as past the tip for a target an operator mistyped.
        /// </summary>
        private static IEnumerable<Block> BlocksAbove(long height, long upTo)
        {
            for (var from = height + 1; from <= upTo; from += 10)
            {
                var ten = Block.GetBlocks().Find(DbQuery.Between(nameof(Block.Height), from, Math.Min(from + 9, upTo))).OrderBy(x => x.Height).ToList();
                if (ten.Count == 0) yield break;
                foreach (var block in ten) yield return block;
            }
        }

        /// <summary>
        /// Attempts a snapshot restore so that state matches the chain at <paramref name="targetHeight"/>.
        /// Blocks above the target are deleted (fork case — callers re-download the correct tip via
        /// BlockDownloadService.GetAllBlocks). For crash recovery pass the current tip height.
        /// Returns false when no usable slot covers the target or the restore/replay fails —
        /// callers should then fall back to BlockRollbackUtility.ResetTreis().
        /// </summary>
        /// <param name="targetHeight">Chain height state should be restored to (inclusive).</param>
        /// <param name="manageFlags">If true, sets/restores Globals.IsResyncing + StopAllTimers.
        /// Pass false when the caller manages those flags itself.</param>
        /// <param name="askedByOperator">The operator asked for it: a record of the state that cannot be read is replaced with the state.</param>
        public static async Task<bool> TryRestoreAsync(long targetHeight, bool manageFlags = true, bool askedByOperator = false)
        {
            using var stateWork = VerifiedXCore.Services.NodeShutdown.BeginStateWork(); // an exit waits for it, and none begins on the way out
            if (stateWork == null) return false;
            if (_isRestoreRunning)
            {
                Console.WriteLine("[SnapshotRestore] BLOCKED: restore already running. Ignoring duplicate request.");
                return false;
            }
            if (BlockRollbackUtility.IsResetTreisRunning)
            {
                Console.WriteLine("[SnapshotRestore] BLOCKED: ResetTreis is running.");
                return false;
            }

            if (!askedByOperator && StateTreiStatusService.CannotBeRead())
            {
                // The state may be good, or its record hold a mark that leaves the choice to the operator.
                Console.WriteLine("[SnapshotRestore] REFUSED: this node's record of its state cannot be read. Nothing was changed; 'revertblock=<height>' restores and 'rebuildstate' rebuilds the state without it.");
                ErrorLogUtility.LogError($"[SnapshotRestore] The record of the state cannot be read; the restore to {targetHeight} is not started.", "SnapshotRestoreUtility.TryRestoreAsync");
                return false;
            }

            using var room = StoreRoom.ForABlock(); // from the choice of the slot on: a full store is waited for, whatever is read, wiped or replayed
            if (SlotFor(targetHeight) is not { } slot) return false;
            _isRestoreRunning = true;
            await VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.WaitUntilStoppedAsync();
            var wasResyncing = Globals.IsResyncing;
            var wasStopTimers = Globals.StopAllTimers;
            if (manageFlags)
            {
                Globals.IsResyncing = true;
                Globals.StopAllTimers = true;
            }

            var wiped = false;
            var restored = false;
            var replayedButUnverified = false;
            try
            {
                // The withdrawal requests this validator signed for go with the blocks above the target. They are held first
                // (SignedRequestCarry), before anything is wiped or deleted. A restore that cannot hold them, or cannot read
                // whether it signed for them, does not start: the chain stays as it is and the caller tries again. The restore
                // counts as running by now, so no block is added after they were read and nothing held is let go
                // (SignedRequestCarry.LetGo).
                if (NotHeldAbove(targetHeight) != null) return false;

                var sw = System.Diagnostics.Stopwatch.StartNew();
                Console.WriteLine($"[SnapshotRestore] Restoring state from slot {slot.SlotId} (height {slot.Height}) to target height {targetHeight}...");
                LogUtility.Log($"[SnapshotRestore] Start: slot={slot.SlotId} slotHeight={slot.Height} target={targetHeight}", "SnapshotRestoreUtility");

                // Mark state dirty for the duration — if the process dies mid-restore, the next
                // startup sees a not-synced state trie and runs recovery again (restore first,
                // ResetTreis as fallback). SetSynced at the end clears this.
                StateTreiStatusService.SetFailed($"Snapshot restore in progress (slot {slot.SlotId} → {targetHeight}).");

                // 1) Wipe all chain-derived state, then copy the slot back into the live collections.
                StateTreiStatusService.SetRestoreDestroyed(true); // before the wipe: a crash from here on keeps the stop
                wiped = true;
                BlockRollbackUtility.WipeChainDerivedState();
                if (!StateSnapshotService.RestoreSlotToLive(slot.SlotId))
                {
                    ErrorLogUtility.LogError("[SnapshotRestore] Slot copy failed after wipe — state left dirty; caller must run ResetTreis.", "SnapshotRestoreUtility");
                    return false;
                }
                StateData.NoteStateAppliedThrough(slot.Height); // the slot's state; the replay below takes it on block by block

                // 2) Local wallet transactions above the snapshot height are re-derived by the
                //    replay below (fork-removed ones disappear, kept ones are re-inserted).
                var walletTxs = TransactionData.GetAll();
                walletTxs.DeleteManySafe(x => x.Height > slot.Height);

                // 3) Mempool nonces/balances may no longer line up with restored state — clear it.
                try
                {
                    var mempool = TransactionData.GetPool();
                    if (mempool != null) mempool.DeleteAllSafe();
                }
                catch { }

                // 4) Fork case: drop blocks above the target. The re-download (caller) fetches the
                //    canonical replacements. Crash case: target == tip, nothing to delete.
                var blockStore = Block.GetBlocks();
                blockStore.DeleteManySafe(x => x.Height > targetHeight);
                StoreCheckpoint.Require(DbContext.DB, StoreCheckpoint.RepairWait);
                // Slots and deletion records above the target came from the removed blocks. Dropped now, while the state is
                // still marked dirty, so no exit from here on leaves them behind a synced status.
                StateSnapshotService.InvalidateAbove(targetHeight);

                // 5) Replay local blocks (slotHeight, target] through the standard commit path.
                var walletAccounts = AccountData.GetAccounts().FindAll().ToList();
                var walletAddresses = new HashSet<string>(walletAccounts.Select(a => a.Address));
                // Reserve (xRBX) wallets keep their TX history too — without this, a restore
                // silently dropped their local rows (incl. Reserved in-flight vBTC exits).
                var reserveWalletAccounts = ReserveAccount.GetReserveAccounts();
                if (reserveWalletAccounts != null)
                {
                    foreach (var r in reserveWalletAccounts)
                        walletAddresses.Add(r.Address);
                }
                long replayed = 0;
                long replayFails = 0;
                int walletTxInserts = 0;

                // Reserve rows must be finalized per replayed block (mirroring ReserveService's
                // live cadence) so replayed CallBack()/Recover() TXs see the same row statuses
                // the network did — a single finalize at the end let a replayed Recover()
                // redirect a transfer that matured (settled) earlier inside the window.
                // Seeded TRUE (unlike ResetTreis' wiped start): the restored slot itself may
                // contain Pending rows that mature during the window.
                bool reservePendingPossible = true;

                foreach (var block in BlocksAbove(slot.Height, targetHeight))
                {
                    try
                    {
                        var applied = await StateData.UpdateTreis(block);
                        if (!applied) replayFails++;
                        replayed++;

                        if (!reservePendingPossible && block.Transactions != null &&
                            block.Transactions.Any(t => t.FromAddress != null && t.FromAddress.StartsWith("xRBX") && t.TransactionType != TransactionType.RESERVE))
                        {
                            reservePendingPossible = true;
                        }

                        if (reservePendingPossible)
                        {
                            var rtxDbReplay = ReserveTransactions.GetReserveTransactionsDb();
                            if (rtxDbReplay != null)
                            {
                                var pendingRows = rtxDbReplay.Query().Where(x => x.ReserveTransactionStatus == ReserveTransactionStatus.Pending).ToList();
                                if (pendingRows.Count == 0)
                                {
                                    reservePendingPossible = false;
                                }
                                else
                                {
                                    var maturedRows = pendingRows.Where(x => x.ConfirmTimestamp < block.Timestamp).ToList();
                                    if (maturedRows.Count > 0 && !await StateData.UpdateTreiFromReserve(maturedRows, block))
                                        replayFails++; // a settlement this node could not write is a replay failure (round 7)
                                }
                            }
                        }

                        // Scoped equivalent of ResetTreis Step 4b: re-insert wallet-relevant TXs
                        // for the replayed range only.
                        if (walletAddresses.Count > 0)
                        {
                            foreach (var tx in block.Transactions)
                            {
                                if (walletAddresses.Contains(tx.ToAddress) || walletAddresses.Contains(tx.FromAddress))
                                {
                                    // A sale completion this wallet sent uses its bid, as when it was first mined.
                                    if (walletAddresses.Contains(tx.FromAddress)) VerifiedXCore.Models.DST.Bid.MarkUsedByCompletion(tx);
                                    var existing = walletTxs.FindOne(x => x.Hash == tx.Hash);
                                    if (existing == null)
                                    {
                                        walletTxs.InsertSafe(tx);
                                        walletTxInserts++;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        replayFails++;
                        ErrorLogUtility.LogError($"[SnapshotRestore] Error replaying block {block.Height}: {ex.Message}", "SnapshotRestoreUtility");
                    }
                    StoreCheckpoint.StepAll();
                }

                // Every height from the slot to the target must have been replayed: a block missing from the store left a
                // gap the loop above skipped, and the state then matched no chain.
                if (replayed != targetHeight - slot.Height)
                {
                    replayFails++;
                    ErrorLogUtility.LogError($"[SnapshotRestore] Replayed {replayed} block(s) for heights {slot.Height + 1}..{targetHeight}; the block store is missing some.", "SnapshotRestoreUtility");
                }

                if (replayFails > 0)
                {
                    ErrorLogUtility.LogError($"[SnapshotRestore] Replay had {replayFails} failure(s) — state left dirty; caller must run ResetTreis.", "SnapshotRestoreUtility");
                    return false;
                }

                // NOTE: no trailing ReserveService.Run() here. Finalization now happens per
                // replayed block above (using each block's own timestamp). The old call also
                // read Globals.LastBlock BEFORE RefreshInMemoryTip below, i.e. the pre-restore
                // (possibly abandoned-fork) tip — finalizing rows early against a stale clock.

                // 6) Resync local wallet balances from the restored + replayed state trei.
                var accounts = AccountData.GetAccounts();
                foreach (var account in walletAccounts)
                {
                    // The balance alone: the row was read before the replay, and its key may have been sealed since.
                    var balance = StateData.GetSpecificAccountStateTrei(account.Address)?.Balance ?? 0M;
                    accounts.UpdateManySafe(x => new Account { Balance = balance }, x => x.Id == account.Id);
                }

                // 7) In-memory tip + queue cleanup, then flush everything.
                BlockRollbackUtility.RefreshInMemoryTip(targetHeight);
                StoreCheckpoint.All();

                // A slot holds the attestation and bond tables as they were when it was taken. One taken from a state
                // that was started at other heights than this release starts them at brings that state back, and
                // marking it good here would erase the flag the start of the node set on it. It is not good: only a
                // rebuild from the chain is.
                var otherSettings = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.BuiltUnderOtherSettings(targetHeight);
                if (otherSettings != null)
                {
                    ErrorLogUtility.LogError($"[SnapshotRestore] The restored state must be rebuilt from the chain: {otherSettings}.", "SnapshotRestoreUtility");
                    StateTreiStatusService.SetFailed($"Attestation state built under other settings: {otherSettings}.");
                    replayedButUnverified = true;
                    StateTreiStatusService.SetRestoreDestroyed(false); // restored and replayed; flagged for a rebuild, not wiped
                    return false;
                }

                // A slot's slashing digest entries must be the ones its evidence rows give: a slot taken without them (an older
                // build's) restores an empty table beside the rows, and this node would sign another digest than the chain's.
                // Flagged for a rebuild, as above, never marked good.
                string? digestMismatch;
                try { digestMismatch = SlashDigest.MismatchWithEvidence(); }
                catch (Exception ex) { digestMismatch = $"the slashing digest's table could not be checked against the evidence rows ({ex.Message})."; }
                if (digestMismatch != null)
                {
                    ErrorLogUtility.LogError($"[SnapshotRestore] The restored state must be rebuilt from the chain: {digestMismatch}", "SnapshotRestoreUtility");
                    StateTreiStatusService.SetIncompleteApply($"Snapshot restore to {targetHeight}: {digestMismatch}");
                    replayedButUnverified = true;
                    StateTreiStatusService.SetRestoreDestroyed(false); // restored and replayed; flagged for a rebuild, not wiped
                    return false;
                }

                // 8) State is verified consistent up to the target (slots above it were invalidated at step 4).
                if (!StateTreiStatusService.SetSynced(targetHeight, StoreCheckpoint.RepairWait))
                    throw new IOException("what was restored is not known to be on disk in full.");
                // The withdrawal store was wiped, restored and replayed with the rest of the state.
                VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.StateRestoredFromSnapshot();

                sw.Stop();
                Console.WriteLine($"[SnapshotRestore] SUCCESS: restored to height {targetHeight} (replayed {replayed} block(s), {walletTxInserts} wallet TX(s)) in {sw.Elapsed.TotalSeconds:F1}s.");
                LogUtility.Log($"[SnapshotRestore] Success: slot={slot.SlotId} target={targetHeight} replayed={replayed} in {sw.ElapsedMilliseconds} ms", "SnapshotRestoreUtility");
                restored = true;
                _stateDestroyed = false;
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[SnapshotRestore] CRITICAL: {ex}", "SnapshotRestoreUtility");
                // State may be partially restored — status stays failed so recovery re-runs.
                return false;
            }
            finally
            {
                // The attestation-settings exit restored the slot and replayed to the target (the state is flagged for a
                // rebuild, as at startup); every other failure after the wipe leaves a wiped or half-replayed state.
                if (wiped && !restored && !replayedButUnverified)
                {
                    _stateDestroyed = true;
                    StateTreiStatusService.SetFailed($"{StateDestroyedReason} (restore to {targetHeight}); restart with 'rebuildstate'.");
                    BlockRollbackUtility.RefreshInMemoryTip(targetHeight); // the tip the block store holds now, not the deleted one
                    ErrorLogUtility.LogError($"[SnapshotRestore] Restore to {targetHeight} failed after the state was wiped; this node stops validating blocks. Restart it with the 'rebuildstate' argument.", "SnapshotRestoreUtility");
                    Console.WriteLine("[SnapshotRestore] FAILED after wiping state: this node stops validating blocks. Restart it with the 'rebuildstate' argument.");
                }
                _isRestoreRunning = false;
                if (manageFlags)
                {
                    Globals.IsResyncing = wasResyncing;
                    Globals.StopAllTimers = wasStopTimers;
                }
            }
        }
    }
}
