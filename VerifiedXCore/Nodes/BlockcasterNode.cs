using Elmah.ContentSyndication;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Collections.Concurrent;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks.Dataflow;
using System.Xml.Schema;
using static VerifiedXCore.Utilities.CasterLogUtility;


namespace VerifiedXCore.Nodes
{
    public class BlockcasterNode : IHostedService, IDisposable
    {
        #region Variables and Instance Class
        public static IHubContext<P2PBlockcasterServer> HubContext;
        private readonly IHubContext<P2PBlockcasterServer> _hubContext;
        private readonly IHostApplicationLifetime _appLifetime;
        private static ConcurrentBag<(string, long, string)> ValidatorApprovalBag = new ConcurrentBag<(string, long, string)>();
        const int PROOF_COLLECTION_TIME = 6000; // 6 seconds — sync barrier for caster proof exchange (was 3s; increased to handle newly-joined caster timing skew)
        const int APPROVAL_WINDOW = 4000;       // 4 seconds (was 8s) — reduced because VRF is deterministic
        const int CASTER_VOTE_WINDOW = 3000;    // 3 seconds per-caster HTTP timeout (was 4s)
        const int GET_APPROVAL_HTTP_TIMEOUT_MS = 2000; // per-caster HTTP; parallelized
        const int BLOCK_REQUEST_WINDOW = 8000;  // 8 seconds (was 12s)
        const int MAX_ROUND_DURATION_MS = 20000; // 20 seconds — hard cap for entire consensus round
        const int WINNER_VERIFY_TIMEOUT_MS = 5000; // 5 seconds — total time for winner verification
        const int RETRY_DELAY_MS = 300;          // 300ms — delay between round retries
        /// <summary>Replacement-round state; <see langword="volatile"/> so readers see latest reference without torn reads of the field itself.</summary>
        public static volatile ReplacementRound? _currentRound;
        public static volatile List<string>? _allCasterAddresses;
        public static CasterRoundAudit? CasterRoundAudit = null;
        static long _lastStartingOverLogTicks;
    /// <summary>Height-based deduplication: tracks the highest block height currently being processed or already accepted via ReceiveConfirmedBlock.</summary>
    private static long _acceptedHeight = -1;

    /// <summary>The chain went back to <paramref name="tip"/>: the blocks above it are taken anew when they are pushed.</summary>
    internal static void ForgetAcceptedAbove(long tip)
    {
        for (var was = Interlocked.Read(ref _acceptedHeight); was > tip;)
        {
            var now = Interlocked.CompareExchange(ref _acceptedHeight, tip, was);
            if (now == was) return;
            was = now;
        }
    }
    /// <summary>Timestamp (Environment.TickCount64) of the last successful block acceptance. Used for desync recovery.</summary>
    private static long _lastBlockAcceptedTick = Environment.TickCount64;
    internal const int DESYNC_RECOVERY_TIMEOUT_MS = 45000; // 45 seconds without a new block → trigger reconcile (A4: no longer a gate bypass)
    /// <summary>A4: single-flight guard + attempt counter for the desync reconcile path that replaced the gate bypass.</summary>
    private static int _desyncReconcileRunning = 0;
    private static int _desyncReconcileAttempts = 0;
    /// <summary>DESYNC-ESCALATION-FIX (Sep 2026): tick of the last counted reconcile attempt. Two
    /// message-7 arrivals 6 s apart during ONE stall used to count as "2 failed attempts" and roll
    /// back a healthy tip; an arrival within DESYNC_RECOVERY_TIMEOUT_MS of the previous attempt no
    /// longer advances the counter.</summary>
    private static long _lastDesyncAttemptTick = 0;
    /// <summary>Escalation to a rollback requires this many SPACED reconcile attempts.</summary>
    internal const int DESYNC_ESCALATION_ATTEMPTS = 2;

    /// <summary>DESYNC-CLOCK-FIX (Sep 2026): the stall clock used to refresh only on a message-7
    /// commit, so a validator that received a few blocks via P2P gossip / HeightSync instead looked
    /// "stuck" to the next message-7 arrival and ran a reconcile — and two such stretches ≥45 s
    /// apart escalated to a rollback of a correct tip. Every committed block now refreshes it.
    /// Called from BlockValidatorService right after the block is added to the chain.</summary>
    internal static void NoteBlockCommitted()
    {
        Interlocked.Exchange(ref _lastBlockAcceptedTick, Environment.TickCount64);
        Interlocked.Exchange(ref _desyncReconcileAttempts, 0);
    }

    /// <summary>A reconcile attempt only counts toward escalation if a full stall window has passed since the previous one.</summary>
    internal static bool CountsAsNewDesyncAttempt(long msSinceLastAttempt) => msSinceLastAttempt >= DESYNC_RECOVERY_TIMEOUT_MS;

    /// <summary>Roll back only after enough spaced attempts AND when the stall is not this node's own pending-hash gate.</summary>
    internal static bool ShouldEscalateDesyncToRollback(int spacedAttempts, bool ownPendingGateStall)
        => spacedAttempts >= DESYNC_ESCALATION_ATTEMPTS && !ownPendingGateStall;
        /// <summary>Throttle for "block rejected" log messages — tracks last logged height per validator to prevent spam.</summary>
        private static readonly ConcurrentDictionary<string, long> _rejectionLogTracker = new();

    // Dynamic reference points for block delay calculation — epoch-based (reset every N blocks)
    private static long ReferenceHeight = -1;
    private static long ReferenceTime = -1;
    const int EPOCH_SIZE = 10; // Reset timing reference every N blocks; allows drift correction to accumulate

    /// <summary>Tracks BlockCasters.Count from the previous round to detect when a new caster joins.</summary>
    private static int _previousCasterCount = -1;

    // Readiness barrier constants
    const int READINESS_CHECK_INTERVAL_MS = 2000;
    const int READINESS_MAX_WAIT_MS = 60000; // 60 seconds max wait for peers
    const int BLOCK_HASH_AGREEMENT_TIMEOUT_MS = 5000; // 5 seconds for block hash agreement phase
    /// <summary>When message 7 arrives slightly before local hash agreement publishes <see cref="Globals.CasterApprovedBlockHashDict"/>, wait briefly.</summary>
    const int RECEIVE_AGREED_HASH_SPIN_MS = 300;
    const int WINNER_AGREEMENT_TIMEOUT_MS = 4000; // 4 seconds for mandatory winner agreement phase

    /// <summary>Tracks consecutive hash sync failures at the same height to break infinite loops.</summary>
    private static long _hashSyncFailHeight = -1;
    private static int _hashSyncFailCount = 0;
    const int HASH_SYNC_MAX_RETRIES = 3; // After this many consecutive failures at same height, skip sync and proceed

    /// <summary>DETERMINISTIC-CONSENSUS: Tracks consecutive winner agreement failures at the same height for deadlock safety net.</summary>
    private static long _winnerAgreementFailHeight = -1;
    private static int _winnerAgreementFailCount = 0;
    const int WINNER_AGREEMENT_DEADLOCK_THRESHOLD = 5; // After this many failures at same height, use deterministic tiebreaker

    /// <summary>
    /// CONSENSUS-V2 (Fix #6): Size-tiered deadlock thresholds. With only 2 casters,
    /// supermajority requires both to agree — there is zero tolerance for a single
    /// network hiccup. Waiting 5 rounds before tiebreaking on a 2-caster bootstrap
    /// can stall block production for 30+ seconds. Tier the threshold by pool size:
    ///   2 casters → 2 fails before tiebreak (≈10s stall ceiling)
    ///   3-4 casters → 3 fails (still tight quorum)
    ///   5+ casters → original 5 fails (resilient, prefer organic agreement)
    /// </summary>
    internal static int GetWinnerAgreementDeadlockThreshold(int casterCount)
    {
        if (casterCount <= 2) return 2;
        if (casterCount <= 4) return 3;
        return WINNER_AGREEMENT_DEADLOCK_THRESHOLD;
    }

    /// <summary>
    /// CONSENSUS-V2 (Fix #6): Same size-tiered scaling for forced chain reconciliation
    /// after consecutive block-hash agreement failures. Bootstrap pools should reconcile
    /// faster (any disagreement at 2 casters is total disagreement).
    /// </summary>
    internal static int GetBlockHashAgreementReconcileThreshold(int casterCount)
    {
        if (casterCount <= 2) return 2;
        return BLOCK_HASH_AGREEMENT_RECONCILE_THRESHOLD;
    }

    /// <summary>DETERMINISTIC-CONSENSUS: Tracks last height at which validator list sync was performed.</summary>
    private static long _lastValidatorListSyncHeight = 0;
    /// <summary>
    /// CONSENSUS-V2 (Fix #4): Tightened from 50 → 10 blocks. With 30+ validators we can't afford to
    /// wait ~5 minutes for two casters' NetworkValidators sets to converge. The sync is cheap
    /// (one tiny POST per peer) so amortized cost is negligible at 10-block cadence.
    /// </summary>
    const int VALIDATOR_LIST_SYNC_INTERVAL = 10;


    /// <summary>Consecutive rounds where multi-caster block hash agreement failed (no commit).</summary>
    private static int _consecutiveBlockHashAgreementFailures;
    const int BLOCK_HASH_AGREEMENT_RECONCILE_THRESHOLD = 3;

    /// <summary>Consecutive failures to fetch the majority block during hash agreement (divergence risk).</summary>
    private static int _consecutiveMajorityBlockFetchFailures;
    const int BLOCK_FETCH_FAIL_HALT_THRESHOLD = 5;
    private static int _casterConsensusHalted; // 0 = running, 1 = halt until reconciliation

    /// <summary>Tracks consecutive block-fetch failures per winner address at a given height.
    /// After WINNER_SKIP_THRESHOLD consecutive failures for the same winner at the same height,
    /// that winner is excluded from proof sorting so the next VRF candidate can be tried.</summary>
    private static readonly ConcurrentDictionary<string, (long height, int failCount)> _winnerFetchFailures = new();
    const int WINNER_SKIP_THRESHOLD = 3; // Skip winner after this many consecutive block-fetch failures at same height

    /// <summary>FIX D2: Tracks cumulative winner verification failures across rounds.
    /// (totalFails, excludeUntilHeight). Escalating exclusion: 3-5→10 blocks, 6-9→50 blocks, 10+→evict from NetworkValidators.</summary>
    private static readonly ConcurrentDictionary<string, (int totalFails, long excludeUntilHeight)> _winnerCumulativeFailures = new();
    /// <summary>FIX D1: Whether fresh startup detection has run (once per process lifetime).</summary>
    private static bool _freshStartupChecked = false;
    const long FRESH_STARTUP_THRESHOLD_SECONDS = 300; // 5 minutes

    /// <summary>FORK-RECOVERY: Tracks consecutive rounds where lastBlock height did not advance.
    /// When this exceeds FORK_RECOVERY_THRESHOLD and hash sync has already failed, triggers
    /// automatic rollback + resync to heal a node stuck on a minority-fork block.</summary>
    private static long _forkStuckHeight = -1;
    private static int _forkStuckRounds = 0;
    private static int _forkRecoveryInProgress; // 0 = idle, 1 = running (interlocked)
    const int FORK_RECOVERY_THRESHOLD = 5; // After this many stuck rounds, trigger self-healing
    /// <summary>FIX 5: Lower threshold for forced height sync + block download when stuck.
    /// Unlike full fork recovery (which requires hash sync failure), this lighter-weight
    /// path simply re-syncs height with peers and downloads missing blocks. This handles
    /// the scenario where a caster falls behind due to bans/network issues but doesn't
    /// have a hash mismatch (it just never received the newer blocks).</summary>
    const int STUCK_RESYNC_THRESHOLD = 3; // After 3 stuck rounds, force height sync

    /// <summary>FIX D3: Clears all winner failure tracking for a given address.
    /// Called when a heartbeat TX is detected, indicating the validator restarted.</summary>
    public static void ClearWinnerFailures(string address)
    {
        if (string.IsNullOrEmpty(address)) return;
        _winnerFetchFailures.TryRemove(address, out _);
        _winnerCumulativeFailures.TryRemove(address, out _);
        CasterLogUtility.Log($"ClearWinnerFailures: cleared all failure tracking for {address} (heartbeat/block success)", "PROOFS");
    }


        public BlockcasterNode(IHubContext<P2PBlockcasterServer> hubContext, IHostApplicationLifetime appLifetime)
        {
            _hubContext = hubContext;
            HubContext = hubContext;
            _appLifetime = appLifetime;
        }

        #endregion

        #region Start Async Methods

        public async Task StartAsync(CancellationToken stoppingToken)
        {
            _ = StartCastingRounds();

            _ = MonitorCasters();

            _ = VreeService.RunAsync();
        }

        #endregion

        #region Monitor Casters
        private static async Task MonitorCasters()
        {
            while (true && !string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                var delay = Task.Delay(new TimeSpan(0, 0, 5));

                if (!Globals.BlockCasters.Any())
                {
                    CasterLogUtility.Log(
                        $"MonitorTick BlockCasters empty → calling GetBlockcasters(). Self={Globals.ValidatorAddress} IsBlockCaster={Globals.IsBlockCaster}",
                        "CasterFlow");
                    await ValidatorNode.GetBlockcasters();
                    await delay;
                    continue;
                }

                // Per-tick snapshot so we can always see the caster pool state the monitor
                // is reasoning about. Critical for diagnosing "stuck as validator, never promoted"
                // and "promoted but never solving blocks" scenarios.
                {
                    var addrs = string.Join(",", Globals.BlockCasters.Select(c => c.ValidatorAddress ?? "?"));
                    var selfInList = Globals.BlockCasters.Any(c => c.ValidatorAddress == Globals.ValidatorAddress);
                    CasterLogUtility.Log(
                        $"MonitorTick | Self={Globals.ValidatorAddress} | IsBlockCaster={Globals.IsBlockCaster} | " +
                        $"self-in-BlockCasters={selfInList} | BlockCasters.Count={Globals.BlockCasters.Count} addrs=[{addrs}] | " +
                        $"NetworkValidators.Count={Globals.NetworkValidators.Count} | IsBootstrapMode={Globals.IsBootstrapMode} | height={Globals.LastBlock.Height}",
                        "CasterFlow");
                }

                // SEAT-HEAL: in the record era the record decides whether this node holds a seat; peers' live lists
                // don't (they drop a restarted member until it resumes). The round loop's resume gate decides when it
                // may cast. Before a record exists the old majority-of-live-lists rule below still applies.
                if (!Globals.IsBlockCaster && CasterMembershipStore.GetSeatRecord() is { } seatHead
                    && seatHead.Casters.Any(c => c.Address == Globals.ValidatorAddress))
                {
                    CasterLogUtility.Log($"SelfRecovery: record seq {seatHead.RecordSeq} lists this node — IsBlockCaster=true; casting waits for the resume checks.", "CasterFlow");
                    Globals.IsBlockCaster = true;
                }

                if (!Globals.IsBlockCaster)
                {
                    // A validator that does not cast keeps its membership record current here; its only other adoption is
                    // GetBlockcasters at startup, and a record minted after that never reached it (ValidatorMembershipPull).
                    await ValidatorMembershipPull.PullIfDueAsync();

                    // FIX 4: Self-recovery heartbeat — poll a peer caster's /GetCasters endpoint.
                    // If our address appears in their caster list, we were promoted but missed the notification.
                    // Flip IsBlockCaster=true and merge the caster list so we can begin consensus.
                    var selfRecovered = false;
                    try
                    {
                        // SELF-DEMOTE-FLAP FIX: poll EVERY peer caster (was .Take(2)) and require a
                        // strict majority of responders to list us before flipping IsBlockCaster=true.
                        // One peer holding a stale pre-restart committee keeps reachable ex-casters in
                        // its list forever; with any-single-peer semantics that lone stale view
                        // re-promoted this node every tick while the casting loop (which trusts our
                        // own BlockCasters list) demoted it right back — an endless [SELF-DEMOTE] flap.
                        var peers = Globals.BlockCasters.ToList()
                            .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress)
                            .ToList();
                        if (peers.Any())
                        {
                            int srPeersReached = 0, srConfirms = 0;
                            string? srConfirmingResp = null;
                            using var hc = Globals.HttpClientFactory.CreateClient();
                            hc.Timeout = TimeSpan.FromSeconds(5);
                            foreach (var peer in peers)
                            {
                                try
                                {
                                    var ip = peer.PeerIP!.Replace("::ffff:", "");
                                    var url = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetCasters";
                                    var resp = await hc.GetStringAsync(url);
                                    if (string.IsNullOrEmpty(resp))
                                        continue;
                                    srPeersReached++;
                                    if (resp.Contains(Globals.ValidatorAddress!))
                                    {
                                        srConfirms++;
                                        srConfirmingResp ??= resp;
                                    }
                                }
                                catch { /* peer unreachable, try next */ }
                            }

                            if (srConfirms > 0 && srConfirms * 2 > srPeersReached)
                            {
                                CasterLogUtility.Log(
                                    $"SelfRecovery: {srConfirms}/{srPeersReached} reachable peers report us in caster list — flipping IsBlockCaster=true",
                                    "CasterFlow");
                                Globals.IsBlockCaster = true;
                                selfRecovered = true;
                                // Merge the confirming peer's caster list into ours
                                var parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<dynamic>(srConfirmingResp!);
                                if (parsed?.Casters != null)
                                {
                                    foreach (var c in parsed.Casters)
                                    {
                                        string addr = c.Address?.ToString() ?? "";
                                        string pip = c.PeerIP?.ToString() ?? "";
                                        string pk = c.PublicKey?.ToString() ?? "";
                                        if (!string.IsNullOrEmpty(addr) && !Globals.BlockCasters.Any(x => x.ValidatorAddress == addr))
                                        {
                                            // 6/5-OVERFLOW FIX: use the atomic capped add so a merged peer list
                                            // can't push BlockCasters past MaxCasters or duplicate an entry.
                                            CasterDiscoveryService.AddBlockCasterIfRoomAndUnique(new Peers { ValidatorAddress = addr, PeerIP = pip, ValidatorPublicKey = pk });
                                        }
                                    }
                                }
                                // FIX: Hydrate NetworkValidator entries for ALL casters (including self)
                                // after SelfRecovery merges the caster list. Without this, the newly-
                                // promoted node's own entry (and any other freshly-discovered casters)
                                // may have IsFullyTrusted=false or LastSeen=0 in NetworkValidators,
                                // causing GenerateProofsFromNetworkValidatorsLegacy() to filter them
                                // out of allProofs — preventing them from ever winning blocks.
                                var srNow = TimeUtil.GetTime();
                                foreach (var caster in Globals.BlockCasters.ToList())
                                {
                                    if (string.IsNullOrEmpty(caster.ValidatorAddress))
                                        continue;
                                    if (Globals.NetworkValidators.TryGetValue(caster.ValidatorAddress, out var nv))
                                    {
                                        nv.IsFullyTrusted = true;
                                        nv.LastSeen = srNow;
                                        nv.CheckFailCount = 0;
                                        Globals.NetworkValidators[caster.ValidatorAddress] = nv;
                                    }
                                    else if (!string.IsNullOrEmpty(caster.PeerIP))
                                    {
                                        Globals.NetworkValidators[caster.ValidatorAddress] = new Models.NetworkValidator
                                        {
                                            Address = caster.ValidatorAddress,
                                            IPAddress = (caster.PeerIP ?? "").Replace("::ffff:", ""),
                                            PublicKey = Models.NetworkValidator.BoundPublicKey(caster.ValidatorAddress, caster.ValidatorPublicKey), // VX-15
                                            IsFullyTrusted = true,
                                            LastSeen = srNow,
                                            CheckFailCount = 0,
                                            FirstSeenAtHeight = Globals.LastBlock?.Height ?? 0,
                                            FirstAdvertised = srNow,
                                        };
                                    }
                                }
                                Utilities.ProofUtility.ClearProofGenerationCache();
                                CasterLogUtility.Log(
                                    $"SelfRecovery: hydrated {Globals.BlockCasters.Count} casters in NetworkValidators and cleared proof cache",
                                    "CasterFlow");
                            }
                            else if (srConfirms > 0)
                            {
                                CasterLogUtility.Log(
                                    $"SelfRecovery: only {srConfirms}/{srPeersReached} reachable peers list us — minority (stale peer view?). Staying non-caster.",
                                    "CasterFlow");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        CasterLogUtility.Log($"SelfRecovery heartbeat error: {ex.Message}", "CasterFlow");
                    }

                    if (!selfRecovered)
                    {
                        CasterLogUtility.Log(
                            $"MonitorTick SKIP promotion-related work — IsBlockCaster=false. Will retry in 10s.",
                            "CasterFlow");
                        // SEAT-HEAL: not casting, this node keeps no absence timers.
                        try { await CasterSeatService.ObserveCommitteeAsync(); }
                        catch (Exception ex) { CasterLogUtility.Log($"SEAT error: {ex.Message}", "SEAT"); }
                        await Task.Delay(new TimeSpan(0, 0, 10));
                        continue;
                    }
                    // If self-recovered, fall through to normal caster work
                }


                // FIX 2b: Proactively unban any caster IPs every MonitorTick (5s).
                // This catches bans that accumulated before Fix 1 was deployed and
                // ensures casters can always communicate during consensus rounds.
                BanService.UnbanCasterIPs();

                if (!Globals.IsBootstrapMode)
                {
                    await PingCasters();

                    // HEAL: add-only re-admission of record-era committee members that PingCasters
                    // evicted during a transient outage and that are reachable again. Removal stays
                    // with PingCasters + signed-rotation reconcile. No-op in the legacy era.
                    // try/catch is required — this loop body has no exception guard, and an escaped
                    // exception would silently kill the monitor loop.
                    try { await CasterMembershipService.TryHealBlockCastersFromRecordAsync(); }
                    catch (Exception ex) { CasterLogUtility.Log($"HEAL error: {ex.Message}", "CasterFlow"); }
                }

                // SEAT-HEAL: time every member's absence, and past the grace period remove one (seat proposer only).
                try
                {
                    await CasterSeatService.DepartIfEjectedAsync();
                    await CasterSeatService.ObserveCommitteeAsync();
                    await CasterSeatService.TryRemoveAbsentAsync();
                }
                catch (Exception ex) { CasterLogUtility.Log($"SEAT error: {ex.Message}", "SEAT"); }

                // WATCHDOG: height-delta stall detector — the only signal a silently-failing round
                // cannot reset. Escalation re-kicks heal + the fork check on its own cadence.
                await ChainProgressWatchdog.TickAsync("MonitorCasters");

                // EVICTION-AWARE: Periodic check — if we think we're a caster but no peer
                // caster lists us, we were evicted (e.g., after a network blip where peers
                // replaced us). This catches bootstrap casters that reconnect and accidentally
                // re-add themselves, as well as any node that somehow ended up as a phantom caster.
                if (Globals.IsBlockCaster)
                {
                    var wasEvicted = await CasterDiscoveryService.PerformEvictionAwarenessCheckAsync();
                    if (wasEvicted)
                    {
                        CasterLogUtility.Log(
                            "MonitorCasters: eviction detected — skipping caster work this cycle. " +
                            "Node will participate as regular validator until re-promoted.",
                            "EVICTION-AWARE");
                        await Task.Delay(10000);
                        continue;
                    }
                }

                if (Globals.BlockCasters.Any())
                {
                    await CasterDiscoveryService.EvaluateCasterPool();
                    await CasterDiscoveryService.CheckForStall();
                }
                else if (Globals.IsBlockCaster)
                {
                    await CasterDiscoveryService.EvaluateCasterPool();
                }

                var casterList = Globals.BlockCasters.ToList();

                // Legacy live-list replacement; in the record era seats change only through signed records.
                if (!Globals.IsBootstrapMode && !CasterMembershipStore.RecordEraActive && casterList.Count < Globals.MaxBlockCasters)
                    await InitiateReplacement(Globals.LastBlock.Height);

                await CasterDiscoveryService.RefreshIfDueAsync();

                // Chain-based validator liveness sweep: every 500 blocks, reconcile
                // NetworkValidators against on-chain REGISTER/HEARTBEAT TX activity.
                // Removes validators that haven't posted a TX in the scan window and
                // discovers new validators from chain data. No HTTP pinging needed.
                await CasterDiscoveryService.ChainBasedValidatorSweepAsync();

                // Purge validators with high fail counts + not seen recently (safety net).
                // This was previously defined but never called — now it runs every tick.
                CasterDiscoveryService.PurgeStaleValidators();

                // Periodically audit existing casters for outdated versions.
                // This prevents deadlocks where a caster inflates the quorum but can't produce proofs.
                await CasterDiscoveryService.AuditExistingCasterVersions();

                await Task.Delay(10000);

            }
        }

        private static async Task BroadcastConsensusBlockAsync(Block block, string winnerAddress)
        {
            if (block == null)
                return;

            // Wave 4 HOLD-UNTIL-QUORUM: at enforced heights a sub-quorum block is never broadcast.
            // The attach polls ~3.75s per attempt; retry twice more (~11s total) while peer
            // attestations keep arriving via SubmitAttestation pushes. On persistent failure the
            // round retries — receivers would reject a sub-quorum block anyway.
            var attached = await ConsensusCertificateHelper.TryAttachCertificateAsync(block, winnerAddress);
            if (!attached && block.Height >= Globals.CertEnforceHeight)
            {
                for (var attempt = 0; attempt < 2 && !attached; attempt++)
                    attached = await ConsensusCertificateHelper.TryAttachCertificateAsync(block, winnerAddress);

                if (!attached)
                {
                    CasterLogUtility.Log(
                        $"CERT: HOLDING broadcast of block {block.Height} — certificate quorum not reached after retries. Round will retry.",
                        "CERT");
                    ConsoleWriterService.OutputValCaster($"[Cert] Block {block.Height} held — no attestation quorum. Round retries.");
                    return;
                }
            }

            _ = Broadcast("7", JsonConvert.SerializeObject(block), "");
        }

        /// <summary>
        /// PHASE 2: After SyncBlockHashWithPeersAsync corrects this caster's own block,
        /// broadcast the canonical block to all connected validators so they can correct
        /// themselves without waiting for the next round.
        /// Uses message type "FC" (Fork Correction) through the existing GetCasterMessage channel.
        /// </summary>
        private static async Task BroadcastForkCorrectionToValidators(long height, string blockJson)
        {
            try
            {
                var data = JsonConvert.SerializeObject(new { Height = height, BlockJson = blockJson });
                // A1 FIX: the "FC" handler lives on the GetValMessage channel (ValidatorNode.ProcessData).
                // The caster-channel broadcast below only reaches peer casters (handled by the new
                // "FC" case in BlockcasterNode.ProcessData) — validators need the val-channel send.
                await ValidatorNode.Broadcast("FC", data);
                await Broadcast("FC", data, "");
                CasterLogUtility.Log(
                    $"[ForkCorrection] Broadcasted correction for height {height} to all connected validators.",
                    "FORK-CORRECTION");
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log(
                    $"[ForkCorrection] Error broadcasting correction: {ex.Message}",
                    "FORK-CORRECTION");
            }
        }

        /// <summary>One caster HTTP poll; used in parallel so N casters finish in ~one timeout instead of N×6s.</summary>
        private static async Task PollCasterGetApprovalAsync(Peers caster, Proof finalizedWinner)
        {
            if (string.IsNullOrEmpty(caster.PeerIP))
                return;
            using var client = Globals.HttpClientFactory.CreateClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(GET_APPROVAL_HTTP_TIMEOUT_MS));
            try
            {
                var uri = $"http://{caster.PeerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/getapproval/{finalizedWinner.BlockHeight}";
                var response = await client.GetAsync(uri, cts.Token);
                if (!response.IsSuccessStatusCode)
                    return;
                var responseJson = await response.Content.ReadAsStringAsync();
                if (responseJson == null)
                    return;
                if (responseJson == "1")
                {
                    await Task.Delay(200);
                    for (var count = 0; count < 3; count++)
                    {
                        response = await client.GetAsync(uri, cts.Token);
                        responseJson = await response.Content.ReadAsStringAsync();
                        if (responseJson == "0" || responseJson != "1")
                            await Task.Delay(200);
                        else
                            break;
                    }
                }
                if (responseJson != "0" && responseJson != "1")
                {
                    var remoteCasterRound = JsonConvert.DeserializeObject<CasterRound>(responseJson);
                    if (remoteCasterRound != null)
                        await GetApproval(caster.PeerIP, finalizedWinner.BlockHeight, remoteCasterRound.Validator);
                }
            }
            catch (Exception ex)
            {
                if (Globals.OptionalLogging)
                    ErrorLogUtility.LogError($"PollCasterGetApproval {caster.PeerIP}: {ex.Message}", "BlockcasterNode");
            }
        }

        #endregion

        #region Ping Casters
        /// <summary>Throttle the "PingCasters start/end" summary logs to roughly one per 30s so we don't flood the log.</summary>
        private static long _lastPingCastersLogTick;

        /// <summary>DISAVOW FIX: consecutive PingCasters passes in which a listed caster's /Health
        /// reported IsBlockCaster=false — i.e. the node itself denies being a caster. Keyed by
        /// validator address. Reachability-only eviction can never clear these entries (an ex-caster
        /// from before a rolling restart stays online and answers heartbeats forever), which left
        /// stale committee views feeding phantom re-promotions on other nodes. The streak requirement
        /// protects a freshly promoted node that hasn't flipped its own IsBlockCaster yet — SelfRecovery
        /// gets several monitor ticks to do so before the threshold is reached.</summary>
        private static readonly ConcurrentDictionary<string, int> _casterDisavowalStreaks = new();
        const int CASTER_DISAVOWAL_THRESHOLD = 3;

