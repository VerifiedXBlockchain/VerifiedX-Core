using Microsoft.AspNetCore.Http;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// Who may read a held session's round data (TM-K2): the session's leader, the coordinator a web wallet's owner delegated
    /// to (its content signer), or a listed participant, each signing the operation, the session, its own address and the
    /// time. GET /frost/dkg/round1, /frost/dkg/round3, /frost/dkg/result and /frost/sign/round1 answered anyone who knew a
    /// session id. From Globals.CeremonyStartSignedHeight a call for a held session with no such signature is refused and
    /// its network address banned for good (validators and casters stay exempt, as for every ban); a call for a session
    /// the node does not hold is refused, not banned. Node-local.
    /// </summary>
    public static class FrostReadAuth
    {
        public const string CallerHeader = "X-Frost-Caller";
        public const string TimestampHeader = "X-Frost-Timestamp";
        public const string SignatureHeader = "X-Frost-Read-Signature";
        /// <summary>How far a read's time may be from this node's clock, in seconds.</summary>
        public const long MaxSkewSeconds = 300;

        public const string DkgRound1 = "DKG-ROUND1", DkgRound3 = "DKG-ROUND3", DkgResult = "DKG-RESULT", SignRound1 = "SIGN-ROUND1";

        public static string Message(string op, string sessionId, string caller, long timestamp) => $"FROST-READ|{op}|{sessionId}|{caller}|{timestamp}";

        /// <summary>The validator a read is sent to, named by a second signature of the caller's (<see cref="ReceiverSignatureHeader"/>).</summary>
        public const string ReceiverHeader = "X-Frost-Read-For";
        public const string ReceiverSignatureHeader = "X-Frost-Read-For-Signature";
        /// <summary>A value the caller draws for each read and signs under the second signature: the read is counted once by it.</summary>
        public const string NonceHeader = "X-Frost-Read-Nonce";
        /// <summary>The longest a read's nonce may be.</summary>
        public const int MaxNonceChars = 64;

        /// <summary>
        /// What the second signature covers: the read's message, the validator it is sent to and the read's own nonce. The
        /// first signature names no receiver, so a read sent to one validator also passes the check at another; this one
        /// does not, and its nonce makes each read one of its kind. It travels beside the first, which a node on an earlier
        /// build checks alone.
        /// </summary>
        public static string ReceiverMessage(string op, string sessionId, string caller, long timestamp, string receiver, string nonce) =>
            $"FROST-READ-FOR|{op}|{sessionId}|{caller}|{timestamp}|{receiver}|{nonce}";

        /// <summary>
        /// Whether a read that passed <see cref="Refusal"/> was signed by its caller for <paramref name="receiver"/> (this node's
        /// validator address): a copy of a read sent to another validator is not.
        /// </summary>
        public static bool SignedFor(IHeaderDictionary headers, string op, string sessionId, string? receiver)
        {
            if (string.IsNullOrEmpty(receiver) || !string.Equals(headers[ReceiverHeader].ToString(), receiver, StringComparison.Ordinal)) return false;
            var caller = headers[CallerHeader].ToString();
            var signature = headers[ReceiverSignatureHeader].ToString();
            var nonce = headers[NonceHeader].ToString();
            if (string.IsNullOrEmpty(caller) || string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(nonce) || nonce.Length > MaxNonceChars
                || !long.TryParse(headers[TimestampHeader].ToString(), out var timestamp)) return false;
            return VerifiedXCore.Services.SignatureService.VerifySignature(caller, ReceiverMessage(op, sessionId, caller, timestamp, receiver, nonce), signature);
        }

        /// <summary>Reads counted by their nonce (<see cref="FirstUse"/>), by the caller that signed them, with the time each was signed at.</summary>
        private static readonly Dictionary<string, Dictionary<string, long>> _used = new(StringComparer.Ordinal);
        private static readonly object _usedGate = new();
        /// <summary>
        /// Most reads of one caller remembered at once. A leader reads each participant once per attempt, and again only
        /// when asked to; one that signs more reads than this in the skew window has only its own further reads counted with
        /// their network, never another caller's.
        /// </summary>
        public const int MaxRememberedPerCaller = 256;
        /// <summary>Most callers remembered at once (each signs for a session this node holds); a new caller past them, while none has expired, is not counted as a first read.</summary>
        public const int MaxRememberedCallers = 4096;

        /// <summary>
        /// Whether this is the first time this node sees the read (one that passed <see cref="SignedFor"/>) by its nonce, and
        /// remembers it: a copy sent again is not the first, wherever it comes from. A read is remembered until its time is
        /// past the skew window, after which <see cref="Refusal"/> refuses it anyway. Only reads signed for this node are
        /// remembered, so only their signers can add to the memory, and each one only to its own part of it
        /// (<see cref="MaxRememberedPerCaller"/>): one leader signing many reads cannot take another leader's first reads.
        /// </summary>
        public static bool FirstUse(IHeaderDictionary headers, string op, string sessionId, long now)
        {
            var nonce = headers[NonceHeader].ToString();
            var caller = headers[CallerHeader].ToString();
            if (string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(caller) || !long.TryParse(headers[TimestampHeader].ToString(), out var timestamp)) return false;
            bool Expired(long signedAt) => signedAt < now - MaxSkewSeconds || signedAt > now + MaxSkewSeconds;
            lock (_usedGate)
            {
                if (!_used.TryGetValue(caller, out var reads))
                {
                    if (_used.Count >= MaxRememberedCallers)
                        foreach (var gone in _used.Where(c => c.Value.Values.All(Expired)).Select(c => c.Key).ToList())
                            _used.Remove(gone);
                    if (_used.Count >= MaxRememberedCallers) return false;
                    _used[caller] = reads = new Dictionary<string, long>(StringComparer.Ordinal);
                }
                if (reads.Count >= MaxRememberedPerCaller)
                    foreach (var gone in reads.Where(r => Expired(r.Value)).Select(r => r.Key).ToList())
                        reads.Remove(gone);
                if (reads.Count >= MaxRememberedPerCaller) return false; // this caller's own reads only
                return reads.TryAdd($"{op}|{sessionId}|{nonce}", timestamp);
            }
        }

        /// <summary>
        /// The refusal of a read signed by one of the allowed callers whose time is more than <see cref="MaxSkewSeconds"/> from
        /// this node's clock: an honest node with a wrong clock, refused but never banned for it.
        /// </summary>
        public const string TimeTooFar = "the read's time is too far from this node's";

        /// <summary>
        /// Why a read is not signed by one of <paramref name="allowed"/>, or null when it is. Who signed is judged first: only
        /// a read an allowed caller did sign can be refused for its time alone (<see cref="TimeTooFar"/>).
        /// </summary>
        public static string? Refusal(IHeaderDictionary headers, string op, string sessionId, IEnumerable<string?> allowed, long now)
        {
            var caller = headers[CallerHeader].ToString();
            var signature = headers[SignatureHeader].ToString();
            if (string.IsNullOrEmpty(caller) || string.IsNullOrEmpty(signature) || !long.TryParse(headers[TimestampHeader].ToString(), out var timestamp))
                return "the read is not signed by the session's leader or a participant";
            if (!allowed.Any(a => string.Equals(a, caller, StringComparison.Ordinal))) return "the caller is not the session's leader or a participant";
            if (!VerifiedXCore.Services.SignatureService.VerifySignature(caller, Message(op, sessionId, caller, timestamp), signature))
                return "the read's signature does not verify";
            // Compared against bounds: a difference taken from any number a caller sends can overflow.
            return timestamp < now - MaxSkewSeconds || timestamp > now + MaxSkewSeconds ? TimeTooFar : null;
        }

        /// <summary>
        /// Signs a read as <paramref name="caller"/>, and with <paramref name="receiver"/> also for the validator it is sent to
        /// (<see cref="SignedFor"/>); adds nothing when <paramref name="sign"/> gives no signature.
        /// </summary>
        public static void Sign(HttpRequestMessage request, string op, string sessionId, string caller, Func<string, string?> sign, string? receiver = null)
        {
            var timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime();
            var signature = sign(Message(op, sessionId, caller, timestamp));
            if (string.IsNullOrEmpty(signature)) return;
            request.Headers.TryAddWithoutValidation(CallerHeader, caller);
            request.Headers.TryAddWithoutValidation(TimestampHeader, timestamp.ToString());
            request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
            if (string.IsNullOrEmpty(receiver)) return;
            var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            var forReceiver = sign(ReceiverMessage(op, sessionId, caller, timestamp, receiver, nonce));
            if (string.IsNullOrEmpty(forReceiver)) return;
            request.Headers.TryAddWithoutValidation(ReceiverHeader, receiver);
            request.Headers.TryAddWithoutValidation(ReceiverSignatureHeader, forReceiver);
            request.Headers.TryAddWithoutValidation(NonceHeader, nonce);
        }
    }
}
