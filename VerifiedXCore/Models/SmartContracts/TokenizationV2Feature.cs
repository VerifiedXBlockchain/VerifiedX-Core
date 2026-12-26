using System.Collections.Generic;

namespace VerifiedXCore.Models.SmartContracts
{
    public class TokenizationV2Feature
    {
        internal TokenizationV2Feature WithViewTexts(string? proof, List<string>? snapshot)
        {
            var copy = (TokenizationV2Feature)MemberwiseClone();
            copy.DKGProof = proof!;
            copy.ValidatorAddressesSnapshot = snapshot!;
            return copy;
        }

        #region Basic Info
        public string AssetName { get; set; }
        public string AssetTicker { get; set; }
        public string DepositAddress { get; set; }  // FROST-generated BTC Taproot address (bc1p...)
        public int Version { get; set; } = 2;
        #endregion

        #region FROST Data
        public List<string> ValidatorAddressesSnapshot { get; set; }
        public string FrostGroupPublicKey { get; set; }  // Aggregated FROST group public key
        public int RequiredThreshold { get; set; }
        #endregion

        #region DKG Proof
        public string DKGProof { get; set; }  // Distributed Key Generation completion proof
        public long ProofBlockHeight { get; set; }
        public string CeremonyId { get; set; }  // MPC ceremony ID used during DKG (key packages stored under this ID)
        #endregion

        #region Visual
        public string? ImageBase { get; set; }
        #endregion

        #region S3C (Self-Custodial Smart Contracts)
        // True if minted against a private S3C validator pool. Default false → backward
        // compatible. Drives the vBTC.b bridge block (§6) and wallet/explorer disclosure (§1).
        public bool IsS3C { get; set; }
        // Only populated on a public companion contract, pointing at the S3C contract it
        // bridges for (§5). Null on S3C contracts and ordinary public contracts. UX/provenance
        // metadata only — no consensus meaning.
        public string? LinkedContractUID { get; set; }
        #endregion
    }
}