        public static async Task PingCasters()
        {
            var casterList = Globals.BlockCasters.ToList();

            if (!casterList.Any())
                return;

            var shouldLog = (Environment.TickCount64 - _lastPingCastersLogTick) > 30_000;
            if (shouldLog)
            {
                _lastPingCastersLogTick = Environment.TickCount64;
                CasterLogUtility.Log(
                    $"PingCasters start — {casterList.Count} peers in list (self skipped). " +
                    $"Self={Globals.ValidatorAddress} addrs=[{string.Join(",", casterList.Select(c => c.ValidatorAddress ?? "?"))}]",
                    "CasterFlow");
            }

            HashSet<string> removeList = new HashSet<string>();


            foreach (var caster in casterList)
            {
                // Never ping ourselves. The loopback from our external PeerIP often fails
                // due to NAT hairpin being disabled on home/NAT'd setups, which would
                // falsely evict this node from its own BlockCasters list immediately after
                // promotion. That flip-flops Globals.IsBlockCaster back to false in
                // StartCastingRounds and breaks consensus participation until restart.
                if (!string.IsNullOrEmpty(caster.ValidatorAddress)
                    && caster.ValidatorAddress == Globals.ValidatorAddress)
                    continue;

                int retryCount = 0;
                do
                {
                    try
                    {
                        using (var client = Globals.HttpClientFactory.CreateClient())
                        {
                            
                            // DISAVOW FIX: probe /Health instead of /heartbeat — identical reachability
                            // semantics (200 whenever the node is up) but the body carries the peer's own
                            // IsBlockCaster so stale committee entries can be detected below.
                            var uri = $"http://{caster.PeerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/Health";


                            var response = await client.GetAsync(uri).WaitAsync(new TimeSpan(0, 0, 3));
                            await Task.Delay(100);

                            if (!response.IsSuccessStatusCode)
                            {
                                // Mixed-version safety: a peer without /Health (pre-upgrade build) 404s.
                                // Fall back to the legacy /heartbeat probe for reachability so an old but
                                // healthy caster is never counted offline.
                                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                                {
                                    try
                                    {
                                        var hbUri = $"http://{caster.PeerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/heartbeat";
                                        var hbResponse = await client.GetAsync(hbUri).WaitAsync(new TimeSpan(0, 0, 3));
                                        if (hbResponse.IsSuccessStatusCode)
                                            break;
                                    }
                                    catch { /* fall through to failure counting */ }
                                }

                                retryCount++;
                                if (retryCount == 3)
                                {
                                    removeList.Add(caster.PeerIP);
                                }
                            }
                            else
                            {
                                // Reachable. A reachable peer that itself reports IsBlockCaster=false is a
                                // stale committee entry (e.g. an ex-caster from before a rolling restart);
                                // reachability alone would keep it in our list forever, and our stale view
                                // would in turn feed phantom SelfRecovery promotions on that node. Evict
                                // only after CASTER_DISAVOWAL_THRESHOLD consecutive disavowals so a node
                                // mid-promotion is never dropped for a transient false.
                                if (!string.IsNullOrEmpty(caster.ValidatorAddress))
                                {
                                    bool? peerSaysCaster = null;
                                    try
                                    {
                                        var body = await response.Content.ReadAsStringAsync();
                                        var health = Newtonsoft.Json.JsonConvert.DeserializeAnonymousType(body, new { IsBlockCaster = (bool?)null });
                                        peerSaysCaster = health?.IsBlockCaster;
                                    }
                                    catch { /* unparsable body — no disavowal signal */ }

                                    if (peerSaysCaster == false)
                                    {
                                        var streak = _casterDisavowalStreaks.AddOrUpdate(caster.ValidatorAddress, 1, (_, v) => v + 1);
                                        if (streak >= CASTER_DISAVOWAL_THRESHOLD)
                                        {
                                            removeList.Add(caster.PeerIP);
                                            CasterLogUtility.Log(
                                                $"PingCasters DISAVOW: {caster.ValidatorAddress} ({caster.PeerIP}) reported IsBlockCaster=false for {streak} consecutive checks — evicting stale committee entry.",
                                                "CasterFlow");
                                            ConsoleWriterService.OutputValCaster(
                                                $"[PingCasters] Removing {caster.ValidatorAddress} ({caster.PeerIP}) — node reports it is not a caster.");
                                        }
                                    }
                                    else if (peerSaysCaster == true)
                                    {
                                        _casterDisavowalStreaks.TryRemove(caster.ValidatorAddress, out _);
                                    }
                                }
                                break;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        retryCount++;
                        if (retryCount == 3)
                        {
                            removeList.Add(caster.PeerIP);
                        }
                    }
                } while (retryCount < 4);
                
            }

            if(removeList.Any())
            { 
                var nCasterList = casterList.Where(x => !removeList.Contains(x.PeerIP)).ToList();
                ConcurrentBag<Peers> nBag = new ConcurrentBag<Peers>();
                nCasterList.ForEach(x => { nBag.Add(x); });
                Globals.BlockCasters = nBag;
                Globals.SyncKnownCastersFromBlockCasters();

                CasterLogUtility.Log(
                    $"PingCasters EVICTED {removeList.Count} offline peer(s): [{string.Join(",", removeList)}]. " +
                    $"BlockCasters.Count now {Globals.BlockCasters.Count}",
                    "CasterFlow");

                foreach (var removedIP in removeList)
                {
                    var removedCaster = casterList.FirstOrDefault(c => c.PeerIP == removedIP);
                    var removedAddr = removedCaster?.ValidatorAddress ?? "unknown";
                    ConsoleWriterService.OutputValCaster($"[PingCasters] Removed offline caster {removedAddr} ({removedIP})");
                    _ = CasterDiscoveryService.OnCasterRemoved(removedAddr);

                    // FIX: Also remove from BlockCasterNodes (SignalR connection dict)
                    // so debug output and downstream consumers don't see stale entries.
                    // BlockCasterNodes uses cleaned IP (no port) as key.
                    var cleanIP = (removedIP ?? "").Replace("::ffff:", "").Replace(":" + Globals.Port, "");
                    if (!string.IsNullOrEmpty(cleanIP))
                    {
                        if (Globals.BlockCasterNodes.TryRemove(cleanIP, out var removedNode))
                        {
                            try { _ = removedNode?.Connection?.DisposeAsync().AsTask(); } catch { }
                            CasterLogUtility.Log(
                                $"PingCasters: also cleaned up BlockCasterNodes entry for {cleanIP}",
                                "CasterFlow");
                        }
                    }
                }
            }
            else if (shouldLog)
            {
                CasterLogUtility.Log($"PingCasters end — no evictions", "CasterFlow");
            }

            // DISAVOW FIX: drop disavowal streaks for anyone no longer in the list so a
            // later re-promotion of the same address starts from a clean slate.
            try
            {
                var trackedAddrs = new HashSet<string>(
                    Globals.BlockCasters.ToList()
                        .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress))
                        .Select(c => c.ValidatorAddress!));
                foreach (var key in _casterDisavowalStreaks.Keys.Where(k => !trackedAddrs.Contains(k)).ToList())
                    _casterDisavowalStreaks.TryRemove(key, out _);
            }
            catch { /* best-effort cleanup */ }

            // FIX: Periodic cleanup of stale BlockCasterNodes entries.
            // These are SignalR connections that are no longer in the BlockCasters list
            // (e.g., a caster was removed but the SignalR entry persisted), or that
            // have been stale for too long (no heartbeat for 5+ minutes).
            try
            {
                var activeCasterIPs = new HashSet<string>(
                    Globals.BlockCasters.ToList()
                        .Where(c => !string.IsNullOrEmpty(c.PeerIP))
                        .Select(c => c.PeerIP!.Replace("::ffff:", "").Replace(":" + Globals.Port, "")),
                    StringComparer.OrdinalIgnoreCase);

                var nowUtc = DateTime.UtcNow;
                var staleSignalRKeys = new List<string>();
                foreach (var kv in Globals.BlockCasterNodes)
                {
                    var key = kv.Key;
                    var node = kv.Value;
                    if (node == null) { staleSignalRKeys.Add(key); continue; }

                    // 1) Not in BlockCasters anymore → stale
                    if (!activeCasterIPs.Contains(key))
                    {
                        staleSignalRKeys.Add(key);
                        continue;
                    }

                    // 2) Last checked > 5 min ago AND height is -1 (never synced) → stale
                    var lastChecked = node.NodeLastChecked;
                    if (node.NodeHeight <= 0 &&
                        (lastChecked == null || (nowUtc - lastChecked.Value).TotalMinutes > 5))
                    {
                        staleSignalRKeys.Add(key);
                    }
                }

                foreach (var key in staleSignalRKeys)
                {
                    if (Globals.BlockCasterNodes.TryRemove(key, out var removedNode))
                    {
                        try { _ = removedNode?.Connection?.DisposeAsync().AsTask(); } catch { }
                        CasterLogUtility.Log(
                            $"PingCasters: cleaned up stale BlockCasterNodes entry for {key} (not in BlockCasters or stale heartbeat)",
                            "CasterFlow");
                    }
                }
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"PingCasters: stale-cleanup error: {ex.Message}", "CasterFlow");
            }
        }

        /// <summary>
        /// Single heartbeat GET with a 3s timeout — the same probe PingCasters uses for eviction,
        /// so the heal path re-admits on exactly the criterion eviction uses. Any failure mode
        /// (non-success status, timeout, connect error) returns false.
        /// </summary>
        internal static async Task<bool> IsCasterReachableAsync(string peerIp)
        {
            try
            {
                using var client = Globals.HttpClientFactory.CreateClient();
                var uri = $"http://{peerIp.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/heartbeat";
                var response = await client.GetAsync(uri).WaitAsync(new TimeSpan(0, 0, 3));
                return response.IsSuccessStatusCode;
            }
            catch { return false; }
        }

        #endregion

        #region Initiate Replacement Casters
        public static async Task<bool> InitiateReplacement(long blockHeight)
        {
            // Only start a new round if there isn't one in progress
            bool result = false;
            var casterList = Globals.BlockCasters.ToList();
            var casterIPList = casterList.Select(x => x.PeerIP).ToHashSet();
            var currentBlockCasters = Globals.NetworkValidators.Values.Where(x => casterIPList.Contains(x.IPAddress)).ToList();
            _currentRound = new ReplacementRound();

            while (_currentRound.EndTime > TimeUtil.GetTime())
            {
                if (_currentRound.CasterSeeds.Values.Any(x => x == 0))
                {
                    foreach (var caster in casterList)
                    {
                        try
                        {
                            _currentRound.CasterSeeds.TryGetValue(caster.PeerIP, out var seedPiece);
                            if (seedPiece == 0)
                            {
                                using (var client = Globals.HttpClientFactory.CreateClient())
                                {
                                    var uri = $"http://{caster.PeerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/SendSeedPart";
                                    var response = await client.GetAsync(uri).WaitAsync(new TimeSpan(0, 0, 3));
                                    await Task.Delay(100);

                                    if (response.IsSuccessStatusCode)
                                    {
                                        var answer = await response.Content.ReadAsStringAsync();
                                        if (!string.IsNullOrEmpty(answer))
                                        {
                                            if (answer != "0")
                                            {
                                                var numAnswer = Convert.ToInt32(answer);
                                                _currentRound.CasterSeeds[caster.PeerIP] = numAnswer;
                                            }
                                        }
                                    }
                                    else 
                                    { 
                                        //round most likely finalized. Will have to wait for new one.
                                    }
                                }
                            }

                            await Task.Delay(200);
                        }
                        catch (Exception ex)
                        {
                            
                        }
                    }
                    await Task.Delay(50);
                    continue;
                }
                else
                {
                    var seedString = new StringBuilder();
                    var casterSeedsOrdered = _currentRound.CasterSeeds.Values.OrderBy(x => x);
                    foreach (var castSeed in casterSeedsOrdered)
                    {
                        seedString.Append(castSeed);
                    }
                    int seed = GenerateDeterministicSeed(currentBlockCasters, seedString.ToString());
                    Random random = new Random(seed);

                    var availableValidators = Globals.NetworkValidators.Values
                        .Except(currentBlockCasters)
                        .ToList();

                    if (availableValidators.Count == 0)
                    {
                        ConsoleWriterService.OutputValCaster("No available validators to select from.");
                        break;
                    }

                    int index = random.Next(availableValidators.Count);
                    var nCaster =  availableValidators[index];

                    if(nCaster == null)
                    {
                        ConsoleWriterService.OutputValCaster("Peers available, but nCaster was null.");
                        break;
                    }

                    // Version gate: reject candidates on outdated major versions.
                    // This was missing and allowed outdated nodes to become casters,
                    // inflating the quorum while being unable to participate properly.
                    if (!string.IsNullOrEmpty(nCaster.IPAddress))
                    {
                        var ip = nCaster.IPAddress.Replace("::ffff:", "");
                        if (!await CasterDiscoveryService.CheckCandidateVersion(ip, nCaster.Address))
                        {
                            ConsoleWriterService.OutputValCaster($"[InitiateReplacement] Candidate {nCaster.Address} failed version check. Skipping.");
                            break;
                        }
                    }

                    bool casterConsensusReached = false;
                    _currentRound.MyChosenCaster = nCaster;

                    while (_currentRound.EndTime > TimeUtil.GetTime())
                    {
                        if(!_currentRound.NetworkValidators.Values.Any(x => x == null) && _currentRound.NetworkValidators.Count() > 1)
                        {
                            var mostFrequentValidator = _currentRound.NetworkValidators
                                .Where(kvp => kvp.Value != null) 
                                .GroupBy(kvp => kvp.Value)       // Group by NetworkValidator
                                .OrderByDescending(g => g.Count()) // Order by count in descending order
                                .FirstOrDefault()?.Key;

                            if (mostFrequentValidator != null)
                            {
                                nCaster = mostFrequentValidator;
                                casterConsensusReached = true;
                                break;
                            }
                        }

                        var postData = JsonConvert.SerializeObject(nCaster);
                        var httpContent = new StringContent(postData, Encoding.UTF8, "application/json");

                        foreach (var caster in casterList)
                        {
                            try
                            {
                                _currentRound.NetworkValidators.TryGetValue(caster.PeerIP, out var nValCheck);

                                if (nValCheck == null)
                                {
                                    using (var client = Globals.HttpClientFactory.CreateClient())
                                    {
                                        var uri = $"http://{caster.PeerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/GetCasterVote";
                                        var response = await client.GetAsync(uri).WaitAsync(new TimeSpan(0, 0, 3));
                                        await Task.Delay(100);

                                        if (response.IsSuccessStatusCode)
                                        {
                                            var answer = await response.Content.ReadAsStringAsync();
                                            if (!string.IsNullOrEmpty(answer))
                                            {
                                                var networkVal = JsonConvert.DeserializeObject<NetworkValidator>(answer);
                                                if(networkVal != null && InputValidationHelper.IsPeerIPAddress(networkVal.IPAddress))
                                                {
                                                    _currentRound.NetworkValidators[caster.PeerIP] =  networkVal;
                                                }
                                            }
                                        }
                                    }
                                }

                                await Task.Delay(200);
                            }
                            catch (Exception ex)
                            {
                                break;
                            }
                        }
                        await Task.Delay(1000);
                    }


                    if(casterConsensusReached)
                    {
                        var peerDB = Peers.GetAll();

                        var singleVal = peerDB.FindOne(x => x.PeerIP == nCaster.IPAddress);
                        if (singleVal != null)
                        {
                            singleVal.IsValidator = true;

                            if (singleVal.ValidatorAddress == null)
                                singleVal.ValidatorAddress = nCaster.Address;

                            if (singleVal.ValidatorPublicKey == null)
                                singleVal.ValidatorPublicKey = nCaster.PublicKey;

                            peerDB.UpdateSafe(singleVal);

                            await AddCaster(singleVal);
                        }
                        else
                        {
                            Peers nPeer = new Peers
                            {
                                IsIncoming = false,
                                IsOutgoing = true,
                                PeerIP = nCaster.IPAddress,
                                FailCount = 0,
                                IsValidator = true,
                                ValidatorAddress = nCaster.Address,
                                ValidatorPublicKey = nCaster.PublicKey,
                                WalletVersion = Globals.CLIVersion,
                            };

                            peerDB.InsertSafe(nPeer);

                            await AddCaster(nPeer);

                            result = true;
                        }
                        break;
                    }
                }
            }

            return result;
        }

        #endregion

        #region Add Casters
        public static Task AddCaster(Peers caster)
        {
            // 6/5-OVERFLOW FIX: all caster additions must go through the atomic add in
            // CasterDiscoveryService, which enforces the MaxCasters cap and dedups by
            // validator address + normalized IP under _promotionLock. The old raw
            // BlockCasters.Add here had no cap and matched on raw PeerIP only.
            CasterDiscoveryService.AddBlockCasterIfRoomAndUnique(caster);
            return Task.CompletedTask;
        }

        #endregion

        #region Generated Deterministic Seed
        public static int GenerateDeterministicSeed(List<NetworkValidator> currentNodes, string seed)
        {
            // Concatenate the public keys and the block height for deterministic input
            var sb = new StringBuilder();
            foreach (var node in currentNodes)
            {
                sb.Append(node.PublicKey);
            }
            sb.Append(seed);

            // Generate a hash of the concatenated string
            using (SHA256 sha256 = SHA256.Create())
            {
                byte[] hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));

