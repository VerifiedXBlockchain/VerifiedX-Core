namespace VerifiedXCore.Bitcoin.FROST.Models
{
    /// <summary>
    /// Why a FROST signing ceremony failed. Before this enum existed, every failure cause collapsed
    /// into a null result and surfaced as the same generic "FROST signing failed for input N"
    /// string, making production incidents undiagnosable from the caller side.
    /// </summary>
    public enum FrostCeremonyFailureCode
    {
        None = 0,
        /// <summary>Validators actively rejected /frost/sign/start (409 dedup, 403 bad leader signature, etc.).</summary>
        StartRejectedByValidators,
        /// <summary>Not enough validators responded to /frost/sign/start (unreachable / timeouts).</summary>
        StartInsufficientResponses,
        /// <summary>Round 1 collected fewer nonce commitments than the required threshold.</summary>
        Round1InsufficientNonces,
        /// <summary>Round 2 collected fewer signature shares than the required threshold.</summary>
        Round2InsufficientShares,
        /// <summary>Coordinator could not resolve the FROST group pubkey package via any lookup tier.</summary>
        PubkeyPackageNotFound,
        /// <summary>The FROST native library rejected the share aggregation.</summary>
        NativeAggregationFailed,
        /// <summary>The aggregated signature was not a 64-byte Schnorr signature.</summary>
        InvalidSignatureLength,
        /// <summary>The transaction rebuilt at execute time no longer matches what was prepared/pre-signed.</summary>
        InputCountMismatch,
        /// <summary>Unhandled exception in the coordinator.</summary>
        CoordinatorException,
        /// <summary>This node's FROST library has not passed its startup check: it coordinates nothing (retryable after a restart).</summary>
        LibraryUnavailable,
        /// <summary>
        /// Holders gave a Round 1 commitment and no Round 2 share. Every share is made over the whole commitment set, so
        /// the set can never be aggregated; a new session without them can (<see cref="FrostCeremonyOutcome.Withholders"/>).
        /// </summary>
        Round2SharesWithheld,
        /// <summary>
        /// Holders gave Round 2 shares that do not verify against their verifying shares, so the set cannot be
        /// aggregated; a new session without them can (<see cref="FrostCeremonyOutcome.InvalidShareHolders"/>).
        /// </summary>
        Round2InvalidShares
    }

    /// <summary>
    /// One validator's failure detail during a ceremony phase.
    /// </summary>
    public class FrostValidatorFailure
    {
        public string ValidatorAddress { get; set; } = "";
        public int HttpStatus { get; set; }
        public string Message { get; set; } = "";
    }

    /// <summary>
    /// Result of CoordinateSigningCeremony. Replaces the old nullable FrostSigningResult return so
    /// each distinct failure cause carries a code, the session id, response counts and per-validator
    /// rejection reasons end-to-end (logs, API responses, explorer).
    /// </summary>
    public class FrostCeremonyOutcome
    {
        /// <summary>Non-null on success.</summary>
        public FrostSigningResult? Result { get; set; }
        public FrostCeremonyFailureCode FailureCode { get; set; } = FrostCeremonyFailureCode.None;
        public string SessionId { get; set; } = "";
        public int InputIndex { get; set; }
        /// <summary>Validators that responded/produced data in the failing phase.</summary>
        public int Responded { get; set; }
        /// <summary>Threshold count required in the failing phase.</summary>
        public int Required { get; set; }
        /// <summary>Total validators contacted.</summary>
        public int Total { get; set; }
        public List<FrostValidatorFailure> ValidatorFailures { get; set; } = new();
        public string Detail { get; set; } = "";
        /// <summary>On <see cref="FrostCeremonyFailureCode.Round2SharesWithheld"/>: who committed in Round 1 and gave no share.</summary>
        public List<string> Withholders { get; set; } = new();
        /// <summary>Those of <see cref="Withholders"/> that said they cannot give a share just now (HTTP 503): their record of it could not be written, say.</summary>
        public List<string> UnavailableHolders { get; set; } = new();

        /// <summary>
        /// Holders that were asked and had not answered when the ceremony went on without them (its start, or its
        /// Round 1). Not an accusation: the leader leaves them out of the inputs it signs next.
        /// </summary>
        public List<string> SlowHolders { get; set; } = new();
        /// <summary>
        /// Holders that answered a phase in time but late (PeerAsk's measure, and the same for Round 2's own wait). A run
        /// leaves out one late on two of its inputs (<see cref="SlowHolders"/>'s way, never below the key's threshold), and
        /// its leader the next time too.
        /// </summary>
        public List<string> LateHolders { get; set; } = new();
        /// <summary>
        /// Holders that answered Round 1 with something that is not a commitment in the library's form (RFC 9591 section
        /// 5.2: no signer could use it). Left out of the set and named; the leader leaves them out of what it signs next.
        /// </summary>
        public List<string> UnreadableCommitmentHolders { get; set; } = new();
        /// <summary>On <see cref="FrostCeremonyFailureCode.Round2InvalidShares"/>: who gave a share that does not verify.</summary>
        public List<string> InvalidShareHolders { get; set; } = new();

        public bool Success => Result != null;

        /// <summary>
        /// True for failure modes that are expected to clear on their own (unreachable validators,
        /// timing) — callers must NOT take punitive action (e.g. contract blacklisting) on these.
        /// </summary>
        public bool IsRetryable => FailureCode == FrostCeremonyFailureCode.StartInsufficientResponses
            || FailureCode == FrostCeremonyFailureCode.StartRejectedByValidators
            || FailureCode == FrostCeremonyFailureCode.Round1InsufficientNonces
            || FailureCode == FrostCeremonyFailureCode.Round2InsufficientShares
            || FailureCode == FrostCeremonyFailureCode.LibraryUnavailable
            || FailureCode == FrostCeremonyFailureCode.InputCountMismatch
            // A holder that withholds its share says nothing about the contract: blacklisting it for a day let one holder
            // hold up every exit drawing on it.
            || FailureCode == FrostCeremonyFailureCode.Round2SharesWithheld
            // Nor does a holder that gives a share that does not verify: it is named and left out, as a withholder is.
            || FailureCode == FrostCeremonyFailureCode.Round2InvalidShares;

        /// <summary>
        /// Compact operator-facing description: code, detail, session and response counts.
        /// </summary>
        public string Describe()
        {
            var counts = Total > 0 ? $", validators={Responded}/{Required}/{Total}" : "";
            var rejections = ValidatorFailures.Count > 0
                ? $", rejections=[{string.Join("; ", ValidatorFailures.Select(f => $"{f.ValidatorAddress}:HTTP {f.HttpStatus} {f.Message}"))}]"
                : "";
            var detail = !string.IsNullOrEmpty(Detail) ? $" — {Detail}" : "";
            return $"{FailureCode}{detail} (session={SessionId}{counts}){rejections}";
        }

        public static FrostCeremonyOutcome Ok(FrostSigningResult result, string sessionId, int inputIndex = 0)
        {
            return new FrostCeremonyOutcome { Result = result, SessionId = sessionId, InputIndex = inputIndex };
        }

        public static FrostCeremonyOutcome Fail(FrostCeremonyFailureCode code, string sessionId, string detail,
            int responded = 0, int required = 0, int total = 0, List<FrostValidatorFailure>? validatorFailures = null, int inputIndex = 0)
        {
            return new FrostCeremonyOutcome
            {
                FailureCode = code,
                SessionId = sessionId,
                Detail = detail,
                Responded = responded,
                Required = required,
                Total = total,
                ValidatorFailures = validatorFailures ?? new List<FrostValidatorFailure>(),
                InputIndex = inputIndex
            };
        }
    }
}
