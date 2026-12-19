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
    /// <item>A post found signed is held to the session's need: one body of a step at a time, and at most
    /// <see cref="Round2BodiesPerSession"/> or <see cref="ShareBatchesPerSession"/> in all. Past them the leader's own posts
    /// are refused unread too.</item>
    /// <item>Its body is counted in the session's own memory room (FrostSessionStorage.MakeRoomForDkgState), within what the
    /// ceremonies of its network and of the node may hold, the room its state takes once the body is read, and not in the
    /// room other callers' bodies share.</item>
    /// <item>Headers that do not hold are refused before the body is read; a signature that does not verify is counted with
    /// the sender's network (FrostSignatureChecks), never another's, and a time far from this node's clock is refused uncounted.
    /// A post without the headers (a leader on an earlier build), and one whose network or signer has used its checks, are
    /// counted as before.</item>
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
        /// What a post's headers make it: found signed and admitted (<see cref="Admitted"/>, given back once its request is
        /// served), a refusal with its status, or neither (counted as before).
        /// </summary>
        public readonly record struct Outcome(int Status, string? Refusal, Admitted? Admitted);

        private static readonly Outcome Unverified = default;

        /// <summary>One held ceremony's large posts: the steps being read now, how many of each it has taken, and their nonces.</summary>
        internal sealed class PostState
        {
            public readonly HashSet<string> Reading = new(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Taken = new(StringComparer.Ordinal);
            public readonly HashSet<string> Nonces = new(StringComparer.Ordinal);
        }

        /// <summary>Kept with each session object, and gone with it.</summary>
        private static readonly ConditionalWeakTable<DKGSession, PostState> States = new();

        /// <summary>A post admitted to be read: its step's place in the session and its memory room, given back when disposed.</summary>
        public sealed class Admitted : IDisposable
        {
            private readonly PostState _state;
            private readonly string _step;
            private FrostSessionStorage.DkgRoom? _room;
            private int _done;

            internal Admitted(PostState state, string step, FrostSessionStorage.DkgRoom? room)
            {
                _state = state;
                _step = step;
                _room = room;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 1) return;
                lock (_state) _state.Reading.Remove(_step);
                _room?.Dispose();
                _room = null;
            }
        }

        /// <summary>The step a path posts and its session id, or null for any other route.</summary>
        internal static (string Step, string SessionId)? StepOf(PathString path)
        {
            if (path.StartsWithSegments("/frost/dkg/round2", out var round2)) return (Round2Step, (round2.Value ?? "").Trim('/'));
            if (path.StartsWithSegments("/frost/dkg/shares", out var shares)) return (SharesStep, (shares.Value ?? "").Trim('/'));
            return null;
        }

        /// <summary>
        /// Judges the headers of a post to a key ceremony's Round 2 or share route whose body may be over
        /// <see cref="FrostRequestBodyLimits.SmallBodyBytes"/>, before any of it is read. <paramref name="bodyBytes"/> is the
        /// length it announces, or the most its route takes when it announces none.
        /// </summary>
        public static Outcome Check(HttpContext context, long bodyBytes)
        {
            if (StepOf(context.Request.Path) is not { } post) return Unverified;
            if (!FrostSessionStorage.DKGSessions.TryGetValue(post.SessionId, out var session) || session.IsAborted || !session.LeaderSigned) return Unverified;
            // Round 2 made here: the route answers what it made without reading the body, so nothing is read to count.
            if (post.Step == Round2Step && !string.IsNullOrEmpty(session.Round2Secret) && !string.IsNullOrEmpty(session.GeneratedSharesJson)) return Unverified;
            var headers = context.Request.Headers;
            var signature = headers[SignatureHeader].ToString();
            if (signature.Length == 0) return Unverified;

            var source = FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp);
            var receiver = headers[ForHeader].ToString();
            var nonce = headers[NonceHeader].ToString();
            if (signature.Length > FrostRequestBodyLimits.SignatureBytes || nonce.Length is 0 or > MaxNonceChars
                || !long.TryParse(headers[TimestampHeader].ToString(), out var timestamp))
                return Refused(source, StatusCodes.Status400BadRequest, "The post's leader headers are incomplete.");
            if (string.IsNullOrEmpty(Globals.ValidatorAddress) || !string.Equals(receiver, Globals.ValidatorAddress, StringComparison.Ordinal))
                return Refused(source, StatusCodes.Status403Forbidden, "The post's leader headers are for another validator.");
            var now = TimeUtil.GetTime();
            // Compared against bounds: a difference taken from any number a caller sends can overflow. A leader whose clock
            // is far from this node's is counted as before, unchecked.
            if (timestamp < now - MaxSkewSeconds || timestamp > now + MaxSkewSeconds) return Unverified;

            var state = States.GetOrCreateValue(session);
            var allowed = post.Step == Round2Step ? Round2BodiesPerSession : ShareBatchesPerSession;
            // Judged before the signature is checked: neither costs a check, and only the leader's own posts fill them.
            lock (state)
            {
                if (state.Taken.TryGetValue(post.Step, out var taken) && taken >= allowed)
                    return new Outcome(StatusCodes.Status429TooManyRequests, "This ceremony has taken all the bodies of this step it needs from its leader.", null);
                if (state.Reading.Contains(post.Step))
                    return new Outcome(StatusCodes.Status503ServiceUnavailable, "A body of this step for this ceremony is being read; ask again.", null);
            }

            var signer = session.ContentSigner ?? session.LeaderAddress;
            if (string.IsNullOrEmpty(signer)) return Unverified;
            if (!FrostSignatureChecks.Checked(source, signer, Message(post.Step, post.SessionId, receiver, timestamp, nonce), signature,
                    out var reason, "The post's leader signature does not verify.", session))
                return reason == FrostSignatureChecks.Busy ? Unverified : new Outcome(StatusCodes.Status403Forbidden, reason, null);

            lock (state)
            {
                if (!state.Nonces.Add(nonce))
                    return new Outcome(StatusCodes.Status409Conflict, "This post was received before.", null);
                if (state.Taken.TryGetValue(post.Step, out var taken) && taken >= allowed)
                    return new Outcome(StatusCodes.Status429TooManyRequests, "This ceremony has taken all the bodies of this step it needs from its leader.", null);
                if (!state.Reading.Add(post.Step))
                    return new Outcome(StatusCodes.Status503ServiceUnavailable, "A body of this step for this ceremony is being read; ask again.", null);
                state.Taken[post.Step] = (state.Taken.TryGetValue(post.Step, out var before) ? before : 0) + 1;
            }

            // The body is counted in the session's own room, with what the ceremony will keep from it: within its network's
            // and the node's bounds for key ceremonies, never in the room other callers' bodies share.
            if (FrostSessionStorage.MakeRoomForDkgState(session, bodyBytes, now, out var room) is { } full)
            {
                lock (state)
                {
                    state.Reading.Remove(post.Step);
                    state.Taken[post.Step]--; // nothing was read
                }
                return new Outcome(StatusCodes.Status503ServiceUnavailable, full, null);
            }
            return new Outcome(0, null, new Admitted(state, post.Step, room));
        }

        /// <summary>A refusal before any check, counted with <paramref name="source"/> as a signature that did not verify.</summary>
        private static Outcome Refused(FrostSignatureChecks.Source source, int status, string message)
        {
            FrostSignatureChecks.TryReserve(source);
            return new Outcome(status, message, null);
        }
    }
}
