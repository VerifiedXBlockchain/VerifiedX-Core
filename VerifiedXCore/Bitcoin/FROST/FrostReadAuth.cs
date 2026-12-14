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
