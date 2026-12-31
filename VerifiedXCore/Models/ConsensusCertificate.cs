namespace VerifiedXCore.Models
{
    /// <summary>
    /// Caster quorum attestation bundle (embedded on Block; excluded from block hash — CONSENSUS_DECENTRALIZATION_PLAN).
    /// </summary>
    public class ConsensusCertificate
    {
        public long BlockHeight { get; set; }
        public string BlockHash { get; set; } = string.Empty;
        public string WinnerAddress { get; set; } = string.Empty;
        public string PrevHash { get; set; } = string.Empty;
        public List<CasterAttestation> Attestations { get; set; } = new List<CasterAttestation>();

        internal ConsensusCertificate CopyForCheck()
        {
            var copy = (ConsensusCertificate)MemberwiseClone();
            if (copy.Attestations is { } entries) copy.Attestations = entries.ConvertAll(a => a?.CopyForCheck()!);
            return copy;
        }
    }

    public class CasterAttestation
    {
        internal CasterAttestation CopyForCheck() => (CasterAttestation)MemberwiseClone();

        public string CasterAddress { get; set; } = string.Empty;
        public string Signature { get; set; } = string.Empty;
        public long Timestamp { get; set; }
        /// <summary>
        /// From Globals.SlashableMessageV2Height: the exact V2 text signed (Services.AttestationV2). Verifiers read it and never
        /// rebuild it; an entry without it counts for nothing there. Absent below that height.
        /// </summary>
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        [VerifiedXCore.Utilities.JsonBound(Bytes = 1024)] public string? Text { get; set; }
        /// <summary>The witnesses carried with a text that names blocks given up at the height. Absent when there are none.</summary>
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public List<AttestationWitness>? Proof { get; set; }
    }
}
