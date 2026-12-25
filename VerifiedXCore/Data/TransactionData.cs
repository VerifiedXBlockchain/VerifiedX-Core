using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Utilities;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Extensions;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Services;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using System.Xml.Linq;
using VerifiedXCore.Bitcoin.Models;

namespace VerifiedXCore.Data
{
    internal class TransactionData
    {
        public static bool GenesisTransactionsCreated = false;
        public static async Task CreateGenesisTransction()
        {
            if (GenesisTransactionsCreated != true)
            {
                var trxPool = TransactionData.GetPool();
                await trxPool.DeleteAllSafeAsync();
                var timeStamp = TimeUtil.GetTime();

                var balanceSheet = GenesisBalanceUtility.GenesisBalances();
                foreach(var item in balanceSheet)
                {
                    var addr = item.Key;
                    var balance = item.Value;
                    var gTrx = new Transaction
                    {
                        Amount = balance,
                        Height = 0,
                        FromAddress = "rbx_genesis_transaction",
                        ToAddress = addr,
                        Fee = 0,
                        Hash = "", //this will be built down below. showing just to make this clear.
                        Timestamp = timeStamp,
                        Signature = "COINBASE_TX",
                        TransactionType = TransactionType.TX,
                        Nonce = 0
                    };

                    gTrx.Build();

                    AddToPool(gTrx);

                }

            }

        }
        public static async Task AddTxToWallet(Transaction transaction, bool subtract = false)
        {
            var txs = GetAll();
            var txCheck = txs.FindOne(x => x.Hash == transaction.Hash);
            if(txCheck== null)
            {
                Transaction tx = new Transaction { 
                    Height = transaction.Height,
                    Hash = transaction.Hash,
                    Amount = transaction.Amount,
                    FromAddress = transaction.FromAddress,
                    ToAddress = transaction.ToAddress,
                    Fee = transaction.Fee,
                    Data = transaction.Data,
                    Nonce = transaction.Nonce,
                    Signature = transaction.Signature,
                    Timestamp = transaction.Timestamp,
                    TransactionRating = transaction.TransactionRating,
                    TransactionStatus = transaction.TransactionStatus,
                    TransactionType = transaction.TransactionType,
                    UnlockTime = transaction.UnlockTime
                };
                if (subtract)
                {
                    tx.Amount = (tx.Amount * -1M);
                    tx.Fee = (tx.Fee * -1M);
                }
                    
                await txs.InsertSafeAsync(tx);
            }
        }

        public static async Task UpdateTxStatusAndHeightXXXX(Transaction transaction, TransactionStatus txStatus, long blockHeight, bool sameWalletTX = false, bool isReserveSend = false)
        {
            var txs = GetAll();
            var txCheck = txs.FindOne(x => x.Hash == transaction.Hash);
            if(!sameWalletTX)
            {
                if (txCheck == null)
                {
                    //posible sub needed
                    transaction.Id = new LiteDB.ObjectId();
                    transaction.TransactionStatus = txStatus;
                    transaction.Height = blockHeight;
                    await txs.InsertSafeAsync(transaction);
                    var account = AccountData.GetSingleAccount(transaction.FromAddress);
                    if (account != null)
                    {
                        var accountDb = AccountData.GetAccounts();
                        var stateTrei = StateData.GetSpecificAccountStateTrei(account.Address);
                        if (stateTrei != null)
                        {
                            account.Balance = stateTrei.Balance;
                            await accountDb.UpdateSafeAsync(account);
                        }
                    }
                }
                else
                {
                    txCheck.TransactionStatus = txStatus;
                    txCheck.Height = blockHeight;
                    await txs.UpdateSafeAsync(txCheck);
                }
            }
            else
            {
                if(txCheck != null)
                {
                    if(txCheck.Amount < 0)
                    {
                        transaction.Id = new LiteDB.ObjectId();
                        transaction.TransactionStatus = txStatus;
                        transaction.Height = blockHeight;
                        transaction.Amount = transaction.Amount < 0 ? transaction.Amount * -1.0M : transaction.Amount;
                        transaction.Fee = transaction.Fee < 0 ? transaction.Fee * -1.0M : transaction.Fee;
                        await txs.InsertSafeAsync(transaction);

                        var account = AccountData.GetSingleAccount(transaction.FromAddress);
                        if (account != null)
                        {
                            var accountDb = AccountData.GetAccounts();
                            var stateTrei = StateData.GetSpecificAccountStateTrei(account.Address);
                            if (stateTrei != null)
                            {
                                account.Balance = stateTrei.Balance;
                                await accountDb.UpdateSafeAsync(account);
                            }
                        }
                    }
                }
            }
            
        }

        public static async Task UpdateTxStatusAndHeight(Transaction transaction, TransactionStatus txStatus, long blockHeight, bool sameWalletTX = false)
        {
            var txs = GetAll();
            var txCheck = txs.FindOne(x => x.Hash == transaction.Hash);
            if (!sameWalletTX)
            {
                if (txCheck == null)
                {
                    //posible sub needed
                    transaction.Id = new LiteDB.ObjectId();
                    transaction.TransactionStatus = txStatus;
                    transaction.Height = blockHeight;
                    await txs.InsertSafeAsync(transaction);
                    var account = AccountData.GetSingleAccount(transaction.FromAddress);
                    var rAccount = ReserveAccount.GetReserveAccountSingle(transaction.FromAddress);
                    if (account != null)
                    {
                        var accountDb = AccountData.GetAccounts();
                        var stateTrei = StateData.GetSpecificAccountStateTrei(account.Address);
                        if (stateTrei != null)
                        {
                            account.Balance = stateTrei.Balance;
                            await accountDb.UpdateSafeAsync(account);
                        }
                    }
                    if(rAccount != null)
                    {
                        var stateTrei = StateData.GetSpecificAccountStateTrei(rAccount.Address);
                        if (stateTrei != null)
                        {
                            rAccount.AvailableBalance = stateTrei.Balance;
                            rAccount.LockedBalance = stateTrei.LockedBalance;
                            await ReserveAccount.SaveReserveAccount(rAccount);
                        }
                    }
                }
                else
                {
                    txCheck.TransactionStatus = txStatus;
                    txCheck.Height = blockHeight;
                    await txs.UpdateSafeAsync(txCheck);
                }
            }
            else
            {
                if (txCheck != null)
                {
                    if (txCheck.Amount < 0)
                    {
                        transaction.Id = new LiteDB.ObjectId();
                        transaction.TransactionStatus = txStatus;
                        transaction.Height = blockHeight;
                        transaction.Amount = transaction.Amount < 0 ? transaction.Amount * -1.0M : transaction.Amount;
                        transaction.Fee = transaction.Fee < 0 ? transaction.Fee * -1.0M : transaction.Fee;
                        await txs.InsertSafeAsync(transaction);

                        var account = AccountData.GetSingleAccount(transaction.FromAddress);
                        var rAccount = ReserveAccount.GetReserveAccountSingle(transaction.FromAddress);

                        if (account != null)
                        {
                            var accountDb = AccountData.GetAccounts();
                            var stateTrei = StateData.GetSpecificAccountStateTrei(account.Address);
                            if (stateTrei != null)
                            {
                                account.Balance = stateTrei.Balance;
                                await accountDb.UpdateSafeAsync(account);
                            }
                        }

                        if (rAccount != null)
                        {
                            var stateTrei = StateData.GetSpecificAccountStateTrei(rAccount.Address);
                            if (stateTrei != null)
                            {
                                rAccount.AvailableBalance = stateTrei.Balance;
                                rAccount.LockedBalance = stateTrei.LockedBalance;
                                await ReserveAccount.SaveReserveAccount(rAccount);
                            }
                        }
                    }
                }
            }

        }

