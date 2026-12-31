using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using System.ComponentModel.DataAnnotations;
using VerifiedXCore.Bitcoin.Attestation;
using Transfers = System.Collections.Generic.List<(string Hash, string? ContractUID, decimal Amount)>;

namespace VerifiedXCore.Models
{
    public class ReserveTransactions
    {
        [BsonId]
        public Guid Id { get; set; }
        public string Hash { get; set; }
        public long ConfirmTimestamp { get; set; } //will not be valid till after this.
        public string FromAddress { get; set; }
        public string ToAddress { get; set; }
        public decimal Amount { get; set; }
        public long Nonce { get; set; }
        public decimal Fee { get; set; }
        public long Timestamp { get; set; }
        public string? Data { get; set; } = null;
        public long? UnlockTime { get; set; } = null;

        [StringLength(512)]
        public string Signature { get; set; }
        public long Height { get; set; }
        public TransactionType TransactionType { get; set; }
        public ReserveTransactionStatus ReserveTransactionStatus { get; set; }

        /// <summary>The transfer had a turn and is still recoverable, including a vault waiting for deposits to mature.</summary>
        public bool WaitedForCoins { get; set; }

        /// <summary>
        /// Block height at which this row was last written. Stamped by the typed overloads in
        /// <see cref="Extensions.StateTreiStampExtensions"/> and used by StateSnapshotService to copy only changed rows
        /// into snapshot slots. A row written before the field existed reads as 0.
        /// </summary>
        public long LastModifiedHeight { get; set; }


        #region Get ReserveTransactions DB
        /// <summary>
        /// Index key of a row due to settle: its unlock time while it is pending, the largest number otherwise. Settlement
        /// read every pending row each block through the status index, and a row's unlock time has no upper bound, so rows
        /// pending for good (one fee each) were read by every block on every node (fifth review, round 34).
        /// </summary>
        internal const string DueIndexExpression = "IIF($.ReserveTransactionStatus = 'Pending', $.ConfirmTimestamp, 9223372036854775807)";
        internal const string DueIndexName = "ReserveDue";
        /// <summary>The same key for the rows alone that hand a vault over after a recovery (StateData.HandoverHash), so that payments waiting past their time are not read for them.</summary>
        internal const string HandoverIndexExpression = "IIF($.ReserveTransactionStatus = 'Pending' AND IS_MATCH($.Hash, '^" + StateData.HandoverHash + "') = true, $.ConfirmTimestamp, 9223372036854775807)";
        internal const string HandoverIndexName = "ReserveHandover";

        /// <summary>
        /// The pending rows whose unlock time is before <paramref name="before"/> (the order is the caller's). Without those a recovery
        /// takes back when it comes to them (StateData.TakesBack): they stay due for as long as it goes on, and were built whole after
        /// every block of it, however many there are. What tells them apart is read of each, and nothing more.
        /// </summary>
        public static List<ReserveTransactions> DueRows(LiteDB.ILiteCollection<ReserveTransactions> col, long before)
        {
            var due = DbQuery.LT(DueIndexExpression, before);
            var recovering = ReserveRecovery.OpenByReserve();
            var rows = !ReserveRecovery.AnyOpen() ? col.Find(due)
                : col.Query().Where(due).Select("{ _id: $._id, FromAddress: $.FromAddress, Hash: $.Hash, ConfirmTimestamp: $.ConfirmTimestamp, TransactionType: $.TransactionType, WaitedForCoins: $.WaitedForCoins }").ToEnumerable()
                    .Where(row => !(recovering(row["FromAddress"].AsString) is { } recovery && StateData.TakesBack(recovery, LiteDB.BsonMapper.Global.ToObject<ReserveTransactions>(row))))
                    .Select(row => row["_id"]).ToList().Select(id => col.FindById(id)).Where(x => x != null);
            return rows.Where(x => x.ConfirmTimestamp < before && x.ReserveTransactionStatus == ReserveTransactionStatus.Pending).ToList();
        }

        /// <summary>Whether a pending row's unlock time is before <paramref name="before"/>.</summary>
        internal static bool AnyDue(LiteDB.ILiteCollection<ReserveTransactions> col, long before) => col.Exists(DbQuery.LT(DueIndexExpression, before));

        /// <summary>The pending rows whose time is before <paramref name="before"/> that hand a vault over after a recovery (StateData.LockedForHandoverWhileYoung); no recovery takes one back.</summary>
        internal static List<ReserveTransactions> HandoversDue(LiteDB.ILiteCollection<ReserveTransactions> col, long before) => col.Find(DbQuery.LT(HandoverIndexExpression, before)).ToList();

