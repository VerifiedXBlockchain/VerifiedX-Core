using Microsoft.AspNetCore.Http;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// Who may read a held session's round data (TM-K2): the session's leader, the coordinator a web wallet's owner delegated
    /// to (its content signer), or a listed participant, each signing the operation, the session, its own address and the
    /// time. GET /frost/dkg/round1, /frost/dkg/round3, /frost/dkg/result and /frost/sign/round1 answered anyone who knew a
    /// session id. From Globals.CeremonyStartSignedHeight a call for a held session with no such signature is refused and
    /// its network address banned for good (validators and casters stay exempt, as for every ban); a call for a session
    /// the node does not hold is refused, not banned. Signatures that do not verify are counted by their source
    /// (<see cref="FrostSignatureChecks"/>), so a caller the ban does not reach is still refused unchecked. Node-local.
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

        /// <summary>
        /// The refusal of a read signed by one of the allowed callers whose time is more than <see cref="MaxSkewSeconds"/> from
        /// this node's clock: an honest node with a wrong clock, refused but never banned for it.
        /// </summary>
        public const string TimeTooFar = "the read's time is too far from this node's";

        /// <summary>
        /// Why a read is not signed by one of <paramref name="allowed"/>, or null when it is. Everything that costs no
        /// signature check is judged first: the caller must be allowed, and a read whose time is too far from this node's
        /// (<see cref="TimeTooFar"/>) is refused unchecked, as an honest node with a wrong clock is. A read already found
        /// signed is not checked again (<see cref="VerifiedReads"/>). With <paramref name="source"/>, its caller's
        /// signatures that did not verify are counted, and once there were too many, a read is refused unchecked
        /// (<see cref="FrostSignatureChecks.Busy"/>).
        /// </summary>
        public static string? Refusal(IHeaderDictionary headers, string op, string sessionId, IEnumerable<string?> allowed, long now, FrostSignatureChecks.Source? source = null)
        {
            var caller = headers[CallerHeader].ToString();
            var signature = headers[SignatureHeader].ToString();
            if (string.IsNullOrEmpty(caller) || string.IsNullOrEmpty(signature) || !long.TryParse(headers[TimestampHeader].ToString(), out var timestamp))
                return "the read is not signed by the session's leader or a participant";
            if (!allowed.Any(a => string.Equals(a, caller, StringComparison.Ordinal))) return "the caller is not the session's leader or a participant";
            // Compared against bounds: a difference taken from any number a caller sends can overflow.
            if (timestamp < now - MaxSkewSeconds || timestamp > now + MaxSkewSeconds) return TimeTooFar;
            var message = Message(op, sessionId, caller, timestamp);
            if (WasVerified(message, signature, now)) return null;
            FrostSignatureChecks.Reservation? reserved = null;
            if (source is { } counted && (reserved = FrostSignatureChecks.TryReserve(counted)) == null) return FrostSignatureChecks.Busy;
            if (!VerifiedXCore.Services.SignatureService.VerifySignature(caller, message, signature)) return "the read's signature does not verify";
            if (reserved is { } place) FrostSignatureChecks.Release(place);
            RememberVerified(message, signature, timestamp, now);
            return null;
        }

        /// <summary>
        /// Most reads remembered as signed at once (each by the time it was signed at). Only reads whose signature verified
        /// are remembered, so only the sessions' own leaders and participants add to it; past it, the oldest is forgotten.
        /// </summary>
        public const int VerifiedReads = 4096;
        private static readonly Dictionary<string, long> _verified = new(StringComparer.Ordinal);
        /// <summary>The same reads in the order they were remembered: dropped from the oldest end once surely past their time.</summary>
        private static readonly Queue<(long RememberedAt, string Key)> _verifiedInOrder = new();

        /// <summary>
        /// Whether this exact read (message and signature) was found signed before, while its time is good: a read sent
        /// again (the session's own retries, or a copy of one) costs no second check.
        /// </summary>
        private static bool WasVerified(string message, string signature, long now)
        {
            lock (_verified)
                return _verified.TryGetValue(message + "|" + signature, out var signedAt) && signedAt >= now - MaxSkewSeconds && signedAt <= now + MaxSkewSeconds;
        }

        private static void RememberVerified(string message, string signature, long signedAt, long now)
        {
            lock (_verified)
            {
                // A read's time is at most MaxSkewSeconds after it was remembered, so twice that later it is past.
                while (_verifiedInOrder.Count > 0 && _verifiedInOrder.Peek().RememberedAt < now - 2 * MaxSkewSeconds)
                    _verified.Remove(_verifiedInOrder.Dequeue().Key);
                var key = message + "|" + signature;
                if (_verified.ContainsKey(key)) return;
                // Full: the oldest gives way, so a read just checked is always remembered.
                while (_verified.Count >= VerifiedReads && _verifiedInOrder.Count > 0) _verified.Remove(_verifiedInOrder.Dequeue().Key);
                _verified[key] = signedAt;
                _verifiedInOrder.Enqueue((now, key));
            }
        }

        /// <summary>Tests only: forgets the reads found signed.</summary>
        internal static void ForgetVerifiedReads() { lock (_verified) { _verified.Clear(); _verifiedInOrder.Clear(); } }

        /// <summary>Signs a read as <paramref name="caller"/>; adds nothing when <paramref name="sign"/> gives no signature.</summary>
        public static void Sign(HttpRequestMessage request, string op, string sessionId, string caller, Func<string, string?> sign)
        {
            var timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime();
            var signature = sign(Message(op, sessionId, caller, timestamp));
            if (string.IsNullOrEmpty(signature)) return;
            request.Headers.TryAddWithoutValidation(CallerHeader, caller);
            request.Headers.TryAddWithoutValidation(TimestampHeader, timestamp.ToString());
            request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
        }
    }
}
