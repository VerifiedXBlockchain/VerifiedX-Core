using System;
using System.Collections.Generic;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// Consensus bridge lock state for <see cref="TransactionType.VBTC_V2_BRIDGE_LOCK"/> /
    /// <see cref="TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK"/>. Replicated on every node when
    /// processing blocks (same pattern as <see cref="VBTCWithdrawalRequest"/>).
    /// 
    /// V3: Supports partial unlocks — a single lock can be consumed across multiple pool unlocks.
    /// </summary>
    public class VBTCBridgeLockState
    {
        [BsonId]
        public string LockId { get; set; } = string.Empty;

        public string SmartContractUID { get; set; } = string.Empty;
        public string OwnerAddress { get; set; } = string.Empty;
        
        /// <summary>Original locked amount in BTC.</summary>
        public decimal Amount { get; set; }
        /// <summary>Original locked amount in satoshis.</summary>
        public long AmountSats { get; set; }
        
        /// <summary>Total amount already unlocked (via pool unlocks). Initially 0.</summary>
        public decimal UnlockedAmount { get; set; }
        /// <summary>Total sats already unlocked. Initially 0.</summary>
        public long UnlockedAmountSats { get; set; }
        
        public string EvmDestination { get; set; } = string.Empty;
        public string LockTxHash { get; set; } = string.Empty;
        public long LockTimestamp { get; set; }
        /// <summary>The block that carried the lock (0 for a row written before this was recorded).</summary>
        public long LockBlockHeight { get; set; }

        /// <summary>True when fully consumed (UnlockedAmount >= Amount).</summary>
        public bool IsUnlocked { get; set; }
        public string? UnlockTxHash { get; set; }
        public string? ExitBurnTxHash { get; set; }

        /// <summary>
        /// When true, this lock is permanently excluded from FIFO allocation.
        /// Set on-chain via VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL when FROST signing
        /// fails because the contract's deposit UTXO is unspendable.
        /// </summary>
        public bool IsBlacklisted { get; set; }

        /// <summary>Reason the lock was blacklisted (for diagnostics).</summary>
        public string? BlacklistReason { get; set; }

        /// <summary>The block that last wrote the row (StateWriteContext.StampHeight): the snapshot copies the rows changed since a slot's height.</summary>
        public long LastModifiedHeight { get; set; }

        /// <summary>Remaining BTC available to unlock.</summary>
        [BsonIgnore]
        public decimal RemainingAmount => Amount - UnlockedAmount;

        /// <summary>Remaining sats available to unlock.</summary>
        [BsonIgnore]
        public long RemainingAmountSats => AmountSats - UnlockedAmountSats;

        public const string CollectionName = "rsrv_vbtc_bridge_locks";

        public static ILiteCollection<VBTCBridgeLockState> GetCollection()
        {
            var c = DbContext.DB_VBTCWithdrawalRequests.GetCollection<VBTCBridgeLockState>(CollectionName);
            c.EnsureIndex(x => x.OwnerAddress, false);
            c.EnsureIndex(x => x.ExitBurnTxHash, false); // the locks an exit drew: whether a burn was used reads only these
            c.EnsureIndex(OpenLockIndexName, OpenLockIndexExpression, false); // a vault's open locks: unlocked ones are never read
            c.EnsureIndex(x => x.IsUnlocked, false); // the Bitcoin still locked for vBTC.b (BridgeLockCeiling) reads only these
            c.EnsureIndex(LockVaultIndexName, LockVaultIndexExpression, false); // whether a vault UID has any lock, open or closed
            return c;
        }

        /// <summary>
        /// Writes a lock row (an update, or the insert of a new one): every write of this store goes here, so the holder
        /// count's claims move with it (VaultClaims, from Globals.VaultFiguresHeight).
        /// </summary>
        private static bool Write(ILiteCollection<VBTCBridgeLockState> col, VBTCBridgeLockState rec, bool insert = false)
        {
            var before = !insert && VerifiedXCore.Bitcoin.Attestation.VaultFigures.Built() ? col.FindById(rec.LockId) : null;
            rec.LastModifiedHeight = StateWriteContext.StampHeight; // the snapshot copies the rows changed since a slot's height
            try
            {
                var written = insert ? col.Insert(rec) != null : col.Update(rec);
                if (written) VerifiedXCore.Bitcoin.Attestation.VaultClaims.OnLockSaved(before, rec);
                return written;
            }
            finally { NoteChanged(); }
        }

        private static long _changes;

        /// <summary>How many times the store has been written or replaced in this process: a reader that keeps a figure
        /// derived from the locks (BridgeLockCeiling.LockedSats) reads it again once this moves.</summary>
        internal static long Changes => Interlocked.Read(ref _changes);

        /// <summary>Marks the store changed: every write here, and a wipe or a restore that replaces its rows.</summary>
        internal static void NoteChanged() => Interlocked.Increment(ref _changes);

        /// <summary>
        /// The index on a lock's vault UID, open or closed: the UID when it is at most 200 characters, '|long' for a longer
        /// one (LiteDB refuses a key over 1,023 bytes, which is why the plain index on the field was dropped in round 34).
        /// </summary>
        internal const string LockVaultIndexExpression = "IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, '|long')";
        internal const string LockVaultIndexName = "LockVault";

        /// <summary>
        /// Whether any lock, open or closed, names a vault UID equal to <paramref name="scUID"/> as the database compares
        /// it. Read through <see cref="LockVaultIndexExpression"/>: the locks keyed under the UID, and those of a UID too
        /// long to key, each checked against it. A UID the index does not key (empty, or over 200 characters) is read as
        /// before. The same answer as reading every lock.
        /// </summary>
        public static bool AnyOfVault(string? scUID)
        {
            var col = GetCollection();
            if (string.IsNullOrEmpty(scUID) || scUID.Length > 200)
                return col.Exists(x => x.SmartContractUID == scUID);
            var collation = DbContext.DB_VBTCWithdrawalRequests.Collation;
            // Each lock found is checked against the UID: the key '|long' is also a UID anyone could ask about.
            return col.Find(LiteDB.Query.EQ(LockVaultIndexExpression, scUID)).Concat(col.Find(LiteDB.Query.EQ(LockVaultIndexExpression, "|long")))
                .Any(x => !string.IsNullOrEmpty(x.SmartContractUID) && collation.Compare(x.SmartContractUID, scUID) == 0);
        }

        /// <summary>
        /// The index on a lock that is still open (not unlocked, not blacklisted): its vault UID when that is at most 200
        /// characters; every closed lock under one key and an open lock of a longer UID under another, neither a UID.
        /// </summary>
        internal const string OpenLockIndexExpression = "IIF($.IsUnlocked = true OR $.IsBlacklisted = true, '|closed', IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, '|long'))";
        internal const string OpenLockIndexName = "OpenLockVault";

        /// <summary>
        /// The vault's locks that are neither unlocked nor blacklisted, whose vault UID equals <paramref name="scUID"/> as the
        /// database compares it. Read through <see cref="OpenLockIndexExpression"/>, so a vault's closed locks (kept for
        /// good) are not loaded: the open locks keyed under the UID, and every open lock of a UID too long to key (one that
        /// can still compare equal to a short UID, as one padded with characters the collation passes over), each checked
        /// against the UID. A UID asked for that the index does not key (empty, or over 200 characters) is read as before.
        /// </summary>
        public static List<VBTCBridgeLockState> OpenLocksOf(string? scUID)
        {
            var col = GetCollection();
            if (string.IsNullOrEmpty(scUID) || scUID.Length > 200)
                return col.Find(x => x.SmartContractUID == scUID).Where(x => !x.IsUnlocked && !x.IsBlacklisted).ToList();
            var collation = DbContext.DB_VBTCWithdrawalRequests.Collation;
            return col.Find(LiteDB.Query.EQ(OpenLockIndexExpression, scUID))
                .Concat(col.Find(LiteDB.Query.EQ(OpenLockIndexExpression, "|long")))
                .GroupBy(x => x.LockId, StringComparer.Ordinal).Select(g => g.First())
                .Where(x => !x.IsUnlocked && !x.IsBlacklisted && !string.IsNullOrEmpty(x.SmartContractUID) && collation.Compare(x.SmartContractUID, scUID) == 0)
                .ToList();
        }

        public static VBTCBridgeLockState? GetByLockId(string lockId)
        {
            if (string.IsNullOrWhiteSpace(lockId) || DbContext.DB_VBTCWithdrawalRequests == null) return null; // no store at all holds nothing
            // A store that cannot be read throws: "no such lock" is an answer only from a store read in full.
            return NodeStateFaultException.OnRead("the bridge locks", () => GetCollection().FindOne(x => x.LockId == lockId.Trim()));
        }

        /// <summary>
        /// Returns all locks that still have remaining balance, ordered by LockTimestamp ASC (FIFO).
        /// Used by pool-based unlock to select inputs.
        /// </summary>
        public static List<VBTCBridgeLockState> GetAvailableLocksFIFO()
        {
            return GetCollection()
                .Find(x => !x.IsUnlocked && !x.IsBlacklisted)
                .Where(x => x.RemainingAmount > 0)
                .OrderBy(x => x.LockTimestamp)
                .ToList();
        }

        /// <summary>
        /// Why no new Base mint may be signed against <paramref name="chainLock"/>, or null when one may. A blacklisted lock
        /// pays no pool unlock and no Bitcoin exit, so vBTC.b minted against it would be supply that no lock can redeem:
        /// burns would then outrun the locks able to pay them. A lock that is fully drawn may still back its mint (the pool
        /// is shared, so its amount paid someone else's burn). A blacklisted lock that is given back may be minted again.
        /// </summary>
        public static string? MintRefusal(VBTCBridgeLockState chainLock) =>
            chainLock.IsBlacklisted
                ? $"Bridge lock {chainLock.LockId} is blacklisted ({chainLock.BlacklistReason}): it pays no exit, so no mint is signed against it."
                : null;

        /// <summary>
        /// Blacklist a lock on-chain, preventing it from being selected for future FIFO allocations.
        /// Also reverses the partial unlock so the deducted amount is restored (but remains blacklisted).
        /// </summary>
        public static bool BlacklistLock(string lockId, decimal restoreAmount, long restoreSats, string reason)
        {
            var col = GetCollection();
            var rec = col.FindOne(x => x.LockId == lockId);
            if (rec == null) return false;

            rec.IsBlacklisted = true;
            rec.BlacklistReason = reason;

            // Restore the previously deducted amount
            if (restoreAmount > 0)
            {
                rec.UnlockedAmount = Math.Max(0, rec.UnlockedAmount - restoreAmount);
                rec.UnlockedAmountSats = Math.Max(0, rec.UnlockedAmountSats - restoreSats);
                rec.IsUnlocked = false; // un-mark fully consumed since we restored
            }

            return Write(col, rec);
        }

        /// <summary>
        /// Once, at Globals.BridgeVoidKeepsLocksHeight: the locks a voided exit part blacklisted before it (their amounts
        /// were restored then) are given back for use, as a void from that height gives them back.
        /// </summary>
        public static int GiveBackVoidBlacklisted()
        {
            var col = GetCollection();
            var voided = col.Find(x => x.IsBlacklisted).Where(x => x.BlacklistReason != null && x.BlacklistReason.StartsWith("exit voided:", StringComparison.Ordinal)).ToList();
            foreach (var rec in voided)
            {
                rec.IsBlacklisted = false;
                rec.BlacklistReason += $" (given back at {Globals.BridgeVoidKeepsLocksHeight})";
                Write(col, rec);
            }
            return voided.Count;
        }

        /// <summary>
        /// Once, at Globals.BridgeFailKeepsLocksHeight: the locks a failed older-vault exit blacklisted before it (their
        /// amounts were restored then) are given back for use, as a failure from that height gives them back.
        /// </summary>
        public static int GiveBackFailBlacklisted()
        {
            var col = GetCollection();
            var failed = col.Find(x => x.IsBlacklisted).Where(x => x.BlacklistReason != null && x.BlacklistReason.StartsWith("FROST fail:", StringComparison.Ordinal)).ToList();
            foreach (var rec in failed)
            {
                rec.IsBlacklisted = false;
                rec.BlacklistReason += $" (given back at {Globals.BridgeFailKeepsLocksHeight})";
                Write(col, rec);
            }
            return failed.Count;
        }

        /// <summary>
        /// Gives back what an exit reserved on a lock when that exit is failed by rule before anything was signed for
        /// it, in the block at <paramref name="height"/>. The lock stays in use: nothing is wrong with it. From
        /// Globals.BridgeGiveBackMinimumHeight, a give-back that would leave a lock on a watched vault with at least a
        /// satoshi and less than the vault's smallest position (BtcVaultLedger.MinPositionBtc), which no draw may leave,
        /// goes to another open lock of the vault that has at least as much drawn (the first by lock id), and the lock
        /// stays as it is; only when there is none is the lock itself given it back. A lock an exit not yet finished drew
        /// on (<see cref="ReservedByOpenExits"/>) is not given it, nor one the giving exit itself drew on
        /// (<paramref name="givingExitDrew"/>, <see cref="LocksDrawnBy"/>): that exit may still give back what it drew
        /// there, as the giving one may later in the same pass, and what it gives back is held to the lock's drawn amount.
        /// </summary>
        public static bool RestoreUnlock(string lockId, decimal restoreAmount, long restoreSats, long height, IReadOnlyCollection<string> givingExitDrew)
        {
            var col = GetCollection();
            var rec = col.FindOne(x => x.LockId == lockId);
            if (rec == null || restoreAmount <= 0) return false;
            if (height >= Globals.BridgeGiveBackMinimumHeight && !rec.IsBlacklisted
                && rec.RemainingAmount + restoreAmount is var left && left >= 0.00000001M && left < Attestation.BtcVaultLedger.MinPositionBtc
                && Attestation.BtcAttestBalance.IsAttestedVault(rec.SmartContractUID)
                && OpenLocksOf(rec.SmartContractUID)
                    .Where(x => !string.Equals(x.LockId, lockId, StringComparison.Ordinal) && x.UnlockedAmount >= restoreAmount && x.UnlockedAmountSats >= restoreSats)
                    .OrderBy(x => x.LockId, StringComparer.Ordinal).ToList() is { Count: > 0 } candidates
                && ReservedByOpenExits(rec.SmartContractUID, height) is var reserved
                && candidates.FirstOrDefault(x => !reserved.Contains(x.LockId) && !givingExitDrew.Contains(x.LockId, StringComparer.Ordinal)) is { } instead)
                rec = instead;
            rec.UnlockedAmount = Math.Max(0, rec.UnlockedAmount - restoreAmount);
            rec.UnlockedAmountSats = Math.Max(0, rec.UnlockedAmountSats - restoreSats);
            rec.IsUnlocked = false;
            return Write(col, rec);
        }

        /// <summary>
        /// The locks of vault <paramref name="scUID"/> that an exit may still give back to: those its exits drew whose parts
        /// on the vault are waiting, pinned, or settled with a share still owed back, read from the vault's open withdrawal
        /// rows (as BtcVaultLedger.OpenClaimants reads them) and each exit's drawn allocations.
        /// </summary>
        internal static HashSet<string> ReservedByOpenExits(string scUID, long height)
        {
            var reserved = new HashSet<string>(StringComparer.Ordinal);
            var parts = Attestation.BtcAttestStore.WithdrawalsOf(scUID, Attestation.VaultWithdrawalState.Waiting)
                .Concat(Attestation.BtcAttestStore.WithdrawalsOf(scUID, Attestation.VaultWithdrawalState.Pinned))
                .Concat(Attestation.BtcAttestStore.SharesStillOwed(scUID));
            foreach (var burn in parts.Where(p => p.IsBridgeExit && !string.IsNullOrEmpty(p.ExitBurnHash)).Select(p => p.ExitBurnHash!).Distinct(StringComparer.Ordinal))
                reserved.UnionWith(LocksDrawnBy(VBTCBridgeBtcExitState.GetByBurnHash(burn), height));
            return reserved;
        }

        /// <summary>The locks an exit drew on, as its give-backs name them (BtcWithdrawals.GivenBackAllocationsOf); empty for none.</summary>
        public static HashSet<string> LocksDrawnBy(VBTCBridgeBtcExitState? exit, long height) =>
            Attestation.BtcWithdrawals.GivenBackAllocationsOf(exit, height).Select(a => a.LockId).Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// Returns the total amount of vBTC currently available in the bridge lock pool.
        /// </summary>
        public static decimal GetTotalAvailableAmount()
        {
            var locks = GetCollection().Find(x => !x.IsUnlocked && !x.IsBlacklisted).ToList();
            return locks.Sum(x => x.RemainingAmount);
        }

        public enum LockInsert { Inserted, AlreadyPresent, Failed }

        /// <summary>Runs just before a lock row is inserted; a test throws from it to stand for a storage fault.</summary>
        internal static Action<VBTCBridgeLockState>? InsertStepForTests;

        /// <summary>
        /// Inserts the lock row when a bridge lock TX is applied in <see cref="StateData"/>. A row already under the lock id is
        /// a replay (<see cref="LockInsert.AlreadyPresent"/>); a storage fault is reported through
        /// <see cref="StateData.NoteApplyStepFailed"/>, so this node stops as a failed apply, and returns
        /// <see cref="LockInsert.Failed"/>.
        /// </summary>
        public static LockInsert InsertFromLockTx(Transaction tx, string scUID, string lockId, decimal amount, long amountSats, string evmDestination, long blockHeight = 0)
        {
            try
            {
                lockId = lockId.Trim();
                if (GetByLockId(lockId) != null)
                    return LockInsert.AlreadyPresent;

                var rec = new VBTCBridgeLockState
                {
                    LockId = lockId,
                    SmartContractUID = scUID,
                    OwnerAddress = tx.FromAddress,
                    Amount = amount,
                    AmountSats = amountSats,
                    UnlockedAmount = 0,
                    UnlockedAmountSats = 0,
                    EvmDestination = evmDestination.Trim(),
                    LockTxHash = tx.Hash,
                    LockTimestamp = tx.Timestamp,
                    LockBlockHeight = blockHeight,
                    IsUnlocked = false
                };
                InsertStepForTests?.Invoke(rec);
                Write(GetCollection(), rec, insert: true);
                return LockInsert.Inserted;
            }
            catch (Exception ex)
            {
                StateData.NoteApplyStepFailed(tx.Height, ex);
                ErrorLogUtility.LogError($"InsertFromLockTx: lock {lockId} not written: {ex.Message}", "VBTCBridgeLockState.InsertFromLockTx");
                return LockInsert.Failed;
            }
        }

        /// <summary>Insert when a bridge lock TX is applied in <see cref="StateData"/>; true only when the row was written now.</summary>
        public static bool TryInsertFromLockTx(Transaction tx, string scUID, string lockId, decimal amount, long amountSats, string evmDestination, long blockHeight = 0) =>
            InsertFromLockTx(tx, scUID, lockId, amount, amountSats, evmDestination, blockHeight) == LockInsert.Inserted;

        /// <summary>
        /// Apply a partial or full unlock to this lock record (pool-based unlock).
        /// Returns true if successfully applied.
        /// </summary>
        public static bool ApplyPartialUnlock(string lockId, decimal unlockAmount, long unlockAmountSats)
        {
            try
            {
                var rec = GetByLockId(lockId);
                if (rec == null || rec.IsUnlocked) return false;

                if (unlockAmount > rec.RemainingAmount || unlockAmountSats > rec.RemainingAmountSats)
                {
                    ErrorLogUtility.LogError(
                        $"ApplyPartialUnlock: unlock amount {unlockAmount} exceeds remaining {rec.RemainingAmount} for lock {lockId}",
                        "VBTCBridgeLockState.ApplyPartialUnlock");
                    return false;
                }

                rec.UnlockedAmount += unlockAmount;
                rec.UnlockedAmountSats += unlockAmountSats;

                // Mark fully consumed
                if (rec.UnlockedAmount >= rec.Amount || rec.UnlockedAmountSats >= rec.AmountSats)
                    rec.IsUnlocked = true;

                Write(GetCollection(), rec);
                return true;
            }
            catch (Exception ex)
            {
                StateData.NoteApplyStepFailed(StateWriteContext.StampHeight, ex); // a fault of this node's storage stops it as a failed apply
                ErrorLogUtility.LogError($"ApplyPartialUnlock error: {ex.Message}", "VBTCBridgeLockState.ApplyPartialUnlock");
                return false;
            }
        }

        /// <summary>Called after tokenization credit is applied for an unlock TX (legacy single-lock path).</summary>
        public static bool TryFinalizeUnlock(Transaction tx, VBTCBridgeLockState rec, string exitBurnTxHash)
        {
            try
            {
                if (rec.IsUnlocked)
                    return false;
                rec.IsUnlocked = true;
                rec.UnlockedAmount = rec.Amount;
                rec.UnlockedAmountSats = rec.AmountSats;
                rec.UnlockTxHash = tx.Hash;
                rec.ExitBurnTxHash = exitBurnTxHash.Trim();
                Write(GetCollection(), rec);
                return true;
            }
            catch (Exception ex)
            {
                StateData.NoteApplyStepFailed(tx.Height, ex); // a fault of this node's storage stops it as a failed apply
                ErrorLogUtility.LogError($"TryFinalizeUnlock: lock {rec.LockId} not written: {ex.Message}", "VBTCBridgeLockState.TryFinalizeUnlock");
                return false;
            }
        }
    }
}
