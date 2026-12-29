using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;

namespace VerifiedXCore.Models
{
    /// <summary>
    /// Wave 3 (split-brain root fix): height-anchored, hash-chained, majority-signed record of
    /// caster-set membership. Record N is valid only when it extends record N-1 (seq + PrevRecordHash)
    /// and carries signatures from a majority of record N-1's caster set — so any single valid
    /// response is cryptographically trustworthy and disjoint local quorums cannot form.
    /// Record 0 (genesis) is minted by the seeds at the coordinated restart's bootstrap
    /// agreement (EffectiveFromHeight = agreed height + GenesisBoundaryMargin, kept ahead of the
    /// production that resumes during minting) and must carry ≥2 signatures from
    /// the hardcoded seed allowlist — the same trust root as the bootstrap agreement itself.
    /// </summary>
    // Checked by its hash chain and signatures, never by the web layer: an ordinary record has no election hash and an
    // election record no changed address, and inferred [Required] fields refused both with a 400 before the route ran.
    [ValidateNever]
    public class CasterMembershipRecord
    {
        /// <summary>LiteDB id; strictly increasing, no gaps. Genesis = 0.</summary>
        public long RecordSeq { get; set; }

        /// <summary>The record governs blocks/rounds with Height >= this.</summary>
        public long EffectiveFromHeight { get; set; }

        /// <summary>The caster set, sorted by Address ordinal ascending.</summary>
        public List<CasterInfo> Casters { get; set; } = new();

        /// <summary>RecordHash of record N-1; "GENESIS" for seq 0.</summary>
        public string PrevRecordHash { get; set; } = "";

        /// <summary>SHA256 hex (lowercase) of the canonical FormatCasterMembershipV1 payload.</summary>
        public string RecordHash { get; set; } = "";

        /// <summary>Genesis | Promotion | Demotion | Departure | BootstrapReset | EmergencyElection | ScheduledRotation | MaintenanceHold</summary>
        public string ChangeType { get; set; } = "";

        /// <summary>The address added or removed by this rotation ("" for genesis).</summary>
        public string ChangedAddress { get; set; } = "";

        /// <summary>Signatures over the canonical payload from members of the PREVIOUS record's set
        /// (for an election or a rotation: from the electorate, see <see cref="Services.VreeElection"/>).
        /// An election carries two thirds of the electorate's, so the list is bounded by the validator set, not by the
        /// committee: with more than 96 electors a ratified election was refused as a request body.</summary>
        [VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.Validators)]
        public List<RecordSignature> Signatures { get; set; } = new();

        // The fields below are read, and covered by the hash, only for the ChangeTypes of VreeElection.

        /// <summary>The block the election is bound to (replay binding only; it never feeds the ranking).</summary>
        public string EpochHash { get; set; } = "";
        /// <summary>The election rung this record installs.</summary>
        public int Rung { get; set; }
        /// <summary>The signature scheme of the record's signatures.</summary>
        public int SchemeVersion { get; set; }
        /// <summary>EmergencyElection: the height its term ends (0 for every other record).</summary>
        public long LapseHeight { get; set; }
        /// <summary>MaintenanceHold: how long the hold lasts, in seconds (0 for every other record).</summary>
        public long HoldSeconds { get; set; }
        /// <summary>An election rung of scheme 2: the ranked electors it passes over because its electors found them
        /// unreachable, in rank order (empty for rung 0). Covered by the hash from scheme 2 only.</summary>
        [VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.Validators)]
        [System.Text.Json.Serialization.JsonConverter(typeof(VerifiedXCore.Utilities.PeerReplyLimits.RecordReplacedList))]
        public List<string> Replaced { get; set; } = new();

        /// <summary>After the separator and record checks, keep only the election fields
        /// signed by this record. A hold also signs its epoch. The first scheme has
        /// no replacement list unless the record uses the V2 election text.</summary>
        internal void KeepSignedElectionFields()
        {
            if (!SignsEpochHash()) EpochHash = "";
            if (!SignsReplaced() && Replaced is not { Count: 0 }) Replaced = new();
        }

        /// <summary>Whether this record's hash covers its <see cref="EpochHash"/>.</summary>
        internal bool SignsEpochHash() => Services.VreeElection.IsVreeRecord(this);

        /// <summary>Whether this record's hash covers its <see cref="Replaced"/>.</summary>
        internal bool SignsReplaced() => Services.VreeElection.IsVreeRecord(this)
            && (SchemeVersion >= Services.VreeElection.SchemeVersionV2 || Services.ElectionTextV2.AppliesTo(this));
    }

    /// <summary>One rotation signature: signer must be a member of the previous record's caster set.</summary>
    public class RecordSignature
    {
        public string SignerAddress { get; set; } = "";
        public string Signature { get; set; } = "";
    }

    /// <summary>Wave 3: request body for SignMembershipRecord (candidate record awaiting signatures).</summary>
    public class MembershipSignRequest
    {
        public CasterMembershipRecord? Candidate { get; set; }
        public string ProposerAddress { get; set; } = "";
    }

    /// <summary>Wave 3: response payload of GetMembershipRecord — the head seq plus requested records.</summary>
    public class MembershipRecordResponse
    {
        public long HeadSeq { get; set; } = -1;
        /// <summary>Asked from before the genesis record, the whole history.</summary>
        [VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.RecordHistory)]
        public List<CasterMembershipRecord> Records { get; set; } = new();
    }
}
