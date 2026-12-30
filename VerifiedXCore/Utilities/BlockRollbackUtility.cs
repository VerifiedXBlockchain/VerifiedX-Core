using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using LiteDB;

namespace VerifiedXCore.Utilities
{
    public class BlockRollbackUtility
    {
        /// <summary>RE-ENTRANCY GUARD: Prevents ResetTreis from being triggered while already running.</summary>
        private static volatile bool _isResetTreisRunning = false;

        /// <summary>Public accessor so other services can check if a full state rebuild is in progress.</summary>
        public static bool IsResetTreisRunning => _isResetTreisRunning;

        /// <summary>The last WipeChainDerivedState wiped the vBTC withdrawal store (its replay then rebuilt it from the chain).</summary>
        public static bool WithdrawalStoreWiped { get; private set; }

        /// <summary>
        /// Full chain rescan rollback — deletes blocks above newHeight, nukes all state,
        /// and replays the entire blockchain from genesis.
        /// 
        /// WARNING: This is O(N) over the entire chain and can take minutes/hours on long chains.
        /// For small rollbacks (1-3 blocks) during fork recovery, prefer <see cref="RollbackBlocksFast"/>.
        /// </summary>
        /// <param name="numBlocksRollback">Number of blocks to remove from the tip.</param>
        /// <param name="manageIsResyncing">If true (default), sets/clears Globals.IsResyncing.
        /// Set to false when the caller (e.g., ForkRecoveryUtility) manages the flag itself
        /// to prevent a premature clear during multi-step recovery operations.</param>
        public static async Task<bool> RollbackBlocks(int numBlocksRollback, bool manageIsResyncing = true)
        {
            using var stateWork = VerifiedXCore.Services.NodeShutdown.BeginStateWork(); // an exit waits for it, and none begins on the way out
            if (stateWork == null) return false;
            using var recovery = SnapshotRestoreUtility.Recovery.TryBegin();
            return recovery != null && await RollbackToHeight(recovery, Globals.LastBlock.Height - numBlocksRollback, manageIsResyncing);
        }

        private static async Task<bool> RollbackToHeight(SnapshotRestoreUtility.Recovery recovery, long newHeight, bool manageIsResyncing)
        {
            if (manageIsResyncing)
            {
                Globals.IsResyncing = true;
                Globals.StopAllTimers = true;
            }
            try
            {
                var height = Globals.LastBlock.Height;
                if (VerifiedXCore.Services.Finality.RollbackRefusal(newHeight) is { } belowFinal)
                {
                    ErrorLogUtility.LogError($"[RollbackBlocks] Refused: {belowFinal}.", "BlockRollbackUtility.RollbackBlocks");
                    return false;
                }

                // Snapshot restore performs the block deletion itself (only after a verified slot
                // is found), so nothing is destroyed unless recovery to the target is possible.
                // NO AUTOMATIC REBUILD: if no slot covers the target, fail the rollback and leave
                // the chain untouched — the caller's recovery loop retries/escalates, and the
                // multi-hour genesis replay stays operator-only ('rebuildstate' startup argument).
                var restored = await recovery.RestoreAsync(newHeight, manageFlags: false);
                if (restored)
                    return true;

                if (SnapshotRestoreUtility.StateDestroyedByFailedRestore)
                {
                    ErrorLogUtility.LogError(
                        $"[RollbackBlocks] The snapshot restore to {newHeight} failed after wiping the state. This node stops validating blocks; restart it with the 'rebuildstate' argument.",
                        "BlockRollbackUtility.RollbackBlocks");
                    return false;
                }

                ErrorLogUtility.LogError(
                    $"[RollbackBlocks] No usable snapshot covers rollback target {newHeight} (tip {height}). " +
                    $"Rollback stopped. If this node stays stuck, restart it with the 'rebuildstate' argument.",
                    "BlockRollbackUtility.RollbackBlocks");
                return false;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not restore height {newHeight}: {ex.Message}", "BlockRollbackUtility.RollbackToHeight");
                return false;
            }
            finally
            {
                if (manageIsResyncing)
                {
                    Globals.IsResyncing = false;
                    Globals.StopAllTimers = false;
                }
            }
        }

        /// <summary>Test seam: runs as the fast rollback starts to reverse each transaction.</summary>
        internal static Action<Transaction>? ReverseTxForTests;

        /// <summary>
        /// A fast rollback removed <paramref name="removed"/> from the evidence table and the slashing digest and then did not
        /// complete, and no restore replaced the state. While the blocks that recorded them are still the chain's (block
        /// <paramref name="tip"/> still stored), they go back in one write; if they cannot, or the blocks are gone, the state no
        /// longer matches the chain and is flagged for repair, as other incomplete paths are.
        /// </summary>
        /// <returns>Whether the table is as it was before the rollback: nothing was removed, or it all went back.</returns>
        private static bool PutBackEvidence(SlashingEvidence.Removed removed, long tip)
        {
            if (SnapshotRestoreUtility.StateDestroyedByFailedRestore) return false;
            if (removed.Count == 0) return true;
            var taken = removed.Take(); // once, whichever path gets here first
            string? why;
            try
            {
                if (BlockchainData.GetBlockByHeight(tip) == null)
                {
                    var lowest = taken.Rows.Select(r => r.RecordedAtHeight).Concat(taken.DigestEntries.Select(e => e.Height)).Min();
                    why = $"the blocks above {lowest - 1} that recorded them are no longer stored";
                }
                else
                {
                    SlashingEvidence.PutBack(taken);
                    LogUtility.Log($"[RollbackFast] The rollback did not complete: put back the {taken.Rows.Count} evidence row(s) and {taken.DigestEntries.Count} slashing digest entry(ies) it removed.", "BlockRollback");
                    return true;
                }
            }
            catch (Exception ex) { why = $"they could not be put back ({ex.Message})"; }
            StateTreiStatusService.SetIncompleteApply($"A fast rollback that did not complete removed {taken.Rows.Count} evidence row(s) and {taken.DigestEntries.Count} slashing digest entry(ies), and {why}.");
            return false;
        }

        /// <summary>Deletes the evidence rollback's pending row (<see cref="SlashingEvidence.RollbackPending"/>); a failure is logged.</summary>
        private static void ClearEvidenceRollbackPending()
        {
            try { SlashingEvidence.ClearRollbackPending(); }
            catch (Exception ex)
            {
                // The start-up repair matches blocks by hash, so a row left behind can't restore evidence onto another branch;
                // the node is flagged all the same, since its own record of the rollback is now stale.
                ErrorLogUtility.LogError($"Could not clear the pending evidence rollback: {ex.Message}", "BlockRollbackUtility.ClearEvidenceRollbackPending");
                StateTreiStatusService.SetIncompleteApply($"The pending evidence rollback could not be cleared after it finished ({ex.Message}).");
            }
        }

