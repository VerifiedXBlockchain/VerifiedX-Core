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
        /// From Globals.BridgeGiveBackMinimumHeight: give-backs of other locks this lock took in their place
        /// (<see cref="RestoreUnlocks"/>), each under the lock it came from (LockId) and its amount. A later give-back on this
        /// lock that finds less drawn than it returns gives the rest back to those locks, and no more than they hold here.
        /// Null when none.
        /// </summary>
        public List<PoolUnlockAllocation>? MovedIn { get; set; }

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
        /// Gives back what an exit reserved on one lock: a pass of one give-back (<see cref="RestoreUnlocks"/>). A lock in
        /// <paramref name="givingExitDrew"/> is not given another lock's give-back either.
        /// </summary>
        public static bool RestoreUnlock(string lockId, decimal restoreAmount, long restoreSats, long height, IReadOnlyCollection<string> givingExitDrew) =>
            RestoreUnlocks(new[] { (lockId, restoreAmount, restoreSats) }, height, givingExitDrew)[0];

        /// <summary>
        /// Gives back, in the block at <paramref name="height"/>, what one exit drew on its locks, in one pass: when it is
        /// failed by rule before anything was signed for it, when a part of it is closed void, or when a part returns a
        /// share. Each lock stays in use: nothing is wrong with it. Returns, for each give-back, whether it was given back.
        /// Below Globals.BridgeGiveBackMinimumHeight each lock is given back its own amount, in order, and a lock with less
        /// drawn than that is left with nothing drawn, as before. From that height a watched vault's part of the pass is
        /// worked out on copies of its locks (<see cref="PlaceOnVault"/>) and written once:
        /// <list type="bullet">
        /// <item>The give-backs that would each leave their lock with at least a satoshi and less than the vault's smallest
        /// position (BtcVaultLedger.MinPositionBtc), which no draw may leave, are added up and given to locks of the vault in
        /// turn, each up to what it has drawn: first the vault's other open locks that no exit able to give back has drawn
        /// on (<see cref="DrawnByReversibleExits"/>), then the pass's own such locks, by lock id each; only when none of
        /// those can hold it, the pass's own locks by lock id whoever drew on them, then the vault's other open locks by lock
        /// id whoever drew on them (never a closed lock of another owner, never a blacklisted one). Every lock but the last one given part
        /// is whole again, so one pass leaves at most one lock of the vault below the smallest position. What a lock takes
        /// for another is recorded on it (<see cref="MovedIn"/>).</item>
        /// <item>A give-back that finds less drawn on its lock than it returns takes what is drawn, and gives the rest back
        /// to the locks recorded there as having moved it in, up to what each moved; anything beyond those records is
        /// clamped, as before (it was never placed by this rule).</item>
        /// </list>
        /// When not all can be placed, with <paramref name="allOrNothing"/> nothing of that vault's part is written and its
        /// give-backs are reported as not given (a share given back this way stays owed); otherwise each lock is given back
        /// its own amount, clamped at what it has drawn, as below the height.
        /// </summary>
        public static bool[] RestoreUnlocks(IReadOnlyList<(string LockId, decimal Amount, long Sats)> giveBacks, long height, IReadOnlyCollection<string>? alsoNotGivenOthers = null,
            bool allOrNothing = false)
        {
            var col = GetCollection();
            var given = new bool[giveBacks.Count];
            var byVault = new SortedDictionary<string, List<int>>(StringComparer.Ordinal);
            var watched = new Dictionary<string, bool>(StringComparer.Ordinal);
            for (var i = 0; i < giveBacks.Count; i++)
            {
                var (lockId, amount, _) = giveBacks[i];
                var rec = col.FindOne(x => x.LockId == lockId);
                if (rec == null || amount <= 0) continue;
                var fromGate = height >= Globals.BridgeGiveBackMinimumHeight
                    && (watched.TryGetValue(rec.SmartContractUID, out var w) ? w : watched[rec.SmartContractUID] = Attestation.BtcAttestBalance.IsAttestedVault(rec.SmartContractUID));
                if (!fromGate)
                {
                    given[i] = GiveBack(col, rec, amount, giveBacks[i].Sats);
                    continue;
                }
                if (!byVault.TryGetValue(rec.SmartContractUID, out var onVault)) byVault[rec.SmartContractUID] = onVault = new List<int>();
                onVault.Add(i);
            }

            foreach (var (vault, onVault) in byVault)
            {
                if (PlaceOnVault(col, vault, onVault, giveBacks, height, alsoNotGivenOthers, allOrNothing) is { } placed)
                {
                    var ok = true;
                    foreach (var rec in placed.OrderBy(x => x.LockId, StringComparer.Ordinal)) ok &= Write(col, rec);
                    foreach (var i in onVault) given[i] = ok;
                    continue;
                }
                ErrorLogUtility.LogError($"Bridge give-back at {height} on vault {vault}: not all of it could be placed; " +
                    (allOrNothing ? "nothing is given back." : "given back lock by lock."), "VBTCBridgeLockState.RestoreUnlocks");
                if (allOrNothing) continue;
                foreach (var i in onVault)
                {
                    var (lockId, amount, sats) = giveBacks[i];
                    given[i] = col.FindOne(x => x.LockId == lockId) is { } rec && GiveBack(col, rec, amount, sats);
                }
            }
            return given;
        }

        /// <summary>
        /// A watched vault's part of a pass (<see cref="RestoreUnlocks"/>) worked out on copies of its locks: the copies it
        /// changed, or null when not all of it can be placed (with <paramref name="allOrNothing"/>, also when some of it
        /// would be clamped). Nothing is written here.
        /// </summary>
        private static List<VBTCBridgeLockState>? PlaceOnVault(ILiteCollection<VBTCBridgeLockState> col, string vault, List<int> onVault,
            IReadOnlyList<(string LockId, decimal Amount, long Sats)> giveBacks, long height, IReadOnlyCollection<string>? alsoNotGivenOthers, bool allOrNothing)
        {
            var copies = new Dictionary<string, VBTCBridgeLockState>(StringComparer.Ordinal);
            var changed = new HashSet<string>(StringComparer.Ordinal);
            VBTCBridgeLockState? Copy(string lockId) =>
                copies.TryGetValue(lockId, out var c) ? c : col.FindOne(x => x.LockId == lockId) is { } rec ? copies[lockId] = rec : null;
            VBTCBridgeLockState Current(VBTCBridgeLockState read) => copies.TryGetValue(read.LockId, out var c) ? c : copies[read.LockId] = read;
            void Take(VBTCBridgeLockState rec, decimal amount, long sats)
            {
                rec.UnlockedAmount -= amount;
                rec.UnlockedAmountSats -= sats;
                rec.IsUnlocked = false;
                changed.Add(rec.LockId);
            }
            static decimal AmountOf(long sats) => sats / Attestation.BtcAttestBalance.SatsPerBtc;

            // What is still to be placed, each amount under the lock it is the give-back of.
            var pending = new List<(string From, decimal Amount, long Sats)>();
            var own = new List<string>();
            foreach (var i in onVault)
            {
                var (lockId, amount, sats) = giveBacks[i];
                var rec = Copy(lockId)!;
                // Less drawn here than it returns: what this lock took in for others goes back to them, and no more; the lock
                // itself is given back what it has drawn.
                var room = RoomOf(rec);
                if (room < sats || rec.UnlockedAmount < amount)
                {
                    var beyond = sats - Math.Min(room, sats);
                    foreach (var moved in (rec.MovedIn ?? new List<PoolUnlockAllocation>()).ToList())
                    {
                        if (beyond <= 0) break;
                        var back = Math.Min(beyond, SatsOf(moved.UnlockAmount));
                        if (back <= 0) continue;
                        pending.Add((moved.LockId, AmountOf(back), back));
                        beyond -= back;
                        Unrecord(rec, moved.LockId, back);
                        changed.Add(rec.LockId);
                    }
                    if (beyond > 0)
                    {
                        if (allOrNothing) return null; // never placed by this rule: clamped, as before, unless asked not to
                        ErrorLogUtility.LogError($"Bridge give-back at {height}: lock {lockId} on vault {vault} has {beyond} sats less drawn than it is given back, none of it moved in by a give-back; clamped.", "VBTCBridgeLockState.PlaceOnVault");
                    }
                    sats = Math.Min(room, sats);
                    amount = sats == giveBacks[i].Sats && rec.UnlockedAmount >= amount ? amount : AmountOf(sats);
                    if (sats <= 0) continue;
                }
                if (!rec.IsBlacklisted && rec.RemainingAmount + amount is var left && left >= 0.00000001M && left < Attestation.BtcVaultLedger.MinPositionBtc)
                {
                    // Too small to reopen its lock alone: placed with the rest below.
                    if (!own.Contains(lockId, StringComparer.Ordinal)) own.Add(lockId);
                    pending.Add((lockId, amount, sats));
                    continue;
                }
                Take(rec, amount, sats);
            }

            var leftSats = pending.Sum(p => p.Sats);
            void Place(VBTCBridgeLockState rec)
            {
                var room = RoomOf(rec);
                for (var k = 0; k < pending.Count && room > 0; k++)
                {
                    var (from, amount, sats) = pending[k];
                    if (sats <= 0) continue;
                    var put = Math.Min(sats, room);
                    var putAmount = put == sats ? amount : AmountOf(put);
                    Take(rec, putAmount, put);
                    if (!string.Equals(from, rec.LockId, StringComparison.Ordinal)) Record(rec, from, vault, put);
                    pending[k] = (from, amount - putAmount, sats - put);
                    room -= put;
                    leftSats -= put;
                }
            }
            if (leftSats > 0)
            {
                // A pass-on goes first to the lock it came from, where it was drawn.
                foreach (var from in pending.Where(p => p.Sats > 0 && !own.Contains(p.From, StringComparer.Ordinal)).Select(p => p.From).Distinct(StringComparer.Ordinal).ToList())
                    if (Copy(from) is { IsBlacklisted: false } source) PlaceOnly(source, from);
                // Locks this pass reopened count as open, as they will be once it is written.
                var open = OpenLocksOf(vault).Select(Current).Concat(changed.Select(id => copies[id]).Where(x => !x.IsBlacklisted))
                    .GroupBy(x => x.LockId, StringComparer.Ordinal).Select(g => g.First()).ToList();
                if (leftSats > 0)
                    foreach (var taker in TakersOf(open, own.Select(Copy).Where(x => x != null).Select(x => x!).ToList(), vault, height, alsoNotGivenOthers))
                        if (leftSats > 0) Place(taker);
                // Then the pass's own locks, which it reopens, whole but for the last, even where an exit able to give back drew too.
                foreach (var id in own.OrderBy(x => x, StringComparer.Ordinal))
                    if (leftSats > 0 && Copy(id) is { IsBlacklisted: false } rec) Place(rec);
                // Last, the vault's other open locks, whoever drew on them: recorded there, so a later give-back that finds less
                // drawn gives it back. A closed lock of another owner is not reopened, and a blacklisted lock takes nothing.
                foreach (var rec in open.Where(x => !x.IsBlacklisted && !own.Contains(x.LockId, StringComparer.Ordinal)).OrderBy(x => x.LockId, StringComparer.Ordinal))
                    if (leftSats > 0) Place(rec);
            }
            void PlaceOnly(VBTCBridgeLockState rec, string from)
            {
                var room = RoomOf(rec);
                for (var k = 0; k < pending.Count && room > 0; k++)
                {
                    var (f, amount, sats) = pending[k];
                    if (sats <= 0 || !string.Equals(f, from, StringComparison.Ordinal)) continue;
                    var put = Math.Min(sats, room);
                    var putAmount = put == sats ? amount : AmountOf(put);
                    Take(rec, putAmount, put);
                    pending[k] = (f, amount - putAmount, sats - put);
                    room -= put;
                    leftSats -= put;
                }
            }
            return leftSats > 0 ? null : changed.Select(id => copies[id]).ToList();
        }

        /// <summary>Records on <paramref name="rec"/> that it took <paramref name="sats"/> of lock <paramref name="from"/>'s give-back.</summary>
        private static void Record(VBTCBridgeLockState rec, string from, string vault, long sats)
        {
            rec.MovedIn ??= new List<PoolUnlockAllocation>();
            var at = rec.MovedIn.FindIndex(m => string.Equals(m.LockId, from, StringComparison.Ordinal));
            if (at < 0) rec.MovedIn.Add(new PoolUnlockAllocation { LockId = from, SmartContractUID = vault, UnlockAmount = sats / Attestation.BtcAttestBalance.SatsPerBtc });
            else rec.MovedIn[at].UnlockAmount += sats / Attestation.BtcAttestBalance.SatsPerBtc;
        }

        /// <summary>Takes <paramref name="sats"/> off what <paramref name="rec"/> records having taken of lock <paramref name="from"/>.</summary>
        private static void Unrecord(VBTCBridgeLockState rec, string from, long sats)
        {
            if (rec.MovedIn == null) return;
            var at = rec.MovedIn.FindIndex(m => string.Equals(m.LockId, from, StringComparison.Ordinal));
            if (at < 0) return;
            rec.MovedIn[at].UnlockAmount -= sats / Attestation.BtcAttestBalance.SatsPerBtc;
            if (rec.MovedIn[at].UnlockAmount <= 0) rec.MovedIn.RemoveAt(at);
            if (rec.MovedIn.Count == 0) rec.MovedIn = null;
        }

        private static long SatsOf(decimal amount) => (long)Math.Round(amount * Attestation.BtcAttestBalance.SatsPerBtc);

        /// <summary>The satoshis a lock has drawn, as both its figures hold them: what a give-back can take off it.</summary>
        private static long RoomOf(VBTCBridgeLockState rec) =>
            Math.Max(0, Math.Min(rec.UnlockedAmountSats, (long)Math.Floor(rec.UnlockedAmount * Attestation.BtcAttestBalance.SatsPerBtc)));

        private static bool GiveBack(ILiteCollection<VBTCBridgeLockState> col, VBTCBridgeLockState rec, decimal amount, long sats)
        {
            rec.UnlockedAmount = Math.Max(0, rec.UnlockedAmount - amount);
            rec.UnlockedAmountSats = Math.Max(0, rec.UnlockedAmountSats - sats);
            rec.IsUnlocked = false;
            return Write(col, rec);
        }

        /// <summary>
        /// The locks of <paramref name="vault"/> that may take a pass's give-backs too small to reopen their own locks
        /// (<paramref name="own"/>), in the order they take them: those with something drawn that no exit able to give back
        /// on them has drawn on (<see cref="DrawnByReversibleExits"/>), so nothing given back later can find one drawn by
        /// less than it gives back. The vault's other open locks first, which stay open, by lock id; then the pass's own
        /// locks, which reopen, by lock id.
        /// </summary>
        private static List<VBTCBridgeLockState> TakersOf(IReadOnlyCollection<VBTCBridgeLockState> open, IReadOnlyCollection<VBTCBridgeLockState> own, string vault, long height,
            IReadOnlyCollection<string>? alsoNotGivenOthers)
        {
            static bool HasDrawn(VBTCBridgeLockState x) => !x.IsBlacklisted && RoomOf(x) > 0;
            var ownIds = own.Select(x => x.LockId).ToHashSet(StringComparer.Ordinal);
            var others = open.Where(x => !ownIds.Contains(x.LockId) && HasDrawn(x)).OrderBy(x => x.LockId, StringComparer.Ordinal).ToList();
            var owned = own.Where(HasDrawn).OrderBy(x => x.LockId, StringComparer.Ordinal).ToList();
            if (others.Count == 0 && owned.Count == 0) return others;
            var drawn = DrawnByReversibleExits(vault, height);
            if (alsoNotGivenOthers != null) drawn.UnionWith(alsoNotGivenOthers);
            return others.Concat(owned).Where(x => !drawn.Contains(x.LockId)).ToList();
        }

        /// <summary>
        /// The locks of vault <paramref name="scUID"/> drawn on by an exit that can still give back what it drew there: one
        /// with a part on the vault waiting or pinned, or settled by a Bitcoin spend fewer than
        /// <see cref="Attestation.BtcAttestRules.RewindWindowBlocks"/> blocks below the attested tip. A rewind can take back such
        /// a settlement (BtcWithdrawals.Unsettle; it replaces at most BtcAttestRules.MaxHeaders headers, BtcReportVerifier.VerifyRewind),
        /// and the part, voided or expired afterwards, gives back all it drew. A settled part whose spend is not found counts
        /// as within the window. Closed parts (void, expired) are final. Each exit's record is read by the burn id its parts
        /// hold (its key); a part whose record is not found adds nothing, which only changes where a give-back goes first.
        /// </summary>
        internal static HashSet<string> DrawnByReversibleExits(string scUID, long height)
        {
            var drawn = new HashSet<string>(StringComparer.Ordinal);
            var tip = Attestation.BtcAttestStore.GetMeta()?.TipHeight ?? 0;
            bool WithinTheWindow(Attestation.VaultWithdrawalRow part)
            {
                var paid = part.Pins.FirstOrDefault(p => p.Txid == part.SettledTxid);
                var spentIn = paid?.Inputs.Select(o => Attestation.BtcAttestStore.Coin(o)?.SpentInHeight ?? 0).DefaultIfEmpty(0).Max() ?? 0;
                return spentIn <= 0 || tip - spentIn < Attestation.BtcAttestRules.RewindWindowBlocks;
            }
            var parts = Attestation.BtcAttestStore.WithdrawalsOf(scUID, Attestation.VaultWithdrawalState.Waiting)
                .Concat(Attestation.BtcAttestStore.WithdrawalsOf(scUID, Attestation.VaultWithdrawalState.Pinned))
                .Concat(Attestation.BtcAttestStore.WithdrawalsOf(scUID, Attestation.VaultWithdrawalState.Settled).Where(p => p.IsBridgeExit && WithinTheWindow(p)));
            var exits = VBTCBridgeBtcExitState.GetCollection();
            foreach (var burn in parts.Where(p => p.IsBridgeExit && !string.IsNullOrEmpty(p.ExitBurnHash)).Select(p => p.ExitBurnHash!).Distinct(StringComparer.Ordinal))
                drawn.UnionWith(LocksDrawnBy(NodeStateFaultException.OnRead("the bridge exit records", () => exits.FindById(burn)), height));
            return drawn;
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
