using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Utilities;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Dynamic caster discovery and pool management. See docs/IMPLEMENTATION-Dynamic-Caster-Discovery.md.
    /// </summary>
    public static class CasterDiscoveryService
    {
        public const int MaxCasters = 5;
        public const decimal MinCasterBalance = 5000M;
        public const int StallThresholdSeconds = 80;
        /// <summary>Number of consecutive audit failures before a caster is demoted.</summary>
        public const int AuditFailThreshold = 3;
        /// <summary>Minimum number of blocks a validator must be in NetworkValidators before caster promotion.</summary>
        public const int MaturityBlocks = 10;

        /// <summary>SELF-HEAL (Sep 2026): wall-clock alternative to <see cref="MaturityBlocks"/>.</summary>
        public const int MaturitySeconds = 300;

        /// <summary>
        /// SELF-HEAL (Sep 2026, testnet 975,533): a candidate is mature after <see cref="MaturityBlocks"/>
        /// blocks OR <see cref="MaturitySeconds"/> of wall clock, whichever comes first. The old
        /// height-only rule can never be satisfied while the chain is halted (Δheight stays 0/10
        /// forever), so the pool could not be refilled precisely when it needed to be. Unknown
        /// first-seen (0) is treated as mature, matching the previous behaviour. Pure.
        /// </summary>
        public static bool IsMatureCandidate(Models.NetworkValidator v, long currentHeight, long nowUnix, out string detail)
        {
            var heightDelta = v.FirstSeenAtHeight > 0 ? currentHeight - v.FirstSeenAtHeight : -1;
            var secondsDelta = v.FirstSeenAt > 0 ? nowUnix - v.FirstSeenAt : -1;
            var byHeight = v.FirstSeenAtHeight <= 0 || heightDelta >= MaturityBlocks;
            var byClock = v.FirstSeenAt > 0 && secondsDelta >= MaturitySeconds;
            detail = $"{heightDelta}/{MaturityBlocks} blocks, {secondsDelta}/{MaturitySeconds}s";
            return byHeight || byClock;
        }

        private static long _lastEvaluationHeight = long.MinValue;
        private static long _lastRefreshAtHeight = -1;

        /// <summary>Tracks consecutive version-check failures per caster address for audit tolerance.</summary>
        private static readonly ConcurrentDictionary<string, int> _auditFailCounts = new();

        /// <summary>Tracks promotion cooldown per candidate address after repeated version/port failures.
        /// After <see cref="CooldownFailThreshold"/> consecutive Unreachable failures, the candidate is
        /// put on cooldown for <see cref="CooldownBaseBlocks"/> blocks, doubling each subsequent failure,
        /// capped at <see cref="CooldownMaxBlocks"/>.</summary>
        private static readonly ConcurrentDictionary<string, (int FailCount, long CooldownUntilHeight)> _promotionCooldowns = new();
        private const int CooldownFailThreshold = 3;
        private const int CooldownBaseBlocks = 100;
        private const int CooldownMaxBlocks = 1000;

        /// <summary>FIX 3: Tracks per-candidate API readiness — (firstSuccessUtcTicks, consecutiveSuccessCount).
        /// A candidate must have ≥3 consecutive successful version checks AND ≥30s since first success before promotion.</summary>
        private static readonly ConcurrentDictionary<string, (long FirstSuccessUtcTicks, int ConsecutiveSuccesses)> _valApiReadiness = new();
        private const int RequiredReadinessChecks = 3;
        private const int RequiredReadinessSeconds = 30;

        /// <summary>
        /// CONSENSUS-V2 (Fix #2): Atomic slot reservation for caster promotions.
        /// The window between the MaxCasters check at the top of EvaluateCasterPool and the
        /// final BlockCasters.Add(...) is several seconds long (port + version + readiness +
        /// propose + notify HTTP round-trips). Two concurrent EvaluateCasterPool tasks (or two
        /// peer casters racing to promote different candidates) can both pass the count check
        /// and both .Add(), exceeding MaxCasters. This lock + claim-slot serializes
        /// promotion attempts on a single node and lets the helper AddBlockCasterIfRoomAndUnique
        /// re-check capacity atomically just before mutating the bag.
        /// </summary>
        private static readonly object _promotionLock = new();
        private static string? _inFlightPromotionAddress; // guarded by _promotionLock

        /// <summary>
        /// CONSENSUS-V2 (Fix #2): Adds <paramref name="newCaster"/> to <see cref="Globals.BlockCasters"/>
        /// only if (a) the pool isn't full and (b) no entry already exists for the same validator
        /// address. Both checks happen under <see cref="_promotionLock"/> so they're atomic with
        /// respect to other promotion attempts on this node. Returns true only when the caster
        /// was actually added.
        /// </summary>
        /// <summary>Pure: before any record exists, everyone; afterwards, members of the governing committee or of the newest record.</summary>
        internal static bool IsRecordMember(string address, HashSet<string>? committee, CasterMembershipRecord? head)
        {
            if (committee == null && head == null) return true;
            if (committee != null && committee.Contains(address)) return true;
            return head?.Casters?.Any(c => c.Address == address) == true;
        }

        internal static bool AddBlockCasterIfRoomAndUnique(Peers newCaster)
        {
            if (newCaster == null || string.IsNullOrEmpty(newCaster.ValidatorAddress))
                return false;

            lock (_promotionLock)
            {
                // 6/5-OVERFLOW FIX: normalize the IP before storing/comparing. Entries arrive in
                // both "::ffff:x.x.x.x" and clean forms depending on origin, so a raw string
                // compare lets the same caster in twice under two IP spellings.
                // Every entry of the live list is dialed at its PeerIP, so one that carries an address carries an IP
                // address: it is read from the text as given and kept in dotted form.
                newCaster.PeerIP ??= "";
                if (newCaster.PeerIP.Length > 0)
                {
                    if (!InputValidationHelper.TryGetPeerIP(newCaster.PeerIP, out var peerIp))
                    {
                        CasterLogUtility.Log(
                            $"AddBlockCasterIfRoomAndUnique REJECT — the address given for {newCaster.ValidatorAddress} is not an IP address.",
                            "CasterFlow");
                        return false;
                    }
                    newCaster.PeerIP = peerIp;
                }

                if (Globals.BlockCasters.Count >= MaxCasters)
                {
                    CasterLogUtility.Log(
                        $"AddBlockCasterIfRoomAndUnique REJECT — pool full ({Globals.BlockCasters.Count}/{MaxCasters}). candidate={newCaster.ValidatorAddress}",
                        "CasterFlow");
                    return false;
                }
                // Record era: nobody enters the live caster list without a record entry (a live non-member's votes and
                // block answers counted at the mainnet fork, Oct 1: RVGy4). The newest signed record counts too: a
                // rotation is reconciled into the live list when it is appended, a few blocks before it takes effect.
                if (!IsRecordMember(newCaster.ValidatorAddress, CasterMembershipStore.GetCommitteeForHeight((Globals.LastBlock?.Height ?? 0) + 1),
                        CasterMembershipStore.GetCurrent()))
                {
                    CasterLogUtility.Log(
                        $"AddBlockCasterIfRoomAndUnique REJECT — {newCaster.ValidatorAddress} is not in the membership record.",
                        "CasterFlow");
                    return false;
                }
                if (Globals.BlockCasters.Any(c => c.ValidatorAddress == newCaster.ValidatorAddress ||
                    (!string.IsNullOrEmpty(newCaster.PeerIP) && (c.PeerIP ?? "").Replace("::ffff:", "") == newCaster.PeerIP)))
                {
                    CasterLogUtility.Log(
                        $"AddBlockCasterIfRoomAndUnique REJECT — duplicate. candidate={newCaster.ValidatorAddress}",
                        "CasterFlow");
                    return false;
                }
                Globals.BlockCasters.Add(newCaster);
                CasterLogUtility.Log(
                    $"AddBlockCasterIfRoomAndUnique OK — added {newCaster.ValidatorAddress} ({Globals.BlockCasters.Count}/{MaxCasters})",
                    "CasterFlow");

                // FIX: Hydrate NetworkValidator entry immediately on caster promotion.
                // Without this, a newly-promoted validator's NetworkValidator entry may have
                // IsFullyTrusted=false or LastSeen=0, causing GenerateProofsFromNetworkValidatorsLegacy()
                // to filter it out of allProofs. The validator would be unable to win blocks
                // until the organic trust-building process completes (~40-60 minutes).
                // Being promoted to caster is strong proof of liveness, so we set both flags now.
                if (!string.IsNullOrEmpty(newCaster.ValidatorAddress))
                {
                    var now = TimeUtil.GetTime();
                    if (Globals.NetworkValidators.TryGetValue(newCaster.ValidatorAddress, out var nv))
                    {
                        nv.IsFullyTrusted = true;
                        nv.LastSeen = now;
                        nv.CheckFailCount = 0;
                        Globals.NetworkValidators[newCaster.ValidatorAddress] = nv;
                        CasterLogUtility.Log(
                            $"Hydrated NetworkValidator for promoted caster {newCaster.ValidatorAddress}: IsFullyTrusted=true LastSeen={now}",
                            "CasterFlow");
                    }
                    else if (!string.IsNullOrEmpty(newCaster.PeerIP))
                    {
                        // Caster not yet in NetworkValidators — create a minimal trusted entry
                        // so it immediately appears in allProofs for winner selection.
                        var newNv = new Models.NetworkValidator
                        {
                            Address = newCaster.ValidatorAddress,
                            IPAddress = (newCaster.PeerIP ?? "").Replace("::ffff:", ""),
                            PublicKey = Models.NetworkValidator.BoundPublicKey(newCaster.ValidatorAddress, newCaster.ValidatorPublicKey), // VX-15
                            IsFullyTrusted = true,
                            LastSeen = now,
                            CheckFailCount = 0,
                            FirstSeenAtHeight = Globals.LastBlock?.Height ?? 0,
                            FirstSeenAt = now,
                            FirstAdvertised = now,
                        };
                        Globals.NetworkValidators[newCaster.ValidatorAddress] = newNv;
                        CasterLogUtility.Log(
                            $"Created NetworkValidator for promoted caster {newCaster.ValidatorAddress} (IP={newNv.IPAddress}): IsFullyTrusted=true",
                            "CasterFlow");
                    }

                    // Also clear the proof cache so the next proof generation picks up the new validator immediately
                    Utilities.ProofUtility.ClearProofGenerationCache();
                }

                return true;
            }
        }

        /// <summary>Result of a version check distinguishing connectivity failure from genuine version mismatch.</summary>
        internal enum VersionCheckResult
        {
            /// <summary>Version is current.</summary>
            Ok,
            /// <summary>Got a response but version is outdated.</summary>
            Outdated,
            /// <summary>Could not reach the node (timeout, connection refused, etc.).</summary>
            Unreachable
        }

        /// <summary>
        /// Detailed version check result, including the discovered version string (if any).
        /// Used by <see cref="EvaluateCasterPool"/> to stamp <see cref="Peers.WalletVersion"/>
        /// on newly-promoted casters so they aren't silently filtered out of proof generation.
        /// </summary>
        internal readonly struct VersionCheckInfo
        {
            public VersionCheckResult Status { get; }
            public string Version { get; }

            public VersionCheckInfo(VersionCheckResult status, string version)
            {
                Status = status;
                Version = version ?? "";
            }
        }


        /// <summary>Deterministic JSON for <see cref="CasterInfo"/> lists (must match on promoter and promoted node).</summary>
        internal static string GetCanonicalCasterListJson(IEnumerable<CasterInfo> list)
        {
            var ordered = list
                .OrderBy(c => c.Address ?? "", StringComparer.Ordinal)
                .Select(c => new { Address = c.Address ?? "", PeerIP = c.PeerIP ?? "", PublicKey = c.PublicKey ?? "" });
            return JsonConvert.SerializeObject(ordered, Formatting.None);
        }

        /// <summary>Idempotent refresh when crossing a 100-block boundary (caster monitor loop).</summary>
        public static async Task RefreshIfDueAsync()
        {
            var h = Globals.LastBlock.Height;
            if (h <= 0 || h % 100 != 0 || h == _lastRefreshAtHeight)
                return;
            _lastRefreshAtHeight = h;
            await ValidatorNode.GetBlockcasters().ConfigureAwait(false);
            Globals.SyncKnownCastersFromBlockCasters();
        }

        /// <summary>
        /// Called periodically from <see cref="BlockcasterNode.MonitorCasters"/>. Height-gated: one evaluation per block height.
        /// </summary>
        public static async Task EvaluateCasterPool()
        {
            if (!Globals.IsBlockCaster)
            {
                CasterLogUtility.Log($"EvalTick SKIP — IsBlockCaster=false. Self={Globals.ValidatorAddress}", "CasterFlow");
                return;
            }
            if (string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                CasterLogUtility.Log("EvalTick SKIP — ValidatorAddress is empty", "CasterFlow");
                return;
            }

            var currentHeight = Globals.LastBlock.Height;
            if (currentHeight < 0)
                return;
            if (currentHeight == _lastEvaluationHeight)
                return;
            _lastEvaluationHeight = currentHeight;

            try
            {
                var currentCasters = Globals.BlockCasters.ToList();
                var currentCasterAddrs = currentCasters.Select(c => c.ValidatorAddress ?? "?").ToList();
                var netValCount = Globals.NetworkValidators.Count;
                CasterLogUtility.Log(
                    $"EvalTick height={currentHeight} | Self={Globals.ValidatorAddress} | IsBlockCaster=true | " +
                    $"BlockCasters.Count={currentCasters.Count}/{MaxCasters} addrs=[{string.Join(",", currentCasterAddrs)}] | " +
                    $"NetworkValidators.Count={netValCount}",
                    "CasterFlow");
                ConsoleWriterService.OutputValCaster(
                    $"[CasterFlow] EvalTick height={currentHeight} casters={currentCasters.Count}/{MaxCasters} vals={netValCount}");

                if (currentCasters.Count >= MaxCasters)
                {
                    CasterLogUtility.Log($"EvalTick SKIP — caster pool full ({currentCasters.Count}/{MaxCasters})", "CasterFlow");
                    return;
                }

                // SEAT-HEAL (Sep 30): the record, not the live list, says whether a seat is free — a member evicted from
                // the live list still holds its seat until a signed removal. Promoting into a full record failed at
                // append and locked the signers for 10 minutes. One proposer, one candidate, at most once a minute.
                var seatHead = CasterMembershipStore.GetCurrent();
                if (seatHead != null)
                {
                    var seatRefusal = CasterSeatService.PromotionRefusal();
                    if (seatRefusal != null)
                    {
                        CasterLogUtility.Log($"EvalTick SKIP — {seatRefusal}", "CasterFlow");
                        return;
                    }
                }

                var validators = Globals.NetworkValidators.Values.ToList();
                if (!validators.Any())
                {
                    CasterLogUtility.Log("EvalTick SKIP — NetworkValidators is empty", "CasterFlow");
                    return;
                }

                var currentCasterAddresses = currentCasters
                    .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress))
                    .Select(c => c.ValidatorAddress!)
                    .ToHashSet();
                // Record members are not candidates even while missing from the live list.
                foreach (var member in seatHead?.Casters ?? new List<CasterInfo>())
                    currentCasterAddresses.Add(member.Address);

                // From the seats' roles height a caster candidate is a seat in force at the next block (ValidatorSeats).
                var seatHeight = (Globals.LastBlock?.Height ?? 0) + 1;
                var candidates = validators
                    .Where(v => !string.IsNullOrEmpty(v.Address)
                             && !string.IsNullOrEmpty(v.IPAddress)
                             && !string.IsNullOrEmpty(v.PublicKey)
                             && !currentCasterAddresses.Contains(v.Address)
                             && v.CheckFailCount < 10
                             && v.IsFullyTrusted
                             && (seatHeight < Globals.SeatRolesHeight || ValidatorSeats.IsSeatAt(v.Address, seatHeight))
                             // From the burn height a slashed or exited validator is never promoted: it would be removed at once.
                             && ValidatorBond.DepartedAmong(new[] { v.Address }, seatHeight).Count == 0)
                    .ToList();

                // Emit per-validator filter diagnostics so it's obvious why a validator isn't in the candidate pool.
                foreach (var v in validators)
                {
                    if (currentCasterAddresses.Contains(v.Address ?? ""))
                        continue; // already a caster — not interesting
                    var reasons = new List<string>();
                    if (string.IsNullOrEmpty(v.Address)) reasons.Add("no-address");
                    if (string.IsNullOrEmpty(v.IPAddress)) reasons.Add("no-ip");
                    if (string.IsNullOrEmpty(v.PublicKey)) reasons.Add("no-pubkey");
                    if (v.CheckFailCount >= 10) reasons.Add($"checkFailCount={v.CheckFailCount}");
                    if (!v.IsFullyTrusted) reasons.Add("!IsFullyTrusted");
                    if (reasons.Count > 0)
                    {
                        CasterLogUtility.Log(
                            $"  filter-out val={v.Address ?? "?"} ip={v.IPAddress ?? "?"} reasons=[{string.Join(",", reasons)}]",
                            "CasterFlow");
                    }
                }

                if (!candidates.Any())
                {
                    CasterLogUtility.Log($"EvalTick END — 0 eligible candidates (of {validators.Count} validators, {currentCasterAddresses.Count} already casters)", "CasterFlow");
                    return;
                }

                CasterLogUtility.Log($"EvalTick — {candidates.Count} eligible candidate(s): [{string.Join(",", candidates.Select(c => c.Address))}]", "CasterFlow");


                var rankedCandidates = candidates
                    .Select(v => new { Validator = v, Balance = AccountStateTrei.GetAccountBalance(v.Address) })
                    .ToList();

                // Emit balance-gate diagnostics for each eligible candidate.
                foreach (var c in rankedCandidates)
                {
                    if (c.Balance < MinCasterBalance)
                    {
                        CasterLogUtility.Log(
                            $"  balance-gate FAIL val={c.Validator.Address} balance={c.Balance} < min={MinCasterBalance}",
                            "CasterFlow");
                    }
                    else
                    {
                        CasterLogUtility.Log(
                            $"  balance-gate PASS val={c.Validator.Address} balance={c.Balance}",
                            "CasterFlow");
                    }
                }

                // CONSENSUS-V2 (Fix #1): Deterministic candidate ordering. ConcurrentDictionary
                // enumeration is non-deterministic; without a stable secondary sort key, two
                // casters iterating the same NetworkValidators set could pick different "first"
                // candidates when balances tie (very common at bootstrap). Lexicographic
                // ordinal sort on the address breaks ties identically across all casters.
                rankedCandidates = rankedCandidates
                    .Where(x => x.Balance >= MinCasterBalance)
                    .OrderByDescending(x => x.Balance)
                    .ThenBy(x => x.Validator.Address ?? "", StringComparer.Ordinal)
                    .ToList();

                // From the draw's gate a vacant seat goes to the next address in the term's draw order and nobody else
                // (VreeElection.DrawRefusal): the committee may fill the seat or leave it empty, not choose who fills it.
                if (seatHead != null && currentHeight + 1 >= Globals.DrawnCommitteeHeight
                    && VreeElection.NextFill(seatHead, CasterMembershipStore.GetBySeq) is var drawn
                    && VreeElection.TermOf(seatHead, CasterMembershipStore.GetBySeq)?.ChangeType == VreeElection.DrawnTermChangeType)
                {
                    rankedCandidates = rankedCandidates.Where(x => string.Equals(x.Validator.Address, drawn, StringComparison.Ordinal)).ToList();
                    CasterLogUtility.Log($"EvalTick — drawn term: the next seat goes to {drawn ?? "nobody (the draw order is used up)"}; {(rankedCandidates.Count == 0 ? "not an eligible candidate here, the seat stays empty" : "eligible")}", "CasterFlow");
                }

                int slotsAvailable = seatHead != null ? 1 : MaxCasters - currentCasters.Count;
                // FIX A: Iterate ALL ranked candidates (not .Take(slotsAvailable)) so that
                // cooldown-blocked candidates don't waste promotion slots. We promote up to
                // slotsAvailable and skip any that fail checks.
                CasterLogUtility.Log(
                    $"EvalTick — slotsAvailable={slotsAvailable}, attempting promotion of {rankedCandidates.Count} candidate(s): [{string.Join(",", rankedCandidates.Select(p => p.Validator.Address))}]",
                    "CasterFlow");

                int promoted = 0;
                foreach (var candidate in rankedCandidates)
                {
                    if (promoted >= slotsAvailable)
                    {
                        CasterLogUtility.Log($"  <<  STOP — all {slotsAvailable} slot(s) filled", "CasterFlow");
                        break;
                    }

                    var v = candidate.Validator;
                    var ip = v.IPAddress.Replace("::ffff:", "");

                    // CONSENSUS-V2 (Fix #2): Atomic in-flight claim. Only one promotion per node may
                    // be mid-flight at a time. This prevents a parallel EvaluateCasterPool task on
                    // this same node from racing with us; it also bounds the window during which
                    // BlockCasters.Count check can lie (since the long HTTP gates run inside the
                    // claim and the final add re-checks under lock via AddBlockCasterIfRoomAndUnique).
                    bool claimed;
                    lock (_promotionLock)
                    {
                        if (Globals.BlockCasters.Count >= MaxCasters)
                        {
                            CasterLogUtility.Log($"  <<  ABORT — pool filled to {Globals.BlockCasters.Count}/{MaxCasters} during iteration", "CasterFlow");
                            break;
                        }
                        if (_inFlightPromotionAddress != null)
                        {
                            CasterLogUtility.Log($"  <<  SKIP — another promotion in-flight ({_inFlightPromotionAddress})", "CasterFlow");
                            // Skip this iteration; outer loop will move on (don't break — give
                            // a different candidate a chance once the in-flight one finishes).
                            claimed = false;
                        }
                        else
                        {
                            _inFlightPromotionAddress = v.Address;
                            claimed = true;
                        }
                    }
                    if (!claimed)
                        continue;

                    bool addedToPool = false;
                    try
                    {

                    CasterLogUtility.Log(
                        $"  >> Candidate {v.Address} ip={ip} balance={candidate.Balance} firstSeen={v.FirstSeenAtHeight} now={currentHeight} maturityΔ={(v.FirstSeenAtHeight > 0 ? currentHeight - v.FirstSeenAtHeight : -1)}/{MaturityBlocks}",
                        "CasterFlow");
                    ConsoleWriterService.OutputValCaster($"[CasterFlow] Promoting candidate {v.Address} ({ip})…");

                    // Promotion cooldown: skip candidates with repeated version/port failures
                    if (_promotionCooldowns.TryGetValue(v.Address, out var cooldown)
                        && cooldown.CooldownUntilHeight > currentHeight)
                    {
                        CasterLogUtility.Log(
                            $"  <<  SKIP — promotion cooldown until height {cooldown.CooldownUntilHeight} (fails={cooldown.FailCount})",
                            "CasterFlow");
                        continue;
                    }

                    // Maturity gate: don't promote validators that just connected.
                    // They need time to sync their own NetworkValidators pool.
                    // SELF-HEAL: height OR wall-clock — a halted chain must still be able to promote.
                    if (!IsMatureCandidate(v, currentHeight, TimeUtil.GetTime(), out var maturityDetail))
                    {
                        CasterLogUtility.Log($"  <<  maturity=FAIL ({maturityDetail})", "CasterFlow");
                        ConsoleWriterService.OutputValCaster(
                            $"[CasterDiscovery] Candidate {v.Address} not mature enough ({maturityDetail}). Skipping.");
                        continue;
                    }
                    CasterLogUtility.Log($"     maturity=PASS ({maturityDetail})", "CasterFlow");

                    if (!PortUtility.IsPortOpen(ip, Globals.ValAPIPort))
                    {
                        CasterLogUtility.Log($"  <<  portOpen=FAIL {ip}:{Globals.ValAPIPort}", "CasterFlow");
                        ConsoleWriterService.OutputValCaster(
                            $"[CasterDiscovery] Candidate {v.Address} port check failed on {ip}:{Globals.ValAPIPort}");
                        TrackPromotionCooldown(v.Address, currentHeight);
                        continue;
                    }
                    CasterLogUtility.Log($"     portOpen=PASS {ip}:{Globals.ValAPIPort}", "CasterFlow");

                    // Version gate: reject candidates on outdated major versions.
                    // This prevents nodes that can't produce valid proofs from inflating the quorum.
                    // Capture the version string so we can stamp it on the new Peers entry —
                    // GenerateCasterProofs filters BlockCasters by WalletVersion, and an empty
                    // version silently excludes the caster from proof generation.
                    var candidateVersionResult = await CheckCandidateVersionDetailed(ip, v.Address);
                    if (candidateVersionResult.Status != VersionCheckResult.Ok)
                    {
                        CasterLogUtility.Log(
                            $"  <<  version={candidateVersionResult.Status} reported='{candidateVersionResult.Version}'",
                            "CasterFlow");
                        // FIX 3: Reset readiness on failure
                        _valApiReadiness.TryRemove(v.Address, out _);
                        // Track cooldown for unreachable nodes (outdated is a permanent problem until they upgrade)
                        if (candidateVersionResult.Status == VersionCheckResult.Unreachable)
                            TrackPromotionCooldown(v.Address, currentHeight);
                        // FIX: Confirmed-outdated validators should be excluded from future proof generation
                        // and promotion evaluation. Bump CheckFailCount past the filter thresholds so they
                        // stop appearing in EvalTick candidates and in GenerateProofsFromNetworkValidatorsLegacy.
                        // If they upgrade and reconnect, P2P gossip will re-add them with CheckFailCount=0.
                        if (candidateVersionResult.Status == VersionCheckResult.Outdated)
                        {
                            if (Globals.NetworkValidators.TryGetValue(v.Address, out var nvOutdated))
                                nvOutdated.CheckFailCount = 10;
                        }
                        continue;
                    }
                    CasterLogUtility.Log(
                        $"     version=PASS reported='{candidateVersionResult.Version}'",
                        "CasterFlow");
                    // Clear any promotion cooldown on success
                    _promotionCooldowns.TryRemove(v.Address, out _);

                    // FIX 3: HTTP-ready grace period — require ≥3 consecutive version check successes
                    // AND ≥30s since first success before allowing promotion.
                    var nowTicks = DateTime.UtcNow.Ticks;
                    var readiness = _valApiReadiness.AddOrUpdate(
                        v.Address,
                        _ => (nowTicks, 1),
                        (_, prev) => (prev.FirstSuccessUtcTicks, prev.ConsecutiveSuccesses + 1));
                    var readinessElapsed = TimeSpan.FromTicks(nowTicks - readiness.FirstSuccessUtcTicks).TotalSeconds;
                    if (readiness.ConsecutiveSuccesses < RequiredReadinessChecks || readinessElapsed < RequiredReadinessSeconds)
                    {
                        CasterLogUtility.Log(
                            $"  <<  apiReady=FAIL checks={readiness.ConsecutiveSuccesses}/{RequiredReadinessChecks} elapsed={readinessElapsed:F0}s/{RequiredReadinessSeconds}s",
                            "CasterFlow");
                        continue;
                    }
                    CasterLogUtility.Log(
                        $"     apiReady=PASS checks={readiness.ConsecutiveSuccesses}/{RequiredReadinessChecks} elapsed={readinessElapsed:F0}s/{RequiredReadinessSeconds}s",
                        "CasterFlow");

                    // Health gate: reject candidates that are out of sync or have clock skew.
                    if (!await CheckCandidateHealth(ip, v.Address))
                    {
                        CasterLogUtility.Log($"  <<  health=FAIL", "CasterFlow");
                        continue;
                    }
                    CasterLogUtility.Log($"     health=PASS", "CasterFlow");

                    // CONSENSUS-V2 (Fix #2): Cheap pre-check (definitive add re-checks under lock).
                    if (Globals.BlockCasters.Any(c => c.ValidatorAddress == v.Address))
                    {
                        CasterLogUtility.Log($"  <<  race-condition: already in BlockCasters (another thread promoted first)", "CasterFlow");
                        continue;
                    }

                    var newCaster = new Peers
                    {
                        PeerIP = ip,
                        IsValidator = true,
                        ValidatorAddress = v.Address,
                        ValidatorPublicKey = v.PublicKey,
                        FailCount = 0,
                        WalletVersion = candidateVersionResult.Version,
                    };

                    // FIX 5: Promotion agreement — propose to peer casters before promoting.
                    // All casters must agree on the same candidate to prevent segmented caster lists.
                    var agreementReached = await ProposePromotionToPeers(v.Address, ip, currentHeight).ConfigureAwait(false);
                    if (!agreementReached)
                    {
                        CasterLogUtility.Log($"  <<  promotionAgreement=FAIL — peer casters did not agree on candidate {v.Address}", "CasterFlow");
                        ConsoleWriterService.OutputValCaster(
                            $"[CasterDiscovery] Promotion agreement failed for {v.Address}. Skipping — will retry next height.");
                        continue;
                    }
                    CasterLogUtility.Log($"     promotionAgreement=PASS", "CasterFlow");

                    // Wave 3 RECORD-FIRST (ROTATION-LIVENESS, Sep 2026): the promotion becomes a
                    // majority-signed membership record BEFORE the candidate is told. The old order
                    // (notify → rotate) flipped the candidate to caster on 'accepted', then the
                    // rotation failed, the candidate found itself in nobody's committee, stood down,
                    // and was disavowed ~30 s later — a 4↔5 pool flap every ~35 s for eleven hours
                    // on mainnet, with round timing reset on every change. No-op in the legacy era.
                    if (seatHead != null)
                        CasterSeatService.NotePromotionAttempt();
                    var rotationOk = await CasterMembershipService.ProposeRotationAsync(
                        "Promotion", v.Address,
                        new CasterInfo { Address = v.Address, PeerIP = ip, PublicKey = v.PublicKey ?? "" });
                    if (!rotationOk)
                    {
                        TrackPromotionCooldown(v.Address, currentHeight);
                        CasterLogUtility.Log($"  <<  membership rotation FAILED for {v.Address} — promotion aborted (set unchanged, candidate not notified).", "CasterFlow");
                        ConsoleWriterService.OutputValCaster($"[CasterDiscovery] Promotion of {v.Address} aborted — membership record could not be signed by majority.");
                        continue;
                    }

                    // Notify the candidate and wait for acceptance. Only keep it in BlockCasters if
                    // the promoted node confirms (prevents "zombie casters"). If it refuses now that
                    // the record already carries it, undo with a Demotion rotation so record and
                    // live set stay consistent.
                    CasterLogUtility.Log($"     sending PromoteToCaster HTTP to {ip}…", "CasterFlow");
                    ConsoleWriterService.OutputValCaster($"[CasterFlow] → POST PromoteToCaster {ip}");
                    var (accepted, promotionUnreachable) = await NotifyPromotionAndAwaitAcceptance(ip, v.Address, newCaster).ConfigureAwait(false);
                    if (!accepted)
                    {
                        if (promotionUnreachable)
                        {
                            RevokeFullyTrustedValidatorState(v.Address, "PromoteToCaster unreachable or HTTP error");
                            TrackPromotionCooldown(v.Address, currentHeight);
                        }
                        CasterLogUtility.Log($"  <<  promotion REJECTED/failed by candidate (unreachable={promotionUnreachable})", "CasterFlow");
                        ConsoleWriterService.OutputValCaster(
                            $"[CasterDiscovery] Candidate {v.Address} at {ip} did not accept promotion. Not adding to caster pool.");

                        if (CasterMembershipStore.RecordEraActive)
                        {
                            var undone = await CasterMembershipService.ProposeRotationAsync("Demotion", v.Address, null);
                            CasterLogUtility.Log(
                                $"  <<  record-first rollback: Demotion rotation for {v.Address} " +
                                (undone ? "SUCCEEDED." : "FAILED — record still lists the candidate; eviction/heal will reconcile."),
                                "CasterFlow");
                        }
                        // The rotation reconcile may already have staged the candidate in the bag.
                        if (Globals.BlockCasters.Any(p => p.ValidatorAddress == v.Address))
                        {
                            Globals.BlockCasters = new ConcurrentBag<Peers>(Globals.BlockCasters.Where(p => p.ValidatorAddress != v.Address));
                            Globals.SyncKnownCastersFromBlockCasters();
                        }
                        continue;
                    }

                    // CONSENSUS-V2 (Fix #2): Atomic add via helper — re-checks Count<MaxCasters
                    // and uniqueness under _promotionLock just before mutating the bag, so two
                    // simultaneous promotion paths (e.g. local Eval + inbound promotion announce)
                    // can't blow past MaxCasters even if both passed earlier checks.
                    // Wave 3: in the record era the rotation reconcile may have already added the
                    // caster — a "duplicate" result is success in that case.
                    if (!AddBlockCasterIfRoomAndUnique(newCaster)
                        && !Globals.BlockCasters.Any(x => x.ValidatorAddress == v.Address))
                    {
                        CasterLogUtility.Log($"  <<  Atomic add failed (pool full or duplicate). Skipping.", "CasterFlow");
                        continue;
                    }
                    addedToPool = true;
                    Globals.SyncKnownCastersFromBlockCasters();

                    // CONSENSUS-V2 (Fix #3): Immediately broadcast the promotion to all peer casters
                    // so they merge the new caster into their own BlockCasters bag. Without this,
                    // peers only learn about the new caster on the next caster-list sync (up to 100
                    // blocks later), which leaves the consensus pool segmented in the meantime.
                    _ = Task.Run(async () =>
                    {
                        try { await BroadcastPromotionAnnouncement(newCaster, currentHeight).ConfigureAwait(false); }
                        catch (Exception bcEx)
                        {
                            CasterLogUtility.Log($"  promotion-announce broadcast failed: {bcEx.Message}", "CasterFlow");
                        }
                    });

                    // FIX: Push the last few blocks to the newly promoted caster so it can
                    // immediately participate in consensus. Without this, a newly promoted node
                    // that is 1-2 blocks behind will return body=0 for proof fetches, fail to
                    // generate proofs, and fail block fetch — creating a cascading failure cycle.
                    _ = Task.Run(async () =>
                    {
                        try { await PushRecentBlocksToPeer(ip, 3).ConfigureAwait(false); }
                        catch (Exception pushEx)
                        {
                            CasterLogUtility.Log($"  block-push to {ip} failed: {pushEx.Message}", "CasterFlow");
                        }
                    });

                    // CONSENSUS-V2 (Fix #4): Force an out-of-band validator-list sync on
                    // every existing caster immediately. Without this, the new caster knows
                    // only itself + bootstrap peers until the next 10-block cadence tick,
                    // and proof generation runs against a divergent NetworkValidators set.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await BlockcasterNode.SyncValidatorListsWithPeersAsync(currentHeight, force: true)
                                .ConfigureAwait(false);
                            CasterLogUtility.Log(
                                $"  post-promotion VALLIST-SYNC fired for {v.Address} at height {currentHeight}",
                                "CasterFlow");
                        }
                        catch (Exception svEx)
                        {
                            CasterLogUtility.Log(
                                $"  post-promotion VALLIST-SYNC FAILED for {v.Address}: {svEx.Message}",
                                "CasterFlow");
                        }
                    });

                    CasterLogUtility.Log(
                        $"  ✓ PROMOTED val={v.Address} ip={ip}. BlockCasters.Count now {Globals.BlockCasters.Count}/{MaxCasters}",
                        "CasterFlow");

                    ConsoleWriterService.OutputValCaster(
                        $"[CasterDiscovery] Promoted {v.Address} (balance: {candidate.Balance}) to caster. Pool: {Globals.BlockCasters.Count}/{MaxCasters}");
                    promoted++;
                    } // end inner try (Fix #2 in-flight scope)
                    finally
                    {
                        // CONSENSUS-V2 (Fix #2): Always release the in-flight slot so the next
                        // candidate iteration can claim it, even if any gate above threw or returned.
                        lock (_promotionLock)
                        {
                            if (_inFlightPromotionAddress == v.Address)
                                _inFlightPromotionAddress = null;
                        }
                    }
                }

            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"EvaluateCasterPool error: {ex.Message}", "CasterDiscoveryService");
            }
        }

        /// <summary>
        /// Checks a candidate's clock skew and validator pool health before promotion.
        /// Returns true only if the candidate has acceptable clock sync and a healthy validator pool.
        /// </summary>
        internal static async Task<bool> CheckCandidateHealth(string ip, string address)
        {
            if (!InputValidationHelper.IsPeerIPAddress(ip))
                return false;
            // Clock skew check: query the candidate's block height and compare timestamps
            try
            {
                using var client = Globals.HttpClientFactory.CreateClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

                // Use CasterReadyCheck which returns Height, Ready, Address
                var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/CasterReadyCheck/{Globals.LastBlock.Height}";
                var response = await client.GetAsync(uri, cts.Token);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync();
                    if (!string.IsNullOrEmpty(body) && body != "0")
                    {
                        var status = Newtonsoft.Json.JsonConvert.DeserializeAnonymousType(body, new { Height = 0L, Ready = false, Address = "" });
                        if (status != null)
                        {
                            // Height skew check: if the candidate is >5 blocks behind, reject
                            var heightDiff = Math.Abs(Globals.LastBlock.Height - status.Height);
                            if (heightDiff > 5)
                            {
                                ConsoleWriterService.OutputValCaster(
                                    $"[CasterDiscovery] HealthCheck: Candidate {address} at {ip} is {heightDiff} blocks behind (theirs={status.Height}, ours={Globals.LastBlock.Height}). Skipping.");
                                return false;
                            }
                        }
                    }
                }
                else
                {
                    ConsoleWriterService.OutputValCaster(
                        $"[CasterDiscovery] HealthCheck: Candidate {address} at {ip} — CasterReadyCheck returned {response.StatusCode}. Skipping.");
                    return false;
                }
            }
            catch (Exception ex)
            {
                ConsoleWriterService.OutputValCaster(
                    $"[CasterDiscovery] HealthCheck: Candidate {address} at {ip} — unreachable: {ex.Message}. Skipping.");
                return false;
            }

            return true;
        }

        /// <summary>Minimum number of validators a node must know about to be a useful caster.</summary>
        public const int MinValidatorPoolSize = 2;

        /// <summary>
        /// Checks a candidate's wallet version via HTTP before promotion.
        /// Returns true if the candidate is on a compatible major version.
        /// </summary>
        internal static async Task<bool> CheckCandidateVersion(string ip, string address)
        {
            var result = await CheckCandidateVersionDetailed(ip, address);
            return result.Status == VersionCheckResult.Ok;
        }

        /// <summary>
        /// Checks a candidate's wallet version via HTTP, returning a detailed result
        /// that distinguishes between connectivity failure and genuine version mismatch,
        /// and includes the discovered version string when reachable.
        /// </summary>
        internal static async Task<VersionCheckInfo> CheckCandidateVersionDetailed(string ip, string address)
        {
            if (!InputValidationHelper.IsPeerIPAddress(ip))
                return new VersionCheckInfo(VersionCheckResult.Unreachable, "");
            try
            {
                using var client = Globals.HttpClientFactory.CreateClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetWalletVersion";
                var response = await client.GetAsync(uri, cts.Token);
                if (response == null || !response.IsSuccessStatusCode)
                {
                    // FIX C: Distinguish HTTP 404 (endpoint doesn't exist — incompatible software)
                    // from other errors (timeout, 500, etc. — possibly transient).
                    // 404 means the node fundamentally can't participate → treat as Outdated (permanent).
                    var statusCode = response?.StatusCode;
                    var isNotFound = statusCode == System.Net.HttpStatusCode.NotFound;
                    var classification = isNotFound ? VersionCheckResult.Outdated : VersionCheckResult.Unreachable;
                    ConsoleWriterService.OutputValCaster(
                        $"[CasterDiscovery] VersionGate: Candidate {address} at {ip} — GetWalletVersion returned {statusCode} → {classification}. Skipping.");
                    return new VersionCheckInfo(classification, "");
                }
                var peerVersion = await response.Content.ReadAsStringAsync();
                if (string.IsNullOrEmpty(peerVersion) || !ProofUtility.IsMajorVersionCurrent(peerVersion))
                {
                    ConsoleWriterService.OutputValCaster(
                        $"[CasterDiscovery] VersionGate: Candidate {address} at {ip} reports version '{peerVersion}' — outdated (need major >= {Globals.MajorVer}). Skipping.");
                    return new VersionCheckInfo(VersionCheckResult.Outdated, peerVersion ?? "");
                }

                // A2: also require a matching consensus version. 404 = old binary → Outdated;
                // transient errors → Unreachable (retry/threshold path), same as above.
                var consUri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetConsensusVersion";
                var consResponse = await client.GetAsync(consUri, cts.Token);
                if (consResponse == null || !consResponse.IsSuccessStatusCode)
                {
                    var consClassification = consResponse?.StatusCode == System.Net.HttpStatusCode.NotFound
                        ? VersionCheckResult.Outdated
                        : VersionCheckResult.Unreachable;
                    ConsoleWriterService.OutputValCaster(
                        $"[CasterDiscovery] VersionGate: Candidate {address} at {ip} — GetConsensusVersion returned {consResponse?.StatusCode} → {consClassification}. Skipping.");
                    return new VersionCheckInfo(consClassification, peerVersion);
                }
                var peerConsVer = (await consResponse.Content.ReadAsStringAsync())?.Trim().Trim('"');
                if (!int.TryParse(peerConsVer, out var parsedConsVer) || parsedConsVer != Globals.ConsensusVersion)
                {
                    ConsoleWriterService.OutputValCaster(
                        $"[CasterDiscovery] VersionGate: Candidate {address} at {ip} reports consensus version '{peerConsVer}' (need {Globals.ConsensusVersion}) — outdated. Skipping.");
                    return new VersionCheckInfo(VersionCheckResult.Outdated, peerVersion);
                }

                return new VersionCheckInfo(VersionCheckResult.Ok, peerVersion);
            }
            catch (Exception ex)
            {
                ConsoleWriterService.OutputValCaster(
                    $"[CasterDiscovery] VersionGate: Candidate {address} at {ip} — unreachable: {ex.Message}. Skipping.");
                return new VersionCheckInfo(VersionCheckResult.Unreachable, "");
            }
        }


        /// <summary>
        /// Increments the promotion failure counter for a candidate and sets an exponential
        /// cooldown once the threshold is reached. Called on port-check and version-check failures.
        /// </summary>
        private static void TrackPromotionCooldown(string address, long currentHeight)
        {
            var updated = _promotionCooldowns.AddOrUpdate(
                address,
                _ => (1, 0L),
                (_, prev) => (prev.FailCount + 1, prev.CooldownUntilHeight));

            if (updated.FailCount >= CooldownFailThreshold)
            {
                var exponent = Math.Min(updated.FailCount - CooldownFailThreshold, 10);
                var cooldownBlocks = Math.Min(CooldownBaseBlocks * (1 << exponent), CooldownMaxBlocks);
                var cooldownUntil = currentHeight + cooldownBlocks;
                _promotionCooldowns[address] = (updated.FailCount, cooldownUntil);
                CasterLogUtility.Log(
                    $"  cooldown SET for {address}: {cooldownBlocks} blocks (until height {cooldownUntil}, fails={updated.FailCount})",
                    "CasterFlow");
            }
        }

        /// <summary>
        /// Periodically audits existing casters and removes any on outdated major versions.
        /// Called from MonitorCasters or EvaluateCasterPool to keep the pool clean.
        /// Uses a retry-tolerant approach: connectivity failures must occur <see cref="AuditFailThreshold"/>
        /// consecutive times before demotion. Genuine version mismatches demote immediately.
        /// </summary>
        public static async Task AuditExistingCasterVersions()
        {
            if (!Globals.IsBlockCaster)
                return;

            var casters = Globals.BlockCasters.ToList();
            var toRemove = new List<string>();
            var removalReasons = new Dictionary<string, string>();

            foreach (var caster in casters)
            {
                if (string.IsNullOrEmpty(caster.PeerIP) || string.IsNullOrEmpty(caster.ValidatorAddress))
                    continue;

                // Don't audit ourselves
                if (caster.ValidatorAddress == Globals.ValidatorAddress)
                    continue;

                var ip = caster.PeerIP.Replace("::ffff:", "");
                var result = await CheckCandidateVersionDetailed(ip, caster.ValidatorAddress);

                // If the audit succeeded and we got a non-empty version string back,
                // opportunistically hydrate the cached Peers.WalletVersion so
                // ProofUtility.GenerateCasterProofs can keep trusting this caster
                // after a fresh promotion/restart cycle.
                if (result.Status == VersionCheckResult.Ok
                    && !string.IsNullOrEmpty(result.Version)
                    && string.IsNullOrEmpty(caster.WalletVersion))
                {
                    caster.WalletVersion = result.Version;
                }

                switch (result.Status)
                {

                    case VersionCheckResult.Ok:
                        // Reset failure counter on success
                        _auditFailCounts.TryRemove(caster.ValidatorAddress, out _);
                        break;

                    case VersionCheckResult.Outdated:
                        // Genuine version mismatch — demote immediately
                        CasterSeatService.NoteOutdated(caster.ValidatorAddress);
                        toRemove.Add(caster.ValidatorAddress);
                        removalReasons[caster.ValidatorAddress] = "outdated version";
                        _auditFailCounts.TryRemove(caster.ValidatorAddress, out _);
                        break;

                    case VersionCheckResult.Unreachable:
                        // SEAT-HEAL: in the record era an unreachable member is timed by CasterSeatService and removed
                        // after its grace period; this audit no longer races it with a 3-strike demotion.
                        if (CasterMembershipStore.RecordEraActive)
                            break;
                        // Connectivity failure — only demote after consecutive failures
                        var failCount = _auditFailCounts.AddOrUpdate(
                            caster.ValidatorAddress, 1, (_, c) => c + 1);

                        if (failCount >= AuditFailThreshold)
                        {
                            toRemove.Add(caster.ValidatorAddress);
                            removalReasons[caster.ValidatorAddress] = $"unreachable ({failCount} consecutive failures)";
                            _auditFailCounts.TryRemove(caster.ValidatorAddress, out _);
                        }
                        else
                        {
                            ConsoleWriterService.OutputValCaster(
                                $"[CasterDiscovery] VersionAudit: Caster {caster.ValidatorAddress} unreachable (attempt {failCount}/{AuditFailThreshold}). Not demoting yet.");
                        }
                        break;
                }
            }

                if (toRemove.Count > 0)
            {
                // Wave 3 RECORD-FIRST: each demotion must become a majority-signed membership
                // record before the live set mutates. Rotations that fail are deferred to the
                // next audit cycle (set stays consistent). Legacy era: no-op, all pass.
                if (CasterMembershipStore.RecordEraActive)
                {
                    var rotated = new List<string>();
                    foreach (var addr in toRemove)
                    {
                        if (await CasterMembershipService.ProposeRotationAsync("Demotion", addr, null))
                            rotated.Add(addr);
                        else
                            CasterLogUtility.Log($"[CasterDiscovery] VersionAudit: demotion of {addr} DEFERRED — membership rotation not signed by majority.", "MEMBERSHIP");
                    }
                    toRemove = rotated;
                    if (toRemove.Count == 0)
                        return;
                }

                var remaining = casters
                    .Where(c => !toRemove.Contains(c.ValidatorAddress ?? ""))
                    .ToList();
                var nBag = new System.Collections.Concurrent.ConcurrentBag<Peers>();
                foreach (var x in remaining)
                    nBag.Add(x);
                Globals.BlockCasters = nBag;
                Globals.SyncKnownCastersFromBlockCasters();

                foreach (var addr in toRemove)
                {
                    var reason = removalReasons.GetValueOrDefault(addr, "unknown");
                    ConsoleWriterService.OutputValCaster(
                        $"[CasterDiscovery] VersionAudit: Demoted caster {addr} — {reason}.");
                    RevokeFullyTrustedValidatorState(addr, $"version audit demotion ({reason})");
                }

                // Broadcast demotion to all remaining casters so they remove the node too
                await BroadcastDemotions(toRemove).ConfigureAwait(false);

                // Re-evaluate to fill slots
                _lastEvaluationHeight = long.MinValue;
                await EvaluateCasterPool().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Clears fully-trusted status for a validator that left the caster pool or could not be reached
        /// for promotion. They exit proof quorum and caster promotion until gossip/chain restores trust.
        /// </summary>
        private static void RevokeFullyTrustedValidatorState(string validatorAddress, string reason)
        {
            if (string.IsNullOrEmpty(validatorAddress) || validatorAddress == "unknown")
                return;
            if (!Globals.NetworkValidators.TryGetValue(validatorAddress, out var nv))
                return;
            nv.IsFullyTrusted = false;
            nv.CheckFailCount = Math.Max(nv.CheckFailCount, 4);
            nv.LastSeen = 0;
            Globals.NetworkValidators[validatorAddress] = nv;
            ProofUtility.ClearProofGenerationCache();
            CasterLogUtility.Log(
                $"NetworkValidator trust revoked for {validatorAddress}: {reason}",
                "CasterFlow");
        }

        /// <summary>
        /// Sends a promotion notification to the candidate and waits for acceptance.
        /// Returns (true, false) only if the candidate responds with an acceptance confirmation.
        /// <paramref name="unreachable"/> is true when the HTTP call failed (offline, timeout, non-success status).
        /// </summary>
        private static async Task<(bool accepted, bool unreachable)> NotifyPromotionAndAwaitAcceptance(string peerIP, string address, Peers newCaster)
        {
            try
            {
                var account = AccountData.GetLocalValidator();
                if (account == null)
                    return (false, false);
                var privateKey = account.GetPrivKey;
                if (privateKey == null || string.IsNullOrEmpty(account.PublicKey))
                    return (false, false);

                using var client = Globals.HttpClientFactory.CreateClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

                // Build the caster list INCLUDING the new candidate
                var existingCasters = Globals.BlockCasters.ToList()
                    .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress))
                    .Select(c => new CasterInfo
                    {
                        Address = c.ValidatorAddress!,
                        PeerIP = (c.PeerIP ?? "").Replace("::ffff:", ""),
                        PublicKey = c.ValidatorPublicKey ?? ""
                    })
                    .ToList();

                // Add the new candidate to the list (record-first: the rotation reconcile may have
                // staged it in BlockCasters already — never list it twice).
                if (!existingCasters.Any(c => c.Address == newCaster.ValidatorAddress))
                {
                    existingCasters.Add(new CasterInfo
                    {
                        Address = newCaster.ValidatorAddress!,
                        PeerIP = (newCaster.PeerIP ?? "").Replace("::ffff:", ""),
                        PublicKey = newCaster.ValidatorPublicKey ?? ""
                    });
                }

                var blockHeight = Globals.LastBlock.Height;
                var promoterAddress = Globals.ValidatorAddress ?? "";

                var casterListJson = GetCanonicalCasterListJson(existingCasters);
                var casterListHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(casterListJson))).ToLowerInvariant();
                var canonicalMessage = $"PROMOTE|{address}|{blockHeight}|{promoterAddress}|{casterListHashHex}";
                var signature = SignatureService.CreateSignature(canonicalMessage, privateKey, account.PublicKey);
                if (signature == "ERROR")
                    return (false, false);

                var promotion = new CasterPromotionRequest
                {
                    PromotedAddress = address,
                    BlockHeight = blockHeight,
                    CasterList = existingCasters,
                    PromoterAddress = promoterAddress,
                    PromoterSignature = signature,
                };

                var uri = $"http://{peerIP}:{Globals.ValAPIPort}/valapi/validator/PromoteToCaster";
                var json = JsonConvert.SerializeObject(promotion);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");

                CasterLogUtility.Log(
                    $"NotifyPromotion → POST {uri} | promotedAddr={address} promoterAddr={promoterAddress} height={blockHeight} casterListSize={existingCasters.Count} bodyBytes={json.Length}",
                    "CasterFlow");

                var response = await client.PostAsync(uri, content, cts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    CasterLogUtility.Log(
                        $"NotifyPromotion ← {response.StatusCode} body='{body}' (peer={peerIP})",
                        "CasterFlow");
                    // The PromoteToCaster endpoint returns "accepted" if the node accepted the promotion
                    if (!string.IsNullOrEmpty(body) && body.Contains("accepted", StringComparison.OrdinalIgnoreCase))
                    {
                        ConsoleWriterService.OutputValCaster(
                            $"[CasterDiscovery] Candidate {address} at {peerIP} ACCEPTED promotion.");
                        return (true, false);
                    }
                    else
                    {
                        ConsoleWriterService.OutputValCaster(
                            $"[CasterDiscovery] Candidate {address} at {peerIP} REJECTED promotion. Response: {body}");
                        return (false, false);
                    }
                }
                else
                {
                    string errBody = "";
                    try { errBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { }
                    CasterLogUtility.Log(
                        $"NotifyPromotion ← HTTP ERROR {response.StatusCode} body='{errBody}' (peer={peerIP})",
                        "CasterFlow");
                    ConsoleWriterService.OutputValCaster(
                        $"[CasterDiscovery] Candidate {address} at {peerIP} promotion request failed: {response.StatusCode}");
                    return (false, true);
                }
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"NotifyPromotion EXCEPTION peer={peerIP}: {ex.GetType().Name}: {ex.Message}", "CasterFlow");
                ErrorLogUtility.LogError($"NotifyPromotionAndAwaitAcceptance to {peerIP} failed: {ex.Message}", "CasterDiscoveryService");
                return (false, true);
            }
        }


        /// <summary>
        /// Broadcasts signed demotion notices to all peer casters so they remove the demoted node(s)
        /// simultaneously. This prevents caster list inconsistency across the network.
        /// </summary>
        private static async Task BroadcastDemotions(List<string> demotedAddresses)
        {
            if (!Globals.IsBlockCaster || string.IsNullOrEmpty(Globals.ValidatorAddress))
                return;

            var account = AccountData.GetLocalValidator();
            if (account == null)
                return;
            var privateKey = account.GetPrivKey;
            if (privateKey == null || string.IsNullOrEmpty(account.PublicKey))
                return;

            var peers = Globals.BlockCasters.ToList()
                .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress);

            var blockHeight = Globals.LastBlock.Height;

            foreach (var demotedAddr in demotedAddresses)
            {
                var canonicalMessage = $"DEMOTE|{demotedAddr}|{blockHeight}|{Globals.ValidatorAddress}";
                var signature = SignatureService.CreateSignature(canonicalMessage, privateKey, account.PublicKey);
                if (signature == "ERROR")
                    continue;

                var demotion = new CasterDemotionNotice
                {
                    DemotedAddress = demotedAddr,
                    BlockHeight = blockHeight,
                    DemoterAddress = Globals.ValidatorAddress,
                    DemotionSignature = signature,
                };

                var json = JsonConvert.SerializeObject(demotion);

                var tasks = peers.Select(async peer =>
                {
                    try
                    {
                        using var client = Globals.HttpClientFactory.CreateClient();
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        var ip = peer.PeerIP!.Replace("::ffff:", "");
                        var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/AnnounceCasterDemotion";
                        using var content = new StringContent(json, Encoding.UTF8, "application/json");
                        await client.PostAsync(uri, content, cts.Token).ConfigureAwait(false);
                    }
                    catch { /* best-effort */ }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            ConsoleWriterService.OutputValCaster($"[CasterDiscovery] Demotion notice broadcast for {demotedAddresses.Count} caster(s) to all peers.");
        }

        /// <summary>
        /// Handles a demotion notice received from a peer caster.
        /// Verifies the signature and removes the demoted caster from the local pool.
        /// </summary>
        public static async Task HandleDemotion(CasterDemotionNotice demotion)
        {
            if (string.IsNullOrEmpty(demotion.DemotedAddress) || string.IsNullOrEmpty(demotion.DemoterAddress))
                return;

            // Verify the demoter is a known caster
            var isTrustedDemoter = Globals.BlockCasters.Any(c => c.ValidatorAddress == demotion.DemoterAddress)
                || Globals.KnownCasters.Any(c => c.Address == demotion.DemoterAddress);
            if (!isTrustedDemoter)
            {
                ErrorLogUtility.LogError($"Demotion from untrusted address {demotion.DemoterAddress} — not in our caster set", "CasterDiscoveryService");
                return;
            }

            var canonicalMessage = $"DEMOTE|{demotion.DemotedAddress}|{demotion.BlockHeight}|{demotion.DemoterAddress}";
            if (!SignatureService.VerifySignature(demotion.DemoterAddress, canonicalMessage, demotion.DemotionSignature))
            {
                ErrorLogUtility.LogError($"Invalid demotion signature from {demotion.DemoterAddress}", "CasterDiscoveryService");
                return;
            }

            // Outside the record era no quorum stands behind a removal, so one caster's notice only hastens what this node
            // sees itself: the member outdated or past its absence grace by our observation, or failing our own audit.
            if (!CasterMembershipStore.RecordEraActive && !LegacyDemotionEvidence(demotion.DemotedAddress))
            {
                CasterLogUtility.Log($"DEMOTE: notice for {demotion.DemotedAddress} from {demotion.DemoterAddress} ignored — no evidence of our own for the removal.", "DEMOTE");
                return;
            }

            var refusal = CasterSeatService.DemotionNoticeRefusal(demotion.DemotedAddress, demotion.DemoterAddress, demotion.BlockHeight,
                Globals.LastBlock?.Height ?? 0, CasterMembershipStore.RecordEraActive, CasterMembershipStore.GetCurrent());
            if (refusal != null)
            {
                CasterLogUtility.Log($"DEMOTE: notice for {demotion.DemotedAddress} from {demotion.DemoterAddress} ignored — {refusal}.", "DEMOTE");
                return;
            }

            var casterList = Globals.BlockCasters.ToList();
            if (!casterList.Any(c => c.ValidatorAddress == demotion.DemotedAddress))
                return; // Already removed

            ConsoleWriterService.OutputValCaster(
                $"[CasterDiscovery] Received demotion notice for {demotion.DemotedAddress} from {demotion.DemoterAddress}. Removing...");

            var nCasterList = casterList
                .Where(c => c.ValidatorAddress != demotion.DemotedAddress)
                .ToList();
            var nBag = new ConcurrentBag<Peers>();
            foreach (var x in nCasterList)
                nBag.Add(x);
            Globals.BlockCasters = nBag;
            Globals.SyncKnownCastersFromBlockCasters();

            // Clear audit failure counter for the demoted address
            _auditFailCounts.TryRemove(demotion.DemotedAddress, out _);

            await OnCasterRemoved(demotion.DemotedAddress).ConfigureAwait(false);
        }

        /// <summary>This node's own evidence for a legacy-era demotion: seat evidence, or a failed audit of ours.</summary>
        internal static bool LegacyDemotionEvidence(string address) =>
            CasterSeatService.HasOwnRemovalEvidence(address, TimeUtil.GetTime())
            || (_auditFailCounts.TryGetValue(address, out var failures) && failures > 0);

        public static async Task OnCasterRemoved(string removedAddress)
        {
            ConsoleWriterService.OutputValCaster(
                $"[CasterDiscovery] Caster {removedAddress} removed. Evaluating pool for replacement...");

            RevokeFullyTrustedValidatorState(removedAddress, "removed from BlockCasters (eviction/demotion)");

            _lastEvaluationHeight = long.MinValue;
            await EvaluateCasterPool().ConfigureAwait(false);
        }

        public static async Task BroadcastDeparture()
        {
            if (!Globals.IsBlockCaster || string.IsNullOrEmpty(Globals.ValidatorAddress))
                return;

            var account = AccountData.GetLocalValidator();
            if (account == null)
                return;
            var privateKey = account.GetPrivKey;
            if (privateKey == null || string.IsNullOrEmpty(account.PublicKey))
                return;

            var peers = Globals.BlockCasters.ToList()
                .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress);

            var blockHeight = Globals.LastBlock.Height;
            var canonicalMessage = $"DEPART|{Globals.ValidatorAddress}|{blockHeight}";
            var signature = SignatureService.CreateSignature(canonicalMessage, privateKey, account.PublicKey);
            if (signature == "ERROR")
                return;

            var departure = new CasterDepartureNotice
            {
                DepartingAddress = Globals.ValidatorAddress,
                BlockHeight = blockHeight,
                DepartureSignature = signature,
            };

            var json = JsonConvert.SerializeObject(departure);

            var tasks = peers.Select(async peer =>
            {
                try
                {
                    using var client = Globals.HttpClientFactory.CreateClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var ip = peer.PeerIP!.Replace("::ffff:", "");
                    var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/AnnounceCasterDeparture";
                    using var content = new StringContent(json, Encoding.UTF8, "application/json");
                    await client.PostAsync(uri, content, cts.Token).ConfigureAwait(false);
                }
                catch { /* best-effort */ }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            ConsoleWriterService.OutputValCaster("[CasterDiscovery] Departure notice broadcast to all peers.");
        }

        /// <summary>
        /// Purges stale or unreachable validators from NetworkValidators.
        /// Called periodically to prevent broken validators from inflating pool counts.
        /// </summary>
        public static void PurgeStaleValidators()
        {
            var currentHeight = Globals.LastBlock?.Height ?? 0;
            if (currentHeight <= 0) return;

            var toRemove = new List<string>();
            foreach (var kvp in Globals.NetworkValidators)
            {
                var v = kvp.Value;
                // Remove validators not seen for >300 seconds (5 min) AND with high check fail count
                var timeSinceLastSeen = TimeUtil.GetTime() - v.LastSeen;
                if (timeSinceLastSeen > 300 && v.CheckFailCount >= 5)
                {
                    toRemove.Add(kvp.Key);
                }
            }

            foreach (var addr in toRemove)
            {
                Globals.NetworkValidators.TryRemove(addr, out _);
                ConsoleWriterService.OutputValCaster(
                    $"[CasterDiscovery] Purged stale validator {addr} from NetworkValidators (high fail count + not seen recently).");
            }
        }

        public static async Task CheckForStall()
        {
            if (!Globals.IsBlockCaster)
                return;

            var lastBlockTick = Globals.LastBlockProducedTick;
            if (lastBlockTick == 0)
                return;

            var elapsedMs = Environment.TickCount64 - lastBlockTick;
            if (elapsedMs < 0)
                elapsedMs = long.MaxValue / 2;
            var elapsed = elapsedMs / 1000;
            if (elapsed < StallThresholdSeconds)
                return;

            ConsoleWriterService.OutputValCaster(
                $"[CasterDiscovery] STALL DETECTED: No block for {elapsed}s. Running emergency caster health check...");

            await BlockcasterNode.PingCasters().ConfigureAwait(false);

            _lastEvaluationHeight = long.MinValue;
            await EvaluateCasterPool().ConfigureAwait(false);
        }

        /// <summary>
        /// Handles a promotion request. Returns "accepted" if the node accepts, or a rejection reason.
        /// The promoter waits for this response before adding the node to its caster list.
        /// </summary>
        public static Task<string> HandlePromotion(CasterPromotionRequest promotion)
        {
            var listSummary = promotion.CasterList == null
                ? "<null>"
                : string.Join(",", promotion.CasterList.Select(c => c.Address ?? "?"));
            CasterLogUtility.Log(
                $"HandlePromotion ENTER | Self={Globals.ValidatorAddress} | promoter={promotion.PromoterAddress} " +
                $"promoted={promotion.PromotedAddress} height={promotion.BlockHeight} " +
                $"list=[{listSummary}] | BlockCasters.Count(before)={Globals.BlockCasters.Count} IsBlockCaster(before)={Globals.IsBlockCaster}",
                "CasterFlow");
            ConsoleWriterService.OutputValCaster(
                $"[CasterFlow] HandlePromotion inbound from {promotion.PromoterAddress} at height {promotion.BlockHeight}");

            if (string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                CasterLogUtility.Log("HandlePromotion REJECT: no validator address on this node", "CasterFlow");
                return Task.FromResult("rejected: no validator address");
            }
            if (promotion.PromotedAddress != Globals.ValidatorAddress)
            {
                CasterLogUtility.Log(
                    $"HandlePromotion REJECT: not for this node. promoted='{promotion.PromotedAddress}' self='{Globals.ValidatorAddress}'",
                    "CasterFlow");
                return Task.FromResult("rejected: not for this node");
            }

            var knownCastersAddrs = string.Join(",", Globals.KnownCasters.Select(c => c.Address ?? "?"));
            var blockCastersAddrs = string.Join(",", Globals.BlockCasters.Select(c => c.ValidatorAddress ?? "?"));
            var isTrustedPromoter = Globals.BlockCasters.Any(c => c.ValidatorAddress == promotion.PromoterAddress)
                || Globals.KnownCasters.Any(c => c.Address == promotion.PromoterAddress);
            if (!isTrustedPromoter)
            {
                CasterLogUtility.Log(
                    $"HandlePromotion REJECT: untrusted promoter '{promotion.PromoterAddress}'. " +
                    $"BlockCasters=[{blockCastersAddrs}] KnownCasters=[{knownCastersAddrs}]",
                    "CasterFlow");
                ErrorLogUtility.LogError($"Promotion from untrusted address {promotion.PromoterAddress} — not in our caster set", "CasterDiscoveryService");
                return Task.FromResult("rejected: untrusted promoter");
            }

            if (promotion.CasterList == null
                || !promotion.CasterList.Any(c => c.Address == promotion.PromoterAddress))
            {
                CasterLogUtility.Log(
                    $"HandlePromotion REJECT: promoter '{promotion.PromoterAddress}' is NOT in signed CasterList=[{listSummary}]",
                    "CasterFlow");
                ErrorLogUtility.LogError($"Promotion from {promotion.PromoterAddress} — promoter not in CasterList", "CasterDiscoveryService");
                return Task.FromResult("rejected: promoter not in caster list");
            }

            if (!promotion.CasterList.Any(c => c.Address == Globals.ValidatorAddress))
            {
                CasterLogUtility.Log(
                    $"HandlePromotion REJECT: our address '{Globals.ValidatorAddress}' missing from signed CasterList=[{listSummary}]",
                    "CasterFlow");
                ErrorLogUtility.LogError("Promotion rejected: promoted address missing from signed CasterList", "CasterDiscoveryService");
                return Task.FromResult("rejected: our address missing from caster list");
            }

            var casterListJson = GetCanonicalCasterListJson(promotion.CasterList);
            var casterListHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(casterListJson))).ToLowerInvariant();
            var canonicalMessage = $"PROMOTE|{promotion.PromotedAddress}|{promotion.BlockHeight}|{promotion.PromoterAddress}|{casterListHashHex}";
            if (!SignatureService.VerifySignature(promotion.PromoterAddress, canonicalMessage, promotion.PromoterSignature))
            {
                var sigSnippet = (promotion.PromoterSignature ?? "").Length > 20
                    ? promotion.PromoterSignature!.Substring(0, 20) + "…"
                    : (promotion.PromoterSignature ?? "<null>");
                CasterLogUtility.Log(
                    $"HandlePromotion REJECT: signature verification failed. canonicalMsg='{canonicalMessage}' sig='{sigSnippet}'",
                    "CasterFlow");
                ErrorLogUtility.LogError($"Invalid promotion signature from {promotion.PromoterAddress}", "CasterDiscoveryService");
                return Task.FromResult("rejected: invalid signature");
            }
            CasterLogUtility.Log("HandlePromotion: signature verified OK", "CasterFlow");

            // The list becomes this node's live caster list and every entry is dialed at its PeerIP: an entry that
            // carries an address carries an IP address.
            if (promotion.CasterList.Any(c => !string.IsNullOrEmpty(c.PeerIP) && !InputValidationHelper.IsPeerIPAddress(c.PeerIP)))
            {
                CasterLogUtility.Log(
                    $"HandlePromotion REJECT: the signed CasterList=[{listSummary}] holds an address that is not an IP address",
                    "CasterFlow");
                ErrorLogUtility.LogError($"Promotion from {promotion.PromoterAddress} — a caster list address is not an IP address", "CasterDiscoveryService");
                return Task.FromResult("rejected: caster list address is not an IP address");
            }

            // Self-health check: reject promotion if our NetworkValidators pool is too small.
            // Without validators we can't generate proofs, which inflates the quorum and halts consensus.
            var validatorCount = Globals.NetworkValidators.Count;
            if (validatorCount < MinValidatorPoolSize)
            {
                var netValAddrs = string.Join(",", Globals.NetworkValidators.Values.Select(v => v.Address ?? "?"));
                CasterLogUtility.Log(
                    $"HandlePromotion REJECT: self-health — NetworkValidators.Count={validatorCount} < min={MinValidatorPoolSize}. addrs=[{netValAddrs}]",
                    "CasterFlow");
                ConsoleWriterService.OutputValCaster(
                    $"[CasterDiscovery] REJECTING promotion — our NetworkValidators pool has only {validatorCount} entries (need {MinValidatorPoolSize}+). " +
                    "This node cannot produce proofs and would halt consensus.");
                return Task.FromResult($"rejected: only {validatorCount} validators in pool (need {MinValidatorPoolSize}+)");
            }

            CasterLogUtility.Log(
                $"HandlePromotion: self-health OK (NetworkValidators.Count={validatorCount}). Applying promotion…",
                "CasterFlow");
            ConsoleWriterService.OutputValCaster(
                $"[CasterDiscovery] THIS NODE has been promoted to caster by {promotion.PromoterAddress} at height {promotion.BlockHeight}!");


            // Pre-populate WalletVersion so the newly installed BlockCasters are eligible for
            // proof generation on the very first consensus round after promotion.
            // - For our own entry we know our version (Globals.CLIVersion).
            // - For peers already in BlockCasters we preserve any previously-known version.
            // - For unknown peers we leave it empty; ProofUtility.GenerateCasterProofs will
            //   hydrate it via an HTTP fallback on the next tick.
            var previousVersions = Globals.BlockCasters.ToList()
                .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress) && !string.IsNullOrEmpty(c.WalletVersion))
                .GroupBy(c => c.ValidatorAddress!)
                .ToDictionary(g => g.Key, g => g.First().WalletVersion!);

            var newBag = new ConcurrentBag<Peers>();
            foreach (var ci in promotion.CasterList)
            {
                string? walletVersion = null;
                if (!string.IsNullOrEmpty(ci.Address))
                {
                    if (ci.Address == Globals.ValidatorAddress)
                        walletVersion = Globals.CLIVersion;
                    else if (previousVersions.TryGetValue(ci.Address, out var known))
                        walletVersion = known;
                }

                newBag.Add(new Peers
                {
                    PeerIP = InputValidationHelper.TryGetPeerIP(ci.PeerIP, out var peerIp) ? peerIp : "",
                    IsValidator = true,
                    ValidatorAddress = ci.Address,
                    ValidatorPublicKey = ci.PublicKey,
                    FailCount = 0,
                    WalletVersion = walletVersion,
                });
            }
            Globals.BlockCasters = newBag;

            Globals.SyncKnownCastersFromBlockCasters();

            var wasBlockCaster = Globals.IsBlockCaster;
            // BlockcasterNode.StartCastingRounds already runs as IHostedService; it picks up caster status on next loop.
            if (!Globals.IsBlockCaster)
            {
                Globals.IsBlockCaster = true;
            }
            // A promotion is a majority-signed seat, so no resume is needed (the record still has to list us: RECORD-HOLD).
            CasterSeatService.ConfirmCasting($"promoted by {promotion.PromoterAddress}");

            var afterAddrs = string.Join(",", Globals.BlockCasters.Select(c => c.ValidatorAddress ?? "?"));
            CasterLogUtility.Log(
                $"HandlePromotion SUCCESS | BlockCasters.Count(after)={Globals.BlockCasters.Count} addrs=[{afterAddrs}] | " +
                $"IsBlockCaster: {wasBlockCaster} → {Globals.IsBlockCaster}",
                "CasterFlow");
            ConsoleWriterService.OutputValCaster(
                $"[CasterFlow] HandlePromotion ACCEPTED. BlockCasters now {Globals.BlockCasters.Count}: [{afterAddrs}]. IsBlockCaster={Globals.IsBlockCaster}");
            ConsoleWriterService.OutputValCaster("[CasterDiscovery] Caster list updated. Consensus loop will continue as caster.");

            // RECORD-FIRST for the promoted node too: the record that lists us was signed before we were told, but our own
            // store may be empty or behind (mainnet Oct 1: a promoted caster never had the record and cast under the
            // legacy live-list rules, counting a non-member's votes). Pull and verify the chain from the casters that
            // promoted us; the round loop does not let us cast until our record is current and lists us.
            var recordPeers = promotion.CasterList.Select(c => (c.PeerIP ?? "").Replace("::ffff:", ""))
                .Where(ip => ip.Length > 0).Distinct().ToList();
            _ = Task.Run(async () =>
            {
                try { await FetchAndAdoptMembershipAsync(recordPeers).ConfigureAwait(false); }
                catch { /* the round loop's record pull retries */ }
            });
            return Task.FromResult("accepted");
        }


        public static async Task HandleDeparture(CasterDepartureNotice departure)
        {
            if (string.IsNullOrEmpty(departure.DepartingAddress))
                return;

            var canonicalMessage = $"DEPART|{departure.DepartingAddress}|{departure.BlockHeight}";
            if (!SignatureService.VerifySignature(departure.DepartingAddress, canonicalMessage, departure.DepartureSignature))
            {
                ErrorLogUtility.LogError($"Invalid departure signature for {departure.DepartingAddress}", "CasterDiscoveryService");
                return;
            }
            // SEAT-HEAL: signers sign a Departure removal only on the member's own signed notice, and a copy of an old
            // one is not a departure: it neither counts as that evidence nor removes the member.
            var staleNotice = CasterSeatService.NoteDepartureNotice(departure.DepartingAddress, departure.BlockHeight, Globals.LastBlock?.Height ?? 0);
            if (staleNotice != null)
            {
                CasterLogUtility.Log($"DEPART: notice from {departure.DepartingAddress} ignored — {staleNotice}.", "DEPART");
                return;
            }

            var casterList = Globals.BlockCasters.ToList();
            if (!casterList.Any(c => c.ValidatorAddress == departure.DepartingAddress))
                return;

            ConsoleWriterService.OutputValCaster(
                $"[CasterDiscovery] Caster {departure.DepartingAddress} announced departure. Removing...");

            // Wave 3 RECORD-FIRST: in the record era the removal flows through a signed rotation.
            // The departing node can't drive it (it's shutting down), so the deterministic proposer
            // is the lexicographically-lowest REMAINING caster; everyone else applies the resulting
            // AnnounceMembershipRecord (which reconciles the bag). A 60s safety net does the legacy
            // removal if the rotation never lands (e.g., proposer also died).
            if (CasterMembershipStore.RecordEraActive)
            {
                var departing = departure.DepartingAddress;
                if (CasterMembershipService.IsSelfDepartureProposer(departing))
                {
                    var ok = await CasterMembershipService.ProposeRotationAsync("Departure", departing, null);
                    if (ok)
                    {
                        // Reconcile removed it from the bag; still revoke trust + trigger replacement evaluation.
                        await OnCasterRemoved(departing).ConfigureAwait(false);
                        return;
                    }
                    CasterLogUtility.Log($"MEMBERSHIP: departure rotation for {departing} failed — falling back to legacy removal.", "MEMBERSHIP");
                }
                else
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(60));
                        // Detached: what follows reads the stores (the record, and the pool evaluated again, whose candidate checks
                        // are held with it), inside DbBackgroundWork, so closing them waits for it.
                        using var unit = DbBackgroundWork.Enter();
                        if (!unit.Entered) return;
                        var head = CasterMembershipStore.GetCurrent();
                        var stillInRecord = head?.Casters.Any(c => c.Address == departing) ?? false;
                        var stillInBag = Globals.BlockCasters.Any(c => c.ValidatorAddress == departing);
                        if (stillInRecord && stillInBag)
                        {
                            CasterLogUtility.Log($"MEMBERSHIP: departure rotation for {departing} never landed after 60s — legacy removal safety net firing.", "MEMBERSHIP");
                            RemoveDepartedFromBag(departing);
                            await OnCasterRemoved(departing).ConfigureAwait(false);
                        }
                    });
                    return; // wait for the proposer's announce
                }
            }

            RemoveDepartedFromBag(departure.DepartingAddress);
            await OnCasterRemoved(departure.DepartingAddress).ConfigureAwait(false);
        }

        private static void RemoveDepartedFromBag(string departingAddress)
        {
            var nCasterList = Globals.BlockCasters.ToList()
                .Where(c => c.ValidatorAddress != departingAddress)
                .ToList();
            var nBag = new ConcurrentBag<Peers>();
            foreach (var x in nCasterList)
                nBag.Add(x);
            Globals.BlockCasters = nBag;
            Globals.SyncKnownCastersFromBlockCasters();
        }

        #region FIX 2 — Validate inbound casters received via gossip/GetBlockcasters

        /// <summary>
        /// FIX 2: Quick validation gate for casters received from peers (via GetBlockcasters or AddCaster).
        /// Runs port-open + version check to ensure the caster is actually reachable before accepting
        /// it into our local BlockCasters list. This prevents blind acceptance of gossip-propagated
        /// caster lists that may include unreachable nodes.
        /// </summary>
        public static async Task<bool> ValidateInboundCaster(string ip, string address)
        {
            try
            {
                var cleanIp = ip?.Replace("::ffff:", "") ?? "";
                if (!InputValidationHelper.IsPeerIPAddress(ip) || string.IsNullOrEmpty(address))
                {
                    CasterLogUtility.Log($"ValidateInboundCaster REJECT — empty ip or address. ip='{ip}' addr='{address}'", "CasterFlow");
                    return false;
                }

                // Port check
                if (!PortUtility.IsPortOpen(cleanIp, Globals.ValAPIPort))
                {
                    CasterLogUtility.Log($"ValidateInboundCaster REJECT — port closed {cleanIp}:{Globals.ValAPIPort} for {address}", "CasterFlow");
                    return false;
                }

                // Version check
                var versionResult = await CheckCandidateVersionDetailed(cleanIp, address);
                if (versionResult.Status != VersionCheckResult.Ok)
                {
                    CasterLogUtility.Log($"ValidateInboundCaster REJECT — version={versionResult.Status} for {address} at {cleanIp}", "CasterFlow");
                    return false;
                }

                CasterLogUtility.Log($"ValidateInboundCaster PASS — {address} at {cleanIp} version='{versionResult.Version}'", "CasterFlow");
                return true;
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"ValidateInboundCaster ERROR — {address}: {ex.Message}", "CasterFlow");
                return false;
            }
        }

        #endregion

        #region FIX 5 — Promotion agreement protocol

        /// <summary>
        /// FIX 5: Propose a candidate promotion to all peer casters and collect accept/reject votes.
        /// Returns true only if a majority of casters agree on the candidate.
        /// </summary>
        private static async Task<bool> ProposePromotionToPeers(string candidateAddress, string candidateIp, long blockHeight)
        {
            var currentCasters = Globals.BlockCasters.ToList();
            var peerCasters = currentCasters
                .Where(c => c.ValidatorAddress != Globals.ValidatorAddress && !string.IsNullOrEmpty(c.PeerIP))
                .ToList();

            if (peerCasters.Count == 0)
            {
                // Solo caster — auto-agree
                CasterLogUtility.Log($"ProposePromotion — solo caster, auto-agree for {candidateAddress}", "CasterFlow");
                return true;
            }

            var proposal = new PromotionProposalRequest
            {
                CandidateAddress = candidateAddress,
                CandidateIP = candidateIp,
                BlockHeight = blockHeight,
                ProposerAddress = Globals.ValidatorAddress
            };

            int acceptCount = 1; // self-vote = accept (we already passed all gates)
            int totalVoters = peerCasters.Count + 1; // peers + self
            int needed = (totalVoters / 2) + 1; // simple majority

            CasterLogUtility.Log(
                $"ProposePromotion — candidate={candidateAddress} height={blockHeight} peers={peerCasters.Count} needed={needed}/{totalVoters}",
                "CasterFlow");

            var tasks = peerCasters.Select(async peer =>
            {
                try
                {
                    var peerIp = peer.PeerIP.Replace("::ffff:", "");
                    using var client = Globals.HttpClientFactory.CreateClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var json = JsonConvert.SerializeObject(proposal);
                    var content = new StringContent(json, Encoding.UTF8, "application/json");
                    var uri = $"http://{peerIp}:{Globals.ValAPIPort}/valapi/validator/ProposePromotion";
                    var response = await client.PostAsync(uri, content, cts.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadAsStringAsync();
                        var result = JsonConvert.DeserializeObject<PromotionProposalResponse>(body);
                        if (result?.Accepted == true)
                        {
                            CasterLogUtility.Log($"ProposePromotion — ACCEPT from {peer.ValidatorAddress} for {candidateAddress}", "CasterFlow");
                            return true;
                        }
                        CasterLogUtility.Log($"ProposePromotion — REJECT from {peer.ValidatorAddress}: {result?.Reason}", "CasterFlow");
                        return false;
                    }
                    CasterLogUtility.Log($"ProposePromotion — HTTP {response.StatusCode} from {peer.ValidatorAddress}", "CasterFlow");
                    return false;
                }
                catch (Exception ex)
                {
                    CasterLogUtility.Log($"ProposePromotion — ERROR from {peer.ValidatorAddress}: {ex.Message}", "CasterFlow");
                    return false;
                }
            }).ToList();

            var results = await Task.WhenAll(tasks);
            acceptCount += results.Count(r => r);

            CasterLogUtility.Log(
                $"ProposePromotion — result: accepts={acceptCount}/{totalVoters} needed={needed} candidate={candidateAddress}",
                "CasterFlow");

            return acceptCount >= needed;
        }

        /// <summary>
        /// FIX 5: Evaluate a promotion proposal received from a peer caster.
        /// Runs the same gates locally (balance, maturity, port, version) and returns accept/reject.
        /// Called from ValidatorController.ProposePromotion endpoint.
        /// </summary>
        /// <summary>
        /// Why this node will not sign a membership record that seats <paramref name="added"/>, or null when it will. The
        /// sign request names no one this node can verify, so the seat is judged on this node's own view, with the state
        /// gates EvaluatePromotionProposal applies: a validator it knows, at the address it knows, whose key is the
        /// address's, holding the caster balance, and mature. No outbound check runs for an unauthenticated request.
        /// </summary>
        internal static string? PromotionSigningRefusal(CasterInfo? added, long currentHeight, long nowUnix)
        {
            if (added == null || string.IsNullOrEmpty(added.Address))
                return "no added caster";
            // From the seats' roles height a caster must be a seat: a record that seats anyone else is not signed.
            if (currentHeight + 1 >= Globals.SeatRolesHeight && !ValidatorSeats.IsSeatAt(added.Address, currentHeight + 1))
                return "candidate is not a validator seat";
            if (ValidatorBond.DepartedAmong(new[] { added.Address }, currentHeight + 1).Count > 0)
                return "candidate is slashed or has exited";
            if (!Globals.NetworkValidators.TryGetValue(added.Address, out var validator) || validator == null)
                return "candidate not in NetworkValidators";
            string? keyAddress = null;
            try { keyAddress = string.IsNullOrEmpty(added.PublicKey) ? null : AccountData.GetHumanAddress(added.PublicKey); }
            catch (Exception) { keyAddress = null; }
            if (!string.Equals(keyAddress, added.Address, StringComparison.Ordinal))
                return "public key is not the candidate's";
            var knownIp = (validator.IPAddress ?? "").Replace("::ffff:", "");
            if (string.IsNullOrEmpty(knownIp) || !string.Equals((added.PeerIP ?? "").Replace("::ffff:", ""), knownIp, StringComparison.Ordinal))
                return $"peer IP is not the candidate's known {knownIp}";
            var balance = AccountStateTrei.GetAccountBalance(added.Address);
            if (balance < MinCasterBalance)
                return $"balance {balance} < {MinCasterBalance}";
            if (!IsMatureCandidate(validator, currentHeight, nowUnix, out var maturityDetail))
                return $"maturity {maturityDetail}";
            return null;
        }

        public static async Task<PromotionProposalResponse> EvaluatePromotionProposal(PromotionProposalRequest proposal)
        {
            var response = new PromotionProposalResponse { ResponderAddress = Globals.ValidatorAddress };

            try
            {
                if (!Globals.IsBlockCaster)
                {
                    response.Reason = "Not a block caster";
                    return response;
                }

                // Check if candidate is already a caster
                if (Globals.BlockCasters.Any(c => c.ValidatorAddress == proposal.CandidateAddress))
                {
                    response.Accepted = true;
                    response.Reason = "Already in caster list";
                    return response;
                }

                // Check if we have the candidate in NetworkValidators
                if (!Globals.NetworkValidators.TryGetValue(proposal.CandidateAddress, out var validator))
                {
                    response.Reason = "Candidate not in NetworkValidators";
                    return response;
                }

                // Seat gate: from the seats' roles height a caster must be a seat in force at the next block.
                var seatHeight = (Globals.LastBlock?.Height ?? 0) + 1;
                if (seatHeight >= Globals.SeatRolesHeight && !ValidatorSeats.IsSeatAt(proposal.CandidateAddress, seatHeight))
                {
                    response.Reason = "Candidate is not a validator seat";
                    return response;
                }
                if (ValidatorBond.DepartedAmong(new[] { proposal.CandidateAddress }, seatHeight).Count > 0)
                {
                    response.Reason = "Candidate is slashed or has exited";
                    return response;
                }

                // Balance gate
                var balance = AccountStateTrei.GetAccountBalance(proposal.CandidateAddress);
                if (balance < MinCasterBalance)
                {
                    response.Reason = $"Balance {balance} < {MinCasterBalance}";
                    return response;
                }

                // Maturity gate (SELF-HEAL: height OR wall-clock, same rule as EvalTick)
                var currentHeight = Globals.LastBlock?.Height ?? 0;
                if (!IsMatureCandidate(validator, currentHeight, TimeUtil.GetTime(), out var maturityDetail))
                {
                    response.Reason = $"Maturity {maturityDetail}";
                    return response;
                }

                // Port check
                if (!InputValidationHelper.TryGetPeerIP(proposal.CandidateIP, out var cleanIp))
                {
                    response.Reason = "Candidate IP is not an IP address";
                    return response;
                }
                if (!await PortUtility.IsPortOpenAsync(cleanIp, Globals.ValAPIPort))
                {
                    response.Reason = $"Port closed {cleanIp}:{Globals.ValAPIPort}";
                    return response;
                }

                // Version check
                var versionResult = await CheckCandidateVersionDetailed(cleanIp, proposal.CandidateAddress);
                if (versionResult.Status != VersionCheckResult.Ok)
                {
                    response.Reason = $"Version={versionResult.Status}";
                    return response;
                }

                response.Accepted = true;
                response.Reason = "All gates passed";
                return response;
            }
            catch (Exception ex)
            {
                response.Reason = $"Error: {ex.Message}";
                return response;
            }
        }

        #endregion

        #region CONSENSUS-V2 Fix #3 — Signed promotion broadcast to peer casters

        /// <summary>
        /// CONSENSUS-V2 (Fix #3): After successfully promoting a candidate locally, broadcast a signed
        /// announcement to all other casters so they merge the new caster into their own
        /// <see cref="Globals.BlockCasters"/> immediately. This closes the propagation gap where the
        /// promoter's pool grows but peers don't notice until the next caster-list sync (which can be
        /// up to 100 blocks later — a long time at scale where the consensus pool is segmented).
        ///
        /// The peer side runs the same port + version gate, verifies the promoter signature against
        /// a known caster, and uses the atomic <see cref="AddBlockCasterIfRoomAndUnique"/> helper
        /// (Fix #2) to safely merge.
        /// </summary>
        internal static async Task BroadcastPromotionAnnouncement(Peers newCaster, long blockHeight)
        {
            if (newCaster == null || string.IsNullOrEmpty(newCaster.ValidatorAddress) || string.IsNullOrEmpty(newCaster.PeerIP))
                return;
            if (!Globals.IsBlockCaster || string.IsNullOrEmpty(Globals.ValidatorAddress))
                return;

            var account = AccountData.GetLocalValidator();
            if (account == null) return;
            var privateKey = account.GetPrivKey;
            if (privateKey == null || string.IsNullOrEmpty(account.PublicKey)) return;

            var promotedIp = (newCaster.PeerIP ?? "").Replace("::ffff:", "");
            var canonicalMessage = $"PROMOTE-ANNOUNCE|{newCaster.ValidatorAddress}|{promotedIp}|{blockHeight}|{Globals.ValidatorAddress}";
            var signature = SignatureService.CreateSignature(canonicalMessage, privateKey, account.PublicKey);
            if (signature == "ERROR") return;

            var announce = new CasterPromotionAnnouncement
            {
                PromotedAddress = newCaster.ValidatorAddress!,
                PromotedIP = promotedIp,
                PromotedPublicKey = newCaster.ValidatorPublicKey ?? "",
                PromotedWalletVersion = newCaster.WalletVersion ?? Globals.CLIVersion ?? "",
                BlockHeight = blockHeight,
                PromoterAddress = Globals.ValidatorAddress!,
                PromoterSignature = signature,
            };

            var json = JsonConvert.SerializeObject(announce);

            // Send to every peer caster except (a) ourselves and (b) the promoted node
            // (the promoted node already has the full list via PromoteToCaster).
            var peers = Globals.BlockCasters.ToList()
                .Where(c => !string.IsNullOrEmpty(c.PeerIP)
                            && c.ValidatorAddress != Globals.ValidatorAddress
                            && c.ValidatorAddress != newCaster.ValidatorAddress)
                .ToList();

            if (peers.Count == 0)
            {
                CasterLogUtility.Log(
                    $"[CONSENSUS-V2] PromoteAnnounce — no peer casters to notify (newCaster={newCaster.ValidatorAddress})",
                    "CasterFlow");
                return;
            }

            CasterLogUtility.Log(
                $"[CONSENSUS-V2] PromoteAnnounce — broadcasting to {peers.Count} peer(s) for newCaster={newCaster.ValidatorAddress} h={blockHeight}",
                "CasterFlow");

            var tasks = peers.Select(async peer =>
            {
                try
                {
                    using var client = Globals.HttpClientFactory.CreateClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var ip = peer.PeerIP!.Replace("::ffff:", "");
                    var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/AnnounceCasterPromotion";
                    using var content = new StringContent(json, Encoding.UTF8, "application/json");
                    var resp = await client.PostAsync(uri, content, cts.Token).ConfigureAwait(false);
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] PromoteAnnounce → {ip} ({peer.ValidatorAddress}) status={resp.StatusCode}",
                        "CasterFlow");
                }
                catch (Exception ex)
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] PromoteAnnounce ERROR to {peer.ValidatorAddress}: {ex.Message}",
                        "CasterFlow");
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        /// <summary>
        /// CONSENSUS-V2 (Fix #3): Handle an inbound promotion announcement from a peer caster.
        /// Steps:
        ///  1. Verify the promoter is a known caster.
        ///  2. Verify the promoter's signature.
        ///  3. Reject ancient announcements (replay protection) — height must be within (current-100, current+5).
        ///  4. Skip if already in our pool.
        ///  5. Re-run port + version gates against the promoted IP (we don't trust the promoter blindly).
        ///  6. Atomic add via <see cref="AddBlockCasterIfRoomAndUnique"/>.
        ///  7. Sync KnownCasters and trigger an immediate <see cref="BlockcasterNode.PingCasters"/>.
        /// </summary>
        public static async Task<string> HandlePromotionAnnouncement(CasterPromotionAnnouncement announce)
        {
            try
            {
                if (announce == null || string.IsNullOrEmpty(announce.PromotedAddress) || string.IsNullOrEmpty(announce.PromoterAddress))
                    return "rejected: invalid";

                // (1) promoter must be a known caster
                var isTrustedPromoter = Globals.BlockCasters.Any(c => c.ValidatorAddress == announce.PromoterAddress)
                    || Globals.KnownCasters.Any(c => c.Address == announce.PromoterAddress);
                if (!isTrustedPromoter)
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] HandlePromoteAnnounce REJECT — untrusted promoter '{announce.PromoterAddress}' for promoted '{announce.PromotedAddress}'",
                        "CasterFlow");
                    return "rejected: untrusted promoter";
                }

                // (2) signature
                var promotedIp = (announce.PromotedIP ?? "").Replace("::ffff:", "");
                var canonicalMessage = $"PROMOTE-ANNOUNCE|{announce.PromotedAddress}|{promotedIp}|{announce.BlockHeight}|{announce.PromoterAddress}";
                if (!SignatureService.VerifySignature(announce.PromoterAddress, canonicalMessage, announce.PromoterSignature))
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] HandlePromoteAnnounce REJECT — bad signature from {announce.PromoterAddress}",
                        "CasterFlow");
                    return "rejected: bad signature";
                }

                // (3) replay protection
                var currentHeight = Globals.LastBlock?.Height ?? 0;
                if (announce.BlockHeight < currentHeight - 100 || announce.BlockHeight > currentHeight + 5)
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] HandlePromoteAnnounce REJECT — height={announce.BlockHeight} out of window (current={currentHeight})",
                        "CasterFlow");
                    return "rejected: stale or future height";
                }

                // (4) already in pool — accept idempotently
                if (Globals.BlockCasters.Any(c => c.ValidatorAddress == announce.PromotedAddress))
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] HandlePromoteAnnounce — {announce.PromotedAddress} already in pool. Idempotent OK.",
                        "CasterFlow");
                    return "accepted: already known";
                }

                if (!InputValidationHelper.IsPeerIPAddress(announce.PromotedIP))
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] HandlePromoteAnnounce REJECT — no IP for {announce.PromotedAddress}",
                        "CasterFlow");
                    return "rejected: no ip";
                }

                // (5) gate: port + version (don't trust promoter blindly)
                if (!await PortUtility.IsPortOpenAsync(promotedIp, Globals.ValAPIPort))
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] HandlePromoteAnnounce REJECT — port closed {promotedIp}:{Globals.ValAPIPort} for {announce.PromotedAddress}",
                        "CasterFlow");
                    return "rejected: port closed";
                }
                var verResult = await CheckCandidateVersionDetailed(promotedIp, announce.PromotedAddress).ConfigureAwait(false);
                if (verResult.Status != VersionCheckResult.Ok)
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] HandlePromoteAnnounce REJECT — version={verResult.Status} for {announce.PromotedAddress}",
                        "CasterFlow");
                    return $"rejected: version={verResult.Status}";
                }

                // (6) atomic add
                var newPeer = new Peers
                {
                    PeerIP = promotedIp,
                    IsValidator = true,
                    ValidatorAddress = announce.PromotedAddress,
                    ValidatorPublicKey = announce.PromotedPublicKey ?? "",
                    FailCount = 0,
                    WalletVersion = !string.IsNullOrEmpty(verResult.Version) ? verResult.Version : announce.PromotedWalletVersion,
                };
                if (!AddBlockCasterIfRoomAndUnique(newPeer))
                {
                    CasterLogUtility.Log(
                        $"[CONSENSUS-V2] HandlePromoteAnnounce REJECT — pool full or duplicate for {announce.PromotedAddress}",
                        "CasterFlow");
                    return "rejected: pool full or duplicate";
                }

                Globals.SyncKnownCastersFromBlockCasters();

                // (7) immediate handshake so we can route consensus messages to the new caster
                _ = Task.Run(async () =>
                {
                    try { await BlockcasterNode.PingCasters().ConfigureAwait(false); }
                    catch { /* best-effort */ }
                });

                // CONSENSUS-V2 (Fix #4): force-sync this peer's validator list with the rest of
                // the caster set immediately after accepting a promotion. Without this, the
                // newly-promoted caster shows up here but its full validator inventory only
                // arrives on the next 10-block VALLIST-SYNC tick, leaving us blind to ~2 minutes
                // of new validators it can already see. Capped at 25 entries per round (see
                // BlockcasterNode.VALIDATOR_LIST_SYNC_MERGE_CAP) so this can't HTTP-storm us.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await BlockcasterNode
                            .SyncValidatorListsWithPeersAsync(announce.BlockHeight, force: true)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        CasterLogUtility.Log(
                            $"[CONSENSUS-V2] HandlePromoteAnnounce post-accept VALLIST-SYNC failed: {ex.Message}",
                            "CasterFlow");
                    }
                });

                CasterLogUtility.Log(
                    $"[CONSENSUS-V2] HandlePromoteAnnounce ACCEPT — added {announce.PromotedAddress} from promoter {announce.PromoterAddress}. " +
                    $"BlockCasters.Count now {Globals.BlockCasters.Count}/{MaxCasters}",
                    "CasterFlow");
                ConsoleWriterService.OutputValCaster(
                    $"[CasterDiscovery] [CONSENSUS-V2] Promotion announcement accepted: added {announce.PromotedAddress} (from {announce.PromoterAddress}).");
                return "accepted";
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log(
                    $"[CONSENSUS-V2] HandlePromoteAnnounce EXCEPTION: {ex.GetType().Name}: {ex.Message}",
                    "CasterFlow");
                return $"rejected: {ApiErrorText.For(ex)}";
            }
        }

        #endregion

        #region Eviction Awareness — "Verify Before You Cast"

        /// <summary>
        /// EVICTION-AWARE: Queries the given peer caster IPs (from hardcoded bootstrap or current BlockCasters)
        /// to check whether this node's ValidatorAddress appears in their active caster list.
        /// Returns a tuple: (selfConfirmed, liveCasterList, peersReached).
        ///   - selfConfirmed: true only if a STRICT MAJORITY of reachable peers list us as a caster.
        ///     (Any-single-peer semantics let one node holding a stale pre-restart committee keep a
        ///     phantom caster alive indefinitely — the [SELF-DEMOTE] flap.)
        ///   - liveCasterList: when confirmed, a list that includes us; when NOT confirmed, only a
        ///     list that does NOT include us (adopting a minority list that still contained us would
        ///     re-flip IsBlockCaster in the casting loop). Null if no suitable list was seen.
        ///   - peersReached: how many peers responded successfully.
        /// Used to prevent a previously-evicted bootstrap caster from blindly re-adding itself.
        /// </summary>
        public static async Task<(bool selfConfirmed, List<CasterInfo>? liveCasterList, int peersReached)> VerifySelfInRemoteCasterListsAsync(
            IEnumerable<string> peerIPs)
        {
            if (string.IsNullOrEmpty(Globals.ValidatorAddress))
                return (false, null, 0);

            var ipsToQuery = peerIPs
                .Where(ip => !string.IsNullOrEmpty(ip))
                .Select(ip => ip.Replace("::ffff:", ""))
                .Distinct()
                .ToList();

            if (ipsToQuery.Count == 0)
                return (false, null, 0);

            int confirmCount = 0;
            List<CasterInfo>? confirmingList = null;   // first list that includes us
            List<CasterInfo>? nonSelfList = null;      // first list that does NOT include us (majority view on eviction)
            int peersReached = 0;

            foreach (var ip in ipsToQuery)
            {
                try
                {
                    using var client = Globals.HttpClientFactory.CreateClient();
                    client.Timeout = TimeSpan.FromSeconds(5);
                    var url = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetCasters";
                    var resp = await client.GetStringAsync(url);
                    if (string.IsNullOrEmpty(resp) || resp == "0")
                        continue;

                    peersReached++;

                    // Parse the SignedCasterListResponse
                    var parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<SignedCasterListResponse>(resp);
                    if (parsed?.Casters != null && parsed.Casters.Count > 0)
                    {
                        if (parsed.Casters.Any(c => c.Address == Globals.ValidatorAddress))
                        {
                            confirmCount++;
                            confirmingList ??= parsed.Casters;
                            CasterLogUtility.Log(
                                $"VerifySelfInRemote: peer {ip} confirms us in caster list ({parsed.Casters.Count} casters)",
                                "EVICTION-AWARE");
                            // No early exit — majority is decided over ALL responders below.
                        }
                        else
                        {
                            nonSelfList ??= parsed.Casters;
                            CasterLogUtility.Log(
                                $"VerifySelfInRemote: peer {ip} does NOT list us. Their casters: [{string.Join(",", parsed.Casters.Select(c => c.Address))}]",
                                "EVICTION-AWARE");
                        }
                    }
                }
                catch (Exception ex)
                {
                    CasterLogUtility.Log(
                        $"VerifySelfInRemote: peer {ip} unreachable: {ex.Message}",
                        "EVICTION-AWARE");
                }
            }

            // MAJORITY GATE: a strict majority of responders must list us. A tie (e.g. 1-of-2)
            // is NOT confirmation — standing down is recoverable via re-promotion, while a
            // phantom caster kept alive by a stale minority view never converges.
            var selfFound = confirmCount > 0 && confirmCount * 2 > peersReached;
            var bestCasterList = selfFound ? confirmingList : nonSelfList;

            CasterLogUtility.Log(
                $"VerifySelfInRemote RESULT: selfConfirmed={selfFound} ({confirmCount}/{peersReached} responders list us) liveCasterCount={bestCasterList?.Count ?? 0}",
                "EVICTION-AWARE");

            return (selfFound, bestCasterList, peersReached);
        }

        /// <summary>
        /// EVICTION-AWARE: Fetches the live caster list from known bootstrap peer IPs.
        /// Used by GetBlockcasters() to replace hardcoded injection with the actual network state
        /// when the chain is already running.
        /// Returns the live caster list as Peers objects, or null if no peers responded.
        /// SEED-DISCOVERY FIX: <paramref name="includeRecordAdoption"/>=false skips the
        /// record-chain phase entirely — a stood-down seed's local record may be stale relative
        /// to the live network (e.g. frozen at genesis while casters rotated via the legacy
        /// path), and running adoption would both return that stale committee as the "live"
        /// list and push it to every recordless peer via straggler healing.
        /// </summary>
        public static async Task<List<Peers>?> FetchLiveCasterListFromPeersAsync(IEnumerable<string> peerIPs, bool includeRecordAdoption = true)
        {
            // Wave 3/6: try signed-record-chain adoption first — query MANY peers (seeds +
            // known validators, not seeds-only), verify each returned chain independently, adopt
            // the highest valid seq, push the chain back to stragglers. A single valid response is
            // cryptographically trustworthy. Trying regardless of local era state is what lets a
            // fresh/legacy node ARM itself the moment its peers have a genesis record (Wave 6).
            // Null (no records anywhere) → legacy first-responder list below.
            if (includeRecordAdoption)
            {
                var recordPeers = peerIPs
                    .Concat(Globals.ValidatorNodes.Values.Select(n => n.NodeIP))
                    .Concat(SeedNodeService.GetBootstrapSeedPeers().Select(p => p.PeerIP))
                    .Where(ip => !string.IsNullOrEmpty(ip))
                    .Select(ip => ip!.Replace("::ffff:", ""))
                    .Distinct()
                    .Take(10)
                    .ToList();
                var recordResult = await FetchAndAdoptMembershipAsync(recordPeers);
                if (recordResult != null)
                    return recordResult;
            }

            // SEED-DISCOVERY FIX: query beyond the passed (usually seed) IPs. Stood-down seeds
            // answer GetCasters with an EMPTY list, so a caller that only asks the seeds learns
            // nothing; connected validator peers carry the real list. Empty responses are
            // skipped below, so extra candidates only cost time on unreachable hosts.
            var ipsToQuery = peerIPs
                .Concat(Globals.ValidatorNodes.Values.Select(n => (string?)n.NodeIP))
                .Concat(Globals.NetworkValidators.Values.Select(v => (string?)v.IPAddress))
                .Where(ip => !string.IsNullOrEmpty(ip))
                .Select(ip => ip!.Replace("::ffff:", ""))
                .Where(ip => ip != Globals.ReportedIP)
                .Distinct()
                .Take(10)
                .ToList();

            foreach (var ip in ipsToQuery)
            {
                try
                {
                    using var client = Globals.HttpClientFactory.CreateClient();
                    client.Timeout = TimeSpan.FromSeconds(5);
                    var url = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetCasters";
                    var resp = await client.GetStringAsync(url);
                    if (string.IsNullOrEmpty(resp) || resp == "0")
                        continue;

                    var parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<SignedCasterListResponse>(resp);
                    if (parsed?.Casters != null && parsed.Casters.Count > 0)
                    {
                        var result = parsed.Casters
                            .Where(c => !string.IsNullOrEmpty(c.Address))
                            .Select(c => new Peers
                            {
                                IsIncoming = false,
                                IsOutgoing = true,
                                PeerIP = c.PeerIP,
                                FailCount = 0,
                                IsValidator = true,
                                ValidatorAddress = c.Address,
                                ValidatorPublicKey = c.PublicKey,
                            })
                            .ToList();

                        CasterLogUtility.Log(
                            $"FetchLiveCasterList: peer {ip} returned {result.Count} casters: [{string.Join(",", result.Select(r => r.ValidatorAddress))}]",
                            "EVICTION-AWARE");
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    CasterLogUtility.Log(
                        $"FetchLiveCasterList: peer {ip} unreachable: {ex.Message}",
                        "EVICTION-AWARE");
                }
            }

            CasterLogUtility.Log("FetchLiveCasterList: no peers responded — true cold start", "EVICTION-AWARE");
            return null;
        }

        /// <summary>
        /// The membership-record head sequence each peer reported on the round loop's last pull (-1 = no record).
        /// Unverified claims: callers act on a majority of them, never on one peer's. Only that pull writes this, and on a
        /// node that does not cast ValidatorMembershipPull — both ask the live casters and record members; other callers
        /// ask other peers (any validator, or a single caster) and used to overwrite it.
        /// </summary>
        public static IReadOnlyList<long> LastObservedPeerHeads { get; private set; } = Array.Empty<long>();

        /// <summary>Test hook.</summary>
        internal static void SetObservedPeerHeadsForTests(params long[] heads) => LastObservedPeerHeads = heads;

        /// <summary>
        /// The lowest seq above <paramref name="localHeadSeq"/> at which two responders return records with different
        /// hashes, or null when none does. Sync applies a finalized record without the live effective-height check, so a
        /// record whose proposer withheld it while its signers went on to sign another set can still reach a lagging node;
        /// when the responders disagree at a seq, that node cannot tell which record its peers hold.
        /// </summary>
        /// <remarks>
        /// Only records that verify count: each responder's records are read as the run adoption could follow from this
        /// node's head as it is now (<see cref="VerifiedRun"/>), every one signed as the successor of the one before. A
        /// record that is unsigned, signed by others or not a successor is no evidence that the peers disagree; counted,
        /// one peer's made-up hash at the next seq kept this node from adopting the record every other peer held.
        /// On the chain's record an election takes the place of what a committee signed there and no block carries, and any
        /// rung of one election leaves the others their turn (CasterMembershipStore.TryAppend): there only two elections disagree.
        /// </remarks>
        internal static long? ContestedSeq(long localHeadSeq, IEnumerable<(string Ip, long HeadSeq, List<CasterMembershipRecord> Records)> responses)
        {
            long? lowest = null;
            var onChain = MembershipChain.ChainBefore((Globals.LastBlock?.Height ?? -1) + 1) is { Count: > 0 } chain ? chain[^1].RecordSeq : (long?)null;
            foreach (var group in responses
                         .SelectMany(r => VerifiedRun(r.Records))
                         .Where(rec => rec != null && rec.RecordSeq > localHeadSeq)
                         .GroupBy(rec => rec.RecordSeq))
            {
                var elections = group.Key == onChain + 1 ? group.Where(VreeElection.IsElectionRecord).Select(rec => ConsensusMessageFormatter.NormalizeHash(rec.EpochHash)).ToList() : new List<string>();
                if ((elections.Count > 0 ? elections : group.Select(rec => rec.RecordHash)).Distinct(StringComparer.Ordinal).Count() > 1
                    && (lowest == null || group.Key < lowest))
                    lowest = group.Key;
            }
            return lowest;
        }

        /// <summary>
        /// The records of one responder that adoption could follow, each verified as the successor of the one before, from
        /// this node's head as it is when the answers are judged (a record adopted while the pull waited moves it). Both
        /// paths adoption may take are read: the successors of the head this node holds, and, when the responder offers a
        /// valid record at the head's own seq (a sibling, which may replace the head), that record and its successors.
        /// With no head, the run from a valid genesis.
        /// </summary>
        private static List<CasterMembershipRecord> VerifiedRun(List<CasterMembershipRecord>? records)
        {
            if (records == null || records.Count == 0) return new List<CasterMembershipRecord>();
            var offered = new Dictionary<long, CasterMembershipRecord>();
            foreach (var r in records)
                if (r != null && !offered.ContainsKey(r.RecordSeq)) offered[r.RecordSeq] = r;

            // The run that follows prev from seq on, each record judged against the one before.
            List<CasterMembershipRecord> Follow(CasterMembershipRecord? prev, long seq)
            {
                var run = new List<CasterMembershipRecord>();
                CasterMembershipRecord? BySeq(long s) => run.FirstOrDefault(x => x.RecordSeq == s) ?? CasterMembershipStore.GetBySeq(s);
                for (; offered.TryGetValue(seq, out var next); seq++)
                {
                    if (!CasterMembershipStore.ValidateSuccessor(prev, next, out _, termEnded: true, bySeq: BySeq)) break;
                    run.Add(next);
                    prev = next;
                }
                return run;
            }

            var head = CasterMembershipStore.GetCurrent();
            if (head == null) return Follow(null, 0);

            var verified = Follow(head, head.RecordSeq + 1);
            var predecessor = head.RecordSeq > 0 ? CasterMembershipStore.GetBySeq(head.RecordSeq - 1) : null;
            if (offered.TryGetValue(head.RecordSeq, out var sibling)
                && !string.Equals(sibling.RecordHash, head.RecordHash, StringComparison.Ordinal)
                && (head.RecordSeq == 0 || predecessor != null))
            {
                verified.AddRange(Follow(predecessor, head.RecordSeq));
            }
            return verified;
        }

        /// <summary>
        /// Applies the responders' records, longest chain first (every record is fully validated on append). Nothing is
        /// adopted at or above a contested seq (<see cref="ContestedSeq"/>): that is logged and raised to the operator as
        /// a membership fork, and the next pull asks again. Returns the number of records applied.
        /// </summary>
        /// <summary>
        /// A node with no record asks for every record from genesis, and peers on different eras (each started by a
        /// seed-signed genesis at a coordinated restart) answer with different records at seq 0. That made seq 0
        /// contested and the node adopted nothing, pull after pull, for as long as one peer it asked was on an older era
        /// (mainnet, 24 October 2026: two casters still served the era of 7,414,847). Eras only move forward, so the newest
        /// genesis that is valid and not ended by an operator reset is the seeds' latest restart: only its responders are
        /// adopted from. Two acceptable geneses at the same height cannot be told apart, and the responders are left as
        /// they are (seq 0 stays contested). A node that holds a record asks from its head and sees no genesis.
        /// </summary>
        internal static List<(string Ip, long HeadSeq, List<CasterMembershipRecord> Records)> NewestEraResponses(
            long localHeadSeq, List<(string Ip, long HeadSeq, List<CasterMembershipRecord> Records)> responses,
            Func<CasterMembershipRecord, bool> genesisAcceptable)
        {
            if (localHeadSeq >= 0)
                return responses;
            var withGenesis = responses
                .Select(r => (Response: r, Genesis: r.Records.FirstOrDefault(rec => rec != null && rec.RecordSeq == 0)))
                .Where(x => x.Genesis != null)
                .ToList();
            // Each copy is judged before copies are merged: a record's hash leaves out its signatures, so an unsigned copy
            // and a signed one share it, and judging only the first copy let a stripped copy hide the newest valid era.
            var acceptable = withGenesis.Select(x => x.Genesis!)
                .Where(genesisAcceptable)
                .GroupBy(g => g.RecordHash, StringComparer.Ordinal).Select(g => g.First())
                .OrderByDescending(g => g.EffectiveFromHeight)
                .ToList();
            if (acceptable.Count == 0 || (acceptable.Count > 1 && acceptable[1].EffectiveFromHeight == acceptable[0].EffectiveFromHeight))
                return responses;
            var newest = acceptable[0];
            var chosen = withGenesis.Where(x => x.Genesis!.RecordHash == newest.RecordHash).Select(x => x.Response).ToList();
            var leftOut = withGenesis.Where(x => x.Genesis!.RecordHash != newest.RecordHash).ToList();
            if (leftOut.Count > 0)
                CasterLogUtility.Log(
                    $"MEMBERSHIP: adopting the newest era (genesis effective at {newest.EffectiveFromHeight}); left out {leftOut.Count} responder(s) on other eras: " +
                    string.Join(", ", leftOut.Select(x => $"{x.Response.Ip}=genesis {x.Genesis!.EffectiveFromHeight}")) + ".",
                    "MEMBERSHIP");
            return chosen;
        }

        internal static int AdoptResponses(long localHeadSeq, List<(string Ip, long HeadSeq, List<CasterMembershipRecord> Records)> responses)
        {
            responses = NewestEraResponses(localHeadSeq, responses,
                g => g.EffectiveFromHeight > CasterMembershipStore.ClearedGenesisFromHeight() && CasterMembershipStore.ValidateSuccessor(null, g, out _));
            // An election or reset above this node's tip cannot be adopted yet: it is judged on the block that carries it,
            // and a copy of that block may come without it.
            CarriedRecordCompletion.NotePeerRecords(responses.Select(r => ((string?)r.Ip, (List<CasterMembershipRecord>?)r.Records)));
            var contested = ContestedSeq(localHeadSeq, responses);
            if (contested is { } seq)
            {
                var holders = responses
                    .Where(r => r.Records.Any(rec => rec?.RecordSeq == seq))
                    .Select(r => $"{r.Ip}={r.Records.First(rec => rec?.RecordSeq == seq).RecordHash}");
                var line = $"MEMBERSHIP FORK: peers hold different records at seq {seq} ({string.Join(", ", holders)}); nothing at or above it is adopted from this pull.";
                CasterLogUtility.Log(line, "MEMBERSHIP");
                ErrorLogUtility.LogError(line, "CasterDiscoveryService.AdoptResponses()");
                ConsoleWriterService.Output(line);
            }

            var total = 0;
            foreach (var r in responses.OrderByDescending(x => x.HeadSeq))
            {
                var records = contested is { } floor ? r.Records.Where(rec => rec != null && rec.RecordSeq < floor).ToList() : r.Records;
                if (records.Count == 0) continue;
                var applied = CasterMembershipStore.TryAppendChain(records, out var refusal, GenesisHolders(responses, records));
                total += applied;
                if (applied > 0)
                    CasterLogUtility.Log($"MEMBERSHIP: adopted {applied} record(s) from {r.Ip} (their head {r.HeadSeq}).", "MEMBERSHIP");
                else if (refusal != null && r.HeadSeq > (CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1))
                {
                    // Said out loud: a node that cannot adopt the record its peers hold waits at the tip, and the reason was
                    // thrown away, so it looked like a silent stall (mainnet, 24 October 2026).
                    LastAdoptionRefusal = $"{r.Ip} (their head {r.HeadSeq}): {refusal}";
                    CasterLogUtility.Log($"MEMBERSHIP: nothing adopted from {LastAdoptionRefusal}.", "MEMBERSHIP");
                }
            }
            return total;
        }

        /// <summary>
        /// How many responders hold a valid copy of the genesis in <paramref name="records"/> (0 when it has none): what an
        /// older reset marker asks of a genesis below it (CasterMembershipStore.LegacyResetHeight).
        /// </summary>
        internal static int GenesisHolders(List<(string Ip, long HeadSeq, List<CasterMembershipRecord> Records)> responses, List<CasterMembershipRecord> records)
        {
            var genesis = records.FirstOrDefault(rec => rec != null && rec.RecordSeq == 0);
            if (genesis == null)
                return 0;
            return responses
                .Where(r => r.Records.Any(rec => rec != null && rec.RecordSeq == 0
                    && string.Equals(rec.RecordHash, genesis.RecordHash, StringComparison.Ordinal)
                    && CasterMembershipStore.ValidateSuccessor(null, rec, out _)))
                .Select(r => r.Ip)
                .Distinct(StringComparer.Ordinal)
                .Count();
        }

        /// <summary>The last time a peer's records above our head were all refused: who, and why. Diagnostics.</summary>
        internal static string? LastAdoptionRefusal { get; private set; }

        /// <summary>
        /// The longest answer to GetMembershipRecord that is read. The longest honest one is a whole history from its genesis
        /// record (a node with no record asks for it): a few hundred bytes a record, and two thirds of the electorate's
        /// signatures on an election. The answer used to be read whole, whatever its length, and turned into objects with no
        /// bound, by a pull that asks every connected peer once a minute. Test seam.
        /// </summary>
        internal static int MaxMembershipReplyBytes = 16 * 1024 * 1024;

        /// <summary>How many records no block carries a node may hold and still ask its peers for all of them again (<see cref="FetchAndAdoptMembershipAsync"/>).</summary>
        private const long MaxUncarriedAskedAgain = 64;

        /// <summary>What an answer to GetMembershipRecord may hold before any of it is turned into objects, with the list bounds of <see cref="MembershipRecordResponse"/>.</summary>
        internal static readonly JsonShape MembershipReplyShape = new(MaxDepth: 8, MaxItems: 256, MaxContainers: 262_144, MaxStringBytes: 4 * 1024, ObjectRoot: true);

        /// <summary>A peer's answer to GetMembershipRecord, or null when it is not one: longer than <see cref="MaxMembershipReplyBytes"/>, or not of <see cref="MembershipReplyShape"/>.</summary>
        internal static MembershipRecordResponse? ParseMembershipReply(string? body)
        {
            if (string.IsNullOrEmpty(body) || BoundedJson.Refusal(body, MembershipReplyShape, typeof(MembershipRecordResponse)) != null) return null;
            return Newtonsoft.Json.JsonConvert.DeserializeObject<MembershipRecordResponse>(body);
        }

        /// <summary>The body as text, or null when it is longer than <paramref name="maxBytes"/>: no more than that is read, and the buffer grows with what arrives.</summary>
        internal static async Task<string?> ReadBodyBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
        {
            if (content.Headers.ContentLength is long announced && announced > maxBytes) return null;
            await using var stream = await content.ReadAsStreamAsync(ct);
            using var body = new MemoryStream();
            var buffer = new byte[81_920];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), ct)) > 0)
            {
                if (body.Length + read > maxBytes) return null;
                body.Write(buffer, 0, read);
            }
            return System.Text.Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
        }

        /// <summary>One peer's membership records after a seq (GetMembershipRecord), or null when it does not answer, or answers with what <see cref="ParseMembershipReply"/> refuses. Replaceable for tests.</summary>
        /// <remarks>A peer is asked only at an address <see cref="InputValidationHelper.TryGetPeerIP"/> reads: the addresses
        /// asked include the ones listed in the held membership record, which record validation does not check the form of.</remarks>
        internal static Func<string, long, Task<MembershipRecordResponse?>> FetchMembershipResponse = async (ip, sinceSeq) =>
        {
            if (!InputValidationHelper.TryGetPeerIP(ip, out var peerIp))
                return null;
            using var client = Globals.HttpClientFactory.CreateClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var url = $"http://{peerIp}:{Globals.ValAPIPort}/valapi/validator/GetMembershipRecord/{sinceSeq}";
            // Headers only: the body is read below, up to the limit, not buffered whole first.
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            return ParseMembershipReply(await ReadBodyBoundedAsync(resp.Content, MaxMembershipReplyBytes, cts.Token));
        };

        /// <summary>
        /// Wave 3: record-era adoption. Pulls membership records after our head from up to 10 peers
        /// in parallel, verifies each chain locally (TryAppendChain runs full successor validation),
        /// adopts the highest valid seq, heals stragglers by pushing them the records they miss,
        /// and returns the adopted committee as a Peers list (null = no record available anywhere).
        /// </summary>
        /// <param name="carried">Records a peer pushed with its message (a caster's probe): one more response to the same pull,
        /// adopted only as the responders' own are, so nothing is taken on that peer's word alone at a seq the others contest.</param>
        internal static async Task<List<Peers>?> FetchAndAdoptMembershipAsync(List<string> peerIPs, bool reconcileWhenUnchanged = true, bool observeHeads = false,
            (string Ip, long HeadSeq, List<CasterMembershipRecord> Records)? carried = null)
        {
            // Run detached as well (after a promotion, a VREE survey or probe): what reads and writes the stores is inside
            // DbBackgroundWork, so closing them waits for it; the peers are asked outside it. While a close is under way
            // nothing is adopted.
            CasterMembershipRecord? localHead;
            var from = -2L;
            using (var reading = DbBackgroundWork.Enter())
            {
                if (!reading.Entered) return null;
                localHead = CasterMembershipStore.GetCurrent();
                // ROTATION-LIVENESS: GetSince is exclusive; ask from head-1 so the peer also returns its record
                // AT our head seq — a canonical sibling (same set, lower hash) is adopted by TryAppend.
                if (localHead != null) from = localHead.RecordSeq - 1;
                // From lower where this node holds more than one record no block carries: an election has the number of the first of them.
                // Not over any number of them: every peer sends all that lie above.
                if (localHead != null && Globals.IsChainSynced && CasterMembershipStore.HeadToExtend() is { } onChain && localHead.RecordSeq - onChain.RecordSeq <= MaxUncarriedAskedAgain)
                    from = Math.Min(from, onChain.RecordSeq);
            }
            var localHeadSeq = localHead?.RecordSeq ?? -1;

            var responses = new System.Collections.Concurrent.ConcurrentBag<(string Ip, long HeadSeq, List<CasterMembershipRecord> Records)>();
            if (carried is { } pushed) responses.Add(pushed);
            var tasks = peerIPs.Select(async ip =>
            {
                try
                {
                    var parsed = await FetchMembershipResponse(ip, from);
                    // A lone election text for a rung that never opened here is left out before any of its signatures is verified.
                    // That reads the stores: inside DbBackgroundWork once the answer is in (a close waits for it, not for the peer).
                    if (parsed != null)
                    {
                        using var filtering = DbBackgroundWork.Enter();
                        if (filtering.Entered)
                            responses.Add((ip, parsed.HeadSeq, (parsed.Records ?? new List<CasterMembershipRecord>()).Where(r => VreeElection.IncomingRefusal(r) == null).ToList()));
                    }
                }
                catch { /* unreachable */ }
            });
            await Task.WhenAll(tasks);
            using var adopting = DbBackgroundWork.Enter();
            if (!adopting.Entered) return null;
            if (observeHeads && !responses.IsEmpty)
                LastObservedPeerHeads = responses.Select(x => x.HeadSeq).ToList();

            AdoptResponses(localHeadSeq, responses.ToList());
            // The periodic pulls ask every peer that should hold the record: what they answer shows whether this node's
            // records are of another history than theirs, which no append can mend.
            if (observeHeads) MembershipHistorySwitch.Observe(responses.ToList());

            var head = CasterMembershipStore.GetCurrent();
            if (head == null)
                return null;

            // Straggler healing (owner request): push missing records to peers behind our head.
            foreach (var r in responses.Where(x => x.HeadSeq < head.RecordSeq))
            {
                // Pushed to an address only (TryGetPeerIP), as the pull above asks one.
                if (!InputValidationHelper.TryGetPeerIP(r.Ip, out var ip)) continue;
                var missing = CasterMembershipStore.GetSince(r.HeadSeq);
                if (missing.Count == 0) continue;
                _ = Task.Run(async () =>
                {
                    foreach (var rec in missing.OrderBy(x => x.RecordSeq))
                    {
                        try
                        {
                            using var client = Globals.HttpClientFactory.CreateClient();
                            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                            var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/AnnounceMembershipRecord";
                            using var content = new StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(rec), System.Text.Encoding.UTF8, "application/json");
                            await client.PostAsync(uri, content, cts.Token);
                        }
                        catch { break; }
                    }
                    CasterLogUtility.Log($"MEMBERSHIP: pushed {missing.Count} record(s) to straggler {ip} (was at {r.HeadSeq}, head {head.RecordSeq}).", "MEMBERSHIP");
                });
            }

            // The round loop's periodic pull passes false: a full reconcile re-adds members that eviction just removed,
            // bypassing the heal probe streak; it only prunes non-members (BlockcasterNode.RecordHoldAsync).
            if (reconcileWhenUnchanged || head.RecordHash != localHead?.RecordHash)
                CasterMembershipService.ReconcileBlockCastersToRecord(head);

            return head.Casters.Select(c => new Peers
            {
                IsIncoming = false,
                IsOutgoing = true,
                PeerIP = c.PeerIP,
                FailCount = 0,
                IsValidator = true,
                ValidatorAddress = c.Address,
                ValidatorPublicKey = c.PublicKey,
            }).ToList();
        }

        /// <summary>
        /// EVICTION-AWARE: Continuous eviction check. If this node thinks it's a caster but
        /// no reachable peer caster lists it, this node was evicted and should stand down.
        /// Called periodically from MonitorCasters(). Returns true if this node was evicted
        /// (caller should flip IsBlockCaster=false and remove self from BlockCasters).
        /// Skips the check during true cold start (no reachable peers).
        /// </summary>
        public static async Task<bool> PerformEvictionAwarenessCheckAsync()
        {
            if (!Globals.IsBlockCaster || string.IsNullOrEmpty(Globals.ValidatorAddress))
                return false;

            // SEAT-HEAL: in the record era the signed record is the answer. Peers' live lists drop a restarted member
            // until it resumes, so "nobody lists us" there would stand down every member mid-resume.
            if (CasterMembershipStore.GetSeatRecord() is { } seatHead)
                return !seatHead.Casters.Any(c => c.Address == Globals.ValidatorAddress);

            var peerCasters = Globals.BlockCasters.ToList()
                .Where(c => !string.IsNullOrEmpty(c.PeerIP) && c.ValidatorAddress != Globals.ValidatorAddress)
                .Select(c => c.PeerIP!.Replace("::ffff:", ""))
                .ToList();

            if (peerCasters.Count == 0)
            {
                // Solo caster or no peers to check against — can't determine eviction
                return false;
            }

            var (selfConfirmed, liveCasterList, peersReached) = await VerifySelfInRemoteCasterListsAsync(peerCasters);

            // If no peers were reachable at all, we can't conclude eviction (network issue)
            if (peersReached == 0)
            {
                CasterLogUtility.Log(
                    "EvictionCheck: no peers reachable — cannot determine eviction status, skipping",
                    "EVICTION-AWARE");
                return false;
            }

            // Peers responded but none listed us → we were evicted
            if (!selfConfirmed)
            {
                CasterLogUtility.Log(
                    $"EvictionCheck: {peersReached} peer(s) reachable, NONE list us as caster → EVICTED. " +
                    $"Standing down. Live caster count from peers: {liveCasterList?.Count ?? 0}",
                    "EVICTION-AWARE");
                ConsoleWriterService.OutputValCaster(
                    $"[EVICTION-AWARE] This node was evicted from the caster pool by peers. " +
                    $"Standing down to regular validator. Will wait for re-promotion if needed.");

                // Replace our BlockCasters with the live list from peers if available
                if (liveCasterList != null && liveCasterList.Count > 0
                    && liveCasterList.All(ci => string.IsNullOrEmpty(ci.PeerIP) || InputValidationHelper.IsPeerIPAddress(ci.PeerIP)))
                {
                    var nBag = new System.Collections.Concurrent.ConcurrentBag<Peers>();
                    foreach (var ci in liveCasterList)
                    {
                        nBag.Add(new Peers
                        {
                            PeerIP = InputValidationHelper.TryGetPeerIP(ci.PeerIP, out var peerIp) ? peerIp : "",
                            IsValidator = true,
                            ValidatorAddress = ci.Address,
                            ValidatorPublicKey = ci.PublicKey,
                            FailCount = 0,
                        });
                    }
                    Globals.BlockCasters = nBag;
                    Globals.SyncKnownCastersFromBlockCasters();
                    CasterLogUtility.Log(
                        $"EvictionCheck: replaced BlockCasters with {liveCasterList.Count} peers from live list",
                        "EVICTION-AWARE");
                }

                // Ensure our own entry is gone — StartCastingRounds trusts our own list, so a
                // leftover self entry would immediately re-flip IsBlockCaster=true (flap).
                if (Globals.BlockCasters.Any(c => c.ValidatorAddress == Globals.ValidatorAddress))
                {
                    var prunedBag = new System.Collections.Concurrent.ConcurrentBag<Peers>(
                        Globals.BlockCasters.ToList().Where(c => c.ValidatorAddress != Globals.ValidatorAddress));
                    Globals.BlockCasters = prunedBag;
                    Globals.SyncKnownCastersFromBlockCasters();
                    CasterLogUtility.Log(
                        "EvictionCheck: pruned self from local BlockCasters after stand-down",
                        "EVICTION-AWARE");
                }

                Globals.IsBlockCaster = false;
                return true;
            }

            return false;
        }

        #endregion

        #region Block catch-up helpers

        /// <summary>
        /// Pushes the last N blocks to a peer via HTTP POST to their ReceiveBlock endpoint.
        /// Used after promotion to ensure the newly promoted caster is synced to the current
        /// chain tip before it needs to participate in consensus (generate proofs, serve blocks).
        /// Fire-and-forget — failures are logged but don't affect promotion status.
        /// </summary>
        internal static async Task PushRecentBlocksToPeer(string peerIp, int blockCount = 3)
        {
            var lastBlock = Globals.LastBlock;
            if (lastBlock == null || lastBlock.Height <= 0)
                return;

            var startHeight = Math.Max(1, lastBlock.Height - blockCount + 1);
            var pushed = 0;

            for (long h = startHeight; h <= lastBlock.Height; h++)
            {
                try
                {
                    var block = BlockchainData.GetBlockByHeight(h);
                    if (block == null)
                        continue;

                    var blockJson = JsonConvert.SerializeObject(block);
                    using var client = Globals.HttpClientFactory.CreateClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var uri = $"http://{peerIp}:{Globals.ValAPIPort}/valapi/validator/ReceiveCatchUpBlock";
                    using var content = new StringContent(blockJson, Encoding.UTF8, "application/json");
                    var response = await client.PostAsync(uri, content, cts.Token).ConfigureAwait(false);
                    
                    if (response.IsSuccessStatusCode)
                        pushed++;
                    else
                        CasterLogUtility.Log(
                            $"PushRecentBlocks: block {h} to {peerIp} returned {response.StatusCode}",
                            "CasterFlow");
                }
                catch (Exception ex)
                {
                    CasterLogUtility.Log(
                        $"PushRecentBlocks: block {h} to {peerIp} failed: {ex.Message}",
                        "CasterFlow");
                }
            }

            if (pushed > 0)
                CasterLogUtility.Log(
                    $"PushRecentBlocks: pushed {pushed}/{blockCount} blocks (heights {startHeight}–{lastBlock.Height}) to {peerIp}",
                    "CasterFlow");
        }

        #endregion

        #region Chain-Based Validator Liveness Sweep

        /// <summary>
        /// Block interval for the chain-based validator liveness sweep.
        /// Every 500 blocks (~83 min at 10s/block), reconcile NetworkValidators against
        /// on-chain REGISTER/HEARTBEAT TX activity from VBTCValidatorRegistry.
        /// </summary>
        public const int ChainSweepIntervalBlocks = 500;

        /// <summary>Height at which the last chain-based sweep ran. Prevents duplicate runs at the same boundary.</summary>
        private static long _lastChainSweepHeight = -1;

        /// <summary>
        /// Periodically reconciles <see cref="Globals.NetworkValidators"/> against on-chain
        /// validator activity (REGISTER/HEARTBEAT TXs) from <see cref="Bitcoin.Services.VBTCValidatorRegistry"/>.
        /// 
        /// Called from <see cref="BlockcasterNode.MonitorCasters"/> every 500 blocks.
        /// 
        /// Phase 1 — Remove stale: validators in NetworkValidators but NOT in the on-chain
        ///           active set are removed (they haven't posted a TX in the scan window).
        /// Phase 2 — Discover new: validators in the on-chain active set but NOT in
        ///           NetworkValidators are added as fully trusted.
        /// Phase 3 — Refresh active: validators in both sets get LastSeen updated.
        /// 
        /// No HTTP pinging — purely on-chain data. Scales without network overhead.
        /// </summary>
        public static async Task ChainBasedValidatorSweepAsync()
        {
            if (!Globals.IsBlockCaster)
                return;

            var currentHeight = Globals.LastBlock?.Height ?? 0;
            if (currentHeight <= 0)
                return;

            // Height gate: only run at 500-block boundaries, once per boundary
            if (currentHeight % ChainSweepIntervalBlocks != 0 || currentHeight == _lastChainSweepHeight)
                return;

            _lastChainSweepHeight = currentHeight;

            try
            {
                // Get the canonical on-chain active validator set (scans last 1000 blocks)
                var onChainValidators = Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidators();
                if (onChainValidators == null || onChainValidators.Count == 0)
                {
                    CasterLogUtility.Log(
                        $"ChainSweep height={currentHeight}: on-chain active set is empty — skipping sweep (chain may not be synced)",
                        "CHAIN-SWEEP");
                    return;
                }

                var onChainAddresses = new HashSet<string>(
                    onChainValidators
                        .Where(v => !string.IsNullOrEmpty(v.ValidatorAddress))
                        .Select(v => v.ValidatorAddress),
                    StringComparer.Ordinal);

                var onChainByAddress = onChainValidators
                    .Where(v => !string.IsNullOrEmpty(v.ValidatorAddress))
                    .ToDictionary(v => v.ValidatorAddress, v => v, StringComparer.Ordinal);

                var selfAddress = Globals.ValidatorAddress ?? "";
                var currentCasterAddresses = Globals.BlockCasters.ToList()
                    .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress))
                    .Select(c => c.ValidatorAddress!)
                    .ToHashSet(StringComparer.Ordinal);

                int removed = 0;
                int added = 0;
                int refreshed = 0;

                // ── Phase 1: Remove stale validators not in on-chain active set ──
                var networkValSnapshot = Globals.NetworkValidators.ToArray();
                foreach (var kvp in networkValSnapshot)
                {
                    var addr = kvp.Key;
                    var nv = kvp.Value;

                    // Never remove ourselves
                    if (addr == selfAddress)
                        continue;

                    // Skip current casters — they're managed by PingCasters/AuditExistingCasterVersions
                    if (currentCasterAddresses.Contains(addr))
                        continue;

                    if (!onChainAddresses.Contains(addr))
                    {
                        // Not in on-chain active set → hasn't posted a TX in ~1000 blocks → stale
                        Globals.NetworkValidators.TryRemove(addr, out _);
                        removed++;
                        CasterLogUtility.Log(
                            $"ChainSweep REMOVE: {addr} — no on-chain TX in scan window (ip={nv.IPAddress} lastSeen={nv.LastSeen} failCount={nv.CheckFailCount})",
                            "CHAIN-SWEEP");
                        ConsoleWriterService.OutputValCaster(
                            $"[ChainSweep] Removed stale validator {addr} — no on-chain activity in {Bitcoin.Services.VBTCValidatorRegistry.SCAN_WINDOW} blocks");
                    }
                }

                // ── Phase 2: Add newly discovered on-chain validators ──
                var now = TimeUtil.GetTime();
                foreach (var onChainVal in onChainValidators)
                {
                    if (string.IsNullOrEmpty(onChainVal.ValidatorAddress))
                        continue;

                    // Skip self
                    if (onChainVal.ValidatorAddress == selfAddress)
                        continue;

                    // Skip if already in NetworkValidators
                    if (Globals.NetworkValidators.ContainsKey(onChainVal.ValidatorAddress))
                        continue;

                    // Skip validators without usable data
                    var pk = onChainVal.FrostPublicKey;
                    if (string.IsNullOrWhiteSpace(pk) || pk == "PLACEHOLDER_FROST_PUBLIC_KEY")
                        continue;

                    var ip = (onChainVal.IPAddress ?? "").Replace("::ffff:", "");
                    if (string.IsNullOrEmpty(ip))
                        continue;

                    // Add as fully trusted — on-chain TX is strong proof of legitimacy
                    var newNv = new Models.NetworkValidator
                    {
                        Address = onChainVal.ValidatorAddress,
                        IPAddress = ip,
                        PublicKey = pk,
                        IsFullyTrusted = true,
                        LastSeen = now,
                        CheckFailCount = 0,
                        FirstSeenAtHeight = currentHeight,
                        FirstAdvertised = now,
                    };
                    Globals.NetworkValidators[onChainVal.ValidatorAddress] = newNv;
                    added++;
                    CasterLogUtility.Log(
                        $"ChainSweep ADD: {onChainVal.ValidatorAddress} — discovered from on-chain TX (ip={ip} lastHeartbeat={onChainVal.LastHeartbeatBlock})",
                        "CHAIN-SWEEP");
                    ConsoleWriterService.OutputValCaster(
                        $"[ChainSweep] Added new validator {onChainVal.ValidatorAddress} from on-chain data (ip={ip})");
                }

                // ── Phase 3: Refresh LastSeen for validators in both sets ──
                foreach (var kvp in Globals.NetworkValidators)
                {
                    if (kvp.Key == selfAddress)
                        continue;

                    if (onChainAddresses.Contains(kvp.Key))
                    {
                        var nv = kvp.Value;
                        nv.LastSeen = now;
                        nv.CheckFailCount = 0;
                        Globals.NetworkValidators[kvp.Key] = nv;
                        refreshed++;
                    }
                }

                // Clear proof cache if pool changed
                if (removed > 0 || added > 0)
                    ProofUtility.ClearProofGenerationCache();

                CasterLogUtility.Log(
                    $"ChainSweep COMPLETE height={currentHeight}: removed={removed} added={added} refreshed={refreshed} " +
                    $"onChainActive={onChainValidators.Count} networkValidators={Globals.NetworkValidators.Count}",
                    "CHAIN-SWEEP");

                if (removed > 0 || added > 0)
                {
                    ConsoleWriterService.OutputValCaster(
                        $"[ChainSweep] Sweep at height {currentHeight}: -{removed} stale, +{added} new, ~{refreshed} refreshed. " +
                        $"Pool: {Globals.NetworkValidators.Count} validators");
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(
                    $"ChainBasedValidatorSweepAsync error at height {currentHeight}: {ex.Message}",
                    "CasterDiscoveryService.ChainBasedValidatorSweepAsync");
                CasterLogUtility.Log(
                    $"ChainSweep ERROR: {ex.Message}",
                    "CHAIN-SWEEP");
            }
        }

        #endregion
    }
}
