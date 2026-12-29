using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using System.Collections.Concurrent;
using System.Text;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Caster consensus service for burn exits (both burnForExit and burnForBTCExit).
    /// Implements BurnAlert broadcasting, lowest-hash-wins proposal/confirmation rounds,
    /// ProcessedBurnRegistry, stuck exit detection, FROST coordination for BTC exits,
    /// and catch-up sync on startup.
    /// </summary>
    public static class BurnExitConsensusService
    {
        private static readonly ConcurrentDictionary<string, ProcessedBurnRecord> _processedBurns = new();
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitProposal>> _proposals = new();
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitConfirmation>> _confirmations = new();

        private const int STUCK_EXIT_BLOCK_THRESHOLD = 50;
        private const int COMPLETED_TTL_HOURS = 24;
        private const int FAILED_TTL_HOURS = 1;
        /// <summary>The longest text field a burn alert may carry (a burn id, a lock id, an address).</summary>
        public const int MaxAlertFieldLength = 128;
        /// <summary>The largest amount a burn alert may name, in BTC: all the bitcoin there can be.</summary>
        public const decimal MaxAlertAmount = 21_000_000M;
        /// <summary>
        /// The most burns one caster's alerts may hold here that this node has not found on Base, whether still to be
        /// looked up, being looked up, or looked up and not there. A burn found on Base no longer counts, so a caster reporting real
        /// burns is never held back by it.
        /// </summary>
        public const int MaxUnverifiedAlertsPerCaster = 32;
        /// <summary>Minutes an alerted burn that has not been found on Base is kept before it is dropped.</summary>
        public const int UNVERIFIED_ALERT_TTL_MINUTES = 60;
        /// <summary>
        /// The most burns of one Base transaction that one caster's alerts may hold here before this node has found them
        /// on Base. A transaction with more burns than this has the rest taken from the other casters' alerts and from
        /// this node's own watch of Base.
        /// </summary>
        public const int MaxUnverifiedAlertsPerTransaction = 8;
        /// <summary>The longest signature a proposal or confirmation may carry (a signature and its public key are about 190 characters).</summary>
        public const int MaxRoundSignatureLength = 512;
        private const int CONSENSUS_CHECK_INTERVAL_MS = 15_000;
        private const int PROPOSAL_WAIT_MS = 8_000;
        private const int CONFIRMATION_WAIT_MS = 8_000;

        public enum BurnExitType { BtcExit, VfxPoolUnlock }
        public enum BurnExitStatus { Pending, InConsensus, ConsensusReached, VfxTxCreated, FrostInProgress, Complete, Failed }

        public class ProcessedBurnRecord
        {
            public string BaseBurnTxHash { get; set; } = "";
            public BurnExitType ExitType { get; set; }
            public BurnExitStatus Status { get; set; } = BurnExitStatus.Pending;
            public string VfxLockId { get; set; } = "";
            public string BtcDestination { get; set; } = "";
            /// <summary>VFX destination address for V3 pool-based unlocks (VfxPoolUnlock exit type).</summary>
            public string VfxDestinationAddress { get; set; } = "";
            public decimal Amount { get; set; }
            public string BurnerAddress { get; set; } = "";
            /// <summary>The least payout the holder named on Base (Globals.ExitMinPayoutHeight), as read from the burn; 0 when none.</summary>
            public long MinPayoutSats { get; set; }
            public long DetectedAtBlock { get; set; }
            /// <summary>
            /// The VFX height the record entered its current round state at (a round started, consensus reached, an exit
            /// sent, signing begun); 0 before. The stuck-exit check counts from it or from DetectedAtBlock, whichever is
            /// later: counted from detection alone, a burn whose rounds took more than the threshold to agree was taken
            /// for stuck as soon as they did.
            /// </summary>
            public long StateSinceBlock { get; set; }
            /// <summary>Unix seconds at which this node's round on the burn reached consensus; 0 before.</summary>
            public long ConsensusReachedAt { get; set; }
            /// <summary>
            /// The handler whose later rounds this node rejoined (<see cref="RejoinsItsHandlersRound"/>), how often, and the
            /// stuck-exit clock as it stood at the first rejoin: a rejoined round does not set that handler's clock back.
            /// </summary>
            public string RejoinedHandler { get; set; } = "";
            public int Rejoins { get; set; }
            public long RejoinClockFrom { get; set; }
            /// <summary>When (unix seconds, this node's clock) this node last rejoined that handler's round; 0 for never.</summary>
            public long LastRejoinAt { get; set; }
            public DateTime DetectedAt { get; set; } = DateTime.UtcNow;
            public string HandlerCasterAddress { get; set; } = "";
            public List<CasterConsensusVote> ConsensusVotes { get; set; } = new();
            public string CompletionVfxTxHash { get; set; } = "";
            /// <summary>The VFX height a pool unlock's transaction was broadcast at (0 before).</summary>
            public long CompletionBroadcastAtBlock { get; set; }
            /// <summary>The VFX height at which this node saw the chain hold a pool unlock's redemption (0 before): from there it is watched for a reorganisation that removes it.</summary>
            public long RedemptionSeenAtBlock { get; set; }
            /// <summary>The VFX height at which the chain was first found without that redemption (0 while it holds it).</summary>
            public long RedemptionMissingSinceBlock { get; set; }
            /// <summary>Whether the burn was paid back by a refund (Globals.BridgeBurnRefundHeight) this node sent or found on chain: that refund is watched for a reorganisation as a pool unlock is.</summary>
            public bool IsRefund { get; set; }
            public string BtcTxHash { get; set; } = "";
            /// <summary>Serialized BtcExitWithdrawalRecord list for stuck exit COMPLETE retry.</summary>
            public string BtcWithdrawalsJson { get; set; } = "";
            /// <summary>Serialized PoolUnlockAllocation list — the original allocations reserved by EXIT_TO_BTC.</summary>
            public string AllocationsJson { get; set; } = "";
            /// <summary>
            /// The parts of a Bitcoin exit whose vaults could not pay, until the FAIL transaction that gives their locks back
            /// is mined. The exit's completion is not sent before (FailedPartsClosed).
            /// </summary>
            public List<PoolUnlockAllocation> FailedParts { get; set; } = new();
            /// <summary>The locks the pool unlock or exit this caster last sent as the burn's handler draws (SentPlanLostALock); null before.</summary>
            [Newtonsoft.Json.JsonIgnore] internal List<PoolUnlockAllocation>? SentPlan { get; set; }
            /// <summary>Unix seconds before which no new consensus round is attempted (backoff after a transient failure).</summary>
            public long NextAttemptAt { get; set; }
            /// <summary>Rounds in a row that did not reach the threshold: how long the next retry waits (RetryDelaySeconds).</summary>
            public int FailedRounds { get; set; }
            /// <summary>The caster whose alert created this record; empty when this node saw the burn itself.</summary>
            public string AlertedBy { get; set; } = "";
            /// <summary>Whether this node has found the burn on Base.</summary>
            public bool FoundOnBase { get; set; }

            /// <summary>
            /// Known only from a caster's alert and not found on Base by this node: waiting to be looked up, being looked
            /// up, or looked up and not there. Each counts against the caster until the record is dropped.
            /// </summary>
            internal bool IsUnverifiedAlert => AlertedBy.Length > 0 && !FoundOnBase;

            /// <summary>
            /// Whether the exit type, amount, destination and burner are what Base holds (this node read the event, or
            /// corrected the record from it), not what a peer's alert claimed: only then are they judged on.
            /// </summary>
            public bool FieldsFromBase { get; set; }

            /// <summary>Taken to start a round (Pending to InConsensus) and to correct the record from the watch of Base, so a
            /// round never reads fields being changed: the type its evidence check reads is the one it started with.</summary>
            [Newtonsoft.Json.JsonIgnore] internal object Sync { get; } = new();

            /// <summary>
            /// Whether the pool could pay this exit to VFX as last judged, for the block at Height and the amount and
            /// destination it was judged for (VfxExitCannotBePaid): planned once a block, not at each vote it reads.
            /// </summary>
            [Newtonsoft.Json.JsonIgnore] internal (long Height, decimal Amount, string Destination, bool CannotPay)? VfxExitPayableCheck { get; set; }

            /// <summary>
            /// What the round whose votes the record holds agreed to do (<see cref="RoundAction"/>): an unlock or exit, or a
            /// refund and its reason. Empty when no round's votes are held, or they were held before this was kept.
            /// </summary>
            public string ConsensusAction { get; set; } = "";

            /// <summary>
            /// Committee casters this burn's elections pass over (<see cref="ElectHandler"/>) for
            /// <see cref="PassOverBlocks"/> blocks: one whose proposal not every caster held when it elected
            /// (<see cref="NotSeenByAll"/>), and one elected whose exit never reached the chain (CheckForStuckExits). With
            /// the block height it was passed over at.
            /// </summary>
            [Newtonsoft.Json.JsonIgnore] internal ConcurrentDictionary<string, long> PassedOverHandlers { get; } = new(StringComparer.Ordinal);

            /// <summary>
            /// The kind of the seats' attestation (BurnAttestations.BtcExit, PoolExit or Refund) this caster waits for the chain
            /// to record before the burn's round (<see cref="WaitsForItsAttestation"/>); empty when it waits for none.
            /// </summary>
            [Newtonsoft.Json.JsonIgnore] internal string AwaitedAttestation { get; set; } = "";
            /// <summary>Times in a row the burn's round waited for its attestation: how long the next wait is (RetryDelaySeconds).</summary>
            [Newtonsoft.Json.JsonIgnore] internal int AttestationWaits { get; set; }
        }

        /// <summary>Backoff after the burn could not be verified on Base (RPC unreachable).</summary>
        private const int EVIDENCE_RETRY_BACKOFF_SECONDS = 300;
        private static long _lastNoRpcLogAt;

        public class BurnAlert
        {
            public string BaseBurnTxHash { get; set; } = "";
            public BurnExitType ExitType { get; set; }
            public string VfxLockId { get; set; } = "";
            public string BtcDestination { get; set; } = "";
            /// <summary>VFX destination address for V3 pool-based unlocks.</summary>
            public string VfxDestinationAddress { get; set; } = "";
            public decimal Amount { get; set; }
            public string BurnerAddress { get; set; } = "";
            public string SenderCasterAddress { get; set; } = "";
            /// <summary>Unix seconds the alert was signed (freshness window).</summary>
            public long Timestamp { get; set; }
            /// <summary>Sender's VFX signature over <see cref="BridgeCasterConsensus.BuildAlertMessage"/>.</summary>
            public string Signature { get; set; } = "";
        }

        public class BurnExitProposal
        {
            public string BaseBurnTxHash { get; set; } = "";
            public string ProposerCasterAddress { get; set; } = "";
            public string ProposerHash { get; set; } = "";
            /// <summary>Unix seconds the proposal was signed (freshness window).</summary>
            public long Timestamp { get; set; }
            /// <summary>Proposer's VFX signature over <see cref="BridgeCasterConsensus.BuildProposalMessage"/>.</summary>
            public string Signature { get; set; } = "";
        }

        public class BurnExitConfirmation
        {
            public string BaseBurnTxHash { get; set; } = "";
            public string ConfirmingCasterAddress { get; set; } = "";
            public string AgreedHandlerAddress { get; set; } = "";
            /// <summary>Bound vote signature (burn/type/amount/destination/ts) — reused in the on-chain tx.</summary>
            public string Signature { get; set; } = "";
            public long Timestamp { get; set; }
            /// <summary>Signature over <see cref="BridgeCasterConsensus.BuildConfirmationHandlerMessage"/> — binds the agreed handler.</summary>
            public string HandlerSignature { get; set; } = "";
        }

        /// <summary>
        /// The committee an exit's casters elect, verify and count against: that of the next block, the block whose
        /// validation checks the exit's votes and the height its signers check the leader at
        /// (FrostSigningAuthorization.IsCommitteeCaster). Read at the tip, a rotation taking effect at the next block made
        /// the elected handler one the signers refused, and a one-vault exit failed (#292). From Globals.SlashBurnHeight a
        /// caster slashed, exited or holding no bond as of the tip is not of it: it is not elected, and its proposal, alert or confirmation counts for
        /// nothing; the votes required stay the whole committee's (<see cref="RequiredCasterSignatures"/>).
        /// </summary>
        internal static HashSet<string> ExitCommittee() => BridgeCasterConsensus.CountingCommitteeForHeight((Globals.LastBlock?.Height ?? 0) + 1);

        /// <summary>
        /// Adaptive majority of the COMMITTEE for the current height — the same set and threshold
        /// consensus validation applies to the votes, so a handler never ships a vote set its own
        /// admission would reject.
        /// </summary>
        public static int RequiredCasterSignatures =>
            BridgeCasterConsensus.RequiredVotesFor(BridgeCasterConsensus.GetCommitteeForHeight((Globals.LastBlock?.Height ?? 0) + 1));

        /// <summary>
        /// Background loop: catch-up sync on startup, then monitor pending burns and drive consensus.
        /// </summary>
        public static async Task ConsensusLoop(CancellationToken ct = default)
        {
            while (!Globals.IsChainSynced && !ct.IsCancellationRequested)
                await Task.Delay(5_000, ct);

            LogUtility.Log("[BurnExitConsensus] Consensus loop started. Running catch-up sync.", "BurnExitConsensusService");
            await CatchUpSync();

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    PruneExpiredRecords();
                    await ConsensusTick(CheckForStuckExits, ProcessPendingBurns);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"[BurnExitConsensus] Error: {ex.Message}", "BurnExitConsensusService.ConsensusLoop()");
                }
                await Task.Delay(CONSENSUS_CHECK_INTERVAL_MS, ct);
            }
        }

        private static Task? _stuckExitLane;

        /// <summary>
        /// One turn of the loop. The retries of exits that stopped (CheckForStuckExits) run in a lane of their own, one turn of
        /// them at a time: they run their rounds one after another, and run first they held every round for a burn newly
        /// alerted by another caster until the last of them ended (after a restart, one for each exit the chain holds
        /// failed). New burns' rounds start each turn whatever the lane is doing.
        /// </summary>
        internal static async Task ConsensusTick(Func<Task> stuckCheck, Func<Task> processPending)
        {
            if (_stuckExitLane == null || _stuckExitLane.IsCompleted)
                _stuckExitLane = Task.Run(async () =>
                {
                    try { await stuckCheck(); }
                    catch (Exception ex) { ErrorLogUtility.LogError($"[BurnExitConsensus] Stuck-exit check: {ex.Message}", "BurnExitConsensusService.ConsensusTick()"); }
                });
            await processPending();
        }

        /// <summary>Blocks the catch-up sync reads at a time.</summary>
        internal const long CatchUpChunkBlocks = 5_000;

        /// <summary>
        /// The first block the catch-up sync reads: the last <see cref="RedemptionWatchBlocks"/>, and from
        /// Globals.FinalityEnforceHeight every block above the last final one too, since a redemption is watched until its
        /// block is final (<see cref="RedemptionWatchOver"/>). Read from 500 back alone, a caster restarted during a stall of
        /// finality lost every unlock older than that, and a reorganisation removing one left its holder unpaid. With no
        /// final height to read, the state's last final checkpoint.
        /// </summary>
        internal static long CatchUpScanFrom(long currentHeight)
        {
            var from = Math.Max(0, currentHeight - RedemptionWatchBlocks);
            if (currentHeight + 1 < Globals.FinalityEnforceHeight) return from;
            var final = VerifiedXCore.Services.Finality.FinalThrough()
                ?? (VerifiedXCore.Services.Finality.LastFinal() is { } last ? VerifiedXCore.Services.FinalityVote.HeightOf(last.Epoch) : -1);
            return Math.Max(0, Math.Min(from, final + 1));
        }

        /// <summary>
        /// Catch-up sync on startup. Scans recent VFX blocks for already-processed burns
        /// to prevent duplicate handling after a caster restart.
        /// </summary>
        private static async Task CatchUpSync()
        {
            try
            {
                var currentHeight = Globals.LastBlock?.Height ?? 0;
                var scanFrom = CatchUpScanFrom(currentHeight);
                var blocksDb = BlockData.GetBlocks();
                if (blocksDb == null) return;
                if (currentHeight - scanFrom > RedemptionWatchBlocks)
                    LogUtility.Log($"[BurnExitConsensus] Catch-up sync reads {currentHeight - scanFrom + 1} blocks, from {scanFrom}: those above the last final one.", "BurnExitConsensusService");

                int syncedCount = 0;
                // Read a chunk at a time: a stall of finality can leave many blocks to read.
                for (var chunkFrom = scanFrom; chunkFrom <= currentHeight; chunkFrom += CatchUpChunkBlocks)
                foreach (var block in blocksDb.Find(b => b.Height >= chunkFrom && b.Height < chunkFrom + CatchUpChunkBlocks && b.Height <= currentHeight).ToList())
                {
                    if (block.Transactions == null || !block.Transactions.Any()) continue;
                    foreach (var tx in block.Transactions)
                    {
                        if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_UNLOCK ||
                            tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK ||
                            tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC ||
                            tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE ||
                            tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_BURN_REFUND)
                        {
                            try
                            {
                                // As written: a refund carries the destination text its burner named, whatever that says.
                                var txObj = ConsensusData.ParseObjectNoDates(tx.Data ?? "{}");
                                var burnTxHash = txObj["ExitBurnTxHash"]?.ToString() ??
                                                txObj["BaseBurnTxHash"]?.ToString() ?? "";
                                if (string.IsNullOrEmpty(burnTxHash)) continue;

                                if (!_processedBurns.ContainsKey(burnTxHash))
                                {
                                    var unlock = tx.TransactionType is TransactionType.VBTC_V2_BRIDGE_UNLOCK or TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK;
                                    var refund = tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_BURN_REFUND;
                                    _processedBurns.TryAdd(burnTxHash, new ProcessedBurnRecord
                                    {
                                        BaseBurnTxHash = burnTxHash,
                                        ExitType = unlock ? BurnExitType.VfxPoolUnlock : BurnExitType.BtcExit,
                                        // A pool unlock or a refund read from a recent block can still be removed by a reorganisation.
                                        RedemptionSeenAtBlock = tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK || refund ? block.Height : 0,
                                        IsRefund = refund,
                                        Status = BurnExitStatus.Complete,
                                        CompletionVfxTxHash = tx.Hash,
                                        DetectedAt = DateTime.UtcNow.AddHours(-12),
                                        DetectedAtBlock = block.Height
                                    });
                                    syncedCount++;
                                }
                            }
                            catch { }
                        }
                    }
                }
                LogUtility.Log($"[BurnExitConsensus] Catch-up sync complete. Marked {syncedCount} burns as processed.", "BurnExitConsensusService");
                var reloaded = ReloadUnfinishedWatchedExits(currentHeight);
                if (reloaded > 0)
                    LogUtility.Log($"[BurnExitConsensus] Took up {reloaded} exit(s) on watched vaults the chain holds open or has failed.", "BurnExitConsensusService");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[BurnExitConsensus] Catch-up sync error: {ex.Message}", "BurnExitConsensusService");
            }
            await Task.CompletedTask;
        }

        /// <summary>
        /// The exits on watched vaults the chain holds open or has failed, taken up again after a restart. Following an
        /// open exit, and making a failed one again, rested on this caster's memory: the catch-up above marks every
        /// bridge transaction of its last 500 blocks complete and reads nothing older, so once the committee had
        /// restarted (a rolling upgrade) an exit failed by rule afterwards was never made again and its burn stayed
        /// unpaid (fifth review, round 23). Each is looked at again by the stuck-exit check: followed while the chain
        /// holds it open, made again once failed.
        /// </summary>
        internal static int ReloadUnfinishedWatchedExits(long currentHeight)
        {
            var reloaded = 0;
            List<VBTCBridgeBtcExitState> exits;
            try { exits = VBTCBridgeBtcExitState.GetCollection().FindAll().ToList(); }
            catch { return 0; }
            foreach (var exit in exits)
            {
                if ((exit.IsComplete && !exit.IsFailedRecord) || string.IsNullOrEmpty(exit.BaseBurnTxHash) || !Attestation.BtcWithdrawals.IsWatchedExit(exit)) continue; // a failed exit is closed too
                // A failed exit whose burn the chain has refunded is finished: the refund is the end of the burn. It is held as
                // a refund the chain carries and watched like one, so a reorganisation that removes the refund puts the burn to
                // a new round (ReopenUnlocksTheChainLost); the catch-up above may have marked it complete from the exit alone.
                if (exit.IsFailedRecord && IsBurnRefundedOnChain(exit.BaseBurnTxHash))
                {
                    var refunded = _processedBurns.GetOrAdd(exit.BaseBurnTxHash, hash => new ProcessedBurnRecord
                    {
                        BaseBurnTxHash = hash, ExitType = BurnExitType.BtcExit, BtcDestination = exit.BtcDestination, Amount = exit.Amount,
                        BurnerAddress = exit.BaseBurner ?? "", DetectedAtBlock = currentHeight,
                    });
                    if (!refunded.IsRefund) FollowRedemptionOnChain(refunded, currentHeight);
                    continue;
                }
                _processedBurns[exit.BaseBurnTxHash] = new ProcessedBurnRecord
                {
                    BaseBurnTxHash = exit.BaseBurnTxHash,
                    ExitType = BurnExitType.BtcExit,
                    BtcDestination = exit.BtcDestination,
                    Amount = exit.Amount,
                    Status = BurnExitStatus.VfxTxCreated,
                    CompletionVfxTxHash = exit.IsFailedRecord ? "" : exit.ExitTxHash,
                    AllocationsJson = exit.AllocationsJson ?? "",
                    MinPayoutSats = exit.MinPayoutSats,
                    BurnerAddress = exit.BaseBurner ?? "",
                    DetectedAtBlock = currentHeight,
                };
                reloaded++;
            }
            return reloaded;
        }

        internal static ProcessedBurnRecord? ProcessedBurnForTests(string baseBurnTxHash) =>
            _processedBurns.TryGetValue(baseBurnTxHash, out var r) ? r : null;

        /// <summary>Whether this node holds a record of the burn, in any state (a failed one is held until it is pruned).</summary>
        internal static bool Tracks(string baseBurnTxHash) => _processedBurns.ContainsKey(baseBurnTxHash);

        /// <summary>
        /// Whether the chain has redeemed this burn or holds an exit for it. After a restart the watcher reads back over
        /// a stretch of Base (round 23); burns already paid there are passed over, not voted on again.
        /// </summary>
        private static bool ChainHasTheBurn(string baseBurnTxHash)
        {
            try { return VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(baseBurnTxHash); }
            catch { return false; }
        }

        /// <summary>Process pending burns that haven't entered consensus yet.</summary>
        private static async Task ProcessPendingBurns()
        {
            if (!BaseBridgeService.IsEnabled)
            {
                // Cannot verify burns on Base: do not propose, do not vote. Log once a minute, not per burn per tick.
                var t = TimeUtil.GetTime();
                if (t - _lastNoRpcLogAt >= 60 && _processedBurns.Values.Any(r => r.Status == BurnExitStatus.Pending))
                {
                    _lastNoRpcLogAt = t;
                    LogUtility.Log("[BurnExitConsensus] Base bridge RPC/contract not configured on this caster; burn consensus is skipped until it is.", "BurnExitConsensusService");
                }
                return;
            }

            var now = TimeUtil.GetTime();
            if (!Globals.IsBlockCaster) return;
            // A Bitcoin exit too small to be paid fails after its round anyway: it is given up before it takes a slot.
            // From Globals.BridgeBurnRefundHeight it goes to a refund round instead (RefundReasonFor).
            foreach (var unpayable in DueForARound(_processedBurns.Values, now).Where(r => IsUnpayableBtcExit(r) && RefundReasonFor(r, VBTCService.NextBlockHeight) == null))
            {
                unpayable.Status = BurnExitStatus.Failed;
                LogUtility.Log($"[BurnExitConsensus] {unpayable.BaseBurnTxHash}: a Bitcoin exit of {unpayable.Amount} BTC is below the {BtcWithdrawalsMinExitPartSats} sats a vault's part of an exit must be; not put to a round.", "BurnExitConsensusService");
            }
            // Fair and first come: see SweepOrder. RunRounds starts rounds in this order.
            var pendingBurns = WithoutRedeemed(SweepOrder(DueForARound(_processedBurns.Values, now)));

            await RunRounds(pendingBurns.Select(b => b.BaseBurnTxHash).ToList(), RunConsensusRound, MaxConcurrentRounds);
        }

        /// <summary>
        /// The burns of a sweep that still need a round. A pending burn this node has sent nothing for, and whose
        /// redemption the chain has completed (the pool unlock is applied, the refund is recorded, or Bitcoin has paid the
        /// exit), was paid through another caster's round: it is not put to rounds nobody else joins. A pool unlock or a
        /// refund is held as complete and watched like any other seen on chain, so that this caster still knows the burn,
        /// and votes on it, if a reorganisation removes the payment; any other is dropped. An exit the chain still holds open is kept as it
        /// is: it may fail and need a new round.
        /// </summary>
        internal static List<ProcessedBurnRecord> WithoutRedeemed(List<ProcessedBurnRecord> sweep, Func<string, bool>? redeemed = null)
        {
            var kept = new List<ProcessedBurnRecord>();
            var tip = Globals.LastBlock?.Height ?? 0;
            foreach (var record in sweep)
            {
                bool paid, dropped = false;
                lock (record.Sync) // a round starts under it: one that has started keeps its record
                {
                    var redeemedOnChain = record.Status == BurnExitStatus.Pending && record.BtcTxHash.Length == 0
                        && (redeemed ?? RedemptionIsComplete)(record.BaseBurnTxHash);
                    // A refund ends the burn even when this caster's record still names the exit it followed before the
                    // refund round (it went back to pending when its own round fell short): it takes no more rounds.
                    var refunded = redeemedOnChain && record.ExitType == BurnExitType.BtcExit && IsBurnRefundedOnChain(record.BaseBurnTxHash);
                    paid = refunded || (redeemedOnChain && record.CompletionVfxTxHash.Length == 0);
                    if (paid && (record.ExitType == BurnExitType.VfxPoolUnlock || refunded))
                    {
                        record.Status = BurnExitStatus.Complete;
                        record.IsRefund = refunded;
                        if (refunded) record.CompletionVfxTxHash = ""; // the failed exit's hash is not the refund's
                        record.RedemptionSeenAtBlock = Math.Max(1, tip);
                        record.RedemptionMissingSinceBlock = 0;
                        // The chain paying the burn shows it is one: a record a caster's alert made is no longer an alert
                        // this node could not verify, and is kept for the whole watch.
                        record.FoundOnBase = true;
                    }
                    else if (paid)
                        dropped = _processedBurns.TryRemove(new KeyValuePair<string, ProcessedBurnRecord>(record.BaseBurnTxHash, record));
                }
                if (!paid) { kept.Add(record); continue; }
                _proposals.TryRemove(record.BaseBurnTxHash, out _);
                _confirmations.TryRemove(record.BaseBurnTxHash, out _);
                LogUtility.Log($"[BurnExitConsensus] {record.BaseBurnTxHash} is redeemed on chain; its pending record is {(dropped ? "dropped" : "complete")}.", "BurnExitConsensusService");
            }
            return kept;
        }

        private static bool RedemptionIsComplete(string baseBurnTxHash)
        {
            try { return VBTCBridgeConsumedBurn.IsConsumed(baseBurnTxHash); }
            catch { return false; }
        }

        /// <summary>Whether the chain holds a refund of the whole burn (Globals.BridgeBurnRefundHeight).</summary>
        private static bool IsBurnRefundedOnChain(string baseBurnTxHash) => VBTCBridgeRefundState.IsBurnRefunded(baseBurnTxHash);

        /// <summary>
        /// How many burns' rounds run at once. A round mostly waits (for proposals, then confirmations), and one at a time
        /// a holder's many one-satoshi burns kept every other exit waiting behind them in the sweep.
        /// </summary>
        internal const int MaxConcurrentRounds = 16;

        /// <summary>Runs each burn's round, at most <paramref name="maxConcurrent"/> at once.</summary>
        internal static async Task RunRounds(IReadOnlyList<string> burns, Func<string, Task> round, int maxConcurrent)
        {
            using var gate = new SemaphoreSlim(Math.Max(1, maxConcurrent));
            await Task.WhenAll(burns.Select(async burn =>
            {
                await gate.WaitAsync();
                await RoundSlots.WaitAsync(); // shared with the rounds a caster rejoins (RejoinsItsHandlersRound)
                try { await round(burn); }
                catch (Exception ex) { ErrorLogUtility.LogError($"[BurnExitConsensus] Round for {burn} failed: {ex.Message}", "BurnExitConsensusService.RunRounds()"); }
                finally { RoundSlots.Release(); gate.Release(); }
            }));
        }

        /// <summary>
        /// The rounds this caster runs at once, the sweep's and those it rejoins when a handler holds a round again, counted
        /// together: at most <see cref="MaxConcurrentRounds"/>.
        /// </summary>
        private static readonly SemaphoreSlim RoundSlots = new(MaxConcurrentRounds, MaxConcurrentRounds);

        private const long RetryBackoffBaseSeconds = 30;
        private const long RetryBackoffMaxSeconds = 300;

        /// <summary>
        /// The wait before a burn whose round did not reach the threshold is tried again: 30 s, doubling with each such
        /// round, at most 5 minutes (within one election window). It went straight back into every sweep.
        /// </summary>
        internal static long RetryDelaySeconds(int failedRounds) =>
            Math.Min(RetryBackoffMaxSeconds, RetryBackoffBaseSeconds << Math.Clamp(failedRounds - 1, 0, 10));

        /// <summary>One exit is built and sent at a time, as the sweep did when rounds ran one by one: two handlers' plans
        /// drawn from the same locks at once would conflict.</summary>
        private static readonly SemaphoreSlim ExecutionGate = new(1, 1);

        /// <summary>
        /// How long an exit's turn lasts at most after it is sent, waiting for its transaction to be in a block (which is
        /// when its locks are drawn): about five blocks. An exit not mined by then is left to RetryUnminedPoolUnlocks.
        /// </summary>
        internal static readonly TimeSpan MostAnExitHoldsTheTurn = TimeSpan.FromSeconds(60);

        /// <summary>How often a handler waiting for its turn to execute sends the casters its confirmation again (<see cref="NoteStillQueued"/>).</summary>
        internal static TimeSpan QueuedHandlerNoticeInterval { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>How recent a handler's own confirmation of itself is, at most, for the casters to take it as still holding its turn.</summary>
        internal const long QueuedHandlerNoticeFreshSeconds = 150;

        /// <summary>
        /// The most blocks past the stuck threshold a handler that says it still holds its turn is left to it: about the
        /// longest its turn waits behind the exits a sweep can hand it (<see cref="MaxRoundsPerSweep"/> of them, each holding
        /// the turn up to <see cref="MostAnExitHoldsTheTurn"/> after it is sent). Past it the handler is passed over as before.
        /// </summary>
        internal const long QueuedHandlerMostExtraBlocks = 200;

        /// <summary>
        /// The handler of a burn whose round has reached consensus, waiting for its turn to execute: its confirmation of
        /// itself, signed anew, goes to the other casters, who hold it as its newest (<see cref="HandlerHoldsItsTurn"/>).
        /// The round's votes are kept as they were.
        /// </summary>
        private static async Task NoteStillQueued(ProcessedBurnRecord record, ConcurrentDictionary<string, BurnExitConfirmation> held)
        {
            var timestamp = TimeUtil.GetTime();
            var next = VBTCService.NextBlockHeight;
            if (WhyItWaitsForItsRefund(record, next) != null) return;            // signed anew, it would be for a payout now
            var notice = new BurnExitConfirmation
            {
                BaseBurnTxHash = record.BaseBurnTxHash,
                ConfirmingCasterAddress = Globals.ValidatorAddress,
                AgreedHandlerAddress = Globals.ValidatorAddress,
                Signature = SignMessageWithValidatorKey(RoundVoteMessage(record, timestamp, next)),
                Timestamp = timestamp,
                HandlerSignature = SignMessageWithValidatorKey(BridgeCasterConsensus.BuildConfirmationHandlerMessage(record.BaseBurnTxHash, Globals.ValidatorAddress, Globals.ValidatorAddress, timestamp)),
            };
            held[Globals.ValidatorAddress] = notice;
            LogUtility.Log($"[BurnExitConsensus] {record.BaseBurnTxHash}: waiting for its turn to execute; told the casters this handler still holds it.", "BurnExitConsensusService");
            await BroadcastToAllCasters("BurnExitConfirmation", notice);
        }

        /// <summary>
        /// Whether another caster elected as a burn's handler is still waiting for its turn to execute, as it says: within
        /// <see cref="QueuedHandlerMostExtraBlocks"/> blocks past the stuck threshold, this node holds the handler's own
        /// confirmation of itself stamped within <see cref="QueuedHandlerNoticeFreshSeconds"/> of now. The stuck-exit check
        /// leaves such a burn to its handler: counted from consensus, a handler queued behind other exits was passed over
        /// and a new round held while it was about to pay the burn.
        /// </summary>
        internal static bool HandlerHoldsItsTurn(ProcessedBurnRecord r, long tip, long now)
        {
            var handler = r.HandlerCasterAddress;
            if (r.Status != BurnExitStatus.ConsensusReached || handler.Length == 0 || handler == Globals.ValidatorAddress) return false;
            if (tip - StuckClockFrom(r) > STUCK_EXIT_BLOCK_THRESHOLD + QueuedHandlerMostExtraBlocks) return false;
            return _confirmations.TryGetValue(r.BaseBurnTxHash, out var held) && held.TryGetValue(handler, out var own)
                && own.AgreedHandlerAddress == handler && Math.Abs(now - own.Timestamp) <= QueuedHandlerNoticeFreshSeconds;
        }

        /// <summary>
        /// Whether the transaction this caster sent for the exit is in a committed block whose state is applied, so the locks
        /// it drew read as drawn: one lookup in the recent blocks' transaction hashes (Globals.MemBlocks, filled as a block is
        /// committed, before its state is applied) and the height the state is applied through. The lock and exit records
        /// were read whole each second of the wait.
        /// </summary>
        internal static bool SentTransactionIsInABlock(ProcessedBurnRecord record) =>
            !string.IsNullOrEmpty(record.CompletionVfxTxHash)
            && Globals.MemBlocks.TryGetValue(record.CompletionVfxTxHash, out var minedAt)
            && StateData.StateAppliedThrough >= minedAt;

        /// <summary>
        /// Whether the exit just run left a transaction whose locks the next exit's plan must see drawn: a Bitcoin exit sent
        /// as a VFX transaction or on to its FROST signing, or a VFX pool unlock broadcast (complete for this caster, its
        /// locks drawn only once it is mined). A refund draws no lock, so the next exit does not wait for it to be mined.
        /// </summary>
        internal static bool SentAnExit(ProcessedBurnRecord record, long tipBefore) =>
            record.Status is BurnExitStatus.VfxTxCreated or BurnExitStatus.FrostInProgress
            || (record.Status == BurnExitStatus.Complete && !record.IsRefund
                && record.CompletionBroadcastAtBlock > 0 && record.CompletionBroadcastAtBlock >= tipBefore);

        /// <summary>A round short of the threshold: the burn waits (<see cref="RetryDelaySeconds"/>) before it is tried again.</summary>
        internal static long NoteShortRound(ProcessedBurnRecord record, long now)
        {
            record.FailedRounds++;
            var wait = RetryDelaySeconds(record.FailedRounds);
            record.NextAttemptAt = now + wait;
            record.Status = BurnExitStatus.Pending;
            return wait;
        }

        /// <summary>
        /// When this node's own mempool would not take the exit transaction (it holds one on the same locks): nothing was
        /// sent, so the burn goes back to wait a short while and is planned again from the locks as they are then. Marked
        /// failed instead, as any send failure was, this caster gave the burn up. True when that is the case.
        /// </summary>
        internal static bool NotSentIsRetried(ProcessedBurnRecord record, string? reason, string what)
        {
            // Base not answering when the transaction's burn was looked up again is no verdict on the burn either: asked
            // again later, as the look-up before the round is. Nor is this caster's own nonce falling behind its state
            // (another of its transactions mined meanwhile): built again, it takes the new one.
            if (!TransactionData.IsMempoolRefusal(reason) && !BaseCouldNotBeRead(reason) && !VerifiedXCore.Services.TransactionValidatorService.IsNonceRefusal(reason)) return false;
            var wait = NoteShortRound(record, TimeUtil.GetTime());
            LogUtility.Log($"[BurnExitConsensus] {what} for burn {record.BaseBurnTxHash} not sent ({reason}); planned again in {wait} s.",
                "BurnExitConsensusService");
            return true;
        }

        /// <summary>
        /// Whether an exit transaction's refusal says Base has given no final answer about its burn yet (no provider
        /// answered, none has the receipt, or its block is not final), as distinct from Base answering that the
        /// transaction is not the burn. A refusal is text; the look-up's "not yet" is carried in it by one phrase
        /// (BaseBridgeService.NotYetOnBase).
        /// </summary>
        internal static bool BaseCouldNotBeRead(string? reason) => BaseBridgeService.IsNotYet(reason);

        /// <summary>
        /// Whether a lock the plan draws on no longer holds the part the plan takes from it (drawn, in full or in part, since
        /// the plan was made, or unlocked), or would keep less than its vault's smallest position after it: the plan is
        /// stale, and one made from the locks as they are now can pay the burn. The same test as for a sent plan
        /// (<see cref="SentPlanLostALock"/>).
        /// </summary>
        internal static bool PlanLostALock(List<PoolUnlockAllocation>? plan)
        {
            if (plan is not { Count: > 0 }) return false;
            try
            {
                var keepsMinimum = VBTCService.NextBlockHeight >= Globals.VaultRemainderMinimumHeight;
                return plan.Any(a => a != null && (VBTCBridgeLockState.GetByLockId(a.LockId) is not { } held
                    || held.IsUnlocked || held.RemainingAmount < a.UnlockAmount || held.RemainingAmountSats < (long)(a.UnlockAmount * 100_000_000M)
                    || keepsMinimum && Attestation.BtcVaultLedger.LockRemainderRefusal(held, a.UnlockAmount) != null));
            }
            catch { return false; }
        }

        /// <summary>
        /// What a burn becomes when its EXIT_TO_BTC transaction was not sent. This node's mempool refusing it (it holds an
        /// exit on the same locks) is judged first: nothing was sent, and the burn is planned again shortly. Its reason says
        /// the transaction conflicts with one "already" waiting, which the check below read as another caster's exit and
        /// marked the burn complete, out of every retry. The burn is handled only when the chain holds it (another caster's
        /// exit reserved it). A plan one of whose locks no longer holds its part (drawn since the plan was made) is made again
        /// shortly from the locks as they are then (<see cref="PlanLostALock"/>): read as handled because its refusal said "already", the burn left every
        /// retry here until its record expired a day later. Anything else failed.
        /// </summary>
        internal static void NoteExitNotSent(ProcessedBurnRecord record, string? reason)
        {
            var err = reason ?? string.Empty;
            if (NotSentIsRetried(record, err, "EXIT_TO_BTC"))
                return;

            if (ChainHasTheBurn(record.BaseBurnTxHash))
            {
                record.Status = BurnExitStatus.Complete;
                LogUtility.Log($"[BurnExitConsensus] EXIT_TO_BTC for burn {record.BaseBurnTxHash} not sent ({err}); the chain already holds the burn — treating as handled.",
                    "BurnExitConsensusService.ExecuteBtcExit()");
                return;
            }

            if (PlanLostALock(record.SentPlan))
            {
                var wait = NoteShortRound(record, TimeUtil.GetTime());
                LogUtility.Log($"[BurnExitConsensus] EXIT_TO_BTC for burn {record.BaseBurnTxHash} not sent ({err}); planned again in {wait} s.",
                    "BurnExitConsensusService.ExecuteBtcExit()");
                return;
            }

            record.Status = BurnExitStatus.Failed;
            ErrorLogUtility.LogError($"[BurnExitConsensus] VFX EXIT_TO_BTC broadcast failed: {err}. No BTC was sent. Stuck exit will retry.",
                "BurnExitConsensusService.ExecuteBtcExit()");
        }

        /// <summary>
        /// The burns the sweep takes now: pending, and past their retry time, or waiting for an attestation the chain has
        /// recorded since (every caster holding the burn takes it to its round at once, together).
        /// </summary>
        internal static List<ProcessedBurnRecord> DueForARound(IEnumerable<ProcessedBurnRecord> records, long now) =>
            records.Where(r => r.Status == BurnExitStatus.Pending && (r.NextAttemptAt <= now || AttestationRecorded(r))).ToList();

        private static bool AttestationRecorded(ProcessedBurnRecord r)
        {
            if (r.AwaitedAttestation.Length == 0) return false;
            try { return BurnAttestations.Row(r.BaseBurnTxHash, r.AwaitedAttestation) != null; }
            catch { return false; }
        }

        /// <summary>
        /// From the seats' roles height a burn is attested before its round is held (TM-X2): this caster, holding the burn and
        /// having read it on Base itself, asks the seats and sends the attestation (BurnAttestations.EnsureAttestedAsync), and
        /// the round waits until the chain records it. True when it waits: the burn is pending again, asked again after
        /// <see cref="RetryDelaySeconds"/> or as soon as the attestation is recorded (<see cref="DueForARound"/>).
        /// The attestation is chain state, so it outlasts a change of committee: whichever casters hold the burn once it is
        /// mined take it to a round together, and the handler sends the exit at once. Asked for by the elected handler alone,
        /// after the round, a wait took the burn out of the round's hands: the handler's next round was one no other caster
        /// joined (they held the burn as agreed), and a committee change in between left no caster to pay it.
        /// </summary>
        internal static async Task<bool> WaitsForItsAttestation(ProcessedBurnRecord record)
        {
            var next = VBTCService.NextBlockHeight;
            var claim = BurnAttestations.Active(next) ? ClaimOf(record, RefundReasonFor(record, next) != null, next) : null;
            if (claim == null || await BurnAttestations.EnsureAttestedAsync(claim) is not { } waits)
            {
                record.AwaitedAttestation = "";
                record.AttestationWaits = 0;
                return false;
            }
            var wait = RetryDelaySeconds(++record.AttestationWaits);
            lock (record.Sync)
            {
                record.AwaitedAttestation = claim.BurnType;
                record.NextAttemptAt = TimeUtil.GetTime() + wait;
                record.Status = BurnExitStatus.Pending;
            }
            LogUtility.Log($"[BurnExitConsensus] Burn {record.BaseBurnTxHash} waits for the seats' attestation before its round: {waits}; asked again in {wait} s, or once the attestation is recorded.", "BurnExitConsensusService");
            return true;
        }

        /// <summary>
        /// Whether a burn waits because it may have been given back on Base: a rewind removed its refund, or its holder's
        /// cancellation, and this node still holds that (SignedRequestCarry). Until a refund of it is due again here, this caster
        /// proposes, votes for and sends nothing that pays it: it would be paid twice. Nor a refund while a Bitcoin payment signed
        /// for an exit of it that a rewind removed may still confirm, or has. Also while what is held cannot be read.
        /// </summary>
        private static bool WaitsForItsRefund(ProcessedBurnRecord record, long next)
        {
            if (WhyItWaitsForItsRefund(record, next) is not { } why) return false;
            var wait = NoteShortRound(record, TimeUtil.GetTime());
            LogUtility.Log($"[BurnExitConsensus] Burn {record.BaseBurnTxHash} waits ({why}); asked again in {wait} s.", "BurnExitConsensusService");
            return true;
        }

        private static string? WhyItWaitsForItsRefund(ProcessedBurnRecord record, long next)
        {
            try
            {
                // A cancellation alone has given nothing back yet, and where the exit's payment may be signed it is that payment the burn has.
                var paidInBitcoin = FROST.SignedRequestCarry.ExitPartsToKeep(record.BaseBurnTxHash) != null;
                var givenBack = FROST.SignedRequestCarry.HoldsGivenBack(record.BaseBurnTxHash, refundOnly: paidInBitcoin);
                if (RefundReasonFor(record, next) != null)
                    return paidInBitcoin && !givenBack ? "a rewind removed its exit, and a Bitcoin payment signed for that may still confirm or has: it is not refunded" : null;
                return givenBack ? "a rewind removed its refund or its cancellation, and it may have been given back on Base: it is put to no payout" : null;
            }
            catch (Exception ex) { return $"what this node holds over a rewind could not be read: {ex.Message}"; }
        }

        /// <summary>
        /// Whether a burn's exit waits for the vaults a rewind removed it from: a Bitcoin payment signed for it there may still
        /// confirm, or has (SignedRequestCarry.ExitPartsToKeep), so on others the burn would be paid twice, and those cannot give their
        /// parts now, or none of the vaults outside <paramref name="excluded"/> the rest. <paramref name="plan"/>: the exit with those parts as they were; null when the
        /// burn is free to be planned on any.
        /// </summary>
        internal static bool WaitsForItsVaults(ProcessedBurnRecord record, HashSet<string>? excluded, out List<PoolUnlockAllocation>? plan)
        {
            plan = null;
            string why;
            try
            {
                if (FROST.SignedRequestCarry.ExitPartsToKeep(record.BaseBurnTxHash) is not { } keep) return false;
                plan = BridgePoolUnlockService.ComputeExitPlanOn(keep, record.Amount, excluded, VBTCService.NextBlockHeight, record.BtcDestination, record.BaseBurnTxHash);
                if (plan != null) return false;
                why = $"a Bitcoin payment signed for its exit before a rewind may still confirm, or has, and the exit cannot be made with that part as it was now ({string.Join(", ", keep.Select(p => $"{p.Key}: {p.Value} sats"))} of {record.Amount} BTC)";
            }
            catch (Exception ex) { why = $"what this node holds over a rewind could not be read: {ex.Message}"; }
            var wait = NoteShortRound(record, TimeUtil.GetTime());
            LogUtility.Log($"[BurnExitConsensus] The exit of burn {record.BaseBurnTxHash} is not made again yet ({why}); asked again in {wait} s.", "BurnExitConsensusService.ExecuteBtcExit()");
            return true;
        }

        /// <summary>
        /// Takes up a burn whose refund a rewind removed and that cannot go back as it was signed, for a round on it with new votes.
        /// Its refund was final, so no caster follows it any more. Read on Base again by its round, as any burn taken up.
        /// </summary>
        internal static async Task TakeUpAgain(BridgeBurnRefundRules.Refund refund)
        {
            if (!Globals.IsBlockCaster || Tracks(refund.BurnId)) return;
            var vfxExit = BridgeBurnRefundRules.RefundsAVfxExit(refund.Reason);
            await HandleDetectedBurn(refund.BurnId, vfxExit ? BurnExitType.VfxPoolUnlock : BurnExitType.BtcExit, "", vfxExit ? "" : refund.Destination,
                refund.AmountSats / 100_000_000M, refund.Burner, vfxDestinationAddress: vfxExit ? refund.Destination : "");
        }

        /// <summary>As above, a burn whose exit to Bitcoin a rewind removed and that cannot go back as it was signed: made again by a round on it.</summary>
        internal static async Task TakeUpAgain(string burnId, string btcDestination, long amountSats, string burner)
        {
            if (!Globals.IsBlockCaster || Tracks(burnId)) return;
            await HandleDetectedBurn(burnId, BurnExitType.BtcExit, "", btcDestination, amountSats / 100_000_000M, burner);
        }

        /// <summary>How many burns one sweep takes (two waves of rounds): the rest wait for the next sweep, so a sweep ends and the stuck-exit check runs.</summary>
        internal const int MaxRoundsPerSweep = 2 * MaxConcurrentRounds;
        /// <summary>How many of one burner's burns one sweep takes.</summary>
        internal const int MaxRoundsPerBurnerPerSweep = 2;

        private static long BtcWithdrawalsMinExitPartSats => Attestation.BtcWithdrawals.MinExitPartSats;

        /// <summary>
        /// A Bitcoin exit below the least a vault's part of an exit must be (its fee and an output above dust): it cannot be
        /// paid, and its exit is refused after the round. Judged only on fields taken from Base (FieldsFromBase), never on
        /// what a peer's alert claims.
        /// </summary>
        internal static bool IsUnpayableBtcExit(ProcessedBurnRecord r) =>
            r.ExitType == BurnExitType.BtcExit && r.FieldsFromBase && (long)(r.Amount * 100_000_000M) < BtcWithdrawalsMinExitPartSats;

        /// <summary>
        /// Why a burn's round agrees on a refund instead of an exit, judged for the block at <paramref name="nextHeight"/>,
        /// or null: from Globals.BridgeBurnRefundHeight a Bitcoin exit below the smallest part a vault pays; from
        /// Globals.BridgeUnpayableBurnRefundHeight also a Bitcoin exit to a destination that is not an address on this
        /// network, and an exit to VFX below the smallest position that no pool unlock can pay to its destination; from
        /// Globals.UnplannableBurnRefundHeight also a larger exit to VFX that no pool unlock can pay because of the vaults'
        /// minimums (BridgeBurnRefundRules.ReasonRefusal accepts the same reasons).
        /// </summary>
        internal static string? RefundReasonFor(ProcessedBurnRecord r, long nextHeight)
        {
            if (nextHeight < Globals.BridgeBurnRefundHeight) return null;
            if (r.ExitType == BurnExitType.VfxPoolUnlock)
                return nextHeight >= Globals.BridgeUnpayableBurnRefundHeight && VfxExitCannotBePaid(r, nextHeight)
                    ? (BelowSmallestPosition(r) ? VBTCBridgeRefundState.BelowSmallestPositionReason : VBTCBridgeRefundState.NoUnlockPlanReason)
                    : null;
            if (r.ExitType != BurnExitType.BtcExit) return null;
            // From Globals.ExitHolderControlHeight an exit its holder cancelled is refunded (the validators' rule, the same state).
            if (Attestation.BtcWithdrawals.ExitCancelledByHolder(r.BaseBurnTxHash, nextHeight)) return VBTCBridgeRefundState.HolderCancelledReason;
            if ((long)(r.Amount * 100_000_000M) < BtcWithdrawalsMinExitPartSats) return VBTCBridgeRefundState.BelowSmallestExitReason;
            // No exit to a destination that is not a Bitcoin address on this network is accepted (BtcWithdrawals.ExitRefusal).
            if (nextHeight >= Globals.BridgeUnpayableBurnRefundHeight && !Attestation.BtcCanonicalWithdrawal.TryDestinationScript(r.BtcDestination, out _))
                return VBTCBridgeRefundState.UnpayableBtcDestinationReason;
            // From Globals.ExitMinPayoutHeight an exit that carried the holder's minimum and was failed by rule is refunded,
            // not made again: it could not be paid at that minimum.
            if (nextHeight >= Globals.ExitMinPayoutHeight && BridgeBurnRefundRules.FailedMinPayoutExit(r.BaseBurnTxHash, nextHeight) != null)
                return VBTCBridgeRefundState.MinPayoutExitFailedReason;
            // From Globals.BridgeBurnOutcomeHeight one no plan can pay, judged as validators judge its refund (the same rule).
            if (nextHeight >= Globals.BridgeBurnOutcomeHeight
                && BridgeBurnRefundRules.NoPlanCanPay(r.BaseBurnTxHash, vfxExit: false, (long)(r.Amount * 100_000_000M), r.BtcDestination, nextHeight) == null)
                return VBTCBridgeRefundState.NoExitPlanReason;
            return null;
        }

        /// <summary>Whether the burn is below the smallest position a holder keeps on a watched vault (BtcVaultLedger.MinPositionBtc).</summary>
        private static bool BelowSmallestPosition(ProcessedBurnRecord r) => (long)(r.Amount * 100_000_000M) < BridgeBurnRefundRules.SmallestPositionSats;

        /// <summary>
        /// An exit to VFX below the smallest position (BtcVaultLedger.MinPositionBtc) that the pool cannot pay to its
        /// destination: no plan on the committed locks gives it a share each vault's minimum allows (the destination holds
        /// too little there, and is not the vault's owner). Read as ExecuteVfxPoolUnlock plans the unlock. From
        /// Globals.UnplannableBurnRefundHeight also a larger exit that no plan can pay because of the minimums alone, judged
        /// as validators judge its refund (BridgePoolUnlockService.UnlockBlockedByMinimums).
        /// </summary>
        private static bool VfxExitCannotBePaid(ProcessedBurnRecord r, long nextHeight)
        {
            var small = BelowSmallestPosition(r);
            if (!small && nextHeight < Globals.UnplannableBurnRefundHeight || nextHeight < Globals.VaultMinimumPositionHeight) return false;
            var (amount, destination) = (r.Amount, r.VfxDestinationAddress ?? "");
            if (r.VfxExitPayableCheck is { } known && known.Height == nextHeight && known.Amount == amount && known.Destination == destination)
                return known.CannotPay;
            bool cannotPay;
            try
            {
                var credited = nextHeight >= Globals.PoolUnlockCreditsAddressHeight ? BridgeTxRules.ResolveVfxDestination(destination) : destination;
                // From Globals.BridgeBurnOutcomeHeight a destination that names no VFX address cannot be credited by any unlock:
                // refunded once its attestation is old enough (the validators' rule, BridgeBurnRefundRules.NoUnlockPlanRefusal).
                cannotPay = string.IsNullOrEmpty(credited)
                    ? nextHeight >= Globals.BridgeBurnOutcomeHeight && BridgeBurnRefundRules.AttestationWaitRefusal(r.BaseBurnTxHash, vfxExit: true, nextHeight) == null
                    : (small
                    ? BridgePoolUnlockService.ComputeUnlockAllocationPlan(amount, nextHeight, credited, r.BaseBurnTxHash) is not { Count: > 0 }
                    : BridgePoolUnlockService.UnlockBlockedByMinimums((long)(amount * 100_000_000M) / 100_000_000M, nextHeight, credited)
                      // From Globals.BridgeBurnOutcomeHeight also one no plan pays for any reason, once old enough (the validators' rule).
                      || nextHeight >= Globals.BridgeBurnOutcomeHeight
                         && BridgeBurnRefundRules.NoPlanCanPay(r.BaseBurnTxHash, vfxExit: true, (long)(amount * 100_000_000M), credited, nextHeight) == null);
            }
            catch (Exception ex)
            {
                // Not read: the unlock round goes ahead as before.
                ErrorLogUtility.LogError($"[BurnExitConsensus] Could not plan the unlock for burn {r.BaseBurnTxHash}: {ex.Message}", "BurnExitConsensusService.VfxExitCannotBePaid()");
                return false;
            }
            r.VfxExitPayableCheck = (nextHeight, amount, destination, cannotPay);
            return cannotPay;
        }

        /// <summary>What a round on the burn agrees to do for the block at <paramref name="nextHeight"/>: a refund and its reason, or its exit type.</summary>
        internal static string RoundAction(ProcessedBurnRecord r, long nextHeight) =>
            RefundReasonFor(r, nextHeight) is { } reason ? $"{BridgeCasterConsensus.RefundBurnType}:{reason}" : BurnTypeString(r.ExitType);

        /// <summary>
        /// Whether the votes the record holds were collected for <paramref name="action"/>, what the burn would be paid by
        /// now. A small exit to VFX can turn from an unlock into a refund, or back, while its handler waits (another exit
        /// draws the lock that would pay it, or its destination gains a position): votes for the one are no votes for the
        /// other. Votes held without their action are judged by their vote type.
        /// </summary>
        internal static bool VotesAreFor(ProcessedBurnRecord r, string action, long nextHeight)
        {
            if (r.ConsensusAction.Length > 0) return r.ConsensusAction == action;
            var votedType = r.ConsensusVotes.FirstOrDefault()?.BurnType;
            return votedType == null || votedType == RoundBurnType(r, nextHeight);
        }

        /// <summary>The burn goes back for a fresh round at once: the votes held are given up, the burn is not.</summary>
        internal static void StartAFreshRound(ProcessedBurnRecord r)
        {
            r.ConsensusVotes.Clear();
            r.ConsensusAction = "";
            r.HandlerCasterAddress = "";
            r.Status = BurnExitStatus.Pending;
            r.NextAttemptAt = 0;
        }

        /// <summary>The destination of the burn a refund for <paramref name="reason"/> is judged on: its VFX destination for an exit to VFX, else its Bitcoin one.</summary>
        private static string? RefundDestination(ProcessedBurnRecord r, string reason) =>
            BridgeBurnRefundRules.RefundsAVfxExit(reason) ? r.VfxDestinationAddress : r.BtcDestination;

        /// <summary>The vote type of the burn's round: a refund's, or its exit type's.</summary>
        internal static string RoundBurnType(ProcessedBurnRecord r, long nextHeight) =>
            RefundReasonFor(r, nextHeight) != null ? BridgeCasterConsensus.RefundBurnType : BurnTypeString(r.ExitType);

        /// <summary>
        /// What a caster signs to vote in the burn's round, as the record holds the burn: the refund vote (burn, amount,
        /// burner) when the round agrees on a refund, otherwise the bound exit vote (burn, type, amount, destination).
        /// </summary>
        internal static string RoundVoteMessage(ProcessedBurnRecord r, long timestamp, long nextHeight)
        {
            var amountSats = (long)(r.Amount * 100_000_000M);
            if (RefundReasonFor(r, nextHeight) is { } refundReason)
                return BridgeBurnRefundRules.VoteMessage(r.BaseBurnTxHash, amountSats, r.BurnerAddress, refundReason, RefundDestination(r, refundReason), timestamp);
            if (r.ExitType == BurnExitType.BtcExit)
                return BridgeCasterConsensus.BuildExitVoteMessage(r.BaseBurnTxHash, amountSats, r.BtcDestination, r.MinPayoutSats, nextHeight, timestamp, r.BurnerAddress);
            return BridgeCasterConsensus.BuildBoundVoteMessage(r.BaseBurnTxHash, BurnTypeString(r.ExitType), amountSats, r.VfxDestinationAddress, timestamp);
        }

        /// <summary>
        /// The burns a sweep takes, in the order their rounds start: burns this node saw itself or found on Base before
        /// alerts it cannot verify; then each burner's first burns before anyone's later ones, so one burner's flood does
        /// not hold back a holder's single exit; then first come (the block this node first saw the burn at, then its hash),
        /// so a later burn cannot be put ahead of an earlier one. At most <see cref="MaxRoundsPerBurnerPerSweep"/> per burner
        /// and <see cref="MaxRoundsPerSweep"/> in all.
        /// </summary>
        /// <summary>
        /// Who a burn counts against in a sweep: its burner when the record's fields came from Base; otherwise the caster
        /// whose alert made it (the burner an alert names is not signed), so one caster's alerts share one burner's turns.
        /// </summary>
        internal static string BurnerKey(ProcessedBurnRecord r) =>
            r.FieldsFromBase && !string.IsNullOrWhiteSpace(r.BurnerAddress) ? "burner:" + r.BurnerAddress.Trim().ToLowerInvariant()
            : r.AlertedBy.Length > 0 ? "alert:" + r.AlertedBy
            : "burn:" + r.BaseBurnTxHash;

        internal static List<ProcessedBurnRecord> SweepOrder(IEnumerable<ProcessedBurnRecord> due) =>
            due.GroupBy(BurnerKey)
                .SelectMany(g => g.OrderBy(r => r.DetectedAtBlock).ThenBy(r => r.BaseBurnTxHash, StringComparer.Ordinal).Select((r, i) => (Record: r, Turn: i)))
                .Where(x => x.Turn < MaxRoundsPerBurnerPerSweep)
                .OrderBy(x => x.Record.IsUnverifiedAlert)
                .ThenBy(x => x.Turn)
                .ThenBy(x => x.Record.DetectedAtBlock)
                .ThenBy(x => x.Record.BaseBurnTxHash, StringComparer.Ordinal)
                .Take(MaxRoundsPerSweep)
                .Select(x => x.Record)
                .ToList();

        /// <summary>Whether the round's votes still meet the threshold of <paramref name="committee"/>, the one the exit is judged by.</summary>
        internal static bool VotesCarry(IEnumerable<CasterConsensusVote>? votes, HashSet<string> committee, int required) =>
            (votes ?? Enumerable.Empty<CasterConsensusVote>()).Select(v => v.CasterAddress).Where(committee.Contains).Distinct(StringComparer.Ordinal).Count() >= required;

        /// <summary>
        /// The votes of a round, as the transaction that carries them records them: each with the handler its caster
        /// agreed to and that caster's signature over it (from Globals.BridgeVotesBoundToAttemptHeight a vote counts only
        /// for the caster it names, BridgeCasterConsensus.VerifyBoundVotes).
        /// </summary>
        internal static List<CasterConsensusVote> VotesOf(IEnumerable<BurnExitConfirmation> confirmations, BurnExitType exitType, string? roundBurnType = null)
        {
            var burnType = roundBurnType ?? BurnTypeString(exitType);
            return confirmations.Select(c => new CasterConsensusVote
            {
                CasterAddress = c.ConfirmingCasterAddress,
                BaseBurnTxHash = c.BaseBurnTxHash,
                BurnType = burnType,
                Signature = c.Signature,
                Timestamp = c.Timestamp,
                AgreedHandler = c.AgreedHandlerAddress,
                HandlerSignature = c.HandlerSignature,
            }).ToList();
        }

        /// <summary>How long before admission's age limit a round's votes are given up for a new round: room to build and send the transaction.</summary>
        internal const long VoteAgeSlackSeconds = 60;

        /// <summary>
        /// The votes of a round that a transaction sent now for the block at <paramref name="nextHeight"/> would still be
        /// admitted with: from Globals.BridgeVotesBoundToAttemptHeight those younger than admission's age limit (less
        /// <see cref="VoteAgeSlackSeconds"/>), all of them below it. A round whose exit waited its turn past that is held
        /// again instead of sending an exit that is refused.
        /// </summary>
        internal static IEnumerable<CasterConsensusVote> VotesStillAdmitted(IEnumerable<CasterConsensusVote>? votes, long nextHeight, long now)
        {
            var all = votes ?? Enumerable.Empty<CasterConsensusVote>();
            if (nextHeight < Globals.BridgeVotesBoundToAttemptHeight) return all;
            var oldest = now - (BridgeCasterConsensus.VoteMaxAgeSeconds - BridgeCasterConsensus.VoteAdmissionMarginSeconds - VoteAgeSlackSeconds);
            return all.Where(v => v != null && v.Timestamp >= oldest);
        }

        /// <summary>Until <paramref name="onChain"/> holds, checked every <paramref name="poll"/>, or <paramref name="atMost"/> passed; whether it held.</summary>
        internal static async Task<bool> WaitUntilOnChain(Func<bool> onChain, TimeSpan atMost, TimeSpan poll)
        {
            var until = DateTime.UtcNow + atMost;
            while (true)
            {
                try { if (onChain()) return true; } catch { }
                if (DateTime.UtcNow >= until) return false;
                await Task.Delay(poll);
            }
        }

        /// <summary>
        /// Called by BaseBridgeExitWatchService when a burn event is detected on Base: the burn is tracked, its alert sent to
        /// the other casters, and it is due at once for the sweep (ProcessPendingBurns), which puts it to a round within the
        /// sweep's limits (<see cref="MaxConcurrentRounds"/>, <see cref="SweepOrder"/>). Its round was started here, outside
        /// them: one holder's many burns each held a round at once.
        /// </summary>
        public static async Task HandleDetectedBurn(string baseBurnTxHash, BurnExitType exitType,
            string vfxLockId, string btcDestination, decimal amount, string burnerAddress,
            string vfxDestinationAddress = "")
        {
            btcDestination ??= ""; vfxDestinationAddress ??= ""; // a burn kept for a restart with none stored reads back null
            if (_processedBurns.ContainsKey(baseBurnTxHash))
            {
                LogUtility.Log($"[BurnExitConsensus] Skipping already-tracked burn: {baseBurnTxHash}", "BurnExitConsensusService");
                return;
            }
            if (ChainHasTheBurn(baseBurnTxHash))
                return;

            var record = new ProcessedBurnRecord
            {
                BaseBurnTxHash = baseBurnTxHash,
                ExitType = exitType,
                VfxLockId = vfxLockId,
                BtcDestination = btcDestination,
                VfxDestinationAddress = vfxDestinationAddress,
                Amount = amount,
                BurnerAddress = burnerAddress,
                DetectedAtBlock = Globals.LastBlock?.Height ?? 0,
                Status = BurnExitStatus.Pending,
                FieldsFromBase = true, // built from the event this node read on Base
            };

            if (!_processedBurns.TryAdd(baseBurnTxHash, record))
                return;

            LogUtility.Log($"[BurnExitConsensus] Detected burn: {baseBurnTxHash}, type={exitType}, amount={amount}", "BurnExitConsensusService");

            // A destination longer than an alert carries (no address is) goes as none: a caster taking the alert reads the
            // burn's own from Base in its round (ApplyEvidenceCorrection), and the burn is refunded as one no exit pays.
            // Sent as it was, every caster refused the alert, and the burn reached only casters that read it themselves.
            if (btcDestination.Length > MaxAlertFieldLength) btcDestination = "";
            if (vfxDestinationAddress.Length > MaxAlertFieldLength) vfxDestinationAddress = "";
            var alertTimestamp = TimeUtil.GetTime();
            var alertDestination = exitType == BurnExitType.VfxPoolUnlock ? vfxDestinationAddress : btcDestination;
            var alertSignature = SignMessageWithValidatorKey(
                BridgeCasterConsensus.BuildAlertMessage(baseBurnTxHash, BurnTypeString(exitType), (long)(amount * 100_000_000M), alertDestination, Globals.ValidatorAddress, alertTimestamp));

            await BroadcastBurnAlert(new BurnAlert
            {
                BaseBurnTxHash = baseBurnTxHash,
                ExitType = exitType,
                VfxLockId = vfxLockId,
                BtcDestination = btcDestination,
                VfxDestinationAddress = vfxDestinationAddress,
                Amount = amount,
                BurnerAddress = burnerAddress,
                SenderCasterAddress = Globals.ValidatorAddress,
                Timestamp = alertTimestamp,
                Signature = alertSignature
            });
        }

        /// <summary>Handle BurnAlert from another caster via HTTP.</summary>
        public static async Task HandleBurnAlert(BurnAlert alert)
        {
            if (alert == null || string.IsNullOrEmpty(alert.BaseBurnTxHash))
                return;
            // Every text field is kept with the record, signed or not: none is longer than a real one can be.
            if (AlertFieldTooLong(alert))
                return;
            // A burn is tracked under one spelling of its id, the one this node's watch of Base gives it: the look-up on
            // Base reads other spellings as the same burn, and each kept under its own would be another record of it.
            var burnId = BaseBridgeService.CanonicalBurnId(alert.BaseBurnTxHash);
            if (burnId == null || _processedBurns.ContainsKey(burnId))
                return;
            // Only a defined exit type: the signature names the type in words, and any other number read as one of them
            // would be kept as a type no round and no payout knows.
            if (!Enum.IsDefined(alert.ExitType))
            {
                LogUtility.Log($"[BurnExitConsensus] REJECTED BurnAlert for {alert.BaseBurnTxHash} from {alert.SenderCasterAddress}: exit type {(int)alert.ExitType} is not one.", "BurnExitConsensusService");
                return;
            }

            // An amount no burn can have is not one (and would not fit the satoshis the signature is over).
            if (alert.Amount < 0M || alert.Amount > MaxAlertAmount)
                return;

            // SECURITY: only a committee caster's signed, fresh alert enters the consensus queue.
            var alertDest = alert.ExitType == BurnExitType.VfxPoolUnlock ? alert.VfxDestinationAddress : alert.BtcDestination;
            var alertSats = (long)(alert.Amount * 100_000_000M);
            var (alertOk, alertReason) = BridgeCasterConsensus.VerifyBurnAlert(
                alert.BaseBurnTxHash, BurnTypeString(alert.ExitType), alertSats, alertDest,
                alert.SenderCasterAddress, alert.Timestamp, alert.Signature,
                ExitCommittee(), TimeUtil.GetTime());
            if (!alertOk)
            {
                LogUtility.Log($"[BurnExitConsensus] REJECTED BurnAlert for {alert.BaseBurnTxHash} from {alert.SenderCasterAddress}: {alertReason}", "BurnExitConsensusService");
                return;
            }
            // Looked up once the alert is a committee caster's: before, any unsigned alert on the open route cost two full
            // collection reads (round 25).
            if (ChainHasTheBurn(burnId))
                return;
            // A caster's alerts hold a bounded number of burns this node has not found on Base. Past it the alert is
            // dropped: a real burn still arrives from this node's own watch of Base and from the other casters.
            lock (_alertAdmissionLock)
            {
                if (_processedBurns.Values.Count(r => r.IsUnverifiedAlert && r.AlertedBy == alert.SenderCasterAddress) >= MaxUnverifiedAlertsPerCaster)
                {
                    LogUtility.Log($"[BurnExitConsensus] Dropped BurnAlert from {alert.SenderCasterAddress}: it already holds {MaxUnverifiedAlertsPerCaster} burns not found on Base.", "BurnExitConsensusService");
                    return;
                }
                // Likewise per Base transaction: its positions name different burns only if it holds several.
                var transaction = BaseBridgeService.SplitBurnId(burnId).TxHash;
                if (_processedBurns.Values.Count(r => r.IsUnverifiedAlert && r.AlertedBy == alert.SenderCasterAddress
                        && BaseBridgeService.SplitBurnId(r.BaseBurnTxHash).TxHash == transaction) >= MaxUnverifiedAlertsPerTransaction)
                {
                    LogUtility.Log($"[BurnExitConsensus] Dropped BurnAlert from {alert.SenderCasterAddress}: it already holds {MaxUnverifiedAlertsPerTransaction} burns of {transaction} not found on Base.", "BurnExitConsensusService");
                    return;
                }

                _processedBurns.TryAdd(burnId, new ProcessedBurnRecord
                {
                    BaseBurnTxHash = burnId,
                    ExitType = alert.ExitType,
                    VfxLockId = alert.VfxLockId ?? "",
                    // The amount and the destination as the signature has them: whole satoshis, and no blanks around.
                    BtcDestination = (alert.BtcDestination ?? "").Trim(),
                    VfxDestinationAddress = (alert.VfxDestinationAddress ?? "").Trim(),
                    Amount = alertSats / 100_000_000M,
                    BurnerAddress = alert.BurnerAddress ?? "",
                    DetectedAtBlock = Globals.LastBlock?.Height ?? 0,
                    Status = BurnExitStatus.Pending,
                    AlertedBy = alert.SenderCasterAddress
                });
            }

            LogUtility.Log($"[BurnExitConsensus] Received BurnAlert from {alert.SenderCasterAddress}: {burnId}", "BurnExitConsensusService");
            await Task.CompletedTask;
        }

        private static readonly object _alertAdmissionLock = new();

        private static bool AlertFieldTooLong(BurnAlert alert) =>
            (alert.BaseBurnTxHash?.Length ?? 0) > MaxAlertFieldLength || (alert.VfxLockId?.Length ?? 0) > MaxAlertFieldLength
            || (alert.BtcDestination?.Length ?? 0) > MaxAlertFieldLength || (alert.VfxDestinationAddress?.Length ?? 0) > MaxAlertFieldLength
            || (alert.BurnerAddress?.Length ?? 0) > MaxAlertFieldLength || (alert.SenderCasterAddress?.Length ?? 0) > MaxAlertFieldLength;

        private static bool RoundTextTooLong(params string?[] fields) => fields.Any(f => (f?.Length ?? 0) > MaxAlertFieldLength);

        private static bool RoundSignatureTooLong(string? signature) => (signature?.Length ?? 0) > MaxRoundSignatureLength;

        /// <summary>
        /// Runs a consensus round using lowest-hash-wins tiebreaking.
        /// </summary>
        /// <summary>The burns whose round is running on this node: the stuck-exit lane runs beside the sweep and leaves them alone.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _activeRounds = new(StringComparer.Ordinal);

        /// <summary>Whether a round for the burn is running here (started and not yet returned, waiting for its turn to execute included).</summary>
        internal static bool RoundRunning(string baseBurnTxHash) => _activeRounds.ContainsKey(baseBurnTxHash);

        /// <summary>
        /// A burn's round, at most one at a time on this node. A round can wait long for its turn to execute (ExecutionGate),
        /// and the stuck-exit lane, which runs beside the sweep (ConsensusTick), must not reset its record and start another.
        /// </summary>
        private static async Task RunConsensusRound(string baseBurnTxHash)
        {
            if (!_activeRounds.TryAdd(baseBurnTxHash, 0)) return;
            try { await RunConsensusRoundOnce(baseBurnTxHash); }
            finally { _activeRounds.TryRemove(baseBurnTxHash, out _); }
        }

        private static async Task RunConsensusRoundOnce(string baseBurnTxHash)
        {
            if (!_processedBurns.TryGetValue(baseBurnTxHash, out var record))
                return;
            bool foundOnBaseBefore;
            lock (record.Sync)
            {
                if (record.Status != BurnExitStatus.Pending)
                    return;
                foundOnBaseBefore = record.FoundOnBase;
                record.Status = BurnExitStatus.InConsensus;
                record.StateSinceBlock = Globals.LastBlock?.Height ?? 0;
                // The recorded attestation has woken the burn: a later wait of this round keeps its own retry time
                // (WaitsForItsAttestation sets the mark again only when it waits for the attestation).
                record.AwaitedAttestation = "";
            }

            // Step 0: SECURITY / LIVENESS — verify the burn on Base ourselves BEFORE proposing or voting.
            // The alert is peer-supplied; our vote must commit only to what the chain actually burned,
            // and a caster that cannot verify must never be elected handler (it could not execute).
            var (evidenceOk, evidenceTransient, evidenceReason, evidence) = await VerifyBurnEvidenceAsync(record);
            if (!evidenceOk)
            {
                if (evidence != null)
                {
                    // The burn EXISTS on Base but the record (built from a peer's alert) disagrees on
                    // amount/destination. The chain is authoritative: correct the record and continue,
                    // so a bad alert cannot grief a legitimate exit into permanent failure.
                    LogUtility.Log($"[BurnExitConsensus] Correcting record for {baseBurnTxHash} from chain evidence ({evidenceReason})", "BurnExitConsensusService");
                    ApplyEvidenceCorrection(record, evidence);
                }
                else
                {
                    LogUtility.Log($"[BurnExitConsensus] NOT participating for {baseBurnTxHash}: {evidenceReason}", "BurnExitConsensusService");
                    // The watch found the burn final on Base while this round read it: due again at once, not after the
                    // backoff meant for an unreachable Base (IsAlreadyProcessed leaves a round's record to the round).
                    // Under the lock IsAlreadyProcessed takes: it finds the burn either before this, and the record is due
                    // here, or after, and it finds the record pending and makes it due itself.
                    lock (record.Sync)
                    {
                        var foundMeanwhile = !foundOnBaseBefore && record.FoundOnBase;
                        if (evidenceTransient) record.NextAttemptAt = foundMeanwhile ? 0 : TimeUtil.GetTime() + EVIDENCE_RETRY_BACKOFF_SECONDS;
                        record.Status = evidenceTransient ? BurnExitStatus.Pending : BurnExitStatus.Failed;
                    }
                    return;
                }
            }
            record.FoundOnBase = true;
            // The event matched the record or corrected it (it was read for this exit type): the record's fields are Base's now.
            if (evidence != null && !string.IsNullOrEmpty(evidence.Burner)) record.BurnerAddress = evidence.Burner;
            if (evidence != null) record.MinPayoutSats = evidence.MinPayoutSats; // the holder's least payout, as Base holds it
            record.FieldsFromBase = true;

            // From the seats' roles height the burn's attestation is recorded before its round.
            if (await WaitsForItsAttestation(record)) return;
            if (WaitsForItsRefund(record, VBTCService.NextBlockHeight)) return;

            // Step 1: Generate deterministic proposal hash and sign the proposal
            var proposalTimestamp = TimeUtil.GetTime();
            var proposalHash = BridgeCasterConsensus.ComputeProposalHash(Globals.ValidatorAddress, baseBurnTxHash, proposalTimestamp);

            var myProposal = new BurnExitProposal
            {
                BaseBurnTxHash = baseBurnTxHash,
                ProposerCasterAddress = Globals.ValidatorAddress,
                ProposerHash = proposalHash,
                Timestamp = proposalTimestamp,
                Signature = SignMessageWithValidatorKey(BridgeCasterConsensus.BuildProposalMessage(baseBurnTxHash, Globals.ValidatorAddress, proposalHash, proposalTimestamp))
            };

            var proposalDict = _proposals.GetOrAdd(baseBurnTxHash, _ => new ConcurrentDictionary<string, BurnExitProposal>());
            proposalDict[Globals.ValidatorAddress] = myProposal;

            // Step 2: Broadcast proposal
            await BroadcastToAllCasters("BurnExitProposal", myProposal);

            // Step 3: Wait for other proposals
            await Task.Delay(PROPOSAL_WAIT_MS);

            // Step 4: Determine lowest hash winner, among this round's proposals: one left from an earlier round would hold
            // that round's draw (round 23).
            var electedAt = TimeUtil.GetTime();
            var allProposals = proposalDict.Values.Where(p => Math.Abs(electedAt - p.Timestamp) <= BridgeCasterConsensus.PROPOSAL_MAX_SKEW_SECONDS).ToList();
            if (!allProposals.Any())
            {
                record.Status = BurnExitStatus.Failed;
                LogUtility.Log($"[BurnExitConsensus] No proposals received for {baseBurnTxHash}. Marking as Failed.", "BurnExitConsensusService");
                return;
            }

            // Only committee casters can be elected handler (intake already filters; defend here too).
            var electionCommittee = ExitCommittee();
            var winnerAddress = ElectHandler(record, allProposals, electionCommittee);
            if (winnerAddress == null)
            {
                record.Status = BurnExitStatus.Pending;
                LogUtility.Log($"[BurnExitConsensus] No committee proposer for {baseBurnTxHash}; will retry.", "BurnExitConsensusService");
                _proposals.TryRemove(baseBurnTxHash, out _);
                return;
            }
            var winner = allProposals.First(p => p.ProposerCasterAddress == winnerAddress);
            record.HandlerCasterAddress = winner.ProposerCasterAddress;

            LogUtility.Log($"[BurnExitConsensus] Winner for {baseBurnTxHash}: {winner.ProposerCasterAddress} ({allProposals.Count} proposals)", "BurnExitConsensusService");


            // Asked again after the wait for the proposals: a refund's reason may have gone meanwhile, and the vote is for what is due now.
            var votedAt = VBTCService.NextBlockHeight;
            if (WaitsForItsRefund(record, votedAt)) return;

            // Step 5: Broadcast confirmation (sign the vote so TryVerifyVotes can validate it)
            var timestamp = TimeUtil.GetTime();
            // Bound vote: commits to the burned amount and payout destination (a refund's: amount and burner) so the
            // consensus validator can refuse a transaction that pays a different amount/address than was burned.
            var voteSig = SignMessageWithValidatorKey(RoundVoteMessage(record, timestamp, votedAt));
            var confirmation = new BurnExitConfirmation
            {
                BaseBurnTxHash = baseBurnTxHash,
                ConfirmingCasterAddress = Globals.ValidatorAddress,
                AgreedHandlerAddress = winner.ProposerCasterAddress,
                Signature = voteSig,
                Timestamp = timestamp,
                HandlerSignature = SignMessageWithValidatorKey(BridgeCasterConsensus.BuildConfirmationHandlerMessage(baseBurnTxHash, Globals.ValidatorAddress, winner.ProposerCasterAddress, timestamp))
            };

            var confirmDict = _confirmations.GetOrAdd(baseBurnTxHash, _ => new ConcurrentDictionary<string, BurnExitConfirmation>());
            confirmDict[Globals.ValidatorAddress] = confirmation;
            await BroadcastToAllCasters("BurnExitConfirmation", confirmation);

            // Step 6: Wait for confirmations
            await Task.Delay(CONFIRMATION_WAIT_MS);

            var countingCommittee = ExitCommittee();
            var confirmations = CountableConfirmations(record, confirmDict.Values, winner.ProposerCasterAddress, proposalTimestamp, countingCommittee);

            if (confirmations.Count < RequiredCasterSignatures)
            {
                // The casters elected different handlers: the one some of them did not see is passed over from now on.
                if (NotSeenByAll(record, confirmDict.Values, proposalDict.Values, proposalTimestamp, countingCommittee) is { } unseen)
                {
                    record.PassedOverHandlers[unseen] = Globals.LastBlock?.Height ?? 0;
                    LogUtility.Log($"[BurnExitConsensus] {baseBurnTxHash}: the casters elected different handlers; {unseen}, whose proposal not all of them held, is passed over in its elections for {PassOverBlocks} blocks.", "BurnExitConsensusService");
                }
                var wait = NoteShortRound(record, TimeUtil.GetTime());
                LogUtility.Log($"[BurnExitConsensus] Insufficient confirmations for {baseBurnTxHash}: {confirmations.Count}/{RequiredCasterSignatures}; retry in {wait}s", "BurnExitConsensusService");
                return;
            }
            record.FailedRounds = 0;

            record.Status = BurnExitStatus.ConsensusReached;
            record.StateSinceBlock = Globals.LastBlock?.Height ?? 0;
            record.ConsensusReachedAt = TimeUtil.GetTime();
            record.ConsensusAction = RoundAction(record, VBTCService.NextBlockHeight);
            record.ConsensusVotes = VotesOf(confirmations, record.ExitType, RoundBurnType(record, VBTCService.NextBlockHeight));

            LogUtility.Log($"[BurnExitConsensus] Consensus reached for {baseBurnTxHash}. Handler: {winner.ProposerCasterAddress}, Votes: {confirmations.Count}", "BurnExitConsensusService");

            // Step 7: If this caster is the handler, execute
            if (winner.ProposerCasterAddress == Globals.ValidatorAddress && Globals.IsBlockCaster)
            {
                // Queued behind other exits, the handler tells the casters it still holds the burn's turn
                // (HandlerHoldsItsTurn): they leave it to the handler instead of passing it over as stuck.
                while (!await ExecutionGate.WaitAsync(QueuedHandlerNoticeInterval))
                    await NoteStillQueued(record, confirmDict);
                try
                {
                    // Waiting its turn, the round's votes may no longer carry the committee that judges the exit: then the
                    // burn goes back for a fresh round rather than sending an exit that is refused and given up.
                    if (!VotesCarry(VotesStillAdmitted(record.ConsensusVotes, VBTCService.NextBlockHeight, TimeUtil.GetTime()), ExitCommittee(), RequiredCasterSignatures))
                    {
                        LogUtility.Log($"[BurnExitConsensus] The committee changed, or the round's votes grew too old, while {baseBurnTxHash} waited its turn; a new round will be held.", "BurnExitConsensusService");
                        record.ConsensusVotes.Clear();
                        record.HandlerCasterAddress = "";
                        record.Status = BurnExitStatus.Pending;
                        record.NextAttemptAt = 0;
                    }
                    else
                    {
                        var tipBefore = Globals.LastBlock?.Height ?? 0;
                        await ExecuteExitTransaction(record);
                        // The next exit's plan reads the locks after this one is on chain, as it did when rounds ran one by
                        // one: planned at once, both drew on the same locks and one waited out RetryUnminedPoolUnlocks.
                        // Only after an exit was sent: one that failed or that the chain already held drew no lock.
                        if (SentAnExit(record, tipBefore)
                            && !await WaitUntilOnChain(() => SentTransactionIsInABlock(record), MostAnExitHoldsTheTurn, TimeSpan.FromSeconds(1)))
                            LogUtility.Log($"[BurnExitConsensus] The exit for {baseBurnTxHash} was not on chain within {MostAnExitHoldsTheTurn.TotalSeconds}s; the next exit goes ahead.", "BurnExitConsensusService");
                    }
                }
                finally { ExecutionGate.Release(); }
            }

            _proposals.TryRemove(baseBurnTxHash, out _);
            _confirmations.TryRemove(baseBurnTxHash, out _);
        }

        /// <summary>
        /// A caster's confirmation is held until a newer one of its own arrives. The first was kept for good: once the
        /// election drew again in each window (round 23), a round's confirmations naming its winner, replayed to casters
        /// that had cleared them, blocked every later winner, and a winner who did nothing kept the burn unpaid (fifth
        /// review, round 24). Both carry the caster's signature over the handler, so a newer one cannot be forged.
        /// </summary>
        internal static bool KeepNewestConfirmation(ConcurrentDictionary<string, BurnExitConfirmation> held, BurnExitConfirmation confirmation) =>
            KeepNewest(held, confirmation.ConfirmingCasterAddress, confirmation, c => c.Timestamp);

        /// <summary>Holds <paramref name="item"/> under <paramref name="key"/> unless a newer or equally new one is held.</summary>
        internal static bool KeepNewest<T>(ConcurrentDictionary<string, T> held, string key, T item, Func<T, long> timestamp) where T : class
        {
            while (true)
            {
                if (held.TryAdd(key, item)) return true;
                if (!held.TryGetValue(key, out var current)) continue;
                if (timestamp(item) <= timestamp(current)) return false;
                if (held.TryUpdate(key, item, current)) return true;
            }
        }

        /// <summary>The confirmations for this round's winner made in this round (from its proposal on, within the proposal skew).</summary>
        internal static List<BurnExitConfirmation> ConfirmationsOfThisRound(IEnumerable<BurnExitConfirmation> held, string winner, long roundStartedAt) =>
            held.Where(c => c.AgreedHandlerAddress == winner && c.Timestamp >= roundStartedAt - BridgeCasterConsensus.PROPOSAL_MAX_SKEW_SECONDS).ToList();

        /// <summary>
        /// This round's confirmations whose vote is for the burn as <paramref name="record"/> now holds it. A confirmation
        /// can arrive before this node read the burn on Base, and is checked then against the record a peer's alert made;
        /// once the record is corrected from Base, one for the alert's amount or destination is not a vote for this burn
        /// and is not counted. Counted, it made up the threshold, the exit was refused before broadcast, and the handler
        /// gave the burn up.
        /// </summary>
        /// <remarks>
        /// From Globals.BridgeVotesBoundToAttemptHeight only a confirmation stamped within the times the exit's admission
        /// takes a vote at now (BridgeCasterConsensus.AttemptFor) is counted: one stamped further ahead than a transaction
        /// may be made up the threshold, the exit was refused before broadcast, and the handler gave the burn up.
        /// </remarks>
        internal static List<BurnExitConfirmation> CountableConfirmations(ProcessedBurnRecord record, IEnumerable<BurnExitConfirmation> held, string winner,
            long roundStartedAt, HashSet<string> committee)
        {
            // A pool unlock's burn has no exit on chain, so naming it asks what admission asks of a pool unlock's votes.
            var (admitted, refusal) = BridgeCasterConsensus.AttemptFor(winner, record.BaseBurnTxHash, VBTCService.NextBlockHeight, null, null);
            if (refusal != null) return new List<BurnExitConfirmation>(); // admission would take no vote now: the round falls short and is tried again
            return ConfirmationsOfThisRound(held, winner, roundStartedAt)
                .Where(c => admitted == null || (c.Timestamp >= admitted.NotBefore && c.Timestamp <= admitted.NotAfter))
                .Where(c => IsVoteForTheBurn(record, c, committee))
                .ToList();
        }

        /// <summary>Whether a committee caster's confirmation carries its vote for the burn as <paramref name="record"/> now holds it.</summary>
        private static bool IsVoteForTheBurn(ProcessedBurnRecord record, BurnExitConfirmation c, HashSet<string> committee) =>
            BridgeCasterConsensus.VerifyConfirmation(c.ConfirmingCasterAddress, record.BaseBurnTxHash, BurnTypeString(record.ExitType), (long)(record.Amount * 100_000_000M),
                record.ExitType == BurnExitType.VfxPoolUnlock ? record.VfxDestinationAddress : record.BtcDestination,
                c.Timestamp, c.Signature, committee, RoundVoteMessage(record, c.Timestamp, VBTCService.NextBlockHeight)).Ok;

        /// <summary>How many VFX blocks a caster is passed over in a burn's elections (<see cref="ProcessedBurnRecord.PassedOverHandlers"/>): about an hour.</summary>
        internal const long PassOverBlocks = 300;

        /// <summary>
        /// The handler a round elects: the lowest hash among the committee's proposals (BridgeCasterConsensus.SelectHandler),
        /// leaving out the casters passed over for this burn in the last <see cref="PassOverBlocks"/> blocks
        /// (<see cref="ProcessedBurnRecord.PassedOverHandlers"/>), unless that leaves none.
        /// </summary>
        internal static string? ElectHandler(ProcessedBurnRecord record, IEnumerable<BurnExitProposal> proposals, HashSet<string> committee)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            var all = proposals.Select(p => (p.ProposerCasterAddress, p.ProposerHash)).ToList();
            return BridgeCasterConsensus.SelectHandler(all.Where(p => !(record.PassedOverHandlers.TryGetValue(p.ProposerCasterAddress, out var at) && tip - at <= PassOverBlocks)), committee)
                ?? BridgeCasterConsensus.SelectHandler(all, committee);
        }

        /// <summary>
        /// After a round short of the threshold, the proposer some casters did not hold when they elected, or null. A caster
        /// elects the lowest signed hash among the proposals it holds: when this round's confirmations name different
        /// handlers, the one whose proposal held here has the lowest hash was not held by the casters that named another,
        /// and passing it over lets the next rounds agree. Ranked by the proposals' own signed hashes, as the election ranks
        /// them, so casters holding the same proposals pass over the same caster whenever their rounds started. Only when
        /// this node holds a proposal of every handler named, and at least two committee casters named another handler than
        /// the lowest: one caster's confirmation alone has nobody passed over. Only this round's committee confirmations for
        /// the burn as the record holds it are read, one per caster (its newest).
        /// </summary>
        internal static string? NotSeenByAll(ProcessedBurnRecord record, IEnumerable<BurnExitConfirmation> held, IEnumerable<BurnExitProposal> proposals,
            long roundStartedAt, HashSet<string> committee)
        {
            var named = held
                .Where(c => c.Timestamp >= roundStartedAt - BridgeCasterConsensus.PROPOSAL_MAX_SKEW_SECONDS && committee.Contains(c.AgreedHandlerAddress ?? "")
                    && IsVoteForTheBurn(record, c, committee))
                .ToList();
            var handlers = named.Select(c => c.AgreedHandlerAddress).Distinct(StringComparer.Ordinal).ToList();
            if (handlers.Count < 2) return null;
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in proposals)
                if (p != null && !string.IsNullOrEmpty(p.ProposerCasterAddress)) hashes[p.ProposerCasterAddress] = p.ProposerHash ?? "";
            if (handlers.Any(h => !hashes.ContainsKey(h))) return null; // not all ranked here: nothing is concluded
            var lowest = handlers.OrderBy(h => hashes[h], StringComparer.OrdinalIgnoreCase).ThenBy(h => h, StringComparer.Ordinal).First();
            var namedAnother = named.Where(c => c.AgreedHandlerAddress != lowest).Select(c => c.ConfirmingCasterAddress).Distinct(StringComparer.Ordinal).Count();
            return namedAnother >= 2 ? lowest : null;
        }

        /// <summary>Handle proposal from another caster.</summary>
        public static void HandleBurnExitProposal(BurnExitProposal proposal)
        {
            if (proposal == null || string.IsNullOrEmpty(proposal.BaseBurnTxHash)) return;
            // A held proposal keeps its text as sent: none is longer than a real one can be.
            if (RoundTextTooLong(proposal.BaseBurnTxHash, proposal.ProposerCasterAddress, proposal.ProposerHash) || RoundSignatureTooLong(proposal.Signature))
                return;

            // Only proposals for burns this node itself tracks; anything else is unbounded noise.
            if (!_processedBurns.ContainsKey(proposal.BaseBurnTxHash))
            {
                LogUtility.Log($"[BurnExitConsensus] Ignoring proposal for unknown burn {proposal.BaseBurnTxHash} from {proposal.ProposerCasterAddress}", "BurnExitConsensusService");
                return;
            }

            // SECURITY: only a committee caster's fresh, signed proposal with the deterministic hash counts.
            var (propOk, propReason) = BridgeCasterConsensus.VerifyProposal(
                proposal.BaseBurnTxHash, proposal.ProposerCasterAddress, proposal.ProposerHash, proposal.Timestamp, proposal.Signature,
                ExitCommittee(), TimeUtil.GetTime());
            if (!propOk)
            {
                LogUtility.Log($"[BurnExitConsensus] REJECTED proposal for {proposal.BaseBurnTxHash} from {proposal.ProposerCasterAddress}: {propReason}", "BurnExitConsensusService");
                return;
            }

            var dict = _proposals.GetOrAdd(proposal.BaseBurnTxHash, _ => new ConcurrentDictionary<string, BurnExitProposal>());
            dict.TryGetValue(proposal.ProposerCasterAddress, out var before);
            // The newest of a proposer's proposals is held: a peer's older one replayed across a window boundary gave
            // receivers different hashes for one proposer and split the election (round 25).
            if (!KeepNewest(dict, proposal.ProposerCasterAddress, proposal, p => p.Timestamp))
                return;
            LogUtility.Log($"[BurnExitConsensus] Proposal from {proposal.ProposerCasterAddress} for {proposal.BaseBurnTxHash}", "BurnExitConsensusService");
            // Passed on to the other casters: one shown to only some casters reaches the rest from them.
            if (Globals.IsBlockCaster && IsRelayed(proposal, before))
                _ = BroadcastToAllCasters("BurnExitProposal", proposal, except: proposal.ProposerCasterAddress);

            // The handler holds a round again (its transaction was not sent): this node takes part in it now, while the
            // round runs, within the sweep's limit on rounds at once; else the sweep takes it up at its next pass.
            if (_processedBurns.TryGetValue(proposal.BaseBurnTxHash, out var held) && RejoinsItsHandlersRound(held, proposal)
                && RoundSlots.Wait(0))
                _ = Task.Run(async () =>
                {
                    try { await RunConsensusRound(proposal.BaseBurnTxHash); }
                    catch (Exception ex) { ErrorLogUtility.LogError($"[BurnExitConsensus] Rejoined round for {proposal.BaseBurnTxHash} failed: {ex.Message}", "BurnExitConsensusService.HandleBurnExitProposal()"); }
                    finally { RoundSlots.Release(); }
                });
        }

        /// <summary>The least time between two rejoins of a handler's rounds for one burn (<see cref="RejoinsItsHandlersRound"/>).</summary>
        internal const long RejoinSpacingSeconds = RetryBackoffBaseSeconds;

        /// <summary>
        /// Whether the burn goes back to a round because the handler this node agreed on holds one again. A handler whose
        /// transaction was not sent (its nonce fell behind, its mempool held a conflicting one, Base gave no final answer,
        /// or the votes aged while it waited) returns to its rounds, and the casters that had agreed took part only once the
        /// stuck-exit check found the burn stuck, about 50 blocks later. Rejoined only for a proposal of the agreed handler
        /// made after this node's consensus, while this node holds the burn as agreed, has sent nothing for it, and the chain
        /// does not hold it redeemed; as often as the handler holds a new round, but no sooner than
        /// <see cref="RejoinSpacingSeconds"/> after the last rejoin of that handler. No count limits them (with one, a send
        /// refused once more than it allowed left the other casters waiting for the stuck-exit check): the stuck-exit clock is
        /// kept from the first rejoin (<see cref="StuckClockFrom"/>), so a handler that keeps holding rounds and sends nothing
        /// is passed over when it would have been, and that ends them.
        /// </summary>
        internal static bool RejoinsItsHandlersRound(ProcessedBurnRecord r, BurnExitProposal p, long? now = null)
        {
            if (!Globals.IsBlockCaster || r.Status != BurnExitStatus.ConsensusReached) return false;
            try { if (VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(r.BaseBurnTxHash)) return false; }
            catch { return false; } // a store that cannot be read concludes nothing
            lock (r.Sync)
            {
                var handler = r.HandlerCasterAddress;
                if (r.Status != BurnExitStatus.ConsensusReached || handler.Length == 0 || handler == Globals.ValidatorAddress
                    || p.ProposerCasterAddress != handler || r.ConsensusReachedAt <= 0 || p.Timestamp <= r.ConsensusReachedAt
                    || r.CompletionVfxTxHash.Length > 0 || r.BtcTxHash.Length > 0)
                    return false;
                var clockFrom = Math.Max(r.DetectedAtBlock, r.StateSinceBlock);
                if (r.RejoinedHandler != handler || r.RejoinClockFrom < r.DetectedAtBlock)
                    (r.RejoinedHandler, r.Rejoins, r.RejoinClockFrom, r.LastRejoinAt) = (handler, 0, clockFrom, 0);
                var at = now ?? TimeUtil.GetTime();
                if (r.LastRejoinAt > 0 && at - r.LastRejoinAt < RejoinSpacingSeconds) return false;
                r.Rejoins++;
                r.LastRejoinAt = at;
                StartAFreshRound(r);
            }
            LogUtility.Log($"[BurnExitConsensus] {r.BaseBurnTxHash}: its handler {p.ProposerCasterAddress} holds a round again; this caster takes part (rejoin {r.Rejoins}).", "BurnExitConsensusService");
            return true;
        }

        /// <summary>
        /// The block the stuck-exit check counts from: the later of when the burn was seen and when it entered its state,
        /// but no later than the clock at the first rejoin of the same handler's round (<see cref="RejoinsItsHandlersRound"/>)
        /// while that handler is still the burn's. A rejoin made before the burn was last taken up again does not count.
        /// </summary>
        internal static long StuckClockFrom(ProcessedBurnRecord r)
        {
            var from = Math.Max(r.DetectedAtBlock, r.StateSinceBlock);
            return r.RejoinedHandler.Length > 0 && r.RejoinedHandler == r.HandlerCasterAddress && r.RejoinClockFrom >= r.DetectedAtBlock
                ? Math.Min(from, r.RejoinClockFrom)
                : from;
        }

        /// <summary>
        /// Whether a proposal this node has just taken is passed on to the other casters: when it held none from that
        /// proposer for the burn, one of another election window (another hash), or one at least
        /// <see cref="RetryBackoffBaseSeconds"/> older (a later round's). A proposer's newer proposals are passed on at most
        /// that often.
        /// </summary>
        internal static bool IsRelayed(BurnExitProposal taken, BurnExitProposal? before) =>
            before == null
            || Math.Max(0, taken.Timestamp) / BridgeCasterConsensus.ELECTION_WINDOW_SECONDS != Math.Max(0, before.Timestamp) / BridgeCasterConsensus.ELECTION_WINDOW_SECONDS
            || taken.Timestamp - before.Timestamp >= RetryBackoffBaseSeconds;

        /// <summary>Handle confirmation from another caster.</summary>
        public static void HandleBurnExitConfirmation(BurnExitConfirmation confirmation)
        {
            if (confirmation == null || string.IsNullOrEmpty(confirmation.BaseBurnTxHash)) return;
            // A held confirmation keeps its text as sent, the agreed handler included: none is longer than a real one can be.
            if (RoundTextTooLong(confirmation.BaseBurnTxHash, confirmation.ConfirmingCasterAddress, confirmation.AgreedHandlerAddress)
                || RoundSignatureTooLong(confirmation.Signature) || RoundSignatureTooLong(confirmation.HandlerSignature))
                return;

            // SECURITY: a confirmation counts only from a committee caster whose signature is the
            // bound vote for the burn exactly as THIS caster recorded it.
            if (!_processedBurns.TryGetValue(confirmation.BaseBurnTxHash, out var localRecord))
            {
                LogUtility.Log($"[BurnExitConsensus] Ignoring confirmation for unknown burn {confirmation.BaseBurnTxHash} from {confirmation.ConfirmingCasterAddress}", "BurnExitConsensusService");
                return;
            }
            var localDest = localRecord.ExitType == BurnExitType.VfxPoolUnlock ? localRecord.VfxDestinationAddress : localRecord.BtcDestination;
            // The round's vote message can read the exit table: built only for a committee caster's confirmation.
            var committee = ExitCommittee();
            if (string.IsNullOrWhiteSpace(confirmation.ConfirmingCasterAddress) || !committee.Contains(confirmation.ConfirmingCasterAddress))
            {
                LogUtility.Log($"[BurnExitConsensus] REJECTED confirmation for {confirmation.BaseBurnTxHash} from {confirmation.ConfirmingCasterAddress}: confirming caster is not a committee member", "BurnExitConsensusService");
                return;
            }
            var (confOk, confReason) = BridgeCasterConsensus.VerifyConfirmation(
                confirmation.ConfirmingCasterAddress, confirmation.BaseBurnTxHash, BurnTypeString(localRecord.ExitType),
                (long)(localRecord.Amount * 100_000_000M), localDest, confirmation.Timestamp, confirmation.Signature,
                committee, RoundVoteMessage(localRecord, confirmation.Timestamp, VBTCService.NextBlockHeight));
            if (!confOk)
            {
                LogUtility.Log($"[BurnExitConsensus] REJECTED confirmation for {confirmation.BaseBurnTxHash} from {confirmation.ConfirmingCasterAddress}: {confReason}", "BurnExitConsensusService");
                return;
            }

            // The agreed handler must be signed too (a replayed vote under a junk handler would
            // otherwise overwrite the real confirmation), and a caster's first verified confirmation
            // for a burn is kept — later ones cannot displace it.
            var (handlerOk, handlerReason) = BridgeCasterConsensus.VerifyConfirmationHandler(
                confirmation.ConfirmingCasterAddress, confirmation.BaseBurnTxHash, confirmation.AgreedHandlerAddress,
                confirmation.Timestamp, confirmation.HandlerSignature, TimeUtil.GetTime());
            if (!handlerOk)
            {
                LogUtility.Log($"[BurnExitConsensus] REJECTED confirmation for {confirmation.BaseBurnTxHash} from {confirmation.ConfirmingCasterAddress}: {handlerReason}", "BurnExitConsensusService");
                return;
            }

            var dict = _confirmations.GetOrAdd(confirmation.BaseBurnTxHash, _ => new ConcurrentDictionary<string, BurnExitConfirmation>());
            dict.TryGetValue(confirmation.ConfirmingCasterAddress, out var before);
            if (!KeepNewestConfirmation(dict, confirmation))
            {
                LogUtility.Log($"[BurnExitConsensus] Ignoring confirmation for {confirmation.BaseBurnTxHash} from {confirmation.ConfirmingCasterAddress}: not newer than the one held", "BurnExitConsensusService");
                return;
            }
            LogUtility.Log($"[BurnExitConsensus] Confirmation from {confirmation.ConfirmingCasterAddress} for {confirmation.BaseBurnTxHash}", "BurnExitConsensusService");
            // Passed on, as a proposal is: a vote shown to only some casters reaches the rest from them, so the handler it
            // names holds the votes the casters that agreed on it hold.
            if (Globals.IsBlockCaster)
                switch (RelayOf(confirmation, before, committee, TimeUtil.GetTime()))
                {
                    case ConfirmationRelay.ToAll:
                        _ = BroadcastToAllCasters("BurnExitConfirmation", confirmation, except: confirmation.ConfirmingCasterAddress);
                        break;
                    case ConfirmationRelay.ToTheHandler:
                        _ = BroadcastToAllCasters("BurnExitConfirmation", confirmation, except: confirmation.ConfirmingCasterAddress, only: confirmation.AgreedHandlerAddress);
                        break;
                }
        }

        internal enum ConfirmationRelay { None, ToTheHandler, ToAll }

        /// <summary>
        /// How a confirmation this node has just taken is passed on. Only one stamped within the proposal skew of now, the
        /// time a round counts confirmations over. To every other caster when this node held none from that caster for the
        /// burn, or one at least <see cref="RetryBackoffBaseSeconds"/> older (a later round's): at most that often for
        /// each caster. A newer one naming another committee caster as handler, sooner than that, only to the handler it
        /// names, whose round counts it: one message from each caster for each, however often a caster changes its vote. A
        /// handler's confirmation of itself is not passed on: the handler sends it to every caster itself.
        /// </summary>
        internal static ConfirmationRelay RelayOf(BurnExitConfirmation taken, BurnExitConfirmation? before, HashSet<string> committee, long now)
        {
            if (Math.Abs(now - taken.Timestamp) > BridgeCasterConsensus.PROPOSAL_MAX_SKEW_SECONDS) return ConfirmationRelay.None;
            // A handler's confirmation of itself it sends to every caster itself (its own vote, or that it still holds its turn).
            if (string.Equals(taken.ConfirmingCasterAddress, taken.AgreedHandlerAddress, StringComparison.Ordinal)) return ConfirmationRelay.None;
            if (before == null || taken.Timestamp - before.Timestamp >= RetryBackoffBaseSeconds) return ConfirmationRelay.ToAll;
            return !string.Equals(taken.AgreedHandlerAddress, before.AgreedHandlerAddress, StringComparison.Ordinal)
                && committee.Contains(taken.AgreedHandlerAddress ?? "")
                ? ConfirmationRelay.ToTheHandler : ConfirmationRelay.None;
        }

        /// <summary>
        /// Execute the exit transaction: VFX unlock or BTC exit + FROST.
        /// </summary>
        /// <summary>What the seats are asked to attest for <paramref name="r"/>'s burn: a refund, a pool unlock or an exit to Bitcoin.</summary>
        /// <summary>
        /// The attestation a burn's next round needs. From Globals.BridgeBurnOutcomeHeight a refund is judged on the row of the
        /// burn's own exit kind (BridgeBurnRefundRules), so the same claim serves an exit round and a refund round.
        /// </summary>
        internal static BurnAttestations.Claim ClaimOf(ProcessedBurnRecord r, bool refund, long height = 0)
        {
            if (height >= Globals.BridgeBurnOutcomeHeight) refund = false;
            return ClaimOfKind(r, refund);
        }

        private static BurnAttestations.Claim ClaimOfKind(ProcessedBurnRecord r, bool refund) => new()
        {
            BurnHash = r.BaseBurnTxHash,
            BurnType = refund ? BurnAttestations.Refund : r.ExitType == BurnExitType.VfxPoolUnlock ? BurnAttestations.PoolExit : BurnAttestations.BtcExit,
            AmountSats = (long)(r.Amount * 100_000_000M),
            Destination = refund ? "" : r.ExitType == BurnExitType.VfxPoolUnlock ? r.VfxDestinationAddress : r.BtcDestination,
            Burner = r.BurnerAddress ?? "",
            MinPayoutSats = !refund && r.ExitType == BurnExitType.BtcExit ? r.MinPayoutSats : 0,
        };

        internal static async Task ExecuteExitTransaction(ProcessedBurnRecord record)
        {
            try
            {
                LogUtility.Log($"[BurnExitConsensus] Executing exit type={record.ExitType} for burn={record.BaseBurnTxHash}, amount={record.Amount}", "BurnExitConsensusService");

                // The votes are for what the round agreed to do: if the burn would now be paid otherwise (an unlock turned
                // into a refund, or back), they are given up for a fresh round, not sent and refused.
                var next = VBTCService.NextBlockHeight;
                if (VotesNoLongerFit(record, next)) return;

                // From the seats' roles height two thirds of P attest the burn before it pays out (TM-X2). Its attestation is
                // recorded before the round (WaitsForItsAttestation); asked here again for what the round agreed to pay.
                if (BurnAttestations.Active(next)
                    && await BurnAttestations.EnsureAttestedAsync(ClaimOf(record, RefundReasonFor(record, next) != null, next)) is { } waits)
                {
                    var wait = NoteShortRound(record, TimeUtil.GetTime());
                    LogUtility.Log($"[BurnExitConsensus] Exit for burn {record.BaseBurnTxHash} waits: {waits}; planned again in {wait} s.", "BurnExitConsensusService");
                    return;
                }
                // Asked again after the wait for the attestation: the chain may have moved meanwhile.
                next = VBTCService.NextBlockHeight;
                if (VotesNoLongerFit(record, next) || WaitsForItsRefund(record, next)) return;

                if (RefundReasonFor(record, next) is { } refundReason)
                    await ExecuteBurnRefund(record, refundReason);
                else if (record.ExitType == BurnExitType.VfxPoolUnlock)
                    await ExecuteVfxPoolUnlock(record);
                else if (record.ExitType == BurnExitType.BtcExit)
                    await ExecuteBtcExit(record);
            }
            catch (Exception ex)
            {
                record.Status = BurnExitStatus.Failed;
                ErrorLogUtility.LogError($"[BurnExitConsensus] ExecuteExitTransaction error: {ex.Message}", "BurnExitConsensusService");
            }
        }

        /// <summary>Whether the record's votes are not for what the burn would be paid by now; if so it goes back for a fresh round.</summary>
        private static bool VotesNoLongerFit(ProcessedBurnRecord record, long next)
        {
            var action = RoundAction(record, next);
            if (VotesAreFor(record, action, next)) return false;
            LogUtility.Log($"[BurnExitConsensus] Burn {record.BaseBurnTxHash} would now be paid by {action}, not what its votes were for ({(record.ConsensusAction.Length > 0 ? record.ConsensusAction : record.ConsensusVotes.FirstOrDefault()?.BurnType)}); a new round will be held.", "BurnExitConsensusService");
            StartAFreshRound(record);
            return true;
        }

        /// <summary>
        /// A refund round reached the threshold and this caster is its handler: it sends the VBTC_V2_BRIDGE_BURN_REFUND that
        /// records the burn for the validators to sign (Globals.BridgeBurnRefundHeight). Once that is applied the burn is
        /// consumed, and its record here is complete.
        /// </summary>
        private static async Task ExecuteBurnRefund(ProcessedBurnRecord record, string reason)
        {
            if (string.IsNullOrWhiteSpace(Globals.ValidatorAddress))
            {
                record.Status = BurnExitStatus.Failed;
                return;
            }
            var result = await VBTCService.CreateBridgeBurnRefundTx(Globals.ValidatorAddress, record.BaseBurnTxHash, record.BurnerAddress,
                (long)(record.Amount * 100_000_000M), reason, record.ConsensusVotes, BridgeBurnRefundRules.VotedDestination(reason, RefundDestination(record, reason)));
            if (!result.Success)
            {
                if (NotSentIsRetried(record, result.TxHashOrError, "Refund"))
                    return;
                // Another caster's refund is already on chain: held as complete and watched, not given up.
                if (FollowRedemptionOnChain(record, Globals.LastBlock?.Height ?? 0))
                    return;
                record.Status = BurnExitStatus.Failed;
                ErrorLogUtility.LogError($"[BurnExitConsensus] Refund for burn {record.BaseBurnTxHash} not sent: {result.TxHashOrError}", "BurnExitConsensusService.ExecuteBurnRefund()");
                return;
            }
            record.CompletionVfxTxHash = result.TxHashOrError;
            record.CompletionBroadcastAtBlock = Globals.LastBlock?.Height ?? 0;
            record.IsRefund = true;
            record.Status = BurnExitStatus.Complete;
            LogUtility.Log($"[BurnExitConsensus] Refund for burn {record.BaseBurnTxHash} sent ({reason}): {result.TxHashOrError}", "BurnExitConsensusService.ExecuteBurnRefund()");
        }

        /// <summary>
        /// V3 pool-based unlock: compute FIFO allocation plan and broadcast VBTC_V2_BRIDGE_POOL_UNLOCK.
        /// </summary>
        private static async Task ExecuteVfxPoolUnlock(ProcessedBurnRecord record)
        {
            var vfxDestinationAddress = record.VfxDestinationAddress;
            // The destination burned on Base may be a registered name: it is resolved to its address once, here, and the
            // unlock credits that address (from Globals.PoolUnlockCreditsAddressHeight; the votes stay on the burned one).
            var creditAddress = BridgeTxRules.ResolveVfxDestination(vfxDestinationAddress);
            var creditsAddress = VBTCService.NextBlockHeight >= Globals.PoolUnlockCreditsAddressHeight;
            var credited = creditsAddress ? creditAddress : vfxDestinationAddress;
            if (string.IsNullOrEmpty(credited))
            {
                record.Status = BurnExitStatus.Failed;
                ErrorLogUtility.LogError($"[BurnExitConsensus] VfxPoolUnlock {record.BaseBurnTxHash}: destination {vfxDestinationAddress} names no VFX address",
                    "BurnExitConsensusService.ExecuteVfxPoolUnlock()");
                return;
            }
            LogUtility.Log($"[BurnExitConsensus] VfxPoolUnlock: vfxDest={vfxDestinationAddress}, credit={creditAddress}, amount={record.Amount}, burn={record.BaseBurnTxHash}", "BurnExitConsensusService.ExecuteVfxPoolUnlock()");
            var allocations = BridgePoolUnlockService.ComputeUnlockAllocationPlan(record.Amount, VBTCService.NextBlockHeight, credited, record.BaseBurnTxHash);

            if (allocations == null || allocations.Count == 0)
            {
                // From Globals.BridgeUnpayableBurnRefundHeight a small exit no unlock can pay is refunded: its unlock votes
                // are given up for a refund round.
                if (RefundReasonFor(record, VBTCService.NextBlockHeight) != null)
                {
                    LogUtility.Log($"[BurnExitConsensus] VfxPoolUnlock {record.BaseBurnTxHash} can no longer be paid by an unlock; a refund round will be held.", "BurnExitConsensusService.ExecuteVfxPoolUnlock()");
                    StartAFreshRound(record);
                    return;
                }
                record.Status = BurnExitStatus.Failed;
                ErrorLogUtility.LogError($"[BurnExitConsensus] No pool liquidity for VfxPoolUnlock {record.BaseBurnTxHash}, amount={record.Amount}",
                    "BurnExitConsensusService.ExecuteVfxPoolUnlock()");
                return;
            }

            LogUtility.Log($"[BurnExitConsensus] Pool allocation plan: {allocations.Count} lock(s) across contracts for {record.Amount} BTC", "BurnExitConsensusService.ExecuteVfxPoolUnlock()");

            var result = await BridgePoolUnlockService.CreateBridgePoolUnlockTx(
                Globals.ValidatorAddress,
                vfxDestinationAddress,
                record.Amount,
                record.BaseBurnTxHash,
                allocations,
                record.ConsensusVotes,
                creditsAddress ? creditAddress : null);

            if (result.Success)
            {
                record.Status = BurnExitStatus.Complete;
                record.CompletionVfxTxHash = result.TxHashOrError;
                record.CompletionBroadcastAtBlock = Globals.LastBlock?.Height ?? 0;
                record.SentPlan = allocations;
                LogUtility.Log($"[BurnExitConsensus] VFX pool unlock TX: {result.TxHashOrError} for burn {record.BaseBurnTxHash}",
                    "BurnExitConsensusService.ExecuteVfxPoolUnlock()");
            }
            else if (!NotSentIsRetried(record, result.TxHashOrError, "VFX pool unlock"))
            {
                record.Status = BurnExitStatus.Failed;
                ErrorLogUtility.LogError($"[BurnExitConsensus] VFX pool unlock failed: {result.TxHashOrError}",
                    "BurnExitConsensusService.ExecuteVfxPoolUnlock()");
            }
        }

        /// <summary>
        /// Executes the full BTC-exit flow on a caster node in response to a detected <c>burnForBTCExit</c> event.
        /// RESERVE-FIRST architecture: VFX EXIT_TO_BTC is broadcast BEFORE any BTC leaves the pool,
        /// preventing double-spend of FIFO allocations if FROST or BTC broadcast fails.
        /// Pipeline:
        ///   (1) Build exclusion set from blacklisted contracts.
        ///   (2) Compute FIFO allocation plan.
        ///   (3) Broadcast VFX EXIT_TO_BTC to reserve allocations on-chain (no BTC tx yet).
        ///   (4) Wait for VFX block confirmation — FIFO is now locked on-chain.
        ///   (5) For each contract group: FROST sign-only + broadcast BTC tx.
        ///   (6) Broadcast VFX EXIT_TO_BTC_COMPLETE with BTC tx hashes.
        /// On retry (stuck exit), if EXIT_TO_BTC was already confirmed, skips straight to step (5).
        /// </summary>
        private static bool IsOnWatchedVaults(string? allocationsJson)
        {
            try
            {
                var allocations = string.IsNullOrEmpty(allocationsJson) ? null : JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(allocationsJson);
                return allocations is { Count: > 0 } && Attestation.BtcWithdrawals.ExitIsOnWatchedVaults(allocations, out _) == true;
            }
            catch { return false; }
        }

        private static List<string> AllocatedVaults(string? allocationsJson)
        {
            try
            {
                return (string.IsNullOrEmpty(allocationsJson) ? null : JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(allocationsJson))?
                    .Select(a => a.SmartContractUID).Where(v => !string.IsNullOrEmpty(v)).Distinct(StringComparer.Ordinal).ToList() ?? new List<string>();
            }
            catch { return new List<string>(); }
        }

        /// <summary>The chain's record of this burn's exit when it is one that consensus pays (it draws on watched vaults); null otherwise.</summary>
        private static VBTCBridgeBtcExitState? WatchedExitOnChain(string baseBurnTxHash)
        {
            var exit = VBTCBridgeBtcExitState.GetByBurnHash(baseBurnTxHash);
            return Attestation.BtcWithdrawals.IsWatchedExit(exit) ? exit : null;
        }

        /// <summary>
        /// Brings this caster's record in line with the chain's for an exit consensus pays: complete when Bitcoin has
        /// paid it, otherwise still open (and looked at again later). Nothing is signed or sent from here.
        /// </summary>
        private static void FollowWatchedExit(ProcessedBurnRecord record, VBTCBridgeBtcExitState onChain)
        {
            record.CompletionVfxTxHash = onChain.ExitTxHash;
            record.AllocationsJson = onChain.AllocationsJson ?? record.AllocationsJson;
            if (onChain.IsComplete)
            {
                record.BtcTxHash = onChain.BtcTxHash ?? "";
                record.Status = BurnExitStatus.Complete;
                return;
            }
            record.Status = BurnExitStatus.VfxTxCreated;
            record.DetectedAtBlock = Globals.LastBlock?.Height ?? record.DetectedAtBlock;
        }

        private static async Task ExecuteBtcExit(ProcessedBurnRecord record)
        {
            var ownerAddress = Globals.ValidatorAddress;

            // Guard: non-validator casters can't run this flow.
            if (string.IsNullOrWhiteSpace(ownerAddress))
            {
                record.Status = BurnExitStatus.Failed;
                ErrorLogUtility.LogError($"[BurnExitConsensus] Cannot execute BTC exit: Globals.ValidatorAddress is empty. Burn: {record.BaseBurnTxHash}",
                    "BurnExitConsensusService.ExecuteBtcExit()");
                return;
            }

            var signerAccount = AccountData.GetSingleAccount(ownerAddress);
            if (signerAccount == null)
            {
                record.Status = BurnExitStatus.Failed;
                ErrorLogUtility.LogError($"[BurnExitConsensus] Cannot execute BTC exit: validator address {ownerAddress} has no local account record. Burn: {record.BaseBurnTxHash}",
                    "BurnExitConsensusService.ExecuteBtcExit()");
                return;
            }

            // ----------------------------------------------------------------
            // Step 1: Build initial exclusion set from blacklist
            // ----------------------------------------------------------------
            var excludedContracts = new HashSet<string>();
            var allAvailableLocks = VBTCBridgeLockState.GetAvailableLocksFIFO();
            if (allAvailableLocks != null)
            {
                var distinctContracts = allAvailableLocks.Select(l => l.SmartContractUID).Distinct();
                foreach (var scUID in distinctContracts)
                {
                    if (FrostContractBlacklist.IsBlacklisted(scUID)
                        || VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.PausedByVoidedExit(scUID, VBTCService.NextBlockHeight))
                    {
                        excludedContracts.Add(scUID);
                        LogUtility.Log($"[BurnExitConsensus] Pre-excluding blacklisted contract {scUID} for BTC exit {record.BaseBurnTxHash}",
                            "BurnExitConsensusService.ExecuteBtcExit()");
                    }
                }
            }

            // Check if EXIT_TO_BTC was already confirmed (retry after FROST failure)
            bool exitToBtcAlreadyConfirmed = !string.IsNullOrEmpty(record.CompletionVfxTxHash);
            List<PoolUnlockAllocation> allSuccessfulAllocations;

            // An exit on vaults the chain watches is out of this caster's hands once its exit transaction is mined:
            // consensus pins its Bitcoin transactions, the vaults' signers sign them, and Bitcoin completes it. If it
            // could not be pinned, consensus fails it and restores its locks; only then is it made again here.
            var watchedOnChain = WatchedExitOnChain(record.BaseBurnTxHash);
            if (watchedOnChain != null && !watchedOnChain.IsFailedRecord)
            {
                FollowWatchedExit(record, watchedOnChain);
                return;
            }
            var vaultsThatCouldNotPay = new HashSet<string>(StringComparer.Ordinal);
            if (watchedOnChain != null)
            {
                foreach (var vault in AllocatedVaults(watchedOnChain.AllocationsJson))
                    vaultsThatCouldNotPay.Add(vault);
                record.CompletionVfxTxHash = "";
                exitToBtcAlreadyConfirmed = false;
                LogUtility.Log($"[BurnExitConsensus] The exit for burn {record.BaseBurnTxHash} was failed by the chain ({watchedOnChain.BtcTxHash}); its locks are restored. Making it again.",
                    "BurnExitConsensusService.ExecuteBtcExit()");
            }

            if (!exitToBtcAlreadyConfirmed)
            {
                // ----------------------------------------------------------------
                // Step 2: Compute FIFO allocation plan (full amount, one pass)
                // ----------------------------------------------------------------
                // A payment signed for the exit a rewind removed may still confirm: made again on the same vaults, it is that payment's.
                if (WaitsForItsVaults(record, excludedContracts, out var asItWas)) return;
                // First without the vaults whose coins could not pay the last attempt; with them if there is no other way.
                var allocations = asItWas ?? (vaultsThatCouldNotPay.Count == 0 ? null : BridgePoolUnlockService.ComputeExitAllocationPlan(
                        record.Amount, new HashSet<string>(excludedContracts.Concat(vaultsThatCouldNotPay)), VBTCService.NextBlockHeight, record.BtcDestination, record.BaseBurnTxHash))
                    ?? BridgePoolUnlockService.ComputeExitAllocationPlan(record.Amount, excludedContracts, VBTCService.NextBlockHeight, record.BtcDestination, record.BaseBurnTxHash);
                if (allocations == null || allocations.Count == 0)
                {
                    record.Status = BurnExitStatus.Failed;
                    ErrorLogUtility.LogError($"[BurnExitConsensus] No eligible locks for {record.Amount} BTC. Burn: {record.BaseBurnTxHash}",
                        "BurnExitConsensusService.ExecuteBtcExit()");
                    return;
                }

                allSuccessfulAllocations = allocations;
                record.AllocationsJson = JsonConvert.SerializeObject(allocations);
                record.SentPlan = allocations;

                LogUtility.Log($"[BurnExitConsensus] BTC exit FIFO allocation plan: {allocations.Count} lock(s) for {record.Amount} BTC, burn={record.BaseBurnTxHash}",
                    "BurnExitConsensusService.ExecuteBtcExit()");

                // ----------------------------------------------------------------
                // Step 3: Broadcast VFX EXIT_TO_BTC to reserve FIFO on-chain (no BtcWithdrawals yet)
                // ----------------------------------------------------------------
                record.Status = BurnExitStatus.VfxTxCreated;
                record.StateSinceBlock = Globals.LastBlock?.Height ?? 0;
                var exitResult = await VBTCService.CreateBridgeExitToBTCTx(
                    ownerAddress,
                    record.Amount,
                    record.BtcDestination,
                    record.BaseBurnTxHash,
                    allSuccessfulAllocations,
                    null, // No BTC withdrawals yet — reservation only
                    record.ConsensusVotes,
                    minPayoutSats: VBTCService.NextBlockHeight >= Globals.ExitMinPayoutHeight ? record.MinPayoutSats : 0,
                    baseBurner: VBTCService.NextBlockHeight >= Globals.ExitPartRefundHeight ? record.BurnerAddress : "");

                if (!exitResult.Success)
                {
                    NoteExitNotSent(record, exitResult.TxHashOrError);
                    return;
                }

                record.CompletionVfxTxHash = exitResult.TxHashOrError;
                LogUtility.Log($"[BurnExitConsensus] VFX EXIT_TO_BTC TX: {exitResult.TxHashOrError}. Waiting for block inclusion before FROST signing.",
                    "BurnExitConsensusService.ExecuteBtcExit()");

                // ----------------------------------------------------------------
                // Step 4: Wait for VFX block confirmation — FIFO is now locked on-chain
                // ----------------------------------------------------------------
                var confirmed = await WaitForVfxTxConfirmation(exitResult.TxHashOrError, 120_000);
                if (!confirmed)
                {
                    LogUtility.Log($"[BurnExitConsensus] VFX EXIT_TO_BTC not confirmed in time for {record.BaseBurnTxHash}. Stuck exit detection will retry.",
                        "BurnExitConsensusService.ExecuteBtcExit()");
                    return;
                }

                if (IsOnWatchedVaults(record.AllocationsJson))
                {
                    // Stays in this status; CheckForStuckExits follows the chain's record until it is paid or failed.
                    record.DetectedAtBlock = Globals.LastBlock?.Height ?? record.DetectedAtBlock;
                    LogUtility.Log($"[BurnExitConsensus] VFX EXIT_TO_BTC confirmed for burn {record.BaseBurnTxHash}. Its Bitcoin transactions are fixed by consensus; the vaults' signers sign them and Bitcoin completes the exit.",
                        "BurnExitConsensusService.ExecuteBtcExit()");
                    return;
                }

                // The signers give no share until the EXIT_TO_BTC is past reorg depth: a ceremony started sooner fails, and
                // a failed one is retried through a FAIL and a fresh exit.
                await FROST.FrostSigningAuthorization.WaitForRequestToSettleAsync(VBTCBridgeBtcExitState.GetByBurnHash(record.BaseBurnTxHash)?.ExitVfxHeight ?? 0);

                LogUtility.Log($"[BurnExitConsensus] VFX EXIT_TO_BTC confirmed in block. Proceeding to FROST signing for burn {record.BaseBurnTxHash}.",
                    "BurnExitConsensusService.ExecuteBtcExit()");
            }
            else
            {
                if (IsOnWatchedVaults(record.AllocationsJson))
                {
                    // Sent, but the chain holds no exit for this burn (handled above otherwise): there is nothing to
                    // fail and no failure transaction would be accepted. Start over.
                    record.CompletionVfxTxHash = "";
                    record.Status = BurnExitStatus.Pending;
                    return;
                }

                // Retry path: EXIT_TO_BTC was confirmed but FROST failed previously.
                // Broadcast a FAIL TX to restore locks, then restart the full flow.
                LogUtility.Log($"[BurnExitConsensus] EXIT_TO_BTC already confirmed ({record.CompletionVfxTxHash}) but FROST not done. Broadcasting FAIL TX to restore locks before retry.",
                    "BurnExitConsensusService.ExecuteBtcExit()");

                try
                {
                    // Use the ORIGINAL allocations that were reserved by EXIT_TO_BTC,
                    // not freshly computed ones — the FAIL TX must restore the exact locks
                    // that were deducted on-chain by the original EXIT_TO_BTC.
                    List<PoolUnlockAllocation> retryAllocations;
                    if (!string.IsNullOrEmpty(record.AllocationsJson))
                    {
                        retryAllocations = JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(record.AllocationsJson)
                            ?? new List<PoolUnlockAllocation>();
                    }
                    else
                    {
                        // Fallback: if no stored allocations (e.g., pre-upgrade records), compute fresh.
                        // This is best-effort — may not match the original locks exactly.
                        ErrorLogUtility.LogError($"[BurnExitConsensus] No stored AllocationsJson for {record.BaseBurnTxHash}. Using fresh allocation (best-effort).",
                            "BurnExitConsensusService.ExecuteBtcExit()");
                        retryAllocations = BridgePoolUnlockService.ComputeCommittedAllocationPlan(record.Amount, excludedContracts) // gives locks back: committed balances
                            ?? new List<PoolUnlockAllocation>();
                    }

                    var failResult = await VBTCService.CreateBridgeExitToBTCFailTx(
                        ownerAddress,
                        record.BaseBurnTxHash,
                        record.CompletionVfxTxHash,
                        retryAllocations,
                        "Retry path: restoring locks for fresh allocation");

                    if (failResult.Success)
                    {
                        LogUtility.Log($"[BurnExitConsensus] FAIL TX for retry: {failResult.TxHashOrError}. Waiting for confirmation before restart.",
                            "BurnExitConsensusService.ExecuteBtcExit()");

                        // Wait for FAIL TX confirmation before resetting to Pending,
                        // otherwise the retry could allocate locks that haven't been restored yet.
                        var failConfirmed = await WaitForVfxTxConfirmation(failResult.TxHashOrError, 120_000);
                        if (!failConfirmed)
                        {
                            LogUtility.Log($"[BurnExitConsensus] FAIL TX not confirmed in time. Stuck exit will retry next cycle.",
                                "BurnExitConsensusService.ExecuteBtcExit()");
                            return;
                        }

                        record.CompletionVfxTxHash = "";
                        record.Status = BurnExitStatus.Pending;
                        return; // Will be picked up again by ProcessPendingBurns
                    }
                    else
                    {
                        // Not sent because another transaction of this caster waits (or its nonce fell behind): tried again shortly.
                        if (NotSentIsRetried(record, failResult.TxHashOrError, "FAIL TX for retry"))
                            return;
                        ErrorLogUtility.LogError($"[BurnExitConsensus] FAIL TX for retry failed: {failResult.TxHashOrError}. Cannot retry safely.",
                            "BurnExitConsensusService.ExecuteBtcExit()");
                        record.Status = BurnExitStatus.Failed;
                        return;
                    }
                }
                catch (Exception failEx)
                {
                    ErrorLogUtility.LogError($"[BurnExitConsensus] FAIL TX for retry exception: {failEx.Message}",
                        "BurnExitConsensusService.ExecuteBtcExit()");
                    record.Status = BurnExitStatus.Failed;
                    return;
                }
            }

            // ----------------------------------------------------------------
            // Step 5: Progressive FROST retry loop — sign + broadcast BTC
            // ----------------------------------------------------------------
            var btcWithdrawals = new List<BtcExitWithdrawalRecord>();
            decimal remainingAmount = record.Amount;
            const int MAX_RETRY_ROUNDS = 10;

            for (int round = 0; round < MAX_RETRY_ROUNDS && remainingAmount > 0.00000001M; round++)
            {
                // On first round, use the pre-computed allocations; on subsequent rounds, recompute
                List<PoolUnlockAllocation> roundAllocations;
                if (round == 0 && allSuccessfulAllocations.Count > 0)
                {
                    roundAllocations = allSuccessfulAllocations;
                }
                else
                {
                    roundAllocations = BridgePoolUnlockService.ComputeAllocationPlan(remainingAmount, excludedContracts, record.BaseBurnTxHash)
                        ?? new List<PoolUnlockAllocation>();
                }

                if (roundAllocations.Count == 0)
                {
                    LogUtility.Log($"[BurnExitConsensus] No eligible locks for remaining {remainingAmount} BTC (round {round + 1}). Burn: {record.BaseBurnTxHash}",
                        "BurnExitConsensusService.ExecuteBtcExit()");
                    break;
                }

                LogUtility.Log($"[BurnExitConsensus] FROST signing round {round + 1}: {roundAllocations.Count} lock(s) for {remainingAmount} BTC, burn={record.BaseBurnTxHash}",
                    "BurnExitConsensusService.ExecuteBtcExit()");

                var contractGroups = roundAllocations
                    .GroupBy(a => a.SmartContractUID)
                    .ToList();

                bool needRecompute = false;

                foreach (var group in contractGroups)
                {
                    var scUID = group.Key;
                    var groupAmount = group.Sum(a => a.UnlockAmount);

                    if (excludedContracts.Contains(scUID))
                        continue;

                    try
                    {
                        record.Status = BurnExitStatus.FrostInProgress;
                        record.StateSinceBlock = Globals.LastBlock?.Height ?? 0;

                        var syntheticHash = Attestation.BtcWithdrawals.ExitSigningReference(record.BaseBurnTxHash, scUID); // the signers' canonical spelling

                        var frostResult = await VBTCService.CompleteWithdrawal(
                            scUID, syntheticHash,
                            delegatedAmount: groupAmount,
                            delegatedBTCDestination: record.BtcDestination,
                            delegatedFeeRate: 10,
                            signOnly: true);

                        if (!frostResult.Success)
                        {
                            // Only blacklist on DEFINITIVE failures (bad keys, invalid signature, etc.).
                            // Transient conditions — unreachable validators, ceremony timing, Electrum/UTXO
                            // lookup failures — clear on their own; blacklisting a contract for one of
                            // those turned an Electrum blip into a 24h contract lockout.
                            var isTransient = (frostResult.Ceremony?.IsRetryable ?? false)
                                || frostResult.ErrorMessage.Contains(BitcoinTransactionService.TransientUtxoErrorMarker);

                            if (isTransient)
                            {
                                LogUtility.Log($"[BurnExitConsensus] FROST sign-only failed TRANSIENTLY for contract {scUID}: {frostResult.ErrorMessage}. NOT blacklisting; will retry next pass.",
                                    "BurnExitConsensusService.ExecuteBtcExit()");
                            }
                            else
                            {
                                FrostContractBlacklist.Blacklist(scUID, $"FROST signing failed: {frostResult.ErrorMessage}");
                                LogUtility.Log($"[BurnExitConsensus] FROST sign-only failed for contract {scUID}: {frostResult.ErrorMessage}. Auto-blacklisted. Will retry with other contracts.",
                                    "BurnExitConsensusService.ExecuteBtcExit()");
                            }
                            excludedContracts.Add(scUID);
                            needRecompute = true;
                            break;
                        }

                        var signedTxHex = frostResult.BTCTxHash;
                        if (string.IsNullOrWhiteSpace(signedTxHex))
                        {
                            LogUtility.Log($"[BurnExitConsensus] FROST sign-only produced empty signed hex for contract {scUID}. Will retry with other contracts.",
                                "BurnExitConsensusService.ExecuteBtcExit()");
                            excludedContracts.Add(scUID);
                            needRecompute = true;
                            break;
                        }

                        // Broadcast signed BTC tx for this contract group
                        var btcNetwork = Globals.BTCNetwork;
                        var signedBtcTx = NBitcoin.Transaction.Parse(signedTxHex, btcNetwork);
                        var broadcastResult = await BitcoinTransactionService.BroadcastTransaction(signedBtcTx);
                        if (!broadcastResult.Success)
                        {
                            LogUtility.Log($"[BurnExitConsensus] BTC broadcast failed for contract {scUID}: {broadcastResult.ErrorMessage}. Will retry with other contracts.",
                                "BurnExitConsensusService.ExecuteBtcExit()");
                            excludedContracts.Add(scUID);
                            needRecompute = true;
                            break;
                        }

                        long groupAmountSats = (long)(groupAmount * 100_000_000M);
                        btcWithdrawals.Add(new BtcExitWithdrawalRecord
                        {
                            SmartContractUID = scUID,
                            Amount = groupAmount,
                            AmountSats = groupAmountSats,
                            BtcTxHash = broadcastResult.TxHash
                        });

                        remainingAmount -= groupAmount;

                        LogUtility.Log($"[BurnExitConsensus] BTC withdrawal broadcast for contract {scUID}: {groupAmount} BTC, BTC TxHash: {broadcastResult.TxHash}. Remaining: {remainingAmount} BTC",
                            "BurnExitConsensusService.ExecuteBtcExit()");
                    }
                    catch (Exception frostEx)
                    {
                        ErrorLogUtility.LogError($"[BurnExitConsensus] FROST/BTC exception for contract {scUID}: {frostEx}",
                            "BurnExitConsensusService.ExecuteBtcExit()");
                        FrostContractBlacklist.Blacklist(scUID, $"FROST exception: {frostEx.Message}");
                        excludedContracts.Add(scUID);
                        needRecompute = true;
                        break;
                    }
                }

                if (!needRecompute)
                    break;
            }

            // Check if any BTC withdrawals succeeded
            if (btcWithdrawals.Count == 0)
            {
                // All FROST signing failed — broadcast FAIL TX to restore the FIFO locks on-chain
                // so the stuck exit detector can retry the full flow with fresh allocations.
                LogUtility.Log($"[BurnExitConsensus] All contract groups failed for BTC exit {record.BaseBurnTxHash}. Broadcasting FAIL TX to restore FIFO locks.",
                    "BurnExitConsensusService.ExecuteBtcExit()");

                try
                {
                    var failResult = await VBTCService.CreateBridgeExitToBTCFailTx(
                        ownerAddress,
                        record.BaseBurnTxHash,
                        record.CompletionVfxTxHash,
                        allSuccessfulAllocations,
                        "All FROST signing rounds failed");

                    if (failResult.Success)
                    {
                        LogUtility.Log($"[BurnExitConsensus] FAIL TX broadcast: {failResult.TxHashOrError}. Locks will be restored on-chain. Stuck exit will retry full flow.",
                            "BurnExitConsensusService.ExecuteBtcExit()");
                        // Clear CompletionVfxTxHash so the retry does the full flow (Steps 2-6)
                        record.CompletionVfxTxHash = "";
                    }
                    else
                    {
                        // Not sent because another transaction of this caster waits (or its nonce fell behind): the exit, still
                        // confirmed and not paid, comes back shortly to the retry path, which sends the FAIL TX first.
                        if (NotSentIsRetried(record, failResult.TxHashOrError, "FAIL TX"))
                            return;
                        ErrorLogUtility.LogError($"[BurnExitConsensus] FAIL TX broadcast failed: {failResult.TxHashOrError}. Locks remain deducted on-chain.",
                            "BurnExitConsensusService.ExecuteBtcExit()");
                    }
                }
                catch (Exception failEx)
                {
                    ErrorLogUtility.LogError($"[BurnExitConsensus] FAIL TX exception: {failEx.Message}",
                        "BurnExitConsensusService.ExecuteBtcExit()");
                }

                record.Status = BurnExitStatus.Failed;
                return;
            }

            var totalWithdrawnBtc = btcWithdrawals.Sum(w => w.Amount);
            record.BtcTxHash = string.Join(",", btcWithdrawals.Select(w => w.BtcTxHash));
            record.BtcWithdrawalsJson = JsonConvert.SerializeObject(btcWithdrawals);

            // If partial failure (some groups succeeded, some failed), broadcast a FAIL TX
            // for the failed allocations to restore/blacklist those locks on-chain.
            if (remainingAmount > 0.00000001M)
            {
                var succeededContracts = new HashSet<string>(btcWithdrawals.Select(w => w.SmartContractUID));
                var failedAllocations = allSuccessfulAllocations
                    .Where(a => !succeededContracts.Contains(a.SmartContractUID))
                    .ToList();

                if (failedAllocations.Count > 0)
                {
                    LogUtility.Log($"[BurnExitConsensus] Partial FROST failure: {btcWithdrawals.Count} succeeded, {failedAllocations.Count} allocation(s) failed. Broadcasting FAIL TX for failed locks.",
                        "BurnExitConsensusService.ExecuteBtcExit()");
                    record.FailedParts = failedAllocations;
                }
            }

            // The completion waits for the failed parts' FAIL to be mined: mined first, it closed the exit and the failure
            // was refused, leaving the failed parts' locks drawn for good (fifth review, round 22). Not yet: the stuck-exit
            // check sends what is missing later, and only the FAIL and the completion; the Bitcoin payments are not made again.
            if (!await FailedPartsClosed(record, ownerAddress, 300_000))
            {
                LogUtility.Log($"[BurnExitConsensus] BTC exit {record.BaseBurnTxHash}: the completion waits for the failed parts' FAIL TX to be mined.",
                    "BurnExitConsensusService.ExecuteBtcExit()");
                return;
            }

            LogUtility.Log($"[BurnExitConsensus] BTC exit: {btcWithdrawals.Count} BTC tx(s) broadcast, total={totalWithdrawnBtc} BTC. Now broadcasting VFX EXIT_TO_BTC_COMPLETE.",
                "BurnExitConsensusService.ExecuteBtcExit()");

            // ----------------------------------------------------------------
            // Step 6: Broadcast EXIT_TO_BTC_COMPLETE with all BTC tx hashes
            // ----------------------------------------------------------------
            var allBtcTxHashes = string.Join(",", btcWithdrawals.Select(w => w.BtcTxHash));
            var completeResult = await VBTCService.CreateBridgeExitToBTCCompleteTx(
                ownerAddress,
                record.BaseBurnTxHash,
                allBtcTxHashes,
                btcWithdrawals);

            if (!completeResult.Success)
            {
                LogUtility.Log($"[BurnExitConsensus] BTC sent but EXIT_TO_BTC_COMPLETE broadcast failed: {completeResult.TxHashOrError}. Stuck exit will retry.",
                    "BurnExitConsensusService.ExecuteBtcExit()");
                return;
            }

            record.Status = BurnExitStatus.Complete;
            LogUtility.Log($"[BurnExitConsensus] BTC exit complete! {btcWithdrawals.Count} BTC tx(s), VFX Complete TX: {completeResult.TxHashOrError}",
                "BurnExitConsensusService.ExecuteBtcExit()");
        }

        /// <summary>
        /// Whether a Bitcoin exit's completion may be sent: no part of it is still waiting for the FAIL that gives back the
        /// locks its vaults could not pay (<see cref="ProcessedBurnRecord.FailedParts"/>). Until the chain holds that
        /// FAIL, it is sent (again, when it is not waiting in the pool), and the completion waits; this node waits up to
        /// <paramref name="waitMs"/> for it to be mined. A FAIL a rule refuses is given up as before, and the completion goes.
        /// </summary>
        internal static async Task<bool> FailedPartsClosed(ProcessedBurnRecord record, string ownerAddress, int waitMs)
        {
            var failed = record.FailedParts;
            if (failed.Count == 0) return true;
            if (FailedPartsGivenBack(record.BaseBurnTxHash, failed))
            {
                record.FailedParts = new();
                return true;
            }

            var sent = await VBTCService.CreateBridgeExitToBTCFailTx(ownerAddress, record.BaseBurnTxHash, record.CompletionVfxTxHash, failed,
                $"Partial FROST failure: {failed.Count} lock(s) failed");
            if (!sent.Success)
            {
                // Its FAIL, or another transaction of this caster, waits in the pool, or its nonce fell behind: tried again.
                if (TransactionData.IsMempoolRefusal(sent.TxHashOrError) || VerifiedXCore.Services.TransactionValidatorService.IsNonceRefusal(sent.TxHashOrError))
                {
                    LogUtility.Log($"[BurnExitConsensus] FAIL TX for the unpaid parts of burn {record.BaseBurnTxHash} not sent yet ({sent.TxHashOrError}).", "BurnExitConsensusService");
                    return false;
                }
                ErrorLogUtility.LogError($"[BurnExitConsensus] FAIL TX for the unpaid parts of burn {record.BaseBurnTxHash} refused: {sent.TxHashOrError}. Failed locks remain deducted.",
                    "BurnExitConsensusService");
                record.FailedParts = new();
                return true;
            }
            LogUtility.Log($"[BurnExitConsensus] FAIL TX for the unpaid parts of burn {record.BaseBurnTxHash}: {sent.TxHashOrError}. Failed locks will be restored on-chain.",
                "BurnExitConsensusService");
            if (waitMs <= 0 || !await WaitForVfxTxConfirmation(sent.TxHashOrError, waitMs) || !FailedPartsGivenBack(record.BaseBurnTxHash, failed))
                return false;
            record.FailedParts = new();
            return true;
        }

        /// <summary>
        /// Whether the chain has taken <paramref name="failed"/> out of the burn's open exit (its FAIL is mined), or holds no
        /// open exit for the burn, so a completion has nothing to wait for.
        /// </summary>
        private static bool FailedPartsGivenBack(string burn, List<PoolUnlockAllocation> failed)
        {
            var exit = VBTCBridgeBtcExitState.GetByBurnTxHash(burn);
            if (exit == null || exit.IsComplete) return true;
            var planned = Attestation.BtcWithdrawals.AllocationsOf(exit);
            return !failed.Any(f => planned.Any(p => p.LockId == f.LockId && p.UnlockAmount == f.UnlockAmount));
        }

        private static async Task<bool> WaitForVfxTxConfirmation(string txHash, int timeoutMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                // Check if the TX exists in the blockchain (confirmed in a block)
                var txDb = TransactionData.GetAll();
                if (txDb != null)
                {
                    var tx = txDb.FindOne(t => t.Hash == txHash);
                    if (tx != null && tx.Height > 0)
                        return true;
                }
                await Task.Delay(3_000);
            }
            return false;
        }

        private static async Task BroadcastBurnAlert(BurnAlert alert) =>
            await BroadcastToAllCasters("BurnAlert", alert);

        private static async Task BroadcastToAllCasters<T>(string endpoint, T payload, string? except = null, string? only = null)
        {
            var casters = Globals.BlockCasters.ToList();
            var json = JsonConvert.SerializeObject(payload);

            var tasks = casters
                .Where(c => c.ValidatorAddress != Globals.ValidatorAddress && (except == null || c.ValidatorAddress != except) && (only == null || c.ValidatorAddress == only) && !string.IsNullOrEmpty(c.PeerIP))
                .Select(async c =>
                {
                    try
                    {
                        var url = $"http://{c.PeerIP}:{Globals.ValAPIPort}/valapi/Validator/{endpoint}";
                        await VerifiedXCore.Utilities.NodeHttp.PostWithoutReadingAsync(url, json); // the answer is not used: none of it is read
                    }
                    catch (Exception broadcastEx)
                    {
                        LogUtility.Log($"[BurnExitConsensus] Failed to broadcast {endpoint} to caster {c.ValidatorAddress} ({c.PeerIP}): {broadcastEx.Message}", "BurnExitConsensusService");
                    }
                });
            await Task.WhenAll(tasks);
        }

        /// <summary>
        /// A pool unlock was marked complete once broadcast. If its transaction is then refused (the destination's vault
        /// filled up meanwhile, or its locks were drawn by another unlock first) the burn sat unused for good. One whose
        /// burn the chain has not consumed some blocks after the broadcast is made again, from a new plan (fourth review,
        /// round 7). The burn hash is single-use in consensus, so a late first transaction and a second cannot both credit.
        /// </summary>
        /// <summary>
        /// Whether a pool unlock's record is to be made again: null when it is not one waiting to be seen mined (another
        /// kind, not complete, broadcast too recently), false when its burn was consumed, true when it was not.
        /// </summary>
        internal static bool? UnlockToRemake(ProcessedBurnRecord r, long currentBlock, Func<string, bool>? burnUsed = null, Func<string, bool>? stillPooled = null)
        {
            if (r.Status != BurnExitStatus.Complete || r.CompletionBroadcastAtBlock <= 0)
                return null;
            // A refund (Globals.BridgeBurnRefundHeight) is sent and followed the same way: made again if never mined. One
            // this node sent is followed by its record, not by its reason still holding: a reorganisation that removed the
            // failed exit it refunded as well left it complete here for good. Made again, its round decides refund or payout.
            if (r.ExitType != BurnExitType.VfxPoolUnlock && !r.IsRefund && RefundReasonFor(r, currentBlock + 1) == null)
                return null;
            var age = currentBlock - r.CompletionBroadcastAtBlock;
            if (age <= STUCK_EXIT_BLOCK_THRESHOLD && !(stillPooled != null && age >= DroppedUnlockBlocks && !stillPooled(r.CompletionVfxTxHash)))
                return null;
            return burnUsed == null ? true : !burnUsed(r.BaseBurnTxHash);
        }

        /// <summary>
        /// Blocks after its broadcast at which a pool unlock that has left this node's mempool without being mined is made
        /// again. A producer that finds its plan stale (another unlock drew the lock first) drops it from the mempool, and
        /// the burn then sat until <see cref="STUCK_EXIT_BLOCK_THRESHOLD"/> blocks had passed.
        /// </summary>
        internal const long DroppedUnlockBlocks = 3;

        /// <summary>Whether a transaction is still in this node's mempool.</summary>
        private static bool InThisMempool(string txHash) =>
            !string.IsNullOrEmpty(txHash) && TransactionData.GetPool().FindOne(x => x.Hash == txHash) != null;

        /// <summary>
        /// VFX blocks after a pool unlock's redemption was seen on chain during which it is watched for a reorganisation, below
        /// Globals.FinalityEnforceHeight (from it the watch lasts until the block is final). About a day: no rule bounds how deep
        /// a reorganisation goes there, and 500 left a redemption a deeper one removed unpaid. The startup catch-up reads this
        /// many blocks back.
        /// </summary>
        internal const long RedemptionWatchBlocks = 7_200;

        /// <summary>VFX blocks the chain must be found without a redemption, twice, before its unlock is voted on again.</summary>
        internal const long RedemptionMissingBlocks = 3;

        /// <summary>
        /// Whether the watch of a redemption seen at <paramref name="seenAt"/> is over. Below Globals.FinalityEnforceHeight
        /// (<paramref name="finalThrough"/> null there) after <see cref="RedemptionWatchBlocks"/>. From it, once the block it
        /// was seen at is final (Finality.FinalThrough): nothing rolls the node back below that, while a fixed count ended
        /// the watch during a stall of finality and a reorganisation deeper than it left the holder unpaid. A final height
        /// that cannot be read ends nothing (<paramref name="finalThrough"/> is then <see cref="long.MinValue"/>).
        /// </summary>
        internal static bool RedemptionWatchOver(long seenAt, long currentBlock, long? finalThrough) =>
            finalThrough is long final ? seenAt <= final : currentBlock - seenAt > RedemptionWatchBlocks;

        /// <summary>
        /// Pool unlocks and refunds this node holds as complete whose redemption the chain no longer has: a
        /// reorganisation removed the block that paid them. Each goes back to pending, to be voted on and paid again from
        /// the burn as Base has it. Only a pool unlock or a refund (a Bitcoin exit may already have paid on Bitcoin), only
        /// while this node is not itself waiting for the transaction it sent to be mined. Watched for
        /// <see cref="RedemptionWatchBlocks"/> from having seen it, and then until one last read finds the chain still
        /// holds it: a node whose tip passed the end of the watch while it caught up, after a stall, still reads the
        /// chain it caught up to before it lets the record go. Never while the node is restoring or replaying its state
        /// (the record of redeemed burns is emptied and refilled then), never on a read that failed, and only when the
        /// redemption is found missing again <see cref="RedemptionMissingBlocks"/> blocks after it was first. From
        /// Globals.FinalityEnforceHeight the watch lasts until the block it was seen at is final (<see cref="RedemptionWatchOver"/>).
        /// Returns how many were reopened.
        /// </summary>
        internal static int ReopenUnlocksTheChainLost(long currentBlock, Func<string, bool?>? redeemed = null, Func<string, bool>? inMempool = null, Func<bool>? stateIsSettled = null, Func<string, long?>? redeemedAt = null)
        {
            if (!(stateIsSettled ?? StateIsSettled)()) return 0;
            var reopened = 0;
            long? finalThrough = currentBlock + 1 >= Globals.FinalityEnforceHeight ? VerifiedXCore.Services.Finality.FinalThrough() ?? long.MinValue : null;
            var watched = _processedBurns.Values.Where(record => (record.ExitType == BurnExitType.VfxPoolUnlock || record.IsRefund)
                && record.Status == BurnExitStatus.Complete && record.CompletionBroadcastAtBlock <= 0 && record.RedemptionSeenAtBlock > 0).ToList();
            if (watched.Count == 0) return 0;
            // The blocks that hold the watched redemptions now, read once for all of them.
            var heightOf = redeemedAt ?? RedeemedAtOrUnknownFor(watched.Select(r => r.BaseBurnTxHash));
            foreach (var record in watched)
            {
                var has = (redeemed ?? RedeemedOrUnknown)(record.BaseBurnTxHash);
                if (has == null) continue; // not read: nothing is concluded
                // Watched from the block that holds the redemption now: one a reorganisation removed and a later block mined
                // again is watched from that block, not from where it was first seen, whose finality says nothing of it. A
                // height that could not be read concludes nothing either: the block it was seen at may no longer hold it.
                if (has == true)
                {
                    if (heightOf(record.BaseBurnTxHash) is not long holdsAt) continue;
                    if (holdsAt > record.RedemptionSeenAtBlock) record.RedemptionSeenAtBlock = holdsAt;
                }
                var watchOver = RedemptionWatchOver(record.RedemptionSeenAtBlock, currentBlock, finalThrough);
                if (has == true || (inMempool ?? InThisMempool)(record.CompletionVfxTxHash)) // held, or back in the mempool to be mined again
                {
                    record.RedemptionMissingSinceBlock = 0;
                    if (watchOver && has == true) record.RedemptionSeenAtBlock = 0; // settled: held on the last read
                    continue;
                }
                if (record.RedemptionMissingSinceBlock <= 0) { record.RedemptionMissingSinceBlock = currentBlock; continue; }
                if (currentBlock - record.RedemptionMissingSinceBlock < RedemptionMissingBlocks) continue;
                var wasRefund = record.IsRefund;
                lock (record.Sync)
                {
                    if (record.Status != BurnExitStatus.Complete) continue;
                    record.Status = BurnExitStatus.Pending;
                    record.RedemptionSeenAtBlock = 0;
                    record.RedemptionMissingSinceBlock = 0;
                    record.IsRefund = false; // the round decides again whether the burn is refunded or paid
                    record.CompletionVfxTxHash = "";
                    record.HandlerCasterAddress = "";
                    record.ConsensusVotes.Clear();
                    record.DetectedAtBlock = currentBlock;
                    record.DetectedAt = DateTime.UtcNow;
                    record.FieldsFromBase = false; // the round reads the amount and destination from Base again
                    record.NextAttemptAt = 0;
                    record.FailedRounds = 0;
                }
                reopened++;
                LogUtility.Log($"[BurnExitConsensus] The chain no longer holds the {(wasRefund ? "refund" : "pool unlock")} for burn {record.BaseBurnTxHash}; it is voted on again.", "BurnExitConsensusService");
            }
            return reopened;
        }

        /// <summary>Whether the node's state is as its chain has it: not being restored, replayed or caught up, and not downloading a replacement branch.</summary>
        private static bool StateIsSettled() =>
            Globals.IsChainSynced && !Globals.IsResyncing && !Globals.StopAllTimers && !VerifiedXCore.Utilities.ForkRecoveryUtility.IsInDownloadPhase;

        /// <summary>
        /// For the burns given, the VFX block that holds each one's redemption now (VBTCBridgeConsumedBurn.RedeemedAtHeights,
        /// one read for all): null for a burn none holds, and for every burn when the read failed.
        /// </summary>
        private static Func<string, long?> RedeemedAtOrUnknownFor(IEnumerable<string> baseBurnTxHashes)
        {
            Dictionary<string, long>? heights;
            try { heights = VBTCBridgeConsumedBurn.RedeemedAtHeights(baseBurnTxHashes); }
            catch { heights = null; }
            return hash => heights != null && heights.TryGetValue(hash, out var at) ? at : null;
        }

        /// <summary>Whether the chain's record of redeemed burns holds this burn; null when it could not be read.</summary>
        private static bool? RedeemedOrUnknown(string baseBurnTxHash)
        {
            try { return VBTCBridgeConsumedBurn.IsConsumedOrThrow(baseBurnTxHash); }
            catch { return null; }
        }

        /// <summary>
        /// A burn whose redemption the chain has completed through another caster's transaction is complete here too:
        /// this caster's record of it, left where its round ended, is not taken for an exit that stopped and put to new
        /// rounds. True when it was marked complete.
        /// </summary>
        internal static bool FollowRedemptionOnChain(ProcessedBurnRecord record, long currentBlock, Func<ProcessedBurnRecord, bool>? redeemed = null)
        {
            if (!(redeemed ?? RedemptionIsCompleteFor)(record)) return false;
            lock (record.Sync)
            {
                record.Status = BurnExitStatus.Complete;
                record.FoundOnBase = true; // the chain paid it: no longer an alert this node could not verify
                // Only a refund is watched as a pool unlock is: a Bitcoin exit may already have paid on Bitcoin.
                record.IsRefund = record.ExitType == BurnExitType.BtcExit && IsBurnRefundedOnChain(record.BaseBurnTxHash);
                if (record.ExitType == BurnExitType.VfxPoolUnlock || record.IsRefund) record.RedemptionSeenAtBlock = currentBlock;
            }
            LogUtility.Log($"[BurnExitConsensus] {record.BaseBurnTxHash} is redeemed on chain; this caster's record of it is complete.", "BurnExitConsensusService");
            return true;
        }

        /// <summary>
        /// Whether the chain has finished paying this record's burn. A pool unlock: the burn is in the record of redeemed
        /// burns. A Bitcoin exit: its exit on chain is complete, or the whole burn is refunded; a burn is recorded as
        /// redeemed once Bitcoin has paid the first vault's part, while the exit stays open until every part is paid.
        /// </summary>
        private static bool RedemptionIsCompleteFor(ProcessedBurnRecord record)
        {
            if (record.ExitType != BurnExitType.BtcExit) return RedemptionIsComplete(record.BaseBurnTxHash);
            try { return VBTCBridgeBtcExitState.GetByBurnHash(record.BaseBurnTxHash) is { IsComplete: true, IsFailedRecord: false } || IsBurnRefundedOnChain(record.BaseBurnTxHash); }
            catch { return false; }
        }

        internal static async Task RetryUnminedPoolUnlocks(long currentBlock)
        {
            if (!Globals.IsBlockCaster) return; // a node that is not a caster leaves it as it is (see CheckForStuckExits)
            foreach (var record in _processedBurns.Values.Where(r => !RoundRunning(r.BaseBurnTxHash) && UnlockToRemake(r, currentBlock, stillPooled: InThisMempool) != null).ToList())
            {
                if (UnlockToRemake(record, currentBlock, VBTCBridgeConsumedBurn.IsBurnUsedAnywhere, InThisMempool) == false) { record.CompletionBroadcastAtBlock = 0; record.RedemptionSeenAtBlock = currentBlock; continue; } // mined
                LogUtility.Log($"[BurnExitConsensus] Pool unlock {record.CompletionVfxTxHash} for burn {record.BaseBurnTxHash} was not mined ({currentBlock - record.CompletionBroadcastAtBlock} blocks, still in the mempool: {InThisMempool(record.CompletionVfxTxHash)}); made again.", "BurnExitConsensusService.RetryUnminedPoolUnlocks()");
                // Reset under the record's lock, pending last: this runs beside the sweep's rounds (ConsensusTick), and a round
                // the sweep started on a half-reset record would lose what it gathered.
                lock (record.Sync)
                {
                    // This node's own copy goes first: its mempool refuses a second transaction for the burn while it holds it.
                    DropOwnCopy(record.CompletionVfxTxHash);
                    record.CompletionBroadcastAtBlock = 0;
                    record.IsRefund = false; // the round decides again whether the burn is refunded or paid
                    record.DetectedAtBlock = currentBlock;
                    record.HandlerCasterAddress = "";
                    record.ConsensusVotes.Clear();
                    record.CompletionVfxTxHash = "";
                    record.Status = BurnExitStatus.Pending;
                }
                await RunConsensusRound(record.BaseBurnTxHash);
            }
        }

        /// <summary>Takes this node's copy of a transaction it sent out of its mempool; a copy that is not there is no matter.</summary>
        private static void DropOwnCopy(string txHash)
        {
            if (string.IsNullOrEmpty(txHash)) return;
            try { TransactionData.GetPool()?.DeleteManySafe(x => x.Hash == txHash); }
            catch (Exception ex) { ErrorLogUtility.LogError($"[BurnExitConsensus] Could not take {txHash} out of the mempool: {ex.Message}", "BurnExitConsensusService.DropOwnCopy()"); }
        }

        /// <summary>
        /// Whether the transaction this caster sent as a burn's handler can no longer be mined because another applied
        /// transaction drew a lock it names: a lock its plan draws no longer holds the part planned from it as validation
        /// takes it (from Globals.VaultRemainderMinimumHeight also a part that would leave the lock below the vault's smallest
        /// position), the transaction is in no block, and the chain has not redeemed the burn. The locks are read first: the
        /// transaction is in the recent blocks (Globals.MemBlocks) before its block's state is applied, so a lock its own
        /// block drew is never taken for one another drew. Looked at: a pool unlock this caster sent (complete for it), and
        /// an exit on watched vaults it sent that the chain does not hold. An exit on vaults the handler pays itself is left
        /// to the stuck-exit check, and so is an exit of this caster's that the chain holds as failed. A read that fails
        /// concludes nothing.
        /// </summary>
        internal static bool SentPlanLostALock(ProcessedBurnRecord r)
        {
            if (string.IsNullOrEmpty(r.CompletionVfxTxHash) || r.SentPlan is not { Count: > 0 } plan || r.IsRefund
                || string.IsNullOrEmpty(Globals.ValidatorAddress) || r.HandlerCasterAddress != Globals.ValidatorAddress)
                return false;
            var sentUnlock = r.ExitType == BurnExitType.VfxPoolUnlock && r.Status == BurnExitStatus.Complete && r.CompletionBroadcastAtBlock > 0;
            var sentWatchedExit = r.ExitType == BurnExitType.BtcExit && r.Status == BurnExitStatus.VfxTxCreated && string.IsNullOrEmpty(r.BtcTxHash);
            if (!sentUnlock && !sentWatchedExit) return false;
            try
            {
                var keepsMinimum = VBTCService.NextBlockHeight >= Globals.VaultRemainderMinimumHeight;
                var lockLost = plan.Any(a => a != null && VBTCBridgeLockState.GetByLockId(a.LockId) is { } held
                    && (held.IsUnlocked || held.RemainingAmount < a.UnlockAmount || held.RemainingAmountSats < (long)(a.UnlockAmount * 100_000_000M)
                        || keepsMinimum && Attestation.BtcVaultLedger.LockRemainderRefusal(held, a.UnlockAmount) != null));
                if (!lockLost) return false;
                if (Globals.MemBlocks.ContainsKey(r.CompletionVfxTxHash)) return false; // in a committed block
                if (sentWatchedExit && (!IsOnWatchedVaults(r.AllocationsJson) || VBTCBridgeBtcExitState.GetByBurnHash(r.BaseBurnTxHash) is { } onChain
                        && (!onChain.IsFailedRecord || onChain.ExitTxHash == r.CompletionVfxTxHash)))
                    return false;
                return !VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(r.BaseBurnTxHash);
            }
            catch { return false; }
        }

        /// <summary>
        /// Whether the votes a handler holds still serve to send the burn's transaction again: this node is still a caster
        /// and the handler they agreed to, and enough of them to carry the committee are at an age admission takes and sign
        /// what a vote for the burn signs at the next block (<see cref="RoundVoteMessage"/>). An activation height between
        /// the round and now can change that message (a Bitcoin exit's vote takes in the burner and the holder's least
        /// payout from their heights): votes signed before it do not serve. They bind the burn's amount, destination and
        /// handler, not which locks pay, and the chain redeems a burn once.
        /// </summary>
        internal static bool VotesStillServe(ProcessedBurnRecord r)
        {
            if (!Globals.IsBlockCaster || string.IsNullOrEmpty(Globals.ValidatorAddress) || r.HandlerCasterAddress != Globals.ValidatorAddress) return false;
            var next = VBTCService.NextBlockHeight;
            var signedForNext = VotesStillAdmitted(r.ConsensusVotes, next, TimeUtil.GetTime())
                .Where(v => !string.IsNullOrEmpty(v.CasterAddress) && !string.IsNullOrEmpty(v.Signature)
                    && VerifiedXCore.Services.SignatureService.VerifySignature(v.CasterAddress, RoundVoteMessage(r, v.Timestamp, next), v.Signature));
            return VotesCarry(signedForNext, ExitCommittee(), RequiredCasterSignatures);
        }

        /// <summary>
        /// Each stuck-exit check: a burn whose transaction from this caster lost a lock to another applied transaction
        /// (<see cref="SentPlanLostALock"/>) is made again now, not after <see cref="STUCK_EXIT_BLOCK_THRESHOLD"/> blocks.
        /// This node's copy leaves its mempool first: the mempool refuses a second transaction for the burn while it holds
        /// one. The round's votes are used again when they still serve (<see cref="VotesStillServe"/>); otherwise a new
        /// round is held. Peers may still hold the old copy for a while and refuse the new one meanwhile.
        /// </summary>
        internal static async Task RemakeExitsThatLostALock(long currentBlock)
        {
            if (!Globals.IsBlockCaster) return; // a node that is not a caster leaves it as it is (see CheckForStuckExits)
            foreach (var record in _processedBurns.Values.Where(r => !RoundRunning(r.BaseBurnTxHash) && SentPlanLostALock(r)).ToList())
            {
                if (!_activeRounds.TryAdd(record.BaseBurnTxHash, 0)) continue; // a round started on it meanwhile
                var reuse = false;
                try
                {
                    string stale;
                    lock (record.Sync)
                    {
                        if (!SentPlanLostALock(record)) continue;
                        stale = record.CompletionVfxTxHash;
                        DropOwnCopy(stale);
                        reuse = VotesStillServe(record);
                        record.CompletionVfxTxHash = "";
                        record.CompletionBroadcastAtBlock = 0;
                        record.AllocationsJson = "";
                        record.SentPlan = null;
                        record.DetectedAtBlock = currentBlock;
                        record.StateSinceBlock = currentBlock;
                        if (reuse)
                            record.Status = BurnExitStatus.ConsensusReached;
                        else
                            StartAFreshRound(record);
                    }
                    LogUtility.Log($"[BurnExitConsensus] {record.BaseBurnTxHash}: a lock its transaction {stale} draws was drawn by another; made again {(reuse ? "with the round's votes" : "after a new round")}.",
                        "BurnExitConsensusService.RemakeExitsThatLostALock()");
                    if (reuse)
                    {
                        await ExecutionGate.WaitAsync();
                        try
                        {
                            // Waiting its turn, the votes may have stopped serving (the committee changed, they grew too
                            // old): then a new round is held, as for a round's own exit.
                            if (!VotesStillServe(record))
                            {
                                StartAFreshRound(record);
                                reuse = false;
                            }
                            else
                            {
                                var tipBefore = Globals.LastBlock?.Height ?? 0;
                                await ExecuteExitTransaction(record);
                                if (SentAnExit(record, tipBefore))
                                    await WaitUntilOnChain(() => SentTransactionIsInABlock(record), MostAnExitHoldsTheTurn, TimeSpan.FromSeconds(1));
                                // A transaction made again on the round's votes that was not taken does not give the burn up:
                                // a new round is held for it, as it would have been without the votes.
                                else if (record.Status == BurnExitStatus.Failed)
                                {
                                    LogUtility.Log($"[BurnExitConsensus] {record.BaseBurnTxHash}: made again on the round's votes and not sent; a new round will be held.",
                                        "BurnExitConsensusService.RemakeExitsThatLostALock()");
                                    StartAFreshRound(record);
                                    reuse = false;
                                }
                            }
                        }
                        finally { ExecutionGate.Release(); }
                    }
                }
                finally { _activeRounds.TryRemove(record.BaseBurnTxHash, out _); }
                if (!reuse) await RunConsensusRound(record.BaseBurnTxHash);
            }
        }

        /// <summary>
        /// Detects exits stuck in any intermediate state for too long.
        /// For BTC exits where BTC was already sent, only retries the COMPLETE broadcast.
        /// For all other cases, resets to Pending for re-consensus.
        /// </summary>
        private static async Task CheckForStuckExits()
        {
            var currentBlock = Globals.LastBlock?.Height ?? 0;
            await RemakeExitsThatLostALock(currentBlock);
            await RetryUnminedPoolUnlocks(currentBlock);
            ReopenUnlocksTheChainLost(currentBlock);
            var stuckExits = _processedBurns.Values
                .Where(r => (r.Status == BurnExitStatus.InConsensus ||
                             r.Status == BurnExitStatus.ConsensusReached ||
                             r.Status == BurnExitStatus.VfxTxCreated ||
                             r.Status == BurnExitStatus.FrostInProgress) &&
                            currentBlock - StuckClockFrom(r) > STUCK_EXIT_BLOCK_THRESHOLD
                            // A round still running here (waiting for its turn to execute) is not stuck: it is left to finish.
                            && !RoundRunning(r.BaseBurnTxHash)
                            // Nor is one whose handler elsewhere says it is still waiting for its turn.
                            && !HandlerHoldsItsTurn(r, currentBlock, TimeUtil.GetTime()))
                .ToList();

            foreach (var stuck in stuckExits)
            {
                // Paid through another caster's transaction since this caster's round: nothing is stuck.
                if (FollowRedemptionOnChain(stuck, currentBlock)) continue;

                // An exit consensus pays is not stuck while the chain holds it open: it is waiting for Bitcoin.
                var watchedOnChain = stuck.ExitType == BurnExitType.BtcExit ? WatchedExitOnChain(stuck.BaseBurnTxHash) : null;
                if (watchedOnChain != null && !watchedOnChain.IsFailedRecord)
                {
                    FollowWatchedExit(stuck, watchedOnChain);
                    continue;
                }

                // If BTC was already sent (BtcTxHash populated), do NOT restart the full flow.
                // Only retry the EXIT_TO_BTC_COMPLETE broadcast to avoid double-sending BTC.
                if (stuck.ExitType == BurnExitType.BtcExit && !string.IsNullOrEmpty(stuck.BtcTxHash))
                {
                    LogUtility.Log($"[BurnExitConsensus] Stuck exit with BTC already sent: {stuck.BaseBurnTxHash} (status={stuck.Status}, btcTx={stuck.BtcTxHash}). Retrying COMPLETE broadcast only.",
                        "BurnExitConsensusService.CheckForStuckExits()");

                    try
                    {
                        var ownerAddress = Globals.ValidatorAddress;
                        var btcTxHashes = stuck.BtcTxHash;

                        // Reconstruct BtcExitWithdrawalRecords from stored JSON, falling back to hash-only
                        List<BtcExitWithdrawalRecord> btcWithdrawals;
                        if (!string.IsNullOrEmpty(stuck.BtcWithdrawalsJson))
                        {
                            btcWithdrawals = JsonConvert.DeserializeObject<List<BtcExitWithdrawalRecord>>(stuck.BtcWithdrawalsJson)
                                ?? new List<BtcExitWithdrawalRecord>();
                        }
                        else
                        {
                            var withdrawalHashes = btcTxHashes.Split(',', StringSplitOptions.RemoveEmptyEntries);
                            btcWithdrawals = withdrawalHashes.Select(h => new BtcExitWithdrawalRecord
                            {
                                BtcTxHash = h.Trim()
                            }).ToList();
                        }

                        // The parts its vaults could not pay are given back first: the completion waits for their FAIL.
                        if (!await FailedPartsClosed(stuck, ownerAddress, 0))
                        {
                            stuck.DetectedAtBlock = currentBlock;
                            continue;
                        }

                        var completeResult = await VBTCService.CreateBridgeExitToBTCCompleteTx(
                            ownerAddress,
                            stuck.BaseBurnTxHash,
                            btcTxHashes,
                            btcWithdrawals);

                        if (completeResult.Success)
                        {
                            stuck.Status = BurnExitStatus.Complete;
                            LogUtility.Log($"[BurnExitConsensus] Retry COMPLETE broadcast succeeded: {completeResult.TxHashOrError}",
                                "BurnExitConsensusService.CheckForStuckExits()");
                        }
                        else
                        {
                            LogUtility.Log($"[BurnExitConsensus] Retry COMPLETE broadcast failed: {completeResult.TxHashOrError}. Will retry next cycle.",
                                "BurnExitConsensusService.CheckForStuckExits()");
                            stuck.DetectedAtBlock = currentBlock; // Reset timer for next retry
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"[BurnExitConsensus] Retry COMPLETE exception: {ex.Message}",
                            "BurnExitConsensusService.CheckForStuckExits()");
                        stuck.DetectedAtBlock = currentBlock;
                    }
                    continue;
                }

                // A node that is not a block caster leaves the exit as it is. Its round could elect no handler (its own
                // proposal is not of the committee), and its sweep takes no pending burn (ProcessPendingBurns), so the
                // reset left the burn pending here for good. The committee's casters hold the burn themselves, and this
                // node takes it up again once it is a caster again.
                if (!Globals.IsBlockCaster) continue;

                LogUtility.Log($"[BurnExitConsensus] Stuck exit: {stuck.BaseBurnTxHash} (status={stuck.Status}). Retrying.", "BurnExitConsensusService");
                // Another caster was elected with the votes and its exit has not reached the chain since: it is passed over
                // in this burn's later elections.
                if (stuck.Status == BurnExitStatus.ConsensusReached && stuck.HandlerCasterAddress.Length > 0 && stuck.HandlerCasterAddress != Globals.ValidatorAddress)
                {
                    stuck.PassedOverHandlers[stuck.HandlerCasterAddress] = currentBlock;
                    LogUtility.Log($"[BurnExitConsensus] {stuck.BaseBurnTxHash}: handler {stuck.HandlerCasterAddress} did not bring the exit on chain; it is passed over in its elections for {PassOverBlocks} blocks.", "BurnExitConsensusService");
                }
                lock (stuck.Sync) // pending last, under the lock: the sweep's rounds run beside this lane (ConsensusTick)
                {
                    stuck.DetectedAtBlock = currentBlock;
                    stuck.HandlerCasterAddress = "";
                    stuck.ConsensusVotes.Clear();
                    stuck.Status = BurnExitStatus.Pending;
                }
                await RunConsensusRound(stuck.BaseBurnTxHash);
            }
        }

        internal static void PruneExpiredRecords()
        {
            var now = DateTime.UtcNow;
            var runsRounds = Globals.IsBlockCaster;
            var toRemove = _processedBurns
                .Where(kvp =>
                    // A pool unlock still watched for a reorganisation is kept until the watch ends.
                    (kvp.Value.Status == BurnExitStatus.Complete && kvp.Value.RedemptionSeenAtBlock <= 0 && (now - kvp.Value.DetectedAt).TotalHours > COMPLETED_TTL_HOURS) ||
                    (kvp.Value.Status == BurnExitStatus.Failed && (now - kvp.Value.DetectedAt).TotalHours > FAILED_TTL_HOURS) ||
                    // An alerted burn this node never found on Base: dropped, and taken again if it is alerted or seen later.
                    // One being looked up right now is left to its round.
                    (kvp.Value.IsUnverifiedAlert && kvp.Value.Status != BurnExitStatus.InConsensus && kvp.Value.RedemptionSeenAtBlock <= 0
                        && (now - kvp.Value.DetectedAt).TotalMinutes > UNVERIFIED_ALERT_TTL_MINUTES) ||
                    // An alerted burn found on Base on a node that is not a block caster: it starts no round for it
                    // (ProcessPendingBurns), so the record would only wait, with the round text held for it, until a
                    // restart. It is dropped on the same schedule; once this node casts, its watch of Base reads back
                    // over the burns it passed while it did not.
                    (!runsRounds && kvp.Value.AlertedBy.Length > 0 && kvp.Value.FoundOnBase && kvp.Value.Status == BurnExitStatus.Pending
                        && kvp.Value.RedemptionSeenAtBlock <= 0 && (now - kvp.Value.DetectedAt).TotalMinutes > UNVERIFIED_ALERT_TTL_MINUTES))
                .Select(kvp => kvp.Key).ToList();

            foreach (var key in toRemove)
                _processedBurns.TryRemove(key, out _);

            // Orphaned round state (burns no longer tracked) must not accumulate.
            foreach (var key in _proposals.Keys.Where(k => !_processedBurns.ContainsKey(k)).ToList())
                _proposals.TryRemove(key, out _);
            foreach (var key in _confirmations.Keys.Where(k => !_processedBurns.ContainsKey(k)).ToList())
                _confirmations.TryRemove(key, out _);
        }

        public static Dictionary<string, object> GetRegistryStatus() => new()
        {
            ["Total"] = _processedBurns.Count,
            ["Pending"] = _processedBurns.Values.Count(r => r.Status == BurnExitStatus.Pending),
            ["InConsensus"] = _processedBurns.Values.Count(r => r.Status == BurnExitStatus.InConsensus),
            ["FrostInProgress"] = _processedBurns.Values.Count(r => r.Status == BurnExitStatus.FrostInProgress),
            ["Complete"] = _processedBurns.Values.Count(r => r.Status == BurnExitStatus.Complete),
            ["Failed"] = _processedBurns.Values.Count(r => r.Status == BurnExitStatus.Failed)
        };

        /// <summary>
        /// Whether a burn this node's watch of Base has just read is already tracked. A record a caster's alert made
        /// is from then on a burn this node found on Base itself: it is kept and no longer counts against that caster.
        /// </summary>
        public static bool IsAlreadyProcessed(string baseBurnTxHash) => IsAlreadyProcessed(baseBurnTxHash, null, 0M, "", "", "");

        /// <summary>
        /// Whether the burn this node's watch of Base just read is tracked already; when it is, the record is marked found
        /// on Base, and one a peer's alert made and still pending takes the event's exit type, amount, destination and
        /// burner, which the alert claimed and nobody signed.
        /// </summary>
        public static bool IsAlreadyProcessed(string baseBurnTxHash, BurnExitType? exitType, decimal amount, string burner, string btcDestination, string vfxDestination)
        {
            if (!_processedBurns.TryGetValue(baseBurnTxHash, out var record))
                return false;
            lock (record.Sync)
            {
                // Only while no round has started: a round reads the record's fields from its start (see Sync).
                if (exitType is { } type && !record.FieldsFromBase && record.Status == BurnExitStatus.Pending)
                {
                    record.ExitType = type;
                    record.Amount = amount;
                    record.BurnerAddress = burner ?? "";
                    record.BtcDestination = type == BurnExitType.BtcExit ? btcDestination ?? "" : "";
                    record.VfxDestinationAddress = type == BurnExitType.VfxPoolUnlock ? vfxDestination ?? "" : "";
                    record.FieldsFromBase = true;
                }
                // Found on Base here for the first time, the burn is final there: a pending record is due at once. Its wait
                // was set by a round that ran on a peer's alert before the burn was final and read "not yet", and the watch
                // starts no round for a burn already tracked, so the burn's round waited out the backoff meant for an
                // unreachable Base.
                if (!record.FoundOnBase && record.Status == BurnExitStatus.Pending)
                    record.NextAttemptAt = 0;
                record.FoundOnBase = true;
            }
            return true;
        }

        /// <summary>Map internal BurnExitType enum to the string burn type used by BridgeCasterConsensus vote verification.</summary>
        private static string BurnTypeString(BurnExitType t) => t == BurnExitType.BtcExit ? "BTC_EXIT" : "POOL_EXIT";

        /// <summary>
        /// Sign a vote message for a burn exit confirmation using this node's validator key.
        /// Returns empty string on failure.
        /// </summary>
        /// <summary>
        /// Reads the burn event from Base and checks it matches the record (amount + destination).
        /// Returns Transient=true when the answer could not be obtained (retry later) rather than a
        /// definitive mismatch.
        /// </summary>
        /// <summary>Overwrite the record's amount and destination with what Base actually burned.</summary>
        public static void ApplyEvidenceCorrection(ProcessedBurnRecord record, BaseBridgeService.BurnEventInfo? evidence)
        {
            if (record == null || evidence == null) return;
            record.Amount = (decimal)evidence.AmountSats / 100_000_000M;
            if (record.ExitType == BurnExitType.VfxPoolUnlock) record.VfxDestinationAddress = evidence.Destination ?? "";
            else record.BtcDestination = evidence.Destination ?? "";
            if (!string.IsNullOrEmpty(evidence.Burner)) record.BurnerAddress = evidence.Burner;
        }

        internal static async Task<(bool Ok, bool Transient, string Reason, BaseBridgeService.BurnEventInfo? Evidence)> VerifyBurnEvidenceAsync(ProcessedBurnRecord record)
        {
            if (!BaseBridgeService.IsEnabled && BaseBridgeService.BurnEventsForTests == null)
                return (false, true, "Base bridge RPC/contract not configured on this caster; cannot verify the burn", null);

            var expectedSats = (long)(record.Amount * 100_000_000M);
            var expectedDest = record.ExitType == BurnExitType.VfxPoolUnlock ? record.VfxDestinationAddress : record.BtcDestination;

            var read = await BaseBridgeService.ReadBurnAsync(record.BaseBurnTxHash, vfxExit: record.ExitType == BurnExitType.VfxPoolUnlock);
            if (!read.Ok)
            {
                // Only "not yet" is transient: no provider answered, none has the transaction, or its block is not final
                // on Base. "No matching event" / "did not succeed" are answers: the alert pointed at something that is
                // not a burn of this type.
                var transient = read.NotYet;
                // A positioned id met before the path-audit rules (a caster a block behind the one that named it) is
                // asked again once they are reached, not failed and pruned (#291).
                if (string.Equals(read.Reason, BaseBridgeService.PositionBeforeRules, StringComparison.Ordinal))
                    return (false, true, $"burn evidence not yet: {read.Reason}", null);
                // The type comes from Base too, like the amount and destination: a committee caster's alert naming the
                // other type had every caster that took it fail the burn and skip it for good (fifth review, round 21).
                if (!transient)
                {
                    var other = await BaseBridgeService.ReadBurnAsync(record.BaseBurnTxHash, vfxExit: record.ExitType != BurnExitType.VfxPoolUnlock);
                    if (other.Ok && other.Info != null)
                    {
                        record.ExitType = record.ExitType == BurnExitType.VfxPoolUnlock ? BurnExitType.BtcExit : BurnExitType.VfxPoolUnlock;
                        return (false, false, "burn evidence: the burn is of the other type; the record takes Base's", other.Info);
                    }
                    // The other type's look-up has no answer yet: asked again later, not failed (round 22).
                    if (other.NotYet)
                        transient = true;
                }
                return (false, transient, $"burn evidence unavailable: {read.Reason}", null);
            }

            var (matches, mismatch) = BridgeCasterConsensus.BurnEvidenceMatches(read.Info, expectedSats, expectedDest);
            return matches ? (true, false, "", read.Info) : (false, false, $"burn evidence mismatch: {mismatch}", read.Info);
        }

        private static string SignMessageWithValidatorKey(string message)
        {
            try
            {
                var account = Data.AccountData.GetSingleAccount(Globals.ValidatorAddress);
                if (account == null) return "";
                var privKey = account.GetPrivKey;
                if (privKey == null) return "";
                var sig = VerifiedXCore.Services.SignatureService.CreateSignature(message, privKey, account.PublicKey);
                return sig == "ERROR" ? "" : sig;
            }
            catch { return ""; }
        }
    }
}
