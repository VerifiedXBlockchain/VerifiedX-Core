using System.Collections.Generic;

namespace VerifiedXCore.Tests
{
    /// <summary>Write calls allowed per file that handles a committed row's class (CommittedWriteRatchetTests). Each checked to stamp.</summary>
    public static class CommittedWriteBaseline
    {
        public static readonly Dictionary<string, int> Allowed = new()
        {
            ["Bitcoin/Attestation/BtcAttestApply.cs"] = 2,
            ["Bitcoin/Attestation/BtcAttestState.cs"] = 16,
            ["Bitcoin/Attestation/BtcAttestStore.HeldByKey.cs"] = 4,
            ["Bitcoin/Attestation/BtcAttestStore.Rekeys.cs"] = 2, // A look-up beside the keys, this node's own: in no snapshot, rebuilt from the keys at start and after a restore.
            ["Bitcoin/Attestation/BtcAttestStore.KeptFree.cs"] = 1, // One upsert of a derived sum beside those totals: in no snapshot, rebuilt from the coins at start and after a restore.
            ["Bitcoin/Attestation/BtcAttestStore.KeyCoins.cs"] = 3, // One upsert and two updates of derived key totals only.
            ["Bitcoin/Attestation/BtcReportOutage.cs"] = 7,
            ["Bitcoin/Attestation/BtcWithdrawals.ExitControl.cs"] = 2,
            ["Bitcoin/Attestation/BtcWithdrawals.Exits.cs"] = 5,
            ["Bitcoin/Attestation/BtcWithdrawals.Rewind.cs"] = 1,
            ["Bitcoin/Attestation/FixedWithdrawal.cs"] = 2,
            ["Bitcoin/Attestation/KeptFixedRows.cs"] = 1, // The vault's mark beside the rows, this node's own.
            ["Bitcoin/Attestation/VaultClaims.cs"] = 4,
            ["Bitcoin/Attestation/VaultFigures.cs"] = 9,
            ["Bitcoin/Attestation/VaultLedgerStore.cs"] = 6,
            ["Bitcoin/Controllers/BTCV2Controller.cs"] = 1,
            ["Bitcoin/FROST/SignedRequestCarry.cs"] = 6,
            ["Bitcoin/Models/BitcoinAdnr.cs"] = 1,
            ["Bitcoin/Models/TokenizedBitcoin.cs"] = 6,
            ["Bitcoin/Models/VBTCContractV2.cs"] = 4,
            ["Bitcoin/Services/BurnAttestations.cs"] = 1,
            ["Bitcoin/Services/VBTCWithdrawalStoreRebuildService.cs"] = 6,
            ["BrowserWalletServices/WalletPrivacyVbtcService.cs"] = 1,
            ["BrowserWalletServices/WalletPrivacyVfxService.cs"] = 1,
            ["Commands/BaseCommandServices.cs"] = 5,
            ["Controllers/BCV1Controller.cs"] = 1,
            ["Controllers/DSTV1Controller.cs"] = 1,
            ["Controllers/PrivacyV1Controller.cs"] = 4,
            ["Controllers/V1Controller.cs"] = 4,
            ["Data/AccountData.cs"] = 6,
            // The local first block is inserted synchronously, other blocks asynchronously. Both write only the block store.
            ["Data/BlockchainData.cs"] = 2,
            ["Data/DbContext.cs"] = 1,
            ["Data/StateData.Recoveries.cs"] = 1,
            ["Data/StateData.cs"] = 73, // MarkWaiting restamps the reserve transfer through UpsertSafeAsync.
            ["Data/TransactionData.cs"] = 17,
            ["Engines/AuctionEngine.cs"] = 4,
            ["Extensions/StateTreiStampExtensions.cs"] = 37,
            ["Models/Adnr.cs"] = 1,
            ["Models/DST/Bid.cs"] = 3,
            ["Models/DecShop.cs"] = 5,
            ["Models/HDWallet.cs"] = 4,
            ["Models/ReserveAccount.cs"] = 5,
            ["Models/SmartContractStateTrei.cs"] = 4,
            ["Models/SmartContracts/SmartContractMain.cs"] = 5,
            ["Models/TopicTrei.cs"] = 2,
            ["Models/Vote.cs"] = 1,
            ["P2P/P2PBeaconServer.cs"] = 3,
            ["P2P/P2PClient.cs"] = 5,
            ["Privacy/PrivateTxLedgerService.cs"] = 2,
            ["Services/BlockTransactionValidatorService.cs"] = 61,
            ["Services/BlockValidatorService.cs"] = 1,
            ["Services/CheckpointCommitment.cs"] = 1,
            ["Services/Finality.cs"] = 5,
            ["Services/SeatRollCallService.cs"] = 1,
            ["Services/SlashDigest.cs"] = 2,
            ["Services/SlashingEvidence.Cap.cs"] = 3,
            ["Services/SlashingEvidence.Corrections.cs"] = 6,
            ["Services/SlashingEvidence.cs"] = 6,
            ["Services/StartupService.cs"] = 7,
            ["Services/StateSnapshotService.cs"] = 12,
            ["Services/StateTreiSyncService.cs"] = 2,
            ["Services/ValidatorBond.cs"] = 3,
            ["Services/ValidatorSeats.cs"] = 2,
            ["Services/ValidatorService.cs"] = 11, // the newest: the wallet's own account, as its exit switches validating off
            ["Services/WalletService.cs"] = 2,
            ["Utilities/BlockRollbackUtility.cs"] = 5,
            ["Utilities/NFTAssetFileUtility.cs"] = 1,
            ["Utilities/StateAuditUtility.cs"] = 2,
        };
    }
}
