using System.Security.Cryptography;
using System.Text;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The validator-ratified emergency election: the rules. A committee can only be changed by a majority of itself, so
    /// three dead members of five stop the chain with nobody able to replace them. The replacement is decided here by a
    /// different and larger electorate, chain-derived: the bonded, aged validators that are not on the committee. Who is
    /// elected is a pure function of the chain, so there is nothing to propose and nothing to vote on but "yes".
    ///
    /// <list type="bullet">
    /// <item><b>At most one side can ratify.</b> Ratifying takes two thirds of the electorate (<see cref="RatifyNeed"/>).</item>
    /// <item><b>A committee that lost the validators stands down</b> (<see cref="ReachNeed"/>, VreeService): it needs more than a
    /// third of them to acknowledge its tip, and a validator that acknowledges does not sign. Acknowledgements plus
    /// signatures exceed the electorate for every size, so the two cannot both be met.</item>
    /// <item><b>If a fork happens anyway</b> the branch carrying a ratified record wins (ForkChoiceUtility).</item>
    /// <item><b>An elected committee's term ends by rule</b> (<see cref="HandoverBlocks"/>): it is replaced by a scheduled rotation
    /// seeded from an anchor final before it existed, and its certificates stop counting if nothing replaces it.</item>
    /// </list>
    ///
    /// Design and attack analysis: docs/PLAN-Caster-Majority-Outage-Recovery.md. The network side is VreeService.
    /// </summary>
    public static class VreeElection
    {
        public const string EmergencyElectionChangeType = "EmergencyElection";
        public const string ScheduledRotationChangeType = "ScheduledRotation";
        public const string MaintenanceHoldChangeType = "MaintenanceHold";
        /// <summary>
        /// Not a record: the term every committee serves from Globals.DrawnCommitteeHeight (<see cref="TermOf"/>), ending at
        /// the next seat change point, which the rotation drawn from the seats with the term's seed (CommitteeSeed) ends.
        /// </summary>
        public const string DrawnTermChangeType = "DrawnTerm";
        public const int SchemeVersionV1 = 1;
        /// <summary>A later rung keeps the members of the one before and replaces only those found unreachable (<see cref="Composition"/>).</summary>
        public const int SchemeVersionV2 = 2;

        /// <summary>Tip age at which rung 0 opens: every existing self-heal runs first.</summary>
        public const long ElectSeconds = 300;
        /// <summary>
        /// How long the chain may stand still before what the committee says and shows no longer keeps an election closed (rules 2 and 3).
        /// Three of its members can show certificates of as many blocks as they like and give nobody one, or answer that they are casting
        /// and make none; only a block ends a stall. By then a validator that is merely behind has had five minutes more than an election
        /// needs to take the block shown, and one that announced its maintenance is covered by the hold (rule 4).
        /// </summary>
        public const long CommitteeWordSeconds = 2 * ElectSeconds;
        /// <summary>A further rung opens every this many seconds.</summary>
        public const long RungSeconds = 60;
        /// <summary>A validator that saw a ratified rung signs no other for this long.</summary>
        public const long RatifiedHoldSeconds = 180;
        /// <summary>Casters probe the validators this often.</summary>
        public const long ProbeSeconds = 15;
        /// <summary>A caster needs its acknowledgements from within this window.</summary>
        public const long ReachWindowSeconds = 60;
        public const int RungSize = 5;
        /// <summary>Below this many electors the election is dark; never fewer signatures than this ratify.</summary>
        public const int MinElectors = 4;
        /// <summary>An elected committee's term (about 17 hours).</summary>
        public const long TermBlocks = 5_000;
        /// <summary>Rung 0 of a rotation takes effect this far past the lapse, and a lapsed committee's certificates stop counting past it.</summary>
        public const long HandoverBlocks = 12;
        public const long MaxHoldSeconds = 3_600;

        /// <summary>
        /// How long this node's chain has stood still: from the tip's timestamp, or from when this node committed it if that
        /// is later. A validator crafts its next block once, right after the tip, so the block that ends a stall is dated
        /// before it, and by its timestamp alone the first block of an elected committee would already look stalled.
        /// Another block at a height this node was at before is no progress (<see cref="NoteReached"/>): a committee that certified two
        /// would otherwise put the election off for good by moving the validators from one to the other.
        /// </summary>
        public static long StallSeconds()
        {
            var tip = Globals.LastBlock;
            if (tip == null || tip.Height < 0) return long.MaxValue;
            var since = Math.Max(tip.Timestamp, Globals.LastBlockAddedTimestamp);
            if (_reached is { } r && tip.Height <= r.Height)
                since = Math.Min(since, tip.Hash == r.Hash ? Math.Max(tip.Timestamp, r.At) : r.At);
            return Math.Max(0, TimeUtil.GetTime() - since);
        }

        /// <summary>The highest block this node took since it started, and when: where the stall is counted from.</summary>
        private sealed record Reached(long Height, string Hash, long At);
        private static volatile Reached? _reached;
        /// <summary>The elections whose first block counted as progress. Each needs two thirds of the electors, so there are few.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _electionsBegun = new(StringComparer.Ordinal);

        /// <summary>
        /// A block was stored as the tip (BlockchainData.AddBlock). It is progress when it is higher than any before it, and when it
        /// carries an emergency election for the first time: the elected committee's blocks take the place of others at their heights.
        /// </summary>
        internal static void NoteReached(Block block, long at)
        {
            var elected = block.MembershipRecord is { ChangeType: EmergencyElectionChangeType } r && _electionsBegun.TryAdd(r.RecordHash ?? "", 1);
            if (elected || _reached is not { } before || block.Height > before.Height) _reached = new Reached(block.Height, block.Hash ?? "", at);
        }

        /// <summary>
        /// How long the tip has stood by its own timestamp: the earliest the stall can have begun, the same on every node
        /// holding the tip. A node that took the tip late (it was behind, or it restarted) reads a shorter
        /// <see cref="StallSeconds"/>, never a shorter one of these: the rung the rest of the network is on is read from it.
        /// </summary>
        public static long TipTimestampAgeSeconds()
        {
            var tip = Globals.LastBlock;
            if (tip == null || tip.Height < 0) return long.MaxValue;
            return Math.Max(0, TimeUtil.GetTime() - tip.Timestamp);
        }

        /// <summary>Whether a record, or a block, at this height is under the election's rules.</summary>
        public static bool Active(long height) => height >= Globals.VreeActivationHeight;

        public static bool IsElectionRecord(CasterMembershipRecord? r) =>
            r != null && (r.ChangeType == EmergencyElectionChangeType || r.ChangeType == ScheduledRotationChangeType);

        public static bool IsHoldRecord(CasterMembershipRecord? r) => r?.ChangeType == MaintenanceHoldChangeType;

        /// <summary>Whether a record's hash covers the election's fields.</summary>
        public static bool IsVreeRecord(CasterMembershipRecord? r) => IsElectionRecord(r) || IsHoldRecord(r);

        private static string NetworkId => Globals.IsTestNet ? "testnet" : "mainnet";

        /// <summary>
        /// The election's fields, appended to the signed payload of a record that has them. A record in force from
        /// Globals.SlashableMessageV2Height names its chain (ConsensusMessageFormatter.ChainId: the network and its genesis);
        /// earlier records keep the network word they were signed with. From that height an election or rotation record is
        /// signed as the V2 election text instead (<see cref="ElectionTextV2"/>), so only a hold reads this there.
        /// </summary>
        public static string PayloadSuffix(CasterMembershipRecord r) =>
            $"|{(ConsensusMessageFormatter.NamesTheChainAt(r.EffectiveFromHeight) ? "VREE-V2|" + ConsensusMessageFormatter.ChainId : "VREE-V1|" + NetworkId)}|{ConsensusMessageFormatter.NormalizeHash(r.EpochHash)}|{r.Rung}|{r.SchemeVersion}|{r.LapseHeight}|{r.HoldSeconds}"
            + (r.SchemeVersion >= SchemeVersionV2 ? $"|{string.Join(",", r.Replaced ?? new List<string>())}" : "");

        // ── Thresholds ──────────────────────────────────────────────────────────────────────────

        /// <summary>Signatures that ratify: two thirds of the electorate rounded up, and never fewer than <see cref="MinElectors"/>.</summary>
        public static int RatifyNeed(int electors) => Math.Max(MinElectors, (2 * electors + 2) / 3);

        /// <summary>
        /// Acknowledgements a caster needs: strictly more than a third. A third rounded up plus two thirds rounded up is
        /// exactly the set whenever its size is a multiple of three, so a third of the validators isolated with three
        /// casters kept the old committee producing while the other two thirds ratified (the simulator's 12-validator case).
        /// </summary>
        public static int ReachNeed(int reachSet) => reachSet / 3 + 1;

        /// <summary>Whether a caster's acknowledgements allow it to keep producing. A set too small to elect from never stands anyone down.</summary>
        public static bool ReachHeld(int acknowledgements, int reachSet) =>
            reachSet < MinElectors || acknowledgements >= ReachNeed(reachSet);

        /// <summary>The worst time from a caster losing the validators to its last block: a probe period, the window, one block.</summary>
        public static long WorstStandDownSeconds(long blockSeconds) => ProbeSeconds + ReachWindowSeconds + blockSeconds;

        // ── Ranking and rungs ───────────────────────────────────────────────────────────────────

        /// <summary>An address's place in the ranking. It reads the seed and the address only: never the stall height or its hash.</summary>
        public static string Rank(string seed, string address)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes($"VFX-VREE-V1|{NetworkId}|{seed}|{address}"))).ToLowerInvariant();
        }

        public static List<string> Ranked(string seed, IEnumerable<string> candidates) =>
            candidates.Distinct(StringComparer.Ordinal)
                .OrderBy(a => Rank(seed, a), StringComparer.Ordinal).ThenBy(a => a, StringComparer.Ordinal).ToList();

        /// <summary>
        /// Rung <paramref name="rung"/>: places 5r..5r+4 of the ranking, wrapping past its end, so a short tail is padded from
        /// the top (a rung of 3 or 4 would tolerate one dead member, not two) and rungs go on with r still increasing.
        /// </summary>
        public static List<string> RungMembers(IReadOnlyList<string> ranked, int rung)
        {
            var n = ranked.Count;
            if (n == 0 || rung < 0) return new List<string>();
            var start = (int)(rung * (long)RungSize % n);
            return Enumerable.Range(0, Math.Min(RungSize, n)).Select(i => ranked[(start + i) % n]).ToList();
        }

        // ── Scheme 2: a later rung replaces only unreachable members ────────────────────────────
        //
        // Under scheme 1 every rung drew a fresh window of five from the ranking, so electors able to block ratification
        // could withhold their signatures, rung after rung, until a window gave them a majority of the seats, then sign it.
        // Under scheme 2 a rung is the ranking's first five, passing over the members the record names as replaced, and an
        // elector signs it only when its own probe found every one of them down, or two thirds of the electors vouched just
        // now that theirs did. Withholding signatures then only delays an election (the seed reset ends a long stall); it
        // no longer chooses who sits.

        /// <summary>Whether an election record taking effect at <paramref name="effectiveHeight"/> is under scheme 2.</summary>
        public static bool ReplacesUnreachable(long effectiveHeight) => effectiveHeight >= Globals.VreeRungReplaceHeight;

        /// <summary>The signature scheme of an election record taking effect at <paramref name="effectiveHeight"/>.</summary>
        public static int SchemeFor(long effectiveHeight) => ReplacesUnreachable(effectiveHeight) ? SchemeVersionV2 : SchemeVersionV1;

        /// <summary>A scheme-2 rung's members: the first five of the ranking, passing over the replaced.</summary>
        public static List<string> Composition(IReadOnlyList<string> ranked, IEnumerable<string>? replaced)
        {
            var skip = new HashSet<string>(replaced ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            return ranked.Where(a => !skip.Contains(a)).Take(RungSize).ToList();
        }

        /// <summary>
        /// Why <paramref name="replaced"/> cannot be the replaced members of scheme-2 rung <paramref name="rung"/>, or null.
        /// Rung 0 replaces nobody and every later rung somebody: a rung whose members all answer is not followed by another.
        /// Each replaced member is a candidate, named once, in rank order, that sat in the rung when it was replaced (the list
        /// is one some sequence of replacements gives); at most five a rung, and five candidates must be left to sit.
        /// </summary>
        public static string? ReplacedRefusal(IReadOnlyList<string> ranked, int rung, IReadOnlyList<string>? replaced)
        {
            replaced ??= Array.Empty<string>();
            if (rung < 0) return "no such rung";
            if (rung == 0) return replaced.Count == 0 ? null : "rung 0 replaces nobody";
            if (replaced.Count == 0) return $"rung {rung} replaces nobody: a later rung only replaces members found unreachable";
            if (replaced.Count > (long)RungSize * rung) return $"rung {rung} replaces {replaced.Count} members, more than {RungSize} a rung";
            if (ranked.Count - replaced.Count < Math.Min(RungSize, ranked.Count)) return "too few candidates are left to fill the rung";
            var place = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < ranked.Count; i++) place[ranked[i]] = i;
            // The j-th replaced member in rank order sat in the rung only if fewer than five members not replaced rank above
            // it: its place is below five plus the j replaced above it. That holds for every entry exactly when the list is one
            // a sequence of replacements, each of a member then sitting, can give.
            var last = -1;
            for (var j = 0; j < replaced.Count; j++)
            {
                var a = replaced[j];
                if (a == null || !place.TryGetValue(a, out var p)) return $"{a} is not a candidate of this election";
                if (p <= last) return "the replaced members are not distinct and in rank order";
                if (p >= RungSize + j) return $"{a} did not sit in the rung it is replaced from";
                last = p;
            }
            return null;
        }

        /// <summary>
        /// The members a node that finds <paramref name="down"/> down would replace for rung <paramref name="rung"/>: from the
        /// first five, each member found down is passed over for the next ranked one, until the members all answer, five a
        /// rung are used, or no candidate would be left. In rank order; empty for rung 0 or when no member is down.
        /// </summary>
        public static List<string> ReplacementsFor(IReadOnlyList<string> ranked, int rung, Func<string, bool> down)
        {
            var replaced = new List<string>();
            if (rung <= 0) return replaced;
            while (replaced.Count < (long)RungSize * rung && ranked.Count - replaced.Count - 1 >= Math.Min(RungSize, ranked.Count))
            {
                var next = Composition(ranked, replaced).FirstOrDefault(down);
                if (next == null) break;
                replaced.Add(next);
            }
            var place = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < ranked.Count; i++) place[ranked[i]] = i;
            return replaced.OrderBy(a => place[a]).ToList();
        }

        /// <summary>
        /// The replacements a collector proposes from the electors' answers (<paramref name="views"/>, each what one elector
        /// found down). An elector signs a list only when it, or two thirds of the electors, found every entry down, so the list must be backed whole by
        /// <paramref name="need"/> of the same electors: from the first five, in rank order, the first member found down by
        /// enough of the electors that back the list so far is passed over, and those electors back the list from then on.
        /// Each rung begins with another one of the first five: where the electors do not agree on some of them, whoever is passed over first decides who else can be, and one order
        /// for all rungs could leave in the same members that are down each time.
        /// The same answers give the same list on every collector of the rung. In rank order; empty when none is backed.
        /// </summary>
        /// <param name="turn">Begins this many places after the one of the first five the rung begins with.</param>
        public static List<string> AgreedReplacements(IReadOnlyList<string> ranked, int rung, IReadOnlyList<HashSet<string>> views, int need, int turn = 0)
        {
            var replaced = new List<string>();
            if (rung <= 0) return replaced;
            IReadOnlyList<HashSet<string>> backers = views;
            var first = ranked.ElementAtOrDefault((int)((rung - 1L + turn) % RungSize));
            while (replaced.Count < (long)RungSize * rung && ranked.Count - replaced.Count - 1 >= Math.Min(RungSize, ranked.Count))
            {
                string? next = null;
                List<HashSet<string>>? nextBackers = null;
                foreach (var member in Composition(ranked, replaced).OrderBy(a => a != first))
                {
                    var backing = backers.Where(v => v.Contains(member)).ToList();
                    if (backing.Count >= need) { next = member; nextBackers = backing; break; }
                }
                if (next == null) break;
                replaced.Add(next);
                backers = nextBackers!;
            }
            var place = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < ranked.Count; i++) place[ranked[i]] = i;
            return replaced.OrderBy(a => place[a]).ToList();
        }

        /// <summary>
        /// The replacements a collector proposes that found <paramref name="own"/> down itself: begun with each of the first five, the list that leaves the fewest of those seated, and the
        /// rung's own among equals. A dishonest member that is passed over first has a say in who backs the list from then on: the others that are down could all stay in.
        /// </summary>
        public static List<string> BestReplacements(IReadOnlyList<string> ranked, int rung, IReadOnlyList<HashSet<string>> views, int need, IReadOnlySet<string>? own) =>
            Enumerable.Range(0, RungSize).Select(turn => AgreedReplacements(ranked, rung, views, need, turn)).MinBy(list => own == null ? 0 : Composition(ranked, list).Count(own.Contains))!;

        /// <summary>
        /// The one candidate that asks the electors for their signatures on later rung <paramref name="rung"/> of scheme 2, null for rung 0. A later rung can be any of
        /// many records, by whom it replaces, and an elector signs one of them only: whoever asks first with a list of its own has that signature, and nobody else gets it.
        /// So nobody but this one is answered (VreeService.SignRung). One that does not collect, or asks for a rung of no use, costs its own rung: the next has
        /// another one a minute later. The candidates below the first five in turn, and for every third rung one of the first five, as those are often the ones that are down.
        /// Where fewer than three are below them, all in turn from there: those few may be down as well, and would have two rungs of three.
        /// </summary>
        public static string? CollectorOf(IReadOnlyList<string> ranked, int rung)
        {
            if (rung <= 0 || ranked.Count == 0) return null;
            var below = ranked.Count - RungSize;
            if (below < 3) return ranked[(RungSize - 1 + rung % ranked.Count) % ranked.Count];
            return rung % 3 == 0 ? ranked[(rung / 3 - 1) % RungSize] : ranked[RungSize + (rung - rung / 3 - 1) % below];
        }

        /// <summary>
        /// The candidates a probe found down at the tip: no answer, an answer at another height, or one silenced past the tip
        /// (it would sit seated and sign nothing, as a restarted node under its floor does). A member of a rung of this
        /// election already in force must also be casting there, as the committee must (<see cref="CommitteeUnreachable"/>); its word
        /// counts for a limited time (<see cref="NeverBegan"/>).
        /// A candidate whose address was not probed is not found down.
        /// </summary>
        public static HashSet<string> DownAmong(IEnumerable<(string Address, string Ip, bool Seated)> candidates, IEnumerable<NetworkStallSurvey.Reply> replies, long tipHeight)
        {
            var byIp = replies.GroupBy(r => r.Ip, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var down = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (address, ip, seated) in candidates)
            {
                if (!byIp.TryGetValue(ip, out var reply)) continue;
                if (reply.Height != tipHeight || (seated && !reply.Casting) || reply.SilencedThrough > tipHeight) down.Add(address);
            }
            return down;
        }

        // ── The epoch ───────────────────────────────────────────────────────────────────────────

        /// <summary>Whether an address counts as an elector at a height, from its bond (<see cref="ValidatorBond.AgedAt"/>). Test seam.</summary>
        internal static Func<string, long, bool> ElectorEligible =
            (address, height) => ValidatorBond.Active(height) && ValidatorBond.AgedAt(ValidatorBond.Row(address), height);

        /// <summary>A block from block storage, without its transactions: no reader here uses them. Test seam.</summary>
        internal static Func<long, Block?> BlockAt = BlockchainData.StoredBlockWithoutTransactionsAt;

        /// <summary>A stored block's hash alone, where nothing else of the block is used. Test seam.</summary>
        internal static Func<long, string?> HashAt = BlockchainData.StoredBlockHashAt;

        /// <summary>A stored block's time alone, where nothing else of the block is used. Test seam.</summary>
        internal static Func<long, long?> TimeAt = BlockchainData.StoredBlockTimeAt;

        /// <summary>
        /// Whether an address is no elector of an epoch whose bond height is <paramref name="bondHeight"/> because it was
        /// slashed at or below that height (its bond row's slash height, which every node reads alike on any tip above it).
        /// Never below Globals.SlashBurnHeight.
        /// </summary>
        private static bool SlashedBy(string address, long bondHeight) =>
            bondHeight + 1 >= Globals.SlashBurnHeight && ValidatorBond.SlashedBefore(ValidatorBond.Row(address), bondHeight + 1);

        /// <summary>
        /// One election: who votes, who stands, and the order they stand in. E (a stall at H) is seeded from the epoch's
        /// anchor block: the producer of H does not choose it and neither does whoever picks the moment of the stall.
        /// E' (the rotation ending an elected committee's term) is seeded from the anchor of the epoch before the stall,
        /// final before that committee existed, and a day from the anchor that seeded its rungs, so grinding one does not
        /// buy both. Its candidates are read at the lapse, so the old committee's survivors stand again.
        /// </summary>
        public sealed class ElectionEpoch
        {
            public string ChangeType { get; init; } = "";
            public string EpochHash { get; init; } = "";
            public string Seed { get; init; } = "";
            public long Anchor { get; init; }
            public long BondHeight { get; init; }
            public HashSet<string> Excluded { get; init; } = new(StringComparer.Ordinal);
            /// <summary>V(E), address to its chain entry.</summary>
            public Dictionary<string, VBTCValidator> Electors { get; init; } = new(StringComparer.Ordinal);
            /// <summary>C(E) in rank order.</summary>
            public List<string> Ranked { get; init; } = new();

            public int RatifyNeeded => RatifyNeed(Electors.Count);
            public bool Dark => Electors.Count < MinElectors;

            /// <summary>This epoch with its hash spelled as the caller did: who votes and who stands does not depend on it, a record built from the epoch names it as given.</summary>
            internal ElectionEpoch SpelledAs(string epochHash) => string.Equals(epochHash, EpochHash, StringComparison.Ordinal) ? this : new ElectionEpoch
            {
                ChangeType = ChangeType, EpochHash = epochHash, Seed = Seed, Anchor = Anchor, BondHeight = BondHeight, Excluded = Excluded, Electors = Electors, Ranked = Ranked,
            };

            /// <summary>
            /// The record of rung <paramref name="rung"/> as this node computes it. Under scheme 1 there is no other valid one;
            /// under scheme 2 it is the one passing over <paramref name="replaced"/> (<see cref="Composition"/>).
            /// </summary>
            public CasterMembershipRecord Build(CasterMembershipRecord prev, int rung, long effective, IReadOnlyList<string>? replaced = null)
            {
                var scheme = SchemeFor(effective);
                var members = scheme >= SchemeVersionV2 ? Composition(Ranked, replaced) : RungMembers(Ranked, rung);
                var record = new CasterMembershipRecord
                {
                    RecordSeq = prev.RecordSeq + 1,
                    EffectiveFromHeight = effective,
                    PrevRecordHash = prev.RecordHash,
                    ChangeType = ChangeType,
                    ChangedAddress = "",
                    Casters = members.Select(CasterEntry).OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
                    EpochHash = EpochHash,
                    Rung = rung,
                    SchemeVersion = scheme,
                    LapseHeight = ChangeType == EmergencyElectionChangeType ? effective + TermBlocks : 0,
                    Replaced = scheme >= SchemeVersionV2 ? (replaced ?? Array.Empty<string>()).ToList() : new List<string>(),
                };
                // A rung this epoch cannot fill (no ranked candidate with a dialable registry entry) has no V2 text: it gets no
                // hash, so every caller refuses it as "too few members" or "not the rung this chain gives" instead of throwing.
                record.RecordHash = CasterMembershipStore.FieldHoldingTheSeparator(record) == null ? CasterMembershipStore.ComputeRecordHash(record) : "";
                return record;
            }

            private CasterInfo CasterEntry(string address)
            {
                var v = Electors[address];
                return new CasterInfo
                {
                    Address = address,
                    PeerIP = NormalizedIp(v.IPAddress),
                    // The key the validator registered under, when it is the address's key; the casters fetch it otherwise.
                    PublicKey = NetworkValidator.BoundPublicKey(address, v.FrostPublicKey),
                };
            }
        }

        private static string NormalizedIp(string? ip) => (ip ?? "").Replace("::ffff:", "");

        /// <summary>A candidate must be somewhere: an address no node can dial, or that would break the signed payload, would only cost its rung.</summary>
        internal static bool IsDialable(string? ip) => System.Net.IPAddress.TryParse(NormalizedIp(ip), out _);

        private sealed record CachedAnchor(long Anchor, string? Hash, List<VBTCValidator> Active);
        private static volatile CachedAnchor? _anchorCache;

        /// <summary>
        /// The active set at an anchor, scanned once an epoch. The registry keeps one window of block summaries, and a scan this
        /// far below the tip evicts the tip's: every consensus read after it would read a thousand whole blocks again.
        /// </summary>
        private static List<VBTCValidator> ActiveAtAnchor(long anchor)
        {
            var hash = VrfSeed.BlockHashAt(anchor);
            var cached = _anchorCache;
            if (cached != null && cached.Anchor == anchor && cached.Hash == hash) return cached.Active;
            var active = VrfSeed.ActiveAt(anchor);
            if (!VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.IsReadingAside) _anchorCache = new CachedAnchor(anchor, hash, active);
            return active;
        }

        /// <summary>
        /// Everyone who could be an elector of an election anchored at <paramref name="anchor"/>: the validators active there
        /// and registered before it, as <see cref="BuildEpoch"/> starts from (it then keeps the bonded and aged, minus the
        /// committee). Null while this node's chain has not reached the anchor.
        /// </summary>
        internal static HashSet<string>? ElectorSupersetAt(long anchor)
        {
            if (anchor < 0 || (Globals.LastBlock?.Height ?? -1) < anchor || string.IsNullOrEmpty(VrfSeed.BlockHashAt(anchor))) return null;
            var superset = ActiveAtAnchor(anchor).Where(v => !string.IsNullOrEmpty(v.ValidatorAddress) && v.RegistrationBlockHeight < anchor)
                .Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            // From the seats' roles height an elector is a seat in force at the bond height, which lies between the anchor and
            // this node's tip: every seat of every set taken over that span may sign.
            var tip = Globals.LastBlock?.Height ?? -1;
            // From the set in force at the anchor, or from the first set when the anchor predates the seats.
            var first = anchor >= Globals.SeatPopulationHeight ? ValidatorSeats.ChangePointAtOrBelow(anchor) : Globals.SeatPopulationHeight;
            for (var cp = first; cp >= 0 && cp <= tip && Globals.SeatChangePointBlocks > 0; cp += Globals.SeatChangePointBlocks)
                if (cp + Globals.SeatChangePointBlocks >= Globals.SeatRolesHeight) // the set taken at cp is in force up to cp + the interval
                    superset.UnionWith(ValidatorSeats.SetAt(cp)?.Members ?? new List<string>());
            return superset;
        }

        private sealed record CachedEpoch(string Key, long At, ElectionEpoch Epoch);
        /// <summary>
        /// The epochs computed last, newest first. A node is asked for more than one at a tip: the election open there, the
        /// electorate it shows (a rounded height's), a caster's own reach set, and that of any block a record announced late may still
        /// be carried after (MembershipChain.CarryWindowBlocks of them). With fewer kept, asking for them in turn computed each again
        /// every time, from a row for every seat.
        /// </summary>
        private static volatile CachedEpoch[] _epochCache = Array.Empty<CachedEpoch>();
        private static readonly object _epochCacheLock = new();
        private const int EpochsKept = 4 + MembershipChain.CarryWindowBlocks;
        /// <summary>Held by the one that computes an epoch, so that those who ask for it meanwhile are given its answer.</summary>
        private static readonly object _epochComputing = new();
        /// <summary>The longest one of them waits: then it computes the epoch itself, so nothing ever stands still behind this lock.</summary>
        private const int EpochWaitMilliseconds = 1_000;
        /// <summary>Seconds a computed epoch is reused: a signing tick and every collected signature read it.</summary>
        private const long EpochCacheSeconds = 30;

        internal static void ClearCachesForTests()
        {
            _epochCache = Array.Empty<CachedEpoch>();
            _anchorCache = null;
            _carriedVerdicts.Clear();
            _ratifiedSeen.Clear();
            _ratifiedNoted.Clear();
            _reached = null;
            _electionsBegun.Clear();
            _toPassOn.Clear();
            _resetTaken = null;
            _startedUnsure = false;
            _firstRungSigned = null;
        }

        private static ElectionEpoch? BuildEpoch(string changeType, string epochHash, string? seed, long anchor, long bondHeight, HashSet<string> excluded)
        {
            if (string.IsNullOrEmpty(seed) || anchor < 0)
                return null;
            // With the state it is read from: a block is the tip before its state is applied, and seats and slashes are read as of the bond height.
            // The hash in one spelling: a record may give its letters in either case, and the electorate is the same.
            var (takenBack, applied) = (StateData.TimesTakenBack, StateData.StateAppliedThrough);
            var key = $"{changeType}|{epochHash?.ToLowerInvariant()}|{seed}|{anchor}|{bondHeight}|{CasterMembershipStore.ComputeCasterSetHash(excluded)}|{takenBack}|{Math.Min(applied, bondHeight)}";
            if (KeptEpoch(key) is { } kept) return kept.SpelledAs(epochHash!);
            var alone = !VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.IsReadingAside && Monitor.TryEnter(_epochComputing, EpochWaitMilliseconds); // nothing read aside is kept
            try
            {
                return KeptEpoch(key)?.SpelledAs(epochHash!) ?? ComputeEpoch(key, changeType, epochHash!, seed, anchor, bondHeight, excluded);
            }
            finally { if (alone) Monitor.Exit(_epochComputing); }
        }

        private static ElectionEpoch? KeptEpoch(string key)
        {
            var now = TimeUtil.GetTime();
            return Array.Find(_epochCache, e => e.Key == key && now - e.At < EpochCacheSeconds)?.Epoch;
        }

        private static ElectionEpoch ComputeEpoch(string key, string changeType, string epochHash, string seed, long anchor, long bondHeight, HashSet<string> excluded)
        {
            var now = TimeUtil.GetTime();
            // The IP and key as of the bond height, for one that is still heartbeating; as of the anchor otherwise.
            var latest = VrfSeed.ActiveAt(bondHeight).Where(v => !string.IsNullOrEmpty(v.ValidatorAddress))
                .GroupBy(v => v.ValidatorAddress, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var electors = new Dictionary<string, VBTCValidator>(StringComparer.Ordinal);
            if (bondHeight >= Globals.SeatRolesHeight)
            {
                // From the seats' roles height the electors are the seats in force at the bond height, less the committee:
                // bonded, aged 30 days, public, and not decided by whose heartbeats were mined. A seat's IP and key come
                // from the registry where it has them; one with none can still ratify, and is never ranked as a candidate.
                // From SeatRollCallHeight one the registry has none for, or only an older one, has the last address it announced
                // before the set was taken: the committee chooses whose heartbeats blocks carry, and with those of the other
                // seats left out only its own were candidates to succeed it.
                var atAnchor = ActiveAtAnchor(anchor).Where(v => !string.IsNullOrEmpty(v.ValidatorAddress))
                    .GroupBy(v => v.ValidatorAddress, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                var set = ValidatorSeats.SetInForceAt(bondHeight);
                var kept = bondHeight >= Globals.SeatRollCallHeight ? set?.MemberAddresses : null;
                for (var i = 0; i < (set?.Members.Count ?? 0); i++)
                {
                    var seat = set!.Members[i];
                    if (excluded.Contains(seat) || SlashedBy(seat, bondHeight)) continue;
                    var ip = (kept != null && i < kept.Count ? kept[i] : null) ?? "";      // the store reads an empty text back as null
                    // The epoch is consensus (its ranking and the record built from it are the same on every node), so a
                    // seat's address comes from the chain's registry only. A seat with none is never ranked; the service still
                    // asks it for its signature at the address this node's directory holds (VreeService.ContactIp).
                    electors[seat] = latest.TryGetValue(seat, out var current) && !string.IsNullOrEmpty(current.IPAddress) ? current
                        : atAnchor.TryGetValue(seat, out var then) && !string.IsNullOrEmpty(then.IPAddress)
                            && (ip.Length == 0 || ip == then.IPAddress || anchor >= set.ChangePointHeight) ? then
                        : new VBTCValidator { ValidatorAddress = seat, IPAddress = ip };
                }
            }
            else
            {
                foreach (var v in ActiveAtAnchor(anchor))
                {
                    if (string.IsNullOrEmpty(v.ValidatorAddress) || v.RegistrationBlockHeight >= anchor || excluded.Contains(v.ValidatorAddress))
                        continue;
                    if (!ElectorEligible(v.ValidatorAddress, bondHeight) || SlashedBy(v.ValidatorAddress, bondHeight))
                        continue;
                    electors[v.ValidatorAddress] = latest.TryGetValue(v.ValidatorAddress, out var current) && !string.IsNullOrEmpty(current.IPAddress) ? current : v;
                }
            }
            var epoch = new ElectionEpoch
            {
                ChangeType = changeType, EpochHash = epochHash, Seed = seed!, Anchor = anchor, BondHeight = bondHeight, Excluded = excluded, Electors = electors,
                Ranked = Ranked(seed!, electors.Where(e => IsDialable(e.Value.IPAddress)).Select(e => e.Key)),
            };
            if (!VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.IsReadingAside)
                lock (_epochCacheLock)
                    _epochCache = _epochCache.Where(e => e.Key != key).Prepend(new CachedEpoch(key, now, epoch)).Take(EpochsKept).ToArray();
            return epoch;
        }

        /// <summary>E: the election for a stall at <paramref name="stallHeight"/>. Null when the record era or the VRF epochs have not started.</summary>
        /// <param name="committee">The committee the election replaces, when the caller has it from the chain; this node's
        /// records otherwise.</param>
        public static ElectionEpoch? EpochForStall(long stallHeight, string stallHash, HashSet<string>? committee = null)
        {
            if (!VrfSeed.Active(stallHeight))
                return null;
            committee ??= CasterMembershipStore.GetCommitteeForHeight(stallHeight);
            if (committee == null)
                return null;
            var anchor = VrfSeed.AnchorHeight(stallHeight);
            // From the draw's gate the seed is a Bitcoin block's, fixed an epoch ahead (CommitteeSeed.EmergencyFor): the
            // committee chooses which block at the anchor is certified, so the anchor's own material was its to choose among.
            return BuildEpoch(EmergencyElectionChangeType, stallHash, CommitteeSeed.EmergencyFor(stallHeight) ?? VrfSeed.SeedMaterialAt(anchor), anchor, stallHeight, committee);
        }

        /// <summary>Where a drawn term's rotation takes its seed from (<see cref="RotationSeed"/>).</summary>
        public enum RotationSeedSource { None, Bitcoin, Emergency, Anchor }

        /// <summary>
        /// The seed a drawn term's rotation draws with, and where it came from. The term's own seed is a Bitcoin block's fixed
        /// before the term (CommitteeSeed.For). Bitcoin's attested tip moves only with a vault event or a quiet report of
        /// BtcAttestRules.QuietBlocks blocks, so on a chain with no vault events that seed is often not ready in time. From
        /// Globals.TrustModelRepairHeight (judged at the block the rotation opens at) the rotation then draws as the emergency
        /// election does: the emergency seed of that block's VRF epoch, a Bitcoin block's fixed an epoch ahead, else the VFX
        /// anchor material. Those are the seeds the chain reached anyway once the term lapsed into the emergency election;
        /// only the stall is gone. Below that height, no term seed is no rotation (None).
        /// </summary>
        public static (string? Seed, RotationSeedSource Source) RotationSeed(CasterMembershipRecord term) => RotationSeedAt(term.LapseHeight);

        /// <summary>
        /// <see cref="RotationSeed"/> for the drawn term that lapses at <paramref name="lapseHeight"/>, from chain state alone:
        /// the term's seed row, the emergency seed of the opening block's VRF epoch, the anchor material. Decided once the
        /// block the rotation opens at (lapse - Globals.CommitteeSeedDeadlineBlocks) is in the chain.
        /// </summary>
        public static (string? Seed, RotationSeedSource Source) RotationSeedAt(long lapseHeight, LiteDB.LiteDatabase? db = null)
        {
            if (CommitteeSeed.For(lapseHeight, db) is { } bitcoin) return (bitcoin, RotationSeedSource.Bitcoin);
            var opensAt = lapseHeight - Globals.CommitteeSeedDeadlineBlocks;
            if (opensAt < Globals.TrustModelRepairHeight) return (null, RotationSeedSource.None);
            if (CommitteeSeed.EmergencyFor(opensAt, db) is { } emergency) return (emergency, RotationSeedSource.Emergency);
            return VrfSeed.SeedMaterialAt(VrfSeed.AnchorHeight(opensAt)) is { } anchor ? (anchor, RotationSeedSource.Anchor) : (null, RotationSeedSource.None);
        }

        /// <summary>
        /// The drawn terms' rotations as seen from <paramref name="tip"/> (null before the drawn committees): the last one whose
        /// seed is decided and its source, the next one's lapse, and how many decided rotations in a row, newest first, drew
        /// without their Bitcoin seed. A run of them means the attested Bitcoin tip is not moving in time: no vault events,
        /// or reports held back.
        /// </summary>
        public static RotationSeedReadout? RotationSeeds(long tip, LiteDB.LiteDatabase? db = null)
        {
            var next = tip + 1;
            var step = Globals.SeatChangePointBlocks;
            if (next < Globals.DrawnCommitteeHeight || !ValidatorSeats.Active(next) || step <= 0) return null;
            var firstLapse = ValidatorSeats.ChangePointAtOrBelow(Math.Max(Globals.DrawnCommitteeHeight, Globals.SeatPopulationHeight)) + step;
            var lastLapse = ValidatorSeats.ChangePointAtOrBelow(tip + Globals.CommitteeSeedDeadlineBlocks);
            var readout = new RotationSeedReadout { NextLapseHeight = Math.Max(firstLapse, lastLapse + step) };
            if (lastLapse < firstLapse) return readout;
            readout.LastLapseHeight = lastLapse;
            readout.LastSource = RotationSeedAt(lastLapse, db).Source.ToString();
            // Only whether each term had its Bitcoin seed: one row read a term, no block read for the fallback's material.
            for (var lapse = lastLapse; lapse >= firstLapse && readout.MissedBitcoinInARow < MaxMissedCounted; lapse -= step)
            {
                if (CommitteeSeed.For(lapse, db) != null) break;
                readout.MissedBitcoinInARow++;
            }
            return readout;
        }

        /// <summary>How far back <see cref="RotationSeeds"/> counts rotations without their Bitcoin seed.</summary>
        public const int MaxMissedCounted = 1_000;

        public sealed class RotationSeedReadout
        {
            /// <summary>The lapse of the last drawn term whose rotation seed is decided (its rotation has opened), or null.</summary>
            public long? LastLapseHeight { get; set; }
            /// <summary>Where that rotation's seed came from: Bitcoin, Emergency, Anchor, or None (no seed: no rotation).</summary>
            public string? LastSource { get; set; }
            /// <summary>The lapse of the next drawn term, whose rotation seed is not decided yet.</summary>
            public long NextLapseHeight { get; set; }
            /// <summary>Decided rotations in a row, newest first, that drew without their Bitcoin seed (at most MaxMissedCounted).</summary>
            public int MissedBitcoinInARow { get; set; }
        }

        /// <summary>E': the rotation ending the term <paramref name="term"/> started, replacing the committee of <paramref name="current"/>.</summary>
        public static ElectionEpoch? EpochForRotation(CasterMembershipRecord term, CasterMembershipRecord current)
        {
            if (term.ChangeType == DrawnTermChangeType)
            {
                // A drawn term: the next committee is drawn from the seats in force at the term's end, with the seed fixed
                // from a Bitcoin block before it (CommitteeSeed), less the outgoing committee. With no term seed it draws as
                // the emergency election would (RotationSeed); below the repair height no seed meant no rotation, and the
                // term lapsed into the emergency election.
                var seed = RotationSeed(term).Seed;
                var opensAt = RotationOpensAt(term);
                var opensHash = RotationEpochHash(term, VrfSeed.BlockHashAt);
                if (seed == null || string.IsNullOrEmpty(opensHash))
                    return null;
                var outgoing = current.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
                // Read at the block the rotation opens at, already in every signer's chain: a read at the lapse, still ahead,
                // would change as the window's blocks arrive (a heartbeat in them could rank a seat) and the same rotation
                // would give another committee mid-signing. The seats in force there are the ones in force at the lapse.
                return BuildEpoch(ScheduledRotationChangeType, opensHash!, seed, VrfSeed.AnchorHeight(opensAt), opensAt, outgoing);
            }
            if (term.ChangeType != EmergencyElectionChangeType || term.LapseHeight <= 0)
                return null;
            var stall = term.EffectiveFromHeight - 1;
            if (!VrfSeed.Active(term.LapseHeight))
                return null;
            var lapseHash = VrfSeed.BlockHashAt(term.LapseHeight);
            if (string.IsNullOrEmpty(lapseHash))
                return null;
            var seedHeight = Math.Max(0, VrfSeed.AnchorHeight(stall) - Globals.VrfEpochBlocks);
            var interimSet = current.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            return BuildEpoch(ScheduledRotationChangeType, lapseHash!, VrfSeed.SeedMaterialAt(seedHeight), VrfSeed.AnchorHeight(term.LapseHeight), term.LapseHeight, interimSet);
        }

        /// <summary>
        /// The election record whose term governs <paramref name="record"/>, or null. A term is the chain's, not one record's:
        /// an elected committee's ordinary rotations and holds stay under it. Otherwise one ordinary demotion, which has no
        /// lapse of its own, would end the term limit for a captured committee. A rotation or a seed reset ends the term.
        /// </summary>
        /// <remarks>
        /// From Globals.DrawnCommitteeHeight every committee has a term (<see cref="DrawnTermChangeType"/>): from the record
        /// that started it (an election, a rotation, a seed reset, the genesis), or from the gate when it started earlier, to
        /// the next seat change point. An elected committee whose own term ended below the gate keeps that term.
        /// </remarks>
        public static CasterMembershipRecord? TermOf(CasterMembershipRecord? record, Func<long, CasterMembershipRecord?> bySeq)
        {
            CasterMembershipRecord? oldest = null;
            for (var r = record; r != null; r = bySeq(r.RecordSeq - 1))
            {
                if (r.ChangeType == EmergencyElectionChangeType)
                    return r.LapseHeight > 0 && r.LapseHeight < Globals.DrawnCommitteeHeight ? r : DrawnTerm(r) ?? (r.LapseHeight > 0 ? r : null);
                if (r.ChangeType is ScheduledRotationChangeType or CasterMembershipStore.BootstrapResetChangeType or "Genesis") return DrawnTerm(r);
                oldest = r;
            }
            // The record that started the term is not held (a pruned store): from the gate the term is counted from the
            // oldest record held, so a committee is never without one.
            return oldest != null ? DrawnTerm(oldest) : null;
        }

        /// <summary>The first block of the term of the committee that made the block at <paramref name="height"/> (<see cref="TermOf"/>), or null when it has none.</summary>
        internal static long? TermStartAt(long height) =>
            TermOf(CasterMembershipStore.GetForHeight(height), MembershipChain.ActiveAt(height) ? MembershipChain.BySeqAt(height) : CasterMembershipStore.GetBySeq)?.EffectiveFromHeight;

        /// <summary>
        /// The record governing <paramref name="height"/>: the newest at or below <paramref name="head"/> in effect there. An
        /// election ratified but not yet in effect is not it: the committee stalled at the tip is the one below.
        /// </summary>
        private static CasterMembershipRecord? GoverningAt(CasterMembershipRecord? head, long height, Func<long, CasterMembershipRecord?> bySeq)
        {
            var r = head;
            for (var hops = 0; r != null && r.EffectiveFromHeight > height && hops < 64; hops++) r = bySeq(r.RecordSeq - 1);
            return r;
        }

        /// <summary>The drawn term a committee started by <paramref name="start"/> serves, or null below the gate.</summary>
        private static CasterMembershipRecord? DrawnTerm(CasterMembershipRecord start)
        {
            if (Globals.DrawnCommitteeHeight == long.MaxValue) return null;
            var from = Math.Max(start.EffectiveFromHeight, Globals.DrawnCommitteeHeight);
            if (!ValidatorSeats.Active(from) || Globals.SeatChangePointBlocks <= 0) return null;
            return new CasterMembershipRecord
            {
                ChangeType = DrawnTermChangeType, RecordSeq = start.RecordSeq, EffectiveFromHeight = from,
                LapseHeight = ValidatorSeats.ChangePointAtOrBelow(from) + Globals.SeatChangePointBlocks,
            };
        }

        // ── Fills from the draw (Globals.DrawnCommitteeHeight) ──────────────────────────────────────

        /// <summary>
        /// The records of a drawn term up to <paramref name="prev"/>, oldest first: the record in force when the term began
        /// (for the first term from the gate, the one in force at the gate, so no change from before it counts against the
        /// term) and every change since. Null when the history cannot be read whole: records advance a height each, so a
        /// term holds at most a change point's worth, and a longer or broken walk is refused rather than cut short.
        /// </summary>
        private static List<CasterMembershipRecord>? TermRecords(CasterMembershipRecord term, CasterMembershipRecord prev, Func<long, CasterMembershipRecord?> bySeq)
        {
            var list = new List<CasterMembershipRecord>();
            var cap = Math.Max(1L, Globals.SeatChangePointBlocks) + 2;
            for (var r = prev; ; r = bySeq(r.RecordSeq - 1))
            {
                if (r == null || list.Count > cap) return null;
                list.Add(r);
                if (r.EffectiveFromHeight <= term.EffectiveFromHeight || r.RecordSeq <= term.RecordSeq) break;
            }
            list.Reverse();
            return list;
        }

        /// <summary>
        /// Pure: the order a drawn term's vacant seats are filled in: the seats in force at the term's start, ranked by the
        /// seed of the change point it started under, or, for a term no seed drew (an emergency election's, the first after
        /// the gate), by the hash of the record that started it. The committee chooses neither.
        /// </summary>
        public static List<string>? FillOrder(CasterMembershipRecord term, CasterMembershipRecord start)
        {
            // The first drawn term starts at the gate; when that is the seats' first change point no set is in force there (the
            // set it takes governs the blocks after it), and the term would have no fill order at all. From
            // Globals.TrustModelRepairHeight (the term's start) it reads the first set there, as finality's first link does.
            var seats = (term.EffectiveFromHeight >= Globals.TrustModelRepairHeight
                ? ValidatorSeats.SetForCheckpoint(term.EffectiveFromHeight)
                : ValidatorSeats.SetInForceAt(term.EffectiveFromHeight))?.Members;
            if (seats == null) return null;
            var seed = CommitteeSeed.For(ValidatorSeats.ChangePointAtOrBelow(term.EffectiveFromHeight))
                ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("VFX_COMMITTEE_FILL_V1|" + start.RecordHash))).ToLowerInvariant();
            return Ranked(seed, seats);
        }

        /// <summary>
        /// The only address a record extending <paramref name="prev"/> may add in a drawn term: the first in the term's fill
        /// order that has not sat on the committee this term. Null outside a drawn term, or when nobody is left.
        /// </summary>
        public static string? NextFill(CasterMembershipRecord prev, Func<long, CasterMembershipRecord?> bySeq)
        {
            if (TermOf(prev, bySeq) is not { ChangeType: DrawnTermChangeType } term) return null;
            var records = TermRecords(term, prev, bySeq);
            if (records == null || records.Count == 0 || FillOrder(term, records[0]) is not { } order) return null;
            var sat = records.SelectMany(r => r.Casters ?? new List<CasterInfo>()).Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            return order.FirstOrDefault(a => !sat.Contains(a));
        }

        /// <summary>
        /// Why an ordinary record may not extend <paramref name="prev"/> in a drawn term, or null. It may add one member at
        /// most, and only <see cref="NextFill"/>; and the term's records together may take out at most the members the
        /// committee can lose and still reach its quorum (two of five), so a majority cannot work its way down the draw
        /// order to members it prefers. Past that a seat stays empty until the next term or an election.
        /// </summary>
        internal static string? DrawRefusal(CasterMembershipRecord prev, CasterMembershipRecord candidate, Func<long, CasterMembershipRecord?> bySeq)
        {
            if (candidate.EffectiveFromHeight < Globals.DrawnCommitteeHeight) return null;
            if (TermOf(prev, bySeq) is not { ChangeType: DrawnTermChangeType } term) return null;
            var before = prev.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            var after = (candidate.Casters ?? new List<CasterInfo>()).Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            var added = after.Except(before).ToList();
            if (added.Count > 1) return $"a drawn committee fills one seat at a time, and this record adds {added.Count}";
            if (added.Count == 1)
            {
                var next = NextFill(prev, bySeq);
                if (!string.Equals(added[0], next, StringComparison.Ordinal))
                    return $"a seat in a drawn term is filled by the next address in its draw order ({next ?? "none is left"}), not {added[0]}";
            }
            var removed = before.Except(after).Count();
            if (removed == 0) return null;
            var records = TermRecords(term, prev, bySeq);
            if (records == null) return "this term's membership history cannot be read whole here";
            var taken = 0;
            for (var i = 1; i < records.Count; i++)
                taken += records[i - 1].Casters.Select(c => c.Address).Except(records[i].Casters.Select(c => c.Address)).Count();
            var startSize = records.Count > 0 ? records[0].Casters.Count : before.Count;
            var cap = startSize - (startSize / 2 + 1);
            return taken + removed > cap
                ? $"a drawn term takes out at most {cap} member(s); this one has taken {taken} and this record takes {removed} more"
                : null;
        }

        /// <summary>
        /// The block a term's rotation is for and from which it may be signed: the lapse for an elected committee's term; for a
        /// drawn term the block its seed is fixed at, Globals.CommitteeSeedDeadlineBlocks before the lapse, so the seats have
        /// that long to ratify the next committee before the handover instead of the handover alone.
        /// </summary>
        public static long RotationOpensAt(CasterMembershipRecord term) =>
            term.ChangeType == DrawnTermChangeType ? term.LapseHeight - Globals.CommitteeSeedDeadlineBlocks : term.LapseHeight;

        /// <summary>
        /// The epoch hash a term's rotation is signed under: the lapse block's hash for an elected committee's term; for a
        /// drawn term, a hash derived from its opening block's, never any block's own. An emergency election for a stall at
        /// that very block is signed under the block's hash, and an elector's signing record keys a signature by epoch hash
        /// and rung: with one hash for both, a validator that signed the rotation could not sign the emergency.
        /// </summary>
        public static string? RotationEpochHash(CasterMembershipRecord term, Func<long, string?> hashAt)
        {
            var at = hashAt(RotationOpensAt(term));
            return term.ChangeType != DrawnTermChangeType || string.IsNullOrEmpty(at) ? at : DrawnRotationHash(at);
        }

        private static string DrawnRotationHash(string opensHash) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("VFX_DRAWN_ROTATION|" + opensHash.ToLowerInvariant()))).ToLowerInvariant();

        /// <summary>
        /// Whether <paramref name="epochHash"/> is one this chain gives an election for its block at <paramref name="height"/> (<see cref="ElectionEpoch.BondHeight"/>):
        /// an emergency election's, for a stall there, or a rotation's that opens there (<see cref="RotationEpochHash"/>).
        /// </summary>
        internal static bool IsForThisChainsBlock(string epochHash, long height) =>
            HashAt(height) is { Length: > 0 } at && (ConsensusMessageFormatter.NormalizeHash(at) == epochHash || ConsensusMessageFormatter.NormalizeHash(DrawnRotationHash(at)) == epochHash);

        /// <summary>The reach set of a caster: the eligible set minus its own committee, as of its tip.</summary>
        public static ElectionEpoch? ReachSetFor(long tipHeight, string tipHash, HashSet<string> committee)
        {
            if (!VrfSeed.Active(tipHeight))
                return null;
            var anchor = VrfSeed.AnchorHeight(tipHeight);
            // From the seats' roles height the electors are the seats in force at the tip: the same set an election at this
            // tip would use, not one rounded back to before a change point (the rounding only kept bond ages steady).
            var bondHeight = tipHeight >= Globals.SeatRolesHeight ? tipHeight : tipHeight - tipHeight % 100;
            return BuildEpoch("Reach", "", VrfSeed.SeedMaterialAt(anchor), anchor, bondHeight, committee);
        }

        // ── What is open at this node's tip ─────────────────────────────────────────────────────

        /// <summary>The election open at a node's tip, and on what clock.</summary>
        public sealed class ElectionView
        {
            public ElectionEpoch Epoch { get; init; } = null!;
            /// <summary>The record every rung of this election succeeds.</summary>
            public CasterMembershipRecord Prev { get; init; } = null!;
            public long TipHeight { get; init; }
            public string TipHash { get; init; } = "";
            public long TipAgeSeconds { get; init; }
            /// <summary>The rung open now by this node's clock: the stall counted from when it took the tip.</summary>
            public int ClockRung { get; init; }
            /// <summary>
            /// The rung open now by the tip's own age, the highest any node can honestly be on. A signer accepts rungs up to one
            /// above it: its own clock would shut out every rung once it took the tip two minutes later than the collectors did,
            /// and that offset never shrinks, so a third of the electors a block behind at the stall would have ended the election.
            /// </summary>
            public int TimestampRung { get; init; }
            /// <summary>A rotation's rung 0 opens at the lapse and needs no stall.</summary>
            public bool IsRotation => Epoch.ChangeType == ScheduledRotationChangeType;
            /// <summary>The height the term ends, for a rotation.</summary>
            public long LapseHeight { get; init; }
            /// <summary>The block a rotation is for, and the first tip it may be signed at (<see cref="RotationOpensAt"/>).</summary>
            public long OpensAt { get; init; }
            /// <summary>
            /// The committee this emergency election would replace is past its term (<see cref="Lapsed"/>): its certificates no
            /// longer count however reachable it is, so the election needs no unreachable committee (rule 3).
            /// </summary>
            public bool GoverningLapsed { get; init; }

            public long EffectiveFor(int rung) => IsRotation && rung == 0 ? LapseHeight + HandoverBlocks : TipHeight + 1;

            /// <summary>Why rung <paramref name="rung"/> cannot exist at this tip, or null.</summary>
            public string? RungClosed(int rung)
            {
                if (rung < 0) return "no such rung";
                if (IsRotation && rung == 0 && TipHeight >= LapseHeight + HandoverBlocks) return "rung 0 of the rotation would take effect at or below the tip";
                if (IsRotation && rung > 0 && TipHeight < LapseHeight) return "a rotation's later rungs open at the lapse";
                if ((!IsRotation || rung > 0) && TipAgeSeconds < ElectSeconds) return $"tip is only {TipAgeSeconds}s old";
                return null;
            }

            public CasterMembershipRecord Build(int rung, IReadOnlyList<string>? replaced = null) => Epoch.Build(Prev, rung, EffectiveFor(rung), replaced);

            /// <summary>How long rung <paramref name="rung"/> has been open by this node's stall clock (<see cref="ClockRungAt"/>).</summary>
            public long SecondsOpen(int rung) => TipAgeSeconds - (ElectSeconds + RungSeconds * (IsRotation ? rung - 1L : rung));

            /// <summary>Whether rung <paramref name="rung"/> of this election is under scheme 2.</summary>
            public bool ReplacesUnreachable(int rung) => VreeElection.ReplacesUnreachable(EffectiveFor(Math.Max(rung, 0)));

            /// <summary>The one that collects rung <paramref name="rung"/> (<see cref="VreeElection.CollectorOf"/>), or null where the rung is one record only, the same for whoever asks.</summary>
            public string? CollectorOf(int rung) => ReplacesUnreachable(rung) ? VreeElection.CollectorOf(Epoch.Ranked, rung) : null;
        }

        /// <summary>The rung open at a tip age. A rotation's rung 0 is open from the lapse; its later rungs start on the stall clock, one up.</summary>
        public static int ClockRungAt(long tipAgeSeconds, bool rotation)
        {
            if (tipAgeSeconds < ElectSeconds) return 0;
            var rung = (int)Math.Min((tipAgeSeconds - ElectSeconds) / RungSeconds, int.MaxValue - 1);
            return rotation ? rung + 1 : rung;
        }

        /// <summary>
        /// The election open at this tip: the rotation from an elected committee's lapse (a drawn one's: from the block it opens at), otherwise an emergency once the
        /// tip is stale. Rungs of one election are siblings: they all succeed the record below any rung already installed.
        /// </summary>
        public static ElectionView? ViewAt(CasterMembershipRecord? head, long tipHeight, string? tipHash, long tipAgeSeconds, Func<long, CasterMembershipRecord?> bySeq, long tipTimestampAgeSeconds = -1)
        {
            if (head == null || tipHeight <= 0 || string.IsNullOrEmpty(tipHash))
                return null;
            if (tipTimestampAgeSeconds < tipAgeSeconds) tipTimestampAgeSeconds = tipAgeSeconds;

            // A rotation not in force yet leaves the record below it governing: its later rungs are its siblings.
            var governing = head.ChangeType == ScheduledRotationChangeType && head.EffectiveFromHeight > tipHeight ? bySeq(head.RecordSeq - 1) : head;
            var term = TermOf(governing, bySeq);
            // A drawn term's rotation is signed from its seed's block, a deadline before the lapse; a stall in that window is
            // an emergency (its later rungs, taking effect at the tip, would come before the lapse no block could carry).
            var stalledBeforeLapse = term?.ChangeType == DrawnTermChangeType && tipHeight < term.LapseHeight && tipAgeSeconds >= ElectSeconds;
            // A committee that such an emergency elected gets no rotation of its own at that lapse. It would be for the same opening block as the one of the committee
            // before it, which the electors have signed, and an elector signs one record for a block and rung: it could never be ratified. Its term lapses into an emergency.
            var electedWhileOpen = term?.ChangeType == DrawnTermChangeType && term.EffectiveFromHeight > RotationOpensAt(term);
            if (term != null && tipHeight >= RotationOpensAt(term) && !stalledBeforeLapse && !electedWhileOpen)
            {
                var rotation = EpochForRotation(term, governing!);
                if (rotation != null)
                    return new ElectionView
                    {
                        Epoch = rotation, Prev = governing!, TipHeight = tipHeight, TipHash = tipHash!, TipAgeSeconds = tipAgeSeconds, LapseHeight = term.LapseHeight,
                        OpensAt = RotationOpensAt(term),
                        ClockRung = ClockRungAt(tipAgeSeconds, rotation: true), TimestampRung = ClockRungAt(tipTimestampAgeSeconds, rotation: true),
                    };
                // A drawn term with no seed has no rotation: it lapses into the emergency election below.
                if (term!.ChangeType != DrawnTermChangeType) return null;
            }

            if (tipAgeSeconds < ElectSeconds)
                return null;
            var epoch = EpochForStall(tipHeight, tipHash!);
            if (epoch == null) return null;
            // Rung r+1 of this stall is a sibling of rung r, and outranks a seed reset of this stall (the reset's sibling too).
            var prev = head.EffectiveFromHeight > tipHeight && (head.ChangeType == CasterMembershipStore.BootstrapResetChangeType
                       || (head.ChangeType == EmergencyElectionChangeType && string.Equals(head.EpochHash, tipHash, StringComparison.OrdinalIgnoreCase)))
                ? bySeq(head.RecordSeq - 1) : head;
            if (prev == null) return null;
            return new ElectionView
            {
                Epoch = epoch, Prev = prev, TipHeight = tipHeight, TipHash = tipHash!, TipAgeSeconds = tipAgeSeconds,
                GoverningLapsed = Lapsed(GoverningAt(head, tipHeight, bySeq), tipHeight + 1, bySeq),
                ClockRung = ClockRungAt(tipAgeSeconds, rotation: false), TimestampRung = ClockRungAt(tipTimestampAgeSeconds, rotation: false),
            };
        }

        // ── Signing rules ───────────────────────────────────────────────────────────────────────

        /// <summary>What a validator knows when it decides whether to sign. Everything but the view comes from its own state.</summary>
        public sealed class SignFacts
        {
            /// <summary>This validator's address is in the electorate.</summary>
            public bool IsElector { get; init; }
            /// <summary>A block above its tip, or another block at it, was seen with a certificate that verifies.</summary>
            public bool VerifiedEvidenceAgainstTip { get; init; }
            /// <summary>Its own fresh probe found fewer than a quorum of the committee casting at the tip.</summary>
            public bool CommitteeUnreachable { get; init; }
            /// <summary>The probe of the committee and the pull of the record ran for this tip.</summary>
            public bool SurveyFresh { get; init; }
            public bool HoldActive { get; init; }
            /// <summary>It saw a ratified rung for this election within <see cref="RatifiedHoldSeconds"/>.</summary>
            public bool RatifiedHold { get; init; }
            /// <summary>The candidates its own fresh probe found down at the tip (<see cref="DownAmong"/>).</summary>
            public HashSet<string> Down { get; init; } = new(StringComparer.Ordinal);
            /// <summary>This node holds the proof that the committee keeps finality votes out of blocks (Finality.CommitteeCensorsVotes).</summary>
            public bool FinalityCensored { get; init; }
            /// <summary>The electors ended this committee's term (TermEnd): it is replaced where the chain stalls, reachable or not, and a hold it signed does not put that off.</summary>
            public bool TermEnded { get; init; }
        }

        /// <summary>
        /// Why a validator may not sign rung <paramref name="rung"/> of the election in view, passing over
        /// <paramref name="replaced"/> (scheme 2), or null. Each rule answers for itself.
        /// </summary>
        /// <param name="reported">Two thirds of the electors reported just now that they found all of <paramref name="replaced"/> down (VreeService.IsReported).</param>
        public static string? SignRefusal(ElectionView view, int rung, SignFacts facts, IReadOnlyList<string>? replaced = null, bool reported = false)
        {
            if (!Active(view.EffectiveFor(Math.Max(rung, 0))))
                return "election not active at this height";
            if (view.Epoch.Dark)
                return $"electorate of {view.Epoch.Electors.Count} is below {MinElectors}";
            if (!facts.IsElector)
                return "this validator is not an elector";
            if (view.RungClosed(rung) is { } closed)
                return $"rule 1: {closed}";
            if (!facts.SurveyFresh)
                return "rule 8: survey of the network is not fresh yet";
            // Rules 2 and 3 take the committee's word, so they count for a limited time.
            var word = view.TipAgeSeconds < CommitteeWordSeconds;
            if (word && facts.VerifiedEvidenceAgainstTip)
                return "rule 2: a certified block above or beside this tip was verified";
            if (word && !view.IsRotation && !facts.CommitteeUnreachable && !view.GoverningLapsed && !facts.FinalityCensored && !facts.TermEnded)
                return "rule 3: the committee is reachable";
            if (facts.HoldActive)
                return "rule 4: a maintenance hold is active";
            // Rung 0 opens by this node's own clock (rule 1, above); which rungs are open is read from the tip's age, which every
            // node reads alike. A rung below the open one is still collecting, and harmless to sign: the lower rung wins a fork.
            if (rung > view.TimestampRung + 1)
                return $"rule 6: rung {rung} is above the rung open by the tip's age ({view.TimestampRung})";
            if (facts.RatifiedHold)
                return "rule 7: a ratified rung was seen within the hold";
            // Scheme 2: a member is passed over only when this validator's own probe found it down, or two thirds of the electors
            // reported just now that theirs found it down and all others the rung replaces. Electors that withhold
            // their signatures on a rung whose members answer cannot have it replaced: they need the honest electors for that.
            // By its own probe alone, a member that answers some electors and not others had each list refused by somebody,
            // while those that said they found it down signed nothing.
            if (view.ReplacesUnreachable(rung))
            {
                if (ReplacedRefusal(view.Epoch.Ranked, rung, replaced) is { } shape)
                    return $"rule 9: {shape}";
                foreach (var a in replaced ?? Array.Empty<string>())
                    if (!reported && !facts.Down.Contains(a))
                        return $"rule 9: {a} was not found down by this validator's probe at the tip";
            }
            return null;
        }

        /// <summary>
        /// Whether a validator reports for a rung whom its probe found down (VreeService.OwnReport): with a probe of the moment, also while its own clock or the committee's word keep it from
        /// signing. That is for each elector that signs, and one that started late would be missing among the reports. So would one that waits for a ratified five to begin, and whom that five
        /// answers, its members choose. Not in a hold: what happens in there is not to count right after it.
        /// </summary>
        public static bool MayReport(ElectionView view, int rung, SignFacts facts) =>
            view.ReplacesUnreachable(rung) && Active(view.EffectiveFor(rung)) && !view.Epoch.Dark && facts.IsElector && facts.SurveyFresh && !facts.HoldActive
            && rung <= view.TimestampRung + 1;

        /// <summary>
        /// Pure: rule 3 from a sweep of Health. Reachable means answering, casting and at the tip: a hung round loop still answers
        /// HTTP. A member in <paramref name="departed"/> (slashed or exited as of the block after the tip, from
        /// Globals.SlashBurnHeight) is unreachable whatever it answers: it keeps its node up and reports casting, and would
        /// otherwise keep the election from ever starting. The quorum stays the whole record's.
        /// </summary>
        public static bool CommitteeUnreachable(IEnumerable<NetworkStallSurvey.Node> known, IEnumerable<NetworkStallSurvey.Reply> replies, long tipHeight, int quorum,
            IReadOnlySet<string>? departed = null)
        {
            var committee = known.Where(k => k.IsCommittee && !(departed?.Contains(k.Address) ?? false)).Select(k => k.Ip).ToHashSet(StringComparer.Ordinal);
            var casting = replies.Where(r => committee.Contains(r.Ip) && r.Casting && r.Height == tipHeight)
                .Select(r => r.Ip).Distinct(StringComparer.Ordinal).Count();
            return casting < quorum;
        }

        // ── Maintenance hold ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Whether a hold keeps this node from signing. It runs on this node's clock against the timestamp of the block
        /// before its effective height (the tip, when the chain stopped first). Of the holds issued at a stalled tip only
        /// the first counts, and each is capped at <see cref="MaxHoldSeconds"/>, so a live committee cannot chain them past that.
        /// That block counts as no newer than <paramref name="tipTimestamp"/>: made anew since the chain stopped, it begins no hold again.
        /// </summary>
        public static bool HoldActive(IEnumerable<CasterMembershipRecord> records, long tipHeight, long tipTimestamp, long nowUnix, Func<long, long?> timeAt)
        {
            var holds = records.Where(IsHoldRecord).OrderBy(r => r.RecordSeq).ToList();
            var firstAtTip = holds.FirstOrDefault(h => h.EffectiveFromHeight - 1 >= tipHeight);
            foreach (var hold in holds)
            {
                var anchor = hold.EffectiveFromHeight - 1;
                if (anchor >= tipHeight && !ReferenceEquals(hold, firstAtTip))
                    continue;
                var anchorTime = anchor >= tipHeight ? tipTimestamp : timeAt(anchor) is long at ? Math.Min(at, tipTimestamp) : (long?)null;
                if (anchorTime != null && nowUnix - anchorTime < Math.Min(hold.HoldSeconds, MaxHoldSeconds))
                    return true;
            }
            return false;
        }

        /// <summary>Why a hold record is not one (it changes nobody, and it is short), or null. Its signatures are the previous set's, as for any record.</summary>
        internal static string? HoldShapeRefusal(CasterMembershipRecord prev, CasterMembershipRecord candidate)
        {
            if (!Active(candidate.EffectiveFromHeight)) return "maintenance holds are not active at this height";
            if (candidate.HoldSeconds <= 0 || candidate.HoldSeconds > MaxHoldSeconds) return $"hold of {candidate.HoldSeconds}s is outside 1..{MaxHoldSeconds}";
            if (!string.IsNullOrEmpty(candidate.ChangedAddress)) return "a hold changes nobody";
            if (candidate.SchemeVersion != SchemeVersionV1) return "unknown signature scheme";
            if (candidate.LapseHeight != 0) return "a hold has no term";
            if (candidate.Casters.Count != prev.Casters.Count) return "a hold keeps the committee as it is";
            foreach (var c in candidate.Casters)
            {
                var same = prev.Casters.FirstOrDefault(p => p.Address == c.Address);
                if (same == null || same.PeerIP != c.PeerIP || same.PublicKey != c.PublicKey) return "a hold keeps the committee as it is";
            }
            return null;
        }

        // ── Term limit ──────────────────────────────────────────────────────────────────────────

        /// <summary>Whether a block at <paramref name="height"/> is past the term of the committee that governs it: its certificates no longer count.</summary>
        public static bool Lapsed(CasterMembershipRecord? governing, long height, Func<long, CasterMembershipRecord?> bySeq) =>
            TermOf(governing, bySeq) is { } term && Active(term.EffectiveFromHeight) && height > term.LapseHeight + HandoverBlocks;

        /// <summary>
        /// Why an ordinary record may not succeed <paramref name="prev"/>, or null. From its lapse a committee changes nothing
        /// and takes effect nowhere past it: every new record would change what the electors sign, so a captured committee
        /// issuing one a minute could keep the rotation that ends its term from ever reaching two thirds.
        /// </summary>
        /// <param name="termEnded">The election record that ends this committee's term is in hand, ratified on top of
        /// <paramref name="candidate"/> (membership sync carried both): nothing the committee signed can change what the
        /// electors sign any more.</param>
        internal static string? TermRefusal(CasterMembershipRecord prev, CasterMembershipRecord candidate, long tipHeight, Func<long, CasterMembershipRecord?> bySeq, bool termEnded = false)
        {
            if (TermOf(prev, bySeq) is not { } term || !Active(term.EffectiveFromHeight)) return null;
            if (candidate.EffectiveFromHeight > term.LapseHeight) return $"takes effect past the end of this committee's term at {term.LapseHeight}";
            // Only while the rotation is open, and only until it is ratified. A node far past the window, rebuilding its record
            // chain from peers, needs what the committee signed during its term; so does one whose tip stopped inside the window,
            // which cannot judge the rotation's own block without it. The window refusal guards the rotation's ratification, and
            // the ratified rotation in hand, chained on the candidate, is proof that it is done.
            if (termEnded) return null;
            return tipHeight >= RotationOpensAt(term) && tipHeight <= term.LapseHeight + HandoverBlocks ? $"this committee's term ended at {term.LapseHeight}" : null;
        }

        /// <summary>
        /// The record under <paramref name="head"/>'s maintenance holds: the head itself unless it is a hold. A hold changes
        /// nobody and takes effect at once, so the hand-over it sits on is the record's below it: a hold the incoming
        /// committee signs over its rotation that has not taken effect yet leaves the outgoing members producing until it does.
        /// </summary>
        public static CasterMembershipRecord? UnderHolds(CasterMembershipRecord? head, Func<long, CasterMembershipRecord?> bySeq)
        {
            var r = head;
            for (var hops = 0; r != null && IsHoldRecord(r) && hops < 64; hops++) r = bySeq(r.RecordSeq - 1);
            return r;
        }

        /// <summary>The record this node holds of the election <paramref name="epochHash"/>, under what its committee signed over it; null when none was ratified here.</summary>
        internal static CasterMembershipRecord? RatifiedIn(string epochHash) =>
            CasterMembershipStore.HeldElection() is { } record && IsElectionRecord(record)
            && ConsensusMessageFormatter.NormalizeHash(record.EpochHash) == ConsensusMessageFormatter.NormalizeHash(epochHash) ? record : null;

        /// <summary>
        /// Whether <paramref name="head"/> has not taken over yet and members must not act on it: a rotation replaces the
        /// whole committee a dozen blocks ahead, and the outgoing members produce until then. Every other record acts at
        /// once, as records always did: its members are mostly the same people. Holds over the rotation change nobody
        /// (<see cref="UnderHolds"/>).
        /// </summary>
        public static bool RotationPending(CasterMembershipRecord? head, long tipHeight, Func<long, CasterMembershipRecord?> bySeq) =>
            UnderHolds(head, bySeq) is { } rotation && rotation.ChangeType == ScheduledRotationChangeType && rotation.EffectiveFromHeight > tipHeight + 1;

        /// <summary>
        /// A rung's members are new to the seat: nobody can approve their resume, because the others wait for the same.
        /// True only until the record's first block is committed; after that a restarted member resumes as any other.
        /// </summary>
        public static bool FreshlyElected(CasterMembershipRecord? head, long tipHeight, string? self, Func<long, CasterMembershipRecord?> bySeq) =>
            UnderHolds(head, bySeq) is { } elected && IsElectionRecord(elected) && !string.IsNullOrEmpty(self) && tipHeight + 1 == elected.EffectiveFromHeight
            && Active(elected.EffectiveFromHeight) && elected.Casters.Any(c => c.Address == self);

        // ── Validating a record ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// Whether the set and the signatures are the ones this epoch gives: the record recomputes entry for entry, and two
        /// thirds of the electorate signed its payload. Nothing here reads a clock. From Globals.SlashBurnHeight an elector
        /// slashed, exited or holding no bond as of the record's effective height (the block that carries it) signs for
        /// nothing, while the two thirds stay those of the whole electorate (<see cref="SignersCounted"/>).
        /// </summary>
        internal static string? ContentRefusal(ElectionEpoch? epoch, CasterMembershipRecord prev, CasterMembershipRecord c)
        {
            if (epoch == null) return "the election's seed or committee cannot be read here";
            if (epoch.Dark) return $"electorate of {epoch.Electors.Count} is below {MinElectors}";
            if (c.Rung < 0) return "no such rung";
            if (c.Casters == null || c.Casters.Count < CasterMembershipStore.MinCommitteeSize) return "the rung has too few members";
            if (c.SchemeVersion != SchemeFor(c.EffectiveFromHeight)) return "unknown signature scheme";
            if (c.SchemeVersion >= SchemeVersionV2)
            {
                if (ReplacedRefusal(epoch.Ranked, c.Rung, c.Replaced) is { } replacedRefusal) return replacedRefusal;
            }
            else if (c.Replaced is { Count: > 0 }) return "a rung of scheme 1 replaces nobody";
            if (!string.Equals(c.PrevRecordHash, prev.RecordHash, StringComparison.OrdinalIgnoreCase)) return "prevRecordHash mismatch";
            if (!string.Equals(c.EpochHash, epoch.EpochHash, StringComparison.OrdinalIgnoreCase)) return "epoch hash mismatch";
            var built = epoch.Build(prev, c.Rung, c.EffectiveFromHeight, c.Replaced);
            if (built.RecordHash != c.RecordHash || CasterMembershipStore.ComputeRecordHash(c) != c.RecordHash)
                return "record is not the rung this chain gives";
            // From the V2 height the hash covers the casters' addresses only: their IPs and keys are the chain registry's, as
            // the epoch reads them, and a copy carrying any other is not this rung. Below it the hash has covered them already.
            if (CasterMembershipStore.ComputeCasterEntriesHash(built) != CasterMembershipStore.ComputeCasterEntriesHash(c))
                return "record is not the rung this chain gives";

            // A collector puts on the record exactly the signatures it verified (CollectRungAsync), so an honest record
            // carries as many as ratify, each valid, distinct and an elector's. Anything else is refused at the first one:
            // the record is public and a verify costs milliseconds, so a copy with junk signatures, from anyone through
            // ProbeTip or AnnounceMembershipRecord, would otherwise cost one verify per elector on every validator.
            var need = epoch.RatifyNeeded;
            var signatures = c.Signatures ?? new List<RecordSignature>();
            if (signatures.Count > need) return $"{signatures.Count} signatures, more than the {need} that ratify";
            var payload = CasterMembershipStore.CanonicalPayload(c);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var slashed = ValidatorBond.DepartedAmong(signatures.Select(sig => sig?.SignerAddress ?? ""), c.EffectiveFromHeight);
            var verified = new List<RecordSignature>();
            string? refusal = null;
            foreach (var sig in signatures)
            {
                if (string.IsNullOrEmpty(sig?.SignerAddress) || string.IsNullOrEmpty(sig.Signature)) { refusal = "an empty signature"; break; }
                if (!epoch.Electors.ContainsKey(sig.SignerAddress)) { refusal = $"a signature from {sig.SignerAddress}, which is not an elector"; break; }
                if (!seen.Add(sig.SignerAddress)) { refusal = $"two signatures from {sig.SignerAddress}"; break; }
                // A slashed elector's signature counts for nothing (and is not verified): it never makes evidence either, as
                // evidence against a slashed address is refused.
                if (slashed.Contains(sig.SignerAddress)) continue;
                if (!SignatureService.VerifySignature(sig.SignerAddress, payload, sig.Signature)) { refusal = $"an invalid signature from {sig.SignerAddress}"; break; }
                verified.Add(sig);
            }
            // Node-local, and never changes the answer: the electors' signatures this check verified, an elector's two texts
            // for one rung making evidence. The watcher verifies nothing itself, so a junk record costs no more than before.
            using (NodeStateFaultException.ReadingOwnRecord())
                EvidenceWatcher.SawElectionRecord(epoch, c, payload, verified);
            return refusal ?? (verified.Count >= need ? null : $"signatures {verified.Count}/{need} from the electorate");
        }

        /// <summary>
        /// The electors of <paramref name="epoch"/> whose signature counts on a record taking effect at
        /// <paramref name="effectiveHeight"/>: all of them, less (from Globals.SlashBurnHeight) those slashed, exited or holding
        /// no bond as of the block before it (<see cref="ValidatorBond.DepartedAmong"/>). A collector asks and keeps only these, as <see cref="ContentRefusal"/> counts only these.
        /// </summary>
        public static HashSet<string> SignersCounted(ElectionEpoch epoch, long effectiveHeight)
        {
            var counted = new HashSet<string>(epoch.Electors.Keys, StringComparer.Ordinal);
            counted.ExceptWith(ValidatorBond.DepartedAmong(counted, effectiveHeight));
            return counted;
        }

        /// <summary>
        /// A live append of an election or rotation record: bound to this node's own tip and stall, and no probe of the
        /// committee (reach is a per-vantage fact, and the signatures are the evidence). A node past the record takes it
        /// only as its own chain carries it: the block that carries it was judged when it was validated.
        /// </summary>
        /// <param name="bySeq">The record at a sequence number; the store's unless a caller judges a run of records not stored yet.</param>
        public static bool ValidateElection(CasterMembershipRecord prev, CasterMembershipRecord c, out string reason, Func<long, CasterMembershipRecord?>? bySeq = null)
        {
            reason = "";
            bySeq ??= CasterMembershipStore.GetBySeq;
            if (!Active(c.EffectiveFromHeight)) { reason = "election records are not active at this height"; return false; }
            if (c.Casters == null) { reason = "no caster set"; return false; }
            if (CasterMembershipStore.ComputeRecordHash(c) != c.RecordHash) { reason = "recordHash mismatch"; return false; }
            var tip = Globals.LastBlock;
            if (tip == null || tip.Height < 0) { reason = "no tip"; return false; }

            if (tip.Height >= c.EffectiveFromHeight)
            {
                if (OwnChainCarries(c)) return true;
                reason = $"effective height {c.EffectiveFromHeight} is at or below the tip {tip.Height}, and this chain's block there is not this record's";
                return false;
            }

            reason = BindingRefusal(prev, c, tip.Height, tip.Hash, StallSeconds(), VrfSeed.BlockHashAt, bySeq) ?? "";
            if (reason.Length > 0) return false;
            reason = ContentRefusal(EpochFor(prev, c, bySeq), prev, c) ?? "";
            return reason.Length == 0;
        }

        /// <summary>
        /// Whether a record is the one this node's block at its effective height is under. The block carries it, or (a bulk
        /// sync took it from a node with no record store, and no certificate was required there) it does not but the record
        /// judges valid on it and its certificate is that committee's: a node in that state would otherwise refuse every
        /// block at the tip for good, with nothing an operator could do but resync.
        /// </summary>
        private static bool OwnChainCarries(CasterMembershipRecord c)
        {
            var block = BlockAt(c.EffectiveFromHeight);
            if (block == null) return false;
            if (CopyOn(block, c) != null) return true;
            var withRecord = new Block
            {
                Height = block.Height, Hash = block.Hash, PrevHash = block.PrevHash, Validator = block.Validator, Version = block.Version,
                Timestamp = block.Timestamp, ConsensusCertificate = block.ConsensusCertificate, MembershipRecord = c,
            };
            return JudgeCarried(withRecord) == CarriedVerdict.Valid && withRecord.ConsensusCertificate != null && ConsensusCertificateVerifier.VerifyOrNotRequired(withRecord);
        }

        /// <summary>
        /// An election as this node stores it. One past its height is taken by the block that carries it (<see cref="OwnChainCarries"/>), and its
        /// own signatures are not looked at: where the block has others, and those ratify the record, they are the ones kept. The record as it came
        /// where they do not, and where the block cannot be read: storing the records never waits for it.
        /// </summary>
        internal static CasterMembershipRecord AsOnOwnBlock(CasterMembershipRecord c, Func<long, CasterMembershipRecord?> bySeq)
        {
            try
            {
                if (!(Globals.LastBlock?.Height >= c.EffectiveFromHeight) || BlockAt(c.EffectiveFromHeight) is not { } block || CopyOn(block, c) is not { } own || SameSignatures(own, c)) return c;
                if (bySeq(c.RecordSeq - 1) is not { } prev) return c;
                // An emergency election replaces the members of the record before it. The store's newest record is not asked for them: the records are being written.
                var epoch = c.ChangeType == EmergencyElectionChangeType
                    ? EpochForStall(c.EffectiveFromHeight - 1, c.EpochHash, prev.Casters.Select(m => m.Address).ToHashSet(StringComparer.Ordinal))
                    : EpochFor(prev, c, bySeq);
                return ContentRefusal(epoch, prev, own) == null ? MembershipRecordForm.Copy(c, own.Signatures) : c;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The election at {c.EffectiveFromHeight} is stored as it came, its block could not be read: {ex.Message}", "VreeElection.AsOnOwnBlock()");
                return c;
            }
        }

        private static bool SameSignatures(CasterMembershipRecord a, CasterMembershipRecord b) =>
            (a.Signatures ?? new()).Select(s => (s?.SignerAddress, s?.Signature)).SequenceEqual((b.Signatures ?? new()).Select(s => (s?.SignerAddress, s?.Signature)));

        // From the V2 height one record hash allows other caster IPs and keys, so the entries must be the block's too.
        private static CasterMembershipRecord? CopyOn(Block block, CasterMembershipRecord c) =>
            block.MembershipRecord is { } copy && copy.RecordHash == c.RecordHash && (!ElectionTextV2.AppliesTo(c)
                || CasterMembershipStore.ComputeCasterEntriesHash(copy) == CasterMembershipStore.ComputeCasterEntriesHash(c)) ? copy : null;

        private static ElectionEpoch? EpochFor(CasterMembershipRecord prev, CasterMembershipRecord c, Func<long, CasterMembershipRecord?> bySeq) =>
            c.ChangeType == EmergencyElectionChangeType
                ? EpochForStall(c.EffectiveFromHeight - 1, c.EpochHash)
                : TermOf(prev, bySeq) is { } term ? EpochForRotation(term, prev) : null;

        /// <summary>
        /// The electorate this chain gives an election or rotation record, from chain data only: the record it extends is
        /// the chain's last before its effective height, an emergency election replaces the chain's committee at the block
        /// before its effective height (its stall), and a rotation's term and lapse are the chain's. The record's own epoch
        /// hash is not compared with this chain's stall or lapse block, as <see cref="JudgeCarried"/> compares it: an
        /// election for a block of another branch at that height has the same electorate here (it is drawn from the anchor
        /// and the bond height, below the branch), and two texts an elector signed for it are evidence like any other.
        /// Whose signatures it takes and the height their bonds are judged at (SlashingEvidence). Null where the chain does
        /// not judge the height, or a rotation follows no term.
        /// </summary>
        internal static ElectionEpoch? EpochOnChain(CasterMembershipRecord r)
        {
            if (!IsElectionRecord(r)) return null;
            var prev = MembershipChain.ChainBefore(r.EffectiveFromHeight)?.LastOrDefault();
            if (prev == null) return null;
            if (r.ChangeType == EmergencyElectionChangeType)
            {
                var replaced = MembershipChain.RecordFor(r.EffectiveFromHeight - 1) ?? prev;
                return EpochForStall(r.EffectiveFromHeight - 1, r.EpochHash, replaced.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal));
            }
            return TermOf(prev, MembershipChain.BySeqAt(r.EffectiveFromHeight)) is { } term ? EpochForRotation(term, prev) : null;
        }

        /// <summary>
        /// The signatures a node asks for before it goes over to the branch below an election, of the <paramref name="seats"/> both branches
        /// have: a third. Fewer than a third are dishonest, so an honest one stood at that parent. Never more than ratify there: seats may
        /// be slashed on that branch alone, up to all the dishonest ones but one, which stays on the committee (a term lets two be taken
        /// out, and three certify). That is one less than a third in networks of 13, 14, 16 and 19 seats: there the dishonest seats alone
        /// can sign as many, and only the limit on how often a node goes back holds them (TermEndService.BackAgainSeconds).
        /// </summary>
        internal static int NeededBelow(int seats) =>
            Math.Max(MinElectors, Math.Min((seats + 2) / 3, RatifyNeed(seats - RungSize - ((seats - 1) / 3 - 1))));

        /// <summary>
        /// Whether enough seats signed the emergency election a block carries, for the block's own parent, which this chain need not
        /// hold. What a node judges before it goes over to the branch below such a block (TermEndService). Who exactly the electors are
        /// there that branch's own blocks say: whom its committee took out or let in, and who was slashed. So nothing is read
        /// from this node's chain above <paramref name="shared"/>, a block both branches have and which may itself have changed the seats, and only <see cref="NeededBelow"/> of the seats
        /// there are asked for. The electors, the two thirds, whom the record seats and who certified the block are judged with its parent
        /// in place, as for every block (<see cref="JudgeCarried"/>).
        /// </summary>
        internal static bool SignedForItsParent(Block block, long shared)
        {
            var r = block.MembershipRecord;
            if (r?.ChangeType != EmergencyElectionChangeType || !Active(block.Height) || r.EffectiveFromHeight != block.Height || r.Casters == null || r.Signatures == null) return false;
            if (!string.Equals(r.EpochHash, block.PrevHash, StringComparison.OrdinalIgnoreCase)) return false;
            if (CasterMembershipStore.FieldHoldingTheSeparator(r) != null || CasterMembershipStore.ComputeRecordHash(r) != r.RecordHash) return false;
            var seats = ValidatorSeats.SetInForceAt(shared + 1)?.Members.Where(a => !SlashedBy(a, shared)).ToHashSet(StringComparer.Ordinal);
            if (seats == null || r.Signatures.Count > seats.Count) return false;
            var needed = NeededBelow(seats.Count);
            // One that is no seat here may be an elector there, by a later set: it is not counted.
            var named = r.Signatures.Where(s => seats.Contains(s?.SignerAddress ?? "")).ToList();
            if (named.Count < needed || named.Select(s => s.SignerAddress).Distinct(StringComparer.Ordinal).Count() != named.Count) return false;
            var payload = CasterMembershipStore.CanonicalPayload(r);
            return named.All(s => SignatureService.VerifySignature(s.SignerAddress, payload, s.Signature ?? ""));
        }

        /// <summary>
        /// <see cref="EpochOnChain"/> read off the live election's caches: evidence names past elections at any height in its
        /// window, and each of the single-entry caches the live election keeps (the epoch, the active set at its anchor, the
        /// registry's active set at one height) would otherwise be replaced by that election's, and read again from blocks at
        /// the next live read. A cached entry that matches is still used; nothing is stored.
        /// </summary>
        internal static ElectionEpoch? EpochOnChainUncached(CasterMembershipRecord r)
        {
            using (VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.ReadingAside())
                return EpochOnChain(r);
        }

        /// <summary>Pure: the own-tip and own-stall binding of a live append.</summary>
        internal static string? BindingRefusal(CasterMembershipRecord prev, CasterMembershipRecord c, long tipHeight, string? tipHash, long tipAgeSeconds, Func<long, string?> hashAt, Func<long, CasterMembershipRecord?> bySeq)
        {
            if (c.ChangeType == EmergencyElectionChangeType)
            {
                if (c.EffectiveFromHeight != tipHeight + 1) return $"effective height {c.EffectiveFromHeight} is not our tip + 1 ({tipHeight + 1})";
                if (!string.Equals(c.EpochHash, tipHash, StringComparison.OrdinalIgnoreCase)) return "the election is for another block than our tip";
                if (tipAgeSeconds < ElectSeconds) return $"our tip is only {tipAgeSeconds}s old (need {ElectSeconds}s); the chain is not stalled here";
                return null;
            }

            if (TermOf(prev, bySeq) is not { } term) return "a rotation follows an elected committee only";
            if (tipHeight < RotationOpensAt(term)) return $"our tip {tipHeight} has not reached the rotation's block at {RotationOpensAt(term)}";
            if (!string.Equals(c.EpochHash, RotationEpochHash(term, hashAt), StringComparison.OrdinalIgnoreCase)) return "the rotation is for another block than this chain's lapse block";
            if (c.Rung == 0)
                return c.EffectiveFromHeight == term.LapseHeight + HandoverBlocks ? null : "rung 0 of a rotation takes effect at the lapse + the handover";
            if (c.EffectiveFromHeight != tipHeight + 1) return $"effective height {c.EffectiveFromHeight} is not our tip + 1 ({tipHeight + 1})";
            return tipAgeSeconds < ElectSeconds ? $"our tip is only {tipAgeSeconds}s old (need {ElectSeconds}s)" : null;
        }

        /// <summary>
        /// Node-local, read from this node's own blocks and stall clock: why an election record is for a rung that never opened
        /// on this chain, or null. The evidence watcher keeps a lone text (one of a record that does not ratify) only for a
        /// rung that opened, and the routes that take records from peers refuse such a record before any of its signatures is
        /// verified (<see cref="IncomingRefusal"/>). Never part of a block's or evidence's validity.
        /// <para>The stall is the one that opens an election: the chain stood <see cref="ElectSeconds"/> at the block before
        /// the record's effective height E (<see cref="ViewAt"/>, <see cref="BindingRefusal"/>), and a rung opened by then is
        /// at most one above the rung the tip's age gives (<see cref="ClockRungAt"/>; rule 6 of <see cref="SignRefusal"/>,
        /// which reads the age from E - 1's own time). For the next block (E = tip + 1) it is this node's own stall clock, as
        /// <see cref="BindingRefusal"/> reads it (<see cref="StallSeconds"/>; the rung from <see cref="TipTimestampAgeSeconds"/>).
        /// For a block this node holds, the tip stood at E - 1 from E - 1's time until E was in place, and the blocks after E
        /// are crafted once their parents are the tip: the stand is read from E - 1's time to the later of the next two
        /// blocks' (as many as this node holds; for E at the tip, to when this node took it, if it noted that and took E - 1
        /// on time (<see cref="NoteArrival"/>), and otherwise (after a restart, or having taken E - 1 late, catching up) to E's own time). Whenever E itself was crafted (just after E - 1, or
        /// late, at the stall's end), that is the longest E - 1 can have been the tip, unless the two producers after it both
        /// stamped their blocks early. With no stall it is three block gaps, and a producer may stamp at most
        /// BlockValidatorService.FutureBlockAllowanceSeconds ahead of the clock, far below <see cref="ElectSeconds"/>: no block
        /// time opens a rung for a block the chain moved through. A stall also reads as opening the epochs of the blocks next to
        /// it whose next two blocks reach past it (at most two on each side), with the rungs its length opened. The stand is
        /// also read as this node saw it: from E - 1's time, or from when it took E - 1 as its tip if that was earlier, to when it took E (<see cref="NoteArrival"/>, while
        /// synced, within the window, since this process started), if it took E - 1 on time; the longer reading counts, so
        /// producers that stamp the blocks after a stall at its start hide it only from a node that did not take E - 1 on time.
        /// A node that took E - 1 on time and E late for its own reasons (its link or its download stalled) reads its own lag as
        /// a stall: node-local, bounded by the rung cap and the store's limit, and never part of what it adopts.</para>
        /// <para>Undecided, so not refused: a reading of a block this node holds when it did not note when it took E - 1 and E
        /// itself (it was not following the chain then, or it restarted since), or took E - 1 later than
        /// BlockValidatorService.FutureBlockAllowanceSeconds after E - 1's own time (it was catching up). The block times alone then decide nothing
        /// against the record: a stall the blocks read short may have been stamped short, and a node cannot tell an honestly
        /// short gap from one stamped so. Block times still give the rungs a stall opened (<paramref name="openRung"/>), which
        /// never read past what the chain stood, but a text kept on an undecided reading alone holds no room of its own in the
        /// evidence watcher's store: it is kept in its elector's share of the undecided texts, apart from the decided ones. A
        /// node with its own arrival times reads as it did.</para>
        /// <para>Not refused: a record this node holds or its own block at E carries, and rung 0 of a rotation, which opens
        /// at the lapse with no stall. Refused: a record above the next block (this node does not hold the block its stall is
        /// at), and one whose blocks this node does not hold (it cannot be judged here, as <see cref="OwnChainCarries"/> cannot).</para>
        /// </summary>
        public static string? NeverOpenedRefusal(CasterMembershipRecord? r) => NeverOpenedRefusal(r, out _, out _);

        /// <summary>As <see cref="NeverOpenedRefusal(CasterMembershipRecord?)"/>, and the highest rung signed in the record's epoch by rule 6, read for every record whose blocks this node holds, also one it does not refuse for another reason (-1 when the stand opened no election, or cannot be read).</summary>
        public static string? NeverOpenedRefusal(CasterMembershipRecord? r, out int openRung) => NeverOpenedRefusal(r, out openRung, out _);

        /// <summary>
        /// As <see cref="NeverOpenedRefusal(CasterMembershipRecord?, out int)"/>; <paramref name="undecided"/> when the record is
        /// not refused only because this node has no arrival times of its own for the stall, and the block times read its rung
        /// as never opened.
        /// </summary>
        public static string? NeverOpenedRefusal(CasterMembershipRecord? r, out int openRung, out bool undecided)
        {
            openRung = -1;
            undecided = false;
            if (r == null || !IsElectionRecord(r)) return null;
            var tip = Globals.LastBlock;
            var effective = r.EffectiveFromHeight;
            if (tip == null || tip.Height < 0 || !Active(effective)) return null;
            var refusal = StandRefusal(r, tip, out openRung, out var fromBlockTimesAlone);
            // Measured first, so the rungs a stall opened are known for the records that open their epoch whatever it reads.
            if (refusal == null || (r.ChangeType == ScheduledRotationChangeType && r.Rung == 0)) return null;
            if (CasterMembershipStore.GetBySeq(r.RecordSeq) is { } held && string.Equals(held.RecordHash, r.RecordHash, StringComparison.OrdinalIgnoreCase)) return null;
            if (effective <= tip.Height && BlockchainData.StoredElectionHashAt(effective) is { } carried && string.Equals(carried, r.RecordHash, StringComparison.OrdinalIgnoreCase)) return null;
            if (fromBlockTimesAlone) { undecided = true; return null; }
            return refusal;
        }

        /// <summary>
        /// The stall reading of <see cref="NeverOpenedRefusal(CasterMembershipRecord?, out int)"/>: why the tip did not stand long
        /// enough at the block before <paramref name="r"/>'s effective height for its rung, or null; <paramref name="openRung"/> is
        /// the highest rung signed there by rule 6 when the stand opened an election (-1 otherwise); <paramref name="fromBlockTimesAlone"/>
        /// when the refusal reads a stall of blocks this node holds from their times only, with no arrival time of its own.
        /// </summary>
        private static string? StandRefusal(CasterMembershipRecord r, Block tip, out int openRung, out bool fromBlockTimesAlone)
        {
            openRung = -1;
            fromBlockTimesAlone = false;
            var effective = r.EffectiveFromHeight;
            var rotation = r.ChangeType == ScheduledRotationChangeType;
            if (effective > tip.Height + 1) return $"this node does not hold block {effective - 1}, where its stall would be";
            long stood;
            if (effective == tip.Height + 1)
            {
                // As BindingRefusal reads a stall, and only on a node that is not behind: a node stuck or downloading reads one at any tip.
                if (!Globals.IsChainSynced) return $"this node is not synced at {tip.Height}";
                stood = StallSeconds();
                if (stood < ElectSeconds) return $"the chain is not stalled at {tip.Height}: it has stood {stood}s, and an election opens at {ElectSeconds}s";
                var openNow = ClockRungAt(TipTimestampAgeSeconds(), rotation);
                openRung = openNow + 1;
                return r.Rung > openNow + 1 ? $"rung {r.Rung} is not open at {tip.Height}: the tip's age opens rung {openNow}" : null;
            }
            var carrierTime = TimeAt(effective);
            var stalledTime = TimeAt(effective - 1);
            // Whether this node took E - 1 on time: within the most a producer may stamp ahead of the clock of E - 1's own time.
            var tookStallOnTime = stalledTime != null && ArrivalAt(effective - 1) is { } tookE1 && tookE1 - stalledTime <= BlockValidatorService.FutureBlockAllowanceSeconds;
            long? arrived = carrierTime == null ? null
                : effective < tip.Height ? (TimeAt(effective + 1) is { } next
                    ? Math.Max(next, effective + 1 < tip.Height ? TimeAt(effective + 2) ?? next : next) : null)
                // For E at the tip, when this node took it stands in for the blocks after it, only if it took E - 1 on time: one
                // that took E - 1 late (catching up, or after a restart) would read its own lag as the stall.
                : tookStallOnTime && ArrivalAt(tip.Height) is { } tookTip ? Math.Max(carrierTime.Value, tookTip) : carrierTime;
            // What this node saw itself, whatever the blocks are stamped: how long it held E - 1 as its tip before E came. Only
            // when it took E - 1 on time, within the most a producer may stamp ahead of the clock of E - 1's own time: one that
            // took it later was catching up (whatever it counted itself as), and its times say nothing of the stall. Then the
            // reading is the blocks' alone, so undecided. Stamping E - 1 early only makes it look taken late; E's own arrival is
            // not gated, so a stall the producers after it stamp short is still read from when this node took E. Counted from E - 1's
            // own time where that is the earlier: rule 6 reads the age from it, and a rung opens a minute.
            long? seen = ArrivalAt(effective - 1) is { } tookStall && ArrivalAt(effective) is { } tookNext
                && (stalledTime == null || tookStall - stalledTime <= BlockValidatorService.FutureBlockAllowanceSeconds)
                ? Math.Min(tookNext - Math.Min(tookStall, stalledTime ?? tookStall), SlashingEvidence.WindowBlocks * Globals.BlockTime / 1_000) : null;   // a clock jump is believed no further than the window
            if ((stalledTime == null || arrived == null) && seen == null) return $"this node does not hold the blocks at {effective - 1} to {effective + 1}";
            stood = Math.Max(stalledTime != null && arrived != null ? arrived.Value - stalledTime.Value : 0, seen ?? 0);
            fromBlockTimesAlone = seen == null;
            if (stood < ElectSeconds) return $"the chain did not stall at {effective - 1}: it stood {stood}s there, and an election opens at {ElectSeconds}s";
            var open = ClockRungAt(stood, rotation);
            openRung = open + 1;
            return r.Rung > open + 1 ? $"rung {r.Rung} never opened at {effective - 1}: the chain stood {stood}s there, which opens rung {open}" : null;
        }

        // ── When this node took each block ──────────────────────────────────────────────────────

        /// <summary>When this node took each block as its tip while following the chain, inside the evidence window, since it started: node-local.</summary>
        public const string ArrivalCollection = "vree_block_arrivals";

        public sealed class BlockArrival
        {
            /// <summary>The block's height.</summary>
            [LiteDB.BsonId] public long Id { get; set; }
            /// <summary>This node's clock as it stored the block.</summary>
            public long At { get; set; }
            /// <summary>The block's own time.</summary>
            public long? Made { get; set; }
            /// <summary>
            /// Set when the tip moved back down to this block (<see cref="TipMovedBackTo"/>): when the last block came of the branch then left. <see cref="At"/> is when this node first
            /// took this one, and not when the wait for the block after it began.
            /// </summary>
            public long? LeftBranchAt { get; set; }
            /// <summary>The longest this node waited for a block of the branches it left above this one.</summary>
            public long LongestWaitThere { get; set; }
        }

        private static LiteDB.ILiteCollection<BlockArrival>? Arrivals() => DbContext.DB_Config?.GetCollection<BlockArrival>(ArrivalCollection);

        /// <summary>
        /// A block was stored as the tip (BlockchainData.AddBlock). Only on a synced node that is not resyncing, whatever its
        /// peers report: the time is believed for a stall only when this node took the stall's block within
        /// BlockValidatorService.FutureBlockAllowanceSeconds of that block's own time (<see cref="StandRefusal"/>), so a node
        /// that took it while catching up reads the stall as undecided, and a peer reporting a height far past this node cannot
        /// make it so. At most the evidence window is kept.
        /// </summary>
        /// <param name="made">The block's own time, noted beside it (<see cref="DatedBackBy"/>). Read here only while this node may be behind since its start (<see cref="StartedUnsure"/>).</param>
        internal static void NoteArrival(long height, long at, long? made = null)
        {
            if (height < 0 || !FollowingTheChain(height)) return;
            if (_startedUnsure)
            {
                if (at - made > FreshSeconds && height + 2 < P2P.P2PClient.NetworkHeight(Globals.Nodes.Values.Select(n => n.NodeHeight).ToList())) return;
                _startedUnsure = false;
            }
            try
            {
                var arrivals = Arrivals();
                if (arrivals == null) return;
                arrivals.Upsert(new BlockArrival { Id = height, At = at, Made = made });
                if (height % 64 == 0) arrivals.DeleteMany(x => x.Id < height - SlashingEvidence.WindowBlocks - 2);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Noting when block {height} came: {ex.Message}", "VreeElection.NoteArrival()"); }
        }

        /// <summary>
        /// Whether this node notes when it takes a block: synced and not resyncing. Peer heights do not count: whether a time is
        /// believed is decided where it is read, against the block's own time (<see cref="StandRefusal"/>).
        /// </summary>
        private static bool FollowingTheChain(long height) => Globals.IsChainSynced && !Globals.IsResyncing;

        /// <summary>The age of a tip that says a node has caught up, as at its start (StartupService.CatchUpAtStart).</summary>
        private const long FreshSeconds = 90;
        private static volatile bool _startedUnsure;
        /// <summary>
        /// This node counts as synced since its start though its tip is old: no peer gave a height, it waits at the end of a term, or its few peers are no
        /// further. It may be days behind, and what it takes then comes faster than any committee makes blocks. So it notes no times before a block as
        /// fresh as a synced node's, or one at the height its peers report: a committee may date its blocks back. With a chain that stopped as a whole
        /// that is the first one.
        /// </summary>
        internal static void StartedUnsure() => _startedUnsure = true;

        /// <summary>
        /// The times of the blocks from <paramref name="height"/> up are gone: all of them when the node starts (0), as they are of a chain this process did not follow.
        /// </summary>
        internal static void ForgetArrivalsFrom(long height)
        {
            try { Arrivals()?.DeleteMany(x => x.Id >= height); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Forgetting when blocks from {height} came: {ex.Message}", "VreeElection.ForgetArrivalsFrom()"); }
        }

        /// <summary>
        /// The tip moved down to <paramref name="height"/> (a rollback or restore): the times of the blocks above it are gone. Its own is of when it was first taken, before
        /// the branch now left, so no wait is read from it any more (<see cref="ArrivalAt"/>, <see cref="WaitedFor"/>). How long before that it was dated is as true as it was
        /// (<see cref="DatedBackBy"/>), and so is that this node took blocks since, of the branch now left (<see cref="FollowedFor"/>).
        /// </summary>
        internal static void TipMovedBackTo(long height)
        {
            BlockArrival? tip = null;
            using (NodeStateFaultException.ReadingOwnRecord())
            {
                try
                {
                    var noted = Arrivals()?.Find(DbQuery.GTE("_id", height)).OrderBy(a => a.Id).ToList();
                    if (noted?.FirstOrDefault() is { } first && first.Id == height)
                    {
                        first.LongestWaitThere = noted.Zip(noted.Skip(1), (one, next) => next.At - TookBlocksUntil(one)).Concat(noted.Select(a => a.LongestWaitThere)).Max();
                        first.LeftBranchAt = TookBlocksUntil(noted[^1]);
                        tip = first;
                    }
                }
                catch (Exception ex) { ErrorLogUtility.LogError($"Reading when the blocks from {height} came: {ex.Message}", "VreeElection.TipMovedBackTo()"); }
            }
            ForgetArrivalsFrom(height);
            if (tip == null) return;
            try { Arrivals()?.Upsert(tip); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Noting that the tip moved back to {height}: {ex.Message}", "VreeElection.TipMovedBackTo()"); }
        }

        /// <summary>From when this node waited for the block after this one: since it took it, or since the last block came of a branch it left above it.</summary>
        private static long TookBlocksUntil(BlockArrival block) => block.LeftBranchAt ?? block.At;

        /// <summary>When this node took the block at <paramref name="height"/> as its tip, if it noted it and its tip did not move back down to it since.</summary>
        internal static long? ArrivalAt(long height)
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            try { return Arrivals()?.FindById(height) is { LeftBranchAt: null } noted ? noted.At : null; }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading when block {height} came: {ex.Message}", "VreeElection.ArrivalAt()"); return null; }
        }

        /// <summary>
        /// How long this node waited for the blocks after <paramref name="from"/> up to <paramref name="to"/>, by its own clock and with no one wait counted
        /// for more than <paramref name="most"/> seconds. Null when it did not note when every one of them came, the one at <paramref name="from"/> included, or when its
        /// tip moved back down to one of them: a node that takes its tip back and again while the chain stands would count one stop twice.
        /// </summary>
        internal static long? WaitedFor(long from, long to, long most) =>
            NotedFor(from, to) is { } noted && noted.All(a => a.LeftBranchAt == null) ? noted.Zip(noted.Skip(1), (one, next) => Math.Clamp(next.At - one.At, 0, most)).Sum() : null;

        /// <summary>
        /// How many seconds before this node took it, by its own clock, each of the blocks from <paramref name="from"/> to <paramref name="to"/> was dated, at the
        /// least. Null when it did not note when every one of them came and of when it was.
        /// </summary>
        internal static long? DatedBackBy(long from, long to) =>
            NotedFor(from, to) is { } noted && noted.All(a => a.Made != null) ? noted.Min(a => a.At - a.Made!.Value) : null;

        /// <summary>
        /// Whether this node followed the chain through the last <paramref name="seconds"/> seconds before the block at <paramref name="to"/> came: it noted when blocks came
        /// for as long, and never waited <paramref name="most"/> seconds or more for the next one. The blocks of a branch it left since count as taken, unless it took
        /// all of those seconds until the next block of its chain came: that one may have been made as long before.
        /// </summary>
        internal static bool FollowedFor(long to, long seconds, long most)
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            try
            {
                if (Arrivals() is not { } arrivals) return false;
                long? last = null, next = null;
                for (var top = to; top > to - SlashingEvidence.WindowBlocks; top -= 200)
                    foreach (var one in arrivals.Find(DbQuery.Between("_id", top - 199, top)).OrderByDescending(a => a.Id))
                    {
                        last ??= one.At;
                        if (next - TookBlocksUntil(one) >= most || one.LongestWaitThere >= most || next - one.At >= seconds) return false;
                        if (last - one.At >= seconds) return true;
                        next = one.At;
                    }
                return false;
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading how long blocks came up to {to}: {ex.Message}", "VreeElection.FollowedFor()"); return false; }
        }

        /// <summary>What this node noted of the blocks from <paramref name="from"/> to <paramref name="to"/>, in their order, or null when one is missing.</summary>
        private static List<BlockArrival>? NotedFor(long from, long to)
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            try { return Arrivals()?.Find(DbQuery.Between("_id", from, to)).OrderBy(a => a.Id).ToList() is { } noted && noted.Count == to - from + 1 ? noted : null; }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading when blocks {from} to {to} came: {ex.Message}", "VreeElection.NotedFor()"); return null; }
        }

        /// <summary>
        /// What a route taking records from peers (an announce, a caster's probe, a membership pull, a history check) refuses
        /// before any of its signatures is verified: an election record taking effect at or below the next block that carries
        /// fewer signatures than any election ratifies with (<see cref="MinElectors"/>), for a rung that never opened
        /// (<see cref="NeverOpenedRefusal(CasterMembershipRecord?)"/>), unless the evidence watcher holds a first text of one of
        /// its signers for that epoch and rung: then it may be that signer's second text, and goes on to be judged. A record
        /// that could ratify is judged as before, so what a node adopts never rests on a block's time; a record above the next
        /// block is left to the rules that judge it there (a block that carries it, CarriedRecordCompletion).
        /// </summary>
        public static string? IncomingRefusal(CasterMembershipRecord? r)
        {
            if (r == null || !IsElectionRecord(r) || (r.Signatures?.Count ?? 0) >= MinElectors || r.EffectiveFromHeight > (Globals.LastBlock?.Height ?? -1) + 1) return null;
            if (r.Signatures?.Any(s => EvidenceWatcher.HoldsElectionText(s?.SignerAddress, r.EpochHash, r.Rung)) == true) return null;
            return NeverOpenedRefusal(r);
        }

        // ── The record a block carries ──────────────────────────────────────────────────────────

        public enum CarriedVerdict { None, Valid, Invalid, CannotJudge }

        private sealed record KeptVerdict(CarriedVerdict Value, long TakenBack);
        private static readonly PerTipCache<KeptVerdict> _carriedVerdicts = new();
        private const int CarriedVerdictCacheSize = 64;

        private static string CarriedKey(Block block, CasterMembershipRecord r, CasterMembershipRecord prev)
        {
            // The signatures are outside the record's hash, so they are part of the key: a copy with junk ones is its own question.
            // So are the casters' IPs and keys, from the V2 height: a copy carrying others is its own question too.
            // So is the record this node holds below it: a verdict against one predecessor says nothing about the sibling the
            // store may hold there next (a canonical sibling, a rung over a seed reset, a put-back), and the chain of hashes
            // below that one is bound through it.
            using var sha = SHA256.Create();
            var signatures = string.Join(",", (r.Signatures ?? new()).Select(s => $"{s?.SignerAddress}:{s?.Signature}"));
            return $"{block.Hash}|{r.RecordHash}|{prev.RecordHash}|{Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(signatures)))}|{CasterMembershipStore.ComputeCasterEntriesHash(r)}";
        }

        /// <summary>
        /// Whether the record a block carries is a ratified election for that block: every node at the block's parent
        /// reaches the same answer, on any tip above it, so it reads block time and never a clock. The record chain below
        /// it must already be here (CannotJudge otherwise: the caller refuses the block for now and pulls).
        /// </summary>
        public static CarriedVerdict JudgeCarried(Block block)
        {
            var r = block?.MembershipRecord;
            if (r == null) return CarriedVerdict.None;
            // From the membership chain's start the record extends the chain's, read from the blocks below this one, and a
            // seed reset rides here too (MembershipChain).
            var onChain = MembershipChain.ActiveAt(block!.Height);
            var reset = onChain && r.ChangeType == CasterMembershipStore.BootstrapResetChangeType;
            if (!Active(block.Height) || !(IsElectionRecord(r) || reset) || r.EffectiveFromHeight != block.Height || r.Casters == null) return CarriedVerdict.Invalid;
            // Before the cache: the key names the record by its claimed hash, so the fields must be shown to be what it hashes.
            if (CasterMembershipStore.FieldHoldingTheSeparator(r) != null || CasterMembershipStore.ComputeRecordHash(r) != r.RecordHash) return CarriedVerdict.Invalid;
            // The parent can already be the tip while its state is still being written. A restore
            // can also put the same tip back. In either case judge as usual, but share no answer.
            var tip = CacheTip.Current();
            var takenBack = StateData.TimesTakenBack;
            bool Whole() => tip.Height >= block.Height - 1 && StateData.StateAppliedThrough >= tip.Height
                && !BlockRollbackUtility.IsResetTreisRunning && !SnapshotRestoreUtility.IsRestoreRunning
                && !SnapshotRestoreUtility.StateDestroyedByFailedRestore && !VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.IsReadingAside
                && takenBack == StateData.TimesTakenBack;
            var complete = Whole();
            var prev = onChain ? MembershipChain.ChainBefore(block.Height)?.LastOrDefault() : CasterMembershipStore.GetBySeq(r.RecordSeq - 1);
            if (prev == null) return CarriedVerdict.CannotJudge; // the record chain below it is not here yet
            if (onChain && r.RecordSeq != prev.RecordSeq + 1) return CarriedVerdict.Invalid;
            var key = CarriedKey(block, r, prev);
            if (complete && _carriedVerdicts.Get(key, out var now) is { } known
                && known.TakenBack == takenBack && now.Same(tip) && Whole()) return known.Value;

            var verdict = JudgeCarriedUncached(block, r, prev, onChain ? MembershipChain.BySeqAt(block.Height) : CasterMembershipStore.GetBySeq);
            if (complete && verdict != CarriedVerdict.CannotJudge && Whole())
            {
                if (_carriedVerdicts.Count >= CarriedVerdictCacheSize) _carriedVerdicts.Clear();
                _carriedVerdicts.Put(key, new KeptVerdict(verdict, takenBack), tip);
            }
            return verdict;
        }

        private static CarriedVerdict JudgeCarriedUncached(Block block, CasterMembershipRecord r, CasterMembershipRecord prev, Func<long, CasterMembershipRecord?> bySeq)
        {
            var parentHash = HashAt(block.Height - 1);
            if (parentHash == null || parentHash != block.PrevHash) return CarriedVerdict.CannotJudge;
            if (!string.Equals(r.PrevRecordHash, prev.RecordHash, StringComparison.OrdinalIgnoreCase)) return CarriedVerdict.Invalid;
            // From the burn height a carried record, as any other, seats no address slashed below this block, and a signer so
            // slashed counts for nothing (ContentRefusal, ValidateBootstrapReset). The electorate and its ranking stay as the
            // epoch froze them: a slash after that changes who may sit and whose signature counts, never who was an elector.
            if (CasterMembershipStore.SeatsDepartedRefusal(prev, r, block.Height) != null) return CarriedVerdict.Invalid;
            if (r.ChangeType == CasterMembershipStore.BootstrapResetChangeType)
            {
                // The seeds' set as hard-coded, two seed signatures. Each seed checked the stall on its own clock before it
                // signed (CasterMembershipStore.ValidateBootstrapReset at signing); a block reads no clock.
                if (r.EffectiveFromHeight <= prev.EffectiveFromHeight) return CarriedVerdict.Invalid;
                return CasterMembershipStore.ValidateBootstrapReset(r, long.MaxValue, out _, block.Height) ? CarriedVerdict.Valid : CarriedVerdict.Invalid;
            }
            // No check of the stall in block time: a validator crafts its next block once, just after the tip, so the block
            // that ends a stall is dated from before it. Two thirds of the electorate each checked the stall by their own clock.
            if (r.ChangeType == EmergencyElectionChangeType)
            {
                if (!string.Equals(r.EpochHash, block.PrevHash, StringComparison.OrdinalIgnoreCase)) return CarriedVerdict.Invalid;
            }
            else
            {
                var term = TermOf(prev, bySeq);
                if (term == null || block.Height <= term.LapseHeight) return CarriedVerdict.Invalid;
                if (!string.Equals(r.EpochHash, RotationEpochHash(term, VrfSeed.BlockHashAt), StringComparison.OrdinalIgnoreCase)) return CarriedVerdict.Invalid;
                if (r.Rung == 0 && block.Height != term.LapseHeight + HandoverBlocks) return CarriedVerdict.Invalid;
            }
            return ContentRefusal(EpochFor(prev, r, bySeq), prev, r) == null ? CarriedVerdict.Valid : CarriedVerdict.Invalid;
        }

        /// <summary>
        /// Why an election in the run that starts the membership chain is not one this chain ratified, or null. It is judged as
        /// the block at its effective height would judge it (<see cref="JudgeCarried"/>), against <paramref name="prev"/>, the
        /// record the run carries before it, and on this chain's block hashes alone: the copy of that block this node stored
        /// may lack the record or the certificate, both outside the block hash, so neither is read. Two thirds of the
        /// electorate signed it for that block; whether it then governed is the certifying committee's to say
        /// (MembershipChain.ActivationSigningRefusal).
        /// </summary>
        internal static string? PreChainElectionRefusal(CasterMembershipRecord r, CasterMembershipRecord prev, Func<long, CasterMembershipRecord?> bySeq)
        {
            if (!IsElectionRecord(r) || r.Casters == null) return "not an election";
            if (!Active(r.EffectiveFromHeight)) return "elections are not active at its height";
            var carrier = BlockAt(r.EffectiveFromHeight);
            if (carrier == null) return $"this chain has no block at {r.EffectiveFromHeight}";
            var parentHash = HashAt(r.EffectiveFromHeight - 1);
            if (parentHash == null || parentHash != carrier.PrevHash) return "this chain's block before it is not here";
            if (!string.Equals(r.PrevRecordHash, prev.RecordHash, StringComparison.OrdinalIgnoreCase)) return "prevRecordHash mismatch";
            ElectionEpoch? epoch;
            if (r.ChangeType == EmergencyElectionChangeType)
            {
                if (!string.Equals(r.EpochHash, carrier.PrevHash, StringComparison.OrdinalIgnoreCase)) return "the election is for another block than this chain's";
                epoch = EpochForStall(r.EffectiveFromHeight - 1, r.EpochHash, prev.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal));
            }
            else
            {
                var term = TermOf(prev, bySeq);
                if (term == null || r.EffectiveFromHeight <= term.LapseHeight) return "a rotation follows an elected committee only";
                if (!string.Equals(r.EpochHash, RotationEpochHash(term, VrfSeed.BlockHashAt), StringComparison.OrdinalIgnoreCase)) return "the rotation is for another block than this chain's lapse block";
                if (r.Rung == 0 && r.EffectiveFromHeight != term.LapseHeight + HandoverBlocks) return "rung 0 of a rotation takes effect at the lapse + the handover";
                epoch = EpochForRotation(term, prev);
            }
            return ContentRefusal(epoch, prev, r);
        }

        /// <summary>The committee of a block that carries a valid record, or null: it needs no record held here to be judged.</summary>
        public static HashSet<string>? CarriedCommittee(Block? block)
        {
            if (block?.MembershipRecord == null || JudgeCarried(block) != CarriedVerdict.Valid) return null;
            return block.MembershipRecord.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>The rung a block's valid record installs, when its certificate is that committee's, or null: Layer 3 of fork choice. A record alone is public, and anyone could put it on a block.</summary>
        public static int? CarriedRung(Block? block) =>
            IsElectionRecord(block?.MembershipRecord) && JudgeCarried(block!) == CarriedVerdict.Valid && ConsensusCertificateVerifier.VerifyOrNotRequired(block!)
                ? block!.MembershipRecord!.Rung : null;

        /// <summary>Puts the record a block at its effective height carries on the block, when this node holds it.</summary>
        public static void AttachRecord(Block block)
        {
            if (block == null || block.MembershipRecord != null || !Active(block.Height)) return;
            var governing = CasterMembershipStore.GetForHeight(block.Height);
            var carriedReset = governing?.ChangeType == CasterMembershipStore.BootstrapResetChangeType && MembershipChain.ActiveAt(block.Height);
            if ((IsElectionRecord(governing) || carriedReset) && governing!.EffectiveFromHeight == block.Height && block.MembershipRun is not { Count: > 0 })
                block.MembershipRecord = governing;
        }

        /// <summary>
        /// Before a block's certificate is judged. Below the height no block carries a record. A record that is not valid is
        /// removed: it is outside the block's hash, so anyone can put one on a good block, and the block must then pass or
        /// fail on its own. A block at the effective height of a record held here is given it: its certificate must then be
        /// that committee's, and what is stored and served carries it. Returns why the block must wait, or null.
        /// </summary>
        public static string? PrepareBlockRecord(Block block)
        {
            if (!Active(block.Height)) { block.MembershipRecord = null; return null; }
            switch (JudgeCarried(block))
            {
                case CarriedVerdict.Valid:
                    return null;
                case CarriedVerdict.CannotJudge:
                    // A wallet or explorer node has no record store and requires no certificate. It keeps what it was given:
                    // the record is outside the block's hash, and whoever syncs from it judges the record for itself.
                    // Nothing here says that it is genuine, so one larger than a genuine record can be is removed.
                    if (string.IsNullOrEmpty(Globals.ValidatorAddress) && CasterMembershipStore.GetCurrent() == null)
                    {
                        if (MembershipRecordForm.TooLarge(block.MembershipRecord!) != null) block.MembershipRecord = null;
                        return null;
                    }
                    // Anyone can put a record on a good block. One whose certificate holds without it needs no record. "Holds"
                    // is strict: on a node with no record no certificate is required, and it would drop what it must keep.
                    var carried = block.MembershipRecord;
                    block.MembershipRecord = null;
                    if (ConsensusCertificateVerifier.HasValidCertificate(block))
                        return null;
                    block.MembershipRecord = carried;
                    ValidatorMembershipPull.RequestSoon();
                    return $"the record block {block.Height} carries extends a record this node does not hold yet";
                case CarriedVerdict.Invalid:
                    CasterLogUtility.Log($"VREE: block {block.Height} carried a record that is not valid; removed.", "VREE");
                    block.MembershipRecord = null;
                    break;
            }
            // From the membership chain's start a block is judged by what it carries: a record this node holds is never put
            // on a block it judges, or two nodes would judge one block by two committees (only the caster that certifies a
            // block attaches one, ConsensusCertificateHelper).
            if (!MembershipChain.ActiveAt(block.Height))
                AttachRecord(block);
            return null;
        }

        /// <summary>Why a reorg onto <paramref name="remote"/> at the divergence must not cross the ratified record this node's chain is under, or null.</summary>
        public static string? CrossingRefusal(CasterMembershipRecord? head, long divergenceHeight, long tipHeight, Block? remote, Func<long, CasterMembershipRecord?> bySeq)
        {
            // The newest election at or above the divergence that this chain has started, however many ordinary records followed it.
            for (var r = head; r != null && r.EffectiveFromHeight >= divergenceHeight; r = bySeq(r.RecordSeq - 1))
            {
                if (!IsElectionRecord(r) || !Active(r.EffectiveFromHeight) || r.EffectiveFromHeight > tipHeight) continue;
                if (CarriedRung(remote) is { } rung && rung <= r.Rung) return null;
                return $"this chain is under the ratified record seq {r.RecordSeq} from height {r.EffectiveFromHeight}, and the other branch diverges at {divergenceHeight} without a record that outranks it";
            }
            return null;
        }

        /// <summary>A seed reset may replace a rung that was ratified and never started, once this long has shown no rung can follow it (too few electors left alive).</summary>
        public const long ResetAfterElectionSeconds = 1_200;

        /// <summary>
        /// Whether a seed reset of the same predecessor may take the place of this record: a sibling, so the rung that never
        /// started leaves the record chain altogether. On top of it the reset would strand every node that does not hold
        /// that one rung, and no block would ever carry it. The election outranks the reset until the time has passed, and after that while it has its own time to begin
        /// (<see cref="HasItsTime"/>): the seeds propose their reset every few minutes, and anyone can announce one they signed.
        /// </summary>
        public static bool ResetMayReplace(CasterMembershipRecord head, CasterMembershipRecord reset, long tipHeight, long tipAgeSeconds) =>
            ElectionNotStarted(head, tipHeight) && reset.ChangeType == CasterMembershipStore.BootstrapResetChangeType
            && reset.RecordSeq == head.RecordSeq && reset.EffectiveFromHeight == tipHeight + 1
            && string.Equals(reset.PrevRecordHash, head.PrevRecordHash, StringComparison.OrdinalIgnoreCase)
            && tipAgeSeconds >= ResetAfterElectionSeconds && !HasItsTime(head);

        /// <summary>
        /// How long an election keeps the seeds' reset out past <see cref="ResetAfterElectionSeconds"/>, and the reset an election that was made before it. Those who are there
        /// begin within seconds of hearing of it. An election that never begins gets ten minutes from the electors (<see cref="CommitteeWordSeconds"/>), so the seeds have the rest of them.
        /// </summary>
        internal const long BeginSeconds = 300;

        /// <summary>A later rung is collected in the two minutes after it opens (VreeService.RungsToCollect), and signed from the minute before it.</summary>
        private const int RungsOpen = 3;

        /// <summary>The first rung this node signed, and when it did, if it had neither signed it nor seen it ratified before.</summary>
        private sealed record FirstRungSigned(string RecordHash, long At);
        private static volatile FirstRungSigned? _firstRungSigned;
        internal static void NoteFirstRungSigned(CasterMembershipRecord record) => _firstRungSigned = new FirstRungSigned(ConsensusMessageFormatter.NormalizeHash(record.RecordHash), TimeUtil.GetTime());

        /// <summary>
        /// When this rung opened by the tip's own time: nobody signs it a minute before that (rule 6), whoever shows it when. Rung 0 is collected late too, so its number does not say
        /// when it was made: it counts from when this node signed it, and as made long ago if it did not or no longer knows.
        /// </summary>
        private static long OpenedAt(CasterMembershipRecord election) =>
            election.Rung <= 0 ? _firstRungSigned is { } signed && signed.RecordHash == ConsensusMessageFormatter.NormalizeHash(election.RecordHash) ? signed.At : 0
            : (Globals.LastBlock?.Timestamp ?? 0) + ElectSeconds + RungSeconds * (election.Rung - (election.ChangeType == ScheduledRotationChangeType ? 1L : 0L));

        /// <summary>
        /// Whether this election has its time to begin still: from when its rung opened, or from when this node saw it first if that was later (<see cref="CountsFromSeen"/>), or
        /// took it again in place of the reset where there is no other (<see cref="MayTakeResetsPlace"/>).
        /// </summary>
        private static bool HasItsTime(CasterMembershipRecord election)
        {
            var from = OpenedAt(election);
            if (_ratifiedNoted.TryGetValue(ConsensusMessageFormatter.NormalizeHash(election.RecordHash), out var seen) && CountsFromSeen(election, seen.At)) from = Math.Max(from, seen.At);
            if (_resetTaken?.Again is { } again && again.RecordHash == ConsensusMessageFormatter.NormalizeHash(election.RecordHash)) from = Math.Max(from, again.At);
            return TimeUtil.GetTime() - from < BeginSeconds;
        }

        /// <summary>
        /// Whether an election seen first at this time may have been made then. Its members take it so whatever its rung: a collector that restarted since the chain stopped is some rungs
        /// behind, and they are to begin. Any other elector does unless nobody collected the rung any more by its own clock. A node that is no elector, as a seed may be, goes by the tip's
        /// time as well, which a restart does not change: it could be shown one after the other of those that never began.
        /// </summary>
        private static bool CountsFromSeen(CasterMembershipRecord election, long seenAt)
        {
            var (self, rotation) = (Globals.ValidatorAddress ?? "", election.ChangeType == ScheduledRotationChangeType);
            return election.Casters.Any(c => c.Address == self)
                || (CollectedStill(election.Rung, rotation, seenAt, StallSeconds())
                    && (CollectedStill(election.Rung, rotation, seenAt, TipTimestampAgeSeconds()) || VreeService.CurrentView()?.Epoch.Electors.ContainsKey(self) == true));
        }

        /// <summary>Whether somebody may still have collected this rung at that time, on a chain that has stood for <paramref name="stood"/> seconds by now.</summary>
        private static bool CollectedStill(int rung, bool rotation, long at, long stood) => rung <= 0 || rung + RungsOpen > ClockRungAt(stood - (TimeUtil.GetTime() - at), rotation);

        /// <summary>
        /// When this node took the seeds' reset of a stall: the first time and the last. The time before <see cref="ResetAfterElectionSeconds"/> does not count, as any election
        /// outranks it then. <paramref name="Holds"/>: it was taken after that, and the electors leave the seeds the time after the first to produce (<see cref="WithinRatifiedHold"/>).
        /// <paramref name="Again"/>: the election from before it that took its place since, and when, with five electors at most.
        /// </summary>
        private sealed record ResetTaken(string RecordHash, long First, long Last, bool Holds, (string RecordHash, long At)? Again = null);
        private static volatile ResetTaken? _resetTaken;
        private static ResetTaken? TakenAt(CasterMembershipRecord reset) => _resetTaken is { } taken && taken.RecordHash == ConsensusMessageFormatter.NormalizeHash(reset.RecordHash) ? taken : null;

        /// <summary>This node put a record in. If it is the seeds' reset it has its time from now (<see cref="MayTakeResetsPlace"/>).</summary>
        internal static void NoteTaken(CasterMembershipRecord record, long tipAgeSeconds)
        {
            if (record.ChangeType != CasterMembershipStore.BootstrapResetChangeType) return;
            var hash = ConsensusMessageFormatter.NormalizeHash(record.RecordHash);
            var from = TimeUtil.GetTime() + Math.Max(0, ResetAfterElectionSeconds - tipAgeSeconds);
            var before = TakenAt(record);
            _resetTaken = new ResetTaken(hash, before?.First ?? from, from, before?.Holds == true || tipAgeSeconds >= ResetAfterElectionSeconds);
        }

        /// <summary>
        /// Whether an election takes the place of the seeds' reset of the same stall that this node holds. Until <see cref="ResetAfterElectionSeconds"/> it outranks it. After that
        /// the reset is there because the elections so far led to nothing, and whoever holds one of those can announce it again at any time: it must not undo the reset.
        /// An election takes the place that has its time to begin still (<see cref="HasItsTime"/>) and can (<see cref="CanBegin"/>). For five minutes from the first time this node
        /// took the reset it must have been made since, too, and its rung says when that was: it was still collected when the reset came. Not for longer, however often the reset
        /// is taken again: its seeds may not answer either. Any other election takes it once the reset had five minutes since it was taken last. With five electors at most there
        /// is no other, so it has five minutes too then, or whoever shows the reset again at once would keep the five from ever beginning. With more another rung is elected.
        /// A reset held from before a restart counts from the first time an election asks for its place.
        /// </summary>
        internal static bool MayTakeResetsPlace(CasterMembershipRecord election, CasterMembershipRecord reset, long tipAgeSeconds)
        {
            if (tipAgeSeconds < ResetAfterElectionSeconds) return true;
            var now = TimeUtil.GetTime();
            var taken = TakenAt(reset) ?? (_resetTaken = new ResetTaken(ConsensusMessageFormatter.NormalizeHash(reset.RecordHash), now, now, false));
            if (!HasItsTime(election) || !CanBegin(election))
            {
                if (now - taken.Last < BeginSeconds) return false;
                if (VreeService.CurrentView()?.Epoch.Ranked.Count <= RungSize) _resetTaken = taken with { Again = (ConsensusMessageFormatter.NormalizeHash(election.RecordHash), now) };
                return true;
            }
            return now - taken.First >= BeginSeconds || OpenedAt(election) + RungsOpen * RungSeconds > taken.First;
        }

        /// <summary>Whether a record is a ratified rung that has not produced its first block.</summary>
        public static bool ElectionNotStarted(CasterMembershipRecord? record, long tipHeight) =>
            IsElectionRecord(record) && record!.EffectiveFromHeight > tipHeight && Active(record.EffectiveFromHeight);

        // ── Seen ratified ───────────────────────────────────────────────────────────────────────

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _ratifiedSeen = new(StringComparer.Ordinal);

        /// <summary>A ratified record this node saw: when it saw it first, the height its members begin at, which rung it is and the members it seats.</summary>
        private sealed record Rung(string EpochHash, long At, long From, int Number, List<string> Members);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Rung> _ratifiedNoted = new(StringComparer.Ordinal);
        /// <summary>The rungs seen that have not begun, until this node has passed them on (<see cref="TakeToPassOn"/>).</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CasterMembershipRecord> _toPassOn = new(StringComparer.Ordinal);

        /// <summary>As below, for a ratified record whose members are to begin: they have a limited time for it from now (<see cref="NeverBegan"/>), also when this node holds another rung.</summary>
        public static void NoteRatified(CasterMembershipRecord record) => NoteRatified(record.EpochHash, record.RecordHash, null, record);

        /// <summary>
        /// This node saw a valid ratified record for the election bound to this hash. Each record starts the hold once: replaying an old one must not
        /// extend it for ever. Nor must one rung after another with the same members: one that seats nobody new starts no hold, and nor does one whose members
        /// cannot begin (<see cref="CanBegin"/>). Those that never began could have themselves elected again with one new member at a time. Nor does one that nobody
        /// collects any more by this node's clock: whoever kept some back could show the next as each hold ends.
        /// </summary>
        public static void NoteRatified(string? epochHash, string? recordHash, long? nowUnix = null, CasterMembershipRecord? record = null)
        {
            if (string.IsNullOrEmpty(epochHash) || string.IsNullOrEmpty(recordHash)) return;
            // The signed payload lowercases the epoch hash, so a relay can recase it: key on the canonical spelling.
            epochHash = ConsensusMessageFormatter.NormalizeHash(epochHash);
            recordHash = ConsensusMessageFormatter.NormalizeHash(recordHash);
            if (_ratifiedSeen.Count > 64) { _ratifiedSeen.Clear(); _ratifiedNoted.Clear(); _toPassOn.Clear(); }
            var now = nowUnix ?? TimeUtil.GetTime();
            var members = record?.Casters?.Select(c => c.Address).ToList() ?? new List<string>();
            var seated = _ratifiedNoted.Values.Where(r => r.EpochHash == epochHash).SelectMany(r => r.Members).ToHashSet(StringComparer.Ordinal);
            if (!_ratifiedNoted.TryAdd(recordHash, new Rung(epochHash, now, record?.EffectiveFromHeight ?? -1, record?.Rung ?? 0, members))) return;
            if (members.Count == 0 || (!members.All(seated.Contains) && CanBegin(record!) && CollectedStill(record!.Rung, record.ChangeType == ScheduledRotationChangeType, now, StallSeconds()))) _ratifiedSeen[epochHash] = now;
            else _ratifiedSeen.TryAdd(epochHash, now - RatifiedHoldSeconds);                             // seen, and its hold is over (WithinRatifiedHold)
            if (ElectionNotStarted(record, Globals.LastBlock?.Height ?? -1)) _toPassOn[recordHash] = record!;
        }

        /// <summary>
        /// Whether a quorum of these members can make a block, for all this node knows: its own fresh probe did not find so many of them down, those that had their time without
        /// beginning among them (<see cref="NeverBegan"/>). Without a fresh probe it goes by the members of all rungs it saw that long ago.
        /// </summary>
        private static bool CanBegin(CasterMembershipRecord record)
        {
            var down = VreeService.FoundDown() ?? _ratifiedNoted.Values
                .Where(r => r.EpochHash == ConsensusMessageFormatter.NormalizeHash(record.EpochHash) && r.From == record.EffectiveFromHeight && TimeUtil.GetTime() - r.At >= CommitteeWordSeconds)
                .SelectMany(r => r.Members).ToHashSet(StringComparer.Ordinal);
            return record.Casters.Count(c => !down.Contains(c.Address)) >= ConsensusQuorum.Required(record.Casters.Count);
        }

        /// <summary>Whether this node saw this very record ratified, held here or not.</summary>
        internal static bool SawRecord(CasterMembershipRecord record) => _ratifiedNoted.ContainsKey(ConsensusMessageFormatter.NormalizeHash(record.RecordHash));

        /// <summary>Whether this node saw a ratified rung of the election <paramref name="epochHash"/> for the block at <paramref name="height"/>, also one it does not hold (<see cref="RatifiedIn"/>): it does not seat this node, and another record has its place.</summary>
        internal static bool SawRatified(string epochHash, long height) =>
            RatifiedIn(epochHash)?.EffectiveFromHeight == height || _ratifiedNoted.Values.Any(r => r.From == height && r.EpochHash == ConsensusMessageFormatter.NormalizeHash(epochHash));

        /// <summary>
        /// Whether rung 0 of this election still has its turn to come for the block at <paramref name="height"/>: no rung was ratified for it, or one was that had its
        /// time and never began (<see cref="NeverBegan"/>), and rung 0 was not. It has one turn whatever a later rung is about to do: the five that one
        /// seats may collect nothing, or some electors may know of a rung the others do not, and then they agree on no later one.
        /// </summary>
        internal static bool FirstRungIsDue(string epochHash, long height)
        {
            if (!SawRatified(epochHash, height)) return true;
            var seen = _ratifiedNoted.Values.Where(r => r.EpochHash == ConsensusMessageFormatter.NormalizeHash(epochHash) && r.From == height).ToList();
            return seen.Any(r => TimeUtil.GetTime() - r.At >= CommitteeWordSeconds) && seen.All(r => r.Number > 0);
        }

        /// <summary>
        /// Whether this node holds a ratified rung of this election with these very members for the same height, which leaves no need for this one. A member that
        /// collected it as well sent everyone the same five again each minute. A rung it only saw does not count: one the chain went on without is held by nobody,
        /// and may have to be collected again. Nor does a later one with other members: when those never begin, the first five may be the only others there are.
        /// Nor does it when a later one was seen: then it is their turn again, and only a rung of its own says when they had it (<see cref="NeverBegan"/>).
        /// </summary>
        internal static bool HoldsSameMembers(CasterMembershipRecord record) =>
            RatifiedIn(record.EpochHash) is { } held && held.EffectiveFromHeight == record.EffectiveFromHeight
                && held.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal).SetEquals(record.Casters.Select(c => c.Address))
                && (held.Rung == record.Rung || !_ratifiedNoted.Values.Any(r => r.EpochHash == ConsensusMessageFormatter.NormalizeHash(record.EpochHash) && r.From == record.EffectiveFromHeight && r.Number > held.Rung));

        /// <summary>
        /// Whether the rung of this election that was seen last has these very members and they have their time to begin still. The collector of a later rung goes by that when it
        /// has no place in the rung: it holds an earlier one then, or none (<see cref="HoldsSameMembers"/>), and would have the same five ratified again. While it holds the seeds' reset
        /// it goes by that for the three minutes after it took it, with a place in the rung or not, or the same five would take the seeds' time to produce. After them it does
        /// not: a rung made before the reset does not take its place (<see cref="MayTakeResetsPlace"/>). One that was shown when nobody collected it any more does
        /// not count, unless it seats this node: its members give it its time (<see cref="CountsFromSeen"/>).
        /// </summary>
        internal static bool SameMembersHaveTheirTime(CasterMembershipRecord record, bool seatsThisNode) =>
            (CasterMembershipStore.HeldElection() is { ChangeType: CasterMembershipStore.BootstrapResetChangeType } reset ? TimeUtil.GetTime() - (TakenAt(reset)?.Last ?? 0) < RatifiedHoldSeconds : !seatsThisNode)
            && _ratifiedNoted.Values.Where(r => r.EpochHash == ConsensusMessageFormatter.NormalizeHash(record.EpochHash) && r.From == record.EffectiveFromHeight
                && (r.Members.Contains(Globals.ValidatorAddress ?? "") || CollectedStill(r.Number, record.ChangeType == ScheduledRotationChangeType, r.At, StallSeconds()))).MaxBy(r => r.Number) is { } last
                && TimeUtil.GetTime() - last.At < CommitteeWordSeconds && last.Members.ToHashSet(StringComparer.Ordinal).SetEquals(record.Casters.Select(c => c.Address));

        /// <summary>The rungs of this election seen since the last call, each once; those of other elections are dropped.</summary>
        internal static List<CasterMembershipRecord> TakeToPassOn(string epochHash)
        {
            var seen = new List<CasterMembershipRecord>();
            foreach (var hash in _toPassOn.Keys.ToList())
                if (_toPassOn.TryRemove(hash, out var record) && ConsensusMessageFormatter.NormalizeHash(record.EpochHash) == ConsensusMessageFormatter.NormalizeHash(epochHash)) seen.Add(record);
            return seen;
        }

        /// <summary>
        /// Whether a ratified rung of this election was seen within the hold. A record held from before a restart counts from the restart. The same after this node took the seeds'
        /// reset past <see cref="ResetAfterElectionSeconds"/>, once, for the seeds to produce.
        /// </summary>
        public static bool WithinRatifiedHold(CasterMembershipRecord? head, string epochHash, long nowUnix)
        {
            epochHash = ConsensusMessageFormatter.NormalizeHash(epochHash);
            head = UnderHolds(head, CasterMembershipStore.GetBySeq);
            if (head?.ChangeType == CasterMembershipStore.BootstrapResetChangeType && TakenAt(head) is { Holds: true } taken && nowUnix - taken.First < RatifiedHoldSeconds)
                return true;
            if (IsElectionRecord(head) && ConsensusMessageFormatter.NormalizeHash(head!.EpochHash) == epochHash && !_ratifiedSeen.ContainsKey(epochHash))
                _ratifiedSeen[epochHash] = nowUnix;
            return _ratifiedSeen.TryGetValue(epochHash, out var seen) && nowUnix - seen < RatifiedHoldSeconds;
        }

        /// <summary>
        /// The members of this election's rungs that were ratified and made no block for <see cref="CommitteeWordSeconds"/> since: for a later rung
        /// they are down, whatever they answer (<see cref="DownAmong"/>). Three of them can say that they are casting and never begin.
        /// Read from every rung this node saw, each from when it saw it first, and not only from the one it holds: a node keeps an earlier rung than one
        /// that does not seat it, and the same five may be ratified again for one rung after the other. One held from before a restart counts from there.
        /// The latest rung always counts, and each one before it while that leaves five to elect. With only the latest, two such rungs would take each other's
        /// place for good. With all of them few electors run out: the last five would stay for good, and those that were off when the first rungs were to begin
        /// would never get their turn.
        /// A later rung has to replace somebody, so the first of the ranking is down too once some rung never began and none of the first five sat in one that counts.
        /// Not while it sits itself in the rung seen last and that has its time still: an earlier one running out must not take a seat from those elected since.
        /// Nor later than twice that time after the first rung seen: rungs that were ratified before and are shown one after the other would put it off again and again.
        /// Asked of the rungs alone, not of who answers: a dishonest one could answer some electors and not others, and they would never agree on whom to replace.
        /// So it is from the lapse, ratified or not, while a rotation's rung 0 cannot take effect at the next block (the last committee stopped before the handover,
        /// or the chain went on without the rung), and where it could, once it is collected no more (VreeService.RungsToCollect) and no rung was ratified. Only one,
        /// as few electors leave few to take a place, and those are for the members that are off.
        /// </summary>
        internal static HashSet<string> NeverBegan(CasterMembershipRecord? head, ElectionView view, long nowUnix)
        {
            var epochHash = ConsensusMessageFormatter.NormalizeHash(view.Epoch.EpochHash);
            var seen = _ratifiedNoted.Values.ToList();
            head = UnderHolds(head, CasterMembershipStore.GetBySeq);
            if (IsElectionRecord(head) && !_ratifiedNoted.ContainsKey(ConsensusMessageFormatter.NormalizeHash(head!.RecordHash)) && _ratifiedSeen.TryGetValue(epochHash, out var since))
                seen.Add(new Rung(ConsensusMessageFormatter.NormalizeHash(head.EpochHash), since, head.EffectiveFromHeight, head.Rung, head.Casters.Select(c => c.Address).ToList()));

            seen = seen.Where(r => r.EpochHash == epochHash && r.From == view.TipHeight + 1).ToList();
            var last = seen.OrderBy(r => r.At).ThenBy(r => r.Number).LastOrDefault();
            var firstHasItsTime = last != null && nowUnix - last.At < CommitteeWordSeconds && nowUnix - seen.Min(r => r.At) < 2 * CommitteeWordSeconds
                && view.Epoch.Ranked.Take(1).Any(last.Members.Contains);

            var never = new HashSet<string>(StringComparer.Ordinal);
            if (view.TipAgeSeconds >= CommitteeWordSeconds)
                foreach (var rung in seen.Where(r => nowUnix - r.At >= CommitteeWordSeconds).OrderByDescending(r => r.Number))
                {
                    if (never.Count > 0 && view.Epoch.Ranked.Count(a => !never.Contains(a) && !rung.Members.Contains(a)) < RungSize) break;
                    never.UnionWith(rung.Members);
                }
            if ((never.Count > 0 && !firstHasItsTime && !Composition(view.Epoch.Ranked, null).Any(never.Contains))
                || (view.IsRotation && view.TipHeight >= view.LapseHeight && (view.EffectiveFor(0) != view.TipHeight + 1 || (view.ClockRung > 1 && !SawRatified(epochHash, view.TipHeight + 1)))))
                never.UnionWith(view.Epoch.Ranked.Take(1));
            return never;
        }
    }
}
