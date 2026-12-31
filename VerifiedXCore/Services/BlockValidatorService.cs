using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Nodes;
using VerifiedXCore.P2P;
using VerifiedXCore.Privacy;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Security.Principal;
using System.Text;

namespace VerifiedXCore.Services
{
    public class BlockValidatorService
    {
        /// <summary>Rate-limits "block rejected" log messages — one log per validator:height combo.</summary>
        private static readonly ConcurrentDictionary<string, bool> _blockRejectionLog = new();
        public static SemaphoreSlim ValidateBlocksSemaphore = new SemaphoreSlim(1, 1);
        public static SemaphoreSlim ValidateBlockSemaphore = new SemaphoreSlim(1, 1);
        // Peers ask for every turn. Read flags only, never the withdrawal store's unfinished marker.
        // During the download phase of fork recovery, blocks must be allowed through. These are the
        // blocks downloaded to replace the rolled-back ones. IsInDownloadPhase signals that GetAllBlocks()
        // is running inside RecoverAsync() and those blocks should be validated normally.
        private static bool RecoveryHoldsBlocks =>
            BlockRollbackUtility.IsResetTreisRunning || SnapshotRestoreUtility.IsRestoreRunning ||
            Bitcoin.Services.VBTCWithdrawalStoreRebuildService.RewritingStore ||
            ((Globals.IsResyncing || ForkRecoveryUtility.IsRecoveryInProgress) && !ForkRecoveryUtility.IsInDownloadPhase);

        /// <summary>Whether a block is being judged now, or waits its turn at the lock.</summary>
        internal static bool JudgingABlock => ValidateBlocksSemaphore.CurrentCount == 0 || ValidateBlockSemaphore.CurrentCount == 0;
        internal static bool BlockUnderWay => RecoveryHoldsBlocks || StagedBlockArrival.Waiting ||
            (ValidateBlockSemaphore.CurrentCount == 0 && StagedBlockArrival.LockCounts);

        private static readonly object CheckpointBeforeBlock = new();
        private static bool _inCheckpointBeforeBlock, _lockKeptForExit;

        /// <summary>
        /// For an exit: the block lock, held to the end of the process, so that no block is under way and none begins. Its holder
        /// may be in the checkpoint before a block, which waits for readers, with nothing of the block written: it then keeps the
        /// lock for the exit and takes no block. False when neither came within <paramref name="left"/>.
        /// </summary>
        internal static async Task<bool> TakeBlockLockForExitAsync(Func<TimeSpan> left)
        {
            var look = TimeSpan.FromMilliseconds(50);
            while (true)
            {
                var wait = left();
                if (await ValidateBlockSemaphore.WaitAsync(wait < look ? wait : look)) return true;
                lock (CheckpointBeforeBlock) if (_inCheckpointBeforeBlock || _lockKeptForExit) return _lockKeptForExit = true;
                if (left() == TimeSpan.Zero) return false;
            }
        }

        internal static void ResetBlockLockForExitForTests() { lock (CheckpointBeforeBlock) _lockKeptForExit = false; }

        /// <summary>FORK-FIX: Consecutive PREVHASH-MISMATCH detections at the same height trigger automatic fork recovery.</summary>
        private static long _prevHashMismatchHeight = -1;
        private static int _prevHashMismatchCount = 0;
        /// <summary>After this many consecutive PREVHASH-MISMATCH rejections at the same expected height, trigger fork recovery.</summary>
        public const int PREVHASH_MISMATCH_RECOVERY_THRESHOLD = 3;

        /// <summary>FORK-FIX: Consecutive HEIGHT-GAP detections trigger automatic fork recovery.
        /// This handles the case where the node is stuck at height N and only receives blocks at N+2 or higher,
        /// meaning block N+1 was on a minority fork that no peer can serve anymore.</summary>
        private static long _heightGapExpectedHeight = -1;
        private static int _heightGapCount = 0;
        /// <summary>After this many consecutive HEIGHT-GAP rejections at the same expected height, trigger fork recovery.</summary>
        public const int HEIGHT_GAP_RECOVERY_THRESHOLD = 3;

        /// <summary>FORK-FIX: Consecutive TX-validation failures trigger automatic state rebuild.
        /// This handles the case where the state trie is corrupted/wiped and every block fails
        /// TX validation with "new account with no balance" because the state doesn't match the network.
        /// IMPORTANT: Tracks failures across ALL heights, not per-height, because when the state trie
        /// is corrupted, blocks at different heights interleave (6610256, 6610258, 6610259...) and
        /// a per-height counter would never reach the threshold.</summary>
        private static int _txFailCount = 0;
        /// <summary>The consecutive transaction refusals counted towards a state restore so far.</summary>
        internal static int ConsecutiveTxFailures => _txFailCount;
        internal static long? FirstTxFailureAt { get; private set; }
        internal static Func<long>? TxFailureClockForTests;
        // A node making progress can receive several refused copies before the block it will accept.
        private const int TxFailureWaitMs = 60_000;
        public const int TX_FAIL_RECOVERY_THRESHOLD = 10;
        /// <summary>Height of the last TX-fail-triggered snapshot restore. A repeat trigger near the
        /// same height means the snapshot carries the corruption — recovery is exhausted (manual
        /// 'rebuildstate' required) instead of looping restores.</summary>
        private static long _lastTxFailRestoreHeight = -1;
        /// <summary>RECOVERY-SPAM-FIX (Sep 2026): once snapshot recovery is exhausted, the trigger
        /// re-fired every TX_FAIL_RECOVERY_THRESHOLD rejections (every 1–3 s for four hours on the
        /// bootstrap node), re-flagging the trie and re-logging the same message. Re-flag/re-log at
        /// most once per this interval.</summary>
        public const int RECOVERY_EXHAUSTED_LOG_INTERVAL_MINUTES = 5;
        private static DateTime _lastRecoveryExhaustedLogUtc = DateTime.MinValue;

        internal static Action<Func<Task>>? ScheduleTransactionRecoveryForTests;

        internal static async Task RecoverAfterTransactionFailures(long expectedHeight, string? expectedHash)
        {
            // A scheduled retry may now belong to another tip. Take the same interlock
            // as fork recovery before reading the tip or changing the resync flags.
            if (!ForkRecoveryUtility.TryEnterRecovery()) return;
            try
            {
                if (!await ForkRecoveryUtility.DrainValidationAsync()) return;
                using var stateWork = NodeShutdown.BeginStateWork(); // an exit waits for the restore
                if (stateWork == null) return; // a node on its way out has no failed snapshot either
                using var recovery = SnapshotRestoreUtility.Recovery.TryBegin();
                if (recovery == null) return; // another recovery is not a failed snapshot
                var tip = Globals.LastBlock;
                if (tip.Height != expectedHeight || !string.Equals(tip.Hash, expectedHash, StringComparison.Ordinal)) return;

                var restoreTarget = tip.Height;
                var restoreAlreadyTried = _lastTxFailRestoreHeight >= 0
                    && Math.Abs(restoreTarget - _lastTxFailRestoreHeight) <= 20;

                if (!restoreAlreadyTried)
                {
                    LogUtility.Log(
                        $"[ValidateBlock] STATE-REBUILD: Attempting snapshot restore to height {restoreTarget}...",
                        "BlockValidatorService");
                    var restored = await recovery.RestoreAsync(restoreTarget, manageFlags: true);
                    if (restored)
                    {
                        _lastTxFailRestoreHeight = restoreTarget;
                        LogUtility.Log(
                            $"[ValidateBlock] STATE-REBUILD-SUCCESS: Snapshot restore complete. " +
                            $"Tip: height={Globals.LastBlock.Height}",
                            "BlockValidatorService");
                        return;
                    }
                }

                // NO AUTOMATIC REBUILD: snapshot recovery is exhausted (no usable
                // slot, or a restore already ran and TX failures persist — the
                // snapshot likely carries the corruption). The multi-hour genesis
                // replay is operator-only. Flag the state so this is visible.
                _lastRecoveryExhaustedLogUtc = DateTime.UtcNow;
                StateTreiStatusService.SetFailed(
                    $"Repeated TX validation failures at height {Globals.LastBlock.Height}; snapshot recovery exhausted.");
                ErrorLogUtility.LogError(
                    $"[ValidateBlock] STATE-RECOVERY-EXHAUSTED: Repeated TX validation failures and no usable snapshot recovery. " +
                    $"State may be corrupted. Restart this node with the 'rebuildstate' argument to run a full state rebuild.",
                    "BlockValidatorService");
                ConsoleWriterService.Output(
                    $"[ValidateBlock] WARNING: State recovery exhausted — restart with 'rebuildstate' to run a full rebuild.");
            }
            finally { ForkRecoveryUtility.ExitRecovery(); }
        }

        /// <summary>Tests only: forget when each validator last re-joined through a heartbeat.</summary>
        internal static void ResetHeartbeatRejoinsForTests() => _lastHeartbeatRejoin.Clear();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _lastHeartbeatRejoin = new(StringComparer.Ordinal);
        /// <summary>One re-join per validator per this many blocks. An honest validator heartbeats every HEARTBEAT_TX_INTERVAL (500) blocks or on reactivation.</summary>
        internal const long HeartbeatRejoinMinBlocks = 30;

        /// <summary>
        /// VALIDATOR-REJOIN: a heartbeat in a committed block is the strongest proof of liveness, so it returns the validator
        /// to this node's NetworkValidators pool (re-added if evicted, IP updated, failure count and winner failures reset).
        /// At most once per <see cref="HeartbeatRejoinMinBlocks"/> blocks per validator: heartbeats are free and a validator
        /// can have one in every block, so one that failed every round it won reset its failures before they could count
        /// and stayed in the pool for good. This node's memory only; what a block means is unchanged.
        /// </summary>
        internal static void ApplyHeartbeatRejoin(string validatorAddress, string ipAddress, long height)
        {
            if (_lastHeartbeatRejoin.TryGetValue(validatorAddress, out var last) && height >= last && height - last < HeartbeatRejoinMinBlocks)
                return;
            _lastHeartbeatRejoin[validatorAddress] = height;
            var cleanIP = ipAddress.Replace("::ffff:", "");
            var now = TimeUtil.GetTime();
            if (Globals.NetworkValidators.TryGetValue(validatorAddress, out var existingNv))
            {
                // Update existing entry — reset fail counts, update IP if changed
                existingNv.IPAddress = cleanIP;
                existingNv.IsFullyTrusted = true;
                existingNv.LastSeen = now;
                existingNv.CheckFailCount = 0;
                Globals.NetworkValidators[validatorAddress] = existingNv;
            }
            else
            {
                // Add new entry — validator just heartbeated on-chain
                var nv = new NetworkValidator
                {
                    Address = validatorAddress,
                    IPAddress = cleanIP,
                    PublicKey = "", // Will be populated via P2P handshake or proof generation fallback
                    IsFullyTrusted = true,
                    LastSeen = now,
                    FirstSeenAtHeight = height,
                    CheckFailCount = 0,
                };
                Globals.NetworkValidators.TryAdd(validatorAddress, nv);
            }
            // Clear any winner failure tracking for this validator
            Nodes.BlockcasterNode.ClearWinnerFailures(validatorAddress);
            Utilities.ProofUtility.ClearProofGenerationCache();
            LogUtility.Log($"VALIDATOR-REJOIN: Hydrated NetworkValidators from HEARTBEAT TX for {validatorAddress} (IP: {cleanIP}) at block {height}", "BlockValidatorService");
        }

        private static void ClearTransactionFailures()
        {
            _txFailCount = 0;
            FirstTxFailureAt = null;
        }

