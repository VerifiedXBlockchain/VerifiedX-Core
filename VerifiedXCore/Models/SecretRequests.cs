using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using VerifiedXCore.Bitcoin;

namespace VerifiedXCore.Models
{
    // The bodies of the wallet API's routes that take a password, private key, recovery phrase or restore code. A web address
    // ends up in proxy logs, browser history and monitoring, so none of these may be part of one (SecretRouteTests).

    public class PasswordRequest
    {
        [MinLength(1, ErrorMessage = "Password is required.")]
        public string Password { get; set; } = null!;
    }

    public class RestoreHDWalletRequest
    {
        [Required(ErrorMessage = "Mnemonic is required.")]
        public string Mnemonic { get; set; } = null!;
        /// <summary>Restore the wallet earlier versions made from a phrase with extra spaces instead of the phrase's real
        /// wallet (the other one's used addresses are imported either way).</summary>
        public bool ExactSpacing { get; set; }
    }

    public class ImportPrivateKeyRequest
    {
        [Required(ErrorMessage = "PrivateKey is required.")]
        public string PrivateKey { get; set; } = null!;
        /// <summary>Look through the chain for the address's transactions.</summary>
        public bool Scan { get; set; }
        /// <summary>VX-11: force the pre-fix derivation (for a key imported into an older wallet whose address has no
        /// on-chain history yet). A legacy address WITH history is restored automatically.</summary>
        public bool Legacy { get; set; }
    }

    public class SignWithPrivateKeyRequest
    {
        [Required(ErrorMessage = "PrivateKey is required.")]
        public string PrivateKey { get; set; } = null!;
        public string Message { get; set; } = null!;
        /// <summary>VX-11: sign as the address the pre-fix derivation gives.</summary>
        public bool Legacy { get; set; }
    }

    public class ImportBitcoinKeyRequest
    {
        /// <summary>The key in hex or as a WIF.</summary>
        [Required(ErrorMessage = "PrivateKey is required.")]
        public string PrivateKey { get; set; } = null!;
        [JsonConverter(typeof(JsonStringEnumConverter))]
        [EnumDataType(typeof(Bitcoin.Bitcoin.BitcoinAddressFormat), ErrorMessage = "AddressFormat is not known.")]
        public Bitcoin.Bitcoin.BitcoinAddressFormat AddressFormat { get; set; } = Bitcoin.Bitcoin.BitcoinAddressFormat.Segwit;
    }

    public class RestoreCodeRequest
    {
        [Required(ErrorMessage = "RestoreCode is required.")]
        public string RestoreCode { get; set; } = null!;
    }

    /// <summary>A reserve account and its password.</summary>
    public class ReserveAccountRequest : PasswordRequest
    {
        [Required(ErrorMessage = "Address is required.")]
        public string Address { get; set; } = null!;
    }

    public class ReserveNFTAssetsRequest : ReserveAccountRequest
    {
        [Required(ErrorMessage = "SmartContractUID is required.")]
        public string SmartContractUID { get; set; } = null!;
    }

    public class CallBackReserveTxRequest : PasswordRequest
    {
        /// <summary>The transaction to call back.</summary>
        [Required(ErrorMessage = "Hash is required.")]
        public string Hash { get; set; } = null!;
    }

    public class RecoverReserveAccountRequest : ReserveAccountRequest
    {
        [Required(ErrorMessage = "RestoreCode is required.")]
        public string RestoreCode { get; set; } = null!;
        /// <summary>Optional: contract ids of the reserve's tokens to bring first when the recovery address is full, separated by commas.</summary>
        public string? Take { get; set; }
        /// <summary>Optional: contract ids of the recovery address's tokens that may go onto the reserve in their place, separated by commas.</summary>
        public string? Leave { get; set; }
    }

    public class UnlockReserveAccountRequest : ReserveAccountRequest
    {
        public int UnlockTime { get; set; }
    }

    public class ProveOwnershipRequest
    {
        [Required(ErrorMessage = "SmartContractUID is required.")]
        public string SmartContractUID { get; set; } = null!;
        /// <summary>The owner's password when a reserve account owns the contract.</summary>
        public string? Password { get; set; }
    }
}
