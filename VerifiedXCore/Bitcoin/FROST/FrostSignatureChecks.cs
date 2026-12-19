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

        /// <summary>The count a request's failed checks go to, and whether it also takes from the count every other caller shares.</summary>
        public readonly record struct Source(string Key, bool Shared);

        /// <summary>
        /// The source a request is counted as. <paramref name="startEndpoint"/> is the address the session was started from,
        /// when it is known.
        /// </summary>
        public static Source Of(HttpContext context, string? startEndpoint = null)
        {
            var remote = context.Connection.RemoteIpAddress;
            // Kestrel names the address of every connection it serves; only a host in this process (tests) names none.
            if (remote == null) return Uncounted;
            var text = RemoteIp.Text(remote);
            var own = context.Features.Get<FrostConnectionLimits.Place>()?.ValidatorAddress != null
                || (!string.IsNullOrEmpty(startEndpoint)
                    && FrostSigningAuthorization.SameLeaderEndpoint(startEndpoint, FrostSigningAuthorization.NormalizeRemoteIp(remote)));
            return own ? new Source("own:" + text, Shared: false) : new Source("net:" + RemoteIp.Group(remote), Shared: true);
        }

        /// <summary>
        /// The source a request for a session this node holds is counted as: the address the session was started from and a
        /// funded validator's connection by their own address, as <see cref="Of"/>; any other sender by its network alone,
        /// never in the count every other network shares. A session may be kept from a copy of its leader's start sent from
        /// another address, so the leader's node can be any sender: bad requests from other networks never refuse it.
        /// </summary>
        public static Source OfHeldSession(HttpContext context, string? startEndpoint) => Of(context, startEndpoint) with { Shared = false };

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
        /// their own, so together they never take more than the counts allow.
        /// </summary>
        public static Reservation? TryReserve(Source source)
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
                    if (_failed.Count >= MaxSources) return null;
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
        /// <see cref="Busy"/> when it was not checked, <paramref name="refusal"/> when it did not verify.
        /// </summary>
        public static bool Checked(Source source, string signer, string message, string signature, out string reason, string refusal)
        {
            if (TryReserve(source) is not { } reserved) { reason = Busy; return false; }
            if (VerifiedXCore.Services.SignatureService.VerifySignature(signer, message, signature)) { Release(reserved); reason = ""; return true; }
            reason = refusal;
            return false;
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
        internal static void Clear() { lock (_failed) _failed.Clear(); }
    }
}
