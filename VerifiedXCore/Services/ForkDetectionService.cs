using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Wave 5 + STALL-RESOLVE: hash-based fork detection AND stall-driven fork resolution for
    /// ALL node roles. Compares the hash at our COMMITTED tip height against peers, so normal
    /// production delays can never trigger it.
    ///
    /// Normal act conditions (unchanged): a strict majority of responders reports a DIFFERENT
    /// hash at our committed height across 2 consecutive probes → find divergence → fork-choice
    /// rule → losing means reorg.
    ///
    /// STALL-RESOLVE additions (testnet Sep 2026: four validators stranded on a dead branch at
    /// 912,064 for ~2 days):
    ///  • Stall trigger — tip unchanged for STALL_SECONDS while peers are ahead. When stalled the
    ///    persistence requirement is waived, the probe fans out to EVERY known peer, and the vote
    ///    is caster-weighted (casters produce the chain; a caster majority is decisive on its own).
    ///  • Unbounded divergence search — linear for the shallow window, then binary search using
    ///    GetBlockHash (which serves any committed height). No more FORK-TOO-DEEP dead end.
    ///  • Depth-based action — ≤ MAX_REORG_DEPTH: bounded reorg. Deeper: anchor-verified snapshot
    ///    restore below the divergence + redownload (ForkRecoveryUtility.DeepReorgAsync). Both
    ///    fetch the winning block through the now-unwindowed GetBlock, and both download ONLY from
    ///    peers holding the majority hash (RecoverySourcePolicy) so fellow stranded nodes cannot
    ///    re-serve the dead branch.
    ///  • Stall override — a stalled node whose branch is more than a reorg window behind a
    ///    confirmed majority follows the majority even if the pure rule says LocalWins, unless
    ///    the rule decided on certificate weight.
    ///  • Never terminal — every failed attempt schedules the next on a backoff (10/30/60/120s).
    ///  • Self-reporting — SyncState (Healthy | Stalled | Recovering) feeds ProducerReady, the
    ///    Health endpoint, the explorer notifier (goes silent) and the vBTC heartbeat loop (pauses).
    ///
    /// Every adopted block still goes through BlockValidatorService.ValidateBlock — full header,
    /// proof, signature and per-transaction consensus rules — exactly like a live block.
    /// </summary>
    public static class ForkDetectionService
    {
        private const int RequiredConsecutiveMismatches = 2;

        private static int _running = 0;
        private static int _mismatchStreak = 0;
        private static long _lastMismatchHeight = -1;

        // ── Stall tracking ────────────────────────────────────────────────────
        private static long _observedTipHeight = -1;
        private static string _observedTipHash = "";
        private static DateTime _observedTipSinceUtc = DateTime.UtcNow;
        private static long _stalledAtHeight = -1;
        private static DateTime _nextAttemptUtc = DateTime.MinValue;
        private static int _attempts = 0;
        /// <summary>The peers a search for a branch asked in vain before the electors' next turn ended it: the next search begins with the others.</summary>
        private static readonly HashSet<string> _askedInVain = new();

        /// <summary>Surfaced on the Health endpoint: None | Suspected | Resolving | Unresolved.</summary>
        public static string ForkStatusText { get; private set; } = "None";

        /// <summary>Healthy | Stalled | Recovering. Stalled/Recovering = IsStalled.</summary>
        public static string SyncState { get; private set; } = "Healthy";
        public static bool IsStalled => SyncState != "Healthy";
        public static long StallSeconds => IsStalled ? (long)(DateTime.UtcNow - _observedTipSinceUtc).TotalSeconds : 0;
        public static long StalledAtHeight => IsStalled ? _stalledAtHeight : -1;
        public static long KnownDivergenceHeight { get; private set; } = -1;
        public static int RecoveryAttempts => _attempts;
        public static DateTime? LastRecoveryAttemptUtc { get; private set; }
        public static string LastRecoveryResult { get; private set; } = "";

        public static async Task CheckAsync(string caller)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
                return;
            try
            {
                var myTip = Globals.LastBlock;
                if (myTip == null || myTip.Height <= 0 || string.IsNullOrEmpty(myTip.Hash))
                    return;

                // Tip bookkeeping runs before the writer guards so the stall clock and the
                // "recovered" transition are observed even while a recovery is finishing.
                TrackTip(myTip);

                if (Globals.IsResyncing || ForkRecoveryUtility.IsRecoveryInProgress
                    || SnapshotRestoreUtility.IsRestoreRunning)
                {
                    LogIfBlockedWhileStuck(myTip);
                    return;
                }

                // Without a membership record fork choice cannot weigh certificates and falls to lowest-hash-wins: a
                // node waits for the record its peers hold before it chooses between branches.
                if (CasterMembershipStore.MissingWhilePeersHaveOne())
                {
                    LogIfBlockedWhileStuck(myTip);
                    return;
                }

                // STARTUP: IsChainSynced only flips true when the startup download loop finishes,
                // and on a stranded node it never finishes (every block fails PREVHASH). So the
                // unsynced guard is waived once the tip has been still for STALL_SECONDS — a node
                // that is genuinely syncing keeps moving and never meets that. This is what makes
                // "upgrade the stuck node and restart it" sufficient on its own.
                if (!Globals.IsChainSynced && (DateTime.UtcNow - _observedTipSinceUtc).TotalSeconds < ForkResolutionUtility.STALL_SECONDS)
                {
                    LogIfBlockedWhileStuck(myTip);
                    return;
                }

                var peerMaxHeight = await PeerMaxHeightAsync(myTip);
                var stalled = EvaluateStall(myTip, peerMaxHeight);

                // The casters' word alone makes a majority, and in a stall it may be they who split the validators.
                if (ElectorTurns.Decide())
                {
                    LogIfBlockedWhileStuck(myTip);
                    return;
                }

                var peers = SelectProbePeers();
                if (peers.Count < 2)
                {
                    ResetStreak();
                    return;
                }

                // Probe: what hash does each peer have at OUR committed tip height?
                var results = await ProbeAsync(peers, myTip.Height);
                if (results.Count < 2)
                {
                    ResetStreak();
                    return;
                }

                var verdict = ForkResolutionUtility.ComputeMajority(results, myTip.Hash);
                if (!verdict.IsMinority)
                {
                    // Majority holds our hash: not forked. If stalled we are merely behind —
                    // the height-check loops' GetAllBlocks handles that; state stays visible.
                    ResetStreak();
                    return;
                }

                if (_lastMismatchHeight != myTip.Height)
                {
                    _lastMismatchHeight = myTip.Height;
                    _mismatchStreak = 1;
                }
                else
                {
                    _mismatchStreak++;
                }
                ForkStatusText = "Suspected";

                // Persistence is required in the normal (not stalled) case to stay immune to
                // transient views. A stalled node has already waited STALL_SECONDS — act now,
                // subject only to the retry backoff.
                if (!stalled && _mismatchStreak < RequiredConsecutiveMismatches)
                    return;
                if (stalled && DateTime.UtcNow < _nextAttemptUtc)
                    return;

                await ResolveAsync(caller, myTip, verdict, stalled);
            }
            catch (Exception ex)
            {
                LogUtility.Log($"ForkDetection error: {ex.Message}", "ForkDetection");
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        // ── Resolution ────────────────────────────────────────────────────────

        private static async Task ResolveAsync(string caller, Block myTip, ForkResolutionUtility.MajorityVerdict verdict, bool stalled)
        {
            _attempts++;
            LastRecoveryAttemptUtc = DateTime.UtcNow;
            _nextAttemptUtc = DateTime.UtcNow.AddSeconds(ForkResolutionUtility.NextBackoffSeconds(_attempts));
            if (stalled)
                SyncState = "Recovering";
            ForkStatusText = "Resolving";

            // Every majority peer is a candidate reference, casters (committee members) first. This used to take the first
            // one and retry it forever: at the mainnet fork (7,414,815) that peer served a stale block from GetBlock while
            // GetBlockHash reported the majority hash, and the node never tried the peers that would have worked.
            var references = ReferenceOrder(verdict.MajorityPeers, CasterIps()).OrderBy(_askedInVain.Contains).ToList();
            var inconsistent = new List<string>();

            LogUtility.Log(
                $"[{caller}] FORK-RESOLVE: attempt {_attempts} — majority ({verdict.DecidedBy}: {verdict.Differing}/{verdict.Responders}) holds {Short(verdict.MajorityHash)} at h={myTip.Height}, we hold {Short(myTip.Hash)}. stalled={stalled} references={string.Join(",", references)}.",
                "ForkDetection");

            foreach (var majorityPeer in references)
            {
                if (TurnsBegan()) return; // each peer can take many seconds, and no elector goes over while the sources are held
                var divergenceHeight = await ForkResolutionUtility.FindDivergenceHeightAsync(
                    h => GetPeerHashAtHeightAsync(majorityPeer, h),
                    LocalHashAt,
                    myTip.Height);
                if (divergenceHeight < 0)
                {
                    LogUtility.Log($"[{caller}] FORK-RESOLVE: no common ancestor found with {majorityPeer} (unresponsive or foreign chain); trying the next majority peer.", "ForkDetection");
                    _askedInVain.Add(majorityPeer);
                    continue;
                }
                KnownDivergenceHeight = divergenceHeight;
                var depth = myTip.Height - divergenceHeight + 1;

                // Source policy goes up BEFORE the block fetch: it dials the majority peers over P2P
                // (a stranded node often has no P2P link to any of them) and quarantines peers that
                // hold our losing hash, so the P2P fallback fetch and the redownload only ever talk
                // to the majority. Peers found serving a block that does not match their own hash are
                // not sources either. Cleared on every exit below.
                using var sources = RecoverySourcePolicy.Hold(verdict.MajorityPeers.Except(inconsistent).ToList(), verdict.AgreeingPeers.Concat(inconsistent).ToList());
                if (sources == null)
                {
                    LastRecoveryResult = "another-recovery-running";
                    LogUtility.Log($"[{caller}] FORK-RESOLVE: another recovery has its sources set; retrying in {ForkResolutionUtility.NextBackoffSeconds(_attempts)} s.", "ForkDetection");
                    return;
                }
                await RecoverySourcePolicy.EnsureSourcesConnectedAsync();

                var localBlock = BlockchainData.GetBlockByHeight(divergenceHeight);
                var remoteHashAtDivergence = await GetPeerHashAtHeightAsync(majorityPeer, divergenceHeight);
                var remoteBlock = await ForkRecoveryUtility.FetchCommittedBlockAsync(majorityPeer, divergenceHeight);
                if (localBlock == null || remoteBlock == null || remoteBlock.Height != divergenceHeight
                    || string.IsNullOrEmpty(remoteBlock.Hash) || remoteBlock.Hash != remoteHashAtDivergence)
                {
                    inconsistent.Add(majorityPeer);
                    _askedInVain.Add(majorityPeer);
                    LogUtility.Log($"[{caller}] FORK-RESOLVE: {majorityPeer} did not serve a block at divergence h={divergenceHeight} matching its hash {Short(remoteHashAtDivergence)} (got {Short(remoteBlock?.Hash)}); trying the next majority peer.", "ForkDetection");
                    continue;
                }

                _askedInVain.Clear();
                await ResolveWithBlocksAsync(caller, myTip, verdict, stalled, majorityPeer, divergenceHeight, depth, localBlock, remoteBlock);
                return;
            }

            _askedInVain.Clear();
            ForkStatusText = "Unresolved";
            LastRecoveryResult = "remote-block-unavailable";
            LogUtility.Log($"[{caller}] FORK-RESOLVE: no majority peer served a consistent block ({references.Count} tried, {inconsistent.Count} inconsistent). Retrying in {ForkResolutionUtility.NextBackoffSeconds(_attempts)}s.", "ForkDetection");
            ResetStreak(keepStatus: true);
        }

        /// <summary>Whether the electors decide again which chain this node is on (<see cref="ElectorTurns.Decide"/>): their next turn can begin while this looks for a branch.</summary>
        private static bool TurnsBegan()
        {
            if (!ElectorTurns.Decide()) return false;
            LastRecoveryResult = "elector-turns";
            ResetStreak();
            return true;
        }

        /// <summary>
        /// Why a reorg onto <paramref name="remote"/> must not cross a ratified election this node's branch is under
        /// (VreeElection.CrossingRefusal), or null. From the membership chain's start the records are the ones this branch's
        /// blocks carry (MembershipChain), and below the chain's anchor the ones this node holds that the anchor chains back
        /// to. Before the start, this node's records decide, as every other committee read there. The newest record this node
        /// held used to decide from the start too: one no block carried, one that expired or one of an older history, so two
        /// honest nodes with the same blocks made opposite choices. A null <paramref name="remote"/> is a rewind with no
        /// replacement in hand (a self-heal): nothing outranks the record, so any record crossed refuses it.
        /// </summary>
        internal static string? CrossingRefusalAt(long divergenceHeight, long tipHeight, Block? remote)
        {
            // From the finality enforce height a branch that parts from this one at or below its last final checkpoint loses
            // before anything else is compared: taking it would undo a final block (Finality.RollbackRefusal; a release's
            // pinned checkpoint is the one way past). Another branch's own finality is a peer's claim this node cannot
            // check without its votes, so only this node's final checkpoint decides here.
            if (Finality.RollbackRefusal(divergenceHeight - 1) is { } belowFinal)
                return belowFinal;
            var chain = MembershipChain.ChainAt(tipHeight + 1);
            if (chain == null || chain.Count == 0)
                return VreeElection.CrossingRefusal(CasterMembershipStore.GetCurrent(), divergenceHeight, tipHeight, remote, CasterMembershipStore.GetBySeq);
            var bySeq = new Dictionary<long, CasterMembershipRecord>();
            foreach (var r in chain) bySeq[r.RecordSeq] = r; // the last at a seq is the one in force
            for (var above = chain[0]; above.RecordSeq > 0 && above.EffectiveFromHeight >= divergenceHeight;)
            {
                var held = CasterMembershipStore.GetBySeq(above.RecordSeq - 1);
                if (held == null || !string.Equals(held.RecordHash, above.PrevRecordHash, StringComparison.OrdinalIgnoreCase)) break;
                bySeq[held.RecordSeq] = held;
                above = held;
            }
            return VreeElection.CrossingRefusal(chain[^1], divergenceHeight, tipHeight, remote, seq => bySeq.TryGetValue(seq, out var r) ? r : null);
        }

        /// <summary>Pure: the order in which majority peers are tried as the reference — casters first, then the rest.</summary>
        internal static List<string> ReferenceOrder(IEnumerable<string> majorityPeers, HashSet<string> casterIps) =>
            majorityPeers.Distinct().OrderByDescending(ip => casterIps.Contains(ip)).ToList();

        private static async Task ResolveWithBlocksAsync(string caller, Block myTip, ForkResolutionUtility.MajorityVerdict verdict, bool stalled,
            string majorityPeer, long divergenceHeight, long depth, Block localBlock, Block remoteBlock)
        {
            var remoteTip = await GetPeerTipHeightAsync(majorityPeer) ?? myTip.Height;
            var local = new ForkChoiceUtility.BranchSummary
            {
                TipHeight = myTip.Height,
                HashAtDivergence = localBlock.Hash ?? "",
                CertWeight = ForkChoiceUtility.CountValidCertWeight(localBlock),
                CertRuleApplicable = ForkChoiceUtility.IsCertRuleApplicable(divergenceHeight, localBlock.Version),
                ElectionRung = VreeElection.CarriedRung(localBlock)
            };
            var remote = new ForkChoiceUtility.BranchSummary
            {
                TipHeight = remoteTip,
                HashAtDivergence = remoteBlock.Hash ?? "",
                CertWeight = ForkChoiceUtility.CountValidCertWeight(remoteBlock),
                CertRuleApplicable = ForkChoiceUtility.IsCertRuleApplicable(divergenceHeight, remoteBlock.Version),
                ElectionRung = VreeElection.CarriedRung(remoteBlock)
            };

            // No path, whatever the depth or the majority, crosses a ratified election record for a branch without one.
            if (CrossingRefusalAt(divergenceHeight, myTip.Height, remoteBlock) is { } crossing)
            {
                LogUtility.Log($"[{caller}] FORK-CHOICE: refusing the reorg — {crossing}.", "ForkDetection");
                LastRecoveryResult = "local-wins";
                ResetStreak();
                return;
            }

            var outcome = ForkChoiceUtility.CompareBranches(local, remote);
            if (outcome == ForkChoiceUtility.Outcome.LocalWins)
            {
                var decidedOnCertWeight = ForkChoiceUtility.DecidedOnCertWeight(local, remote) || ForkChoiceUtility.DecidedOnElection(local, remote);
                if (!ForkResolutionUtility.ShouldOverrideLocalWin(stalled, myTip.Height, remoteTip, decidedOnCertWeight))
                {
                    if (decidedOnCertWeight && ForkResolutionUtility.ShouldOverrideLocalWin(stalled, myTip.Height, remoteTip, false))
                        LogUtility.Log(
                            $"[{caller}] STALL-OVERRIDE refused: this node is stalled at {myTip.Height} while the majority is at {remoteTip}, but its block at h={divergenceHeight} carries more valid certificate weight ({local.CertWeight} vs {remote.CertWeight}). Not following the majority; restore from a snapshot if this branch is dead.",
                            "ForkDetection");
                    LogUtility.Log(
                        $"[{caller}] FORK-CHOICE: LocalWins at divergence h={divergenceHeight} (local cert={local.CertWeight} h={local.TipHeight} hash={Short(local.HashAtDivergence)} vs remote cert={remote.CertWeight} h={remote.TipHeight}). Serving — peers self-correct.",
                        "ForkDetection");
                    LastRecoveryResult = "local-wins";
                    ResetStreak();
                    return;
                }
                LogUtility.Log(
                    $"[{caller}] STALL-OVERRIDE: rule says LocalWins at h={divergenceHeight} but this node is stalled at {myTip.Height} while the majority is at {remoteTip}. A branch nobody extends is dead — following the majority.",
                    "ForkDetection");
            }

            if (TurnsBegan()) return;
            LogUtility.Log(
                $"[{caller}] FORK-CHOICE: RemoteWins at divergence h={divergenceHeight} (depth {depth}) — adopting branch of {majorityPeer} (expected {Short(remote.HashAtDivergence)}). Sources: {verdict.MajorityPeers.Count} allowed, {verdict.AgreeingPeers.Count} quarantined.",
                "ForkDetection");
            ConsoleWriterService.Output($"[ForkDetection] Losing branch detected — adopting majority branch from divergence height {divergenceHeight} (depth {depth}).");

            // RecoverySourcePolicy is already active (set by the caller, cleared by the caller).
            var ok = depth <= ForkChoiceUtility.MAX_REORG_DEPTH
                ? await ForkRecoveryUtility.ReorgToBranchAsync(divergenceHeight, remote.HashAtDivergence, majorityPeer, caller)
                : await ForkRecoveryUtility.DeepReorgAsync(divergenceHeight, remote.HashAtDivergence, majorityPeer, caller);

            LastRecoveryResult = ok ? "reorg-complete" : "reorg-incomplete";
            if (ok)
            {
                ForkRecoveryUtility.ResetEscalation();
                ResetStreak();
                ForkStatusText = "None";
                // SyncState flips to Healthy in TrackTip once the tip has moved past the stall point.
            }
            else
            {
                ForkStatusText = "Unresolved";
                LogUtility.Log($"[{caller}] FORK-RESOLVE: attempt {_attempts} did not adopt the majority branch. Retrying in {ForkResolutionUtility.NextBackoffSeconds(_attempts)}s.", "ForkDetection");
            }
        }

        // ── Stall bookkeeping ─────────────────────────────────────────────────

        private static void TrackTip(Block myTip)
        {
            if (myTip.Height != _observedTipHeight || !string.Equals(myTip.Hash, _observedTipHash, StringComparison.Ordinal))
            {
                var advancedPastStall = IsStalled && myTip.Height > _stalledAtHeight;
                _observedTipHeight = myTip.Height;
                _observedTipHash = myTip.Hash ?? "";
                _observedTipSinceUtc = DateTime.UtcNow;
                if (advancedPastStall)
                    MarkHealthy(myTip.Height);
            }
        }

        private static bool EvaluateStall(Block myTip, long peerMaxHeight)
        {
            // Peers ahead of a node that waits at the end of a term follow the committee it no longer follows: it is not
            // behind, and the block that carries the election needs its producers.
            if (TermEnd.Waiting)
            {
                if (IsStalled) MarkHealthy(myTip.Height);
                return false;
            }
            if (IsStalled)
                return true;
            var stalledFor = (DateTime.UtcNow - _observedTipSinceUtc).TotalSeconds;
            if (stalledFor < ForkResolutionUtility.STALL_SECONDS)
                return false;
            if (peerMaxHeight < myTip.Height + ForkResolutionUtility.STALL_MIN_PEER_LEAD)
                return false;

            SyncState = "Stalled";
            _stalledAtHeight = myTip.Height;
            _attempts = 0;
            _nextAttemptUtc = DateTime.MinValue;
            LastRecoveryResult = "";
            LogUtility.Log($"SYNC-STALL: tip {myTip.Height} ({Short(myTip.Hash)}) unchanged for {(int)stalledFor}s while peers report {peerMaxHeight}. Entering stall resolution; producer readiness, explorer check-ins and heartbeats are suspended.", "ForkDetection");
            ConsoleWriterService.Output($"[Sync] STALLED at height {myTip.Height} for {(int)stalledFor}s — peers are at {peerMaxHeight}. Resolving automatically…");
            return true;
        }

        private static void MarkHealthy(long height)
        {
            var wasState = SyncState;
            SyncState = "Healthy";
            _stalledAtHeight = -1;
            _attempts = 0;
            _nextAttemptUtc = DateTime.MinValue;
            KnownDivergenceHeight = -1;
            if (ForkStatusText == "Resolving" || ForkStatusText == "Unresolved")
                ForkStatusText = "None";
            LogUtility.Log($"SYNC-RECOVERED: chain advancing again at height {height} (was {wasState}). Producer readiness, explorer check-ins and heartbeats resume.", "ForkDetection");
            ConsoleWriterService.Output($"[Sync] Recovered — chain advancing again at height {height}.");
        }

        private static DateTime _lastBlockedLogUtc = DateTime.MinValue;

        /// <summary>
        /// The writer guards are correct, but a node whose tip has not moved for a long time
        /// while they stay set is worth a loud, rate-limited log — that is exactly how a hung
        /// recovery (e.g. waiting on the download semaphore) used to hide for days.
        /// </summary>
        private static void LogIfBlockedWhileStuck(Block myTip)
        {
            var unchangedFor = (DateTime.UtcNow - _observedTipSinceUtc).TotalSeconds;
            if (unchangedFor < ForkResolutionUtility.STALL_SECONDS * 4)
                return;
            if ((DateTime.UtcNow - _lastBlockedLogUtc).TotalMinutes < 5)
                return;
            _lastBlockedLogUtc = DateTime.UtcNow;
            LogUtility.Log(
                $"SYNC-STALL-BLOCKED: tip {myTip.Height} unchanged for {(int)unchangedFor}s but fork detection is held off by " +
                $"IsResyncing={Globals.IsResyncing} RecoveryInProgress={ForkRecoveryUtility.IsRecoveryInProgress} RestoreRunning={SnapshotRestoreUtility.IsRestoreRunning} IsChainSynced={Globals.IsChainSynced}.",
                "ForkDetection");
        }

        /// <summary>
        /// Highest height any known peer reports. Node tables are the cheap source; when the tip
        /// has been still for STALL_SECONDS and the tables show no lead (a stranded node whose
        /// only P2P links are fellow stranded nodes sees exactly that), ask the casters directly.
        /// </summary>
        private static async Task<long> PeerMaxHeightAsync(Block myTip)
        {
            long max = -1;
            foreach (var n in Globals.Nodes.Values) if (n.NodeHeight > max) max = n.NodeHeight;
            foreach (var n in Globals.ValidatorNodes.Values) if (n.NodeHeight > max) max = n.NodeHeight;
            foreach (var n in Globals.BlockCasterNodes.Values) if (n.NodeHeight > max) max = n.NodeHeight;

            var stillFor = (DateTime.UtcNow - _observedTipSinceUtc).TotalSeconds;
            if (!IsStalled && stillFor >= ForkResolutionUtility.STALL_SECONDS && max < myTip.Height + ForkResolutionUtility.STALL_MIN_PEER_LEAD)
            {
                var casters = CasterIps().Take(ForkResolutionUtility.MAX_PROBE_PEERS).ToList();
                if (casters.Count > 0)
                {
                    var tips = await Task.WhenAll(casters.Select(GetPeerTipHeightAsync));
                    foreach (var t in tips) if (t.HasValue && t.Value > max) max = t.Value;
                }
            }
            return max;
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        /// <summary>Pure (unit-tested): strict majority — differing responders must exceed half.</summary>
        public static bool IsStrictMajority(int differingCount, int totalResponders)
            => ForkResolutionUtility.IsStrictMajority(differingCount, totalResponders);

        private static void ResetStreak(bool keepStatus = false)
        {
            _mismatchStreak = 0;
            _lastMismatchHeight = -1;
            if (!keepStatus)
                ForkStatusText = "None";
        }

        private static string Short(string? hash) => string.IsNullOrEmpty(hash) ? "" : hash[..Math.Min(12, hash.Length)];

        private static string? LocalHashAt(long h)
            => h == Globals.LastBlock.Height ? Globals.LastBlock.Hash : BlockchainData.StoredBlockHashAt(h);

        /// <summary>
        /// The peers whose vote counts as a caster's. In the record era only committee members do: at the mainnet fork
        /// (7,414,815) a caster outside the record (RVGy4) counted, and it was the one serving the wrong block.
        /// </summary>
        private static HashSet<string> CasterIps()
        {
            var committee = CasterMembershipStore.GetCommitteeForHeight(Globals.LastBlock.Height + 1);
            return CasterIpsFor(committee, Globals.BlockCasters.ToList(), CasterMembershipStore.GetForHeight(Globals.LastBlock.Height + 1)?.Casters); // the committee's own record
        }

        /// <summary>Pure: live casters' IPs, restricted to committee members (plus the record's own PeerIPs) when a committee exists.</summary>
        internal static HashSet<string> CasterIpsFor(HashSet<string>? committee, List<Peers> liveCasters, List<CasterInfo>? recordCasters)
        {
            var live = liveCasters
                .Where(c => committee == null || (!string.IsNullOrEmpty(c.ValidatorAddress) && committee.Contains(c.ValidatorAddress!)))
                .Select(c => RecoverySourcePolicy.Normalize(c.PeerIP));
            var fromRecord = committee == null ? Enumerable.Empty<string>()
                : (recordCasters ?? new List<CasterInfo>()).Where(c => committee.Contains(c.Address)).Select(c => RecoverySourcePolicy.Normalize(c.PeerIP));
            return live.Concat(fromRecord).Where(ip => ip.Length > 0).ToHashSet();
        }

        /// <summary>
        /// SOURCE-POLICY (Sep 2026): one-shot majority survey for a height — who holds what hash,
        /// and is <paramref name="ourHash"/> the minority. Used by ForkRecoveryUtility.RecoverAsync
        /// so a rollback never re-downloads from peers holding the hash it just discarded. Same
        /// probe set and majority rule as <see cref="CheckAsync"/>; no state is touched.
        /// </summary>
        public static async Task<ForkResolutionUtility.MajorityVerdict> ProbeMajorityAsync(long height, string ourHash)
        {
            var peers = SelectProbePeers();
            var results = await ProbeAsync(peers, height);
            return ForkResolutionUtility.ComputeMajority(results, ourHash ?? "");
        }

        /// <summary>
        /// STALL-RESOLVE: every known peer, casters first, capped at MAX_PROBE_PEERS. The old
        /// cap of 8 could be filled entirely by fellow stranded peers.
        /// </summary>
        private static List<(string Ip, bool IsCaster)> SelectProbePeers()
        {
            var casters = CasterIps();
            return casters.Select(ip => (Ip: ip, IsCaster: true))
                .Concat(Globals.BlockCasterNodes.Values.Select(n => (Ip: RecoverySourcePolicy.Normalize(n.NodeIP), IsCaster: casters.Contains(RecoverySourcePolicy.Normalize(n.NodeIP)))))
                .Concat(Globals.ValidatorNodes.Values.Select(n => (Ip: RecoverySourcePolicy.Normalize(n.NodeIP), IsCaster: casters.Contains(RecoverySourcePolicy.Normalize(n.NodeIP)))))
                .Concat(Globals.Nodes.Values.Select(n => (Ip: RecoverySourcePolicy.Normalize(n.NodeIP), IsCaster: casters.Contains(RecoverySourcePolicy.Normalize(n.NodeIP)))))
                .Where(p => p.Ip.Length > 0)
                .GroupBy(p => p.Ip)
                .Select(g => (Ip: g.Key, IsCaster: g.Any(p => p.IsCaster)))
                .OrderByDescending(p => p.IsCaster)
                .Take(ForkResolutionUtility.MAX_PROBE_PEERS)
                .ToList();
        }

        private static async Task<List<ForkResolutionUtility.ProbeResult>> ProbeAsync(List<(string Ip, bool IsCaster)> peers, long height)
        {
            var tasks = peers.Select(async p =>
            {
                var hash = await GetPeerHashAtHeightAsync(p.Ip, height);
                return new ForkResolutionUtility.ProbeResult { Ip = p.Ip, Hash = hash ?? "", IsCaster = p.IsCaster };
            }).ToList();
            var all = await Task.WhenAll(tasks);
            return all.Where(r => !string.IsNullOrEmpty(r.Hash) && r.Hash != "0").ToList();
        }

        internal static async Task<string?> GetPeerHashAtHeightAsync(string ip, long height)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetBlockHash/{height}";
                // A vote is a hash and a few fields: an answer is read no further than that, within the one deadline.
                var body = await VerifiedXCore.Utilities.NodeHttp.GetForShortReplyAsync(uri, cts.Token, TimeSpan.FromSeconds(3));
                if (string.IsNullOrEmpty(body) || body == "0") return null;
                // A peer's round draft for a height above its tip (Committed=false) is not a block it holds: counted, it
                // made a quorum of casters still one behind read as the majority against a certified tip (mainnet 7,562,232).
                var parsed = JsonConvert.DeserializeAnonymousType(body, new { Hash = "", Validator = "", Height = 0L, Committed = (bool?)null });
                return parsed?.Committed == false ? null : parsed?.Hash;
            }
            catch { return null; }
        }

        private static async Task<long?> GetPeerTipHeightAsync(string ip)
        {
            try
            {
                using var client = Globals.HttpClientFactory.CreateClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetBlockHeight";
                var resp = await client.GetAsync(uri, cts.Token);
                if (!resp.IsSuccessStatusCode) return null;
                var body = (await resp.Content.ReadAsStringAsync())?.Trim().Trim('"');
                return long.TryParse(body, out var h) ? h : null;
            }
            catch { return null; }
        }

    }
}
