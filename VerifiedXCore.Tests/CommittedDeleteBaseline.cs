using System.Collections.Generic;

namespace VerifiedXCore.Tests
{
    /// <summary>Delete calls allowed per file that handles a committed row's class or its store (CommittedWriteRatchetTests). Each checked for how the set hash and the snapshots learn of it.</summary>
    public static class CommittedDeleteBaseline
    {
        public static readonly Dictionary<string, int> Allowed = new()
        {
            ["Bitcoin/Attestation/BtcAttestState.cs"] = 1,
            ["Bitcoin/Attestation/BtcAttestStore.KeyCoins.cs"] = 2, // Derived key counts from the vault coins.
            ["Bitcoin/Attestation/BtcAttestStore.KeptFree.cs"] = 1, // Derived, node-local: a vault's sum over its sweeps' coins, beside the key counts. In no snapshot, rebuilt from the coins at start and after a restore.
            ["Bitcoin/Attestation/BtcAttestStore.HeldByKey.cs"] = 3, // Derived, node-local, rebuilt from the coins.
            ["Bitcoin/Attestation/BtcAttestStore.Rekeys.cs"] = 2, // Derived, node-local, rebuilt from the keys.
            ["Bitcoin/Attestation/BtcAttestTxValidator.cs"] = 2,
            ["Bitcoin/Attestation/BtcReportOutage.cs"] = 5,
            ["Bitcoin/Attestation/FixedWithdrawal.cs"] = 2,
            ["Bitcoin/Attestation/VaultClaims.cs"] = 1,
            ["Bitcoin/Attestation/VaultFigures.cs"] = 2,
            ["Bitcoin/Controllers/BTCV2Controller.cs"] = 1,
            ["Bitcoin/FROST/FrostHolderIdentity.cs"] = 1,
            ["Bitcoin/FROST/Models/FrostSessions.cs"] = 5,
            ["Bitcoin/FROST/SignedRequestCarry.cs"] = 2,
            ["Bitcoin/Models/BitcoinAdnr.cs"] = 2,
            ["Bitcoin/Models/FrostSignedWithdrawalEvidence.cs"] = 2,
            ["Bitcoin/Models/TokenizedBitcoin.cs"] = 1,
            ["Bitcoin/Models/VBTCContractV2.cs"] = 3,
            ["Bitcoin/Services/VBTCWithdrawalStoreRebuildService.cs"] = 1,
            ["Controllers/DSTV1Controller.cs"] = 1,
            ["Data/BlockchainData.cs"] = 1,
            ["Data/DbContext.cs"] = 7,
            ["Data/StateData.cs"] = 1,
            ["Data/TransactionData.cs"] = 10,
            ["Models/Adnr.cs"] = 1,
            ["Models/DST/Bid.cs"] = 3,
            ["Models/SmartContractStateTrei.cs"] = 1,
            ["Models/SmartContracts/SmartContractMain.cs"] = 1,
            ["P2P/P2PBeaconServer.cs"] = 1,
            ["Privacy/PrivateTransactionValidatorService.cs"] = 1,
            ["Services/BlockTransactionValidatorService.cs"] = 1,
            ["Services/BlockValidatorService.cs"] = 3,
            ["Services/CheckpointAccumulator.cs"] = 21,
            ["Services/Finality.cs"] = 1,
            ["Services/SeatRollCallService.cs"] = 2,
            ["Services/SlashDigest.cs"] = 2,
            ["Services/SlashingEvidence.cs"] = 4,
            ["Services/SmartContractService.cs"] = 10, // this node's own upload queue
            ["Services/StartupService.cs"] = 9,
            ["Services/StateSnapshotService.cs"] = 11,
            ["Services/StateTreiStatusService.cs"] = 1,
            ["Services/TransactionValidatorService.cs"] = 1,
            ["Services/ValidatorService.cs"] = 6,
            ["Utilities/BlockRollbackUtility.cs"] = 6,
            ["Utilities/SnapshotRestoreUtility.cs"] = 2,
        };
    }
}