                // Convert the first 4 bytes of the hash into an integer seed
                return BitConverter.ToInt32(hashBytes, 0);
            }
        }

        #endregion

        /// <summary>
        /// FIX D1 / Phase E: fresh-startup detection. On a stale tip (>FRESH_STARTUP_THRESHOLD_SECONDS)
        /// the destructive NetworkValidators clear + seed reseed now runs ONLY on a seed that holds an
        /// active cooperative-bootstrap agreement. Non-seed nodes never clear (their view refreshes via
        /// P2P); a seed still polling leaves the check pending so it re-runs once agreement is reached.
        /// Also fixes the silent-skip gotcha: a seed Peers entry missing ValidatorPublicKey is now
        /// hydrated from that seed's BootstrapStatus instead of being dropped from proof generation.
        /// </summary>
        private static async Task RunFreshStartupReseedIfNeeded()
        {
            if (_freshStartupChecked) return;

            var lastBlockAge = TimeUtil.GetTime() - Globals.LastBlock.Timestamp;
            if (lastBlockAge <= FRESH_STARTUP_THRESHOLD_SECONDS)
            {
                _freshStartupChecked = true;
                CasterLogUtility.Log(
                    $"FRESH-STARTUP: Last block is {lastBlockAge}s old (<={FRESH_STARTUP_THRESHOLD_SECONDS}s). " +
                    $"Keeping {Globals.NetworkValidators.Count} NetworkValidators.",
                    "BOOT");
                return;
            }

            if (!Globals.IsLocalBootstrapCaster)
            {
                // Phase E: non-seed nodes never run the destructive clear on a stale tip.
                _freshStartupChecked = true;
                CasterLogUtility.Log(
                    $"FRESH-STARTUP: stale tip ({lastBlockAge}s) but this node is not a bootstrap seed — keeping {Globals.NetworkValidators.Count} NetworkValidators.",
                    "BOOT");
                return;
            }

            if (!BootstrapCoordinationService.AgreementActive)
                return; // seed without agreement: leave pending; re-checked each loop iteration

            _freshStartupChecked = true;
            var staleCount = Globals.NetworkValidators.Count;
            Globals.NetworkValidators.Clear();
            CasterLogUtility.Log(
                $"FRESH-STARTUP: Last block is {lastBlockAge}s old (>{FRESH_STARTUP_THRESHOLD_SECONDS}s) and bootstrap agreement is ACTIVE. " +
                $"Cleared {staleCount} stale NetworkValidators. Validators will repopulate via P2P.",
                "BOOT");
            ConsoleWriterService.OutputValCaster(
                $"[FRESH-STARTUP] Cleared {staleCount} stale validators. Last block age: {lastBlockAge}s.");

            // FIX D1b: Re-seed bootstrap casters (including self) into NetworkValidators
            // so they can generate proofs for themselves and be selected as winners.
            //
            // CRITICAL: Must populate PublicKey from Peers.ValidatorPublicKey. The legacy proof
            // generation path (GenerateProofsFromNetworkValidatorsLegacy) requires PublicKey to be
            // non-null — without it the foreach skips the entry, allProofs comes back empty, and
            // the consensus loop falls through silently with no winner candidate ever produced.
            // FirstSeenAtHeight is set to 0 so genesis-trusted bootstrap casters bypass any
            // height-based maturity gate that compares against `LastBlock.Height`.
            foreach (var caster in Globals.BlockCasters.ToList())
            {
                if (!string.IsNullOrEmpty(caster.ValidatorAddress) && !string.IsNullOrEmpty(caster.PeerIP))
                {
                    var pubKey = caster.ValidatorPublicKey;
                    if (string.IsNullOrEmpty(pubKey))
                    {
                        // Phase E fix: hydrate the missing public key from the seed's BootstrapStatus
                        // instead of silently skipping (a skipped seed = empty legacy proofs = no-winner stall).
                        pubKey = await FetchPeerValidatorPublicKeyAsync(caster.PeerIP);
                        // VX-15: the BootstrapStatus answer is unsigned; keep the key only if it owns the address.
                        pubKey = NetworkValidator.BoundPublicKey(caster.ValidatorAddress, pubKey);
                        if (string.IsNullOrEmpty(pubKey))
                        {
                            CasterLogUtility.Log(
                                $"FRESH-STARTUP: skip re-seed for {caster.ValidatorAddress} @ {caster.PeerIP} — no ValidatorPublicKey locally or via BootstrapStatus",
                                "BOOT");
                            continue;
                        }
                        caster.ValidatorPublicKey = pubKey;
                    }

                    var nv = new NetworkValidator
                    {
                        Address = caster.ValidatorAddress,
                        PublicKey = pubKey,
                        IPAddress = caster.PeerIP,
                        IsFullyTrusted = true,
                        LastSeen = TimeUtil.GetTime(),
                        FirstSeenAtHeight = 0,
                        CheckFailCount = 0,
                    };
                    Globals.NetworkValidators.TryAdd(caster.ValidatorAddress, nv);
                }
            }
            // FIX E: Set gossip cooldown to prevent P2P gossip from re-adding stale validators
            Globals.GossipCooldownUntil = TimeUtil.GetTime() + 60;
            CasterLogUtility.Log(
                $"FRESH-STARTUP: Re-seeded {Globals.NetworkValidators.Count} bootstrap casters into NetworkValidators. Gossip cooldown until {Globals.GossipCooldownUntil}.",
                "BOOT");
        }

        private static async Task<string?> FetchPeerValidatorPublicKeyAsync(string peerIP)
        {
            try
            {
                using var client = Globals.HttpClientFactory.CreateClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var uri = $"http://{peerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/BootstrapStatus";
                var resp = await client.GetAsync(uri, cts.Token);
                if (!resp.IsSuccessStatusCode)
                    return null;
                var body = await resp.Content.ReadAsStringAsync();
                var status = JsonConvert.DeserializeAnonymousType(body, new { ValidatorPublicKey = "" });
                return string.IsNullOrEmpty(status?.ValidatorPublicKey) ? null : status.ValidatorPublicKey;
            }
            catch
            {
                return null;
            }
        }

        private static async Task StartCastingRounds()
        {
            //start consensus run here.  
            var delay = Task.Delay(new TimeSpan(0, 0, 5));
            var PreviousHeight = -1L;
            // ROUND-SYNC-FIX: Compute initial BlockDelay from last block timestamp instead of Task.CompletedTask.
            // Using CompletedTask caused the new caster's first round to fire ~1.5s after join while bootstrap
            // casters were still mid-round with full block-time delays, creating a permanent phase offset.
            var BlockDelay = ComputeInitialBlockDelay();
            ConsoleWriterService.OutputValCaster("Booting up consensus loop");
            CasterLogUtility.Clear();
            CasterLogUtility.Log($"=== Consensus loop starting. Validator={Globals.ValidatorAddress} ===", "BOOT");

            // FIX D1 / Phase E: fresh-startup detection is now agreement-gated — see
            // RunFreshStartupReseedIfNeeded. Also re-checked at loop top so a seed that
            // reaches bootstrap agreement AFTER boot still runs the reseed.
            await RunFreshStartupReseedIfNeeded();

            while (true && !string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                // Wave 2 (/depart): a departing node must not enter another round.
                if (Globals.IsDeparting)
                {
                    await Task.Delay(2000);
                    continue;
                }

                // A3: casting sync gate — never run rounds while stopped, unsynced, or resyncing.
                // Strict OR (not the StopAllTimers && !IsChainSynced idiom) because casting must
                // pause during a mid-life resync even if IsChainSynced was true earlier. In-loop
                // placement means fork recovery setting IsResyncing pauses casting automatically.
                // From the proof-rules height, a caster without its PLONK verifier would refuse every block with a private
                // transaction, so it does not cast until the verifier is loaded.
                if (Globals.StopAllTimers || !Globals.IsChainSynced || Globals.IsResyncing || !Globals.ProofVerifierReady)
                {
                    await Task.Delay(2000);
                    continue;
                }

                // Phase E: a seed that reaches bootstrap agreement after boot still needs the
                // fresh-startup reseed — no-op once the check has completed.
                await RunFreshStartupReseedIfNeeded();

                if (!Globals.BlockCasters.Any())
                {
                    await ValidatorNode.GetBlockcasters();
                    await delay;
                    continue;
                }

                var casterList = Globals.BlockCasters.ToList();
                var wasCaster = Globals.IsBlockCaster;
                var selfInList = casterList.Exists(x => x.ValidatorAddress == Globals.ValidatorAddress);
                // SEAT-HEAL: in the record era the record decides (MonitorCasters' SelfRecovery uses the same rule, so the
                // two loops can't flip the flag back and forth); keep our own entry in the live list.
                var seatRecord = CasterMembershipStore.GetSeatRecord();
                var selfSeat = seatRecord?.Casters.FirstOrDefault(c => c.Address == Globals.ValidatorAddress);
                if (seatRecord != null)
                {
                    if (selfSeat != null && !selfInList)
                        CasterDiscoveryService.AddBlockCasterIfRoomAndUnique(new Peers
                        {
                            IsValidator = true,
                            PeerIP = selfSeat.PeerIP,
                            ValidatorAddress = selfSeat.Address,
                            ValidatorPublicKey = selfSeat.PublicKey,
                            WalletVersion = Globals.CLIVersion,
                        });
                    selfInList = selfSeat != null;
                    casterList = Globals.BlockCasters.ToList();
                }
                Globals.IsBlockCaster = selfInList;

                // A3: on becoming a caster, verify height + tip-hash agreement with the majority
                // of caster peers before entering rounds. Observe first, cast second.
                if (!wasCaster && selfInList)
                {
                    var syncReady = await EnsureCasterSyncReadyAsync();
                    if (!syncReady)
                    {
                        CasterLogUtility.Log(
                            "A3-SYNC-GATE: became caster but not yet height/hash-synced with peers. Retrying.",
                            "CasterFlow");
                        await Task.Delay(2000);
                        continue;
                    }
                }

                if (wasCaster && !selfInList)
                {
                    // Loud diagnostic: something evicted us from our own BlockCasters between
                    // loop iterations. Historically this was PingCasters failing the self-loopback
                    // HTTP on nodes behind NAT, which has since been fixed to skip self, but keeping
                    // this log makes future regressions immediately obvious.
                    CasterLogUtility.Log(
                        $"IsBlockCaster flipped FALSE — self ({Globals.ValidatorAddress}) missing from BlockCasters. " +
                        $"Count={casterList.Count} Addresses=[{string.Join(",", casterList.Select(c => c.ValidatorAddress))}]",
                        "SELF-DEMOTE");
                    ConsoleWriterService.OutputValCaster(
                        $"[SELF-DEMOTE] This node was unexpectedly removed from its own BlockCasters list. " +
                        $"Count={casterList.Count}. Will re-evaluate next cycle.");
                }

                if (!Globals.IsBlockCaster)
                {
                    // Throttled diagnostic: this is the path validators take while they're waiting
                    // to be promoted by a caster. Logging each 30s tick makes it obvious whether:
                    //   (a) the node is being skipped entirely (wrong ValidatorAddress / not fully trusted)
                    //   (b) the caster pool is full (no slots for promotion)
                    //   (c) the promotion request came in but was rejected (see HandlePromotion logs)
                    var addrs = string.Join(",", casterList.Select(c => c.ValidatorAddress ?? "?"));
                    CasterLogUtility.Log(
                        $"ConsensusLoop WAITING (not a caster). Self={Globals.ValidatorAddress} " +
                        $"self-in-BlockCasters=false | BlockCasters.Count={casterList.Count} addrs=[{addrs}] | " +
                        $"NetworkValidators.Count={Globals.NetworkValidators.Count} | Retrying in 10s…",
                        "CasterFlow");
                    await Task.Delay(new TimeSpan(0, 0, 10));
                    continue;
                }

                ConsoleWriterService.OutputValCaster("Top of consensus loop");
                CasterLogUtility.Log(
                    $"ConsensusLoop RUNNING as caster. Self={Globals.ValidatorAddress} " +
                    $"BlockCasters.Count={casterList.Count} height={Globals.LastBlock.Height}",
                    "CasterFlow");

                // ROUND-SYNC-FIX: Detect when caster pool changes (new caster joined or one was evicted).
                // When this happens, re-sync height with peers and reset timing references so all casters
                // start the next round from a common baseline.
                if (_previousCasterCount != -1 && _previousCasterCount != casterList.Count)
                {
                    CasterLogUtility.Log(
                        $"CASTER-POOL-CHANGE: count {_previousCasterCount}→{casterList.Count}. Re-syncing height and resetting timing.",
                        "ROUND-SYNC");
                    await SyncHeightWithPeersAsync();
                    ResetRoundTiming(Globals.LastBlock.Height, force: true);
                }
                _previousCasterCount = casterList.Count;


                Block? block = null;

                try
                {
                    var Height = Globals.LastBlock.Height + 1;

                    if (Height != Globals.LastBlock.Height + 1)
                        continue;

                    if (PreviousHeight == -1L) // First time running
                    {
                        await WaitForNextConsensusRound();
                    }

                    if (CasterRoundAudit == null || CasterRoundAudit.BlockHeight < Height)
                    {
                        CasterRoundAudit = new CasterRoundAudit(Height);
                        ConsoleWriterService.Clear();
                    }
                    else if (CasterRoundAudit.BlockHeight == Height)
                    {
                        CasterRoundAudit.AddStep($"Retry at height {Height}…", false);
                        // A retry starts without the previous attempt's block: peers must not see it as this round's.
                        ClearStaleRoundDraft(Height);
                    }

                    var roundSw = Stopwatch.StartNew(); // Track total round time
                    CasterLogUtility.Log($"--- ROUND START height={Height} lastBlock={Globals.LastBlock.Height} lastHash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]} refH={ReferenceHeight} refT={ReferenceTime} casters={casterList.Count} ---", "ROUND");


                    if (Volatile.Read(ref _casterConsensusHalted) != 0)
                    {
                        await SyncBlockHashWithPeersAsync();
                        await SyncHeightWithPeersAsync();
                        try { await BlockDownloadService.GetAllBlocks(); } catch { }
                        Interlocked.Exchange(ref _casterConsensusHalted, 0);
                        await Task.Delay(Math.Max(2000, Globals.BlockTime / 4));
                    }

                    // RECORD-HOLD: a caster casts only with the current membership record, and only while that record
                    // lists it. Mainnet Oct 1: a promoted caster that never received the record cast under the legacy
                    // live-list rules — a non-member's votes and attestations counted toward its quorum — and committed
                    // the block that forked the chain.
                    var recordHold = await RecordHoldAsync(Height);
                    CasterSeatService.HeldByRecord = recordHold != null;
                    if (recordHold != null)
                    {
                        if (Environment.TickCount64 - _lastRecordHoldLogTicks >= 15_000)
                        {
                            CasterLogUtility.Log($"RECORD-HOLD: sitting out round {Height} — {recordHold}.", "ROUND");
                            _lastRecordHoldLogTicks = Environment.TickCount64;
                        }
                        await Task.Delay(Math.Max(2000, Globals.BlockTime / 4));
                        continue;
                    }

                    // RESUME: a restart is not an automatic return to the seat. The member proves the record still lists
                    // it, the chain shows it was gone less than the grace period, and enough members approve that no
                    // removal can also succeed (CasterSeatService). Sep 30: restarted members were re-added by
                    // reachability and evicted for not casting, in a loop. A seed bootstrap casts without resuming.
                    if (Globals.IsBootstrapMode)
                        CasterSeatService.ConfirmCasting("cast during a seed bootstrap");
                    if (VreeElection.FreshlyElected(CasterMembershipStore.GetCurrent(), Globals.LastBlock.Height, Globals.ValidatorAddress, CasterMembershipStore.GetBySeq))
                        CasterSeatService.ConfirmCasting("elected by the validators");
                    var resumeHold = await CasterSeatService.TryResumeAsync();
                    if (resumeHold != null)
                    {
                        if (Environment.TickCount64 - _lastRecordHoldLogTicks >= 15_000)
                        {
                            CasterLogUtility.Log($"RESUME-HOLD: sitting out round {Height} — {resumeHold}.", "ROUND");
                            _lastRecordHoldLogTicks = Environment.TickCount64;
                        }
                        await Task.Delay(Math.Max(2000, Globals.BlockTime / 4));
                        continue;
                    }

                    // FIX 1 (CRITICAL): Block hash sync before VRF computation.
                    // If our LastBlock.Hash differs from peer casters, VRF seeds diverge and
                    // casters pick different winners → fork. Sync BEFORE generating proofs.
                    await SyncBlockHashWithPeersAsync();

                    // MINORITY-HOLD: a caster whose tip a committee quorum does not hold never casts on it — no proofs,
                    // votes or attestations — until fork resolution has moved it to the majority block. Repeated holds
                    // at one height escalate to full fork recovery, as stuck rounds do.
                    if (IsHoldingOnMinorityFork())
                    {
                        var heldAt = Globals.LastBlock.Height;
                        if (_forkStuckHeight != heldAt) { _forkStuckHeight = heldAt; _forkStuckRounds = 0; }
                        _forkStuckRounds++;
                        CasterLogUtility.Log($"MINORITY-HOLD: sitting out round {Height} (hold {_forkStuckRounds}) — a committee quorum holds a different block at {heldAt}.", "ROUND");
                        if (_forkStuckRounds >= FORK_RECOVERY_THRESHOLD)
                            await ForkRecoveryAsync(heldAt);
                        await Task.Delay(Math.Max(2000, Globals.BlockTime / 4));
                        continue;
                    }

                    if (PreviousHeight != Height)
                    {
                        PreviousHeight = Height;
                        await Task.WhenAll(BlockDelay, Task.Delay(1000));
                        
                        // Adaptive timing: correct for drift so blocks stay near target interval
                        if (ReferenceHeight == -1)
                        {
                            ReferenceHeight = Globals.LastBlock.Height;
                            ReferenceTime = TimeUtil.GetMillisecondTime();
                        }
                        
                        var CurrentTime = TimeUtil.GetMillisecondTime();
                        var DelayTimeCorrection = Globals.BlockTime * (Height - ReferenceHeight) - (CurrentTime - ReferenceTime);
                        var DelayTime = Math.Min(Math.Max(Globals.BlockTime + DelayTimeCorrection, Globals.BlockTimeMin), Globals.BlockTimeMax);
                        BlockDelay = Task.Delay((int)DelayTime);

                        CasterRoundAudit.AddStep("Next Consensus Delay: " + DelayTime + " (" + DelayTimeCorrection + ")", true);
                    }

                    _ = CleanupApprovedCasterBlocks();

                    // A block that lacks only this caster's signature, or one signed here before every caster stopped, is
                    // finished, or a claim that can never win is given up, before a new block is picked for the height
                    // (HeldClaimResolver).
                    if (await HeldClaimResolver.FinishInHandAsync(Height) || (LooksAtHeldClaims(Height) && await HeldClaimResolver.ResolveAsync(Height)))
                        continue;

                    await ValidatorSnapshotService.RefreshSnapshotIfNeededAsync(Height);

                    // DETERMINISTIC-CONSENSUS: Periodic validator list sync between casters
                    await SyncValidatorListsWithPeersAsync(Height);

                    ValidatorApprovalBag.Clear();
                    ValidatorApprovalBag = new ConcurrentBag<(string, long, string)>();
                    //Generate Proofs for ALL vals
                    CasterRoundAudit.AddStep($"Generating Proofs for height: {Height}.", true);
                    //ConsoleWriterService.OutputVal($"\r\nGenerating Proofs for height: {Height}.");
                    CasterLogUtility.Log($"[PHASE] PROOF-GEN entering at +{roundSw.ElapsedMilliseconds}ms", "PHASE");
                    var proofGenSw = Stopwatch.StartNew();
                    var casterProofs = await ProofUtility.GenerateCasterProofs();
                    var proofs = await ProofUtility.GenerateProofs();
                    proofGenSw.Stop();
                    CasterLogUtility.Log($"ProofGen: {proofGenSw.ElapsedMilliseconds}ms, casterProofs={casterProofs.Count}, allProofs={proofs.Count}", "PROOFS");
                    CasterRoundAudit.AddStep($"{proofs.Count()} Proofs Generated", true);

                    // DETERMINISTIC-CONSENSUS: Local pre-filtering (WINNER-SKIP, BOOTSTRAP-FILTER) REMOVED.
                    // These used divergent local state (_winnerFetchFailures, IsBootstrapMode, NetworkValidators)
                    // causing different casters to pick different VRF winners → permanent vote deadlocks.
                    // All casters now use the SAME unfiltered proof set for deterministic winner selection.
                    var filteredProofs = proofs;
                    // Note: skippedAddresses kept as empty set for compatibility with proofSnapshot below
                    var skippedAddresses = new HashSet<string>();

                    // FIX B: Use ALL validator proofs for winner selection (not just caster proofs).
                    // This caster's own candidate leaves out a winner it already agreed on at this height and got no block from.
                    var candidateProofs = WithoutUndeliveredWinners(filteredProofs, Height);
                    var winningCasterProof = await ProofUtility.SortProofs(candidateProofs);
                    var winningProof = winningCasterProof;
                    CasterRoundAudit.AddStep($"Sorting Proofs (deterministic, no local filtering)", true);
                    //ConsoleWriterService.OutputVal($"\r\nSorting Proofs");

                    if (!Globals.CasterRoundDict.ContainsKey(Height))
                    {
                        var casterRound = new CasterRound
                        {
                            BlockHeight = Height,
                        };

                        Globals.CasterRoundDict[Height] = casterRound;
                    }

                    // Always store our winning caster proof in CasterRoundDict so other casters can fetch it via HTTP
                    // (SendWinningProof endpoint reads from CasterRoundDict)
                    if (winningCasterProof != null)
                    {
                        var earlyRound = Globals.CasterRoundDict[Height];
                        if (earlyRound != null)
                        {
                            var compareEarlyRound = earlyRound;
                            earlyRound.Proof = winningCasterProof;
                            while (!Globals.CasterRoundDict.TryUpdate(Height, earlyRound, compareEarlyRound)) ;
                        }
                    }

                    // FIX: Make the empty-proof-set fall-through explicit. Previously when allProofs was 0
                    // (e.g. NetworkValidators re-seed missing PublicKey), the loop body silently fell through,
                    // looped back to the next round, and the chain stalled with no diagnostic beyond the
                    // ProofGen line. Log loud + skip-with-delay so operators see it within seconds.
                    if (filteredProofs.Count == 0)
                    {
                        CasterLogUtility.Log(
                            $"ROUND ABORT: empty proof set (allProofs=0, casterProofs={casterProofs.Count}, " +
                            $"NetworkValidators={Globals.NetworkValidators.Count}, BlockCasters={Globals.BlockCasters.Count}). " +
                            $"Likely a re-seed/PublicKey/state-balance issue — check PROOFS-DIAG and BOOT logs.",
                            "ROUND");
                        if (CasterRoundAudit != null)
                            CasterRoundAudit.AddStep($"No validator proofs generated this round (allProofs=0). Retrying.", false);
                        CasterLogUtility.Flush();
                        ProofUtility.ClearProofGenerationCache();
                        await Task.Delay(RETRY_DELAY_MS);
                        continue;
                    }

                    if (winningCasterProof != null && filteredProofs.Count > 0)
                    {
                        CasterLogUtility.Log($"Winner candidate: {winningCasterProof.Address} VRF={winningCasterProof.VRFNumber}", "VERIFY");
                        CasterRoundAudit.AddStep($"Attempting Proof on Address: {winningCasterProof.Address} (allProofs: {filteredProofs.Count})", true);
                        var verificationResult = false;
                        List<string> ExcludeValList = new List<string>();
                        var verifySw = Stopwatch.StartNew();
                        int verifyAttempts = 0;
                        ProofUtility.StartOfSearch();
                        while (!verificationResult && verifySw.ElapsedMilliseconds < WINNER_VERIFY_TIMEOUT_MS)
                        {
                            if (winningCasterProof != null)
                            {
                                var nextblock = Globals.LastBlock.Height + 1;
                                Stopwatch sw = Stopwatch.StartNew();
                                var verificationResultTuple = await ProofUtility.VerifyWinnerAvailability(winningCasterProof, nextblock,
                                    (int)Math.Max(1, WINNER_VERIFY_TIMEOUT_MS - verifySw.ElapsedMilliseconds)); // never past the verify window
                                sw.Stop();
                                await Task.Delay(100);
                                verificationResult = verificationResultTuple.Item1;

                                Globals.NetworkValidators.TryGetValue(winningCasterProof.Address, out var validator);

                                if (!verificationResult)
                                {
                                    if (CountsAgainstCandidate(validator, winningCasterProof.Address, nextblock))
                                    {
                                        // FIX F: Bump by 3 instead of 1 so the CheckFailCount <= 3 filter
                                        // in proof generation kicks in after just ONE VersionGate timeout.
                                        validator.CheckFailCount += 3;
                                        validator.Latency = sw.ElapsedMilliseconds;
                                        if (validator.CheckFailCount <= 3)
                                        {
                                            NetworkValidator.UpdateLastSeen(winningCasterProof.Address); // HAL-26 Fix: Track validator activity
                                            Globals.NetworkValidators[winningCasterProof.Address] = validator;
                                        }
                                        else
                                        {
                                            //Globals.NetworkValidators.TryRemove(winningProof.Address, out _);
                                        }
                                    }
                                    ExcludeValList.Add(winningCasterProof.Address);
                                    // FIX B: Re-select from all validator proofs, not just caster proofs
                                    winningCasterProof = await NextCandidateAsync(candidateProofs, ExcludeValList);

                                    if (winningCasterProof == null)
                                    {
                                        ExcludeValList.Clear();
                                        ExcludeValList = new List<string>();
                                        break;
                                    }
                                }
                                else
                                {
                                    if (validator != null)
                                    {
                                        validator.CheckFailCount = 0;
                                        validator.Latency = sw.ElapsedMilliseconds;
                                        NetworkValidator.UpdateLastSeen(winningCasterProof.Address); // HAL-26 Fix: Track validator activity
                                        Globals.NetworkValidators[winningCasterProof.Address] = validator;
                                    }

                                    ExcludeValList.Clear();
                                    ExcludeValList = new List<string>();
                                }
                                await Task.Delay(100);
                            }
                            else
                            {
                                ExcludeValList.Clear();
                                ExcludeValList = new List<string>();
                                await Task.Delay(100);
                                break;
                            }
                        }

                        verifySw.Stop();
                        CasterLogUtility.Log($"Verify done: {verifySw.ElapsedMilliseconds}ms, attempts={verifyAttempts}, winner={winningCasterProof?.Address ?? "NULL"}", "VERIFY");

                        if (winningCasterProof == null)
                        {
                            if (CasterRoundAudit != null)
                                CasterRoundAudit.AddStep("Could not verify winning caster; retrying…", false);
                            CasterLogUtility.Log($"ROUND FAILED: no verified winner after {roundSw.ElapsedMilliseconds}ms", "ROUND");
                            CasterLogUtility.Flush();
                            // STALL-HEAL: Track this round failure and trigger mass sweep if stalling
                            ProofUtility.TrackRoundFailure(Height);
                            if (ProofUtility.IsStalling)
                            {
                                CasterLogUtility.Log($"STALL-HEAL: {ProofUtility.StallRoundFailCount} consecutive failures at height {Height} — triggering mass liveness sweep", "STALL-HEAL");
                                await ProofUtility.MassLivenessSweepAsync();
                            }
                            await Task.Delay(RETRY_DELAY_MS);
                            continue;
                        }

                        CasterRoundAudit.AddStep($"Potential Winner Found! Address: {winningCasterProof.Address}", true);
                        //ConsoleWriterService.OutputVal($"\r\nPotential Winner Found! Address: {winningProof.Address}");
                        //Globals.Proofs.Add(winningProof);

                        var round = Globals.CasterRoundDict[Height];
                        if (round != null)
                        {
                            var compareRound = round;
                            round.Proof = winningCasterProof;
                            while (!Globals.CasterRoundDict.TryUpdate(Height, round, compareRound)) ;
                        }

                        //_ = GetWinningProof(winningProof);
                        Globals.CasterProofDict.Clear();
                        Globals.Proofs.Clear();
                        Globals.CasterProofDict = new ConcurrentDictionary<string, Proof>();
                        Globals.Proofs = new ConcurrentBag<Proof>();

                        // Inject our own proof directly (avoids self-HTTP which can fail behind NAT)
                        var selfIP = Globals.BlockCasters.FirstOrDefault(c => c.ValidatorAddress == Globals.ValidatorAddress)?.PeerIP;
                        if (selfIP != null && winningCasterProof != null)
                            Globals.CasterProofDict.TryAdd(selfIP, winningCasterProof);

                        // FIX 4: Clamp requiredProofs to actual unique caster ADDRESSES (not casterList.Count
                        // which can include phantom entries from replacement logic).
                        // Wave 3: in the record era the committee size governs the quorum instead.
                        var (_, proofCommitteeCount) = GetQuorumCasters(Height);
                        var effectiveCasterCount = Math.Max(proofCommitteeCount, 1);
                        var requiredProofs = ConsensusQuorum.Required(effectiveCasterCount); // ONE-QUORUM: same M as every other gate
                        CasterLogUtility.Log($"[PHASE] PROOF-EXCHANGE entering at +{roundSw.ElapsedMilliseconds}ms, need {requiredProofs}/{casterList.Count} proofs, have {Globals.CasterProofDict.Count()} (self-injected)", "PHASE");
                        var swProofCollectionTime = Stopwatch.StartNew();
                        while (swProofCollectionTime.ElapsedMilliseconds <= PROOF_COLLECTION_TIME)
                        {
                            // FIX 3: Only pull proofs via HTTP (GetWinningProof).
                            // SendWinningProof uses BlockCasterNodes (SignalR) which is always empty — removed.
                            await GetWinningProof(winningCasterProof);
                            
                            // Early exit if we have enough proofs
                            if (Globals.CasterProofDict.Count() >= requiredProofs)
                                break;
                            
                            await Task.Delay(500);
                        }
                        swProofCollectionTime.Stop();

                        CasterLogUtility.Log($"ProofExchange done: {swProofCollectionTime.ElapsedMilliseconds}ms, collected={Globals.CasterProofDict.Count()}/{requiredProofs}", "EXCHANGE");

                        if (Globals.CasterProofDict.Count() < requiredProofs)
                        {
                            if (CasterRoundAudit != null)
                                CasterRoundAudit.AddStep($"Caster P2P proofs {Globals.CasterProofDict.Count()}/{requiredProofs}; retrying…", false);
                            CasterLogUtility.Log($"ROUND FAILED: insufficient proofs after {roundSw.ElapsedMilliseconds}ms", "ROUND");
                            CasterLogUtility.Flush();
                            // STALL-HEAL: Track this round failure and trigger mass sweep if stalling
                            ProofUtility.TrackRoundFailure(Height);
                            if (ProofUtility.IsStalling)
                            {
                                CasterLogUtility.Log($"STALL-HEAL: {ProofUtility.StallRoundFailCount} consecutive failures at height {Height} — triggering mass liveness sweep", "STALL-HEAL");
                                await ProofUtility.MassLivenessSweepAsync();
                            }
                            ProofUtility.ClearProofGenerationCache();
                            await Task.Delay(RETRY_DELAY_MS);
                            continue;
                        }

                        foreach (var proofItem in Globals.CasterProofDict)
                        {
                            Globals.Proofs.Add(proofItem.Value);
                        }

                        // FIX B: Apply winner exclusions to proofSnapshot — prevents peer proofs
                        // from overriding local exclusions during winner agreement.
                        // VX-05: the snapshot is the casters' votes — exactly one entry per caster
                        // (CasterProofDict, keyed by caster IP). It used to be read from the shared
                        // Globals.Proofs bag, which other peers can also add to, so repeated copies of
                        // one proof inflated that address's count in the count-first selection below.
                        var proofSnapshot = Globals.CasterProofDict.Values
                            .Where(x => x != null && x.BlockHeight == Height && !skippedAddresses.Contains(x.Address))
                            .ToList();

                        // CONSENSUS-V2 (Fix #5): Proof-set commitment exchange.
                        // After proofs converge across casters, broadcast a hash over the sorted
                        // proof-address list and wait briefly for supermajority agreement on the
                        // commitment hash. If reached, restrict the winner-selection input to the
                        // agreed address set so all casters sort and pick from the SAME proofs —
                        // even if their local proof bags differ at the margins (a major source of
                        // proof-set divergence under load).  No agreement (timeout / minority) →
                        // we keep the local snapshot unchanged so the existing fallbacks
                        // (ReachWinnerAgreementAsync + size-tiered tiebreak) still drive convergence.
                        try
                        {
                            var localCommit = BuildLocalProofSetCommitment(Height, proofSnapshot);
                            var agreedAddresses = await ReachProofSetAgreementAsync(Height, localCommit);
                            if (agreedAddresses != null && agreedAddresses.Count > 0)
                            {
                                var agreedSet = new HashSet<string>(agreedAddresses, StringComparer.Ordinal);
                                var beforeCount = proofSnapshot.Count;
                                var filtered = proofSnapshot
                                    .Where(p => p != null && p.Address != null && agreedSet.Contains(p.Address))
                                    .ToList();
                                // Only adopt the filtered set if it preserves enough signal to pick a winner;
                                // an unexpected empty intersection means our local proof bag has diverged badly
                                // from the agreed set — better to fall back to the local snapshot than to crash.
                                if (filtered.Count > 0)
                                {
                                    proofSnapshot = filtered;
                                    CasterLogUtility.Log(
                                        $"[CONSENSUS-V2] ProofSetAgreement applied: filtered {beforeCount}→{proofSnapshot.Count} (agreed set size={agreedSet.Count})",
                                        "AGREEMENT");
                                }
                                else
                                {
                                    CasterLogUtility.Log(
                                        $"[CONSENSUS-V2] ProofSetAgreement: agreed set ({agreedSet.Count}) had no overlap with local proofs ({beforeCount}) — keeping local snapshot",
                                        "AGREEMENT");
                                }
                            }
                        }
                        catch (Exception psEx)
                        {
                            // Never let agreement crash the round — log and proceed with the local snapshot.
                            CasterLogUtility.Log($"[CONSENSUS-V2] ProofSetAgreement EXCEPTION: {psEx.Message} — falling back to local snapshot", "AGREEMENT");
                        }

                        CasterRoundAudit.AddStep($"Total Proofs Collection: {proofSnapshot.Count()}", true);

                        // This caster's vote in the winner agreement is its candidate too: not a winner it already agreed on here
                        // and got no block from. The others' votes still count in the agreement itself.
                        var finalizedWinnerGroup = ThisCastersVote(proofSnapshot, Height);

                        if (finalizedWinnerGroup != null)
                        {
                            var finalizedWinner = finalizedWinnerGroup.FirstOrDefault();
                            if (finalizedWinner != null)
                            {
                                CasterLogUtility.Log($"[PHASE] WINNER-AGREEMENT entering at +{roundSw.ElapsedMilliseconds}ms, candidate={finalizedWinner.Address} VRF={finalizedWinner.VRFNumber} proofCount={proofSnapshot.Count}", "PHASE");
                                CasterRoundAudit.AddStep($"Finalized winner : {finalizedWinner.Address}", true);

                                // CASTER-CONSENSUS-FIX: Mandatory winner agreement phase.
                                // Instead of skipping approval entirely (which caused desync when VRF inputs differed),
                                // exchange winner votes with all peer casters and require supermajority agreement.
                                // This guarantees all casters craft/fetch a block for the SAME validator.
                                var agreedWinner = await ReachWinnerAgreementAsync(Height, finalizedWinner.Address);
                                if (agreedWinner == null)
                                {
                                    CasterRoundAudit?.AddStep($"Winner agreement FAILED — no supermajority. Retrying round.", false);
                                    CasterLogUtility.Log($"ROUND FAILED: winner agreement failed after {roundSw.ElapsedMilliseconds}ms", "ROUND");
                                    CasterLogUtility.Flush();
                                    ProofUtility.ClearProofGenerationCache();
                                    await Task.Delay(RETRY_DELAY_MS);
                                    continue;
                                }

                                var terminalWinner = agreedWinner;
                                var approved = true;

                                // Update CasterRoundDict with the agreed winner
                                {
                                    var casterRound = Globals.CasterRoundDict.GetOrAdd(finalizedWinner.BlockHeight, new CasterRound { BlockHeight = finalizedWinner.BlockHeight });
                                    var compareRound = casterRound;
                                    casterRound.Validator = terminalWinner;
                                    casterRound.BlockHeight = finalizedWinner.BlockHeight;
                                    casterRound.ProgressRound();
                                    Globals.CasterRoundDict.TryUpdate(finalizedWinner.BlockHeight, casterRound, compareRound);
                                }

                                CasterLogUtility.Log($"Winner AGREED: {terminalWinner} (local candidate was {finalizedWinner.Address})", "AGREEMENT");
                                CasterRoundAudit.AddStep($"Winner agreed: {terminalWinner}", true);

                                CasterLogUtility.Log($"[PHASE] BLOCK-FETCH entering at +{roundSw.ElapsedMilliseconds}ms, iAmWinner={terminalWinner == Globals.ValidatorAddress}, winner={terminalWinner}", "PHASE");
                                if (Globals.LastBlock.Height < finalizedWinner.BlockHeight && approved)
                                {
                                    bool blockFound = false;
                                    bool failedToReachConsensus = false;
                                    var swb = Stopwatch.StartNew();
                                    while (!blockFound && swb.ElapsedMilliseconds < BLOCK_REQUEST_WINDOW)
                                    {
                                        if (terminalWinner == Globals.ValidatorAddress)
                                        {
                                            // FIX: Craft the block exactly ONCE when we are the winning validator.
                                            // Previously this looped through random validators, each independently crafting
                                            // a different block (different timestamp/txs = different hash).
                                            // Now we use Globals.NextValidatorBlock (pre-crafted) or request from ONE source only.
                                            
                                            // First check CasterRoundDict — another caster may have already stored the block
                                            if (Globals.CasterRoundDict.TryGetValue(Height, out var existingRound) && existingRound?.Block != null)
                                            {
                                                block = existingRound.Block;
                                                blockFound = true;
                                            }
                                            
                                            // Try Globals.NextValidatorBlock (pre-crafted by this validator)
                                            if (!blockFound)
                                            {
                                                var preBlock = Globals.NextValidatorBlock;
                                                if (preBlock != null && preBlock.Height == Height)
                                                {
                                                    block = preBlock;
                                                    blockFound = true;
                                                }
                                            }
                                            
                                            // If still no block, request from exactly ONE network validator to craft it
                                            if (!blockFound)
                                            {
                                                var validators = Globals.NetworkValidators.Values.ToList();
                                                var excludeVals = new List<string>();
                                                
                                                while (!blockFound && swb.ElapsedMilliseconds < BLOCK_REQUEST_WINDOW)
                                                {
                                                    var rnd = new Random();
                                                    var randomizedValidator = validators
                                                        .Where(x => !excludeVals.Contains(x.IPAddress))
                                                        .OrderBy(x => rnd.Next())
                                                        .ToList()
                                                        .FirstOrDefault();
                                                    
                                                    if (randomizedValidator == null)
                                                    {
                                                        // No validators available — use pre-crafted block as last resort
                                                        block = Globals.NextValidatorBlock;
                                                        if (block != null)
                                                            blockFound = true;
                                                        break;
                                                    }
                                                    
                                                    var verificationResultTuple = await ProofUtility.VerifyValAvailability(randomizedValidator.IPAddress, randomizedValidator.Address, Height);
                                                    verificationResult = verificationResultTuple.Item1;
                                                    if (!verificationResult || verificationResultTuple.Item2 == null)
                                                    {
                                                        excludeVals.Add(randomizedValidator.IPAddress);
                                                        continue;
                                                    }
                                                    
                                                    block = verificationResultTuple.Item2;
                                                    blockFound = true;
                                                    break; // Use THIS block — don't try other validators
                                                }
                                            }
                                            
                                            NoteOwnCraftedBlock(Height);

                                            // Store the single crafted block in CasterRoundDict so all casters share the same version
                                            if (blockFound && block != null)
                                            {
                                                round = Globals.CasterRoundDict.GetOrAdd(block.Height, new CasterRound { BlockHeight = block.Height });
                                                var compareRound = round;
                                                round.Block = block;
                                                round.Validator = Globals.ValidatorAddress;
                                                Globals.CasterRoundDict.TryUpdate(finalizedWinner.BlockHeight, round, compareRound);
                                            }

                                            if(blockFound)
                                            {
                                                // Staged only in CasterRoundDict above — commit/broadcast runs after VerifyBlockHashAgreementAsync.
                                                CasterRoundAudit.AddStep($"Staged winning caster block at height {block.Height}; awaiting caster hash agreement before commit.", true);
                                            }

                                            
                                        }
                                        else
                                        {
                                            // FIX: First try calling the winning VALIDATOR directly via VerifyBlock.
                                            // This is the intended design: casters should always fetch blocks from validators.
                                            // The winning validator pre-crafts blocks in GenerateValidBlock() and serves them
                                            // via the VerifyBlock endpoint when a caster requests the matching height.
                                            
                                            // Find the winning validator's IP from proofs or NetworkValidators
                                            string? winnerIP = null;
                                            var winnerProof = proofs.FirstOrDefault(p => p.Address == terminalWinner);
                                            if (winnerProof != null && !string.IsNullOrEmpty(winnerProof.IPAddress))
                                            {
                                                winnerIP = winnerProof.IPAddress.Replace("::ffff:", "");
                                            }
                                            else if (Globals.NetworkValidators.TryGetValue(terminalWinner, out var nv) && !string.IsNullOrEmpty(nv.IPAddress))
                                            {
                                                winnerIP = nv.IPAddress.Replace("::ffff:", "");
                                            }
                                            
                                            if (!string.IsNullOrEmpty(winnerIP))
                                            {
                                                CasterRoundAudit.AddStep($"Calling winning validator directly at {winnerIP} via VerifyBlock.", true);
                                                CasterLogUtility.Log($"Direct validator fetch: calling {terminalWinner} at {winnerIP}", "BLOCKFETCH");
                                                try
                                                {
                                                    // The block the winner served when this caster checked it this round, else fetched now.
                                                    var verifyResult = ProofUtility.VerifiedDraftOf(terminalWinner, finalizedWinner.BlockHeight) is { } served
                                                        ? (true, served)
                                                        : await ProofUtility.VerifyValAvailability(winnerIP, terminalWinner, finalizedWinner.BlockHeight);
                                                    if (verifyResult.Item1 && verifyResult.Item2 != null)
                                                    {
                                                        block = verifyResult.Item2;
                                                        blockFound = true;
                                                        failedToReachConsensus = false;
                                                        
                                                        round = Globals.CasterRoundDict.GetOrAdd(block.Height, new CasterRound { BlockHeight = block.Height });
                                                        var compareRound = round;
                                                        round.Block = block;
                                                        round.Validator = block.Validator;
                                                        Globals.CasterRoundDict.TryUpdate(finalizedWinner.BlockHeight, round, compareRound);
                                                        
                                                        CasterRoundAudit.AddStep($"Block fetched directly from validator {winnerIP}. Height: {block.Height} (staged; commit after hash agreement).", true);
                                                        CasterLogUtility.Log($"Direct validator fetch SUCCESS: block {block.Height} from {winnerIP}", "BLOCKFETCH");
                                                    }
                                                    else
                                                    {
                                                        CasterLogUtility.Log($"Direct validator fetch FAILED: {terminalWinner} at {winnerIP} returned no block", "BLOCKFETCH");
                                                    }
                                                }
                                                catch (Exception ex)
                                                {
                                                    CasterLogUtility.Log($"Direct validator fetch ERROR: {terminalWinner} at {winnerIP}: {ex.Message}", "BLOCKFETCH");
                                                }
                                            }
                                            else
                                            {
                                                CasterLogUtility.Log($"Direct validator fetch SKIPPED: no IP found for winner {terminalWinner}", "BLOCKFETCH");
                                            }
                                            
                                            // Fallback: try peer casters if direct validator call failed
                                            if (!blockFound)
                                            {
                                                CasterRoundAudit.AddStep($"Direct validator fetch failed. Trying peer casters as fallback.", true);
                                                using var fallbackDeadline = new CancellationTokenSource(CasterBlockFetch.FallbackDeadline);
                                                foreach (var caster in Globals.BlockCasters.ToList())
                                                {
                                                    if (fallbackDeadline.IsCancellationRequested) break;
                                                    try
                                                    {
                                                        using var casterShare = CasterBlockFetch.ShareOf(fallbackDeadline.Token, Globals.BlockCasters.Count);
                                                        block = await CasterBlockFetch.TryFetchBlockAsync(caster, finalizedWinner.BlockHeight, terminalWinner, casterShare.Token);
                                                        if (block != null && block.Validator == terminalWinner)
                                                        {
                                                            failedToReachConsensus = false;
                                                            blockFound = true;

                                                            round = Globals.CasterRoundDict.GetOrAdd(block.Height, new CasterRound { BlockHeight = block.Height });
                                                            var compareRound = round;
                                                            round.Block = block;
                                                            round.Validator = block.Validator;
                                                            Globals.CasterRoundDict.TryUpdate(finalizedWinner.BlockHeight, round, compareRound);

                                                            CasterRoundAudit.AddStep($"Block fetched from caster {caster.PeerIP}. Height: {block.Height} (staged; commit after hash agreement).", true);

                                                            break;
                                                        }
                                                        else if (block != null && IsAdoptableMajorityBlock(block, finalizedWinner.BlockHeight, Globals.LastBlock.Hash, terminalWinner, ConsensusCertificateVerifier.HasValidCertificate))
                                                        {
                                                            // MAJORITY-ADOPT (Sep 2026): the peer casters have ALREADY committed a
                                                            // block at this height from a different producer, and it carries a valid
                                                            // quorum certificate. The agreed winner could not serve (bootstrap incident:
                                                            // winner two blocks behind the tip). Adopting the certified majority block
                                                            // is the same trust basis as the attested message-7 accept — refusing it
                                                            // here is what left this caster three rounds behind the network.
                                                            failedToReachConsensus = false;
                                                            blockFound = true;

                                                            round = Globals.CasterRoundDict.GetOrAdd(block.Height, new CasterRound { BlockHeight = block.Height });
                                                            var compareRound = round;
                                                            round.Block = block;
                                                            round.Validator = block.Validator;
                                                            Globals.CasterRoundDict.TryUpdate(finalizedWinner.BlockHeight, round, compareRound);

                                                            CasterRoundAudit.AddStep($"Adopted certified majority block from caster {caster.PeerIP} (producer {block.Validator}; agreed winner {terminalWinner} could not serve). Height: {block.Height} (staged; commit after hash agreement).", true);
                                                            CasterLogUtility.Log(
                                                                $"MAJORITY-ADOPT: caster {caster.PeerIP} returned certified block {block.Hash?[..Math.Min(16, block.Hash?.Length ?? 0)]} at height {block.Height} " +
                                                                $"produced by {block.Validator} (agreed winner {terminalWinner} could not serve). Adopting.",
                                                                "BLOCKFETCH");
                                                            break;
                                                        }
                                                        else
                                                        {
                                                            if (block != null)
                                                            {
                                                                // FALLBACK-DISCARD log: this is the moment a caster holds a block for the
                                                                // height and throws it away — record exactly why so the next stall is diagnosable.
                                                                var prevMatches = block.PrevHash == Globals.LastBlock.Hash;
                                                                var certOk = ConsensusCertificateVerifier.HasValidCertificate(block);
                                                                CasterLogUtility.Log(
                                                                    $"FALLBACK-DISCARD: caster {caster.PeerIP} returned block h={block.Height} hash={block.Hash?[..Math.Min(16, block.Hash?.Length ?? 0)]} " +
                                                                    $"by {block.Validator} (agreed winner {terminalWinner}, expected height {finalizedWinner.BlockHeight}) — not adoptable: prevHashMatchesTip={prevMatches} validCert={certOk}. Discarding.",
                                                                    "BLOCKFETCH");
                                                                block = null;
                                                            }
                                                            failedToReachConsensus = true;
                                                        }
                                                    }
                                                    catch { failedToReachConsensus = true; }
                                                    await Task.Delay(75);
                                                }
                                            }
                                        }
                                        /////////////////////////////////////
                                        //This is done if non-caster wins the block

                                        await Task.Delay(200);
                                    }

                                    CasterLogUtility.Log($"BlockFetch done: {swb.ElapsedMilliseconds}ms, found={blockFound}, failed={failedToReachConsensus}", "BLOCKFETCH");

                                    // MAJORITY-ADOPT: a block found with a different producer than the agreed winner means
                                    // the winner could NOT serve — that still counts as a fetch failure against the winner
                                    // (so it gets excluded like on every other caster) even though this round proceeds.
                                    var adoptedMajorityBlock = blockFound && block != null && !string.IsNullOrEmpty(terminalWinner) && block.Validator != terminalWinner;

                                    // WINNER-SKIP: Track block-fetch failures per winner address at this height
                                    if ((!blockFound || adoptedMajorityBlock) && !string.IsNullOrEmpty(terminalWinner))
                                    {
                                        _winnerFetchFailures.AddOrUpdate(
                                            terminalWinner,
                                            (Height, 1),
                                            (key, existing) => existing.height == Height
                                                ? (Height, existing.failCount + 1)
                                                : (Height, 1));
                                        var newCount = _winnerFetchFailures.TryGetValue(terminalWinner, out var fc) ? fc.failCount : 0;
                                        CasterLogUtility.Log($"WINNER-SKIP: BlockFetch failed for {terminalWinner} at height {Height} (streak {newCount}/{WINNER_SKIP_THRESHOLD})", "BLOCKFETCH");

                                        // FIX D2: Track cumulative failures across rounds with escalating exclusion
                                        var cumulative = _winnerCumulativeFailures.AddOrUpdate(
                                            terminalWinner,
                                            (1, 0L),
                                            (_, prev) => (prev.totalFails + 1, prev.excludeUntilHeight));
                                        int totalFails = cumulative.totalFails;
                                        long excludeUntil = 0;
                                        if (totalFails >= 10)
                                        {
                                            // Evict from NetworkValidators entirely
                                            Globals.NetworkValidators.TryRemove(terminalWinner, out _);
                                            _winnerCumulativeFailures.TryRemove(terminalWinner, out _);
                                            CasterLogUtility.Log($"WINNER-EVICT: {terminalWinner} evicted from NetworkValidators after {totalFails} cumulative failures", "PROOFS");
                                        }
                                        else if (totalFails >= 6)
                                        {
                                            excludeUntil = Height + 50;
                                            _winnerCumulativeFailures[terminalWinner] = (totalFails, excludeUntil);
                                            CasterLogUtility.Log($"WINNER-EXCLUDE: {terminalWinner} excluded for 50 blocks (until {excludeUntil}, fails={totalFails})", "PROOFS");
                                        }
                                        else if (totalFails >= 3)
                                        {
                                            excludeUntil = Height + 10;
                                            _winnerCumulativeFailures[terminalWinner] = (totalFails, excludeUntil);
                                            CasterLogUtility.Log($"WINNER-EXCLUDE: {terminalWinner} excluded for 10 blocks (until {excludeUntil}, fails={totalFails})", "PROOFS");
                                        }
                                    }
                                    else if (blockFound)
                                    {
                                        // Success — clear failure tracking for this winner and all stale entries
                                        if (!string.IsNullOrEmpty(terminalWinner))
                                        {
                                            _winnerFetchFailures.TryRemove(terminalWinner, out _);
                                            // FIX D2: Clear cumulative failures on success
                                            ClearWinnerFailures(terminalWinner);
                                        }
                                        // Clear entries from old heights
                                        foreach (var key in _winnerFetchFailures.Keys.ToList())
                                        {
                                            if (_winnerFetchFailures.TryGetValue(key, out var val) && val.height < Height)
                                                _winnerFetchFailures.TryRemove(key, out _);
                                        }
                                    }

                                    if (adoptedMajorityBlock && block != null)
                                    {
                                        // From here on the round proceeds with the block's real producer (round record,
                                        // certificate attach, commit layout all key off terminalWinner).
                                        CasterLogUtility.Log($"MAJORITY-ADOPT: round winner switched {terminalWinner} → {block.Validator} for height {Height} (agreed winner could not serve).", "BLOCKFETCH");
                                        terminalWinner = block.Validator;
                                    }

                                    await SettleAgreedRoundAsync(Height, agreedWinner, terminalWinner, blockFound ? block : null, finalizedWinner.IPAddress);
                                }
                            }
                        }
                    }
                    else
                    {
                        var cc = casterProofs?.Count() ?? 0;
                        if (CasterRoundAudit != null)
                            CasterRoundAudit.AddStep($"No caster proofs generated (have {cc}). Check peer public keys / balances / val API / firewall.", false);
                        await Task.Delay(Math.Max(3000, Globals.BlockTime / 4));
                        continue;
                    }

                    CasterLogUtility.Log($"--- ROUND END height={Height} totalTime={roundSw.ElapsedMilliseconds}ms lastBlock={Globals.LastBlock.Height} refH={ReferenceHeight} ---", "ROUND");
                    CasterLogUtility.Flush();

                    // FORK-RECOVERY: Track consecutive rounds where lastBlock height doesn't advance.
                    // FIX 5: Two-tier stuck detection:
                    //   Tier 1 (STUCK_RESYNC_THRESHOLD = 3 rounds): Force height sync + block download.
                    //     This handles the common case where a caster fell behind due to bans/network issues.
                    //   Tier 2 (FORK_RECOVERY_THRESHOLD = 5 rounds + hash sync failure): Full fork recovery
                    //     with rollback. This handles the case where we're on a wrong fork block.
                    {
                        var currentLastBlockHeight = Globals.LastBlock.Height;
                        if (_forkStuckHeight == currentLastBlockHeight)
                        {
                            _forkStuckRounds++;

                            // FIX 5 (Tier 1): Lightweight resync — sync height + download blocks.
                            // Triggered earlier than full fork recovery, doesn't require hash sync failure.
                            if (_forkStuckRounds == STUCK_RESYNC_THRESHOLD)
                            {
                                CasterLogUtility.Log(
                                    $"STUCK-RESYNC: {_forkStuckRounds} rounds stuck at height {currentLastBlockHeight}. " +
                                    $"Forcing height sync + block download + caster unban.",
                                    "FORK-RECOVERY");
                                // Unban all caster IPs in case bans are causing the stuck state
                                BanService.UnbanCasterIPs();
                                // Force height sync and block download
                                await SyncHeightWithPeersAsync();
                                try { await BlockDownloadService.GetAllBlocks(); } catch { }
                                // Clear proof cache so stale data doesn't persist
                                ProofUtility.ClearProofGenerationCache();
                                // Reset timing so next round starts fresh
                                ResetRoundTiming(Globals.LastBlock.Height, force: true);
                            }

                            // Tier 2: Full fork recovery (existing logic)
                            bool hashSyncGaveUp = _hashSyncFailHeight == currentLastBlockHeight && _hashSyncFailCount >= HASH_SYNC_MAX_RETRIES;
                            if (_forkStuckRounds >= FORK_RECOVERY_THRESHOLD && hashSyncGaveUp)
                            {
                                CasterLogUtility.Log(
                                    $"FORK-RECOVERY: Detected {_forkStuckRounds} rounds stuck at height {currentLastBlockHeight} " +
                                    $"with hash sync failed ({_hashSyncFailCount} failures). Triggering self-heal.",
                                    "FORK-RECOVERY");
                                await ForkRecoveryAsync(currentLastBlockHeight);
                                // After recovery, continue to next round iteration
                                continue;
                            }
                            else if (_forkStuckRounds % 5 == 0)
                            {
                                CasterLogUtility.Log(
                                    $"FORK-STUCK: {_forkStuckRounds} rounds at height {currentLastBlockHeight}. " +
                                    $"hashSyncGaveUp={hashSyncGaveUp} (failCount={_hashSyncFailCount}/{HASH_SYNC_MAX_RETRIES})",
                                    "FORK-RECOVERY");
                            }
                        }
                        else
                        {
                            // Height advanced — reset stuck tracking
                            _forkStuckHeight = currentLastBlockHeight;
                            _forkStuckRounds = 0;
                        }
                    }

                    if (Environment.TickCount64 - _lastStartingOverLogTicks >= 15_000)
                    {
                        ConsoleWriterService.OutputValCaster("\r\nStarting over.");
                        _lastStartingOverLogTicks = Environment.TickCount64;
                    }
                    Globals.Proofs.Clear();
                    Globals.Proofs = new ConcurrentBag<Proof>();
                    await Task.Delay(50);
                }
                catch (Exception ex)
                {
                }
            }
        }

        #region Block Hash Sync

        /// <summary>
        /// FIX 1 (CRITICAL): Before each round, verify our LastBlock.Hash matches peer casters.
        /// If hashes diverge, VRF seeds diverge → different winners → fork.
        ///
        /// MINORITY-HOLD (Oct 2026, mainnet fork at 7,414,815): only committee members vote, and a different hash counts
        /// only when a quorum of them holds it. This used to count every live caster (a caster outside the record
        /// included), act on the plurality, try to "apply" the majority block on top of a height already committed (which
        /// always fails), and after three failures skip the check and keep casting on the losing branch. Now a caster
        /// whose tip a committee quorum disagrees with is marked as on a minority fork: it sits out rounds
        /// (<see cref="IsHoldingOnMinorityFork"/>) and hands the switch to ForkDetectionService, which rolls back and
        /// adopts the majority block. The failure counter still feeds the FORK-STUCK escalation.
        /// </summary>
        private static async Task SyncBlockHashWithPeersAsync()
        {
            try
            {
                var myHeight = Globals.LastBlock.Height;
                var myHash = Globals.LastBlock.Hash;
                var (quorumCasters, committeeCount) = GetQuorumCasters(myHeight);
                var casters = quorumCasters
                    .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress)
                    .ToList();

                if (casters.Count == 0 || string.IsNullOrEmpty(myHash)) return;

                var peerTasks = casters.Select(async caster =>
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        var uri = $"http://{caster.PeerIP!.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/GetBlockHash/{myHeight}";
                        // A vote is a hash and a few fields: an answer is read no further than that, within the one deadline.
                        var body = await NodeHttp.GetForShortReplyAsync(uri, cts.Token, TimeSpan.FromSeconds(3));
                        if (body != null)
                        {
                            if (!string.IsNullOrEmpty(body) && body != "0")
                            {
                                // Only a block the peer committed counts. A peer still one behind answers with its round
                                // draft for this height (Committed=false): at mainnet 7,562,232 three such drafts read as
                                // "3 of 5 hold another block" against our certified tip, and we rolled it back.
                                var peerResult = JsonConvert.DeserializeAnonymousType(body, new { Hash = "", Validator = "", Height = 0L, Committed = (bool?)null });
                                if (peerResult != null && peerResult.Height == myHeight && !string.IsNullOrEmpty(peerResult.Hash) && peerResult.Committed != false)
                                    return peerResult.Hash;
                            }
                        }
                    }
                    catch { }
                    return (string?)null;
                }).ToList();

                var peerHashes = (await Task.WhenAll(peerTasks)).Where(h => h != null).Select(h => h!).ToList();
                var required = ConsensusQuorum.Required(committeeCount);
                // A tip other than the block this caster signed at the height is a wrong block whatever the vote says
                // (mainnet 7,414,815: RFoK signed 8d0b…, committed 71aa…, and the committee split 2–2).
                var majorityHash = SignedElsewhere(myHeight, myHash) ?? MinorityForkHash(myHash, peerHashes, required);

                if (majorityHash == null)
                {
                    if (_minorityFork.Height == myHeight)
                        CasterLogUtility.Log($"BlockHashSync: minority-fork hold released at height {myHeight} — no committee quorum disagrees with {Short16(myHash)}.", "HASHSYNC");
                    _minorityFork = (-1, "");
                    _hashSyncFailHeight = -1;
                    _hashSyncFailCount = 0;
                    return;
                }

                var votes = peerHashes.Count(h => h == majorityHash);
                CasterLogUtility.Log(
                    $"BlockHashSync: MINORITY FORK at height {myHeight} — ours={Short16(myHash)}, {votes} of {committeeCount} committee members hold {Short16(majorityHash)} (quorum {required}). " +
                    $"Holding rounds and resolving to the majority block.",
                    "HASHSYNC");
                _minorityFork = (myHeight, majorityHash);
                if (_hashSyncFailHeight == myHeight)
                    _hashSyncFailCount++;
                else
                {
                    _hashSyncFailHeight = myHeight;
                    _hashSyncFailCount = 1;
                }
                _ = ForkDetectionService.CheckAsync("BlockHashSync");
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"BlockHashSync: Exception: {ex.Message}", "HASHSYNC");
            }
        }

        private static (long Height, string MajorityHash) _minorityFork = (-1, "");

        private static long _lastRecordHoldLogTicks;
        private static DateTime _lastRecordPullUtc = DateTime.MinValue;
        private const int RECORD_PULL_SECONDS = 60;
        private const int RECORD_PULL_BEHIND_SECONDS = 10;

        /// <summary>
        /// Pulls the membership record from peers (every minute, every 10 s while behind) and returns why this caster must
        /// sit out the round, or null. The pull also reconciles the live caster list to the record.
        /// </summary>
        private static async Task<string?> RecordHoldAsync(long height)
        {
            var head = CasterMembershipStore.GetCurrent();
            // Seeds restarting a stalled chain cast before any record exists (they mint it, and blocks resume while they
            // do): exempt from the no-record hold while the chain is stalled or their bootstrap agreement is active.
            var seedBootstrap = Globals.IsLocalBootstrapCaster
                && (Globals.IsChainStalledForBootstrap || BootstrapCoordinationService.AgreementActive);
            var reason = RecordHoldReason(head?.RecordSeq, CasterDiscoveryService.LastObservedPeerHeads,
                CasterMembershipStore.GetCommitteeForHeight(height), Globals.ValidatorAddress, seedBootstrap);
            var since = (DateTime.UtcNow - _lastRecordPullUtc).TotalSeconds;
            if (since >= RECORD_PULL_SECONDS || (reason != null && since >= RECORD_PULL_BEHIND_SECONDS))
            {
                _lastRecordPullUtc = DateTime.UtcNow;
                var peers = Globals.BlockCasters.ToList().Select(c => c.PeerIP)
                    .Concat((head?.Casters ?? new List<CasterInfo>()).Select(c => c.PeerIP))
                    .Select(ip => (ip ?? "").Replace("::ffff:", ""))
                    .Where(ip => ip.Length > 0 && ip != Globals.ReportedIP)
                    .Distinct().ToList();
                if (peers.Count > 0)
                {
                    try { await CasterDiscoveryService.FetchAndAdoptMembershipAsync(peers, reconcileWhenUnchanged: false, observeHeads: true); } catch { }
                }
                PruneNonMembers(height);
                reason = RecordHoldReason(CasterMembershipStore.GetCurrent()?.RecordSeq, CasterDiscoveryService.LastObservedPeerHeads,
                    CasterMembershipStore.GetCommitteeForHeight(height), Globals.ValidatorAddress, seedBootstrap);
            }
            // From the membership chain's start the committee for the round is the chain's, the same on every caster at
            // this tip: a record held by some casters and not yet carried changes nothing, so being behind on one is no
            // reason to sit out. Only membership is.
            if (MembershipChain.ActiveAt(height))
            {
                var committee = CasterMembershipStore.GetCommitteeForHeight(height);
                reason = committee != null && (string.IsNullOrEmpty(Globals.ValidatorAddress) || !committee.Contains(Globals.ValidatorAddress))
                    ? "this node is not in the chain's committee" : null;
            }
            // A member slashed or exited as of the round's parent has ended its role, whatever the record still lists. From the
            // burn height a node whose state is missing writes (a burn's debit that faulted, among others) may not see a slash
            // the network made: it casts nothing until a restore or rebuild repairs it. Nor does a node outvoted on the
            // slashing digest.
            return reason ?? CasterSeatService.EjectedReason(height)
                ?? (ValidatorBond.BurnActive(height) && StateTreiStatusService.NeedsRepair() ? "this node's state is missing writes until a restore or rebuild" : null)
                // A node outvoted on the slashing digest signs nothing until a restore or rebuild: its caster sits out with it.
                ?? (StateTreiStatusService.SlashDigestOutvoted() is { } outvoted ? $"this node was outvoted on the slashing digest until a restore or rebuild: {outvoted}" : null)
                ?? VreeService.StandDownReason(height);
        }

        /// <summary>
        /// Removes live casters that are in neither the governing committee nor the newest record (a promotion announce
        /// or a legacy-era list can leave one behind). Remove-only: re-adding evicted members stays with the probed heal.
        /// </summary>
        private static void PruneNonMembers(long height)
        {
            var committee = CasterMembershipStore.GetCommitteeForHeight(height);
            var head = CasterMembershipStore.GetCurrent();
            var live = Globals.BlockCasters.ToList();
            var strays = NonMembers(live, committee, head);
            if (strays.Count == 0) return;
            Globals.BlockCasters = new ConcurrentBag<Peers>(live.Where(p => !strays.Contains(p.ValidatorAddress ?? "")));
            Globals.SyncKnownCastersFromBlockCasters();
            CasterLogUtility.Log($"RECORD-PRUNE: removed {string.Join(", ", strays)} from the live caster list — not in the membership record.", "ROUND");
        }

        /// <summary>Pure: live caster addresses outside the record (self excluded; nothing before a record exists).</summary>
        internal static HashSet<string> NonMembers(IEnumerable<Peers> live, HashSet<string>? committee, CasterMembershipRecord? head)
        {
            return live.Select(p => p.ValidatorAddress ?? "")
                .Where(a => a.Length > 0 && a != Globals.ValidatorAddress && !CasterDiscoveryService.IsRecordMember(a, committee, head))
                .ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>
        /// Pure: why a caster may not cast, or null. Behind: a majority of the peers that answered (at least two) report a
        /// newer record than ours, or we have none while they do — one peer's unverified claim never holds a caster.
        /// No record: without one of our own we cast only when a majority of at least two peers answer that they have
        /// none either. Silence is not that answer — a promoted caster whose record pull failed used to cast under the
        /// old live-list rules until the next pull. Seeds restarting a stalled chain are exempt (they mint the record).
        /// Not listed: a record exists and its committee for the height does not contain us.
        /// </summary>
        internal static string? RecordHoldReason(long? localSeq, IReadOnlyList<long> peerHeads, HashSet<string>? committee, string? self, bool seedBootstrap = false)
        {
            var mine = localSeq ?? -1;
            if (peerHeads.Count >= 2 && peerHeads.Count(h => h > mine) * 2 > peerHeads.Count)
                return $"membership record behind peers (ours {(localSeq?.ToString() ?? "none")}, peers report up to {peerHeads.Max()})";
            if (localSeq == null && !seedBootstrap && !(peerHeads.Count >= 2 && peerHeads.Count(h => h < 0) * 2 > peerHeads.Count))
                return $"no membership record here, and peers have not confirmed that none exists ({peerHeads.Count(h => h < 0)} of {peerHeads.Count} answers say none)";
            if (committee != null && (string.IsNullOrEmpty(self) || !committee.Contains(self)))
                return "this node is not in the membership record's committee";
            return null;
        }

        /// <summary>True while a committee quorum holds a different block at this caster's tip: the caster sits out rounds.</summary>
        internal static bool IsHoldingOnMinorityFork() =>
            _minorityFork.Height >= 0 && _minorityFork.Height == Globals.LastBlock.Height;

        /// <summary>
        /// Pure: the hash a committee quorum holds at our tip when it is not ours, else null. Our own vote counts for our
        /// hash; a different hash needs <paramref name="required"/> votes from the other committee members.
        /// </summary>
        internal static string? MinorityForkHash(string myHash, IReadOnlyCollection<string> peerHashes, int required)
        {
            var best = peerHashes.Where(h => h != myHash)
                .GroupBy(h => h, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .FirstOrDefault();
            if (best == null || best.Count() < required) return null;
            var mine = 1 + peerHashes.Count(h => h == myHash);
            return best.Count() > mine ? best.Key : null;
        }

        private static string Short16(string? hash) => string.IsNullOrEmpty(hash) ? "" : hash[..Math.Min(16, hash.Length)];

        /// <summary>
        /// The block this caster signed at the height when it is not the committed one, else null. Not when the committed
        /// block is our tip and carries a valid committee certificate: a quorum signed it, and this caster's one signature
        /// for another block does not outrank that. Without this release the hold had no exit but a restart (which no
        /// longer clears the stored claim): mainnet 7,562,232 (23 October 2026), every caster that signed the losing block
        /// sat out until it was restarted.
        /// </summary>
        internal static string? SignedElsewhere(long height, string? committedHash)
        {
            var signed = AttestationGuard.SignedAt(height);
            if (string.IsNullOrEmpty(signed) || string.Equals(signed, committedHash, StringComparison.Ordinal))
                return null;
            var tip = Globals.LastBlock;
            if (tip != null && tip.Height == height && tip.Hash == committedHash && ForkRecoveryUtility.CertifiedTipRefusal(tip) != null)
                return null;
            return signed;
        }

        #endregion

        #region Height Sync

        /// <summary>
        /// Queries peer casters' block heights and fetches/applies any missing blocks
        /// so this caster is at the same height before starting consensus.
        /// FIX (Issue 3): Cross-validates downloaded blocks against multiple peers to avoid
        /// accepting a bad block from a single malicious/forked peer.
        /// </summary>
        /// <param name="approveCertifiedAt">During this caster's fork recovery, the height it rolled back: the block fetched
        /// there is checked for a valid committee certificate and, with one, becomes the approved hash before it is validated
        /// (as for a fork correction), so it is adopted rather than left pending without an approval.</param>
        /// <summary>The longest one catch-up takes before this caster goes back to its rounds.</summary>
        internal static readonly TimeSpan CatchUpDeadline = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The height to catch up to from the heights the casters answered with: the highest one that a majority of them
        /// have reached (<see cref="ConsensusQuorum.Required"/> of the answers). Zero answers give zero.
        /// </summary>
        internal static long CatchUpTarget(IReadOnlyList<long> heights)
        {
            if (heights.Count == 0) return 0;
            var need = ConsensusQuorum.Required(heights.Count);
            return heights.OrderByDescending(x => x).ElementAt(Math.Min(need, heights.Count) - 1);
        }

        internal static async Task SyncHeightWithPeersAsync(long? approveCertifiedAt = null)
        {
            try
            {
                var myHeight = Globals.LastBlock.Height;
                var casters = Globals.BlockCasters.ToList();
                if (casters.Count == 0) return;

                long maxPeerHeight = myHeight;
                // FIX (Issue 3): Track ALL peers at max height for cross-validation
                var peersAtMaxHeight = new List<string>();

                // Query all peer casters for their height in parallel
                var tasks = casters
                    .Where(c => !string.IsNullOrEmpty(c.PeerIP))
                    .Select(async caster =>
                    {
                        try
                        {
                            var uri = $"http://{caster.PeerIP!.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/GetBlockHeight";
                            var body = await NodeHttp.GetForShortReplyAsync(uri, default, TimeSpan.FromSeconds(3));
                            if (long.TryParse(body, out var peerHeight))
                                return (ip: caster.PeerIP!, height: peerHeight);
                        }
                        catch { }
                        return (ip: "", height: 0L);
                    })
                    .ToList();

                var results = await Task.WhenAll(tasks);
                // The height to catch up to is one a majority of the casters that answered have reached: a single caster's
                // claim decides nothing. One caster answering the largest number there is held this caster in the loop below
                // for as long as it went on answering.
                var answered = results.Where(r => !string.IsNullOrEmpty(r.ip)).ToList();
                var target = CatchUpTarget(answered.Select(r => r.height).ToList());
                if (target > maxPeerHeight)
                {
                    maxPeerHeight = target;
                    // Sources nearest the target first: a caster claiming far more than the others is asked last.
                    peersAtMaxHeight.AddRange(answered.Where(r => r.height >= target).OrderBy(r => r.height).Select(r => r.ip));
                }

                // If we're behind, fetch and apply missing blocks
                if (maxPeerHeight > myHeight && peersAtMaxHeight.Count > 0)
                {
                    var bestPeerIP = peersAtMaxHeight.First();
                    ConsoleWriterService.OutputValCaster($"\r\n[HeightSync] Behind by {maxPeerHeight - myHeight} block(s). Catching up from {bestPeerIP} (+ {peersAtMaxHeight.Count - 1} cross-validation peers)...");
                    using var catchUpDeadline = new CancellationTokenSource(CatchUpDeadline);
                    for (long h = myHeight + 1; h <= maxPeerHeight; h++)
                    {
                        if (catchUpDeadline.IsCancellationRequested)
                        {
                            ConsoleWriterService.OutputValCaster($"[HeightSync] Catch-up stopped at {h - 1} after {CatchUpDeadline.TotalSeconds:0} s; the next round goes on.");
                            break;
                        }
                        try
                        {
                            var uri = $"http://{bestPeerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/GetBlock/{h}";
                            var json = await NodeHttp.GetForShortReplyAsync(uri, catchUpDeadline.Token, TimeSpan.FromSeconds(5), NodeHttp.MaxBlockAnswerBytes);
                            // No block for a height the source said it holds: it has nothing more to give this time.
                            if (string.IsNullOrEmpty(json) || json == "0")
                            {
                                ConsoleWriterService.OutputValCaster($"[HeightSync] {bestPeerIP} has no block {h}. Stopping catch-up.");
                                break;
                            }
                            // Judged as text before any of it is built: no block of any height holds more objects and lists.
                            if (BoundedJson.Refusal(json, PeerReplyLimits.Replies) is { } refusal)
                            {
                                ConsoleWriterService.OutputValCaster($"[HeightSync] {bestPeerIP} answered for block {h} with a text that is no block ({refusal}). Stopping catch-up.");
                                break;
                            }
                            var block = Newtonsoft.Json.JsonConvert.DeserializeObject<Block>(json, JsonSecurityHelper.PeerObjectSettings);
                            if (block != null)
                            {
                                // FIX (Issue 3): Cross-validate block hash against other peers
                                // before accepting. If multiple peers are available, verify at
                                // least one other peer reports the same hash.
                                if (peersAtMaxHeight.Count > 1)
                                {
                                    bool crossValidated = false;
                                    foreach (var crossPeerIP in peersAtMaxHeight.Skip(1).Take(2)) // Check up to 2 other peers
                                    {
                                        try
                                        {
                                            using var xCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                                            var xUri = $"http://{crossPeerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/GetBlockHash/{h}";
                                            var xBody = await NodeHttp.GetForShortReplyAsync(xUri, xCts.Token, TimeSpan.FromSeconds(3));
                                            if (xBody != null)
                                            {
                                                if (!string.IsNullOrEmpty(xBody) && xBody != "0")
                                                {
                                                    var peerResult = JsonConvert.DeserializeAnonymousType(xBody, new { Hash = "", Validator = "", Height = 0L });
                                                    if (peerResult != null && peerResult.Hash == block.Hash)
                                                    {
                                                        crossValidated = true;
                                                        break;
                                                    }
                                                }
                                            }
                                        }
                                        catch { /* cross-validation peer unreachable, try next */ }
                                    }

                                    if (!crossValidated)
                                    {
                                        CasterLogUtility.Log(
                                            $"[HeightSync] Block {h} from {bestPeerIP} failed cross-validation — no other peer confirmed hash {block.Hash?[..Math.Min(12, block.Hash?.Length ?? 0)]}. Skipping.",
                                            "HEIGHTSYNC");
                                        // Try next peer as primary source
                                        if (peersAtMaxHeight.Count > 1)
                                        {
                                            bestPeerIP = peersAtMaxHeight[1];
                                            continue; // Retry this height with a different peer
                                        }
                                        break;
                                    }
                                }

                                if (approveCertifiedAt == block.Height)
                                    ForkRecoveryUtility.ApproveIfCertified(block);
                                var result = await BlockValidatorService.ValidateBlock(block, true, false, false, true, source: $"HeightSync:{bestPeerIP}");
                                if (result)
                                {
                                    ConsoleWriterService.OutputValCaster($"[HeightSync] Applied block {h}.");
                                }
                                else
                                {
                                    ConsoleWriterService.OutputValCaster($"[HeightSync] Block {h} validation failed. Stopping catch-up.");
                                    break;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            ConsoleWriterService.OutputValCaster($"[HeightSync] Error fetching block {h}: {ex.Message}");
                            break;
                        }
                    }
                }
            }
            catch { /* best-effort sync */ }
        }

        #endregion

        #region Start Consensus
        private static async Task StartConsensus()
        {
            //start consensus run here.  
            var delay = Task.Delay(new TimeSpan(0, 0, 5));
            var PreviousHeight = -1L;
            var BlockDelay = Task.CompletedTask;
            ConsoleWriterService.OutputValCaster("Booting up consensus loop");

            while (true && !string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                if (!Globals.BlockCasters.Any())
                {
                    await ValidatorNode.GetBlockcasters();
                    await delay;
                    continue;
                }

                var casterList = Globals.BlockCasters.ToList();
                if (casterList.Exists(x => x.ValidatorAddress == Globals.ValidatorAddress))
                    Globals.IsBlockCaster = true;
                else
                    Globals.IsBlockCaster = false;

                if (!Globals.IsBlockCaster)
                {
                    await Task.Delay(new TimeSpan(0, 0, 30));
                    continue;
                }

                ConsoleWriterService.OutputValCaster("Top of consensus loop");

                Block? block = null;

                try
                {
                    var Height = Globals.LastBlock.Height + 1;

                    if (Height != Globals.LastBlock.Height + 1)
                        continue;

                    if (PreviousHeight == -1L) // First time running
                    {
                        await WaitForNextConsensusRound();
                    }

                    if (CasterRoundAudit == null || CasterRoundAudit.BlockHeight < Height)
                    {
                        CasterRoundAudit = new CasterRoundAudit(Height);
                        ConsoleWriterService.Clear();
                    }
                    else if (CasterRoundAudit.BlockHeight == Height)
                    {
                        CasterRoundAudit.AddStep($"Retry at height {Height}…", false);
                        // A retry starts without the previous attempt's block: peers must not see it as this round's.
                        ClearStaleRoundDraft(Height);
                    }

                    if (PreviousHeight != Height)
                    {
                        PreviousHeight = Height;
                        await Task.WhenAll(BlockDelay, Task.Delay(1000));
                        
                        // Initialize reference point on first run
                        if (ReferenceHeight == -1)
                        {
                            ReferenceHeight = Globals.LastBlock.Height;
                            ReferenceTime = TimeUtil.GetMillisecondTime();
                        }
                        
                        var CurrentTime = TimeUtil.GetMillisecondTime();
                        var DelayTimeCorrection = Globals.BlockTime * (Height - ReferenceHeight) - (CurrentTime - ReferenceTime);
                        var DelayTime = Math.Min(Math.Max(Globals.BlockTime + DelayTimeCorrection, Globals.BlockTimeMin), Globals.BlockTimeMax);
                        BlockDelay = Task.Delay((int)DelayTime);

                        CasterRoundAudit.AddStep("Next Consensus Delay: " + DelayTime + " (" + DelayTimeCorrection + ")", true);
                        //ConsoleWriterService.OutputVal("\r\nNext Consensus Delay: " + DelayTime + " (" + DelayTimeCorrection + ")");
                    }

                    _ = CleanupApprovedCasterBlocks();

                    await ValidatorSnapshotService.RefreshSnapshotIfNeededAsync(Height);

                    ValidatorApprovalBag.Clear();
                    ValidatorApprovalBag = new ConcurrentBag<(string, long, string)>();
                    //Generate Proofs for ALL vals
                    CasterRoundAudit.AddStep($"Generating Proofs for height: {Height}.", true);
                    //ConsoleWriterService.OutputVal($"\r\nGenerating Proofs for height: {Height}.");
                    var casterProofs = await ProofUtility.GenerateCasterProofs();
                    var proofs = await ProofUtility.GenerateProofs();
                    CasterRoundAudit.AddStep($"{proofs.Count()} Proofs Generated", true);
                    //ConsoleWriterService.OutputVal($"\r\n{proofs.Count()} Proofs Generated");
                    var winningCasterProof = await ProofUtility.SortProofs(casterProofs);
                    var winningProof = await ProofUtility.SortProofs(proofs);
                    CasterRoundAudit.AddStep($"Sorting Proofs", true);
                    //ConsoleWriterService.OutputVal($"\r\nSorting Proofs");

                    if (!Globals.CasterRoundDict.ContainsKey(Height))
                    {
                        var casterRound = new CasterRound
                        {
                            BlockHeight = Height,
                        };

                        Globals.CasterRoundDict[Height] = casterRound;
                    }

                    if (winningCasterProof != null && proofs.Count() > 1)
                    {
                        CasterRoundAudit.AddStep($"Attempting Proof on Address: {winningCasterProof.Address}", true);
                        //ConsoleWriterService.OutputVal($"\r\nAttempting Proof on Address: {winningProof.Address}");
                        var verificationResult = false;
                        List<string> ExcludeValList = new List<string>();
                        while (!verificationResult)
                        {
                            if (winningCasterProof != null)
                            {
                                var nextblock = Globals.LastBlock.Height + 1;
                                Stopwatch sw = Stopwatch.StartNew();
                                var verificationResultTuple = await ProofUtility.VerifyWinnerAvailability(winningCasterProof, nextblock);
                                sw.Stop();
                                verificationResult = verificationResultTuple.Item1;

                                Globals.NetworkValidators.TryGetValue(winningCasterProof.Address, out var validator);

                                if (!verificationResult)
                                {
                                    if (validator != null)
                                    {
                                        // FIX F: Bump by 3 instead of 1 (legacy path)
                                        validator.CheckFailCount += 3;
                                        validator.Latency = sw.ElapsedMilliseconds;
                                        if (validator.CheckFailCount <= 3)
                                        {
                                            Globals.NetworkValidators[winningCasterProof.Address] = validator;
                                        }
                                        else
                                        {
                                            //Globals.NetworkValidators.TryRemove(winningProof.Address, out _);
                                        }
                                    }
                                    ExcludeValList.Add(winningCasterProof.Address);
                                    winningCasterProof = await ProofUtility.SortProofs(casterProofs
                                        .Where(x => !ExcludeValList.Contains(x.Address)).ToList()
                                    //winningProof = await ProofUtility.SortProofs(
                                    //    proofs.Where(x => !ExcludeValList.Contains(x.Address)).ToList()
                                    );

                                    if (winningCasterProof == null)
                                    {
                                        ExcludeValList.Clear();
                                        ExcludeValList = new List<string>();
                                    }
                                }
                                else
                                {
                                    if (validator != null)
                                    {
                                        validator.CheckFailCount = 0;
                                        validator.Latency = sw.ElapsedMilliseconds;
                                        Globals.NetworkValidators[winningCasterProof.Address] = validator;
                                    }

                                    //No longer getting block at this time. Deprecate this block process later!
                                    //block = verificationResultTuple.Item2;

                                    ExcludeValList.Clear();
                                    ExcludeValList = new List<string>();
                                }

                            }
                            else
                            {
                                ExcludeValList.Clear();
                                ExcludeValList = new List<string>();
                                break;
                            }
                        }

                        if (winningCasterProof == null)
                        {
                            if (CasterRoundAudit != null)
                                CasterRoundAudit.AddStep("Could not verify winning caster; retrying…", false);
                            await Task.Delay(2000);
                            continue;
                        }

                        CasterRoundAudit.AddStep($"Potential Winner Found! Address: {winningCasterProof.Address}", true);
                        //ConsoleWriterService.OutputVal($"\r\nPotential Winner Found! Address: {winningProof.Address}");
                        //Globals.Proofs.Add(winningProof);

                        var round = Globals.CasterRoundDict[Height];
                        if (round != null)
                        {
                            var compareRound = round;
                            round.Proof = winningProof;
                            while (!Globals.CasterRoundDict.TryUpdate(Height, round, compareRound)) ;
                        }

                        //_ = GetWinningProof(winningProof);
                        Globals.CasterProofDict.Clear();
                        Globals.Proofs.Clear();
                        Globals.CasterProofDict = new ConcurrentDictionary<string, Proof>();
                        Globals.Proofs = new ConcurrentBag<Proof>();

                        var swProofCollectionTime = Stopwatch.StartNew();
                        while(swProofCollectionTime.ElapsedMilliseconds <= PROOF_COLLECTION_TIME)
                        {
                            _ = GetWinningProof(winningCasterProof);
                            _ = SendWinningProof(winningCasterProof);

                            await Task.Delay(1000);
                        }

                        swProofCollectionTime.Stop();
                        //await Task.Delay(PROOF_COLLECTION_TIME);

                        if (Globals.CasterProofDict.Count() < casterList.Count())
                        {
                            continue;
                        }

                        foreach (var proofItem in Globals.CasterProofDict)
                        {
                            Globals.Proofs.Add(proofItem.Value);
                        }

                        var proofSnapshot = Globals.Proofs.Where(x => x.BlockHeight == Height).ToList();

                        CasterRoundAudit.AddStep($"Total Proofs Collection: {proofSnapshot.Count()}", true);

                        var finalizedWinnerGroup = proofSnapshot
                            .OrderBy(x => Math.Abs(x.VRFNumber))
                            .GroupBy(x => x.Address)
                            .OrderByDescending(x => x.Count())
                            .ThenBy(x => x.Min(y => Math.Abs(y.VRFNumber)))
                            .FirstOrDefault();

                        if (finalizedWinnerGroup != null)
                        {
                            var finalizedWinner = finalizedWinnerGroup.FirstOrDefault();
                            if (finalizedWinner != null)
                            {
                                CasterRoundAudit.AddStep($"Finalized winner : {finalizedWinner.Address}", true);
                                //ConsoleWriterService.OutputVal($"\r\nFinalized winner : {finalizedWinner.Address}");


                                if (finalizedWinner.Address != winningProof.Address)
                                    block = null;

                                var approved = false;

                                var sw = Stopwatch.StartNew();
                                List<string> CasterApprovalList = new List<string>();
                                Dictionary<string, string> CasterVoteList = new Dictionary<string, string>();

                                //INPROGRESS~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
                                //INPROGRESS~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
                                string? terminalWinner = null;

                                while (!approved && sw.ElapsedMilliseconds < APPROVAL_WINDOW)
                                {

                                    if (Globals.LastBlock.Height >= finalizedWinner.BlockHeight)
                                        break;

                                    if(!Globals.CasterRoundDict.ContainsKey(finalizedWinner.BlockHeight))
                                    {
                                        var casterRound = new CasterRound
                                        {
                                            BlockHeight = finalizedWinner.BlockHeight,
                                            Validator = finalizedWinner.Address
                                        };

                                        casterRound.ProgressRound();

                                        Globals.CasterRoundDict[finalizedWinner.BlockHeight] = casterRound;
                                    }
                                    else
                                    {
                                        round = Globals.CasterRoundDict[finalizedWinner.BlockHeight];
                                        round.ProgressRound();
                                        if(round.RoundStale())
                                        {
                                            var casterRound = new CasterRound
                                            {
                                                BlockHeight = finalizedWinner.BlockHeight,
                                                Validator = finalizedWinner.Address
                                            };
                                            Globals.CasterRoundDict[finalizedWinner.BlockHeight] = casterRound;
                                        }
                                        else
                                        {
                                            var compareRound = round;
                                            round.Validator = finalizedWinner.Address;
                                            round.BlockHeight = finalizedWinner.BlockHeight;
                                            while(!Globals.CasterRoundDict.TryUpdate(round.BlockHeight, round, compareRound))
                                            {
                                                await Task.Delay(75);
                                            }
                                        }
                                    }
                                    //Caster dict null value here potentially due to it being to fast.
                                    var castersSnapB = Globals.BlockCasters.ToList();
                                    await Task.WhenAll(castersSnapB.Select(c => PollCasterGetApprovalAsync(c, finalizedWinner)));

                                    await Task.Delay(100);

                                    var vBag = ValidatorApprovalBag.Where(x => x.Item2 == finalizedWinner.BlockHeight).ToList();

                                    CasterRoundAudit.AddStep($"Validator Bag Count: {vBag.Count()}.", false);
                                    //ConsoleWriterService.OutputVal($"\r\nValidator Bag Count: {vBag.Count()}.");

                                    var approvalCount = casterList.Count() <= 5 ? 3 : 4;

                                    if (vBag.Any() && !approved)
                                    {
                                        foreach(var vote in vBag)
                                        {
                                            if(!CasterVoteList.ContainsKey(vote.Item1))
                                                CasterVoteList[vote.Item1] = vote.Item3;
                                        }
                                        
                                        //Issue is here one of them is still null... Figure out WHY!
                                        //Look above. Could be its asking the first one and it hasn't populated its dictionary yet. 
                                        var result = CasterVoteList.GroupBy(x => x.Value)
                                            .Where(x => x.Count() >= approvalCount)
                                            .Select(g => new { Value = g.Key, Count = g.Count() })
                                            .OrderByDescending(g => g.Count)
                                            .FirstOrDefault();

                                        if (result != null)
                                        {
                                            if (result.Count >= approvalCount)
                                            {
                                                terminalWinner = result.Value;
                                                //If our winner does not match the consensus get the one that does.
                                                if (finalizedWinner.Address != result.Value)
                                                    block = null;

                                                if(block != null)
                                                {
                                                    round = Globals.CasterRoundDict[block.Height];
                                                    if (round != null)
                                                    {
                                                        var compareRound = round;
                                                        round.Block = block;
                                                        while(!Globals.CasterRoundDict.TryUpdate(finalizedWinner.BlockHeight, round, compareRound));
                                                    }
                                                    // Agreed hash is registered in CommitCasterBlockPostAgreementAsync after hash agreement.
                                                }

                                                CasterRoundAudit.AddStep($"Bag was approved. Moving to next block.", true);
                                                //ConsoleWriterService.OutputVal($"\r\nBag was approved. Moving to next block.");

                                                approved = true;
                                                break;
                                            }
                                        }
                                        else
                                        {
                                            var tieSc = proofSnapshot
                                                .Where(x => x.BlockHeight == Height)
                                                .OrderBy(x => x.VRFNumber)
                                                .ThenBy(x => x.ProofHash, StringComparer.Ordinal)
                                                .ThenBy(x => x.Address, StringComparer.Ordinal)
                                                .FirstOrDefault();
                                            if (tieSc != null)
                                            {
                                                terminalWinner = tieSc.Address;
                                                CasterRoundAudit.AddStep($"Bag had no majority vote; tiebreak winner: {terminalWinner}", true);
                                                approved = true;
                                                break;
                                            }
                                            if (Globals.OptionalLogging)
                                                ConsoleWriterService.OutputValCaster("\r\n Bag failed. No Result was found.");
                                            await Task.Delay(200);
                                        }
                                    }
                                }

                                if (!approved)
                                {
                                    terminalWinner = finalizedWinner.Address;
                                    approved = true;
                                    CasterRoundAudit.AddStep($"Approval inconclusive; using finalized proof winner: {terminalWinner}", true);
                                }

                                CasterRoundAudit.AddStep($"You did not win. Looking for block.", true);
                                //ConsoleWriterService.OutputVal($"\r\nYou did not win. Looking for block.");
                                if (Globals.LastBlock.Height < finalizedWinner.BlockHeight && approved)
                                {
                                    bool blockFound = false;
                                    bool failedToReachConsensus = false;
                                    var swb = Stopwatch.StartNew();
                                    while (!blockFound && swb.ElapsedMilliseconds < BLOCK_REQUEST_WINDOW)
                                    {
                                        //This is done if non-caster wins the block
                                        if (block != null)
                                        {
                                            CasterRoundAudit.AddStep($"Already have block. Height: {block.Height} (staged; commit after hash agreement).", true);
                                            var nextHeight = Globals.LastBlock.Height + 1;
                                            var currentHeight = block.Height;

                                            if (currentHeight < nextHeight)
                                            {
                                                blockFound = true;
                                                break;
                                            }
                                        }

                                        //if (Globals.LastBlock.Height == finalizedWinner.BlockHeight)
                                        //{
                                        //    ConsoleWriterService.OutputVal($"\r\nBlock found. Broadcasting.");
                                        //    _ = Broadcast("7", JsonConvert.SerializeObject(Globals.LastBlock), "");
                                        //    //_ = P2PValidatorClient.BroadcastBlock(Globals.LastBlock);
                                        //    blockFound = true;
                                        //    break;
                                        //}

                                        //This is done if non-caster wins, and block IS NULL. We must request from other casters as at least 2/3 should have it.
                                        try
                                        {
                                            CasterRoundAudit.AddStep($"Requesting block from Casters.", true);
                                            using var fallbackDeadline = new CancellationTokenSource(CasterBlockFetch.FallbackDeadline);
                                            foreach (var casters in Globals.BlockCasters)
                                            {
                                                if (fallbackDeadline.IsCancellationRequested) break;
                                                using (var casterShare = CasterBlockFetch.ShareOf(fallbackDeadline.Token, Globals.BlockCasters.Count))
                                                    block = await CasterBlockFetch.TryFetchBlockAsync(casters, finalizedWinner.BlockHeight, terminalWinner, casterShare.Token);
                                                if (block == null)
                                                {
                                                    failedToReachConsensus = true;
                                                    await Task.Delay(75);
                                                    continue;
                                                }

                                                                if(block.Validator != terminalWinner)
                                                                    {
                                                                        failedToReachConsensus = true;
                                                                        await Task.Delay(75);
                                                                        continue;
                                                                    }

                                                                    failedToReachConsensus = false;

                                                                    while (true)
                                                                    {
                                                                        round = Globals.CasterRoundDict.GetOrAdd(block.Height, new CasterRound { BlockHeight = block.Height });
                                                                        var compareInner = round;
                                                                        round.Block = block;
                                                                        round.Validator = block.Validator;
                                                                        if (Globals.CasterRoundDict.TryUpdate(finalizedWinner.BlockHeight, round, compareInner))
                                                                            break;
                                                                    }

                                                                    CasterRoundAudit.AddStep($"Block deserialized. Height: {block.Height} (staged; commit after hash agreement).", true);
                                                                    blockFound = true;
                                                                    break;

                                                await Task.Delay(75);
                                            }
                                        }
                                        catch (Exception ex) { }

                                        await Task.Delay(200);
                                    }

                                    CasterLogUtility.Log($"BlockFetch done (StartConsensus): found={blockFound}, failed={failedToReachConsensus}", "BLOCKFETCH");
                                    if (blockFound && block != null && !string.IsNullOrEmpty(terminalWinner))
                                    {
                                        var agreeHeight = finalizedWinner.BlockHeight;
                                        CasterRoundAudit.AddStep($"[BlockHashAgreement] Verifying block hash agreement with peer casters…", true);
                                        var agreedBlockSc = await VerifyBlockHashAgreementAsync(block, agreeHeight, terminalWinner);
                                        if (agreedBlockSc != null)
                                        {
                                            block = agreedBlockSc;
                                            await CommitCasterBlockPostAgreementAsync(block, terminalWinner, finalizedWinner.IPAddress, false);
                                        }
                                        else
                                            await OnBlockHashAgreementRoundRejectedAsync(agreeHeight, terminalWinner);
                                    }

                                    if (!blockFound && failedToReachConsensus)
                                    {
                                        Globals.FailedProducerDict.TryGetValue(finalizedWinner.Address, out var failRec);
                                        if (failRec.Item1 != 0)
                                        {
                                            var currentTime = TimeUtil.GetTime(0, 0, -1);
                                            failRec.Item2 += 1;
                                            Globals.FailedProducerDict[finalizedWinner.Address] = failRec;
                                            if (failRec.Item2 >= 3)
                                            {
                                                if (currentTime > failRec.Item1)
                                                {
                                                    var exist = Globals.FailedProducers.Where(x => x == finalizedWinner.Address).FirstOrDefault();
                                                    if (exist == null)
                                                    {
                                                        if (finalizedWinner.Address != "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC" &&
                                                                finalizedWinner.Address != "xBRzJUZiXjE3hkrpzGYMSpYCHU1yPpu8cj" &&
                                                                finalizedWinner.Address != "xBRNST9oL8oW6JctcyumcafsnWCVXbzZnr")
                                                            Globals.FailedProducers.Add(finalizedWinner.Address);
                                                    }
                                                }
                                            }

                                            //Reset timer
                                            if (failRec.Item2 < 3)
                                            {
                                                if (failRec.Item1 < currentTime)
                                                {
                                                    failRec.Item1 = TimeUtil.GetTime();
                                                    failRec.Item2 = 1;
                                                    Globals.FailedProducerDict[finalizedWinner.Address] = failRec;
                                                }
                                            }
                                        }
                                        else
                                        {
                                            Globals.FailedProducerDict.TryAdd(finalizedWinner.Address, (TimeUtil.GetTime(), 1));
                                        }
                                        CasterRoundAudit.AddStep($"Validator failed to produce block: {finalizedWinner.Address}", true);
                                        //ConsoleWriterService.OutputVal($"\r\nValidator failed to produce block: {finalizedWinner.Address}");
                                        if (finalizedWinner.Address != "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC" &&
                                            finalizedWinner.Address != "xBRzJUZiXjE3hkrpzGYMSpYCHU1yPpu8cj" && 
                                            finalizedWinner.Address != "xBRNST9oL8oW6JctcyumcafsnWCVXbzZnr")
                                            ProofUtility.AddFailedProducer(finalizedWinner.Address);

                                        //have to add immediately if this happens.
                                        if (failedToReachConsensus)
                                        {
                                            if (finalizedWinner.Address != "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC" &&
                                            finalizedWinner.Address != "xBRzJUZiXjE3hkrpzGYMSpYCHU1yPpu8cj" &&
                                            finalizedWinner.Address != "xBRNST9oL8oW6JctcyumcafsnWCVXbzZnr")
                                                Globals.FailedProducers.Add(finalizedWinner.Address);

                                            CasterRoundAudit.AddStep($"Address: {finalizedWinner.Address} added to failed producers. (Globals.FailedProducers)", true);
                                            //ConsoleWriterService.OutputVal($"\r\nAddress: {finalizedWinner.Address} added to failed producers. (Globals.FailedProducers)");
                                        }

                                    }
                                    else
                                    {
                                        if (!failedToReachConsensus)
                                        {
                                            var winnerFound = Globals.ProducerDict.TryGetValue(finalizedWinner.Address, out var winningCount);
                                            if (winnerFound)
                                            {
                                                Globals.ProducerDict[finalizedWinner.Address] = winningCount + 1;
                                            }
                                            else
                                            {
                                                Globals.ProducerDict.TryAdd(finalizedWinner.Address, 1);
                                            }
                                        }
                                        else
                                        {
                                            Globals.FailedProducerDict.TryGetValue(finalizedWinner.Address, out var failRec);
                                            if (failRec.Item1 != 0)
                                            {
                                                var currentTime = TimeUtil.GetTime(0, 0, -1);
                                                failRec.Item2 += 1;
                                                Globals.FailedProducerDict[finalizedWinner.Address] = failRec;
                                                if (failRec.Item2 >= 30)
                                                {
                                                    if (currentTime > failRec.Item1)
                                                    {
                                                        var exist = Globals.FailedProducers.Where(x => x == finalizedWinner.Address).FirstOrDefault();
                                                        if (exist == null)
                                                        {
                                                            if (finalizedWinner.Address != "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC" &&
                                                                finalizedWinner.Address != "xBRzJUZiXjE3hkrpzGYMSpYCHU1yPpu8cj" &&
                                                                finalizedWinner.Address != "xBRNST9oL8oW6JctcyumcafsnWCVXbzZnr")
                                                                    Globals.FailedProducers.Add(finalizedWinner.Address);
                                                        }
                                                            
                                                    }
                                                }

                                                //Reset timer
                                                if (failRec.Item2 < 30)
                                                {
                                                    if (failRec.Item1 < currentTime)
                                                    {
                                                        failRec.Item1 = TimeUtil.GetTime();
                                                        failRec.Item2 = 1;
                                                        Globals.FailedProducerDict[finalizedWinner.Address] = failRec;
                                                    }
                                                }
                                            }
                                            else
                                            {
                                                Globals.FailedProducerDict.TryAdd(finalizedWinner.Address, (TimeUtil.GetTime(), 1));
                                            }

                                            CasterRoundAudit.AddStep($"2-Validator failed to produce block: {finalizedWinner.Address}", true);
                                            //ConsoleWriterService.OutputVal($"\r\n2-Validator failed to produce block: {finalizedWinner.Address}");
                                            if (finalizedWinner.Address != "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC" &&
                                            finalizedWinner.Address != "xBRzJUZiXjE3hkrpzGYMSpYCHU1yPpu8cj" &&
                                            finalizedWinner.Address != "xBRNST9oL8oW6JctcyumcafsnWCVXbzZnr")
                                                ProofUtility.AddFailedProducer(finalizedWinner.Address);
                                        }
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        var cc = casterProofs?.Count() ?? 0;
                        if (CasterRoundAudit != null)
                            CasterRoundAudit.AddStep($"Need ≥3 caster proofs (have {cc}). Augmented from BlockCasters + chain; check balances / val API / firewall.", false);
                        await Task.Delay(Math.Max(3000, Globals.BlockTime / 4));
                        continue;
                    }

                    if (Environment.TickCount64 - _lastStartingOverLogTicks >= 15_000)
                    {
                        ConsoleWriterService.OutputValCaster("\r\nStarting over.");
                        _lastStartingOverLogTicks = Environment.TickCount64;
                    }
                    Globals.Proofs.Clear();
                    Globals.Proofs = new ConcurrentBag<Proof>();
                    await Task.Delay(50);
                }
                catch (Exception ex)
                {
                }
            }
        }

        #endregion

        #region Process Data
        public static async Task ProcessData(string message, string data, string ipAddress)
        {
            if (string.IsNullOrEmpty(message))
                return;

            switch (message)
            {
                case "1":
                    _ = IpMessage(data, ipAddress);
                    break;
                case "2":
                    _ = ReceiveVote(data);
                    break;
                case "3":
                    _ = ReceiveNetworkValidator(data);
                    break;
                case "4":
                    _ = FailedToReachConsensus(data);
                    break;
                case "7":
                    _ = ReceiveConfirmedBlock(data, ipAddress);
                    break;
                case "FC":
                    _ = ReceiveForkCorrection(data, ipAddress);
                    break;
                case "7777":
                    _ = P2PServer.TakePushed(ipAddress, data, () => TxMessage(data, ipAddress));
                    break;
                case "9999":
                    _ = FailedToConnect(data);
                    break;
            }
        }

        //FC — Fork Correction pushed by a peer caster on the caster channel (A1 fix: this case
        //was missing, so corrections broadcast on GetCasterMessage were silently dropped).
        private static async Task ReceiveForkCorrection(string data, string casterIP)
        {
            if (string.IsNullOrEmpty(data)) return;
            try
            {
                // Only accept corrections from known casters.
                var cleanIP = (casterIP ?? "").Replace("::ffff:", "");
                var senderEntry = Globals.BlockCasters.FirstOrDefault(x => (x.PeerIP ?? "").Replace("::ffff:", "") == cleanIP);
                if (senderEntry == null)
                {
                    CasterLogUtility.Log(
                        $"[ForkCorrection] Rejected correction from non-caster IP {cleanIP}.",
                        "FORK-CORRECTION");
                    return;
                }

                // Wave 3: in the record era the sender must also be a member of the current committee.
                var fcCommittee = CasterMembershipStore.GetCommitteeForHeight(Globals.LastBlock.Height + 1);
                if (fcCommittee != null &&
                    (string.IsNullOrEmpty(senderEntry.ValidatorAddress) || !fcCommittee.Contains(senderEntry.ValidatorAddress!)))
                {
                    CasterLogUtility.Log(
                        $"[ForkCorrection] Rejected correction from {cleanIP} — sender not in membership committee.",
                        "FORK-CORRECTION");
                    return;
                }

                var correction = JsonConvert.DeserializeAnonymousType(data, new { Height = 0L, BlockJson = "" });
                if (correction != null && correction.Height > 0 && !string.IsNullOrEmpty(correction.BlockJson))
                {
                    await ForkCorrectionService.HandleForkCorrectionAsync(correction.Height, correction.BlockJson, cleanIP);
                }
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"[ForkCorrection] Error processing correction from {casterIP}: {ex.Message}", "FORK-CORRECTION");
            }
        }

        #endregion

        #region Messages
        //1
        private static async Task IpMessage(string data, string ipAddress)
        {
            P2P.P2PClient.RecordReportedIP(data, ipAddress); // NEW-20
        }

        //2
        private static async Task ReceiveVote(string data)
        {
            if (string.IsNullOrEmpty(data)) return;
            try
            {
                var proof = JsonConvert.DeserializeObject<Proof>(data);
                if (proof != null)
                {
                    // VX-05: ingress validation; kept on a caster only.
                    ProofUtility.KeepIncomingProof(proof);
                }
            }
            catch (Exception ex)
            {
            }
        }

        //3
        private static async Task ReceiveNetworkValidator(string data)
        {
            try
            {
                var netVal = JsonConvert.DeserializeObject<NetworkValidator>(data);
                if (netVal == null)
                    return;

                await NetworkValidator.AddValidatorToPool(netVal);
            }
            catch (Exception ex)
            {

            }
        }
        //4
        public static async Task FailedToReachConsensus(string data)
        {
            if (string.IsNullOrEmpty(data)) return;

            var failedProducersList = JsonConvert.DeserializeObject<List<string>>(data);

            if (failedProducersList == null) return;

            foreach (var val in failedProducersList)
            {
                Globals.FailedProducerDict.TryGetValue(val, out var failRec);
                if (failRec.Item1 != 0)
                {
                    var currentTime = TimeUtil.GetTime(0, 0, -1);
                    failRec.Item2 += 1;
                    Globals.FailedProducerDict[val] = failRec;
                    if (failRec.Item2 >= 10)
                    {
                        if (currentTime > failRec.Item1)
                        {
                            var exist = Globals.FailedProducers.Where(x => x == val).FirstOrDefault();
                            if (exist == null)
                                Globals.FailedProducers.Add(val);
                        }
                    }

                    //Reset timer
                    if (failRec.Item2 < 10)
                    {
                        if (failRec.Item1 < currentTime)
                        {
                            failRec.Item1 = TimeUtil.GetTime();
                            failRec.Item2 = 1;
                            Globals.FailedProducerDict[val] = failRec;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// A4: replacement for the old desync gate bypass. On a prolonged stall (no accepted
        /// block for DESYNC_RECOVERY_TIMEOUT_MS) the node reconciles hash/height with peers and
        /// re-downloads, escalating to ForkRecoveryUtility after 2 failed attempts — it never
        /// accepts a block that bypasses the consensus/agreed-hash gates. Single-flight.
        /// </summary>
        private static void TriggerDesyncReconcile(long stalledMs)
        {
            if (Interlocked.CompareExchange(ref _desyncReconcileRunning, 1, 0) != 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    // DESYNC-ESCALATION-FIX: only a reconcile that starts a full stall window after
                    // the previous one advances the escalation counter.
                    var nowTick = Environment.TickCount64;
                    var sinceLastAttempt = nowTick - Interlocked.Read(ref _lastDesyncAttemptTick);
                    Interlocked.Exchange(ref _lastDesyncAttemptTick, nowTick);
                    var attempt = CountsAsNewDesyncAttempt(sinceLastAttempt)
                        ? Interlocked.Increment(ref _desyncReconcileAttempts)
                        : Interlocked.CompareExchange(ref _desyncReconcileAttempts, 0, 0);
                    ConsoleWriterService.OutputValCaster($"[Desync Recovery] Stuck for {stalledMs}ms — reconciling with peers (attempt {attempt}). Gates remain enforced.");
                    CasterLogUtility.Log($"DesyncReconcile attempt {attempt} (stalled {stalledMs}ms, {sinceLastAttempt}ms since previous)", "DESYNC");

                    await SyncBlockHashWithPeersAsync();
                    await SyncHeightWithPeersAsync();
                    try { await BlockDownloadService.GetAllBlocks(); } catch { }

                    var spacedAttempts = Interlocked.CompareExchange(ref _desyncReconcileAttempts, 0, 0);
                    if (spacedAttempts >= DESYNC_ESCALATION_ATTEMPTS)
                    {
                        // PENDING-GATE-STALL: if tip+1 was refused by OUR OWN caster-agreed-hash gate,
                        // the chain is intact and a rollback would remove a correct block (the exact
                        // sequence that stranded the bootstrap node at 7286400). Reconcile+download
                        // is the right heal — the download path is exempt from that gate.
                        var ownGateStall = BlockValidatorService.IsOwnPendingGateStall(Globals.LastBlock.Height, 2L * DESYNC_RECOVERY_TIMEOUT_MS);
                        if (ShouldEscalateDesyncToRollback(spacedAttempts, ownGateStall))
                        {
                            CasterLogUtility.Log($"DesyncReconcile escalating to ForkRecoveryUtility.RecoverAsync after {spacedAttempts} spaced attempts.", "DESYNC");
                            await ForkRecoveryUtility.RecoverAsync(Globals.LastBlock.Height, "DesyncReconcile");
                            Interlocked.Exchange(ref _desyncReconcileAttempts, 0);
                        }
                        else
                        {
                            CasterLogUtility.Log(
                                $"DesyncReconcile NOT escalating to rollback: block {Globals.LastBlock.Height + 1} was refused by this node's own CASTER-HASH-PENDING gate " +
                                $"(not a lineage mismatch). Tip {Globals.LastBlock.Height} kept; reconcile+download only. Spaced attempts={spacedAttempts}.",
                                "DESYNC");
                        }
                    }
                }
                catch (Exception ex)
                {
                    CasterLogUtility.Log($"DesyncReconcile error: {ex.Message}", "DESYNC");
                }
                finally
                {
                    Interlocked.Exchange(ref _desyncReconcileRunning, 0);
                }
            });
        }

        //7
        public static async Task ReceiveConfirmedBlock(string data, string? senderIp = null)
        {
            // Judged as text before any of it is built: no block holds more objects and lists than its text has room for.
            if (string.IsNullOrEmpty(data) || PeerReplyLimits.BlockTextRefusal(data) != null) return;

            var nextBlock = JsonConvert.DeserializeObject<Block>(data, JsonSecurityHelper.PeerObjectSettings);

            if (nextBlock == null) return;
            BlockStaging.TrimCertificate(nextBlock);   // only entries that could count, as a staged or fetched block keeps

            var lastBlockHeight = Globals.LastBlock.Height;
            if (lastBlockHeight < nextBlock.Height)
            {
                // SPLIT-GUARD: non-caster validators reach this handler too (they subscribe to the
                // caster hub), and the height claim below is literally first-write-wins. A validator
                // now commits a live tip+1 block only once ≥2 distinct casters vouch for this exact
                // hash. Runs BEFORE the claim so a rejected/pending block never holds the height.
                if (!Globals.IsBlockCaster && nextBlock.Height == lastBlockHeight + 1)
                {
                    if (!await ValidatorCommitGate.ConfirmAsync(nextBlock, senderIp, "BlockcasterNode.ReceiveConfirmedBlock"))
                        return;
                    if (Globals.LastBlock.Height >= nextBlock.Height)
                        return; // committed meanwhile via another path
                }

                // Height-based deduplication: prevent processing competing blocks at the same height.
                // Uses Interlocked.CompareExchange so only the first block at a given height proceeds.
                var currentAccepted = Interlocked.Read(ref _acceptedHeight);
                if (nextBlock.Height <= currentAccepted)
                    return; // Another block at this height is already being processed or was accepted

                // Try to claim this height — only one thread wins
                var prev = Interlocked.CompareExchange(ref _acceptedHeight, nextBlock.Height, currentAccepted);
                if (prev != currentAccepted)
                    return; // Lost the race — another thread claimed it

                // Consensus gate: verify this block's validator matches what consensus determined.
                // If CasterRoundDict has a consensus entry for this height, the block's validator must match.
                // A4 FIX: the old desyncRecoveryMode bypassed this gate AND the agreed-hash gate after a
                // 45s stall, accepting any producer's block — the exact mechanism that let disjoint
                // groups feed each other divergent blocks in the fork incident. A stall now triggers a
                // reconcile/recovery path instead, and the gates below ALWAYS apply.
                var timeSinceLastBlock = Environment.TickCount64 - Interlocked.Read(ref _lastBlockAcceptedTick);
                if (timeSinceLastBlock > DESYNC_RECOVERY_TIMEOUT_MS)
                    TriggerDesyncReconcile(timeSinceLastBlock);

                if (Globals.CasterRoundDict.TryGetValue(nextBlock.Height, out var consensusRound))
                {
                    if (!string.IsNullOrEmpty(consensusRound?.Validator) && nextBlock.Validator != consensusRound.Validator)
                    {
                        // Throttled rejection log — only log once per validator per height
                        var logKey = $"{nextBlock.Validator}";
                        _rejectionLogTracker.TryGetValue(logKey, out var lastLoggedHeight);
                        if (lastLoggedHeight < nextBlock.Height)
                        {
                            _rejectionLogTracker[logKey] = nextBlock.Height;
                            ConsoleWriterService.OutputValCaster($"[Consensus Gate] Block at height {nextBlock.Height} from {nextBlock.Validator} rejected — consensus chose {consensusRound.Validator}");
                        }
                        // Reset _acceptedHeight so the correct block can be processed
                        Interlocked.CompareExchange(ref _acceptedHeight, currentAccepted, nextBlock.Height);
                        return;
                    }
                }

                // ── Agreed-hash gate (4-case logic) ──────────────────────────────
                // Case 1: Agreed hash exists AND matches → accept (fall through)
                // Case 2: Agreed hash exists AND differs → reject (actual fork)
                // Case 3: No agreed hash + no CasterRoundDict entry → accept ONLY with majority attestations (A4)
                // Case 4: No agreed hash + CasterRoundDict entry exists → spin-wait, then accept ONLY with majority attestations (A4)
                string? agreedHashForGate = null;
                var pinnedHere = false; // the hash was registered here, for this broadcast (cases 3 and 4)
                Globals.CasterApprovedBlockHashDict.TryGetValue(nextBlock.Height, out agreedHashForGate);

                bool hasCasterRoundEntry = Globals.CasterRoundDict.ContainsKey(nextBlock.Height);

                if (Globals.IsBlockCaster && nextBlock.Height == lastBlockHeight + 1
                    && string.IsNullOrEmpty(agreedHashForGate) && hasCasterRoundEntry)
                {
                    // Case 4: We're mid-round for this height — spin-wait briefly for the agreement to land
                    var spin = Stopwatch.StartNew();
                    while (spin.ElapsedMilliseconds < RECEIVE_AGREED_HASH_SPIN_MS && string.IsNullOrEmpty(agreedHashForGate))
                    {
                        if (Globals.CasterApprovedBlockHashDict.TryGetValue(nextBlock.Height, out var h) && !string.IsNullOrEmpty(h))
                        {
                            agreedHashForGate = h;
                            break;
                        }
                        await Task.Delay(10);
                    }
                    if (string.IsNullOrEmpty(agreedHashForGate))
                    {
                        // A4 FIX: mid-round accept now requires a majority of casters to have attested
                        // this exact block — never a blind accept.
                        // Its hash is registered as the agreed one on acceptance: only for a block that is exactly that hash.
                        var attested = nextBlock.GetBlockHash() == nextBlock.Hash
                            && await ConsensusCertificateHelper.TryGetMajorityAttestationsAsync(nextBlock);
                        if (!attested)
                        {
                            ConsoleWriterService.OutputValCaster($"[Consensus Gate] Mid-round REJECT: height {nextBlock.Height} — no agreement after {spin.ElapsedMilliseconds}ms spin and no majority attestation quorum. Round retry will resolve.");
                            CasterLogUtility.Log($"MSG7 case4 REJECT: h={nextBlock.Height} hash={nextBlock.Hash?[..Math.Min(16, nextBlock.Hash?.Length ?? 0)]} by {nextBlock.Validator} from {senderIp} — no agreed hash after {spin.ElapsedMilliseconds}ms spin, no attestation quorum.", "MSG7");
                            Interlocked.CompareExchange(ref _acceptedHeight, currentAccepted, nextBlock.Height);
                            return;
                        }
                        ConsoleWriterService.OutputValCaster($"[Consensus Gate] Mid-round accept (attested): height {nextBlock.Height} — majority caster attestations verified.");
                        CasterLogUtility.Log($"MSG7 case4 ACCEPT (attested): h={nextBlock.Height} hash={nextBlock.Hash?[..Math.Min(16, nextBlock.Hash?.Length ?? 0)]} by {nextBlock.Validator} from {senderIp} after {spin.ElapsedMilliseconds}ms spin.", "MSG7");
                        // SPLIT-GUARD: publish the attested hash so ValidateBlock's caster gate (which now
                        // refuses a live commit with NO agreed hash) sees this as the agreed block.
                        RegisterPendingCasterBlockHash(nextBlock.Height, nextBlock.Hash);
                        pinnedHere = true;
                    }
                }
                else if (Globals.IsBlockCaster && nextBlock.Height == lastBlockHeight + 1
                    && string.IsNullOrEmpty(agreedHashForGate) && !hasCasterRoundEntry)
                {
                    // Case 3: No CasterRoundDict entry — we missed/haven't started this round.
                    // A4 FIX: require a majority attestation quorum instead of trusting the broadcast.
                    // Its hash is registered as the agreed one on acceptance: only for a block that is exactly that hash.
                    var attested = nextBlock.GetBlockHash() == nextBlock.Hash
                        && await ConsensusCertificateHelper.TryGetMajorityAttestationsAsync(nextBlock);
                    if (!attested)
                    {
                        ConsoleWriterService.OutputValCaster($"[Consensus Gate] No-round REJECT: height {nextBlock.Height} — no majority attestation quorum for peer broadcast. Reconcile will resolve.");
                        CasterLogUtility.Log($"MSG7 case3 REJECT: h={nextBlock.Height} hash={nextBlock.Hash?[..Math.Min(16, nextBlock.Hash?.Length ?? 0)]} by {nextBlock.Validator} from {senderIp} — no round entry, no attestation quorum.", "MSG7");
                        Interlocked.CompareExchange(ref _acceptedHeight, currentAccepted, nextBlock.Height);
                        return;
                    }
                    ConsoleWriterService.OutputValCaster($"[Consensus Gate] No-round accept (attested): height {nextBlock.Height} — majority caster attestations verified.");
                    CasterLogUtility.Log($"MSG7 case3 ACCEPT (attested): h={nextBlock.Height} hash={nextBlock.Hash?[..Math.Min(16, nextBlock.Hash?.Length ?? 0)]} by {nextBlock.Validator} from {senderIp}.", "MSG7");
                    // SPLIT-GUARD: see mid-round accept above.
                    RegisterPendingCasterBlockHash(nextBlock.Height, nextBlock.Hash);
                    pinnedHere = true;
                }

                // Case 2: Agreed hash exists but doesn't match → reject (actual fork)
                if (!string.IsNullOrEmpty(agreedHashForGate) && nextBlock.Hash != agreedHashForGate)
                {
                    ConsoleWriterService.OutputValCaster($"[Consensus Gate] Block at height {nextBlock.Height} hash mismatch — expected {agreedHashForGate[..Math.Min(12, agreedHashForGate.Length)]}… got {nextBlock.Hash?[..Math.Min(12, nextBlock.Hash?.Length ?? 0)]}…");
                    CasterLogUtility.Log($"MSG7 case2 REJECT (hash mismatch): h={nextBlock.Height} got {nextBlock.Hash?[..Math.Min(16, nextBlock.Hash?.Length ?? 0)]} by {nextBlock.Validator} from {senderIp}, agreed {agreedHashForGate[..Math.Min(16, agreedHashForGate.Length)]}.", "MSG7");
                    Interlocked.CompareExchange(ref _acceptedHeight, currentAccepted, nextBlock.Height);
                    return;
                }
                // Case 1: Agreed hash matches (or no hash at all after cases 3/4) → fall through to accept

                if (nextBlock.Height != Globals.LastBlock.Height + 1)
                {
                    ConsoleWriterService.OutputValCaster($"[Consensus Gate] Rejecting height {nextBlock.Height} — next expected is {Globals.LastBlock.Height + 1}.");
                    Interlocked.CompareExchange(ref _acceptedHeight, currentAccepted, nextBlock.Height);
                    return;
                }

                // Wave 4: complete a missing/short certificate from the attestation store + peers
                // before validation (the verifier still enforces the quorum).
                await ConsensusCertificateHelper.TryCompleteCertificateAsync(nextBlock);

                var result = await BlockValidatorService.ValidateBlock(nextBlock, true, false, false, true, source: $"Message7:{senderIp}");
                CasterLogUtility.Log(
                    $"MSG7 validate: h={nextBlock.Height} hash={nextBlock.Hash?[..Math.Min(16, nextBlock.Hash?.Length ?? 0)]} by {nextBlock.Validator} from {senderIp} " +
                    $"agreedHash={(string.IsNullOrEmpty(agreedHashForGate) ? "none" : agreedHashForGate[..Math.Min(16, agreedHashForGate.Length)])} → " +
                    (result ? "COMMITTED" : $"REJECTED {BlockDiagnostics.MostRecentRollbackTag()}"),
                    "MSG7");
                if (result)
                {
                    // DESYNC-FIX: Update last block accepted timestamp for desync recovery tracking
                    Interlocked.Exchange(ref _lastBlockAcceptedTick, Environment.TickCount64);
                    // A4: block flow resumed — reset the reconcile escalation counter.
                    Interlocked.Exchange(ref _desyncReconcileAttempts, 0);

                    // ROUND-SYNC-FIX: Reset timing references when a block is committed via message-7.
                    // This anchors all casters' round timing to the same event (block commit), preventing
                    // the new caster from racing ahead when it receives the broadcast before the producers
                    // have finished their own commit.
                    ResetRoundTiming(nextBlock.Height);

                    // Auto-promote block producer to fully trusted — if this validator
                    // produced a block that passed full validation, it is definitively legitimate.
                    if (!string.IsNullOrEmpty(nextBlock.Validator))
                    {
                        NetworkValidator.PromoteBlockProducer(nextBlock.Validator);
                    }

                    // FIX 3: Update CasterRoundDict with the COMMITTED block so GetBlockHash
                    // returns the correct hash instead of stale pre-agreement data.
                    if (Globals.CasterRoundDict.TryGetValue(nextBlock.Height, out var committedRound))
                    {
                        var compareRound = committedRound;
                        committedRound.Block = nextBlock;
                        committedRound.Validator = nextBlock.Validator;
                        Globals.CasterRoundDict.TryUpdate(nextBlock.Height, committedRound, compareRound);
                    }

                    // FIX 3b: Reset hash sync failure counter since we successfully committed a block
                    _hashSyncFailHeight = -1;
                    _hashSyncFailCount = 0;

                    if (nextBlock.Height > lastBlockHeight)
                    {
                        _ = P2PValidatorClient.BroadcastBlock(nextBlock, false);
                    }
                }
                else
                {
                    // Validation failed — reset _acceptedHeight so the correct block can try
                    Interlocked.CompareExchange(ref _acceptedHeight, currentAccepted, nextBlock.Height);
                    // The pin this broadcast earned above goes with it, or the gate would refuse every other block at
                    // the height. A pin from our own round's agreement is the commit path's to withdraw.
                    if (pinnedHere)
                        ReleaseRefusedCommitPin(nextBlock.Height, nextBlock.Hash, triedAtTip: true);
                }
            }
        }

        //7777
        private static async Task<string> TxMessage(string data, string? ipAddress = null)
        {
            // A peer's transaction: only validators check vBTC owner deposits against Electrum.
            using var electrumScope = VerifiedXCore.Bitcoin.Services.ElectrumCheckScope.Enter(VerifiedXCore.Bitcoin.Services.ElectrumCheckMode.PeerAdmission);
            var transaction = JsonConvert.DeserializeObject<Transaction>(data);
            var taken = false;
            if (transaction != null)
            {
                var ablList = Globals.ABL.ToList();
                if (ablList.Exists(x => x == transaction.FromAddress))
                {
                    return "TFVP";
                }

                var isTxStale = await TransactionData.IsTxTimestampStale(transaction);
                if (!isTxStale)
                {
                    var mempool = TransactionData.GetPool();

                    if (TransactionData.PoolHasMoreThan(mempool, 0))
                    {
                        var txFound = mempool.FindOne(x => x.Hash == transaction.Hash);
                        if (txFound == null)
                        {
                            var twSkipVerify = transaction.TransactionType == TransactionType.TKNZ_WD_OWNER ? true : false;
                            // Evidence refused for good costs the peer that relayed it (EvidenceAdmission).
                            using var evidenceVerdict = EvidenceAdmission.Watch();
                            var received = await TransactionData.AdmitReceived(transaction, mempool, twSkipVerify);
                            taken = received.Admitted;
                            if (!received.Verified) EvidenceAdmission.PenaliseRelayer(ipAddress, transaction, evidenceVerdict, "BlockcasterNode.TxMessage()");
                            if (received.Verified == true)
                            {
                                if (received.Admitted)
                                {
                                    // Copies can finish waiting together. Only one claims the next relay.
                                    var sent = Globals.TxLastBroadcastTime;
                                    var now = TimeUtil.GetTime();
                                    if (sent.TryGetValue(transaction.Hash, out var last)
                                        ? now - last > 30 && sent.TryUpdate(transaction.Hash, now, last)
                                        : sent.TryAdd(transaction.Hash, now))
                                        _ = Broadcast("7777", data, "SendTxToMempoolVals");
                                }
                                else
                                {
                                    VerifiedXCore.Privacy.MempoolNullifierTracker.ReleaseClaimsIfNotPooled(transaction.Hash); // verified but not pooled: claims nothing (round 32)
                                }
                            }

                        }
                        else
                        {
                            var isCraftedIntoBlock = await TransactionData.HasTxBeenCraftedIntoBlock(transaction);
                            if (isCraftedIntoBlock)
                            {
                                try
                                {
                                    mempool.DeleteManySafe(x => x.Hash == transaction.Hash);// tx has been crafted into block. Remove.
                                    TransactionData.ReleasePrivateMempoolNullifiersForTx(transaction.Hash);
                                }
                                catch (Exception ex)
                                {
                                    //delete failed
                                }
                            }
                            return "AIMP";
                        }
                    }
                    else
                    {
                        var twSkipVerify = transaction.TransactionType == TransactionType.TKNZ_WD_OWNER ? true : false;
                        // Evidence refused for good costs the peer that relayed it (EvidenceAdmission).
                        using var evidenceVerdict = EvidenceAdmission.Watch();
                        var received = await TransactionData.AdmitReceived(transaction, mempool, twSkipVerify);
                        taken = received.Admitted;
                        if (!received.Verified) EvidenceAdmission.PenaliseRelayer(ipAddress, transaction, evidenceVerdict, "BlockcasterNode.TxMessage()");
                        if (received.Verified == true)
                        {
                            if (received.Admitted)
                            {
                            }
                            else
                            {
                                VerifiedXCore.Privacy.MempoolNullifierTracker.ReleaseClaimsIfNotPooled(transaction.Hash); // verified but not pooled: claims nothing (round 32)
                            }
                        }
                    }
                }

            }
            return taken ? "ATMP" : "TFVP"; // as the hubs answer
        }

        //9999
        public static async Task FailedToConnect(string data)
        {

        }
        #endregion

        #region Broadcast
        public static async Task Broadcast(string messageType, string data, string method = "")
        {
            await HubContext.Clients.All.SendAsync("GetCasterMessage", messageType, data);

            if (method == "") return;

            if (!Globals.BlockCasterNodes.Any()) return;

            var valNodeList = Globals.BlockCasterNodes.Values.Where(x => x.IsConnected).ToList();

            if (valNodeList == null || valNodeList.Count() == 0) return;

            // Every caster is sent it at once, each with its own two seconds. Sent one after another, the first caster that
            // did not answer in time ended the relay there, and the casters after it were never sent the transaction.
            await Task.WhenAll(valNodeList.Select(async val =>
            {
                try
                {
                    using var source = new CancellationTokenSource(2000);
                    await val.Connection.InvokeCoreAsync(method, args: new object?[] { data }, source.Token);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Method Failure: {method} to {val.NodeIP} | {ex.Message}", "BlockcasterNode.Broadcast");
                }
            }));
        }

        #endregion

        #region Wait For Next Consensus Round
        private static async Task WaitForNextConsensusRound()
        {
            var CurrentTime = TimeUtil.GetMillisecondTime();
            var LastBlockTime = Globals.LastBlock.Timestamp;
            var TimeSinceLastBlock = CurrentTime - LastBlockTime;

            // If we're in the middle of a consensus round, wait for the next one
            if (TimeSinceLastBlock < Globals.BlockTime)
            {
                var waitTime = Globals.BlockTime - TimeSinceLastBlock + 1000; // Add 1 second buffer
                await Task.Delay((int)waitTime);
            }

            // CASTER-SYNC-FIX: Startup readiness barrier — ensure all casters are at same height before first round.
            // A3 FIX: barrier is no longer fail-open — retry with a hash re-sync between attempts,
            // then escalate to fork recovery instead of casting desynced.
            int readinessAttempts = 0;
            while (!await WaitForCasterReadiness())
            {
                readinessAttempts++;
                if (readinessAttempts >= 3)
                {
                    ConsoleWriterService.OutputValCaster("[ReadinessBarrier] Readiness failed 3x — triggering recovery instead of casting desynced.");
                    _ = ForkRecoveryUtility.RecoverAsync(Globals.LastBlock.Height, "CasterReadiness");
                    break;
                }
                await SyncBlockHashWithPeersAsync();
            }
        }

        /// <summary>
        /// Startup readiness barrier: queries peer casters to ensure a supermajority are online
        /// and at the same block height before allowing consensus to begin.
        /// This prevents a slow-booting caster from generating proofs independently and picking
        /// a different winner than its peers.
        /// </summary>
        /// <summary>
        /// A3: composes the existing sync helpers into a single "safe to cast" check.
        /// Returns true only when the readiness barrier reports a supermajority of casters
        /// online and height-matched after a height + tip-hash reconcile.
        /// </summary>
        private static async Task<bool> EnsureCasterSyncReadyAsync()
        {
            try
            {
                await SyncHeightWithPeersAsync();
                await SyncBlockHashWithPeersAsync();
                return await WaitForCasterReadiness();
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"EnsureCasterSyncReadyAsync error: {ex.Message}", "CasterFlow");
                return false;
            }
        }

        /// <summary>
        /// Wave 3: committee-aware caster view for quorum math. In the record era the membership
        /// record for the height governs BOTH the quorum size N and whose votes count; the
        /// BlockCasters bag only supplies connectivity (IPs). Legacy era: bag as-is — behavior
        /// unchanged until a genesis membership record is installed/adopted (Wave 6 auto-arm).
        /// </summary>
        internal static (List<Peers> Casters, int CommitteeCount) GetQuorumCasters(long height)
        {
            var bag = Globals.BlockCasters.ToList();
            var committee = CasterMembershipStore.GetCommitteeForHeight(height);
            // ONE-QUORUM (Sep 2026): the denominator comes from ConsensusQuorum so every gate — this
            // one, attestations, readiness — sees the identical N. Legacy era counts DISTINCT
            // addresses (phantom duplicate entries must not inflate the quorum).
            var denominator = ConsensusQuorum.DenominatorForHeight(height);
            if (committee == null)
                return (bag, denominator);
            var filtered = bag
                .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress) && committee.Contains(c.ValidatorAddress!))
                .ToList();
            return (filtered, denominator);
        }

        /// <summary>
        /// SPLIT-GUARD (legacy era only — the record era's committee replaces this): every quorum in
        /// the pre-record era was computed against this node's OWN BlockCasters bag. Two casters whose
        /// bags had shrunk to 3 entries could form a "majority" of 2 between themselves and commit a
        /// block the other three casters never agreed to — the local-quorum split-brain from the
        /// mainnet fork report, and the mechanism behind testnet 912,064. The denominator is now at
        /// least <see cref="CasterDiscoveryService.MaxCasters"/>, so a quorum is always a majority of
        /// the FULL pool (3 of 5): two disjoint majorities cannot exist, so two pools cannot both
        /// produce. Cost: fewer than 3 live, agreeing casters halts production instead of forking —
        /// eviction + promotion refills the pool from candidates, and seed bootstrap (exempt here,
        /// its 2-of-3 seed agreement is its own rule) covers a dead network. Pure, unit-tested.
        /// </summary>
        internal static int LegacyQuorumDenominator(int bagCount) => LegacyQuorumDenominator(bagCount, Globals.IsBootstrapMode);

        public static int LegacyQuorumDenominator(int bagCount, bool bootstrapMode)
            => bootstrapMode ? bagCount : Math.Max(bagCount, CasterDiscoveryService.MaxCasters);

        private static async Task<bool> WaitForCasterReadiness()
        {
            ConsoleWriterService.OutputValCaster("[ReadinessBarrier] Waiting for peer casters to be ready...");
            var sw = Stopwatch.StartNew();

            while (sw.ElapsedMilliseconds < READINESS_MAX_WAIT_MS)
            {
                // First, sync our height with peers in case we're behind
                await SyncHeightWithPeersAsync();

                var myHeight = Globals.LastBlock.Height;
                var (casters, committeeCount) = GetQuorumCasters(myHeight + 1);
                if (committeeCount <= 1)
                {
                    ConsoleWriterService.OutputValCaster("[ReadinessBarrier] Only 1 caster (self); proceeding.");
                    return true;
                }

                var requiredReady = ConsensusQuorum.Required(committeeCount); // ONE-QUORUM: majority of the committee
                int readyCount = 1; // count ourselves
                int matchingHeightCount = 1; // count ourselves

                var peerTasks = casters
                    .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress)
                    .Select(async caster =>
                    {
                        try
                        {
                            using var client = Globals.HttpClientFactory.CreateClient();
                            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                            var uri = $"http://{caster.PeerIP!.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/CasterReadyCheck/{myHeight}";
                            var resp = await client.GetAsync(uri, cts.Token);
                            if (resp.IsSuccessStatusCode)
                            {
                                var body = await resp.Content.ReadAsStringAsync();
                                if (!string.IsNullOrEmpty(body) && body != "0")
                                {
                                    var peerStatus = JsonConvert.DeserializeAnonymousType(body, new { Height = 0L, Ready = false, Address = "", RecordSeq = -1L });
                                    if (peerStatus != null)
                                    {
                                        // Wave 3: a peer with a newer membership record means we're stale — catch up.
                                        var localSeq = Services.CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1;
                                        if (peerStatus.RecordSeq > localSeq && Services.CasterMembershipStore.RecordEraActive)
                                        {
                                            var casterIp = caster.PeerIP!.Replace("::ffff:", "");
                                            _ = Services.CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { casterIp });
                                        }
                                        return (ready: peerStatus.Ready, height: peerStatus.Height);
                                    }
                                }
                            }
                        }
                        catch { }
                        return (ready: false, height: -1L);
                    })
                    .ToList();

                var results = await Task.WhenAll(peerTasks);
                foreach (var r in results)
                {
                    if (r.ready) readyCount++;
                    if (r.height == myHeight) matchingHeightCount++;
                }

                ConsoleWriterService.OutputValCaster($"[ReadinessBarrier] Ready: {readyCount}/{casters.Count}, Height-matched: {matchingHeightCount}/{casters.Count} (need {requiredReady})");

                if (readyCount >= requiredReady && matchingHeightCount >= requiredReady)
                {
                    ConsoleWriterService.OutputValCaster("[ReadinessBarrier] Supermajority of casters ready and height-synced. Starting consensus.");
                    return true;
                }

                await Task.Delay(READINESS_CHECK_INTERVAL_MS);
            }

            // A3 FIX: no longer fail-open. A caster that can't confirm a ready, height-matched
            // supermajority must not cast — the caller retries and escalates to recovery.
            ConsoleWriterService.OutputValCaster("[ReadinessBarrier] WARNING: Timed out waiting for peer readiness. NOT proceeding — will retry/escalate.");
            return false;
        }

        /// <summary>
        /// The most bytes read of a caster's answer to a winner vote or a proof set exchange; a longer answer is not read
        /// further. The answer carries one signed entry a committee member, at most <see cref="BoundedJson.CommitteeItems"/>
        /// as its shape is held to, and each entry a list of at most one address a validator
        /// (<see cref="BoundedJson.ValidatorItems"/>: a vote's exclusions, a commitment's proof addresses) beside a few fixed
        /// fields. An address is 34 characters, 37 bytes with its quotes and comma: 48 are allowed for each, 2 KiB for an
        /// entry's other fields and signature, and 1 KiB for the answer's own fields.
        /// </summary>
        internal static int MaxCommitteeExchangeReplyBytes =>
            (int)Math.Min(int.MaxValue - 1L, BoundedJson.CommitteeItems * ((long)BoundedJson.ValidatorItems * 48 + 2048) + 1024);

        /// <summary>
        /// CASTER-CONSENSUS-FIX: Mandatory winner agreement phase.
        /// After each caster independently picks a winner from its proof snapshot,
        /// exchange winner votes with all peer casters. Only proceed if a supermajority
        /// agrees on the same winner. This prevents the boot desync scenario where a slow
        /// caster picks a different winner than its peers.
        /// DETERMINISTIC-CONSENSUS: Includes deadlock safety net — after WINNER_AGREEMENT_DEADLOCK_THRESHOLD
        /// consecutive failures at the same height, uses deterministic tiebreaker (lowest VRF from all votes).
        /// Returns the agreed winner address, or null if no agreement was reached.
        /// </summary>
        internal static async Task<string?> ReachWinnerAgreementAsync(long height, string myChosenWinner)
        {
            // Wave 3: quorum N + eligible voters come from the membership committee when active.
            var (casters, committeeCount) = GetQuorumCasters(height);
            if (committeeCount <= 1)
                return myChosenWinner; // Only one caster, no agreement needed

            var requiredAgreement = ConsensusQuorum.Required(committeeCount); // ONE-QUORUM

            // VX-08: only committee members' signed votes count — relayed or first-hand.
            var committeeVoters = new HashSet<string>(casters.Where(c => !string.IsNullOrEmpty(c.ValidatorAddress)).Select(c => c.ValidatorAddress!), StringComparer.Ordinal);
            committeeVoters.Add(Globals.ValidatorAddress);
            bool IsCommitteeVoter(string a) => committeeVoters.Contains(a);

            // DETERMINISTIC-CONSENSUS: Check for deadlock safety net
            if (_winnerAgreementFailHeight == height)
            {
                _winnerAgreementFailCount++;
                // CONSENSUS-V2 (Fix #6): Use size-tiered threshold so 2-caster bootstrap
                // doesn't have to wait 5 rounds (~30s) to tiebreak.
                var winnerDeadlockThreshold = GetWinnerAgreementDeadlockThreshold(casters.Count);
                if (_winnerAgreementFailCount >= winnerDeadlockThreshold)
                {
                    // Deadlock detected! Use deterministic tiebreaker: sort all known votes lexicographically
                    // and pick the lowest winner address. All casters will converge on the same choice.
                    var allVotes = Globals.CasterWinnerVoteDict.TryGetValue(height, out var existingVotes)
                        ? existingVotes.Where(kv => IsCommitteeVoter(kv.Key)).Select(kv => kv.Value).Distinct().OrderBy(v => v, StringComparer.Ordinal).ToList()
                        : new List<string> { myChosenWinner };
                    var tiebreakWinner = allVotes.FirstOrDefault() ?? myChosenWinner;
                    CasterLogUtility.Log(
                        $"DEADLOCK-SAFETY: {_winnerAgreementFailCount} failures at height {height}. " +
                        $"Deterministic tiebreak → {tiebreakWinner} (from {allVotes.Count} candidates: [{string.Join(",", allVotes.Select(v => v[..Math.Min(8, v.Length)]))}])",
                        "AGREEMENT");
                    _winnerAgreementFailCount = 0;
                    _winnerAgreementFailHeight = -1;
                    return tiebreakWinner;
                }
            }
            else
            {
                _winnerAgreementFailHeight = height;
                _winnerAgreementFailCount = 1;
            }

            // Store our own vote — signed (VX-08), so peers can verify it and relay it verifiably.
            var myVote = WinnerVoteStore.CreateOwn(height, myChosenWinner);
            WinnerVoteStore.TryRecord(myVote, IsCommitteeVoter);
            var votesForHeight = Globals.CasterWinnerVoteDict.GetOrAdd(height, _ => new ConcurrentDictionary<string, string>());

            // Also store in CasterRoundDict so the endpoint can read it
            if (Globals.CasterRoundDict.TryGetValue(height, out var currentRound) && currentRound != null)
            {
                currentRound.Validator = myChosenWinner;
            }

            var sw = Stopwatch.StartNew();
            string? agreedWinner = null;

            while (sw.ElapsedMilliseconds < WINNER_AGREEMENT_TIMEOUT_MS)
            {
                // Exchange votes with all peer casters in parallel
                var peerTasks = casters
                    .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress)
                    .Select(async caster =>
                    {
                        try
                        {
                            var uri = $"http://{caster.PeerIP!.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/ExchangeWinnerVote";
                            var voteReq = new WinnerVoteRequest
                            {
                                BlockHeight = height,
                                VoterAddress = Globals.ValidatorAddress,
                                WinnerAddress = myChosenWinner,
                                ExcludedAddresses = myVote.ExcludedAddresses, // DETERMINISTIC-CONSENSUS: No local exclusions (removed WINNER-SKIP)
                                Sequence = myVote.Sequence,
                                Signature = myVote.Signature,
                            };
                            // Within 2 seconds, body included, and no more of it read than the committee's votes can be.
                            var body = await NodeHttp.PostForBoundedReplyAsync(uri, JsonConvert.SerializeObject(voteReq), MaxCommitteeExchangeReplyBytes, timeout: TimeSpan.FromSeconds(2));
                            if (body != null)
                            {
                                if (!string.IsNullOrEmpty(body) && body != "0")
                                {
                                    // Held to its shape before it is read: one vote a committee member, not thousands.
                                    var voteResp = Utilities.BoundedJson.Refusal(body, Utilities.BoundedJson.ValidatorApi, typeof(WinnerVoteExchangeResponse)) == null
                                        ? JsonConvert.DeserializeObject<WinnerVoteExchangeResponse>(body) : null;
                                    if (voteResp?.SignedVotes != null)
                                    {
                                        // VX-08: merge only votes for THIS round that carry their voter's
                                        // signature from a committee member (the peer's own and any it relays).
                                        // The unsigned voter→winner map used to be merged as-is.
                                        foreach (var v in voteResp.SignedVotes)
                                        {
                                            if (v != null && v.BlockHeight == height)
                                                WinnerVoteStore.TryRecord(v, IsCommitteeVoter, relayed: true);
                                        }
                                    }
                                }
                            }
                        }
                        catch { }
                    })
                    .ToList();

                await Task.WhenAll(peerTasks);

                // Check for supermajority agreement (committee voters only — VX-08)
                var voteGroups = votesForHeight.Where(kv => IsCommitteeVoter(kv.Key)).Select(kv => kv.Value)
                    .GroupBy(v => v)
                    .OrderByDescending(g => g.Count())
                    .ToList();

                if (voteGroups.Any())
                {
                    var best = voteGroups.First();
                    CasterLogUtility.Log($"WinnerAgreement: votes={votesForHeight.Count}/{casters.Count}, best={best.Key} count={best.Count()}, need={requiredAgreement}", "AGREEMENT");

                    if (best.Count() >= requiredAgreement)
                    {
                        agreedWinner = best.Key;
                        CasterLogUtility.Log($"WinnerAgreement: AGREED on {agreedWinner} ({best.Count()}/{casters.Count})", "AGREEMENT");
                        break;
                    }
                }

                await Task.Delay(500);
            }

            sw.Stop();

            if (agreedWinner != null)
            {
                // Reset failure tracking on success
                _winnerAgreementFailHeight = -1;
                _winnerAgreementFailCount = 0;
            }
            else
            {
                CasterLogUtility.Log($"WinnerAgreement: FAILED after {sw.ElapsedMilliseconds}ms (streak {_winnerAgreementFailCount}/{WINNER_AGREEMENT_DEADLOCK_THRESHOLD} at height {height}). Votes: {string.Join(", ", votesForHeight.Select(kv => $"{kv.Key[..Math.Min(8, kv.Key.Length)]}→{kv.Value[..Math.Min(8, kv.Value.Length)]}"))}", "AGREEMENT");
            }

            // Cleanup old vote entries
            var oldKeys = Globals.CasterWinnerVoteDict.Keys.Where(k => k < height - 10).ToList();
            foreach (var k in oldKeys)
                Globals.CasterWinnerVoteDict.TryRemove(k, out _);
            WinnerVoteStore.PruneBelow(height - 10);

            // DETERMINISTIC-CONSENSUS: Cleanup old excluded address entries
            var oldExclKeys = Globals.CasterExcludedAddressDict.Keys.Where(k => k < height - 10).ToList();
            foreach (var k in oldExclKeys)
                Globals.CasterExcludedAddressDict.TryRemove(k, out _);

            return agreedWinner;
        }

        #region CONSENSUS-V2 Fix #5 — Proof-set commitment exchange

        /// <summary>How long to wait for proof-set commitment supermajority before falling through.</summary>
        const int PROOF_SET_AGREEMENT_TIMEOUT_MS = 3000;

        /// <summary>
        /// CONSENSUS-V2 (Fix #5): Computes the canonical commitment hash over a sorted list
        /// of proof addresses. Lower-case hex SHA-256 of <c>"|".Join(addresses)</c>.
        /// Public+static so the controller endpoint and tests can re-compute it.
        /// </summary>
        public static string ComputeProofSetCommitmentHash(IEnumerable<string> sortedAddresses)
        {
            var joined = string.Join("|", sortedAddresses ?? Enumerable.Empty<string>());
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(joined));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        /// <summary>
        /// CONSENSUS-V2 (Fix #5): Builds a <see cref="ProofSetCommitment"/> from this caster's
        /// local proof set for the given height. Addresses are de-duplicated and sorted with
        /// <see cref="StringComparer.Ordinal"/> so every caster computes the same commitment
        /// when their proof inputs match.
        /// </summary>
        public static Models.ProofSetCommitment BuildLocalProofSetCommitment(long height, IEnumerable<Proof> proofs)
        {
            var sortedAddresses = (proofs ?? Enumerable.Empty<Proof>())
                .Where(p => p != null && p.BlockHeight == height && !string.IsNullOrEmpty(p.Address))
                .Select(p => p.Address!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(a => a, StringComparer.Ordinal)
                .ToList();
            return new Models.ProofSetCommitment
            {
                BlockHeight = height,
                CasterAddress = Globals.ValidatorAddress ?? "",
                ProofAddressesSorted = sortedAddresses,
                CommitmentHash = ComputeProofSetCommitmentHash(sortedAddresses),
            };
        }

        /// <summary>
        /// Pure: the validators contained in at least <paramref name="required"/> of the committed proof sets, sorted; null
        /// when fewer than <paramref name="required"/> sets were received.
        /// </summary>
        internal static List<string>? QuorumPresenceSet(IEnumerable<List<string>?> committedSets, int required)
        {
            var sets = committedSets.Where(x => x != null).Select(x => x!.ToHashSet(StringComparer.Ordinal)).ToList();
            if (required < 1 || sets.Count < required) return null;
            return sets.SelectMany(x => x)
                .GroupBy(a => a, StringComparer.Ordinal)
                .Where(g => g.Count() >= required)
                .Select(g => g.Key)
                .OrderBy(a => a, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// CONSENSUS-V2 (Fix #5): Reach supermajority agreement on the proof-set hash for a
        /// given block height. Each caster broadcasts its <see cref="ProofSetCommitment"/>;
        /// receivers tally by <see cref="ProofSetCommitment.CommitmentHash"/>. If a single
        /// hash group has supermajority count, we adopt that group's sorted address list as
        /// the canonical proof-address set. If no supermajority emerges before the timeout, the
        /// validators present in a quorum of the commitments (<see cref="QuorumPresenceSet"/>);
        /// with fewer commitments than a quorum, returns <see langword="null"/> and the caller falls
        /// back to local-snapshot semantics (so a Phase-2 regression cannot deadlock production).
        /// </summary>
        public static async Task<List<string>?> ReachProofSetAgreementAsync(
            long height,
            Models.ProofSetCommitment myCommitment)
        {
            if (myCommitment == null)
                return null;

            // Wave 3: quorum N + eligible voters come from the membership committee when active.
            var (casters, committeeCount) = GetQuorumCasters(height);
            if (committeeCount <= 1)
                return myCommitment.ProofAddressesSorted; // single caster — trivially in agreement

            var requiredAgreement = ConsensusQuorum.Required(committeeCount); // ONE-QUORUM

            // VX-16: only committee members' signed commitments count — first-hand or relayed.
            var committeeCasters = new HashSet<string>(casters.Where(c => !string.IsNullOrEmpty(c.ValidatorAddress)).Select(c => c.ValidatorAddress!), StringComparer.Ordinal);
            committeeCasters.Add(Globals.ValidatorAddress ?? "");
            bool IsCommitteeCaster(string a) => committeeCasters.Contains(a);

            // VX-16: our own commitment is signed (peers reject unsigned ones) and recorded through the store.
            myCommitment = ProofSetCommitmentStore.SignOwn(myCommitment);
            ProofSetCommitmentStore.TryRecord(myCommitment, IsCommitteeCaster);
            var commitsForHeight = Globals.CasterProofSetCommitDict
                .GetOrAdd(height, _ => new ConcurrentDictionary<string, Models.ProofSetCommitment>());

            var sw = Stopwatch.StartNew();
            // Cache hash → sorted address list so we don't have to track group-membership
            // separately when picking the winning hash.
            var hashToAddresses = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                [myCommitment.CommitmentHash] = myCommitment.ProofAddressesSorted ?? new List<string>()
            };

            string? winningHash = null;
            int winningCount = 0;

            while (sw.ElapsedMilliseconds < PROOF_SET_AGREEMENT_TIMEOUT_MS)
            {
                var peerTasks = casters
                    .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress)
                    .Select(async caster =>
                    {
                        try
                        {
                            var uri = $"http://{caster.PeerIP!.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/ExchangeProofSet";
                            // Within 2 seconds, body included, and no more of it read than the committee's commitments can be.
                            var body = await NodeHttp.PostForBoundedReplyAsync(uri, JsonConvert.SerializeObject(myCommitment), MaxCommitteeExchangeReplyBytes, timeout: TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                            if (string.IsNullOrEmpty(body) || body == "0") return;
                            // Held to its shape before it is read: one commitment a committee member, not thousands.
                            if (Utilities.BoundedJson.Refusal(body, Utilities.BoundedJson.ValidatorApi, typeof(Models.ProofSetExchangeResponse)) != null) return;
                            var psResp = JsonConvert.DeserializeObject<Models.ProofSetExchangeResponse>(body);
                            if (psResp?.Commitments == null) return;
                            foreach (var kv in psResp.Commitments)
                            {
                                if (kv.Value == null) continue;
                                if (kv.Value.BlockHeight != height) continue;
                                // VX-16: each relayed commitment must be signed by its own caster, who must be in the
                                // committee; hash re-verified inside. It used to be merged on the hash check alone.
                                ProofSetCommitmentStore.TryRecord(kv.Value, IsCommitteeCaster, relayed: true);
                            }
                        }
                        catch { /* best-effort */ }
                    })
                    .ToList();

                await Task.WhenAll(peerTasks).ConfigureAwait(false);

                hashToAddresses[myCommitment.CommitmentHash] = myCommitment.ProofAddressesSorted ?? new List<string>();
                // VX-16: tally committee members only (the store may also hold other accepted casters from the route).
                var committeeCommits = commitsForHeight.Where(kv => IsCommitteeCaster(kv.Key)).Select(kv => kv.Value).ToList();
                foreach (var c in committeeCommits)
                {
                    if (c == null || string.IsNullOrEmpty(c.CommitmentHash)) continue;
                    if (!hashToAddresses.ContainsKey(c.CommitmentHash))
                        hashToAddresses[c.CommitmentHash] = c.ProofAddressesSorted ?? new List<string>();
                }

                var byHash = committeeCommits
                    .Where(c => c != null && !string.IsNullOrEmpty(c.CommitmentHash))
                    .GroupBy(c => c.CommitmentHash, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count())
                    .ToList();

                if (byHash.Count > 0)
                {
                    var best = byHash.First();
                    winningHash = best.Key;
                    winningCount = best.Count();

                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] ProofSetAgreement: votes={commitsForHeight.Count}/{casters.Count} bestHash={winningHash[..Math.Min(10, winningHash.Length)]}… count={winningCount} need={requiredAgreement}",
                        "AGREEMENT");

                    if (winningCount >= requiredAgreement)
                        break;
                }

                await Task.Delay(250).ConfigureAwait(false);
            }

            // Cleanup older heights regardless of outcome.
            var oldKeys = Globals.CasterProofSetCommitDict.Keys.Where(k => k < height - 10).ToList();
            foreach (var k in oldKeys)
                Globals.CasterProofSetCommitDict.TryRemove(k, out _);

            if (winningHash == null || winningCount < requiredAgreement)
            {
                // SEAT-HEAL C.8 (Sep 30): with 3 of 5 members live every round needed unanimity, and validators
                // restarting in batches left each caster's proof set slightly different — no hash reached quorum, each
                // fell back to its own set, and they picked different winners. Instead take every validator that a
                // quorum of the received commitments contains: casters holding the same commitments reach the same set,
                // and no single caster can add or drop a validator.
                var presence = QuorumPresenceSet(
                    commitsForHeight.Where(kv => IsCommitteeCaster(kv.Key)).Select(kv => kv.Value?.ProofAddressesSorted),
                    requiredAgreement);
                if (presence != null && presence.Count > 0)
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] ProofSetAgreement: no single set reached quorum after {sw.ElapsedMilliseconds}ms — using the {presence.Count} validators present in ≥{requiredAgreement} of {commitsForHeight.Count} commitments.",
                        "AGREEMENT");
                    return presence;
                }
                CasterLogUtility.Log(
                    $"[CONSENSUS-V2] ProofSetAgreement: TIMEOUT after {sw.ElapsedMilliseconds}ms — no supermajority. " +
                    $"Falling back to local snapshot (votes={commitsForHeight.Count}, need={requiredAgreement}).",
                    "AGREEMENT");
                return null;
            }

            if (hashToAddresses.TryGetValue(winningHash, out var winningAddresses))
            {
                CasterLogUtility.Log(
                    $"[CONSENSUS-V2] ProofSetAgreement: AGREED hash={winningHash[..Math.Min(10, winningHash.Length)]}… size={winningAddresses.Count} ({winningCount}/{casters.Count})",
                    "AGREEMENT");
                return winningAddresses;
            }
            return null;
        }

        #endregion

        /// <summary>
        /// CONSENSUS-V2 (Fix #4): Periodic validator list sync between casters.
        /// Exchanges full <see cref="ValidatorListEntry"/> records (Address + IP + PublicKey + FirstSeenAtHeight + LastSeen)
        /// so peers can actually materialize a fully-formed <see cref="NetworkValidator"/> for any
        /// missing entry — not just identify gaps. Each merged entry is liveness-gated and version-checked
        /// before joining <see cref="Globals.NetworkValidators"/> as fully trusted.
        /// Public so the post-promotion path can trigger an out-of-band sync immediately after a successful
        /// caster promotion (Fix #4 also tightens cadence from 50→10 blocks for steady-state convergence).
        /// </summary>
        /// <summary>
        /// CONSENSUS-V2 (Fix #4): Maximum number of new validator entries this node will merge
        /// in a single sync round across ALL peer responses. Prevents an HTTP storm of liveness
        /// checks if a freshly-joined caster receives a 100-validator list from every peer at
        /// once. Excess entries are silently deferred to the next 10-block sync tick.
        /// </summary>
        const int VALIDATOR_LIST_SYNC_MERGE_CAP = 25;

        public static async Task SyncValidatorListsWithPeersAsync(long currentHeight, bool force = false)
        {
            if (!force && currentHeight - _lastValidatorListSyncHeight < VALIDATOR_LIST_SYNC_INTERVAL)
                return;

            _lastValidatorListSyncHeight = currentHeight;

            var casters = Globals.BlockCasters.ToList()
                .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress)
                .ToList();

            if (!casters.Any()) return;

            // Build full per-validator entries from our local registry — only IsFullyTrusted entries
            // with a non-empty IP, since those are the only ones a peer can usefully merge.
            var myEntries = Globals.NetworkValidators.Values
                .Where(v => v != null
                            && v.IsFullyTrusted
                            && !string.IsNullOrEmpty(v.Address)
                            && !string.IsNullOrEmpty(v.IPAddress))
                .Select(v => new ValidatorListEntry
                {
                    Address = v.Address,
                    IPAddress = v.IPAddress,
                    PublicKey = v.PublicKey ?? "",
                    FirstSeenAtHeight = v.FirstSeenAtHeight,
                    LastSeen = v.LastSeen
                })
                .ToList();

            CasterLogUtility.Log(
                $"VALLIST-SYNC: Starting sync at height {currentHeight} (force={force}). My trusted validators: {myEntries.Count} / total {Globals.NetworkValidators.Count}",
                "CONSENSUS");

            int totalMerged = 0;
            int totalRejected = 0;
            int totalDeferred = 0;
            int totalPending = 0;

            // VX-15: our request is signed (the receiver rejects unsigned lists); liveness checks this round are
            // bounded by one shared budget across all peers.
            long reqTimestamp;
            string reqSignature;
            try { (reqTimestamp, reqSignature) = ValidatorListExchange.SignOwn(myEntries); }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"VALLIST-SYNC: cannot sign validator list: {ex.Message}", "CONSENSUS");
                return;
            }
            var promotionBudget = new ValidatorListExchange.Budget(VALIDATOR_LIST_SYNC_MERGE_CAP);

            var syncTasks = casters.Select(async caster =>
            {
                try
                {
                    using var client = Globals.HttpClientFactory.CreateClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var uri = $"http://{caster.PeerIP!.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/ExchangeValidatorList";
                    var req = new ValidatorListExchangeRequest
                    {
                        BlockHeight = currentHeight,
                        CasterAddress = Globals.ValidatorAddress ?? "",
                        Validators = myEntries,
                        Timestamp = reqTimestamp,
                        Signature = reqSignature
                    };
                    using var content = new StringContent(
                        JsonConvert.SerializeObject(req),
                        Encoding.UTF8,
                        "application/json");
                    var resp = await client.PostAsync(uri, content, cts.Token);
                    if (!resp.IsSuccessStatusCode)
                        return;

                    var body = await resp.Content.ReadAsStringAsync();
                    if (string.IsNullOrEmpty(body) || body == "0")
                        return;

                    var listResp = JsonConvert.DeserializeObject<ValidatorListExchangeResponse>(body);
                    if (listResp?.Validators == null || listResp.Validators.Count == 0)
                        return;

                    // VX-15: same rules as the route. The response must be signed by the caster we asked; entries need a key
                    // that derives the address and the validator balance, and join only after distinct committee casters
                    // corroborate them and a liveness check passes. First-seen is local; the wire value is ignored.
                    var outcome = await ValidatorListExchange.MergeResponseAsync(listResp, caster.ValidatorAddress ?? "", promotionBudget);
                    int Count(ValidatorListExchange.OfferResult r) => outcome.TryGetValue(r, out var n) ? n : 0;
                    int peerMerged = Count(ValidatorListExchange.OfferResult.Promoted);
                    int peerRejected = Count(ValidatorListExchange.OfferResult.Rejected) + Count(ValidatorListExchange.OfferResult.Unreachable);
                    int peerDeferred = Count(ValidatorListExchange.OfferResult.Deferred);
                    Interlocked.Add(ref totalMerged, peerMerged);
                    Interlocked.Add(ref totalPending, Count(ValidatorListExchange.OfferResult.Pending));

                    if (peerMerged > 0 || peerRejected > 0 || peerDeferred > 0)
                        CasterLogUtility.Log(
                            $"VALLIST-SYNC: Peer {caster.PeerIP} → merged={peerMerged} rejected={peerRejected} deferred={peerDeferred} (peer reported {listResp.Validators.Count} entries)",
                            "CONSENSUS");

                    Interlocked.Add(ref totalRejected, peerRejected);
                    Interlocked.Add(ref totalDeferred, peerDeferred);
                }
                catch (Exception ex)
                {
                    CasterLogUtility.Log($"VALLIST-SYNC: Peer {caster.PeerIP} ERROR: {ex.Message}", "CONSENSUS");
                }
            }).ToList();

            await Task.WhenAll(syncTasks);

            if (totalDeferred > 0)
                CasterLogUtility.Log(
                    $"[CONSENSUS-V2] VALLIST-SYNC capped at {VALIDATOR_LIST_SYNC_MERGE_CAP}/{totalMerged + totalDeferred} merged this round — {totalDeferred} entries deferred to next round",
                    "CONSENSUS");

            CasterLogUtility.Log(
                $"VALLIST-SYNC: SUMMARY at height {currentHeight} → casters={casters.Count} merged={totalMerged} pending={totalPending} rejected={totalRejected} deferred={totalDeferred} myCount(after)={Globals.NetworkValidators.Count}",
                "CONSENSUS");
        }


        /// <summary>
        /// Publishes the supermajority-agreed block hash as soon as it is known so <see cref="ReceiveConfirmedBlock"/>
        /// can reject mismatched message-7 traffic before local commit completes. Cleared when agreement fails or a new attempt starts.
        /// </summary>
        private static void RegisterPendingCasterBlockHash(long height, string hash)
        {
            if (string.IsNullOrEmpty(hash)) return;
            while (true)
            {
                if (Globals.CasterApprovedBlockHashDict.TryGetValue(height, out var cur))
                {
                    if (cur == hash) break;
                    if (Globals.CasterApprovedBlockHashDict.TryUpdate(height, hash, cur)) break;
                }
                else if (Globals.CasterApprovedBlockHashDict.TryAdd(height, hash))
                    break;
            }
        }

        /// <summary>Whether <paramref name="hash"/> is spelled as a block hash is computed: 64 lowercase hex characters.</summary>
        internal static bool IsBlockHashSpelling(string? hash) =>
            hash != null && hash.Length == 64 && hash.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        private static void ClearPendingCasterBlockHash(long height)
        {
            Globals.CasterApprovedBlockHashDict.TryRemove(height, out _);
        }

        /// <summary>
        /// After an agreed block was validated at our tip and refused, its pin is withdrawn: left in place, the gossip gate
        /// refused every other block at that height until the next agreement, and the tip stayed wedged. Without the pin a
        /// block there still needs a majority attestation. A block not yet tried (we are behind and downloading) keeps its
        /// pin, which admits it when the download reaches it; a pin since replaced by another hash is left alone.
        /// </summary>
        internal static void ReleaseRefusedCommitPin(long height, string? hash, bool triedAtTip)
        {
            if (!triedAtTip || string.IsNullOrEmpty(hash))
                return;
            if (Globals.CasterApprovedBlockHashDict.TryRemove(new KeyValuePair<long, string>(height, hash)))
                CasterLogUtility.Log($"COMMIT-FAILED: h={height} agreed hash {hash[..Math.Min(16, hash.Length)]} withdrawn after validation refused it.", "ROUND");
        }

        /// <summary>
        /// Whether a candidate's failed check at <paramref name="height"/> is counted against it. One that failed only
        /// because the block it served is not on this node's tip, is stamped ahead of this node's clock, or starts the
        /// membership chain without a record this node holds, is not: the candidate answered, and the difference may be this node's.
        /// Nor is one passed over because it is on state probation, or for a bridge exit in its draft.
        /// </summary>
        internal static bool CountsAgainstCandidate(NetworkValidator? candidate, string? address, long height) =>
            candidate != null && !ProofUtility.NotTakenOnThisNodesAccount(address, height) && !ProofUtility.WasPassedOver(address);

        /// <summary>
        /// The candidate a round checks after those in <paramref name="excluded"/>, or null when none is left. Those passed over
        /// only for their state probation, or for a bridge exit in their draft, come back once there is no other, and are taken then: a round has a candidate as long
        /// as one node can serve a block.
        /// </summary>
        internal static async Task<Proof?> NextCandidateAsync(List<Proof> candidates, List<string> excluded)
        {
            var next = await ProofUtility.SortProofs(candidates.Where(x => !excluded.Contains(x.Address)).ToList());
            if (next != null) return next;
            var passedOver = ProofUtility.TakeThePassedOver();
            if (passedOver.Count == 0) return null;
            excluded.RemoveAll(passedOver.Contains);
            return await ProofUtility.SortProofs(candidates.Where(x => !excluded.Contains(x.Address)).ToList());
        }

        /// <summary>
        /// Whether <paramref name="block"/> is a copy of the block this caster's round holds at its height (the same hash)
        /// that is not the round's own. A block's hash covers neither its transactions' signatures nor its certificate, so
        /// such a copy can be refused where the round's block is taken: its refusal says nothing about the round's block,
        /// and does not withdraw the approval the round published for it.
        /// </summary>
        internal static bool RoundHoldsAnotherCopyOf(Block? block) =>
            block != null && Globals.CasterRoundDict.TryGetValue(block.Height, out var round) && round?.Block is { } own
            && own.Hash == block.Hash && !ReferenceEquals(own, block);

        /// <summary>The agreed winners this caster got no block from at one height: that height, and their addresses.</summary>
        private static (long Height, HashSet<string> Winners) _undeliveredWinners = (-1, new HashSet<string>(StringComparer.Ordinal));
        private static readonly object UndeliveredWinnersLock = new();

        /// <summary>
        /// The end of a round whose winner was agreed: the block's hash agreement, then its commit. A round that ends with
        /// no block from the agreed winner or from any caster, or with no hash agreement on the block it served, leaves the
        /// tip where it was, and the next round elected the same winner again, so the chain waited on it round after round.
        /// Such a winner is noted for this height (<see cref="NoteUndeliveredWinner"/>). A block refused at the commit is
        /// handled there: refused for its own contents, its producer is left out of the height's proofs; refused for a
        /// reason of this caster's own, its producer stays in.
        /// </summary>
        internal static async Task SettleAgreedRoundAsync(long height, string agreedWinner, string terminalWinner, Block? block, string producerIp)
        {
            if (block == null)
            {
                NoteUndeliveredWinner(height, agreedWinner, "no block from it or any caster");
                return;
            }
            // CASTER-SYNC-FIX: Block hash agreement phase — verify all casters have the same block
            CasterRoundAudit?.AddStep($"[BlockHashAgreement] Verifying block hash agreement with peer casters…", true);
            var agreedBlock = await VerifyBlockHashAgreementAsync(block, height, terminalWinner);
            if (agreedBlock != null)
            {
                var winnerCraftedLayout = terminalWinner == Globals.ValidatorAddress;
                await CommitCasterBlockPostAgreementAsync(agreedBlock, terminalWinner, producerIp, winnerCraftedLayout);
                // The round went on with another producer's block because the agreed winner served none of its own. When
                // that block is not taken either, the winner has still served nothing (noted only while the tip has not moved).
                if (!string.Equals(agreedBlock.Validator, agreedWinner, StringComparison.Ordinal))
                    NoteUndeliveredWinner(height, agreedWinner, "no block of its own, and the block taken in its place was not committed");
                return;
            }
            await OnBlockHashAgreementRoundRejectedAsync(height, terminalWinner);
            NoteUndeliveredWinner(height, agreedWinner, "no hash agreement on the block it served");
        }

        /// <summary>
        /// Notes that the casters agreed on <paramref name="agreedWinner"/> at <paramref name="height"/> and this caster got
        /// no block it could commit from it, so this caster does not take it as its candidate there again. Only while the
        /// tip has not moved: a block that arrived meanwhile ended the height. Held in memory and for this height only.
        /// </summary>
        internal static bool NoteUndeliveredWinner(long height, string? agreedWinner, string why)
        {
            if (string.IsNullOrEmpty(agreedWinner) || Globals.LastBlock.Height + 1 != height)
                return false;
            lock (UndeliveredWinnersLock)
            {
                if (_undeliveredWinners.Height != height)
                    _undeliveredWinners = (height, new HashSet<string>(StringComparer.Ordinal));
                _undeliveredWinners.Winners.Add(agreedWinner);
            }
            CasterLogUtility.Log($"UNDELIVERED: h={height} agreed winner {agreedWinner} is not this caster's candidate again at this height ({why}).", "ROUND");
            return true;
        }

        /// <summary>
        /// The proofs this caster picks its own candidate from at <paramref name="height"/>: without the agreed winners it got
        /// no block from there. Once the tip has moved past the height nothing is left out, and when leaving them out would
        /// leave no proof at all, nothing is left out either. Proof checks and the other casters' votes are not affected.
        /// </summary>
        internal static List<Proof> WithoutUndeliveredWinners(List<Proof> proofs, long height)
        {
            HashSet<string>? left;
            lock (UndeliveredWinnersLock)
                left = _undeliveredWinners.Height == height && Globals.LastBlock.Height + 1 == height && _undeliveredWinners.Winners.Count > 0
                    ? new HashSet<string>(_undeliveredWinners.Winners, StringComparer.Ordinal)
                    : null;
            if (left == null)
                return proofs;
            var kept = proofs.Where(p => p != null && (p.Address == null || !left.Contains(p.Address))).ToList();
            return kept.Count > 0 ? kept : proofs;
        }

        /// <summary>
        /// The winner this caster votes for in the winner agreement, from the casters' candidates: the one most of them name,
        /// then the lowest VRF, leaving out the agreed winners it got no block from at this height, and the producers it passed
        /// over this round for a bridge exit in their draft.
        /// </summary>
        internal static IGrouping<string, Proof>? ThisCastersVote(List<Proof> candidates, long height) =>
            ProofUtility.WithoutPassedOverForAnExit(WithoutUndeliveredWinners(candidates, height))
                .OrderBy(x => Math.Abs(x.VRFNumber))
                .GroupBy(x => x.Address)
                .OrderByDescending(x => x.Count())
                .ThenBy(x => x.Min(y => Math.Abs(y.VRFNumber)))
                .FirstOrDefault();

        /// <summary>Test hook: forget the noted winners, as a restart does.</summary>
        internal static void ForgetUndeliveredWinners()
        {
            lock (UndeliveredWinnersLock)
                _undeliveredWinners = (-1, new HashSet<string>(StringComparer.Ordinal));
        }

        /// <summary>
        /// After an agreed block was validated at our tip and refused for a fault in its own contents (a transaction, its
        /// reward, its version, its VRF proof, a cap), its producer gets no proof at that height: elected again, it served
        /// the same block every round and the chain stayed at the height. Every caster that tried the block at the same tip
        /// refuses it for the same fault, so they leave out the same producer and the next round elects the next one. A
        /// refusal that depends on the caster (a certificate, a membership record, its own tip or clock) leaves the producer
        /// in, and so does a refusal of a copy that did not come from the producer itself; the exclusion ends with the height.
        /// </summary>
        internal static bool ExcludeProducerOfRefusedBlock(Block block, bool triedAtTip)
        {
            var (height, hash, producer) = (block.Height, block.Hash, block.Validator);
            // Only the copy the producer served this node: what it signs does not cover the transactions themselves, so a
            // copy that came through a peer may carry a fault the producer never made.
            // The copy refused, not the copy agreed: a relayed copy with the same hash staged first may be the one judged.
            if (!triedAtTip || string.IsNullOrEmpty(producer) || !BlockValidatorService.WasRefusedForItsContents(height, hash)
                || !ProofUtility.WasServedByItsProducer(hash, height, BlockValidatorService.RefusedCopyFingerprint(height, hash)))
                return false;
            ProofUtility.ExcludeProducerAtHeight(producer, height);
            CasterLogUtility.Log($"COMMIT-FAILED: h={height} producer {producer} left out of this height's election: its block was refused for a fault in its own contents.", "ROUND");
            return true;
        }

        /// <summary>
        /// MAJORITY-ADOPT decision (pure, tested): a block returned by a peer caster for the round's
        /// height that was produced by someone OTHER than the agreed winner is adoptable only when it
        /// extends our tip and carries a valid quorum certificate. Same-producer blocks are the
        /// normal path and are handled by the caller.
        /// </summary>
        internal static bool IsAdoptableMajorityBlock(Block? candidate, long expectedHeight, string? tipHash, string? agreedWinner, Func<Block, bool> hasValidCertificate)
        {
            if (candidate == null || candidate.Height != expectedHeight)
                return false;
            if (string.IsNullOrEmpty(candidate.Hash) || string.IsNullOrEmpty(candidate.Validator))
                return false;
            if (candidate.Validator == agreedWinner)
                return false;
            if (string.IsNullOrEmpty(tipHash) || candidate.PrevHash != tipHash)
                return false;
            return hasValidCertificate(candidate);
        }

        /// <summary>
        /// GOSSIP-GATE (Sep 2026): admission rule for a LIVE tip+1 block that reaches a caster by any
        /// path other than message 7 (P2P "blk" gossip, the caster hub's ReceiveBlockVal). Those paths
        /// used to drop the block straight into BlockDict → ValidateBlocks, where the caster gate refused
        /// it with CASTER-HASH-PENDING because nothing had registered a hash. Applies the same rule as
        /// message-7 cases 1–4: an existing agreed hash must match, otherwise a majority attestation
        /// quorum for this exact block is required, and on success the hash is registered so the
        /// validator gate sees it as agreed. Non-casters and non-live heights are always admitted
        /// (the download / gap paths own those).
        /// </summary>
        /// <summary>Pins this gate registered for a gossiped block (height → hash), so a refused staging can withdraw them.</summary>
        private static readonly ConcurrentDictionary<long, string> _gossipPins = new();
        internal static int GossipPinCount => _gossipPins.Count;

        /// <summary>
        /// Stages an admitted gossip block (pre-checks, then the capped staging). When staging refuses it and no copy of it
        /// is staged, the pin the gossip gate registered for it is withdrawn: it was set before the block was known to
        /// reach validation, so a block refused by the staging cap left the gate refusing every other block at the height
        /// until the next agreement. A pin from our own round's agreement is left alone.
        /// </summary>
        /// <summary>Registers the hash of an attested gossip block as the agreed one, remembered as the gossip gate's.</summary>
        internal static void RegisterGossipPin(long height, string hash)
        {
            RegisterPendingCasterBlockHash(height, hash);
            _gossipPins[height] = hash;
            // A pin is taken back only for its own height, so one whose block was committed stayed for good.
            foreach (var behind in _gossipPins.Keys.Where(h => h < height - RequestBlockCache.KeptBehindTip).ToList())
                _gossipPins.TryRemove(behind, out _);
        }

        internal static bool StageGossipOrWithdrawPin(Block block, string sourceIp)
        {
            if (BlockStaging.PassesGossipPreChecks(block, out _) && BlockStaging.TryStageGossip(block, sourceIp))
                return true;
            if (string.IsNullOrEmpty(block.Hash) || BlockStaging.IsStaged(block))
                return false;
            // Nor is the approval of this caster's own round withdrawn for a copy of its block that was not staged.
            if (RoundHoldsAnotherCopyOf(block))
                return false;
            // Nor while a block is judged: it can be the one the pin names, and validation asks for its pin.
            if (BlockValidatorService.JudgingABlock)
                return false;
            if (_gossipPins.TryRemove(new KeyValuePair<long, string>(block.Height, block.Hash))
                && Globals.CasterApprovedBlockHashDict.TryRemove(new KeyValuePair<long, string>(block.Height, block.Hash)))
                CasterLogUtility.Log($"GOSSIP-GATE: h={block.Height} pin {block.Hash[..Math.Min(16, block.Hash.Length)]} withdrawn — the block was not staged.", "GOSSIP-GATE");
            return false;
        }

        internal static async Task<bool> TryAdmitLiveBlockAsCasterAsync(Block? block, string source)
        {
            if (block == null || !Globals.IsBlockCaster)
                return true;
            var tip = Globals.LastBlock.Height;
            if (block.Height != tip + 1)
                return true;

            var shortHash = block.Hash?[..Math.Min(16, block.Hash?.Length ?? 0)];
            if (Globals.CasterApprovedBlockHashDict.TryGetValue(block.Height, out var agreed) && !string.IsNullOrEmpty(agreed))
            {
                var matches = string.Equals(agreed, block.Hash, StringComparison.Ordinal);
                if (!matches)
                    CasterLogUtility.Log($"GOSSIP-GATE REJECT (hash mismatch): h={block.Height} hash={shortHash} by {block.Validator} from {source} — agreed hash is {agreed[..Math.Min(16, agreed.Length)]}.", "GOSSIP-GATE");
                return matches;
            }

            var hasRoundEntry = Globals.CasterRoundDict.ContainsKey(block.Height);
            // Its hash is registered as the agreed one below: only for a block that is exactly that hash.
            if (block.GetBlockHash() != block.Hash)
            {
                CasterLogUtility.Log($"GOSSIP-GATE REFUSE: h={block.Height} hash={shortHash} from {source} — the block is not its own hash.", "GOSSIP-GATE");
                return false;
            }
            var attested = await ConsensusCertificateHelper.TryGetMajorityAttestationsAsync(block);
            if (attested)
            {
                RegisterGossipPin(block.Height, block.Hash!);
                CasterLogUtility.Log($"GOSSIP-GATE ADMIT (attested): h={block.Height} hash={shortHash} by {block.Validator} from {source} — majority attestations verified; hash registered. roundEntry={hasRoundEntry}.", "GOSSIP-GATE");
                return true;
            }

            CasterLogUtility.Log($"GOSSIP-GATE REFUSE: h={block.Height} hash={shortHash} by {block.Validator} from {source} — no agreed hash and no majority attestation quorum. roundEntry={hasRoundEntry}. Our round / download path will resolve.", "GOSSIP-GATE");
            return false;
        }

        /// <summary>
        /// Persists agreed hash for <see cref="ReceiveConfirmedBlock"/> validation, updates <see cref="Globals.CasterRoundDict"/>,
        /// then applies the same chain/broadcast sequencing as the pre-fix paths (winner vs peer-fetch layouts differ).
        /// Must run only after successful multi-caster hash agreement.
        /// </summary>
        /// <summary>Commits a block signed before the casters stopped, once its certificate is gathered (<see cref="HeldClaimResolver"/>).</summary>
        internal static Task CommitHeldBlockAsync(Block block) => CommitCasterBlockPostAgreementAsync(block, block.Validator, "held-claim", false);

        /// <summary>The height this caster's rounds are at and how many it has started there.</summary>
        private static (long Height, int Count) _roundsAt = (-1, 0);

        /// <summary>
        /// Whether this caster looks at what the casters signed at the height before its round: when it holds a claim there
        /// from before its restart, or from its third round there on.
        /// </summary>
        internal static bool LooksAtHeldClaims(long height)
        {
            _roundsAt = _roundsAt.Height == height ? (height, _roundsAt.Count + 1) : (height, 1);
            return AttestationGuard.ClaimedBeforeStart(height) || _roundsAt.Count >= 3;
        }

        private static async Task CommitCasterBlockPostAgreementAsync(Block block, string terminalWinner, string producerIp, bool winnerCraftedLayout)
        {
            if (block == null || string.IsNullOrEmpty(producerIp))
                return;
            if (block.GetBlockHash() != block.Hash) // registered as the approval below
            {
                // Not adopted: an approval already published for this hash (by the agreement) is withdrawn, not left to hold out the real block.
                if (Globals.CasterApprovedBlockHashDict.TryGetValue(block.Height, out var published) && published == block.Hash)
                    ClearPendingCasterBlockHash(block.Height);
                return;
            }

            while (true)
            {
                if (Globals.CasterApprovedBlockHashDict.TryGetValue(block.Height, out var cur))
                {
                    if (cur == block.Hash)
                        break;
                    if (Globals.CasterApprovedBlockHashDict.TryUpdate(block.Height, block.Hash, cur))
                        break;
                }
                else if (Globals.CasterApprovedBlockHashDict.TryAdd(block.Height, block.Hash))
                    break;
            }

            if (Globals.CasterRoundDict.TryGetValue(block.Height, out var round))
            {
                var compareRound = round;
                round.Block = block;
                round.Validator = terminalWinner;
                Globals.CasterRoundDict.TryUpdate(block.Height, round, compareRound);
            }

            // CERT-FIX(1): attach the quorum certificate BEFORE the local commit runs.
            // Without this, ValidateBlocks() below rejected our own agreed block 100% of the
            // time at enforced heights (cert gate in BlockValidatorService) and the node
            // silently depended on a peer's message-7 broadcast to advance. All casters enter
            // this path near-simultaneously post-agreement; each self-attests + pushes, so the
            // majority quorum forms in well under a second on a healthy round. Gated on
            // CertEnforceHeight → zero behavior change on unarmed chains. On attach failure we
            // fall through unchanged: ValidateBlocks rejects exactly as before and the
            // peer-broadcast fallback still applies — the verifier remains the enforcement
            // point. The cert is NOT part of the block hash, so mutating the block here cannot
            // break the already-registered agreed hash. Short poll budget: the broadcast-side
            // attach below retries with the full budget anyway.
            if (block.Height >= Globals.CertEnforceHeight && Globals.LastBlock.Height + 1 == block.Height)
            {
                var certAttached = await ConsensusCertificateHelper.TryAttachCertificateAsync(block, terminalWinner, maxPollRounds: 4);
                if (!certAttached)
                    CasterLogUtility.Log($"CERT: pre-commit attach failed at height {block.Height} — falling through to reject/peer-broadcast path.", "CERT");
            }

            var nextHeight = Globals.LastBlock.Height + 1;
            var currentHeight = block.Height;

            // The agreed block is always the one staged for this height. This used to stage only when nothing was
            // queued for the height yet — so a peer's block the download loop had queued (mainnet fork at 7,414,815: a
            // block from a rejected round) was validated instead, and the agreed block was never staged.
            DropOtherCandidates(currentHeight, block.Hash);
            // And as this copy: one with the same hash that reached staging another way is not the one judged in its place.
            BlockStaging.StageAgreed(block, producerIp);
            if (nextHeight == currentHeight)
                await BlockValidatorService.ValidateBlocks();
            if (nextHeight < currentHeight)
                await BlockDownloadService.GetAllBlocks();

            // CERT-FIX(2): unified broadcast. The old winnerCraftedLayout branch was dead code —
            // its outer `currentHeight < nextHeight` contradicted every inner condition — so a
            // winner-crafted commit never broadcast its block and the chain relied on the
            // peer-fetch-layout casters. Both layouts now broadcast when this block was the next
            // expected one. Receivers dedupe via the _acceptedHeight CAS claim and LastBlock
            // height checks in ReceiveConfirmedBlock; BroadcastConsensusBlockAsync still enforces
            // HOLD-UNTIL-QUORUM (its attach short-circuits when the cert is already at quorum).
            if (nextHeight == currentHeight)
            {
                if (winnerCraftedLayout)
                    CasterRoundAudit?.AddStep($"Block found. Broadcasting.", true);
                await BroadcastConsensusBlockAsync(block, terminalWinner);
            }

            // CERT-FIX(3): refresh the desync stall clock on successful LOCAL commit.
            // _lastBlockAcceptedTick was previously refreshed only in ReceiveConfirmedBlock —
            // which ran every round precisely BECAUSE the local commit always failed. Once local
            // commits succeed, message-7 arrivals early-return; without this refresh the tick
            // goes stale on any caster that commits first, and 45s later a racing message-7
            // would fire TriggerDesyncReconcile (escalating to full fork recovery after 2
            // attempts) on a perfectly healthy chain.
            if (Globals.LastBlock.Height >= currentHeight)
            {
                Interlocked.Exchange(ref _lastBlockAcceptedTick, Environment.TickCount64);
                Interlocked.Exchange(ref _desyncReconcileAttempts, 0);
            }

            // COMMIT-VERIFY (Sep 2026, testnet 975,533): the resets below used to run unconditionally.
            // For 16 hours every round agreed on a block that ValidateBlock then silently rejected
            // (PREVHASH mismatch) — and because the counters were cleared anyway, STALL-HEAL never
            // fired and the caster log read as 16 hours of clean commits. Only a commit that actually
            // advanced the tip may clear the failure state; anything else is a round failure.
            if (Globals.LastBlock.Height < currentHeight)
            {
                CasterLogUtility.Log(
                    $"COMMIT-FAILED: h={currentHeight} agreed and staged but NOT adopted — tip still {Globals.LastBlock.Height} " +
                    $"hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}. Failure counters stay armed.",
                    "ROUND");
                ProofUtility.TrackRoundFailure(currentHeight);
                ReleaseRefusedCommitPin(currentHeight, block.Hash, triedAtTip: nextHeight == currentHeight);
                ExcludeProducerOfRefusedBlock(block, triedAtTip: nextHeight == currentHeight);
                return;
            }

            _consecutiveBlockHashAgreementFailures = 0;
            _consecutiveMajorityBlockFetchFailures = 0;
            // STALL-HEAL: Reset stall tracking on successful block commit
            ProofUtility.ResetStallTracking();
            // ROUND-SYNC-FIX: Reset timing after local block commit so this caster's
            // next round starts from the same baseline as peers who receive the broadcast.
            ResetRoundTiming(block.Height);

            Interlocked.Exchange(ref _casterConsensusHalted, 0);
        }

        /// <summary>
        /// When this node is the round's winner: the block it crafted for the height is the copy its producer (this node)
        /// served, so a refusal of that copy counts against it here as it does on the casters that fetched it from it.
        /// </summary>
        internal static void NoteOwnCraftedBlock(long height)
        {
            if (Globals.NextValidatorBlock is { } crafted && crafted.Height == height)
                ProofUtility.NoteServedByProducer(crafted);
        }

        /// <summary>A block-hash vote counts for this round only when the block was produced by the round's agreed winner.</summary>
        internal static bool IsVoteForWinner(string? producer, string? terminalWinner) =>
            string.IsNullOrEmpty(terminalWinner) || string.Equals(producer, terminalWinner, StringComparison.Ordinal);

        /// <summary>Removes every queued candidate for the height except the agreed block.</summary>
        internal static void DropOtherCandidates(long height, string? agreedHash)
        {
            if (!string.IsNullOrEmpty(agreedHash))
                BlockStaging.KeepOnly(height, agreedHash);
        }

        /// <summary>
        /// Drops this caster's draft block for a height that is not committed yet. A draft from an earlier, failed round
        /// at the same height used to stay in CasterRoundDict, where GetBlockHash (agreement votes) and GetBlock served it
        /// to peers as if it were current.
        /// </summary>
        internal static void ClearStaleRoundDraft(long height)
        {
            if (height > Globals.LastBlock.Height && Globals.CasterRoundDict.TryGetValue(height, out var round) && round != null)
                round.Block = null;
        }

        private static async Task OnBlockHashAgreementRoundRejectedAsync(long height, string? terminalWinner)
        {
            ClearPendingCasterBlockHash(height);
            ClearStaleRoundDraft(height);
            _consecutiveBlockHashAgreementFailures++;
            CasterLogUtility.Log($"BlockHashAgreement: round rejected at height {height} (streak {_consecutiveBlockHashAgreementFailures}).", "AGREEMENT");

            if (Globals.LastBlock.Height >= height)
            {
                CasterLogUtility.Log($"BlockHashAgreement: safety-net — tip already at ≥{height}; reconciling with peers.", "AGREEMENT");
                await SyncBlockHashWithPeersAsync();
                await SyncHeightWithPeersAsync();
                try { await BlockDownloadService.GetAllBlocks(); } catch { }
            }

            // CONSENSUS-V2 (Fix #6): Size-tiered threshold (2 casters → reconcile after 2 fails).
            var blockHashReconcileThreshold = GetBlockHashAgreementReconcileThreshold(Globals.BlockCasters.Count);
            if (_consecutiveBlockHashAgreementFailures >= blockHashReconcileThreshold)
            {
                _consecutiveBlockHashAgreementFailures = 0;
                CasterRoundAudit?.AddStep($"[BlockHashAgreement] {BLOCK_HASH_AGREEMENT_RECONCILE_THRESHOLD}+ consecutive failures — forced chain reconciliation.", false);
                await SyncBlockHashWithPeersAsync();
                await SyncHeightWithPeersAsync();
                try { await BlockDownloadService.GetAllBlocks(); } catch { }
            }
        }

        /// <summary>
        /// FORK-RECOVERY: Self-healing mechanism for nodes stuck on a minority-fork block.
        /// When a node has been stuck at the same height for FORK_RECOVERY_THRESHOLD rounds
        /// (and BlockHashSync has already failed), this method:
        /// 1. Self-demotes from caster pool temporarily
        /// 2. Rolls back the bad block using BlockRollbackUtility
        /// 3. Re-downloads the correct block from peers
        /// 4. Resets all failure counters
        /// 5. Returns to normal consensus participation
        /// This requires NO human intervention — the node heals itself automatically.
        /// </summary>
        private static async Task ForkRecoveryAsync(long stuckHeight)
        {
            if (ForkRecoveryUtility.OutvotedRefusal() is { } outvoted)
            {
                ForkRecoveryUtility.LogCertifiedTipRefusal("CasterSelfHeal", outvoted);
                return;
            }

            var certifiedTip = ForkRecoveryUtility.CertifiedTipRefusal(Globals.LastBlock);
            if (certifiedTip != null)
            {
                ForkRecoveryUtility.LogCertifiedTipRefusal("CasterSelfHeal", certifiedTip);
                return;
            }

            // Prevent concurrent recovery attempts
            if (Interlocked.CompareExchange(ref _forkRecoveryInProgress, 1, 0) != 0)
                return;

            var holdsRecovery = false;
            try
            {
                // One rollback writer at a time. A desync reconcile, a readiness recovery or a fork-correction reorg on
                // this node holds the same interlock; two writers that each read the tip before either removed it
                // reversed its transactions twice in state (a payment refunded twice). This self-heal stands down for the
                // round and the next stuck round tries again. It holds the interlock for its rollback only: block
                // validation drops blocks while a recovery holds it outside a download phase, so the resync below runs
                // without it, as before.
                if (!ForkRecoveryUtility.TryEnterRecovery())
                {
                    CasterLogUtility.Log($"FORK-RECOVERY: another recovery or reorg is running at height {stuckHeight}; this self-heal stands down.", "FORK-RECOVERY");
                    return;
                }
                holdsRecovery = true;

                // The rollback below removes the tip: not when that crosses a ratified election record. Read once a
                // block validation already under way has committed what it will.
                if (!await ForkRecoveryUtility.DrainValidationAsync())
                {
                    ForkRecoveryUtility.LogCertifiedTipRefusal("CasterSelfHeal", "a block validation under way did not finish; nothing is rolled back");
                    return;
                }
                var crossing = ForkRecoveryUtility.ElectionCrossingRefusal(Globals.LastBlock.Height, 1);
                if (crossing != null)
                {
                    ForkRecoveryUtility.LogCertifiedTipRefusal("CasterSelfHeal", crossing);
                    return;
                }

                CasterLogUtility.Log(
                    $"FORK-RECOVERY: Initiating self-heal at height {stuckHeight}. " +
                    $"Stuck for {_forkStuckRounds} rounds. Hash sync failed {_hashSyncFailCount} times.",
                    "FORK-RECOVERY");
                ConsoleWriterService.OutputValCaster(
                    $"[FORK-RECOVERY] Detected {_forkStuckRounds} rounds stuck at height {stuckHeight}. " +
                    $"Initiating automatic rollback + resync...");

                // Step 1: Halt consensus so we don't keep poisoning the network
                Interlocked.Exchange(ref _casterConsensusHalted, 1);

                // Step 2: Roll back the bad block using fast incremental path
                CasterLogUtility.Log($"FORK-RECOVERY: Rolling back 1 block from height {stuckHeight} (fast path)...", "FORK-RECOVERY");
                var preRecoveryHash = Globals.LastBlock.Hash;
                bool rollbackResult;
                try { rollbackResult = await BlockRollbackUtility.RollbackBlocksFast(1); }
                finally
                {
                    ForkRecoveryUtility.ExitRecovery();
                    holdsRecovery = false;
                }
                if (rollbackResult)
                {
                    ForkRecoveryUtility.DropApprovalOfRolledBack(stuckHeight, preRecoveryHash);
                    CasterLogUtility.Log(
                        $"FORK-RECOVERY: Rollback succeeded. New lastBlock height={Globals.LastBlock.Height} hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}",
                        "FORK-RECOVERY");
                }
                else
                {
                    CasterLogUtility.Log($"FORK-RECOVERY: Rollback returned false — chain may need deeper repair.", "FORK-RECOVERY");
                }

                // Step 3: Sync height with peers and download the correct block
                CasterLogUtility.Log($"FORK-RECOVERY: Syncing height with peers...", "FORK-RECOVERY");
                await SyncHeightWithPeersAsync(approveCertifiedAt: stuckHeight);

                CasterLogUtility.Log($"FORK-RECOVERY: Downloading blocks from peers...", "FORK-RECOVERY");
                try { await BlockDownloadService.GetAllBlocks(); } catch { }

                // Step 4: Verify the chain hash now matches peers
                CasterLogUtility.Log($"FORK-RECOVERY: Verifying chain hash after resync...", "FORK-RECOVERY");
                await SyncBlockHashWithPeersAsync();

                // Step 5: Reset ALL failure counters
                _hashSyncFailHeight = -1;
                _hashSyncFailCount = 0;
                _forkStuckHeight = -1;
                _forkStuckRounds = 0;
                _consecutiveBlockHashAgreementFailures = 0;
                _consecutiveMajorityBlockFetchFailures = 0;
                _winnerFetchFailures.Clear();
                _winnerCumulativeFailures.Clear();
                _winnerAgreementFailHeight = -1;
                _winnerAgreementFailCount = 0;

                // Step 6: Reset timing references so consensus restarts cleanly
                ResetRoundTiming(Globals.LastBlock.Height, force: true);

                // Step 7: Clear the halt flag so consensus resumes
                Interlocked.Exchange(ref _casterConsensusHalted, 0);

                // Clear proof generation cache so stale data doesn't persist
                ProofUtility.ClearProofGenerationCache();

                CasterLogUtility.Log(
                    $"FORK-RECOVERY: Self-heal COMPLETE. New lastBlock height={Globals.LastBlock.Height} " +
                    $"hash={Globals.LastBlock.Hash?[..Math.Min(16, Globals.LastBlock.Hash?.Length ?? 0)]}. " +
                    $"Resuming normal consensus.",
                    "FORK-RECOVERY");
                ConsoleWriterService.OutputValCaster(
                    $"[FORK-RECOVERY] Self-heal complete. Now at height {Globals.LastBlock.Height}. Resuming consensus.");
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"FORK-RECOVERY: Exception during recovery: {ex.Message}", "FORK-RECOVERY");
                // Even on failure, reset the halt flag so the node doesn't stay permanently halted
                Interlocked.Exchange(ref _casterConsensusHalted, 0);
            }
            finally
            {
                if (holdsRecovery) ForkRecoveryUtility.ExitRecovery();
                Interlocked.Exchange(ref _forkRecoveryInProgress, 0);
            }
        }

        private static async Task HaltConsensusForFetchFailuresAndReconcileAsync()
        {
            if (Interlocked.Exchange(ref _casterConsensusHalted, 1) != 0)
                return;
            CasterRoundAudit?.AddStep($"[BlockFetch] Majority block fetch failures ≥{BLOCK_FETCH_FAIL_HALT_THRESHOLD} — halting caster commit path and reconciling.", false);
            ConsoleWriterService.OutputValCaster($"[CasterConsensus] Halted due to repeated majority block fetch failures; syncing with peers.");
            await SyncBlockHashWithPeersAsync();
            await SyncHeightWithPeersAsync();
            try { await BlockDownloadService.GetAllBlocks(); } catch { }
            // Leave _casterConsensusHalted == 1 until the next casting round clears it after sync (see StartCastingRounds).
        }

        /// <summary>
        /// Block hash agreement phase: after fetching/crafting a block, exchange hashes with peer casters
        /// to ensure all casters have the SAME block before committing.
        /// Returns the agreed-upon block, or null if agreement could not be reached.
        /// </summary>
        private static async Task<Block?> VerifyBlockHashAgreementAsync(Block block, long height, string terminalWinner)
        {
            // The draft's hash is published and voted on as the round's approval: only for a block that is exactly that hash.
            if (block == null || block.GetBlockHash() != block.Hash)
            {
                CasterLogUtility.Log($"HASH-AGREEMENT: the draft at {height} from {terminalWinner} is not its own hash; no agreement.", "CONSENSUS");
                return null;
            }
            // Wave 3: quorum N + eligible voters come from the membership committee when active.
            var (casters, committeeCount) = GetQuorumCasters(height);
            if (committeeCount <= 1)
            {
                // Single caster: still publish expected hash before commit so ReceiveConfirmedBlock cannot accept a different next block first.
                if (block != null && !string.IsNullOrEmpty(block.Hash))
                    RegisterPendingCasterBlockHash(height, block.Hash);
                return block;
            }

            // New multi-caster attempt for this height — drop any stale pending hash from a prior failed round.
            ClearPendingCasterBlockHash(height);

            // ONE-QUORUM: identical to the attestation requirement for this height, by construction.
            var requiredAgreement = ConsensusQuorum.Required(committeeCount);
            var myHash = block.Hash;
            int agreementCount = 1; // count ourselves
            string? majorityHash = null;
            var hashVotes = new Dictionary<string, int> { { myHash, 1 } };
            var hashToSource = new Dictionary<string, string>(); // hash -> peer IP for fetching

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < BLOCK_HASH_AGREEMENT_TIMEOUT_MS)
            {
                var peerTasks = casters
                    .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress)
                    .Select(async caster =>
                    {
                        try
                        {
                            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                            var uri = $"http://{caster.PeerIP!.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/GetBlockHash/{height}";
                            // A vote is a hash and a few fields: an answer is read no further than that, within the one deadline.
                            var body = await NodeHttp.GetForShortReplyAsync(uri, cts.Token, TimeSpan.FromSeconds(3));
                            if (body != null)
                            {
                                if (!string.IsNullOrEmpty(body) && body != "0")
                                {
                                    var peerResult = JsonConvert.DeserializeAnonymousType(body, new { Hash = "", Validator = "", Height = 0L });
                                    // Only a block from this round's agreed winner is a vote for this round. A peer
                                    // still holding another producer's block (a failed earlier round, or a block it
                                    // committed on its own) is not one.
                                    if (peerResult != null && !string.IsNullOrEmpty(peerResult.Hash) && IsVoteForWinner(peerResult.Validator, terminalWinner))
                                        return (hash: peerResult.Hash, ip: caster.PeerIP!);
                                }
                            }
                        }
                        catch { }
                        return (hash: (string?)null, ip: "");
                    })
                    .ToList();

                var results = await Task.WhenAll(peerTasks);
                hashVotes.Clear();
                hashVotes[myHash] = 1;
                hashToSource.Clear();

                foreach (var r in results)
                {
                    // A block hash has one spelling (64 lowercase hex): a vote for any other names no block.
                    if (r.hash != null && IsBlockHashSpelling(r.hash))
                    {
                        if (!hashVotes.ContainsKey(r.hash))
                            hashVotes[r.hash] = 0;
                        hashVotes[r.hash]++;
                        if (!hashToSource.ContainsKey(r.hash))
                            hashToSource[r.hash] = r.ip;
                    }
                }

                // Check for agreement
                var best = hashVotes.OrderByDescending(kv => kv.Value).First();
                if (best.Value >= requiredAgreement)
                {
                    majorityHash = best.Key;
                    agreementCount = best.Value;
                    // Publish immediately so message-7 handlers can enforce this hash before local commit runs.
                    RegisterPendingCasterBlockHash(height, majorityHash);
                    break;
                }

                await Task.Delay(500);
            }

            if (majorityHash == null)
            {
                CasterRoundAudit?.AddStep($"[BlockHashAgreement] No supermajority hash agreement reached for height {height}. REJECTING round.", false);
                CasterLogUtility.Log($"BlockHashAgreement: FAILED — no supermajority. Votes: {string.Join(", ", hashVotes.Select(kv => $"{kv.Key[..Math.Min(8, kv.Key.Length)]}={kv.Value}"))}", "AGREEMENT");
                // CASTER-CONSENSUS-FIX: Return null to force a round retry instead of committing a potentially divergent block
                return null;
            }

            CasterRoundAudit?.AddStep($"[BlockHashAgreement] Agreement: {agreementCount}/{casters.Count} on hash {majorityHash[..Math.Min(8, majorityHash.Length)]}…", true);

            // If our hash matches, we're good
            if (myHash == majorityHash)
            {
                _consecutiveMajorityBlockFetchFailures = 0;
                return block;
            }

            // Our hash differs from majority — fetch the correct block from a peer that has it
            ConsoleWriterService.OutputValCaster($"[BlockHashAgreement] Our block hash differs from majority. Fetching correct block from peer.");
            if (hashToSource.TryGetValue(majorityHash, out var sourceIP))
            {
                var peerBlock = await CasterBlockFetch.TryFetchBlockAsync(
                    new Peers { PeerIP = sourceIP },
                    height,
                    terminalWinner);
                if (peerBlock != null && peerBlock.Hash == majorityHash && peerBlock.GetBlockHash() == peerBlock.Hash
                    && SignatureService.VerifySignature(peerBlock.Validator, peerBlock.Hash, peerBlock.ValidatorSignature)
                    && IsVoteForWinner(peerBlock.Validator, terminalWinner))
                {
                    CasterRoundAudit?.AddStep($"[BlockHashAgreement] Replaced local block with majority block from {sourceIP}.", true);
                    _consecutiveMajorityBlockFetchFailures = 0;
                    return peerBlock;
                }
            }

            _consecutiveMajorityBlockFetchFailures++;
            CasterRoundAudit?.AddStep($"[BlockHashAgreement] Could not fetch majority block — rejecting round (fetch streak {_consecutiveMajorityBlockFetchFailures}).", false);
            CasterLogUtility.Log($"BlockHashAgreement: majority fetch FAILED streak={_consecutiveMajorityBlockFetchFailures}", "AGREEMENT");
            if (_consecutiveMajorityBlockFetchFailures >= BLOCK_FETCH_FAIL_HALT_THRESHOLD)
                await HaltConsensusForFetchFailuresAndReconcileAsync();
            ClearPendingCasterBlockHash(height);
            return null;
        }

        #endregion

        #region Get Winning Proof Backup Method
        public static async Task GetWinningProof(Proof proof)
        {
            var validators = Globals.BlockCasters.ToList();

            if (!validators.Any())
                return;

            try
            {
                // Parallel fetch from all casters simultaneously
                var tasks = validators.Select(async validator =>
                {
                    // Skip self — we already self-injected our own proof
                    if (validator.ValidatorAddress == Globals.ValidatorAddress)
                        return;

                    // Skip if we already have this peer's proof
                    if (Globals.CasterProofDict.ContainsKey(validator.PeerIP))
                        return;

                    try
                    {
                        var cleanIP = validator.PeerIP.Replace("::ffff:", "");
                        var uri = $"http://{cleanIP}:{Globals.ValAPIPort}/valapi/validator/SendWinningProof/{proof.BlockHeight}";
                        CasterLogUtility.Log($"ProofFetch → {cleanIP} height={proof.BlockHeight}", "PROOFDIAG");
                        // One proof is a short answer: one within the window, body included, or none; a longer one is not read further.
                        var responseJson = await NodeHttp.GetForShortReplyAsync(uri, timeout: TimeSpan.FromMilliseconds(CASTER_VOTE_WINDOW));
                        CasterLogUtility.Log($"ProofFetch ← {cleanIP} body={(responseJson == null ? "(no short successful answer)" : responseJson.Substring(0, Math.Min(responseJson.Length, 120)))}", "PROOFDIAG");
                        if (responseJson != null)
                        {
                            if (responseJson != "0" && responseJson != "\"0\"")
                            {
                                var remoteCasterProof = JsonConvert.DeserializeObject<Proof>(responseJson);
                                // VX-05: same ingress validation as the push route.
                                if (remoteCasterProof != null && ProofUtility.ValidateIncomingProof(remoteCasterProof, proof.BlockHeight, proof.PreviousBlockHash, out _))
                                {
                                    Globals.CasterProofDict.TryAdd(validator.PeerIP, remoteCasterProof);
                                    CasterLogUtility.Log($"ProofFetch ACCEPTED from {cleanIP} addr={remoteCasterProof.Address} VRF={remoteCasterProof.VRFNumber}", "PROOFDIAG");
                                }
                                else
                                {
                                    CasterLogUtility.Log($"ProofFetch VERIFY-FAIL from {cleanIP}", "PROOFDIAG");
                                }
                            }
                        }
                    }
                    catch (TaskCanceledException)
                    {
                        CasterLogUtility.Log($"ProofFetch TIMEOUT from {validator.PeerIP.Replace("::ffff:", "")} after {CASTER_VOTE_WINDOW}ms", "PROOFDIAG");
                    }
                    catch (Exception ex)
                    {
                        CasterLogUtility.Log($"ProofFetch ERROR from {validator.PeerIP.Replace("::ffff:", "")}: {ex.Message}", "PROOFDIAG");
                        if (Globals.OptionalLogging)
                            ErrorLogUtility.LogError($"Error getting proof from {validator.PeerIP}: {ex.Message}", "BlockcasterNode.GetWinningProof()");
                    }
                });

                await Task.WhenAll(tasks);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error in proof collection: {ex.Message}", "BlockcasterNode.GetWinningProof()");
            }
        }
        #endregion

        #region Send Winning Proof 
        public static async Task SendWinningProof(Proof proof)
        {
            // Create a CancellationTokenSource with a timeout of 5 seconds
            var validators = Globals.BlockCasterNodes.Values.ToList();

            try
            {
                var rnd = new Random();
                var randomizedValidators = validators
                    .OrderBy(x => rnd.Next())
                    .ToList();

                var postData = JsonConvert.SerializeObject(proof);
                var httpContent = new StringContent(postData, Encoding.UTF8, "application/json");

                if (!randomizedValidators.Any())
                    return;

                var sw = Stopwatch.StartNew();

                foreach (var validator in randomizedValidators)
                {
                    if (sw.ElapsedMilliseconds >= PROOF_COLLECTION_TIME)
                    {
                        // Stop processing if cancellation is requested
                        sw.Stop();
                        return;
                    }

                    try
                    {
                        using (var client = Globals.HttpClientFactory.CreateClient())
                        {
                            // Create a request-specific CancellationTokenSource with a 1-second timeout
                            var uri = $"http://{validator.NodeIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/ReceiveWinningProof";
                            await client.PostAsync(uri, httpContent).WaitAsync(new TimeSpan(0, 0, 3));
                            await Task.Delay(100);
                        }

                    }
                    catch (Exception ex)
                    {
                        // Log or handle the exception if needed
                    }
                }

                randomizedValidators.ParallelLoop(async validator =>
                {
                    
                });
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error in proof distribution: {ex.Message}", "ValidatorNode.SendWinningProof()");
            }
        }

        #endregion

        #region Get Approval

        public static async Task GetApproval(string? ip, long blockHeight, string validatorAddress)
        {
            if (ip == null)
                return;

            ip = ip.Replace("::ffff:", "");

            if (!Globals.BlockCasters.Any(x => x.PeerIP == ip))
                return;

            var alreadyApproved = ValidatorApprovalBag.Where(x => x.Item1 == ip).ToList();
            if (alreadyApproved.Any())
                return;

            ValidatorApprovalBag.Add((ip.Replace("::ffff:", ""), blockHeight, validatorAddress));
        }

        #endregion

        #region CleanupApprovedCasterBlocks
        public static async Task CleanupApprovedCasterBlocks()
        {
            var blockPoint = Globals.LastBlock.Height - 50;
            var blocksToRemove = Globals.CasterApprovedBlockHashDict.Where(x => x.Key <= blockPoint).ToList();
            foreach (var block in blocksToRemove)
            {
                int retryCount = 0;
                while (!Globals.CasterApprovedBlockHashDict.TryRemove(block.Key, out var _) && retryCount < 5)
                {
                    retryCount++;
                    await Task.Delay(50);
                }

                // Log if removal consistently fails
                if (retryCount >= 5)
                {
                    ConsoleWriterService.OutputValCaster($"Warning: Could not remove block {block.Key} from CasterApprovedBlockHashDict");
                }
            }

            var roundsToRemove = Globals.CasterRoundDict.Where(x => x.Key <= blockPoint).ToList();
            foreach (var round in roundsToRemove)
            {
                int retryCount = 0;
                while (!Globals.CasterRoundDict.TryRemove(round.Key, out var _) && retryCount < 5)
                {
                    retryCount++;
                    await Task.Delay(50);
                }

                // Log if removal consistently fails
                if (retryCount >= 5)
                {
                    ConsoleWriterService.OutputValCaster($"Warning: Could not remove round {round.Key} from CasterRoundDict");
                }
            }
        }

        #endregion

        #region Round Timing Helpers

        /// <summary>
        /// ROUND-SYNC-FIX: Resets the adaptive timing reference points so all casters
        /// that commit the same block at roughly the same time will compute similar
        /// BlockDelay values for the next round. Called on block commit (both local
        /// crafting via CommitCasterBlockPostAgreementAsync and remote receipt via
        /// ReceiveConfirmedBlock message-7).
        /// </summary>
        private static void ResetRoundTiming(long committedHeight, bool force = false)
        {
            // EPOCH-TIMING: Only reset the reference point at epoch boundaries (every EPOCH_SIZE blocks)
            // or when forced (caster pool changes, desync recovery). This lets the adaptive timing
            // accumulate drift corrections across multiple blocks instead of losing them every block.
            // Example: if block N took 15s (3s over), the correction for block N+1 will be -3s,
            // shortening its delay to compensate. Over an epoch, the average converges to BlockTime.
            if (!force && ReferenceHeight != -1 && (committedHeight - ReferenceHeight) < EPOCH_SIZE)
            {
                CasterLogUtility.Log(
                    $"ROUND-SYNC: Epoch hold — refH={ReferenceHeight} committed={committedHeight} (epoch resets at {ReferenceHeight + EPOCH_SIZE})",
                    "ROUND-SYNC");
                return;
            }

            ReferenceHeight = committedHeight;
            ReferenceTime = TimeUtil.GetMillisecondTime();
            CasterLogUtility.Log(
                $"ROUND-SYNC: Epoch RESET timing references — refH={ReferenceHeight} refT={ReferenceTime} force={force}",
                "ROUND-SYNC");
        }

        /// <summary>
        /// ROUND-SYNC-FIX: Computes an initial BlockDelay based on the last block's
        /// timestamp instead of returning Task.CompletedTask. This prevents a newly-joined
        /// caster from racing ahead on its first round while existing casters are still
        /// mid-round with full block-time delays.
        /// </summary>
        private static Task ComputeInitialBlockDelay()
        {
            var currentTime = TimeUtil.GetMillisecondTime();
            var lastBlockTime = Globals.LastBlock.Timestamp;
            var elapsed = currentTime - lastBlockTime;
            var remaining = Globals.BlockTime - elapsed;

            if (remaining > 0)
            {
                CasterLogUtility.Log(
                    $"ROUND-SYNC: Initial BlockDelay={remaining}ms (elapsed={elapsed}ms since last block)",
                    "ROUND-SYNC");
                return Task.Delay((int)Math.Min(remaining, Globals.BlockTimeMax));
            }

            CasterLogUtility.Log(
                $"ROUND-SYNC: Initial BlockDelay=0ms (elapsed={elapsed}ms >= BlockTime={Globals.BlockTime}ms)",
                "ROUND-SYNC");
            return Task.CompletedTask;
        }

        #endregion

        #region Stop/Dispose
        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public void Dispose()
        {

        }

        #endregion
    }
}
