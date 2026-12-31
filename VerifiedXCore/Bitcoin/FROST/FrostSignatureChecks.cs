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
    /// <item>A connection placed as a funded validator's (<see cref="FrostConnectionLimits"/>), the address a session was
    /// started from (its leader's node), and an address that delivered a signature of a held session's own key that
    /// verified (<see cref="NoteKeyEndpoint"/>) each have a count of their own, by address. Every other caller is counted
    /// with its network (<see cref="RemoteIp.Group"/>), at most <see cref="FailuresPerAddressAMinute"/> of the network's
    /// count from any one address (kept with its network's count, for failed checks only), and, where shared, all of them
    /// together in one count (<see cref="FailuresAMinuteFromOthers"/>).</item>
    /// <item>On the start and backup routes, which were not counted before, a request from an address with no failed
    /// check this minute is still checked when its network's count is used (<see cref="CheckedOnce"/>), within
    /// <see cref="FirstChecksPerNetworkAMinute"/> a minute for the network.</item>
    /// <item>The table of sources holds <see cref="MaxSources"/>; when it is full and no source's minute has ended, a new
    /// source is refused unchecked (checked uncounted on the start and backup routes). On the held-session routes one that
    /// proved who it is is counted: a bonded validator's connection past the table's size, and an address that proved a held
    /// session's key in that session's own record (<see cref="TryReserveIn"/>).</item>
    /// <item>A request signed by a held session's own key, from an address not kept for it yet, is checked once even while
    /// its network's count is used (<see cref="TryReserveFor"/>): one a minute for each address, eight a minute for each
    /// session.</item>
    /// </list>
    /// Node-local: it decides only how soon this node stops checking signatures for a caller.
    /// </summary>
    public static class FrostSignatureChecks
    {
        /// <summary>Signatures that did not verify, a minute, after which one source's requests are refused unchecked.</summary>
        public const int FailuresPerSourceAMinute = 30;
        /// <summary>Signatures that did not verify, a minute, from every source without a count of its own, together.</summary>
        public const int FailuresAMinuteFromOthers = 120;
        /// <summary>
        /// Of a network's <see cref="FailuresPerSourceAMinute"/>, what one address in it may use a minute: a neighbour needs
        /// ten addresses in a /24 to use a network's whole count, and its first three bad signatures leave the rest to others.
        /// </summary>
        public const int FailuresPerAddressAMinute = 3;
        /// <summary>Why a request was refused unchecked; a caller may send it again later.</summary>
        public const string Busy = "too many signatures that did not verify came from this network or from others; send it again later";

        /// <summary>
        /// Sources counted at once, bonded validators' connections besides (one address each); past it, a new source is refused
        /// unchecked until a minute has passed. Settable for tests only.
        /// </summary>
        internal static int MaxSources = 10_000;
        /// <summary>
        /// On the start and backup routes, checks a minute made for one network past its used count, each for an address of
        /// it with no failed check this minute (<see cref="CheckedOnce"/>): as many as an IPv4 /24 has addresses, so no
        /// neighbour in a /24 can use them all up before the coordinator's own address.
        /// </summary>
        public const int FirstChecksPerNetworkAMinute = 256;
        /// <summary>Tests only.</summary>
        internal static Func<long> NowMs = () => Environment.TickCount64;

        private const string OthersKey = "others";

        /// <summary>
        /// One source's failed checks in its current minute; for a network, each address's part of them (an address is kept
        /// only while it has a failed check counted, so a network holds no more addresses than checks it counts), and the
        /// checks made past its used count on the start and backup routes.
        /// </summary>
        private sealed class Failures
        {
            public long WindowStartMs;
            public int Failed;
            public Dictionary<string, int>? ByAddress;
            /// <summary>Of <see cref="ByAddress"/>, the start and backup routes' checks still being made (<see cref="CheckedOnce"/>).</summary>
            public Dictionary<string, int>? InFlight;
            public int FirstChecks;
            /// <summary>Begun past the table's size (a bonded validator's connection): no count of the start and backup routes.</summary>
            public bool PastSize;
            /// <summary>
            /// The addresses that had a first check past the network's used count this minute (<see cref="TryFirstCheck"/>),
            /// by a 64-bit hash of the address: true once it failed, false while it is being made. At most
            /// <see cref="FirstChecksPerNetworkAMinute"/>, and 8 bytes each.
            /// </summary>
            public Dictionary<long, bool>? FirstChecked;
            /// <summary>Whether this minute is queued to be dropped when it ends (<see cref="DropEndedAddressParts"/>).</summary>
            public bool Queued;
        }

        private static readonly Dictionary<string, Failures> _failed = new(StringComparer.Ordinal);

        /// <summary>
        /// Address parts kept now over every network (for tests). There is no bound over all networks, so no network's
        /// traffic can take another's: each network holds at most its own count's worth of address parts (an address part is
        /// kept only while it has a failed check counted) and <see cref="FirstChecksPerNetworkAMinute"/> first-check records
        /// of 8 bytes, the table of sources holds at most <see cref="MaxSources"/> networks, and all of it is dropped once its
        /// minute ends (<see cref="DropEndedAddressParts"/>). At most about 150 MB when every one of 10,000 networks uses all
        /// of it in one minute: about 94 MB of first-check records (331 slots of about 28 bytes, times 10,000), about 42 MB
        /// for 30 IPv6 address strings a network, and about 12 MB for checks in flight and the entries themselves. On top of
        /// that, up to about 20 MB more, the same order: the check-through's address parts past a network's count (8 a
        /// session a minute, up to about 10 MB) and the counts over sessions (<see cref="MaxAcrossSessions"/>, at most
        /// about 10 MB).
        /// </summary>
        private static int _addressParts;
        /// <summary>The networks with address parts, in the order their minute began, so ended minutes are dropped in turn.</summary>
        private static readonly Queue<(string Key, long WindowStartMs)> _withAddressParts = new();

        /// <summary>Drops the address parts of every network whose minute has ended (under the lock of <see cref="_failed"/>).</summary>
        private static void DropEndedAddressParts(long now)
        {
            while (_withAddressParts.Count > 0 && now - _withAddressParts.Peek().WindowStartMs >= 60_000)
            {
                var (key, window) = _withAddressParts.Dequeue();
                if (_failed.TryGetValue(key, out var entry) && entry.WindowStartMs == window) ClearAddressParts(entry);
            }
        }

        private static void ClearAddressParts(Failures entry)
        {
            if (entry.ByAddress != null) _addressParts -= entry.ByAddress.Count;
            entry.ByAddress = null;
            entry.InFlight = null;
            entry.FirstChecked = null;
            entry.Queued = false;
        }

        /// <summary>Queues a network's minute to be dropped when it ends, once.</summary>
        private static void QueueToDrop(string key, Failures entry)
        {
            if (entry.Queued) return;
            entry.Queued = true;
            _withAddressParts.Enqueue((key, entry.WindowStartMs));
        }

        /// <summary>The key of <see cref="AddressHash"/>, made once a process, so its records cannot be worked out elsewhere.</summary>
        private static readonly byte[] AddressHashKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

        /// <summary>The 64-bit record of an address's first check (<see cref="Failures.FirstChecked"/>), keyed with <see cref="AddressHashKey"/>.</summary>
        private static long AddressHash(string address) =>
            BitConverter.ToInt64(System.Security.Cryptography.HMACSHA256.HashData(AddressHashKey, System.Text.Encoding.UTF8.GetBytes(address)), 0);

        /// <summary>Whether an address's first check this minute failed (it then counts as one of its failed checks).</summary>
        private static bool FirstCheckFailed(Failures entry, string address) =>
            entry.FirstChecked != null && entry.FirstChecked.TryGetValue(AddressHash(address), out var failed) && failed;

        /// <summary>
        /// The count a request's failed checks go to, and whether it also takes from the count every other caller shares.
        /// <paramref name="Network"/>: where the request arrived from, for the checks of a signer that costs nothing to make
        /// (<see cref="TakeForSession"/>): a bonded validator's connection by its address (<see cref="ChecksPerValidatorAMinute"/>),
        /// any other by nothing more. <paramref name="Exact"/>: the sender's own address. The last two are what this node knows
        /// of the connection's address, never what the request says. <paramref name="Validator"/>: it is placed as a bonded
        /// validator's (<see cref="FrostConnectionLimits"/>). <paramref name="ProvedFor"/>: the held session that was started from
        /// it, or that keeps it as its key's (<see cref="NoteKeyEndpoint"/>).
        /// </summary>
        public readonly record struct Source(string Key, bool Shared, string? Network = null, string? Exact = null, bool Validator = false, object? ProvedFor = null);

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
            var keyEndpoint = IsKeyEndpoint(session, text, out _);
            var own = validator != null
                || (!string.IsNullOrEmpty(startEndpoint)
                    && FrostSigningAuthorization.SameLeaderEndpoint(startEndpoint, FrostSigningAuthorization.NormalizeRemoteIp(remote)))
                || keyEndpoint;
            var loopback = context.Features.Get<FrostConnectionLimits.Place>()?.Source == "loopback";
            var arrival = validator != null ? "via:" + text : "net:" + RemoteIp.Group(remote);
            // The operator at the machine (a connection placed as loopback) is one network of its own, as before: no
            // address's part of it, and no address kept.
            var exact = loopback ? null : text;
            return own ? new Source("own:" + text, Shared: false, arrival, exact, validator != null, session) : new Source("net:" + RemoteIp.Group(remote), Shared: true, arrival, exact);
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
        /// Addresses kept for one held session as its own key's: each delivered a signature of that key that verified here.
        /// The key is the coordinator a web wallet's owner delegated to, or else the session's leader (a node leading a
        /// creation with its own key, a withdrawal's requester). Their failed checks are counted by that address alone, so a
        /// neighbour on its /24 or /64 sending signatures that do not verify fills its own network's count, not the key
        /// holder's. A start's signature is the same in every copy of it, so an address that delivered one is kept only while
        /// there is room, or in the place <see cref="GivesWay"/> names; one that delivered a signature made for this validator
        /// after the start (a read, a post) takes the place of one kept for a start alone. A copier can only gain a count of
        /// its own this way.
        /// </summary>
        public const int KeyEndpointsPerCeremony = 8;

        private sealed class KeyEndpoints
        {
            public readonly List<(string Address, bool Fresh)> Kept = new();
            /// <summary>The checks counted here by source, each in its own minute (<see cref="TryReserveIn"/>).</summary>
            public readonly Dictionary<string, (long WindowStartMs, int Failed)> Failed = new(StringComparer.Ordinal);
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, KeyEndpoints> _keyEndpoints = new();

        /// <summary>The ceremony's delegated coordinator key, or null when its leader signs its own content.</summary>
        private static string? DelegatedKey(object? session) =>
            session is Models.DKGSession d && !string.IsNullOrEmpty(d.ContentSigner) && !string.Equals(d.ContentSigner, d.LeaderAddress, StringComparison.Ordinal)
                ? d.ContentSigner : null;

        /// <summary>The key a held session's own requests are signed with: its delegated coordinator's, or else its leader's.</summary>
        private static string? SessionKey(object? session) => DelegatedKey(session) ?? session switch
        {
            Models.DKGSession d => d.LeaderAddress,
            Models.SigningSession g => g.LeaderAddress,
            _ => null,
        };

        private static bool IsKeyEndpoint(object? session, string? address, out bool fresh)
        {
            fresh = false;
            if (string.IsNullOrEmpty(address) || session == null || SessionKey(session) == null || !_keyEndpoints.TryGetValue(session, out var kept)) return false;
            lock (kept)
            {
                var at = kept.Kept.FindIndex(k => string.Equals(k.Address, address, StringComparison.Ordinal));
                if (at < 0) return false;
                fresh = kept.Kept[at].Fresh;
                return true;
            }
        }

        /// <summary>Tests only: whether <paramref name="address"/> is kept as <paramref name="session"/>'s own key's.</summary>
        internal static bool IsKeyEndpointForTests(object session, string address) => IsKeyEndpoint(session, address, out _);

        /// <summary>
        /// Notes that <paramref name="source"/>'s address delivered a signature of <paramref name="signer"/> that verified for
        /// <paramref name="session"/>: kept as the key holder's when <paramref name="signer"/> is the session's own key
        /// (<see cref="SessionKey"/>). <paramref name="atStart"/>: the signature was the start's own, the same in every copy of it.
        /// </summary>
        public static void NoteKeyEndpoint(object? session, string signer, Source? source, bool atStart = false)
        {
            var address = source?.Exact;
            if (string.IsNullOrEmpty(address) || session == null || SessionKey(session) is not { } key || !string.Equals(signer, key, StringComparison.Ordinal)) return;
            var kept = _keyEndpoints.GetOrCreateValue(session);
            lock (kept)
            {
                var at = kept.Kept.FindIndex(k => string.Equals(k.Address, address, StringComparison.Ordinal));
                if (at >= 0) { if (!atStart) kept.Kept[at] = (address, true); return; }
                if (kept.Kept.Count < KeyEndpointsPerCeremony) { kept.Kept.Add((address, !atStart)); return; }
                var place = atStart ? GivesWay(kept.Kept, address) : kept.Kept.FindIndex(k => !k.Fresh);
                if (place < 0) return;
                if (!atStart) { kept.Kept[place] = (address, true); return; }
                kept.Kept.RemoveAt(place);
                kept.Kept.Add((address, false)); // in the order they came
            }
        }

        /// <summary>
        /// With every place taken, the one an address of a network that holds none gets for a start: of the network holding the
        /// most (an IPv4 /24, an IPv6 /48), the address that came last and is kept for a start alone. A network's first address
        /// stays, so each network keeps a place. -1: none.
        /// </summary>
        private static int GivesWay(List<(string Address, bool Fresh)> kept, string address)
        {
            static string Network(string a) => System.Net.IPAddress.TryParse(a, out var ip) ? RemoteIp.Group(ip, v6Bits: 48)! : a;
            var networks = kept.Select(k => Network(k.Address)).ToList();
            if (networks.Contains(Network(address))) return -1;
            return Enumerable.Range(0, kept.Count).Where(i => !kept[i].Fresh && networks.IndexOf(networks[i]) < i)
                .OrderByDescending(i => networks.Count(n => n == networks[i])).ThenByDescending(i => i).DefaultIfEmpty(-1).First();
        }

        /// <summary>A request with no network address: served only by a host in this process, and not counted.</summary>
        private static readonly Source Uncounted = new("", Shared: false);

        /// <summary>
        /// A place taken in <see cref="Source"/>'s counts for one check, with the minutes it was taken in (-1: not taken
        /// there): given back by <see cref="Release"/> when the signature verifies, kept when it does not.
        /// <paramref name="SessionWindowMs"/>: the minute of a place taken in the session's own record (<see cref="TryReserveIn"/>).
        /// </summary>
        public readonly record struct Reservation(Source Source, long SourceWindowMs, long OthersWindowMs, long AddressWindowMs = -1,
            object? Through = null, long ThroughWindowMs = -1, long ThroughAtMs = -1, bool FirstCheck = false, bool Tracked = false, long FirstCheckHash = 0,
            long SessionWindowMs = -1);

        /// <summary>Whether a source's address has a part of its network's count: a source counted by network, its address known.</summary>
        private static bool HasAddressPart(Source source) =>
            source.Exact != null && source.Key.StartsWith("net:", StringComparison.Ordinal);

        /// <summary>
        /// Takes a place for one check of a signature from <paramref name="source"/>, or null when it has no room now. The
        /// place is taken before the check, in one step with the test for room: requests checked at the same time each hold
        /// their own, so together they never take more than the counts allow. With <paramref name="checkedWhenFull"/>, a new
        /// source that finds the table of sources full (<see cref="MaxSources"/>) is checked uncounted instead of refused:
        /// for the start and backup routes, which were never refused for that before they were counted. On the held-session
        /// routes a bonded validator's connection is counted there all the same, and an address that proved a held session's
        /// key in that session's record.
        /// </summary>
        public static Reservation? TryReserve(Source source, bool checkedWhenFull = false) => TryReserve(source, checkedWhenFull, track: false, out _);

        /// <param name="track">The check is settled by the caller (<see cref="Settle"/> when it fails): while it is made, its
        /// address's part counts it as in flight, not as a failure (<see cref="TryFirstCheck"/>).</param>
        /// <param name="waitFor">With <paramref name="track"/>: the address's three are used only with checks still being made,
        /// so the caller waits for one of them to end rather than refusing this one (<see cref="CheckedOnce"/>).</param>
        private static Reservation? TryReserve(Source source, bool checkedWhenFull, bool track, out bool waitFor)
        {
            waitFor = false;
            if (source.Key.Length == 0) return new Reservation(source, 0, 0);
            var part = HasAddressPart(source);
            lock (_failed)
            {
                var now = NowMs();
                DropEndedAddressParts(now);
                if (checkedWhenFull && source.Validator && _failed.TryGetValue(source.Key, out var past) && past.PastSize)
                {
                    if (now - past.WindowStartMs < 60_000) return new Reservation(Uncounted, 0, 0);
                    _failed.Remove(source.Key);
                }
                if (Used(source.Key, now) >= FailuresPerSourceAMinute) return null;
                if (source.Shared && Used(OthersKey, now) >= FailuresAMinuteFromOthers) return null;
                if (part && FailedByAddress(source.Key, source.Exact!, now) >= FailuresPerAddressAMinute)
                {
                    // Checks in flight hold places of the three, so the bound holds while they are made; one that verifies
                    // gives its place back, so a node's fourth start made beside three of its own waits (CheckedOnce) until
                    // a place is free or none of the address's checks is still being made, a second at most.
                    waitFor = track && InFlightByAddress(source.Key, source.Exact!, now) > 0;
                    return null;
                }
                // A minute begun in the session's record is counted there to its end, also once the table has room.
                if (UsedIn(source, now) != null) return TryReserveIn(source.ProvedFor!, source, now);
                if (!HasRoomFor(source.Key, now) && (checkedWhenFull || !source.Validator))
                    return checkedWhenFull ? new Reservation(Uncounted, 0, 0) : source.ProvedFor is { } session ? TryReserveIn(session, source, now) : null;
                var sourceWindow = Count(source.Key, now, part ? source.Exact : null, track);
                var othersWindow = source.Shared ? Count(OthersKey, now) : 0;
                return new Reservation(source, sourceWindow, othersWindow, part ? sourceWindow : -1, Tracked: track && part);
            }
        }

        /// <summary>
        /// Whether <paramref name="key"/> may be counted in the table of sources: it is there, or there is room for it once
        /// the sources whose minute has ended are dropped. Only finished minutes make room: clearing would hand sources still
        /// inside theirs a new count.
        /// </summary>
        private static bool HasRoomFor(string key, long now)
        {
            if (_failed.ContainsKey(key) || _failed.Count < MaxSources) return true;
            foreach (var done in _failed.Where(f => now - f.Value.WindowStartMs >= 60_000).Select(f => f.Key).ToList())
            {
                ClearAddressParts(_failed[done]);
                _failed.Remove(done);
            }
            return _failed.Count < MaxSources;
        }

        /// <summary>
        /// The checks counted for a source in the record of the session it proved (<see cref="TryReserveIn"/>), in a minute that
        /// still runs; null when it has none there. A bonded validator's connection is never counted there.
        /// </summary>
        private static int? UsedIn(Source source, long now)
        {
            if (source.Validator || source.ProvedFor is not { } session || !_keyEndpoints.TryGetValue(session, out var record)) return null;
            lock (record) return record.Failed.TryGetValue(source.Key, out var entry) && now - entry.WindowStartMs < 60_000 ? entry.Failed : null;
        }

        /// <summary>
        /// Takes a place for one check of a source that proved <paramref name="session"/>'s key (<see cref="Source.ProvedFor"/>)
        /// and finds the table of sources full: in the session's own record, <see cref="FailuresPerSourceAMinute"/> for each
        /// source. Only requests from that address for that session use its count; the record holds the session's few
        /// addresses, drops ended minutes, and goes with the session.
        /// </summary>
        private static Reservation? TryReserveIn(object session, Source source, long now)
        {
            var record = _keyEndpoints.GetOrCreateValue(session);
            lock (record)
            {
                foreach (var ended in record.Failed.Where(f => now - f.Value.WindowStartMs >= 60_000).Select(f => f.Key).ToList()) record.Failed.Remove(ended);
                if (!record.Failed.TryGetValue(source.Key, out var entry)) entry = (now, 0);
                if (entry.Failed >= FailuresPerSourceAMinute) return null;
                record.Failed[source.Key] = (entry.WindowStartMs, entry.Failed + 1);
                return new Reservation(source, -1, -1, SessionWindowMs: entry.WindowStartMs);
            }
        }

        /// <summary>Gives back a place taken by <see cref="TryReserveIn"/>, in the minute it was taken in.</summary>
        private static void ReleaseIn(object session, Reservation reservation)
        {
            if (!_keyEndpoints.TryGetValue(session, out var record)) return;
            lock (record)
            {
                if (!record.Failed.TryGetValue(reservation.Source.Key, out var entry) || entry.WindowStartMs != reservation.SessionWindowMs) return;
                if (entry.Failed <= 1) record.Failed.Remove(reservation.Source.Key);
                else record.Failed[reservation.Source.Key] = (entry.WindowStartMs, entry.Failed - 1);
            }
        }

        /// <summary>Checks made past a used count for one session, a minute (<see cref="TryReserveFor"/>).</summary>
        public const int ChecksThroughPerSessionAMinute = 8;

        private sealed class ChecksThrough
        {
            public long WindowStartMs;
            public int Used;
            public readonly Dictionary<string, long> LastByAddress = new(StringComparer.Ordinal);
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, ChecksThrough> _checksThrough = new();

        /// <summary>
        /// <see cref="TryReserve"/>; and when that finds no room, one check let through for a request signed by
        /// <paramref name="session"/>'s own key (<see cref="SessionKey"/>: its delegated coordinator, or its leader) from an
        /// address that has not verified that key here since the start, while that address has not used its own part of
        /// its network's count (<see cref="FailuresPerAddressAMinute"/>), or its own count. A check so let through that fails
        /// uses the address's minute and one of the session's <see cref="ChecksThroughPerSessionAMinute"/> a minute; one
        /// that verifies gives both back (a read's two signatures each pass this way). The key holder's first request from an
        /// address is so checked even while a neighbour keeps its network's count used; if it verifies the address is kept
        /// as the key holder's (<see cref="NoteKeyEndpoint"/>), and if it does not it is counted with its network as any
        /// other. A copy of a signature that verified before is taken without a check and earns nothing.
        /// </summary>
        public static Reservation? TryReserveFor(Source source, object? session, IEnumerable<string> signers)
        {
            if (TryReserve(source) is { } reserved) return reserved;
            if (session == null || source.Exact == null || source.Key.Length == 0) return null;
            if (SessionKey(session) is not { } key || !signers.Contains(key, StringComparer.Ordinal)) return null;
            // An address that verified the key after the start has a count of its own and needs none of this.
            if (IsKeyEndpoint(session, source.Exact, out var fresh) && fresh) return null;
            var network = source.Key.StartsWith("net:", StringComparison.Ordinal);
            if (network && !HasAddressPart(source)) return null;
            var through = _checksThrough.GetOrCreateValue(session);
            lock (_failed)
            lock (through)
            {
                var now = NowMs();
                DropEndedAddressParts(now);
                // Not for an address that has used its own part (its network's, or its own count): that one sent junk.
                if (network ? FailedByAddress(source.Key, source.Exact!, now) >= FailuresPerAddressAMinute
                    : Used(source.Key, now) >= FailuresPerSourceAMinute || UsedIn(source, now) >= FailuresPerSourceAMinute) return null;
                // Counted like any check, so only where the table of sources has room for it.
                if (!HasRoomFor(source.Key, now)) return null;
                if (now - through.WindowStartMs >= 60_000) { through.WindowStartMs = now; through.Used = 0; }
                if (through.Used >= ChecksThroughPerSessionAMinute) return null;
                if (through.LastByAddress.TryGetValue(source.Exact, out var last) && now - last < 60_000) return null;
                foreach (var old in through.LastByAddress.Where(e => now - e.Value >= 60_000).Select(e => e.Key).ToList()) through.LastByAddress.Remove(old);
                through.LastByAddress[source.Exact] = now;
                through.Used++;
                // Counted with its source as any check (past the count's room), and given back if it verifies, the let-through
                // too: only checks that fail use the address's minute and the session's eight.
                var window = Count(source.Key, now, network ? source.Exact : null);
                return new Reservation(source, window, -1, network ? window : -1, session, through.WindowStartMs, now);
            }
        }

        /// <summary><see cref="TryReserveFor"/> for one signer.</summary>
        public static Reservation? TryReserveFor(Source source, object? session, string signer) => TryReserveFor(source, session, new[] { signer });

        /// <summary>Gives back the place of a check whose signature verified: only signatures that did not verify stay counted.</summary>
        public static void Release(Reservation reservation)
        {
            if (reservation.Source.Key.Length == 0) return;
            if (reservation.SessionWindowMs >= 0 && reservation.Source.ProvedFor is { } held) { ReleaseIn(held, reservation); return; }
            lock (_failed)
            {
                Uncount(reservation.Source.Key, reservation.SourceWindowMs, reservation.AddressWindowMs >= 0 ? reservation.Source.Exact : null, reservation.FirstCheck, reservation.Tracked);
                // A first check that verified leaves no record: the address may have another.
                if (reservation.FirstCheck && _failed.TryGetValue(reservation.Source.Key, out var entry) && entry.WindowStartMs == reservation.SourceWindowMs)
                    entry.FirstChecked?.Remove(reservation.FirstCheckHash);
                if (reservation.Source.Shared && reservation.OthersWindowMs >= 0) Uncount(OthersKey, reservation.OthersWindowMs);
                if (reservation.Through is { } session && reservation.Source.Exact is { } exact && _checksThrough.TryGetValue(session, out var through))
                    lock (through)
                    {
                        // Only within the minute it was taken in, and only the address's own mark: a later minute's count is its own.
                        if (through.LastByAddress.TryGetValue(exact, out var at) && at == reservation.ThroughAtMs) through.LastByAddress.Remove(exact);
                        if (through.WindowStartMs == reservation.ThroughWindowMs && through.Used > 0) through.Used--;
                    }
            }
        }

        /// <summary>A check taken with tracking (<see cref="CheckedOnce"/>) whose signature did not verify: it stays counted, no longer in flight.</summary>
        private static void Settle(Reservation reservation)
        {
            if (reservation.Source.Exact is not { } address) return;
            lock (_failed)
            {
                if (!_failed.TryGetValue(reservation.Source.Key, out var entry) || entry.WindowStartMs != reservation.SourceWindowMs) return;
                if (reservation.Tracked) LeaveInFlight(entry, address);
                if (reservation.FirstCheck && entry.FirstChecked != null && entry.FirstChecked.ContainsKey(reservation.FirstCheckHash))
                    entry.FirstChecked[reservation.FirstCheckHash] = true;
            }
        }

        private static void LeaveInFlight(Failures entry, string address)
        {
            if (entry.InFlight == null || !entry.InFlight.TryGetValue(address, out var n)) return;
            if (n <= 1) entry.InFlight.Remove(address);
            else entry.InFlight[address] = n - 1;
        }

        /// <summary>
        /// Whether <paramref name="signature"/> is <paramref name="signer"/>'s over <paramref name="message"/>, checked only
        /// while <paramref name="source"/> has room and counted there when it does not verify. <paramref name="reason"/> is
        /// <see cref="Busy"/> when it was not checked, <paramref name="refusal"/> when it did not verify. With
        /// <paramref name="session"/> (a session this node holds), a check is also made only while the signer has room in
        /// that session's own count (<see cref="TakeForSession"/>), and one that verifies stays counted there.
        /// A request signed by the session's own key may be checked once past a used count (<see cref="TryReserveFor"/>).
        /// </summary>
        public static bool Checked(Source source, string signer, string message, string signature, out string reason, string refusal,
            object? session = null, string? countAs = null)
        {
            // Counted as <countAs> where the signature is another's made for the session's key holder to carry (a delegated
            // ceremony's share batch carries its owner's signature, sent by its coordinator).
            var counted = countAs ?? signer;
            // The same signature found to verify for this session this minute (a copy sent again, by anyone) costs nothing.
            if (session != null && KnownForSession(session, counted, message, signature)) { reason = ""; return true; }
            SessionCheck? taken = null;
            if (session != null && (taken = TakeForSession(session, counted, source.Network)) == null) { reason = Busy; return false; }
            if (TryReserveFor(source, session, counted) is not { } reserved) { GiveBack(taken); reason = Busy; return false; }
            if (VerifiedXCore.Services.SignatureService.VerifySignature(signer, message, signature))
            {
                Release(reserved);
                if (session != null) NoteVerifiedForSession(session, counted, message, signature, source);
                reason = "";
                return true;
            }
            GiveBack(taken);
            reason = refusal;
            return false;
        }

        /// <summary>
        /// <see cref="Checked"/> for a signature any one of <paramref name="signers"/> may have made (a leader's, or the
        /// coordinator its owner delegated to): under one place in the source's count, so a signature made by the second is not
        /// first charged as one of the first's that did not verify, and in the session's count of the one that made it alone: whatever
        /// one of them signs, the others' are checked. <paramref name="signedBy"/> is the one that made it; null for a copy of a
        /// message that <paramref name="session"/> had checked within the minute, whose signer is not looked for again.
        /// </summary>
        public static bool CheckedByAny(Source source, IReadOnlyList<string> signers, string message, string signature, out string? signedBy, out string reason, string refusal, object? session = null, bool ofFinished = false)
        {
            signedBy = null;
            if (signers.Count == 0) { reason = refusal; return false; }
            if (session != null && signers.Any(s => KnownForSession(session, s, message, signature))) { reason = ""; return true; }
            // A ceremony that is over has few checks left for its own key, or none. A message that comes then is most likely that key's own:
            // with none left it is not tried against the others, which would charge its sender with a signature that did not verify.
            if (session is Models.DKGSession over && !UnderWay(over, TimeUtil.GetTime()) && SessionKey(session) is { } own && signers.Contains(own, StringComparer.Ordinal))
            {
                var left = TakeForSession(session, own, source.Network, resultRead: ofFinished);
                if (left == null) { reason = Busy; return false; }
                GiveBack(left);
            }
            if (TryReserveFor(source, session, signers) is not { } reserved) { reason = Busy; return false; }
            var (used, failed) = (false, false);
            foreach (var signer in signers)
            {
                SessionCheck? taken = null;
                if (session != null && (taken = TakeForSession(session, signer, source.Network, resultRead: ofFinished)) == null) { used = true; continue; }
                if (VerifiedXCore.Services.SignatureService.VerifySignature(signer, message, signature))
                {
                    signedBy = signer;
                    Release(reserved);
                    if (session != null) NoteVerifiedForSession(session, signer, message, signature); // an abort is the same for every validator: it earns no place
                    reason = "";
                    return true;
                }
                failed = true;
                GiveBack(taken);
            }
            if (!failed) Release(reserved); // none was checked
            // Busy, which its sender answers with the same message again, only where nothing is charged for it.
            reason = used && !failed ? Busy : refusal;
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
        /// as these routes were before they were counted. When the network's count is used, a request from an address of it
        /// with no failed check this minute is still checked (<see cref="TryFirstCheck"/>): a neighbour's bad signatures never
        /// keep another address's first start or backup unchecked. <paramref name="busy"/>: refused unchecked.
        /// </summary>
        public static bool CheckedOnce(Source source, string? signer, string message, string? signature, long? signedAt, long skew, out bool busy)
        {
            busy = false;
            if (string.IsNullOrEmpty(signer) || string.IsNullOrEmpty(signature)) return false;
            var now = TimeUtil.GetTime();
            if (signedAt != null && FrostReadAuth.WasVerified(signer, message, signature, now, skew)) return true;
            var waitFor = false;
            Reservation? Take()
            {
                if (TryReserve(source, checkedWhenFull: true, track: true, out var waitForOwn) is { } own) { waitFor = false; return own; }
                var first = TryFirstCheck(source, out var waitForFirst);
                waitFor = waitForOwn || waitForFirst;
                return first;
            }
            var reserved = Take();
            // Another check from this address is being made (a node sending two starts at once): what it ends in decides
            // whether this one is a first check, or has a place of the address's three, so it is waited for, a moment at most.
            // It is asked again every 20 ms, and the wait ends once this check is taken, once the address has no check still
            // being made (it is then taken or refused), or after a second.
            for (var waited = 0; reserved == null && waitFor && waited < 50; waited++)
            {
                Thread.Sleep(20);
                reserved = Take();
            }
            if (reserved is not { } place) { busy = true; return false; }
            if (!VerifiedXCore.Services.SignatureService.VerifySignature(signer, message, signature)) { Settle(place); return false; }
            Release(place);
            if (signedAt is { } signed) FrostReadAuth.RememberVerified(signer, message, signature, signed, now);
            return true;
        }

        /// <summary>
        /// For the start and backup routes: a check made though <paramref name="source"/>'s network count is used, for an
        /// address of it with no failed check counted this minute, within <see cref="FirstChecksPerNetworkAMinute"/> for the
        /// network. Counted as any check (its network's count, past its room, and the address's part), and given back when it
        /// verifies. So an address has at most one such failed check a minute, and a network at most
        /// <see cref="FirstChecksPerNetworkAMinute"/>; before these routes were counted, every check was made.
        /// </summary>
        private static Reservation? TryFirstCheck(Source source, out bool waitFor)
        {
            waitFor = false;
            if (source.Key.Length == 0 || !HasAddressPart(source)) return null;
            lock (_failed)
            {
                var now = NowMs();
                DropEndedAddressParts(now);
                // Only where the network's own count is what is used (TryReserve refused for it, not for a full table).
                if (!_failed.TryGetValue(source.Key, out var entry) || now - entry.WindowStartMs >= 60_000 || entry.Failed < FailuresPerSourceAMinute) return null;
                // Failed checks of this address this minute, and those still being made: a check in flight is not a failure,
                // but it may become one, so a second waits for it rather than being refused or let through beside it.
                var hash = AddressHash(source.Exact!);
                if (entry.FirstChecked != null && entry.FirstChecked.TryGetValue(hash, out var firstFailed))
                {
                    if (!firstFailed) waitFor = true;
                    return null;
                }
                var inFlight = InFlightByAddress(source.Key, source.Exact!, now);
                if (UsedByAddress(source.Key, source.Exact!, now) - inFlight > 0) return null;
                if (inFlight > 0) { waitFor = true; return null; }
                if (source.Shared && Used(OthersKey, now) >= FailuresAMinuteFromOthers) return null;
                if (entry.FirstChecks >= FirstChecksPerNetworkAMinute) return null;
                entry.FirstChecks++;
                var window = Count(source.Key, now);
                (entry.FirstChecked ??= new Dictionary<long, bool>())[hash] = false;
                QueueToDrop(source.Key, entry);
                return new Reservation(source, window, source.Shared ? Count(OthersKey, now) : 0, -1, FirstCheck: true, FirstCheckHash: hash);
            }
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
        /// Checks a signer without a bond or a delegation (a node leading a creation with its own key) may make a minute for
        /// one key ceremony that has finished, within <see cref="FinishedWindowSeconds"/>: its result reads, and its word that the creation has its key. Such a
        /// signer costs nothing to make, so its checks are bound to the ceremony's place: the session's and the leader's
        /// counts while the ceremony is under way (started within FrostSessionStorage.DKG_LEADER_CAP_WINDOW_SECONDS, neither
        /// finished nor given up), these after it finished, and none after that window or once it was given up. A ceremony
        /// is held for an hour.
        /// </summary>
        public const int FinishedResultChecksAMinute = 12;
        /// <summary>How long after its last step a finished key ceremony's result is still read by such a signer.</summary>
        public const long FinishedWindowSeconds = 15 * 60;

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

        /// <summary>Whether each address read holds a locked bond (a bool), read again when another block is the tip and once a block's state is applied.</summary>
        private static readonly VerifiedXCore.Data.PerTipCache<object> _bonded = new();

        internal static bool Bonded(string signer)
        {
            if (_bonded.Get(signer, out var readAt) is bool known) return known;
            var bonded = FrostConnectionLimits.HoldsLockedBondOrFalse(signer);
            _bonded.Put(signer, bonded, readAt);
            return bonded;
        }

        /// <summary>
        /// The counts a check for <paramref name="session"/> by <paramref name="signer"/> is taken from over all sessions:
        /// <list type="bullet">
        /// <item>its role's: the session's leader for its leader's checks (<see cref="ChecksPerLeaderAMinute"/>), the
        /// coordinator a web wallet's owner delegated to for the coordinator's (a key of its own for each ceremony, at the
        /// leader's figure), the signer for anyone else's (<see cref="ChecksPerParticipantAMinute"/>);</item>
        /// <item>beside it, for a signer holding a locked validator bond, that validator's (<see cref="ChecksPerValidatorAMinute"/>);
        /// for a delegated coordinator, nothing more (it signs for one admitted ceremony); for any other signer arriving on a
        /// bonded validator's connection, that connection's (<paramref name="arrival"/>), so many leaders behind one
        /// validator share one count; and for any other signer elsewhere, nothing more.</item>
        /// </list>
        /// Signed traffic is never counted by the network it arrives from, so a neighbour on the same /24 or /64 cannot use
        /// it up. <c>Placed</c>: a signer of a key ceremony with no bond and no delegation, whose checks are bound to the
        /// ceremony's place (<see cref="FinishedResultChecksAMinute"/>).
        /// </summary>
        private static (string Role, string? Beside, bool Placed) AcrossKeys(object session, string signer, string? arrival)
        {
            if (session is Models.DKGSession c && !string.IsNullOrEmpty(c.ContentSigner) && !string.Equals(c.ContentSigner, c.LeaderAddress, StringComparison.Ordinal)
                && string.Equals(signer, c.ContentSigner, StringComparison.Ordinal))
                return ("coordinator:" + signer, null, true); // bound to its ceremony's place, as a leader without a bond is
            var role = session switch
            {
                Models.DKGSession d when string.Equals(signer, d.LeaderAddress, StringComparison.Ordinal) => "leader:" + d.LeaderAddress,
                Models.SigningSession g when string.Equals(signer, g.LeaderAddress, StringComparison.Ordinal) => "leader:" + g.LeaderAddress,
                _ => "signer:" + signer,
            };
            if (Bonded(signer)) return (role, "validator:" + signer, false);
            var via = arrival != null && arrival.StartsWith("via:", StringComparison.Ordinal) ? "network " + arrival : null;
            return (role, via, session is Models.DKGSession);
        }

        private static int LimitOf(string key) =>
            key.StartsWith("leader:", StringComparison.Ordinal) || key.StartsWith("coordinator:", StringComparison.Ordinal) ? ChecksPerLeaderAMinute
            : key.StartsWith("signer:", StringComparison.Ordinal) ? ChecksPerParticipantAMinute
            : ChecksPerValidatorAMinute; // validator:<address>, and network via:<a bonded validator's connection>

        /// <summary>
        /// Names counted over sessions at once, at most. Past <see cref="AcrossSessionsBeforePruning"/> finished minutes are
        /// dropped (at most once a second while nothing more can be dropped); a new name that still finds this many is
        /// refused for the minute. The names are the signers held sessions allow, so an honest node is far below it.
        /// </summary>
        internal static int MaxAcrossSessions = 65_536;
        /// <summary>When finished minutes were last dropped from the counts over sessions; none yet when null.</summary>
        private static long? _acrossPrunedAtMs;

        /// <summary>Takes one of <paramref name="key"/>'s count over sessions: the minute it was taken in, or -1 when the count is used.</summary>
        private static long TryTakeAcross(string key)
        {
            lock (_acrossSessions)
            {
                var now = NowMs();
                if (!_acrossSessions.TryGetValue(key, out var entry) || now - entry.WindowStartMs >= 60_000)
                {
                    if (!_acrossSessions.ContainsKey(key) && _acrossSessions.Count >= Math.Min(AcrossSessionsBeforePruning, MaxAcrossSessions)
                        && (_acrossPrunedAtMs is not { } prunedAt || now - prunedAt >= 1_000 || _acrossSessions.Count >= MaxAcrossSessions))
                    {
                        _acrossPrunedAtMs = now;
                        foreach (var done in _acrossSessions.Where(e => now - e.Value.WindowStartMs >= 60_000).Select(e => e.Key).ToList())
                            _acrossSessions.Remove(done);
                    }
                    if (!_acrossSessions.ContainsKey(key) && _acrossSessions.Count >= MaxAcrossSessions) return -1;
                    entry = (now, 0);
                }
                if (entry.Used >= LimitOf(key)) return -1;
                _acrossSessions[key] = (entry.WindowStartMs, entry.Used + 1);
                return entry.WindowStartMs;
            }
        }

        /// <summary>Tests only: the checks let through used for <paramref name="session"/> in its current minute.</summary>
        internal static int ChecksThroughUsedForTests(object session)
        {
            if (!_checksThrough.TryGetValue(session, out var through)) return 0;
            lock (through) return NowMs() - through.WindowStartMs < 60_000 ? through.Used : 0;
        }

        /// <summary>Tests only: counts <paramref name="names"/> made-up names over sessions in the current minute, one check each.</summary>
        internal static void CountAcrossNamesForTests(int names)
        {
            lock (_acrossSessions)
                for (var i = 0; i < names; i++) _acrossSessions[$"signer:xFiller{i:D6}"] = (NowMs(), 1);
        }

        /// <summary>Tests only: the names counted over sessions now (their minutes ended or not).</summary>
        internal static int AcrossNamesForTests() { lock (_acrossSessions) return _acrossSessions.Count; }

        /// <summary>Tests only: what a count over sessions holds in its current minute.</summary>
        internal static int AcrossUsedForTests(string key)
        {
            lock (_acrossSessions) return _acrossSessions.TryGetValue(key, out var entry) && NowMs() - entry.WindowStartMs < 60_000 ? entry.Used : 0;
        }

        /// <summary>Gives one back to <paramref name="key"/>'s count over sessions, only in the minute it was taken in.</summary>
        private static void GiveBackAcross(string key, long windowStartMs)
        {
            lock (_acrossSessions)
                if (_acrossSessions.TryGetValue(key, out var entry) && entry.WindowStartMs == windowStartMs && entry.Used > 0)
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
        /// <paramref name="from"/>, notes where it came from (<see cref="NoteKeyEndpoint"/>). Only a signature made for this
        /// validator alone (a post's headers, FrostCeremonyPostAuth.Message, or a read's second signature,
        /// FrostReadAuth.ReceiverMessage, each naming this validator and a nonce) earns an address a place of its own; one
        /// that is the same for every validator (a round message's content, a read's first signature, an abort) can be
        /// relayed by anyone who received it, and earns nothing.
        /// </summary>
        public static void NoteVerifiedForSession(object session, string signer, string message, string signature, Source? from = null)
        {
            if (message.StartsWith("FROST-POST|", StringComparison.Ordinal) || message.StartsWith("FROST-READ-FOR|", StringComparison.Ordinal))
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
            /// <summary>The minutes of the counts over sessions it took (<see cref="Role"/>'s, <see cref="Beside"/>'s).</summary>
            internal readonly long RoleWindowMs, BesideWindowMs;
            internal int GivenBack;

            internal SessionCheck(SessionChecks checks, string signer, (string Role, string? Beside) keys, long windowStartMs, long roleWindowMs, long besideWindowMs)
            {
                Checks = checks;
                Signer = signer;
                (Role, Beside) = keys;
                WindowStartMs = windowStartMs;
                RoleWindowMs = roleWindowMs;
                BesideWindowMs = besideWindowMs;
            }
        }

        /// <summary>
        /// Whether a key ceremony is under way: started within the leader's window (DKG_LEADER_CAP_WINDOW_SECONDS) and neither finished nor
        /// given up, however long since its last step here (a slow validator's Round 2, a dispute).
        /// </summary>
        private static bool UnderWay(Models.DKGSession ceremony, long nowSeconds) =>
            !ceremony.IsCompleted && !ceremony.IsAborted && ceremony.StartTimestamp >= nowSeconds - Models.FrostSessionStorage.DKG_LEADER_CAP_WINDOW_SECONDS;

        /// <summary>
        /// Takes one check of <paramref name="signer"/>'s signature for <paramref name="session"/>; null when its minute's
        /// count (<see cref="ChecksPerSessionSignerAMinute"/>), or a count over all sessions (<see cref="AcrossKeys"/>), is
        /// used. <paramref name="network"/> is where the request arrived from (<see cref="Source.Network"/>), counted only for
        /// a signer that costs nothing to make. A caller only names a signer the session allows (its leader, its coordinator, a
        /// participant), so each session holds a count for a bounded set of names. A check that verifies stays counted; one
        /// that does not, or that is not made, is given back with <see cref="GiveBack"/>.
        /// </summary>
        public static SessionCheck? TakeForSession(object session, string signer, string? network = null, bool resultRead = false)
        {
            var checks = _bySession.GetOrCreateValue(session);
            // The session's own count first: a signer past it costs no read of the state. Not for a finished ceremony's result
            // read, which may have a count of its own (below).
            if (!(resultRead && session is Models.DKGSession { IsCompleted: true }))
                lock (checks)
                    if (checks.BySigner.TryGetValue(signer, out var seen) && NowMs() - seen.WindowStartMs < 60_000 && seen.Used >= ChecksPerSessionSignerAMinute) return null;
            var keys = AcrossKeys(session, signer, network); // outside the session's lock: a bond is read from the state
            var perSession = ChecksPerSessionSignerAMinute;
            var countKey = signer;
            if (keys.Placed)
            {
                // Bound to the ceremony's place: under way, its full counts; finished, a few result reads for a while; else none.
                var ceremony = (Models.DKGSession)session;
                var nowSeconds = TimeUtil.GetTime();
                if (!UnderWay(ceremony, nowSeconds))
                {
                    if (!resultRead || !ceremony.IsCompleted || ceremony.IsAborted
                        || Math.Max(ceremony.StartTimestamp, ceremony.LastProgressTimestamp) < nowSeconds - FinishedWindowSeconds) return null;
                    perSession = FinishedResultChecksAMinute;
                    countKey = "result:" + signer; // a count of their own: the checks made while it was under way do not use it
                }
            }
            lock (checks)
            {
                var now = NowMs();
                if (!checks.BySigner.TryGetValue(countKey, out var entry) || now - entry.WindowStartMs >= 60_000)
                {
                    entry = (now, 0);
                    if (countKey == signer) checks.Verified.Remove(signer); // a new minute: what verified in the last is checked again
                }
                if (entry.Used >= perSession) return null;
                var roleWindow = TryTakeAcross(keys.Role);
                if (roleWindow < 0) return null;
                var besideWindow = -1L;
                if (keys.Beside != null && (besideWindow = TryTakeAcross(keys.Beside)) < 0) { GiveBackAcross(keys.Role, roleWindow); return null; }
                checks.BySigner[countKey] = (entry.WindowStartMs, entry.Used + 1);
                return new SessionCheck(checks, countKey, (keys.Role, keys.Beside), entry.WindowStartMs, roleWindow, besideWindow);
            }
        }

        /// <summary>Gives back a check taken by <see cref="TakeForSession"/> whose signature did not verify, or that was not made: its own counts, once.</summary>
        public static void GiveBack(SessionCheck? check)
        {
            if (check == null || Interlocked.Exchange(ref check.GivenBack, 1) == 1) return;
            GiveBackAcross(check.Role, check.RoleWindowMs);
            if (check.Beside != null) GiveBackAcross(check.Beside, check.BesideWindowMs);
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

        /// <summary>An address's part of its network's failed checks this minute.</summary>
        private static int UsedByAddress(string networkKey, string address, long now) =>
            _failed.TryGetValue(networkKey, out var entry) && now - entry.WindowStartMs < 60_000 && entry.ByAddress != null
            && entry.ByAddress.TryGetValue(address, out var n) ? n : 0;

        /// <summary>
        /// Counts one in <paramref name="key"/>'s current minute, and in <paramref name="address"/>'s part of it, and returns
        /// when that minute began. A new minute starts with no address parts and no checks made past the count.
        /// </summary>
        private static long Count(string key, long now, string? address = null, bool track = false)
        {
            if (!_failed.TryGetValue(key, out var entry)) _failed[key] = entry = new Failures { WindowStartMs = now, PastSize = _failed.Count >= MaxSources };
            else if (now - entry.WindowStartMs >= 60_000)
            {
                ClearAddressParts(entry); entry.WindowStartMs = now; entry.Failed = 0; entry.FirstChecks = 0;
                entry.PastSize &= _failed.Count > MaxSources;
            }
            entry.Failed++;
            if (address != null)
            {
                entry.ByAddress ??= new Dictionary<string, int>(StringComparer.Ordinal);
                QueueToDrop(key, entry);
                if (entry.ByAddress.TryGetValue(address, out var n)) entry.ByAddress[address] = n + 1;
                else { entry.ByAddress[address] = 1; _addressParts++; }
                if (track)
                {
                    entry.InFlight ??= new Dictionary<string, int>(StringComparer.Ordinal);
                    entry.InFlight[address] = entry.InFlight.TryGetValue(address, out var f) ? f + 1 : 1;
                }
            }
            return entry.WindowStartMs;
        }

        /// <summary>An address's failed checks this minute: its part of its network's count, and its first check if that failed.</summary>
        private static int FailedByAddress(string networkKey, string address, long now) =>
            UsedByAddress(networkKey, address, now)
            + (_failed.TryGetValue(networkKey, out var entry) && now - entry.WindowStartMs < 60_000 && FirstCheckFailed(entry, address) ? 1 : 0);

        private static int InFlightByAddress(string networkKey, string address, long now) =>
            _failed.TryGetValue(networkKey, out var entry) && now - entry.WindowStartMs < 60_000 && entry.InFlight != null
            && entry.InFlight.TryGetValue(address, out var n) ? n : 0;

        /// <summary>
        /// Takes one back from <paramref name="key"/>'s count, and from <paramref name="address"/>'s part of it (dropped when
        /// it is back at none, so only failed checks keep an address), if its minute is still the one it was counted in.
        /// </summary>
        private static void Uncount(string key, long windowStartMs, string? address = null, bool firstCheck = false, bool tracked = false)
        {
            if (!_failed.TryGetValue(key, out var entry) || entry.WindowStartMs != windowStartMs) return;
            if (entry.Failed > 0) entry.Failed--;
            if (firstCheck && entry.FirstChecks > 0) entry.FirstChecks--;
            if (address != null && tracked) LeaveInFlight(entry, address);
            if (address != null && entry.ByAddress != null && entry.ByAddress.TryGetValue(address, out var n))
            {
                if (n <= 1) { entry.ByAddress.Remove(address); _addressParts--; }
                else entry.ByAddress[address] = n - 1;
            }
        }

        /// <summary>Tests only: the failed checks counted for a source (<paramref name="key"/>: "net:&lt;group&gt;", "own:&lt;address&gt;", "others") this minute.</summary>
        internal static int FailedForTests(string key)
        {
            lock (_failed) return Used(key, NowMs());
        }

        /// <summary>Tests only: a start route's place, tracked, as <see cref="CheckedOnce"/> takes it.</summary>
        internal static Reservation? TakeForStartRouteForTests(Source source) => TryReserve(source, checkedWhenFull: true, track: true, out _) ?? TryFirstCheck(source, out _);

        /// <summary>Tests only: <see cref="Settle"/>.</summary>
        internal static void SettleForTests(Reservation reservation) => Settle(reservation);

        /// <summary>Tests only: the first-check records <paramref name="networkKey"/> holds now.</summary>
        internal static int FirstCheckRecordsForTests(string networkKey)
        {
            lock (_failed) return _failed.TryGetValue(networkKey, out var entry) && entry.FirstChecked != null ? entry.FirstChecked.Count : 0;
        }

        /// <summary>Tests only: an address's failed checks this minute (<see cref="FailedByAddress"/>).</summary>
        internal static int FailedByAddressForTests(string networkKey, string address) { lock (_failed) return FailedByAddress(networkKey, address, NowMs()); }

        /// <summary>Tests only: the address parts kept now over every network (their minutes ended or not).</summary>
        internal static int AllAddressPartsForTests() { lock (_failed) return _addressParts; }

        /// <summary>Tests only: drops what ended minutes hold, as the next check does.</summary>
        internal static void DropEndedForTests() { lock (_failed) DropEndedAddressParts(NowMs()); }

        /// <summary>Tests only: the addresses with a part of <paramref name="networkKey"/>'s count kept now.</summary>
        internal static int AddressPartsForTests(string networkKey)
        {
            lock (_failed) return _failed.TryGetValue(networkKey, out var entry) && entry.ByAddress != null ? entry.ByAddress.Count : 0;
        }

        /// <summary>Tests only: the sources counted now.</summary>
        internal static int SourcesForTests() { lock (_failed) return _failed.Count; }

        /// <summary>Tests only.</summary>
        internal static void Clear() { lock (_failed) { _failed.Clear(); _withAddressParts.Clear(); _addressParts = 0; } _checksThrough.Clear(); _keyEndpoints.Clear(); _bySession.Clear(); lock (_acrossSessions) { _acrossSessions.Clear(); _acrossPrunedAtMs = null; } _bonded.Clear(); }
    }
}
