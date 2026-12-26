using Nethereum.Web3;
using Nethereum.Web3.Accounts;
using Nethereum.Contracts;
using Nethereum.ABI.FunctionEncoding.Attributes;
using Nethereum.Hex.HexTypes;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Utilities;
using System.Net.Http;
using System.Numerics;
using System.Text;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Base bridge service for VBTCb (multi-sig mint on Base).
    /// Validators sign attestations; users submit proofs to the contract. No relay key needed.
    /// Configuration is loaded from config.txt via Config.ProcessConfig().
    /// </summary>
    public static class BaseBridgeService
    {
        // ── Configuration (set from config.txt via ProcessConfig) ──
        public static string BaseRpcUrl { get; set; } = "https://mainnet.base.org";
        public static string BaseRpcUrl2 { get; set; } = "";
        public static string BaseRpcUrl3 { get; set; } = "";

        /// <summary>
        /// Which of the three provider settings config.txt left out (Config.ProcessConfig). <see cref="LoadConfig"/> fills
        /// those from the network's default providers; a setting the operator wrote is not touched. All false until a
        /// configuration has been read.
        /// </summary>
        internal static bool[] ProvidersLeftOut { get; set; } = new bool[3];

        /// <summary>The vBTC.b contract of each network: mainnet, the public testnet, and a custom testnet (devnet).</summary>
        internal const string MainnetContract = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
        internal const string TestnetContract = "0xF683163F8B1f7EC5bE070D9ad949C252Fb9ADfBc";
        internal const string DevnetContract = "0xcb19DFF4Fa8B0B02D5551B2DB801f8814b976D0D";

        /// <summary>
        /// Every address Core itself has written into a new config.txt on a test network. A test network's contract was replaced several times,
        /// and a devnet node's file is written before the network's name is in it. So on a test network one of these is not the operator's choice.
        /// Each is written out here, the present ones too, so that it stays when the constant above names another.
        /// </summary>
        private static readonly HashSet<string> WrittenOnTestNetworks = new(StringComparer.OrdinalIgnoreCase)
        {
            "0xF683163F8B1f7EC5bE070D9ad949C252Fb9ADfBc", "0xcb19DFF4Fa8B0B02D5551B2DB801f8814b976D0D",
            "0x0000000000000000000000000000000000000000", "0xd2bB4BdA89A23c63eaaD464F15658845a2114Ffa",
            "0x1154DDB476A38c01A389E1324121E15Df6703D19", "0x3669EE313f9Aa14b9eBb787DfdB0E97Ca67A0510",
            "0x08f21A694e3Bd1daBC3Ba26Ef8177A410Be6f562", "0x9B067738b2Dd3ECC9A315ACf6a1701196888eE19",
            "0x19e41519CE1Dbe9cED703E406B8a6C728D2B7a30", "0x9a922F72d5F3c51690C76eACaeBB25258e71b538",
            "0x4798D1A558052c06e6432115ACF0Ef10C34a8DbC", "0x4AEA219993cF1B0f8a7FC1CEb61242D33689f784",
        };

        /// <summary>This network's: what a new config.txt names, and what <see cref="LoadConfig"/> takes where an older one names none.</summary>
        internal static string DefaultContractAddress => !Globals.IsTestNet ? MainnetContract : Globals.IsCustomTestNet ? DevnetContract : TestnetContract;

        private static string _contractAddress = "";
        /// <summary>VBTCb proxy contract on Base (multi-sig mint). Set via BaseBridgeContract in config.txt.</summary>
        public static string ContractAddress
        {
            get => _contractAddress;
            set
            {
                _contractAddress = value?.Trim() ?? "";
                VerifiedXCore.Globals.VBTCbContractAddress = _contractAddress;
            }
        }

        /// <summary>Alias kept for compatibility with code referencing VBTCbContractAddress.</summary>
        public static string VBTCbContractAddress
        {
            get => ContractAddress;
            set => ContractAddress = value;
        }

        public static int BaseChainId { get; set; } = 8453; // default until LoadConfig

        /// <summary>RPC + contract configured.</summary>
        public static bool IsEnabled => IsBridgeConfigured && !string.IsNullOrWhiteSpace(BaseRpcUrl);

        /// <summary>True when VBTCb contract is configured.</summary>
        public static bool IsBridgeConfigured => !string.IsNullOrWhiteSpace(ContractAddress);
        /// <summary>RPC + contract — can read vBTC.b balances.</summary>
        public static bool CanReadVbtcToken =>
            IsBridgeConfigured && !string.IsNullOrWhiteSpace(BaseRpcUrl);
        /// <summary>RPC available — can read native ETH balance on Base.</summary>
        public static bool CanReadEth => !string.IsNullOrWhiteSpace(BaseRpcUrl);

        /// <summary>Human-readable Base network name (follows Globals.IsTestNet).</summary>
        public static string BaseNetworkDisplayName => VerifiedXCore.Globals.IsTestNet ? "Base Sepolia" : "Base Mainnet";

        // ── Full VBTCb contract ABI (V5, deploy/contracts/legacy/vBTCbV5.sol; the Hardhat tests check it equals the compiled one) ──
        public const string CONTRACT_ABI = @"[{""inputs"":[],""stateMutability"":""nonpayable"",""type"":""constructor""},{""inputs"":[{""internalType"":""address"",""name"":""target"",""type"":""address""}],""name"":""AddressEmptyCode"",""type"":""error""},{""inputs"":[],""name"":""AlreadyACaster"",""type"":""error""},{""inputs"":[],""name"":""AlreadyAValidator"",""type"":""error""},{""inputs"":[],""name"":""BelowSmallestExit"",""type"":""error""},{""inputs"":[],""name"":""BurnAlreadyRefunded"",""type"":""error""},{""inputs"":[],""name"":""CasterCountOutOfRange"",""type"":""error""},{""inputs"":[],""name"":""CastersBelowMinimum"",""type"":""error""},{""inputs"":[],""name"":""CastersNotSetUp"",""type"":""error""},{""inputs"":[],""name"":""DelayChangeAlreadyPending"",""type"":""error""},{""inputs"":[],""name"":""DelayNotElapsed"",""type"":""error""},{""inputs"":[],""name"":""DelayOutOfRange"",""type"":""error""},{""inputs"":[],""name"":""DuplicateCaster"",""type"":""error""},{""inputs"":[],""name"":""DuplicateInBatch"",""type"":""error""},{""inputs"":[],""name"":""DuplicateValidator"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""implementation"",""type"":""address""}],""name"":""ERC1967InvalidImplementation"",""type"":""error""},{""inputs"":[],""name"":""ERC1967NonPayable"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""spender"",""type"":""address""},{""internalType"":""uint256"",""name"":""allowance"",""type"":""uint256""},{""internalType"":""uint256"",""name"":""needed"",""type"":""uint256""}],""name"":""ERC20InsufficientAllowance"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""sender"",""type"":""address""},{""internalType"":""uint256"",""name"":""balance"",""type"":""uint256""},{""internalType"":""uint256"",""name"":""needed"",""type"":""uint256""}],""name"":""ERC20InsufficientBalance"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""approver"",""type"":""address""}],""name"":""ERC20InvalidApprover"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""receiver"",""type"":""address""}],""name"":""ERC20InvalidReceiver"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""sender"",""type"":""address""}],""name"":""ERC20InvalidSender"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""spender"",""type"":""address""}],""name"":""ERC20InvalidSpender"",""type"":""error""},{""inputs"":[],""name"":""EmptyBatch"",""type"":""error""},{""inputs"":[],""name"":""FailedCall"",""type"":""error""},{""inputs"":[],""name"":""InsufficientSignatures"",""type"":""error""},{""inputs"":[],""name"":""InvalidAddress"",""type"":""error""},{""inputs"":[],""name"":""InvalidBTCAddress"",""type"":""error""},{""inputs"":[],""name"":""InvalidCasterAddress"",""type"":""error""},{""inputs"":[],""name"":""InvalidImplementation"",""type"":""error""},{""inputs"":[],""name"":""InvalidInitialization"",""type"":""error""},{""inputs"":[],""name"":""InvalidRecipient"",""type"":""error""},{""inputs"":[],""name"":""InvalidValidatorAddress"",""type"":""error""},{""inputs"":[],""name"":""LockIdAlreadyUsed"",""type"":""error""},{""inputs"":[],""name"":""MinPayoutAboveAmount"",""type"":""error""},{""inputs"":[],""name"":""NeedAtLeast3Validators"",""type"":""error""},{""inputs"":[],""name"":""NewCasterDidNotSign"",""type"":""error""},{""inputs"":[],""name"":""NewValidatorDidNotSign"",""type"":""error""},{""inputs"":[],""name"":""NoDelayChangePending"",""type"":""error""},{""inputs"":[],""name"":""NoRemovalPending"",""type"":""error""},{""inputs"":[],""name"":""NoUpgradePending"",""type"":""error""},{""inputs"":[],""name"":""NotACaster"",""type"":""error""},{""inputs"":[],""name"":""NotAVFXAddress"",""type"":""error""},{""inputs"":[],""name"":""NotAValidator"",""type"":""error""},{""inputs"":[],""name"":""NotInitializing"",""type"":""error""},{""inputs"":[],""name"":""NothingPending"",""type"":""error""},{""inputs"":[],""name"":""OneSignaturePerNewCaster"",""type"":""error""},{""inputs"":[],""name"":""OneSignaturePerNewValidator"",""type"":""error""},{""inputs"":[],""name"":""OnlyAdditionsUntil3Casters"",""type"":""error""},{""inputs"":[],""name"":""ProposalLapsed"",""type"":""error""},{""inputs"":[],""name"":""ProposedBeforeV5"",""type"":""error""},{""inputs"":[],""name"":""RemovalAlreadyPending"",""type"":""error""},{""inputs"":[],""name"":""TooManyValidators"",""type"":""error""},{""inputs"":[],""name"":""UUPSUnauthorizedCallContext"",""type"":""error""},{""inputs"":[{""internalType"":""bytes32"",""name"":""slot"",""type"":""bytes32""}],""name"":""UUPSUnsupportedProxiableUUID"",""type"":""error""},{""inputs"":[],""name"":""UnknownKinds"",""type"":""error""},{""inputs"":[],""name"":""UpgradeAlreadyPending"",""type"":""error""},{""inputs"":[],""name"":""UseProposeUpgrade"",""type"":""error""},{""inputs"":[],""name"":""VFXDestinationRequired"",""type"":""error""},{""inputs"":[],""name"":""ValidatorsBelowMinimum"",""type"":""error""},{""inputs"":[],""name"":""ZeroAmount"",""type"":""error""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""owner"",""type"":""address""},{""indexed"":true,""internalType"":""address"",""name"":""spender"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""Approval"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""burner"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""indexed"":false,""internalType"":""string"",""name"":""btcDestination"",""type"":""string""},{""indexed"":false,""internalType"":""uint256"",""name"":""chainId"",""type"":""uint256""}],""name"":""BTCExitBurned"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""burner"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""minPayoutSats"",""type"":""uint256""}],""name"":""BTCExitMinPayout"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""to"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""indexed"":false,""internalType"":""string"",""name"":""burnId"",""type"":""string""}],""name"":""BurnRefunded"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address[]"",""name"":""casters"",""type"":""address[]""}],""name"":""CasterAdditionsProposed"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address[]"",""name"":""added"",""type"":""address[]""},{""indexed"":false,""internalType"":""address[]"",""name"":""removed"",""type"":""address[]""},{""indexed"":false,""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""}],""name"":""CastersUpdated"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""newImplementation"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""ContractUpgraded"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""uint64"",""name"":""version"",""type"":""uint64""}],""name"":""Initialized"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""to"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""indexed"":false,""internalType"":""string"",""name"":""lockId"",""type"":""string""},{""indexed"":false,""internalType"":""uint256"",""name"":""nonce"",""type"":""uint256""}],""name"":""MintExecuted"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address"",""name"":""implementation"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""upgradeDelay"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""removals"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""PendingCancelled"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address[]"",""name"":""validators"",""type"":""address[]""},{""indexed"":false,""internalType"":""address[]"",""name"":""casters"",""type"":""address[]""},{""indexed"":false,""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""eta"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""RemovalProposed"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""from"",""type"":""address""},{""indexed"":true,""internalType"":""address"",""name"":""to"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""Transfer"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""uint256"",""name"":""newDelay"",""type"":""uint256""}],""name"":""UpgradeDelayChanged"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""uint256"",""name"":""newDelay"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""eta"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""UpgradeDelayProposed"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""newImplementation"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""eta"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""UpgradeProposed"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""implementation"",""type"":""address""}],""name"":""Upgraded"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address[]"",""name"":""validators"",""type"":""address[]""},{""indexed"":false,""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""}],""name"":""ValidatorBatchAdded"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address[]"",""name"":""validators"",""type"":""address[]""},{""indexed"":false,""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""}],""name"":""ValidatorBatchRemoved"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""burner"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""indexed"":false,""internalType"":""string"",""name"":""vfxDestinationAddress"",""type"":""string""},{""indexed"":false,""internalType"":""uint256"",""name"":""chainId"",""type"":""uint256""}],""name"":""VfxExitBurned"",""type"":""event""},{""inputs"":[],""name"":""DEFAULT_UPGRADE_DELAY"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""DOMAIN_SEPARATOR"",""outputs"":[{""internalType"":""bytes32"",""name"":"""",""type"":""bytes32""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MAX_CASTERS"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MAX_UPGRADE_DELAY"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MAX_VALIDATORS"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MESSAGE_VERSION"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MIN_BTC_EXIT_SATS"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MIN_CASTERS"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MIN_REQUIRED_SIGNATURES"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MIN_VALIDATORS"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""PENDING_REMOVAL"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""PENDING_UPGRADE"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""PENDING_UPGRADE_DELAY"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""PROPOSAL_GRACE_PERIOD"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""UPGRADE_INTERFACE_VERSION"",""outputs"":[{""internalType"":""string"",""name"":"""",""type"":""string""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address[]"",""name"":""newValidators"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""},{""internalType"":""bytes[]"",""name"":""newValidatorSignatures"",""type"":""bytes[]""}],""name"":""addValidatorBatch"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""adminNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""owner"",""type"":""address""},{""internalType"":""address"",""name"":""spender"",""type"":""address""}],""name"":""allowance"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""spender"",""type"":""address""},{""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""approve"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""account"",""type"":""address""}],""name"":""balanceOf"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""btcDestination"",""type"":""string""}],""name"":""burnForBTCExit"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""btcDestination"",""type"":""string""},{""internalType"":""uint256"",""name"":""minPayoutSats"",""type"":""uint256""}],""name"":""burnForBTCExitWithMinPayout"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""vfxDestinationAddress"",""type"":""string""}],""name"":""burnForVfxExit"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""cancelPending"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""kinds"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""cancelPendingKinds"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""casterCount"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""name"":""casterSince"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""decimals"",""outputs"":[{""internalType"":""uint8"",""name"":"""",""type"":""uint8""}],""stateMutability"":""pure"",""type"":""function""},{""inputs"":[],""name"":""executeRemoval"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""executeUpgrade"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""executeUpgradeDelay"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""getAdminNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""getCasters"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""getPendingCasterAdds"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""getPendingCasterRemovals"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""getPendingRemovals"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""getValidators"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""string"",""name"":""name_"",""type"":""string""},{""internalType"":""string"",""name"":""symbol_"",""type"":""string""},{""internalType"":""address[]"",""name"":""initialValidators"",""type"":""address[]""},{""internalType"":""address[]"",""name"":""initialCasters"",""type"":""address[]""}],""name"":""initialize"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""string"",""name"":""burnId"",""type"":""string""}],""name"":""isBurnRefunded"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""name"":""isCaster"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""string"",""name"":""lockId"",""type"":""string""}],""name"":""isLockIdUsed"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""name"":""isValidator"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""to"",""type"":""address""},{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""lockId"",""type"":""string""},{""internalType"":""uint256"",""name"":""nonce"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""mintWithProof"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""name"",""outputs"":[{""internalType"":""string"",""name"":"""",""type"":""string""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingImplementation"",""outputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingRemovalEta"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingRemovalHeight"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingRemovalNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingUpgradeDelay"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingUpgradeDelayEta"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingUpgradeEta"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address[]"",""name"":""remove"",""type"":""address[]""},{""internalType"":""address[]"",""name"":""add"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""},{""internalType"":""bytes[]"",""name"":""newCasterSignatures"",""type"":""bytes[]""}],""name"":""proposeCasterReplacement"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""address[]"",""name"":""oldValidators"",""type"":""address[]""},{""internalType"":""address[]"",""name"":""oldCasters"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""proposeRemoval"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""newImplementation"",""type"":""address""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""proposeUpgrade"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""newDelay"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""proposeUpgradeDelay"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""proxiableUUID"",""outputs"":[{""internalType"":""bytes32"",""name"":"""",""type"":""bytes32""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""to"",""type"":""address""},{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""burnId"",""type"":""string""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""refundBurn"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""bytes32"",""name"":"""",""type"":""bytes32""}],""name"":""refundedBurns"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address[]"",""name"":""oldValidators"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""removeValidatorBatch"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""requiredCasterSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""requiredCasterVetoSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""requiredMintSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""requiredRemoveSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""requiredVetoSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""symbol"",""outputs"":[{""internalType"":""string"",""name"":"""",""type"":""string""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""totalSupply"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""to"",""type"":""address""},{""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""transfer"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""from"",""type"":""address""},{""internalType"":""address"",""name"":""to"",""type"":""address""},{""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""transferFrom"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""address[]"",""name"":""add"",""type"":""address[]""},{""internalType"":""address[]"",""name"":""remove"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""},{""internalType"":""bytes[]"",""name"":""newCasterSignatures"",""type"":""bytes[]""}],""name"":""updateCasters"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""upgradeDelay"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""newImplementation"",""type"":""address""},{""internalType"":""bytes"",""name"":""data"",""type"":""bytes""}],""name"":""upgradeToAndCall"",""outputs"":[],""stateMutability"":""payable"",""type"":""function""},{""inputs"":[{""internalType"":""bytes32"",""name"":"""",""type"":""bytes32""}],""name"":""usedLockIds"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""validatorCount"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""name"":""validatorSince"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""name"":""validators"",""outputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""stateMutability"":""view"",""type"":""function""}]";
        /// <summary>
        /// The V6 contract's ABI (deploy/contracts/vBTCb.sol; the V5 ABI above stays in use until Globals.BaseBridgeV6Height).
        /// A test in deploy/test/vBTCb.test.js keeps it equal to the contract's.
        /// </summary>
        public const string CONTRACT_ABI_V6 = @"[{""inputs"":[],""stateMutability"":""nonpayable"",""type"":""constructor""},{""inputs"":[{""internalType"":""address"",""name"":""target"",""type"":""address""}],""name"":""AddressEmptyCode"",""type"":""error""},{""inputs"":[],""name"":""AlreadyAValidator"",""type"":""error""},{""inputs"":[],""name"":""BelowSmallestExit"",""type"":""error""},{""inputs"":[],""name"":""BurnAlreadyRefunded"",""type"":""error""},{""inputs"":[],""name"":""ChangeAlreadyPending"",""type"":""error""},{""inputs"":[],""name"":""DelayChangeAlreadyPending"",""type"":""error""},{""inputs"":[],""name"":""DelayNotElapsed"",""type"":""error""},{""inputs"":[],""name"":""DelayOutOfRange"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""implementation"",""type"":""address""}],""name"":""ERC1967InvalidImplementation"",""type"":""error""},{""inputs"":[],""name"":""ERC1967NonPayable"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""spender"",""type"":""address""},{""internalType"":""uint256"",""name"":""allowance"",""type"":""uint256""},{""internalType"":""uint256"",""name"":""needed"",""type"":""uint256""}],""name"":""ERC20InsufficientAllowance"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""sender"",""type"":""address""},{""internalType"":""uint256"",""name"":""balance"",""type"":""uint256""},{""internalType"":""uint256"",""name"":""needed"",""type"":""uint256""}],""name"":""ERC20InsufficientBalance"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""approver"",""type"":""address""}],""name"":""ERC20InvalidApprover"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""receiver"",""type"":""address""}],""name"":""ERC20InvalidReceiver"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""sender"",""type"":""address""}],""name"":""ERC20InvalidSender"",""type"":""error""},{""inputs"":[{""internalType"":""address"",""name"":""spender"",""type"":""address""}],""name"":""ERC20InvalidSpender"",""type"":""error""},{""inputs"":[],""name"":""EmptyBatch"",""type"":""error""},{""inputs"":[],""name"":""FailedCall"",""type"":""error""},{""inputs"":[],""name"":""InsufficientSignatures"",""type"":""error""},{""inputs"":[],""name"":""InvalidAddress"",""type"":""error""},{""inputs"":[],""name"":""InvalidBTCAddress"",""type"":""error""},{""inputs"":[],""name"":""InvalidImplementation"",""type"":""error""},{""inputs"":[],""name"":""InvalidInitialization"",""type"":""error""},{""inputs"":[],""name"":""InvalidRecipient"",""type"":""error""},{""inputs"":[],""name"":""InvalidValidatorAddress"",""type"":""error""},{""inputs"":[],""name"":""InvalidVfxBlock"",""type"":""error""},{""inputs"":[],""name"":""LockIdAlreadyUsed"",""type"":""error""},{""inputs"":[],""name"":""MinPayoutAboveAmount"",""type"":""error""},{""inputs"":[],""name"":""NeedAtLeast3Validators"",""type"":""error""},{""inputs"":[],""name"":""NewValidatorDidNotSign"",""type"":""error""},{""inputs"":[],""name"":""NoChangePending"",""type"":""error""},{""inputs"":[],""name"":""NoDelayChangePending"",""type"":""error""},{""inputs"":[],""name"":""NoRemovalPending"",""type"":""error""},{""inputs"":[],""name"":""NoUpgradePending"",""type"":""error""},{""inputs"":[],""name"":""NotAVFXAddress"",""type"":""error""},{""inputs"":[],""name"":""NotAValidator"",""type"":""error""},{""inputs"":[],""name"":""NotInAscendingOrder"",""type"":""error""},{""inputs"":[],""name"":""NotInitializing"",""type"":""error""},{""inputs"":[],""name"":""NothingPending"",""type"":""error""},{""inputs"":[],""name"":""OneSignaturePerNewValidator"",""type"":""error""},{""inputs"":[],""name"":""ProposalLapsed"",""type"":""error""},{""inputs"":[],""name"":""ProposedBeforeV5"",""type"":""error""},{""inputs"":[],""name"":""RemovalAlreadyPending"",""type"":""error""},{""inputs"":[],""name"":""TooManyValidators"",""type"":""error""},{""inputs"":[],""name"":""UUPSUnauthorizedCallContext"",""type"":""error""},{""inputs"":[{""internalType"":""bytes32"",""name"":""slot"",""type"":""bytes32""}],""name"":""UUPSUnsupportedProxiableUUID"",""type"":""error""},{""inputs"":[],""name"":""UnknownKinds"",""type"":""error""},{""inputs"":[],""name"":""UpgradeAlreadyPending"",""type"":""error""},{""inputs"":[],""name"":""UseProposeUpgrade"",""type"":""error""},{""inputs"":[],""name"":""VFXDestinationRequired"",""type"":""error""},{""inputs"":[],""name"":""ValidatorsBelowMinimum"",""type"":""error""},{""inputs"":[],""name"":""ZeroAmount"",""type"":""error""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""owner"",""type"":""address""},{""indexed"":true,""internalType"":""address"",""name"":""spender"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""Approval"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""burner"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""indexed"":false,""internalType"":""string"",""name"":""btcDestination"",""type"":""string""},{""indexed"":false,""internalType"":""uint256"",""name"":""chainId"",""type"":""uint256""}],""name"":""BTCExitBurned"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""burner"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""minPayoutSats"",""type"":""uint256""}],""name"":""BTCExitMinPayout"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""to"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""indexed"":false,""internalType"":""string"",""name"":""burnId"",""type"":""string""}],""name"":""BurnRefunded"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""newImplementation"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""ContractUpgraded"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""uint64"",""name"":""version"",""type"":""uint64""}],""name"":""Initialized"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""to"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""indexed"":false,""internalType"":""string"",""name"":""lockId"",""type"":""string""},{""indexed"":false,""internalType"":""uint256"",""name"":""nonce"",""type"":""uint256""}],""name"":""MintExecuted"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""string"",""name"":""lockId"",""type"":""string""},{""indexed"":false,""internalType"":""uint256"",""name"":""vfxHeight"",""type"":""uint256""},{""indexed"":false,""internalType"":""bytes32"",""name"":""vfxBlockHash"",""type"":""bytes32""}],""name"":""MintVfxBlock"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""uint256"",""name"":""kinds"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""PendingCancelled"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address[]"",""name"":""validators"",""type"":""address[]""},{""indexed"":false,""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""eta"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""RemovalProposed"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""from"",""type"":""address""},{""indexed"":true,""internalType"":""address"",""name"":""to"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""Transfer"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""uint256"",""name"":""newDelay"",""type"":""uint256""}],""name"":""UpgradeDelayChanged"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""uint256"",""name"":""newDelay"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""eta"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""UpgradeDelayProposed"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""newImplementation"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""eta"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""UpgradeProposed"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""implementation"",""type"":""address""}],""name"":""Upgraded"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address[]"",""name"":""validators"",""type"":""address[]""},{""indexed"":false,""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""}],""name"":""ValidatorBatchAdded"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address[]"",""name"":""validators"",""type"":""address[]""},{""indexed"":false,""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""}],""name"":""ValidatorBatchRemoved"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":false,""internalType"":""address[]"",""name"":""added"",""type"":""address[]""},{""indexed"":false,""internalType"":""address[]"",""name"":""removed"",""type"":""address[]""},{""indexed"":false,""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""eta"",""type"":""uint256""},{""indexed"":false,""internalType"":""uint256"",""name"":""adminNonce"",""type"":""uint256""}],""name"":""ValidatorChangeProposed"",""type"":""event""},{""anonymous"":false,""inputs"":[{""indexed"":true,""internalType"":""address"",""name"":""burner"",""type"":""address""},{""indexed"":false,""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""indexed"":false,""internalType"":""string"",""name"":""vfxDestinationAddress"",""type"":""string""},{""indexed"":false,""internalType"":""uint256"",""name"":""chainId"",""type"":""uint256""}],""name"":""VfxExitBurned"",""type"":""event""},{""inputs"":[],""name"":""DEFAULT_UPGRADE_DELAY"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""DOMAIN_SEPARATOR"",""outputs"":[{""internalType"":""bytes32"",""name"":"""",""type"":""bytes32""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MAX_UPGRADE_DELAY"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MAX_VALIDATORS"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MESSAGE_VERSION"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MIN_BTC_EXIT_SATS"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MIN_REQUIRED_SIGNATURES"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""MIN_VALIDATORS"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""PENDING_REMOVAL"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""PENDING_UPGRADE"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""PENDING_UPGRADE_DELAY"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""PENDING_VALIDATOR_CHANGE"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""PROPOSAL_GRACE_PERIOD"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""SEAT_SIGNATURES"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""UPGRADE_INTERFACE_VERSION"",""outputs"":[{""internalType"":""string"",""name"":"""",""type"":""string""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""adminNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""owner"",""type"":""address""},{""internalType"":""address"",""name"":""spender"",""type"":""address""}],""name"":""allowance"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""spender"",""type"":""address""},{""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""approve"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""account"",""type"":""address""}],""name"":""balanceOf"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""btcDestination"",""type"":""string""}],""name"":""burnForBTCExit"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""btcDestination"",""type"":""string""},{""internalType"":""uint256"",""name"":""minPayoutSats"",""type"":""uint256""}],""name"":""burnForBTCExitWithMinPayout"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""vfxDestinationAddress"",""type"":""string""}],""name"":""burnForVfxExit"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""cancelPending"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""kinds"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""cancelPendingKinds"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""decimals"",""outputs"":[{""internalType"":""uint8"",""name"":"""",""type"":""uint8""}],""stateMutability"":""pure"",""type"":""function""},{""inputs"":[],""name"":""executeRemoval"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""executeUpgrade"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""executeUpgradeDelay"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""executeValidatorChange"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""getAdminNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""getPendingRemovals"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""getPendingValidatorChange"",""outputs"":[{""internalType"":""address[]"",""name"":""added"",""type"":""address[]""},{""internalType"":""address[]"",""name"":""removed"",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""getValidators"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""string"",""name"":""name_"",""type"":""string""},{""internalType"":""string"",""name"":""symbol_"",""type"":""string""},{""internalType"":""address[]"",""name"":""initialValidators"",""type"":""address[]""}],""name"":""initialize"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""string"",""name"":""burnId"",""type"":""string""}],""name"":""isBurnRefunded"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""string"",""name"":""lockId"",""type"":""string""}],""name"":""isLockIdUsed"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""name"":""isValidator"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""to"",""type"":""address""},{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""lockId"",""type"":""string""},{""internalType"":""uint256"",""name"":""nonce"",""type"":""uint256""},{""internalType"":""uint256"",""name"":""vfxHeight"",""type"":""uint256""},{""internalType"":""bytes32"",""name"":""vfxBlockHash"",""type"":""bytes32""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""mintWithProof"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""name"",""outputs"":[{""internalType"":""string"",""name"":"""",""type"":""string""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingChangeEta"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingChangeHeight"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingChangeNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingImplementation"",""outputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingRemovalEta"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingRemovalHeight"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingRemovalNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingUpgradeDelay"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingUpgradeDelayEta"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""pendingUpgradeEta"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address[]"",""name"":""oldValidators"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""proposeRemoval"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""newImplementation"",""type"":""address""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""proposeUpgrade"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":""newDelay"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""proposeUpgradeDelay"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""address[]"",""name"":""add"",""type"":""address[]""},{""internalType"":""address[]"",""name"":""remove"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""},{""internalType"":""bytes[]"",""name"":""newValidatorSignatures"",""type"":""bytes[]""}],""name"":""proposeValidatorChange"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""proxiableUUID"",""outputs"":[{""internalType"":""bytes32"",""name"":"""",""type"":""bytes32""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""to"",""type"":""address""},{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""burnId"",""type"":""string""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""refundBurn"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""bytes32"",""name"":"""",""type"":""bytes32""}],""name"":""refundedBurns"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""requiredMintSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""requiredRemoveSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""requiredVetoSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""symbol"",""outputs"":[{""internalType"":""string"",""name"":"""",""type"":""string""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""totalSupply"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""to"",""type"":""address""},{""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""transfer"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""from"",""type"":""address""},{""internalType"":""address"",""name"":""to"",""type"":""address""},{""internalType"":""uint256"",""name"":""value"",""type"":""uint256""}],""name"":""transferFrom"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""nonpayable"",""type"":""function""},{""inputs"":[],""name"":""upgradeDelay"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":""newImplementation"",""type"":""address""},{""internalType"":""bytes"",""name"":""data"",""type"":""bytes""}],""name"":""upgradeToAndCall"",""outputs"":[],""stateMutability"":""payable"",""type"":""function""},{""inputs"":[{""internalType"":""bytes32"",""name"":"""",""type"":""bytes32""}],""name"":""usedLockIds"",""outputs"":[{""internalType"":""bool"",""name"":"""",""type"":""bool""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[],""name"":""validatorCount"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""name"":""validatorSince"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},{""inputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""name"":""validators"",""outputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""stateMutability"":""view"",""type"":""function""}]";

        // ── Read-only balance ABI (subset used by GetBaseBalance / GetBaseTotalSupply) ──
        private const string BALANCE_ABI = @"[
            {
                ""inputs"": [{ ""internalType"": ""address"", ""name"": ""account"", ""type"": ""address"" }],
                ""name"": ""balanceOf"",
                ""outputs"": [{ ""internalType"": ""uint256"", ""name"": """", ""type"": ""uint256"" }],
                ""stateMutability"": ""view"",
                ""type"": ""function""
            },
            {
                ""inputs"": [],
                ""name"": ""totalSupply"",
                ""outputs"": [{ ""internalType"": ""uint256"", ""name"": """", ""type"": ""uint256"" }],
                ""stateMutability"": ""view"",
                ""type"": ""function""
            },
            {
                ""inputs"": [],
                ""name"": ""decimals"",
                ""outputs"": [{ ""internalType"": ""uint8"", ""name"": """", ""type"": ""uint8"" }],
                ""stateMutability"": ""view"",
                ""type"": ""function""
            }
        ]";

        /// <summary>
        /// Query vBTC.b balance on Base for a given EVM address.
        /// </summary>
        public static async Task<(bool Success, decimal Balance, string Message)> GetBaseBalance(string evmAddress)
        {
            try
            {
                if (!CanReadVbtcToken)
                    return (false, 0, "Base vBTC.b read not configured (set BaseBridgeRpcUrl and BaseBridgeContract in config.txt)");

                var balance = await BaseRpc.AdvisoryPrimaryAsync(web3 =>
                    web3.Eth.GetContract(BALANCE_ABI, ContractAddress).GetFunction("balanceOf").CallAsync<BigInteger>(evmAddress));

                // Convert from satoshis (8 decimals) to BTC
                var btcBalance = (decimal)balance / 100_000_000M;
                return (true, btcBalance, "OK");
            }
            catch (Exception ex)
            {
                return (false, 0, ApiErrorText.For(ex));
            }
        }

        /// <summary>
        /// Get total supply of vBTC.b on Base.
        /// </summary>
        public static async Task<(bool Success, decimal TotalSupply, string Message)> GetBaseTotalSupply()
        {
            try
            {
                if (!CanReadVbtcToken)
                    return (false, 0, "Base vBTC.b read not configured");

                var supply = await BaseRpc.AdvisoryPrimaryAsync(web3 =>
                    web3.Eth.GetContract(BALANCE_ABI, ContractAddress).GetFunction("totalSupply").CallAsync<BigInteger>());

                var btcSupply = (decimal)supply / 100_000_000M;
                return (true, btcSupply, "OK");
            }
            catch (Exception ex)
            {
                return (false, 0, ApiErrorText.For(ex));
            }
        }

        /// <summary>Tests only: answers in place of Base for an address's ETH balance.</summary>
        internal static Func<string, Task<(bool Success, decimal BalanceEth, string Message)>>? EthBalanceForTests;

        /// <summary>Native ETH balance on Base (read-only).</summary>
        public static async Task<(bool Success, decimal BalanceEth, string Message)> GetEthBalanceAsync(string evmAddress)
        {
            if (EthBalanceForTests != null) return await EthBalanceForTests(evmAddress);
            try
            {
                if (!CanReadEth)
                    return (false, 0, "Base RPC not configured");

                if (string.IsNullOrEmpty(evmAddress) || !evmAddress.StartsWith("0x") || evmAddress.Length != 42)
                    return (false, 0, "Invalid EVM address");

                // The highest any provider shows: one reporting nothing no longer makes this validator skip its turn to send.
                var wei = await BaseRpc.AdvisoryHighestAsync(web3 => web3.Eth.GetBalance.SendRequestAsync(evmAddress), w => w.Value);
                var eth = Web3.Convert.FromWei(wei.Value);
                return (true, eth, "OK");
            }
            catch (Exception ex)
            {
                return (false, 0, ApiErrorText.For(ex));
            }
        }

        /// <summary>
        /// Log current bridge configuration status. All values are set from config.txt via ProcessConfig().
        /// </summary>
        public static void LoadConfig()
        {
            // The line was first written to a new config.txt with 6.0. A node set up before that has none, and as a validator it would
            // never sign, nor get on the Base list, until its operator added it. So it is on a test network with an address Core wrote for
            // an earlier contract. An address the operator wrote is not touched.
            if (!IsBridgeConfigured || (Globals.IsTestNet && WrittenOnTestNetworks.Contains(ContractAddress))) ContractAddress = DefaultContractAddress;
            Globals.VBTCbContractAddress = ContractAddress.Trim();
            // A provider setting the configuration left out takes one of the network's default providers, so a node
            // whose config.txt names one provider (or none) still has three to ask. Nothing is written to config.txt.
            var providers = BaseRpc.WithDefaults(new[]
            {
                ProvidersLeftOut[0] ? null : BaseRpcUrl, ProvidersLeftOut[1] ? null : BaseRpcUrl2, ProvidersLeftOut[2] ? null : BaseRpcUrl3,
            });
            if (ProvidersLeftOut[0]) BaseRpcUrl = providers[0];
            if (ProvidersLeftOut[1]) BaseRpcUrl2 = providers[1];
            if (ProvidersLeftOut[2]) BaseRpcUrl3 = providers[2];
            // The network decides which Base chain its bridge is on; a configured id that differs was refused
            // (Config.ProcessConfig, BaseRpc.AcceptsConfiguredChainId).
            BaseChainId = (int)Globals.BaseEvmChainId;

            LogUtility.Log($"[BaseBridge] Bridge configured. Providers: {string.Join(", ", BaseRpc.Providers().Select(BaseRpc.NameOf))}, Contract: {ContractAddress}, ChainId: {BaseChainId}, Network: {BaseNetworkDisplayName}",
                "BaseBridgeService.LoadConfig");
        }

        public static IEnumerable<string> RpcUrlCandidates()
        {
            if (!string.IsNullOrWhiteSpace(BaseRpcUrl)) yield return BaseRpcUrl;
            if (!string.IsNullOrWhiteSpace(BaseRpcUrl2)) yield return BaseRpcUrl2;
            if (!string.IsNullOrWhiteSpace(BaseRpcUrl3)) yield return BaseRpcUrl3;
        }

        /// <summary>
        /// The contract's <c>requiredMintSignatures</c> as the providers agree on it (<see cref="ReadSignerViewAsync"/>), at
        /// least 2; 2 while they do not agree. It sizes this node's own collection of signatures (the contract counts them).
        /// Read from the first provider that answered, one provider naming too many held every mint through this node back.
        /// </summary>
        public static async Task<int> GetRequiredMintSignaturesFromChainAsync()
        {
            if (!IsBridgeConfigured) return 2;
            var view = await ReadSignerViewAsync();
            return view == null || view.RequiredMintSignatures < 2 ? 2 : view.RequiredMintSignatures;
        }

        /// <summary>
        /// What the contract checks a signature set against: its current validators, the message form it reads (3 for the
        /// deployed V3, which has no MESSAGE_VERSION(); 4 for V4), its mint threshold and its admin nonce; on V4 also its
        /// casters and how many of them must sign besides (none while it has no casters, and on V3).
        /// </summary>
        /// <param name="SeatSignatures">The contract's SEAT_SIGNATURES() is 1: a new validator signs AcceptSeat, its own seat
        /// alone (VbtcbTypedData.AcceptSeatDigest), not the change that adds it. False for a V6 build without it, and before V6.</param>
        public sealed record SignerView(IReadOnlyList<string> Validators, int MessageVersion, int RequiredMintSignatures, BigInteger AdminNonce,
            IReadOnlyList<string>? Casters = null, int RequiredCasterSignatures = 0, bool SeatSignatures = false)
        {
            public IReadOnlyList<string> CasterList => Casters ?? Array.Empty<string>();
        }

        private const string SIGNER_VIEW_ABI = @"[
            {""inputs"":[],""name"":""getValidators"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""requiredMintSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""adminNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""MESSAGE_VERSION"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""getCasters"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""requiredCasterSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""SEAT_SIGNATURES"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""}
        ]";

        /// <summary>Stands in for the Base RPC in tests.</summary>
        internal static Func<Task<SignerView?>>? ReadSignerViewForTests;

        /// <summary>
        /// Whether a failed contract call is the contract reverting (which is how a contract without the function
        /// answers) and not the provider failing to answer: a revert the client decoded, or an RPC error that says the
        /// execution reverted. A rate limit, an internal error or a timeout is not.
        /// </summary>
        internal static bool SaysTheContractReverted(Exception ex) =>
            ex is Nethereum.ABI.FunctionEncoding.SmartContractRevertException
            || ex.GetType().Name == "SmartContractCustomErrorRevertException" // a revert carrying a custom error or no reason
            || (ex is Nethereum.JsonRpc.Client.RpcResponseException rpc
                && ((rpc.RpcError?.Message ?? rpc.Message ?? "").IndexOf("revert", StringComparison.OrdinalIgnoreCase) >= 0 || rpc.RpcError?.Code == 3));

        /// <summary>
        /// The contract's <see cref="SignerView"/> as BaseRpc.RequiredAgreement providers give it alike, each at its finalized
        /// block; null while fewer do. No single provider's word decides who the contract's signers are.
        /// </summary>
        public static async Task<SignerView?> ReadSignerViewAsync()
        {
            if (ReadSignerViewForTests != null) return await ReadSignerViewForTests();
            if (!IsBridgeConfigured) return null;
            return await ReadSignerViewFromAsync(BaseRpc.DistinctProviders(), ReadSignerViewAtAsync);
        }

        /// <summary>
        /// The signer view that BaseRpc.RequiredAgreement of the providers give alike. A provider whose read fails gives
        /// none and is passed over; one provider's view alone is not taken. Null while fewer agree.
        /// </summary>
        internal static async Task<SignerView?> ReadSignerViewFromAsync(IEnumerable<string> providers, Func<string, Task<SignerView>> read)
        {
            var view = await BaseRpc.AgreedAmongAsync(providers, read, SameView);
            return view.Answered ? view.Value : null;
        }

        /// <summary>
        /// The contract's message version as one provider reports it: 3 when the call reverts, which is how a contract
        /// without the function (V3) answers. Any other failure of the call is the provider's and is thrown, so that
        /// provider's read fails and gives no view: it is not taken for a V3 contract.
        /// </summary>
        internal static async Task<int> ReadMessageVersionAsync(Func<Task<BigInteger>> call)
        {
            try { return (int)await call(); }
            catch (Exception ex) when (SaysTheContractReverted(ex)) { return 3; }
        }

        /// <summary>
        /// Whether the contract takes seat signatures, as one provider reports it: false when the call reverts, which is how
        /// the first V6 build (without SEAT_SIGNATURES) answers. Any other failure is the provider's and is thrown.
        /// </summary>
        internal static async Task<bool> ReadSeatSignaturesAsync(Func<Task<BigInteger>> call)
        {
            try { return await call() == 1; }
            catch (Exception ex) when (SaysTheContractReverted(ex)) { return false; }
        }

        /// <summary>One provider's signer view: an authorizing read, through the layer (the provider must be on this network's Base chain), at that provider's finalized block.</summary>
        private static Task<SignerView> ReadSignerViewAtAsync(string url) =>
            BaseRpc.AuthorizingAtAsync(url, async (web3, at) =>
            {
                var c = web3.Eth.GetContract(SIGNER_VIEW_ABI, ContractAddress);
                var validators = await c.GetFunction("getValidators").CallAsync<List<string>>(at);
                var required = (int)await c.GetFunction("requiredMintSignatures").CallAsync<BigInteger>(at);
                var nonce = await c.GetFunction("adminNonce").CallAsync<BigInteger>(at);
                var version = await ReadMessageVersionAsync(() => c.GetFunction("MESSAGE_VERSION").CallAsync<BigInteger>(at));
                if (version == VbtcbTypedData.MessageVersionV6)
                    return new SignerView(validators, version, Math.Max(2, required), nonce,
                        SeatSignatures: await ReadSeatSignaturesAsync(() => c.GetFunction("SEAT_SIGNATURES").CallAsync<BigInteger>(at)));
                if (version != VbtcbTypedData.MessageVersion) return new SignerView(validators, version, Math.Max(2, required), nonce);
                var casters = await c.GetFunction("getCasters").CallAsync<List<string>>(at);
                var requiredCasters = (int)await c.GetFunction("requiredCasterSignatures").CallAsync<BigInteger>(at);
                return new SignerView(validators, version, Math.Max(2, required), nonce, casters, requiredCasters);
            });

        /// <summary>What makes two providers' signer views the same one: every member in the contract's order, and every number.</summary>
        private static string SameView(SignerView v) =>
            string.Join(",", v.Validators.Select(a => (a ?? "").ToLowerInvariant())) + "|" + v.MessageVersion + "|" + v.RequiredMintSignatures + "|" + v.AdminNonce
            + "|" + (v.Casters == null ? "-" : string.Join(",", v.Casters.Select(a => (a ?? "").ToLowerInvariant()))) + "|" + v.RequiredCasterSignatures
            + "|" + v.SeatSignatures;

        /// <summary>The contract's pending proposeRemoval: the validators and casters it names, and when it can run (0: none).</summary>
        /// <summary>
        /// From V5 a pending removal can also seat casters (<see cref="CasterAdds"/>, proposeCasterReplacement), and
        /// <see cref="Nonce"/> is pendingRemovalNonce: 0 for a removal proposed before V5, which V5 never executes; -1 on V4.
        /// </summary>
        public sealed record PendingRemoval(IReadOnlyList<string> Validators, IReadOnlyList<string> Casters, BigInteger Eta, BigInteger? VfxBlockHeight = null)
        {
            public IReadOnlyList<string> CasterAdds { get; init; } = Array.Empty<string>();
            public BigInteger Nonce { get; init; } = -1;
            /// <summary>
            /// The contract's upgradeDelay() when this was read, in seconds (the contract's least, 48 hours, until read): the
            /// removal was proposed at eta less this, unless the delay was changed since.
            /// </summary>
            public BigInteger Delay { get; init; } = BaseRemovalProposal.MinDelaySeconds;

            /// <summary>
            /// The finalized Base blocks it was read at: the lowest and the highest among the providers that gave this
            /// answer (each reads at its own finalized block). Null when not read from Base.
            /// </summary>
            public (long Lowest, long Highest)? ReadAtBaseBlocks { get; init; }
        }

        private const string PENDING_REMOVAL_ABI = @"[
            {""inputs"":[],""name"":""getPendingRemovals"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""getPendingCasterRemovals"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""pendingRemovalEta"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""pendingRemovalHeight"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""getPendingCasterAdds"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""pendingRemovalNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
            {""inputs"":[],""name"":""upgradeDelay"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""}
        ]";

        /// <summary>Stands in for the Base RPC in tests.</summary>
        internal static Func<Task<PendingRemoval?>>? ReadPendingRemovalForTests;

        /// <summary>
        /// The V4 contract's pending removal as BaseRpc.RequiredAgreement providers give it alike; null while fewer do. No
        /// single provider can hide a pending removal or make one up.
        /// </summary>
        public static async Task<PendingRemoval?> ReadPendingRemovalAsync()
        {
            if (ReadPendingRemovalForTests != null) return await ReadPendingRemovalForTests();
            if (!IsBridgeConfigured) return null;
            // V6 (Globals.BaseBridgeV6Height) has no casters: its pending removal names validators only, with its nonce.
            var v6 = VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1) == VbtcbTypedData.MessageVersionV6;
            var readAt = new System.Collections.Concurrent.ConcurrentBag<(string Key, long Block)>();
            var pending = await BaseRpc.AuthorizingAgreedAsync(async (web3, at) =>
            {
                var read = await ReadPendingRemovalAtAsync(web3, at, v6);
                if (at.BlockNumber?.Value is { } block) readAt.Add((PendingRemovalKey(read), (long)block));
                return read;
            }, PendingRemovalKey);
            if (!pending.Answered) return null;
            var agreed = PendingRemovalKey(pending.Value!);
            var blocks = readAt.Where(r => r.Key == agreed).Select(r => r.Block).ToList();
            return blocks.Count == 0 ? pending.Value : pending.Value! with { ReadAtBaseBlocks = (blocks.Min(), blocks.Max()) };
        }

        /// <summary>What makes two providers' pending removals the same one: every field, not the block it was read at.</summary>
        private static string PendingRemovalKey(PendingRemoval p) =>
            p.Eta + "|" + p.VfxBlockHeight + "|" + p.Nonce + "|" + p.Delay + "|" + string.Join(",", p.Validators.Select(a => (a ?? "").ToLowerInvariant())) + "|" + string.Join(",", p.Casters.Select(a => (a ?? "").ToLowerInvariant()))
            + "|" + string.Join(",", p.CasterAdds.Select(a => (a ?? "").ToLowerInvariant()));

        /// <summary>One provider's pending removal at <paramref name="at"/>, its finalized block.</summary>
        private static async Task<PendingRemoval> ReadPendingRemovalAtAsync(Web3 web3, Nethereum.RPC.Eth.DTOs.BlockParameter at, bool v6)
        {
            var c = web3.Eth.GetContract(PENDING_REMOVAL_ABI, ContractAddress);
            var eta = await c.GetFunction("pendingRemovalEta").CallAsync<BigInteger>(at);
            if (eta == 0) return new PendingRemoval(Array.Empty<string>(), Array.Empty<string>(), 0);
            var validators = await c.GetFunction("getPendingRemovals").CallAsync<List<string>>(at);
            // Every version has upgradeDelay(): the veto's turns run from eta less it (BaseValidatorSyncService.CancelTurnCame).
            var delay = await c.GetFunction("upgradeDelay").CallAsync<BigInteger>(at);
            if (v6)
                return new PendingRemoval(validators, Array.Empty<string>(), eta, await c.GetFunction("pendingRemovalHeight").CallAsync<BigInteger>(at))
                    { Nonce = await c.GetFunction("pendingRemovalNonce").CallAsync<BigInteger>(at), Delay = delay };
            var casters = await c.GetFunction("getPendingCasterRemovals").CallAsync<List<string>>(at);
            // The VFX block height it was proposed with: part of what tells this proposal from another (BaseRemovalOverride).
            var height = await c.GetFunction("pendingRemovalHeight").CallAsync<BigInteger>(at);
            var pending = new PendingRemoval(validators, casters, eta, height) { Delay = delay };
            BigInteger nonce;
            try { nonce = await c.GetFunction("pendingRemovalNonce").CallAsync<BigInteger>(at); }
            catch (Exception ex) when (SaysTheContractReverted(ex)) { return pending; } // V4: no seat nonces and no caster replacement
            return pending with { Nonce = nonce, CasterAdds = await c.GetFunction("getPendingCasterAdds").CallAsync<List<string>>(at) };
        }

        /// <summary>
        /// A burn's destination as this node keeps and carries it: as Base holds it (trimmed) when no longer than any address
        /// can be (BurnExitConsensusService.MaxAlertFieldLength), else "sha256:" and the hex digest of its text. Base takes a
        /// destination of any length past its minimum, and one of tens of thousands of characters passed into the alert,
        /// the seats' attestation, the votes and the refund, past what a transaction or a request may hold: the burn could
        /// then never be refunded. The digest is no address, so such a burn is refunded as one no exit pays, the same on every
        /// node, which reads it the same way. Every read of a burn's destination from Base goes through here.
        /// </summary>
        public static string BoundedDestination(string? destination)
        {
            var d = destination?.Trim() ?? "";
            if (d.Length <= BurnExitConsensusService.MaxAlertFieldLength) return d;
            return "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(d))).ToLowerInvariant();
        }

        public sealed class BurnEventInfo
        {
            public long AmountSats { get; set; }
            public string Destination { get; set; } = "";
            public string Burner { get; set; } = "";
            /// <summary>The least payout the holder named (BTCExitMinPayout right after this BTCExitBurned); 0 when none.</summary>
            public long MinPayoutSats { get; set; }
            /// <summary>The Base block the burn is in, from the final receipt the providers agree on.</summary>
            public long BlockNumber { get; set; }
        }

        private static string NormalizeTxHash(string txHash)
        {
            var h = SplitBurnId(txHash).TxHash;
            return h.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? h : "0x" + h;
        }

        /// <summary>
        /// A bridge burn's id: its Base transaction's hash when that transaction holds one bridge burn, and "{hash}:{n}" for
        /// the n-th (from 0, in the order the transaction emitted them, both kinds counted) when it holds several: keyed on
        /// the hash alone, the second burn of a batched transaction was taken for the first and never redeemed (#277). The
        /// position inside the transaction does not change if Base includes it in another block; a log's index does.
        /// </summary>
        public static string BurnId(string txHash, int position, int burnsInTransaction) =>
            burnsInTransaction <= 1 ? txHash : $"{txHash}:{position}";

        /// <summary>
        /// A burn id in its one spelling: "0x" and the transaction hash's 64 hex digits in lower case, then for one of
        /// several burns ":" and its position written plainly. Surrounding blanks, the case of the digits, a missing "0x"
        /// and leading zeros of the position do not make another burn (<see cref="SplitBurnId"/> reads them all as the
        /// same one). Null when the text is not a burn id.
        /// </summary>
        public static string? CanonicalBurnId(string? burnId)
        {
            var id = (burnId ?? "").Trim();
            string? position = null;
            var colon = id.IndexOf(':');
            if (colon >= 0)
            {
                position = id[(colon + 1)..];
                id = id[..colon];
                if (position.Length is 0 or > 9 || !position.All(c => c >= '0' && c <= '9')) return null;
            }
            if (id.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) id = id[2..];
            if (id.Length != 64 || !id.All(Uri.IsHexDigit)) return null;
            id = "0x" + id.ToLowerInvariant();
            return position == null ? id : $"{id}:{int.Parse(position, System.Globalization.CultureInfo.InvariantCulture)}";
        }

        /// <summary>A burn id's Base transaction hash and, for one of several burns in it, its position (<see cref="BurnId"/>).</summary>
        public static (string TxHash, int? Position) SplitBurnId(string? burnId)
        {
            var id = (burnId ?? "").Trim();
            var colon = id.IndexOf(':');
            if (colon < 0) return (id, null);
            return int.TryParse(id.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                ? (id[..colon], n) : (id, null);
        }

        /// <summary>
        /// The burn id's part in a bridge exit's signing reference ("btcexit_{this}_{contract}"): the hash's first 16
        /// characters, and the position of one of several burns, so two exits of one transaction are told apart.
        /// </summary>
        public static string BurnSigningPrefix(string burnId)
        {
            var (hash, position) = SplitBurnId(burnId);
            var prefix = hash[..Math.Min(16, hash.Length)];
            return position is int n ? $"{prefix}:{n}" : prefix;
        }

        internal static Func<string, Task<(bool Ok, string Reason)>>? ContractReceiptForTests;

        /// <summary>
        /// Confirms a Base tx succeeded AND was sent to the bridge contract. Unlike
        /// <see cref="HasSuccessfulReceiptAsync"/>, an arbitrary successful transfer does not pass.
        /// </summary>
        public static async Task<(bool Ok, string Reason)> HasSuccessfulReceiptToContractAsync(string txHash)
        {
            if (!IsBridgeConfigured) return (false, "Bridge not configured");
            if (string.IsNullOrWhiteSpace(txHash)) return (false, "Empty tx hash");
            var h = NormalizeTxHash(txHash);
            if (ContractReceiptForTests is { } receipt) return await receipt(h);
            var verdict = await BaseRpc.AuthorizingReceiptAsync<(bool Ok, string Reason)>(h, r =>
            {
                if (r.Status?.Value != 1) return BaseAnswer<(bool Ok, string Reason)>.Yes((false, "Base transaction did not succeed"));
                // Key on the EMITTING address, not receipt.to: a burn made through a smart-contract
                // wallet (e.g. a Safe) has a different `to` but its logs still come from the bridge.
                if (!ReceiptHasLogFromContract(r))
                    return BaseAnswer<(bool Ok, string Reason)>.Yes((false, "Base transaction emitted no event from the bridge contract"));
                return BaseAnswer<(bool Ok, string Reason)>.Yes((true, ""));
            }, v => v.Ok + "|" + v.Reason);
            return verdict.Answered ? verdict.Value : (false, $"{NotYetOnBase}: {verdict.Reason}");
        }

        /// <summary>What Base says of a burn (<see cref="ReadBurnAsync"/>).</summary>
        public enum BurnVerdict
        {
            /// <summary>A final receipt holds the burn: <see cref="BurnRead.Info"/> is what was burned.</summary>
            Burned,
            /// <summary>A final receipt answers that the transaction is not this burn.</summary>
            NotABurn,
            /// <summary>
            /// No answer yet: no provider was reached, none has the transaction, or its block is not final on Base. Not
            /// a verdict on the burn; it is asked again later.
            /// </summary>
            NotYet,
        }

        /// <summary>A burn as read on Base: the verdict, the burn when there is one, and the reason when there is none.</summary>
        public readonly record struct BurnRead(BurnVerdict Verdict, BurnEventInfo? Info, string Reason)
        {
            public bool Ok => Verdict == BurnVerdict.Burned;
            public bool NotYet => Verdict == BurnVerdict.NotYet;
        }

        /// <summary>
        /// How every reason begins when Base has given no final answer about a transaction (<see cref="BurnVerdict.NotYet"/>,
        /// and the same for <see cref="HasSuccessfulReceiptToContractAsync"/>). A transaction refused for it carries the
        /// words in its refusal, which is how the outcome reaches a caller that has only the refusal's text
        /// (<see cref="IsNotYet"/>).
        /// </summary>
        public const string NotYetOnBase = "Could not read Base receipt";

        /// <summary>Whether a refusal says Base has given no final answer yet, as distinct from Base answering no.</summary>
        public static bool IsNotYet(string? reason) =>
            reason != null && reason.IndexOf(NotYetOnBase, StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// Reads the burn event from a Base receipt: the tx must have succeeded, been sent to the
        /// bridge contract, and emitted exactly one VfxExitBurned (pool unlock) or BTCExitBurned
        /// (BTC exit) event from the bridge contract. Returns the burned amount and destination so
        /// the consensus validator can bind the unlock to what was actually burned.
        /// </summary>
        /// <summary>Tests only: answers burn look-ups in place of Base.</summary>
        internal static Func<string, bool, (bool Ok, BurnEventInfo? Info, string Reason)>? BurnEventsForTests
        {
            get => _burnEventsForTests;
            set { _burnEventsForTests = value; ForgetBurnReads(); } // a new stand-in for Base: nothing read from the last is kept
        }
        private static Func<string, bool, (bool Ok, BurnEventInfo? Info, string Reason)>? _burnEventsForTests;

        public static async Task<(bool Ok, BurnEventInfo? Info, string Reason)> TryGetBurnEventAsync(string txHash, bool vfxExit, ProposalReceipts? proposalReceipts = null)
        {
            var read = await ReadBurnAsync(txHash, vfxExit, proposalReceipts);
            return (read.Ok, read.Info, read.Reason);
        }

        /// <summary>What the test seam's answer reads as: its texts for "not yet" are the ones the look-up gave before it had a verdict of its own.</summary>
        private static BurnRead FromSeam((bool Ok, BurnEventInfo? Info, string Reason) answer) =>
            new(answer.Ok ? BurnVerdict.Burned
                : string.Equals(answer.Reason, PositionBeforeRules, StringComparison.Ordinal)
                  || (answer.Reason ?? "").StartsWith("Could not read", StringComparison.OrdinalIgnoreCase)
                  || (answer.Reason ?? "").IndexOf(BaseRpc.ReceiptNotFound, StringComparison.OrdinalIgnoreCase) >= 0 ? BurnVerdict.NotYet
                : BurnVerdict.NotABurn, answer.Info, answer.Reason ?? "");

        /// <summary>
        /// The burn a burn id names, as Base holds it for good: read only from a receipt in a block that is final on Base
        /// and still on its chain, and only as BaseRpc.RequiredAgreement providers give it alike, the same burn in the same
        /// block (<see cref="BaseRpc.AuthorizingReceiptAsync"/>). <see cref="BurnVerdict.NotYet"/> until then (one
        /// provider's receipt is no answer, whether it holds a burn or says there is none), and while the positioned id
        /// it is asked by is not yet in force (<see cref="PositionBeforeRules"/>).
        /// </summary>
        // ── Burn reads kept ──────────────────────────────────────────────────────────────────────────────

        /// <summary>The most burn reads kept; past it the oldest go.</summary>
        internal const int MaxKeptBurnReads = 8_192;
        private sealed record KeptBurnRead(DateTime At, BurnRead Read);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, KeptBurnRead> _keptBurnReads = new(StringComparer.Ordinal);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<BurnRead>> _burnReadsInFlight = new(StringComparer.Ordinal);
        [ThreadStatic] private static long _burnReadsMade;
        /// <summary>Reads of Base (or its stand-in) this thread started (tests).</summary>
        internal static long BurnReadsMadeForTests => _burnReadsMade;
        internal static long BurnReadsMadeAllThreads;

        /// <summary>Forgets every kept burn read (tests; a new stand-in for Base).</summary>
        internal static void ForgetBurnReads() => _keptBurnReads.Clear();

        /// <summary>
        /// What Base shows for a burn (<see cref="ReadBurnUncachedAsync"/>), read once and kept: a burn or "not a burn" is
        /// answered by agreeing providers at a finalized block and never changes, so it is kept (the oldest let go past
        /// <see cref="MaxKeptBurnReads"/>); "not yet" is not kept, as the burn's block may become final at any moment. Concurrent
        /// reads of one burn share one
        /// read. Every caller asked Base afresh, so an anonymous route that signs refund attestations could make this node
        /// spend its providers' quotas on one burn again and again. Node-local: no block is judged on a read of Base.
        /// </summary>
        public static Task<BurnRead> ReadBurnAsync(string txHash, bool vfxExit, ProposalReceipts? proposalReceipts = null)
        {
            // Kept under the rules a read is judged by (which burns of a transaction an id names changes at the path-audit rules).
            var rules = (Globals.LastBlock?.Height ?? -1) + 1 >= Globals.PathAuditRulesHeight ? "|audit" : "|before";
            var key = (CanonicalBurnId(txHash) ?? (txHash ?? "").Trim().ToLowerInvariant()) + (vfxExit ? "|vfx" : "|btc") + rules;
            // A final answer needs no time on Base, even after another burn used the last of this proposal's time.
            if (_keptBurnReads.TryGetValue(key, out var kept)) return Task.FromResult(kept.Read);
            return proposalReceipts == null ? ReadOnceAsync(key, txHash, vfxExit)
                : proposalReceipts.Read(() => ReadOnceAsync(key, txHash, vfxExit), new BurnRead(BurnVerdict.NotYet, null, NotYetOnBase));
        }

        private static async Task<BurnRead> ReadOnceAsync(string key, string txHash, bool vfxExit)
        {
            if (_keptBurnReads.TryGetValue(key, out var kept)) return kept.Read;
            var mine = new TaskCompletionSource<BurnRead>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = _burnReadsInFlight.GetOrAdd(key, mine.Task);
            if (running != mine.Task) return await running;
            try
            {
                _burnReadsMade++;
                System.Threading.Interlocked.Increment(ref BurnReadsMadeAllThreads);
                var read = await ReadBurnUncachedAsync(txHash ?? "", vfxExit);
                if (read.Verdict != BurnVerdict.NotYet) _keptBurnReads[key] = new KeptBurnRead(DateTime.UtcNow, read);
                if (_keptBurnReads.Count > MaxKeptBurnReads)
                    foreach (var old in _keptBurnReads.OrderBy(k => k.Value.At).Take(_keptBurnReads.Count - MaxKeptBurnReads).Select(k => k.Key).ToList())
                        _keptBurnReads.TryRemove(old, out _);
                mine.TrySetResult(read);
                return read;
            }
            catch (Exception ex)
            {
                mine.TrySetException(ex); // every waiter ends, as this one does
                throw;
            }
            finally { _burnReadsInFlight.TryRemove(key, out _); }
        }

        private static async Task<BurnRead> ReadBurnUncachedAsync(string txHash, bool vfxExit)
        {
            if (BurnEventsForTests != null) return FromSeam(BurnEventsForTests(txHash, vfxExit));
            if (!IsBridgeConfigured) return new BurnRead(BurnVerdict.NotABurn, null, "Bridge not configured");
            if (string.IsNullOrWhiteSpace(txHash)) return new BurnRead(BurnVerdict.NotABurn, null, "Empty tx hash");
            var h = NormalizeTxHash(txHash);
            var verdict = await BaseRpc.AuthorizingReceiptAsync<BurnRead>(h, r =>
            {
                if (r.Status?.Value != 1) return BaseAnswer<BurnRead>.Yes(new BurnRead(BurnVerdict.NotABurn, null, "Base transaction did not succeed"));
                // No receipt.to check: the event decoders below filter on the emitting log address,
                // which is what proves the burn came from the bridge contract (smart-contract
                // wallets call it indirectly).

                // Every bridge burn of the transaction, both kinds, in the order it emitted them (BurnId).
                var burns = new List<(BigInteger LogIndex, bool Vfx, BurnEventInfo? Info)>();
                foreach (var ev in r.DecodeAllEvents<BaseBridgeExitWatchService.VfxExitBurnedEventDTO>())
                {
                    if (!string.Equals(ev.Log.Address, ContractAddress, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!BaseRpc.IsExpectedChain(ev.Event.ChainId)) return BaseAnswer<BurnRead>.No(BurnOnAnotherChain);
                    var amt = ev.Event.Amount;
                    burns.Add((ev.Log.LogIndex?.Value ?? BigInteger.Zero, true, amt <= 0 || amt > long.MaxValue ? null
                        : new BurnEventInfo { AmountSats = (long)amt, Destination = BoundedDestination(ev.Event.VfxDestinationAddress), Burner = ev.Event.Burner ?? "" }));
                }
                foreach (var ev in r.DecodeAllEvents<BaseBridgeExitWatchService.BTCExitBurnedEventDTO>())
                {
                    if (!string.Equals(ev.Log.Address, ContractAddress, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!BaseRpc.IsExpectedChain(ev.Event.ChainId)) return BaseAnswer<BurnRead>.No(BurnOnAnotherChain);
                    var amt = ev.Event.Amount;
                    burns.Add((ev.Log.LogIndex?.Value ?? BigInteger.Zero, false, amt <= 0 || amt > long.MaxValue ? null
                        : new BurnEventInfo { AmountSats = (long)amt, Destination = BoundedDestination(ev.Event.BtcDestination), Burner = ev.Event.Burner ?? "" }));
                }
                AttachMinPayouts(burns.Where(b => !b.Vfx).Select(b => (b.LogIndex, b.Info)).ToList(),
                    r.DecodeAllEvents<BaseBridgeExitWatchService.BTCExitMinPayoutEventDTO>()
                        .Where(ev => string.Equals(ev.Log.Address, ContractAddress, StringComparison.OrdinalIgnoreCase))
                        .Select(ev => (ev.Log.LogIndex?.Value ?? BigInteger.Zero, ev.Event.Burner ?? "", ev.Event.MinPayoutSats)));
                var (ok, info, reason) = BurnAt(burns.OrderBy(b => b.LogIndex).Select(b => (b.Vfx, b.Info)).ToList(), SplitBurnId(txHash).Position, vfxExit);
                if (info != null) info.BlockNumber = (long)(r.BlockNumber?.Value ?? 0);
                // A positioned id met before its rules is asked again once they are reached: not a verdict on the burn.
                var notYet = !ok && string.Equals(reason, PositionBeforeRules, StringComparison.Ordinal);
                return BaseAnswer<BurnRead>.Yes(new BurnRead(ok ? BurnVerdict.Burned : notYet ? BurnVerdict.NotYet : BurnVerdict.NotABurn, info, reason));
            }, b => b.Verdict + "|" + b.Info?.AmountSats + "|" + b.Info?.Destination + "|" + b.Info?.Burner?.ToLowerInvariant() + "|" + b.Info?.MinPayoutSats + "|" + b.Info?.BlockNumber + "|" + b.Reason);
            return verdict.Answered ? verdict.Value : new BurnRead(BurnVerdict.NotYet, null, $"{NotYetOnBase}: {verdict.Reason}");
        }

        /// <summary>
        /// Why a provider's receipt is not taken: a burn event in it names another chain than this network's Base chain
        /// (the contract writes its own chain's id into every burn). The provider is passed over, as one without the
        /// receipt is.
        /// </summary>
        public const string BurnOnAnotherChain = "the burn event names another chain";

        /// <summary>
        /// The burn a burn id names among its transaction's bridge burns (both kinds, in emitted order; Info null for an
        /// amount out of range). Each burn has one id (<see cref="BurnId"/>): a position names one of several, from the
        /// path-audit rules; the bare hash names the transaction's only burn, and from those rules a transaction with
        /// several burns of any kind is not named by its hash, so no burn can be redeemed under two ids.
        /// </summary>
        /// <summary>A positioned burn id read before the path-audit rules: not yet, rather than no (#291).</summary>
        public const string PositionBeforeRules = "A burn is named by its position in its transaction only from the path-audit rules";

        internal static (bool Ok, BurnEventInfo? Info, string Reason) BurnAt(IReadOnlyList<(bool Vfx, BurnEventInfo? Info)> burns, int? position, bool vfxExit)
        {
            var pathAudit = (Globals.LastBlock?.Height ?? -1) + 1 >= Globals.PathAuditRulesHeight;
            if (position is int n)
            {
                if (!pathAudit) return (false, null, PositionBeforeRules);
                if (burns.Count < 2) return (false, null, $"A burn named by its position is one of several in its transaction; this one holds {burns.Count}");
                if (n >= burns.Count) return (false, null, $"No burn at position {n}: the transaction holds {burns.Count}");
                if (burns[n].Vfx != vfxExit) return (false, null, "No matching burn event emitted by the bridge contract");
                return burns[n].Info is { } at ? (true, at, "") : (false, null, "Burn amount out of range");
            }
            var mine = burns.Where(b => b.Vfx == vfxExit).ToList();
            if (mine.Any(b => b.Info == null)) return (false, null, "Burn amount out of range");
            if (mine.Count == 0) return (false, null, "No matching burn event emitted by the bridge contract");
            if (mine.Count > 1 || (pathAudit && burns.Count > 1))
                return (false, null, pathAudit ? "Multiple burn events in one receipt: each is named {hash}:{position}" : "Multiple burn events in one receipt");
            return (true, mine[0].Info, "");
        }

        /// <summary>
        /// Gives each Bitcoin exit burn the least payout its holder named: the BTCExitMinPayout log that immediately follows its
        /// BTCExitBurned log (the next log index) with the same burner, as burnForBTCExitWithMinPayout emits them. It is not a
        /// burn and moves no burn's position. A minimum above the burned amount, or out of range, is not one (none is taken).
        /// </summary>
        internal static void AttachMinPayouts(IReadOnlyList<(BigInteger LogIndex, BurnEventInfo? Info)> btcBurns,
            IEnumerable<(BigInteger LogIndex, string Burner, BigInteger MinPayoutSats)> minPayouts)
        {
            var byIndex = new Dictionary<BigInteger, (string Burner, BigInteger Min)>();
            foreach (var m in minPayouts) byIndex[m.LogIndex] = (m.Burner, m.MinPayoutSats);
            foreach (var (logIndex, info) in btcBurns)
            {
                if (info == null || !byIndex.TryGetValue(logIndex + 1, out var next)) continue;
                if (!string.Equals((next.Burner ?? "").Trim(), (info.Burner ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                if (next.Min < 0 || next.Min > info.AmountSats) continue;
                info.MinPayoutSats = (long)next.Min;
            }
        }

        /// <summary>True when at least one log in the receipt was emitted by the bridge contract.</summary>
        public static bool ReceiptHasLogFromContract(Nethereum.RPC.Eth.DTOs.TransactionReceipt r)
        {
            try
            {
                if (r?.Logs == null) return false;
                foreach (var log in r.Logs)
                {
                    var addr = log?["address"]?.ToString();
                    if (!string.IsNullOrEmpty(addr) && string.Equals(addr, ContractAddress, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Best-effort: confirms a Base tx receipt exists and succeeded (legacy, pre-gate). The rule it serves is also
        /// judged in blocks below Globals.BridgeBurnBindingHeight, so it reads as it always did: the newest block, no
        /// finality.
        /// </summary>
        public static async Task<bool> HasSuccessfulReceiptAsync(string txHash)
        {
            if (string.IsNullOrWhiteSpace(txHash)) return false;
            var succeeded = await BaseRpc.AuthorizingNewestAskAsync<bool>(async web3 =>
            {
                var r = await web3.Eth.Transactions.GetTransactionReceipt.SendRequestAsync(txHash);
                return r != null && r.Status?.Value == 1 ? BaseAnswer<bool>.Yes(true) : BaseAnswer<bool>.No("no successful receipt");
            });
            return succeeded.Answered;
        }
    }
}
