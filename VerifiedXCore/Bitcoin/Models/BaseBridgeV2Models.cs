using VerifiedXCore;

namespace VerifiedXCore.Bitcoin.Models
{
    public class MintAttestationState
    {
        public string LockId { get; set; } = string.Empty;
        public string SmartContractUID { get; set; } = string.Empty;
        public string EvmDestination { get; set; } = string.Empty;
        public long AmountSats { get; set; }
        public long Nonce { get; set; }
        public long ChainId { get; set; }
        public string ContractAddress { get; set; } = string.Empty;
        public Dictionary<string, string> ValidatorSignatures { get; set; } = new();
        public int RequiredSignatures { get; set; }
        /// <summary>
        /// Whether the signatures collected meet both of the contract's thresholds, its validators' and its casters':
        /// what <see cref="Status"/> "Ready" says. A count of signatures against one threshold does not.
        /// </summary>
        public bool IsReady => string.Equals(Status, "Ready", StringComparison.Ordinal);
        public long CreatedAt { get; set; }
        public string Status { get; set; } = "Pending";
    }

    public class MintAttestationRequest
    {
        public string LockId { get; set; } = string.Empty;
        public string EvmDestination { get; set; } = string.Empty;
        public long AmountSats { get; set; }
        public long Nonce { get; set; }
        public long ChainId { get; set; }
        public string ContractAddress { get; set; } = string.Empty;
        public string SmartContractUID { get; set; } = string.Empty;
        /// <summary>The contract's MESSAGE_VERSION(): 4 for an EIP-712 mint; 0 (not sent) or 3 for the deployed V3's packed hash; 6 for V6.</summary>
        public int MessageVersion { get; set; }
        /// <summary>V6: the VFX block the lock was mined in (height and hash), which the mint names and every signer checks.</summary>
        public long VfxHeight { get; set; }
        public string VfxBlockHash { get; set; } = string.Empty;
    }

    /// <summary>A request to sign the vBTCb contract's Refund(to, amount, burnId) for a refund VFX recorded (VBTCBridgeRefundState).</summary>
    public class RefundAttestationRequest
    {
        /// <summary>The refund's id exactly as recorded: the contract refunds once by these bytes.</summary>
        public string RefundId { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
        public long AmountSats { get; set; }
        public long ChainId { get; set; }
        public string ContractAddress { get; set; } = string.Empty;
        /// <summary>The contract's MESSAGE_VERSION(): only 4 (EIP-712) has a refund.</summary>
        public int MessageVersion { get; set; }
    }

    public class ValidatorUpdateSigningRequest
    {
        public string UpdateType { get; set; } = string.Empty;
        public List<string> BaseAddresses { get; set; } = new();
        public string ValidatorAddress { get; set; } = string.Empty;
        public long VfxBlockHeight { get; set; }
        public long AdminNonce { get; set; }
        public long ChainId { get; set; }
        public string ContractAddress { get; set; } = string.Empty;
        public CasterEndorsement? CasterEndorsement { get; set; }
    }

    public class CasterEndorsement
    {
        public string UpdateType { get; set; } = string.Empty;
        public List<string> BaseAddresses { get; set; } = new();
        public long VfxBlockHeight { get; set; }
        public long Timestamp { get; set; }
        public Dictionary<string, string> CasterSignatures { get; set; } = new();

        public int RequiredCasterSignatures => Math.Max(2, Globals.ActiveCasterCount / 2 + 1);

        public bool IsFresh(long nowUnix)
        {
            return CasterSignatures.Count >= RequiredCasterSignatures && nowUnix - Timestamp < 600;
        }
    }

    public class BurnAlert
    {
        public string BaseBurnTxHash { get; set; } = string.Empty;
        public string BurnType { get; set; } = "";
        public string BurnerAddress { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public string Destination { get; set; } = string.Empty;
        public long DetectedAtBaseBlock { get; set; }
        public string DetectedByCasterId { get; set; } = string.Empty;
        public long Timestamp { get; set; }
        public string Signature { get; set; } = string.Empty;
    }

    public class BurnExitProposal
    {
        public string BaseBurnTxHash { get; set; } = string.Empty;
        public string BurnType { get; set; } = "";
        public string ProposedHandler { get; set; } = string.Empty;
        public long Timestamp { get; set; }
        public string Signature { get; set; } = string.Empty;
    }

    public class BurnExitConfirmation
    {
        public string BaseBurnTxHash { get; set; } = string.Empty;
        public string AgreedHandler { get; set; } = string.Empty;
        public string ConfirmerAddress { get; set; } = string.Empty;
        public long Timestamp { get; set; }
        public string Signature { get; set; } = string.Empty;
    }

    public class BurnExitConsensusResult
    {
        public bool Success { get; set; }
        public string AgreedHandler { get; set; } = string.Empty;
        public Dictionary<string, string> ConfirmationSignatures { get; set; } = new();
        public bool IsThisNodeTheHandler { get; set; }
        public string? Error { get; set; }
    }

    public class CasterConsensusVote
    {
        public string CasterAddress { get; set; } = string.Empty;
        public string BaseBurnTxHash { get; set; } = string.Empty;
        public string BurnType { get; set; } = "";
        public long Timestamp { get; set; }
        public string Signature { get; set; } = string.Empty;
        /// <summary>The handler this caster agreed to in the round, as its confirmation names it.</summary>
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public string? AgreedHandler { get; set; }
        /// <summary>
        /// This caster's signature over BridgeCasterConsensus.BuildConfirmationHandlerMessage for the burn, itself, the
        /// agreed handler and the vote's timestamp (the confirmation's handler signature).
        /// </summary>
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public string? HandlerSignature { get; set; }
    }
}
