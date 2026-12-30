using VerifiedXCore.Data;
using VerifiedXCore.Services;
using System.Threading;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// FORK-RECOVERY: Shared self-healing utility for nodes (both validators and casters)
    /// that detect they are stuck on a minority-fork block.
    /// 
    /// When a node's lastBlock hash doesn't match the network majority and the height
    /// hasn't advanced for multiple check cycles, this utility:
    /// 1. Rolls back the bad block(s)
    /// 2. Re-downloads the correct block(s) from peers
    /// 3. Resets all failure counters
    /// 
    /// This requires NO human intervention — the node heals itself automatically.
    /// </summary>
    public static class ForkRecoveryUtility
    {
        /// <summary>Tracks the last observed block height for stuck detection.</summary>
        private static long _lastObservedHeight = -1;

        /// <summary>Number of consecutive check cycles where height hasn't advanced.</summary>
        private static int _stuckCycles = 0;

        /// <summary>Prevents concurrent recovery attempts.</summary>
        private static int _recoveryInProgress; // 0 = idle, 1 = running

        /// <summary>Number of stuck cycles before triggering recovery for validators/regular nodes.
        /// This is higher than the caster threshold because the BlockHeightCheckLoop runs less frequently.</summary>
        public const int VALIDATOR_STUCK_THRESHOLD = 5;

        /// <summary>Number of blocks to roll back during recovery. Usually 1 is enough
        /// since the fork typically occurs at the tip.</summary>
        public const int ROLLBACK_DEPTH = 1;

        /// <summary>ESCALATION: Tracks consecutive failed recovery attempts.
        /// When RecoverAsync() returns false (blocks couldn't be validated after rollback+download),
        /// this counter increments. After ESCALATION_THRESHOLD failures, we skip the rollback approach
        /// and escalate to a snapshot state restore below the suspect region.</summary>
        private static int _consecutiveRecoveryFailures = 0;

        /// <summary>After this many consecutive RecoverAsync failures, escalate to full ResetTreis.</summary>
        public const int ESCALATION_THRESHOLD = 3;

        /// <summary>LOOP-BREAKER: Height of the last escalation snapshot restore. If escalation
        /// fires again near the same height, the snapshot restore "succeeded" without actually
        /// fixing sync (e.g., a fork deeper than every slot) — skip the restore and go straight
        /// to the full ResetTreis rebuild instead of restoring the same bad slot forever.</summary>
        private static long _lastEscalationRestoreHeight = -1;

        /// <summary>DOWNLOAD-PHASE: Set to true while GetAllBlocks() is running inside RecoverAsync.
        /// When true, ValidateBlock() should allow blocks through even though IsRecoveryInProgress is set,
        /// because these blocks are the ones we're downloading as part of recovery.</summary>
        private static volatile bool _isInDownloadPhase = false;

        /// <summary>Returns true when the recovery is in its download+validate phase and blocks should be allowed through.</summary>
        public static bool IsInDownloadPhase => _isInDownloadPhase;

        /// <summary>
        /// Checks if the node's block height has been stuck and peers report a higher height.
        /// Call this periodically (e.g., from BlockHeightCheckLoop).
        /// If stuck for VALIDATOR_STUCK_THRESHOLD cycles with peers ahead, triggers recovery.
        /// </summary>
        /// <param name="myHeight">Current local block height</param>
        /// <param name="peerMaxHeight">Maximum height reported by peers</param>
        /// <param name="caller">Name of the calling context for logging (e.g., "Program", "ValidatorService")</param>
        /// <returns>True if recovery was triggered, false otherwise</returns>
        public static async Task<bool> CheckAndRecoverAsync(long myHeight, long peerMaxHeight, string caller = "ForkRecovery")
        {
            // If height advanced, reset tracking
            if (_lastObservedHeight != myHeight)
            {
                _lastObservedHeight = myHeight;
                _stuckCycles = 0;
                return false;
            }

            // Height hasn't changed — increment stuck counter
            _stuckCycles++;

            // Only trigger if peers are ahead (confirming the network is progressing without us)
            bool peersAhead = peerMaxHeight > myHeight;

            if (_stuckCycles >= VALIDATOR_STUCK_THRESHOLD && peersAhead)
            {
                LogUtility.Log(
                    $"[{caller}] FORK-RECOVERY: Detected {_stuckCycles} cycles stuck at height {myHeight} " +
                    $"while peers are at {peerMaxHeight} (delta={peerMaxHeight - myHeight}). Triggering self-heal.",
                    $"{caller}.ForkRecovery");
                ConsoleWriterService.Output(
                    $"[{caller}] FORK-RECOVERY: Stuck at height {myHeight} for {_stuckCycles} cycles. " +
                    $"Peers at {peerMaxHeight}. Initiating automatic rollback + resync...");

                var recovered = await RecoverAsync(myHeight, caller);
                return recovered;
            }
            else if (_stuckCycles > 0 && _stuckCycles % 3 == 0)
            {
                // Periodic diagnostic logging
                LogUtility.Log(
                    $"[{caller}] FORK-STUCK: {_stuckCycles} cycles at height {myHeight}. " +
                    $"peersAhead={peersAhead} peerMax={peerMaxHeight} threshold={VALIDATOR_STUCK_THRESHOLD}",
                    $"{caller}.ForkRecovery");
            }

            return false;
        }

        /// <summary>
        /// Performs the actual fork recovery: rollback + resync.
        /// Can be called directly by casters or validators when they detect a fork.
        /// Thread-safe via Interlocked guard.
        /// </summary>
        /// <param name="stuckHeight">The height at which the node is stuck</param>
        /// <param name="caller">Name of the calling context for logging</param>
        /// <param name="blocksToRollback">Number of blocks to roll back (default: 1)</param>
        /// <returns>True if recovery succeeded, false otherwise</returns>
        public static async Task<bool> RecoverAsync(long stuckHeight, string caller = "ForkRecovery", int blocksToRollback = ROLLBACK_DEPTH)
        {
            if (WaitsForWithdrawalStore(caller, "FORK-RECOVERY"))
                return false;

            if (OutvotedRefusal() is { } outvoted)
            {
                LogCertifiedTipRefusal(caller, outvoted);
                return false;
            }

            var certifiedTip = CertifiedTipRefusal(Globals.LastBlock);
            if (certifiedTip != null)
            {
                LogCertifiedTipRefusal(caller, certifiedTip);
                return false;
            }

            // Its peers are ahead on a branch this node does not follow; the tip it waits at is theirs too.
            if (TermEnd.Waiting)
            {
                LogCertifiedTipRefusal(caller, "this node waits at the end of a committee's term for the block that carries the election");
                return false;
            }

            // Prevent concurrent recovery attempts
            if (Interlocked.CompareExchange(ref _recoveryInProgress, 1, 0) != 0)
            {
                LogUtility.Log(
                    $"[{caller}] FORK-RECOVERY: Recovery already in progress, skipping.",
                    $"{caller}.ForkRecovery");
                return false;
            }

            bool success = false;
            try
            {
                // Both ways this rewinds (the rollback and the snapshot restore below) remove the newest blocksToRollback
                // blocks. Checked once no validation is under way: from then on block validation drops blocks while the
                // interlock is held, so the tip cannot move.
                if (!await DrainValidationAsync())
                {
                    LogCertifiedTipRefusal(caller, "a block validation under way did not finish; nothing is rewound");
                    return false;
                }
                var crossing = ElectionCrossingRefusal(Globals.LastBlock.Height, blocksToRollback);
                if (crossing != null)
                {
                    LogCertifiedTipRefusal(caller, crossing);
                    return false;
                }

                // ═══════════════════════════════════════════════════════════════
                // ESCALATION CHECK: If we've failed recovery too many times,
                // rollback+download isn't fixing it. Escalate to a snapshot state
                // restore below the suspect region. (Automatic full rebuilds are
                // disabled — genesis replay is operator-only via 'rebuildstate'.)
                // ═══════════════════════════════════════════════════════════════
                if (_consecutiveRecoveryFailures >= ESCALATION_THRESHOLD)
                {
                    LogUtility.Log(
                        $"[{caller}] FORK-RECOVERY-ESCALATION: {_consecutiveRecoveryFailures} consecutive " +
                        $"recovery failures. Rollback+download is not fixing the issue. " +
                        $"Escalating to snapshot state restore.",
                        $"{caller}.ForkRecovery");
                    ConsoleWriterService.Output(
                        $"[{caller}] FORK-RECOVERY-ESCALATION: {_consecutiveRecoveryFailures} failed recoveries — " +
                        $"attempting snapshot state restore...");

                    _consecutiveRecoveryFailures = 0; // Reset before recovery to prevent re-triggering

                    try
                    {
                        // FAST PATH: restore state from a snapshot slot below the suspect region
                        // and replay/re-download — seconds instead of a full genesis replay.
                        // LOOP-BREAKER: if the last escalation already restored near this height
                        // and we are stuck again, snapshots can't fix this — give up loudly so
                        // the operator can intervene, instead of looping the same restore.
                        var restoreTarget = Math.Max(0, Globals.LastBlock.Height - blocksToRollback);
                        var restoreAlreadyTried = _lastEscalationRestoreHeight >= 0
                            && Math.Abs(restoreTarget - _lastEscalationRestoreHeight) <= 20;

                        var restored = !restoreAlreadyTried && await SnapshotRestoreUtility.TryRestoreAsync(restoreTarget);
                        if (restored)
                        {
                            _lastEscalationRestoreHeight = restoreTarget;
                            LogUtility.Log(
                                $"[{caller}] FORK-RECOVERY-ESCALATION: Snapshot restore SUCCEEDED at height {restoreTarget}. " +
                                $"Re-downloading tip...",
                                $"{caller}.ForkRecovery");
                            ConsoleWriterService.Output(
                                $"[{caller}] FORK-RECOVERY-ESCALATION: Snapshot restore complete at height {restoreTarget}.");

                            // Re-download the blocks above the restore point from peers.
                            BanService.UnbanAllForForkRecovery();
                            await Task.Delay(2000);
                            BlockDownloadService.RequestAbort(); await BlockDownloadService.GetAllBlocks(); // STALL-RESOLVE: yield any spinning downloader first, or we wait on its semaphore forever
                            return true;
                        }

                        // NO AUTOMATIC REBUILD: snapshot recovery is exhausted (no usable slot, or a
                        // restore near this height already ran without fixing sync). The multi-hour
                        // genesis replay is operator-only ('rebuildstate' startup argument). Keep the
                        // node up — a lightweight resync attempt may still succeed as peers correct.
                        ErrorLogUtility.LogError(
                            $"[{caller}] FORK-RECOVERY-EXHAUSTED: {_consecutiveRecoveryFailures + ESCALATION_THRESHOLD} recovery attempts " +
                            $"and snapshot restore did not resolve sync at height {Globals.LastBlock.Height}. Automatic rebuild is disabled. " +
                            $"If this node stays stuck, restart it with the 'rebuildstate' argument.",
                            $"{caller}.ForkRecovery");
                        ConsoleWriterService.Output(
                            $"[{caller}] FORK-RECOVERY: recovery attempts exhausted — if the node stays stuck, restart with 'rebuildstate'.");
                        return false;
                    }
                    catch (Exception resetEx)
                    {
                        LogUtility.Log(
                            $"[{caller}] FORK-RECOVERY-ESCALATION: Recovery threw exception: {resetEx.Message}",
                            $"{caller}.ForkRecovery");
                        return false;
                    }
                }

                LogUtility.Log(
                    $"[{caller}] FORK-RECOVERY: Initiating self-heal at height {stuckHeight}. " +
                    $"Rolling back {blocksToRollback} block(s). (Failure count: {_consecutiveRecoveryFailures}/{ESCALATION_THRESHOLD})",
                    $"{caller}.ForkRecovery");
                ConsoleWriterService.Output(
                    $"[{caller}] FORK-RECOVERY: Rolling back {blocksToRollback} block(s) from height {stuckHeight}...");

                // Manage IsResyncing at the OUTER level only.
                // Pass manageIsResyncing=false to RollbackBlocksFast so it doesn't
                // prematurely clear the flag before BlockDownloadService.GetAllBlocks() runs.
                var wasResyncing = Globals.IsResyncing;
                Globals.IsResyncing = true;

                try
                {
                    // Step 1: Capture pre-rollback state for verification
                    var preRollbackHash = Globals.LastBlock.Hash;
                    var preRollbackHeight = Globals.LastBlock.Height;

                    // Step 2: Roll back the bad block(s) using fast incremental path
                    // manageIsResyncing=false prevents RollbackBlocksFast from clearing
                    // IsResyncing in its finally block — we keep it set until all recovery
                    // steps complete.
                    var rollbackResult = await BlockRollbackUtility.RollbackBlocksFast(blocksToRollback, manageIsResyncing: false);
                    if (rollbackResult)
                    {
                        LogUtility.Log(
                            $"[{caller}] FORK-RECOVERY: Fast rollback succeeded. " +
                            $"New lastBlock height={Globals.LastBlock.Height} " +
                            $"hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                            $"{caller}.ForkRecovery");
                    }
                    else
                    {
                        LogUtility.Log(
                            $"[{caller}] FORK-RECOVERY: Rollback returned false — chain may need deeper repair.",
                            $"{caller}.ForkRecovery");
                    }

                    // FORK-FIX: Clear all non-permanent bans before attempting block downloads.
                    // During forks, validators get banned for hash mismatches, and ReleasePeer()
                    // removes them from Globals.Nodes. This leaves the node with no peers to
                    // download blocks from, causing recovery to silently fail. By clearing bans
                    // first, we allow those peers to reconnect and serve blocks.
                    LogUtility.Log(
                        $"[{caller}] FORK-RECOVERY: Clearing bans to allow peer reconnection for block downloads...",
                        $"{caller}.ForkRecovery");
                    BanService.UnbanAllForForkRecovery();

                    // Give peers a moment to reconnect after unbanning
                    await Task.Delay(2000);

                    // SOURCE-POLICY (Sep 2026, testnet 975,533): never re-download from peers that hold
                    // the very hash we just rolled back — that is how this path fetched its own block
                    // straight back ("recovery did not change chain state") three times and gave up.
                    // Survey the peers, quarantine the ones agreeing with the discarded hash, and pin
                    // the ones that disagree as the only sources. If NOBODY disagrees this is not a
                    // fork we can cross (we may well be the majority) — say so, and download from
                    // anyone so the rolled-back tip is at least restored.
                    IDisposable? sources = null;
                    try
                    {
                        var verdict = await ForkDetectionService.ProbeMajorityAsync(preRollbackHeight, preRollbackHash ?? "");
                        if (verdict.IsMinority && verdict.MajorityPeers.Count > 0)
                        {
                            sources = RecoverySourcePolicy.Hold(verdict.MajorityPeers, verdict.AgreeingPeers, replace: true);
                            await RecoverySourcePolicy.EnsureSourcesConnectedAsync();
                            LogUtility.Log(
                                $"[{caller}] FORK-RECOVERY: source policy — {verdict.MajorityPeers.Count} peer(s) hold {verdict.MajorityHash?[..Math.Min(16, verdict.MajorityHash?.Length ?? 0)]} at h={preRollbackHeight} " +
                                $"(decided by {verdict.DecidedBy}: {verdict.Differing}/{verdict.Responders}); {verdict.AgreeingPeers.Count} peer(s) holding our discarded hash are quarantined.",
                                $"{caller}.ForkRecovery");
                        }
                        else
                        {
                            LogUtility.Log(
                                $"[{caller}] FORK-RECOVERY: no peer majority disagrees with the discarded hash {preRollbackHash?[..Math.Min(16, preRollbackHash?.Length ?? 0)]} at h={preRollbackHeight} " +
                                $"({verdict.Responders} responder(s), {verdict.Differing} differing). This is NOT a crossable fork — we are likely the majority; the incoming block is the orphan. " +
                                $"Re-downloading from any peer to restore the tip.",
                                $"{caller}.ForkRecovery");
                        }
                    }
                    catch (Exception probeEx)
                    {
                        LogUtility.Log($"[{caller}] FORK-RECOVERY: source survey failed ({probeEx.Message}); downloading without a source policy.", $"{caller}.ForkRecovery");
                    }

                    // Step 3: Download the correct blocks from peers
                    // CRITICAL FIX: We must temporarily clear IsResyncing and set the download
                    // phase flag so that ValidateBlock() allows the downloaded blocks through.
                    // Without this, ValidateBlock()'s recovery guard silently drops ALL blocks
                    // because IsResyncing=true, causing recovery to fail every time.
                    LogUtility.Log(
                        $"[{caller}] FORK-RECOVERY: Downloading correct blocks from peers...",
                        $"{caller}.ForkRecovery");
                    try 
                    { 
                        // Allow block validation during download by clearing IsResyncing
                        // and signaling we're in the download phase of recovery.
                        Globals.IsResyncing = false;
                        _isInDownloadPhase = true;
                        
                        BlockDownloadService.RequestAbort(); await BlockDownloadService.GetAllBlocks(); // STALL-RESOLVE: yield any spinning downloader first, or we wait on its semaphore forever 
                        LogUtility.Log(
                            $"[{caller}] FORK-RECOVERY: Block download completed. " +
                            $"New height={Globals.LastBlock.Height}",
                            $"{caller}.ForkRecovery");
                    } 
                    catch (Exception blockDownloadEx)
                    {
                        LogUtility.Log(
                            $"[{caller}] FORK-RECOVERY: Block download failed: {blockDownloadEx.Message}. " +
                            $"This may indicate no peers available or API issues.",
                            $"{caller}.ForkRecovery");
                    }
                    finally
                    {
                        // Restore IsResyncing and clear download phase flag
                        _isInDownloadPhase = false;
                        Globals.IsResyncing = true; // Re-set until the outer finally restores it
                        sources?.Dispose(); // SOURCE-POLICY: never leak into normal sync
                    }

                    // Step 4: Reset stuck tracking
                    _lastObservedHeight = -1;
                    _stuckCycles = 0;

                    // Verify recovery actually succeeded.
                    // Check that:
                    //   a) Height has advanced past the stuck point, OR
                    //   b) Height is at the stuck point but the hash has changed (we got the correct block)
                    var postHeight = Globals.LastBlock.Height;
                    var postHash = Globals.LastBlock.Hash;

                    bool heightAdvanced = postHeight > stuckHeight;
                    bool hashChanged = postHeight >= stuckHeight && postHash != preRollbackHash;

                    success = heightAdvanced || hashChanged;

                    if (success)
                    {
                        // Recovery worked — reset failure escalation counter
                        _consecutiveRecoveryFailures = 0;
                    }
                    else
                    {
                        // Recovery failed — increment escalation counter
                        _consecutiveRecoveryFailures++;
                        LogUtility.Log(
                            $"[{caller}] FORK-RECOVERY: WARNING — recovery did not change chain state. " +
                            $"Pre: height={preRollbackHeight} hash={preRollbackHash?[..Math.Min(16, preRollbackHash?.Length ?? 0)]}. " +
                            $"Post: height={postHeight} hash={postHash?[..Math.Min(16, postHash?.Length ?? 0)]}. " +
                            $"Consecutive failures: {_consecutiveRecoveryFailures}/{ESCALATION_THRESHOLD}. " +
                            $"Will escalate to ResetTreis after {ESCALATION_THRESHOLD} failures.",
                            $"{caller}.ForkRecovery");
                        // Don't reset stuck tracking if recovery didn't actually help —
                        // let the next cycle detect the stuck state and retry.
                        _lastObservedHeight = postHeight;
                        _stuckCycles = 0; // Reset to avoid immediate re-trigger but will accumulate again
                    }

                    LogUtility.Log(
                        $"[{caller}] FORK-RECOVERY: Self-heal {(success ? "COMPLETE" : "PARTIAL")}. " +
                        $"New lastBlock height={Globals.LastBlock.Height} " +
                        $"hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}. " +
                        $"Previous stuck height was {stuckHeight}.",
                        $"{caller}.ForkRecovery");
                    ConsoleWriterService.Output(
                        $"[{caller}] FORK-RECOVERY: Self-heal {(success ? "complete" : "partial")}. " +
                        $"Now at height {Globals.LastBlock.Height}.");
                }
                finally
                {
                    // Restore resyncing flag only after ALL recovery steps complete
                    Globals.IsResyncing = wasResyncing;
                }
            }
            catch (Exception ex)
            {
                LogUtility.Log(
                    $"[{caller}] FORK-RECOVERY: Exception during recovery: {ex.Message}",
                    $"{caller}.ForkRecovery");
                // Increment failure counter on exception too
                _consecutiveRecoveryFailures++;
                // Reset stuck tracking even on failure so we don't immediately retry
                _stuckCycles = 0;
            }
            finally
            {
                _isInDownloadPhase = false; // Safety: ensure download phase is always cleared
                Interlocked.Exchange(ref _recoveryInProgress, 0);
            }

            return success;
        }

        /// <summary>
        /// Wave 5: bounded reorg onto a winning branch chosen by ForkChoiceUtility.
        /// Shares the SAME single-flight interlock as RecoverAsync — exactly one rollback
        /// writer can run at any instant. Depth is hard-capped at MAX_REORG_DEPTH; the
        /// fast-rollback path escalates internally to snapshot restore for non-trivial TX
        /// content. NEVER triggers a genesis rebuild (owner invariant).
        /// </summary>
        /// <param name="knownBlock">The block at the divergence height when the caller already holds it (a pushed fork
        /// correction); otherwise it is fetched from <paramref name="sourceIP"/>.</param>
        public static async Task<bool> ReorgToBranchAsync(long divergenceHeight, string expectedHash, string sourceIP, string caller = "ForkChoice", Models.Block? knownBlock = null)
        {
            var myHeight = Globals.LastBlock.Height;
            var depth = (int)(myHeight - divergenceHeight + 1);
            if (depth < 1 || depth > ForkChoiceUtility.MAX_REORG_DEPTH)
            {
                LogUtility.Log(
                    $"[{caller}] REORG-REFUSED: depth {depth} outside bound 1..{ForkChoiceUtility.MAX_REORG_DEPTH} (divergence {divergenceHeight}, tip {myHeight}).",
                    $"{caller}.Reorg");
                return false;
            }

            if (WaitsForWithdrawalStore(caller, "REORG"))
                return false;

            if (OutvotedRefusal() is { } outvoted)
            {
                LogCertifiedTipRefusal(caller, outvoted);
                return false;
            }

            if (Interlocked.CompareExchange(ref _recoveryInProgress, 1, 0) != 0)
            {
                LogUtility.Log($"[{caller}] REORG: recovery already in progress, skipping.", $"{caller}.Reorg");
                return false;
            }

            var success = false;
            try
            {
                LogUtility.Log(
                    $"[{caller}] REORG: rolling back {depth} block(s) to adopt branch at h={divergenceHeight} (expected {expectedHash[..Math.Min(16, expectedHash.Length)]}…) from {sourceIP}.",
                    $"{caller}.Reorg");
                ConsoleWriterService.Output($"[{caller}] REORG: rolling back {depth} block(s), adopting winning branch…");

                if (knownBlock == null && RecoverySourcePolicy.IsActive)
                    await RecoverySourcePolicy.EnsureSourcesConnectedAsync();
                var prefetched = knownBlock ?? await TryFetchBeforeRollbackAsync(sourceIP, divergenceHeight);
                var refusal = ReplacementRefusal(prefetched, divergenceHeight, expectedHash);
                if (refusal != null)
                {
                    LogUtility.Log($"[{caller}] REORG-REFUSED before rollback: {refusal}", $"{caller}.Reorg");
                    _consecutiveRecoveryFailures++;
                    return false;
                }
                var crossing = await ReorgCrossingRefusalAsync(divergenceHeight, prefetched!);
                if (crossing != null)
                {
                    LogUtility.Log($"[{caller}] REORG-REFUSED before rollback: {crossing}", $"{caller}.Reorg");
                    return false;
                }
                // A validation that was under way may have added a block: the rollback reaches the divergence from the tip now.
                depth = (int)(Globals.LastBlock.Height - divergenceHeight + 1);
                if (depth < 1 || depth > ForkChoiceUtility.MAX_REORG_DEPTH)
                {
                    LogUtility.Log($"[{caller}] REORG-REFUSED: depth {depth} outside bound 1..{ForkChoiceUtility.MAX_REORG_DEPTH} once validation under way was done (divergence {divergenceHeight}, tip {Globals.LastBlock.Height}).", $"{caller}.Reorg");
                    return false;
                }

                var wasResyncing = Globals.IsResyncing;
                Globals.IsResyncing = true;
                try
                {
                    var rolledBack = await BlockRollbackUtility.RollbackBlocksFast(depth, manageIsResyncing: false);
                    if (!rolledBack)
                    {
                        LogUtility.Log($"[{caller}] REORG: rollback failed (no usable snapshot for non-trivial TXs?) — aborting, chain unchanged.", $"{caller}.Reorg");
                        _consecutiveRecoveryFailures++;
                        return false;
                    }

                    // Fetch + apply the winning block at the divergence height, then catch up.
                    Globals.IsResyncing = false;
                    _isInDownloadPhase = true;
                    try
                    {
                        // STALL-RESOLVE: make sure we can actually reach a majority source over P2P
                        // and that peers holding our losing hash are disconnected (policy set by caller).
                        if (RecoverySourcePolicy.IsActive)
                            await RecoverySourcePolicy.EnsureSourcesConnectedAsync();

                        var winningBlock = prefetched ?? await FetchCommittedBlockAsync(sourceIP, divergenceHeight);

                        // Full consensus validation — header, proof, signature, every TX — same as a live block.
                        if (winningBlock != null && winningBlock.Hash == expectedHash && winningBlock.Height == divergenceHeight)
                        {
                            DropApprovalOtherThan(divergenceHeight, expectedHash);
                            ApproveIfCertified(winningBlock);
                            await BlockValidatorService.ValidateBlock(winningBlock, false, false, false);
                        }

                        BanService.UnbanAllForForkRecovery();
                        await Task.Delay(2000);
                        BlockDownloadService.RequestAbort(); await BlockDownloadService.GetAllBlocks(); // STALL-RESOLVE: yield any spinning downloader first, or we wait on its semaphore forever
                    }
                    finally
                    {
                        _isInDownloadPhase = false;
                        Globals.IsResyncing = true;
                    }

                    // Post-condition: our hash at the divergence height must now be the expected one.
                    var adopted = divergenceHeight == Globals.LastBlock.Height
                        ? Globals.LastBlock.Hash
                        : Data.BlockchainData.GetBlockByHeight(divergenceHeight)?.Hash;
                    success = string.Equals(adopted, expectedHash, StringComparison.Ordinal);

                    if (success)
                    {
                        _consecutiveRecoveryFailures = 0;
                        LogUtility.Log($"[{caller}] REORG COMPLETE: h={divergenceHeight} now {expectedHash[..Math.Min(16, expectedHash.Length)]}…, tip={Globals.LastBlock.Height}.", $"{caller}.Reorg");
                        ConsoleWriterService.Output($"[{caller}] REORG complete — now at height {Globals.LastBlock.Height} on the winning branch.");
                    }
                    else
                    {
                        // Re-downloaded the losing branch again (minority peers answered first);
                        // feeds the escalation ladder — the next detection cycle retries.
                        _consecutiveRecoveryFailures++;
                        LogUtility.Log(
                            $"[{caller}] REORG INCOMPLETE: h={divergenceHeight} is {adopted?[..Math.Min(16, adopted?.Length ?? 0)]} not the expected hash. Failures {_consecutiveRecoveryFailures}/{ESCALATION_THRESHOLD}.",
                            $"{caller}.Reorg");
                    }
                }
                finally
                {
                    Globals.IsResyncing = wasResyncing;
                }
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[{caller}] REORG: exception — {ex.Message}", $"{caller}.Reorg");
                _consecutiveRecoveryFailures++;
            }
            finally
            {
                _isInDownloadPhase = false;
                Interlocked.Exchange(ref _recoveryInProgress, 0);
            }

            return success;
        }

        /// <summary>
        /// STALL-RESOLVE: reorg onto a majority branch whose divergence is DEEPER than
        /// MAX_REORG_DEPTH. Restores the nearest anchor-verified snapshot slot at or below
        /// divergence−1 (heights below the divergence are common with the majority, so the
        /// verified picker accepts them), which also drops our blocks above the target, then
        /// fetches the winning block and redownloads the rest — ONLY from majority sources when
        /// RecoverySourcePolicy is active. Falls back to a fast block rollback when no slot is
        /// usable and the depth is modest. Never triggers a genesis rebuild; a failed attempt
        /// simply returns false and the detector retries on its backoff.
        /// Every adopted block runs the full ValidateBlock consensus path.
        /// </summary>
        /// <param name="replacement">The block to take at the divergence when the caller has it; fetched from the source otherwise.</param>
        /// <param name="download">False when the caller brings the blocks above it itself: the sources are neither connected to nor waited for.</param>
        public static async Task<bool> DeepReorgAsync(long divergenceHeight, string expectedHash, string sourceIP, string caller = "StallResolve", Models.Block? replacement = null, bool download = true)
        {
            const int MAX_FALLBACK_ROLLBACK = 500;

            var myHeight = Globals.LastBlock.Height;
            var depth = myHeight - divergenceHeight + 1;
            if (depth < 1 || divergenceHeight < 1)
            {
                LogUtility.Log($"[{caller}] DEEP-REORG-REFUSED: invalid depth {depth} (divergence {divergenceHeight}, tip {myHeight}).", $"{caller}.DeepReorg");
                return false;
            }

            if (WaitsForWithdrawalStore(caller, "DEEP-REORG"))
                return false;

            if (OutvotedRefusal() is { } outvoted)
            {
                LogCertifiedTipRefusal(caller, outvoted);
                return false;
            }

            if (Interlocked.CompareExchange(ref _recoveryInProgress, 1, 0) != 0)
            {
                LogUtility.Log($"[{caller}] DEEP-REORG: recovery already in progress, skipping.", $"{caller}.DeepReorg");
                return false;
            }

            var success = false;
            try
            {
                var target = divergenceHeight - 1;
                LogUtility.Log(
                    $"[{caller}] DEEP-REORG: divergence h={divergenceHeight} is {depth} blocks below tip {myHeight} (> {ForkChoiceUtility.MAX_REORG_DEPTH}). Restoring anchor snapshot at/below {target}, then redownloading from majority sources ({sourceIP} + {RecoverySourcePolicy.AllowedCount - 1} more).",
                    $"{caller}.DeepReorg");
                ConsoleWriterService.Output($"[{caller}] DEEP-REORG: fork is {depth} blocks deep — restoring snapshot below height {divergenceHeight} and resyncing from the majority…");

                if (download && RecoverySourcePolicy.IsActive)
                    await RecoverySourcePolicy.EnsureSourcesConnectedAsync();
                var prefetched = replacement ?? await TryFetchBeforeRollbackAsync(sourceIP, divergenceHeight);
                var refusal = ReplacementRefusal(prefetched, divergenceHeight, expectedHash);
                if (refusal != null)
                {
                    LogUtility.Log($"[{caller}] DEEP-REORG-REFUSED before the restore: {refusal}", $"{caller}.DeepReorg");
                    _consecutiveRecoveryFailures++;
                    return false;
                }
                var crossing = await ReorgCrossingRefusalAsync(divergenceHeight, prefetched!);
                if (crossing != null)
                {
                    LogUtility.Log($"[{caller}] DEEP-REORG-REFUSED before the restore: {crossing}", $"{caller}.DeepReorg");
                    return false;
                }
                depth = Globals.LastBlock.Height - divergenceHeight + 1; // a validation that was under way may have added a block

                var wasResyncing = Globals.IsResyncing;
                var wasStopTimers = Globals.StopAllTimers;
                Globals.IsResyncing = true;
                Globals.StopAllTimers = true;
                try
                {
                    var rewound = await SnapshotRestoreUtility.TryRestoreAsync(target, manageFlags: false);
                    if (!rewound)
                    {
                        // A restore that failed after wiping the state, or one that already rewound the chain to the target,
                        // leaves nothing a further rollback could fix: it would only cut the chain below the target.
                        if (depth <= MAX_FALLBACK_ROLLBACK && !SnapshotRestoreUtility.StateDestroyedByFailedRestore && Globals.LastBlock.Height > target)
                        {
                            LogUtility.Log($"[{caller}] DEEP-REORG: no usable snapshot slot at/below {target} — falling back to fast rollback of {depth} block(s).", $"{caller}.DeepReorg");
                            rewound = await BlockRollbackUtility.RollbackBlocksFast((int)depth, manageIsResyncing: false);
                        }
                        if (!rewound)
                        {
                            _consecutiveRecoveryFailures++;
                            LogUtility.Log(SnapshotRestoreUtility.StateDestroyedByFailedRestore
                                ? $"[{caller}] DEEP-REORG: the snapshot restore to {target} failed after wiping the state; block validation is stopped. Restart with 'rebuildstate'."
                                : $"[{caller}] DEEP-REORG: could not rewind below the divergence (no snapshot slot, rollback unavailable). Chain unchanged — will retry.", $"{caller}.DeepReorg");
                            return false;
                        }
                    }

                    Globals.StopAllTimers = wasStopTimers;
                    Globals.IsResyncing = false;
                    _isInDownloadPhase = true;
                    try
                    {
                        if (download && RecoverySourcePolicy.IsActive)
                            await RecoverySourcePolicy.EnsureSourcesConnectedAsync();

                        if (Globals.LastBlock.Height == divergenceHeight - 1)
                        {
                            var winningBlock = prefetched ?? await FetchCommittedBlockAsync(sourceIP, divergenceHeight);
                            if (winningBlock != null && winningBlock.Hash == expectedHash && winningBlock.Height == divergenceHeight)
                            {
                                DropApprovalOtherThan(divergenceHeight, expectedHash);
                                ApproveIfCertified(winningBlock);
                                await BlockValidatorService.ValidateBlock(winningBlock, false, false, false);
                            }
                        }

                        if (download)
                        {
                            BanService.UnbanAllForForkRecovery();
                            await Task.Delay(2000);
                            BlockDownloadService.RequestAbort(); await BlockDownloadService.GetAllBlocks(); // STALL-RESOLVE: yield any spinning downloader first, or we wait on its semaphore forever
                        }
                    }
                    finally
                    {
                        _isInDownloadPhase = false;
                        Globals.IsResyncing = true;
                    }

                    var adopted = divergenceHeight == Globals.LastBlock.Height
                        ? Globals.LastBlock.Hash
                        : Data.BlockchainData.GetBlockByHeight(divergenceHeight)?.Hash;
                    success = string.Equals(adopted, expectedHash, StringComparison.Ordinal);

                    if (success)
                    {
                        _consecutiveRecoveryFailures = 0;
                        LogUtility.Log($"[{caller}] DEEP-REORG COMPLETE: h={divergenceHeight} now {expectedHash[..Math.Min(16, expectedHash.Length)]}…, tip={Globals.LastBlock.Height}.", $"{caller}.DeepReorg");
                        ConsoleWriterService.Output($"[{caller}] DEEP-REORG complete — now at height {Globals.LastBlock.Height} on the majority branch.");
                    }
                    else
                    {
                        _consecutiveRecoveryFailures++;
                        LogUtility.Log(
                            $"[{caller}] DEEP-REORG INCOMPLETE: h={divergenceHeight} is {adopted?[..Math.Min(16, adopted?.Length ?? 0)]} not the expected hash (tip now {Globals.LastBlock.Height}). Will retry.",
                            $"{caller}.DeepReorg");
                    }
                }
                finally
                {
                    Globals.IsResyncing = wasResyncing;
                    Globals.StopAllTimers = wasStopTimers;
                }
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[{caller}] DEEP-REORG: exception — {ex.Message}", $"{caller}.DeepReorg");
                _consecutiveRecoveryFailures++;
            }
            finally
            {
                _isInDownloadPhase = false;
                Interlocked.Exchange(ref _recoveryInProgress, 0);
            }

            return success;
        }

        /// <summary>
        /// Takes this node's chain back to the last block of a committee's term that the electors ended (TermEnd): the blocks
        /// from the end on are the ended committee's. With the guards of <see cref="DeepReorgAsync"/>, and nothing
        /// downloaded: the block that carries the election may not be made yet. False when nothing was taken back.
        /// </summary>
        internal static async Task<bool> RewindToTermEndAsync(TermEndOrder order)
        {
            const string caller = "TermEnd";
            var target = order.EndsAt - 1;
            if (WaitsForWithdrawalStore(caller, "TERM-END")) return false;
            if (OutvotedRefusal() is { } outvoted) { LogCertifiedTipRefusal(caller, outvoted); return false; }
            if (Interlocked.CompareExchange(ref _recoveryInProgress, 1, 0) != 0) return false;
            try
            {
                if (!await DrainValidationAsync())
                {
                    LogCertifiedTipRefusal(caller, "a block validation under way did not finish; nothing is rewound");
                    return false;
                }
                // Read again once nothing more is added: the order may stand no longer.
                var tip = Globals.LastBlock.Height;
                if (tip <= target || TermEnd.Standing()?.EndsAt != order.EndsAt) return false;
                if (ForkDetectionService.CrossingRefusalAt(order.EndsAt, tip, null) is { } crossing) { LogCertifiedTipRefusal(caller, crossing); return false; }

                LogUtility.Log($"[{caller}] taking back {tip - target} block(s) of a committee whose term ended before block {order.EndsAt}.", $"{caller}.Rewind");
                ConsoleWriterService.Output($"[{caller}] Taking back {tip - target} block(s): the electors ended the committee's term before block {order.EndsAt}.");
                var (wasResyncing, wasStopTimers) = (Globals.IsResyncing, Globals.StopAllTimers);
                Globals.IsResyncing = Globals.StopAllTimers = true;
                try
                {
                    // The one way back once votes finalize blocks. StateSnapshotService keeps a slot that covers it.
                    var rewound = await SnapshotRestoreUtility.TryRestoreAsync(target, manageFlags: false);
                    LogUtility.Log($"[{caller}] {(rewound ? "taken back" : "NOT taken back")}: tip {Globals.LastBlock.Height}.", $"{caller}.Rewind");
                    return rewound;
                }
                finally { (Globals.IsResyncing, Globals.StopAllTimers) = (wasResyncing, wasStopTimers); }
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[{caller}] rewind: exception — {ex.Message}", $"{caller}.Rewind");
                return false;
            }
            finally { Interlocked.Exchange(ref _recoveryInProgress, 0); }
        }

        /// <summary>
        /// Single committed-block fetch. Tries the validator API GetBlock first (unwindowed on
        /// upgraded nodes), then falls back to the P2P SendBlock path, which has never been
        /// windowed — so a freshly upgraded stranded node can pull the divergence block from a
        /// NOT-yet-upgraded majority peer. The P2P fallback uses the P2P link to that IP when we
        /// hold one, otherwise any connected peer the recovery source policy allows.
        /// </summary>
        /// <summary>
        /// Why the reorg must not start, checked before anything is rolled back or restored; null when the replacement is
        /// in hand and intact. The source must serve the expected block (its height and hash): a reorg the source cannot back
        /// with that block is not started, and the recovery tries again on its next attempt. The block must hash to its own
        /// hash, its transactions must match its header, and each must be intact (ForkCorrectionService.TransactionIntegrityError).
        /// </summary>
        internal static string? ReplacementRefusal(Models.Block? replacement, long height, string expectedHash)
        {
            if (replacement == null)
                return $"the block at {height} could not be fetched from the source.";
            if (replacement.Height != height || replacement.Hash != expectedHash)
                return $"the source served another block than the expected one at {height}.";
            if (replacement.GetBlockHash() != replacement.Hash)
                return $"the block at {height} does not hash to its hash.";
            if (replacement.Height > 0 && !SignatureService.VerifySignature(replacement.Validator, replacement.Hash, replacement.ValidatorSignature))
                return $"the block at {height} does not carry its producer's signature.";
            if (height >= Globals.CertEnforceHeight && !Services.ForkCorrectionService.HasValidCertificate(replacement))
                return $"the block at {height} carries no valid committee certificate.";
            if (replacement.Transactions == null || replacement.NumOfTx != replacement.Transactions.Count
                || replacement.MerkleRootOf() != replacement.MerkleRoot)
                return $"the block at {height} carries transactions its header does not.";
            var txError = Services.ForkCorrectionService.TransactionIntegrityError(replacement);
            return txError == null ? null : $"the block at {height}: {txError}";
        }

        /// <summary>
        /// After a caster rolls back its own block at <paramref name="height"/>: an approval that named that block is
        /// dropped, so the replacement is judged as any block at the live tip without an agreement (it needs a valid
        /// certificate) instead of being refused against the block just removed. An approval of another hash stays.
        /// </summary>
        /// <summary>
        /// In a reorg onto the expected block at <paramref name="height"/>: an approval of another hash there named a block
        /// the reorg replaced, and is dropped so the expected block is judged without it (with or without a certificate).
        /// </summary>
        /// <summary>
        /// Why a blind self-heal (roll the tip back, download it again) must not run, or null. A tip carrying a valid
        /// committee certificate was agreed and signed by a quorum, and a self-heal does not roll it back. Mainnet 7,562,232
        /// (23 October 2026): a caster's self-heal rolled its certified block back again and again on a "majority" of
        /// uncommitted drafts, re-adopting it each time, and the chain stood still. A competing block that is certified
        /// too means two certificates at one height: fork choice (ForkDetectionService) weighs them and reorgs through
        /// the shared bounded reorg, which this does not stop.
        /// </summary>
        internal static string? CertifiedTipRefusal(Models.Block? tip)
        {
            if (tip == null || string.IsNullOrEmpty(tip.Hash) || tip.Height <= 0)
                return null;
            var stored = tip.ConsensusCertificate != null ? tip : BlockchainData.GetBlockByHeight(tip.Height);
            if (stored == null || stored.Hash != tip.Hash || !Services.ForkCorrectionService.HasValidCertificate(stored))
                return null;
            return $"tip {tip.Height} {tip.Hash[..Math.Min(16, tip.Hash.Length)]} carries a valid committee certificate; a self-heal does not roll it back (fork choice weighs a certified competitor)";
        }

        /// <summary>
        /// Why no self-heal, reorg or snapshot restore runs on its own, or null: this node was outvoted on the slashing digest
        /// (slashing design v1 §8). Its tip is the chain's (a quorum signed the next block on it); its slashing state is not.
        /// Rewinding blocks repairs nothing there and a restore it chose itself would clear the mark without the operator, so
        /// the node stays where it is, logs, and waits for a rebuild or a restore.
        /// </summary>
        internal static string? OutvotedRefusal() =>
            Services.StateTreiStatusService.SlashDigestOutvoted() is { } outvoted
                ? $"this node was outvoted on the slashing digest ({outvoted}); nothing is rolled back or restored until the operator rebuilds the state or restores a snapshot"
                : null;

        /// <summary>
        /// Why a self-heal that rewinds the newest <paramref name="blocks"/> blocks (a rollback, or a snapshot restore below
        /// them) must not, or null: it would cross a ratified election record this chain is under. Fork choice refuses that
        /// reorg unless the other branch carries a record that outranks it (ForkDetectionService.CrossingRefusalAt). A
        /// self-heal has no replacement in hand, so nothing outranks the record, and the node stays where it is.
        /// </summary>
        internal static string? ElectionCrossingRefusal(long tipHeight, long blocks) =>
            blocks < 1 ? null : ForkDetectionService.CrossingRefusalAt(tipHeight - blocks + 1, tipHeight, null);

        /// <summary>
        /// Why a reorg onto <paramref name="replacement"/> at <paramref name="divergenceHeight"/> must not rewind, or null: the
        /// rule fork choice applies (ForkDetectionService.CrossingRefusalAt), here at the shared reorg itself so a caller
        /// that is not fork choice (a pushed fork correction) is held to it too. Read with the interlock held and once a
        /// block validation under way is done, so the tip judged is the tip rewound.
        /// </summary>
        private static async Task<string?> ReorgCrossingRefusalAsync(long divergenceHeight, Models.Block replacement)
        {
            if (!await DrainValidationAsync())
                return "a block validation under way did not finish; nothing is rewound";
            return ForkDetectionService.CrossingRefusalAt(divergenceHeight, Globals.LastBlock.Height, replacement);
        }

        /// <summary>How long a rewind waits for a block validation already under way.</summary>
        internal static int ValidationDrainTimeoutMs = 30_000;

        /// <summary>
        /// Called with the recovery interlock held, before the tip a rewind removes is read. A block validation that took
        /// the validation lock before the interlock was taken is past its recovery guard and may still commit a block (one
        /// an election takes effect at, too); this waits for it. A validation that takes the lock later sees the interlock
        /// and drops its block. False when the one under way does not finish in time: the caller then rewinds nothing.
        /// </summary>
        internal static async Task<bool> DrainValidationAsync()
        {
            if (!await BlockValidatorService.ValidateBlockSemaphore.WaitAsync(ValidationDrainTimeoutMs))
                return false;
            BlockValidatorService.ValidateBlockSemaphore.Release();
            return true;
        }

        private static long _lastCertifiedTipRefusalLog;

        /// <summary>Logs a refusal at most every 30 s: the stuck-round loops ask again every round.</summary>
        internal static void LogCertifiedTipRefusal(string caller, string refusal)
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastCertifiedTipRefusalLog) < 30_000)
                return;
            Interlocked.Exchange(ref _lastCertifiedTipRefusalLog, now);
            LogUtility.Log($"[{caller}] FORK-RECOVERY: refused — {refusal}.", $"{caller}.ForkRecovery");
            CasterLogUtility.Log($"[{caller}] FORK-RECOVERY: refused — {refusal}.", "FORK-RECOVERY");
        }

        internal static void DropApprovalOtherThan(long height, string expectedHash)
        {
            if (Globals.CasterApprovedBlockHashDict.TryGetValue(height, out var approved) && approved != expectedHash)
                Globals.CasterApprovedBlockHashDict.TryRemove(height, out _);
        }

        internal static void DropApprovalOfRolledBack(long height, string? rolledBackHash)
        {
            if (!string.IsNullOrEmpty(rolledBackHash)
                && Globals.CasterApprovedBlockHashDict.TryGetValue(height, out var approved) && approved == rolledBackHash)
                Globals.CasterApprovedBlockHashDict.TryRemove(height, out _);
        }

        private static async Task<Models.Block?> TryFetchBeforeRollbackAsync(string sourceIP, long height)
        {
            try { return await FetchCommittedBlockAsync(sourceIP, height); }
            catch (Exception ex)
            {
                LogUtility.Log($"[ForkRecovery] Could not fetch the block at {height} from {sourceIP} before rolling back: {ex.Message}", "ForkRecoveryUtility");
                return null;
            }
        }

        /// <summary>
        /// A certified replacement is the committee's approval for its height, as for a fork correction: without this a
        /// caster refused it against the approval it still held for the block the reorg replaced.
        /// </summary>
        internal static void ApproveIfCertified(Models.Block replacement)
        {
            // Only a block that is its own hash (exactly, as computed) and carries its producer's signature: the approval
            // stored here is what every later block at the height is held to.
            if (replacement.GetBlockHash() != replacement.Hash)
                return;
            if (replacement.Height > 0 && !SignatureService.VerifySignature(replacement.Validator, replacement.Hash, replacement.ValidatorSignature))
                return;
            if (Services.ForkCorrectionService.HasValidCertificate(replacement))
                Services.ForkCorrectionService.ApproveCertified(replacement);
        }

        public static async Task<Models.Block?> FetchCommittedBlockAsync(string ip, long height)
        {
            try
            {
                var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetBlock/{height}";
                var body = await NodeHttp.GetForShortReplyAsync(uri, default, TimeSpan.FromSeconds(5), NodeHttp.MaxBlockAnswerBytes);
                // Judged as text before any of it is built, as the other blocks peers serve are.
                if (!string.IsNullOrEmpty(body) && body != "0" && ProofUtility.ServedBlockRefusal(body) == null)
                {
                    var b = Newtonsoft.Json.JsonConvert.DeserializeObject<Models.Block>(body, JsonSecurityHelper.PeerObjectSettings);
                    if (b != null && b.Height == height) return b;
                }
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[ForkRecovery] Could not read the block at {height} from the validator API ({ex.GetType().Name}). Trying peers.", "ForkRecovery");
            }

            try
            {
                var want = RecoverySourcePolicy.Normalize(ip);
                var candidates = Globals.Nodes.Values
                    .Where(n => n.IsConnected)
                    .OrderByDescending(n => RecoverySourcePolicy.Normalize(n.NodeIP) == want)
                    .ThenByDescending(n => n.NodeHeight)
                    .Where(n => RecoverySourcePolicy.Normalize(n.NodeIP) == want || RecoverySourcePolicy.IsEligible(n))
                    .Take(3)
                    .ToList();
                foreach (var node in candidates)
                {
                    var b = await P2P.P2PClient.GetBlock(height, node);
                    if (b != null && b.Height == height)
                    {
                        LogUtility.Log($"[ForkRecovery] Fetched block {height} over P2P from {node.NodeIP} (validator API fetch from {ip} unavailable — peer likely not upgraded).", "ForkRecovery");
                        return b;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// STALL-RESOLVE: clears the escalation ladder (failure count + loop-breaker height) after
        /// a successful majority reorg so an old "exhausted" state can never block future recovery.
        /// </summary>
        public static void ResetEscalation()
        {
            _consecutiveRecoveryFailures = 0;
            _lastEscalationRestoreHeight = -1;
            ResetTracking();
        }

        /// <summary>
        /// Resets all tracking state. Called after a successful block commit
        /// to ensure the stuck counter doesn't carry over from a previous stall.
        /// </summary>
        public static void ResetTracking()
        {
            _lastObservedHeight = -1;
            _stuckCycles = 0;
        }

        /// <summary>
        /// Returns true if a recovery operation is currently in progress.
        /// </summary>
        public static bool IsRecoveryInProgress => Volatile.Read(ref _recoveryInProgress) != 0;

        /// <summary>
        /// While this node's withdrawal store is being rebuilt or left unfinished, block validation holds every block
        /// (BlockValidatorService.ValidateBlock), so the node falls behind on purpose. Recovering then would roll back or
        /// restore under the rebuild and stop it, over and over: recovery waits until the store is whole.
        /// </summary>
        private static bool WaitsForWithdrawalStore(string caller, string what)
        {
            if (!VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsRunning) return false;
            LogUtility.Log($"[{caller}] {what}: the withdrawal store is being rebuilt (blocks are held until it is whole); recovery waits.", $"{caller}.ForkRecovery");
            return true;
        }
        internal static void SetRecoveryInProgressForTests(bool running) => Interlocked.Exchange(ref _recoveryInProgress, running ? 1 : 0);

        /// <summary>
        /// For a rollback writer outside this class (the caster's self-heal): takes the interlock RecoverAsync,
        /// ReorgToBranchAsync and DeepReorgAsync hold, so no two of them roll the same tip block back. False: another holds it.
        /// </summary>
        internal static bool TryEnterRecovery() => Interlocked.CompareExchange(ref _recoveryInProgress, 1, 0) == 0;
        internal static void ExitRecovery() => Interlocked.Exchange(ref _recoveryInProgress, 0);
    }
}