        public static LiteDB.ILiteCollection<ReserveTransactions>? GetReserveTransactionsDb()
        {
            try
            {
                var rTx = DbContext.DB_Reserve.GetCollection<ReserveTransactions>(DbContext.RSRV_RESERVE_TRANSACTIONS);
                return rTx;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "ReserveTransactions.GetReserveTransactionsDb()");
                return null;
            }

        }

        #endregion

        #region Get ReserveTransactionsCalledBack DB
        public static LiteDB.ILiteCollection<string>? GetReserveTransactionsCalledBackDb()
        {
            try
            {
                var rTx = DbContext.DB_Reserve.GetCollection<string>(DbContext.RSRV_RESERVE_TRANSACTIONS_CALLED_BACK);
                return rTx;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "ReserveTransactions.GetReserveTransactionsCalledBackDb()");
                return null;
            }

        }

        #endregion

        #region Get ReserveTransactions transaction
        /// <summary>Tests only: runs as the row is read for a block's apply (a fault of this node's storage).</summary>
        internal static Action? TestReadFault;

        /// <summary>
        /// The row a call-back names, for a block's apply. A fault of this node's storage is passed on, not read as "no
        /// such row": a call-back that found no row was skipped, the block counted as applied, and the row later settled
        /// to its payee here while peers refunded the sender. The apply catches it and reports the block's apply
        /// incomplete. The read takes nothing from the transaction but the hash, so any failure of it - a lock timeout, a
        /// corrupt page (LiteDB's own exceptions included) - is this node's storage, and is passed on as one.
        /// (Validation and the API keep GetTransactions, which reads any fault as "no such row" and so refuses.)
        /// </summary>
        public static ReserveTransactions? GetTransactionsForApply(string hash)
        {
            var db = GetReserveTransactionsDb() ?? throw new System.IO.IOException("The reserve transactions store is not open.");
            try
            {
                TestReadFault?.Invoke();
                return db.Query().Where(x => x.Hash == hash).FirstOrDefault();
            }
            catch (Exception ex) when (ex is not System.IO.IOException)
            {
                throw new System.IO.IOException($"Reserve transaction {hash} could not be read: {ex.Message}", ex);
            }
        }

        public static ReserveTransactions? GetTransactions(string hash)
        {
            try
            {
                var db = GetReserveTransactionsDb();
                var rec = db.Query().Where(x => x.Hash == hash).FirstOrDefault();
                if (rec != null)
                {
                    return rec;
                }
                return null;
            }
            catch (Exception ex)
            {

            }
            return null;
        }

        #endregion

        #region Get ReserveTransactions transaction list
        /// <summary>
        /// A reserve's rows, for Recover()'s apply (its only caller). Read whole here, and any failure of the read - a
        /// lock timeout, a corrupt page (LiteDB's own exceptions included), a store that is not open - is passed on as a
        /// fault of this node's storage: it was read as "no rows", so Recover() swept nothing on this node while its peers
        /// swept the reserve, and the block counted as applied. The apply reports it (StateData.RecoverReserveAccountTx).
        /// </summary>
        public static List<ReserveTransactions> GetTransactionList(string fromAddress)
        {
            var db = GetReserveTransactionsDb() ?? throw new System.IO.IOException("The reserve transactions store is not open.");
            try
            {
                TestReadFault?.Invoke();
                return db.Query().Where(x => x.FromAddress == fromAddress).ToList();
            }
            catch (Exception ex) when (ex is not System.IO.IOException)
            {
                throw new System.IO.IOException($"The rows of reserve {fromAddress} could not be read: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// A row's current state, for its settlement as it falls due. The read takes nothing but the row's own id, so any
        /// failure of it is this node's storage and is passed on as one (StateData.UpdateTreiFromReserve marks the state
        /// failed); it was read as a fault of no kind, and the settlement counted as applied with the row left behind.
        /// </summary>
        public static ReserveTransactions? GetRowForApply(LiteDB.ILiteCollection<ReserveTransactions>? col, Guid id)
        {
            if (col == null) throw new System.IO.IOException("The reserve transactions store is not open.");
            try
            {
                TestReadFault?.Invoke();
                return col.Query().Where(x => x.Id == id).FirstOrDefault();
            }
            catch (Exception ex) when (ex is not System.IO.IOException)
            {
                throw new System.IO.IOException($"Reserve row {id} could not be read: {ex.Message}", ex);
            }
        }

        #endregion

        #region Save Reserve Transactions
        /// <summary>
        /// Whether a row that waits was saved since this was last asked. A replay of blocks settles what has fallen due after each, and looks
        /// for it only from here on: by the transactions of the blocks it missed the rows a recovery writes for the vaults it hands over
        /// later (StateData.LockedForHandoverWhileYoung), in whatever block it comes to them.
        /// </summary>
        internal static bool PendingSaved()
        {
            var saved = Volatile.Read(ref _pendingSaved);
            if (saved) Volatile.Write(ref _pendingSaved, false);
            return saved;
        }
        private static bool _pendingSaved;

        /// <summary>Keeps the row unless one of its hash is kept already. False when it could not be written.</summary>
        public static bool SaveReserveTx(ReserveTransactions rTx)
        {
            try
            {
                var db = GetReserveTransactionsDb();
                var rec = db.FindOne(x => x.Hash == rTx.Hash);
                if(rec == null)
                {
                    if (rTx.ReserveTransactionStatus == ReserveTransactionStatus.Pending) Volatile.Write(ref _pendingSaved, true);
                    return db.InsertSafe(rTx) != null;
                }
                return true;
            }
            catch (Exception ex)
            {
                return false;
            }

        }

        #endregion

        #region Get pending vBTC V2 reserve-transfer total
        // The sender is already indexed. Use a non-address for plain payments and rows that no longer wait.
        internal const string PendingTransferIndexName = "PendingVaultTransfers";
        internal const string PendingTransferIndexExpression =
            "IIF($.ReserveTransactionStatus = 'Pending' AND $.TransactionType = 'VBTC_V2_TRANSFER', $.FromAddress, false)";

        internal static BsonExpression PendingTransfersFrom(string fromAddress) => DbQuery.EQ(PendingTransferIndexExpression, fromAddress);

        // Keep the parsed rows for one block check. The contract and the transfer to leave out
        // can differ on each call, so TotalOf still takes them from the caller.
        internal sealed class BlockReads : IDisposable
        {
            private readonly BlockReads? _outer = _current.Value;
            internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, (StoreRoom.CollectionRevision Writes,
                long Version, List<(string Hash, string? ContractUID, decimal Amount)> Rows)> BySender = new(StringComparer.Ordinal);
            internal volatile bool Closed;
            internal BlockReads() => _current.Value = this;
            public void Dispose()
            {
                Closed = true;
                BySender.Clear();
                _current.Value = _outer;
            }
        }
        private static readonly AsyncLocal<BlockReads?> _current = new();

        // Admissions alone may share a read. Each reserve store has its own revision and its own answers.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<StoreRoom.CollectionRevision, AdmissionReads> _admissions = new();

        /// <summary>Until the block finishes, arriving transfers can still use the view from before its writes.
        /// A proposal and a block judge them afresh. The block itself never waits for a sender's read.</summary>
        internal static IDisposable? ForABlocksWrites() =>
            DbContext.DB_Reserve is { } db && DbContext.ReserveWrites.TryGetValue(db, out var writes)
                ? _admissions.GetOrCreateValue(writes).Applying(writes) : null;

        private sealed class AdmissionReads : IDisposable
        {
            private readonly TwoGenerationCache<string, (long Version, Transfers Rows)> _senders =
                new(512, 262_144, entry => entry.Rows.Count, StringComparer.Ordinal); // senders and rows a generation
            private readonly HashSet<string> _reading = new(StringComparer.Ordinal);
            private int _blocks;
            private long _before;

            public IDisposable Applying(StoreRoom.CollectionRevision writes)
            {
                lock (_reading)
                {
                    if (_blocks++ == 0) _before = writes.Version;
                    return this;
                }
            }

            public void Dispose()
            {
                lock (_reading) --_blocks;
            }

            // A cold read during apply can serve the remaining admissions too. Once apply ends, every
            // committed or rolled back write has moved the revision past the one used here.
            private long? Version(StoreRoom.CollectionRevision writes) =>
                _blocks > 0 ? _before : writes.Pending ? null : writes.Version;

            public Transfers From(string sender, StoreRoom.CollectionRevision writes, Func<(Transfers Rows, bool Complete)> read)
            {
                long? version;
                lock (_reading)
                {
                    while (_reading.Contains(sender)) Monitor.Wait(_reading);
                    version = Version(writes);
                    if (version.HasValue && _senders.TryGet(sender, out var kept) && kept.Version == version) return kept.Rows;
                    _reading.Add(sender);
                }

                try
                {
                    var (rows, complete) = read();
                    if (complete && version.HasValue)
                    {
                        lock (_reading)
                            if (version == Version(writes)) _senders.Set(sender, (version.Value, rows));
                    }
                    return rows;
                }
                finally
                {
                    lock (_reading)
                    {
                        _reading.Remove(sender);
                        Monitor.PulseAll(_reading);
                    }
                }
            }
        }

        /// <summary>The in-flight (Pending) VBTC_V2_TRANSFERs from a reserve address of an amount above zero; none when they cannot be read.</summary>
        internal static List<(string Hash, string? ContractUID, decimal Amount)> PendingVBTCTransfers(string fromAddress)
        {
            var store = DbContext.DB_Reserve;
            try
            {
                var check = _current.Value;
                StoreRoom.CollectionRevision? writes = null;
                // A producer opens a non-admission scope over its choice. A block has a BlockReads of its own.
                var arriving = check == null && VaultFigureReads.InAdmission && !VaultFigureReads.OffForTests;
                if ((check != null || arriving) && store != null) DbContext.ReserveWrites.TryGetValue(store, out writes);
                if (arriving && writes != null && writes.TransactionWrite.Value == null)
                    return _admissions.GetOrCreateValue(writes).From(fromAddress, writes, Read);

                var version = writes?.Version ?? 0;
                // An explicit transaction may see an older snapshot or writes of its own.
                bool Stable() => check is { Closed: false } && store == DbContext.DB_Reserve && writes != null
                    && writes.TransactionWrite.Value == null && !writes.Pending && writes.Version == version;
                if (Stable() && check!.BySender.TryGetValue(fromAddress, out var prior)
                    && prior.Writes == writes && prior.Version == version) return prior.Rows;

                var (found, complete) = Read();
                if (complete && Stable()) check!.BySender[fromAddress] = (writes!, version, found);
                return found;
            }
            catch (Exception ex)
            {
                VerifiedXCore.Data.StateData.IsOutOfMemory(ex);
                ErrorLogUtility.LogError(ex.ToString(), "ReserveTransactions.PendingVBTCTransfers()");
                return new();
            }

            (Transfers, bool) Read()
            {
                var found = new Transfers();
                var db = GetReserveTransactionsDb();
                if (db == null) return (found, false);

                var complete = true;
                var pending = db.Find(PendingTransfersFrom(fromAddress)).ToList();
                foreach (var rtx in pending)
                {
                    if (string.IsNullOrEmpty(rtx.Data)) { complete = false; continue; }
                    try
                    {
                        var jobj = VerifiedXCore.Utilities.TextReads.ObjectParse(rtx.Data);
                        var amt = jobj["Amount"]?.ToObject<decimal?>();
                        if (amt.HasValue && amt.Value > 0) found.Add((rtx.Hash, jobj["ContractUID"]?.ToObject<string>(), amt.Value));
                    }
                    catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); complete = false; }
                }
                return (found, complete && store == DbContext.DB_Reserve);
            }
        }

        /// <summary>
        /// Sum of in-flight (Pending) VBTC_V2_TRANSFER amounts from a reserve address for one
        /// contract. Reserve vBTC sends defer the ledger debit until unlock, so consensus must
        /// subtract these from the spendable balance or the same balance could be spent
        /// repeatedly during the unlock window. Rows are written at block-apply on every node,
        /// so this is deterministic. excludeHash skips the TX being validated (replay safety).
        /// </summary>
        public static decimal GetPendingVBTCTransferTotal(string fromAddress, string scUID, string? excludeHash = null) =>
            TotalOf(PendingVBTCTransfers(fromAddress), scUID, excludeHash);

        /// <summary>What the transfers of one contract among <paramref name="transfers"/> (<see cref="PendingVBTCTransfers"/>) add up to.</summary>
        internal static decimal TotalOf(IEnumerable<(string Hash, string? Uid, decimal Amount)> transfers, string scUID, string? excludeHash = null)
        {
            decimal total = 0M;
            foreach (var (hash, uid, amount) in transfers)
            {
                if (excludeHash != null && hash == excludeHash) continue;
                if (uid != scUID) continue;
                try { total += amount; } catch (OverflowException) { }
            }
            return total;
        }

        #endregion

        #region Get ReserveTransactions transaction called back list
        public static bool GetTransactionsCalledBack(string hash)
        {
            try
            {
                var db = GetReserveTransactionsCalledBackDb();
                var rec = db.Query().Where(x => x == hash).FirstOrDefault();
                if (rec != null)
                {
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                return false;
            }
        }

        #endregion

        #region Save Reserve Transactions
        public static void SaveReserveTxCallBack(string rTxHash)
        {
            try
            {
                var db = GetReserveTransactionsCalledBackDb();
                var rec = db.FindOne(x => x == rTxHash);
                if (rec == null)
                {
                    db.InsertSafe(rTxHash);
                }
            }
            catch (Exception ex)
            {

            }

        }

        #endregion

    }
    public enum ReserveTransactionStatus
    {
        Pending,
        Confirmed,
        CalledBack,
        Recovered
    }

}