        // Only the refused transaction is examined here. An incomplete or unreadable copy tells
        // the node nothing about its state. Private transfers and attestations have their own forms.
        // A refusal on the committee is read with the block: a copy whose certificate does not hold under the
        // committee it was judged by lacks the record that seats its own committee, or that certificate. Neither
        // is in the block's hash. With both in place, or where no certificate is asked for, it counts as any other.
        private static bool HasTransactionEvidence(Transaction tx, Block block, string? reason)
        {
            var height = block.Height;
            try
            {
                if (Bitcoin.Services.BridgeCasterConsensus.IsCommitteeRefusal(reason) && !ConsensusCertificateVerifier.VerifyOrNotRequired(block))
                    return false;
                if (PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType))
                    return PrivateTransactionValidatorService.VerifyPrivateHash(tx, height);
                if (!TransactionValidatorService.StandardHashMatches(tx, height)) // as the block's own check reads it
                    return false;
                if (Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType))
                    return tx.Signature == Bitcoin.Attestation.BtcAttestRules.SignatureSentinel;
                using var spelling = SignatureSpelling.Judging(height);
                return SignatureService.VerifySignature(tx.FromAddress, tx.Hash, tx.Signature);
            }
            catch (Exception)
            {
                // The block is already refused. Failure to check the copy must not start a restore.
                return false;
            }
        }

        /// <summary>
        /// STATE-CORRUPTION-SIGNAL: only TX rejections that can be explained by a wrong state trie
        /// should feed the rebuild counter. A replay-guard hit ("already been sent") or an in-block
        /// duplicate is a property of the block/guard, not of the state — counting it triggered a
        /// pointless snapshot restore and then a permanent "recovery exhausted" flag on a node whose
        /// state was fine. Unknown reasons are still counted (previous behaviour).
        /// </summary>
        internal static bool IsStateCorruptionSignal(string? reason)
        {
            if (string.IsNullOrEmpty(reason))
                return true;
            if (reason == TransactionValidatorService.TX_ALREADY_SENT_REASON)
                return false;
            // Data no rule could read: refused the same on every node, whatever this node's state.
            if (reason.StartsWith(TransactionValidatorService.UnreadableDataPrefix, StringComparison.Ordinal))
                return false;
            if (reason.StartsWith("Duplicate nullifier", StringComparison.Ordinal))
                return false;
            if (reason.StartsWith("Duplicate withdrawal request", StringComparison.Ordinal))
                return false;
            // A withdrawal row this node's table lacks: a snapshot of the same store would not bring it back (only a full
            // state rebuild does, which the refusal reports), so it does not drive the snapshot restore.
            if (reason.StartsWith(TransactionValidatorService.NoWithdrawalRequestPrefix, StringComparison.Ordinal))
                return false;
            // Bridge intra-block conflicts are producer-selection faults, not local state corruption.
            if (reason.StartsWith("Duplicate Base burn", StringComparison.Ordinal))
                return false;
            if (reason.StartsWith("Bridge lock ", StringComparison.Ordinal))
                return false;
            // Named on its own, not only through the prefix above that its wording happens to share.
            if (reason.StartsWith(Bitcoin.Services.BridgeIntraBlockGuard.LockIdClaimedPrefix, StringComparison.Ordinal))
                return false;
            // A bridge transaction naming a lock it does not draw on: read from the transaction alone, refused the same on every node.
            if (reason.StartsWith(Bitcoin.Services.BridgeIntraBlockGuard.RefundNamesLocksPrefix, StringComparison.Ordinal)
                || reason.StartsWith(Bitcoin.Services.BridgeIntraBlockGuard.NamesLockItDoesNotDrawPrefix, StringComparison.Ordinal))
                return false;
            // NEW-06 / NEW-07: producer-selection faults within one block, not local state corruption.
            if (reason.StartsWith("Duplicate creation", StringComparison.Ordinal))
                return false;
            if (reason.StartsWith(LedgerIntegrityRules.SameDepositAddressInBlock, StringComparison.Ordinal))
                return false;
            if (reason.StartsWith(SameBlockDebitGuard.ReasonPrefix, StringComparison.Ordinal))
                return false;
            if (reason.StartsWith(SameBlockDebitGuard.MinimumPositionPrefix, StringComparison.Ordinal))
                return false;
            if (reason.StartsWith(Bitcoin.Services.BridgeIntraBlockGuard.ExitAlreadyFailedPrefix, StringComparison.Ordinal))
                return false;
            if (reason.StartsWith(Bitcoin.Services.BridgeIntraBlockGuard.ExitAlreadyClosedPrefix, StringComparison.Ordinal))
                return false;
            if (reason.StartsWith(LedgerIntegrityRules.NftMoveAndSaleInBlock, StringComparison.Ordinal))
                return false;
            if (reason.StartsWith(LedgerIntegrityRules.NftMovedTwiceInBlock, StringComparison.Ordinal))
                return false;
            // A private transaction's proof - missing, failing, or one this node cannot verify (no PLONK params) - says
            // nothing about this node's state: a restore or rebuild would refuse the block the same way. (A Merkle root
            // this node's pool does not hold may be its own tree going wrong, and stays a signal.)
            if (reason == Privacy.PlonkProofVerifier.VerifierUnavailableReason
                || reason.StartsWith(Privacy.PlonkProofVerifier.MissingProofReason, StringComparison.Ordinal)
                || reason.StartsWith(Privacy.PlonkProofVerifier.FailedProofPrefix, StringComparison.Ordinal))
                return false;
            // A bridge transaction refused on the caster committee (its sender is not a member, too few members' votes
            // count) was judged by the transaction and this node's membership record alone. The record is in no snapshot,
            // so a restore refuses the block the same way; what changes the verdict is a newer record, which is asked for.
            if (Bitcoin.Services.BridgeCasterConsensus.IsCommitteeRefusalApartFromState(reason))
                return false;
            // Too many contracts named: read from the transaction alone, refused the same on every node.
            if (reason.StartsWith(TransactionValidatorService.ContractsNamedPrefix, StringComparison.Ordinal))
                return false;
            return true;
        }

        /// <summary>Height of the most recent CASTER-HASH-PENDING refusal and when it happened.</summary>
        private static long _lastCasterHashPendingHeight = -1;
        private static long _lastCasterHashPendingTick = 0;

        internal static void RecordCasterHashPending(long height, long nowTick)
        {
            Interlocked.Exchange(ref _lastCasterHashPendingHeight, height);
            Interlocked.Exchange(ref _lastCasterHashPendingTick, nowTick);
        }

        /// <summary>
        /// PENDING-GATE-STALL: true when the block this node is waiting for (tip+1) was refused
        /// recently by our OWN caster-agreed-hash gate. That stall is not a fork — the chain is
        /// intact and the block only needs an agreed hash or a download-path commit — so the desync
        /// escalation must not roll back the (correct) tip to "fix" it.
        /// </summary>
        public static bool IsOwnPendingGateStall(long tipHeight, long withinMs)
            => IsOwnPendingGateStall(tipHeight, withinMs, Environment.TickCount64);

        internal static bool IsOwnPendingGateStall(long tipHeight, long withinMs, long nowTick)
        {
            var pendingHeight = Interlocked.Read(ref _lastCasterHashPendingHeight);
            if (pendingHeight != tipHeight + 1)
                return false;
            var age = nowTick - Interlocked.Read(ref _lastCasterHashPendingTick);
            return age >= 0 && age <= withinMs;
        }

        /// <summary>STATE PROBATION: consecutive cleanly-committed blocks while the state trie is
        /// flagged unverified. Automatic rebuilds are disabled, so a node whose flag is dirty but
        /// whose state is actually fine (e.g. crash before its first snapshot existed) re-earns
        /// SetSynced after this streak — every committed block is consensus-validated against the
        /// state, so a clean streak is direct evidence of consistency. Resumes snapshot protection.</summary>
        private static int _cleanBlockStreak = 0;
        /// <summary>When the failure the streak counts for was marked: one marked later starts the count again.</summary>
        private static DateTime? _streakFailedAt;
        public const int STATE_PROBATION_BLOCKS = 50;

        /// <summary>F.2: exposes the state-probation status for the Health endpoint.
        /// Active = state trie still unverified (streak in progress toward STATE_PROBATION_BLOCKS). The persisted status is
        /// asked each time: the state can be marked failed at any moment while the node runs, and is on probation from then on.</summary>
        public static (bool Active, int Streak) GetProbationStatus() =>
            (!StateTreiStatusService.IsSynced(), _cleanBlockStreak);

        /// <summary>
        /// STATE PROBATION: with automatic rebuilds removed, a dirty-flagged node keeps running on its existing state. Each
        /// cleanly applied block is evidence of consistency; after a clean streak, re-mark synced so snapshots resume.
        /// </summary>
        internal static void AdvanceProbation(Block block, bool stateApplied)
        {
            var status = StateTreiStatusService.GetStatus();
            if (status?.IsSynced == true)
            {
                _cleanBlockStreak = 0;
                return;
            }

            // Blocks applied before a failure say nothing about the state after it.
            if (status?.LastSyncTime != _streakFailedAt)
            {
                _cleanBlockStreak = 0;
                _streakFailedAt = status?.LastSyncTime;
            }

            if (!stateApplied)
            {
                _cleanBlockStreak = 0;
            }
            // State built under other attestation settings stays marked failed until it is rebuilt: blocks that
            // apply without an error do not make its bonds and signer sets the network's (fourth review, round 5).
            else if (VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.BuiltUnderOtherSettings(block.Height) != null)
            {
                _cleanBlockStreak = 0;
            }
            // Writes a block omitted are missing until a rebuild or a restore: clean blocks after it do not bring them back.
            else if (StateTreiStatusService.NeedsRepair())
            {
                _cleanBlockStreak = 0;
            }
            // Nor is a slashing state a quorum outvoted made the chain's by blocks applied on it.
            else if (StateTreiStatusService.SlashDigestOutvoted() != null)
            {
                _cleanBlockStreak = 0;
            }
            // A failed restore's stop is lifted only by a restore that succeeds or a rebuild, never by a
            // clean streak on the wiped state.
            else if (SnapshotRestoreUtility.StateDestroyedByFailedRestore || StateTreiStatusService.GetStatus() is { } st && (st.RestoreDestroyed == true || st.RebuildInProgress == true))
            {
                _cleanBlockStreak = 0;
            }
            else if (++_cleanBlockStreak >= STATE_PROBATION_BLOCKS)
            {
                StateTreiStatusService.SetSynced(block.Height);
                _cleanBlockStreak = 0;
                LogUtility.Log(
                    $"[ValidateBlock] STATE-PROBATION-PASSED: {STATE_PROBATION_BLOCKS} consecutive blocks applied cleanly on an " +
                    $"unverified state trie — marking synced at height {block.Height}. Snapshot protection resumes.",
                    "BlockValidatorService");
            }
        }

        private static string? _lastOutvotedRefusal;

        /// <summary>
        /// Logs that a node outvoted on the slashing digest refused <paramref name="block"/>: once per block (a block delivered
        /// again, by gossip or a download, says nothing more), with the outvoted mark that holds it.
        /// </summary>
        private static void NoteOutvotedRefusal(Block block, string outvoted, bool alreadyLogged = false)
        {
            var key = $"{block.Height}|{block.Hash}";
            if (Interlocked.Exchange(ref _lastOutvotedRefusal, key) == key || alreadyLogged) return;
            ErrorLogUtility.LogError($"Block {block.Height} ({block.Hash}) not judged: this node was outvoted on the slashing digest ({outvoted}). Rebuild the state ('rebuildstate') or restore a snapshot.",
                "BlockValidatorService.ValidateBlock()-slashDigestOutvoted");
        }

        /// <summary>
        /// For a block whose certificate was refused, from the evidence height: the outvoted fault's message when a quorum of
        /// otherwise valid texts signed one digest other than this node's (ConsensusCertificateVerifier.TallyDigests), or null.
        /// When it is not that, the digests the certificate's otherwise valid texts signed are logged once per block and tally,
        /// so a split with no quorum is visible. A fault reading the table is logged and is not an outvote.
        /// </summary>
        private static string? DigestRefusal(Block block)
        {
            if (!SlashDigest.Active(block.Height)) return null;
            ConsensusCertificateVerifier.DigestTally? tally;
            try { tally = ConsensusCertificateVerifier.TallyDigests(block); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Block {block.Height}: the slashing digests its certificate signed could not be tallied: {ex.Message}", "BlockValidatorService.DigestRefusal()");
                return null;
            }
            if (tally == null) return null;
            if (tally.Outvoting is { } theirs)
                return SlashDigest.OutvotedFault(block, tally.Local!, theirs.Digest, theirs.Count, tally.Need).Message;
            var line = $"Block {block.Height} ({block.Hash}): certificate refused; otherwise valid texts by slashing digest: {tally.Describe()}.";
            if (Interlocked.Exchange(ref _lastDigestTally, line) != line)
                LogUtility.Log(line, "BlockValidatorService.ValidateBlock()-slashDigestTally");
            return null;
        }

        private static string? _lastDigestTally;

        /// <summary>Test seam: forgets the probation streak, as a restart does.</summary>
        internal static void ResetProbationForTests()
        {
            _cleanBlockStreak = 0;
            _streakFailedAt = null;
        }

        public static void UpdateMemBlocks(Block block) => TxHashGuard.Add(block, Globals.LastBlock);

        public static void UpdateMemMultiTransfers(Block block)
        {
            if (block.Transactions.Count == 1)
                return;

            var tknzTxs = block.Transactions.Where(x => x.TransactionType == TransactionType.TKNZ_TX).ToList();
            if (!tknzTxs.Any())
                return;

            foreach (var tx in tknzTxs)
            {
                var txData = tx.Data;

                string scUID = "";
                string function = "";
                bool skip = false;
                JToken? scData = null;
                try
                {
                    var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                    scData = scDataArray[0];

                    function = (string?)scData["Function"];
                    scUID = (string?)scData["ContractUID"];
                    skip = true;
                }
                catch { }

                try
                {
                    if (!skip)
                    {
                        var jobj = JObject.Parse(txData);
                        scUID = jobj["ContractUID"]?.ToObject<string?>();
                        function = jobj["Function"]?.ToObject<string?>();
                    }
                }
                catch { }

                if (!string.IsNullOrWhiteSpace(function))
                {
                    if(function == "TransferCoinMulti()")
                    {
                        var jobj = JObject.Parse(txData);
                        var signatureInput = jobj["SignatureInput"]?.ToObject<string?>();
                        if(signatureInput != null)
                            Globals.MemMutliTransfers.TryAdd(signatureInput, block.Timestamp);
                    }
                }
            }
            //7,500
            var timeToRemove = TimeUtil.GetTime(0, 0, 24);

            foreach (var pair in Globals.MemMutliTransfers.Where(x => x.Value <= timeToRemove))
            {
                Globals.MemMutliTransfers.TryRemove(pair.Key, out _);
            }
        }

        /// <summary>
        /// Cleans up mempool after a block is accepted.
        /// Removes duplicate TokenizedWithdrawalRequest transactions that match
        /// withdrawals already processed in the accepted block.
        /// CRITICAL: This ensures all nodes converge to same state regardless of
        /// which arbiter's transaction they received first during network split.
        /// </summary>
        public static void CleanupMempoolAfterBlock(Block block)
        {
            var mempool = TransactionData.GetPool();
            
            if (mempool == null)
                return;
            
            foreach (var blockTx in block.Transactions)
            {
                if (blockTx.TransactionType == TransactionType.TKNZ_WD_ARB)
                {
                    try
                    {
                        // Extract withdrawal info from block transaction
                        var blockData = JObject.Parse(blockTx.Data);
                        var blockTW = blockData["TokenizedWithdrawal"]?.ToObject<TokenizedWithdrawals?>();
                        
                        if (blockTW != null)
                        {
                            // Find ALL duplicate withdrawal requests in mempool
                            var duplicatesInMempool = mempool.Query().Where(x =>
                                x.TransactionType == TransactionType.TKNZ_WD_ARB
                            ).ToList();
                            
                            foreach (var mempoolTx in duplicatesInMempool)
                            {
                                try
                                {
                                    var mempoolData = JObject.Parse(mempoolTx.Data);
                                    var mempoolTW = mempoolData["TokenizedWithdrawal"]?.ToObject<TokenizedWithdrawals?>();
                                    
                                    if (mempoolTW != null &&
                                        mempoolTW.OriginalUniqueId == blockTW.OriginalUniqueId &&
                                        mempoolTW.RequestorAddress == blockTW.RequestorAddress &&
                                        mempoolTW.SmartContractUID == blockTW.SmartContractUID)
                                    {
                                        // This is a duplicate of the withdrawal in the block
                                        // Remove it from mempool
                                        mempool.DeleteManySafe(x => x.Hash == mempoolTx.Hash);
                                        TransactionData.ReleasePrivateMempoolNullifiersForTx(mempoolTx.Hash);
                                        
                                        VFXLogging.LogInfo($"Cleaned up duplicate withdrawal request from mempool. TX Hash: {mempoolTx.Hash}, Arbiter: {mempoolTx.FromAddress}", "BlockValidatorService.CleanupMempoolAfterBlock()");
                                    }
                                }
                                catch (Exception ex)
                                {
                                    ErrorLogUtility.LogError($"Error processing mempool TX during cleanup: {ex}", "BlockValidatorService.CleanupMempoolAfterBlock()");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Error processing block TX during mempool cleanup: {ex}", "BlockValidatorService.CleanupMempoolAfterBlock()");
                    }
                }
            }
        }

        public static void UpdateMemBlocksHashes(Block block)
        {
            Globals.BlockHashes[block.Height] = block.Hash;

            var HeightDiff = Globals.LastBlock.Height - 400;
            foreach (var pair in Globals.BlockHashes.Where(x => x.Key <= HeightDiff))
            {
                Globals.BlockHashes.TryRemove(pair.Key, out _);
            }
        }

        public static async Task ValidationDelay()
        {
            await ValidateBlocks();
            while (ValidateBlocksSemaphore.CurrentCount == 0 || Globals.BlocksDownloadSlim.CurrentCount == 0)
                await Task.Delay(4);
        }

        internal enum CasterGate { Allow, HashMismatch, Pending, Uncertified }

        /// <summary>
        /// The order block validation reads a block's transactions in: by sender, then nonce. The per-block guards (debits,
        /// bridge state, nullifiers, one report per block) keep running state, so their verdicts depend on this order, and
        /// a producer that judged its transactions in another order could build a block every receiver refuses.
        /// </summary>
        public static List<Transaction> InValidationOrder(IEnumerable<Transaction> transactions)
            => transactions.OrderBy(x => x.FromAddress).ThenBy(x => x.Nonce).ToList();

        /// <summary>
        /// Whether a block is the next one on a synced node: startup sync has finished and the block extends our tip. There
        /// its committee certificate is required on every path, the download path included (a committed block is served
        /// with its certificate, and ValidateBlocks tops a short one up first). How old the tip is does not matter: this
        /// used to hold only while the tip was under 120 s old, so a stall switched it off — and a stall is when a
        /// competing block turns up. Mainnet 7,562,232 (23 October 2026): after a 120 s stall nodes downloaded an
        /// uncertified round draft over the certified block. Startup catch-up keeps the download exemption.
        /// </summary>
        internal static bool AtSyncedTip(long blockHeight, long tipHeight, bool chainSynced)
            => chainSynced && blockHeight == tipHeight + 1;

        internal static bool AtSyncedTip(Block block)
            => Globals.LastBlock != null && AtSyncedTip(block.Height, Globals.LastBlock.Height, Globals.IsChainSynced);

        /// <summary>
        /// Whether a block taken by download behind the tip still needs its certificate: from
        /// <see cref="Globals.DownloadCertificateHeight"/>, at a height the membership chain judges. There the committee is read
        /// from the blocks below this one, the same on every node that holds them, and the blocks are stored and served with
        /// their certificates, so a node catching up can ask for one. Below the chain's start the committee is this node's own
        /// records, which can differ from the ones that signed, so the exemption stays there.
        /// </summary>
        internal static bool DownloadNeedsCertificate(Block block)
            => block.Height >= Globals.DownloadCertificateHeight && MembershipChain.ActiveAt(block.Height)
               // and the block that starts the chain by carrying the shipped anchor, judged by the anchor's committee
               || MembershipChain.AnchorStartedBy(block) != null;

        /// <summary>
        /// A caster's commit rule (pure). With an agreed hash for the height, the block must match it — at the live tip
        /// even when the caller asked to skip the caster check (the download loop does). Without one, a live-tip block
        /// is refused on the normal commit path (agreement still pending), and accepted from a download only when it
        /// carries a valid committee certificate. Blocks away from the live tip (catch-up, recovery, bootstrap) keep
        /// their exemptions.
        /// </summary>
        internal static CasterGate LiveTipCasterGate(string? approvedHash, string? blockHash, bool liveTip, bool skipCasterCheck,
            bool blockDownloads, Func<bool> hasValidCertificate)
        {
            if (!string.IsNullOrEmpty(approvedHash))
            {
                if (approvedHash == blockHash) return CasterGate.Allow;
                return !skipCasterCheck || liveTip ? CasterGate.HashMismatch : CasterGate.Allow;
            }
            if (!liveTip) return CasterGate.Allow;
            if (!skipCasterCheck && !blockDownloads) return CasterGate.Pending;
            return hasValidCertificate() ? CasterGate.Allow : CasterGate.Uncertified;
        }

        /// <summary>How far past this node's clock a block's timestamp may be.</summary>
        internal const int FutureBlockAllowanceSeconds = 60;

        /// <summary>
        /// A block stamped more than FutureBlockAllowanceSeconds past this node's clock is refused. No deterministic "now"
        /// exists to judge it by, so it reads the local clock; the refusal is not sticky (ValidateBlocks drops the block with
        /// no ban and remembers nothing), so a node whose clock is behind accepts the block once its clock passes it. A wider
        /// allowance would loosen every window that reads the block's timestamp.
        /// </summary>
        internal static bool IsAheadOfClock(long blockTimestamp, long now) => blockTimestamp > now + FutureBlockAllowanceSeconds;

        public static async Task ValidateBlocks(bool skipCasterCheck = false)
        {
            try
            {
                if (!ValidateBlocksSemaphore.Wait(0)) await ValidateBlocksSemaphore.WaitAsync();
                while (BlockDownloadService.BlockDict.Any())
                {
                    var nextHeight = Globals.LastBlock.Height + 1;
                    var heights = BlockDownloadService.BlockDict.Keys.OrderBy(x => x).ToArray();
                    var offsetIndex = 0;
                    var heightOffset = 0L;
                    for (; offsetIndex < heights.Length; offsetIndex++)
                    {
                        heightOffset = heights[offsetIndex];
                        if (heightOffset < nextHeight)
                            BlockDownloadService.BlockDict.TryRemove(heightOffset, out _);
                        else
                            break;
                    }

                    if (heightOffset != nextHeight)
                        break;
                    heights = heights.Where(x => x >= nextHeight).Select((x, i) => (height: x, index: i)).TakeWhile(x => x.height == x.index + heightOffset)
                        .Select(x => x.height).ToArray();
                    foreach (var height in heights)
                    {
                        if (!BlockDownloadService.BlockDict.TryRemove(height, out var competingBlocks))
                            continue;
                        
                        // HAL-066 Fix: Apply fork-choice rule to select canonical block from competing candidates
                        var block = BlockDownloadService.SelectCanonicalBlock(competingBlocks);
                        if (block == null)
                            continue;
                        
                        var ipAddress = competingBlocks.FirstOrDefault(b => b.block.Hash == block.Hash).IPAddress ?? "unknown";

                        var startupDownload = Globals.BlocksDownloadSlim.CurrentCount == 0 ? true : false;
                        // On a synced node the next block's certificate is required (ValidateBlock): complete a
                        // missing or short one first, as the broadcast path does.
                        if (startupDownload && AtSyncedTip(block))
                            await ConsensusCertificateHelper.TryCompleteCertificateAsync(block);
                        var stopwatch1 = new Stopwatch();
                        stopwatch1.Start();
                        var result = await ValidateBlock(block, false, startupDownload, false, false, skipCasterCheck, source: CarriedRecordCompletion.DownloadSource(ipAddress));
                        stopwatch1.Stop();
                        for (var i = 0; i < competingBlocks.Count; i++) StagedBlockArrival.Decided(competingBlocks[i].block);
                        if (!result && block.Height == Globals.LastBlock.Height + 1)
                        {
                            // A pin naming the block just refused at our tip is withdrawn, whichever path pinned it (the
                            // gossip gate, our round's agreement): left, it made the gate refuse every other block at the
                            // height until the next agreement. Without it a block there needs a majority attestation.
                            // Not for another copy of the block this caster's round holds: the round's own copy is still to be judged.
                            if (Globals.IsBlockCaster && !Nodes.BlockcasterNode.RoundHoldsAnotherCopyOf(block))
                                Nodes.BlockcasterNode.ReleaseRefusedCommitPin(block.Height, block.Hash, triedAtTip: true);
                            if (Globals.AdjudicateAccount != null)
                                continue;
                            //TESTING! Removing ban logic for now.
                            //BanService.BanPeer(ipAddress, ipAddress + " at height " + height, "BlockValidatorService.ValidateBlocks()");
                            //ErrorLogUtility.LogError("Banned IP address: " + ipAddress + " at height " + height, "ValidateBlocks");
                            //if (Globals.Nodes.TryRemove(ipAddress, out var node) && node.Connection != null)
                            //    await node.Connection.DisposeAsync();
                            // Suppress spam during full state rebuild — blocks are expected to be rejected
                            if (!BlockRollbackUtility.IsResetTreisRunning)
                            {
                                // The rollback that failed this block fired synchronously just above,
                                // so its tag names the failing gate (e.g. ValidateBlock()-cert).
                                BlockDiagnostics.RecordBlockRejection(block.Height, block.Validator, block.Hash);
                                var rejectReason = BlockDiagnostics.MostRecentRollbackTag();
                                ConsoleWriterService.Output($"Block: {block.Height} was rejected from: {block.Validator}" +
                                    (string.IsNullOrEmpty(rejectReason) ? "" : $" | reason: {rejectReason}"));
                            }
                            //ErrorLogUtility.LogError($"Block: {block.Height} was rejected from: {block.Validator}", "ValidateBlocks");
                        }
                        else
                        {
                            if (Globals.IsChainSynced)
                            {
                                if(!Globals.BasicCLI)
                                {
                                    ConsoleWriterService.OutputSameLineMarked(($"Time: [yellow]{DateTime.Now}[/] | Block [green]({block.Height})[/] added from: [purple]{block.Validator}[/] | Delay: [aqua]{Globals.BlockTimeDiff}[/]/s"));
                                }
                                else
                                {
                                    ConsoleWriterService.OutputSameLineMarked($"Time: [yellow]{DateTime.Now}[/] | Block [green]({block.Height})[/]");
                                }
                                
                            }
                            else
                            {
                                // Suppress sync output during full state rebuild — it's just noise
                                if (!BlockRollbackUtility.IsResetTreisRunning)
                                    ConsoleWriterService.OutputSameLine($"\rBlocks Syncing... Current Block: {block.Height} - Speed: {stopwatch1.ElapsedMilliseconds}/ms");
                            }
                                
                        }
                    }
                }
            }
            catch { }
            finally
            {
                try { ValidateBlocksSemaphore.Release(); } catch { }
            }
        }
        /// <summary>
        /// Applies a committed block to the state. A throw counts as an incomplete apply (false), so the caller flags the
        /// state; before, it escaped to the outer catch, which only logged, and the node went on (and snapshotted) on state
        /// missing part of the block.
        /// </summary>
        internal static async Task<bool> ApplyStateAsync(Block block)
        {
            try
            {
                // The first block applied once synced: what the node holds before it is taken as seen, so the notices tell
                // only what this block and later ones change.
                var notices = Globals.IsChainSynced && !VerifiedXCore.Utilities.BlockRollbackUtility.IsResetTreisRunning;
                if (notices) SeatNotices.PrimeIfNeeded(block.Height - 1);
                BlockApplyRecord.Applying(block);
                var applied = await StateData.UpdateTreis(block);
                if (applied) BlockApplyRecord.Applied(block);
                // Once the block's state is in (the bonds and seats it moved): bonds funded, seats aged, queued or entered,
                // and the join alarm, on a synced node. Display only, and told off the apply path: it never holds a block.
                if (applied && Globals.IsChainSynced && !VerifiedXCore.Utilities.BlockRollbackUtility.IsResetTreisRunning)
                    SeatNotices.QueueAfterCommit(block.Height);
                return applied;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[ValidateBlock] Applying block {block.Height} to the state threw: {ex.Message}", "BlockValidatorService.ApplyStateAsync()");
                return false;
            }
            finally
            {
                // What the pool's checks kept from waiting transactions was read against the state before this block's.
                Data.CacheTip.StateApplied();
            }
        }

        /// <summary>
        /// What follows once a block is stored: it is applied to the state, and the reserve payments due at it are settled. Returns
        /// whether it was applied in full; when it was not, the state is flagged. Also run at a start whose last run stopped before it
        /// (<see cref="StartupService.FinishLastBlockAsync"/>).
        /// </summary>
        internal static async Task<bool> ApplyAndSettleAsync(Block block)
        {
            // What this node's checks of arriving transactions keep of a vault ends once for all the block writes of it, not at each write.
            using var vaultWrites = Bitcoin.Attestation.VaultFigureReads.ForABlocksWrites();
            using var reserveWrites = ReserveTransactions.ForABlocksWrites();
            var stateApplied = await ApplyStateAsync(block);
            if (!stateApplied)
            {
                // The block is in the chain's store and one or more of its transactions are not in the state: a hole that
                // later shows as "new account with no balance" and stalls the node. The state is flagged, so that it is
                // repaired rather than run on.
                ErrorLogUtility.LogError(
                    $"[ValidateBlock] STATE-APPLY-INCOMPLETE: Block {block.Height} committed but not all " +
                    $"transactions applied to the state trie. Flagging state trie for rebuild.",
                    "BlockValidatorService.ValidateBlock()");
                StateTreiStatusService.SetIncompleteApply($"Incomplete state application at block {block.Height}.");
            }
            await ReserveService.Run();
            BlockApplyRecord.Done(block);
            return stateApplied;
        }

        /// <summary>
        /// Blocks this node refused for a fault in their own contents (a transaction, the reward, the VRF proof, the version,
        /// a cap): hash → height. Recent heights only. A copy whose transactions do not match the merkle root it carries is
        /// not one: the producer signs the root, not the transactions, so anyone passing the block on can make such a copy.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Height, string Fingerprint)> _refusedForItsContents = new(StringComparer.Ordinal);
        private const long RefusedForItsContentsKeptBlocks = 100;

        /// <summary>
        /// S3C §0, below VbtcWithdrawalConcurrencyHeight: why a withdrawal request is refused as a second one for a contract in
        /// its block (each contract it draws on noted in <paramref name="seen"/>), or null. This node failing to read a
        /// contract (its store) refuses it, as no verdict on the block: watched as this node's fault (NodeStateFaultException),
        /// the refusal blames no producer and counts towards no restore. Before, it skipped the guard, and this node could take
        /// a block its peers refuse. Anything else thrown is the request's own and the same on every node: the guard's verdict
        /// stays as it always was for the blocks it judges (mainnet below the height; testnet never runs it).
        /// </summary>
        internal static string? OnePerContractRefusal(Transaction tx, HashSet<string> seen)
        {
            try
            {
                var wScUID = JObject.Parse(tx.Data)["ContractUID"]?.ToObject<string>();
                // Keyed by the stored contract's UID (LiteDB lookups ignore case and invisible characters).
                if (!string.IsNullOrEmpty(wScUID))
                    wScUID = SmartContractStateTrei.GetSmartContractState(wScUID)?.SmartContractUID ?? wScUID;
                if (!string.IsNullOrEmpty(wScUID))
                    return seen.Add(wScUID) ? null : $"Duplicate withdrawal request for contract {wScUID} within block.";
                // Multi-contract request: no top-level ContractUID, so the serialization must register EVERY input contract,
                // otherwise two multi requests drawing on the same vault could share a block and both open.
                foreach (var (wMultiScUidRaw, _) in Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(tx))
                {
                    var wMultiScUid = SmartContractStateTrei.GetSmartContractState(wMultiScUidRaw)?.SmartContractUID ?? wMultiScUidRaw;
                    if (!seen.Add(wMultiScUid)) return $"Duplicate withdrawal request for contract {wMultiScUid} within block.";
                }
                return null;
            }
            catch (Exception ex) when (StateData.IsNodeLocalFault(ex) || StateData.IsStoreDecodeFailure(ex))
            {
                var fault = ex as NodeStateFaultException ?? new NodeStateFaultException(
                    $"This node could not read the contracts of withdrawal request {tx.Hash} to keep one per contract in the block: {ex.Message}", ex);
                return fault.Message;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Test seam: one more of the block's own guards, run after a transaction's rules passed (a refusal, or null).</summary>
        internal static Func<Transaction, string?>? BlockGuardForTests;
        /// <summary>The longest hash noted: a block hash, SHA-256 written as hex.</summary>
        private const int MaxNotedHashLength = 64;

        /// <summary>
        /// Notes a refusal for a fault in the block's own contents. Called only after its producer's signature over its hash
        /// has been checked, and counted only for a block on this node's tip: judged against another predecessor (a check
        /// that runs before the previous hash is compared), the refusal says nothing about the block.
        /// </summary>
        private static void NoteRefusedForItsContents(Block block)
        {
            if (NodeStateFaultException.SeenInCurrentWatch) return; // this node's fault, not the block's
            if (block.Height == 0 || string.IsNullOrEmpty(block.Hash) || block.PrevHash != Globals.LastBlock.Hash) return;
            // A block's hash is 64 hex characters: a longer one is no block's, and is not kept.
            if (block.Hash.Length > MaxNotedHashLength) return;
            // With the copy refused: every field its hash is made from is in what it carries, and copies with one hash can
            // differ (a relayer can move text between fields the hash joins), so blame goes only with the copy judged.
            _refusedForItsContents[block.Hash] = (block.Height, ProofUtility.CopyFingerprint(block));
            foreach (var stale in _refusedForItsContents.Where(kv => kv.Value.Height < block.Height - RefusedForItsContentsKeptBlocks).Select(kv => kv.Key).ToList())
                _refusedForItsContents.TryRemove(stale, out _);
        }

        /// <summary>
        /// Whether this node refused the block at <paramref name="height"/> with <paramref name="hash"/> for a fault in its
        /// own contents, signed by its producer, which every node holding the same tip finds the same way. A refusal that
        /// depends on this node (a certificate, a membership record, its tip, its clock, its signer set) is not one. Other
        /// blocks checked meanwhile do not replace the answer.
        /// </summary>
        public static bool WasRefusedForItsContents(long height, string? hash) =>
            !string.IsNullOrEmpty(hash) && _refusedForItsContents.TryGetValue(hash, out var at) && at.Height == height;

        /// <summary>The fingerprint (<see cref="ProofUtility.CopyFingerprint"/>) of the copy of this block refused for its contents, or null.</summary>
        public static string? RefusedCopyFingerprint(long height, string? hash) =>
            !string.IsNullOrEmpty(hash) && _refusedForItsContents.TryGetValue(hash, out var at) && at.Height == height ? at.Fingerprint : null;

        /// <summary>Set by one validation of a block when it refused the block on the committee in this node's membership record.</summary>
        private sealed class CommitteeRefusal
        {
            public bool Noted;
            /// <summary>
            /// The record this node held just before the committee was read for the refused verdict (<see cref="HeldRecord"/>).
            /// Null when the block's own record replaced others for the attempt and was put back after it: what the node
            /// holds once the attempt is over is then the record to start from.
            /// </summary>
            public string? JudgedWith;
        }

        /// <summary>
        /// A block refused on the caster committee (its certificate, or a bridge transaction's votes or sender) was judged
        /// by the membership record this node holds, and records reach a node apart from the blocks: when its peers hold a
        /// newer one, they judged the block by another committee. The next pull of the record is brought forward, as it
        /// is for a node with no record.
        /// </summary>
        private static void NoteCommitteeRefusal(CommitteeRefusal? refusal, string? judgedWith)
        {
            ValidatorMembershipPull.RequestSoon();
            if (refusal == null) return;
            refusal.Noted = true;
            refusal.JudgedWith = judgedWith;
        }

        /// <summary>Tests only: runs once a block's first verdict is in, before the wrapper looks at the record this node holds.</summary>
        internal static Action? AfterFirstVerdictForTests;
        internal static Action? BlockLockTakenForTests;

        /// <summary>The membership record this node holds: its sequence and hash, or empty without one.</summary>
        private static string HeldRecord()
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            try { return CasterMembershipStore.GetCurrent() is { } head ? $"{head.RecordSeq}:{head.RecordHash}" : ""; }
            catch { return ""; }
        }

        /// <summary>
        /// Validates a block and, when it is taken, commits it. A block refused on the caster committee is judged once
        /// more when the pull that refusal asked for brought this node a newer membership record: a node that missed a
        /// record refused the block its peers took, and stayed at it until its next minute pull. Only a record this node
        /// adopted (signed by its predecessor's committee, as every record is) gets the block a second look. What peers
        /// say they hold does not, and nothing here holds a block back: with no newer record the refusal stands as it did.
        /// </summary>
        public static async Task<bool> ValidateBlock(Block block, bool ignoreAdjSignatures, bool blockDownloads = false, bool validateOnly = false, bool updateCLI = false, bool skipCasterCheck = false, string? source = null)
        {
            if (block == null || GenesisRules.Refusal(block) != null) return false;
            // Judged with no read budget of an API request this work may have been started from (each transaction's judgment
            // opens its own): every node judges a block's reads alike.
            using var noRequestBudget = VerifiedXCore.Trillium.ContractReadScope.Suspend();
            using var room = StoreRoom.ForABlock(); // from its first look-up on: a store that is full for a moment is waited for
            var refusal = new CommitteeRefusal();
            var result = await ValidateBlockOnce(block, ignoreAdjSignatures, blockDownloads, validateOnly, updateCLI, skipCasterCheck, source, refusal);
            if (result || !refusal.Noted || validateOnly)
                return result;
            // From the membership chain's start the committee comes from the chain, not from the record this node holds: a
            // newer record would not change the verdict, and no pull is waited for.
            if (block != null && MembershipChain.ActiveAt(block.Height))
                return result;

            AfterFirstVerdictForTests?.Invoke();

            // Compared against the record the refused verdict was reached with, read before its committee was: a record
            // that arrived after that (an announcement, the minute pull) while the block was still being judged is a
            // newer one too, and needs no pull to be waited for.
            var judgedWith = refusal.JudgedWith ?? HeldRecord();
            if (HeldRecord() == judgedWith)
                await ValidatorMembershipPull.PullForRefusedBlockAsync();
            if (HeldRecord() == judgedWith)
                return false;

            // The first verdict was reached under a record this node has since replaced: it says nothing about the block's
            // contents. The second is noted again if it is a fault of the block's own.
            if (!string.IsNullOrEmpty(block?.Hash))
                _refusedForItsContents.TryRemove(block.Hash, out _);
            return await ValidateBlockOnce(block!, ignoreAdjSignatures, blockDownloads, validateOnly, updateCLI, skipCasterCheck, source, null);
        }

        private static async Task<bool> ValidateBlockOnce(Block block, bool ignoreAdjSignatures, bool blockDownloads, bool validateOnly, bool updateCLI, bool skipCasterCheck, string? source, CommitteeRefusal? committeeRefusal)
        {
            // A fault of this node met anywhere while the block is judged (a stored row that no longer reads back, in a rule
            // or in one of the block's own guards, even one a catch answered for): a refusal then is no verdict on the block,
            // so it blames no producer and counts towards no restore.
            using var nodeFaults = NodeStateFaultException.Watching();
            // A vault's figures, read once per vault for the block's transactions (VaultFigureReads), not once per transaction.
            using var vaultFigures = VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Open();
            // And each vault's keys, read once per vault for the same (VaultKeyCheckReads).
            using var vaultKeys = VerifiedXCore.Bitcoin.Attestation.VaultKeyCheckReads.Open();
            using var pendingTransfers = new ReserveTransactions.BlockReads();
            // The read work of the contract bodies the block's transactions carry, summed as each is judged (from
            // ContractBlockReadBudgetHeight a block holds at most Globals.MaxBlockContractReadWork).
            using var blockReadWork = VerifiedXCore.Trillium.ContractReadWork.BeginBlock();
            // A failed restore or damaged block store can stop validation until restart. Neither is work
            // that needs peer turns held back. Only validation reads the unfinished withdrawal marker.
            if (RecoveryHoldsBlocks || SnapshotRestoreUtility.StateDestroyedByFailedRestore
                || Globals.DatabaseCorruptionDetected || Bitcoin.Services.VBTCWithdrawalStoreRebuildService.HoldsBlocks())
                return false;

            // A request that brings the block is not waited for by an exit while it waits for the lock or holds it in the checkpoint
            // before a block: the exit waits for the lock itself, and takes it over from that checkpoint.
            if (!ValidateBlockSemaphore.Wait(0))
            {
                using (RequestGate.AsideWhile()) await ValidateBlockSemaphore.WaitAsync();
            }
            using var judging = MembershipChain.Judging(block); // committee reads in this validation: the chain's and this block's own
            // Its certificate's entries carry only what a rule at its height reads, before anything judges or stores it.
            ConsensusCertificateVerifier.KeepReadFields(block);

            long? committedHeight = null; // set once the block is written: from then on a failure leaves the state behind it
            var stateDone = false; // set once the block's writes to the state, and the settlements due at it, were made or marked as missing
            var judgingContents = false; // while only what the block's hash covers is judged: its fields and its transactions
            Action? undoCarriedRecord = null; // set once the block's record replaces siblings, cleared once the block is taken
            var lockKeptForExit = false;

            try
            {
                var arrived = StagedBlockArrival.Judging(block);
                BlockLockTakenForTests?.Invoke();
                // Double-check after acquiring semaphore (recovery may have started while waiting, or a withdrawal-store
                // rebuild held the lock and did not finish)
                if (RecoveryHoldsBlocks || SnapshotRestoreUtility.StateDestroyedByFailedRestore
                    || Globals.DatabaseCorruptionDetected || Bitcoin.Services.VBTCWithdrawalStoreRebuildService.HoldsBlocks()
                    // Nor while a burn a stop cut off owes its debit and cannot be completed.
                    || SlashingEvidence.HoldsBlocks())
                    return false;

                if (block?.Height <= Globals.LastBlock.Height)
                    return block.Hash == Globals.LastBlock.Hash;

                // A node outvoted on the slashing digest judges no block until its state is rebuilt or restored (slashing
                // design v1 §8): its slashing state is not the chain's. Said once per block, not on every delivery.
                if (block != null && StateTreiStatusService.SlashDigestOutvoted() is { } outvoted)
                {
                    NoteOutvotedRefusal(block, outvoted);
                    return false;
                }

                // Left open by a start that could not read the record of the state: set once it reads.
                StateData.SeedStateAppliedThroughAtStart();
                if (SnapshotRestoreUtility.StateDestroyedByFailedRestore) return false;
                // Nor over a tip whose own writes are still to be made: finished here once the start's open question can be answered.
                if (StartupService.LastBlockIsOpen && !await StartupService.FinishLastBlockInTheLockAsync()) return false;

                if (block?.Height % 150 == 0)
                {
                    lock (CheckpointBeforeBlock) _inCheckpointBeforeBlock = true;
                    try { using (RequestGate.AsideWhile()) await DbContext.CheckPointBeforeBlockAsync(); }
                    finally
                    {
                        // Once the node is on its way out, the block is given up here and the lock kept for the exit.
                        lock (CheckpointBeforeBlock) (_inCheckpointBeforeBlock, lockKeptForExit) = (false, _lockKeptForExit = _lockKeptForExit || NodeShutdown.Stopping);
                    }
                    if (lockKeptForExit) return false; // the exit holds the lock from here on, and nothing of this block is written
                }



                //DbContext.BeginTrans();

                bool result = false;

                if (block == null)
                {
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()");
                    return result; //null block submitted. reject 
                }

                if(block.PrevHash == "0")
                {
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-1");
                    return result;
                }

                if (block.Height == 0)
                {
                    if (block.ChainRefId != BlockchainData.ChainRef)
                    {
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-2");
                        return result; //block rejected due to chainref difference
                    }
                    // NEW-25: genesis transactions skip VerifyTX; bind their contents to their hashes (and so to the
                    // genesis block hash that block 1 links to).
                    if (block.Transactions.Any(t => LedgerIntegrityRules.ContentMatchesHash(t) != null)
                        || !block.HasItsRoot())
                    {
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-genesisContent");
                        return result;
                    }
                    //Genesis Block
                    result = true;
                    await BlockchainData.AddBlock(block);
                    committedHeight = block.Height;
                    if (!await ApplyStateAsync(block))
                        StateTreiStatusService.SetIncompleteApply($"Incomplete state application at block {block.Height}.");
                    stateDone = true;
                    BlockApplyRecord.Done(block);
                    foreach (Transaction transaction in block.Transactions)
                    {
                        //Adds receiving TX to wallet
                        var account = AccountData.GetAccounts().FindOne(x => x.Address == transaction.ToAddress);
                        if (account != null)
                        {
                            AccountData.UpdateLocalBalanceAdd(transaction.ToAddress, transaction.Amount);
                            var txdata = TransactionData.GetAll();
                            txdata.InsertSafe(transaction);
                        }

                    }

                    UpdateMemBlocks(block);//update mem blocks
                    DbContext.Commit();
                    return result;
                }
                if (block.Height != 0)
                {
                    var verifyBlockSig = SignatureService.VerifySignature(block.Validator, block.Hash, block.ValidatorSignature);

                    //validates the signature of the validator that crafted the block
                    if (verifyBlockSig != true)
                    {
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-3");
                        return result;//block rejected due to failed validator signature
                    }

                    // From the VRF height: the producer's VRF proof and the chain's mix (BlockVrf).
                    if (BlockVrf.Refusal(block, BlockVrf.PreviousOf(block)) is { } vrfRefusal)
                    {
                        NoteRefusedForItsContents(block);
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-vrf", vrfRefusal);
                        return result;
                    }
                }


                //Validates that the block has same chain ref
                if (block.ChainRefId != BlockchainData.ChainRef)
                {
                    NoteRefusedForItsContents(block);
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-5");
                    return result;//block rejected due to chainref difference
                }

                // From the finality enforce height a release's checkpoint pins name blocks of this network's chain: a block
                // at a pinned height with another hash is from a chain that is not this network's, however it arrived.
                if (Finality.PinnedChainRefusal(block) is { } notPinned)
                {
                    NoteRefusedForItsContents(block);
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-checkpointPin", notPinned);
                    return result;
                }

                var blockVersion = BlockVersionUtility.GetBlockVersion(block.Height);

                if (block.Version != blockVersion)
                {
                    NoteRefusedForItsContents(block);
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-6");
                    return result;
                }

                if(block.Version == 4)
                {
                    // Current consensus: VRF-based validator proofs
                    var version4Result = await BlockVersionUtility.Version4Rules(block);
                    if(!version4Result.Item1)
                    {
                        NoteRefusedForItsContents(block);
                        DbContext.Rollback($"BlockValidatorService.ValidateBlock()-7-4. {version4Result.Item2}");
                        return result;
                    }
                }
                // HAL-062: Version 3 validation is for historical blocks only (height 579016-V4Height).
                // Since V4Height=0, new blocks cannot be Version 3. This code only executes when
                // syncing/validating historical blocks. See BlockVersionUtility.Version3Rules for details.
                else if (block.Version == 3 && !ignoreAdjSignatures)
                {
                    var version3Result = await BlockVersionUtility.Version3Rules(block);
                    if (!version3Result.Item1)
                    {
                        DbContext.Rollback($"BlockValidatorService.ValidateBlock()-7-3. {version3Result.Item2}");
                        return result;
                    }
                            
                }
                else if (block.Version == 2)
                {
                    //Run block version 2 rules
                    var version2Result = await BlockVersionUtility.Version2Rules(block);
                    if (!version2Result)
                    {
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-8");
                        return result;
                    }
                }
                else
                {
                    //no rules
                }

                // An election's first block carries its record, outside the block hash like the certificate. It is judged first:
                // the certificate is judged under it, and a node that missed the gossip has no other way to get the record.
                if (!validateOnly && VreeElection.PrepareBlockRecord(block) is { } recordWait)
                {
                    LogUtility.Log($"[ValidateBlock] VREE: {recordWait}", "BlockValidatorService");
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-vreeRecord");
                    return result;
                }

                // A copy passed on without its record keeps its hash. When its own certificate holds only under a record peers
                // hold for this block, that record is put back, and the block is judged as its committee signed it.
                if (!validateOnly)
                    CarriedRecordCompletion.TryComplete(block);

                // The electors ended the term of the committee before this block: only a block that carries an election follows here.
                // Which branch this node is on, never what a block does: it blames nobody and counts towards no recovery.
                if (!validateOnly && TermEnd.BlockRefusal(block) is { } termEnded)
                {
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-termEnd", termEnded);
                    return result;
                }

                // Certificates are attached after local craft (TryAttachCertificateAsync) and before broadcast.
                // validateOnly preflight must not require a cert yet; full acceptance paths use validateOnly=false.
                // blockDownloads is exempt: certs are not part of the block hash and attestations are
                // in-memory with a short retention window, so historical blocks fetched during sync can
                // never have their certs re-verified (or repaired) — enforcement is live-broadcast only.
                // Except for the next block on a synced node (AtSyncedTip), whatever the path and however long the chain
                // has stalled: there the certificate exists (ValidateBlocks tops it up first) and is required.
                // A block carrying an election record has no such exemption: it is the record's first block, and its certificate is what ties the two.
                // Nor, from DownloadCertificateHeight, has a block whose committee the membership chain gives (DownloadNeedsCertificate).
                var heldBeforeCertificate = HeldRecord(); // before the committee is read: a record that arrives after this is a newer one
                var checkCertificate = !validateOnly && (!blockDownloads || AtSyncedTip(block) || block.MembershipRecord != null || DownloadNeedsCertificate(block));
                if (checkCertificate && !ConsensusCertificateVerifier.VerifyOrNotRequired(block))
                {
                    // From the evidence height: refused because a quorum signed a slashing digest other than this node's as of
                    // the tip the block extends. This node is the odd one out: it stops here, naming both digests, records it
                    // durably (it then judges no block and signs nothing until a rebuild or restore), bans no peer and rolls
                    // nothing back (slashing design v1 §8). Any other refusal at the height logs the digests the texts signed,
                    // so a split with no quorum is seen.
                    if (DigestRefusal(block) is { } outvotedFault)
                    {
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-slashDigest", outvotedFault);
                        StateTreiStatusService.SetSlashDigestOutvoted(block.Height, outvotedFault); // after the rollback: nothing undoes it
                        NoteOutvotedRefusal(block, outvotedFault, alreadyLogged: true);
                        return result;
                    }
                    // The next block's certificate, refused on who may attest or how many must: the committee is this
                    // node's record's. A missing certificate, or one for another block, is refused under any record.
                    if (block.Height == Globals.LastBlock.Height + 1 && ConsensusCertificateVerifier.RefusalDependsOnCommittee(block))
                        NoteCommitteeRefusal(committeeRefusal, heldBeforeCertificate);
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-cert");
                    return result;
                }

                // Behind the tip a download is not asked for its certificate, so a copy without its record and without its
                // certificate would be taken as it is. Where peers hold a record for this block, such a copy is fetched again
                // from another source; after a few the block is taken as before (CarriedRecordCompletion).
                if (!validateOnly && blockDownloads && !AtSyncedTip(block) && CarriedRecordCompletion.RefuseIncomplete(block, source))
                {
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-incompleteCopy");
                    return result;
                }

                // The record goes into the store once its block's certificate holds, on a sync as on a live block.
                if (!validateOnly && block.MembershipRecord != null && block.Height == Globals.LastBlock.Height + 1
                    && !VreeService.AdoptFromBlock(block, out var adoptRefusal, out undoCarriedRecord))
                {
                    LogUtility.Log($"[ValidateBlock] VREE: block {block.Height} refused — {adoptRefusal}", "BlockValidatorService");
                    ValidatorMembershipPull.RequestSoon();
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-vreeAdopt");
                    return result;
                }

                // Without a membership record no certificate is required at all, so a synced node waits for the record
                // its peers hold (ValidatorMembershipPull, every minute) before it takes the next block. Not for the block that
                // starts the membership chain with the record this release ships: it brings that record, and is judged by it.
                if (!validateOnly && AtSyncedTip(block) && !MembershipChain.ActiveAt(block.Height) && MembershipChain.AnchorStartedBy(block) == null
                    && CasterMembershipStore.MissingWhilePeersHaveOne())
                {
                    ValidatorMembershipPull.RequestSoon(); // ask again within seconds, not at the next minute
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-noRecord");
                    return result;
                }

                //ensures the timestamps being produced are correct
                if (block.Height != 0)
                {
                    var prevTimestamp = Globals.LastBlock.Timestamp;
                    if (prevTimestamp > block.Timestamp || IsAheadOfClock(block.Timestamp, TimeUtil.GetTime()))
                    {
                        if (prevTimestamp > block.Timestamp) // not ahead of this node's clock, which is this node's own
                            NoteRefusedForItsContents(block);
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-9");
                        return result;
                    }
                }

                // FORK-FIX: Re-enabled caster block hash enforcement.
                // This was previously commented out, which allowed a caster to commit ANY block
                // that passes basic validation — even if it wasn't the block agreed upon by
                // VerifyBlockHashAgreementAsync. This is the ROOT CAUSE of the block 28131/28132
                // fork: one caster committed a different block than the other 4.
                // Now: If this node is a caster and the approved hash dict has an entry for this
                // height, the block hash MUST match. If no entry exists yet (single-caster or
                // agreement still pending), allow the block through.
                // LIVE-TIP GATE (Oct 2026, mainnet fork at 7,414,815): the download loop validates with
                // skipCasterCheck and, while any download holds the semaphore, blockDownloads — so a block
                // fetched from a peer at the live tip skipped BOTH the agreed-hash check and the certificate
                // check. A caster committed a peer's block from a rejected round while its own round was
                // committing the agreed one. At the live tip a caster now commits only the agreed block, or
                // (no agreement yet) a block carrying a valid committee certificate, whatever path delivered it.
                if (Globals.IsBlockCaster && !validateOnly)
                {
                    var liveTip = !ForkRecoveryUtility.IsInDownloadPhase
                                  && !Globals.IsResyncing
                                  && !Globals.IsBootstrapMode
                                  && Globals.IsChainSynced
                                  && block.Height == Globals.LastBlock.Height + 1;
                    Globals.CasterApprovedBlockHashDict.TryGetValue(block.Height, out var approvedHash);
                    var gate = LiveTipCasterGate(approvedHash, block.Hash, liveTip, skipCasterCheck, blockDownloads,
                        () => block.Height < Globals.CertEnforceHeight || ConsensusCertificateVerifier.HasValidCertificate(block));

                    if (gate == CasterGate.HashMismatch)
                    {
                        LogUtility.Log(
                            $"[ValidateBlock] CASTER-HASH-REJECT: Block {block.Height} hash={block.Hash?[..Math.Min(16, block.Hash?.Length ?? 0)]} " +
                            $"does not match caster-approved hash={approvedHash![..Math.Min(16, approvedHash!.Length)]} (source={source ?? "unknown"}). " +
                            $"Rejecting to prevent fork.",
                            "BlockValidatorService");
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-casterHashMismatch");
                        return result;
                    }
                    if (gate == CasterGate.Uncertified)
                    {
                        var msg = $"[ValidateBlock] LIVE-TIP-GATE: refusing block {block.Height} hash={block.Hash?[..Math.Min(16, block.Hash?.Length ?? 0)]} " +
                                  $"producer={block.Validator} source={source ?? "unknown"} — no agreed hash and no valid committee certificate.";
                        LogUtility.Log(msg, "BlockValidatorService");
                        CasterLogUtility.Log(msg, "PENDING-GATE");
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-liveTipUncertified");
                        return result;
                    }
                    if (gate == CasterGate.Pending)
                    {
                        // SPLIT-GUARD: the "agreement still pending → allow through" window is closed for
                        // LIVE tip commits. Every legitimate caster commit publishes the agreed/attested
                        // hash first (CommitCasterBlockPostAgreementAsync, and the attested accept paths
                        // in ReceiveConfirmedBlock). A live block reaching here with no agreed hash is a
                        // block this caster never agreed to — committing it is how a caster ends up on
                        // its own branch. Downloads, recovery redownload, resync and bootstrap are exempt.
                        // PENDING-GATE diagnostics (Sep 2026): the refusal line now names the delivery path,
                        // the producer, our round state for the height and how many attestations we hold —
                        // the facts that were missing when the bootstrap-node stall was analysed.
                        var pendingRoundInfo = "none";
                        if (Globals.CasterRoundDict.TryGetValue(block.Height, out var pendingRound) && pendingRound != null)
                            pendingRoundInfo = $"validator={pendingRound.Validator ?? "-"} attempts={pendingRound.RoundAttempts} hasBlock={pendingRound.Block != null}";
                        var pendingAttestations = 0;
                        try { pendingAttestations = ConsensusAttestationStore.GetForHeight(block.Height).Count; } catch { }
                        var pendingMsg =
                            $"[ValidateBlock] CASTER-HASH-PENDING: refusing live commit of block {block.Height} hash={block.Hash?[..Math.Min(16, block.Hash?.Length ?? 0)]} " +
                            $"producer={block.Validator} prev={block.PrevHash?[..Math.Min(16, block.PrevHash?.Length ?? 0)]} source={source ?? "unknown"} " +
                            $"round[{pendingRoundInfo}] storedAttestations={pendingAttestations} — no caster-agreed hash for this height yet.";
                        LogUtility.Log(pendingMsg, "BlockValidatorService");
                        CasterLogUtility.Log(pendingMsg, "PENDING-GATE");
                        RecordCasterHashPending(block.Height, Environment.TickCount64);
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-casterHashPending");
                        return result;
                    }
                }

                // SAFETY: Enforce strict height continuity — no gaps allowed.
                // This prevents orphaned blocks from being committed when the
                // in-memory NetworkBlockQueue contains stale entries after rollback.
                if (block.Height != Globals.LastBlock.Height + 1)
                {
                    // Don't reject if validateOnly (preflight) — only enforce on actual commit
                    if (!validateOnly)
                    {
                        var expectedHeight = Globals.LastBlock.Height + 1;
                        LogUtility.Log(
                            $"[ValidateBlock] HEIGHT-GAP: Rejecting block at height {block.Height}, " +
                            $"expected {expectedHeight}. LastBlock.Hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                            "BlockValidatorService");

                        // FORK-FIX: Track consecutive HEIGHT-GAP rejections where peers are ahead.
                        // If the node is stuck at height N and only receives blocks at N+2 or higher,
                        // it means block N+1 was on a minority fork that no peer can serve anymore.
                        // After HEIGHT_GAP_RECOVERY_THRESHOLD consecutive gaps at the same expected height,
                        // trigger automatic rollback + resync to find a common ancestor.
                        if (block.Height > expectedHeight)
                        {
                            if (_heightGapExpectedHeight == expectedHeight)
                            {
                                _heightGapCount++;
                            }
                            else
                            {
                                _heightGapExpectedHeight = expectedHeight;
                                _heightGapCount = 1;
                            }

                            LogUtility.Log(
                                $"[ValidateBlock] FORK-DETECT: HEIGHT-GAP count={_heightGapCount}/{HEIGHT_GAP_RECOVERY_THRESHOLD} " +
                                $"at expected height {expectedHeight}. Received block at {block.Height}. " +
                                $"Our tip hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                                "BlockValidatorService");

                            if (_heightGapCount >= HEIGHT_GAP_RECOVERY_THRESHOLD)
                            {
                                LogUtility.Log(
                                    $"[ValidateBlock] FORK-RECOVERY-TRIGGER: {_heightGapCount} consecutive HEIGHT-GAP " +
                                    $"at expected height {expectedHeight} (receiving blocks at {block.Height}+). " +
                                    $"Local chain is missing block(s) that peers have moved past. " +
                                    $"Triggering automatic rollback + resync.",
                                    "BlockValidatorService");

                                // Reset counter before recovery to prevent re-triggering during the recovery process
                                _heightGapCount = 0;
                                _heightGapExpectedHeight = -1;

                                // Calculate rollback depth: we need to go back far enough to find
                                // a common ancestor. The gap size gives us a hint — roll back at least
                                // the gap plus one extra block to ensure we reach shared history.
                                var gapSize = (int)(block.Height - expectedHeight);
                                var rollbackDepth = Math.Min(gapSize + 1, 10); // Cap at 10 to avoid excessive rollback

                                // Fire-and-forget recovery — must release the semaphore first so the recovery
                                // can re-enter ValidateBlock after rollback + download.
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        // Small delay to let the semaphore release in the finally block
                                        await Task.Delay(100);
                                        var recovered = await ForkRecoveryUtility.RecoverAsync(
                                            Globals.LastBlock.Height,
                                            "BlockValidatorService.HEIGHT-GAP",
                                            rollbackDepth);
                                        if (recovered)
                                        {
                                            LogUtility.Log(
                                                $"[ValidateBlock] FORK-RECOVERY-SUCCESS: Recovered from HEIGHT-GAP fork. " +
                                                $"New tip: height={Globals.LastBlock.Height} hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                                                "BlockValidatorService");
                                        }
                                        else
                                        {
                                            LogUtility.Log(
                                                $"[ValidateBlock] FORK-RECOVERY-PARTIAL: HEIGHT-GAP recovery returned false. " +
                                                $"Tip: height={Globals.LastBlock.Height} hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                                                "BlockValidatorService");
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        LogUtility.Log(
                                            $"[ValidateBlock] FORK-RECOVERY-ERROR: HEIGHT-GAP recovery failed: {ex.Message}",
                                            "BlockValidatorService");
                                    }
                                });
                            }
                        }

                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-heightGap");
                        return result;
                    }
                }

                // SAFETY: Verify PrevHash matches the actual LastBlock hash.
                // This catches cases where Block.GetPreviousHash() resolved from stale
                // in-memory data (NetworkBlockQueue) instead of the actual chain tip.
                if (!validateOnly && block.Height > 0 && block.PrevHash != Globals.LastBlock.Hash)
                {
                    var expectedHeight = Globals.LastBlock.Height + 1;
                    LogUtility.Log(
                        $"[ValidateBlock] PREVHASH-MISMATCH: Block {block.Height} PrevHash={block.PrevHash?[..Math.Min(16, block.PrevHash?.Length ?? 0)]} " +
                        $"!= LastBlock.Hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                        "BlockValidatorService");

                    // FORK-FIX: Track consecutive PREVHASH-MISMATCH at the expected next height.
                    // If the block is at height N+1 but its PrevHash doesn't match our block N,
                    // this means WE are on a minority fork. After PREVHASH_MISMATCH_RECOVERY_THRESHOLD
                    // consecutive mismatches, trigger automatic rollback + resync.
                    if (block.Height == expectedHeight)
                    {
                        if (_prevHashMismatchHeight == expectedHeight)
                        {
                            _prevHashMismatchCount++;
                        }
                        else
                        {
                            _prevHashMismatchHeight = expectedHeight;
                            _prevHashMismatchCount = 1;
                        }

                        LogUtility.Log(
                            $"[ValidateBlock] FORK-DETECT: PREVHASH-MISMATCH count={_prevHashMismatchCount}/{PREVHASH_MISMATCH_RECOVERY_THRESHOLD} " +
                            $"at expected height {expectedHeight}. Our tip hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                            "BlockValidatorService");

                        if (_prevHashMismatchCount >= PREVHASH_MISMATCH_RECOVERY_THRESHOLD)
                        {
                            LogUtility.Log(
                                $"[ValidateBlock] FORK-RECOVERY-TRIGGER: {_prevHashMismatchCount} consecutive PREVHASH-MISMATCH " +
                                $"at height {expectedHeight}. Local chain is on minority fork. " +
                                $"Triggering automatic rollback + resync.",
                                "BlockValidatorService");

                            // Reset counter before recovery to prevent re-triggering during the recovery process
                            _prevHashMismatchCount = 0;
                            _prevHashMismatchHeight = -1;

                            // FORK-ROUTE (Sep 2026, testnet 975,533): this used to fire the naive
                            // ForkRecoveryUtility.RecoverAsync — roll back ONE block and blindly
                            // re-download from whichever peers answer. Two problems, both observed:
                            //  (1) it assumes WE are the minority. On Sep 20 the majority of casters
                            //      held OUR hash and the incoming block was the orphan; rolling back was
                            //      wrong, and the re-download simply fetched our own block back
                            //      ("recovery did not change chain state") until it declared EXHAUSTED.
                            //  (2) while it spins it holds IsRecoveryInProgress, which locks out
                            //      ForkDetectionService — the resolver that actually surveys peers, finds
                            //      the divergence and downloads only from the majority.
                            // Route to the verdict-driven resolver instead. If the survey says the majority
                            // holds our hash, it correctly does nothing and the orphan stays rejected.
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    // Small delay to let the semaphore release in the finally block
                                    await Task.Delay(100);
                                    await ForkDetectionService.CheckAsync("BlockValidatorService.PREVHASH-MISMATCH");
                                    LogUtility.Log(
                                        $"[ValidateBlock] FORK-ROUTE: verdict-driven check ran — state={ForkDetectionService.SyncState}/{ForkDetectionService.ForkStatusText} " +
                                        $"tip h={Globals.LastBlock.Height} {Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                                        "BlockValidatorService");
                                }
                                catch (Exception ex)
                                {
                                    LogUtility.Log(
                                        $"[ValidateBlock] FORK-ROUTE-ERROR: {ex.Message}",
                                        "BlockValidatorService");
                                }
                            });
                        }
                    }

                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-prevHashMismatch");
                    return result;
                }

                // Below the membership chain height a carried run is outside the hash: anyone could put one on the block.
                if (block.Height < Globals.MembershipChainHeight)
                    block.MembershipRun = null;

                judgingContents = true;
                var newBlock = new Block
                {
                    Height = block.Height,
                    Timestamp = block.Timestamp,
                    Transactions = block.Transactions,
                    Validator = block.Validator,
                    ChainRefId = block.ChainRefId,
                    TotalValidators = block.TotalValidators,
                    ValidatorAnswer = block.ValidatorAnswer,
                    VrfProof = block.VrfProof,
                    VrfMix = block.VrfMix,
                    MembershipRun = block.MembershipRun,
                };

                newBlock.Build();

                //This will also check that the prev hash matches too
                if (!newBlock.Hash.Equals(block.Hash))
                {
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-10", $"Current Hash: {block.Hash} - Newly Block Hash: {newBlock.Hash}");
                    return result;//block rejected
                }

                if (!block.HasTheRoot(newBlock.MerkleRoot)) // its own number of transactions too: the block built anew has the right one
                {
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-11");
                    return result;//block rejected
                }

                if (checkCertificate && block.Height != 0 && arrived is long atLock)
                    StagedBlockArrival.HeaderChecked(block, atLock);

                // The membership records the block carries, under its hash and its producer's signature.
                if (MembershipChain.RunRefusal(block) is { } runRefusal)
                {
                    NoteRefusedForItsContents(block);
                    DbContext.Rollback("BlockValidatorService.ValidateBlock()-membershipRun", runRefusal);
                    return result;
                }

                if (block.Height != 0)
                {
                    if(block.Height == Globals.SpecialBlockHeight)
                    {
                        var specialBlockValidation = BlockchainData.ValidateSpecialBlock(block);
                        if (!specialBlockValidation)
                        {
                            NoteRefusedForItsContents(block);
                            DbContext.Rollback("BlockValidatorService.ValidateBlock()-specialBlock");
                            return result;
                        }
                    }

                    var blockCoinBaseResult = BlockchainData.ValidateBlock(block); //this checks the coinbase tx

                    //Need to check here the prev hash if it is correct!

                    if (blockCoinBaseResult == false)
                    {
                        NoteRefusedForItsContents(block);
                        DbContext.Rollback("BlockValidatorService.ValidateBlock()-12");
                        return result;//block rejected
                    }

                    if (block.Transactions.Count() > 0)
                    {
                        if (block.Transactions.Count(t => PrivateTransactionTypes.IsPrivateTransaction(t.TransactionType)) > Globals.MaxPrivateTxPerBlock)
                        {
                            NoteRefusedForItsContents(block);
                            DbContext.Rollback("BlockValidatorService.ValidateBlock()-privateTxCap");
                            return result;
                        }

                        if (LedgerIntegrityRules.OverTransactionCap(block.Transactions, block.Height))
                        {
                            NoteRefusedForItsContents(block);
                            DbContext.Rollback("BlockValidatorService.ValidateBlock()-transactionCap");
                            return result;
                        }

                        if (!blockDownloads && block.Transactions.Any(t =>
                            t.FromAddress != "Coinbase_TrxFees" && t.FromAddress != "Coinbase_BlkRwd"
                            && PrivateTransactionTypes.IsPrivateTransaction(t.TransactionType)))
                        {
                            var plonkBatch = PlonkProofVerifier.TryValidatePrivateProofsInBlock(block, blockDownloads);
                            if (!plonkBatch.ok)
                            {
                                // A proof that fails is the block's fault; a verifier this node has not loaded is this node's.
                                if (plonkBatch.message != PlonkProofVerifier.VerifierUnavailableReason)
                                    NoteRefusedForItsContents(block);
                                DbContext.Rollback("BlockValidatorService.ValidateBlock()-privatePlonkBatch");
                                return result;
                            }
                        }

                        //validate transactions.
                        bool rejectBlock = false;
                        string rejectBlockReason = "";
                        Transaction? refusedTransaction = null;
                        // HAL-067 Fix: Track nonces per address during block validation to support multiple TXs from same sender
                        // Initialize dictionary with current state nonces for all addresses in block
                        var processedNonces = new Dictionary<string, long>();
                        var blockPrivateNullifierKeys = new HashSet<string>();
                        // S3C §0: block-scoped per-contract withdrawal serialization. Per-tx
                        // validation can't see sibling txs, so a malicious producer could place two
                        // VBTC_V2_WITHDRAWAL_REQUESTs for the same contract in one block. Track the
                        // contracts seen here and reject the second (mirrors blockPrivateNullifierKeys).
                        var blockWithdrawalContracts = new HashSet<string>();
                        // NEW-06: one contract creation (Mint/TokenDeploy/vBTC V2 create) per ContractUID per block. The
                        // "already deployed" checks read committed state only, so two creations of one UID in the same
                        // block both passed and the second credited its own supply under the first's contract.
                        // Case-insensitive: contract records are looked up through LiteDB's default collation, which ignores case.
                        var blockCreatedContracts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var blockBridgeState = new Bitcoin.Services.BridgeIntraBlockGuard.State();
                        // NEW-07: one running debit per (ledger, contract, holder) across every debit-writing type.
                        var blockDebitState = new SameBlockDebitGuard.State { BlockHeight = block.Height };
                        var blockAttestState = new VerifiedXCore.Bitcoin.Attestation.BtcAttestBlockRules.State(); // one Bitcoin report per block
                        var blockNftSteps = new LedgerIntegrityRules.NftStepState(); // D18: a contract moved or sold, not both
                        var uniqueAddresses = block.Transactions
                            .Where(x => x.FromAddress != "Coinbase_TrxFees" && x.FromAddress != "Coinbase_BlkRwd")
                            .Select(x => x.FromAddress)
                            .Distinct();
                        
                        foreach (var address in uniqueAddresses)
                        {
                            var stateAccount = StateData.GetSpecificAccountStateTrei(address);
                            if (stateAccount != null)
                            {
                                processedNonces[address] = stateAccount.Nonce;
                            }
                        }
                        
                        // Process transactions ordered by nonce to ensure sequential validation
                        // NEW-13: the apply and the guard read tx.Height, which no hash covers - use the block's height.
                        LedgerIntegrityRules.NormalizeTransactionHeights(block);
                        var orderedTransactions = InValidationOrder(block.Transactions);
                        
                        // Each vBTC transfer's outflows read once for the block: the same-sender check below read every sibling's
                        // data again for each transfer, so one sender's 1,400 transfers were about 2 million parses on every
                        // node (fifth review, round 34). A pure reading of the transaction's own data.
                        var vbtcOutflowsOf = new Dictionary<Transaction, List<(string ScUid, decimal Amount)>>(ReferenceEqualityComparer.Instance);
                        List<(string ScUid, decimal Amount)> VbtcOutflows(Transaction t)
                        {
                            if (!vbtcOutflowsOf.TryGetValue(t, out var known))
                                vbtcOutflowsOf[t] = known = Bitcoin.Services.VBTCService.GetVbtcV2TransferOutflows(t, block.Height);
                            return known;
                        }

                        // Each sibling's contract call is read once for the block, not once per pair of one sender's transactions.
                        var siblingCalls = new TransactionUtility.ScDataOnce();
                        // What a sender's other transactions in the block call and draw, worked out once per sender.
                        var siblings = new SameSenderSiblings(block.Transactions, VbtcOutflows, siblingCalls, block.Height >= Globals.VaultBlockTotalExactHeight);

                        var heldBeforeTransactions = HeldRecord(); // before any transaction's committee is read
                        foreach (Transaction blkTransaction in orderedTransactions)
                        {
                            if (blkTransaction.FromAddress != "Coinbase_TrxFees" && blkTransaction.FromAddress != "Coinbase_BlkRwd")
                            {
                                var txResult = await TransactionValidatorService.VerifyTX(blkTransaction, blockDownloads, true, false, processedNonces, skipPrivatePlonkProofVerification: !blockDownloads, blockHeight: block.Height, blockTimestamp: block.Timestamp, blockValidator: block.Validator);

                                var effectiveTxResult = txResult;
                                if (txResult.Item1 && PrivateTransactionTypes.IsPrivateTransaction(blkTransaction.TransactionType))
                                {
                                    if (!MempoolNullifierTracker.TryAddBlockScopedNullifiers(blkTransaction, blockPrivateNullifierKeys, out var nulErr, block.Height))
                                        effectiveTxResult = (false, nulErr ?? "Duplicate nullifier within block.");
                                }

                                // S3C §0: enforce one withdrawal request per contract within a block. Retired at
                                // VbtcWithdrawalConcurrencyHeight: requests no longer serialize per contract, and
                                // the same-block debit guard below keeps one holder's requests within its balance.
                                if (effectiveTxResult.Item1 && blkTransaction.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST
                                    && !Bitcoin.Services.VBTCService.WithdrawalConcurrencyActive(block.Height))
                                {
                                    if (OnePerContractRefusal(blkTransaction, blockWithdrawalContracts) is { } onePerContract)
                                        effectiveTxResult = (false, onePerContract);
                                }

                                // The block's own running guards: a throw caused by what the transaction says refuses it, as in VerifyTX.
                                try
                                {
                                    if (effectiveTxResult.Item1 && BlockGuardForTests?.Invoke(blkTransaction) is { } guardRefusal)
                                        effectiveTxResult = (false, guardRefusal);

                                    if (effectiveTxResult.Item1)
                                    {
                                        var duplicateCreation = LedgerIntegrityRules.RegisterCreationInBlock(blkTransaction, blockCreatedContracts, block.Height);
                                        if (duplicateCreation != null)
                                            effectiveTxResult = (false, duplicateCreation);
                                    }

                                    if (effectiveTxResult.Item1 && LedgerIntegrityRules.RegisterNftStepInBlock(blkTransaction, blockNftSteps, block.Height) is { } nftStep)
                                        effectiveTxResult = (false, nftStep);
                                    if (effectiveTxResult.Item1 && LedgerIntegrityRules.CarriedReadOverBlockBudget(blockReadWork.Units, block.Height) is { } overRead)
                                        effectiveTxResult = (false, overRead);

                                    // NEW-07: debits by one holder on one contract within the block may not exceed its balance.
                                    if (effectiveTxResult.Item1)
                                    {
                                        var (debitOk, debitReason) = SameBlockDebitGuard.TryRegister(blkTransaction, blockDebitState);
                                        if (!debitOk) effectiveTxResult = (false, debitReason);
                                    }

                                    if (effectiveTxResult.Item1)
                                    {
                                        var (attestOk, attestReason) = VerifiedXCore.Bitcoin.Attestation.BtcAttestBlockRules.TryRegister(blkTransaction, blockAttestState);
                                        if (!attestOk) effectiveTxResult = (false, attestReason);
                                    }

                                    // Bridge: one redemption per Base burn and one draw per lock within a block
                                    // (height-gated; see Globals.BridgeIntraBlockGuardHeight).
                                    if (effectiveTxResult.Item1 && block.Height >= Globals.BridgeIntraBlockGuardHeight
                                        && Bitcoin.Services.BridgeIntraBlockGuard.AppliesTo(blkTransaction.TransactionType))
                                    {
                                        var (bridgeOk, bridgeReason) = Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(blkTransaction, blockBridgeState, block.Height);
                                        if (!bridgeOk) effectiveTxResult = (false, bridgeReason);
                                    }
                                }
                                catch (Exception guardEx) when (StateData.IsTransactionDataFault(guardEx))
                                {
                                    effectiveTxResult = (false, TransactionValidatorService.UnreadableDataPrefix + $"{guardEx.GetType().Name}: {guardEx.Message}");
                                }

                                if(effectiveTxResult.Item1 == false)
                                {
                                    rejectBlockReason = effectiveTxResult.Item2 ?? "Unknown validation failure";
                                    ErrorLogUtility.LogError($"TX validation failed in block {block.Height}. TX: {blkTransaction.Hash}, Type: {blkTransaction.TransactionType}, From: {blkTransaction.FromAddress}, Nonce: {blkTransaction.Nonce}, Reason: {rejectBlockReason}",
                                        "BlockValidatorService.ValidateBlock()");
                                }
                                if(!Globals.GUI && !Globals.BasicCLI && !blockDownloads)
                                {
                                    //if (!txResult.Item1)
                                    //    await TransactionValidatorService.BadTXDetected(blkTransaction);
                                }
                                rejectBlock = effectiveTxResult.Item1 == false ? rejectBlock = true : false;
                                //check for duplicate tx
                                // FIND-009 FIX: Exempt vBTC V2 validator lifecycle transactions from smart-contract parsing
                                // These transactions don't have ContractUID/Function fields and should not be validated as SC TXs
                                if (blkTransaction.TransactionType != TransactionType.TX &&
                                    blkTransaction.TransactionType != TransactionType.ADNR &&
                                    blkTransaction.TransactionType != TransactionType.VOTE &&
                                    blkTransaction.TransactionType != TransactionType.VOTE_TOPIC &&
                                    blkTransaction.TransactionType != TransactionType.DSTR &&
                                    blkTransaction.TransactionType != TransactionType.RESERVE && 
                                    blkTransaction.TransactionType != TransactionType.NFT_SALE &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_VALIDATOR_REGISTER &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_VALIDATOR_EXIT &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_CONTRACT_CREATE &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_TRANSFER &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_CANCEL &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_COIN_PIN &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_S3C_VAULT_MOVE &&
                                    blkTransaction.TransactionType != TransactionType.VALIDATOR_EVIDENCE &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_VOTE &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_BRIDGE_LOCK &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_BRIDGE_UNLOCK &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_BRIDGE_BURN_REFUND &&
                                    blkTransaction.TransactionType != TransactionType.VFX_SHIELD &&
                                    blkTransaction.TransactionType != TransactionType.VFX_UNSHIELD &&
                                    blkTransaction.TransactionType != TransactionType.VFX_PRIVATE_TRANSFER &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_SHIELD &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_UNSHIELD &&
                                    blkTransaction.TransactionType != TransactionType.VBTC_V2_PRIVATE_TRANSFER &&
                                    !VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(blkTransaction.TransactionType))
                                {
                                    if (blkTransaction.Data != null)
                                    {
                                        try
                                        {
                                            AccountStateTrei? stateTreiAcct = null;
                                            stateTreiAcct = StateData.GetSpecificAccountStateTrei(blkTransaction.FromAddress);
                                            var scInfo = TransactionUtility.GetSCTXFunctionAndUID(blkTransaction);
                                            if (!scInfo.Item1)
                                            {
                                                // A contract transaction whose data names no contract and function: a pure
                                                // reading of the transaction's own data, the same on every node.
                                                NoteRefusedForItsContents(block);
                                                DbContext.Rollback("BlockValidatorService.ValidateBlock()-contractCall", $"Bad TX: {blkTransaction.Hash} | Reason: its data names no contract and function");
                                                return false;
                                            }

                                            string scUID = scInfo.Item3;
                                            string function = scInfo.Item4;
                                            JArray? scDataArray = scInfo.Item5;
                                            bool skip = scInfo.Item2;

                                            if (scDataArray != null && skip)
                                            {
                                                var scData = scDataArray[0];

                                                function = (string?)scData["Function"];

                                                if (!string.IsNullOrWhiteSpace(function))
                                                {
                                                    switch(function)
                                                    {
                                                        case "Transfer()":
                                                            {
                                                                // The sender's other contract transactions in the block, each read once for the block.
                                                                if (siblings.OtherCallOnContract(blkTransaction, (string?)scData["ContractUID"]))
                                                                    rejectBlock = true;
                                                            }
                                                            break;
                                                        case "Burn()":
                                                            {
                                                                // The sender's other contract transactions in the block, each read once for the block.
                                                                if (siblings.OtherCallOnContract(blkTransaction, (string?)scData["ContractUID"]))
                                                                    rejectBlock = true;
                                                            }
                                                            break;
                                                        case string i when i == "TokenTransfer()" || i == "TokenBurn()":
                                                            {
                                                                var otherTxs = block.Transactions.Where(x => x.FromAddress == blkTransaction.FromAddress && x.Hash != blkTransaction.Hash).ToList();
                                                                if (otherTxs.Count() > 0)
                                                                {
                                                                    decimal xferBurnAmount = 0.0M;
                                                                    var originaljobj = TextReads.ObjectParse(blkTransaction.Data);
                                                                    var tokenTicker = originaljobj["TokenTicker"]?.ToObject<string?>();
                                                                    var amount = originaljobj["Amount"]?.ToObject<decimal?>();

                                                                    if (amount == null)
                                                                        rejectBlock = true;

                                                                    var tokenAccount = stateTreiAcct.TokenAccounts?.Where(x => x.TokenTicker == tokenTicker).FirstOrDefault();

                                                                    if (tokenAccount == null)
                                                                        rejectBlock = true;

                                                                    xferBurnAmount += amount.Value;

                                                                    foreach (var otx in otherTxs)
                                                                    {
                                                                        if (otx.TransactionType == TransactionType.FTKN_TX)
                                                                        {
                                                                            if (otx.Data != null)
                                                                            {
                                                                                var memscInfo = siblingCalls.Info(otx);
                                                                                if (!memscInfo.Item2 && memscInfo.Item1)
                                                                                {
                                                                                    var jobj = siblingCalls.Object(otx);
                                                                                    var otscUID = jobj["ContractUID"]?.ToObject<string?>();
                                                                                    var otFunction = jobj["Function"]?.ToObject<string?>();

                                                                                    if (otscUID == scUID)
                                                                                    {
                                                                                        var otTokenTicker = jobj["TokenTicker"]?.ToObject<string?>();
                                                                                        var otAmount = jobj["Amount"]?.ToObject<decimal?>();
                                                                                        if (otFunction != null)
                                                                                        {
                                                                                            if (otFunction == "TokenTransfer()" || otFunction == "TokenBurn()")
                                                                                            {
                                                                                                if (otAmount != null)
                                                                                                {
                                                                                                    if (otTokenTicker == tokenTicker)
                                                                                                    {
                                                                                                        xferBurnAmount += otAmount.Value;
                                                                                                    }

                                                                                                }
                                                                                            }
                                                                                        }
                                                                                    }
                                                                                }
                                                                            }
                                                                        }
                                                                    }

                                                                    if (xferBurnAmount > tokenAccount.Balance) 
                                                                        rejectBlock = true; //failed due to overspend/overburn
                                                                }
                                                            }
                                                            break;
                                                        default: { } break;
                                                    }
                                                        
                                                }
                                            }
                                        }
                                        catch
                                        {
                                            rejectBlock = true;
                                        }
                                    }
                                }

                                // vBTC V2 Transfer: Block-level overspend check.
                                // Iterates per-contract outflows (single shape → one entry, multi
                                // shape → one per input, see VBTCService.GetVbtcV2TransferOutflows)
                                // so single and multi transfers from the same sender in one block
                                // are jointly accounted and cannot combine to overspend a contract.
                                // For single-shaped TXs this is behaviorally identical to the
                                // pre-multi guard (a null/invalid shape yields no outflows → skip).
                                if (blkTransaction.TransactionType == TransactionType.VBTC_V2_TRANSFER && !rejectBlock)
                                {
                                    try
                                    {
                                        var vbtcOutflows = VbtcOutflows(blkTransaction);
                                        if (vbtcOutflows.Any())
                                        {
                                            foreach (var (vbtcScUID, vbtcAmount) in vbtcOutflows)
                                            {
                                                if (rejectBlock)
                                                    break;

                                                // Sum all outflows for the same sender + contract in this block
                                                var blockTotal = siblings.OnVault(blkTransaction, vbtcScUID, vbtcAmount);
                                                bool sameContractSibling = blockTotal.OthersDraw;

                                                // Reserve single-flight: at most ONE reserve exit per sender+contract
                                                // may be in flight — a block carrying two is invalid regardless of balance.
                                                if (blkTransaction.FromAddress.StartsWith("xRBX") && sameContractSibling)
                                                    rejectBlock = true;

                                                // Check against sender's vBTC balance
                                                var scState = SmartContractStateTrei.GetSmartContractState(vbtcScUID);
                                                if (scState != null && !rejectBlock)
                                                {
                                                    // Reserve sends defer the ledger debit until unlock — subtract
                                                    // in-flight pending amounts (rows are written at block-apply on
                                                    // every node, so this is deterministic).
                                                    decimal pendingReserveOut = blkTransaction.FromAddress.StartsWith("xRBX")
                                                        ? ReserveTransactions.GetPendingVBTCTransferTotal(blkTransaction.FromAddress, vbtcScUID, blkTransaction.Hash)
                                                        : 0M;

                                                    bool isOwner = blkTransaction.FromAddress == scState.OwnerAddress;
                                                    if (!isOwner && VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasLedger(scState))
                                                    {
                                                        var receivedPlusSent = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.ReceivedPlusSent(scState, blkTransaction.FromAddress);
                                                        decimal vbtcBalance = receivedPlusSent - pendingReserveOut;

                                                        if (blockTotal.Exceeds(vbtcBalance))
                                                            rejectBlock = true; // vBTC overspend in block
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    catch
                                    {
                                        rejectBlock = true;
                                    }
                                }
                            }
                            else
                            {
                                //do nothing as its the coinbase fee
                            }

                            if (rejectBlock)
                            {
                                refusedTransaction = blkTransaction;
                                break;
                            }
                        }

                        if (refusedTransaction != null)
                        {
                            var rejectBlockTxHash = refusedTransaction.Hash;
                            // A record the block carried that replaced others here is put back when this attempt ends.
                            if (Bitcoin.Services.BridgeCasterConsensus.IsCommitteeRefusal(rejectBlockReason))
                                NoteCommitteeRefusal(committeeRefusal, undoCarriedRecord == null ? heldBeforeTransactions : null);

                            // Blocks at several heights can arrive out of order. Count across heights, but
                            // allow time for a good copy to arrive and clear the count before starting a restore.
                            if (!validateOnly && IsStateCorruptionSignal(rejectBlockReason) && !NodeStateFaultException.SeenInCurrentWatch
                                && HasTransactionEvidence(refusedTransaction, block, rejectBlockReason))
                            {
                                var now = TxFailureClockForTests?.Invoke() ?? Environment.TickCount64;
                                FirstTxFailureAt ??= now;
                                _txFailCount++;

                                if (_txFailCount >= TX_FAIL_RECOVERY_THRESHOLD && now - FirstTxFailureAt.Value >= TxFailureWaitMs)
                                {
                                    // RECOVERY-SPAM-FIX: if recovery is already exhausted near this height
                                    // and we flagged it recently, there is nothing new to do — stay quiet.
                                    var alreadyExhausted = _lastTxFailRestoreHeight >= 0
                                        && Math.Abs(Globals.LastBlock.Height - _lastTxFailRestoreHeight) <= 20;
                                    var throttled = alreadyExhausted
                                        && (DateTime.UtcNow - _lastRecoveryExhaustedLogUtc).TotalMinutes < RECOVERY_EXHAUSTED_LOG_INTERVAL_MINUTES;

                                    if (!throttled)
                                    {
                                        var failures = _txFailCount;
                                        ClearTransactionFailures();
                                        LogUtility.Log(
                                            $"[ValidateBlock] STATE-REBUILD-TRIGGER: {failures} consecutive TX-validation failures " +
                                            $"(latest at block {block.Height}). Bad TX: {rejectBlockTxHash}. Reason: {rejectBlockReason}. " +
                                            $"Scheduling snapshot recovery for the current tip.",
                                            "BlockValidatorService");

                                        var tipAtFailure = Globals.LastBlock;
                                        var heightAtFailure = tipAtFailure.Height;
                                        var hashAtFailure = tipAtFailure.Hash;
                                        async Task RecoverLater()
                                        {
                                            try
                                            {
                                                await Task.Delay(100);

                                                await RecoverAfterTransactionFailures(heightAtFailure, hashAtFailure);
                                            }
                                            catch (Exception ex)
                                            {
                                                LogUtility.Log(
                                                    $"[ValidateBlock] STATE-REBUILD-ERROR: {ex.Message}",
                                                    "BlockValidatorService");
                                            }
                                        }
                                        if (ScheduleTransactionRecoveryForTests is { } schedule) schedule(RecoverLater);
                                        else _ = Task.Run(RecoverLater);
                                    }
                                }
                            }

                            NoteRefusedForItsContents(block);
                            DbContext.Rollback("BlockValidatorService.ValidateBlock()-13", $"Bad TX: {rejectBlockTxHash} | Reason: {rejectBlockReason}");
                            return result;//block rejected due to bad transaction(s)
                        }

                        // No refusal, but a store had no room for a query, or failed at one, or this node was out of memory, and a catch
                        // answered for it: a guard may have passed what it refuses on the other nodes. No verdict now; the block is judged
                        // again when it is next offered.
                        if (nodeFaults.StoreWasFull || nodeFaults.StoreFailed || nodeFaults.LackedMemory)
                        {
                            DbContext.Rollback("BlockValidatorService.ValidateBlock()-storeFull", nodeFaults.Seen?.Message ?? "");
                            return result;
                        }

                        result = true;
                        judgingContents = false; // from here the block is written: a failure is this node's

                        if (validateOnly)
                            return result;

                        // Checking a proposal leaves the tip where it was. Only taking a block ends the wait.
                        ClearTransactionFailures();

                        //For testing purposes
                        //if (block.Height == 272333)
                        //{
                        //    Console.WriteLine("Block Height Reached for debugging...");
                        //}

                        await BlockchainData.AddBlock(block, updateCLI);//add block to chain.
                        undoCarriedRecord = null; // the block is stored: its record stays (a block not stored is refused, and the records it replaced are put back)
                        committedHeight = block.Height;
                        Nodes.BlockcasterNode.NoteBlockCommitted(); // DESYNC-CLOCK-FIX: every commit path (message 7, gossip, HeightSync, download) refreshes the stall clock
                        UpdateMemBlocks(block);//update mem blocks
                        UpdateMemBlocksHashes(block);
                        CleanupMempoolAfterBlock(block);//cleanup duplicate withdrawal requests from mempool

                        var stateApplied = await ApplyAndSettleAsync(block);
                        stateDone = true;

                        AdvanceProbation(block, stateApplied);

                        // Process vBTC V2 validator registration/exit transactions
                        if (block.Transactions.Count() > 0)
                        {
                            foreach (var tx in block.Transactions)
                            {
                                // Process VBTC V2 Validator Registration
                                if (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER)
                                {
                                    try
                                    {
                                        var jobj = JObject.Parse(tx.Data);
                                        var validatorAddress = jobj["ValidatorAddress"]?.ToObject<string>();
                                        var ipAddress = jobj["IPAddress"]?.ToObject<string>();
                                        var frostPublicKey = jobj["FrostPublicKey"]?.ToObject<string>();
                                        var registrationBlockHeight = jobj["RegistrationBlockHeight"]?.ToObject<long>();
                                        var signature = jobj["Signature"]?.ToObject<string>();
                                        
                                        // FIND-007 Fix: Defense-in-depth IP validation during block processing
                                        // This should never fail if consensus validation passed, but extra safety
                                        if (!InputValidationHelper.ValidateValidatorIPAddress(ipAddress, out string ipValidationError))
                                        {
                                            ErrorLogUtility.LogError($"FIND-007 Security (Block Processing): Invalid validator IP rejected in block {block.Height}. Address: {validatorAddress}, IP: {ipAddress}, Error: {ipValidationError}", 
                                                "BlockValidatorService");
                                            // Skip saving this validator - transaction already in block, but don't register validator
                                            continue;
                                        }
                                        
                                        var vbtcValidator = new Bitcoin.Models.VBTCValidator
                                        {
                                            ValidatorAddress = validatorAddress,
                                            IPAddress = ipAddress,
                                            RegistrationBlockHeight = registrationBlockHeight ?? block.Height,
                                            LastHeartbeatBlock = block.Height,
                                            IsActive = true,
                                            FrostPublicKey = frostPublicKey ?? "PLACEHOLDER_FROST_PUBLIC_KEY",  // Public key only (key share stays private)
                                            RegistrationSignature = signature,
                                            RegisterTransactionHash = tx.Hash
                                        };
                                        
                                        // No DB save needed — VBTCValidatorRegistry derives state from block scanning

                                        // VALIDATOR-REJOIN: Hydrate NetworkValidators when a REGISTER TX is on-chain.
                                        // This is the strongest proof of validator liveness — the TX passed consensus
                                        // and was included in a committed block. Add/update as fully trusted.
                                        if (!string.IsNullOrEmpty(validatorAddress) && !string.IsNullOrEmpty(ipAddress))
                                        {
                                            var cleanIP = ipAddress.Replace("::ffff:", "");
                                            var now = TimeUtil.GetTime();
                                            if (Globals.NetworkValidators.TryGetValue(validatorAddress, out var existingNv))
                                            {
                                                // Update existing entry — reset fail counts, update IP if changed
                                                existingNv.IPAddress = cleanIP;
                                                existingNv.IsFullyTrusted = true;
                                                existingNv.LastSeen = now;
                                                existingNv.CheckFailCount = 0;
                                                Globals.NetworkValidators[validatorAddress] = existingNv;
                                            }
                                            else
                                            {
                                                // Add new entry — validator just registered on-chain
                                                var nv = new NetworkValidator
                                                {
                                                    Address = validatorAddress,
                                                    IPAddress = cleanIP,
                                                    PublicKey = "", // Will be populated via P2P handshake or proof generation fallback
                                                    IsFullyTrusted = true,
                                                    LastSeen = now,
                                                    FirstSeenAtHeight = block.Height,
                                                    CheckFailCount = 0,
                                                };
                                                Globals.NetworkValidators.TryAdd(validatorAddress, nv);
                                            }
                                            // Clear any winner failure tracking for this validator
                                            Nodes.BlockcasterNode.ClearWinnerFailures(validatorAddress);
                                            Utilities.ProofUtility.ClearProofGenerationCache();
                                            LogUtility.Log($"VALIDATOR-REJOIN: Hydrated NetworkValidators from REGISTER TX for {validatorAddress} (IP: {cleanIP}) at block {block.Height}", "BlockValidatorService");
                                        }

                                        //LogUtility.Log($"Processed VBTC V2 validator registration for {validatorAddress} at block {block.Height}", "BlockValidatorService");
                                    }
                                    catch (Exception ex)
                                    {
                                        ErrorLogUtility.LogError($"Error processing VBTC_V2_VALIDATOR_REGISTER transaction: {ex}", 
                                            "BlockValidatorService");
                                    }
                                }

                                // Process VBTC V2 Validator Exit
                                if (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT)
                                {
                                    try
                                    {
                                        var jobj = JObject.Parse(tx.Data);
                                        var validatorAddress = jobj["ValidatorAddress"]?.ToObject<string>();
                                        var exitBlockHeight = jobj["ExitBlockHeight"]?.ToObject<long>();
                                        
                                        // No DB update needed — VBTCValidatorRegistry derives state from block scanning

                                        //LogUtility.Log($"Processed VBTC V2 validator exit for {validatorAddress} at block {block.Height}", "BlockValidatorService");
                                    }
                                    catch (Exception ex)
                                    {
                                        ErrorLogUtility.LogError($"Error processing VBTC_V2_VALIDATOR_EXIT transaction: {ex}", 
                                            "BlockValidatorService");
                                    }
                                }

                                // Process VBTC V2 Validator Heartbeat (Reactivation / IP Update)
                                // Handles validators coming back online after being marked inactive,
                                // or updating their IP address after a restart.
                                if (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)
                                {
                                    try
                                    {
                                        var jobj = JObject.Parse(tx.Data);
                                        var validatorAddress = jobj["ValidatorAddress"]?.ToObject<string>();
                                        var ipAddress = jobj["IPAddress"]?.ToObject<string>();
                                        var frostPublicKey = jobj["FrostPublicKey"]?.ToObject<string>();
                                        var reactivationBlockHeight = jobj["ReactivationBlockHeight"]?.ToObject<long>();

                                        // Defense-in-depth IP validation (should never fail if consensus passed)
                                        if (!InputValidationHelper.ValidateValidatorIPAddress(ipAddress, out string ipValidationError))
                                        {
                                            ErrorLogUtility.LogError($"FIND-007 Security (Block Processing): Invalid validator IP rejected in HEARTBEAT at block {block.Height}. Address: {validatorAddress}, IP: {ipAddress}, Error: {ipValidationError}",
                                                "BlockValidatorService");
                                            continue; // Skip — don't update DB with invalid IP
                                        }

                                        // No DB save needed — VBTCValidatorRegistry derives state from block scanning

                                        // VALIDATOR-REJOIN: Hydrate NetworkValidators when a HEARTBEAT TX is on-chain.
                                        // A heartbeat TX in a committed block is the strongest proof of liveness —
                                        // the validator crafted, signed, and broadcast this TX, and it passed consensus.
                                        // This is the primary mechanism for returning validators to re-enter the
                                        // in-memory NetworkValidators pool after being evicted or after a full restart.
                                        if (!string.IsNullOrEmpty(validatorAddress) && !string.IsNullOrEmpty(ipAddress))
                                            ApplyHeartbeatRejoin(validatorAddress, ipAddress, block.Height);

                                        //LogUtility.Log($"Processed VBTC V2 validator heartbeat/reactivation for {validatorAddress} (IP: {ipAddress}) at block {block.Height}", "BlockValidatorService");
                                    }
                                    catch (Exception ex)
                                    {
                                        ErrorLogUtility.LogError($"Error processing VBTC_V2_VALIDATOR_HEARTBEAT transaction: {ex}",
                                            "BlockValidatorService");
                                    }
                                }
                            }
                        }

                        var mempool = TransactionData.GetPool();

                        // The wallet reads the contracts it received behind the block, which waits for that only so long.
                        using var walletContracts = WalletContractWork.BeginBlock();
                        if (block.Transactions.Count() > 0)
                        {
                            foreach (var localFromTransaction in block.Transactions)
                            {
                                Globals.BroadcastedTrxDict.TryRemove(localFromTransaction.Hash, out _);
                                Globals.ConsensusBroadcastedTrxDict.TryRemove(localFromTransaction.Hash, out _);

                                if (mempool != null)
                                {
                                    // Through the hash index: the whole mempool was read for each of the block's transactions
                                    // (fifth review, round 34). The same exact comparison.
                                    var mempoolTx = mempool.Find(x => x.Hash == localFromTransaction.Hash).Where(x => x.Hash == localFromTransaction.Hash);
                                    if (mempoolTx.Any())
                                    {
                                        mempool.DeleteManySafe(x => x.Hash == localFromTransaction.Hash);
                                        TransactionData.ReleasePrivateMempoolNullifiersForTx(localFromTransaction.Hash);
                                    }
                                }
                                try
                                {
                                    //Process transactions sent ->From<- wallet
                                    var fromAccount = AccountData.GetAccounts().FindOne(x => x.Address == localFromTransaction.FromAddress);
                                    if (fromAccount != null)
                                    {
                                        await BlockTransactionValidatorService.ProcessOutgoingTransaction(localFromTransaction, fromAccount, block.Height);
                                    }
                                    var reserveAccount = ReserveAccount.GetReserveAccounts()?.Where(x => x.Address == localFromTransaction.FromAddress).FirstOrDefault();
                                    if (reserveAccount != null)
                                    {
                                        //change account types
                                        await BlockTransactionValidatorService.ProcessOutgoingReserveTransaction(localFromTransaction, reserveAccount, block.Height);
                                    }
                                }
                                catch { }
                                    
                            }

                            foreach (var localToTransaction in block.Transactions)
                            {
                                string? nftSellerAddress = null;
                                Transaction? nftSellerTX = null;
                                string? nftRoyaltyAddress = null;
                                Transaction? nftRoyaltyTX = null;
                                try
                                {
                                    if (localToTransaction.TransactionType == TransactionType.NFT_SALE)
                                    {
                                        var txData = localToTransaction.Data;
                                        var jobj = JObject.Parse(txData);
                                        var function = (string?)jobj["Function"];
                                        if (function != null)
                                        {
                                            if (function == "Sale_Complete()")
                                            {
                                                var transactions = jobj["Transactions"]?.ToObject<List<Transaction>?>();
                                                if (transactions != null)
                                                {
                                                    if (transactions.Count() > 1)
                                                    {
                                                        var txToSeller = transactions.Where(x => x.Data.Contains("1/2")).FirstOrDefault();
                                                        var txToRoyaltyPayee = transactions.Where(x => x.Data.Contains("2/2")).FirstOrDefault();

                                                        nftSellerAddress = txToSeller.ToAddress;
                                                        nftSellerTX = txToSeller;

                                                        nftRoyaltyAddress = txToRoyaltyPayee.ToAddress;
                                                        nftRoyaltyTX = txToRoyaltyPayee;
                                                    }
                                                    else
                                                    {
                                                        var txToSeller = transactions.FirstOrDefault();
                                                        nftSellerAddress = txToSeller.ToAddress;
                                                        nftSellerTX = txToSeller;
                                                    }
                                                }
                                            }
                                        }

                                    }
                                }
                                catch { }
                                try
                                {
                                    //Process transactions sent ->To<- wallet
                                    var account = AccountData.GetAccounts().FindOne(x => x.Address == localToTransaction.ToAddress);

                                    if (localToTransaction.TransactionType == TransactionType.VBTC_V2_TRANSFER)
                                        SCLogUtility.Log($"VBTC-TRACE [1-BlockSeen]: TX {localToTransaction.Hash} in block {block.Height}. From: {localToTransaction.FromAddress} To: {localToTransaction.ToAddress}. Local account match: {account != null}", "BlockValidatorService");

                                    if (account != null)
                                    {
                                        await BlockTransactionValidatorService.ProcessIncomingTransactions(localToTransaction, account, block.Height);
                                    }

                                    //these are for NFT sales 1. seller 2. royalty
                                    // Only a sale payment is handed on as one: an entry of another type or function is
                                    // not this wallet's to act on, at any height.
                                    if(nftSellerAddress != null)
                                    {
                                        var nftSellerAccount = AccountData.GetAccounts().FindOne(x => x.Address == nftSellerAddress);
                                        if (nftSellerTX != null && nftSellerAccount != null && LedgerIntegrityRules.IsSalePayment(nftSellerTX))
                                        {
                                            await BlockTransactionValidatorService.ProcessIncomingTransactions(nftSellerTX, nftSellerAccount, block.Height);
                                        }
                                    }
                                    if (nftRoyaltyAddress != null)
                                    {
                                        var nftRoyaltyAccount = AccountData.GetAccounts().FindOne(x => x.Address == nftRoyaltyAddress);
                                        if (nftRoyaltyTX != null && nftRoyaltyAccount != null && LedgerIntegrityRules.IsSalePayment(nftRoyaltyTX))
                                        {
                                            await BlockTransactionValidatorService.ProcessIncomingTransactions(nftRoyaltyTX, nftRoyaltyAccount, block.Height);
                                        }
                                    }
                                    var reserveAccount = ReserveAccount.GetReserveAccounts()?.Where(x => x.Address == localToTransaction.ToAddress).FirstOrDefault();
                                    if(reserveAccount != null)
                                    {
                                        //change accounts types
                                        await BlockTransactionValidatorService.ProcessIncomingReserveTransactions(localToTransaction, reserveAccount, block.Height);
                                    }

                                    // Reserve Recover(): the TX's ToAddress is the "Reserve_Base"
                                    // sentinel, so no incoming processor fires for the RECOVERY
                                    // address — without this, seized contracts/vBTC balances never
                                    // appear in the recovery wallet until a manual account restore.
                                    if (localToTransaction.TransactionType == TransactionType.RESERVE &&
                                        localToTransaction.FromAddress != null && localToTransaction.FromAddress.StartsWith("xRBX"))
                                    {
                                        try
                                        {
                                            var reserveJobj = JObject.Parse(localToTransaction.Data);
                                            if ((string?)reserveJobj["Function"] == "Recover()")
                                            {
                                                var recoveredTo = (string?)reserveJobj["RecoveryAddress"];
                                                if (!string.IsNullOrEmpty(recoveredTo) &&
                                                    (AccountData.GetSingleAccount(recoveredTo) != null ||
                                                     ReserveAccount.GetReserveAccountSingle(recoveredTo) != null))
                                                {
                                                    await WalletContractWork.RunAsync(recoveredTo, () => AccountData.RestoreSmartContractsForAddress(recoveredTo));
                                                }
                                            }
                                        }
                                        catch { }
                                    }
                                }
                                catch { }
                            }

                            // Each reserve of this wallet the block names, as sender or receiver: its figures worked out once from the
                            // state the block left, after both passes (the receive pass adds an incoming amount to what the send
                            // pass set, and a record of a send says nothing of what the pool's upkeep gave back meanwhile).
                            await TransactionData.ReconcileReserveWallets(block.Transactions.SelectMany(t => new[] { t.FromAddress, t.ToAddress }));
                        }

                    }

                    // A recovery (Globals.BlockWriteLimitHeight) ended in this block: what it moved since its own leaves the reserve's wallet and comes to the recovery address's.
                    foreach (var (recoveredFrom, recoveredTo) in StateData.RecoveriesEndedIn(block.Height))
                    {
                        try
                        {
                            if (ReserveAccount.GetReserveAccountSingle(recoveredFrom) != null)
                                await WalletContractWork.RunAsync(recoveredFrom, StartupService.UpdateSCOwnership);
                            if (AccountData.GetSingleAccount(recoveredTo) != null || ReserveAccount.GetReserveAccountSingle(recoveredTo) != null)
                                await WalletContractWork.RunAsync(recoveredTo, () => AccountData.RestoreSmartContractsForAddress(recoveredTo));
                        }
                        catch (Exception ex) { ErrorLogUtility.LogError($"The contracts recovered to {recoveredTo} were not added to this wallet: {ex.Message}", "BlockValidatorService.ValidateBlock()"); }
                    }

                    // Auto-detect shielded notes for local wallets in real-time
                    try
                    {
                        ShieldedNoteAutoScanner.Enqueue(block); // on the scanner's own thread: never waits on a wallet (round 26)
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Shielded auto-scan error: {ex.Message}", "BlockValidatorService.ValidateBlock()");
                    }

                    await TransactionData.UpdateWalletTXTask();

                    //DbContext.Commit();

                    // Roll the oldest snapshot slot forward every SnapshotCadence blocks so fork/crash
                    // recovery can restore from a near-tip snapshot instead of a full genesis replay.
                    // On a synced node the block waits only for the copy's reads of the state to be opened; the rows are
                    // copied off this path. Gated off during initial download/resync, but for the few anchors
                    // a node needs near its last final block (StateSnapshotService.AnchorDue).
                    if ((block.Height % StateSnapshotService.SnapshotCadence == 0 || StateSnapshotService.WorkDueAtThisBlock)
                        && !Globals.IsResyncing
                        && !BlockRollbackUtility.IsResetTreisRunning)
                    {
                        // Wave 5 deep anchors: coarse-cadence slots so even a deep fork restores in
                        // minutes (never a genesis rebuild). Anchor refresh runs INSTEAD of the fine
                        // cycle on its heights — it snapshots the same state, one copy is enough.
                        // A slot to be retaken whole is copied in the background, never while a synced node's block waits.
                        await StateSnapshotService.UpdateDueCycleAsync(block.Height, block.Hash);
                    }

                    // Wave 4: publish during bootstrap too — bootstrap blocks carry seed attestations.
                    if (!validateOnly && !blockDownloads && ConsensusCertificateRules.SupportsConsensusCertificate(block.Version))
                        _ = ConsensusAttestationPublisher.PublishLocalAsync(block);

                    return result;//block accepted
                }
                else
                {
                    //Genesis Block
                    result = true;
                    await BlockchainData.AddBlock(block);
                    committedHeight = block.Height;
                    if (!await ApplyStateAsync(block))
                        StateTreiStatusService.SetIncompleteApply($"Incomplete state application at block {block.Height}.");
                    stateDone = true;
                    BlockApplyRecord.Done(block);
                    DbContext.Commit();
                    return result;
                }
                

            }
            catch (Exception ex) {
                // The block and the state are separate stores: a failure after the block was written leaves the state behind
                // it. Flagged first, so it is not snapshotted or trusted as synced whatever the rollback below does.
                // Once the state is in, a failure is the wallet's or the pool's, and holds nothing back.
                if (committedHeight != null && !stateDone)
                    StateTreiStatusService.SetIncompleteApply($"An error after block {committedHeight} was committed, before its state was in: {ex.Message}");
                // A throw while the block's contents were judged (its transactions' amounts adding up past what a decimal
                // holds, a transaction that cannot be read) that is no fault of this node is thrown on every node alike:
                // the block is refused for its contents, as it is when a rule refuses it.
                // A block the note itself cannot read is refused all the same, without one.
                if (judgingContents && committedHeight == null && StateData.IsTransactionDataFault(ex))
                {
                    try { NoteRefusedForItsContents(block); } catch (Exception) { }
                }
                DbContext.Rollback("BlockValidatorService.ValidateBlock()-14");
                Console.WriteLine($"Error: {ex.ToString()}");
                if (committedHeight != null)
                    ErrorLogUtility.LogError($"[ValidateBlock] An error after block {committedHeight} was committed: {ex.Message}.{(stateDone ? "" : " The state trie is flagged.")}", "BlockValidatorService.ValidateBlock()");
            }
            finally
            {
                // Every refusal after the record went in returns through here.
                if (undoCarriedRecord != null)
                {
                    try { undoCarriedRecord(); }
                    catch (Exception ex) { ErrorLogUtility.LogError($"[ValidateBlock] Could not undo the record of refused block {block.Height}: {ex.Message}", "BlockValidatorService.ValidateBlock()"); }
                }
                StagedBlockArrival.Judged();
                if (!lockKeptForExit) try { ValidateBlockSemaphore.Release(); } catch { }
            }
                        
            return false;
        }

        //This method does not add block or update any treis
        public static async Task<bool> ValidateBlockForTask(Block block, bool ignoreAdjSignatures, bool blockDownloads = false)
        {
            using var noRequestBudget = VerifiedXCore.Trillium.ContractReadScope.Suspend(); // as ValidateBlock
            using var room = StoreRoom.ForABlock();
            using var judging = MembershipChain.Judging(block);
            using var nodeFaults = NodeStateFaultException.Watching();
            // A vault's figures, read once per vault for the block's transactions (VaultFigureReads), not once per transaction.
            using var vaultFigures = VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Open();
            // And each vault's keys, read once per vault for the same (VaultKeyCheckReads).
            using var vaultKeys = VerifiedXCore.Bitcoin.Attestation.VaultKeyCheckReads.Open();
            using var pendingTransfers = new ReserveTransactions.BlockReads();
            // The read work of the contract bodies the block's transactions carry, summed as each is judged (from
            // ContractBlockReadBudgetHeight a block holds at most Globals.MaxBlockContractReadWork).
            using var blockReadWork = VerifiedXCore.Trillium.ContractReadWork.BeginBlock();
            bool result = false;

            if (block == null) return result; //null block submitted. reject 
            if (GenesisRules.Refusal(block) != null) return false;
            if (Globals.DatabaseCorruptionDetected) return result; // a node whose block store misses blocks produces none (ValidateBlockOnce)

            if (block.Height != 0)
            {
                var verifyBlockSig = SignatureService.VerifySignature(block.Validator, block.Hash, block.ValidatorSignature);

                //validates the signature of the validator that crafted the block
                if (verifyBlockSig != true)
                {
                    ValidatorLogUtility.Log("Block failed with bad validator signature", "BlockValidatorService.ValidateBlockForTask()");
                    return result;//block rejected due to failed validator signature
                }

                // From the VRF height: the producer's VRF proof and the chain's mix (BlockVrf).
                if (BlockVrf.Refusal(block, BlockVrf.PreviousOf(block)) is { } vrfRefusal)
                {
                    ValidatorLogUtility.Log($"Block refused: {vrfRefusal}", "BlockValidatorService.ValidateBlockForTask()");
                    return result;
                }
            }

            if(block.Height != 0)
            {
                //ensures the timestamps being produced are correct
                var prevTimestamp = Globals.LastBlock.Timestamp;
                if (prevTimestamp > block.Timestamp || IsAheadOfClock(block.Timestamp, TimeUtil.GetTime()))
                {
                    return result;
                }
            }

            //Validates that the block has same chain ref
            if (block.ChainRefId != BlockchainData.ChainRef)
            {
                ValidatorLogUtility.Log("Block validated failed due to Chain Reference ID's being different", "BlockValidatorService.ValidateBlockForTask()");
                return result;//block rejected due to chainref difference
            }

            var blockVersion = BlockVersionUtility.GetBlockVersion(block.Height);

            if (block.Version != blockVersion)
            {
                ValidatorLogUtility.Log("Block validated failed due to block versions not matching", "BlockValidatorService.ValidateBlockForTask()");
                return result;
            }

            var newBlock = new Block
            {
                Height = block.Height,
                Timestamp = block.Timestamp,
                Transactions = block.Transactions,
                Validator = block.Validator,
                ChainRefId = block.ChainRefId,
                TotalValidators = block.TotalValidators,
                ValidatorAnswer = block.ValidatorAnswer,
                VrfProof = block.VrfProof,
                VrfMix = block.VrfMix,
                MembershipRun = block.MembershipRun,
            };

            newBlock.Build();

            //This will also check that the prev hash matches too
            if (!newBlock.Hash.Equals(block.Hash))
            {
                ValidatorLogUtility.Log("Block validated failed due to block hash not matching", "BlockValidatorService.ValidateBlockForTask()");
                return result;//block rejected
            }

            if (!block.HasTheRoot(newBlock.MerkleRoot)) // its own number of transactions too: the block built anew has the right one
            {
                ValidatorLogUtility.Log("Block validated failed due to merkel root not matching", "BlockValidatorService.ValidateBlockForTask()");
                return result;//block rejected
            }
            if (MembershipChain.RunRefusal(block) is { } runRefusal)
            {
                ValidatorLogUtility.Log($"Block refused: its membership records: {runRefusal}", "BlockValidatorService.ValidateBlockForTask()");
                return result;
            }
            var blockCoinBaseResult = BlockchainData.ValidateBlock(block); //this checks the coinbase tx

            //Need to check here the prev hash if it is correct!

            if (blockCoinBaseResult == false)
                return result;//block rejected

            if (block.Transactions.Count() > 0)
            {
                if (block.Transactions.Count(t => PrivateTransactionTypes.IsPrivateTransaction(t.TransactionType)) > Globals.MaxPrivateTxPerBlock)
                    return result;

                if (LedgerIntegrityRules.OverTransactionCap(block.Transactions, block.Height))
                    return result;

                if (!blockDownloads && block.Transactions.Any(t =>
                    t.FromAddress != "Coinbase_TrxFees" && t.FromAddress != "Coinbase_BlkRwd"
                    && PrivateTransactionTypes.IsPrivateTransaction(t.TransactionType)))
                {
                    var plonkBatch = PlonkProofVerifier.TryValidatePrivateProofsInBlock(block, blockDownloads);
                    if (!plonkBatch.ok)
                        return result;
                }

                //validate transactions.
                bool rejectBlock = false;
                var blockPrivateNullifierKeys = new HashSet<string>();
                var blockBridgeStateTask = new Bitcoin.Services.BridgeIntraBlockGuard.State();
                var blockDebitStateTask = new SameBlockDebitGuard.State { BlockHeight = block.Height }; // NEW-07
                var blockAttestStateTask = new VerifiedXCore.Bitcoin.Attestation.BtcAttestBlockRules.State(); // one Bitcoin report per block
                var blockNftStepsTask = new LedgerIntegrityRules.NftStepState(); // D18: a contract moved or sold, not both
                LedgerIntegrityRules.NormalizeTransactionHeights(block); // NEW-13
                // In the order receivers validate it (ValidateBlock): the running per-block guards give their verdicts in
                // that order, and the producer checks its own block with this method.
                foreach (Transaction transaction in InValidationOrder(block.Transactions))
                {
                    if (transaction.FromAddress != "Coinbase_TrxFees" && transaction.FromAddress != "Coinbase_BlkRwd")
                    {
                        var txResult = await TransactionValidatorService.VerifyTX(transaction, blockDownloads, false, false, null, skipPrivatePlonkProofVerification: !blockDownloads, blockHeight: block.Height, blockTimestamp: block.Timestamp, blockValidator: block.Validator);
                        var effectiveTxResult = txResult;
                        if (txResult.Item1 && PrivateTransactionTypes.IsPrivateTransaction(transaction.TransactionType))
                        {
                            if (!MempoolNullifierTracker.TryAddBlockScopedNullifiers(transaction, blockPrivateNullifierKeys, out var nulErr, block.Height))
                                effectiveTxResult = (false, nulErr ?? "Duplicate nullifier within block.");
                        }
                        try
                        {
                            if (effectiveTxResult.Item1 && block.Height >= Globals.BridgeIntraBlockGuardHeight
                                && Bitcoin.Services.BridgeIntraBlockGuard.AppliesTo(transaction.TransactionType))
                            {
                                var (bridgeOk, bridgeReason) = Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(transaction, blockBridgeStateTask, block.Height);
                                if (!bridgeOk) effectiveTxResult = (false, bridgeReason);
                            }
                            if (effectiveTxResult.Item1)
                            {
                                var (debitOk, debitReason) = SameBlockDebitGuard.TryRegister(transaction, blockDebitStateTask);
                                if (!debitOk) effectiveTxResult = (false, debitReason);
                            }
                            if (effectiveTxResult.Item1)
                            {
                                var (attestOk, attestReason) = VerifiedXCore.Bitcoin.Attestation.BtcAttestBlockRules.TryRegister(transaction, blockAttestStateTask);
                                if (!attestOk) effectiveTxResult = (false, attestReason);
                            }
                            if (effectiveTxResult.Item1 && LedgerIntegrityRules.RegisterNftStepInBlock(transaction, blockNftStepsTask, block.Height) is { } nftStepTask)
                                effectiveTxResult = (false, nftStepTask);
                            if (effectiveTxResult.Item1 && LedgerIntegrityRules.CarriedReadOverBlockBudget(blockReadWork.Units, block.Height) is { } overReadTask)
                                effectiveTxResult = (false, overReadTask);
                        }
                        catch (Exception guardEx) when (StateData.IsTransactionDataFault(guardEx))
                        {
                            effectiveTxResult = (false, TransactionValidatorService.UnreadableDataPrefix + $"{guardEx.GetType().Name}: {guardEx.Message}");
                        }
                        rejectBlock = effectiveTxResult.Item1 == false ? rejectBlock = true : false;
                        if (rejectBlock)
                        {
                            RemoveTxFromMempool(transaction);//this should not happen, but if client did fail to properly handle tx it will reject it here.
                        }
                    }
                    else { }//do nothing as its the coinbase fee

                    if (rejectBlock)
                        break;
                }

                

                if (rejectBlock)
                {
                    ValidatorLogUtility.Log("Block validated failed due to transactions not validating", "BlockValidatorService.ValidateBlockForTask()");
                    return result;//block rejected due to bad transaction(s)
                }

                if (!ConsensusCertificateVerifier.VerifyOrNotRequired(block))
                    return result;

                if (nodeFaults.StoreWasFull || nodeFaults.StoreFailed || nodeFaults.LackedMemory)
                    return result; // no verdict, as in ValidateBlock

                result = true;
            }
            return result;//block accepted
        }

        private static void RemoveTxFromMempool(Transaction tx) => VerifiedXCore.Utilities.SafeTask.Forget(RemoveTxFromMempoolAsync(tx), "BlockValidatorService.RemoveTxFromMempool");

        private static async Task RemoveTxFromMempoolAsync(Transaction tx)
        {
            var mempool = TransactionData.GetPool();
            if(mempool != null)
            {
                if (TransactionData.PoolHasMoreThan(mempool, 0))
                {
                    mempool.DeleteManySafe(x => x.Hash == tx.Hash);
                    TransactionData.ReleasePrivateMempoolNullifiersForTx(tx.Hash);
                }
            }
        }

    }
}
