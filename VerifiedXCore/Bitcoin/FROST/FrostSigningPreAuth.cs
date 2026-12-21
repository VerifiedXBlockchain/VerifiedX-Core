using Microsoft.AspNetCore.Http;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A signing start, and a held session's Round 2, found signed by their leader before a body over
    /// <see cref="FrostRequestBodyLimits.SmallBodyBytes"/> is read, so that the leader's bodies are counted in a slice of
    /// their own (<see cref="FrostRequestBodyLimits.CountedLeaderSigningBytes"/>), and are not refused while other callers'
    /// bodies fill the count their kind shares.
    /// <list type="bullet">
    /// <item>A signing start carries in headers what its body already signs (<see cref="SessionHeader"/>,
    /// <see cref="LeaderHeader"/>, <see cref="TimestampHeader"/>, <see cref="SignatureHeader"/>, the
    /// "{session}.{leader}.{timestamp}" signature) and the vault it is for (<see cref="VaultHeader"/>). The signature is
    /// the one a web wallet signs in advance, so a start sent for a wallet carries the same headers. The leader must be
    /// one that may lead for the vault: a holder of its key, a caster of the committee, or the requester of a withdrawal
    /// from it that is not completed. The route refuses a body that does not name what the headers name.</item>
    /// <item>A held session's Round 2 already carries its leader's start signature in the same headers; they are
    /// checked against the session as the route checks them (<see cref="FrostSigningAuthorization.VerifyLeaderHeaders"/>),
    /// without the body's own signature, which the route checks once the body is read.</item>
    /// </list>
    /// A leader's body is counted by its session and the network it comes from, one at a time: the headers name no
    /// receiver, so a copy of them sent from another network has a part of its own and leaves the leader's. Headers
    /// that do not verify are refused before the body is read, and counted with the caller's network as a signature that
    /// did not verify (<see cref="FrostSignatureChecks"/>), by that network alone: a network that sends them has its own
    /// checks refused, never another's. A start or Round 2 without the headers (a node on an earlier build), one whose
    /// network has used its checks, a second one from the same network while the first is being read, and a start for a
    /// session open here, are counted as before. Node-local: it decides only how this node counts what it reads.
    /// </summary>
    public static class FrostSigningPreAuth
    {
        public const string SessionHeader = "X-Frost-Session";
        public const string VaultHeader = "X-Frost-Vault";
        public const string LeaderHeader = "X-Frost-Leader";
        public const string TimestampHeader = "X-Frost-Timestamp";
        public const string SignatureHeader = "X-Frost-Signature";

        /// <summary>The refusal <see cref="FrostSigningAuthorization.VerifyLeaderHeaders"/> gives a signature that it checked and that did not verify (already counted).</summary>
        private const string LeaderSignatureRefusal = "Invalid leader signature";

        /// <summary>
        /// What a request's headers make it: found signed by its leader (<see cref="Reading"/>, the part its body is
        /// counted in: the leader, the session and the network it comes from), a refusal with its status, or neither
        /// (counted as before).
        /// </summary>
        public readonly record struct Outcome(int Status, string? Refusal, string? Reading);

        private static readonly Outcome Unverified = default;

        /// <summary>The starts and Round 2s found signed that are being read now, one for each session and network at a time.</summary>
        private static readonly HashSet<string> _reading = new(StringComparer.Ordinal);

        /// <summary>The headers of a signing start found signed, kept for the route to hold its body to.</summary>
        private sealed record StartHeaders(string SessionId, string Leader, long Timestamp, string Signature, string Vault);
        private static readonly object StartHeadersKey = new();

        /// <summary>Adds to a signing start the headers that let a validator find it signed before its body is read.</summary>
        public static void Add(HttpRequestMessage request, FrostSigningStartRequest start)
        {
            // A node without the leader's key signs nothing ("F" or "ERROR"): it sends no headers, and the start is counted as before.
            if (string.IsNullOrEmpty(start.SessionId) || string.IsNullOrEmpty(start.LeaderAddress) || string.IsNullOrEmpty(start.SmartContractUID)
                || string.IsNullOrEmpty(start.LeaderSignature) || start.LeaderSignature == "F" || start.LeaderSignature == "ERROR") return;
            request.Headers.TryAddWithoutValidation(SessionHeader, start.SessionId);
            request.Headers.TryAddWithoutValidation(VaultHeader, start.SmartContractUID);
            request.Headers.TryAddWithoutValidation(LeaderHeader, start.LeaderAddress);
            request.Headers.TryAddWithoutValidation(TimestampHeader, start.Timestamp.ToString());
            request.Headers.TryAddWithoutValidation(SignatureHeader, start.LeaderSignature);
        }

        /// <summary>
        /// Judges the headers of a request to a signing route whose body may be over
        /// <see cref="FrostRequestBodyLimits.SmallBodyBytes"/>, from the network <paramref name="network"/> (its connection's source).
        /// </summary>
        public static Outcome Check(HttpContext context, string network)
        {
            var path = context.Request.Path;
            if (path.StartsWithSegments("/frost/sign/round2", out var rest)) return Round2(context, (rest.Value ?? "").Trim('/'), network);
            if (path.StartsWithSegments("/frost/sign/start")) return Start(context, network);
            return Unverified;
        }

        /// <summary>Gives back the place of a start or Round 2 being read (<see cref="Outcome.Reading"/>), once its request is served.</summary>
        public static void Done(Outcome outcome)
        {
            if (outcome.Reading == null) return;
            lock (_reading) _reading.Remove(outcome.Reading);
        }

        /// <summary>Why a signing start's body does not name what its headers, found signed, named; null when it does, or when none were.</summary>
        public static string? StartBodyRefusal(HttpContext context, FrostSigningStartRequest request)
        {
            if (!context.Items.TryGetValue(StartHeadersKey, out var held) || held is not StartHeaders h) return null;
            return string.Equals(request.SessionId, h.SessionId, StringComparison.Ordinal)
                && string.Equals(request.LeaderAddress, h.Leader, StringComparison.Ordinal)
                && request.Timestamp == h.Timestamp
                && string.Equals(request.LeaderSignature, h.Signature, StringComparison.Ordinal)
                && string.Equals(request.SmartContractUID, h.Vault, StringComparison.Ordinal)
                ? null : "The signing start's body does not name the session, leader, time, signature and vault its headers name.";
        }

        private static Outcome Start(HttpContext context, string network)
        {
            var headers = context.Request.Headers;
            var sessionId = headers[SessionHeader].ToString();
            if (sessionId.Length == 0) return Unverified;
            var leader = headers[LeaderHeader].ToString();
            var vault = headers[VaultHeader].ToString();
            var signature = headers[SignatureHeader].ToString();
            var source = FrostSignatureChecks.Of(context) with { Shared = false };

            if (sessionId.Length > FrostSessionStorage.MAX_SESSION_ID_LENGTH || leader.Length is 0 or > FrostRequestBodyLimits.NameBytes
                || vault.Length is 0 or > FrostRequestBodyLimits.NameBytes || signature.Length is 0 or > FrostRequestBodyLimits.SignatureBytes
                || !long.TryParse(headers[TimestampHeader].ToString(), out var timestamp))
                return Refused(source, StatusCodes.Status400BadRequest, "The signing start's leader headers are incomplete.");
            var now = TimeUtil.GetTime();
            // Compared against bounds: a difference taken from any number a caller sends can overflow.
            // An honest node with a wrong clock: refused, as the route refuses it, but not counted.
            if (timestamp < now - FrostSessionStorage.SIGNING_START_MAX_AGE_SECONDS || timestamp > now + FrostSessionStorage.SIGNING_START_MAX_AGE_SECONDS)
                return new Outcome(StatusCodes.Status400BadRequest, "The signing start's timestamp is too far from this validator's clock.", null);
            if (FrostDkgLeaderAuth.IsTagged(sessionId) || string.Equals(sessionId, FrostDkgLeaderAuth.LegacyRecoverySessionId, StringComparison.Ordinal))
                return Refused(source, StatusCodes.Status403Forbidden, "This session id is not a signing session's.");
            // A start for a session this validator has opened and dropped is refused by the route whatever it holds: so
            // is a copy of it here. One for a session open here may be its leader's own after a copy opened it, which the
            // route takes: it is counted as before.
            var open = FrostSessionStorage.SigningSessions.ContainsKey(sessionId);
            if (!open && FrostSessionStorage.SigningStartSeen(sessionId))
                return Refused(source, StatusCodes.Status409Conflict, "Signing session already exists");
            if (open) return Unverified;

            // A signature found signed before (the leader's retry, a copy) is not checked again, and takes no place.
            var message = $"{sessionId}.{leader}.{timestamp}";
            var known = FrostReadAuth.WasVerified(leader, message, signature, now, FrostSessionStorage.SIGNING_START_MAX_AGE_SECONDS);
            FrostSignatureChecks.Reservation? reserved = null;
            if (!known && (reserved = FrostSignatureChecks.TryReserve(source)) == null) return Unverified;
            var mayLead = MayLead(leader, vault);
            if (mayLead == null)
            {
                if (reserved is { } unused) FrostSignatureChecks.Release(unused);
                return Unverified;
            }
            if (mayLead == false)
                return Refused(source, StatusCodes.Status403Forbidden, "The signing start's leader may not lead a signing for this vault.", counted: reserved != null);
            if (!known && !VerifiedXCore.Services.SignatureService.VerifySignature(leader, message, signature))
                return new Outcome(StatusCodes.Status403Forbidden, LeaderSignatureRefusal, null);
            if (reserved is { } place) FrostSignatureChecks.Release(place);
            if (!known) FrostReadAuth.RememberVerified(leader, message, signature, timestamp, now);

            var reading = $"leader {leader}|start|{sessionId}|{network}";
            if (!TryRead(reading)) return Unverified;
            context.Items[StartHeadersKey] = new StartHeaders(sessionId, leader, timestamp, signature, vault);
            return new Outcome(0, null, reading);
        }

        private static Outcome Round2(HttpContext context, string sessionId, string network)
        {
            if (!FrostSessionStorage.SigningSessions.TryGetValue(sessionId, out var session)) return Unverified;
            if (string.IsNullOrEmpty(context.Request.Headers[LeaderHeader].ToString())) return Unverified;
            // The body's own signature (a watched vault's) is checked by the route once the body is read.
            if (!FrostSigningAuthorization.VerifyLeaderHeaders(context, session, out var reason))
            {
                if (reason == FrostSignatureChecks.Busy) return Unverified;
                return Refused(FrostSignatureChecks.Of(context, session.LeaderRemoteIp) with { Shared = false }, StatusCodes.Status403Forbidden,
                    $"Leader auth failed: {reason}", counted: reason == LeaderSignatureRefusal);
            }
            var reading = $"leader {session.LeaderAddress}|round2|{sessionId}|{network}";
            if (!TryRead(reading)) return Unverified;
            return new Outcome(0, null, reading);
        }

        /// <summary>
        /// Whether the leader may lead a signing for the vault (or key) named: a holder of its key, a caster of the
        /// committee, or the requester of a withdrawal from it that is not completed. Every leader the route takes is one
        /// of these (<see cref="FrostSigningAuthorization.Authorize"/> holds it to the one payment); null when the state
        /// cannot be read.
        /// </summary>
        internal static bool? MayLead(string leader, string vault)
        {
            try
            {
                if (VerifiedXCore.Bitcoin.Attestation.BtcWithdrawalSigner.SignersOf(vault).Contains(leader, StringComparer.Ordinal)) return true;
                if (FrostSigningAuthorization.IsCommitteeCaster(leader)) return true;
                var vaultUid = FrostSigningAuthorization.VaultOf(vault);
                var rows = VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb();
                if (rows == null) return null;
                return rows.Exists(r => r.RequestorAddress == leader && r.SmartContractUID == vaultUid && !r.IsCompleted);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not read whether {leader} may lead a signing for {vault}: {ex.Message}", "FrostSigningPreAuth.MayLead");
                return null;
            }
        }

        private static bool TryRead(string reading)
        {
            lock (_reading) return _reading.Add(reading);
        }

        /// <summary>A refusal, counted with <paramref name="source"/> as a signature that did not verify unless it already was.</summary>
        private static Outcome Refused(FrostSignatureChecks.Source source, int status, string message, bool counted = false)
        {
            if (!counted) FrostSignatureChecks.TryReserve(source);
            return new Outcome(status, message, null);
        }

        /// <summary>Tests only.</summary>
        internal static void ForgetReading() { lock (_reading) _reading.Clear(); }
    }
}
