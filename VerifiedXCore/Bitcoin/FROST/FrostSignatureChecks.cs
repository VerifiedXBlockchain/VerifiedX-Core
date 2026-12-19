using System.Net;
using Microsoft.AspNetCore.Http;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// How many signatures that do not verify the FROST server checks a minute for requests that name a public key as their
    /// author (a held session's reads, its leader's round headers, its abort), where the signature is the only caller check.
    /// <list type="bullet">
    /// <item>A request is asked for (<see cref="MayCheck"/>) before its signature is checked, and only a check that fails
    /// is counted (<see cref="Failed"/>): an honest caller, whose signatures verify, never uses the budget up.</item>
    /// <item>A connection placed as a funded validator's (<see cref="FrostConnectionLimits"/>), the address a session was
    /// started from (its leader's node) and the node's own loopback each have a count of their own, by address. Every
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
                || IPAddress.IsLoopback(remote)
                || (!string.IsNullOrEmpty(startEndpoint)
                    && FrostSigningAuthorization.SameLeaderEndpoint(startEndpoint, FrostSigningAuthorization.NormalizeRemoteIp(remote)));
            return own ? new Source("own:" + text, Shared: false) : new Source("net:" + RemoteIp.Group(remote), Shared: true);
        }

        /// <summary>A request with no network address: served only by a host in this process, and not counted.</summary>
        private static readonly Source Uncounted = new("", Shared: false);

        /// <summary>Whether a signature from <paramref name="source"/> may be checked now.</summary>
        public static bool MayCheck(Source source)
        {
            if (source.Key.Length == 0) return true;
            lock (_failed)
            {
                var now = NowMs();
                if (Used(source.Key, now) >= FailuresPerSourceAMinute) return false;
                if (source.Shared && Used(OthersKey, now) >= FailuresAMinuteFromOthers) return false;
                if (!_failed.ContainsKey(source.Key) && _failed.Count >= MaxSources)
                {
                    // Only finished minutes make room: clearing would hand sources still inside theirs a new count.
                    foreach (var done in _failed.Where(f => now - f.Value.WindowStartMs >= 60_000).Select(f => f.Key).ToList())
                        _failed.Remove(done);
                    if (_failed.Count >= MaxSources) return false;
                }
                return true;
            }
        }

        /// <summary>Counts a signature from <paramref name="source"/> that did not verify.</summary>
        public static void Failed(Source source)
        {
            if (source.Key.Length == 0) return;
            lock (_failed)
            {
                var now = NowMs();
                Count(source.Key, now);
                if (source.Shared) Count(OthersKey, now);
            }
        }

        private static int Used(string key, long now) =>
            _failed.TryGetValue(key, out var entry) && now - entry.WindowStartMs < 60_000 ? entry.Failed : 0;

        private static void Count(string key, long now)
        {
            if (!_failed.TryGetValue(key, out var entry) || now - entry.WindowStartMs >= 60_000) entry = (now, 0);
            _failed[key] = (entry.WindowStartMs, entry.Failed + 1);
        }

        /// <summary>Tests only.</summary>
        internal static void Clear() { lock (_failed) _failed.Clear(); }
    }
}
