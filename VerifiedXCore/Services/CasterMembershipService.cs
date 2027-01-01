using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using System.Text;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Wave 3: rotation orchestration on top of <see cref="CasterMembershipStore"/>.
    /// RECORD-FIRST rule: a caster-set change (promotion/demotion/departure) first becomes a
    /// majority-signed membership record; only then is the live BlockCasters bag mutated.
    /// If signature collection fails, the change is aborted and the set stays consistent.
    /// All methods no-op (returning true) while the record era is inactive, so legacy flows
    /// are untouched until a genesis record is minted at the coordinated restart (Wave 6).
    /// </summary>
    public static class CasterMembershipService
    {
        /// <summary>
        /// Builds record head+1 applying the given change, collects majority signatures from the
        /// CURRENT record's casters, appends locally, and broadcasts the finalized record.
        /// Returns false when the record era is active but the rotation could not be completed —
        /// callers must then ABORT the live-set mutation.
        /// </summary>
        public static async Task<bool> ProposeRotationAsync(string changeType, string changedAddress, CasterInfo? addedCaster, long holdSeconds = 0)
        {
            if (!CasterMembershipStore.RecordEraActive)
                return true; // legacy era — nothing to do

            try
            {
                var head = CasterMembershipStore.GetCurrent();
                if (head == null)
                {
                    CasterLogUtility.Log("MEMBERSHIP: rotation aborted — no head record.", "MEMBERSHIP");
                    return false;
                }

                // Derive the new caster set from the head record (authoritative), not the bag.
                var newSet = head.Casters.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.PeerIP, PublicKey = c.PublicKey }).ToList();
                if (changeType == "Promotion")
                {
                    if (addedCaster == null || string.IsNullOrEmpty(addedCaster.Address))
                        return false;
                    if (!newSet.Any(c => c.Address == addedCaster.Address))
                        newSet.Add(new CasterInfo { Address = addedCaster.Address, PeerIP = (addedCaster.PeerIP ?? "").Replace("::ffff:", ""), PublicKey = addedCaster.PublicKey ?? "" });
                    // SEAT-HEAL: a promotion into a full record can never append (cap), and used to lock every signer's
                    // sequence for 10 minutes (Sep 30). Refuse before anyone signs.
                    if (newSet.Count > CasterDiscoveryService.MaxCasters)
                    {
                        CasterLogUtility.Log($"MEMBERSHIP: promotion of {addedCaster.Address} REFUSED — record is full ({head.Casters.Count}/{CasterDiscoveryService.MaxCasters}); a seat frees only after a removal.", "MEMBERSHIP");
                        return false;
                    }
                }
                else if (changeType != VreeElection.MaintenanceHoldChangeType) // Demotion | Departure
                {
                    newSet.RemoveAll(c => c.Address == changedAddress);
                    if (newSet.Count < CasterMembershipStore.MinCommitteeSize)
                    {
                        CasterLogUtility.Log($"MEMBERSHIP: rotation REFUSED — removing {changedAddress} would shrink the committee below {CasterMembershipStore.MinCommitteeSize} (coordinated-shutdown guard; live set keeps the member).", "MEMBERSHIP");
                        return false;
                    }
                }

                var candidate = new CasterMembershipRecord
                {
                    RecordSeq = head.RecordSeq + 1,
                    // ROTATION-LIVENESS: window-quantized so proposers at the same tip window build
                    // the same record (see CasterMembershipStore.ComputeRotationEffectiveHeight).
                    EffectiveFromHeight = CasterMembershipStore.ComputeRotationEffectiveHeight(head.EffectiveFromHeight, Globals.LastBlock?.Height ?? 0),
                    Casters = newSet.OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
                    PrevRecordHash = head.RecordHash,
                    ChangeType = changeType,
                    ChangedAddress = changedAddress ?? "",
                    Signatures = new List<RecordSignature>(),
                    HoldSeconds = changeType == VreeElection.MaintenanceHoldChangeType ? holdSeconds : 0,
                    SchemeVersion = changeType == VreeElection.MaintenanceHoldChangeType ? VreeElection.SchemeVersionV1 : 0,
                };
                candidate.RecordHash = CasterMembershipStore.ComputeRecordHash(candidate);

                // Collect signatures: self first, then the other members of the PREVIOUS set.
                var payload = CasterMembershipStore.CanonicalPayload(candidate);
                var prevSet = head.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
                var need = prevSet.Count / 2 + 1;

                var account = AccountData.GetLocalValidator();
                if (account?.GetPrivKey != null && !string.IsNullOrEmpty(Globals.ValidatorAddress) && prevSet.Contains(Globals.ValidatorAddress))
                {
                    if (CasterMembershipStore.SigningRefusal(candidate.RecordSeq, candidate.RecordHash, CasterMembershipStore.ComputeCasterSetHash(candidate), candidate.EffectiveFromHeight) is { } signingRefusal)
                    {
                        CasterLogUtility.Log($"MEMBERSHIP: refused rotation at seq {candidate.RecordSeq} — {signingRefusal}.", "MEMBERSHIP");
                        return false;
                    }
                    var selfSig = SignatureService.CreateSignature(payload, account.GetPrivKey, account.PublicKey);
                    if (selfSig != "ERROR")
                        candidate.Signatures.Add(new RecordSignature { SignerAddress = Globals.ValidatorAddress, Signature = selfSig });
                }

                var signRequest = JsonConvert.SerializeObject(new MembershipSignRequest { Candidate = candidate, ProposerAddress = Globals.ValidatorAddress ?? "" });
                foreach (var member in head.Casters)
                {
                    if (candidate.Signatures.Count >= need) break;
                    if (member.Address == Globals.ValidatorAddress || !InputValidationHelper.IsPeerIPAddress(member.PeerIP)) continue;
                    try
                    {
                        using var client = Globals.HttpClientFactory.CreateClient();
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        var uri = $"http://{member.PeerIP}:{Globals.ValAPIPort}/valapi/validator/SignMembershipRecord";
                        using var content = new StringContent(signRequest, Encoding.UTF8, "application/json");
                        var resp = await client.PostAsync(uri, content, cts.Token);
                        if (!resp.IsSuccessStatusCode) continue;
                        var body = await resp.Content.ReadAsStringAsync();
                        var sig = JsonConvert.DeserializeObject<RecordSignature>(body);
                        if (sig == null || sig.SignerAddress != member.Address) continue;
                        if (!SignatureService.VerifySignature(sig.SignerAddress, payload, sig.Signature)) continue;
                        if (!candidate.Signatures.Any(s => s.SignerAddress == sig.SignerAddress))
                            candidate.Signatures.Add(sig);
                    }
                    catch { /* unreachable member */ }
                }

                if (candidate.Signatures.Count < need)
                {
                    CasterLogUtility.Log($"MEMBERSHIP: rotation ABORTED — {candidate.Signatures.Count}/{need} signatures for seq {candidate.RecordSeq} ({changeType} {changedAddress}).", "MEMBERSHIP");
                    // ROTATION-LIVENESS (Sep 2026): we are the proposer and we gave up, so this
                    // candidate can never be appended by anyone — release our own signed-seq mark
                    // so the NEXT proposal at this seq (possibly a different set) is not refused as
                    // an equivocation. Testnet 975,533: an aborted 3/4 demotion at seq 16 left a
                    // mark that then refused every promotion at seq 16 for the rest of the outage.
                    CasterMembershipStore.ReleaseSignedMark(candidate.RecordSeq, CasterMembershipStore.ComputeCasterSetHash(candidate));
                    return false;
                }

                if (!CasterMembershipStore.TryAppend(candidate, out var reason))
                {
                    CasterLogUtility.Log($"MEMBERSHIP: rotation append failed — {reason}.", "MEMBERSHIP");
                    // Only the proposer holds the signed candidate, so it can never land now: free our own sequence.
                    CasterMembershipStore.ReleaseSignedMark(candidate.RecordSeq, CasterMembershipStore.ComputeCasterSetHash(candidate));
                    return false;
                }

                await BroadcastRecordAsync(candidate);
                ReconcileBlockCastersToRecord(candidate);
                return true;
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"MEMBERSHIP: rotation error — {ex.Message}", "MEMBERSHIP");
                return false;
            }
        }

        /// <summary>Best-effort push of a finalized record to committee members + known validator peers.</summary>
        public static async Task BroadcastRecordAsync(CasterMembershipRecord record)
        {
            var json = JsonConvert.SerializeObject(record);
            var targets = record.Casters.Select(c => c.PeerIP)
                .Concat(Globals.ValidatorNodes.Values.Select(n => n.NodeIP))
                .Where(ip => InputValidationHelper.IsPeerIPAddress(ip))
                .Select(ip => ip!.Replace("::ffff:", ""))
                .Distinct()
                .Take(20)
                .ToList();

            var tasks = targets.Select(async ip =>
            {
                try
                {
                    using var client = Globals.HttpClientFactory.CreateClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/AnnounceMembershipRecord";
                    using var content = new StringContent(json, Encoding.UTF8, "application/json");
                    await client.PostAsync(uri, content, cts.Token);
                }
                catch { }
            });
            await Task.WhenAll(tasks);
        }

        /// <summary>
        /// Reconciles the live connectivity pool (Globals.BlockCasters) to the given record:
        /// removes entries not in the record, adds record members via the atomic capped add,
        /// and updates IsBlockCaster for self.
        /// From the membership chain's start the pool follows the committee the chain has in force for the next block, not
        /// a record this node holds that no block has carried yet: a member a pending demotion removes keeps casting, and a
        /// caster it promotes is not one, until the block that carries it is written (MembershipChain.AfterCommit).
        /// </summary>
        public static void ReconcileBlockCastersToRecord(CasterMembershipRecord record)
        {
            var next = (Globals.LastBlock?.Height ?? -1) + 1;
            if (MembershipChain.ActiveAt(next) && CasterMembershipStore.GetForHeight(next) is { } inForce)
                record = inForce;

            // A rotation replaces the whole committee a dozen blocks ahead: the outgoing members produce until then.
            if (VreeElection.RotationPending(record, Globals.LastBlock?.Height ?? -1, CasterMembershipStore.GetBySeq))
                return;

            var recordAddrs = record.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);

            var keep = Globals.BlockCasters.ToList().Where(p => !string.IsNullOrEmpty(p.ValidatorAddress) && recordAddrs.Contains(p.ValidatorAddress!)).ToList();
            var nBag = new System.Collections.Concurrent.ConcurrentBag<Peers>();
            keep.ForEach(x => nBag.Add(x));
            Globals.BlockCasters = nBag;

            foreach (var member in record.Casters)
            {
                if (Globals.BlockCasters.Any(p => p.ValidatorAddress == member.Address)) continue;
                CasterDiscoveryService.AddBlockCasterIfRoomAndUnique(new Peers
                {
                    IsIncoming = false,
                    IsOutgoing = true,
                    PeerIP = member.PeerIP,
                    IsValidator = true,
                    ValidatorAddress = member.Address,
                    ValidatorPublicKey = member.PublicKey
                });
            }

            Globals.SyncKnownCastersFromBlockCasters();

            var selfInRecord = !string.IsNullOrEmpty(Globals.ValidatorAddress) && recordAddrs.Contains(Globals.ValidatorAddress);
            if (Globals.IsBlockCaster && !selfInRecord)
            {
                Globals.IsBlockCaster = false;
                CasterLogUtility.Log("MEMBERSHIP: self not in current record — standing down to validator.", "MEMBERSHIP");
            }
        }

        /// <summary>Consecutive-successful-probe ticks required before an evicted record member is
        /// re-added. Asymmetric with PingCasters' 3-consecutive-failure eviction so a marginal link
        /// cannot flap the pool (every bag-count change resets round timing committee-wide).</summary>
        internal const int RequiredHealProbeStreak = 2;

        /// <summary>Per-address consecutive successful heal-probe counter. Entries are dropped on a
        /// failed probe, on successful re-add, and when the address is no longer missing.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _healProbeStreaks = new();

        /// <summary>Test hook: clears heal hysteresis state.</summary>
        internal static void ResetHealState() => _healProbeStreaks.Clear();

        /// <summary>
        /// ADD-ONLY heal of the live connectivity pool (Globals.BlockCasters) against the signed
        /// membership record. PingCasters eviction is otherwise permanent in steady state — the
        /// event-driven reconcile only runs at bootstrap or on newer-record adoption — so a
        /// transient heartbeat outage used to desync a caster's pool until restart. This re-admits
        /// record members that answer heartbeats for <see cref="RequiredHealProbeStreak"/>
        /// consecutive monitor ticks. Never removes entries and never touches self (PingCasters and
        /// eviction-awareness own those decisions). No-ops in the legacy era (bag = quorum basis
        /// there) and on a true cold start (no tip). Returns the number of casters re-added.
        /// </summary>
        internal static async Task<int> TryHealBlockCastersFromRecordAsync(
            CasterMembershipRecord? record = null,
            Func<string, Task<bool>>? probe = null)
        {
            // From the membership chain's start the pool heals to the committee in force for the next block, as it is
            // reconciled (ReconcileBlockCastersToRecord): a member of a record no block has carried yet is not re-added.
            var next = (Globals.LastBlock?.Height ?? -1) + 1;
            record ??= MembershipChain.ActiveAt(next) ? CasterMembershipStore.GetForHeight(next) : CasterMembershipStore.GetCurrent();
            if (record == null)
                return 0;

            // SELF-HEAL (Sep 2026, testnet 975,533): this used to no-op in bootstrap mode. Bootstrap
            // mode is ENTERED because the tip went stale — i.e. exactly when the pool most needs
            // refilling — so the guard turned a recoverable outage into a 16h deadlock: heal ran
            // 26,982 times before bootstrap engaged and zero times after, while the 3 live casters
            // could never reach the 4-of-6 quorum. Heal is add-only, every member comes from the
            // signed record, and each is reachability-probed for a streak before re-add — there is
            // no state in which running it is unsafe, so it has no mode guard at all.

            var bagAddrs = Globals.BlockCasters.ToList()
                .Where(p => !string.IsNullOrEmpty(p.ValidatorAddress))
                .Select(p => p.ValidatorAddress!)
                .ToHashSet(StringComparer.Ordinal);

            var missing = record.Casters
                .Where(c => !string.IsNullOrEmpty(c.Address)
                    && !string.IsNullOrEmpty(c.PeerIP)
                    && c.Address != Globals.ValidatorAddress
                    && !bagAddrs.Contains(c.Address))
                .ToList();

            // Bound the streak dict to currently-missing members; anything that returned via
            // another path (or left the record) restarts its streak if evicted again later.
            foreach (var key in _healProbeStreaks.Keys)
                if (!missing.Any(m => m.Address == key))
                    _healProbeStreaks.TryRemove(key, out _);

            if (missing.Count == 0)
                return 0;

            // SEAT-HEAL: re-add members that cast, not merely answer — a restarted member that is reachable but not yet
            // resumed was re-added here and evicted for disavowing, in a loop (Sep 30). It returns via its resume notice.
            probe ??= CasterSeatService.IsCastingAsync;

            var added = 0;
            foreach (var member in missing)
            {
                var ip = member.PeerIP.Replace("::ffff:", "");

                bool reachable;
                try { reachable = await probe(ip); }
                catch { reachable = false; }

                if (!reachable)
                {
                    _healProbeStreaks.TryRemove(member.Address, out _);
                    continue;
                }

                var streak = _healProbeStreaks.AddOrUpdate(member.Address, 1, (_, v) => v + 1);
                if (streak < RequiredHealProbeStreak)
                {
                    CasterLogUtility.Log(
                        $"HEAL: {member.Address} ({ip}) reachable ({streak}/{RequiredHealProbeStreak}) — awaiting streak before re-add.",
                        "CasterFlow");
                    continue;
                }

                var addResult = CasterDiscoveryService.AddBlockCasterIfRoomAndUnique(new Peers
                {
                    IsIncoming = false,
                    IsOutgoing = true,
                    PeerIP = ip,
                    IsValidator = true,
                    ValidatorAddress = member.Address,
                    ValidatorPublicKey = member.PublicKey
                });

                _healProbeStreaks.TryRemove(member.Address, out _);

                if (addResult)
                {
                    added++;
                    CasterLogUtility.Log(
                        $"HEAL: re-added {member.Address} ({ip}) after eviction — record seq {record.RecordSeq}.",
                        "CasterFlow");
                    ConsoleWriterService.OutputValCaster(
                        $"[Heal] Re-added recovered caster {member.Address} ({ip}) to the pool.");
                }
            }

            if (added > 0)
                Globals.SyncKnownCastersFromBlockCasters();

            return added;
        }

        /// <summary>
        /// SEAT-HEAL: the endpoint's signing path. A removal (Demotion/Departure) is signed only on this node's own
        /// evidence (<see cref="CasterSeatService.RemovalRefusal"/>); an outdated-version claim is checked here directly.
        /// Everything else goes through <see cref="HandleSignRequest"/>.
        /// </summary>
        public static async Task<RecordSignature?> HandleSignRequestAsync(MembershipSignRequest request)
        {
            var candidate = request?.Candidate;
            var head = CasterMembershipStore.GetCurrent();
            var isRemoval = candidate != null && head != null && (candidate.ChangeType == "Demotion" || candidate.ChangeType == "Departure");
            if (isRemoval)
            {
                var target = candidate!.ChangedAddress;
                // Only this node's own evidence lifts the refusal. An answer at the member's listed address is not
                // evidence: nothing proves the member gave it.
                var refusal = CasterSeatService.RemovalRefusal(candidate.ChangeType, target, head!, TimeUtil.GetTime());
                if (refusal != null)
                {
                    CasterLogUtility.Log($"MEMBERSHIP: REFUSED to sign {candidate.ChangeType} of {target} at seq {candidate.RecordSeq} — {refusal}. Proposer={request!.ProposerAddress}", "MEMBERSHIP");
                    return null;
                }
            }
            var sig = HandleSignRequest(request!);
            if (sig != null && isRemoval)
                CasterSeatService.NoteRemovalSigned(candidate!.ChangedAddress, candidate.RecordSeq);
            return sig;
        }

        /// <summary>
        /// Endpoint-side signing decision: verifies the candidate derives from OUR head, that we
        /// are a member of the previous set, and that we have not signed a different record at
        /// this seq. Returns our signature or null.
        /// Note: majority signatures are not required at signing time (they're being collected);
        /// ValidateSuccessor's signature check is enforced at append, not here.
        /// </summary>
        /// <summary>Why a promotion's new entry is not the promoted validator as this node sees it, or null.</summary>
        internal static string? PromotedEntryRefusal(CasterMembershipRecord candidate)
        {
            var entry = candidate.Casters?.FirstOrDefault(c => string.Equals(c.Address, candidate.ChangedAddress, StringComparison.Ordinal));
            if (entry == null) return "the promoted member has no entry";
            if (!InputValidationHelper.IsPeerIPAddress(entry.PeerIP)) return "the promoted member's PeerIP is not an IP address";
            if (!Globals.NetworkValidators.TryGetValue(entry.Address, out var seen) || seen == null)
                return $"this node does not know validator {entry.Address}";
            var seenIp = (seen.IPAddress ?? "").Replace("::ffff:", "");
            if (!string.Equals(entry.PeerIP, seenIp, StringComparison.Ordinal))
                return $"the promoted member's PeerIP {entry.PeerIP} is not where this node sees it ({seenIp})";
            if (!string.Equals(entry.PublicKey, seen.PublicKey ?? "", StringComparison.Ordinal))
                return "the promoted member's PublicKey is not the one this node knows";
            return null;
        }

        public static RecordSignature? HandleSignRequest(MembershipSignRequest request)
        {
            if (request?.Candidate == null)
                return null;
            // Whoever asks chose the texts, and every node would keep them: none is signed that no proposer writes.
            if (MembershipRecordForm.LongText(request.Candidate) is { } tooLong)
            {
                CasterLogUtility.Log($"MEMBERSHIP: REFUSED to sign seq {request.Candidate.RecordSeq}: {tooLong}.", "MEMBERSHIP");
                return null;
            }
            // An election or rotation is never signed here (the electorate signs it, VreeService), and every one was refused
            // below. From the V2 height it is refused first: its text is built only from a record known to be in its grammar.
            if (ElectionTextV2.AppliesTo(request.Candidate))
                return null;

            // Wave 6: GENESIS signing — only a hardcoded seed, only while in an active bootstrap
            // agreement, and only for the exact boundary that agreement produced. This is how the
            // restart event itself arms the record era with no configured height.
            if (request.Candidate.RecordSeq == 0)
                return HandleGenesisSignRequest(request);

            var head = CasterMembershipStore.GetCurrent();
            if (head == null) return null;

            var candidate = request.Candidate;

            // BOOTSTRAP-RESET: seed-majority supersession of a stale committee — its own rule.
            if (string.Equals(candidate.ChangeType, CasterMembershipStore.BootstrapResetChangeType, StringComparison.Ordinal))
                return HandleBootstrapResetSignRequest(request, CasterMembershipStore.HeadToExtend() ?? head);

            // Structural derivation checks (signature-quorum check deliberately excluded here).
            if (candidate.RecordSeq != head.RecordSeq + 1) return null;
            if (!string.Equals(candidate.PrevRecordHash, head.RecordHash, StringComparison.OrdinalIgnoreCase)) return null;
            if (candidate.EffectiveFromHeight <= head.EffectiveFromHeight) return null;
            if (!CasterMembershipStore.EffectiveHeightWithinReach(candidate.EffectiveFromHeight, head.EffectiveFromHeight, Globals.LastBlock?.Height ?? 0))
            {
                CasterLogUtility.Log($"MEMBERSHIP: REFUSED to sign seq {candidate.RecordSeq} — effective height {candidate.EffectiveFromHeight} is beyond what a proposer near our tip builds. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                return null;
            }
            if (candidate.Casters == null || candidate.Casters.Count < CasterMembershipStore.MinCommitteeSize) return null;
            // SEAT-HEAL: the append rejects a set above the cap, so signing one only locks our sequence (Sep 30).
            if (candidate.Casters.Count > CasterDiscoveryService.MaxCasters)
            {
                CasterLogUtility.Log($"MEMBERSHIP: REFUSED to sign seq {candidate.RecordSeq} — {candidate.Casters.Count} casters exceeds the cap {CasterDiscoveryService.MaxCasters}. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                return null;
            }
            if (CasterMembershipStore.ComputeRecordHash(candidate) != candidate.RecordHash) return null;

            // The change must be a single add/remove consistent with ChangeType/ChangedAddress.
            var headSet = head.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            var candSet = candidate.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            var added = candSet.Except(headSet).ToList();
            var removed = headSet.Except(candSet).ToList();
            var validChange = candidate.ChangeType switch
            {
                "Promotion" => added.Count == 1 && removed.Count == 0 && added[0] == candidate.ChangedAddress,
                "Demotion" or "Departure" => added.Count == 0 && removed.Count == 1 && removed[0] == candidate.ChangedAddress,
                VreeElection.MaintenanceHoldChangeType => added.Count == 0 && removed.Count == 0 && VreeElection.HoldShapeRefusal(head, candidate) == null,
                _ => false
            };
            if (!validChange) return null;

            // The promoted member's entry as this node sees that validator: its PeerIP is where it is probed, and the
            // member is demoted on that address's silence, so a record naming another address (proposed so, or as a
            // lower-hash sibling) is not signed. The proposer takes it from the same view (NetworkValidators).
            if (candidate.ChangeType == "Promotion" && PromotedEntryRefusal(candidate) is { } promotedRefusal)
            {
                CasterLogUtility.Log($"MEMBERSHIP: REFUSED to sign seq {candidate.RecordSeq} — {promotedRefusal}. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                return null;
            }

            // The request is unauthenticated: a promotion is signed only for a candidate this node would itself promote.
            if (candidate.ChangeType == "Promotion")
            {
                var addedEntry = candidate.Casters.First(c => string.Equals(c.Address, candidate.ChangedAddress, StringComparison.Ordinal));
                var refusal = CasterDiscoveryService.PromotionSigningRefusal(addedEntry, Globals.LastBlock?.Height ?? 0, TimeUtil.GetTime());
                if (refusal != null)
                {
                    CasterLogUtility.Log($"MEMBERSHIP: REFUSED to sign Promotion of {candidate.ChangedAddress} at seq {candidate.RecordSeq} — {refusal}. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                    return null;
                }
            }
            // A promotion or a hold is signed only when a member proposed it: every proposer signs its record before asking
            // the others (ProposeRotationAsync), so an honest request carries a member's signature over this record, once.
            if (candidate.ChangeType is "Promotion" or VreeElection.MaintenanceHoldChangeType)
            {
                var proposedPayload = CasterMembershipStore.CanonicalPayload(candidate);
                if (CasterMembershipStore.RepeatedSignerRefusal(candidate) != null
                    || candidate.Signatures?.Any(s => s != null && headSet.Contains(s.SignerAddress ?? "")
                        && SignatureService.VerifySignature(s.SignerAddress, proposedPayload, s.Signature)) != true)
                {
                    CasterLogUtility.Log($"MEMBERSHIP: REFUSED to sign {candidate.ChangeType} {candidate.ChangedAddress} at seq {candidate.RecordSeq} — no member of the committee proposed it. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                    return null;
                }
            }

            // Every continuing member keeps its entry exactly: a rotation adds or removes one member and changes no one
            // else's PeerIP or PublicKey (ProposeRotationAsync copies them from the head).
            foreach (var c in candidate.Casters)
            {
                var h = head.Casters.FirstOrDefault(x => string.Equals(x.Address, c.Address, StringComparison.Ordinal));
                if (h != null && (!string.Equals(c.PeerIP, h.PeerIP, StringComparison.Ordinal) || !string.Equals(c.PublicKey, h.PublicKey, StringComparison.Ordinal)))
                {
                    CasterLogUtility.Log($"MEMBERSHIP: REFUSED to sign seq {candidate.RecordSeq} — it changes continuing member {c.Address}'s entry. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                    return null;
                }
            }

            // We must be a member of the PREVIOUS set to be an eligible signer.
            var account = AccountData.GetLocalValidator();
            if (account?.GetPrivKey == null || string.IsNullOrEmpty(Globals.ValidatorAddress)) return null;
            if (!headSet.Contains(Globals.ValidatorAddress)) return null;

            // Equivocation guard: never sign two different caster SETS at the same seq.
            if (CasterMembershipStore.SigningRefusal(candidate.RecordSeq, candidate.RecordHash, CasterMembershipStore.ComputeCasterSetHash(candidate), candidate.EffectiveFromHeight) is { } signingRefusal)
            {
                CasterLogUtility.Log($"MEMBERSHIP: refused rotation at seq {candidate.RecordSeq} — {signingRefusal}. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                return null;
            }

            var payload = CasterMembershipStore.CanonicalPayload(candidate);
            var sig = SignatureService.CreateSignature(payload, account.GetPrivKey, account.PublicKey);
            if (sig == "ERROR") return null;

            CasterLogUtility.Log($"MEMBERSHIP: signed rotation seq={candidate.RecordSeq} ({candidate.ChangeType} {candidate.ChangedAddress}) for proposer {request.ProposerAddress}.", "MEMBERSHIP");
            return new RecordSignature { SignerAddress = Globals.ValidatorAddress, Signature = sig };
        }

        /// <summary>
        /// BOOTSTRAP-RESET (Sep 2026): co-sign a supersession record. We sign only as a hardcoded
        /// seed, only inside an active seed agreement, only while OUR tip is stale enough
        /// (BootstrapResetMinStallSeconds — a seed whose chain is moving refuses), and only for a
        /// record that derives from OUR head with the exact seed set. Membership in the previous
        /// set is deliberately NOT required: the previous set is the thing that cannot be reached.
        /// </summary>
        private static RecordSignature? HandleBootstrapResetSignRequest(MembershipSignRequest request, CasterMembershipRecord head)
        {
            var candidate = request.Candidate!;
            if (!Globals.IsLocalBootstrapCaster || string.IsNullOrEmpty(Globals.ValidatorAddress))
                return null;
            if (BootstrapCoordinationService.State != BootstrapCoordinationService.BootstrapState.Agreed)
                return null;
            var replacesRung = VreeElection.ResetMayReplace(head, candidate, Globals.LastBlock?.Height ?? 0, CasterMembershipStore.TipAgeSeconds());
            if (!replacesRung)
            {
                if (candidate.RecordSeq != head.RecordSeq + 1) return null;
                if (!string.Equals(candidate.PrevRecordHash, head.RecordHash, StringComparison.OrdinalIgnoreCase)) return null;
                if (candidate.EffectiveFromHeight <= head.EffectiveFromHeight) return null;
                if (!CasterMembershipStore.EffectiveHeightWithinReach(candidate.EffectiveFromHeight, head.EffectiveFromHeight, Globals.LastBlock?.Height ?? 0))
                    return null;
            }
            if (CasterMembershipStore.ComputeRecordHash(candidate) != candidate.RecordHash) return null;

            // Same set + stale-tip rule the append path enforces (signatures are checked at append).
            var tipAge = CasterMembershipStore.TipAgeSeconds();
            if (tipAge < CasterMembershipStore.BootstrapResetMinStallSeconds)
            {
                CasterLogUtility.Log($"MEMBERSHIP: REFUSED bootstrap-reset co-sign — our tip is {tipAge}s old, chain not stalled here. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                return null;
            }
            var expectedSeeds = SeedNodeService.GetBootstrapSeedPeers().Select(p => p.ValidatorAddress).Where(a => !string.IsNullOrEmpty(a)).ToHashSet(StringComparer.Ordinal);
            var candSet = (candidate.Casters ?? new List<CasterInfo>()).Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            if (expectedSeeds.Count == 0 || !expectedSeeds.SetEquals(candSet)) return null;

            var account = AccountData.GetLocalValidator();
            if (account?.GetPrivKey == null) return null;
            if (CasterMembershipStore.SigningRefusal(candidate.RecordSeq, candidate.RecordHash, CasterMembershipStore.ComputeCasterSetHash(candidate), candidate.EffectiveFromHeight, candidate.PrevRecordHash) is { } signingRefusal)
            {
                CasterLogUtility.Log($"MEMBERSHIP: refused bootstrap reset at seq {candidate.RecordSeq} — {signingRefusal}. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                return null;
            }
            var payload = CasterMembershipStore.CanonicalPayload(candidate);
            var sig = SignatureService.CreateSignature(payload, account.GetPrivKey, account.PublicKey);
            if (sig == "ERROR") return null;
            CasterLogUtility.Log($"MEMBERSHIP: co-signed BOOTSTRAP-RESET seq={candidate.RecordSeq} (tip {tipAge}s stale) for proposer {request.ProposerAddress}.", "MEMBERSHIP");
            return new RecordSignature { SignerAddress = Globals.ValidatorAddress, Signature = sig };
        }

        private static RecordSignature? HandleGenesisSignRequest(MembershipSignRequest request)
        {
            var candidate = request.Candidate!;

            if (CasterMembershipStore.GetCurrent() != null)
                return null; // an era already exists — never co-sign a second genesis
            if (!Globals.IsLocalBootstrapCaster || string.IsNullOrEmpty(Globals.ValidatorAddress))
                return null;
            if (BootstrapCoordinationService.State != BootstrapCoordinationService.BootstrapState.Agreed)
                return null;
            if (candidate.EffectiveFromHeight != BootstrapCoordinationService.AgreedHeight + CasterMembershipStore.GenesisBoundaryMargin)
                return null; // must match OUR agreement's boundary exactly

            // Structural checks: must be the deterministic genesis for this network + boundary.
            var expected = CasterMembershipStore.BuildGenesisRecord(candidate.EffectiveFromHeight);
            if (candidate.RecordHash != expected.RecordHash || CasterMembershipStore.ComputeRecordHash(candidate) != expected.RecordHash)
                return null;

            var account = AccountData.GetLocalValidator();
            if (account?.GetPrivKey == null)
                return null;

            if (CasterMembershipStore.SigningRefusal(0, candidate.RecordHash, candidate.RecordHash /* genesis identity stays the full hash */, candidate.EffectiveFromHeight) is { } signingRefusal)
            {
                CasterLogUtility.Log($"MEMBERSHIP: refused genesis at seq 0 — {signingRefusal}. Proposer={request.ProposerAddress}", "MEMBERSHIP");
                return null;
            }

            var payload = CasterMembershipStore.CanonicalPayload(candidate);
            var sig = SignatureService.CreateSignature(payload, account.GetPrivKey, account.PublicKey);
            if (sig == "ERROR") return null;

            CasterLogUtility.Log($"MEMBERSHIP: co-signed GENESIS (boundary {candidate.EffectiveFromHeight}) for proposer {request.ProposerAddress}.", "MEMBERSHIP");
            return new RecordSignature { SignerAddress = Globals.ValidatorAddress, Signature = sig };
        }

        /// <summary>
        /// Departure rotations need a proposer among the REMAINING casters (the departing node
        /// is shutting down). Deterministic: the lexicographically-lowest remaining address.
        /// </summary>
        public static bool IsSelfDepartureProposer(string departingAddress)
        {
            var head = CasterMembershipStore.GetCurrent();
            if (head == null || string.IsNullOrEmpty(Globals.ValidatorAddress)) return false;
            var remaining = head.Casters.Select(c => c.Address)
                .Where(a => a != departingAddress)
                .OrderBy(a => a, StringComparer.Ordinal)
                .ToList();
            return remaining.FirstOrDefault() == Globals.ValidatorAddress;
        }
    }
}