        /// <summary>
        /// At node start, before any block is taken, validated or made, and before a revert or rebuild: a fast rollback that
        /// removed evidence rows and slashing digest entries (<see cref="SlashingEvidence.UndoAbove"/>) and stopped before it
        /// removed the blocks above its target. While those blocks are still stored (the rollback's tip, by height and hash),
        /// the rows and entries they recorded go back exactly as they were, and the node is flagged for repair: the rollback may have reversed some of their balances and
        /// nonces. When the blocks are gone the rollback completed and only its pending row is left: it is deleted, nothing else.
        /// </summary>
        public static void RepairInterruptedEvidenceRollback()
        {
            EvidenceRollbackPending? pending;
            try { pending = SlashingEvidence.RollbackPending(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not read the pending evidence rollback: {ex.Message}", "BlockRollbackUtility.RepairInterruptedEvidenceRollback");
                return;
            }
            if (pending == null) return;

            // Which of the blocks the rollback was removing are still stored: a stop can come before any is deleted, or after
            // only the newer ones are. Rows recorded by a block that is still stored go back; rows of deleted blocks stay out.
            var stillStored = new HashSet<long>();
            try
            {
                // A height counts only while the block stored there is the very one the rollback was removing (by hash): a
                // replacement block taken since is another branch, and the rows of the removed one stay out.
                for (var h = pending.TargetHeight + 1; h <= pending.TipHeight; h++)
                {
                    var original = pending.BlockHashes.TryGetValue(h, out var hash) ? hash : h == pending.TipHeight ? pending.TipHash : null;
                    if (string.IsNullOrEmpty(original)) continue;   // not known: never put back on a guess
                    if (BlockchainData.GetBlockByHeight(h)?.Hash is { } stored && string.Equals(stored, original, StringComparison.Ordinal)) stillStored.Add(h);
                }
            }
            catch (Exception ex)
            {
                // Whether the blocks are still stored is unknown: the pending row stays for the next start, and the node is flagged.
                StateTreiStatusService.SetIncompleteApply($"A fast rollback to block {pending.TargetHeight} left evidence rows removed, and the block store could not be read to put them back ({ex.Message}).");
                return;
            }
            if (stillStored.Count == 0)
            {
                ClearEvidenceRollbackPending();
                LogUtility.Log($"[RollbackFast] The rollback to block {pending.TargetHeight} completed before the node stopped: cleared its pending row.", "BlockRollback");
                return;
            }

            // The slashing digest entries go back with the rows of the same blocks, so the table still matches the rows.
            var back = new SlashingEvidence.Removed();
            back.Rows.AddRange(pending.Rows.Where(r => stillStored.Contains(r.LastModifiedHeight)));
            back.DigestEntries.AddRange((pending.DigestEntries ?? new List<SlashDigestEntry>()).Where(e => stillStored.Contains(e.LastModifiedHeight)));
            // Flagged first, durably, before the put-back deletes the pending row: a stop between the two must still leave the
            // node marked for repair, since the stopped rollback may have reversed some balances and nonces.
            StateTreiStatusService.SetIncompleteApply(
                $"A fast rollback to block {pending.TargetHeight} stopped before it removed every block above it (tip {pending.TipHeight}); its balances and nonces may be partly reversed.");
            string what;
            try
            {
                if (back.Count > 0) SlashingEvidence.PutBack(back);
                else ClearEvidenceRollbackPending();
                what = $"{back.Rows.Count} of its {pending.Rows.Count} evidence row(s) and {back.DigestEntries.Count} of its {pending.DigestEntries?.Count ?? 0} slashing digest entry(ies), those of blocks still stored, were put back";
            }
            catch (Exception ex)
            {
                what = $"its {back.Rows.Count} evidence row(s) and {back.DigestEntries.Count} slashing digest entry(ies) of blocks still stored could not be put back ({ex.Message})";
                ClearEvidenceRollbackPending();
            }
            LogUtility.Log($"[RollbackFast] Repaired an interrupted rollback to block {pending.TargetHeight}: {what}.", "BlockRollback");
        }

        /// <summary>
        /// FORK-RECOVERY FAST PATH: Incremental rollback that undoes state changes for
        /// only the removed block(s) rather than replaying the entire chain from genesis.
        /// 
        /// This is O(T) where T = number of transactions in the removed blocks, compared to
        /// the full <see cref="RollbackBlocks"/> which is O(N) over the entire blockchain.
        /// 
        /// For a typical 1-block rollback during fork recovery, this completes in milliseconds
        /// instead of minutes/hours.
        /// 
        /// Falls back to full <see cref="RollbackBlocks"/> if it encounters transaction types
        /// that cannot be safely reversed incrementally (smart contracts, reserves, etc.).
        /// </summary>
        /// <param name="numBlocksRollback">Number of blocks to remove from the tip (typically 1).</param>
        /// <param name="manageIsResyncing">If true, manages Globals.IsResyncing flag.</param>
        /// <returns>True if rollback succeeded, false otherwise.</returns>
        public static async Task<bool> RollbackBlocksFast(int numBlocksRollback, bool manageIsResyncing = true)
        {
            using var stateWork = VerifiedXCore.Services.NodeShutdown.BeginStateWork(); // an exit waits for it, and none begins on the way out
            if (stateWork == null) return false;
            using var recovery = SnapshotRestoreUtility.Recovery.TryBegin();
            if (recovery == null) return false;
            var currentHeight = Globals.LastBlock.Height;
            // Keep this target even if a late failure happens after the in-memory tip moved.
            var targetHeight = currentHeight - (long)numBlocksRollback;
            using var room = StoreRoom.ForABlock();
            if (manageIsResyncing)
            {
                Globals.IsResyncing = true;
                Globals.StopAllTimers = true;
            }

            // The evidence rows this rollback removed, put back if it then does not complete (FallBackAfterUndo).
            var removedEvidence = new SlashingEvidence.Removed();
            var undoTip = 0L;
            // Set once Step 3 writes its first reversal: from then on a rollback that does not complete may leave balances and
            // nonces partly reversed, which no later block repairs.
            var reversalBegan = false;
            // The state's applied-through height before the undo: put back with the evidence when the rollback does not complete.
            var appliedBeforeUndo = StateData.StateAppliedThrough;
            void PutBack()
            {
                if (PutBackEvidence(removedEvidence, undoTip) && undoTip > 0 && Globals.LastBlock?.Height == undoTip)
                    StateData.NoteStateAppliedThrough(appliedBeforeUndo);
            }
            async Task<bool> FallBackAfterUndo()
            {
                var restored = false;
                try { restored = await RollbackToHeight(recovery, targetHeight, manageIsResyncing: false); }
                finally
                {
                    if (!restored)
                    {
                        // Flagged before the put-back clears the pending row, so a stop between the two still leaves the mark.
                        if (reversalBegan && !SnapshotRestoreUtility.StateDestroyedByFailedRestore)
                            StateTreiStatusService.SetIncompleteApply($"A fast rollback from block {undoTip} that did not complete had begun reversing its blocks' balances and nonces: they may be partly reversed.");
                        PutBack();
                        // A recovery caller can resume downloading after a refusal. Do not judge
                        // its blocks on the partial balances. Evidence must be put back first.
                        if (reversalBegan) SnapshotRestoreUtility.RecallStateDestroyed();
                        reversalBegan = false;
                    }
                    ClearEvidenceRollbackPending();
                }
                return restored;
            }

            try
            {
                if (VerifiedXCore.Services.Finality.RollbackRefusal(targetHeight) is { } belowFinal)
                {
                    ErrorLogUtility.LogError($"[RollbackBlocksFast] Refused: {belowFinal}.", "BlockRollbackUtility.RollbackBlocksFast");
                    return false;
                }

                if (targetHeight < 0)
                {
                    LogUtility.Log($"[RollbackFast] Cannot roll back below genesis. current={currentHeight} requested={numBlocksRollback}", "BlockRollback");
                    return false;
                }

                // Step 1: Load the blocks being removed (from tip downwards)
                var blocksToRemove = new List<Block>();
                for (long h = currentHeight; h > targetHeight; h--)
                {
                    var block = BlockchainData.GetBlockByHeight(h);
                    if (block == null)
                    {
                        LogUtility.Log($"[RollbackFast] Block at height {h} not found in DB. Falling back to full rollback.", "BlockRollback");
                        return await RollbackToHeight(recovery, targetHeight, manageIsResyncing: false);
                    }
                    blocksToRemove.Add(block);
                }

                // Step 2: Check if all transactions can be incrementally reversed.
                // Only simple TX types are safe to undo. Complex types (smart contracts,
                // reserves, token operations, etc.) require a full state rebuild.
                var whyNot = WhyNotIncremental(blocksToRemove, targetHeight);
                if (whyNot != null)
                {
                    LogUtility.Log($"[RollbackFast] {whyNot} Falling back to full rollback.", "BlockRollback");
                    return await RollbackToHeight(recovery, targetHeight, manageIsResyncing: false);
                }

                // Step 2b: Remove the evidence rows the removed blocks recorded, and their slashing digest entries, before any balance is touched, so a failure
                // here leaves the state as it was for the full rollback. A later step that fails puts them back unless the
                // full rollback then restores a snapshot below the blocks (FallBackAfterUndo).
                try
                {
                    undoTip = currentHeight;
                    // From here the state above the target is being taken back: the slashing digest of a block above the
                    // target is not read until the rollback completes (the tip then is the target) or is put back.
                    appliedBeforeUndo = StateData.StateAppliedThrough;
                    StateData.NoteStateAppliedThrough(Math.Min(appliedBeforeUndo, targetHeight));
                    removedEvidence = SlashingEvidence.UndoAbove(targetHeight, tip: blocksToRemove[0], removing: blocksToRemove);
                    if (removedEvidence.Count > 0)
                        LogUtility.Log($"[RollbackFast] Removed {removedEvidence.Rows.Count} evidence row(s) and {removedEvidence.DigestEntries.Count} slashing digest entry(ies) recorded above block {targetHeight}.", "BlockRollback");
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"[RollbackFast] Could not remove the evidence rows above block {targetHeight}: {ex.Message}. Falling back to full rollback.", "BlockRollback");
                    var restored = await RollbackToHeight(recovery, targetHeight, manageIsResyncing: false);
                    if (!restored && Globals.LastBlock?.Height == currentHeight && !SnapshotRestoreUtility.StateDestroyedByFailedRestore)
                        StateData.NoteStateAppliedThrough(appliedBeforeUndo); // nothing was removed: the state is as it was
                    return restored;
                }

                // Step 3: Reverse state changes for each block (newest first). The rows put back are stamped above the tip they
                // are taken back from, as they always were (an over-stamp only copies them again), with that height set.
                using var stamping = StateWriteContext.WritingAt(currentHeight + 1);
                var accStTrei = StateData.GetAccountStateTrei();
                var txDataStore = TransactionData.GetAll();

                foreach (var block in blocksToRemove) // Already ordered newest first
                {
                    // The same account may occur on either side of several transfers. Remove it once,
                    // after the last reversal in the block that first inserted it.
                    var created = new HashSet<long>();
                    void UndoFirstWrite(AccountStateTrei account)
                    {
                        if (account.FirstBlockWrite is not { } first || first.Height != block.Height) return;
                        if (first.Created) created.Add(account.Id);
                        else account.FirstBlockWrite = null; // a replacement branch may first update it earlier
                    }

                    // Process transactions in reverse order for correctness
                    var txList = block.Transactions.ToList();
                    txList.Reverse();

                    foreach (var tx in txList)
                    {
                        try
                        {
                            ReverseTxForTests?.Invoke(tx);
                            if (!reversalBegan)
                            {
                                // The account and block stores checkpoint separately. Keep a durable stop
                                // until both agree, even for a payment with no pending evidence row.
                                StateTreiStatusService.SetRestoreDestroyed(true, preserveSyncTime: true);
                                reversalBegan = true;
                            }

                            // Reverse From address: restore balance (add back amount + fee), decrement nonce
                            if (tx.FromAddress != "Coinbase_TrxFees" && tx.FromAddress != "Coinbase_BlkRwd")
                            {
                                var from = StateData.GetSpecificAccountStateTrei(tx.FromAddress);
                                if (from != null)
                                {
                                    UndoFirstWrite(from);
                                    from.Balance += (tx.Amount + tx.Fee);
                                    from.Nonce = Math.Max(0, from.Nonce - 1);
                                    if (!accStTrei.UpdateSafe(from))
                                        throw new InvalidOperationException($"Could not restore the sender at height {block.Height}.");
                                }

                                // Also reverse local account balance
                                var fromAccount = AccountData.GetAccounts().FindOne(x => x.Address == tx.FromAddress);
                                if (fromAccount != null)
                                {
                                    AccountData.UpdateLocalBalanceAdd(tx.FromAddress, tx.Amount + tx.Fee);
                                }
                            }

                            // Reverse To address: remove received amount
                            if (tx.ToAddress != "Adnr_Base" &&
                                tx.ToAddress != "DecShop_Base" &&
                                tx.ToAddress != "Topic_Base" &&
                                tx.ToAddress != "Vote_Base" &&
                                tx.ToAddress != "Reserve_Base" &&
                                tx.ToAddress != "Token_Base")
                            {
                                var to = StateData.GetSpecificAccountStateTrei(tx.ToAddress);
                                if (to != null)
                                {
                                    UndoFirstWrite(to);
                                    to.Balance -= tx.Amount;
                                    // Don't go below zero due to floating point
                                    if (to.Balance < 0) to.Balance = 0;
                                    if (!accStTrei.UpdateSafe(to))
                                        throw new InvalidOperationException($"Could not restore the recipient at height {block.Height}.");
                                }

                                // Also reverse local account balance
                                var toAccount = AccountData.GetAccounts().FindOne(x => x.Address == tx.ToAddress);
                                if (toAccount != null)
                                {
                                    await AccountData.UpdateLocalBalance(tx.ToAddress, tx.Amount);
                                }
                            }

                            // Remove transaction from local transaction store
                            txDataStore.DeleteManySafe(x => x.Hash == tx.Hash);
                        }
                        catch (Exception ex)
                        {
                            LogUtility.Log(
                                $"[RollbackFast] Error reversing tx {tx.Hash?[..Math.Min(12, tx.Hash?.Length ?? 0)]}: {ex.Message}. Falling back to full rollback.",
                                "BlockRollback");
                            return await FallBackAfterUndo();
                        }
                    }

                    // Every surviving snapshot and kept checkpoint predates these rows. StateTakenBackTo
                    // unwinds later folds. Recording a removal with the discarded key would instead refresh
                    // that spelling after a replacement payment found the same address under the collation.
                    foreach (var id in created)
                        if (!accStTrei.DeleteSafe(id))
                            throw new InvalidOperationException($"Could not undo account insertion at height {block.Height}.");
                }

                // Step 4: Delete the blocks from the block store
                DropBlocksAbove(targetHeight);
                DbContext.DB_AccountStateTrei.Checkpoint();

                // Snapshot slots above the target hold state from the removed blocks; keep them out of any restore.
                StateSnapshotService.InvalidateAbove(targetHeight);

                // Step 5 + 6: Update Globals.LastBlock to the new tip and clear stale in-memory
                // queues (shared with SnapshotRestoreUtility).
                RefreshInMemoryTip(targetHeight);
                if (Globals.LastBlock.Height != targetHeight)
                    throw new InvalidOperationException($"Could not load the rollback target {targetHeight}.");
                // The state names the block it is of again: with a removed one named, that block stored again would read as applied (BlockApplyRecord.Of).
                WorldTrei.UpdateWorldTrei(Globals.LastBlock);
                if (WorldTrei.GetWorldTreiRecord()?.StateRoot != Globals.LastBlock.StateRoot)
                    throw new InvalidOperationException($"The state could not be marked as of the rollback target {targetHeight}.");
                BlockApplyRecord.TakenBackTo(targetHeight); // before the stop is lifted
                if (reversalBegan) StateTreiStatusService.SetRestoreDestroyed(false, preserveSyncTime: true);

                // The blocks are gone and the tip moved: the evidence rows they recorded no longer need putting back.
                ClearEvidenceRollbackPending();

                LogUtility.Log(
                    $"[RollbackFast] SUCCESS: Rolled back {numBlocksRollback} block(s). " +
                    $"New tip: height={Globals.LastBlock.Height} hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                    "BlockRollback");

                return true;
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[RollbackFast] Exception: {ex.Message}. Falling back to full rollback.", "BlockRollback");
                try
                {
                    return await FallBackAfterUndo();
                }
                catch
                {
                    PutBack();
                    return false;
                }
            }
            finally
            {
                if (manageIsResyncing)
                {
                    Globals.IsResyncing = false;
                    Globals.StopAllTimers = false;
                }
            }
        }

        /// <summary>All rollback routes must leave the block store at the rollback target before reporting success.</summary>
        internal static int DropBlocksAbove(long targetHeight)
        {
            var blocks = Block.GetBlocks();
            // A failed DeleteManySafe returns zero, also a valid result when restoring at the current tip.
            var deleted = blocks.DeleteManySafe(x => x.Height > targetHeight);
            if (blocks.Exists(DbQuery.GT(nameof(Block.Height), targetHeight)))
                throw new InvalidOperationException($"Blocks remain above the rollback target {targetHeight}.");
            DbContext.DB.Checkpoint();
            return deleted;
        }

        /// <summary>
        /// Sets Globals.LastBlock from the block store and clears stale in-memory queues above
        /// the new tip. Without this, orphaned blocks referencing a removed block's hash can
        /// still pass validation via Block.GetPreviousHash() and create gaps in the chain.
        /// Shared by RollbackBlocksFast and SnapshotRestoreUtility.
        /// </summary>
        public static void RefreshInMemoryTip(long targetHeight)
        {
            var newLastBlock = BlockchainData.GetLastBlock();
            if (newLastBlock != null)
            {
                Globals.LastBlock = newLastBlock;
            }
            else
            {
                LogUtility.Log($"[RefreshInMemoryTip] WARNING: GetLastBlock returned null after rewind to height {targetHeight}.", "BlockRollback");
                // Fall back to genesis state
                Globals.LastBlock = new Block { Height = -1 };
            }
            VreeElection.ForgetArrivalsFrom(Globals.LastBlock.Height);
            Nodes.BlockcasterNode.ForgetAcceptedAbove(Globals.LastBlock.Height);

            var queueKeysToRemove = Globals.NetworkBlockQueue.Keys.Where(k => k > targetHeight).ToList();
            var removedQueueCount = 0;
            foreach (var key in queueKeysToRemove)
            {
                if (Globals.NetworkBlockQueue.TryRemove(key, out _))
                    removedQueueCount++;
            }

            var broadcastKeysToRemove = Globals.BlockQueueBroadcasted.Keys.Where(k => k > targetHeight).ToList();
            foreach (var key in broadcastKeysToRemove)
                Globals.BlockQueueBroadcasted.TryRemove(key, out _);

            var backupKeysToRemove = Globals.BackupProofs.Keys.Where(k => k > targetHeight).ToList();
            foreach (var key in backupKeysToRemove)
                Globals.BackupProofs.TryRemove(key, out _);

            var hashKeysToRemove = Globals.BlockHashes.Keys.Where(k => k > targetHeight).ToList();
            foreach (var key in hashKeysToRemove)
                Globals.BlockHashes.TryRemove(key, out _);

            // REPLAY-GUARD-FIX (Sep 2026): Globals.MemBlocks is the "this transaction has already
            // been sent" replay guard (TX hash → block height). It was never pruned on rollback or
            // snapshot restore, so a rolled-back block's TXs stayed marked as spent and the SAME
            // block re-delivered by the majority failed ValidateBlock()-13 forever. Only a process
            // restart (StartupMemBlocks) cleared it. Prune every entry above the new tip.
            var memBlockTxsRemoved = PruneMemBlocksAbove(targetHeight);

            LogUtility.Log(
                $"[RefreshInMemoryTip] Cleared in-memory queues above height {targetHeight}: " +
                $"NetworkBlockQueue={removedQueueCount}, BlockQueueBroadcasted={broadcastKeysToRemove.Count}, " +
                $"BackupProofs={backupKeysToRemove.Count}, BlockHashes={hashKeysToRemove.Count}, " +
                $"MemBlocksTXs={memBlockTxsRemoved}",
                "BlockRollback");
        }

        /// <summary>
        /// Removes every TX-hash entry in the <see cref="Globals.MemBlocks"/> replay guard that was
        /// recorded at a height above <paramref name="targetHeight"/>, so transactions from removed
        /// blocks can be re-accepted when the correct block at that height arrives.
        /// Returns the number of entries removed.
        /// </summary>
        public static int PruneMemBlocksAbove(long targetHeight)
        {
            var staleTxHashes = Globals.MemBlocks.Where(x => x.Value > targetHeight).Select(x => x.Key).ToList();
            var removed = 0;
            foreach (var txHash in staleTxHashes)
            {
                if (Globals.MemBlocks.TryRemove(txHash, out _))
                    removed++;
            }
            Services.TxHashGuard.ForgetAbove(targetHeight);
            return removed;
        }

        /// <summary>
        /// Why the blocks above <paramref name="targetHeight"/> cannot be undone one transaction at a time; null when
        /// they can. Two reasons: a transaction whose effects are more than a balance move, or state that Bitcoin
        /// attestation wrote in one of those blocks. That layer writes at the start of a block whatever the block
        /// carries (an unpinned withdrawal or bridge exit past its window is closed and refunded; a signer set is
        /// stored). Undoing only the block's transactions would leave those writes in place, and a different block at
        /// the same height could then be judged against a state it never produced.
        /// </summary>
        internal static string? WhyNotIncremental(IEnumerable<Block> blocksToRemove, long targetHeight)
        {
            // Once finality is configured the state is committed at every checkpoint, field by field. Undoing balances and
            // nonces leaves rows the removed blocks inserted, recipients clamped at zero and their write stamps, which a
            // replay of the same blocks does not hold: the node's commitment then differs from the network's and it stops
            // signing and applying. A snapshot restore and replay gives exactly the replayed state.
            if (Globals.FinalityVoteHeight != long.MaxValue)
                return "Finality is configured: the state is committed, so a rollback restores and replays rather than undoing balances.";
            // A previous attempt may already have reversed these payments while their blocks remain.
            // GetStatus also reports an incomplete apply when the stored status is unknown.
            if (SnapshotRestoreUtility.StateDestroyedByFailedRestore ||
                StateTreiStatusService.GetStatus() is { IncompleteApply: true } or { RestoreDestroyed: true } or { RebuildInProgress: true })
                return "The account state may already be partly reversed. Restore from a snapshot before replay.";
            foreach (var block in blocksToRemove)
                foreach (var tx in block.Transactions)
                    if (!CanIncrementallyReverse(tx))
                        return $"Block {block.Height} contains non-reversible tx type {tx.TransactionType} (hash={tx.Hash?[..Math.Min(12, tx.Hash?.Length ?? 0)]}).";

            bool attestationChanged;
            try { attestationChanged = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ChangedAbove(targetHeight); }
            catch { attestationChanged = true; }
            if (attestationChanged)
                return $"Bitcoin attestation state was written above block {targetHeight}.";

            // Evidence rows the removed blocks recorded are removed by the rollback; one they changed is not undone that way.
            try
            {
                if (SlashingEvidence.WhyNotUndoableAbove(targetHeight) is { } evidence)
                    return evidence;
            }
            catch { return "The evidence rows above the target could not be read."; }

            // The forged-VFX burn is not undone by reversing the removed blocks' transactions, and re-applying the block
            // that carried it burns again; a snapshot restore brings back the balances and the burn marker together.
            // The ledgers' move is not undone by putting balances back: a removed range that holds it is rebuilt instead.
            try
            {
                var movedAt = WorldTrei.GetWorldTrei().FindOne(x => true)?.VaultLedgerMovedHeight ?? 0;
                if (movedAt > targetHeight)
                    return $"The contracts' ledgers moved above block {targetHeight}.";
            }
            catch { return "The ledger move's marker could not be read."; }

            if (Globals.ForgedVfxBurns.Count > 0)
            {
                try
                {
                    var burnedAt = WorldTrei.GetWorldTrei().FindOne(x => true)?.ForgedVfxBurnAppliedHeight ?? 0;
                    if (burnedAt > targetHeight)
                        return $"The forged-VFX burn was applied above block {targetHeight}.";
                }
                catch { return "The forged-VFX burn marker could not be read."; }
            }

            // Delayed reserve payments settle after each block whose time passed their unlock time; a removed block may
            // have settled some, which undoing its transactions does not reverse (fifth review, round 29).
            try
            {
                var removedTimes = blocksToRemove.Select(b => b.Timestamp).ToList();
                var targetTime = BlockchainData.StoredBlockTimeAt(targetHeight);
                if (removedTimes.Count > 0)
                {
                    var latest = removedTimes.Max();
                    var from = targetTime ?? removedTimes.Min() - 3_600; // the target's time, or an hour before the earliest removed block
                    var rows = ReserveTransactions.GetReserveTransactionsDb();
                    if (rows != null && rows.Exists(x => x.ConfirmTimestamp >= from && x.ConfirmTimestamp < latest))
                        return $"A delayed reserve payment fell due above block {targetHeight}.";
                }
            }
            catch { return "Reserve settlements above the target could not be checked."; }

            // A recovery of more than a block goes on at the start of the blocks after its own, whatever they carry.
            try
            {
                if (ReserveRecovery.ChangedAbove(targetHeight))
                    return $"A reserve's recovery went on above block {targetHeight}.";
            }
            catch { return "The reserves' recoveries above the target could not be checked."; }

            // A payment made by an older build has no insertion marker. Before changing any
            // store, check whether a balance or nonce proves that the account was already there.
            // Group different spellings by the row the store actually found.
            var accounts = new Dictionary<string, AccountStateTrei?>(StringComparer.Ordinal);
            var earlier = new Dictionary<long, (decimal Balance, long Nonce)>();
            void Check(string address, long height, decimal reverse, bool sender)
            {
                if (string.IsNullOrEmpty(address)) return;
                if (!accounts.TryGetValue(address, out var row))
                    accounts[address] = row = StateData.GetSpecificAccountStateTrei(address);
                if (row == null) return;
                if (!earlier.TryGetValue(row.Id, out var before))
                {
                    if (row.FirstBlockWrite is { } first && first.Height <= height) return;
                    // None of the reversible payments creates locked funds, a recovery address,
                    // a contract or even an empty list of tokens. Those also establish a prior row.
                    if (row.LockedBalance != 0 || !string.IsNullOrEmpty(row.RecoveryAccount) ||
                        !string.IsNullOrEmpty(row.CodeHash) || row.TokenAccounts != null) return;
                    before = (row.Balance, row.Nonce);
                }
                earlier[row.Id] = (before.Balance + reverse, before.Nonce - (sender ? 1 : 0));
            }
            try
            {
                foreach (var block in blocksToRemove.OrderBy(b => b.Height))
                foreach (var tx in block.Transactions)
                {
                    if (!LedgerIntegrityRules.IsCoinbase(tx))
                        Check(tx.FromAddress, block.Height, tx.Amount + tx.Fee, sender: true);
                    if (tx.TransactionType == TransactionType.TX)
                        Check(tx.ToAddress, block.Height, -tx.Amount, sender: false);
                }
                if (earlier.Values.Any(row => row.Balance <= 0 && row.Nonce <= 0))
                    return "A payment may have created an account before its history was recorded.";
            }
            catch (Exception error) { return $"Account history could not be checked: {error.Message}"; }
            return null;
        }

        /// <summary>
        /// Determines if a transaction can be safely reversed incrementally.
        /// Only simple balance-transfer TX types qualify. Complex types (smart contracts,
        /// reserves, token operations, NFTs, etc.) require a full state rebuild.
        /// </summary>
        private static bool CanIncrementallyReverse(Transaction tx)
        {
            // Simple balance transfers and coinbase rewards can be reversed
            switch (tx.TransactionType)
            {
                case TransactionType.TX:
                    // Reserve addresses (xRBX prefix) have locked balance logic
                    // that is too complex for incremental reversal
                    if (tx.FromAddress != null && tx.FromAddress.StartsWith("xRBX"))
                        return false;
                    return true;

                // FORK-FIX: Zero-value lifecycle transactions can be safely reversed.
                // These transactions don't transfer any balance — they only update metadata
                // in the state trie (nonce, validator registry, etc.). The fast path can
                // handle them by just reversing the nonce increment without needing a full
                // chain replay via ResetTreis(). This prevents a catastrophic state wipe
                // when fork recovery rolls back a block containing these TX types.
                case TransactionType.VBTC_V2_VALIDATOR_REGISTER:
                case TransactionType.VBTC_V2_VALIDATOR_EXIT:
                case TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT:
                    return true;

                // Evidence moves no balance and pays no fee: its nonce is reversed here, and the row it recorded is removed
                // with the others above the target (SlashingEvidence.UndoAbove).
                case TransactionType.VALIDATOR_EVIDENCE:
                    return true;

                default:
                    // All other types (NFT, ADNR, VOTE, RESERVE, smart contract TXs, etc.)
                    // have complex state side-effects that can't be safely reversed
                    return false;
            }
        }

        /// <summary>
        /// Wipes every chain-derived state collection (rebuildable by replaying blocks through
        /// StateData.UpdateTreis) while preserving local data that CANNOT be rebuilt from the chain:
        /// FROST validator keys/peer backups (rsrv_frost_validator_keys / rsrv_frost_peer_backups),
        /// arbiter secret shares (DB_Shares), local bridge mint tracking (BridgeLockRecord), the
        /// Base exit-scan cursor (BridgeExitSyncState), shielded wallets, reserve account keys,
        /// and all wallet/keystore/bitcoin local data.
        ///
        /// Does NOT touch the block store, local wallet transactions (rsrv_transactions), or the
        /// mempool — callers decide whether to wipe those (full genesis rebuild) or prune above a
        /// height (snapshot restore). Shared by ResetTreis and SnapshotRestoreUtility.
        /// </summary>
        public static void WipeChainDerivedState()
        {
            // From here the state is applied through no block until a slot is copied back or blocks are replayed.
            StateData.NoteStateAppliedThrough(-1);
            // Also where that took nothing back: a state marked for repair before the tip was loaded is held at no height at all.
            Models.SmartContracts.SmartContractMain.SmartContractData.ForgetNotesAbove(-1);
            // A failed clear leaves a partial state. Try the remaining tables, then stop both
            // replay paths before either copies a snapshot or starts applying blocks.
            var failed = new List<string>();
            WithdrawalStoreWiped = false;
            void Attempt(string name, Action clear)
            {
                try { clear(); }
                catch (Exception ex)
                {
                    failed.Add(name);
                    Console.WriteLine($"[WipeChainDerivedState] Could not clear {name}: {ex.Message}");
                }
            }

            // A clear can finish without an error while one index still reaches a row.
            // Read both ends of the primary index and of each other index on the table.
            var cleared = new Dictionary<LiteDatabase, HashSet<string>>();
            void CheckEmpty(LiteDatabase db, string name)
            {
                var rows = db.GetCollection(name);
                var keys = db.GetCollection("$indexes").Find(DbQuery.EQ("collection", name))
                    .Select(index => index["expression"].AsString).Prepend("$._id").Distinct(StringComparer.Ordinal);
                foreach (var key in keys)
                {
                    var order = BsonExpression.Create(key);
                    if (rows.Query().OrderBy(order).Limit(1).FirstOrDefault() != null
                        || rows.Query().OrderByDescending(order).Limit(1).FirstOrDefault() != null)
                        throw new System.IO.IOException($"Rows remain in {name} through {key}.");
                }
                if (!cleared.TryGetValue(db, out var tables))
                    cleared.Add(db, tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                tables.Add(name);
            }

            // An empty index need not reach every stored row. Read the file once after
            // all its clears. Ignore data pages belonging to tables that the node keeps.
            void CheckDataPages(LiteDatabase db)
            {
                if (db == null || !cleared.Remove(db, out var tables)) return;
                Attempt($"Data pages for {string.Join(", ", tables)}", () =>
                {
                    // A full dump holds on to the pages it reads. Finish each reader before
                    // opening the next. Local tables can reuse pages or grow past this boundary.
                    var last = db.GetCollection("$database").FindAll().Single()["lastPageID"];
                    if (!last.IsInt32 || last.AsInt32 < 0) throw new System.IO.IOException("Missing or invalid last page ID.");
                    // An empty index holds its first and last entry only; any more is an entry whose row is gone.
                    var entries = tables.ToDictionary(name => name, _ => 0L, StringComparer.OrdinalIgnoreCase);
                    for (long id = 0; id <= last.AsInt32; id++)
                    {
                        var query = "$dump({pageID:" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "})";
                        var page = db.GetCollection(query).FindAll().Single();
                        if (!page["pageID"].IsInt32 || page["pageID"].AsInt32 != id)
                            throw new System.IO.IOException($"Expected page {id} while checking cleared tables.");
                        var name = page["collection"].AsString;
                        if (page["pageType"].AsString == "Index" && name != null && entries.ContainsKey(name)) entries[name] += page["itemsCount"].AsInt32;
                        if (page["pageType"].AsString != "Data") continue;
                        if (!tables.Remove(name)) continue;
                        failed.Add(name);
                        Console.WriteLine($"[WipeChainDerivedState] Data pages remain in {name}.");
                    }
                    var store = DbContext.Stores().FirstOrDefault(s => ReferenceEquals(s.Db, db)).Name ?? "its store";
                    foreach (var (name, count) in entries)
                    {
                        var indexes = db.GetCollection("$indexes").Count(DbQuery.EQ("collection", name));
                        if (count <= 2L * indexes || failed.Contains(name)) continue;
                        failed.Add(name);
                        Console.WriteLine($"[WipeChainDerivedState] Index entries remain in {name}, whose rows are gone: remove the file of {store} and rebuild the state.");
                    }
                });
            }

            // A table is made anew, its indexes too, not emptied row by row: a file that lost the write of one index page can
            // keep an entry that an emptied table still reaches, where a replayed row is then refused or hidden.
            void Renew(LiteDatabase db, string name)
            {
                var indexes = db.GetCollection("$indexes").Find(DbQuery.EQ("collection", name)).Where(index => index["name"].AsString != "_id")
                    .Select(index => (Name: index["name"].AsString, Expression: index["expression"].AsString, Unique: index["unique"].AsBoolean)).ToList();
                db.DropCollection(name);
                var rows = db.GetCollection(name);
                foreach (var index in indexes) rows.EnsureIndex(index.Name, BsonExpression.Create(index.Expression), index.Unique);
            }

            void Clear(LiteDatabase db, string name, string? label = null) => Attempt(label ?? name, () =>
            {
                Renew(db, name);
                CheckEmpty(db, name);
            });

            // Leave state_trei_status in the account file. It records the stop across a restart.
            Clear(DbContext.DB_AccountStateTrei, DbContext.RSRV_ASTATE_TREI);
            Clear(DbContext.DB_WorldStateTrei, DbContext.RSRV_WSTATE_TREI);
            Attempt("SmartContractStateTrei", () =>
            {
                var db = DbContext.DB_SmartContractStateTrei;
                foreach (var name in db.GetCollectionNames().ToList())
                    Clear(db, name, $"SmartContractStateTrei.{name}");
            });
            Attempt("DecShopStateTrei", () =>
            {
                var db = DbContext.DB_DecShopStateTrei;
                foreach (var name in db.GetCollectionNames().ToList())
                    Clear(db, name, $"DecShopStateTrei.{name}");
            });
            Clear(DbContext.DB_TopicTrei, DbContext.RSRV_TOPIC_TREI);
            Clear(DbContext.DB_Vote, DbContext.RSRV_VOTE);
            Clear(DbContext.DB_Wallet, DbContext.RSRV_TOKEN_VOTE);
            Clear(DbContext.DB_DNR, DbContext.RSRV_DNR);
            Clear(DbContext.DB_DNR, DbContext.RSRV_BITCOIN_ADNR);
            Clear(DbContext.DB_Reserve, DbContext.RSRV_RESERVE_TRANSACTIONS);
            Clear(DbContext.DB_Reserve, DbContext.RSRV_RESERVE_TRANSACTIONS_CALLED_BACK);
            Clear(DbContext.DB_Reserve, ReserveRecovery.CollectionName);
            Clear(DbContext.DB_TokenizedWithdrawals, DbContext.RSRV_TOKENIZED_WITHDRAWALS);

            // Only chain records in these stores. Keep the local key shares, backups and bridge tracking.
            var beforeWithdrawals = failed.Count;
            Attempt(DbContext.RSRV_VBTC_V2_CONTRACTS, () =>
            {
                // Emptied one at a time, not made anew: a record can be long, and a drop reads them all at once. The pages check below
                // finds an index entry left behind.
                StateSnapshotService.EmptyVaultRecords(DbContext.DB_vBTC.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS));
                CheckEmpty(DbContext.DB_vBTC, DbContext.RSRV_VBTC_V2_CONTRACTS);
            });
            Clear(DbContext.DB_vBTC, DbContext.RSRV_VBTC_V2_CANCELLATIONS);
            Clear(DbContext.DB_vBTC, DbContext.RSRV_VBTC_V2_VALIDATORS);
            Clear(DbContext.DB_VBTCWithdrawalRequests, DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS);
            Clear(DbContext.DB_VBTCWithdrawalRequests, VBTCBridgeLockState.CollectionName);
            VBTCBridgeLockState.NoteChanged();
            Clear(DbContext.DB_VBTCWithdrawalRequests, VBTCBridgeBtcExitState.CollectionName);
            Clear(DbContext.DB_VBTCWithdrawalRequests, VBTCBridgeConsumedBurn.CollectionName);
            Clear(DbContext.DB_VBTCWithdrawalRequests, VBTCBridgeRefundState.CollectionName);
            CheckDataPages(DbContext.DB_vBTC);
            CheckDataPages(DbContext.DB_VBTCWithdrawalRequests);
            Attempt("vBTC checkpoint", () => DbContext.DB_vBTC.Checkpoint());
            Attempt("withdrawal checkpoint", () => DbContext.DB_VBTCWithdrawalRequests.Checkpoint());
            WithdrawalStoreWiped = failed.Count == beforeWithdrawals;

            Attempt("DB_BtcAttest", () =>
            {
                var db = DbContext.DB_BtcAttest;
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.WipeForReplay(db, name =>
                    Clear(db, name, $"DB_BtcAttest.{name}"));
            });

            // Replay inserts the commitments again. Leave the local shielded wallets intact.
            Clear(DbContext.DB_Privacy, PrivacyDbContext.PRIV_COMMITMENTS);
            Clear(DbContext.DB_Privacy, PrivacyDbContext.PRIV_NULLIFIERS);
            Clear(DbContext.DB_Privacy, PrivacyDbContext.PRIV_POOL_STATE);
            Clear(DbContext.DB_Privacy, PrivacyDbContext.PRIV_MERKLE_NODES);

            foreach (var db in cleared.Keys.ToList()) CheckDataPages(db);
            // The two markers are written only once every cleared table has been checked.
            if (failed.Count == 0)
            {
                Attempt("payment sums", () => VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.RebuildPaymentSizes(DbContext.DB_BtcAttest));
                Attempt("held coins", () => VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.RebuildHeldByKey(DbContext.DB_BtcAttest));
            }

            Attempt("AccountStateTrei checkpoint", () => DbContext.DB_AccountStateTrei.Checkpoint());
            Attempt("WorldTrei checkpoint", () => DbContext.DB_WorldStateTrei.Checkpoint());
            Attempt("SmartContractStateTrei checkpoint", () => DbContext.DB_SmartContractStateTrei.Checkpoint());
            Attempt("DecShopStateTrei checkpoint", () => DbContext.DB_DecShopStateTrei.Checkpoint());
            Attempt("TopicTrei checkpoint", () => DbContext.DB_TopicTrei.Checkpoint());
            Attempt("Vote checkpoint", () => DbContext.DB_Vote.Checkpoint());
            Attempt("DNR checkpoint", () => DbContext.DB_DNR.Checkpoint());
            Attempt("Reserve checkpoint", () => DbContext.DB_Reserve.Checkpoint());
            Attempt("Wallet checkpoint", () => DbContext.DB_Wallet.Checkpoint());
            Attempt("TokenizedWithdrawals checkpoint", () => DbContext.DB_TokenizedWithdrawals.Checkpoint());
            Attempt("DB_BtcAttest checkpoint", () => DbContext.DB_BtcAttest.Checkpoint());
            Attempt("Privacy checkpoint", () => DbContext.DB_Privacy.Checkpoint());

            if (!WithdrawalStoreWiped)
                VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.MarkNeedsStateRebuild();
            if (failed.Count != 0)
                throw new System.IO.IOException($"Could not clear chain state in {string.Join(", ", failed)}.");
        }

        /// <summary>
        /// Full chain state rebuild — wipes ALL chain-derived state databases and replays
        /// every block through StateData.UpdateTreis() (the standard commit path that handles
        /// ALL transaction types: TX, NFT, tokens, ADNR, votes, reserves, vBTC, privacy, etc.)
        /// 
        /// After replay, resyncs local wallet balances from the rebuilt AccountStateTrei and
        /// re-populates local TransactionData for wallet addresses.
        /// 
        /// Does NOT wipe user data (wallet, HD wallet, peers, config, keystore, beacon, DST).
        /// </summary>
        /// <summary>Test seam: runs right after ResetTreis wipes chain-derived state, the point a crash mid-replay leaves on disk.</summary>
        internal static Action? StateWipedForTests;

        public static async Task<bool> ResetTreis()
        {
            using var stateWork = VerifiedXCore.Services.NodeShutdown.BeginStateWork(); // an exit waits for it, and none begins on the way out
            if (stateWork == null) return false;
            using var recovery = SnapshotRestoreUtility.Recovery.TryBegin();
            if (recovery == null) return false;
            using var room = StoreRoom.ForABlock();
            // RE-ENTRANCY GUARD: If ResetTreis is already running, reject the new request.
            // This prevents the infinite wipe→replay→wipe loop that occurs when TX-validation
            // failures keep triggering ResetTreis while a previous ResetTreis is still replaying 6.6M blocks.
            if (_isResetTreisRunning)
            {
                Console.WriteLine("[ResetTreis] BLOCKED: ResetTreis is already running. Ignoring duplicate request.");
                return false;
            }

            _isResetTreisRunning = true;
            await VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.WaitUntilStoppedAsync();
            // CRITICAL FIX: Set IsResyncing to block ALL block validation during the entire
            // state rebuild. Without this, ResetTreis wipes the state trie (Step 1) but
            // ValidateBlock keeps running on incoming P2P blocks, sees empty state → 
            // "new account with no balance" → triggers MORE recovery attempts → infinite loop.
            // The state trie stays EMPTY because concurrent validation corrupts the replay.
            var wasResyncing = Globals.IsResyncing;
            var wasStopTimers = Globals.StopAllTimers;
            Globals.IsResyncing = true;
            Globals.StopAllTimers = true;
            try
            {
                Console.WriteLine("[ResetTreis] Starting full chain state rebuild...");
                Console.WriteLine("[ResetTreis] IsResyncing=true — all block validation suspended during rebuild.");

                // ═══════════════════════════════════════════════════════════════
                // STEP 1: Wipe all chain-derived state databases
                // ═══════════════════════════════════════════════════════════════
                Console.WriteLine("[ResetTreis] Step 1: Wiping chain-derived state databases...");

                // Local wallet transactions — full genesis replay rebuilds these in Step 4b.
                var transactions = TransactionData.GetAll();
                transactions.DeleteAllSafe();

                // Mempool
                try
                {
                    var mempool = TransactionData.GetPool();
                    if (mempool != null) mempool.DeleteAllSafe();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ResetTreis] Warning: Could not wipe Mempool: {ex.Message}");
                }

                // Every snapshot slot holds the state this rebuild replaces. Replay stamps rows with their
                // original block heights, so a diff cycle would never copy them into those slots; mark them
                // Invalid so the next cycles full-copy the rebuilt state and a restore cannot bring the old back.
                // Durably marked before anything is destroyed: a crash during the replay leaves a status that stops this
                // node until a rebuild completes, never the old IsSynced=true over partly rebuilt state.
                StateTreiStatusService.SetRebuildStarted();

                StateSnapshotService.InvalidateAbove(-1);

                WipeChainDerivedState();
                StateWipedForTests?.Invoke();

                DbContext.DB.Checkpoint();
                try { DbContext.DB_Mempool.Checkpoint(); } catch { }

                Console.WriteLine("[ResetTreis] Step 1 complete — all state databases wiped.");

                // ═══════════════════════════════════════════════════════════════
                // STEP 2: Reset local account balances to 0
                // ═══════════════════════════════════════════════════════════════
                Console.WriteLine("[ResetTreis] Step 2: Resetting local account balances...");
                var accounts = AccountData.GetAccounts();
                var accountList = accounts.FindAll().ToList();
                foreach (var account in accountList)
                {
                    account.Balance = 0M;
                    accounts.UpdateSafe(account);
                }

                // ═══════════════════════════════════════════════════════════════
                // STEP 3: Replay each block through UpdateTreis (the standard commit path)
                // ═══════════════════════════════════════════════════════════════
                var blockCollection = BlockchainData.GetBlocks();
                var totalBlocks = blockCollection.Count();
                Console.WriteLine($"[ResetTreis] Step 3: Replaying {totalBlocks:N0} blocks through UpdateTreis...");
                LogUtility.Log($"[ResetTreis] Step 3: Starting replay of {totalBlocks:N0} blocks.", "BlockRollbackUtility.ResetTreis");
                
                // CRITICAL: Stream blocks lazily from LiteDB ordered by height.
                // DO NOT use .FindAll().OrderBy().ToList() — that loads ALL 6.6M blocks into memory
                // at once, causing OutOfMemory or hour-long delays before the loop even starts.
                // LiteDB's Query.All("Height", Ascending) returns an IEnumerable that reads one block
                // at a time from disk, keeping memory usage flat regardless of chain length.
                int processedCount = 0;
                int failCount = 0;
                int localFaultCount = 0; // the failures caused by this node's own storage, not by the chain
                StateData.BlockStartFailedAtHeight = -1;
                var rebuildStopwatch = System.Diagnostics.Stopwatch.StartNew();

                long previousHeight = -1;
                // A rebuild that would lift a failed restore's stop must cover every height: a block missing from the
                // store leaves state that matches no chain. (Other rebuilds keep their own rule.)
                var liftsRestoreStop = SnapshotRestoreUtility.StateDestroyedByFailedRestore || StateTreiStatusService.GetStatus()?.RestoreDestroyed == true;

                foreach (var block in blockCollection.Find(LiteDB.Query.All("Height", LiteDB.Query.Ascending)))
                {
                    if (liftsRestoreStop && block.Height != previousHeight + 1) // from genesis (height 0), then every height
                    {
                        failCount++;
                        localFaultCount++;
                        ErrorLogUtility.LogError($"[ResetTreis] The block store has no block between heights {Math.Max(previousHeight, -1) + 1} and {block.Height - 1}; the failed restore's stop holds.", "BlockRollbackUtility.ResetTreis");
                    }
                    previousHeight = block.Height;

                    try
                    {
                        // UpdateTreis is the comprehensive state commit path — it handles ALL TX types:
                        // TX, NFT, tokens, ADNR, votes, topics, dec shops, reserves, vBTC V2,
                        // privacy/shielded TXs, bridge locks/unlocks, etc.
                        await StateData.UpdateTreis(block);
                        processedCount++;
                        if (StateData.LastApplyHadNodeLocalFault)
                            localFaultCount++;
                        // A block-start step that failed (see StateData.BlockStartFailedAtHeight): the rebuilt state is
                        // not the network's, and the replay is not a success.
                        if (StateData.BlockStartFailedAtHeight == block.Height)
                        {
                            failCount++;
                            ErrorLogUtility.LogError($"[ResetTreis] The block-start step of block {block.Height} failed during the replay.", "BlockRollbackUtility.ResetTreis");
                        }

                        if (!await ReserveService.SettleDue(block))
                        {
                            failCount++;
                            localFaultCount++; // Settlement reports false only for a fault of this node's storage.
                        }

                        // Progress display: log every 10,000 blocks with percentage + ETA
                        // Uses Console.WriteLine (not \r overwrite) so output is reliable on all terminals
                        if (processedCount % 10000 == 0)
                        {
                            double pct = (double)processedCount / totalBlocks * 100.0;
                            var elapsed = rebuildStopwatch.Elapsed;
                            var blocksPerSecond = processedCount / Math.Max(elapsed.TotalSeconds, 1);
                            var remainingBlocks = totalBlocks - processedCount;
                            var etaSeconds = remainingBlocks / Math.Max(blocksPerSecond, 1);
                            var eta = TimeSpan.FromSeconds(etaSeconds);

                            var progressMsg = $"[ResetTreis] Rebuilding state: {pct:F1}% ({processedCount:N0}/{totalBlocks:N0}) — " +
                                $"Elapsed: {elapsed:hh\\:mm\\:ss} — ETA: ~{eta:hh\\:mm\\:ss}";
                            Console.WriteLine(progressMsg);
                            LogUtility.Log(progressMsg, "BlockRollbackUtility.ResetTreis");
                        }
                    }
                    catch (Exception ex)
                    {
                        failCount++;
                        if (StateData.IsNodeLocalFault(ex))
                            localFaultCount++;
                        ErrorLogUtility.LogError($"[ResetTreis] Error replaying block {block.Height}: {ex.Message}", "BlockRollbackUtility.ResetTreis");
                    }
                }

                if (liftsRestoreStop && previousHeight < 0)
                {
                    failCount++;
                    ErrorLogUtility.LogError("[ResetTreis] The block store is empty; the failed restore's stop holds.", "BlockRollbackUtility.ResetTreis");
                }

                rebuildStopwatch.Stop();
                var totalTime = rebuildStopwatch.Elapsed;
                ConsoleWriterService.Output(
                    $"\r[ResetTreis] Step 3 complete — replayed {processedCount:N0} blocks ({failCount} failures) in {totalTime:hh\\:mm\\:ss}.");
                LogUtility.Log(
                    $"[ResetTreis] Step 3 complete — replayed {processedCount:N0} blocks ({failCount} failures) in {totalTime:hh\\:mm\\:ss}.",
                    "BlockRollbackUtility.ResetTreis");

                // ═══════════════════════════════════════════════════════════════
                // STEP 4: Resync local wallet from rebuilt state
                // ═══════════════════════════════════════════════════════════════
                Console.WriteLine("[ResetTreis] Step 4: Resyncing local wallet balances and transactions...");

                // 4a: Update local account balances from rebuilt AccountStateTrei
                var walletAccounts = accounts.FindAll().ToList();
                var walletAddresses = new HashSet<string>(walletAccounts.Select(a => a.Address));
                // Reserve (xRBX) wallets keep their TX history too — without this, a rebuild
                // silently dropped their local rows (incl. Reserved in-flight vBTC exits).
                var reserveWalletAccounts = ReserveAccount.GetReserveAccounts();
                if (reserveWalletAccounts != null)
                {
                    foreach (var r in reserveWalletAccounts)
                        walletAddresses.Add(r.Address);
                }

                foreach (var account in walletAccounts)
                {
                    var stateEntry = StateData.GetSpecificAccountStateTrei(account.Address);
                    if (stateEntry != null)
                    {
                        account.Balance = stateEntry.Balance;
                    }
                    else
                    {
                        account.Balance = 0M;
                    }
                    accounts.UpdateSafe(account);
                }

                // 4b: Re-populate local TransactionData for wallet addresses
                // Stream blocks lazily again — do NOT load all into memory
                if (walletAddresses.Count > 0)
                {
                    Console.WriteLine($"[ResetTreis] Step 4b: Scanning {totalBlocks:N0} blocks for wallet transactions ({walletAddresses.Count} addresses)...");
                    var txData = TransactionData.GetAll();
                    int scanCount = 0;
                    int insertedTxCount = 0;
                    var step4Stopwatch = System.Diagnostics.Stopwatch.StartNew();

                    foreach (var block in blockCollection.Find(LiteDB.Query.All("Height", LiteDB.Query.Ascending)))
                    {
                        foreach (var tx in block.Transactions)
                        {
                            bool isRelevant = walletAddresses.Contains(tx.ToAddress) || walletAddresses.Contains(tx.FromAddress);
                            if (isRelevant)
                            {
                                // A sale completion this wallet sent uses its bid, as when it was first mined.
                                if (walletAddresses.Contains(tx.FromAddress)) VerifiedXCore.Models.DST.Bid.MarkUsedByCompletion(tx);
                                var existing = txData.FindOne(x => x.Hash == tx.Hash);
                                if (existing == null)
                                {
                                    txData.InsertSafe(tx);
                                    insertedTxCount++;
                                }
                            }
                        }
                        scanCount++;
                        if (scanCount % 100000 == 0)
                        {
                            double pct = (double)scanCount / totalBlocks * 100.0;
                            Console.WriteLine($"[ResetTreis] Step 4b: Wallet TX scan {pct:F1}% ({scanCount:N0}/{totalBlocks:N0}) — found {insertedTxCount} TXs so far");
                        }
                    }

                    step4Stopwatch.Stop();
                    Console.WriteLine($"[ResetTreis] Step 4b complete — scanned {scanCount:N0} blocks, inserted {insertedTxCount} wallet TXs in {step4Stopwatch.Elapsed:hh\\:mm\\:ss}.");
                }
                else
                {
                    Console.WriteLine("[ResetTreis] Step 4b: No wallet addresses — skipping TX resync.");
                }

                // 4c: Clear mempool (already wiped in Step 1, but safety check)
                try
                {
                    var mempool = TransactionData.GetPool();
                    if (mempool != null && mempool.Count() > 0)
                    {
                        mempool.DeleteAllSafe();
                    }
                }
                catch { }

                Console.WriteLine($"[ResetTreis] Step 4 complete — wallet resynced for {walletAccounts.Count} accounts.");
                Console.WriteLine($"[ResetTreis] Full chain state rebuild COMPLETE. Processed {processedCount} blocks with {failCount} failures.");

                // ═══════════════════════════════════════════════════════════════
                // STEP 5: Write StateTreiStatus flag — this MUST be the last step.
                // If the node crashes before this point, the flag stays missing,
                // and the next startup will detect the dirty state and re-run ResetTreis.
                // ═══════════════════════════════════════════════════════════════
                BlockApplyRecord.DoneThrough(previousHeight);
                if (failCount == 0)
                {
                    StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
                    SnapshotRestoreUtility.ClearStateDestroyed();
                    VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.StoreRewrittenFromChain();
                    Console.WriteLine($"[ResetTreis] Step 5: StateTreiStatus set to SYNCED at height {Globals.LastBlock.Height}.");
                }
                else
                {
                    StateTreiStatusService.EndRebuildWithFailures($"ResetTreis completed with {failCount} block replay failures ({localFaultCount} from this node's storage).", localFaultCount > 0);
                    Console.WriteLine($"[ResetTreis] Step 5: StateTreiStatus set to FAILED ({failCount} replay errors)." +
                        (localFaultCount > 0 ? " This node's storage failed during the replay: resync the node, then run rebuildstate." : ""));
                }

                return failCount == 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ResetTreis] CRITICAL ERROR: {ex.Message}");
                Console.WriteLine($"[ResetTreis] Stack trace: {ex.StackTrace}");
                StateTreiStatusService.SetFailed($"ResetTreis exception: {ex.Message}");
                return false;
            }
            finally
            {
                _isResetTreisRunning = false;
                // Restore IsResyncing — allow block validation to resume now that state is rebuilt
                Globals.IsResyncing = wasResyncing;
                Globals.StopAllTimers = wasStopTimers;
                Console.WriteLine("[ResetTreis] IsResyncing restored — block validation can resume.");
            }
        }
    }
}
