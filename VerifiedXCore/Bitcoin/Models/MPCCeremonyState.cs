using System;
using System.Collections.Generic;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// Tracks the state of an MPC (FROST DKG) ceremony for generating deposit addresses
    /// </summary>
    public class MPCCeremonyState
    {
        /// <summary>
        /// Unique identifier for this ceremony
        /// </summary>
        public string CeremonyId { get; set; }

        /// <summary>
        /// Current status of the ceremony
        /// </summary>
        public CeremonyStatus Status { get; set; }

        /// <summary>
        /// Owner address requesting the ceremony
        /// </summary>
        public string OwnerAddress { get; set; }

        /// <summary>
        /// Generated Bitcoin Taproot deposit address (result)
        /// </summary>
        public string? DepositAddress { get; set; }

        /// <summary>
        /// FROST group public key (result)
        /// </summary>
        public string? FrostGroupPublicKey { get; set; }

        /// <summary>
        /// DKG completion proof (result)
        /// </summary>
        public string? DKGProof { get; set; }

        /// <summary>
        /// Snapshot of validator addresses participating in ceremony
        /// </summary>
        public List<string> ValidatorSnapshot { get; set; }

        /// <summary>
        /// The contract UID the validators attested and stored their key packages under. It is the ceremony id unless
        /// the ceremony was rerun after dropping failing participants (each attempt has its own UID); the contract must be
        /// created with this UID. Null until the ceremony completes.
        /// </summary>
        public string? ContractUID { get; set; }

        /// <summary>
        /// Validators dropped from the ceremony after causing an attempt to fail (address -> reason).
        /// </summary>
        public Dictionary<string, string>? ExcludedValidators { get; set; }

        /// <summary>
        /// The contract UID to create the contract with: the attested one when the ceremony recorded it, else the ceremony
        /// id (ceremonies from before reruns existed).
        /// </summary>
        public string EffectiveContractUID => !string.IsNullOrEmpty(ContractUID) ? ContractUID! : CeremonyId;

        /// <summary>
        /// Required threshold for signing (percentage)
        /// </summary>
        public int RequiredThreshold { get; set; }

        /// <summary>
        /// Block height when DKG proof was generated
        /// </summary>
        public long ProofBlockHeight { get; set; }

        /// <summary>
        /// When the ceremony was initiated
        /// </summary>
        public long InitiatedTimestamp { get; set; }

        /// <summary>
        /// When the ceremony completed (or failed)
        /// </summary>
        public long? CompletedTimestamp { get; set; }

        /// <summary>
        /// When the ceremony last went on (an attempt began or a round moved), by this node's clock. Its time limits count
        /// from this, not from <see cref="InitiatedTimestamp"/>: a ceremony that drops failing validators and runs again may
        /// take longer than any one limit while still going on.
        /// </summary>
        public long? LastProgressTimestamp { get; set; }

        /// <summary>When the ceremony last went on: its last progress, or its start if it has made none.</summary>
        public long LastActiveAt() => Math.Max(InitiatedTimestamp, LastProgressTimestamp ?? 0);

        /// <summary>
        /// Error message if ceremony failed
        /// </summary>
        public string? ErrorMessage { get; set; }

        /// <summary>The priority fee its owner chose, in VFX, when more than the usual one (DkgPriorityFee); null for the usual one.</summary>
        public decimal? PriorityFee { get; set; }

        /// <summary>
        /// For a ceremony that failed because validators it needs had every place taken: the priority fee that would have won it places there
        /// (FrostDkgRun.PriorityFeeThatWins). Nothing pays it unless the owner begins again with it.
        /// </summary>
        public decimal? PriorityFeeThatWins { get; set; }

        /// <summary>
        /// Current round of DKG ceremony (1, 2, or 3)
        /// </summary>
        public int CurrentRound { get; set; }

        /// <summary>
        /// Progress percentage (0-100)
        /// </summary>
        public int ProgressPercentage { get; set; }

        /// <summary>
        /// Additional metadata about ceremony progress
        /// </summary>
        public Dictionary<string, object> Metadata { get; set; }

        /// <summary>
        /// Whether this ceremony is being coordinated by a remote validator (wallet node delegation)
        /// </summary>
        public bool IsRemote { get; set; }

        /// <summary>
        /// IP address of the validator coordinating the remote ceremony
        /// </summary>
        public string? RemoteValidatorIP { get; set; }

        /// <summary>
        /// Ceremony ID on the remote validator (may differ from local CeremonyId)
        /// </summary>
        public string? RemoteCeremonyId { get; set; }

        /// <summary>
        /// S3C: whether this ceremony routes to the private S3C validator pool (set at
        /// creation from Globals.UseS3C; companion creation forces false). Drives executor
        /// pool selection in ExecuteMPCCeremonyLocally. Default false → public pool.
        /// </summary>
        public bool IsS3C { get; set; }

        /// <summary>It waits its turn beside the other creations this node runs (FrostMPCService.TurnToCreate), and has asked no validator yet.</summary>
        public bool WaitsItsTurn { get; set; }

        public MPCCeremonyState()
        {
            ValidatorSnapshot = new List<string>();
            Metadata = new Dictionary<string, object>();
            Status = CeremonyStatus.Initiated;
            ProgressPercentage = 0;
            CurrentRound = 0;
            IsRemote = false;
        }
    }

    /// <summary>
    /// Status of MPC ceremony
    /// </summary>
    public enum CeremonyStatus
    {
        /// <summary>
        /// Ceremony has been created and is waiting to start
        /// </summary>
        Initiated,

        /// <summary>
        /// Validating active validators
        /// </summary>
        ValidatingValidators,

        /// <summary>
        /// DKG Round 1: Commitment Phase in progress
        /// </summary>
        Round1InProgress,

        /// <summary>
        /// DKG Round 1 completed successfully
        /// </summary>
        Round1Complete,

        /// <summary>
        /// DKG Round 2: Share Distribution Phase in progress
        /// </summary>
        Round2InProgress,

        /// <summary>
        /// DKG Round 2 completed successfully
        /// </summary>
        Round2Complete,

        /// <summary>
        /// DKG Round 3: Verification Phase in progress
        /// </summary>
        Round3InProgress,

        /// <summary>
        /// DKG Round 3 completed successfully
        /// </summary>
        Round3Complete,

        /// <summary>
        /// Aggregating group public key
        /// </summary>
        AggregatingPublicKey,

        /// <summary>
        /// Generating DKG proof
        /// </summary>
        GeneratingProof,

        /// <summary>
        /// Ceremony completed successfully
        /// </summary>
        Completed,

        /// <summary>
        /// Ceremony failed
        /// </summary>
        Failed,

        /// <summary>
        /// Ceremony timed out
        /// </summary>
        TimedOut
    }
}
