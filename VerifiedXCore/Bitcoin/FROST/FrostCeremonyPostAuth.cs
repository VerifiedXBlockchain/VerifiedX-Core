using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A held key ceremony's large posts, its Round 2 commitment set (/frost/dkg/round2) and its share batch
    /// (/frost/dkg/shares), found signed by the ceremony's leader before a body over
    /// <see cref="FrostRequestBodyLimits.SmallBodyBytes"/> is read, and held to what the ceremony needs. Both bodies are as long
    /// as the session's participants make them (about 2 MB at 160), and their signature covers the whole body, so before
    /// this they were read in full, counted in the room their sender's kind of caller shares, before anything showed who sent
    /// them; a few of them sent slowly held that room, and the leader's own set was answered "busy".
    /// <list type="bullet">
    /// <item>The leader signs, in headers, the step, the session, the validator the post is for, the time and a nonce of its
    /// own (<see cref="Message"/>), with the key the session's content is signed by (its leader's, or the coordinator a web
    /// wallet's owner delegated to): the same key, and the same headers' form, as a read signed for its receiver
    /// (FrostReadAuth.ReceiverMessage). A copy sent to another validator does not verify there, and a copy sent again here is
    /// refused by its nonce.</item>
    /// <item>Every large body for a held ceremony is held to the ceremony's need: at most <see cref="Round2BodiesPerSession"/>
    /// Round 2 bodies and <see cref="ShareBatchesPerSession"/> share batches. The leader's signed posts count against that
    /// alone, one at a time for the ceremony and <see cref="SignedBodiesPerLeaderAtOnce"/> over all of a leader's
    /// ceremonies; a body without the headers (a leader on an earlier build, or one without the content key) only from the
    /// endpoint the ceremony was started from, only while the ceremony still needs one after the leader's own, and one at a
    /// time. Past that every body is refused unread.</item>
    /// <item>The body is counted in the session's own memory room (FrostSessionStorage.MakeRoomForDkgState), within what the
    /// ceremonies of its network and of the node may hold, and not in the room other callers' bodies share.</item>
    /// <item>Headers that do not hold are refused before the body is read; a signature that does not verify is counted with
    /// the sender's network (FrostSignatureChecks), never another's. A signed post whose time is far from this node's clock,
    /// or whose network or signer has used its checks, is held as one without headers.</item>
    /// </list>
    /// Node-local: it decides only what this node reads, and when. A node on an earlier build ignores the headers.
    /// </summary>
    public static class FrostCeremonyPostAuth
    {
        public const string ForHeader = "X-Frost-Post-For";
        public const string TimestampHeader = "X-Frost-Post-Timestamp";
        public const string NonceHeader = "X-Frost-Post-Nonce";
        public const string SignatureHeader = "X-Frost-Post-Signature";

        public const string Round2Step = "ROUND2";
        public const string SharesStep = "SHARES";

        /// <summary>How far a post's time may be from this node's clock, in seconds.</summary>
        public const long MaxSkewSeconds = 300;
        /// <summary>The longest a post's nonce may be.</summary>
        public const int MaxNonceChars = 64;

        /// <summary>
        /// Large Round 2 bodies one held ceremony takes from its leader in all: a manifest, the manifest again with what this
        /// validator could not pull, and the whole set, each asked up to three times (FrostMPCService.SendRetryingBusy).
        /// </summary>
        public const int Round2BodiesPerSession = 9;
        /// <summary>Large share batches one held ceremony takes from its leader in all: its one batch for this validator, asked up to three times.</summary>
        public const int ShareBatchesPerSession = 3;

        /// <summary>What the leader signs for one post.</summary>
        public static string Message(string step, string sessionId, string receiver, long timestamp, string nonce) =>
            $"FROST-POST|{step}|{sessionId}|{receiver}|{timestamp}|{nonce}";

        /// <summary>
        /// Adds to a post of <paramref name="step"/> for <paramref name="sessionId"/> to <paramref name="receiver"/> the headers
        /// that let it be found signed before its body is read: only for a body over
        /// <see cref="FrostRequestBodyLimits.SmallBodyBytes"/>, and nothing when <paramref name="sign"/> gives no signature (a
        /// node without the key the session's content is signed by).
        /// </summary>
        public static void Add(HttpRequestMessage request, string step, string sessionId, string? receiver, int bodyBytes, Func<string, string?> sign)
        {
            if (bodyBytes <= FrostRequestBodyLimits.SmallBodyBytes || string.IsNullOrEmpty(receiver)) return;
            var timestamp = TimeUtil.GetTime();
            var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            var signature = sign(Message(step, sessionId, receiver, timestamp, nonce));
            if (string.IsNullOrEmpty(signature) || signature == "F" || signature == "ERROR") return;
            request.Headers.TryAddWithoutValidation(ForHeader, receiver);
            request.Headers.TryAddWithoutValidation(TimestampHeader, timestamp.ToString());
            request.Headers.TryAddWithoutValidation(NonceHeader, nonce);
            request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
        }

        /// <summary>
        /// What a post makes: admitted (<see cref="Admitted"/>, given back once its request is served), a refusal with its
        /// status, or neither (not a held ceremony's post: counted as before).
        /// </summary>
        public readonly record struct Outcome(int Status, string? Refusal, Admitted? Admitted);

        private static readonly Outcome Unverified = default;

        /// <summary>
        /// Signed bodies one leader may have being read here at once, over all its ceremonies: a creation and its retry, a
        /// re-key and its retry (FrostSessionStorage.MAX_REKEY_DKG_SESSIONS_PER_LEADER). A leader's ceremonies are cheap to
        /// open, and each body being read holds its ceremony's memory and cannot be dropped for room.
        /// </summary>
        public const int SignedBodiesPerLeaderAtOnce = 4;

        /// <summary>Signed bodies being read now, by leader.</summary>
        private static readonly Dictionary<string, int> LeaderReading = new(StringComparer.Ordinal);

        /// <summary>
        /// One held ceremony's large posts: whether a signed one and one without headers are being read now (one of each at a
        /// time), how many of each step it has taken, and the nonces of the signed posts it admitted.
        /// </summary>
        internal sealed class PostState
        {
            public bool SignedReading;
            public bool HeaderlessReading;
            public readonly Dictionary<string, int> Taken = new(StringComparer.Ordinal);
            public readonly Dictionary<string, int> HeaderlessTaken = new(StringComparer.Ordinal);
            public readonly HashSet<string> Nonces = new(StringComparer.Ordinal);

            public int Signed(string step) => Taken.TryGetValue(step, out var n) ? n : 0;
            public int Headerless(string step) => HeaderlessTaken.TryGetValue(step, out var n) ? n : 0;
        }

        /// <summary>Kept with each session object, and gone with it.</summary>
        private static readonly ConditionalWeakTable<DKGSession, PostState> States = new();

        /// <summary>A post admitted to be read: its place in the session (and its leader's), and its memory room, given back when disposed.</summary>
        public sealed class Admitted : IDisposable
        {
            private readonly PostState _state;
            private readonly string? _leader;
            private FrostSessionStorage.DkgRoom? _room;
            private int _done;

            /// <param name="leader">The leader of a signed post; null for one without headers.</param>
            internal Admitted(PostState state, string? leader, FrostSessionStorage.DkgRoom? room)
            {
                _state = state;
                _leader = leader;
                _room = room;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 1) return;
                lock (_state)
                {
                    if (_leader != null) _state.SignedReading = false;
                    else _state.HeaderlessReading = false;
                }
                if (_leader != null) LeaveLeader(_leader);
                _room?.Dispose();
                _room = null;
            }
        }

        private static void LeaveLeader(string leader)
        {
            lock (LeaderReading)
                if (LeaderReading.TryGetValue(leader, out var n))
                {
                    if (n <= 1) LeaderReading.Remove(leader);
                    else LeaderReading[leader] = n - 1;
                }
        }

        /// <summary>The step a path posts and its session id, or null for any other route.</summary>
        internal static (string Step, string SessionId)? StepOf(PathString path)
        {
            if (path.StartsWithSegments("/frost/dkg/round2", out var round2)) return (Round2Step, (round2.Value ?? "").Trim('/'));
            if (path.StartsWithSegments("/frost/dkg/shares", out var shares)) return (SharesStep, (shares.Value ?? "").Trim('/'));
            return null;
        }

        private const string NeedMet = "This ceremony has taken all the bodies of this step it needs.";
        private const string BeingRead = "A body for this ceremony is being read; ask again.";

        /// <summary>
        /// Judges a post to a key ceremony's Round 2 or share route whose body may be over
        /// <see cref="FrostRequestBodyLimits.SmallBodyBytes"/>, before any of it is read. <paramref name="bodyBytes"/> is the
        /// length it announces, or the most its route takes when it announces none. Every such body for a held ceremony is
        /// held to what the ceremony needs and counted in the ceremony's own memory room, signed or not: a signed one by its
        /// leader's count, one without headers by what the ceremony has left after the leader's own.
        /// </summary>
        public static Outcome Check(HttpContext context, long bodyBytes)
        {
            if (StepOf(context.Request.Path) is not { } post) return Unverified;
            if (!FrostSessionStorage.DKGSessions.TryGetValue(post.SessionId, out var session) || session.IsAborted) return Unverified;
            // Round 2 made here: the route answers what it made, but the body's shape is still read before the route runs
            // (BoundedJsonBodies), so the body is held like any other.
            var state = States.GetOrCreateValue(session);
            var allowed = post.Step == Round2Step ? Round2BodiesPerSession : ShareBatchesPerSession;
            var headers = context.Request.Headers;
            var signature = headers[SignatureHeader].ToString();
            var now = TimeUtil.GetTime();
            if (signature.Length == 0 || !session.LeaderSigned) return Headerless(context, session, state, post.Step, allowed, bodyBytes, now);

            var source = FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp);
            var receiver = headers[ForHeader].ToString();
            var nonce = headers[NonceHeader].ToString();
            if (signature.Length > FrostRequestBodyLimits.SignatureBytes || nonce.Length is 0 or > MaxNonceChars
                || !long.TryParse(headers[TimestampHeader].ToString(), out var timestamp))
                return Refused(source, StatusCodes.Status400BadRequest, "The post's leader headers are incomplete.");
            if (string.IsNullOrEmpty(Globals.ValidatorAddress) || !string.Equals(receiver, Globals.ValidatorAddress, StringComparison.Ordinal))
                return Refused(source, StatusCodes.Status403Forbidden, "The post's leader headers are for another validator.");
            // Compared against bounds: a difference taken from any number a caller sends can overflow. A leader whose clock
            // is far from this node's is held as a post without headers is.
            if (timestamp < now - MaxSkewSeconds || timestamp > now + MaxSkewSeconds) return Headerless(context, session, state, post.Step, allowed, bodyBytes, now);

            // Judged before the signature is checked: none of these costs a check, and only the leader's own posts fill them.
            var leader = session.LeaderAddress ?? "";
            lock (state)
            {
                if (state.Nonces.Contains(nonce)) return new Outcome(StatusCodes.Status409Conflict, "This post was received before.", null);
                if (state.Signed(post.Step) >= allowed) return new Outcome(StatusCodes.Status429TooManyRequests, NeedMet, null);
                if (state.SignedReading) return new Outcome(StatusCodes.Status503ServiceUnavailable, BeingRead, null);
            }

            var signer = session.ContentSigner ?? session.LeaderAddress;
            if (string.IsNullOrEmpty(signer)) return Unverified;
            if (!FrostSignatureChecks.Checked(source, signer, Message(post.Step, post.SessionId, receiver, timestamp, nonce), signature,
                    out var reason, "The post's leader signature does not verify.", session))
                return reason == FrostSignatureChecks.Busy ? Headerless(context, session, state, post.Step, allowed, bodyBytes, now) : new Outcome(StatusCodes.Status403Forbidden, reason, null);

            lock (state)
            {
                // Judged again with the place taken: a nonce is kept only for a post admitted, so a refused one keeps nothing.
                if (state.Nonces.Contains(nonce)) return new Outcome(StatusCodes.Status409Conflict, "This post was received before.", null);
                if (state.Signed(post.Step) >= allowed) return new Outcome(StatusCodes.Status429TooManyRequests, NeedMet, null);
                if (state.SignedReading) return new Outcome(StatusCodes.Status503ServiceUnavailable, BeingRead, null);
                lock (LeaderReading)
                {
                    if (LeaderReading.TryGetValue(leader, out var reading) && reading >= SignedBodiesPerLeaderAtOnce)
                        return new Outcome(StatusCodes.Status503ServiceUnavailable, "This leader's other ceremonies have bodies being read; ask again.", null);
                    LeaderReading[leader] = reading + 1;
                }
                state.SignedReading = true;
                state.Taken[post.Step] = state.Signed(post.Step) + 1;
                state.Nonces.Add(nonce);
            }

            // The body is counted in the session's own room, with what the ceremony will keep from it: within its network's
            // and the node's bounds for key ceremonies, never in the room other callers' bodies share.
            if (FrostSessionStorage.MakeRoomForDkgState(session, bodyBytes, now, out var room) is { } full)
            {
                lock (state)
                {
                    state.SignedReading = false;
                    state.Taken[post.Step]--; // nothing was read
                    state.Nonces.Remove(nonce);
                }
                LeaveLeader(leader);
                return new Outcome(StatusCodes.Status503ServiceUnavailable, full, null);
            }
            return new Outcome(0, null, new Admitted(state, leader, room));
        }

        /// <summary>
        /// A post without the headers (a leader on an earlier build, or one without the key its ceremony's content is signed
        /// by), or whose headers could not be judged: one at a time for the ceremony, and only while the ceremony has not
        /// taken all it needs of that step, its leader's signed posts and these counted together; read in the ceremony's own
        /// room. Anyone may send one, so it never takes the place of the leader's signed posts.
        /// </summary>
        private static Outcome Headerless(HttpContext context, DKGSession session, PostState state, string step, int allowed, long bodyBytes, long now)
        {
            // Only from an endpoint the ceremony was started from (FrostStartEndpoints: one that delivered its start, until
            // Round 2 is made here): anyone else holding the session id took the ceremony's memory room, and its one place,
            // for nothing. A leader on an earlier build, and a web wallet's node leading an
            // attempt its owner signed alone, post from there.
            if (!FrostStartEndpoints.MayPost(session, FrostSigningAuthorization.NormalizeRemoteIp(context.Connection.RemoteIpAddress)))
                return new Outcome(StatusCodes.Status403Forbidden, "A body without its leader's headers is taken only from the endpoint the ceremony was started from.", null);
            lock (state)
            {
                if (state.Signed(step) + state.Headerless(step) >= allowed) return new Outcome(StatusCodes.Status429TooManyRequests, NeedMet, null);
                if (state.HeaderlessReading) return new Outcome(StatusCodes.Status503ServiceUnavailable, BeingRead, null);
                state.HeaderlessReading = true;
                state.HeaderlessTaken[step] = state.Headerless(step) + 1;
            }
            if (FrostSessionStorage.MakeRoomForDkgState(session, bodyBytes, now, out var room) is { } full)
            {
                lock (state)
                {
                    state.HeaderlessReading = false;
                    state.HeaderlessTaken[step]--;
                }
                return new Outcome(StatusCodes.Status503ServiceUnavailable, full, null);
            }
            return new Outcome(0, null, new Admitted(state, null, room));
        }

        /// <summary>A refusal before any check, counted with <paramref name="source"/> as a signature that did not verify.</summary>
        private static Outcome Refused(FrostSignatureChecks.Source source, int status, string message)
        {
            FrostSignatureChecks.TryReserve(source);
            return new Outcome(status, message, null);
        }
    }
}
