using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// The routes whose work is to read contract code: held back at the door of <see cref="ContractRequestReads"/> from their first request
    /// on. One that is not here is held back once it was seen to read: those that read in the background or in a side check only. Which is
    /// which is held against the compiled code by ContractReadingRoutesTests, so a new route that can read is noticed.
    /// </summary>
    internal static class ContractReadingRoutes
    {
        /// <summary>"Controller.Action", or the path a route is mapped at.</summary>
        internal static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal)
        {
            "BCV1.GetBeaconAssets",
            "BTCV2.GetvBTCBalance", "BTCV2.TokenizeBitcoin", "BTCV2.TransferOwnership", "BTCV2.WithdWithdrawalCoinRawTXrawalCoin",
            "DSTV1.CancelListing", "DSTV1.CompleteNFTPurchase", "DSTV1.RetrySale", "DSTV1.SaveListing",
            "RSV1.GetReserveAccountNFTAssets", "RSV1.RecoverReserveAccountTx", "RSV1.ReserveTransferNFT", "RSV1.RestoreReserveAddress",
            "SCV1.AddNFTDataFromNetwork", "SCV1.CompleteTransferSale", "SCV1.CreateThumbnails", "SCV1.Devolve", "SCV1.Evolve", "SCV1.EvolveSpecific",
            "SCV1.GetAllSmartContracts", "SCV1.GetMintedSmartContracts", "SCV1.GetSingleSmartContract", "SCV1.GetSmartContractData",
            "SCV1.MintSmartContract", "SCV1.TestDynamicNFT", "SCV1.TestRemove", "SCV1.TransferNFT", "SCV1.TransferSale",
            "TXV1.CreateBeaconUploadRequest", "TXV1.GetNFTEvolveData", "TXV1.GetNFTMintData", "TXV1.GetNFTTransferData", "TXV1.GetSCMintDeployData",
            "V1.GetNewAddress", "V1.GetRestoreHDWallet", "V1.ImportPrivateKey",
            "VBTC.BridgeToBase", "VBTC.CompleteWithdrawal", "VBTC.CompleteWithdrawalMulti", "VBTC.CreateVBTCContract", "VBTC.CreateVBTCContractRaw",
            "VBTC.ExecuteCompleteWithdrawalRaw", "VBTC.ExecuteS3CVaultMoveRaw", "VBTC.ExitValidator", "VBTC.GetAllVBTCBalances",
            "VBTC.GetCancellationStatus", "VBTC.GetContractDetails", "VBTC.GetContractHealth", "VBTC.GetContractList", "VBTC.GetMPCDepositAddress",
            "VBTC.GetRawBumpWithdrawalFeeTxData", "VBTC.GetRawCancelWithdrawalTxData", "VBTC.GetRawCreateContractTxData",
            "VBTC.GetRawReleaseWithdrawalTxData", "VBTC.GetRawRequestWithdrawalMultiTxData", "VBTC.GetRawRequestWithdrawalTxData",
            "VBTC.GetRawS3CVaultMoveTxData", "VBTC.GetRawTransferVBTCData", "VBTC.GetRawTransferVBTCMultiData", "VBTC.GetSecurityFigures",
            "VBTC.GetSlashGateReadout", "VBTC.GetVBTCBalance", "VBTC.GetVBTCOwnershipTransferData", "VBTC.GetValidatorBond", "VBTC.GetValidatorStatus",
            "VBTC.GetVaultBitcoin", "VBTC.GetWithdrawalHistory", "VBTC.GetWithdrawalPin", "VBTC.GetWithdrawalStatus", "VBTC.LeadS3CVaultMove",
            "VBTC.PrepareCompleteWithdrawalRaw", "VBTC.PrepareS3CVaultMoveRaw", "VBTC.RequestWithdrawal", "VBTC.RequestWithdrawalMulti",
            "VBTC.RequestWithdrawalRaw", "VBTC.ResyncVBTCContracts", "VBTC.SendRawBumpWithdrawalFeeTx", "VBTC.SendRawCancelWithdrawalTx",
            "VBTC.SendRawCompleteWithdrawalTx", "VBTC.SendRawCreateContractTx", "VBTC.SendRawReleaseWithdrawalTx", "VBTC.SendRawRequestWithdrawalTx",
            "VBTC.SendRawS3CVaultMoveTx", "VBTC.SendRawTransferVBTCTx", "VBTC.TransferOwnership", "VBTC.TransferVBTC", "VBTC.TransferVBTCMulti",
            "VBTC.VoteOnCancellation",
            "Wallet.GetVBTC", "Wallet.VBTCBridgeForceRetry", "Wallet.VBTCBridgePreflight", "Wallet.VBTCBridgeToBase", "Wallet.VBTCTransfer",
            "Wallet.VBTCWithdrawComplete", "Wallet.VBTCWithdrawRequest", "Wallet.VBTCWithdrawStatus",
            "/getsignedmultisig", // the arbiter's
        };

        /// <summary>
        /// The routes that list the contracts of an address, reading no code. They come in by the same door: what counts is how many
        /// queries of the contracts' store are open at once, theirs and those of the routes above, and a block needs some.
        /// Held against the compiled code too.
        /// </summary>
        internal static readonly IReadOnlySet<string> Listings = new HashSet<string>(StringComparer.Ordinal)
        {
            "SCV1.GetSmartContractsByAddress", "Wallet.GetNFTs",
        };

        /// <summary>Whether a route's requests are held back at the door from the first one on.</summary>
        internal static bool HeldBack(Endpoint route) => NameOf(route) is { } name && (Names.Contains(name) || Listings.Contains(name))
            && (name != "V1.GetNewAddress" || Globals.HDWallet); // (in an HD wallet a new address's contracts are looked for)

        /// <summary>A route's name as <see cref="Names"/> has it.</summary>
        internal static string? NameOf(Endpoint route) => route.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action
            ? $"{action.ControllerName}.{action.ActionName}" : (route as RouteEndpoint)?.RoutePattern.RawText;
    }
}
