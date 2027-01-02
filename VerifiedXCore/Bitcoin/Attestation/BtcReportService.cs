using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation.Net;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// The signatures validators have given for reports, as this node holds them (plan 3.4, steps 2 and 3). Memory
    /// only: a signature that is lost is asked for again. A signature is kept only when it is valid and its signer is
    /// in the stored signer set of the epoch it names, so nothing here can be filled by a stranger.
    /// </summary>
    public static class BtcReportSignatures
    {
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> ByReport = new(StringComparer.Ordinal);
        /// <summary>
        /// The reports this node has itself planned in the last two hours: the only ones it takes signatures for. A
        /// signature for any other hash is of no use to this node and costs a check, and old signatures (public once
        /// mined, valid for ever for their hash) must not take the place of the ones for the report in hand.
        /// </summary>
        private static readonly ConcurrentDictionary<string, DateTime> Planned = new(StringComparer.Ordinal);

        /// <summary>This node has planned this report: its signatures are kept until the report is two hours old.</summary>
        public static void NotePlanned(string reportHash)
        {
            if (string.IsNullOrEmpty(reportHash)) return;
            Planned[reportHash] = DateTime.UtcNow;
            if (Planned.Count > 256)
                foreach (var old in Planned.Where(p => DateTime.UtcNow - p.Value > TimeSpan.FromHours(2)).ToList())
                {
                    Planned.TryRemove(old.Key, out _);
                    // Its signatures go with it.
                    foreach (var key in ByReport.Keys.Where(k => k.StartsWith(old.Key + "|", StringComparison.Ordinal)).ToList())
                        ByReport.TryRemove(key, out _);
                }
        }

        private static string Key(string reportHash, long epoch) => $"{reportHash}|{epoch}";

        /// <summary>
        /// Signatures already found invalid, so that the same one sent again costs nothing. Keyed by the signature itself
        /// as well as its report and signer: keyed without it, anyone could send junk under a member's address and have
        /// that member's real signature refused.
        /// </summary>
        private static readonly ConcurrentDictionary<string, byte> KnownInvalid = new(StringComparer.Ordinal);
        private const int MaxKnownInvalid = 4096;

        private static string InvalidKey(string key, string address, string signature) =>
            $"{key}|{address}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)))}";

        public const string NotPlannedReason = "this node has not planned that report";
        public const string NotValidReason = "the signature is not valid";
        public const string NoBudgetReason = "too many signatures to check from this source; ask again later";

        /// <summary>
        /// Checks a signature and keeps it. <paramref name="tipHeight"/> is this node's VFX tip. Only a signature for a
        /// report this node has planned is checked: a signature for any other hash is of no use to it, and checking one
        /// costs a few milliseconds. <paramref name="mayCheck"/>, when given, is asked just before
        /// a signature would be checked, and a false answer refuses it unchecked (a caller's budget).
        /// </summary>
        public static (bool Ok, string Why) Accept(string? reportHash, long epoch, string? address, string? signature, long tipHeight, LiteDatabase? db = null, Func<bool>? mayCheck = null)
        {
            if (reportHash == null || reportHash.Length != 64 || !reportHash.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return (false, "not a report hash");
            if (string.IsNullOrEmpty(address) || string.IsNullOrEmpty(signature) || signature.Length > 512)
                return (false, "no signature");
            // Only the spelling a signer writes, whatever the height: a report carries the signatures held here, and the
            // mempool takes a report's signatures only in that spelling (BtcAttestTxValidator.AdmissionSignatureShapeError).
            // A respelled copy held first would keep the real one out.
            var halves = signature.Split('.', 2);
            if (halves.Length != 2 || !VerifiedXCore.Services.SignatureSpelling.IsCanonical(halves[0], halves[1]))
                return (false, "the signature is not in its one spelling");
            var current = BtcAttestRules.EpochOf(tipHeight);
            if (epoch < 0 || (epoch != current && epoch != current - 1))
                return (false, $"epoch {epoch} is not the current epoch ({current}) or the one before it");
            var signers = SignerAddresses(epoch, tipHeight, db);
            if (signers == null || !signers.Contains(address))
                return (false, $"{address} is not a signer in epoch {epoch}");
            // A signer's signature already held for this report is not checked again: copies of it (hundreds in one
            // answer from another validator) cost nothing (fourth review, round 2).
            if (ByReport.TryGetValue(Key(reportHash, epoch), out var already) && already.ContainsKey(address))
                return (true, "held");
            var key = Key(reportHash, epoch);
            if (!Planned.ContainsKey(reportHash))
                return (false, NotPlannedReason);
            var invalidKey = InvalidKey(key, address, signature);
            if (KnownInvalid.ContainsKey(invalidKey))
                return (false, NotValidReason);
            if (mayCheck != null && !mayCheck())
                return (false, NoBudgetReason);
            if (!VerifiedXCore.Services.SignatureService.VerifySignature(address, BtcReport.SigningMessage(reportHash), signature))
            {
                if (KnownInvalid.Count >= MaxKnownInvalid) KnownInvalid.Clear();
                KnownInvalid[invalidKey] = 0;
                return (false, NotValidReason);
            }

            ByReport.GetOrAdd(key, _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal)).TryAdd(address, signature);
            return (true, "");
        }

        /// <summary>The signers of the epochs asked about at one tip (its height and block hash), as read from one database.</summary>
        private sealed record SignerSetsAtTip(LiteDatabase Db, long Height, string Hash, ConcurrentDictionary<long, Lazy<HashSet<string>?>> ByEpoch);
        private static SignerSetsAtTip? _signerSets; // a reference: read atomically, replaced under the lock below
        private static readonly object SignerSetsGate = new();

        /// <summary>Tests only: how many times an epoch's signer set was read from the database.</summary>
        internal static int SignerSetReadsForTests;

        /// <summary>
        /// The addresses of an epoch's signer set, or null when none is stored. Every signature handed to this node asks,
        /// refused ones included, and the stored record also holds its members' endorsements, so from the node's own
        /// database it is read once for each epoch at a tip: a set changes only as a block is applied or undone, and
        /// either gives the node another tip. Read each time from a database that is handed in, and while the tip named
        /// is not this node's last block.
        /// </summary>
        private static HashSet<string>? SignerAddresses(long epoch, long tipHeight, LiteDatabase? db)
        {
            var last = Globals.LastBlock;
            var own = db == null ? BtcAttestStore.Db : null;
            if (own == null || last == null || last.Height != tipHeight || string.IsNullOrEmpty(last.Hash))
                return ReadSignerAddresses(epoch, db);
            bool Current(SignerSetsAtTip? sets) => sets != null && ReferenceEquals(sets.Db, own) && sets.Height == tipHeight && string.Equals(sets.Hash, last.Hash, StringComparison.Ordinal);
            var held = _signerSets;
            if (!Current(held))
                lock (SignerSetsGate)
                {
                    held = _signerSets;
                    if (!Current(held))
                        _signerSets = held = new SignerSetsAtTip(own, tipHeight, last.Hash, new ConcurrentDictionary<long, Lazy<HashSet<string>?>>());
                }
            // One read for callers that ask at once: the first reads, the others wait for what it read.
            var read = held!.ByEpoch.GetOrAdd(epoch, e => new Lazy<HashSet<string>?>(() => ReadSignerAddresses(e, null)));
            HashSet<string>? signers;
            try { signers = read.Value; }
            catch { held.ByEpoch.TryRemove(new KeyValuePair<long, Lazy<HashSet<string>?>>(epoch, read)); throw; }
            // An epoch without a stored set is asked for again: its set may be stored by the block being applied.
            if (signers == null) held.ByEpoch.TryRemove(new KeyValuePair<long, Lazy<HashSet<string>?>>(epoch, read));
            return signers;
        }

        private static HashSet<string>? ReadSignerAddresses(long epoch, LiteDatabase? db)
        {
            Interlocked.Increment(ref SignerSetReadsForTests);
            var set = BtcAttestStore.SignerSet(epoch, db);
            return set == null ? null : new HashSet<string>(set.Addresses, StringComparer.Ordinal);
        }

        /// <summary>Drops the signer sets kept from the node's own database: one of them has been written, or all were removed.</summary>
        internal static void ForgetSignerSets() => _signerSets = null;

        /// <summary>The signatures held for a report, in address order.</summary>
        public static List<BtcReportSignature> For(string reportHash, long epoch) =>
            ByReport.TryGetValue(Key(reportHash, epoch), out var held)
                ? held.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => new BtcReportSignature { ValidatorAddress = s.Key, Signature = s.Value }).ToList()
                : new List<BtcReportSignature>();

        public static void Clear()
        {
            ByReport.Clear();
            Planned.Clear();
            KnownInvalid.Clear();
            JunkAnswers.Clear();
            ForgetSignerSets();
        }

        /// <summary>
        /// Answers with an invalid signature a member may give this node in one epoch before its answers are no longer
        /// read. An honest member answers only with signatures it has checked itself, so it gives none.
        /// </summary>
        public const int MaxJunkAnswersPerMemberAnEpoch = 3;
        private static readonly ConcurrentDictionary<string, int> JunkAnswers = new(StringComparer.Ordinal);

        private static string JunkKey(long epoch, string member) => $"{epoch}|{member}";

        /// <summary>Whether this member's answers are still read in this epoch.</summary>
        public static bool ReadsAnswersFrom(long epoch, string member) =>
            !JunkAnswers.TryGetValue(JunkKey(epoch, member), out var junk) || junk < MaxJunkAnswersPerMemberAnEpoch;

        /// <summary>Counts an answer from this member that carried an invalid signature.</summary>
        public static void NoteJunkAnswer(long epoch, string member)
        {
            if (JunkAnswers.Count > 4096) JunkAnswers.Clear();
            JunkAnswers.AddOrUpdate(JunkKey(epoch, member), 1, (_, n) => n + 1);
        }
    }

    /// <summary>
    /// How many report signatures one source may have this node check, a minute, on the signature route. The route needs
    /// no authentication (a signature is kept only when it is valid), so without a budget one host could keep a
    /// validator's cores busy checking junk. A validator posts its own signature once for each report, so an honest one
    /// stays far below it. A source is an IPv4 address or an IPv6 /64.
    /// <para>
    /// A budget per source alone is no bound: a party holding many addresses (one IPv6 /48 is 65,536 /64s) gets one
    /// for each. So a signature posted from the address its member is registered at is counted
    /// against that member alone, and every other caller's are also counted against one budget they share
    /// (<see cref="ChecksAMinuteFromOthers"/>). The checks a node makes a minute are then bounded by its signer set's
    /// size, whatever the number of callers. A member posting from another address only shares the others' budget,
    /// and its signature still reaches this node in its answer to this node's own post.
    /// </para>
    /// </summary>
    public static class BtcReportSignatureBudget
    {
        public const int ChecksPerSourceAMinute = 60;
        /// <summary>Checks a minute for every caller that is not the named member at its registered address, together.</summary>
        public const int ChecksAMinuteFromOthers = 120;
        private const string OthersKey = "others";

        /// <summary>Tests only: the address a member is registered at (default: the validator registry at the tip).</summary>
        internal static Func<string, long, string?>? RegisteredIpForTests;

        /// <summary>Each active validator's registered address, as read at one tip (its height and block hash).</summary>
        private sealed record RegisteredIps(long Height, string Hash, Dictionary<string, string> ByMember);
        private static RegisteredIps? _registeredIps; // a reference: read and replaced atomically

        /// <summary>Tests only: how many times the registry was read for the members' addresses.</summary>
        internal static int RegistryReadsForTests;

        private static string? RegisteredIp(string member, long tip)
        {
            if (RegisteredIpForTests != null) return RegisteredIpForTests(member, tip);
            // Read once per tip: every post on the route asks, refused ones included, and reading the registry copies
            // every validator.
            var last = Globals.LastBlock;
            var hash = last != null && last.Height == tip ? last.Hash : null;
            var held = _registeredIps;
            if (held == null || hash == null || held.Height != tip || !string.Equals(held.Hash, hash, StringComparison.Ordinal))
            {
                System.Threading.Interlocked.Increment(ref RegistryReadsForTests);
                var byMember = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var v in VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidatorsAt(tip))
                    if (!string.IsNullOrWhiteSpace(v.ValidatorAddress) && !string.IsNullOrWhiteSpace(v.IPAddress))
                        byMember[v.ValidatorAddress] = v.IPAddress.Trim().Replace("::ffff:", "");
                held = new RegisteredIps(tip, hash ?? "", byMember);
                if (hash != null) _registeredIps = held;
            }
            return held.ByMember.TryGetValue(member, out var ip) ? ip : null;
        }

        /// <summary>
        /// Takes one check for a signature named for <paramref name="member"/> and posted by <paramref name="caller"/>:
        /// from that member's own budget when the caller is the address it is registered at, otherwise from the caller's
        /// network's budget and the budget all such callers share.
        /// </summary>
        public static bool TryTakeFor(string member, System.Net.IPAddress? caller, long tip)
        {
            var callerText = VerifiedXCore.Utilities.RemoteIp.Text(caller);
            if (callerText != null && !string.IsNullOrEmpty(member))
            {
                string? registered;
                try { registered = RegisteredIp(member, tip); }
                catch { registered = null; } // unreadable registry: the caller is budgeted as anyone else
                // A member's own budget is a validator's slice: only for one that holds a locked bond at the tip, as on every
                // FROST route (FrostConnectionLimits.HoldsLockedBond), not for a registration alone.
                if (registered != null && System.Net.IPAddress.TryParse(registered, out var at)
                    && string.Equals(VerifiedXCore.Utilities.RemoteIp.Text(at), callerText, StringComparison.Ordinal)
                    && VerifiedXCore.Bitcoin.FROST.FrostConnectionLimits.HoldsLockedBondOrFalse(member))
                    return TryTakeMember(member);
            }
            var source = VerifiedXCore.Utilities.RemoteIp.Group(caller, v4Bits: 32) ?? "unknown";
            // The shared budget is taken last, so a source past its own never uses it up for the rest.
            return TryTake("source:" + source) && TryTake(OthersKey, ChecksAMinuteFromOthers);
        }
        /// <summary>Sources tracked at once. Settable for tests only.</summary>
        internal static int MaxSources = 10_000;
        private static readonly Dictionary<string, (long WindowStartMs, int Used)> Used = new(StringComparer.Ordinal);
        /// <summary>Tests only.</summary>
        internal static Func<long> NowMs = () => Environment.TickCount64;

        /// <summary>
        /// Members' own budgets, kept apart from the sources' table so that many sources filling theirs never refuse a
        /// member at its registered address. A key here is only ever an active validator at its registered address, so
        /// the table is bounded by the signer set; finished minutes are dropped once it holds
        /// <see cref="MemberEntriesBeforePruning"/>.
        /// </summary>
        private static readonly Dictionary<string, (long WindowStartMs, int Used)> UsedByMembers = new(StringComparer.Ordinal);
        internal const int MemberEntriesBeforePruning = 1_000;

        public static bool TryTake(string source) => TryTake(source, ChecksPerSourceAMinute);

        /// <summary>
        /// The budgets of a route other than the report route, in tables of its own: sources filling one route's table never
        /// refuse a new source on another. As on the report route, a signer posting from the address it is known at is
        /// counted against itself alone, and every other caller against its source and the budget all of them share.
        /// </summary>
        private sealed class RouteBudgets
        {
            internal readonly Dictionary<string, (long WindowStartMs, int Used)> Signers = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, (long WindowStartMs, int Used)> Sources = new(StringComparer.Ordinal);
        }

        /// <summary>A key holder's word of where it is (FrostHolderEndpoints): known at the address of the word held for it.</summary>
        private static readonly RouteBudgets ForHolderAddresses = new();
        /// <summary>A seat's or caster's request for a seat's burn attestation (BurnAttestations.SignAskedAsync): known at its registered address.</summary>
        private static readonly RouteBudgets ForBurnAsks = new();
        /// <summary>A caster's proposal or confirmation of a burn exit (BurnExitConsensusService), sent from anywhere but a caster's address.</summary>
        private static readonly RouteBudgets ForBurnExits = new();

        private static bool TryTakeOn(RouteBudgets route, string? signer, bool atSignersAddress, System.Net.IPAddress? caller, string? placedAsValidator = null)
        {
            // A key here is only a signer the route already found to be one (a recorded holder, a seat or a caster) at its
            // own address, so the table is bounded by those; finished minutes are dropped once it holds MemberEntriesBeforePruning.
            if (atSignersAddress && !string.IsNullOrEmpty(signer)) return TryTake(route.Signers, signer, ChecksPerSourceAMinute, capacity: null);
            // A connection the FROST server placed as a bonded validator's (FrostConnectionLimits: a locked bond at the tip,
            // at the address its registration or last heartbeat named) is counted by that address alone, never in the budget
            // every other caller shares: a holder that has just exited, whose word is not held yet, was refused there
            // whenever two junk senders kept it used. The addresses are bounded by the bonds, each a locked stake.
            if (!string.IsNullOrEmpty(placedAsValidator)) return TryTake(route.Signers, "placed:" + placedAsValidator, ChecksPerSourceAMinute, capacity: null);
            var source = "source:" + (VerifiedXCore.Utilities.RemoteIp.Group(caller, v4Bits: 32) ?? "unknown");
            // The shared budget is taken last, so a source past its own never uses it up for the rest.
            return TryTake(route.Sources, source, ChecksPerSourceAMinute, MaxSources) && TryTake(route.Sources, OthersKey, ChecksAMinuteFromOthers, MaxSources);
        }

        private static bool SameAddress(string? known, System.Net.IPAddress? caller) =>
            caller != null && System.Net.IPAddress.TryParse(known?.Trim().Replace("::ffff:", ""), out var at)
            && string.Equals(VerifiedXCore.Utilities.RemoteIp.Text(at), VerifiedXCore.Utilities.RemoteIp.Text(caller), StringComparison.Ordinal);

        /// <summary>
        /// Takes one check of <paramref name="holder"/>'s signature posted by <paramref name="caller"/>: from the holder's own
        /// budget when it posts from <paramref name="heldAt"/> (the address of the word held for it), otherwise from the
        /// caller's source's budget and the budget all such callers share. A holder that moved is checked within the
        /// shared budget until its new word is held. A connection placed as a bonded validator's (<paramref name="placedAsValidator"/>,
        /// its address) has a budget of its own.
        /// </summary>
        public static bool TryTakeForHolderAddress(System.Net.IPAddress? caller, string? holder = null, string? heldAt = null, string? placedAsValidator = null) =>
            TryTakeOn(ForHolderAddresses, holder, SameAddress(heldAt, caller), caller, placedAsValidator);

        /// <summary>
        /// Words one recorded holder may have checked and kept in a minute from an address that is not the one held for it
        /// and from a connection not placed as a validator's. A holder says where it is to each validator once a round (ten
        /// minutes), signs a second word in the same round when a validator tells it the address its request came from, and
        /// a validator that lost its record has it at the next word: a few a round, with margin.
        /// </summary>
        public const int HolderWordsAMinute = 10;

        /// <summary>A check of a holder's word taken by <see cref="TryTakeForHolderWord"/>, settled once its signature has been checked.</summary>
        public sealed class HolderWordCheck
        {
            internal string? Holder;
            internal VerifiedXCore.Bitcoin.FROST.FrostSignatureChecks.Reservation? Reserved;

            /// <summary>
            /// After the check: a word that verified gives its sender's place back and counts as one of the holder's words; one
            /// that did not stays counted with its sender's source.
            /// </summary>
            public void Settle(bool verified)
            {
                if (!verified || Holder == null || Reserved is not { } place) return;
                VerifiedXCore.Bitcoin.FROST.FrostSignatureChecks.Release(place);
                TryTake(ForHolderAddresses.Signers, "word:" + Holder, HolderWordsAMinute, capacity: null);
            }
        }

        /// <summary>
        /// Takes one check of <paramref name="holder"/>'s word of where it is, posted on <paramref name="context"/>, or null when
        /// it has no room. At the address held for it, or on a connection placed as a bonded validator's, from that address's
        /// own budget, as before. From anywhere else (a holder that moved, or one whose bond was released): only while the
        /// holder has words left this minute (<see cref="HolderWordsAMinute"/>, counted only for words that verify, so no
        /// sender can use them up but the holder), and within its sender's own count of signatures that did not verify
        /// (FrostSignatureChecks: its network alone, never a budget every sender shares). Words from other networks that do
        /// not verify never refuse it.
        /// </summary>
        public static HolderWordCheck? TryTakeForHolderWord(Microsoft.AspNetCore.Http.HttpContext context, string holder, string? heldAt)
        {
            var caller = context.Connection.RemoteIpAddress;
            var placed = context.Features.Get<VerifiedXCore.Bitcoin.FROST.FrostConnectionLimits.Place>()?.ValidatorAddress;
            if (SameAddress(heldAt, caller) || !string.IsNullOrEmpty(placed))
                return TryTakeOn(ForHolderAddresses, holder, SameAddress(heldAt, caller), caller, placed) ? new HolderWordCheck() : null;
            lock (Used)
                if (ForHolderAddresses.Signers.TryGetValue("word:" + holder, out var words) && NowMs() - words.WindowStartMs < 60_000 && words.Used >= HolderWordsAMinute)
                    return null;
            var reserved = VerifiedXCore.Bitcoin.FROST.FrostSignatureChecks.TryReserve(VerifiedXCore.Bitcoin.FROST.FrostSignatureChecks.OfStartOrBackup(context));
            return reserved == null ? null : new HolderWordCheck { Holder = holder, Reserved = reserved };
        }

        /// <summary>
        /// Takes one check of <paramref name="asker"/>'s signature on a request for a burn attestation, posted by
        /// <paramref name="caller"/>: from the asker's own budget when it posts from its registered address or a caster's,
        /// otherwise from the caller's source's budget and the budget all such callers share.
        /// </summary>
        public static bool TryTakeForBurnAsk(string asker, System.Net.IPAddress? caller, long tip)
        {
            string? registered;
            try { registered = RegisteredIp(asker, tip); }
            catch { registered = null; } // unreadable registry: the caller is budgeted as anyone else
            var callerText = VerifiedXCore.Utilities.RemoteIp.Text(caller);
            var atOwn = SameAddress(registered, caller) || (callerText != null && VerifiedXCore.Services.BanService.IsCasterIP(callerText));
            return TryTakeOn(ForBurnAsks, asker, atOwn, caller);
        }

        /// <summary>
        /// Takes one check of a burn exit proposal or confirmation posted by <paramref name="caller"/>. The casters send and
        /// pass on each other's, so a caster's address is not budgeted; every other caller is, by its source and with the
        /// budget all such callers share. Taken before anything of the message is read, so it bounds every check after it.
        /// </summary>
        public static bool TryTakeForBurnExit(System.Net.IPAddress? caller)
        {
            // Kestrel names every caller's address; a call made in this process (no request behind it) is not budgeted.
            var callerText = VerifiedXCore.Utilities.RemoteIp.Text(caller);
            if (callerText == null || VerifiedXCore.Services.BanService.IsCasterIP(callerText)) return true;
            return TryTakeOn(ForBurnExits, null, false, caller);
        }

        private static bool TryTake(string source, int perMinute) => TryTake(Used, source, perMinute, MaxSources);

        private static bool TryTakeMember(string member) =>
            TryTake(UsedByMembers, member, ChecksPerSourceAMinute, capacity: null);

        /// <param name="capacity">Keys tracked at once; a new key past it is refused. Null: never refused.</param>
        private static bool TryTake(Dictionary<string, (long WindowStartMs, int Used)> table, string key, int perMinute, int? capacity)
        {
            lock (Used)
            {
                var now = NowMs();
                if (!table.TryGetValue(key, out var entry) || now - entry.WindowStartMs >= 60_000)
                {
                    if (!table.ContainsKey(key) && table.Count >= (capacity ?? MemberEntriesBeforePruning))
                    {
                        // Only finished windows make room: clearing would hand sources still inside theirs a new budget.
                        foreach (var done in table.Where(u => now - u.Value.WindowStartMs >= 60_000).Select(u => u.Key).ToList())
                            table.Remove(done);
                        if (capacity != null && table.Count >= capacity) return false;
                    }
                    entry = (now, 0);
                }
                if (entry.Used >= perMinute) return false;
                table[key] = (entry.WindowStartMs, entry.Used + 1);
                return true;
            }
        }

        public static void Clear()
        {
            lock (Used)
            {
                Used.Clear(); UsedByMembers.Clear();
                foreach (var route in new[] { ForHolderAddresses, ForBurnAsks, ForBurnExits }) { route.Signers.Clear(); route.Sources.Clear(); }
            }
            _registeredIps = null;
        }
    }

    /// <summary>What a signature request carries between validators.</summary>
    public sealed class BtcReportSignatureMessage
    {
        public string ReportHash { get; set; } = "";
        public long SignerEpoch { get; set; }
        public string ValidatorAddress { get; set; } = "";
        public string Signature { get; set; } = "";
    }

    /// <summary>What this validator's report work looks like right now (GET /frost/btcreport/status).</summary>
    public sealed class BtcReportStatus
    {
        public bool Running { get; set; }
        public string? Idle { get; set; }
        public long VfxTip { get; set; }
        public long BitcoinTipHeight { get; set; }
        public string? BitcoinTipHash { get; set; }
        public int BitcoinPeers { get; set; }
        public string? BitcoinProblem { get; set; }
        public long AttestedTipHeight { get; set; }
        public string? AttestedTipHash { get; set; }
        public long EventsThroughHeight { get; set; }
        public long PendingPartBlockHeight { get; set; }
        public int PendingNextPart { get; set; }
        public string? Waiting { get; set; }
        /// <summary>Set when this validator is a report signer of the epoch but its own Bitcoin view is behind the chain's.</summary>
        public string? SignerWarning { get; set; }
        /// <summary>This validator's own Bitcoin node (BtcNodeRpc): None, Unusable or Working (Net.BtcOwnNode).</summary>
        public string? OwnBitcoinNode { get; set; }
        /// <summary>Set while it has no working own Bitcoin node: what that means now, and from when one is required.</summary>
        public string? OwnBitcoinNodeWarning { get; set; }
        /// <summary>Set while the backfill sweep's position cannot be saved: a restart then may not offer a backfill still owed.</summary>
        public string? SweepPositionProblem { get; set; }
        public List<object> Offered { get; set; } = new();
        public string? LastSubmitted { get; set; }
        public long UpdatedAt { get; set; }
    }

    /// <summary>
    /// A validator's part in reporting (plan 3.4): follow Bitcoin, work out the next report, sign it, exchange
    /// signatures with the other validators, and submit the report once two thirds have signed the same hash.
    /// No validator is chosen to do this; each one does all of it, and the mempool keeps one copy.
    /// </summary>
    public static class BtcReportService
    {
        private const int LoopSeconds = 6;
        private static readonly BtcReportPlanner Planner = new(SweepPositionFile);

        /// <summary>The file the planner keeps its backfill sweep's position in, beside this node's databases.</summary>
        internal static string SweepPositionFile() => Path.Combine(GetPathUtility.GetDatabasePath(), "BtcReportSweep.txt");
        private static readonly HttpClient Http = VerifiedXCore.Bitcoin.FROST.FrostPeerHttp.ForShortRequests(TimeSpan.FromSeconds(6));
        private static readonly ConcurrentDictionary<string, DateTime> FirstReady = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, DateTime> Submitted = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, DateTime> LastAsked = new(StringComparer.Ordinal);
        /// <summary>
        /// When this node first held its own signature over a report still short of its quorum, by the attested state the report
        /// extends (BtcReportOutage.BaseKey): each new Bitcoin header gives the planned report another hash, and each vault
        /// registered with a payment in an earlier Bitcoin block another block to cover, so a wait kept by either could be made to
        /// start again and never end. Before the evidence rule by what it covers (CoverageKey): there the first record of a
        /// covering refuses every later one, so it is not sent before the signatures have had their time.
        /// </summary>
        private static readonly ConcurrentDictionary<string, DateTime> ShortSince = new(StringComparer.Ordinal);

        /// <summary>
        /// How long a report this node signed may stay short of its quorum before the node mines it as a stalled report
        /// (BtcReportOutage): the evidence that a report was ready, from which the chain counts an attestation outage.
        /// </summary>
        internal static TimeSpan StalledAfter = TimeSpan.FromMinutes(10);

        public static BtcReportStatus Status { get; private set; } = new();

        /// <summary>
        /// What a round of report work found Bitcoin to hold for the chain: how far this validator's own view of it reaches, the time of its last block,
        /// the first block with a vault event not reported yet, and whether every block buried by then had been looked through (<see cref="BtcReportDelay"/>).
        /// </summary>
        internal sealed record OwnLook(DateTime AtUtc, long BitcoinHeight, long? LastBlockTime, long? EventBlock, bool Complete);
        /// <summary>The last round's; null before the first.</summary>
        internal static OwnLook? LastLook;
        private static DateTime _signerWarningLogged = DateTime.MinValue;
        private static DateTime _ownNodeWarningLogged = DateTime.MinValue;

        /// <summary>
        /// What this validator's next heartbeat endorses (<see cref="BtcSignerAttendance"/>): its signature over the report it
        /// signed last, as a member of that report's signer set or as a validator the set benched. Null until it signs one.
        /// </summary>
        public static BtcSignerAttendance.Endorsement? LatestEndorsement { get; private set; }

        /// <summary>Tests only: replaces the wait before submitting.</summary>
        internal static TimeSpan? SubmitWaitOverride;

        /// <summary>Started once at node start. Does nothing while the node is not a validator.</summary>
        public static async Task RunLoop(CancellationToken ct)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(2), ct); } catch { return; } // let startup complete

            while (!ct.IsCancellationRequested)
            {
                // Asked every pass, not once at start: a node may start validating later, and a wallet that is unlocked
                // after start has no validator address until then. (The loop used to end here for good, so such a
                // validator never signed a report until it was restarted.)
                try { if (!string.IsNullOrEmpty(Globals.ValidatorAddress)) await TickAsync(ct); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Bitcoin report loop: {ex}", "BtcReportService.RunLoop()"); }
                try { await Task.Delay(TimeSpan.FromSeconds(LoopSeconds), ct); } catch { return; }
            }
        }

        private static BtcReportStatus Idle(string why) => new() { Running = false, Idle = why, VfxTip = Globals.LastBlock?.Height ?? 0, UpdatedAt = TimeUtil.GetTime() };

        private static async Task TickAsync(CancellationToken ct)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (tip + 1 < Globals.BitcoinAttestationObserveHeight)
            {
                Status = Idle("before the observation height");
                return;
            }
            var (ready, notReady) = VBTCCancellationVoteService.NodeIsAtNetworkHeight();
            if (!ready)
            {
                Status = Idle($"this node is not at the network's height ({notReady})");
                return;
            }
            string? noClient = null;
            var client = BtcLightClient.Current ?? BtcLightClient.Create(out noClient);
            if (client == null)
            {
                Status = Idle($"the Bitcoin checkpoint is not usable: {noClient}");
                return;
            }

            await PassThenStepAsync(client, GossipOverHttpAsync, ct);
            Status.BitcoinPeers = client.PeerCount;
            Status.BitcoinProblem = client.LastProblem;
        }

        /// <summary>How long a tick waits for the Bitcoin pass before it goes on to the report work with the view it has.</summary>
        internal static TimeSpan BitcoinPassWait = TimeSpan.FromSeconds(20);

        private static Task? _bitcoinPass;
        private static BtcLightClient? _bitcoinPassClient;

        /// <summary>
        /// The Bitcoin pass (peers, headers, wanted blocks), then the report work. The pass asks its sources one after
        /// another, each with a limit of its own (10 seconds a connect, 30 a header source, 60 a block), and the report work
        /// came only after all of it: slow sources kept this validator from planning, signing and submitting for minutes.
        /// The pass now runs to its own end, never two at once on a client, and a tick waits for it only so long before
        /// the report work goes on with what Bitcoin has shown so far. Nothing the pass has begun is cut short. A plan made
        /// while the pass runs holds the view still (IBtcStableView), so the pass adds no header in the middle of it.
        /// </summary>
        internal static async Task PassThenStepAsync(BtcLightClient client, Func<BtcReport, string, BtcReportSignature?, CancellationToken, Task> gossip, CancellationToken ct)
        {
            var pass = _bitcoinPass;
            if (pass == null || pass.IsCompleted || !ReferenceEquals(_bitcoinPassClient, client))
            {
                // A pass an earlier tick stopped waiting for, which then failed: its error is said here, once.
                if (pass is { IsFaulted: true })
                    ErrorLogUtility.LogError($"Bitcoin pass: {pass.Exception?.GetBaseException()}", "BtcReportService.PassThenStepAsync()");
                pass = _bitcoinPass = client.RunOnceAsync(ct);
                _bitcoinPassClient = client;
            }
            if (await Task.WhenAny(pass, Task.Delay(BitcoinPassWait, ct)) == pass)
            {
                _bitcoinPass = null;
                await pass;                                                          // a pass that failed fails the tick, as before
            }
            await StepAsync(client, gossip, ct);
        }

        /// <summary>
        /// One round of report work against a view of Bitcoin: plan, sign, exchange signatures, submit what is ready.
        /// <paramref name="gossip"/> carries this node's signature to the other validators and brings theirs back.
        /// </summary>
        internal static async Task StepAsync(IBtcChainView view, Func<BtcReport, string, BtcReportSignature?, CancellationToken, Task> gossip, CancellationToken ct)
        {
            var status = new BtcReportStatus
            {
                Running = true, VfxTip = Globals.LastBlock?.Height ?? 0, UpdatedAt = TimeUtil.GetTime(),
                BitcoinTipHeight = view.TipHeight, BitcoinTipHash = view.HeaderAt(view.TipHeight)?.Hash,
            };
            Status = status;
            var tip = status.VfxTip;

            // A signer is to run its own validating Bitcoin node; one without a working node is told so, here and in the error
            // log now and then (Net.BtcOwnNode). It is not stopped until a working own node is required.
            if (view is Net.BtcLightClient client)
            {
                status.OwnBitcoinNode = client.OwnNodeState.ToString();
                status.OwnBitcoinNodeWarning = Net.BtcOwnNode.Warning(client.OwnNodeState, client.OwnNodeProblem, tip + 1);
                if (status.OwnBitcoinNodeWarning != null && DateTime.UtcNow - _ownNodeWarningLogged > TimeSpan.FromMinutes(30))
                {
                    _ownNodeWarningLogged = DateTime.UtcNow;
                    ErrorLogUtility.LogError(status.OwnBitcoinNodeWarning, "BtcReportService.StepAsync()");
                }
            }

            // From the observation height the node follows Bitcoin; there is nothing to sign until the recording
            // height, when the chain's own view of Bitcoin starts.
            var meta = BtcAttestStore.GetMeta();
            if (meta == null)
            {
                status.Idle = "following Bitcoin; the chain's view starts at the recording height";
                return;
            }
            status.AttestedTipHeight = meta.TipHeight;
            status.AttestedTipHash = meta.TipHash;
            status.EventsThroughHeight = meta.EventsThroughHeight;
            status.PendingPartBlockHeight = meta.PendingPartBlockHeight;
            status.PendingNextPart = meta.PendingNextPart;

            // A member of the epoch's signer set whose own Bitcoin view is behind the chain's cannot sign what comes next:
            // its seat counts toward the two thirds a report needs and gives nothing, and nothing on chain says why. Its
            // operator is told, here and in the error log now and then.
            var signers = BtcAttestStore.SignerSet(BtcAttestRules.EpochOf(tip));
            if (signers != null && !string.IsNullOrEmpty(Globals.ValidatorAddress) && signers.Addresses.Contains(Globals.ValidatorAddress, StringComparer.Ordinal)
                && view.TipHeight < meta.TipHeight)
            {
                status.SignerWarning = $"this validator is a Bitcoin report signer of epoch {signers.Epoch}, but its Bitcoin view (block {view.TipHeight}, as far as a validating Bitcoin node confirms it) is behind the chain's ({meta.TipHeight}): it signs no report until its Bitcoin connection, or a validating Bitcoin node, catches up";
                if (DateTime.UtcNow - _signerWarningLogged > TimeSpan.FromMinutes(30))
                {
                    _signerWarningLogged = DateTime.UtcNow;
                    ErrorLogUtility.LogError(status.SignerWarning, "BtcReportService.StepAsync()");
                }
            }

            // The plan reads state; a block being applied meanwhile would show it half a block.
            if (Globals.TreisUpdating) return;
            // And it reads Bitcoin many times over. The Bitcoin pass may still be running beside this (PassThenStepAsync):
            // the view is held still for the plan, so its reads are all of one chain.
            var plan = view is IBtcStableView stable ? stable.ReadStable(() => Planner.Plan(view, tip)) : Planner.Plan(view, tip);
            if (Globals.TreisUpdating || (Globals.LastBlock?.Height ?? 0) != tip)
            {
                // Only this plan is dropped. The planner's memo (blocks found empty, and how far the backfill sweep has
                // gone) is kept: each entry is keyed on the state stamps read when the plan began, so a block applied
                // meanwhile makes the entries it affects stale and they are done again. Forgetting it on every new VFX
                // block meant a plan longer than a block's time (a validator catching up on Bitcoin) never finished,
                // on any validator (fourth review).
                return;
            }
            status.Waiting = plan.Waiting;
            LastLook = new OwnLook(RunningTime.UtcNow, status.BitcoinTipHeight, view.HeaderAt(status.BitcoinTipHeight)?.Time,
                plan.Reports.FirstOrDefault(p => p.Kind is BtcPlannedReport.Forward or BtcPlannedReport.Part)?.Report.BlockHeight,
                plan.Waiting == null && !plan.Reports.Any(p => p.Kind is BtcPlannedReport.Replacement or BtcPlannedReport.Rewind));
            status.SweepPositionProblem = Planner.PositionProblem;

            // From BtcReportOutage's height: a recorded stalled report this node's own view confirms in full is signed too, as
            // a report of its own plan is, so a true report other signers chose (fewer events in a part, say) is mined.
            var reports = plan.Reports.Select(p => (p.Kind, p.Report)).ToList();
            reports.AddRange(CoSignable(view, plan, meta, tip).Select(r => ("stalled", r)));

            foreach (var (kind, report) in reports)
            {
                var planned = new { Kind = kind };
                var hash = report.Hash();
                BtcReportSignatures.NotePlanned(hash);
                var mine = SignAsThisValidator(report, hash, tip);
                await gossip(report, hash, mine, ct);
                // The report signed last, whatever came before it: a report is planned under the epoch of the tip, so after the
                // chain has moved back the newest signature replaces one of an epoch the chain no longer reaches.
                var endorsed = mine?.Signature ?? SignWhileBenched(report, hash);
                if (endorsed != null)
                    LatestEndorsement = new BtcSignerAttendance.Endorsement { Epoch = report.SignerEpoch, ReportHash = hash, Signature = endorsed };

                // What this node was sent, and what members endorsed on chain: both are signatures the report can carry.
                var held = BtcReportSignatures.For(hash, report.SignerEpoch)
                    .Concat(BtcSignerAttendance.EndorsedSignatures(hash, report.SignerEpoch))
                    .GroupBy(s => s.ValidatorAddress, StringComparer.Ordinal).Select(g => g.First()).ToList();
                var set = BtcAttestStore.SignerSet(report.SignerEpoch);
                var required = set == null ? 0 : BtcAttestRules.RequiredSignatures(set.Addresses.Count);
                // The members whose signature this node has not received: a seat that never signs, or a validator whose
                // Bitcoin view has stopped, shows here report after report (a report carries only the quorum's signatures).
                var missing = set == null ? new List<string>() : set.Addresses.Except(held.Select(h => h.ValidatorAddress), StringComparer.Ordinal).ToList();
                status.Offered.Add(new { planned.Kind, ReportHash = hash, report.BlockHeight, report.Part, report.Scope, Headers = report.Headers.Count, Events = report.Events.Count, Signatures = held.Count, Required = required, SignedByThisNode = mine != null, NotSignedBy = missing });

                // Those that count, as in the block that would carry the report (Assemble): not a member slashed since it signed. With
                // its signature among them the count reached the quorum, and neither the report nor a stalled one was sent.
                var slashed = VerifiedXCore.Services.ValidatorBond.SlashedAmong(held.Select(h => h.ValidatorAddress), tip + 1);
                var counting = held.Count - slashed.Count;
                if (set != null && counting < required && mine != null)
                    await MineAsStalledWhenLong(report, hash, held, status, ct);
                if (set == null || counting < required) continue;
                var tx = Assemble(report, hash);
                if (tx == null) continue;
                if (!ReadyToSubmit(hash)) continue;
                var (ok, why) = await SubmitAsync(tx);
                if (ok)
                {
                    Submitted[hash] = DateTime.UtcNow;
                    status.LastSubmitted = $"{planned.Kind} {hash} in {tx.Hash}";
                    LogUtility.Log($"Bitcoin report submitted: {planned.Kind}, block {report.BlockHeight}, part {report.Part}, {report.Events.Count} event(s), {report.Headers.Count} header(s), report {hash}, tx {tx.Hash}.", "BtcReportService.StepAsync()");
                }
                else if (!why.Contains("already in the mempool", StringComparison.Ordinal))
                {
                    status.Waiting = $"{planned.Kind} report {hash} was not admitted: {why}";
                }
            }
            Forget();
        }

        /// <summary>
        /// The attested state has had a report this node signed short of its quorum for <see cref="StalledAfter"/>: from BtcReportOutage's
        /// height the one planned now is mined as a stalled report with every signature held, once, unless one is recorded for it already. A forward
        /// report only.
        /// </summary>
        private static async Task MineAsStalledWhenLong(BtcReport report, string reportHash, List<BtcReportSignature> held, BtcReportStatus status, CancellationToken ct)
        {
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            if (!BtcReportOutage.Active(next) || report.Scope != BtcReport.ScopeAll || report.ReplaceAbove != 0 || report.Rewind != null) return;
            var meta = BtcAttestStore.GetMeta();
            if (meta == null) return;
            var since = ShortSince.GetOrAdd(BtcReportOutage.EvidenceRule(next) ? BtcReportOutage.BaseKey(meta) : BtcReportOutage.CoverageKey(meta, report), _ => DateTime.UtcNow);
            if (DateTime.UtcNow - since < StalledAfter || BtcAttestTxValidator.ReportInMempool(reportHash)) return;
            var set = BtcAttestStore.SignerSet(report.SignerEpoch);
            if (set == null) return;
            var members = new HashSet<string>(set.Addresses, StringComparer.Ordinal);
            members.ExceptWith(VerifiedXCore.Services.ValidatorBond.SlashedAmong(set.Addresses, next));
            var signatures = held.Where(s => members.Contains(s.ValidatorAddress)).OrderBy(s => s.ValidatorAddress, StringComparer.Ordinal).ToList();
            if (signatures.Count == 0 || signatures.Count >= BtcAttestRules.RequiredSignatures(set.Addresses.Count)) return;
            // Recorded already (with every signature held, under the evidence rule): nothing to send.
            if (BtcReportOutage.RecordedWithAll(reportHash, signatures.Select(s => s.ValidatorAddress), next)) return;
            if (!BtcReport.TryParse(report.ToCanonicalJson(), out var copy, out _) || copy == null) return;
            copy.Signatures = signatures;
            var tx = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_STALLED_REPORT, copy.ToCanonicalJson());
            var (ok, why) = await SubmitAsync(tx);
            if (ok)
                LogUtility.Log($"Bitcoin report {reportHash} short of its quorum for {StalledAfter.TotalMinutes:0} minutes ({signatures.Count} of {BtcAttestRules.RequiredSignatures(set.Addresses.Count)}): mined as a stalled report in {tx.Hash}.", "BtcReportService.MineAsStalledWhenLong()");
            else if (!why.Contains("already", StringComparison.Ordinal))
                status.Waiting = $"stalled report {reportHash} was not admitted: {why}";
        }

        /// <summary>
        /// The recorded stalled reports on the attested state as it stands (BtcReportOutage) that this node's own view confirms in
        /// full: the same block, part and scope as a report of its own plan, its headers this node's own, and its events the
        /// first ones of that report in order, all of them when it is the block's last part (a final part that left one out
        /// would move the events-through height past it, and a part that skipped one would have the next part start after
        /// it); or the same quiet range. Such a report is true, so signing it is safe, and signing it lets it reach its quorum
        /// whichever true report the others signed. A report signed under an epoch past the one before the current one can be
        /// neither mined nor endorsed any more, and is left out: its signature would only take the place of a usable one.
        /// </summary>
        internal static List<BtcReport> CoSignable(IBtcChainView view, BtcPlan plan, AttestationMetaRow meta, long tip)
        {
            var result = new List<BtcReport>();
            if (!BtcReportOutage.Active(tip + 1)) return result;
            try
            {
                var planned = plan.Reports.Select(p => p.Report).ToList();
                var plannedHashes = planned.Select(r => r.Hash()).ToHashSet(StringComparer.Ordinal);
                var current = BtcAttestRules.EpochOf(tip + 1);
                foreach (var row in BtcReportOutage.OnTheCurrentState())
                {
                    if (plannedHashes.Contains(row.Id) || row.Epoch < current - 1) continue;
                    var tx = BlockchainData.GetBlockByHeight(row.AtVfxHeight)?.Transactions?.FirstOrDefault(t => t.Hash == row.TxHash);
                    if (tx == null || !BtcReport.TryParse(tx.Data, out var recorded, out _) || recorded == null) continue;
                    var own = planned.FirstOrDefault(p => p.Scope == recorded.Scope && p.BlockHeight == recorded.BlockHeight && p.Part == recorded.Part
                                                          && p.ReplaceAbove == 0 && p.Rewind == null && string.Equals(p.BlockHash, recorded.BlockHash, StringComparison.Ordinal));
                    if (own == null) continue;
                    // Its events are the first of this node's own, in the same order, and all of them if it is the block's last part.
                    if (recorded.Final != own.Final && recorded.Final) continue;
                    if (recorded.Final ? recorded.Events.Count != own.Events.Count : recorded.Events.Count > own.Events.Count) continue;
                    var prefix = true;
                    for (var i = 0; i < recorded.Events.Count && prefix; i++)
                        prefix = JsonConvert.SerializeObject(recorded.Events[i], BtcReport.Canonical) == JsonConvert.SerializeObject(own.Events[i], BtcReport.Canonical);
                    if (!prefix) continue;
                    var headersOurs = true;
                    for (var i = 0; i < recorded.Headers.Count && headersOurs; i++)
                        headersOurs = string.Equals(view.HeaderAt(meta.TipHeight + 1 + i)?.Hex, recorded.Headers[i], StringComparison.OrdinalIgnoreCase);
                    if (!headersOurs) continue;
                    // The signatures it carried are held as any others are, so a quorum can be reached with them.
                    foreach (var s in recorded.Signatures ?? new List<BtcReportSignature>())
                        BtcReportSignatures.Accept(row.Id, recorded.SignerEpoch, s.ValidatorAddress, s.Signature, tip);
                    recorded.Signatures = null;
                    result.Add(recorded);
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Reading recorded stalled reports failed: {ex.Message}", "BtcReportService.CoSignable()");
            }
            return result;
        }

        /// <summary>
        /// This validator's signature over a report hash when the report's signer set benched it, or (from BtcReportOutage's
        /// height) while it is a seat suspended for an attestation outage: kept for its heartbeat's endorsement, which is how it
        /// takes part again, and not sent to the other signers (it does not count for them).
        /// </summary>
        private static string? SignWhileBenched(BtcReport report, string reportHash)
        {
            try
            {
                var address = Globals.ValidatorAddress;
                if (string.IsNullOrEmpty(address)) return null;
                var benched = BtcAttestStore.SignerSet(report.SignerEpoch)?.Benched?.Contains(address, StringComparer.Ordinal) ?? false;
                var suspended = BtcReportOutage.Active((Globals.LastBlock?.Height ?? 0) + 1) && BtcReportOutage.IsSuspended(address, (Globals.LastBlock?.Height ?? 0) + 1);
                if (!benched && !suspended) return null;
                var account = AccountData.GetSingleAccount(address);
                if (account == null) return null;
                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(BtcReport.SigningMessage(reportHash), AccountData.GetPrivateKey(account), account.PublicKey);
                return string.IsNullOrEmpty(signature) || signature == "ERROR" ? null : signature;
            }
            catch { return null; }
        }

        /// <summary>Tests only: forgets this node's endorsement.</summary>
        internal static void ForgetEndorsementForTests() => LatestEndorsement = null;

        /// <summary>
        /// This validator's signature over a report hash; null when it is not a signer of the report's epoch or its
        /// wallet cannot sign now. The signature is also put with the others this node holds.
        /// </summary>
        internal static BtcReportSignature? SignAsThisValidator(BtcReport report, string reportHash, long tipHeight)
        {
            try
            {
                var address = Globals.ValidatorAddress;
                if (string.IsNullOrEmpty(address)) return null;
                var set = BtcAttestStore.SignerSet(report.SignerEpoch);
                if (set == null || !set.Addresses.Contains(address, StringComparer.Ordinal)) return null;

                var already = BtcReportSignatures.For(reportHash, report.SignerEpoch).FirstOrDefault(s => s.ValidatorAddress == address);
                if (already != null) return already;

                var account = AccountData.GetSingleAccount(address);
                if (account == null) return null;
                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(BtcReport.SigningMessage(reportHash), AccountData.GetPrivateKey(account), account.PublicKey);
                if (string.IsNullOrEmpty(signature) || signature == "ERROR") return null;
                var (ok, _) = BtcReportSignatures.Accept(reportHash, report.SignerEpoch, address, signature, tipHeight);
                return ok ? new BtcReportSignature { ValidatorAddress = address, Signature = signature } : null;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not sign Bitcoin report {reportHash}: {ex.Message}", "BtcReportService.SignAsThisValidator()");
                return null;
            }
        }

        /// <summary>
        /// The report transaction, carrying exactly as many signatures as are required (the lowest addresses among
        /// those held), or null when too few are held. Exactly as many, so that validators holding the same
        /// signatures build the same transaction and nobody can make a second valid one by leaving signatures out.
        /// </summary>
        internal static Transaction? Assemble(BtcReport report, string reportHash)
        {
            var set = BtcAttestStore.SignerSet(report.SignerEpoch);
            if (set == null) return null;
            var required = BtcAttestRules.RequiredSignatures(set.Addresses.Count);
            var members = new HashSet<string>(set.Addresses, StringComparer.Ordinal);
            // A member slashed by the next block's parent counts for nothing there (BtcReportVerifier.CheckSignatures).
            members.ExceptWith(VerifiedXCore.Services.ValidatorBond.SlashedAmong(set.Addresses, (Globals.LastBlock?.Height ?? 0) + 1));
            // What this node was sent, and what members endorsed on chain in their heartbeats: a seat's published endorsement
            // is its signature, whether or not it sent it.
            var held = BtcReportSignatures.For(reportHash, report.SignerEpoch)
                .Concat(BtcSignerAttendance.EndorsedSignatures(reportHash, report.SignerEpoch))
                .Where(s => members.Contains(s.ValidatorAddress))
                .GroupBy(s => s.ValidatorAddress, StringComparer.Ordinal).Select(g => g.First())
                .OrderBy(s => s.ValidatorAddress, StringComparer.Ordinal).ToList();
            if (held.Count < required) return null;
            report.Signatures = held.Take(required).ToList();
            return BtcAttestTxValidator.Create(report.Rewind == true ? TransactionType.VBTC_V2_BTC_REORG : TransactionType.VBTC_V2_BTC_REPORT, report.ToCanonicalJson());
        }

        /// <summary>
        /// Every validator reaches the threshold at about the same moment. Each waits a few seconds that depend on
        /// its address and the report, so that most find the report already in the mempool and submit nothing.
        /// Not a turn order: whoever is still without it after its wait submits.
        /// </summary>
        /// <summary>How long after submitting a report this node looks whether it is still on its way.</summary>
        internal static int ResubmitAfterSeconds = 60;

        private static bool ReadyToSubmit(string reportHash)
        {
            // Submitted, and still on its way: nothing to do. Submitted a while ago and no copy of it is in the mempool
            // any more although it is still planned (so it was not mined): it was lost on the way and is sent again.
            // (It used to be marked as submitted for two hours whatever became of it.)
            if (Submitted.TryGetValue(reportHash, out var sent)
                && (DateTime.UtcNow - sent < TimeSpan.FromSeconds(ResubmitAfterSeconds) || BtcAttestTxValidator.ReportInMempool(reportHash)))
                return false;
            var since = FirstReady.GetOrAdd(reportHash, _ => DateTime.UtcNow);
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(reportHash + "|" + Globals.ValidatorAddress));
            var wait = SubmitWaitOverride ?? TimeSpan.FromSeconds(digest[0] % 4 * LoopSeconds);
            return DateTime.UtcNow - since >= wait;
        }

        /// <summary>Judges the transaction as any node will, and puts it in the mempool and on the network.</summary>
        /// <param name="waitForAPeer">For a submission a wallet endpoint answers (an exit control, an owner's re-key): not
        /// sent when this node's mempool does not take it, and waits for the peers' answers (TransactionData.RelayOwn).
        /// The background reports leave it false: their loop sends again what did not arrive.</param>
        internal static async Task<(bool Ok, string Why)> SubmitAsync(Transaction tx, bool waitForAPeer = false)
        {
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            if (!ok) return (false, why);
            tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
            var pooled = await TransactionData.AddToPool(tx);
            if (!waitForAPeer)
            {
                await P2PClient.SendTXMempool(tx);
                return (true, "");
            }
            return await TransactionData.RelayOwn(tx, pooled) is { } notSent ? (false, TransactionData.NotSentMessage(tx, notSent)) : (true, "");
        }

        private static void Forget()
        {
            var old = DateTime.UtcNow - TimeSpan.FromHours(2);
            foreach (var entry in FirstReady.Where(e => e.Value < old).ToList()) FirstReady.TryRemove(entry.Key, out _);
            foreach (var entry in Submitted.Where(e => e.Value < old).ToList()) Submitted.TryRemove(entry.Key, out _);
            foreach (var entry in LastAsked.Where(e => e.Value < old).ToList()) LastAsked.TryRemove(entry.Key, out _);
            foreach (var entry in ShortSince.Where(e => e.Value < old).ToList()) ShortSince.TryRemove(entry.Key, out _);
        }

        // ── Between validators ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// POST /frost/btcreport/signature: keeps the sender's signature when it is valid and answers with the
        /// signatures this node holds for the same report, so one round trip moves signatures both ways.
        /// </summary>
        /// <param name="caller">The caller's address: the signatures it may have checked are counted against its budget (see <see cref="BtcReportSignatureBudget"/>).</param>
        public static object HandleSignature(BtcReportSignatureMessage? message, System.Net.IPAddress? caller)
        {
            if (message == null) return new { Success = false, Message = "no signature" };
            var tip = Globals.LastBlock?.Height ?? 0;
            var (ok, why) = BtcReportSignatures.Accept(message.ReportHash, message.SignerEpoch, message.ValidatorAddress, message.Signature, tip,
                mayCheck: () => BtcReportSignatureBudget.TryTakeFor(message.ValidatorAddress, caller, tip));
            return new
            {
                Success = ok,
                Message = why,
                Signatures = ok ? BtcReportSignatures.For(message.ReportHash, message.SignerEpoch) : new List<BtcReportSignature>(),
            };
        }

        /// <summary>
        /// POST /frost/btcreport/headers: the Bitcoin headers this validator follows, after the newest hash of the
        /// request's locator that it holds (see <see cref="BtcValidatorSource"/>). Public data, and nothing the asker
        /// has to believe: it checks every header itself.
        /// </summary>
        public static object HandleHeaders(BtcHeadersRequest? request)
        {
            var chain = BtcLightClient.Current?.Chain;
            if (chain == null) return new { Success = false, Message = "this node does not follow Bitcoin", Headers = new List<string>() };
            if (request?.Locator == null || request.Locator.Count == 0 || request.Locator.Count > BtcValidatorSource.MaxLocatorHashes)
                return new { Success = false, Message = "a header request carries a locator", Headers = new List<string>() };
            return new { Success = true, Message = "", Headers = chain.HexesAfter(request.Locator, BtcValidatorSource.MaxHeadersPerAnswer) };
        }

        private sealed class SignatureAnswer
        {
            public bool Success { get; set; }
            public List<BtcReportSignature>? Signatures { get; set; }
        }

        /// <summary>The most bytes of a signature answer read: every member's address and signature, with room for the JSON.</summary>
        internal static int MaxAnswerBytes(int members) => 4096 + members * 1024;

        /// <summary>
        /// Sends this node's signature to the signers whose signature it lacks, and keeps what they answer with.
        /// A signer is asked again no more often than every few loops.
        /// </summary>
        /// <summary>
        /// One signer's answer to this node's signature: read only as far as an answer holding every member's signature
        /// goes (a signer could answer with gigabytes; fourth review, round 2), and within one deadline for the whole
        /// exchange, body included. Under ResponseHeadersRead the client's Timeout ends at the headers, so a signer that
        /// sent headers and then nothing held the gossip, and with it this node's report loop, for good: every honest
        /// validator gossips to a signer that never signs, so one such signer stopped them all. Null when there is none.
        /// </summary>
        internal static async Task<string?> AskForSignaturesAsync(string url, string body, int maxBytes, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(Http.Timeout);
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode) return null;
            return await Net.BtcValidatorSource.ReadBoundedAsync(response.Content, maxBytes, deadline.Token);
        }

        /// <summary>
        /// Keeps the signatures a member answered with. An answer is read up to its first invalid signature (an honest
        /// member holds only signatures it has checked), and a member whose answers have carried invalid ones
        /// <see cref="BtcReportSignatures.MaxJunkAnswersPerMemberAnEpoch"/> times is not read again in that epoch: a
        /// member that never signs is asked by every honest signer in every round. Returns the signatures kept.
        /// </summary>
        internal static int TakeAnswer(string reportHash, long epoch, string answeredBy, List<BtcReportSignature>? signatures, HashSet<string> members, long tip)
        {
            if (signatures == null || !BtcReportSignatures.ReadsAnswersFrom(epoch, answeredBy)) return 0;
            var kept = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in signatures.Take(members.Count))
            {
                if (s?.ValidatorAddress == null || !members.Contains(s.ValidatorAddress) || !seen.Add(s.ValidatorAddress)) continue;
                var (ok, why) = BtcReportSignatures.Accept(reportHash, epoch, s.ValidatorAddress, s.Signature, tip);
                if (ok) { kept++; continue; }
                if (why == BtcReportSignatures.NotValidReason)
                {
                    BtcReportSignatures.NoteJunkAnswer(epoch, answeredBy);
                    break;
                }
            }
            return kept;
        }

        /// <summary>
        /// Where this node can reach the members of a report's signer set: each member's address from the validators active at
        /// the tip, and, for a member that is not among them, from this node's validator directory or the seat's last one on chain
        /// (BaseSignerSetPolicy.AddressToAskAt).
        /// From the seats' roles height the set is the seats, whose heartbeats need not have been mined: a seat left out of the
        /// active list still signs, and must still be reachable to trade signatures with. Who is asked is this node's choice;
        /// what counts is decided by the signatures themselves.
        /// </summary>
        internal static List<VerifiedXCore.Bitcoin.Models.VBTCValidator> SignatureExchangePeers(HashSet<string> members, long tip)
        {
            var peers = VBTCValidatorRegistry.GetActiveValidatorsAt(tip)
                .Where(v => members.Contains(v.ValidatorAddress) && !string.IsNullOrEmpty(v.IPAddress))
                .GroupBy(v => v.ValidatorAddress, StringComparer.Ordinal).Select(g => g.First())
                .ToDictionary(v => v.ValidatorAddress, StringComparer.Ordinal);
            foreach (var member in members)
                if (!peers.ContainsKey(member) && BaseSignerSetPolicy.AddressToAskAt(member) is { } ip)
                    peers[member] = new VerifiedXCore.Bitcoin.Models.VBTCValidator { ValidatorAddress = member, IPAddress = ip };
            return peers.Values.ToList();
        }

        private static async Task GossipOverHttpAsync(BtcReport report, string reportHash, BtcReportSignature? mine, CancellationToken ct)
        {
            if (mine == null) return; // a node that is not a signer has nothing to offer
            var tip = Globals.LastBlock?.Height ?? 0;
            var set = BtcAttestStore.SignerSet(report.SignerEpoch);
            if (set == null) return;
            var have = new HashSet<string>(BtcReportSignatures.For(reportHash, report.SignerEpoch).Select(s => s.ValidatorAddress), StringComparer.Ordinal);
            var members = new HashSet<string>(set.Addresses, StringComparer.Ordinal);
            var targets = SignatureExchangePeers(members, tip)
                .Where(v => !have.Contains(v.ValidatorAddress))
                .Where(v => !LastAsked.TryGetValue($"{reportHash}|{v.ValidatorAddress}", out var at) || DateTime.UtcNow - at > TimeSpan.FromSeconds(3 * LoopSeconds))
                // A member whose answers are no longer read this epoch is not asked: its answer would cost a download and a
                // wait for nothing. Its own signature still reaches this node when it posts it.
                .Where(v => BtcReportSignatures.ReadsAnswersFrom(report.SignerEpoch, v.ValidatorAddress))
                .ToList();
            if (targets.Count == 0) return;

            var body = JsonConvert.SerializeObject(new BtcReportSignatureMessage
            {
                ReportHash = reportHash, SignerEpoch = report.SignerEpoch, ValidatorAddress = mine.ValidatorAddress, Signature = mine.Signature,
            });
            await Task.WhenAll(targets.Select(async validator =>
            {
                LastAsked[$"{reportHash}|{validator.ValidatorAddress}"] = DateTime.UtcNow;
                try
                {
                    var ip = validator.IPAddress.Replace("::ffff:", "");
                    var text = await AskForSignaturesAsync($"http://{ip}:{Globals.FrostValidatorPort}/frost/btcreport/signature", body, MaxAnswerBytes(members.Count), ct);
                    if (text == null) return;
                    var answer = JsonConvert.DeserializeObject<SignatureAnswer>(text);
                    TakeAnswer(reportHash, report.SignerEpoch, validator.ValidatorAddress, answer?.Signatures, members, tip);
                }
                catch { }
            }));
        }
    }
}
