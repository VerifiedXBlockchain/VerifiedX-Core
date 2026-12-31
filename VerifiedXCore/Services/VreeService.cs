using System.Collections.Concurrent;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>A caster's tip, sent to a validator every <see cref="VreeElection.ProbeSeconds"/>: header and certificate, never the body.</summary>
    public class VreeProbe
    {
        public long Height { get; set; }
        public string Hash { get; set; } = "";
        public string PrevHash { get; set; } = "";
        public string Validator { get; set; } = "";
        public int Version { get; set; }
        public ConsensusCertificate? Certificate { get; set; }
        public string Prober { get; set; } = "";
        /// <summary>The membership records the validator did not hold when it last answered.</summary>
        public List<CasterMembershipRecord> Records { get; set; } = new();
    }

    public class VreeProbeAnswer
    {
        public bool Ack { get; set; }
        public string Address { get; set; } = "";
        public string Signature { get; set; } = "";
        public long RecordSeq { get; set; } = -1;
        public string Reason { get; set; } = "";
    }

    public class VreeSignatureAnswer
    {
        public string SignerAddress { get; set; } = "";
        public string Signature { get; set; } = "";
        public string RecordHash { get; set; } = "";
        public string Refusal { get; set; } = "";
        /// <summary>The candidates this elector's own probe found down at the tip, signed or not, as a hint for the rung's collector (scheme 2).</summary>
        [JsonBound(ListSize.Validators)]
        public List<string> Down { get; set; } = new();
        /// <summary>For the rung's collector: a mark this elector made just now (<see cref="VreeService.NewMark"/>).</summary>
        public string? Mark { get; set; }
        /// <summary>For the rung's collector: whom this elector's own probe found down, signed.</summary>
        public VreeDownReport? Report { get; set; }
    }

    /// <summary>
    /// Whom one elector's own probe found down, signed by it for a rung's collector (<see cref="VreeService.ReportMessage"/>). The collector replaces the members that enough electors
    /// reported to ratify a rung, and shows the reports to the electors that found less.
    /// </summary>
    public class VreeDownReport
    {
        public string Elector { get; set; } = "";
        [JsonBound(ListSize.Validators)]
        public List<string> Down { get; set; } = new();
        public string Signature { get; set; } = "";
    }

    /// <summary>What a rung's collector sends an elector that did not find every replaced member down itself: the electors' reports, and the marks they name.</summary>
    public class VreeSignatureRequest
    {
        [JsonBound(ListSize.Validators)]
        public List<string> Replaced { get; set; } = new();
        public string Asked { get; set; } = "";
        [JsonBound(ListSize.Validators)]
        public List<string> Marks { get; set; } = new();
        [JsonBound(ListSize.Validators)]
        public List<VreeDownReport> Reports { get; set; } = new();
    }

    /// <summary>
    /// The validator-ratified emergency election: the network side of <see cref="VreeElection"/>. Each validator decides for
    /// itself whether to sign the rung its own chain gives (<see cref="AnswerSignature"/>); the first rung's members, and for a
    /// later one the one it names (VreeElection.CollectorOf), collect those signatures and announce the record. Each caster probes the validators with its certified tip and stands
    /// down when too few acknowledge it (<see cref="StandDownReason"/>). Nothing here decides who is elected or what a
    /// block means.
    /// </summary>
    public static class VreeService
    {
        private const int TickSeconds = 5;
        private const int HttpTimeoutSeconds = 4;
        /// <summary>A survey is refreshed this often while the election is open, and counts as fresh for twice as long.</summary>
        private const long SurveySeconds = 15;
        private const int MaxProbeRecords = 8;
        /// <summary>The most bytes of records a probe carries: with its certificate it stays under the 5 MB a validator's API reads.</summary>
        internal const int MaxProbeRecordBytes = 4 * 1024 * 1024;
        internal const int MaxProbeAttestations = 16;
        /// <summary>Claims of a block above or beside the tip that one survey checks.</summary>
        private const int MaxClaimsPerSurvey = 5;
        /// <summary>How many electors a signer asks for the record, besides the casters and seeds it knows.</summary>
        private const int RecordPullSample = 8;
        /// <summary>A probe's first answer is re-read for this long before the reach set is recomputed.</summary>
        private const long ReachSetCacheSeconds = 60;

        // ── Test seams ──────────────────────────────────────────────────────────────────────────

        /// <summary>This node's validator key. Test seam.</summary>
        internal static Func<(string Address, PrivateKey? Key, string PublicKey)> LocalKey = () =>
        {
            var account = AccountData.GetLocalValidator();
            return (account?.Address ?? "", account?.GetPrivKey, account?.PublicKey ?? "");
        };

        /// <summary>GET a path of the validator API at an address; null when it did not answer. Test seam.</summary>
        internal static Func<string, string, Task<string?>> HttpGet = async (ip, path) =>
        {
            if (!InputValidationHelper.IsPeerIPAddress(ip)) return null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(HttpTimeoutSeconds));
                if (path.StartsWith("GetBlock/", StringComparison.Ordinal))
                    return await NodeHttp.GetForShortReplyAsync($"http://{ip}:{Globals.ValAPIPort}/valapi/validator/{path}", cts.Token, maxBytes: NodeHttp.MaxBlockAnswerBytes);
                using var client = Globals.HttpClientFactory.CreateClient();
                var resp = await client.GetAsync($"http://{ip}:{Globals.ValAPIPort}/valapi/validator/{path}", cts.Token);
                return resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync() : null;
            }
            catch { return null; }
        };

        /// <summary>POST JSON to a path of the validator API at an address; null when it did not answer. Test seam.</summary>
        internal static Func<string, string, string, Task<string?>> HttpPost = async (ip, path, json) =>
        {
            if (!InputValidationHelper.IsPeerIPAddress(ip)) return null;
            try
            {
                using var client = Globals.HttpClientFactory.CreateClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(HttpTimeoutSeconds));
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                var resp = await client.PostAsync($"http://{ip}:{Globals.ValAPIPort}/valapi/validator/{path}", content, cts.Token);
                return resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync() : null;
            }
            catch { return null; }
        };

        internal static void ResetForTests()
        {
            _survey = null; _evidence = null; _lastSignedUnix = 0; _surveyRunning = 0;
            _collected.Clear(); _mySignatures.Clear();
            _acks.Clear(); _peerSeq.Clear(); _lastProbeUnix = 0; _firstProbeUnix = 0; _reachCount = 0; _probedCommittee = "";
            _reachCache = null; _verifiedTips.Clear(); _myAck = null; _lastPullForProbeUnix = 0;
            _reconciledRecord = "";
            _heldOff = null;
            _electorViews.Clear(); _marks.Clear(); _verifiedReports.Clear();
            ElectorTurns.ResetForTests();
        }

        internal static void NoteSurveyForTests(string tipHash, bool committeeUnreachable, HashSet<string>? down = null, HashSet<string>? neverBegan = null) =>
            _survey = new Survey(tipHash, TimeUtil.GetTime(), committeeUnreachable, down, null, neverBegan);
        internal static void ResetEvidenceForTests() => _evidence = null;
        internal static long LastSignedForTests => _lastSignedUnix;

        // ── The loop ────────────────────────────────────────────────────────────────────────────

        /// <summary>Runs beside the caster monitor on every validator. Its own loop: the monitor blocks on unreachable peers, which is when this matters.</summary>
        public static async Task RunAsync()
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(TickSeconds));
                try { await TickAsync(); }
                catch (Exception ex) { ErrorLogUtility.LogError($"VREE tick failed: {ex.Message}", "VreeService.RunAsync()"); }
            }
        }

        internal static async Task TickAsync()
        {
            if (string.IsNullOrEmpty(Globals.ValidatorAddress) || Globals.StopAllTimers || !Globals.IsChainSynced || Globals.IsResyncing)
                return;
            ReconcileWhenRotationTakesOver();
            await Task.WhenAll(ProbeIfDueAsync(), ElectionTickAsync());
        }

        private static string _reconciledRecord = "";

        /// <summary>A rotation's reconcile was put off while it was pending (CasterMembershipService); it takes over at the block before its effective height.</summary>
        internal static void ReconcileWhenRotationTakesOver()
        {
            var head = CasterMembershipStore.HeldElection();
            if (head == null || head.RecordHash == _reconciledRecord) return;
            if (head.ChangeType != VreeElection.ScheduledRotationChangeType) return;
            if (VreeElection.RotationPending(head, Globals.LastBlock?.Height ?? -1, CasterMembershipStore.GetBySeq)) return;
            _reconciledRecord = head.RecordHash;
            CasterMembershipService.ReconcileBlockCastersToRecord(head);
        }

        /// <summary>
        /// The election open at this node's tip, on the record an election made now extends (CasterMembershipStore.HeadToExtend):
        /// from the membership chain's start the chain's record, not a newer one this node holds that no block carries yet.
        /// </summary>
        internal static VreeElection.ElectionView? CurrentView() => ViewAfter(VreeElection.StallSeconds());

        private static VreeElection.ElectionView? ViewAfter(long stood)
        {
            var tip = Globals.LastBlock;
            return tip == null ? null : VreeElection.ViewAt(CasterMembershipStore.HeadToExtend(), tip.Height, tip.Hash, stood, CasterMembershipStore.BySeqToExtend(), VreeElection.TipTimestampAgeSeconds());
        }

        // ── Survey: rules 2, 3 and 8 ────────────────────────────────────────────────────────────

        /// <param name="Down">The election's candidates this probe found down at the tip (scheme 2: who a later rung may replace).</param>
        /// <param name="Tips">The tip each node that answered says it has, by address (<see cref="ElectorTurns"/>).</param>
        /// <param name="NeverBegan">Those of <paramref name="Down"/> that are down for having been elected and not begun, whatever they answer (VreeElection.NeverBegan).</param>
        private sealed record Survey(string TipHash, long At, bool CommitteeUnreachable, HashSet<string>? Down = null, Dictionary<string, (long Height, string Hash)>? Tips = null, HashSet<string>? NeverBegan = null);
        private static volatile Survey? _survey;
        private static int _surveyRunning;

        /// <summary>A block above or beside the tip, seen with a certificate that verifies. A bare claim from a peer never gets here.</summary>
        private sealed record Evidence(long Height, string Hash, long At, CasterMembershipRecord? By);
        private static volatile Evidence? _evidence;

        /// <summary>
        /// How long evidence lasts without being seen again. A live committee shows its tip every probe, and a peer that holds
        /// the block shows it every survey; a block seen once whose committee then died, and that nobody can serve, must not
        /// veto every election for good. If it does exist it loses to the ratified record in fork choice.
        /// </summary>
        private const long EvidenceSeconds = VreeElection.ElectSeconds;

        internal static bool HasEvidenceAgainst(long tipHeight, string? tipHash)
        {
            var e = _evidence;
            if (e == null || TimeUtil.GetTime() - e.At >= EvidenceSeconds) return false;
            if (TermEnd.IsReplaced(e.By)) return false; // the order came after the evidence
            return e.Height > tipHeight || (e.Height == tipHeight && !string.Equals(e.Hash, tipHash, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Keeps a certified block above or beside the tip as evidence against an election there. Not one of a committee whose term the
        /// electors ended (TermEnd): that it goes on is why there is an election, and it would stand in for the evidence of
        /// the block of the one elected.
        /// </summary>
        /// <param name="by">The record the committee that certified the block sits by.</param>
        internal static void NoteEvidence(long height, string hash, long? at = null, CasterMembershipRecord? by = null)
        {
            if (!TermEnd.IsReplaced(by)) _evidence = new Evidence(height, hash, at ?? TimeUtil.GetTime(), by);
        }

        /// <summary>A survey counts for its tip. A rotation is signed on a moving chain, where no survey outlives its tip: rule 3 does not apply there, and age alone is what matters.</summary>
        private static bool SurveyCounts(Survey? s, VreeElection.ElectionView view, long maxAge) =>
            s != null && (view.IsRotation || s.TipHash == view.TipHash) && TimeUtil.GetTime() - s.At < maxAge;

        /// <summary>The tips the nodes said they have in a fresh survey of this election; null without one.</summary>
        internal static IReadOnlyDictionary<string, (long Height, string Hash)>? SurveyedTips(VreeElection.ElectionView view) =>
            _survey is { Tips: { } tips } survey && survey.TipHash == view.TipHash && SurveyCounts(survey, view, 2 * SurveySeconds) ? tips : null;

        /// <summary>The tips the nodes said they have in the last survey, for whichever tip it was, when it is no older than <paramref name="maxAge"/> seconds.</summary>
        internal static IReadOnlyDictionary<string, (long Height, string Hash)>? LastTips(long maxAge) =>
            _survey is { Tips: { } tips } survey && TimeUtil.GetTime() - survey.At < maxAge ? tips : null;

        /// <summary>The candidates this node's own probe found down at its tip (<see cref="Survey"/>); null without a fresh one.</summary>
        internal static IReadOnlySet<string>? FoundDown() =>
            _survey is { Down: { } down } survey && survey.TipHash == Globals.LastBlock?.Hash && TimeUtil.GetTime() - survey.At < 2 * SurveySeconds ? down : null;

        private static void StartSurveyIfDue(VreeElection.ElectionView view)
        {
            if (SurveyCounts(_survey, view, SurveySeconds)) return;
            if (Interlocked.CompareExchange(ref _surveyRunning, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                try { await RunSurveyAsync(view); }
                catch (Exception ex) { ErrorLogUtility.LogError($"VREE survey failed: {ex.Message}", "VreeService.RunSurveyAsync()"); }
                finally { Interlocked.Exchange(ref _surveyRunning, 0); }
            });
        }

        /// <summary>Pulls the record so the signature is on the network's head (rule 8), then sweeps Health: who is casting at the tip (rule 3), and who claims a block we do not have (rule 2).</summary>
        internal static async Task RunSurveyAsync(VreeElection.ElectionView view)
        {
            var self = Globals.ValidatorAddress;
            var sample = view.Epoch.Ranked.Where(a => a != self).Take(RecordPullSample).Select(a => view.Epoch.Electors[a].IPAddress);
            var peers = ValidatorMembershipPull.PeerIps().Concat(sample).Where(ip => !string.IsNullOrEmpty(ip)).Select(ip => ip.Replace("::ffff:", "")).Distinct().ToList();
            if (peers.Count > 0)
            {
                try { await CasterDiscoveryService.FetchAndAdoptMembershipAsync(peers, reconcileWhenUnchanged: false); } catch { }
            }

            var committee = CasterMembershipStore.GetForHeight(view.TipHeight);
            var known = NetworkStallSurvey.AssembleKnownSet(committee);
            // Every candidate a rung open by now could seat is probed, so a later rung's replacements are this node's own findings.
            var candidates = Candidates(view);
            var probed = known.Select(k => k.Ip).ToHashSet(StringComparer.Ordinal);
            // And every elector, as each may be the next whose block the others take (ElectorTurns).
            known.AddRange(view.Epoch.Electors.Where(e => e.Key != self).Select(e => (Address: e.Key, Ip: ContactIp(e.Value) ?? ""))
                .Where(e => e.Ip.Length > 0 && probed.Add(e.Ip)).Select(e => new NetworkStallSurvey.Node { Ip = e.Ip, Address = e.Address }));
            known.AddRange(candidates.Where(c => c.Ip.Length > 0 && probed.Add(c.Ip)).Select(c => new NetworkStallSurvey.Node { Ip = c.Ip, Address = c.Address }));
            var replies = await NetworkStallSurvey.CollectAsync(known, HttpTimeoutSeconds);
            var unreachable = CommitteeUnreachableAt(committee, known, replies, view.TipHeight);
            await VerifyClaimsAsync(view, replies);
            // From the burn height a candidate slashed, exited or holding no bond as of the next block is passed over as one
            // found down: no record seats it.
            var down = VreeElection.DownAmong(candidates, replies, view.TipHeight);
            down.UnionWith(ValidatorBond.DepartedAmong(candidates.Select(c => c.Address), view.TipHeight + 1));
            var never = VreeElection.NeverBegan(CasterMembershipStore.HeldElection(), view, TimeUtil.GetTime());
            down.UnionWith(never);
            var passedOn = PassOnRatifiedAsync(view, self, replies);
            var tips = new Dictionary<string, (long Height, string Hash)>(StringComparer.Ordinal);
            foreach (var r in replies.Where(r => r.Height >= 0)) tips[r.Ip] = (r.Height, r.TipHash);
            _survey = new Survey(view.TipHash, TimeUtil.GetTime(), unreachable, down, tips, never);
            await passedOn;
        }

        /// <summary>
        /// Passes each ratified rung of this election on once, when this node first sees it: to its members, or to every elector when it seats
        /// this node. The one that collected it may tell whom it likes: a rung its own members never hear of begins nowhere, and one the electors
        /// do not know of is not found to have never begun. Not to a node that holds it by its own word in <paramref name="replies"/>: a thousand
        /// electors would send each member the same record.
        /// </summary>
        private static Task PassOnRatifiedAsync(VreeElection.ElectionView view, string? self, List<NetworkStallSurvey.Reply> replies) =>
            Task.WhenAll(VreeElection.TakeToPassOn(view.Epoch.EpochHash).Select(record => AnnounceAsync(record, view, everyone: record.Casters.Any(c => c.Address == self),
                replies.Where(r => string.Equals(r.ElectionHeld, record.RecordHash, StringComparison.OrdinalIgnoreCase)).Select(r => r.Ip).ToHashSet(StringComparer.Ordinal))));

        private static async Task AnnounceAsync(CasterMembershipRecord record, VreeElection.ElectionView view, bool everyone, IReadOnlySet<string>? holders = null)
        {
            var json = JsonConvert.SerializeObject(record);
            var targets = (everyone ? view.Epoch.Electors.Values.Select(ContactIp) : Enumerable.Empty<string?>())
                .Concat(record.Casters.Select(c => c.PeerIP))
                .Where(ip => !string.IsNullOrEmpty(ip)).Select(ip => ip!.Replace("::ffff:", ""))
                .Where(ip => ip != Globals.ReportedIP && holders?.Contains(ip) != true).Distinct().ToList();
            await Task.WhenAll(targets.Select(ip => HttpPost(ip, "AnnounceMembershipRecord", json)));
        }

        /// <summary>
        /// Rule 3 from one sweep at <paramref name="tipHeight"/>: no record, or fewer than the record's quorum of its members
        /// answering, casting and at the tip. A member slashed or exited as of the block after the tip (from
        /// Globals.SlashBurnHeight) has ended its role and counts as unreachable whatever it answers; the quorum stays the
        /// whole record's.
        /// </summary>
        internal static bool CommitteeUnreachableAt(CasterMembershipRecord? committee, IEnumerable<NetworkStallSurvey.Node> known, IEnumerable<NetworkStallSurvey.Reply> replies, long tipHeight) =>
            committee == null
            || VreeElection.CommitteeUnreachable(known, replies, tipHeight, ConsensusQuorum.Required(committee.Casters.Count),
                ValidatorBond.DepartedAmong(committee.Casters.Select(c => c.Address), tipHeight + 1));

        /// <summary>
        /// The candidates a rung open by now could seat: the first five of the ranking and five more for each rung up to one
        /// past the one the tip's age opens, with the IP each is probed at. Whether one sits in a rung of this election already
        /// in force: it must then be casting, which a rotation's member does not before the handover. This node is never a candidate to itself.
        /// </summary>
        private static List<(string Address, string Ip, bool Seated)> Candidates(VreeElection.ElectionView view)
        {
            var seated = VreeElection.RatifiedIn(view.Epoch.EpochHash) is { } held && held.EffectiveFromHeight == view.TipHeight + 1
                ? held.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
            var count = (int)Math.Min(view.Epoch.Ranked.Count, (long)VreeElection.RungSize * (Math.Max(view.TimestampRung, 0) + 2L));
            return view.Epoch.Ranked.Take(count).Where(a => a != Globals.ValidatorAddress)
                .Select(a => (a, RecoverySourcePolicy.Normalize(view.Epoch.Electors[a].IPAddress), seated.Contains(a))).ToList();
        }

        /// <summary>
        /// Rule 2: a peer's claim counts only if it serves the block with a certificate that verifies. A height claim costs
        /// nothing, so a bare one would be a free veto on every election. Electors' claims are read first, so a flood of
        /// claims from unbonded peers cannot crowd one out.
        /// </summary>
        internal static async Task VerifyClaimsAsync(VreeElection.ElectionView view, IEnumerable<NetworkStallSurvey.Reply> replies)
        {
            var electorIps = view.Epoch.Electors.Values.Select(v => (v.IPAddress ?? "").Replace("::ffff:", "")).ToHashSet(StringComparer.Ordinal);
            var claims = replies
                .Where(r => r.Height > view.TipHeight || (r.Height == view.TipHeight && !string.IsNullOrEmpty(r.TipHash) && !string.Equals(r.TipHash, view.TipHash, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(r => electorIps.Contains(r.Ip))
                .ThenBy(r => r.Height)
                .GroupBy(r => (r.Height, r.TipHash)).Select(g => g.First())
                .Take(MaxClaimsPerSurvey).ToList();
            foreach (var verified in await Task.WhenAll(claims.Select(ServedAndCertifiedAsync)))
            {
                if (verified != null)
                {
                    var by = VreeElection.CarriedCommittee(verified) != null ? verified.MembershipRecord : CasterMembershipStore.GetForHeight(verified.Height);
                    if (TermEnd.IsReplaced(by)) continue;
                    NoteEvidence(verified.Height, verified.Hash, by: by);
                    CasterLogUtility.Log($"VREE: verified a certified block at {verified.Height} ({verified.Hash[..Math.Min(16, verified.Hash.Length)]}); refusing to sign for the tip at {view.TipHeight}.", "VREE");
                    return;
                }
            }
        }

        private static async Task<Block?> ServedAndCertifiedAsync(NetworkStallSurvey.Reply claim)
        {
            try
            {
                var body = await HttpGet(claim.Ip, $"GetBlock/{claim.Height}");
                // Judged as text before any of it is built: no block holds more objects and lists than its text has room for.
                if (string.IsNullOrEmpty(body) || body == "0" || PeerReplyLimits.BlockTextRefusal(body) != null) return null;
                var block = JsonConvert.DeserializeObject<Block>(body);
                if (block == null || block.Height != claim.Height || block.GetBlockHash() != block.Hash) return null;
                return ConsensusCertificateVerifier.HasValidCertificate(block) ? block : null;
            }
            catch { return null; }
        }

        // ── Signing ─────────────────────────────────────────────────────────────────────────────

        private static long _lastSignedUnix;
        private static readonly ConcurrentDictionary<string, string> _mySignatures = new(StringComparer.Ordinal);

        internal static VreeElection.SignFacts FactsFor(VreeElection.ElectionView view, string self)
        {
            var now = TimeUtil.GetTime();
            // What the members of an election signed over it before their first block holds nobody up: a hold there put off who replaces them.
            var held = CasterMembershipStore.HeldElection();
            var head = VreeElection.ElectionNotStarted(held, view.TipHeight) ? held : CasterMembershipStore.GetCurrent();
            var survey = _survey;
            var fresh = SurveyCounts(survey, view, 2 * SurveySeconds);
            // The last five, each by its key: anyone may ask for this while an election is open, and a query by range reads every record there is.
            var recent = head == null ? new List<CasterMembershipRecord>()
                : Enumerable.Range(0, 5).Select(i => CasterMembershipStore.GetBySeq(head.RecordSeq - 4 + i)).Where(r => r != null).Select(r => r!).ToList();
            var ended = TermEnd.Standing() != null;
            return new VreeElection.SignFacts
            {
                IsElector = view.Epoch.Electors.ContainsKey(self),
                VerifiedEvidenceAgainstTip = HasEvidenceAgainst(view.TipHeight, view.TipHash),
                CommitteeUnreachable = fresh && survey!.CommitteeUnreachable,
                SurveyFresh = fresh,
                // Counted from the start of the stall: another block at the tip's height, made just now, begins no hold anew.
                HoldActive = !ended && VreeElection.HoldActive(recent, view.TipHeight, Math.Min(Globals.LastBlock?.Timestamp ?? 0, now - view.TipAgeSeconds), now, VreeElection.TimeAt) && HoldsMayGoOn(view),
                RatifiedHold = VreeElection.WithinRatifiedHold(held, view.Epoch.EpochHash, now),
                Down = fresh && survey!.Down != null ? survey.Down : new HashSet<string>(StringComparer.Ordinal),
                FinalityCensored = Finality.CommitteeCensorsVotes(view.TipHeight) != null,
                TermEnded = ended,
            };
        }

        /// <summary>
        /// How long maintenance holds kept this elector from signing in the term of the committee in office: at each tip, how long it had stood when a
        /// hold last did. Its own count, not that of the records: a hold no block carried is dropped after a while, and another can take
        /// its place at its sequence, so a committee that signs one with every block would have each count as its first.
        /// </summary>
        private sealed record HeldOff((long Seq, long From) Term, Dictionary<long, long> Stood);
        private static HeldOff? _heldOff;
        private static readonly object HeldOffSync = new();

        /// <summary>
        /// Whether a hold may keep this elector from signing at this tip: all of a term's together for no longer than one can last
        /// (<see cref="VreeElection.MaxHoldSeconds"/>). Time a hold was announced for and nobody would have signed in costs nothing. A committee without a
        /// term has no such limit: it would never have another hour.
        /// </summary>
        private static bool HoldsMayGoOn(VreeElection.ElectionView view)
        {
            if (VreeElection.TermOf(TermBegan(CasterMembershipStore.GetForHeight(view.TipHeight + 1)), _ => null) is not { } term) return true;
            lock (HeldOffSync)
            {
                if (_heldOff?.Term != (term.RecordSeq, term.EffectiveFromHeight)) _heldOff = new HeldOff((term.RecordSeq, term.EffectiveFromHeight), new Dictionary<long, long>());
                var stood = _heldOff.Stood;
                var counted = stood.GetValueOrDefault(view.TipHeight);
                var here = Math.Max(counted, view.TipAgeSeconds);
                if (stood.Values.Sum() - counted + here > VreeElection.MaxHoldSeconds) return false;
                if (here > 0) stood[view.TipHeight] = here;
                return true;
            }
        }

        /// <summary>What the collector of a later rung signs to ask for signatures on it: the record it proposes, which gives the election, the rung and the replaced members.</summary>
        internal static string AskMessage(long tipHeight, string recordHash) => $"VFX-VREE-ASK-V1|{(Globals.IsTestNet ? "testnet" : "mainnet")}|{tipHeight}|{recordHash}";

        /// <summary>This validator's signature on rung <paramref name="rung"/> of the election in view, passing over
        /// <paramref name="replaced"/> (scheme 2), or why not.</summary>
        /// <param name="asked">The rung's collector's signature on this request (<see cref="AskMessage"/>): a later rung is signed for nobody else (VreeElection.CollectorOf).</param>
        /// <param name="shown">The electors' reports of the replaced members, for one that did not find them all down itself (<see cref="IsReported"/>).</param>
        internal static VreeSignatureAnswer SignRung(VreeElection.ElectionView view, int rung, IReadOnlyList<string>? replaced = null, string? asked = null, VreeSignatureRequest? shown = null)
        {
            var (self, key, publicKey) = LocalKey();
            if (string.IsNullOrEmpty(self) || key == null)
                return new VreeSignatureAnswer { Refusal = "this node has no validator key" };

            var facts = FactsFor(view, self);
            var refusal = VreeElection.SignRefusal(view, rung, facts, replaced);
            // Reports are looked at last, as each costs a check, and only where they are all that is missing.
            if (refusal != null && shown?.Reports is { Count: > 0 } && VreeElection.SignRefusal(view, rung, facts, replaced, reported: true) == null && IsReported(view, rung, self, replaced!, asked, shown))
                refusal = null;
            if (refusal != null)
                return new VreeSignatureAnswer { SignerAddress = self, Refusal = refusal };

            var record = view.Build(rung, replaced);
            if (record.Casters.Count < CasterMembershipStore.MinCommitteeSize)
                return new VreeSignatureAnswer { SignerAddress = self, Refusal = "the rung has too few members" };
            // A rung no block can carry is not signed: it would hold this elector's one signature for the rung.
            if (CasterMembershipStore.SeatsDepartedRefusal(view.Prev, record, record.EffectiveFromHeight) is { } seatsSlashed)
                return new VreeSignatureAnswer { SignerAddress = self, Refusal = $"the rung {seatsSlashed}" };
            if (_mySignatures.TryGetValue($"{self}|{record.RecordHash}", out var known))
                return new VreeSignatureAnswer { SignerAddress = self, Signature = known, RecordHash = record.RecordHash };
            // Last, as it is the one check that costs something.
            if (view.CollectorOf(rung) is { } collector && !IsCollectors(view, rung, record.RecordHash, asked))
                return new VreeSignatureAnswer { SignerAddress = self, Refusal = $"rule 10: only {collector} collects rung {rung}, and it did not sign this request" };

            var signedBefore = rung > 0 || CasterMembershipStore.ElectionMarkFor(view.Epoch.EpochHash, rung, record.EffectiveFromHeight) != null;
            var firstSignableTip = view.IsRotation ? (view.OpensAt > 0 ? view.OpensAt : view.LapseHeight) : view.TipHeight;
            if (!CasterMembershipStore.TryMarkElectionSigned(view.Epoch.EpochHash, rung, record.RecordHash, view.TipHeight, record.EffectiveFromHeight, firstSignableTip))
                return new VreeSignatureAnswer
                {
                    SignerAddress = self,
                    Refusal = SigningRecord.ElectionRefusal(view.TipHeight, record.EffectiveFromHeight, firstSignableTip) is { } held
                        ? $"the signing record holds this node back: {held}"
                        : CasterMembershipStore.ElectionMarkFor(view.Epoch.EpochHash, rung, record.EffectiveFromHeight) is { } mark && !string.Equals(mark, record.RecordHash, StringComparison.OrdinalIgnoreCase)
                            ? "rule 7: another record was signed for this rung"
                            : "the signing record could not be written to disk",
                };
            var signature = SignatureService.CreateSignature(CasterMembershipStore.CanonicalPayload(record), key, publicKey);
            if (signature == "ERROR")
                return new VreeSignatureAnswer { SignerAddress = self, Refusal = "signing failed" };

            // Rung 0 of a rotation is signed on a moving chain: the outgoing committee is not the other side of anything, and it produces until the handover.
            if (!view.IsRotation || rung > 0) _lastSignedUnix = TimeUtil.GetTime();
            if (_mySignatures.Count > 64) _mySignatures.Clear();
            _mySignatures[$"{self}|{record.RecordHash}"] = signature;
            if (!signedBefore && !VreeElection.SawRecord(record)) VreeElection.NoteFirstRungSigned(record);
            CasterLogUtility.Log($"VREE: signed rung {rung} of the {view.Epoch.ChangeType} at tip {view.TipHeight} (record {record.RecordHash[..16]}).", "VREE");
            return new VreeSignatureAnswer { SignerAddress = self, Signature = signature, RecordHash = record.RecordHash };
        }

        /// <summary>Whether the one collector of this rung signed this request (<see cref="AskMessage"/>). No for rung 0, which has none.</summary>
        private static bool IsCollectors(VreeElection.ElectionView view, int rung, string of, string? asked) =>
            view.CollectorOf(rung) is { } collector && SignatureService.ClaimedSigner(asked) == collector && SignatureService.VerifySignature(collector, AskMessage(view.TipHeight, of), asked!);

        // ── Reports of who is down ──────────────────────────────────────────────────────────────
        //
        // An elector signs a rung by its own probe of the moment. Others' reports say as much only if they are of the same moment, and nothing in a report could show that: electors' clocks
        // differ, and a collector can keep a report for as long as it likes. So before each round the collector gets a mark from every elector, a random one, and has the reports name all the
        // marks, by their hash (RoundOf). An elector that finds its own mark among them, made less than a minute ago by its own clock, knows that every report is younger.

        /// <summary>How long an elector's mark holds: a round is four requests to each elector, of four seconds at most.</summary>
        internal const long MarkSeconds = VreeElection.RungSeconds;

        /// <summary>The last mark this node gave the collector of each rung, and when.</summary>
        private static readonly ConcurrentDictionary<string, (long At, string Mark)> _marks = new(StringComparer.Ordinal);
        /// <summary>The reports whose signature holds, by the hash of what was checked: a collector shows the same ones again.</summary>
        private static readonly ConcurrentDictionary<string, byte> _verifiedReports = new(StringComparer.Ordinal);

        private static string MarkKey(VreeElection.ElectionView view, int rung, string self) => $"{self}|{view.TipHash}|{view.Epoch.EpochHash}|{rung}";

        internal static string NewMark(VreeElection.ElectionView view, int rung, string self)
        {
            var now = TimeUtil.GetTime();
            foreach (var old in _marks.Where(m => now - m.Value.At > MarkSeconds)) _marks.TryRemove(old);
            var mark = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            _marks[MarkKey(view, rung, self)] = (now, mark);
            return mark;
        }

        /// <summary>What a rung's collector signs (<see cref="AskMessage"/>) to ask this elector for a mark or its report. It names the elector: nobody can pass the request on.</summary>
        internal static string ReportsFor(VreeElection.ElectionView view, int rung, string elector) => $"down|{ConsensusMessageFormatter.NormalizeHash(view.Epoch.EpochHash)}|{rung}|{elector}";

        /// <summary>A round of reports, by the marks the electors gave for it. Nobody could name it before the last of them was made.</summary>
        internal static string RoundOf(IEnumerable<string> marks) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(",", marks))));

        /// <summary>What an elector signs as its report: this election, the rung, the round (<see cref="RoundOf"/>), and whom its probe found down.</summary>
        internal static string ReportMessage(VreeElection.ElectionView view, int rung, string round, IEnumerable<string> down) =>
            $"VFX-VREE-DOWN-V1|{(Globals.IsTestNet ? "testnet" : "mainnet")}|{view.TipHeight}|{ConsensusMessageFormatter.NormalizeHash(view.Epoch.EpochHash)}|{rung}|{round}|{string.Join(",", down)}";

        /// <summary>The candidates that rung <paramref name="rung"/> can replace, in rank order: five sat in the first, and at most five more a rung in their places (VreeElection.ReplacedRefusal).</summary>
        private static IEnumerable<string> Replaceable(VreeElection.ElectionView view, int rung) =>
            view.Epoch.Ranked.Take((int)Math.Min(view.Epoch.Ranked.Count, VreeElection.RungSize * (rung + 1L)));

        private static VreeDownReport OwnReport(VreeElection.ElectionView view, int rung, IReadOnlySet<string> found, string round)
        {
            var (self, key, publicKey) = LocalKey();
            var down = Replaceable(view, rung).Where(found.Contains).ToList();
            return new VreeDownReport { Elector = self, Down = down, Signature = SignatureService.CreateSignature(ReportMessage(view, rung, round, down), key!, publicKey) };
        }

        /// <summary>
        /// Whether a report can count, its signature aside: from an elector whose signature counts, and of members the rung can replace only. The same for the collector and for those it
        /// shows the report, and no longer than it has to be.
        /// </summary>
        private static bool IsReport(VreeDownReport? report, IReadOnlySet<string> counted, IReadOnlySet<string> replaceable) =>
            report?.Down != null && report.Signature is { Length: > 0 and <= 256 } && counted.Contains(report.Elector ?? "")
            && report.Down.Count <= replaceable.Count && report.Down.All(a => a != null && replaceable.Contains(a));

        private static bool IsSigned(VreeElection.ElectionView view, int rung, string round, VreeDownReport report)
        {
            var message = ReportMessage(view, rung, round, report.Down);
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{report.Elector}|{report.Signature}|{message}")));
            if (_verifiedReports.ContainsKey(id)) return true;
            if (!SignatureService.VerifySignature(report.Elector, message, report.Signature)) return false;
            if (_verifiedReports.Count > 4_096) _verifiedReports.Clear();
            _verifiedReports.TryAdd(id, 1);
            return true;
        }

        /// <summary>
        /// Whether enough electors to ratify a rung reported just now that they found all of <paramref name="replaced"/> down, as the rung's collector shows this node. Not where the request is not
        /// the collector's, or the reports don't name a mark that this node made for it within <see cref="MarkSeconds"/>. Each elector counts once, and only with the whole list, as if it
        /// signed it: members that some found down and others that others did were perhaps never down together. A false signature ends it, as an honest collector shows none.
        /// </summary>
        private static bool IsReported(VreeElection.ElectionView view, int rung, string self, IReadOnlyList<string> replaced, string? asked, VreeSignatureRequest shown)
        {
            if (!_marks.TryGetValue(MarkKey(view, rung, self), out var mine) || TimeUtil.GetTime() - mine.At is < 0 or > MarkSeconds || shown.Marks?.Contains(mine.Mark) != true
                || !IsCollectors(view, rung, view.Build(rung, replaced).RecordHash, asked)) return false;
            var (counted, replaceable, round) = (VreeElection.SignersCounted(view.Epoch, view.EffectiveFor(rung)), Replaceable(view, rung).ToHashSet(StringComparer.Ordinal), RoundOf(shown.Marks));
            var reports = shown.Reports.Where(r => IsReport(r, counted, replaceable) && replaced.All(r.Down.Contains)).DistinctBy(r => r.Elector).Take(view.Epoch.RatifyNeeded).ToList();
            return reports.Count == view.Epoch.RatifyNeeded && reports.All(r => IsSigned(view, rung, round, r));
        }

        /// <summary>
        /// GetElectionSignature: a read like GetBlockHash. Rung 0 is one record, which anyone can compute, so giving its signature away costs nothing. A later one is
        /// signed for its collector only (<see cref="SignRung"/>); what this node found down it tells anyone.
        /// </summary>
        /// <param name="replaced">The members the collector's rung passes over (scheme 2), comma-separated; each is checked against this node's own probe, or the reports shown.
        /// None: the collector asks for a mark, or for this node's report.</param>
        /// <param name="asked">The collector's signature on this request (<see cref="AskMessage"/>).</param>
        /// <param name="round">For this node's report: the round it is for (<see cref="RoundOf"/>).</param>
        /// <param name="shown">The electors' reports, for a signature.</param>
        public static VreeSignatureAnswer AnswerSignature(long height, int rung, string? replaced = null, string? asked = null, string? round = null, VreeSignatureRequest? shown = null)
        {
            var none = new VreeSignatureAnswer { Refusal = $"no election is open at height {height} here (tip {Globals.LastBlock?.Height})" };
            var open = CurrentView();
            // A node that started again after the chain stopped knows of no election by its own clock, and signs none, for five minutes more. The rung's collector goes by the reports of all
            // that will sign, so it is given this node's by how long the tip has stood.
            var view = open ?? (string.IsNullOrEmpty(replaced) && shown == null ? ViewAfter(VreeElection.TipTimestampAgeSeconds()) : null);
            if (view == null || view.TipHeight != height) return none;
            if (open == null)
            {
                none.SignerAddress = LocalKey().Address;
                if (!IsCollectors(view, rung, ReportsFor(view, rung, none.SignerAddress), asked)) return none;
            }
            StartSurveyIfDue(view);
            var list = string.IsNullOrEmpty(replaced) ? new List<string>() : replaced.Split(',').Take(view.Epoch.Ranked.Count + 1).ToList();
            var answer = open == null ? none : SignRung(view, rung, list, asked, shown);
            if (!view.ReplacesUnreachable(rung) || LocalKey().Address is not { Length: > 0 } self) return answer;
            var facts = FactsFor(view, self);
            answer.Down = facts.Down.OrderBy(a => a, StringComparer.Ordinal).ToList();
            if (list.Count == 0 && VreeElection.MayReport(view, rung, facts) && IsCollectors(view, rung, ReportsFor(view, rung, self), asked))
            {
                // While it waits for a ratified five to begin it gives its report, but no mark: with one made in there, what happened in there would count for this node right after it.
                if (string.IsNullOrEmpty(round)) answer.Mark = facts.RatifiedHold ? null : NewMark(view, rung, self);
                else if (round.Length == 64 && round.All(Uri.IsHexDigit)) answer.Report = OwnReport(view, rung, facts.Down, round);
            }
            return answer;
        }

        // ── Collecting and installing ───────────────────────────────────────────────────────────

        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _collected = new(StringComparer.Ordinal);

        private static async Task ElectionTickAsync()
        {
            var view = CurrentView();
            if (view == null || view.Epoch.Dark || !VreeElection.Active(view.EffectiveFor(view.ClockRung)))
                return;
            var self = Globals.ValidatorAddress;
            if (string.IsNullOrEmpty(self) || !view.Epoch.Electors.ContainsKey(self))
                return;
            StartSurveyIfDue(view);
            // Nobody signs another rung during the hold, and what was collected before it does not ratify one either.
            if (VreeElection.WithinRatifiedHold(CasterMembershipStore.HeldElection(), view.Epoch.EpochHash, TimeUtil.GetTime()))
                return;
            // The tip may be another now, and so the election: by the turn, or because the chain went on meanwhile.
            if (await ElectorTurns.TakeTurnAsync(view, self) || Globals.LastBlock.Hash != view.TipHash) return;

            // Rung r starts when r opens by this member's own clock, and r-1 stays open behind it. The signer's tolerance
            // is the signer's: a collector working ahead of the clock would ratify two rungs every time. Rung 0 stays open
            // while its members answer (RungsToCollect).
            foreach (var rung in RungsToCollect(view, FactsFor(view, self)))
            {
                if (rung < 0 || view.RungClosed(rung) != null) continue;
                // Scheme 2: a later rung passes over members found down, agreed on before anyone signs (CollectLaterRungAsync).
                if (view.CollectorOf(rung) is { } collector)
                {
                    if (collector == self) await CollectLaterRungAsync(view, rung, self);
                    continue;
                }
                var members = view.ReplacesUnreachable(rung) ? VreeElection.Composition(view.Epoch.Ranked, null) : VreeElection.RungMembers(view.Epoch.Ranked, rung);
                if (!members.Contains(self)) continue;
                await CollectRungAsync(view, rung, self, view.ReplacesUnreachable(rung) ? new List<string>() : null);
            }
        }

        /// <summary>
        /// The rungs this node collects now: the one open by its own clock and the one before. Under scheme 2 also rung 0 once
        /// the clock has passed it, while this node's fresh survey finds none of its members down: a later rung only replaces
        /// members found down, so with all of rung 0's answering no later rung exists, and every elector still signs rung 0.
        /// Collected only in the two minutes after it opened, rung 0 was never collected again after a stall that outlasted
        /// them (a maintenance hold of more than about seven minutes), and the chain stayed halted.
        /// It is also collected late in each later rung while its turn is still to come (<see cref="VreeElection.FirstRungIsDue"/>): a member of rung 0 that answers
        /// some electors and not others, or the lack of a candidate to take its place, would otherwise keep every rung from being collected.
        /// </summary>
        internal static List<int> RungsToCollect(VreeElection.ElectionView view, VreeElection.SignFacts facts)
        {
            var rungs = new List<int> { view.ClockRung, view.ClockRung - 1 };
            if (!rungs.Contains(0) && !view.IsRotation && view.ReplacesUnreachable(0) && facts.SurveyFresh
                && (!VreeElection.Composition(view.Epoch.Ranked, null).Any(facts.Down.Contains)
                    || (view.SecondsOpen(view.ClockRung) >= FirstRungWaitsSeconds && VreeElection.FirstRungIsDue(view.Epoch.EpochHash, view.TipHeight + 1))))
                rungs.Add(0);
            return rungs.Where(r => r >= 0).Distinct().ToList();
        }

        /// <summary>How long a later rung has been open before rung 0 is collected late beside it: its collector goes first.</summary>
        internal const long FirstRungWaitsSeconds = 40;

        /// <summary>How many turns of the loop in a row a collector asks for the reports of a round.</summary>
        private const int AskedAtOnce = 3;

        /// <summary>How long a round of reports lasts. The electors' marks of it hold twice as long (<see cref="MarkSeconds"/>).</summary>
        private const long RoundSeconds = 2 * SurveySeconds;

        /// <summary>How many electors a collector shows the reports at a time.</summary>
        private const int ShownAtOnce = 16;

        /// <summary>What the electors told this node for a rung it collects, in the round it is in: their marks, whom each says it found down, and their signed reports. And the list it asked them to sign.</summary>
        private sealed class ElectorViews
        {
            public long At;
            public int Asked, Turns;
            public List<string> Marks = new();
            public readonly ConcurrentDictionary<string, HashSet<string>> Found = new(StringComparer.Ordinal);
            public readonly ConcurrentDictionary<string, VreeDownReport> Reports = new(StringComparer.Ordinal);
            public IReadOnlyList<string>? Proposed;
        }
        private static readonly ConcurrentDictionary<string, ElectorViews> _electorViews = new(StringComparer.Ordinal);

        /// <summary>
        /// Whom each elector found down, this node's own included. A round begins with a mark of every elector (<see cref="NewMark"/>), and goes on with their reports, which name the round these
        /// marks make. Those that gave none are asked again at the next two turns of the loop, as one may only be slow. Then a new round, all anew: an elector takes no report that is older than
        /// its own mark. A list proposed stays, but not once those elected before had their time and did not begin.
        /// </summary>
        private static async Task<ElectorViews> ElectorViewsAsync(VreeElection.ElectionView view, int rung, string self)
        {
            var now = TimeUtil.GetTime();
            foreach (var old in _electorViews.Where(v => now - v.Value.At > 5 * VreeElection.RungSeconds)) _electorViews.TryRemove(old);
            var views = _electorViews.GetOrAdd($"{self}|{view.TipHash}|{view.Epoch.EpochHash}|{rung}|{string.Join(",", view.Epoch.Ranked.Where(a => _survey?.NeverBegan?.Contains(a) == true))}", _ => new ElectorViews());
            var (_, key, publicKey) = LocalKey();
            var begins = now - views.At >= RoundSeconds;
            if (key == null || (!begins && views.Asked >= AskedAtOnce)) return views;

            var ranked = view.Epoch.Ranked.ToHashSet(StringComparer.Ordinal);
            HashSet<string> Of(IEnumerable<string>? down) =>
                (down ?? Enumerable.Empty<string>()).Where(ranked.Contains).Take(ranked.Count).ToHashSet(StringComparer.Ordinal);
            string Asks(string elector) => SignatureService.CreateSignature(AskMessage(view.TipHeight, ReportsFor(view, rung, elector)), key, publicKey);
            var (counted, replaceable) = (VreeElection.SignersCounted(view.Epoch, view.EffectiveFor(rung)), Replaceable(view, rung).ToHashSet(StringComparer.Ordinal));
            var others = view.Epoch.Electors.Where(e => e.Key != self && counted.Contains(e.Key) && ContactIp(e.Value) != null).ToDictionary(e => e.Key, e => ContactIp(e.Value)!);
            async Task<VreeSignatureAnswer?> Ask(string elector, string ip, string round = "")
            {
                var body = await HttpGet(ip, $"GetElectionSignature/{view.TipHeight}/{rung}?asked={Uri.EscapeDataString(Asks(elector))}{round}");
                if (string.IsNullOrEmpty(body)) return null;
                try { return BoundedJson.Parse(body, BoundedJson.ValidatorApi, typeof(VreeSignatureAnswer)).ToObject<VreeSignatureAnswer>() is { } answer && answer.SignerAddress == elector ? answer : null; }
                catch { return null; }
            }

            var facts = FactsFor(view, self);
            var able = counted.Contains(self) && VreeElection.MayReport(view, rung, facts);
            var marks = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            if (begins)
            {
                (views.At, views.Asked) = (now, 0);
                views.Found.Clear();
                views.Reports.Clear();
                if (able) marks[self] = NewMark(view, rung, self);
                await Task.WhenAll(others.Select(async elector =>
                {
                    if (await Ask(elector.Key, elector.Value) is not { } answer) return;
                    views.Found[elector.Key] = Of(answer.Down);
                    if (answer.Mark is { Length: 32 } mark) marks[elector.Key] = mark;
                }));
                views.Marks = marks.Values.OrderBy(m => m, StringComparer.Ordinal).ToList();
            }
            var round = RoundOf(views.Marks);
            if (facts.SurveyFresh) views.Found[self] = Of(facts.Down);
            if (able && !views.Reports.ContainsKey(self)) views.Reports[self] = OwnReport(view, rung, facts.Down, round);
            await Task.WhenAll(others.Where(e => !views.Reports.ContainsKey(e.Key) && (!begins || marks.ContainsKey(e.Key))).Select(async elector =>
            {
                if ((await Ask(elector.Key, elector.Value, $"&round={round}"))?.Report is { } report && report.Elector == elector.Key
                    && IsReport(report, counted, replaceable) && IsSigned(view, rung, round, report)) views.Reports[elector.Key] = report;
            }));
            (views.Asked, views.Turns) = (views.Asked + 1, views.Turns + 1);
            return views;
        }

        /// <summary>
        /// A later rung of scheme 2, by its one collector (<see cref="VreeElection.CollectorOf"/>), whether it seats that one or not. An elector signs one record a
        /// rung, so before anyone is asked to commit, the electors are asked what they found down
        /// (<see cref="ElectorViewsAsync"/>), and the replacements proposed are a list enough of the same electors reported down
        /// whole to ratify it (<see cref="VreeElection.AgreedReplacements"/>). Each elector signs what its own probe found down, and one that found less is shown the reports.
        /// The list stays the same once it was proposed, as those that signed it sign no other for this rung. While it still seats one that this node found down itself, or this node has no
        /// survey to tell, the electors whose report is missing are asked twice more first: with one of them slow, a dishonest one could have a member that is down left in by not reporting it.
        /// Where the reports agree on nobody, as with electors of an earlier version, which make none, the list goes by what the electors say without them.
        /// </summary>
        internal static async Task CollectLaterRungAsync(VreeElection.ElectionView view, int rung, string self)
        {
            var views = await ElectorViewsAsync(view, rung, self);
            var (ranked, need, reports) = (view.Epoch.Ranked, view.Epoch.RatifyNeeded, views.Reports.Values.ToList());
            var own = views.Found.GetValueOrDefault(self);
            var reported = VreeElection.BestReplacements(ranked, rung, reports.Select(r => r.Down.ToHashSet(StringComparer.Ordinal)).ToList(), need, own);
            var replaced = views.Proposed ?? (reported.Count > 0 ? reported : VreeElection.AgreedReplacements(ranked, rung, views.Found.Values.ToList(), need));
            if (replaced.Count == 0) return;
            if (views.Proposed == null && views.Turns < AskedAtOnce && (reported.Count == 0 || own == null || VreeElection.Composition(ranked, replaced).Any(own.Contains))
                && view.Epoch.Electors.Keys.Any(a => !views.Reports.ContainsKey(a) && own?.Contains(a) != true)) return;
            var backing = reports.Where(r => replaced.All(r.Down.Contains)).ToList();
            var shown = backing.Count >= need ? new VreeSignatureRequest { Replaced = replaced.ToList(), Marks = views.Marks, Reports = backing } : null;
            await CollectRungAsync(view, rung, self, replaced, shown, () => views.Proposed = replaced);
        }

        /// <param name="shown">The reports of the members a later rung replaces, for the electors that refuse it without them, a few at a time: they are some hundred bytes an elector, and each has seconds to take them.</param>
        /// <param name="proposed">Called when this node is about to ask the others.</param>
        internal static async Task CollectRungAsync(VreeElection.ElectionView view, int rung, string self, IReadOnlyList<string>? replaced = null, VreeSignatureRequest? shown = null, Action? proposed = null)
        {
            var record = view.Build(rung, replaced);
            if (string.IsNullOrEmpty(record.RecordHash) || record.Casters.Count < CasterMembershipStore.MinCommitteeSize) return;   // a rung this epoch cannot fill
            if (CasterMembershipStore.SeatsDepartedRefusal(view.Prev, record, record.EffectiveFromHeight) != null) return;           // nor one that seats a departed address
            var counted = VreeElection.SignersCounted(view.Epoch, record.EffectiveFromHeight);
            var head = CasterMembershipStore.GetCurrent();
            if (head != null && string.Equals(head.RecordHash, record.RecordHash, StringComparison.OrdinalIgnoreCase))
                return; // installed
            if (VreeElection.HoldsSameMembers(record)) return;                                                                      // they have a rung to begin under
            if (VreeElection.SameMembersHaveTheirTime(record, record.Casters.Any(c => c.Address == self))) return;                   // and so have these

            if (_collected.Count > 16) _collected.Clear();
            var signatures = _collected.GetOrAdd(record.RecordHash, _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
            var (_, key, publicKey) = LocalKey();
            var asked = view.CollectorOf(rung) == self && key != null ? SignatureService.CreateSignature(AskMessage(view.TipHeight, record.RecordHash), key, publicKey) : null;
            if (shown != null) shown.Asked = asked ?? "";
            var mine = SignRung(view, rung, replaced, asked, shown);
            if (!string.IsNullOrEmpty(mine.Signature) && !string.IsNullOrEmpty(mine.SignerAddress))
                signatures[mine.SignerAddress] = mine.Signature;
            proposed?.Invoke();

            var payload = CasterMembershipStore.CanonicalPayload(record);
            var missing = view.Epoch.Electors.Where(e => e.Key != self && counted.Contains(e.Key) && !signatures.ContainsKey(e.Key) && ContactIp(e.Value) != null).ToList();
            var query = new List<string>();
            if (record.Replaced.Count > 0) query.Add($"replaced={Uri.EscapeDataString(string.Join(",", record.Replaced))}");
            if (asked != null) query.Add($"asked={Uri.EscapeDataString(asked)}");
            var path = $"GetElectionSignature/{view.TipHeight}/{rung}";
            var reports = shown == null ? null : JsonConvert.SerializeObject(shown);
            bool Signed(string elector, string? body)
            {
                if (string.IsNullOrEmpty(body)) return false;
                VreeSignatureAnswer? answer;
                try { answer = JsonConvert.DeserializeObject<VreeSignatureAnswer>(body); } catch { return false; }
                if (answer == null || string.IsNullOrEmpty(answer.Signature) || answer.SignerAddress != elector) return false;
                if (!string.Equals(answer.RecordHash, record.RecordHash, StringComparison.OrdinalIgnoreCase)) return false;
                if (!SignatureService.VerifySignature(elector, payload, answer.Signature)) return false;
                signatures[elector] = answer.Signature;
                return true;
            }
            using var showing = new SemaphoreSlim(ShownAtOnce);
            await Task.WhenAll(missing.Select(async elector =>
            {
                var ip = ContactIp(elector.Value)!;
                var body = await HttpGet(ip, path + (query.Count > 0 ? "?" + string.Join("&", query) : ""));
                if (Signed(elector.Key, body) || string.IsNullOrEmpty(body) || reports == null) return;
                await showing.WaitAsync();
                try { Signed(elector.Key, await HttpPost(ip, path, reports)); }
                finally { showing.Release(); }
            }));

            var need = view.Epoch.RatifyNeeded;
            var countable = signatures.Where(s => counted.Contains(s.Key)).ToList();
            if (countable.Count < need)
                return;
            record.Signatures = countable.OrderBy(s => s.Key, StringComparer.Ordinal).Take(need)
                .Select(s => new RecordSignature { SignerAddress = s.Key, Signature = s.Value }).ToList();
            await InstallAsync(record, view);
        }

        private static async Task InstallAsync(CasterMembershipRecord record, VreeElection.ElectionView view)
        {
            var head = CasterMembershipStore.GetCurrent();
            string reason;
            // One that collected a rung without a place in it takes it as any other elector would, and tells everyone all the same.
            var installed = head != null && record.RecordSeq == head.RecordSeq && record.Casters.Any(c => c.Address == Globals.ValidatorAddress)
                ? CasterMembershipStore.ReplaceHeadWithOwnRung(record, out reason)
                : CasterMembershipStore.TryAppend(record, out reason);
            if (!installed && !VreeElection.SawRecord(record))
            {
                CasterLogUtility.Log($"VREE: rung {record.Rung} ratified but not installed — {reason}.", "VREE");
                return;
            }
            var line = $"VREE: rung {record.Rung} RATIFIED by {record.Signatures.Count} of {view.Epoch.Electors.Count} electors ({record.ChangeType} seq {record.RecordSeq}, effective {record.EffectiveFromHeight}): casters [{string.Join(",", record.Casters.Select(c => c.Address))}].";
            CasterLogUtility.Log(line, "VREE");
            ConsoleWriterService.OutputValCaster($"[VREE] {line}");
            if (installed) CasterMembershipService.ReconcileBlockCastersToRecord(record);

            // The old committee is what the validators pull records from, and it is dead: this goes to all of them.
            await AnnounceAsync(record, view, everyone: true);
        }

        /// <summary>The record a block carries goes into the store once the block's certificate verifies under it. False: the block must wait.</summary>
        public static bool AdoptFromBlock(Block block, out string refusal) => AdoptFromBlock(block, out refusal, out _);

        /// <summary>
        /// As above. <paramref name="undo"/> is set when the record replaced siblings here: it puts the stored records back and
        /// reconciles the caster set to them, for a block that is refused after its record went in (the store is outside the
        /// block's rollback).
        /// A record that only extends the head stays, as it would from gossip: it is ratified whatever its block turns out to be.
        /// </summary>
        public static bool AdoptFromBlock(Block block, out string refusal, out Action? undo)
        {
            refusal = "";
            undo = null;
            var record = block.MembershipRecord;
            if (record == null) return true;
            var head = CasterMembershipStore.GetCurrent();
            if (head == null && string.IsNullOrEmpty(Globals.ValidatorAddress)) return true; // a wallet or explorer node holds no records
            if (head != null && head.RecordSeq == record.RecordSeq && string.Equals(head.RecordHash, record.RecordHash, StringComparison.OrdinalIgnoreCase))
                return true;
            if (VreeElection.JudgeCarried(block) != VreeElection.CarriedVerdict.Valid)
            {
                refusal = "the record it carries is not valid here";
                return false;
            }
            if (!ConsensusCertificateVerifier.VerifyOrNotRequired(block))
            {
                refusal = "its certificate is not that of the record it carries";
                return false;
            }
            var storedBefore = CasterMembershipStore.RecordsFrom(record.RecordSeq);
            var wasCaster = Globals.IsBlockCaster;
            if (!CasterMembershipStore.AdoptCarried(record, out refusal))
                return false;
            CasterMembershipService.ReconcileBlockCastersToRecord(record);
            if (storedBefore.Count == 0) return true;
            undo = () =>
            {
                if (!CasterMembershipStore.RestoreRecordsFrom(record, storedBefore))
                {
                    CasterLogUtility.Log($"MEMBERSHIP: block {block.Height} was refused, but the records from seq {record.RecordSeq} changed since its record went in; they are left as they are.", "MEMBERSHIP");
                    return;
                }
                // The caster set follows the restored record that holds the seats now (below a rotation not in force yet), the
                // way every membership writer sets it, rather than an old copy put back over what discovery has done since.
                var seats = CasterMembershipStore.GetSeatRecord();
                if (seats == null) return;
                CasterMembershipService.ReconcileBlockCastersToRecord(seats);
                if (wasCaster && seats.Casters.Any(c => c.Address == Globals.ValidatorAddress))
                    Globals.IsBlockCaster = true;
                CasterLogUtility.Log($"MEMBERSHIP: block {block.Height} was refused after its record seq {record.RecordSeq} replaced siblings; they are put back.", "MEMBERSHIP");
            };
            return true;
        }

        // ── Layer 2: the validator's side ───────────────────────────────────────────────────────

        private sealed record MyAck(long Height, string Hash, string Address, string Signature);
        private static volatile MyAck? _myAck;
        private static readonly ConcurrentDictionary<string, byte> _verifiedTips = new(StringComparer.Ordinal);
        private static long _lastPullForProbeUnix;

        public static string AckMessage(long height, string hash) => $"VFX-VREE-ACK-V1|{(Globals.IsTestNet ? "testnet" : "mainnet")}|{height}|{hash}";

        private static bool ProbeVerifies(VreeProbe probe)
        {
            // All of what the certificate signs: a hash alone let a probe with a verified hash claim any height, a free veto of every election.
            var key = $"{probe.Height}|{probe.Hash}|{probe.PrevHash}|{probe.Validator}|{probe.Version}";
            if (_verifiedTips.ContainsKey(key)) return true;
            var header = new Block { Height = probe.Height, Hash = probe.Hash, PrevHash = probe.PrevHash, Validator = probe.Validator, Version = probe.Version, ConsensusCertificate = probe.Certificate };
            if (!ConsensusCertificateVerifier.HasValidProbeCertificate(header)) return false;
            if (_verifiedTips.Count > 32) _verifiedTips.Clear();
            _verifiedTips[key] = 1;
            return true;
        }

        /// <summary>
        /// ProbeTip. An acknowledgement means "I verified this tip, and I will not sign an election against it": a validator
        /// holding the tip's block is at it, and one behind has a verified block above its tip, which refuses every election
        /// for that tip (rule 2) for longer than its acknowledgement counts: one that did not get that block for
        /// <see cref="VreeElection.ElectSeconds"/> acknowledges it no more, and signs at <see cref="VreeElection.CommitteeWordSeconds"/>.
        /// So the validators a caster counts are ones that do not sign, even when they can hear the caster and not reach it. A
        /// probe of the tip a validator already holds is no such evidence, since anyone can replay one: it is acknowledged, and
        /// refuses nothing.
        /// </summary>
        public static async Task<VreeProbeAnswer> AnswerProbeAsync(VreeProbe? probe, string? senderIp)
        {
            var answer = new VreeProbeAnswer { RecordSeq = CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1 };
            VreeProbeAnswer No(string why) { answer.Reason = why; answer.RecordSeq = CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1; return answer; }

            var (self, key, publicKey) = LocalKey();
            var tip = Globals.LastBlock;
            if (string.IsNullOrEmpty(self) || key == null) return No("no validator key");
            if (!Globals.IsChainSynced || tip == null || tip.Height < 0) return No("not synced");
            if (probe == null || string.IsNullOrEmpty(probe.Hash) || probe.Height <= 0) return No("no tip");
            if ((probe.Certificate?.Attestations?.Count ?? 0) > MaxProbeAttestations) return No("oversized certificate");

            // Records first: a validator behind on them cannot verify a new committee's tip (the ordinary promotion's window).
            // Nobody has verified the probe, so its records are not taken on the prober's word: the ones that are signed as a
            // chain from this node's head go into one membership pull with the answers of the peers this node asks, and nothing
            // is adopted at a seq the responders disagree on (CasterDiscoveryService.AdoptResponses). An unsigned record is no
            // response at all, so a made-up one cannot hold up a record the peers hold. A probe within the pull's spacing waits
            // for the next one.
            var verified = ProbeVerifies(probe);
            var headSeq = CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1;
            var carriesNew = probe.Records?.Any(r => r != null && r.RecordSeq > headSeq) == true;
            if ((!verified || carriesNew) && TimeUtil.GetTime() - _lastPullForProbeUnix >= ValidatorMembershipPull.RetrySeconds)
            {
                _lastPullForProbeUnix = TimeUtil.GetTime();
                ValidatorMembershipPull.RequestSoon();
                var sender = string.IsNullOrEmpty(senderIp) ? null : senderIp!.Replace("::ffff:", "");
                var carried = carriesNew ? ProbeRecords(probe, sender) : null;
                var peers = ValidatorMembershipPull.PeerIps();
                // The answer must reach the prober within its timeout (HttpTimeoutSeconds) whatever a slow peer does: the pull goes
                // on without the answer past half of it, and what it adopts counts for the next probe.
                var pull = Task.Run(async () => { try { await CasterDiscoveryService.FetchAndAdoptMembershipAsync(peers, reconcileWhenUnchanged: false, carried: carried); } catch { } });
                await Task.WhenAny(pull, Task.Delay(TimeSpan.FromSeconds(HttpTimeoutSeconds / 2.0)));
                verified = ProbeVerifies(probe);
            }
            if (!verified) return No("the tip's certificate does not verify here");

            if (probe.Height > tip.Height)
                NoteEvidence(probe.Height, probe.Hash, by: CasterMembershipStore.GetForHeight(probe.Height));
            else
            {
                var ours = probe.Height == tip.Height ? tip.Hash : BlockchainData.GetBlockHashByHeight(probe.Height);
                if (!string.Equals(ours, probe.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    if (probe.Height == tip.Height) NoteEvidence(probe.Height, probe.Hash, by: CasterMembershipStore.GetForHeight(probe.Height));
                    return No("this chain holds another block at that height");
                }
            }

            var next = Math.Max(probe.Height, tip.Height) + 1;
            var committee = CasterMembershipStore.GetCommitteeForHeight(next);
            if (committee == null || !committee.Contains(probe.Prober)) return No("the prober is not on the committee here");
            if (TermEnd.Ended(next, CasterMembershipStore.GetForHeight(next))) return No("the electors ended this committee's term");
            // Having signed for this stall, this validator is not to be counted on the other side of it for the hold. The
            // committee it elected is not the other side: two thirds of the electorate signed, and it needs a third of them.
            var elected = CasterMembershipStore.HeldElection() is { } current && VreeElection.IsElectionRecord(current) && current.Casters.Any(c => c.Address == probe.Prober);
            if (!elected && TimeUtil.GetTime() - _lastSignedUnix < VreeElection.RatifiedHoldSeconds) return No("signed an election within the hold");

            // A tip above this node's whose block it did not get for as long as it takes to elect: this validator may soon sign against it.
            // Not the committee it elected, whose first block is on its way.
            if (!elected && probe.Height > tip.Height && VreeElection.StallSeconds() >= VreeElection.ElectSeconds) return No("no block came here for too long");

            // A committee that keeps finality votes out of its blocks loses this validator: with two thirds holding the proof
            // it stands down, the chain stalls, and the electors replace it (rule 3).
            if (Finality.CommitteeCensorsVotes(tip.Height) is { } censoring) return No($"finality: {censoring}");

            var mine = _myAck;
            if (mine == null || mine.Height != probe.Height || mine.Hash != probe.Hash || mine.Address != self)
            {
                var signature = SignatureService.CreateSignature(AckMessage(probe.Height, probe.Hash), key, publicKey);
                if (signature == "ERROR") return No("signing failed");
                mine = new MyAck(probe.Height, probe.Hash, self, signature);
                _myAck = mine;
            }
            answer.Ack = true;
            answer.Address = self;
            answer.Signature = mine.Signature;
            answer.RecordSeq = CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1;
            return answer;
        }

        /// <summary>
        /// The records a probe carries above this node's head that are signed as a chain from it, as the prober's response to
        /// a membership pull; null when there are none. Judged once per pull spacing, never per probe.
        /// </summary>
        private static (string Ip, long HeadSeq, List<CasterMembershipRecord> Records)? ProbeRecords(VreeProbe probe, string? senderIp)
        {
            // A lone election text for a rung that never opened here is left out before any of its signatures is verified: the run
            // ends at its seq.
            var records = CasterMembershipStore.ValidRunFromHead((probe.Records ?? new List<CasterMembershipRecord>()).Where(r => r != null).Take(MaxProbeRecords)
                .Where(r => VreeElection.IncomingRefusal(r) == null));
            if (records.Count == 0) return null;
            return (senderIp ?? $"the prober {probe.Prober}", records.Max(r => r.RecordSeq), records);
        }

        // ── Layer 2: the caster's side ──────────────────────────────────────────────────────────

        private static readonly ConcurrentDictionary<string, long> _acks = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, long> _peerSeq = new(StringComparer.Ordinal);
        private static long _lastProbeUnix;
        private static long _firstProbeUnix;
        private static volatile int _reachCount;
        private static string _probedCommittee = "";

        private sealed record ReachCache(string Key, long At, Dictionary<string, string> Ips);
        private static volatile ReachCache? _reachCache;

        /// <summary>
        /// The reach cache's key. The seats' change point is part of it, taken the way SetInForceAt takes it (the change
        /// point at or below the height before the tip), so the key moves on the block the seats change and not one early.
        /// </summary>
        internal static string ReachKey(long tipHeight, HashSet<string> committee) =>
            $"{VrfSeed.AnchorHeight(tipHeight)}|{ValidatorSeats.ChangePointAtOrBelow(tipHeight - 1)}|{CasterMembershipStore.ComputeCasterSetHash(committee)}";

        /// <summary>The reach set of this caster, address to IP: the eligible set minus its own committee.</summary>
        private static Dictionary<string, string> ReachSet(long tipHeight, string tipHash, HashSet<string> committee)
        {
            var key = ReachKey(tipHeight, committee);
            var now = TimeUtil.GetTime();
            var cached = _reachCache;
            if (cached != null && cached.Key == key && now - cached.At < ReachSetCacheSeconds) return cached.Ips;
            var epoch = VreeElection.ReachSetFor(tipHeight, tipHash, committee);
            var ips = epoch?.Electors.ToDictionary(e => e.Key, e => ContactIp(e.Value) ?? "", StringComparer.Ordinal)
                      ?? new Dictionary<string, string>(StringComparer.Ordinal);
            _reachCache = new ReachCache(key, now, ips);
            return ips;
        }

        /// <summary>
        /// Where this node contacts an elector: its address in the chain's registry, or, for a seat the registry has none for
        /// (its heartbeats left out of recent blocks), the address this node's validator directory holds, or the last one the seat
        /// named on chain (BaseSignerSetPolicy.AddressToAskAt). Only whom this node
        /// asks depends on it; the epoch, its ranking and every record stay chain-derived. Null when none has one.
        /// </summary>
        internal static string? ContactIp(VerifiedXCore.Bitcoin.Models.VBTCValidator elector)
        {
            var ip = elector?.IPAddress;
            if (string.IsNullOrEmpty(ip)) ip = VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.AddressToAskAt(elector?.ValidatorAddress);
            return string.IsNullOrEmpty(ip) ? null : ip.Replace("::ffff:", "");
        }

        /// <summary>The tip to probe with: the newest of the last few blocks that has a certificate here a probe can carry.</summary>
        private static (Block Block, ConsensusCertificate Certificate)? CertifiedTip(Block tip)
        {
            for (var h = tip.Height; h >= Math.Max(1, tip.Height - 3); h--)
            {
                var block = h == tip.Height && tip.ConsensusCertificate != null ? tip : VreeElection.BlockAt(h);
                if (block != null && ProbeCertificate(block) is { } certificate) return (block, certificate);
            }
            return null;
        }

        /// <summary>In their original order, the entries that count at this block's height.</summary>
        internal static List<CasterAttestation> CountedEntries(Block block, List<CasterAttestation> entries, int limit,
            Dictionary<(string, string, string), bool>? verified = null)
        {
            var counted = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            ConsensusCertificateVerifier.CountAttestationsAsAt(block, entries, limit, counted, verified);
            return entries.Where(a => a?.CasterAddress != null && counted.TryGetValue(a.CasterAddress, out var kept) && ReferenceEquals(kept, a)).ToList();
        }

        /// <summary>
        /// The certificate a probe of <paramref name="block"/> carries, or null when it has none to carry. A certificate of at
        /// most <see cref="MaxProbeAttestations"/> entries goes as it is stored. A longer one (a copy a peer padded, kept as
        /// received because enough of it verified) is refused by every validator as oversized, which would cost this caster
        /// its acknowledgements: it goes with only the entries that count here as the block's verifier counts them at its height
        /// (committee members, once each, signatures that verify), at most that many. A validator also refuses a whole probe
        /// over one missing or empty text its request takes (an entry's address or signature, a witness's fields, the
        /// certificate's own): the probe goes without such entries and witnesses, none of which counts, and with the block's
        /// own hash, producer and parent for a missing one of the certificate's. Only the probe changes; the stored block and
        /// the certificate it serves do not.
        /// </summary>
        internal static ConsensusCertificate? ProbeCertificate(Block block)
        {
            var certificate = block.ConsensusCertificate;
            if (certificate?.Attestations == null || certificate.Attestations.Count == 0) return null;
            var entries = certificate.Attestations;
            if (entries.Count > MaxProbeAttestations)
            {
                entries = CountedEntries(block, entries, MaxProbeAttestations);
                if (entries.Count == 0) return null;
            }
            if (ReferenceEquals(entries, certificate.Attestations) && Sendable(certificate)) return certificate;

            var sendable = entries.Where(Named).Select(WithCompleteWitnesses).ToList();
            if (sendable.Count == 0) return null;
            return new ConsensusCertificate
            {
                BlockHeight = certificate.BlockHeight, BlockHash = Or(certificate.BlockHash, block.Hash), WinnerAddress = Or(certificate.WinnerAddress, block.Validator),
                PrevHash = Or(certificate.PrevHash, block.PrevHash), Attestations = sendable,
            };
        }

        private static bool Sendable(ConsensusCertificate c) =>
            !string.IsNullOrEmpty(c.BlockHash) && !string.IsNullOrEmpty(c.WinnerAddress) && !string.IsNullOrEmpty(c.PrevHash)
            && c.Attestations.All(a => Named(a) && (a.Proof == null || a.Proof.All(Complete)));

        private static bool Named(CasterAttestation? a) => a != null && !string.IsNullOrEmpty(a.CasterAddress) && !string.IsNullOrEmpty(a.Signature);

        private static bool Complete(AttestationWitness? w) =>
            w != null && !string.IsNullOrEmpty(w.CasterAddress) && !string.IsNullOrEmpty(w.Text) && !string.IsNullOrEmpty(w.Signature);

        private static CasterAttestation WithCompleteWitnesses(CasterAttestation a) => a.Proof == null || a.Proof.All(Complete) ? a
            : new CasterAttestation { CasterAddress = a.CasterAddress, Signature = a.Signature, Timestamp = a.Timestamp, Text = a.Text, Proof = a.Proof.Where(Complete).ToList() };

        private static string Or(string? value, string fallback) => string.IsNullOrEmpty(value) ? fallback : value;

        private static async Task ProbeIfDueAsync()
        {
            var tip = Globals.LastBlock;
            var self = Globals.ValidatorAddress;
            if (!Globals.IsBlockCaster || Globals.IsBootstrapMode || tip == null || tip.Height <= 0 || string.IsNullOrEmpty(self)) return;
            var committee = CasterMembershipStore.GetCommitteeForHeight(tip.Height + 1);
            if (committee == null || !committee.Contains(self)) return;
            var now = TimeUtil.GetTime();
            if (now - _lastProbeUnix < VreeElection.ProbeSeconds) return;
            _lastProbeUnix = now;
            await ProbeOnceAsync(tip, committee, self, now);
        }

        internal static async Task ProbeOnceAsync(Block tip, HashSet<string> committee, string self, long now)
        {
            // Acknowledgements are of this committee's tip: a new committee starts counting from nothing.
            var committeeKey = CasterMembershipStore.ComputeCasterSetHash(committee);
            if (committeeKey != _probedCommittee)
            {
                _probedCommittee = committeeKey;
                _acks.Clear();
                _firstProbeUnix = 0;
            }

            var reach = ReachSet(tip.Height, tip.Hash, committee);
            _reachCount = reach.Count;
            if (reach.Count < VreeElection.MinElectors) return;
            if (CertifiedTip(tip) is not { } probed) return;
            var (certified, certificate) = probed;
            if (_firstProbeUnix == 0) _firstProbeUnix = now;

            var head = CasterMembershipStore.GetCurrent();
            var message = AckMessage(certified.Height, certified.Hash);
            await Task.WhenAll(reach.Where(r => r.Value.Length > 0).Select(async validator =>
            {
                var probe = new VreeProbe
                {
                    Height = certified.Height, Hash = certified.Hash, PrevHash = certified.PrevHash, Validator = certified.Validator, Version = certified.Version,
                    Certificate = certificate, Prober = self,
                    Records = RecordsFor(validator.Key, head),
                };
                var body = await HttpPost(validator.Value, "ProbeTip", JsonConvert.SerializeObject(probe));
                if (string.IsNullOrEmpty(body)) return;
                VreeProbeAnswer? answer;
                try { answer = JsonConvert.DeserializeObject<VreeProbeAnswer>(body); } catch { return; }
                if (answer == null) return;
                _peerSeq[validator.Key] = answer.RecordSeq;
                if (answer.Ack && answer.Address == validator.Key && SignatureService.VerifySignature(validator.Key, message, answer.Signature))
                    _acks[validator.Key] = now;
            }));

            foreach (var gone in _acks.Keys.Where(a => !reach.ContainsKey(a)).ToList())
                _acks.TryRemove(gone, out _);
            var count = AckCount(TimeUtil.GetTime());
            var line = $"VREE-REACH: {count} of {reach.Count} validators acknowledged within {VreeElection.ReachWindowSeconds}s (need {VreeElection.ReachNeed(reach.Count)}) at {certified.Height}.";
            CasterLogUtility.Log(line, "VREE");
        }

        /// <summary>The records a validator lacks, from what it last reported. One it never answered gets the last two: enough for the ordinary case, and a few KB.</summary>
        private static List<CasterMembershipRecord> RecordsFor(string validator, CasterMembershipRecord? head)
        {
            if (head == null) return new List<CasterMembershipRecord>();
            var since = _peerSeq.TryGetValue(validator, out var seq) ? seq : head.RecordSeq - 2;
            if (since >= head.RecordSeq) return new List<CasterMembershipRecord>();
            since = Math.Max(since, head.RecordSeq - MaxProbeRecords);
            // Whatever the records hold, the probe is read: the validator pulls the ones left out.
            return MembershipRecordForm.Fitting(CasterMembershipStore.GetSince(since), MaxProbeRecordBytes);
        }

        private static int AckCount(long now) => _acks.Values.Count(at => now - at <= VreeElection.ReachWindowSeconds);

        /// <summary>
        /// Pure: why a caster must stand down, or null. Before the height nothing stands down: casters only count. A caster
        /// that has not been probing for a whole window has not measured anything yet, and a seed bootstrap has its own rules.
        /// </summary>
        internal static string? StandDownDecision(bool active, bool bootstrap, bool caster, long firstProbeUnix, long now, int acks, int reachSet)
        {
            if (!active || bootstrap || !caster || firstProbeUnix == 0) return null;
            if (now - firstProbeUnix < VreeElection.ReachWindowSeconds) return null;
            if (VreeElection.ReachHeld(acks, reachSet)) return null;
            return $"only {acks} of {reachSet} validators acknowledged this caster's tip within {VreeElection.ReachWindowSeconds}s (need {VreeElection.ReachNeed(reachSet)}); it resumes when they return";
        }

        /// <summary>Why this caster must not cast or attest at <paramref name="height"/>, or null: its committee's term is over, or it lost the validators.</summary>
        public static string? StandDownReason(long height)
        {
            if (!VreeElection.Active(height)) return null;
            if (VreeElection.Lapsed(TermBegan(CasterMembershipStore.GetForHeight(height)), height, _ => null))
                return "this committee's term is over; a scheduled rotation replaces it";
            if (TermEnd.Ended(height, CasterMembershipStore.GetForHeight(height)))
                return "the electors ended this committee's term; an election replaces it";
            // A rung before its first block: validators holding a sibling do not acknowledge it until that block, which it
            // could then never produce. Standing down here would strand it; one block is what this can cost.
            if (VreeElection.FreshlyElected(CasterMembershipStore.GetCurrent(), Globals.LastBlock?.Height ?? -1, Globals.ValidatorAddress, CasterMembershipStore.GetBySeq))
                return null;
            var now = TimeUtil.GetTime();
            return StandDownDecision(true, Globals.IsBootstrapMode, Globals.IsBlockCaster, _firstProbeUnix, now, AckCount(now), _reachCount);
        }

        private sealed record Term(string Of, object Stored, CasterMembershipRecord Began);
        private static Term? _term;

        /// <summary>
        /// The record <see cref="VreeElection.TermOf"/> walks back to from <paramref name="governing"/>: its answer for the one is its
        /// answer for the other. A term can be thousands of records long, and every signature and every Health asks: it is walked
        /// once for each change of the records.
        /// </summary>
        private static CasterMembershipRecord? TermBegan(CasterMembershipRecord? governing)
        {
            if (governing == null) return null;
            var stored = CasterMembershipStore.AsStored; // before the walk: a change made meanwhile has it walked again
            if (Volatile.Read(ref _term) is { } term && term.Of == governing.RecordHash && term.Stored.Equals(stored)) return term.Began;
            var began = governing;
            VreeElection.TermOf(governing, seq => CasterMembershipStore.GetBySeq(seq) is { } earlier ? began = earlier : null);
            Volatile.Write(ref _term, new Term(governing.RecordHash, stored, began));
            return began;
        }

        // ── Read-only ───────────────────────────────────────────────────────────────────────────

        /// <summary>What Health reports: how many of the reach set acknowledge this caster, the number the activation height is set from.</summary>
        public static (long AckCount, int ReachSet, bool Active, string? StandDown) Status()
        {
            var next = (Globals.LastBlock?.Height ?? -1) + 1;
            return (AckCount(TimeUtil.GetTime()), _reachCount, VreeElection.Active(next), StandDownReason(next));
        }

        /// <summary>
        /// GetElectorate: V(E) as this node computes it near its tip. Anyone may ask, so it takes no height (an old one would scan
        /// old blocks for whoever asks), and it moves only every hundred blocks so that asking costs one computation.
        /// </summary>
        public static object? Electorate()
        {
            var tip = Globals.LastBlock;
            if (tip == null || tip.Height <= 0) return null;
            var h = tip.Height - tip.Height % 100;
            var hash = h == tip.Height ? tip.Hash : VrfSeed.BlockHashAt(h);
            var epoch = string.IsNullOrEmpty(hash) ? null : VreeElection.EpochForStall(h, hash!);
            if (epoch == null) return new { Height = h, Available = false };
            return new
            {
                Height = h,
                Available = true,
                Active = VreeElection.Active(h + 1),
                Anchor = epoch.Anchor,
                Electors = epoch.Electors.Count,
                Candidates = epoch.Ranked.Count,
                RatifyNeed = epoch.RatifyNeeded,
                ReachNeed = VreeElection.ReachNeed(epoch.Electors.Count),
                Dark = epoch.Dark,
                Rung0 = VreeElection.RungMembers(epoch.Ranked, 0),
                Addresses = epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal).ToList(),
                // The committee rotations' seeds: the last decided one's source and how many in a row missed the Bitcoin seed.
                RotationSeeds = RotationSeedsAtTip(tip),
            };
        }

        private static (long Height, string Hash, VreeElection.RotationSeedReadout? Readout)? _rotationSeeds;

        /// <summary>
        /// The rotation-seed readout for this committed tip: read once a tip, so polling the electorate repeats no reads. The
        /// tip is set before its block's state is applied (BlockchainData.AddBlock, then ApplyStateAsync), so a read while a
        /// block is validated or applied may show the state before it: it is served but not kept, and only a read with no
        /// block in hand from start to end, at a tip that did not move, is kept for that tip.
        /// </summary>
        private static VreeElection.RotationSeedReadout? RotationSeedsAtTip(Block tip)
        {
            if (_rotationSeeds is { } cached && cached.Height == tip.Height && cached.Hash == tip.Hash) return cached.Readout;
            var quietBefore = BlockValidatorService.ValidateBlockSemaphore.CurrentCount != 0;
            var readout = VreeElection.RotationSeeds(tip.Height);
            var quietAfter = BlockValidatorService.ValidateBlockSemaphore.CurrentCount != 0;
            if (quietBefore && quietAfter && Globals.LastBlock is { } now && now.Height == tip.Height && now.Hash == tip.Hash)
                _rotationSeeds = (tip.Height, tip.Hash ?? "", readout);
            return readout;
        }

        internal static void ForgetRotationSeedsForTests() => _rotationSeeds = null;
    }
}
