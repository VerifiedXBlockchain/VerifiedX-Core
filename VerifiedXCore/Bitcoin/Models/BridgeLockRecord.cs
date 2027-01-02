using System;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// Tracks vBTC locked on VerifiedX for bridging to Base as vBTC.b ERC-20.
    /// Stored in DB_vBTC LiteDB collection.
    /// </summary>
    public class BridgeLockRecord
    {
        [BsonId]
        public long Id { get; set; }
        public string LockId { get; set; } = string.Empty;
        public string SmartContractUID { get; set; } = string.Empty;
        public string OwnerAddress { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public long AmountSats { get; set; }
        public string EvmDestination { get; set; } = string.Empty;
        /// <summary>VerifiedX VBTC_V2_BRIDGE_LOCK transaction hash (after broadcast).</summary>
        public string? VfxLockTxHash { get; set; }
        /// <summary>True after the lock is applied in the state trei (included in a block).</summary>
        public bool VfxLockConfirmedOnChain { get; set; }
        /// <summary>VFX block height when the lock TX was included (used as mint attestation nonce for VBTCb).</summary>
        public long VfxLockBlockHeight { get; set; }
        public string? BaseTxHash { get; set; }
        /// <summary>Set when burnForExit on Base is observed and the lock is released on VFX (demo bridge-back).</summary>
        public string? ExitBurnTxHash { get; set; }
        public BridgeLockStatus Status { get; set; } = BridgeLockStatus.Locked;
        public long CreatedAtUtc { get; set; }
        public long? RelayedAtUtc { get; set; }
        public long? FinalizedAtUtc { get; set; }
        public string? ErrorMessage { get; set; }

        public Dictionary<string, string>? ValidatorSignatures { get; set; }
        public int RequiredSignatures { get; set; }
        public long MintNonce { get; set; }
        /// <summary>The Base contract this node mints the lock on (set when the lock is made, or its mint first run here; empty on older records).</summary>
        public string? MintContract { get; set; }
        /// <summary>The Base account nonce this node's latest send of the lock's mint was given (null: never sent from here).</summary>
        public long? MintTxNonce { get; set; }
        /// <summary>How many times this node's recheck has taken the lock's mint up again without the holder asking.</summary>
        public int AutoRetries { get; set; }
        /// <summary>When the recheck next looks at the lock's mint (unix seconds); null when no look is planned.</summary>
        public long? NextAutoRetryAtUtc { get; set; }
        /// <summary>True once the recheck has used its last retry: the lock waits for the holder's retry, and an alarm was logged.</summary>
        public bool AutoRetryGaveUp { get; set; }
        public string? BtcExitDestination { get; set; }
        public string? BtcExitTxHash { get; set; }
        public decimal? BtcExitAmountSent { get; set; }
        public decimal? BtcExitFeePaid { get; set; }

        #region DB Constants
        private const string COLLECTION_NAME = "rsrv_bridge_locks";
        #endregion

        #region Static DB Methods

        public static ILiteCollection<BridgeLockRecord> GetCollection()
        {
            return DbContext.DB_vBTC.GetCollection<BridgeLockRecord>(COLLECTION_NAME);
        }

        /// <summary>
        /// The index on <see cref="LockId"/>. An id over 200 characters is under '|long': LiteDB refuses a key over 1,023 bytes, and
        /// the record's write with it, and a lock mined before ids were bounded can have such an id. A changed expression needs a
        /// new name: under this one LiteDB keeps the index it has.
        /// </summary>
        internal const string LockIdIndexExpression = "IIF(LENGTH($.LockId) <= 200, $.LockId, '|long')";
        internal const string LockIdIndexName = "LockIdShort";

        /// <summary>Indexes the store wherever its database is opened, over the records it already holds.</summary>
        internal static void EnsureIndexes(LiteDatabase db)
        {
            try { db.GetCollection(COLLECTION_NAME).EnsureIndex(LockIdIndexName, BsonExpression.Create(LockIdIndexExpression)); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Bridge lock id index: {ex.Message}", "BridgeLockRecord.EnsureIndexes()"); }
        }

        /// <summary>
        /// The record of a lock, its id compared as the database compares it; of several, the first by <see cref="Id"/>. Every
        /// look-up by lock id goes through here: a block asks once for each lock it makes or draws on, and this node's own locks
        /// are kept for good, so they are not all read for each. The answer is the same on a node that could not make the index.
        /// </summary>
        private static BridgeLockRecord? ByLockId(ILiteCollection<BridgeLockRecord> col, string? lockId)
        {
            if (lockId == null) return null;
            var collation = DbContext.DB_vBTC.Collation;
            return col.Find(DbQuery.In(LockIdIndexExpression, new BsonValue[] { lockId, "|long" }))
                .Where(x => x.LockId != null && collation.Compare(x.LockId, lockId) == 0)
                .OrderBy(x => x.Id)
                .FirstOrDefault();
        }

        public static BridgeLockRecord? GetByLockId(string lockId) => ByLockId(GetCollection(), lockId);

        public static List<BridgeLockRecord> GetBySmartContract(string scUID)
        {
            var col = GetCollection();
            return col.Find(x => x.SmartContractUID == scUID).ToList();
        }

        public static List<BridgeLockRecord> GetByOwner(string ownerAddress)
        {
            var col = GetCollection();
            return col.Find(x => x.OwnerAddress == ownerAddress).ToList();
        }

        public static List<BridgeLockRecord> GetByStatus(BridgeLockStatus status)
        {
            var col = GetCollection();
            return col.Find(x => x.Status == status).ToList();
        }

        /// <summary>Locks confirmed on VFX that still need validator mint attestations (V2).</summary>
        public static List<BridgeLockRecord> GetPendingV2Attestations()
        {
            if (!VerifiedXCore.Bitcoin.Services.BaseBridgeService.IsBridgeConfigured)
                return new List<BridgeLockRecord>();
            var col = GetCollection();
            return col.Find(x =>
                x.VfxLockConfirmedOnChain &&
                !string.IsNullOrEmpty(x.VfxLockTxHash) &&
                (x.Status == BridgeLockStatus.Locked || x.Status == BridgeLockStatus.AttestationPending)).ToList();
        }

        /// <summary>
        /// Local DB amounts still reserved in the UI before the VFX state trei reflects the lock
        /// (<see cref="VfxLockConfirmedOnChain"/> false). Once confirmed, transparent balance already
        /// includes the on-chain lock debit — do not double-subtract.
        /// </summary>
        public static decimal GetLockedAmount(string ownerAddress, string scUID)
        {
            var col = GetCollection();
            var active = col.Find(x =>
                x.OwnerAddress == ownerAddress &&
                x.SmartContractUID == scUID &&
                !x.VfxLockConfirmedOnChain &&
                (x.Status == BridgeLockStatus.Locked || x.Status == BridgeLockStatus.ProofSubmitted));
            return active.Sum(x => x.Amount);
        }

        /// <summary>
        /// Marks a lock record saved after its lock transaction may already have been applied (its send waits for the peers'
        /// answers, and a block can carry it meanwhile, when there was no record yet to mark): confirmed, with its height,
        /// when the chain holds the lock under this record's transaction. Block apply marks one saved before it.
        /// </summary>
        public static void MarkIfAlreadyApplied(BridgeLockRecord record)
        {
            if (VBTCBridgeLockState.GetByLockId(record.LockId) is { } applied
                && string.Equals(applied.LockTxHash, record.VfxLockTxHash, StringComparison.OrdinalIgnoreCase))
                TryMarkVfxLockConfirmed(record.LockId, applied.LockTxHash, applied.LockBlockHeight);
        }

        /// <summary>Called when a VBTC_V2_BRIDGE_LOCK is applied chain-wide (state trei update).</summary>
        public static bool TryMarkVfxLockConfirmed(string lockId, string vfxTxHash, long vfxBlockHeight = 0)
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            lock (Writes)
            try
            {
                var col = GetCollection();
                var r = ByLockId(col, lockId.Trim());
                if (r == null) return false;
                if (!string.IsNullOrEmpty(r.VfxLockTxHash) && !string.Equals(r.VfxLockTxHash, vfxTxHash, StringComparison.OrdinalIgnoreCase))
                    return false;
                r.VfxLockConfirmedOnChain = true;
                if (string.IsNullOrEmpty(r.VfxLockTxHash))
                    r.VfxLockTxHash = vfxTxHash;
                if (vfxBlockHeight > 0)
                    r.VfxLockBlockHeight = vfxBlockHeight;
                col.Update(r);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// One write of a lock at a time: every read-modify-write of the collection holds this, so no write is made from a
        /// copy read before another write landed.
        /// </summary>
        private static readonly object Writes = new();

        /// <summary>
        /// Writes the whole record, except the fields that say where its mint's sends stand on Base (<see cref="MintTxNonce"/>,
        /// <see cref="BaseTxHash"/>, <see cref="MintContract"/> and the recheck's <see cref="AutoRetries"/>,
        /// <see cref="NextAutoRetryAtUtc"/>, <see cref="AutoRetryGaveUp"/>): for a stored lock those are kept as stored, and
        /// copied into <paramref name="record"/>, because a caller's copy may have been read before a send. They change only
        /// through <see cref="Change"/> and <see cref="UpdateStatus"/>, which read the stored lock under the same lock.
        /// </summary>
        public static bool Save(BridgeLockRecord record)
        {
            lock (Writes)
            try
            {
                var col = GetCollection();
                var stored = string.IsNullOrEmpty(record.LockId) ? null : ByLockId(col, record.LockId);
                if (stored != null)
                {
                    record.MintTxNonce = stored.MintTxNonce;
                    record.BaseTxHash = stored.BaseTxHash;
                    record.MintContract = stored.MintContract;
                    record.AutoRetries = stored.AutoRetries;
                    record.NextAutoRetryAtUtc = stored.NextAutoRetryAtUtc;
                    record.AutoRetryGaveUp = stored.AutoRetryGaveUp;
                }
                col.Upsert(record);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool UpdateStatus(string lockId, BridgeLockStatus newStatus, string? baseTxHash = null, string? errorMessage = null)
        {
            lock (Writes)
            try
            {
                var col = GetCollection();
                var record = ByLockId(col, lockId);
                if (record == null) return false;

                record.Status = newStatus;
                if (baseTxHash != null) record.BaseTxHash = baseTxHash;
                if (errorMessage != null) record.ErrorMessage = errorMessage;

                if (newStatus == BridgeLockStatus.ProofSubmitted)
                    record.RelayedAtUtc = TimeUtil.GetTime();
                else if (newStatus == BridgeLockStatus.Minted || newStatus == BridgeLockStatus.MintedOnBase || newStatus == BridgeLockStatus.Redeemed || newStatus == BridgeLockStatus.Unlocked || newStatus == BridgeLockStatus.UnlockedOnVFX || newStatus == BridgeLockStatus.BTCExitComplete)
                    record.FinalizedAtUtc = TimeUtil.GetTime();

                col.Update(record);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Applies <paramref name="change"/> to the stored lock and writes it back. False when the lock is not stored or the write failed.</summary>
        public static bool Change(string lockId, Action<BridgeLockRecord> change)
        {
            lock (Writes)
            try
            {
                var col = GetCollection();
                var record = ByLockId(col, lockId);
                if (record == null) return false;
                change(record);
                return col.Update(record);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not update bridge lock {lockId}: {ex.Message}", "BridgeLockRecord.Change");
                return false;
            }
        }

        /// <summary>
        /// Validates a local <see cref="BridgeLockStatus.Minted"/> row against an <c>ExitBurned</c> event (before broadcasting VFX unlock).
        /// </summary>
        public static bool ValidateExitBurnMatchesMinted(string lockId, string burnerAddress, long amountSats)
        {
            try
            {
                var record = GetByLockId(lockId);
                if (record == null || (record.Status != BridgeLockStatus.Minted && record.Status != BridgeLockStatus.MintedOnBase)) return false;
                if (record.AmountSats != amountSats) return false;
                if (string.IsNullOrEmpty(burnerAddress) ||
                    !string.Equals(record.EvmDestination.Trim(), burnerAddress.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.IsNullOrEmpty(record.ExitBurnTxHash)) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// After a matching burn is seen and before/after <see cref="VBTCService.CreateBridgeUnlockTx"/>: mark local DB as redeeming.
        /// </summary>
        public static bool TryMarkRedeemingForExit(string lockId, string burnTxHash)
        {
            lock (Writes)
            try
            {
                var col = GetCollection();
                var record = ByLockId(col, lockId.Trim());
                if (record == null || (record.Status != BridgeLockStatus.Minted && record.Status != BridgeLockStatus.MintedOnBase)) return false;
                if (!string.IsNullOrEmpty(record.ExitBurnTxHash)) return false;

                record.Status = BridgeLockStatus.Redeeming;
                record.ExitBurnTxHash = burnTxHash;
                col.Update(record);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Called from <see cref="StateData"/> when <see cref="TransactionType.VBTC_V2_BRIDGE_UNLOCK"/> is applied on-chain.
        /// </summary>
        public static void FinalizeFromChainUnlockIfPending(string lockId)
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            lock (Writes)
            try
            {
                var col = GetCollection();
                var record = ByLockId(col, lockId.Trim());
                if (record == null || record.Status != BridgeLockStatus.Redeeming) return;

                record.Status = BridgeLockStatus.Unlocked;
                record.FinalizedAtUtc = TimeUtil.GetTime();
                col.Update(record);
            }
            catch
            {
            }
        }

        #endregion
    }

    public enum BridgeLockStatus
    {
        Locked = 0,
        ProofSubmitted = 1,
        Minted = 2,
        Redeeming = 3,
        Redeemed = 4,
        Unlocked = 5,
        Failed = 6,
        AttestationPending = 7,
        AttestationReady = 8,
        MintedOnBase = 9,
        ExitBurned = 10,
        UnlockedOnVFX = 11,
        BTCExitBurned = 12,
        BTCExitSigning = 13,
        BTCExitBroadcast = 14,
        BTCExitComplete = 15,
        Expired = 16
    }
}