        public static async Task UpdateWalletTXTask()
        {
            var txs = GetAll();
            var txList = txs.Find(x => x.TransactionStatus == TransactionStatus.Pending).ToList();
            foreach(var tx in txList)
            {
                try
                {
                    var isTXCrafted = await HasTxBeenCraftedIntoBlock(tx);
                    if (isTXCrafted)
                    {
                        tx.TransactionStatus = TransactionStatus.Success;
                        await txs.UpdateSafeAsync(tx);
                    }
                    else
                    {
                        var isStale = await IsTxTimestampStale(tx);
                        if (isStale)
                        {
                            tx.TransactionStatus = TransactionStatus.Failed;
                            await txs.UpdateSafeAsync(tx);
                            var account = AccountData.GetSingleAccount(tx.FromAddress);
                            if (account != null)
                            {
                                var accountDb = AccountData.GetAccounts();
                                var stateTrei = StateData.GetSpecificAccountStateTrei(account.Address);
                                if (stateTrei != null)
                                {
                                    account.Balance = stateTrei.Balance;
                                    await accountDb.UpdateSafeAsync(account);
                                }
                            }
                        }

                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Unknown Error: {ex.ToString()}", "TransactionData.UpdateWalletTXTask()");
                }
            }
        }

        public static async Task<bool> HasTxBeenCraftedIntoBlock(Transaction tx)
        {
            if (Globals.MemBlocks.Any())
            {
                var txExist = Globals.MemBlocks.ContainsKey(tx.Hash);
                if (txExist == true)
                {
                    return true;
                }
            }
            if(!string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                if (Globals.NetworkBlockQueue.Any())
                {
                    // Only a queued block above the tip: one at a height that is already in the chain did not win it.
                    var tip = Globals.LastBlock.Height;
                    foreach (var block in Globals.NetworkBlockQueue.Where(x => x.Key > tip))
                    {
                        var txExist = block.Value.Transactions.Where(x => x.Hash == tx.Hash).FirstOrDefault();
                        if (txExist != null)
                            return true;
                    }
                }
            }

            return false;
        }

        // HAL-068 Fix: Centralized timestamp staleness validation with configurable thresholds
        public static async Task<bool> IsTxTimestampStale(Transaction tx, bool allowHistorical = false)
        {
            // Skip validation during block sync/verification of historical transactions
            if (allowHistorical)
                return false;

            var currentTime = TimeUtil.GetTime();
            var timeDiff = currentTime - tx.Timestamp;
            
            // Check if transaction is too old (exceeds max age). A withdrawal request this validator signed for and holds
            // over a rewind is kept past it: a key holder's block may still carry it (LedgerIntegrityRules.AgedWithdrawalRequestRefusal).
            if (timeDiff > Globals.MaxTxAgeSeconds)
                return !VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.KeepsPastTheAgeLimit(tx);
            
            // Check if transaction timestamp is too far in the future (clock skew protection)
            if (timeDiff < -Globals.MaxFutureSkewSeconds)
                return true;

            return false;
        }

        /// <summary>Puts this node's own transaction in the mempool. False when it was not put there: it conflicts with a
        /// pooled one, it would take its sender past a per-sender limit, or the insert failed.</summary>
        /// <summary>The start of every reason <see cref="SubmitOwnTransaction"/> gives for a transaction its mempool did not take.</summary>
        public const string MempoolRefusedPrefix = "This node's mempool did not take the transaction";

        /// <summary>Whether a failure reason is this node's mempool refusing a transaction (a conflict that can clear), not a rule.</summary>
        public static bool IsMempoolRefusal(string? reason) => reason != null && reason.StartsWith(MempoolRefusedPrefix, StringComparison.Ordinal);

        /// <summary>
        /// Sends a transaction this node made and signed: into its own mempool first, and only once the mempool takes it into
        /// its wallet, its local balance (less <paramref name="debit"/> on <paramref name="balanceAddress"/>) and out to its
        /// peers. A sender that did those whatever the mempool said reported a transaction as sent that its own node had
        /// refused, so the work behind it (a bridge burn, say) was marked done and not tried again. Null when it was sent;
        /// otherwise why not, starting with <see cref="MempoolRefusedPrefix"/>.
        /// </summary>
        public static async Task<string?> SubmitOwnTransaction(Transaction transaction, string balanceAddress, decimal debit)
        {
            if (!await AddToPool(transaction, oneWaitingPerSender: true))
            {
                var limit = MempoolEvictionUtility.SenderLimitRefusal(transaction);
                return limit == null ? $"{MempoolRefusedPrefix} (it conflicts with one already waiting)." : $"{MempoolRefusedPrefix}: {limit}";
            }
            await AddTxToWallet(transaction, true);
            await AccountData.UpdateLocalBalance(balanceAddress, debit);
            await VerifiedXCore.P2P.P2PClient.SendTXMempool(transaction);
            return null;
        }

        /// <summary>
        /// Sends a reserve's Recover() this node made, as <see cref="SubmitOwnTransaction"/> sends a transaction, and waits for
        /// what the peers answer it (P2PClient.SendTXMempoolAndHear): a Recover() is dead ten minutes after it is signed, so its
        /// owner is told when it went nowhere. Null when a peer took it; otherwise why not, and whether it waits in this node's
        /// mempool. Nothing is recorded or sent when this node's own mempool does not take it.
        /// </summary>
        public static async Task<string?> SubmitOwnRecover(Transaction transaction)
        {
            if (!await AddToPool(transaction))
                return "this node's mempool did not take it";
            await AddTxToWallet(transaction, true);
            ReserveAccount.UpdateOnlyBalance(transaction.FromAddress, transaction.Fee + transaction.Amount);
            return (await VerifiedXCore.P2P.P2PClient.SendTXMempoolAndHear(transaction)).NoneTookReason() is { } noneTook
                ? $"{noneTook}. It waits in this node's mempool only"
                : null;
        }

        /// <param name="oneWaitingPerSender">This node's own transaction: once nonces are enforced it is not put beside another
        /// of its sender's waiting transactions (AccountStateTrei.NonceForOwnTransaction), judged under the admission lock, so
        /// one put in the pool while this one was being built and checked keeps the nonce.</param>
        public static async Task<bool> AddToPool(Transaction transaction, bool oneWaitingPerSender = false)
        {
            var TransactionPool = GetPool();

            // A block is built only from rated transactions (MempoolSizeUtility). A peer rates what it receives; the
            // routes of this node that send their own (every vBTC route, local and raw) did not, so this node never
            // put the transactions sent through it in its own blocks and left them to its peers (on a network of one
            // validator, to nobody). Rated here when the sender has not (third pass, 14 October 2026).
            if (transaction.TransactionRating == null)
            {
                try { transaction.TransactionRating = await TransactionRatingService.GetTransactionRating(transaction); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Rating transaction {transaction.Hash} failed: {ex.Message}", "TransactionData.AddToPool()"); }
            }

            if (IsPoolConflict(transaction))
                return false;

            // Under the admission lock, as TryAdmitAndInsert: this node's own submissions arriving together cannot all pass
            // a per-sender limit before any of them is in the pool.
            lock (MempoolEvictionUtility.AdmitLock)
            {
                if (MempoolEvictionUtility.SenderLimitRefusal(transaction) is { } overLimit)
                {
                    LogUtility.Log($"[Mempool] Not adding {transaction.Hash}: {overLimit}", "TransactionData.AddToPool()");
                    return false;
                }
                if (oneWaitingPerSender && AccountStateTrei.NonceForOwnTransaction(transaction.FromAddress).Waits is { } waits)
                {
                    LogUtility.Log($"[Mempool] Not adding {transaction.Hash}: {waits}", "TransactionData.AddToPool()");
                    return false;
                }
                if (TransactionPool.InsertSafe(transaction) == null)
                    return false;
                MempoolSizeUtility.ReadAhead(transaction);
                VerifiedXCore.Trillium.ContractAdmissionReads.NotePooled(transaction);
                VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.DropCopiesReplacedBy(transaction);
                MempoolEvictionUtility.GiveWayToRecover(transaction, TransactionPool);
                return true;
            }
        }

        /// <summary>
        /// A waiting transaction as the checks of one sender's waiting transactions read it: what identifies it, its kind and
        /// its amounts, without its Data. Those checks count, sum or pick a sender's rows by kind, and a row's Data can be
        /// tens of kilobytes (some kinds have no per-sender limit), so each check reads these fields only and reads a row
        /// whole only when it reads that row's Data. Node-local.
        /// </summary>
        internal sealed record WaitingRow(LiteDB.ObjectId Id, string Hash, string FromAddress, TransactionType TransactionType,
            decimal Amount, decimal Fee, long Nonce, string Signature, TransactionRating? TransactionRating)
        {
            /// <summary>This row as a transaction with no Data, for a rule that reads nothing else of it.</summary>
            public Transaction WithoutData() => new()
            {
                Id = Id, Hash = Hash, FromAddress = FromAddress, TransactionType = TransactionType, Amount = Amount, Fee = Fee, Nonce = Nonce,
                Signature = Signature, TransactionRating = TransactionRating,
            };
        }

        /// <summary>
        /// The rows of <paramref name="pool"/> that <paramref name="filter"/> selects, in the order a Find with the same filter
        /// returns them, read without their Data: the store reads only the fields the filter and the row name.
        /// </summary>
        internal static List<WaitingRow> WaitingRows(LiteDB.ILiteCollection<Transaction> pool, System.Linq.Expressions.Expression<Func<Transaction, bool>> filter)
        {
            // Mapped by the pool's own mapper, as a Find maps a row (text kept as stored).
            var mapper = DbContext.DB_Mempool?.Mapper ?? LiteDB.BsonMapper.Global;
            return pool.Query().Where(filter)
                .Select(WaitingRowFields)
                .ToEnumerable()
                .Select(doc => mapper.ToObject<Transaction>(doc))
                .Select(x => new WaitingRow(x.Id, x.Hash, x.FromAddress, x.TransactionType, x.Amount, x.Fee, x.Nonce, x.Signature, x.TransactionRating))
                .ToList();
        }

        private static readonly LiteDB.BsonExpression WaitingRowFields =
            LiteDB.BsonExpression.Create("{ _id, Hash, FromAddress, TransactionType, Amount, Fee, Nonce, Signature, TransactionRating }");

        /// <summary>The whole transactions of <paramref name="rows"/>, in their order; a row deleted since it was read is left out.</summary>
        internal static List<Transaction> WholeRows(LiteDB.ILiteCollection<Transaction> pool, IEnumerable<WaitingRow> rows)
        {
            var whole = new List<Transaction>();
            foreach (var row in rows)
                if (pool.FindById(row.Id) is { } tx)
                    whole.Add(tx);
            return whole;
        }

        /// <summary>A waiting transaction's token-vote key (LedgerIntegrityRules.TokenVoteKey), null when it carries none.</summary>
        internal sealed record TokenVoteKeyRead(string? Key);

        /// <summary>The token-vote keys of waiting transactions, read once for each tip (TokenVoteKey reads at the tip + 1).</summary>
        internal static readonly PerTipCache<TokenVoteKeyRead> WaitingTokenVoteKeyReads = new();

        /// <summary>
        /// The token-vote keys of <paramref name="tx"/>'s sender's other waiting transactions, read at
        /// <paramref name="height"/> (admission: the tip + 1). Only the kinds a vote is sent as are read
        /// (LedgerIntegrityRules.TokenVoteKey reads no other), each one's Data once for each tip.
        /// </summary>
        internal static HashSet<string> WaitingTokenVoteKeys(Transaction tx, long height)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var pool = GetPool();
            if (pool == null) return keys;
            foreach (var row in WaitingRows(pool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash)
                         .Where(w => LedgerIntegrityRules.ContractFunctionTypes.Contains(w.TransactionType)))
            {
                var read = WaitingTokenVoteKeyReads.Get(row.Hash, out var readAt);
                if (read == null)
                {
                    if (pool.FindById(row.Id) is not { } whole) continue;
                    read = new TokenVoteKeyRead(LedgerIntegrityRules.TokenVoteKey(whole, height));
                    WaitingTokenVoteKeyReads.Put(row.Hash, read, readAt);
                }
                if (read.Key != null) keys.Add(read.Key);
            }
            return keys;
        }

        /// <summary>
        /// Bridge locks from <paramref name="tx"/>'s sender waiting in the mempool ahead of it: every other one for a
        /// transaction not in the pool, and for one that is, those that arrived before it (by row id, which this node
        /// assigns on insert; an id the transaction carries in is not used).
        /// </summary>
        internal static int BridgeLocksAhead(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx.FromAddress)) return 0;
            var pool = GetPool();
            if (pool == null) return 0;
            var locks = WaitingRows(pool, x => x.FromAddress == tx.FromAddress)
                .Where(x => x.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK && x.FromAddress == tx.FromAddress)
                .ToList();
            var own = locks.FirstOrDefault(x => x.Hash == tx.Hash && x.Signature == tx.Signature);
            var ahead = locks.Where(x => x.Hash != tx.Hash && (own == null || x.Id.CompareTo(own.Id) < 0)).ToList();
            // At the limit, those the sender no longer holds enough for are not counted.
            return ahead.Count < TransactionValidatorService.MaxPendingBridgeLocksPerSender ? ahead.Count : SameBlockDebitGuard.StillCovered(ahead, pool).Count;
        }

