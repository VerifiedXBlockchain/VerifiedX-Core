using Microsoft.AspNetCore.Http;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// How many signatures that do not verify the FROST server checks a minute for requests that name a public key as their
    /// author (a held session's reads, its leader's round headers, its abort), where the signature is the only caller check.
    /// <list type="bullet">
    /// <item>A place is taken (<see cref="TryReserve"/>) before a signature is checked and given back when it verifies
    /// (<see cref="Release"/>): only checks that fail stay counted, so an honest caller, whose signatures verify, never
    /// uses the budget up, and checks made at the same time never pass the counts between them.</item>
    /// <item>A connection placed as a funded validator's (<see cref="FrostConnectionLimits"/>) and the address a session was
    /// started from (its leader's node) each have a count of their own, by address. Every
    /// other caller is counted with its network (<see cref="RemoteIp.Group"/>), and all of them together in one count
    /// (<see cref="FailuresAMinuteFromOthers"/>), so more addresses do not buy more checks.</item>
    /// </list>
    /// Node-local: it decides only how soon this node stops checking signatures for a caller.
    /// </summary>
    public static class FrostSignatureChecks
    {
        /// <summary>Signatures that did not verify, a minute, after which one source's requests are refused unchecked.</summary>
        public const int FailuresPerSourceAMinute = 30;
        /// <summary>Signatures that did not verify, a minute, from every source without a count of its own, together.</summary>
        public const int FailuresAMinuteFromOthers = 120;
        /// <summary>Why a request was refused unchecked; a caller may send it again later.</summary>
        public const string Busy = "too many signatures that did not verify came from this network or from others; send it again later";

        /// <summary>Sources counted at once; past it, a new source is refused unchecked until a minute has passed. Settable for tests only.</summary>
        internal static int MaxSources = 10_000;
        /// <summary>Tests only.</summary>
        internal static Func<long> NowMs = () => Environment.TickCount64;

        private const string OthersKey = "others";
        private static readonly Dictionary<string, (long WindowStartMs, int Failed)> _failed = new(StringComparer.Ordinal);

        /// <summary>
        /// The count a request's failed checks go to, and whether it also takes from the count every other caller shares.
        /// <paramref name="Network"/>: where the request arrived from, for the checks of a signer that costs nothing to make
        /// (<see cref="TakeForSession"/>): a bonded validator's connection by its address (<see cref="ChecksPerValidatorAMinute"/>),
        /// any other by its network (<see cref="ChecksPerNetworkAMinute"/>). <paramref name="Exact"/>: the sender's own address.
        /// </summary>
        public readonly record struct Source(string Key, bool Shared, string? Network = null, string? Exact = null);

        /// <summary>
        /// The source a request is counted as. <paramref name="startEndpoint"/> is the address the session was started from,
        /// when it is known: its failed checks have a count of their own, as a bonded validator's connection's do, and so do
        /// those of an address that delivered a signature of the delegated coordinator key of <paramref name="session"/>
        /// (<see cref="NoteKeyEndpoint"/>).
        /// </summary>
        public static Source Of(HttpContext context, string? startEndpoint = null, object? session = null)
        {
            var remote = context.Connection.RemoteIpAddress;
            // Kestrel names the address of every connection it serves; only a host in this process (tests) names none.
            if (remote == null) return Uncounted;
            var text = RemoteIp.Text(remote);
            var validator = context.Features.Get<FrostConnectionLimits.Place>()?.ValidatorAddress;
            var own = validator != null
                || (!string.IsNullOrEmpty(startEndpoint)
                    && FrostSigningAuthorization.SameLeaderEndpoint(startEndpoint, FrostSigningAuthorization.NormalizeRemoteIp(remote)))
                || IsKeyEndpoint(session, text);
            var arrival = validator != null ? "via:" + text : "net:" + RemoteIp.Group(remote);
            return own ? new Source("own:" + text, Shared: false, arrival, text) : new Source("net:" + RemoteIp.Group(remote), Shared: true, arrival, text);
        }

        /// <summary>
        /// The source a request for a session this node holds is counted as: the address the session was started from and a
        /// funded validator's connection by their own address, as <see cref="Of"/>; any other sender by its network alone,
        /// never in the count every other network shares. A session may be kept from a copy of its leader's start sent from
        /// another address, so the leader's node can be any sender: bad requests from other networks never refuse it. For a
        /// key ceremony a web wallet's owner delegated (<paramref name="session"/>), an address that delivered a signature of
        /// its coordinator key has a count of its own too.
        /// </summary>
        public static Source OfHeldSession(HttpContext context, string? startEndpoint, object? session = null) => Of(context, startEndpoint, session) with { Shared = false };

        /// <summary>
        /// Addresses kept for one delegated key ceremony as its coordinator's: each delivered a signature of the coordinator
        /// key that verified here. Its failed checks are counted by that address alone, so a neighbour on its /24 or /64
        /// sending signatures that do not verify fills its own network's count, not the coordinator's. A start's signature
        /// is the same in every copy of it, so an address that delivered one is kept only while there is room; one that
        /// delivered a signature made for this validator after the start (a read, a post) takes the place of one kept for a
        /// start alone. A copier can only gain a count of its own this way.
        /// </summary>
        public const int KeyEndpointsPerCeremony = 8;

        private sealed class KeyEndpoints
        {
            public readonly List<(string Address, bool Fresh)> Kept = new();
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Models.DKGSession, KeyEndpoints> _keyEndpoints = new();

        /// <summary>The ceremony's delegated coordinator key, or null when its leader signs its own content.</summary>
        private static string? DelegatedKey(object? session) =>
            session is Models.DKGSession d && !string.IsNullOrEmpty(d.ContentSigner) && !string.Equals(d.ContentSigner, d.LeaderAddress, StringComparison.Ordinal)
                ? d.ContentSigner : null;

        private static bool IsKeyEndpoint(object? session, string? address)
        {
            if (string.IsNullOrEmpty(address) || DelegatedKey(session) == null || !_keyEndpoints.TryGetValue((Models.DKGSession)session!, out var kept)) return false;
            lock (kept) return kept.Kept.Any(k => string.Equals(k.Address, address, StringComparison.Ordinal));
        }

        /// <summary>
        /// Notes that <paramref name="source"/>'s address delivered a signature of <paramref name="signer"/> that verified for
        /// <paramref name="session"/>: kept as the coordinator's when <paramref name="signer"/> is the ceremony's delegated
        /// key. <paramref name="atStart"/>: the signature was the start's own, the same in every copy of it.
        /// </summary>
        public static void NoteKeyEndpoint(object? session, string signer, Source? source, bool atStart = false)
        {
            var address = source?.Exact;
            if (string.IsNullOrEmpty(address) || DelegatedKey(session) is not { } key || !string.Equals(signer, key, StringComparison.Ordinal)) return;
            var kept = _keyEndpoints.GetOrCreateValue((Models.DKGSession)session!);
            lock (kept)
            {
                var at = kept.Kept.FindIndex(k => string.Equals(k.Address, address, StringComparison.Ordinal));
                if (at >= 0) { if (!atStart) kept.Kept[at] = (address, true); return; }
                if (kept.Kept.Count < KeyEndpointsPerCeremony) { kept.Kept.Add((address, !atStart)); return; }
                if (atStart) return;
                var startOnly = kept.Kept.FindIndex(k => !k.Fresh);
                if (startOnly >= 0) kept.Kept[startOnly] = (address, true);
            }
        }

        /// <summary>A request with no network address: served only by a host in this process, and not counted.</summary>
        private static readonly Source Uncounted = new("", Shared: false);

        /// <summary>
        /// A place taken in <see cref="Source"/>'s counts for one check, with the minutes it was taken in: given back by
        /// <see cref="Release"/> when the signature verifies, kept when it does not.
        /// </summary>
        public readonly record struct Reservation(Source Source, long SourceWindowMs, long OthersWindowMs);

        /// <summary>
        /// Takes a place for one check of a signature from <paramref name="source"/>, or null when it has no room now. The
        /// place is taken before the check, in one step with the test for room: requests checked at the same time each hold
        /// their own, so together they never take more than the counts allow. With <paramref name="checkedWhenFull"/>, a new
        /// source that finds the table of sources full (<see cref="MaxSources"/>) is checked uncounted instead of refused:
        /// for the start and backup routes, which were never refused for that before they were counted.
        /// </summary>
        public static Reservation? TryReserve(Source source, bool checkedWhenFull = false)
        {
            if (source.Key.Length == 0) return new Reservation(source, 0, 0);
            lock (_failed)
            {
                var now = NowMs();
                if (Used(source.Key, now) >= FailuresPerSourceAMinute) return null;
                if (source.Shared && Used(OthersKey, now) >= FailuresAMinuteFromOthers) return null;
                if (!_failed.ContainsKey(source.Key) && _failed.Count >= MaxSources)
                {
                    // Only finished minutes make room: clearing would hand sources still inside theirs a new count.
                    foreach (var done in _failed.Where(f => now - f.Value.WindowStartMs >= 60_000).Select(f => f.Key).ToList())
                        _failed.Remove(done);
                    if (_failed.Count >= MaxSources) return checkedWhenFull ? new Reservation(Uncounted, 0, 0) : null;
                }
                var sourceWindow = Count(source.Key, now);
                var othersWindow = source.Shared ? Count(OthersKey, now) : 0;
                return new Reservation(source, sourceWindow, othersWindow);
            }
        }

        /// <summary>Gives back the place of a check whose signature verified: only signatures that did not verify stay counted.</summary>
        public static void Release(Reservation reservation)
        {
            if (reservation.Source.Key.Length == 0) return;
            lock (_failed)
            {
                Uncount(reservation.Source.Key, reservation.SourceWindowMs);
                if (reservation.Source.Shared) Uncount(OthersKey, reservation.OthersWindowMs);
            }
        }

        /// <summary>
        /// Whether <paramref name="signature"/> is <paramref name="signer"/>'s over <paramref name="message"/>, checked only
        /// while <paramref name="source"/> has room and counted there when it does not verify. <paramref name="reason"/> is
        /// <see cref="Busy"/> when it was not checked, <paramref name="refusal"/> when it did not verify. With
        /// <paramref name="session"/> (a session this node holds), a check is also made only while the signer has room in
        /// that session's own count (<see cref="TakeForSession"/>), and one that verifies stays counted there.
        /// <paramref name="checkedWhenFull"/>: as for <see cref="TryReserve"/>.
        /// </summary>
        public static bool Checked(Source source, string signer, string message, string signature, out string reason, string refusal,
            object? session = null, bool checkedWhenFull = false)
        {
            // The same signature found to verify for this session this minute (a copy sent again, by anyone) costs nothing.
            if (session != null && KnownForSession(session, signer, message, signature)) { reason = ""; return true; }
            SessionCheck? taken = null;
            if (session != null && (taken = TakeForSession(session, signer, source.Network)) == null) { reason = Busy; return false; }
            if (TryReserve(source, checkedWhenFull) is not { } reserved) { GiveBack(taken); reason = Busy; return false; }
            if (VerifiedXCore.Services.SignatureService.VerifySignature(signer, message, signature))
            {
                Release(reserved);
                if (session != null) NoteVerifiedForSession(session, signer, message, signature, source);
                reason = "";
                return true;
            }
            GiveBack(taken);
            reason = refusal;
            return false;
        }

        /// <summary>
        /// <see cref="Checked"/> for a signature any one of <paramref name="signers"/> may have made (a leader's, or the
        /// coordinator its owner delegated to): under one place in each count, so a signature made by the second is not
        /// first charged as one of the first's that did not verify.
        /// </summary>
        public static bool CheckedByAny(Source source, IReadOnlyList<string> signers, string message, string signature, out string reason, string refusal, object? session = null)
        {
            if (signers.Count == 0) { reason = refusal; return false; }
            if (session != null && signers.Any(s => KnownForSession(session, s, message, signature))) { reason = ""; return true; }
            var first = signers[0];
            SessionCheck? taken = null;
            if (session != null && (taken = TakeForSession(session, first, source.Network)) == null) { reason = Busy; return false; }
            if (TryReserve(source) is not { } reserved) { GiveBack(taken); reason = Busy; return false; }
            foreach (var signer in signers)
                if (VerifiedXCore.Services.SignatureService.VerifySignature(signer, message, signature))
                {
                    Release(reserved);
                    if (session != null)
                    {
                        NoteVerifiedForSession(session, first, message, signature);
                        NoteKeyEndpoint(session, signer, source);
                    }
                    reason = "";
                    return true;
                }
            GiveBack(taken);
            reason = refusal;
            return false;
        }

        /// <summary>
        /// The source a start or backup request is counted as: a connection placed as a bonded validator's
        /// (<see cref="FrostConnectionLimits"/>) by its own address, any other caller by its network alone, never in the count
        /// every network without one of its own shares (<see cref="FailuresAMinuteFromOthers"/>). Their honest callers (a
        /// vault creation's leader, a withdrawal's requester, an exited holder) may be any node: in that shared count, bad
        /// signatures from a few networks kept it used and refused them.
        /// </summary>
        public static Source OfStartOrBackup(HttpContext context) => Of(context) with { Shared = false };

        /// <summary>
        /// A start or backup route's check of <paramref name="signer"/>'s signature over <paramref name="message"/>, made at
        /// <paramref name="signedAt"/>. One found to verify within <paramref name="skew"/> seconds (a copy of the request sent
        /// again, or the leader's retry) is not checked again. Any other is checked while <paramref name="source"/> has room
        /// and counted there when it does not verify; a new source that finds the table of sources full is checked uncounted,
        /// as these routes were before they were counted. <paramref name="busy"/>: refused unchecked, its source past its count.
        /// </summary>
        public static bool CheckedOnce(Source source, string? signer, string message, string? signature, long? signedAt, long skew, out bool busy)
        {
            busy = false;
            if (string.IsNullOrEmpty(signer) || string.IsNullOrEmpty(signature)) return false;
            var now = TimeUtil.GetTime();
            if (signedAt != null && FrostReadAuth.WasVerified(signer, message, signature, now, skew)) return true;
            if (TryReserve(source, checkedWhenFull: true) is not { } reserved) { busy = true; return false; }
            if (!VerifiedXCore.Services.SignatureService.VerifySignature(signer, message, signature)) return false;
            Release(reserved);
            if (signedAt is { } signed) FrostReadAuth.RememberVerified(signer, message, signature, signed, now);
            return true;
        }

        /// <summary>
        /// Checks of one signer's signatures that one session this node holds makes in a minute, whether they verify or not,
        /// before that signer's further requests for the session are refused unchecked. A check that verifies gives the
        /// sources' counts their place back, so a session's own leader or participant signing each request afresh (a
        /// signature is different each time, so none is remembered as checked) was never counted. The coordinator asks a
        /// validator again every 2 s at most (SendRetryingBusy, the signing share polls), and a result read carries two of
        /// its signatures: 30 asks a minute, 60 checks, and half again for margin. An honest coordinator makes about a
        /// dozen in a ceremony. Only signatures that verify stay counted here: one that does not is given back, and counted
        /// with its sender's source as before. A signature that verified is remembered for the rest of its minute, and a copy
        /// of it sent again (by anyone) is taken unchecked and uncounted: so nobody can use up a signer's count but the signer,
        /// signing anew.
        /// </summary>
        public const int ChecksPerSessionSignerAMinute = 90;

        /// <summary>
        /// Checks of one leader's signatures over all the sessions this node holds for it, a minute, whether they verify or
        /// not; and, at the same figure, of one delegated coordinator key's (a web wallet's ceremony, and its reruns). Per session alone, a leader
        /// keeping many finished sessions here (they are kept for an hour) had 90 checks a minute through each. A leader
        /// has at most eight ceremonies under way here at once (FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE,
        /// MAX_SIGNING_SESSIONS_PER_LEADER), and each asks at most once every 2 s (30 a minute): 240, about twice the dozen
        /// checks an honest ceremony makes a minute for each of the eight. Four checks a second per leader at most.
        /// </summary>
        public const int ChecksPerLeaderAMinute = 240;

        /// <summary>
        /// Checks of one participant's signatures over all the sessions held for it, a minute. A participant is a bonded
        /// validator, and its own node pulls each other participant's Round 1 once a session (FrostRound2Delivery): any leader
        /// can name it in sessions for nothing, so at the leader's figure junk sessions used it up and the participant's
        /// honest pulls were refused. Far above the sessions this node holds (FrostSessionStorage: 200 creations and the
        /// re-key room) times the few reads each takes from one participant.
        /// </summary>
        public const int ChecksPerParticipantAMinute = 2_400;

        /// <summary>
        /// Checks for held sessions, a minute, whether they verify or not, of signers that cost nothing to make (a leader
        /// without a bond, a participant without one), arriving from one network (a /24 or /64). A leader costs nothing to
        /// make, so a count per leader alone let many leaders, each keeping one finished session here, have their reads
        /// checked without end. A network starts at most eight key ceremonies here at once
        /// (FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE), and a node leads eight signings of its owners' as well
        /// (MAX_SIGNING_SESSIONS_PER_LEADER): sixteen ceremonies, each asking at most every 2 s (30 a minute), is 480. Eight
        /// checks a second for a network at most. A bonded validator and a web wallet's delegated coordinator are counted by
        /// their own key instead, never by the network they arrive from (<see cref="TakeForSession"/>).
        /// </summary>
        public const int ChecksPerNetworkAMinute = 480;

        /// <summary>
        /// Checks for held sessions, a minute, whether they verify or not, of one bonded validator (its VFX address, holding a
        /// locked bond: FrostConnectionLimits.HoldsLockedBond), whichever sessions they are for; and, apart from it, of the
        /// signers without a bond that arrive on one bonded validator's connection (leaders cost nothing to make, so behind
        /// one validator's connection many of them each had their own 240). An honest validator's checks here are its pulls
        /// as a participant (at most <see cref="ChecksPerParticipantAMinute"/>) and the ceremonies it leads
        /// (<see cref="ChecksPerLeaderAMinute"/>): twice the first, 80 a second at most for each bonded stake. Keyed by the
        /// validator's address, validators that share one network address have a count each.
        /// </summary>
        public const int ChecksPerValidatorAMinute = 2 * ChecksPerParticipantAMinute;

        /// <summary>The counts over sessions, by leader (or by participant), each in its own minute.</summary>
        private static readonly Dictionary<string, (long WindowStartMs, int Used)> _acrossSessions = new(StringComparer.Ordinal);
        /// <summary>Names counted over sessions at once before finished minutes are dropped.</summary>
        private const int AcrossSessionsBeforePruning = 4096;

        /// <summary>Whether each address read holds a locked bond, and at what tip: read again when the tip moves.</summary>
        private static readonly Dictionary<string, (long Height, bool Bonded)> _bonded = new(StringComparer.Ordinal);

        private static bool Bonded(string signer)
        {
            var height = Globals.LastBlock?.Height ?? 0;
            lock (_bonded)
                if (_bonded.TryGetValue(signer, out var known) && known.Height == height) return known.Bonded;
            var bonded = FrostConnectionLimits.HoldsLockedBondOrFalse(signer);
            lock (_bonded)
            {
                // Answers read at an earlier tip are dropped first; while the table is full of this tip's, a new one is not kept.
                if (_bonded.Count >= AcrossSessionsBeforePruning)
                    foreach (var old in _bonded.Where(b => b.Value.Height != height).Select(b => b.Key).ToList()) _bonded.Remove(old);
                if (_bonded.Count < AcrossSessionsBeforePruning) _bonded[signer] = (height, bonded);
            }
            return bonded;
        }

        /// <summary>
        /// The counts a check for <paramref name="session"/> by <paramref name="signer"/> is taken from over all sessions:
        /// <list type="bullet">
        /// <item>its role's: the session's leader for its leader's checks (<see cref="ChecksPerLeaderAMinute"/>), the
        /// coordinator a web wallet's owner delegated to for the coordinator's (a key of its own for each ceremony, at the
        /// leader's figure), the signer for anyone else's (<see cref="ChecksPerParticipantAMinute"/>);</item>
        /// <item>beside it, for a signer holding a locked validator bond, that validator's (<see cref="ChecksPerValidatorAMinute"/>);
        /// for a delegated coordinator, nothing more (it signs for one admitted ceremony); and for any other signer, the place
        /// it arrived from (<paramref name="arrival"/>): a bonded validator's connection, or its network.</item>
        /// </list>
        /// Signed traffic of a bonded validator or a coordinator is never counted by the network it arrives from, so a
        /// neighbour on the same /24 or /64 cannot use it up.
        /// </summary>
        private static (string Role, string? Beside) AcrossKeys(object session, string signer, string? arrival)
        {
            if (session is Models.DKGSession c && !string.IsNullOrEmpty(c.ContentSigner) && !string.Equals(c.ContentSigner, c.LeaderAddress, StringComparison.Ordinal)
                && string.Equals(signer, c.ContentSigner, StringComparison.Ordinal))
                return ("coordinator:" + signer, null);
            var role = session switch
            {
                Models.DKGSession d when string.Equals(signer, d.LeaderAddress, StringComparison.Ordinal) => "leader:" + d.LeaderAddress,
                Models.SigningSession g when string.Equals(signer, g.LeaderAddress, StringComparison.Ordinal) => "leader:" + g.LeaderAddress,
                _ => "signer:" + signer,
            };
            if (Bonded(signer)) return (role, "validator:" + signer);
            return (role, arrival == null ? null : "network " + arrival);
        }

        private static int LimitOf(string key) =>
            key.StartsWith("leader:", StringComparison.Ordinal) || key.StartsWith("coordinator:", StringComparison.Ordinal) ? ChecksPerLeaderAMinute
            : key.StartsWith("signer:", StringComparison.Ordinal) ? ChecksPerParticipantAMinute
            : key.StartsWith("validator:", StringComparison.Ordinal) || key.StartsWith("network via:", StringComparison.Ordinal) ? ChecksPerValidatorAMinute
            : ChecksPerNetworkAMinute;

        private static bool TryTakeAcross(string key)
        {
            lock (_acrossSessions)
            {
                var now = NowMs();
                if (!_acrossSessions.TryGetValue(key, out var entry) || now - entry.WindowStartMs >= 60_000)
                {
                    if (!_acrossSessions.ContainsKey(key) && _acrossSessions.Count >= AcrossSessionsBeforePruning)
                        foreach (var done in _acrossSessions.Where(e => now - e.Value.WindowStartMs >= 60_000).Select(e => e.Key).ToList())
                            _acrossSessions.Remove(done);
                    entry = (now, 0);
                }
                if (entry.Used >= LimitOf(key)) return false;
                _acrossSessions[key] = (entry.WindowStartMs, entry.Used + 1);
                return true;
            }
        }

        /// <summary>Tests only: what a count over sessions holds in its current minute.</summary>
        internal static int AcrossUsedForTests(string key)
        {
            lock (_acrossSessions) return _acrossSessions.TryGetValue(key, out var entry) && NowMs() - entry.WindowStartMs < 60_000 ? entry.Used : 0;
        }

        private static void GiveBackAcross(string key)
        {
            lock (_acrossSessions)
                if (_acrossSessions.TryGetValue(key, out var entry) && entry.Used > 0)
                {
                    if (entry.Used == 1) _acrossSessions.Remove(key);
                    else _acrossSessions[key] = (entry.WindowStartMs, entry.Used - 1);
                }
        }

        internal sealed class SessionChecks
        {
            public readonly Dictionary<string, (long WindowStartMs, int Used)> BySigner = new(StringComparer.Ordinal);
            /// <summary>The checks that verified, by signer, in that signer's current minute: at most its count of them.</summary>
            public readonly Dictionary<string, HashSet<string>> Verified = new(StringComparer.Ordinal);
        }

        /// <summary>What a check is remembered by: a hash of its message and signature, each preceded by its length.</summary>
        private static string CheckKey(string message, string signature) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"{message.Length}:{message}{signature.Length}:{signature}")));

        /// <summary>Whether this exact check of <paramref name="signer"/>'s verified for <paramref name="session"/> in the signer's current minute.</summary>
        public static bool KnownForSession(object session, string signer, string message, string signature)
        {
            if (!_bySession.TryGetValue(session, out var checks)) return false;
            lock (checks)
                return checks.BySigner.TryGetValue(signer, out var entry) && NowMs() - entry.WindowStartMs < 60_000
                    && checks.Verified.TryGetValue(signer, out var verified) && verified.Contains(CheckKey(message, signature));
        }

        /// <summary>
        /// Remembers a check taken by <see cref="TakeForSession"/> that verified, for the rest of the signer's minute; with
        /// <paramref name="from"/>, notes where it came from (<see cref="NoteKeyEndpoint"/>).
        /// </summary>
        public static void NoteVerifiedForSession(object session, string signer, string message, string signature, Source? from = null)
        {
            NoteKeyEndpoint(session, signer, from);
            if (!_bySession.TryGetValue(session, out var checks)) return;
            lock (checks)
            {
                if (!checks.Verified.TryGetValue(signer, out var verified)) checks.Verified[signer] = verified = new HashSet<string>(StringComparer.Ordinal);
                verified.Add(CheckKey(message, signature));
            }
        }

        /// <summary>Each held session's counts, kept with the session object and gone with it.</summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, SessionChecks> _bySession = new();

        /// <summary>
        /// One check taken by <see cref="TakeForSession"/>: the counts it took, and the minute of the session's count it took
        /// its place in. Given back once at most (<see cref="GiveBack"/>), and only its own counts: checks of one signer made
        /// at the same time from different places each give back what they took.
        /// </summary>
        public sealed class SessionCheck
        {
            internal readonly SessionChecks Checks;
            internal readonly string Signer;
            internal readonly string Role;
            internal readonly string? Beside;
            internal readonly long WindowStartMs;
            internal int GivenBack;

            internal SessionCheck(SessionChecks checks, string signer, (string Role, string? Beside) keys, long windowStartMs)
            {
                Checks = checks;
                Signer = signer;
                (Role, Beside) = keys;
                WindowStartMs = windowStartMs;
            }
        }

        /// <summary>
        /// Takes one check of <paramref name="signer"/>'s signature for <paramref name="session"/>; null when its minute's
        /// count (<see cref="ChecksPerSessionSignerAMinute"/>), or a count over all sessions (<see cref="AcrossKeys"/>), is
        /// used. <paramref name="network"/> is where the request arrived from (<see cref="Source.Network"/>), counted only for
        /// a signer that costs nothing to make. A caller only names a signer the session allows (its leader, its coordinator, a
        /// participant), so each session holds a count for a bounded set of names. A check that verifies stays counted; one
        /// that does not, or that is not made, is given back with <see cref="GiveBack"/>.
        /// </summary>
        public static SessionCheck? TakeForSession(object session, string signer, string? network = null)
        {
            var checks = _bySession.GetOrCreateValue(session);
            // The session's own count first: a signer past it costs no read of the state.
            lock (checks)
                if (checks.BySigner.TryGetValue(signer, out var seen) && NowMs() - seen.WindowStartMs < 60_000 && seen.Used >= ChecksPerSessionSignerAMinute) return null;
            var keys = AcrossKeys(session, signer, network); // outside the session's lock: a bond is read from the state
            lock (checks)
            {
                var now = NowMs();
                if (!checks.BySigner.TryGetValue(signer, out var entry) || now - entry.WindowStartMs >= 60_000)
                {
                    entry = (now, 0);
                    checks.Verified.Remove(signer); // a new minute: what verified in the last is checked again
                }
                if (entry.Used >= ChecksPerSessionSignerAMinute) return null;
                if (!TryTakeAcross(keys.Role)) return null;
                if (keys.Beside != null && !TryTakeAcross(keys.Beside)) { GiveBackAcross(keys.Role); return null; }
                checks.BySigner[signer] = (entry.WindowStartMs, entry.Used + 1);
                return new SessionCheck(checks, signer, keys, entry.WindowStartMs);
            }
        }

        /// <summary>Gives back a check taken by <see cref="TakeForSession"/> whose signature did not verify, or that was not made: its own counts, once.</summary>
        public static void GiveBack(SessionCheck? check)
        {
            if (check == null || Interlocked.Exchange(ref check.GivenBack, 1) == 1) return;
            GiveBackAcross(check.Role);
            if (check.Beside != null) GiveBackAcross(check.Beside);
            var checks = check.Checks;
            lock (checks)
                if (checks.BySigner.TryGetValue(check.Signer, out var entry) && entry.WindowStartMs == check.WindowStartMs && entry.Used > 0)
                {
                    // An entry back at nothing is dropped: a name that never verified holds no place in the session.
                    if (entry.Used == 1 && !checks.Verified.ContainsKey(check.Signer)) checks.BySigner.Remove(check.Signer);
                    else checks.BySigner[check.Signer] = (entry.WindowStartMs, entry.Used - 1);
                }
        }

        private static int Used(string key, long now) =>
            _failed.TryGetValue(key, out var entry) && now - entry.WindowStartMs < 60_000 ? entry.Failed : 0;

        /// <summary>Counts one in <paramref name="key"/>'s current minute and returns when that minute began.</summary>
        private static long Count(string key, long now)
        {
            if (!_failed.TryGetValue(key, out var entry) || now - entry.WindowStartMs >= 60_000) entry = (now, 0);
            _failed[key] = (entry.WindowStartMs, entry.Failed + 1);
            return entry.WindowStartMs;
        }

        /// <summary>Takes one back from <paramref name="key"/>'s count, if its minute is still the one it was counted in.</summary>
        private static void Uncount(string key, long windowStartMs)
        {
            if (_failed.TryGetValue(key, out var entry) && entry.WindowStartMs == windowStartMs && entry.Failed > 0)
                _failed[key] = (entry.WindowStartMs, entry.Failed - 1);
        }

        /// <summary>Tests only.</summary>
        internal static void Clear() { lock (_failed) _failed.Clear(); _bySession.Clear(); lock (_acrossSessions) _acrossSessions.Clear(); lock (_bonded) _bonded.Clear(); }
    }
}
