using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A held key ceremony's large posts, its Round 2 commitment set (/frost/dkg/round2) and its share batch
    /// (/frost/dkg/shares), found signed by the key the ceremony's content is signed by before a body over
    /// <see cref="FrostRequestBodyLimits.SmallBodyBytes"/> is read, and held to what the ceremony needs. Both bodies are as long
    /// as the session's participants make them (about 2 MB at 160), and their signature covers the whole body, so before
    /// this they were read in full, counted in the room their sender's kind of caller shares, before anything showed who sent
    /// them; a few of them sent slowly held that room, and the leader's own set was answered "busy".
    /// <list type="bullet">
    /// <item>The signer signs, in headers, the step, the session, the validator the post is for, the time and a nonce of its
    /// own (<see cref="Message"/>), with the key the session's content is signed by: its leader's, or the single-use
    /// coordinator key a web wallet's owner delegated to (FrostDkgLeaderAuth.DelegationMessage). The same key, and the same
    /// headers' form, as a read signed for its receiver (FrostReadAuth.ReceiverMessage). A copy sent to another validator
    /// does not verify there, and a copy sent again here is refused by its nonce.</item>
    /// <item>For a ceremony whose start was signed in full (every ceremony from Globals.CeremonyStartSignedHeight), a large
    /// body with headers that do not hold is refused unread, and from that height one without headers too: only the key
    /// holder can post one, so nobody else can take the ceremony's room, its allowance or its place being read. Below the
    /// height a body without headers (a leader on an earlier build) is read as before, in the room its kind of caller
    /// shares, and takes nothing of the ceremony's. Its signed posts are held to the
    /// ceremony's need (<see cref="Round2BodiesPerSession"/> Round 2 bodies, <see cref="ShareBatchesPerSession"/> share
    /// batches), one at a time for the ceremony and <see cref="SignedBodiesPerLeaderAtOnce"/> over all of a leader's
    /// ceremonies.</item>
    /// <item>The body is counted in the memory the session has had since its start (FrostSessionStorage.MakeRoomForDkgState), and
    /// not in the room other callers' bodies share: no other ceremony's body or data can leave it none. A ceremony given up
    /// or replaced while its body is read ends the request, so the body is never held outside that memory.</item>
    /// <item>A ceremony whose start its owner signed alone (a web wallet's, below the height) names no key that could sign
    /// the headers: its bodies are read as any other caller's, as before.</item>
    /// <item>A signature that does not verify is counted with the sender's network (FrostSignatureChecks), never another's;
    /// one not checked because the counts are used is answered "busy" (429), to be sent again.</item>
    /// </list>
    /// Node-local: it decides only what this node reads, and when. A node on an earlier build ignores the headers; a leader
    /// on an earlier build sends none, and from the height its large posts are refused here.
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
        /// One held ceremony's large posts: whether a signed one is being read now (one at a time), how many of each step it
        /// has taken, and the nonces of the signed posts it admitted. Only posts found signed by the ceremony's key fill it.
        /// </summary>
        internal sealed class PostState
        {
            public bool SignedReading;
            public readonly Dictionary<string, int> Taken = new(StringComparer.Ordinal);
            public readonly HashSet<string> Nonces = new(StringComparer.Ordinal);

            public int Signed(string step) => Taken.TryGetValue(step, out var n) ? n : 0;
        }

        /// <summary>Kept with each session object, and gone with it.</summary>
        private static readonly ConditionalWeakTable<DKGSession, PostState> States = new();

        /// <summary>A post admitted to be read: its place in the session (and its leader's), and its memory room, given back when disposed.</summary>
        public sealed class Admitted : IDisposable
        {
            private readonly PostState _state;
            private readonly string _leader;
            private FrostSessionStorage.DkgRoom? _room;
            private CancellationTokenRegistration _endsWithCeremony;
            private int _done;

            /// <param name="leader">The leader of the signed post.</param>
            /// <param name="endsWithCeremony">Ends the request when its ceremony is given up or no longer kept here.</param>
            internal Admitted(PostState state, string leader, FrostSessionStorage.DkgRoom? room, CancellationTokenRegistration endsWithCeremony = default)
            {
                _state = state;
                _leader = leader;
                _room = room;
                _endsWithCeremony = endsWithCeremony;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 1) return;
                _endsWithCeremony.Dispose();
                lock (_state) _state.SignedReading = false;
                LeaveLeader(_leader);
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
        internal const string BeingRead = "A body for this ceremony is being read; ask again.";

        /// <summary>
        /// Judges a post to a key ceremony's Round 2 or share route whose body may be over
        /// <see cref="FrostRequestBodyLimits.SmallBodyBytes"/>, before any of it is read. <paramref name="bodyBytes"/> is the
        /// length it announces, or the most its route takes when it announces none. For a ceremony whose start was signed in
        /// full, a body is found signed by the ceremony's key in headers, or refused unread (below the signed-start height one
        /// without headers is left as it was); one found signed is held to what the ceremony needs and counted in the
        /// ceremony's own memory room. Any other post is left as it was.
        /// </summary>
        public static Outcome Check(HttpContext context, long bodyBytes)
        {
            if (StepOf(context.Request.Path) is not { } post) return Unverified;
            if (!FrostSessionStorage.DKGSessions.TryGetValue(post.SessionId, out var session) || session.IsAborted) return Unverified;
            // A start its owner signed alone (below the signed-start height) names no key to sign these: read as before.
            if (!session.LeaderSigned) return Unverified;
            // Nothing more is taken for a finished ceremony, or one that reported a share, and no memory is counted for it: refused
            // before any of it is read.
            if (session.IsSettled) return new Outcome(StatusCodes.Status409Conflict, Settled, null);
            // Round 2 made here: the route answers what it made, but the body's shape is still read before the route runs
            // (BoundedJsonBodies), so the body is held like any other.
            var state = States.GetOrCreateValue(session);
            var allowed = post.Step == Round2Step ? Round2BodiesPerSession : ShareBatchesPerSession;
            var headers = context.Request.Headers;
            var signature = headers[SignatureHeader].ToString();
            var now = TimeUtil.GetTime();
            // From the signed-start height only the key holder can post one, so nobody else's body takes the ceremony's room,
            // its allowance or its place. Below it a leader on an earlier build sends none: such a body is read as before,
            // in the room its kind of caller shares, and takes nothing of the ceremony's.
            var signedPostsOnly = FrostDkgLeaderAuth.StartSignedActive((Globals.LastBlock?.Height ?? 0) + 1);
            if (signature.Length == 0) return signedPostsOnly ? new Outcome(StatusCodes.Status403Forbidden, Unsigned, null) : Unverified;

            var source = FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp, session);
            var receiver = headers[ForHeader].ToString();
            var nonce = headers[NonceHeader].ToString();
            // Refused without a check, and so not counted as one: only signatures checked and found wrong use a network's count.
            if (signature.Length > FrostRequestBodyLimits.SignatureBytes || nonce.Length is 0 or > MaxNonceChars
                || !long.TryParse(headers[TimestampHeader].ToString(), out var timestamp))
                return new Outcome(StatusCodes.Status400BadRequest, "The post's leader headers are incomplete.", null);
            if (string.IsNullOrEmpty(Globals.ValidatorAddress) || !string.Equals(receiver, Globals.ValidatorAddress, StringComparison.Ordinal))
                return new Outcome(StatusCodes.Status403Forbidden, "The post's leader headers are for another validator.", null);
            // Compared against bounds: a difference taken from any number a caller sends can overflow.
            if (timestamp < now - MaxSkewSeconds || timestamp > now + MaxSkewSeconds)
                return signedPostsOnly ? new Outcome(StatusCodes.Status403Forbidden, "The post's time is far from this validator's clock.", null) : Unverified;

            // Judged before the signature is checked: none of these costs a check, and only the key holder's posts fill them.
            var leader = session.LeaderAddress ?? "";
            lock (state)
            {
                if (state.Nonces.Contains(nonce)) return new Outcome(StatusCodes.Status409Conflict, "This post was received before.", null);
                if (state.Signed(post.Step) >= allowed) return new Outcome(StatusCodes.Status429TooManyRequests, NeedMet, null);
                if (state.SignedReading) return new Outcome(StatusCodes.Status503ServiceUnavailable, BeingRead, null);
            }

            var signer = session.ContentSigner ?? session.LeaderAddress;
            if (string.IsNullOrEmpty(signer)) return new Outcome(StatusCodes.Status403Forbidden, Unsigned, null);
            if (!FrostSignatureChecks.Checked(source, signer, Message(post.Step, post.SessionId, receiver, timestamp, nonce), signature,
                    out var reason, "The post's leader signature does not verify.", session))
                return new Outcome(reason == FrostSignatureChecks.Busy ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden, reason, null);
            // Signed for this validator alone, so it came from the key holder's own network, wherever the start came from.
            FrostSessionStorage.CountWithNetwork(session, RemoteIp.Group(context.Connection.RemoteIpAddress), now);

            lock (state)
            {
                // Judged again with the place taken: a nonce is kept only for a post admitted, so a refused one keeps nothing.
                // Settled since: it settles only while it holds this place (TakeReading), so not once this post has it.
                if (session.IsSettled) return new Outcome(StatusCodes.Status409Conflict, Settled, null);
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
                context.Items[ReadingItem] = session;
                state.Taken[post.Step] = state.Signed(post.Step) + 1;
                state.Nonces.Add(nonce);
            }

            // The body is counted in the memory the ceremony has had since its start, with what it will keep from it, never in
            // the room other callers' bodies share.
            if (FrostSessionStorage.MakeRoomForDkgState(session, bodyBytes, now, out var room) is { } full)
            {
                lock (state)
                {
                    state.SignedReading = false;
                    context.Items.Remove(ReadingItem);
                    state.Taken[post.Step]--; // nothing was read
                    state.Nonces.Remove(nonce);
                }
                LeaveLeader(leader);
                return new Outcome(StatusCodes.Status503ServiceUnavailable, full, null);
            }
            // The body is counted in the ceremony's memory only while the ceremony is kept: given up (its leader's abort) or
            // replaced, it is counted nowhere, so the request ends with it and what was read of the body is let go.
            return new Outcome(0, null, new Admitted(state, leader, room, session.OnEnd(context.Abort)));
        }

        /// <summary>Set on a request that holds its ceremony's one reading place (<see cref="PostState.SignedReading"/>) from its admission on.</summary>
        private static readonly object ReadingItem = new();

        /// <summary>
        /// The ceremony's one reading place, for a share batch about to be answered: the ceremony may settle on it, finished or
        /// with a share reported, and it settles only with no other body being read for it. A small batch, read without the
        /// place, otherwise finished a ceremony whose large body was still being sent, and what was read of that one stayed in
        /// memory for a ceremony that no longer holds a place. A batch admitted by <see cref="Check"/> has the place already.
        /// Given back when disposed; null while another body has it, and the batch is asked for again (<see cref="BeingRead"/>).
        /// </summary>
        internal static IDisposable? TakeReading(HttpContext context, DKGSession session)
        {
            if (context.Items.TryGetValue(ReadingItem, out var of) && ReferenceEquals(of, session)) return NothingToGiveBack;
            var state = States.GetOrCreateValue(session);
            lock (state)
            {
                if (state.SignedReading) return null;
                state.SignedReading = true;
            }
            return new Reading(state);
        }

        private static readonly IDisposable NothingToGiveBack = new Reading(null);

        private sealed class Reading : IDisposable
        {
            private PostState? _state;
            internal Reading(PostState? state) { _state = state; }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _state, null) is not { } state) return;
                lock (state) state.SignedReading = false;
            }
        }

        /// <summary>The answer to a post for a ceremony this validator has finished, or reported a share in.</summary>
        internal const string Settled = "This validator's shares for this session are settled.";

        private const string Unsigned = "A large post for this ceremony is signed in its headers by the key that signs the ceremony's content.";
    }
}