        /// <summary>
        /// Whether <paramref name="transaction"/> conflicts with a transaction already in the mempool: an EXIT_TO_BTC on the
        /// same Base burn or lock, or a second POOL_UNLOCK for one burn. Every route that inserts a submitted transaction
        /// asks this first.
        /// </summary>
        internal static bool IsPoolConflict(Transaction transaction)
        {
            var TransactionPool = GetPool();

            // ===== EXIT_TO_BTC MEMPOOL CONFLICT DETECTION =====
            // Reject EXIT_TO_BTC transactions that overlap with existing mempool TXs
            // on BaseBurnTxHash or LockId to prevent double-spend of FIFO allocations.
            if (transaction.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC)
            {
                try
                {
                    var existingExitTxs = TransactionPool.Find(x =>
                        x.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC &&
                        x.Hash != transaction.Hash).ToList();

                    if (existingExitTxs.Any())
                    {
                        // A burn is one burn under any spelling of its id, as the block's guard reads it (BridgeIntraBlockGuard).
                        var newBurnHash = VBTCBridgeConsumedBurn.Normalize(ExtractBaseBurnTxHashFromExitTx(transaction));
                        var newLockIds = ExtractLockIdsFromExitTx(transaction);

                        foreach (var existing in existingExitTxs)
                        {
                            // Reject if same BaseBurnTxHash (duplicate burn handling)
                            if (!string.IsNullOrEmpty(newBurnHash))
                            {
                                var existingBurnHash = VBTCBridgeConsumedBurn.Normalize(ExtractBaseBurnTxHashFromExitTx(existing));
                                if (VBTCBridgeConsumedBurn.Overlaps(newBurnHash, existingBurnHash))
                                {
                                    LogUtility.Log($"[Mempool] Rejecting EXIT_TO_BTC {transaction.Hash}: duplicate BaseBurnTxHash {newBurnHash} already in mempool ({existing.Hash})",
                                        "TransactionData.AddToPool()");
                                    return true;
                                }
                            }

                            // Reject if overlapping lock IDs
                            if (newLockIds.Any())
                            {
                                var existingLockIds = ExtractLockIdsFromExitTx(existing);
                                if (newLockIds.Intersect(existingLockIds).Any())
                                {
                                    LogUtility.Log($"[Mempool] Rejecting EXIT_TO_BTC {transaction.Hash}: overlapping lock IDs with mempool TX {existing.Hash}",
                                        "TransactionData.AddToPool()");
                                    return true;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"[Mempool] EXIT_TO_BTC conflict check error (allowing TX): {ex.Message}", "TransactionData.AddToPool()");
                }
            }

            // ===== POOL_UNLOCK MEMPOOL DUPLICATE DETECTION =====
            // A Base burn is single-use; refuse a second pool unlock for the same ExitBurnTxHash.
            if (transaction.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK)
            {
                try
                {
                    var newBurnHash = ExtractExitBurnTxHashFromPoolUnlockTx(transaction);
                    if (!string.IsNullOrEmpty(newBurnHash))
                    {
                        var dup = TransactionPool.Find(x =>
                                x.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK &&
                                x.Hash != transaction.Hash)
                            .Any(x => string.Equals(ExtractExitBurnTxHashFromPoolUnlockTx(x), newBurnHash, StringComparison.OrdinalIgnoreCase));
                        if (dup)
                        {
                            LogUtility.Log($"[Mempool] Rejecting POOL_UNLOCK {transaction.Hash}: duplicate ExitBurnTxHash {newBurnHash} already in mempool",
                                "TransactionData.AddToPool()");
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"[Mempool] POOL_UNLOCK conflict check error (allowing TX): {ex.Message}", "TransactionData.AddToPool()");
                }
            }

            return false;
        }

        /// <summary>
        /// Extract ExitBurnTxHash from a POOL_UNLOCK transaction's Data field.
        /// </summary>
        private static string ExtractExitBurnTxHashFromPoolUnlockTx(Transaction tx)
        {
            try
            {
                if (string.IsNullOrEmpty(tx.Data)) return "";
                var obj = JObject.Parse(tx.Data);
                return obj["ExitBurnTxHash"]?.ToString() ?? "";
            }
            catch { return ""; }
        }

        /// <summary>
        /// Extract BaseBurnTxHash from an EXIT_TO_BTC transaction's Data field.
        /// </summary>
        private static string ExtractBaseBurnTxHashFromExitTx(Transaction tx)
        {
            try
            {
                if (string.IsNullOrEmpty(tx.Data)) return "";
                var obj = JObject.Parse(tx.Data);
                return obj["BaseBurnTxHash"]?.ToString() ?? "";
            }
            catch { return ""; }
        }

        /// <summary>
        /// Extract all LockIds from an EXIT_TO_BTC transaction's Allocations array.
        /// </summary>
        private static HashSet<string> ExtractLockIdsFromExitTx(Transaction tx)
        {
            var lockIds = new HashSet<string>();
            try
            {
                if (string.IsNullOrEmpty(tx.Data)) return lockIds;
                var obj = JObject.Parse(tx.Data);
                var allocations = obj["Allocations"] as JArray;
                if (allocations != null)
                {
                    foreach (var alloc in allocations)
                    {
                        var lockId = alloc["LockId"]?.ToString();
                        if (!string.IsNullOrEmpty(lockId))
                            lockIds.Add(lockId);
                    }
                }
            }
            catch { }
            return lockIds;
        }

        /// <summary>Call when a transaction is removed from the mempool so private nullifier reservations can be cleared.</summary>
        public static void ReleasePrivateMempoolNullifiersForTx(string txHash) =>
            MempoolNullifierTracker.ReleaseClaimsForTxHash(txHash);

        /// <summary>
        /// Removes from the mempool the transaction a received copy was refused as, and releases its nullifier claims. Only
        /// a row identical to that copy (same hash, signature and hashed fields) is removed: a different transaction that
        /// carries the same hash and signature is not the one refused, and its refusal says nothing about the pooled row.
        /// <paramref name="verdict"/>: why it was refused, where its judgement refused it (it is not in a block, nor rated out).
        /// </summary>
        public static int RemoveRefusedFromPool(LiteDB.ILiteCollection<Transaction> mempool, Transaction received, string? verdict = null)
        {
            var removed = 0;
            foreach (var row in mempool.Find(x => x.Hash == received.Hash && x.Signature == received.Signature).ToList())
            {
                if (SameHashedFields(row, received) && mempool.DeleteSafe(row.Id))
                    removed++;
            }
            if (removed > 0)
            {
                ReleasePrivateMempoolNullifiersForTx(received.Hash);
                if (verdict != null && !PoolContractReads.WaitsForAnAnswer(verdict)) VerifiedXCore.Trillium.ContractAdmissionReads.NoteRefusedFromPool(received);
            }
            return removed;
        }

        // Field by field and case-sensitive: the hash preimage concatenates fields without separators, so two transactions
        // can share it, and the mempool lookup ignores case.
        private static bool SameHashedFields(Transaction a, Transaction b) =>
            string.Equals(a.Hash, b.Hash, StringComparison.Ordinal)
            && string.Equals(a.Signature, b.Signature, StringComparison.Ordinal)
            && a.Timestamp == b.Timestamp
            && string.Equals(a.FromAddress, b.FromAddress, StringComparison.Ordinal)
            && string.Equals(a.ToAddress, b.ToAddress, StringComparison.Ordinal)
            && a.Amount.ToString() == b.Amount.ToString()
            && a.Fee.ToString() == b.Fee.ToString()
            && a.Nonce == b.Nonce
            && a.TransactionType == b.TransactionType
            && string.Equals(a.Data, b.Data, StringComparison.Ordinal)
            && a.UnlockTime == b.UnlockTime;

        public static LiteDB.ILiteCollection<Transaction> GetPool()
        {
            try
            {
                var collection = DbContext.DB_Mempool.GetCollection<Transaction>(DbContext.RSRV_TRANSACTION_POOL);
                return collection;
            }
            catch(Exception ex)
            {
                DbContext.Rollback("TransactionData.GetPool()");
                return null;
            }
            
        }

        public static async Task ClearMempool()
        {
            var pool = GetPool();

            await pool.DeleteAllSafeAsync();
        }
        public static void PrintMemPool()
        {
            var pool = GetPool();
            if(pool.Count() != 0)
            {
                var txs = pool.FindAll().ToList();
                foreach(var tx in txs)
                {
                    var rating = tx.TransactionRating != null ? tx.TransactionRating.ToString() : "NA";
                    var txString = "From: " + tx.FromAddress + " | To: " + tx.ToAddress + " | Amount: " + tx.Amount.ToString() + " | Fee: " + tx.Fee.ToString()
                        + " | TX ID: " + tx.Hash + " | Timestamp: " + tx.Timestamp.ToString() + " | Rating: " + rating;
                    Console.WriteLine(txString);
                }
            }
            else
            {
                Console.WriteLine("No Transactions in your mempool");
            }
        }
        public static List<Transaction>? GetMempool()
        {
            var pool = GetPool();
            if (pool != null)
            {
                var txs = pool.FindAll().ToList();
                if(txs.Count() != 0)
                {
                    return txs;
                }
            }
            else
            {
                return null;
            }

            return null;
        }

        /// <summary>The Bitcoin address a BTC name create or transfer gives a name to; null for any other call.</summary>
        internal static string? BtcNameTargetAddress(string? function, JObject call) =>
            function == "BTCAdnrCreate()" ? (string?)call["BTCAddress"]
            : function == "BTCAdnrTransfer()" ? (string?)call["BTCToAddress"] : null;

        /// <summary>
        /// Name (ADNR) and shop (DSTR) registrations in the order this node first saw them, each in a slot one of them held:
        /// the pool is sorted by the sender's Timestamp, so a registration backdated by up to the age limit sorted ahead of
        /// an earlier one for the same name, which was then dropped. A pool row's id is made when it is inserted. Everything
        /// else keeps its place. Producer-local: no block's validity changes.
        /// </summary>
        /// <summary>
        /// Of the pool's ADNR transactions naming one name, or DSTR transactions naming one shop URL (any case), the one this
        /// node saw first; later ones for it stay in the pool and wait for a later block. Everything else passes as it is.
        /// Producer-local: no block's validity changes.
        /// </summary>
        internal static List<Transaction> EarliestRegistrationPerName(List<Transaction> pool)
        {
            var claims = pool.Select(t => (Tx: t, Name: ClaimOf(t))).ToList();
            var earliest = new Dictionary<string, Transaction>(StringComparer.Ordinal);
            foreach (var (t, name) in claims)
                if (name.Length > 0
                    && (!earliest.TryGetValue(name, out var kept) || (t.Id ?? LiteDB.ObjectId.Empty).CompareTo(kept.Id ?? LiteDB.ObjectId.Empty) < 0))
                    earliest[name] = t;
            return claims.Where(c => c.Name.Length == 0 || ReferenceEquals(earliest[c.Name], c.Tx)).Select(c => c.Tx).ToList();
        }

        /// <summary>
        /// What <see cref="EarliestRegistrationPerName"/> keys a transaction by, empty when it claims nothing: a name (ADNR) and a
        /// shop URL (DSTR) are claimed first come, so each is keyed by what it claims.
        /// </summary>
        internal static string ClaimOf(Transaction t) => string.IsNullOrEmpty(t.Data) ? ""
            : t.TransactionType == TransactionType.ADNR ? ClaimedNames.Of(t.Data) : t.TransactionType == TransactionType.DSTR ? ClaimedShops.Of(t.Data) : "";

        internal static readonly WaitingDataReads ClaimedNames = new(static data => Claim("adnr|", ConsensusData.TextOf(data, "Name")));
        internal static readonly WaitingDataReads ClaimedShops = new(static data => Claim("dstr|", ConsensusData.TextOf(data, "DecShop", "DecShopURL")));

        /// <summary>A claim in any case, short whatever was claimed: a text no rule takes as a name is told by its digest, whose capitals no other claim has.</summary>
        private static string Claim(string kind, string? claimed) => string.IsNullOrEmpty(claimed) ? ""
            : kind + (claimed.Length <= 256 ? claimed.ToLowerInvariant() : WaitingDataReads.Digest(claimed.ToLowerInvariant()));

        internal static List<Transaction> RegistrationsInArrivalOrder(List<Transaction> txs)
        {
            static bool IsRegistration(Transaction t) => t.TransactionType == TransactionType.ADNR || t.TransactionType == TransactionType.DSTR;
            var slots = new List<int>();
            for (var i = 0; i < txs.Count; i++)
                if (IsRegistration(txs[i])) slots.Add(i);
            if (slots.Count < 2) return txs;
            var arrived = slots.Select(i => txs[i]).OrderBy(t => t.Id ?? LiteDB.ObjectId.Empty).ToList();
            var result = new List<Transaction>(txs);
            for (var k = 0; k < slots.Count; k++) result[slots[k]] = arrived[k];
            return result;
        }

        /// <summary>
        /// The pool's transactions in the order a producer verifies them for a block's contract read allowance: those that read
        /// no contract code first, in the order given; then those that do, by what each pays for the work a block reads for it
        /// (its fee for the units admission counted), the best paid first. In the order of their timestamps, which their
        /// senders choose, a few with heavy code and a small fee took the allowance of every block. One whose units this node
        /// has not counted (it restarted) comes after those, and one of a sender whose refused transactions have used a quarter
        /// of what this node reads for it (ContractAdmissionReads) after all others: it offered a fee it then did not pay.
        /// A sender's later transactions stay behind its earlier ones, and the
        /// priority lane keeps its place. Producer-local: no block's validity changes.
        /// </summary>
        internal static List<Transaction> BestPaidReadsFirst(List<Transaction> txs, long height)
        {
            if (height < Globals.ContractBlockReadBudgetHeight) return txs;
            var senders = new Dictionary<string, double>(StringComparer.Ordinal);
            return txs.Select(tx =>
            {
                var price = 0d;
                var sender = tx.FromAddress ?? "";
                if (!MempoolSizeUtility.InPriorityLane(tx) && LedgerIntegrityRules.MayReadContractCode(tx, height))
                {
                    const double unknown = 1e15, last = 1e18; // more than any units for any fee
                    price = VerifiedXCore.Trillium.ContractAdmissionReads.BlockUnitsOf(tx.Hash) is { } units ? Math.Min(units / (double)Math.Max(tx.Fee, 0.000001M), unknown) : unknown;
                    if (VerifiedXCore.Trillium.ContractAdmissionReads.UnitsOf(sender) >= VerifiedXCore.Trillium.ContractAdmissionReads.MostUnitsPerSender / 4) price += last;
                }
                price = Math.Max(price, senders.GetValueOrDefault(sender));
                senders[sender] = price;
                return (tx, price);
            }).OrderBy(x => x.price).Select(x => x.tx).ToList();
        }

        /// <summary>Transactions a pool pass left for a later block because the block's contract read allowance was spent (tests).</summary>
        internal static long LeftForReadsForTests => Interlocked.Read(ref _leftForReadsForTests);
        private static long _leftForReadsForTests;

        public static async Task<List<Transaction>> ProcessTxPool()
        {
            // Block proposal: an owner debit whose Bitcoin deposit no Electrum server can confirm is left out of this
            // block but kept in the mempool (below), instead of being deleted as invalid.
            using var electrumScope = VerifiedXCore.Bitcoin.Services.ElectrumCheckScope.Enter(VerifiedXCore.Bitcoin.Services.ElectrumCheckMode.BlockProposal);
            // A vault's figures, read once per vault for the pool's transactions (VaultFigureReads), not once per transaction.
            using var vaultFigures = VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Open();

            var collection = DbContext.DB_Mempool.GetCollection<Transaction>(DbContext.RSRV_TRANSACTION_POOL);

            var memPoolTxList = collection.FindAll().ToList();

            // ===== DEDUPLICATION FIX =====
            // Remove duplicate TXs by hash from the mempool before processing.
            // Duplicates can occur when the same TX is received from multiple validators
            // due to race conditions in the P2P broadcast/receive path.
            var duplicateGroups = memPoolTxList.GroupBy(x => x.Hash).Where(g => g.Count() > 1).ToList();
            if (duplicateGroups.Any())
            {
                foreach (var group in duplicateGroups)
                {
                    // Keep only the first TX, remove all extras from the DB
                    var duplicates = group.Skip(1).ToList();
                    foreach (var dup in duplicates)
                    {
                        try
                        {
                            collection.Delete(dup.Id);
                        }
                        catch (Exception ex)
                        {
                            ErrorLogUtility.LogError($"Failed to delete duplicate TX {dup.Hash} from mempool: {ex.Message}", "TransactionData.ProcessTxPool()-Dedup");
                        }
                    }
                }

                // Re-fetch the cleaned mempool list after deduplication
                memPoolTxList = collection.FindAll().ToList();
            }

            //Size the pool to 1mb
            // Earliest registration per name first, over the whole pool: the size cut below keeps the pool's first 1 MB in
            // Timestamp order, so a backdated registration could fit while the earlier one for its name was cut.
            var sizedMempoolList = RegistrationsInArrivalOrder(MempoolSizeUtility.SizeMempoolDown(EarliestRegistrationPerName(memPoolTxList)));
            sizedMempoolList = BestPaidReadsFirst(sizedMempoolList, (Globals.LastBlock?.Height ?? 0) + 1);

            var approvedMemPoolList = new List<Transaction>();
            // Bridge conflicts within the batch we are about to propose: the block-level guard
            // (BridgeIntraBlockGuard in BlockValidatorService) rejects a block carrying two bridge
            // txs that redeem the same burn or draw on the same lock, so an honest producer must not
            // select such a pair in the first place.
            var poolBridgeState = new VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.State();
            // The height of the block this pass proposes, which the guard's height-gated rules are judged at.
            var proposedHeight = (Globals.LastBlock?.Height ?? -1) + 1;
            // Bridge transactions this pass left out only because BridgeIntraBlockGuard refused them (what the block's earlier
            // selected transactions claimed): tried again when a replaced transaction gives its claims back.
            var leftOutForClaims = new List<Transaction>();
            // Takes those left out whose claims are free now, in their order: each only at a sender and nonce no selected
            // transaction holds, and none at the one reserved for a replacement about to take its place.
            void TakeLeftOut(string? reservedSender, long reservedNonce)
            {
                foreach (var leftOut in leftOutForClaims.ToList())
                {
                    if (leftOut.FromAddress == reservedSender && leftOut.Nonce == reservedNonce)
                        continue;
                    if (approvedMemPoolList.Any(a => a.FromAddress == leftOut.FromAddress && a.Nonce == leftOut.Nonce))
                        continue;
                    if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(leftOut, poolBridgeState, proposedHeight).Ok)
                    {
                        approvedMemPoolList.Add(leftOut);
                        leftOutForClaims.Remove(leftOut);
                    }
                }
            }
            var queuedMempoolTxList = new List<Transaction>();

            var queuedAboveTip = Globals.LastBlock.Height;
            queuedMempoolTxList = Globals.NetworkBlockQueue.Where(x => x.Key > queuedAboveTip).SelectMany(x => x.Value.Transactions).ToList();

            var adnrNameList = new List<string>();
            var btcNameAddressList = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // as the name table matches addresses

            // The block's contract read allowance (Globals.ContractBlockReadBudgetHeight), spent as the pool is verified: a
            // transaction whose code does not fit what is left stays in the pool for a later block without being verified, and so
            // does every later one of its sender. Applied only after the whole pool was verified, a pool of heavy contract bodies
            // cost every producer the reading of all of them, on every block.
            using var contractReads = new PoolContractReads(approvedMemPoolList, (Globals.LastBlock?.Height ?? 0) + 1);

            if(sizedMempoolList.Count() > 0)
            {
                foreach (var tx in sizedMempoolList)
                {
                    try
                    {
                        var txExist = approvedMemPoolList.Exists(x => x.Hash == tx.Hash);
                        var queuedTxExist = queuedMempoolTxList.Exists(x => x.Hash == tx.Hash);

                        if (!txExist && !queuedTxExist && contractReads.Leaves(tx))
                        {
                            Interlocked.Increment(ref _leftForReadsForTests);
                            continue; // stays in the pool for a later block
                        }

                        if (!txExist && !queuedTxExist)
                        {
                            var reject = false;

                            var fromAddress = tx.FromAddress;
                            if (Globals.ABL.Exists(x => x == fromAddress))
                                reject = true;

                            if (tx.TransactionType != TransactionType.TX &&
                                tx.TransactionType != TransactionType.ADNR &&
                                tx.TransactionType != TransactionType.VOTE_TOPIC &&
                                tx.TransactionType != TransactionType.VOTE && 
                                tx.TransactionType != TransactionType.DSTR &&
                                tx.TransactionType != TransactionType.RESERVE &&
                                tx.TransactionType != TransactionType.NFT_SALE &&
                                tx.TransactionType != TransactionType.VBTC_V2_TRANSFER &&
                                tx.TransactionType != TransactionType.VBTC_V2_CONTRACT_CREATE &&
                                tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_REGISTER &&
                                tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_EXIT &&
                                tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT &&
                                tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST &&
                                tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE &&
                                tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_CANCEL &&
                                tx.TransactionType != TransactionType.VBTC_V2_COIN_PIN &&
                                tx.TransactionType != TransactionType.VBTC_V2_S3C_VAULT_MOVE &&
                                tx.TransactionType != TransactionType.VALIDATOR_EVIDENCE &&
                                tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_VOTE &&
                                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_LOCK &&
                                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_UNLOCK &&
                                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK &&
                                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC &&
                                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE &&
                                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL &&
                                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_BURN_REFUND &&
                                tx.TransactionType != TransactionType.VFX_SHIELD &&
                                tx.TransactionType != TransactionType.VFX_UNSHIELD &&
                                tx.TransactionType != TransactionType.VFX_PRIVATE_TRANSFER &&
                                tx.TransactionType != TransactionType.VBTC_V2_SHIELD &&
                                tx.TransactionType != TransactionType.VBTC_V2_UNSHIELD &&
                                tx.TransactionType != TransactionType.VBTC_V2_PRIVATE_TRANSFER &&
                                !VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType))
                            {
                                var scInfo = TransactionUtility.GetSCTXFunctionAndUID(tx);
                                if (!scInfo.Item1)
                                    reject = true;

                                string scUID = scInfo.Item3;
                                string function = scInfo.Item4;
                                JArray? scDataArray = scInfo.Item5;
                                bool skip = scInfo.Item2;

                                if (scDataArray != null && skip)
                                {
                                    
                                    if (!string.IsNullOrWhiteSpace(function))
                                    {
                                        switch(function)
                                        {
                                            case "Transfer()":
                                                {
                                                    var otherTxs = approvedMemPoolList.Where(x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash).ToList();
                                                    if (otherTxs.Count() > 0)
                                                    {
                                                        foreach (var otx in otherTxs)
                                                        {
                                                            if (otx.TransactionType == TransactionType.NFT_TX ||
                                                            otx.TransactionType == TransactionType.NFT_BURN ||
                                                            otx.TransactionType == TransactionType.NFT_MINT)
                                                            {
                                                                if (otx.Data != null)
                                                                {
                                                                    var memscInfo = TransactionUtility.GetSCTXFunctionAndUID(otx);
                                                                    if (memscInfo.Item2)
                                                                    {
                                                                        var ottxDataArray = JsonConvert.DeserializeObject<JArray>(otx.Data);
                                                                        if (ottxDataArray != null)
                                                                        {
                                                                            var ottxData = ottxDataArray[0];

                                                                            var ottxFunction = (string?)ottxData["Function"];
                                                                            var ottxscUID = (string?)ottxData["ContractUID"];
                                                                            if (!string.IsNullOrWhiteSpace(ottxFunction))
                                                                            {
                                                                                if (ottxscUID == scUID)
                                                                                {
                                                                                    //FAIL
                                                                                    reject = true; break;
                                                                                }
                                                                            }
                                                                        }
                                                                    }
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                                break;
                                            case "Burn()":
                                                {
                                                    var otherTxs = approvedMemPoolList.Where(x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash).ToList();
                                                    if (otherTxs.Count() > 0)
                                                    {
                                                        foreach (var otx in otherTxs)
                                                        {
                                                            if (otx.TransactionType == TransactionType.NFT_TX ||
                                                            otx.TransactionType == TransactionType.NFT_BURN ||
                                                            otx.TransactionType == TransactionType.NFT_MINT)
                                                            {
                                                                if (otx.Data != null)
                                                                {
                                                                    var memscInfo = TransactionUtility.GetSCTXFunctionAndUID(otx);
                                                                    if (memscInfo.Item2)
                                                                    {
                                                                        var ottxDataArray = JsonConvert.DeserializeObject<JArray>(otx.Data);
                                                                        if (ottxDataArray != null)
                                                                        {
                                                                            var ottxData = ottxDataArray[0];

                                                                            var ottxFunction = (string?)ottxData["Function"];
                                                                            var ottxscUID = (string?)ottxData["ContractUID"];
                                                                            if (!string.IsNullOrWhiteSpace(ottxFunction))
                                                                            {
                                                                                if (ottxscUID == scUID)
                                                                                {
                                                                                    //FAIL
                                                                                    reject = true; break;
                                                                                }
                                                                            }
                                                                        }
                                                                    }
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                                break;
                                            case "TokenTransfer()":
                                                {
                                                    var otherTxs = approvedMemPoolList.Where(x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash).ToList();
                                                }
                                                break;
                                            case "TokenBurn()":
                                                {

                                                }
                                                break;
                                            default:
                                                break;
                                        }
                                        
                                    }
                                }
                            }
                            if (tx.TransactionType == TransactionType.ADNR)
                            {
                                var jobj = JObject.Parse(tx.Data);
                                if (jobj != null)
                                {
                                    var function = (string)jobj["Function"];
                                    if (!string.IsNullOrWhiteSpace(function))
                                    {
                                        var name = (string?)jobj["Name"];
                                        if (!string.IsNullOrWhiteSpace(name))
                                        {
                                            if (adnrNameList.Contains(name.ToLower()))
                                            {
                                                reject = true;
                                            }
                                            else
                                            {
                                                adnrNameList.Add(name.ToLower());
                                            }
                                        }

                                        // One BTC name per Bitcoin address in a block: a create or transfer to an address
                                        // another one in this block already names is dropped, as validation refuses it once
                                        // the first has applied.
                                        var btcAddress = BtcNameTargetAddress(function, jobj);
                                        if (!reject && !string.IsNullOrWhiteSpace(btcAddress))
                                        {
                                            if (btcNameAddressList.Contains(btcAddress))
                                                reject = true;
                                            else
                                                btcNameAddressList.Add(btcAddress);
                                        }
                                    }
                                }
                            }

                            if(tx.TransactionType == TransactionType.VOTE_TOPIC)
                            {
                                var signature = tx.Signature;
                                //the signature must be checked here to ensure someone isn't spamming bad TXs to invalidated votes/vote topics
                                var sigCheck = SignatureService.VerifySignature(tx.FromAddress, tx.Hash, signature);
                                if (sigCheck)
                                {
                                    var topicAlreadyExist = approvedMemPoolList.Exists(x => x.FromAddress == tx.FromAddress && x.TransactionType == TransactionType.VOTE_TOPIC);
                                    if (topicAlreadyExist)
                                        reject = true;
                                }
                            }

                            if (tx.TransactionType == TransactionType.VOTE)
                            {
                                var signature = tx.Signature;
                                //the signature must be checked here to ensure someone isn't spamming bad TXs to invalidated votes/vote topics
                                var sigCheck = SignatureService.VerifySignature(tx.FromAddress, tx.Hash, signature);
                                if (sigCheck)
                                {
                                    var topicAlreadyExist = approvedMemPoolList.Exists(x => x.FromAddress == tx.FromAddress && x.TransactionType == TransactionType.VOTE);
                                    if (topicAlreadyExist)
                                        reject = true;
                                }
                            }

                            if (tx.TransactionType == TransactionType.DSTR)
                            {
                                var signature = tx.Signature;
                                //the signature must be checked here to ensure someone isn't spamming bad TXs to invalidated votes/vote topics
                                var sigCheck = SignatureService.VerifySignature(tx.FromAddress, tx.Hash, signature);
                                if (sigCheck)
                                {
                                    var topicAlreadyExist = approvedMemPoolList.Exists(x => x.FromAddress == tx.FromAddress && x.TransactionType == TransactionType.DSTR);
                                    if (topicAlreadyExist)
                                        reject = true;
                                }
                            }

                            // Anti-spam: Reject REGISTER if validator is already active.
                            // Also enforce only 1 pending validator TX (REGISTER or HEARTBEAT) per address.
                            if (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER)
                            {
                                var signature = tx.Signature;
                                var sigCheck = SignatureService.VerifySignature(tx.FromAddress, tx.Hash, signature);
                                if (sigCheck)
                                {
                                    // Reject if already active in the DB — no need to register again.
                                    // Exception: if the existing record's RegisterTransactionHash matches
                                    // this TX hash, it means this TX was already processed into a block
                                    // but not yet cleaned from mempool — allow it through (it will be
                                    // filtered by HasTxBeenCraftedIntoBlock check later).
                                    var existingVal = Bitcoin.Services.VBTCValidatorRegistry.GetValidator(tx.FromAddress);
                                    if (existingVal != null && existingVal.IsActive 
                                        && existingVal.RegisterTransactionHash != tx.Hash)
                                    {
                                        reject = true;
                                    }

                                    // Only 1 pending validator lifecycle TX per address
                                    if (!reject)
                                    {
                                        var alreadyInPool = approvedMemPoolList.Exists(x =>
                                            (x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER ||
                                             x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) &&
                                            x.FromAddress == tx.FromAddress);
                                        if (alreadyInPool)
                                            reject = true;
                                    }
                                }
                            }

                            // Enforce only 1 pending validator lifecycle TX (REGISTER or HEARTBEAT) per address.
                            if (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)
                            {
                                var signature = tx.Signature;
                                var sigCheck = SignatureService.VerifySignature(tx.FromAddress, tx.Hash, signature);
                                if (sigCheck)
                                {
                                    var alreadyInPool = approvedMemPoolList.Exists(x =>
                                        (x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER ||
                                         x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) &&
                                        x.FromAddress == tx.FromAddress);
                                    if (alreadyInPool)
                                        reject = true;
                                }
                            }

                            // vBTC V2 Transfer: Prevent overspend across multiple pending transfers.
                            // Iterates per-contract outflows (single shape → one entry, multi shape
                            // → one per input) against the approved list, so single and multi
                            // transfers from the same sender are jointly accounted per contract.
                            if (tx.TransactionType == TransactionType.VBTC_V2_TRANSFER && !reject)
                            {
                                try
                                {
                                    var txOutflows = Bitcoin.Services.VBTCService.GetVbtcV2TransferOutflows(tx);
                                    if (txOutflows.Any())
                                    {
                                        var otherVbtcTxs = approvedMemPoolList
                                            .Where(x => x.TransactionType == TransactionType.VBTC_V2_TRANSFER
                                                     && x.FromAddress == tx.FromAddress
                                                     && x.Hash != tx.Hash)
                                            .ToList();

                                        // Each approved transfer read once, not once per vault this one draws on.
                                        var approvedOutflows = Bitcoin.Services.VBTCService.TransferOutflowsByVault(otherVbtcTxs);

                                        foreach (var (txScUID, txAmount) in txOutflows)
                                        {
                                            if (reject)
                                                break;

                                            // Sum amounts already approved for same sender + contract
                                            decimal pendingTotal = txAmount;
                                            if (approvedOutflows.TryGetValue(txScUID, out var approvedOnVault))
                                            {
                                                foreach (var otxAmount in approvedOnVault)
                                                    pendingTotal += otxAmount;
                                            }

                                            // Get sender's vBTC balance from State Trei
                                            var scState = SmartContractStateTrei.GetSmartContractState(txScUID);
                                            if (scState != null)
                                            {
                                                bool isOwner = tx.FromAddress == scState.OwnerAddress;
                                                if (!isOwner && VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasLedger(scState))
                                                {
                                                    var receivedPlusSent = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.ReceivedPlusSent(scState, tx.FromAddress);
                                                    decimal vbtcBalance = receivedPlusSent;

                                                    if (pendingTotal > vbtcBalance)
                                                        reject = true; // Overspend detected
                                                }
                                            }
                                        }
                                    }
                                }
                                catch { }
                            }

                            // A bridge transaction whose own Allocations array the block's guard refuses can never be in a
                            // block: deleted here, before its full check (a refund's reads Base), not skipped for each block.
                            if (!reject && VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.UnreadableAllocationsRefusal(tx) is { } unreadableAllocations)
                            {
                                reject = true;
                                LogUtility.Log($"[ProcessTxPool] Evicting {tx.Hash}: {unreadableAllocations}", "TransactionData.ProcessTxPool()");
                            }
                            // Nor is a bridge transaction that names a lock it does not draw on proposed by this node: its claims would keep
                            // out the exits that draw on that lock.
                            if (!reject && VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal(tx) is { } namesLockNotDrawn)
                            {
                                reject = true;
                                LogUtility.Log($"[ProcessTxPool] Evicting {tx.Hash}: {namesLockNotDrawn}", "TransactionData.ProcessTxPool()");
                            }

                            // ===== EXIT_TO_BTC STALE/DUPLICATE EVICTION =====
                            // For EXIT_TO_BTC transactions, check if:
                            // (a) BaseBurnTxHash already exists on-chain → stale, evict
                            // (b) Another EXIT_TO_BTC with same BaseBurnTxHash already approved in this batch → first-wins
                            // (c) Allocation lock IDs are no longer available on-chain → stale, evict
                            if (!reject && tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC)
                            {
                                try
                                {
                                    var burnHash = ExtractBaseBurnTxHashFromExitTx(tx);
                                    if (!string.IsNullOrEmpty(burnHash))
                                    {
                                        // (a) Already on-chain? A failed exit's record does not count: the chain lets its burn be
                                        // exited again (VBTCBridgeConsumedBurn.IsBurnUsedAnywhere), and the casters make that exit.
                                        var onChainExit = VBTCBridgeBtcExitState.GetByBurnHash(burnHash);
                                        if (onChainExit != null && !onChainExit.IsFailedRecord)
                                        {
                                            reject = true;
                                            LogUtility.Log($"[ProcessTxPool] Evicting stale EXIT_TO_BTC {tx.Hash}: BaseBurnTxHash {burnHash} already on-chain.",
                                                "TransactionData.ProcessTxPool()");
                                        }

                                        // (b) Duplicate in this batch?
                                        if (!reject)
                                        {
                                            var alreadyApproved = approvedMemPoolList.Any(a =>
                                                a.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC &&
                                                ExtractBaseBurnTxHashFromExitTx(a) == burnHash);
                                            if (alreadyApproved)
                                            {
                                                reject = true;
                                                LogUtility.Log($"[ProcessTxPool] Evicting duplicate EXIT_TO_BTC {tx.Hash}: BaseBurnTxHash {burnHash} already in approved batch.",
                                                    "TransactionData.ProcessTxPool()");
                                            }
                                        }
                                    }

                                    // (c) Allocation locks still available?
                                    if (!reject)
                                    {
                                        var lockIds = ExtractLockIdsFromExitTx(tx);
                                        foreach (var lockId in lockIds)
                                        {
                                            var lockState = VBTCBridgeLockState.GetByLockId(lockId);
                                            if (lockState == null || lockState.RemainingAmount <= 0)
                                            {
                                                reject = true;
                                                LogUtility.Log($"[ProcessTxPool] Evicting stale EXIT_TO_BTC {tx.Hash}: lock {lockId} no longer available.",
                                                    "TransactionData.ProcessTxPool()");
                                                break;
                                            }
                                        }
                                    }
                                }
                                catch (Exception exitChkEx)
                                {
                                    ErrorLogUtility.LogError($"[ProcessTxPool] EXIT_TO_BTC stale check error: {exitChkEx.Message}", "TransactionData.ProcessTxPool()");
                                }
                            }

                            // ===== POOL_UNLOCK STALE/DUPLICATE EVICTION =====
                            // (a) ExitBurnTxHash already consumed on-chain -> stale, evict
                            // (b) Another POOL_UNLOCK with the same ExitBurnTxHash already approved in this batch -> first-wins
                            if (!reject && tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK)
                            {
                                try
                                {
                                    var poolBurnHash = ExtractExitBurnTxHashFromPoolUnlockTx(tx);
                                    if (!string.IsNullOrEmpty(poolBurnHash))
                                    {
                                        if (VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(poolBurnHash))
                                        {
                                            reject = true;
                                            LogUtility.Log($"[ProcessTxPool] Evicting stale POOL_UNLOCK {tx.Hash}: ExitBurnTxHash {poolBurnHash} already consumed on-chain.",
                                                "TransactionData.ProcessTxPool()");
                                        }
                                        else if (approvedMemPoolList.Any(a =>
                                            a.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK &&
                                            string.Equals(ExtractExitBurnTxHashFromPoolUnlockTx(a), poolBurnHash, StringComparison.OrdinalIgnoreCase)))
                                        {
                                            reject = true;
                                            LogUtility.Log($"[ProcessTxPool] Evicting duplicate POOL_UNLOCK {tx.Hash}: ExitBurnTxHash {poolBurnHash} already in approved batch.",
                                                "TransactionData.ProcessTxPool()");
                                        }
                                    }
                                }
                                catch (Exception poolChkEx)
                                {
                                    ErrorLogUtility.LogError($"[ProcessTxPool] POOL_UNLOCK stale check error: {poolChkEx.Message}", "TransactionData.ProcessTxPool()");
                                }
                            }
                            if (reject == false)
                            {
                                // ZK-authorized private TXs (z2z, z2t) use PLONK sentinel signature
                                // and FromAddress = Shielded_Pool — skip ECDSA sig + balance check.
                                // VerifyTX delegates to PrivateTransactionValidatorService for proof verification.
                                // Bitcoin attestation transactions have no sender either: VerifyTX checks their validator signatures.
                                bool isZkPrivate = PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType)
                                    || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType);

                                bool passedPreCheck;
                                if (isZkPrivate)
                                {
                                    passedPreCheck = true; // skip ECDSA + balance
                                }
                                else
                                {
                                    var signature = tx.Signature;
                                    var sigCheck = SignatureService.VerifySignature(tx.FromAddress, tx.Hash, signature);
                                    if (sigCheck)
                                    {
                                        var balance = AccountStateTrei.GetAccountBalance(tx.FromAddress);
                                        var totalSend = (tx.Amount + tx.Fee);
                                        passedPreCheck = balance >= totalSend;
                                    }
                                    else
                                    {
                                        passedPreCheck = false;
                                    }
                                }

                                if (passedPreCheck)
                                {
                                    // NEW-07: the proposal applies the same-block debit guard itself (DropSameBlockOverspends,
                                    // which defers); here it would DELETE a valid transaction whose sibling overspends.
                                    var dblspndChk = await DoubleSpendReplayCheck(tx, skipDebitGuard: true);
                                    var isCraftedIntoBlock = await HasTxBeenCraftedIntoBlock(tx);
                                    using var reading = contractReads.Begin(tx); // settled at the end of this turn, by whether it was taken
                                    // One already in a block, or spent twice, is deleted below whatever its code says.
                                    (bool, string) txVerify = reading.ReadsCode && (dblspndChk || isCraftedIntoBlock) ? (false, "") : await TransactionValidatorService.VerifyTX(tx);
                                    if (!reading.Fits(ref txVerify))
                                    {
                                        Interlocked.Increment(ref _leftForReadsForTests);
                                        continue; // stays in the pool for a later block
                                    }

                                    if (txVerify.Item1 && !dblspndChk && !isCraftedIntoBlock)
                                    {
                                        // HAL-067 Fix: RBF + Nonce Ordering (only after TXHeightRule4 activation). Not for the
                                        // Bitcoin attestation's transactions: they have no sender and no nonce, and the
                                        // shared sender name's "next nonce" counts the mempool's own copy (1 against their 0),
                                        // so no report, rewind or re-key would ever be proposed (fourth review, round 2).
                                        // Nor for ZK-authorized private transactions: all of them are sent by Shielded_Pool at
                                        // nonce 0 and fee 0, and no nonce rule applies to them in a block, so they are not copies
                                        // of one another; each is taken as when nonces are not enforced.
                                        if (Globals.LastBlock.Height > Globals.TXHeightRule4
                                            && !VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)
                                            && !PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType))
                                        {
                                            // The nonce the account's state expects (block validation's). GetNextNonce counts the
                                            // mempool, this transaction included, so a sender's only pending transaction was always
                                            // "one behind" and nothing was ever proposed once the rule is on (fourth review, round 2).
                                            // The sender's transactions approved in this pass raise it below.
                                            var expectedNonce = StateData.GetSpecificAccountStateTrei(tx.FromAddress)?.Nonce ?? 0;
                                            
                                            // Check if there are already approved TXs from this address
                                            var approvedTxsFromSender = approvedMemPoolList
                                                .Where(x => x.FromAddress == tx.FromAddress)
                                                .OrderBy(x => x.Nonce)
                                                .ToList();

                                            // If there are approved TXs, the next expected nonce is the highest nonce + 1
                                            if (approvedTxsFromSender.Count > 0)
                                            {
                                                expectedNonce = approvedTxsFromSender.Last().Nonce + 1;
                                            }

                                            // Check for duplicate nonce (RBF scenario)
                                            var existingTx = approvedMemPoolList.FirstOrDefault(x => 
                                                x.FromAddress == tx.FromAddress && 
                                                x.Nonce == tx.Nonce
                                            );

                                            if (existingTx != null)
                                            {
                                                // RBF: Replace with higher fee transaction
                                                if (tx.Fee > existingTx.Fee)
                                                {
                                                    approvedMemPoolList.Remove(existingTx);
                                                    contractReads.Replaced(existingTx);
                                                    // What it claimed for this block (a burn, locks, room under the lock ceiling) goes with it.
                                                    VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.Release(existingTx, poolBridgeState);
                                                    // Those its claims kept out earlier in this pass are taken now, in their order, ahead of the
                                                    // replacement: left out, a sender could keep other draws on its locks out of every block
                                                    // with a bridge transaction it replaces itself. The replacement's own sender and nonce stay
                                                    // reserved for it.
                                                    TakeLeftOut(tx.FromAddress, tx.Nonce);
                                                    await collection.DeleteManySafeAsync(x => x.Hash == existingTx.Hash);
                                                    ReleasePrivateMempoolNullifiersForTx(existingTx.Hash); // its nullifier claims go with it (round 20)

                                                    // Mark old TX as replaced locally
                                                    var localTxDb = TransactionData.GetAll();
                                                    var localTx = localTxDb.FindOne(x => x.Hash == existingTx.Hash);
                                                    if (localTx != null)
                                                    {
                                                        localTx.TransactionStatus = TransactionStatus.ReplacedByFee;
                                                        await localTxDb.UpdateSafeAsync(localTx);
                                                    }

                                                    var (bridgeBatchOk, bridgeBatchReason) = approvedMemPoolList.Any(a => a.FromAddress == tx.FromAddress && a.Nonce == tx.Nonce)
                                                        ? (false, $"nonce {tx.Nonce} of {tx.FromAddress} is already taken in this block")
                                                        : VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(tx, poolBridgeState, proposedHeight);

                                                    if (bridgeBatchOk)

                                                        approvedMemPoolList.Add(tx);

                                                    else
                                                    {
                                                        LogUtility.Log($"[ProcessTxPool] Skipping bridge tx {tx.Hash} for this block: {bridgeBatchReason}", "TransactionData.ProcessTxPool()");
                                                        leftOutForClaims.Add(tx);
                                                        // Not taken: its nonce is free again for one left out earlier.
                                                        TakeLeftOut(null, 0);
                                                    }
                                                }
                                                else
                                                {
                                                    // Keep existing (higher fee), reject this one
                                                    await collection.DeleteManySafeAsync(x => x.Hash == tx.Hash);
                                                    ReleasePrivateMempoolNullifiersForTx(tx.Hash); // its nullifier claims go with it (round 20)
                                                }
                                            }
                                            else if (tx.Nonce == expectedNonce)
                                            {
                                                // Nonce is sequential - accept it
                                                var (bridgeBatchOk, bridgeBatchReason) = VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(tx, poolBridgeState, proposedHeight);
                                                if (bridgeBatchOk)
                                                    approvedMemPoolList.Add(tx);
                                                else
                                                {
                                                    LogUtility.Log($"[ProcessTxPool] Skipping bridge tx {tx.Hash} for this block: {bridgeBatchReason}", "TransactionData.ProcessTxPool()");
                                                    leftOutForClaims.Add(tx);
                                                }
                                            }
                                            else
                                            {
                                                // Nonce is out of order (gap or stale) - keep in mempool but don't approve yet
                                                // This allows future nonces to wait for earlier ones
                                                // Don't delete it - it may become valid when earlier nonces arrive
                                            }
                                        }
                                        else
                                        {
                                            var (bridgeBatchOk, bridgeBatchReason) = VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(tx, poolBridgeState, proposedHeight);
                                            if (bridgeBatchOk)
                                                approvedMemPoolList.Add(tx);
                                            else
                                                LogUtility.Log($"[ProcessTxPool] Skipping bridge tx {tx.Hash} for this block: {bridgeBatchReason}", "TransactionData.ProcessTxPool()");
                                        }
                                    }
                                    else if (!txVerify.Item1 && VerifiedXCore.Bitcoin.Services.VbtcOwnerDeposit.IsUnverifiable(txVerify.Item2))
                                    {
                                        // Not invalid, just unconfirmable right now: retried next block, and the
                                        // 60-minute timestamp rule removes it if Electrum never answers.
                                        LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: {txVerify.Item2}", "TransactionData.ProcessTxPool()");
                                    }
                                    else if (!txVerify.Item1 && VerifiedXCore.Bitcoin.Services.BridgeLockCeiling.IsCeilingRefusal(txVerify.Item2))
                                    {
                                        // A bridge lock over the ceiling is not invalid: it fits once locks are drawn or the seats
                                        // grow. It stays in the pool; the 60-minute timestamp rule removes it if it never fits.
                                        LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: {txVerify.Item2}", "TransactionData.ProcessTxPool()");
                                    }
                                    else if (!txVerify.Item1 && VerifiedXCore.Bitcoin.Services.BaseBridgeService.IsNotYet(txVerify.Item2))
                                    {
                                        // A bridge exit whose burn Base has no final answer on at this moment (no provider
                                        // answered, or the burn's block is not final for this node's provider yet) is not
                                        // invalid: it stays in the pool and is asked about again for the next block. The
                                        // 60-minute timestamp rule removes it if the answer never comes.
                                        LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: {txVerify.Item2}", "TransactionData.ProcessTxPool()");
                                    }
                                    else
                                    {
                                        var txToDelete = collection.FindOne(t => t.Hash == tx.Hash);
                                        if (txToDelete != null)
                                        {
                                            try
                                            {
                                                await collection.DeleteManySafeAsync(x => x.Hash == txToDelete.Hash);
                                                ReleasePrivateMempoolNullifiersForTx(txToDelete.Hash); // its nullifier claims go with it (round 20)
                                            }
                                            catch (Exception ex)
                                            {
                                                DbContext.Rollback("TransactionData.ProcessTxPool()");
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    var txToDelete = collection.FindOne(t => t.Hash == tx.Hash);
                                    if (txToDelete != null)
                                    {
                                        try
                                        {
                                            await collection.DeleteManySafeAsync(x => x.Hash == txToDelete.Hash);
                                            ReleasePrivateMempoolNullifiersForTx(txToDelete.Hash); // its nullifier claims go with it (round 20)
                                        }
                                        catch (Exception ex)
                                        {
                                            DbContext.Rollback("TransactionData.ProcessTxPool()-2");
                                        }
                                    }
                                }
                            }
                            else
                            {
                                var txToDelete = collection.FindOne(t => t.Hash == tx.Hash);
                                if (txToDelete != null)
                                {
                                    try
                                    {
                                        await collection.DeleteManySafeAsync(x => x.Hash == txToDelete.Hash);
                                        ReleasePrivateMempoolNullifiersForTx(txToDelete.Hash); // its nullifier claims go with it (round 20)
                                    }
                                    catch (Exception ex)
                                    {
                                        DbContext.Rollback("TransactionData.ProcessTxPool()-3");
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (StateData.IsNodeLocalFault(ex))
                    {
                        // No verdict: a fault of this node while it judged it, or read what its place in the block needs. It stays in the pool and is judged again for the next
                        // block; the 60-minute timestamp rule removes it if the fault lasts.
                        LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: {ex.Message}", "TransactionData.ProcessTxPool()");
                    }
                    catch (Exception ex)
                    {
                        var txToDelete = collection.FindOne(t => t.Hash == tx.Hash);
                        if (txToDelete != null)
                        {
                            try
                            {
                                await collection.DeleteManySafeAsync(x => x.Hash == txToDelete.Hash);
                                ReleasePrivateMempoolNullifiersForTx(txToDelete.Hash); // its nullifier claims go with it (round 20)
                            }
                            catch (Exception ex2)
                            {
                                DbContext.Rollback("TransactionData.ProcessTxPool()-4");
                            }
                        }
                    }
                }

            }

            // NEW-06: one contract creation per ContractUID per block (block validation rejects a block carrying two,
            // see BlockValidatorService). Keep the first; drop a later one AND that sender's later transactions so the
            // proposal has no nonce gap. The dropped creation stays in the mempool and fails as "already deployed".
            // NEW-07: likewise for debits that together overspend a holder's balance on one contract.
            // ... and for a Transfer() or Burn() that shares its contract with another of the sender's contract
            // transactions in the block, which block validation refuses whatever their order.
            var chosen = ClosingPasses(approvedMemPoolList);
            contractReads.Settle(chosen);
            return chosen;
        }

        /// <summary>
        /// The proposal's closing passes, run in the order block validation reads a block (by sender, then nonce), so what
        /// they keep is what every receiver's running per-block guards accept.
        /// </summary>
        public static List<Transaction> ClosingPasses(List<Transaction> approved)
        {
            var inValidationOrder = BlockValidatorService.InValidationOrder(approved);
            return DropContractSiblingConflicts(VerifiedXCore.Bitcoin.Attestation.BtcAttestBlockRules.KeepOnePerBlock(SameBlockDebitGuard.DropSameBlockOverspends(DropDuplicateContractCreations(DropAgedRequestsOfOtherKeys(inValidationOrder)))));
        }

        /// <summary>
        /// A withdrawal request past the age limit is valid only in a block produced by a holder of a share of its vault's
        /// key (LedgerIntegrityRules.AgedWithdrawalRequestRefusal). This producer proposes one only when it is such a
        /// holder, so it never builds a block its own validation refuses; otherwise the request stays in the mempool.
        /// </summary>
        public static List<Transaction> DropAgedRequestsOfOtherKeys(List<Transaction> approved)
        {
            // Below the height no request past the age limit reaches a proposal (admission refuses it), and nothing changes here.
            if (!LedgerIntegrityRules.AgedRequestRuleActive((Globals.LastBlock?.Height ?? -1) + 1)) return approved;
            var now = TimeUtil.GetTime();
            var self = Globals.ValidatorAddress ?? "";
            var kept = new List<Transaction>(approved.Count);
            foreach (var tx in approved)
            {
                if (tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST && now - tx.Timestamp > Globals.MaxTxAgeSeconds)
                {
                    // A holder set that cannot be read leaves the request out of this block; it must not cost the block.
                    bool holder;
                    try { holder = LedgerIntegrityRules.WithdrawalKeyHolders(tx).Contains(self); }
                    catch (Exception ex) { holder = false; ErrorLogUtility.LogError($"Key holders of aged withdrawal request {tx.Hash} could not be read: {ex.Message}", "TransactionData.ProcessTxPool()"); }
                    if (!holder)
                    {
                        LogUtility.Log($"[ProcessTxPool] Skipping aged withdrawal request {tx.Hash}: this producer holds no share of its vault's key.", "TransactionData.ProcessTxPool()");
                        continue;
                    }
                }
                kept.Add(tx);
            }
            return kept;
        }

        /// <summary>The types BlockValidatorService.ValidateBlock does not read as a contract call (besides attestations).</summary>
        private static readonly HashSet<TransactionType> NotContractCallTypes = new()
        {
            TransactionType.TX, TransactionType.ADNR, TransactionType.VOTE, TransactionType.VOTE_TOPIC, TransactionType.DSTR,
            TransactionType.RESERVE, TransactionType.NFT_SALE, TransactionType.VBTC_V2_VALIDATOR_REGISTER,
            TransactionType.VBTC_V2_VALIDATOR_EXIT, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_CONTRACT_CREATE,
            TransactionType.VBTC_V2_TRANSFER, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE,
            TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, TransactionType.VBTC_V2_COIN_PIN, TransactionType.VBTC_V2_S3C_VAULT_MOVE, TransactionType.VALIDATOR_EVIDENCE, TransactionType.VBTC_V2_WITHDRAWAL_VOTE,
            TransactionType.VBTC_V2_BRIDGE_LOCK, TransactionType.VBTC_V2_BRIDGE_UNLOCK, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE,
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL, TransactionType.VFX_SHIELD, TransactionType.VFX_UNSHIELD,
            TransactionType.VFX_PRIVATE_TRANSFER, TransactionType.VBTC_V2_SHIELD, TransactionType.VBTC_V2_UNSHIELD,
            TransactionType.VBTC_V2_PRIVATE_TRANSFER, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND,
        };

        /// <summary>The sibling types BlockValidatorService.ValidateBlock compares a Transfer() or Burn() with.</summary>
        private static readonly TransactionType[] ContractSiblingTypes =
        {
            TransactionType.NFT_TX, TransactionType.NFT_BURN, TransactionType.NFT_MINT,
            TransactionType.TKNZ_TX, TransactionType.TKNZ_BURN, TransactionType.TKNZ_MINT,
            TransactionType.SC_TX, TransactionType.SC_BURN, TransactionType.SC_MINT,
        };

        /// <summary>
        /// Block validation's Transfer()/Burn() rule (BlockValidatorService.ValidateBlock): a block is refused when a
        /// Transfer() or Burn() and another contract transaction of the same sender, of <see cref="ContractSiblingTypes"/>,
        /// name the same ContractUID, in either order. The proposal checked only siblings approved before it, so a Transfer()
        /// followed by an Update() of the same contract was proposed and every validator, the producer's own self-check
        /// included, refused the block.
        /// </summary>
        internal static bool ConflictsWithContractSibling(Transaction tx, IReadOnlyCollection<Transaction> block)
        {
            if (tx.Data == null || NotContractCallTypes.Contains(tx.TransactionType) || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType))
                return false;
            try
            {
                var scInfo = TransactionUtility.GetSCTXFunctionAndUID(tx);
                if (!scInfo.Item1 || scInfo.Item5 == null || !scInfo.Item2)
                    return false;
                var scData = scInfo.Item5[0];
                var function = (string?)scData["Function"];
                if (function != "Transfer()" && function != "Burn()")
                    return false;
                var scUID = (string?)scData["ContractUID"];
                foreach (var otx in block)
                {
                    if (otx.FromAddress != tx.FromAddress || otx.Hash == tx.Hash || !ContractSiblingTypes.Contains(otx.TransactionType) || otx.Data == null)
                        continue;
                    if (!TransactionUtility.GetSCTXFunctionAndUID(otx).Item2)
                        continue;
                    var otxData = JsonConvert.DeserializeObject<JArray>(otx.Data)?[0];
                    if (otxData == null)
                        continue;
                    if (!string.IsNullOrWhiteSpace((string?)otxData["Function"]) && (string?)otxData["ContractUID"] == scUID)
                        return true;
                }
                return false;
            }
            catch (Exception)
            {
                return true; // the validator's read throws here too, and refuses the block
            }
        }

        /// <summary>
        /// The sender and contract <see cref="ConflictsWithContractSibling"/> compares <paramref name="tx"/> by, whether it is a
        /// Transfer() or Burn() there, and whether it is a call one of those conflicts with; no key when it is neither.
        /// </summary>
        internal static (string? Key, bool Moves, bool Call) ContractSiblingKey(Transaction tx)
        {
            if (tx.Data == null || NotContractCallTypes.Contains(tx.TransactionType) || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType))
                return (null, false, false);
            try
            {
                var scInfo = TransactionUtility.GetSCTXFunctionAndUID(tx);
                if (!scInfo.Item2 || scInfo.Item5 == null) return (null, false, false);
                var function = (string?)scInfo.Item5[0]["Function"];
                var moves = scInfo.Item1 && function is "Transfer()" or "Burn()";
                var call = ContractSiblingTypes.Contains(tx.TransactionType) && !string.IsNullOrWhiteSpace(function);
                return moves || call ? ($"{tx.FromAddress}|{(string?)scInfo.Item5[0]["ContractUID"]}", moves, call) : (null, false, false);
            }
            catch (Exception) { return (null, false, false); } // the closing pass drops it
        }

        /// <summary>
        /// Drops each Transfer() or Burn() that <see cref="ConflictsWithContractSibling"/> finds in the proposal, with its
        /// sender's later transactions so the proposal has no nonce gap. It stays in the mempool for a later block.
        /// </summary>
        public static List<Transaction> DropContractSiblingConflicts(List<Transaction> approved)
        {
            var kept = new List<Transaction>(approved);
            var blockedSenders = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < kept.Count;)
            {
                var tx = kept[i];
                if (PrivateTransactionTypes.CutSender(tx) is { } sender && (blockedSenders.Contains(sender) || ConflictsWithContractSibling(tx, kept)))
                {
                    blockedSenders.Add(sender);
                    kept.RemoveAt(i);
                    continue;
                }
                i++;
            }
            return kept;
        }

        public static List<Transaction> DropDuplicateContractCreations(List<Transaction> approved)
        {
            var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // LiteDB lookups ignore case
            var nftSteps = new LedgerIntegrityRules.NftStepState();               // D18: a contract moved or sold, not both
            var blockedSenders = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<Transaction>();
            foreach (var tx in approved)
            {
                // Keyed by sender so the proposal has no nonce gap; a private transaction has no sender of its own (CutSender).
                var sender = PrivateTransactionTypes.CutSender(tx);
                if (sender != null && blockedSenders.Contains(sender))
                    continue;
                // The same registration block validation makes (one creation per UID, and from
                // Globals.PathAuditRulesHeight one per vault deposit address), so a proposal never carries what its own
                // validation refuses: two such creations in the mempool would otherwise have every producer build a
                // block it then rejects, for as long as both sat there.
                var nextHeight = (Globals.LastBlock?.Height ?? 0) + 1;
                // Likewise a transfer or burn and a sale of one NFT: an owner who lists an NFT and then sends it has both
                // admitted; the later one waits for the next block instead of making every producer's block refused.
                string? duplicate;
                try
                {
                    duplicate = LedgerIntegrityRules.RegisterCreationInBlock(tx, created, nextHeight)
                                ?? LedgerIntegrityRules.RegisterNftStepInBlock(tx, nftSteps, nextHeight);
                }
                // This node cannot read the contract's code now: the creation waits for a later block, and does not cost this one.
                catch (NodeStateFaultException ex) { duplicate = ex.Message; }
                if (duplicate != null)
                {
                    if (sender != null) blockedSenders.Add(sender);
                    LogUtility.Log($"[ProcessTxPool] Skipping tx {tx.Hash} for this block: {duplicate}", "TransactionData.ProcessTxPool()");
                    continue;
                }
                result.Add(tx);
            }
            return result;
        }

        /// <summary>
        /// Why a transaction would be dropped by every peer for overspending, alone or together with its sender's
        /// transactions already waiting in the mempool; null when it would not. The check peers make on receipt
        /// (<see cref="OverspendWithWaiting"/>, which DoubleSpendReplayCheck asks too), for a route that submits a
        /// transaction signed elsewhere: without it the route answered "broadcast" for a transaction nobody kept.
        /// </summary>
        public static string? PendingOverspendReason(Transaction tx)
        {
            try
            {
                var pool = GetPool();
                return OverspendWithWaiting(tx, WaitingRows(pool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash), pool);
            }
            catch { return null; }
        }

        /// <summary>
        /// Puts a transaction submitted already signed into this node's pool when a peer would take it there: no refusal once it
        /// waits (or was mined already), otherwise the answer to give, and whether it was this call that put it there. Every raw
        /// route comes through here. Judged beside its sender's waiting transactions first, which can ask the network, and put
        /// in the pool under the admission lock only when none of its sender's has come in since: two submitted at the same
        /// moment were each judged without the other, and both were answered as sent although every peer refused the second.
        /// When one has come in it is judged again.
        /// </summary>
        /// <param name="verified">Judges the transaction by the rules (TransactionValidatorService.VerifyTX) and gives the route's own answer when they refuse it, or null.</param>
        internal static async Task<(string? Refused, bool Added)> AdmitSubmitted(Transaction tx, Func<Task<string?>> verified)
        {
            try
            {
                // Submitted again while it waits or once it is mined, perhaps signed anew, it is sent already, and answered so
                // whatever the rules would say of it now: its own payment may have left its sender less than it takes. Asked again
                // when it is refused: it may have come in, or been mined, while it was judged.
                if (WasSubmitted(tx)) return (null, false);
                var answer = await JudgeAndAdmit(tx, verified);
                return answer.Refused != null && WasSubmitted(tx) ? (null, false) : answer;
            }
            finally
            {
                MempoolNullifierTracker.ReleaseClaimsIfNotPooled(tx.Hash); // refused: claims nothing
            }
        }

        private static async Task<(string? Refused, bool Added)> JudgeAndAdmit(Transaction tx, Func<Task<string?>> verified)
        {
            var pool = GetPool();
            for (var judged = 0; judged < MostSubmittedJudgements; judged++)
            {
                // Read before anything is judged: what comes in from here on may not have been judged with.
                var beside = OthersOfItsSender(tx, pool);
                if (await verified() is { } refused) return (refused, false);
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx); // the node's own; one supplied by the caller is ignored
                if (tx.TransactionRating == TransactionRating.F) return ("Transaction was rated F and cannot be added to the mempool.", false);
                if (PendingOverspendReason(tx) is { } overspend) return (NotBroadcast(tx, overspend, pool), false);
                BeforeSubmittedAdmittedForTests?.Invoke();
                lock (MempoolEvictionUtility.AdmitLock)
                {
                    if (WasSubmitted(tx)) return (null, false);
                    if (!OthersOfItsSender(tx, pool).IsSubsetOf(beside)) continue;
                    if (IsPoolConflict(tx)) return ("Transaction conflicts with one already in the mempool.", false);
                    return MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason) ? (null, true) : ($"Transaction was not admitted to the mempool: {reason}", false);
                }
            }
            return ("Not broadcast: other transactions of this address kept coming in while it was judged. Submit it again.", false);
        }

        /// <summary>Each judgement after the first follows another transaction of the sender's that got in, so this is not reached but by a sender that never stops.</summary>
        private const int MostSubmittedJudgements = 100;

        /// <summary>Tests only: runs once a submitted transaction is judged, before it is put in the pool.</summary>
        internal static Action? BeforeSubmittedAdmittedForTests;

        /// <summary>The hashes of its sender's other waiting transactions; none for one whose sender is a name that others share (the shielded pool's).</summary>
        private static HashSet<string> OthersOfItsSender(Transaction tx, LiteDB.ILiteCollection<Transaction> pool) =>
            LedgerIntegrityRules.ProposalCutSender(tx) == null ? new HashSet<string>()
            : WaitingRows(pool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash).Select(x => x.Hash).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// Records and sends a transaction a raw route has put in the pool. It goes out whatever fails here (a waiting transaction
        /// is sent again until it is mined), so a fault in this node's own records is logged and not answered: told that it was
        /// not sent, the caller would build and send a second one.
        /// </summary>
        internal static async Task SendSubmitted(Transaction tx, Func<Task>? record = null, Func<Task>? send = null)
        {
            send ??= () => P2P.P2PClient.SendTXMempool(tx);
            foreach (var step in new[] { record, send })
            {
                try { if (step != null) await step(); }
                catch (Exception ex) { ErrorLogUtility.LogError($"{tx.Hash} waits in the mempool; recording or sending it failed: {ex}", "TransactionData.SendSubmitted()"); }
            }
        }

        /// <summary>Whether a transaction with this hash waits in this node's mempool or was mined in one of its last blocks: a raw build of it is used up.</summary>
        internal static bool WasSubmitted(string? hash) =>
            !string.IsNullOrWhiteSpace(hash) && (Globals.MemBlocks.ContainsKey(hash) || GetPool()?.FindOne(x => x.Hash == hash)?.Hash == hash);

        /// <summary>The same of the transaction submitted: what waits or was mined under its hash is this one, not another whose hash it names.</summary>
        private static bool WasSubmitted(Transaction tx)
        {
            // Read by the rules of the block that took it.
            var height = Globals.MemBlocks.TryGetValue(tx.Hash ?? "", out var minedAt) ? minedAt : (Globals.LastBlock?.Height ?? 0) + 1;
            return WasSubmitted(tx.Hash) && (PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)
                ? PrivateTransactionValidatorService.VerifyPrivateHash(tx, height) : ForkCorrectionService.HashMatchesStrictly(tx, height));
        }

        /// <summary>
        /// What a raw route answers a transaction refused for <paramref name="reason"/> (<see cref="PendingOverspendReason"/>). It is
        /// advised to be submitted again only when that can help: not when the transaction overspends with none of its sender's
        /// others beside it, nor when it is a second reserve call of a kind that waits.
        /// </summary>
        private static string NotBroadcast(Transaction tx, string reason, LiteDB.ILiteCollection<Transaction> pool) =>
            OverspendWithWaiting(tx, new List<WaitingRow>(), pool) is { } alone ? $"Not broadcast: by itself it would overspend ({alone})."
            : SameBlockDebitGuard.IsReserveRecover(tx) || SameBlockDebitGuard.IsReserveRegister(tx, null) ? $"Not broadcast: {reason}"
            : $"Not broadcast: together with this address's transactions still waiting to be mined it would overspend ({reason}). Submit it again once they are mined, if the address then still holds enough for it.";

        /// <summary>Reads a row passed to the debit guard without its Data whole, by its id (null when it is gone).</summary>
        private static Func<Transaction, Transaction?> WholeRowOf(LiteDB.ILiteCollection<Transaction> pool) => row => pool.FindById(row.Id);

        /// <summary>
        /// The waiting rows of one sender that its account can still pay for. One that alone takes more than the sender can now
        /// spend is refused by every block, so it takes nothing from what the sender's next transaction may spend: counted, it
        /// kept the sender's others out of the pools until the age limit removed it. It is passed over, not dropped: a deposit
        /// still to be mined, or a block taken back, can make it payable again, and then it counts again.
        /// </summary>
        private static List<WaitingRow> StillPayable(List<WaitingRow> waiting, AccountStateTrei account, decimal spendable)
        {
            // A reserve keeps 0.5 VFX whatever it sends (TransactionValidatorService.VerifyTX); its own calls are judged by their own rules.
            var reserveKeeps = account.Key.StartsWith("xRBX") ? 0.5M : 0M;
            var noncesEnforced = WalletService.ReplaceByFeeIsActive();
            return waiting.Where(x => x.Amount + x.Fee is var takes
                && (takes == 0M || takes <= (x.TransactionType == TransactionType.RESERVE ? spendable : spendable - reserveKeeps))
                && !(noncesEnforced && x.Nonce < account.Nonce)).ToList();
        }

        /// <summary>
        /// Whether a transaction overspends, alone or with its sender's waiting transactions (<paramref name="txs"/>, without
        /// their Data): the reason, or null. The one check behind what a peer admits (<see cref="DoubleSpendReplayCheck"/>) and
        /// what a raw route answers (<see cref="PendingOverspendReason"/>), so the two cannot differ.
        /// </summary>
        private static string? OverspendWithWaiting(Transaction tx, List<WaitingRow> txs, LiteDB.ILiteCollection<Transaction> mempool, bool skipDebitGuard = false)
        {
            // A reserve's Recover() takes the place of its reserve's other waiting transactions when it enters the pool
            // (MempoolEvictionUtility.GiveWayToRecover): what they spend is not added to it. The debit guard below still
            // judges it beside a waiting Recover() of its reserve.
            if (txs.Count > 0 && !SameBlockDebitGuard.IsReserveRecover(tx))
            {
                var stateTreiAcct = StateData.GetSpecificAccountStateTrei(tx.FromAddress);
                if (stateTreiAcct != null)
                {
                    // A bonded validator's stake is not spendable (ValidatorBond).
                    var bonded = VerifiedXCore.Services.ValidatorBond.LockedAmount(tx.FromAddress, (Globals.LastBlock?.Height ?? 0) + 1);
                    // A bonded address may hold less than its stake (a validator seeded without it): what it can spend is
                    // then nothing, not a negative amount that every transaction "exceeds". And a transaction that takes
                    // nothing (its exit) takes nothing from the stake.
                    var spendable = bonded > 0M ? Math.Max(0M, stateTreiAcct.Balance - bonded) : stateTreiAcct.Balance;
                    var takesNothing = bonded > 0M && tx.Amount + tx.Fee == 0M;
                    txs = StillPayable(txs, stateTreiAcct, spendable);
                    var amount = txs.Sum(x => x.Amount + x.Fee);
                    var amountTotal = amount + tx.Amount + tx.Fee;
                    if (!takesNothing && amountTotal > spendable)
                        return $"{SameBlockDebitGuard.ReasonPrefix}: {tx.FromAddress} has {amount} VFX waiting to be spent and this transaction takes {tx.Amount + tx.Fee}; it can spend {spendable}.";
                }
            }

            // vBTC V2 Transfer: Mempool overspend check.
            // Iterates per-contract outflows (single shape → one entry, multi shape → one per
            // input) so single and multi transfers from the same sender are jointly accounted
            // and cannot combine to overspend one contract.
            if (tx.TransactionType == TransactionType.VBTC_V2_TRANSFER && tx.Data != null)
            {
                try
                {
                    var txOutflows = Bitcoin.Services.VBTCService.GetVbtcV2TransferOutflows(tx);
                    if (txOutflows.Any())
                    {
                        // From the sender's rows already read above, not a second read of the pool.
                        // More than may wait are here only when some are no longer covered (VbtcTransfersAhead): those are not read.
                        var otherVbtcRows = txs.Where(x => x.TransactionType == TransactionType.VBTC_V2_TRANSFER).ToList();
                        if (otherVbtcRows.Count > MempoolEvictionUtility.MaxPendingVbtcTransfersPerSender)
                            otherVbtcRows = SameBlockDebitGuard.StillCovered(otherVbtcRows, mempool);
                        var otherVbtcTxs = WholeRows(mempool, otherVbtcRows);

                        // Each waiting transfer read once, not once per vault this one draws on.
                        var waitingOutflows = Bitcoin.Services.VBTCService.TransferOutflowsByVault(otherVbtcTxs);
                        var onlyThoseThatFit = false;

                        foreach (var (txScUID, txAmount) in txOutflows)
                        {
                            decimal PendingTotal() => txAmount + (waitingOutflows.TryGetValue(txScUID, out var waitingOnVault) ? waitingOnVault.Sum() : 0M);
                            var pendingTotal = PendingTotal();

                            var scState = SmartContractStateTrei.GetSmartContractState(txScUID);
                            if (scState != null)
                            {
                                bool isOwner = tx.FromAddress == scState.OwnerAddress;
                                if (!isOwner && VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasLedger(scState))
                                {
                                    var receivedPlusSent = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.ReceivedPlusSent(scState, tx.FromAddress);
                                    // Debit rows carry NEGATIVE amounts, so balance = received + sent.
                                    // (The old "received - sent" ADDED historical outflows back in,
                                    // inflating the balance and disabling this guard.)
                                    if (pendingTotal > receivedPlusSent && !onlyThoseThatFit)
                                    {
                                        // A waiting transfer that alone draws more than its sender now holds is refused by every block: it takes nothing.
                                        onlyThoseThatFit = true;
                                        var covered = SameBlockDebitGuard.StillCovered(otherVbtcRows, mempool).Select(x => x.Hash).ToHashSet(StringComparer.Ordinal);
                                        waitingOutflows = Bitcoin.Services.VBTCService.TransferOutflowsByVault(otherVbtcTxs.Where(x => covered.Contains(x.Hash)).ToList());
                                        pendingTotal = PendingTotal();
                                    }
                                    if (pendingTotal > receivedPlusSent)
                                        return $"{SameBlockDebitGuard.ReasonPrefix}: {tx.FromAddress} moves {pendingTotal} vBTC of {txScUID} with its waiting transfers; it holds {receivedPlusSent}."; // vBTC overspend detected
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            // NEW-07: every debit-writing type (vBTC V2/V1 and fungible tokens, both data shapes), jointly with the
            // sender's pending transactions. The vBTC V2 check above only counted typed transfers against each other.
            if (skipDebitGuard) return null;
            var (ok, reason) = SameBlockDebitGuard.CheckAgainstPending(tx, txs.Select(w => w.WithoutData()), WholeRowOf(mempool));
            return ok ? null : reason;
        }

        /// <param name="beside">Plain transfers of the sender's that a peer is sent before it and that are not in this node's mempool yet: counted as waiting ones.</param>
        public static async Task<bool> DoubleSpendReplayCheck(Transaction tx, bool skipDebitGuard = false, IEnumerable<Transaction>? beside = null)
        {
            bool result = false;

            if (Globals.MemBlocks.Any())
            {
                var txExist = Globals.MemBlocks.ContainsKey(tx.Hash);
                if (txExist)
                {
                    result = true;//replay or douple spend has occured
                }
            }

            if(result)
            {
                return result;//replay or douple spend has occured
            }

            var mempool = GetPool();
            // The sender's waiting rows without their Data: counted and summed here, and read whole below only where a check
            // reads a row's Data.
            var txs = WaitingRows(mempool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash);
            if (beside != null)
                txs.AddRange(beside.Where(x => txs.All(waits => waits.Hash != x.Hash)).ToList()
                    .Select(x => new WaitingRow(x.Id, x.Hash, x.FromAddress, x.TransactionType, x.Amount, x.Fee, x.Nonce, x.Signature, x.TransactionRating)));

            if (OverspendWithWaiting(tx, txs, mempool, skipDebitGuard) != null)
                return true;//douple spend or overspend has occured

            //double NFT transfer or burn check
            if (tx.TransactionType != TransactionType.TX && 
                tx.TransactionType != TransactionType.ADNR && 
                tx.TransactionType != TransactionType.VOTE_TOPIC && 
                tx.TransactionType != TransactionType.VOTE && 
                tx.TransactionType != TransactionType.DSTR &&
                tx.TransactionType != TransactionType.RESERVE &&
                tx.TransactionType != TransactionType.NFT_SALE &&
                tx.TransactionType != TransactionType.VBTC_V2_TRANSFER &&
                tx.TransactionType != TransactionType.VBTC_V2_CONTRACT_CREATE &&
                tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_REGISTER &&
                tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_EXIT &&
                tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT &&
                tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST &&
                tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE &&
                tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_CANCEL &&
                tx.TransactionType != TransactionType.VBTC_V2_COIN_PIN &&
                tx.TransactionType != TransactionType.VBTC_V2_S3C_VAULT_MOVE &&
                tx.TransactionType != TransactionType.VALIDATOR_EVIDENCE &&
                tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_VOTE &&
                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_LOCK &&
                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_UNLOCK &&
                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK &&
                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC &&
                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE &&
                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL &&
                tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_BURN_REFUND &&
                tx.TransactionType != TransactionType.VFX_SHIELD &&
                tx.TransactionType != TransactionType.VFX_UNSHIELD &&
                tx.TransactionType != TransactionType.VFX_PRIVATE_TRANSFER &&
                tx.TransactionType != TransactionType.VBTC_V2_SHIELD &&
                tx.TransactionType != TransactionType.VBTC_V2_UNSHIELD &&
                tx.TransactionType != TransactionType.VBTC_V2_PRIVATE_TRANSFER &&
                !VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType))
            {
                if(tx.Data != null)
                {
                    var scInfo = TransactionUtility.GetSCTXFunctionAndUID(tx);
                    if (!scInfo.Item1)
                        return false;

                    var txData = tx.Data;

                    string scUID = "";
                    string function = "";
                    bool skip = false;
                    JToken? scData = null;
                    try
                    {
                        var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                        scData = scDataArray[0];

                        function = (string?)scData["Function"];
                        scUID = (string?)scData["ContractUID"];
                        skip = true;
                    }
                    catch { }

                    try
                    {
                        if (!skip)
                        {
                            var jobj = JObject.Parse(txData);
                            scUID = jobj["ContractUID"]?.ToObject<string?>();
                            function = jobj["Function"]?.ToObject<string?>();
                        }
                    }
                    catch { }

                    if (!string.IsNullOrWhiteSpace(function))
                    {
                        switch (function)
                        {
                            case "Transfer()":
                                //do something
                                var otherTransferTxs = WholeRows(mempool, WaitingRows(mempool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash)
                                    .Where(x => x.TransactionType == TransactionType.NFT_TX || x.TransactionType == TransactionType.NFT_BURN));
                                if(otherTransferTxs.Count() > 0)
                                {
                                    foreach(var ottx in otherTransferTxs)
                                    {
                                        if(ottx.TransactionType == TransactionType.NFT_TX || ottx.TransactionType == TransactionType.NFT_BURN)
                                        {
                                            if(ottx.Data != null)
                                            {
                                                var memscInfo = TransactionUtility.GetSCTXFunctionAndUID(ottx);
                                                if(memscInfo.Item1 && memscInfo.Item2)
                                                {
                                                    var ottxDataArray = JsonConvert.DeserializeObject<JArray>(ottx.Data);
                                                    if (ottxDataArray != null)
                                                    {
                                                        var ottxData = ottxDataArray[0];

                                                        var ottxFunction = (string?)ottxData["Function"];
                                                        var ottxscUID = (string?)ottxData["ContractUID"];
                                                        if (!string.IsNullOrWhiteSpace(ottxFunction))
                                                        {
                                                            if (ottxscUID == scUID)
                                                            {
                                                                //FAIL
                                                                return false;
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }

                                break;
                            case "Burn()":
                                var otherBurnTxs = WholeRows(mempool, WaitingRows(mempool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash)
                                    .Where(x => x.TransactionType == TransactionType.NFT_TX || x.TransactionType == TransactionType.NFT_BURN));
                                if (otherBurnTxs.Count() > 0)
                                {
                                    foreach (var obtx in otherBurnTxs)
                                    {
                                        if (obtx.TransactionType == TransactionType.NFT_TX || obtx.TransactionType == TransactionType.NFT_BURN)
                                        {
                                            if (obtx.Data != null)
                                            {
                                                var memscInfo = TransactionUtility.GetSCTXFunctionAndUID(obtx);
                                                if(memscInfo.Item1 && memscInfo.Item2)
                                                {
                                                    var ottxDataArray = JsonConvert.DeserializeObject<JArray>(obtx.Data);
                                                    if (ottxDataArray != null)
                                                    {
                                                        var ottxData = ottxDataArray[0];

                                                        var ottxFunction = (string?)ottxData["Function"];
                                                        var ottxscUID = (string?)ottxData["ContractUID"];
                                                        if (!string.IsNullOrWhiteSpace(ottxFunction))
                                                        {
                                                            if (ottxscUID == scUID)
                                                            {
                                                                //FAIL
                                                                return false;
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                                break;
                            case string i when i == "TokenTransfer()" || i == "TokenBurn()":
                                {
                                    var waitingRows = WaitingRows(mempool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash);
                                    if(waitingRows.Count() > 0)
                                    {
                                        decimal xferBurnAmount = 0.0M;
                                        var originaljobj = JObject.Parse(tx.Data);
                                        var tokenTicker = originaljobj["TokenTicker"]?.ToObject<string?>();
                                        var amount = originaljobj["Amount"]?.ToObject<decimal?>();

                                        if (amount == null)
                                            return false;

                                        var tokenAccount = StateData.GetSpecificAccountStateTrei(tx.FromAddress)?.TokenAccounts?.Where(x => x.TokenTicker == tokenTicker).FirstOrDefault();

                                        if (tokenAccount == null)
                                            return false;

                                        xferBurnAmount += amount.Value;

                                        // Only the NFT_TX rows are read: the others were only counted.
                                        var otherTxs = WholeRows(mempool, waitingRows.Where(x => x.TransactionType == TransactionType.NFT_TX));
                                        foreach (var otx in otherTxs)
                                        {
                                            if (otx.TransactionType == TransactionType.NFT_TX)
                                            {
                                                if (otx.Data != null)
                                                {
                                                    var memscInfo = TransactionUtility.GetSCTXFunctionAndUID(otx);
                                                    if(!memscInfo.Item2 && memscInfo.Item1)
                                                    {
                                                        var jobj = JObject.Parse(otx.Data);
                                                        var otscUID = jobj["ContractUID"]?.ToObject<string?>();
                                                        var otFunction = jobj["Function"]?.ToObject<string?>();

                                                        if (otscUID == scUID)
                                                        {
                                                            var otTokenTicker = jobj["TokenTicker"]?.ToObject<string?>();
                                                            if (otFunction != null)
                                                            {
                                                                if (otFunction == "TokenTransfer()" || otFunction == "TokenBurn()")
                                                                {
                                                                    // Read for these two alone: any other call may carry an Amount that is no number.
                                                                    var otAmount = jobj["Amount"]?.ToObject<decimal?>();
                                                                    if (otAmount != null)
                                                                    {
                                                                        if (otTokenTicker == tokenTicker)
                                                                        {
                                                                            xferBurnAmount += otAmount.Value;
                                                                        }

                                                                    }
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }

                                        if(xferBurnAmount > tokenAccount.Balance) return false; //failed due to overspend/overburn
                                    }
                                }
                                break;
                            case "TransferCoinMulti()":
                                {
                                    var jobj = JObject.Parse(txData);
                                    var signatureInput = jobj["SignatureInput"]?.ToObject<string?>();

                                    if (signatureInput == null)
                                        return false;

                                    if (Globals.MemMutliTransfers.ContainsKey(signatureInput))
                                        return false;
                                }
                                break;
                            default:
                                break;
                        }
                    }
                    
                }
            }
            return result;
        }

        public static async Task<Transaction?> GetNetworkTXByHash(string txHash, int startAtBlock = 0, bool startAtBeginning = false, bool forcedRun = false)
        {
            var output = "";
            var coreCount = Environment.ProcessorCount;
            Transaction? txResult = null;
            if (coreCount >= 4 || Globals.RunUnsafeCode || forcedRun)
            {
                if (!string.IsNullOrEmpty(txHash))
                {
                    try
                    {
                        txHash = txHash.Replace(" ", "");//removes any whitespace before or after in case left in.
                        var blocks = BlockchainData.GetBlocks();
                        var height = Convert.ToInt32(Globals.LastBlock.Height) - startAtBlock;
                        bool resultFound = false;

                        var integerList = startAtBeginning ? Enumerable.Range(startAtBlock, height + 1) : Enumerable.Range(startAtBlock, height + 1).Reverse();
                        Parallel.ForEach(integerList, new ParallelOptions { MaxDegreeOfParallelism = coreCount <= 4 ? 2 : 4 }, (blockHeight, loopState) =>
                        {
                            var block = blocks.Query().Where(x => x.Height == blockHeight).FirstOrDefault();
                            if (block != null)
                            {
                                var txs = block.Transactions.ToList();
                                var result = txs.Where(x => x.Hash == txHash).FirstOrDefault();
                                if (result != null)
                                {
                                    resultFound = true;
                                    txResult = result;
                                    loopState.Break();
                                }
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        return txResult;
                    }
                }
            }
            else
            {
                return txResult;
            }

            return txResult;
        }

        public static LiteDB.ILiteCollection<Transaction> GetAll()
        {
            var collection = DbContext.DB_Wallet.GetCollection<Transaction>(DbContext.RSRV_TRANSACTIONS);
            return collection;
        }

        public static IEnumerable<Transaction> GetAllLocalTransactions(bool showFailed = false)
        {
            var transactions = GetAll().Query().Where(x => x.TransactionStatus != TransactionStatus.Failed).ToEnumerable();

            if (showFailed)
                transactions = GetAll().Query().Where(x => true).ToEnumerable();

            return transactions;
        }

        public static Transaction? GetTxByHash(string hash)
        {
            var transaction = GetAll().Query().Where(x => x.Hash == hash).FirstOrDefault();

            return transaction;
        }

        /// <summary>
        /// Updates the status of EVERY local wallet row matching the hash. Same-wallet
        /// reserve sends store two rows under one hash (negative sender copy + recipient
        /// copy) — FirstOrDefault-based flips left the second row stuck forever.
        /// </summary>
        public static async Task UpdateTxStatusForAllByHash(string hash, TransactionStatus status)
        {
            try
            {
                var txDb = Transaction.GetAll();
                var rows = txDb.Query().Where(x => x.Hash == hash).ToList();
                foreach (var row in rows)
                {
                    row.TransactionStatus = status;
                    await txDb.UpdateSafeAsync(row);
                }
            }
            catch { }
        }

        public static IEnumerable<Transaction> GetTxByBlock(long height)
        {
            var transactions = GetAll().Query().Where(x => x.Height == height).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetSuccessfulLocalTransactions(bool showFailed = false)
        {
            var transactions = GetAll().Query().Where(x => x.TransactionStatus == TransactionStatus.Success).ToEnumerable();

            if (showFailed)
                transactions = GetAll().Query().Where(x => true).ToEnumerable();

            return transactions;
        }
        public static IEnumerable<Transaction> GetReserveLocalTransactions(bool showFailed = false)
        {
            var transactions = GetAll().Query().Where(x => x.TransactionStatus == TransactionStatus.Reserved).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalMinedTransactions(bool showFailed = false)
        {
            var transactions = GetAll().Query().Where(x =>  x.FromAddress == "Coinbase_BlkRwd").ToEnumerable();

            if (showFailed)
                transactions = GetAll().Query().Where(x => true).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalPendingTransactions()
        {
            var transactions = GetAll().Query().Where(x => x.TransactionStatus == TransactionStatus.Pending).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalFailedTransactions()
        {
            var transactions = GetAll().Query().Where(x => x.TransactionStatus == TransactionStatus.Failed).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalTransactionsSinceBlock(long blockHeight)
        {
            var transactions = GetAll().Query().Where(x => x.Height >= blockHeight).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalTransactionsBeforeBlock(long blockHeight)
        {
            var transactions = GetAll().Query().Where(x => x.Height < blockHeight).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalTransactionsSinceDate(long timestamp)
        {
            var transactions = GetAll().Query().Where(x => x.Timestamp >= timestamp).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalTransactionsBeforeDate(long timestamp)
        {
            var transactions = GetAll().Query().Where(x => x.Timestamp < timestamp).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalVoteTransactions()
        {
            var transactions = GetAll().Query().Where(x => x.TransactionType == TransactionType.VOTE).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalVoteTopics()
        {
            var transactions = GetAll().Query().Where(x => x.TransactionType == TransactionType.VOTE_TOPIC).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetLocalAdnrTransactions()
        {
            var transactions = GetAll().Query().Where(x => x.TransactionType == TransactionType.ADNR).ToEnumerable();

            return transactions;
        }

        public static IEnumerable<Transaction> GetAllLocalTransactionsByAddress(string address)
        {
            var transactions = GetAll().Query().Where(x => x.FromAddress == address || x.ToAddress == address).ToEnumerable();

            return transactions;
        }
        public static IEnumerable<Transaction> GetAccountTransactionsLimit(string address, int limit = 50)
        {
            var transactions = GetAll();
            var query = transactions.Query()
                .OrderByDescending(x => x.Timestamp)
                .Where(x => x.FromAddress == address || x.ToAddress == address)
                .Limit(limit).ToEnumerable();
            return query;
        }

        public static IEnumerable<Transaction> GetTransactionsPaginated(int pageNumber, int resultPerPage, string? address = null)
        {
            var transactions = GetAll();
            if(address == null)
            {
                var query = transactions.Query()
                    .OrderByDescending(x => x.Timestamp)
                    .Offset((pageNumber - 1) * resultPerPage)
                    .Limit(resultPerPage).ToEnumerable();

                return query;
            }
            else
            {
                var query = transactions.Query()
                    .Where(x => x.FromAddress == address || x.ToAddress == address)
                    .OrderByDescending(x => x.Timestamp)
                    .Offset((pageNumber - 1) * resultPerPage)
                    .Limit(resultPerPage).ToEnumerable();

                return query;
            }
            
        }

    }

}
