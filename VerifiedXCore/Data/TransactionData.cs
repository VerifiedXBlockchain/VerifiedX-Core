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
        internal static IEnumerable<Transaction> GenesisPayments(IReadOnlyDictionary<string, decimal> balanceSheet)
        {
            var timeStamp = TimeUtil.GetTime();
            foreach (var item in balanceSheet)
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
                yield return gTrx;
            }
        }

        public static async Task AddTxToWallet(Transaction transaction, bool subtract = false)
        {
            // Kept as failed it was made and never sent: the answer of the request that made it names it, as the wallet's list does.
            if (transaction.TransactionStatus == TransactionStatus.Failed) NoteNotSent(transaction, "it failed before it was sent");
            using var step = VerifiedXCore.Services.NodeShutdown.BeginSendStep(transaction.Hash);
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

        /// <summary>
        /// A reserve account of this node's wallet whose transaction failed or left the pool unmined: its balances are worked out
        /// again from the state, less what this wallet's own transactions of that reserve still waiting in the pool take (their
        /// amount and fee) and plus what they lock (the amount of a send that is not a RESERVE transaction), as the wallet took them
        /// off when it sent them (WalletService.SendReserveTransaction). So the fee of the one that left is given back, a newer
        /// one still waiting keeps what it took, and working it out again gives the same figures. Nothing for an address that is
        /// not one of its reserves.
        /// </summary>
        internal static async Task ReconcileReserveWallet(string? address)
        {
            // Write, raise one's own counter, then read the other's (here and in OwnReserveSend): whichever of a send and a reconcile ends last sees the other.
            for (var pass = 0; pass < 3; pass++)
            {
                var sends = Interlocked.Read(ref _ownSends);
                Interlocked.Increment(ref _reconciles);
                // One reconcile at a time, from its read of the state to its save: else one that read before a block's credit saved
                // after the block's own reconcile, and its older figures stood. Nothing called inside reconciles again.
                await _reconciling.WaitAsync();
                try { await Reconcile(address); }
                finally { _reconciling.Release(); Interlocked.Increment(ref _reconciles); }
                if (Interlocked.Read(ref _ownSends) == sends) return; // else a send ran meanwhile: once more, at most three times
            }
        }

        /// <summary>
        /// Raised as a reconcile begins and once it has written (<see cref="_reconciles"/>), and as this node's own send of a
        /// reserve begins and once it has written its balance (<see cref="_ownSends"/>): a send that saw a reconcile in between
        /// works the reserve out again (it counted the row already, and the send's write took it off a second time), and a
        /// reconcile that saw a send in between works it out again (its figures were read before the send's).
        /// </summary>
        private static long _reconciles, _ownSends;
        private static readonly SemaphoreSlim _reconciling = new(1, 1);
        internal static long Reconciles => Interlocked.Read(ref _reconciles);

        /// <summary>
        /// One of this node's own sends of a reserve, from its insert to its balance write (<paramref name="insertAndWrite"/>):
        /// counted as it begins and ends, also when the insert is refused or throws, and then the reserve worked out again if a
        /// reconcile ran meanwhile. Before the send to the peers, which a failure here does not keep from them.
        /// </summary>
        internal static async Task<T> OwnReserveSend<T>(string? address, Func<Task<T>> insertAndWrite)
        {
            Interlocked.Increment(ref _ownSends);
            var seen = Reconciles;
            try { return await insertAndWrite(); }
            finally
            {
                Interlocked.Increment(ref _ownSends);
                if (Reconciles != seen)
                {
                    try { await ReconcileReserveWallet(address); }
                    catch (Exception ex) { ErrorLogUtility.LogError($"Reading reserve {address}'s wallet balance again failed: {ex.Message}", "TransactionData.OwnReserveSend()"); }
                }
            }
        }

        /// <summary>Test seams: in this node's own sends of a reserve between the insert and the balance write, and in a reconcile between its read and its save.</summary>
        internal static Func<Task>? BeforeOwnBalanceWriteForTests;
        internal static Func<Task>? BeforeReconcileSaveForTests;

        private static async Task Reconcile(string? address)
        {
            if (string.IsNullOrEmpty(address) || ReserveAccount.GetReserveAccountSingle(address) is not { } reserve) return;
            if (StateData.GetSpecificAccountStateTrei(address) is not { } state) return;
            var pool = GetPool();
            // A row of the wallet with no status (a reserve's vBTC transfer is stored without one) counts as waiting too; one past
            // its own deadline (a CallBack() of a payment no longer pending, a Recover() past its ten minutes) does not: it can no
            // longer be mined, and the pool's upkeep removes it.
            var now = TimeUtil.GetTime();
            var noncesEnforced = WalletService.ReplaceByFeeIsActive();
            var waiting = GetAll().Find(x => x.FromAddress == address)
                .Where(x => x.TransactionStatus is null or TransactionStatus.Pending && x.Hash != null && pool.Exists(p => p.Hash == x.Hash)
                    && !MempoolEvictionUtility.PastItsDeadline(x, now)
                    && StillPayable(x.TransactionType, Math.Abs(x.Amount) + Math.Abs(x.Fee), x.Nonce,
                        state, state.Balance, noncesEnforced, reserveKeeps: 0.5M)).ToList();
            // (The wallet keeps a sent transaction's amount and fee as negative figures.) Never below nothing: a second Recover()
            // still waiting when the first is mined, which took the whole balance, cannot pay its fee and is never mined.
            var available = Math.Max(0M, state.Balance - waiting.Sum(x => Math.Abs(x.Amount) + Math.Abs(x.Fee)));
            // A recovery in a peer's block can empty this reserve before upkeep removes our pending
            // payment. Only the balance still on the reserve can be locked by transactions in the pool.
            var pendingLocks = waiting.Where(x => x.TransactionType != TransactionType.RESERVE).Sum(x => Math.Abs(x.Amount));
            var locked = state.LockedBalance + Math.Min(Math.Max(0M, state.Balance), pendingLocks);
            if (BeforeReconcileSaveForTests is { } beforeSave) await beforeSave();
            if (reserve.AvailableBalance == available && reserve.LockedBalance == locked) return;
            (reserve.AvailableBalance, reserve.LockedBalance) = (available, locked);
            await ReserveAccount.SaveReserveAccount(reserve);
        }

        /// <summary><see cref="ReconcileReserveWallet"/> for each of <paramref name="addresses"/> once (rows that left the pool unmined).</summary>
        internal static async Task ReconcileReserveWallets(IEnumerable<string?> addresses)
        {
            foreach (var address in addresses.Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.Ordinal))
            {
                try { await ReconcileReserveWallet(address); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Reading reserve {address}'s wallet balance again failed: {ex.Message}", "TransactionData.ReconcileReserveWallets()"); }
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
                            await ReconcileReserveWallet(tx.FromAddress); // a reserve's own: its wallet balance read again too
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
        /// <param name="waitForAPeer">For a send a wallet endpoint answers: wait for the peers' answers
        /// (<see cref="RelayOwn"/>) and give why not when none took it, in the words of <see cref="NotSentMessage"/>. A
        /// background sender leaves it false: its transaction waits in the mempool, which sends it again.</param>
        public static async Task<string?> SubmitOwnTransaction(Transaction transaction, string balanceAddress, decimal debit, bool waitForAPeer = false)
        {
            if (await PoolOwnTransaction(transaction, balanceAddress, debit) is { } refused)
            {
                if (waitForAPeer) NoteNotSent(transaction, refused);
                return refused;
            }
            if (waitForAPeer)
                return await RelayOwn(transaction, pooled: true) is { } notSent ? NotSentMessage(transaction, notSent) : null;
            await VerifiedXCore.P2P.P2PClient.SendTXMempool(transaction);
            return null;
        }

        /// <summary>
        /// The first half of <see cref="SubmitOwnTransaction"/>: into this node's mempool and, once that has it, its wallet,
        /// before any peer is asked. Null when it waits there; otherwise why not.
        /// </summary>
        /// <param name="alsoRecord">What the caller keeps of a transaction that waits, written with the wallet's record.</param>
        internal static async Task<string?> PoolOwnTransaction(Transaction transaction, string balanceAddress, decimal debit, Action? alsoRecord = null)
        {
            using var send = VerifiedXCore.Services.NodeShutdown.BeginSend();
            if (!await AddToPool(transaction, oneWaitingPerSender: true))
            {
                var limit = MempoolEvictionUtility.SenderLimitRefusal(transaction);
                return limit == null ? $"{MempoolRefusedPrefix} (it conflicts with one already waiting)." : $"{MempoolRefusedPrefix}: {limit}";
            }
            if (alsoRecord != null) await RecordPooled(transaction, () => { alsoRecord(); return Task.CompletedTask; });
            await RecordPooled(transaction, () => RecordOwn(transaction, balanceAddress, debit));
            return null;
        }

        /// <summary>
        /// The shared step of a send a wallet endpoint answers: into this node's mempool, then, only once the mempool has it,
        /// into its wallet (<paramref name="record"/>), then out to the peers, whose answers are waited for
        /// (<see cref="RelayOwn"/>). Null when it was accepted; otherwise why it was not sent, and nothing of it is recorded.
        /// </summary>
        internal static async Task<string?> SendOwn(Transaction transaction, Func<Task> record)
        {
            bool pooled;
            using (VerifiedXCore.Services.NodeShutdown.BeginSend())
            {
                pooled = await AddToPool(transaction);
                if (pooled) await RecordPooled(transaction, record);
            }
            return await RelayOwn(transaction, pooled);
        }

        /// <summary><see cref="SendOwn(Transaction, Func{Task})"/> with the usual record: the wallet's row, and <paramref name="debit"/> off the balance of <paramref name="balanceAddress"/>.</summary>
        internal static Task<string?> SendOwn(Transaction transaction, string balanceAddress, decimal debit) =>
            SendOwn(transaction, () => RecordOwn(transaction, balanceAddress, debit));

        private static async Task RecordOwn(Transaction transaction, string balanceAddress, decimal debit)
        {
            await AddTxToWallet(transaction, true);
            await AccountData.UpdateLocalBalance(balanceAddress, debit);
        }

        /// <summary>
        /// Records a transaction that waits in this node's mempool in its wallet. It goes out whatever fails here (the mempool
        /// sends it), so a fault in the wallet's own records is logged and not answered: told that it was not sent, the caller
        /// would make a second one. As <see cref="SendSubmitted"/> does for one submitted already signed.
        /// </summary>
        internal static async Task RecordPooled(Transaction transaction, Func<Task> record)
        {
            try { await record(); }
            catch (Exception ex) { ErrorLogUtility.LogError($"{transaction.Hash} waits in the mempool; recording it in the wallet failed: {ex}", "TransactionData.RecordPooled()"); }
        }

        /// <summary>
        /// Sends a transaction this node made out to its peers and waits for their answers (P2PClient.SendTXMempoolAndHear,
        /// at most P2PClient.RelayAnswerLimit in all), so the wallet endpoint can say what they did. A transaction this node's
        /// mempool took (<paramref name="pooled"/>, what AddToPool answered) is answered as accepted whatever the peers
        /// answered (null), and nothing is taken back because of their answers: a peer that answers it refused it may still
        /// keep and relay it, it may be in a block already, and a peer at capacity answers so unjudged, so a send taken back
        /// and sent again could be mined twice. When no peer took it the API marks the answer (NotRelayedAnswer): not relayed,
        /// waiting in this node's mempool (which sends it again until it expires), the peers' counts, and not to send it
        /// again. One this node's mempool refused is not relayed at all, and why is returned.
        /// </summary>
        public static async Task<string?> RelayOwn(Transaction transaction, bool pooled) =>
            (await RelayOwnHeard(transaction, pooled)).NotSent;

        /// <summary>The refusal a wallet endpoint gives for a transaction this node's mempool did not take (it is not relayed).</summary>
        public const string NotPooledWords = "this node's mempool did not take it, so it was not sent to any peer";

        /// <summary>What <see cref="RelayOwnHeard"/> found: whether a peer took it, whether it waits in this node's mempool,
        /// why the wallet endpoint answers it as not sent (null when it is answered as accepted), and why no peer has it.</summary>
        public sealed record OwnRelay(bool Relayed, bool WaitsInMempool, string? NotSent, string? NoneTook);

        internal static async Task<OwnRelay> RelayOwnHeard(Transaction transaction, bool pooled)
        {
            if (!pooled)
            {
                // Which limit of its sender kept it out, when one did: what the owner can do about it.
                var why = MempoolEvictionUtility.SenderLimitRefusal(transaction) is { } limit ? $"{NotPooledWords} ({limit.TrimEnd('.')})" : NotPooledWords;
                NoteNotSent(transaction, why);
                ErrorLogUtility.LogError($"Transaction {transaction.Hash} of {transaction.FromAddress}: {why}.", "TransactionData.RelayOwn()");
                return new OwnRelay(false, false, why, why);
            }
            var answers = await HearAndRecord(transaction);
            if (answers.NoneTookReason() is not { } noneTook)
            {
                // What was noted of an earlier send of it gives way, and whoever keeps that note finds out (TakenSince).
                if (NotRelayed.ContainsKey(transaction.Hash)) NotRelayed[transaction.Hash] = (null, Environment.TickCount64);
                return new OwnRelay(true, true, null, null);
            }
            // Looked at again after the wait: a block may have taken it out of the mempool meanwhile. One that cannot be looked up
            // is answered as waiting: it was put there, and told that it was not sent its owner would send a second one.
            bool stillWaits;
            try { stillWaits = GetPool().FindOne(x => x.Hash == transaction.Hash) != null; }
            catch (Exception ex) { stillWaits = true; ErrorLogUtility.LogError($"{transaction.Hash} could not be looked up in the mempool: {ex.Message}", "TransactionData.RelayOwn()"); }
            NoteNotRelayed(transaction.Hash, waitsInMempool: stillWaits, answers, leftTheMempool: !stillWaits);
            ErrorLogUtility.LogError($"Transaction {transaction.Hash} of {transaction.FromAddress}: {noneTook}. {(stillWaits ? WaitsHereWords : LeftTheMempoolWords)}.", "TransactionData.RelayOwn()");
            return new OwnRelay(false, stillWaits, null, noneTook);
        }

        /// <summary>The peers' answers, kept in the wallet's record of its sends (<see cref="SendRecord"/>), where they outlive the answer to this send.</summary>
        private static async Task<VerifiedXCore.P2P.P2PClient.RelayAnswers> HearAndRecord(Transaction transaction)
        {
            SendRecord.Sending(transaction);
            VerifiedXCore.P2P.P2PClient.RelayAnswers? answers = null;
            try { return answers = await HearPeers(transaction); }
            finally { SendRecord.Heard(transaction.Hash, answers); }
        }

        /// <summary>
        /// Sends a transaction that waits in the mempool to the peers again. Of one that was sent from here and that no peer is known to have, the
        /// answers are heard this time too, without holding up the caller: "only this node has it" ends once a peer takes it.
        /// </summary>
        internal static Task SendWaitingAgain(Transaction transaction)
        {
            if (!SendRecord.WaitsForAPeer(transaction.Hash)) return VerifiedXCore.P2P.P2PClient.SendTXMempool(transaction);
            SafeTask.Forget(HearAgain(transaction), "TransactionData.SendWaitingAgain()");
            return Task.CompletedTask;
        }

        private static async Task HearAgain(Transaction transaction)
        {
            var answers = await HearAndRecord(transaction);
            if (answers.Took > 0 && NotRelayed.ContainsKey(transaction.Hash)) NotRelayed[transaction.Hash] = (null, Environment.TickCount64);
        }

        /// <summary>What a not-sent or not-relayed answer says of a transaction no peer took that waits in this node's
        /// mempool: the mempool sends it to the peers again, so a second send of it could be mined beside it.</summary>
        public const string WaitsHereWords = "It waits in this node's mempool, from which this node sends it to its peers again while it keeps it there: do not send it again";

        /// <summary>What is said of a transaction no peer took that left this node's mempool while the peers were asked.</summary>
        public const string LeftTheMempoolWords = "It is no longer in this node's mempool (a block may have taken it): check the chain before sending it again";

        /// <summary>What the API knows of an own transaction no peer took (<see cref="RelayOwnHeard"/>).</summary>
        /// <param name="WhyNotPooled">Why this node's own mempool did not take it (it was not sent at all); null when it did.</param>
        public sealed record NotRelayedNote(string Hash, bool WaitsInMempool, VerifiedXCore.P2P.P2PClient.RelayAnswers Answers, bool LeftTheMempool = false, string? WhyNotPooled = null)
        {
            /// <summary>In one word: not sent (its own mempool refused it), or what the peers' answers come to. One that left the
            /// mempool meanwhile may be in a block, whatever they answered.</summary>
            public string Status => WaitsInMempool ? Answers.Status : LeftTheMempool ? VerifiedXCore.P2P.P2PClient.RelayAnswers.Unknown : NotSent;
            public const string NotSent = "NotSent";
        }

        /// <summary>
        /// This node's own transactions no peer took (<see cref="RelayOwnHeard"/>) in the last <see cref="NotRelayedKeptMs"/>,
        /// with when each was noted, for a message that names one (<see cref="NotRelayedNoteFor"/>). The wallet API marks its
        /// answers from the notes of its own request (NotRelayedAnswer), not from these. At most <see cref="NotRelayedKept"/>
        /// are kept, the oldest given up first.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (NotRelayedNote? Note, long AtMs)> NotRelayed = new();
        internal const int NotRelayedKept = 1024;
        internal const long NotRelayedKeptMs = 10 * 60 * 1000;

        /// <summary>Notes a transaction that was made and not sent to any peer, for the answer of the request that made it: its id and <paramref name="why"/>.</summary>
        internal static void NoteNotSent(Transaction transaction, string why)
        {
            if (string.IsNullOrEmpty(transaction.Hash)) return;
            NoteNotRelayed(transaction.Hash, waitsInMempool: false, new VerifiedXCore.P2P.P2PClient.RelayAnswers(0, 0, 0), leftTheMempool: false, why.TrimEnd('.'));
            SendRecord.NotSent(transaction, why.TrimEnd('.'));
        }

        private static void NoteNotRelayed(string hash, bool waitsInMempool, VerifiedXCore.P2P.P2PClient.RelayAnswers answers, bool leftTheMempool, string? whyNotPooled = null)
        {
            var note = new NotRelayedNote(hash, waitsInMempool, answers, leftTheMempool, whyNotPooled);
            NotRelayedAnswer.Note(note);
            var now = Environment.TickCount64;
            NotRelayed[hash] = (note, now);
            if (NotRelayed.Count <= NotRelayedKept) return;
            foreach (var old in NotRelayed.Where(x => now - x.Value.AtMs > NotRelayedKeptMs).Select(x => x.Key).ToList())
                NotRelayed.TryRemove(old, out _);
            foreach (var old in NotRelayed.OrderBy(x => x.Value.AtMs).Take(Math.Max(0, NotRelayed.Count - NotRelayedKept)).Select(x => x.Key).ToList())
                NotRelayed.TryRemove(old, out _);
        }

        /// <summary>What is known of an own transaction no peer took, by its hash (null when a peer took it, or it is long gone).</summary>
        public static NotRelayedNote? NotRelayedNoteFor(string hash) => NotRelayed.TryGetValue(hash, out var held) ? held.Note : null;

        /// <summary>Whether a peer took an own transaction on a later send of it, after none had (false when it is long gone).</summary>
        internal static bool TakenSince(string hash) => NotRelayed.TryGetValue(hash, out var held) && held.Note == null;

        /// <summary>Sends a transaction to the peers and hears their answers (P2PClient.SendTXMempoolAndHear). Test seam.</summary>
        internal static Func<Transaction, Task<VerifiedXCore.P2P.P2PClient.RelayAnswers>> HearPeers = VerifiedXCore.P2P.P2PClient.SendTXMempoolAndHear;

        /// <summary>What a wallet endpoint says of a transaction it made that no peer took (<see cref="RelayOwn"/>).</summary>
        public static string NotSentMessage(Transaction transaction, string why) => $"Transaction {transaction.Hash} was not sent: {why}.";

        /// <summary>
        /// Sends a reserve's Recover() this node made, as <see cref="SubmitOwnTransaction"/> sends a transaction, and waits for
        /// what the peers answer it (P2PClient.SendTXMempoolAndHear): a Recover() is dead ten minutes after it is signed, so its
        /// owner is told when it went nowhere. Null when a peer took it; otherwise why not, and whether it waits in this node's
        /// mempool. Nothing is recorded or sent when this node's own mempool does not take it.
        /// </summary>
        public static async Task<string?> SubmitOwnRecover(Transaction transaction)
        {
            bool taken;
            using (VerifiedXCore.Services.NodeShutdown.BeginSend())
            {
                var nonceBefore = VerifiedXCore.Services.RecoveryReceipts.NonceBefore(transaction);
                taken = await OwnReserveSend(transaction.FromAddress, async () =>
                {
                    if (!await AddToPool(transaction)) return false;
                    await RecordPooled(transaction, async () =>
                    {
                        await AddTxToWallet(transaction, true);
                        if (BeforeOwnBalanceWriteForTests is { } between) await between();
                        ReserveAccount.UpdateOnlyBalance(transaction.FromAddress, transaction.Fee + transaction.Amount);
                    });
                    return true;
                });
                if (taken) VerifiedXCore.Services.RecoveryReceipts.Sent(transaction, nonceBefore);
            }
            return taken ? await RelayOwnRecover(transaction) : "this node's mempool did not take it";
        }

        /// <summary>
        /// Relays a reserve's Recover() this node's mempool took, made here or sent raw: reported sent only when a peer took
        /// it, as the Recover endpoint does, since its signature is dead ten minutes after it is made. A second one is no
        /// second spend (it replaces the first: MempoolEvictionUtility.GiveWayToRecover), and it stays in the mempool either
        /// way. Null when a peer took it; otherwise why not.
        /// </summary>
        public static async Task<string?> RelayOwnRecover(Transaction transaction)
        {
            var heard = await RelayOwnHeard(transaction, pooled: true);
            return heard.Relayed ? null : $"{heard.NoneTook}. {(heard.WaitsInMempool ? WaitsHereWords : LeftTheMempoolWords)}";
        }

        /// <summary>What is said of a Recover() no peer took (<see cref="RelayOwnRecover"/>): not sent when each peer refused it,
        /// none is connected or this node's own mempool refused it; not known when a peer gave no answer.</summary>
        public static string RecoverNotTakenMessage(Transaction transaction, string why) =>
            NotRelayedNoteFor(transaction.Hash)?.Status == VerifiedXCore.P2P.P2PClient.RelayAnswers.Unknown
                ? $"It is not known whether Recover() {transaction.Hash} reached a peer: {why}."
                : $"Recover() {transaction.Hash} was not sent: {why}.";

        /// <param name="oneWaitingPerSender">This node's own transaction: once nonces are enforced it is not put beside another
        /// of its sender's waiting transactions (AccountStateTrei.NonceForOwnTransaction), judged under the admission lock, so
        /// one put in the pool while this one was being built and checked keeps the nonce.</param>
        public static async Task<bool> AddToPool(Transaction transaction, bool oneWaitingPerSender = false)
        {
            using var step = VerifiedXCore.Services.NodeShutdown.BeginSendStep(transaction.Hash);
            var TransactionPool = GetPool();
            if (SenderWaitingLimit.Refusal(transaction, TransactionPool) != null) return false;

            // A block is built only from rated transactions (MempoolSizeUtility). A peer rates what it receives; the
            // routes of this node that send their own (every vBTC route, local and raw) did not, so this node never
            // put the transactions sent through it in its own blocks and left them to its peers (on a network of one
            // validator, to nobody). Rated here when the sender has not (third pass, 14 October 2026).
            if (transaction.TransactionRating == null)
            {
                try { transaction.TransactionRating = await TransactionRatingService.GetTransactionRating(transaction); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Rating transaction {transaction.Hash} failed: {ex.Message}", "TransactionData.AddToPool()"); }
            }

            VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.LookBeforeAdmission(transaction);
            if (IsPoolConflict(transaction))
                return false;

            // What the producer reads of its text, read before the lock and kept once it is in (as TryAdmitAndInsert does).
            var facts = CandidateFacts.Holds(transaction.Hash) ? null : CandidateFacts.ReadAhead(transaction);
            // Under the admission lock, as TryAdmitAndInsert: this node's own submissions arriving together cannot all pass
            // a per-sender limit before any of them is in the pool.
            lock (MempoolEvictionUtility.AdmitLock)
            {
                if (MempoolEvictionUtility.RecoveryPastDeadline(transaction, facts)) return false;
                if (MempoolEvictionUtility.SenderLimitRefusal(transaction, TransactionPool) is { } overLimit)
                {
                    LogUtility.Log($"[Mempool] Not adding {transaction.Hash}: {overLimit}", "TransactionData.AddToPool()");
                    return false;
                }
                if (oneWaitingPerSender && AccountStateTrei.NonceForOwnTransaction(transaction.FromAddress).Waits is { } waits)
                {
                    LogUtility.Log($"[Mempool] Not adding {transaction.Hash}: {waits}", "TransactionData.AddToPool()");
                    return false;
                }
                if (MempoolNullifierTracker.ClaimForPool(transaction) is { } spent)
                {
                    LogUtility.Log($"[Mempool] Not adding {transaction.Hash}: {spent}", "TransactionData.AddToPool()");
                    return false;
                }
                if (TransactionPool.InsertSafe(transaction) == null)
                    return false;
                MempoolEvictionUtility.OnceItWaits(transaction,
                    () => MempoolEvictionUtility.NoteArrival(transaction),
                    () => MempoolEvictionUtility.CountBytes(transaction),
                    () => CandidateFacts.Keep(transaction, facts),
                    () => MempoolEvictionUtility.KeepInStep(new[] { transaction }, Array.Empty<Transaction>()),
                    () => VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.ReadAhead(transaction),
                    () => VerifiedXCore.Trillium.ContractAdmissionReads.NotePooled(transaction),
                    () => VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.DropCopiesReplacedBy(transaction),
                    () => ReserveCallsLeftOut.Arrived(transaction, TransactionPool), // before what it takes the place of is gone
                    () => MempoolEvictionUtility.GiveWayToRecover(transaction, TransactionPool),
                    () => MempoolEvictionUtility.GiveWayToCallBack(transaction, TransactionPool));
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
            return WaitingFields(pool, filter)
                .Select(x => new WaitingRow(x.Id, x.Hash, x.FromAddress, x.TransactionType, x.Amount, x.Fee, x.Nonce, x.Signature, x.TransactionRating))
                .ToList();
        }

        /// <summary>Read only the fields of the rows the caller reaches, in the pool's index order.</summary>
        internal static IEnumerable<Transaction> WaitingFields(LiteDB.ILiteCollection<Transaction> pool, System.Linq.Expressions.Expression<Func<Transaction, bool>> filter)
        {
            var mapper = DbContext.DB_Mempool?.Mapper ?? LiteDB.BsonMapper.Global;
            foreach (var doc in pool.Query().Where(filter).Select(WaitingRowFields).ToEnumerable())
            {
                Interlocked.Increment(ref _waitingRowsReadForTests);
                yield return mapper.ToObject<Transaction>(doc);
            }
        }

        /// <summary>How many waiting rows <see cref="WaitingRows"/> has read (tests).</summary>
        internal static long WaitingRowsReadForTests => Interlocked.Read(ref _waitingRowsReadForTests);
        private static long _waitingRowsReadForTests;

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

        /// <summary>The token vote each waiting contract call casts (LedgerIntegrityRules.TokenVoteKey), none for any other call: read once while it waits.</summary>
        internal static readonly WaitingKeys WaitingTokenVotes = new(static (tx, height) => LedgerIntegrityRules.TokenVoteKey(tx, height) is { } vote ? new[] { vote } : null);

        /// <summary>
        /// The token-vote keys of <paramref name="tx"/>'s sender's other waiting transactions, read as the next block reads them.
        /// Only the kinds a vote is sent as are read (LedgerIntegrityRules.TokenVoteKey reads no other).
        /// </summary>
        internal static HashSet<string> WaitingTokenVoteKeys(Transaction tx)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var pool = GetPool();
            if (pool == null) return keys;
            foreach (var row in WaitingRows(pool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash)
                         .Where(w => LedgerIntegrityRules.ContractFunctionTypes.Contains(w.TransactionType)))
                keys.UnionWith(WaitingTokenVotes.Of(row, pool));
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

        /// <summary>Call when a transaction is removed from the mempool so private nullifier reservations can be cleared, and its bytes leave the pool's total.</summary>
        public static void ReleasePrivateMempoolNullifiersForTx(string txHash)
        {
            MempoolEvictionUtility.NoteLeft(txHash);
            MempoolNullifierTracker.ReleaseClaimsForTxHash(txHash);
        }

        /// <summary>
        /// Removes from the mempool the transaction a received copy was refused as, and releases its nullifier claims. Only
        /// a row identical to that copy (same hash, signature and hashed fields) is removed: a different transaction that
        /// carries the same hash and signature is not the one refused, and its refusal says nothing about the pooled row.
        /// <paramref name="verdict"/>: why it was refused, where its judgement refused it (it is not in a block, nor rated out).
        /// </summary>
        public static int RemoveRefusedFromPool(LiteDB.ILiteCollection<Transaction> mempool, Transaction received, string? verdict = null)
        {
            var removed = RowsIdenticalTo(received, mempool).Count(row => mempool.DeleteSafe(row.Id));
            if (removed > 0)
            {
                ReleasePrivateMempoolNullifiersForTx(received.Hash);
                if (verdict != null && !PoolContractReads.WaitsForAnAnswer(verdict)) VerifiedXCore.Trillium.ContractAdmissionReads.NoteRefusedFromPool(received);
            }
            return removed;
        }

        private static List<Transaction> RowsIdenticalTo(Transaction received, LiteDB.ILiteCollection<Transaction> mempool) =>
            mempool.Find(x => x.Hash == received.Hash && x.Signature == received.Signature).ToList().Where(row => SameHashedFields(row, received)).ToList();

        // Field by field and case-sensitive: the hash preimage concatenates fields without separators, so two transactions
        // can share it, and the mempool lookup ignores case.
        internal static bool SameHashedFields(Transaction a, Transaction b) =>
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

        /// <summary>Only the row just past the threshold matters. Skip that many primary keys and ask for one
        /// id, so neither the rest of the index nor any transaction text needs to be read.</summary>
        internal static bool PoolHasMoreThan(LiteDB.ILiteCollection<Transaction> pool, int count) =>
            pool.Query().Select("{ _id }").Offset(count).Limit(1).ToList().Count != 0;

        public static async Task ClearMempool()
        {
            var pool = GetPool();

            await pool.DeleteAllSafeAsync();
        }
        public static void PrintMemPool()
        {
            var pool = GetPool();
            if (PoolHasMoreThan(pool, 0))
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

        /// <summary>
        /// Why no producer takes <paramref name="tx"/>, for its own text whatever the state, or null: the producer's pass over its
        /// pool (ProcessTxPool) rejects a transaction of a type that must call a contract (<see cref="TakesAContractCall"/>) whose
        /// Data names no function and contract (TransactionUtility.GetSCTXFunctionAndUID), and a name transaction whose Data does
        /// not read as its call (<see cref="NameCallOf"/>). That pass, admission and the precheck (CandidateFacts.FormRefusal) all
        /// ask this, so they cannot differ. Node-local: a block is judged as before.
        /// </summary>
        internal static string? NoProducerTakes(Transaction tx)
        {
            if (TakesAContractCall(tx.TransactionType) && !TransactionUtility.GetSCTXFunctionAndUID(tx).Item1)
                return $"A {tx.TransactionType} transaction must name the function and the contract it calls.";
            if (tx.TransactionType == TransactionType.ADNR && NameCallOf(tx) == null)
                return "A name transaction's data must be an object whose function, name and Bitcoin address are text.";
            return null;
        }

        /// <summary>The types the producer's pass takes only with a contract call in their Data (<see cref="NoProducerTakes"/>).</summary>
        internal static bool TakesAContractCall(TransactionType type) =>
            !CallsNoContract.Contains(type) && !VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(type);

        private static readonly HashSet<TransactionType> CallsNoContract = new()
        {
            TransactionType.TX, TransactionType.ADNR, TransactionType.VOTE_TOPIC, TransactionType.VOTE, TransactionType.DSTR, TransactionType.RESERVE,
            TransactionType.NFT_SALE, TransactionType.VBTC_V2_TRANSFER, TransactionType.VBTC_V2_CONTRACT_CREATE, TransactionType.VBTC_V2_VALIDATOR_REGISTER,
            TransactionType.VBTC_V2_VALIDATOR_EXIT, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
            TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, TransactionType.VBTC_V2_COIN_PIN,
            TransactionType.VBTC_V2_S3C_VAULT_MOVE, TransactionType.VALIDATOR_EVIDENCE, TransactionType.VBTC_V2_WITHDRAWAL_VOTE,
            TransactionType.VBTC_V2_BRIDGE_LOCK, TransactionType.VBTC_V2_BRIDGE_UNLOCK, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL,
            TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, TransactionType.VFX_SHIELD, TransactionType.VFX_UNSHIELD, TransactionType.VFX_PRIVATE_TRANSFER,
            TransactionType.VBTC_V2_SHIELD, TransactionType.VBTC_V2_UNSHIELD, TransactionType.VBTC_V2_PRIVATE_TRANSFER,
        };

        /// <summary>
        /// What the producer's pass reads of a name transaction's Data: its function, and with a function its name and the
        /// Bitcoin address it gives a name to; null where that read throws (Data that is not an object, a field that is not text).
        /// </summary>
        internal static (string? Function, string? Name, string? BtcAddress)? NameCallOf(Transaction tx)
        {
            try
            {
                var call = JObject.Parse(tx.Data!);
                var function = (string?)call["Function"];
                return string.IsNullOrWhiteSpace(function) ? (function, null, null) : (function, (string?)call["Name"], BtcNameTargetAddress(function, call));
            }
            catch (Exception)
            {
                return null; // the pass rejected it where the read threw: no producer takes it
            }
        }

        /// <summary>The Bitcoin address a BTC name create or transfer gives a name to; null for any other call.</summary>
        internal static string? BtcNameTargetAddress(string? function, JObject call) =>
            function == "BTCAdnrCreate()" ? (string?)call["BTCAddress"]
            : function == "BTCAdnrTransfer()" ? (string?)call["BTCToAddress"] : null;

        /// <summary>
        /// Of the pool's ADNR transactions naming one name, or DSTR transactions naming one shop URL (any case), the one this
        /// node saw first; later ones for it stay in the pool and wait for a later block. Everything else passes as it is.
        /// Producer-local: no block's validity changes.
        /// </summary>
        internal static List<Transaction> EarliestRegistrationPerName(List<Transaction> pool)
        {
            // A row of the pool's claim is in its facts, read once as ClaimOf reads it; another's is read by ClaimOf.
            var claims = pool.Select(t => (Tx: t, Name: CandidateFacts.Known(t) is { } facts ? facts.NameClaim : ClaimOf(t))).ToList();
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
        internal static string ClaimOf(Transaction t, bool forCache = false) => string.IsNullOrEmpty(t.Data) ? ""
            : t.TransactionType == TransactionType.ADNR ? ClaimedNames.Of(t.Data, forCache) : t.TransactionType == TransactionType.DSTR ? ClaimedShops.Of(t.Data, forCache) : "";

        internal static readonly WaitingDataReads ClaimedNames = new(static data => Claim("adnr|", ConsensusData.TextOf(data, "Name")));
        internal static readonly WaitingDataReads ClaimedShops = new(static data => Claim("dstr|", ConsensusData.TextOf(data, "DecShop", "DecShopURL")));

        /// <summary>A claim in any case, short whatever was claimed: a text no rule takes as a name is told by its digest, whose capitals no other claim has.</summary>
        private static string Claim(string kind, string? claimed) => string.IsNullOrEmpty(claimed) ? ""
            : kind + (claimed.Length <= 256 ? claimed.ToLowerInvariant() : WaitingDataReads.Digest(claimed.ToLowerInvariant()));

        /// <summary>
        /// Name (ADNR) and shop (DSTR) registrations in the order this node first saw them, each in a slot one of them held:
        /// the pool is sorted by the sender's Timestamp, so a registration backdated by up to the age limit sorted ahead of
        /// an earlier one for the same name, which was then dropped. A pool row's id is made when it is inserted. Everything
        /// else keeps its place. Producer-local: no block's validity changes.
        /// </summary>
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
        /// The pool's transactions in the order a producer verifies them for a block's contract read allowance, or below
        /// Globals.ContractBlockReadBudgetHeight, where no allowance is in force, for the proposal's time: those that read
        /// no contract code first, in the order given; then those that do, by what each pays for its share of a block (its fee
        /// for the larger of two shares: of the reads, by the units admission counted, and of the readers' half of the rest
        /// lane's room, by its bytes), the best paid first. In the order of their timestamps, which their
        /// senders choose, a few with heavy code and a small fee took the allowance of every block. One whose units this node
        /// has not counted (it restarted) comes after those, by its text's length in place of the units,
        /// and one of a sender whose refused transactions have used a quarter
        /// of what this node reads for it (ContractAdmissionReads) after all others: it offered a fee it then did not pay.
        /// A sender's later transactions stay behind its earlier ones, whatever their type (a Recover(), a heartbeat or a
        /// validator registration that may read code is among them, MempoolSizeUtility.BlockCut). Whether one may read code is
        /// the answer its facts keep (CandidateFacts.ProposalReadsCode, read again when a rule's height is passed): its text is not
        /// read here. Producer-local: no block's validity changes.
        /// </summary>
        internal static List<Transaction> BestPaidReadsFirst(List<Transaction> txs)
        {
            // Units a byte of the readers' half counts for: one that reads little pays for the room it takes.
            var unitsPerByte = Globals.MaxBlockContractReadWork / 10 * 9 / (MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, MempoolSizeUtility.Lane.Rest) / 2d);
            var senders = new Dictionary<string, double>(StringComparer.Ordinal);
            return txs.Select(tx =>
            {
                var price = 0d;
                var sender = tx.FromAddress ?? "";
                if (CandidateFacts.Of(tx).ProposalReadsCode)
                {
                    const double unknown = 1e15, last = 1e18; // more than any units for any fee
                    // One whose units this node has not counted (it restarted) by the larger of its text's length, a character as two
                    // bytes, and its bytes, for the fee, best paid first: one with hardly any text pays for the room it takes.
                    price = VerifiedXCore.Trillium.ContractAdmissionReads.BlockUnitsOf(tx.Hash) is { } units
                        ? Math.Min(Math.Max(units, CandidateFacts.Of(tx).Bytes * unitsPerByte) / (double)Math.Max(tx.Fee, 0.000001M), unknown)
                        : unknown + Math.Min(Math.Max(2L * CandidateFacts.Of(tx).DataChars, CandidateFacts.Of(tx).Bytes) / (double)Math.Max(tx.Fee, 0.000001M), unknown);
                    if (VerifiedXCore.Trillium.ContractAdmissionReads.UnitsOf(sender) >= VerifiedXCore.Trillium.ContractAdmissionReads.MostUnitsPerSender / 4) price += last;
                }
                price = Math.Max(price, senders.GetValueOrDefault(sender));
                senders[sender] = price;
                return (tx, price);
            }).OrderBy(x => x.price).Select(x => x.tx).ToList();
        }

        internal static string? SenderOf(Transaction t) =>
            VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(t.TransactionType) ? null : PrivateTransactionTypes.CutSender(t);

        /// <summary>Share withdrawal and ledger turns with priced readers. Keep each sender's rows in
        /// the order of their nonces, even across kinds of work: the cut takes a contract at a time,
        /// and can have a sender's later row before its earlier one. Ordinary calls alone give no
        /// additional places to readers before the end of the lane.</summary>
        internal static List<(Transaction Tx, bool ByPrice)> RestTurns(IEnumerable<Transaction> order)
        {
            var withdrawals = new List<Transaction>();
            var others = new List<(Transaction Tx, bool Ledger)>();
            var readers = new List<Transaction>();
            var senders = new Dictionary<string, Queue<Transaction>>(StringComparer.Ordinal);
            foreach (var tx in order)
            {
                if (SenderOf(tx) is { } sender)
                {
                    if (!senders.TryGetValue(sender, out var rows)) senders[sender] = rows = new Queue<Transaction>();
                    rows.Enqueue(tx);
                }
                var facts = CandidateFacts.Of(tx);
                if (facts.ProposalReadsCode) readers.Add(tx);
                else if (tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST) withdrawals.Add(tx);
                else others.Add((tx, tx.TransactionType == TransactionType.VBTC_V2_TRANSFER || facts.MayReadVaultLedger));
            }
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            foreach (var (sender, rows) in senders.Where(s => s.Value.Count > 1).ToList())
                senders[sender] = new Queue<Transaction>(MempoolSizeUtility.WithMovesInOrder(rows.OrderBy(t => t.Nonce).ToList(), height));
            // A sender's readers in their order at the places they have among the readers: the lane is taken a contract at a time,
            // and an earlier one that stood behind a later one there was placed by the later one's price.
            var isReader = new HashSet<Transaction>(readers, ReferenceEqualityComparer.Instance);
            var ownReaders = senders.Where(s => s.Value.Count > 1).ToDictionary(s => s.Key, s => new Queue<Transaction>(s.Value.Where(isReader.Contains)), StringComparer.Ordinal);
            var priced = BestPaidReadsFirst(readers.Select(tx => SenderOf(tx) is { } sender && ownReaders.TryGetValue(sender, out var own) ? own.Dequeue() : tx).ToList());
            var result = new List<(Transaction, bool)>(withdrawals.Count + others.Count + priced.Count);
            var waiting = new Dictionary<Transaction, bool>(ReferenceEqualityComparer.Instance);

            // If a later row gets a turn first, wait for its predecessors. Never give an earlier
            // reader a better place on the strength of a later withdrawal. Each row leaves once.
            void Turn(Transaction tx, bool byPrice)
            {
                if (SenderOf(tx) is not { } sender)
                {
                    result.Add((tx, byPrice));
                    return;
                }
                var rows = senders[sender];
                if (!ReferenceEquals(rows.Peek(), tx))
                {
                    waiting.Add(tx, byPrice);
                    return;
                }
                result.Add((rows.Dequeue(), byPrice));
                while (rows.TryPeek(out var next) && waiting.Remove(next, out var pricedNext))
                    result.Add((rows.Dequeue(), pricedNext));
            }

            var reader = 0;
            for (var i = 0; i < withdrawals.Count || i < others.Count; i++)
            {
                var ledgerTurn = i < withdrawals.Count;
                if (ledgerTurn) Turn(withdrawals[i], false);
                if (i < others.Count)
                {
                    var (tx, ledger) = others[i];
                    Turn(tx, false);
                    ledgerTurn |= ledger;
                }
                if (ledgerTurn && reader < priced.Count) Turn(priced[reader++], true);
            }
            while (reader < priced.Count) Turn(priced[reader++], true);
            return result;
        }

        /// <summary>The clock a proposal's checking time is read by, in milliseconds (ProcessTxPool). Replaceable for tests.</summary>
        internal static Func<long> ProposalMilliseconds = () => Environment.TickCount64;

        /// <summary>
        /// Test seam: a refusal the full check gives besides its own rules, for a candidate that passed them (null: none). A
        /// candidate it refuses stays in the pool, as one refused for now does.
        /// </summary>
        internal static Func<Transaction, string?>? FullCheckRefusalForTests;

        /// <summary>Test seam: runs as a proposal searches for the reader of the rest lane's first place, within the search's time.</summary>
        internal static Action? FirstReadersSearchForTests;

        /// <summary>Test seam: runs immediately before ordering the rest of the lane.</summary>
        internal static Action? RestTurnsForTests;

        /// <summary>Test seam: runs once a proposal has loaded the pool.</summary>
        internal static Action? LoadedForTests;

        /// <summary>Test seam: runs as the producer's precheck judges whether a candidate can still be valid (an exception from it is the precheck's).</summary>
        internal static Action<Transaction>? PrecheckingForTests;

        /// <summary>Test seam: runs as the producer's full check of each candidate begins, before anything of it is judged.</summary>
        internal static Action<Transaction>? FullCheckingForTests;

        /// <summary>Transactions a pool pass left for a later block because the block's contract read allowance was spent (tests).</summary>
        internal static long LeftForReadsForTests => Interlocked.Read(ref _leftForReadsForTests);
        private static long _leftForReadsForTests;

        /// <summary>
        /// Whether this flow is in a block proposal (ProcessTxPool) outside a candidate's full check and the closing passes over
        /// what it took: where no row's text is read (tests count it through Transaction.TextReadForTests).
        /// </summary>
        internal static bool ProposingOutsideTheChecks => _proposing.Value && !_checking.Value;
        private static readonly AsyncLocal<bool> _proposing = new(), _checking = new();

        /// <summary>Sets <paramref name="flag"/> for this flow until disposed, then puts back what it was.</summary>
        private static IDisposable Holding(AsyncLocal<bool> flag)
        {
            var prior = flag.Value;
            flag.Value = true;
            return new PutBack(() => flag.Value = prior);
        }

        private sealed class PutBack : IDisposable
        {
            private readonly Action _undo;
            public PutBack(Action undo) => _undo = undo;
            public void Dispose() => _undo();
        }

        public static async Task<List<Transaction>> ProcessTxPool()
        {
            using var proposing = Holding(_proposing);
            // Block proposal: an owner debit whose Bitcoin deposit no Electrum server can confirm is left out of this
            // block but kept in the mempool (below), instead of being deleted as invalid.
            using var electrumScope = VerifiedXCore.Bitcoin.Services.ElectrumCheckScope.Enter(VerifiedXCore.Bitcoin.Services.ElectrumCheckMode.BlockProposal);
            // A vault's figures, read once per vault for the pool's transactions (VaultFigureReads), not once per transaction.
            using var vaultFigures = VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Open();
            // And each vault's keys, read once per vault for the same (VaultKeyCheckReads).
            using var vaultKeys = VerifiedXCore.Bitcoin.Attestation.VaultKeyCheckReads.Open();

            // The whole proposal's time is counted from here, loading the pool included (MempoolSizeUtility.MostProposalMs).
            var proposalStarted = ProposalMilliseconds();
            var collection = DbContext.DB_Mempool.GetCollection<Transaction>(DbContext.RSRV_TRANSACTION_POOL);

            var memPoolTxList = collection.FindAll().ToList();
            LoadedForTests?.Invoke();
            // What the producer read of each row's text, kept while the row waits: the rest are dropped.
            CandidateFacts.KeepOnly(new HashSet<string>(memPoolTxList.Where(x => x.Hash != null).Select(x => x.Hash), StringComparer.Ordinal));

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

            // Earliest registration per name first, over the whole pool: a backdated registration could otherwise be taken while
            // the earlier one for its name waits. The rest lane's turns start from the previous block's hash.
            // Rows whose facts this node has not read yet (kept over a restart) do not compete: some are read now, for a bounded
            // share of the proposal's time, and the rest wait for the next proposal or the background read.
            var cutStarted = proposalStarted; // the pool's load, the facts read and the lanes' orders
            var unread = CandidateFacts.ReadMissing(memPoolTxList, MempoolSizeUtility.FactsReadMsPerProposal, ProposalMilliseconds);
            if (unread.Count > 0 || CandidateFacts.NextRuleHeightAhead() != null)
                MempoolCleanupService.ReadFactsAgain(); // the background read reads the rest, or the facts for the coming rule's height
            // An unread reserve call could be a recovery. Preserve its priority over a callback or send
            // from the same reserve without reading past this proposal's allowance. A known recovery may go.
            if (unread.Count > 0)
            {
                var waiting = memPoolTxList.Where(t => t.TransactionType == TransactionType.RESERVE && unread.Contains(t.Hash))
                    .Select(t => t.FromAddress).ToHashSet(StringComparer.Ordinal);
                if (waiting.Count > 0)
                    foreach (var t in memPoolTxList)
                        if (t.FromAddress != null && waiting.Contains(t.FromAddress) && !unread.Contains(t.Hash) &&
                            !(t.TransactionType == TransactionType.RESERVE && CandidateFacts.Of(t).ReserveCall == "Recover()"))
                            unread.Add(t.Hash);
            }
            // A name or shop registration is claimed first come (EarliestRegistrationPerName), and one not read yet names nothing
            // the cut can see: while one that came earlier is unread, every later registration waits for a later proposal.
            var unreadRegistrations = memPoolTxList.Where(t => unread.Contains(t.Hash) && t.TransactionType is TransactionType.ADNR or TransactionType.DSTR).ToList();
            if (unreadRegistrations.Count > 0)
            {
                var earliest = unreadRegistrations.Select(MempoolSizeUtility.ArrivalKey).Min();
                foreach (var t in memPoolTxList.Where(t => t.TransactionType is TransactionType.ADNR or TransactionType.DSTR && MempoolSizeUtility.ArrivalKey(t).CompareTo(earliest) > 0))
                    unread.Add(t.Hash);
            }
            // Gathering balances for an embedded ledger must not refresh facts deferred at a rule height.
            var prepared = EarliestRegistrationPerName(unread.Count == 0 ? memPoolTxList : memPoolTxList.Where(t => !unread.Contains(t.Hash)).ToList());
            var cut = new MempoolSizeUtility.BlockCut(prepared, Globals.LastBlock?.Hash);
            var cutMs = ProposalMilliseconds() - cutStarted; // the facts read and the lanes' orders: counted in the lanes' time below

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
            // Those of leftOutForClaims the proposal held before their full check (Settle offers them again).
            var heldUnchecked = new HashSet<string>(StringComparer.Ordinal);
            List<(Transaction Tx, bool ByPrice)>? restTurns = null;
            CandidateFacts? firstTaken = null; // the facts of the reader the first place took (OrderOf)
            // Takes those left out whose claims are free now, in their order: each only at a sender and nonce no selected
            // transaction holds, and none at the one reserved for a replacement about to take its place.
            void TakeLeftOut(string? reservedSender, long reservedNonce)
            {
                foreach (var leftOut in leftOutForClaims.ToList())
                {
                    if (leftOut.FromAddress == reservedSender && leftOut.Nonce == reservedNonce)
                        continue;
                    if (heldUnchecked.Contains(leftOut.Hash))
                        continue; // never checked in full: only offered again through the loop

                    if (approvedMemPoolList.Any(a => a.FromAddress == leftOut.FromAddress && a.Nonce == leftOut.Nonce))
                        continue;
                    if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(leftOut, poolBridgeState, proposedHeight, CandidateFacts.Known(leftOut)?.BridgeData).Ok)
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
            // The name and Bitcoin address each name transaction claimed in this pass, by hash, so that one the closing passes
            // leave out gives them back (Settle).
            var nameClaims = new Dictionary<string, (string? Name, string? BtcAddress)>(StringComparer.Ordinal);

            // The block's contract read allowance (Globals.ContractBlockReadBudgetHeight), spent as the pool is verified: a
            // transaction whose code does not fit what is left stays in the pool for a later block without being verified, and so
            // does every later one of its sender. Applied only after the whole pool was verified, a pool of heavy contract bodies
            // cost every producer the reading of all of them, on every block.
            using var contractReads = new PoolContractReads(approvedMemPoolList, (Globals.LastBlock?.Height ?? 0) + 1);
            // What the senders hold, each balance read once for the pass: a sender's waiting transactions may draw on many vaults.
            var held = SameBlockDebitGuard.State.ForPolicy();

            // The closing passes over what is approved, run again only when that changed (Settle reads them when the
            // lanes are done; the proposal ends with them).
            List<Transaction>? closedFor = null, closed = null;
            List<Transaction> Closed()
            {
                if (closed == null || closedFor == null || !closedFor.SequenceEqual(approvedMemPoolList, ReferenceEqualityComparer.Instance))
                    (closedFor, closed) = (approvedMemPoolList.ToList(), ClosingPasses(approvedMemPoolList));
                return closed;
            }

            // The block is filled one candidate at a time, from three lanes (MempoolSizeUtility.Lane): what has priority (a
            // reserve's Recover() and CallBack()s among it), ordinary payments, and the rest, taken a contract or token at a time. Each lane has
            // its own part of the block's room, of the full checks, of the rows looked at and of the time; what a lane does not
            // use goes to the others once each has had its part, and no lane takes another's. A candidate is prechecked when its
            // turn comes (ProposalPrecheck): one that can no longer be valid leaves the pool, one the block cannot take beside
            // what it took waits for a later block, one whose bridge claim the block made already is held. None of them takes
            // room or a full check: room is taken only by what is approved. When the lanes are done the closing passes run over
            // what was approved, and the room of what they leave out is filled again in the same way, each lane from its own
            // part, at most MaxRefillRoundsPerBlock times; the proposal ends with the closing passes once more. So what a lane's
            // candidates fail or are left out for, whether the precheck knows the reason or not, costs no other lane its part.
            var budget = new MempoolSizeUtility.LaneBudget();
            budget.TookBeforeTheLanes(cutMs);
            // Preparation counts against the lane and the shared deadline. Count a reader's first
            // turn from the start of selection so loading alone cannot use up that turn.
            var restPreparation = budget.Ms(MempoolSizeUtility.Lane.Rest);
            var removalsDeadline = proposalStarted + MempoolSizeUtility.MostProposalMs - MempoolSizeUtility.ClosingPassesMs;
            var checksDeadline = removalsDeadline - MempoolSizeUtility.RemovalMsPerBlock;
            budget.PastTheChecksDeadline = () => ProposalMilliseconds() >= checksDeadline;
            var precheck = new ProposalPrecheck(proposedHeight, prepared);
            var receipts = new VerifiedXCore.Bitcoin.Services.ProposalReceipts(MempoolSizeUtility.ProposalTimeMs / 8);
            // The token entries the approved Recover()s name to leave their rows (RecoveryTokens.Leaving): a transaction that
            // debits or credits one waits for a later block, as the closing passes would leave it out (SameBlockDebitGuard).
            var leaving = SameBlockDebitGuard.State.ForPolicy();
            var privateFailed = 0;
            var leftOut = new Dictionary<string, int>(StringComparer.Ordinal);
            var createdBy = new Dictionary<string, string>(StringComparer.Ordinal);       // approved creation's hash -> contract
            var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);          // LiteDB lookups ignore case
            var readAsCreated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);    // by approved rows of types that create nothing
            void CountLeftOut(string sender) => leftOut[sender] = leftOut.GetValueOrDefault(sender) + 1;
            bool Approved(Transaction t) => approvedMemPoolList.Any(a => ReferenceEquals(a, t));
            void Recount() => budget.Holds(approvedMemPoolList, cut.LaneOf, cut.SizeOf, cut.HalfOf);

            string lastDeadReason = "";
            var waitsForItsOwnReason = false; // set by Precheck with a Waits verdict: it cannot go in for a reason of its own
            // A candidate's precheck: what it reads of the row's Data comes from its CandidateFacts, read once from the text. Once
            // its lane's share of prechecks that led to no full check is used (LaneBudget.PrecheckShareUsed), whether a candidate
            // can still be valid is left to its full check: the lane goes on with full checks, never stops with time left.
            ProposalPrecheck.Verdict Precheck(Transaction tx, bool judgeDeath)
            {
                waitsForItsOwnReason = false;
                // One already in a block queued above the tip is left alone, as the loop leaves it.
                if (queuedMempoolTxList.Exists(q => q.Hash == tx.Hash))
                    return ProposalPrecheck.Verdict.Waits;
                var facts = CandidateFacts.Of(tx);
                if (facts.DeadAtThisTip() is { } known)
                {
                    lastDeadReason = known; // found dead at this tip already, by an earlier proposal
                    return ProposalPrecheck.Verdict.Dead;
                }
                if (judgeDeath)
                    PrecheckingForTests?.Invoke(tx);
                // The full check can use a downloaded block's clock. Even after the lane's
                // precheck time is spent, a local proposal must keep the recovery deadline.
                var shared = precheck.PaymentRefusal(facts) ?? precheck.RegistrationRefusal(facts);
                var refusal = shared ?? (judgeDeath ? precheck.DeadReason(tx, facts)
                    : MempoolEvictionUtility.RecoveryPastDeadline(tx, facts) ? "Recover request has expired." : null);
                if (refusal is { } dead)
                {
                    // A refusal learned from another transaction belongs to this proposal alone,
                    // including when the removal allowance leaves this row in the pool.
                    if (shared == null) facts.Dead(dead);
                    lastDeadReason = dead; // logged as it is removed (RemoveDead)
                    return ProposalPrecheck.Verdict.Dead;
                }
                // The committed locks alone leave no room. Retain this row for a later block just as the full check does.
                if (judgeDeath && tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK && facts.BridgeData is { Sats: > 0 } pending
                    && VerifiedXCore.Bitcoin.Services.BridgeLockCeiling.Refusal(pending.Sats, proposedHeight) != null)
                    return ProposalPrecheck.Verdict.Waits;
                if (SameBlockDebitGuard.TouchesEntryARecoverLeaves(tx, leaving, proposedHeight, facts.Debits, facts.TokenCredit, creditRead: true))
                    return ProposalPrecheck.Verdict.Waits; // a Recover() taken names the token entry it debits or credits
                if (contractReads.Leaves(tx))
                {
                    Interlocked.Increment(ref _leftForReadsForTests);
                    return ProposalPrecheck.Verdict.Waits; // the block's contract read allowance is spent for it
                }
                // A BTC name for a Bitcoin address another name the block took already gives a name to: the pass would reject it.
                if (facts.BtcNameAddress is { } btcAddress && btcNameAddressList.Contains(btcAddress))
                {
                    waitsForItsOwnReason = true;
                    return ProposalPrecheck.Verdict.Waits;
                }
                // (Not one that replaces an approved transaction at its sender and nonce: the replacement is judged in full.)
                if (facts.CreatedAt(tx, proposedHeight) is { } uid)
                {
                    if (created.Contains(uid) && !approvedMemPoolList.Any(a => a.FromAddress == tx.FromAddress && a.Nonce == tx.Nonce))
                    {
                        waitsForItsOwnReason = true;
                        return ProposalPrecheck.Verdict.Waits; // the block creates that contract already
                    }
                    // Below Globals.TypeDefinedFieldsHeight a block counts the Data of any type as a creation. One of a type that
                    // creates nothing (a payment) waits while a contract call in the pool names that contract (it would take the
                    // creation's place, and the two cannot share a block), and while another such one of it is taken.
                    if (!LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType) && (cut.IsNamedByAContractCall(uid) || readAsCreated.Contains(uid)))
                    {
                        waitsForItsOwnReason = true;
                        return ProposalPrecheck.Verdict.Waits;
                    }
                }
                if (PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)
                    && (approvedMemPoolList.Count(a => PrivateTransactionTypes.IsPrivateTransaction(a.TransactionType)) >= Globals.MaxPrivateTxPerBlock
                        || privateFailed >= 2 * Globals.MaxPrivateTxPerBlock))
                    return ProposalPrecheck.Verdict.Waits; // the block's private transactions are taken, or enough of them failed
                // A bridge row whose Data the guard refuses to read (from Globals.SameBlockReadsHeight) is no claim the block made
                // already: it goes to its full check, and to the guard after it, as any other.
                if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.AppliesTo(tx.TransactionType) && CandidateFacts.Of(tx).BridgeData?.Refusal == null)
                {
                    var probe = poolBridgeState.Clone();
                    // A replacement at its sender's nonce (a higher fee, nonces enforced) is judged without the claims of the
                    // one it would replace: the loop gives those back before it registers the replacement.
                    if (Globals.LastBlock.Height > Globals.TXHeightRule4)
                        foreach (var replaced in approvedMemPoolList.Where(a => a.FromAddress == tx.FromAddress && a.Nonce == tx.Nonce && tx.Fee > a.Fee))
                            VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.Release(replaced, probe);
                    var fits = VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(tx, probe, proposedHeight, CandidateFacts.Of(tx).BridgeData).Ok;
                    poolBridgeState.CommittedLockedSats ??= probe.CommittedLockedSats; // read once for the block
                    if (!fits)
                        return ProposalPrecheck.Verdict.Held; // what it claims, the block claimed already
                }
                return ProposalPrecheck.Verdict.Check;
            }

            // The closing passes over what was approved. What they leave out leaves the proposal for good, and what each one
            // claimed in this pass is given back, so that it keeps no other transaction out: its bridge claims (its room under
            // the lock ceiling among them), the contract it created, the name and address it named, and its contract reads and
            // conflicts. It counts for its sender as one the proposal did not take. Bridge transactions held for a claim that has
            // since been given back are candidates again. True when room was freed or a held candidate may now be taken.
            bool Settle()
            {
                var kept = Closed();
                var keptHashes = new HashSet<string>(kept.Select(x => x.Hash), StringComparer.Ordinal);
                var dropped = approvedMemPoolList.Where(a => !keptHashes.Contains(a.Hash)).ToList();
                foreach (var tx in dropped)
                {
                    if (SenderOf(tx) is { } droppedSender) CountLeftOut(droppedSender);
                    approvedMemPoolList.Remove(tx);
                    VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.Release(tx, poolBridgeState);
                    if (createdBy.Remove(tx.Hash, out var uid)) { created.Remove(uid); readAsCreated.Remove(uid); }
                    if (nameClaims.Remove(tx.Hash, out var claim))
                    {
                        if (claim.Name != null) adnrNameList.Remove(claim.Name);
                        if (claim.BtcAddress != null) btcNameAddressList.Remove(claim.BtcAddress);
                    }
                    contractReads.LeftOut(tx);
                    if (firstTaken != null && CandidateFacts.Known(tx) == firstTaken) firstTaken.WaitedAt = CandidateFacts.TipNow(); // not first again
                }
                var again = leftOutForClaims.Where(t => !approvedMemPoolList.Any(a => a.FromAddress == t.FromAddress && a.Nonce == t.Nonce) // its nonce is free (TakeLeftOut)
                    && VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(t, poolBridgeState.Clone(), proposedHeight, CandidateFacts.Known(t)?.BridgeData).Ok).ToList();
                foreach (var t in again)
                {
                    leftOutForClaims.Remove(t);
                    heldUnchecked.Remove(t.Hash);
                    cut.OfferAgain(t);
                    restTurns = null;
                }
                Recount();
                return dropped.Count > 0 || again.Count > 0;
            }

            // Candidates the precheck finds dead: removed from the pool once the lanes are done, within an allowance of their own
            // that nothing else uses (MempoolSizeUtility.MinRemovalsPerBlock always, then up to MaxRemovalsPerBlock or
            // RemovalMsPerBlock). They count for nobody meanwhile: a candidate is judged beside what the proposal took of its
            // sender only (DoubleSpendReplayCheck). Those the allowance does not reach stay for a later proposal, their verdict
            // kept with their facts while this tip stands unless learned from another payment.
            var deadRows = new List<(Transaction Tx, string Reason)>();
            var leftThePool = new List<string?>(); // senders of rows this proposal removed unmined
            void RemoveDead()
            {
                var removalStarted = ProposalMilliseconds();
                for (var i = 0; i < deadRows.Count && i < MempoolSizeUtility.MaxRemovalsPerBlock; i++)
                {
                    var removing = ProposalMilliseconds() - removalStarted;
                    if (removing >= MempoolSizeUtility.RemovalMsPerBlock && (i >= MempoolSizeUtility.MinRemovalsPerBlock || ProposalMilliseconds() >= removalsDeadline))
                        break; // past the whole proposal's time only the removals' own share is used; the rest wait, their verdict kept
                    var (tx, reason) = deadRows[i];
                    try
                    {
                        LogUtility.Log($"[ProcessTxPool] Removing {tx.Hash}: {reason}", "TransactionData.ProcessTxPool()");
                        if (collection.DeleteManySafe(x => x.Hash == tx.Hash) > 0)
                        {
                            MempoolEvictionUtility.NoteRemoved(tx); // off admission's byte total
                            leftThePool.Add(tx.FromAddress);
                        }
                        ReleasePrivateMempoolNullifiersForTx(tx.Hash); // its nullifier claims go with it
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Removing {tx.Hash} failed: {ex.Message}", "TransactionData.ProcessTxPool()");
                    }
                }
            }

            // A row left out only because of another transaction stays in the pool. Count it
            // against the sender's skipped rows in this proposal, just like a combined overspend.
            var waitsBesideOthers = new HashSet<string>(StringComparer.Ordinal);
            Transaction? waitsForItsNonce = null; // the last one checked that waits for its sender's earlier ones (nonces enforced)

            // One place a proposal before the rest lane's other rows: the reader that pays the highest fee (by its price for its
            // reads, one that reads nothing would always hold it), counted or not, among those whose reads (for one not counted
            // yet, right after a restart, its text's length) are at most a quarter of the producer's allowance, not marked, whose
            // sender's refused reads have not used a quarter of what this node reads for it, with no earlier transaction of its
            // sender waiting, and, if it is larger than a quarter of the lane's part, only in blocks of even height: in a block
            // of odd height the lane's others keep half their part, and the readers that pay more for their share than the one
            // at the first place half of theirs. One larger than that which holds more besides its contract's code than any other
            // transaction holds in all is not offered here: only that code lets one be so large (LedgerIntegrityRules.MaxTxSizeBytes),
            // and Data its call does not use would take the lane's part from the others for the smallest fee.
            // In a block of even height those larger than a quarter of the part come
            // before all others, by the fee among themselves: the readers' half never holds one larger than half the part, nor a
            // smaller one of them beside a few that pay more for their share; and a small one that pays more has that half in
            // the next block. So rows that read no code do not keep out one that does
            // not fit what they leave. One refused there is marked, goes behind its lane's others from then on, and the place
            // goes to the next, until one is taken or a quarter of the lane's time is used; one the closing passes leave out
            // after it took the place is marked too.
            var lowest = new Dictionary<string, long>(StringComparer.Ordinal); // lowest nonce waiting when the rest lane starts
            List<Transaction>? firstReaders = null;
            var firstPlaceDone = false;
            Transaction? atFirstPlace = null; // the reader offered at the first place now: half the part does not hold it
            var restPart = MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, MempoolSizeUtility.Lane.Rest);
            bool LargerThanAQuarter(Transaction t) => cut.SizeOf(t) > restPart / 4;
            // Each sender's lowest nonce that waits now, in any lane.
            void LowestWaiting(Dictionary<string, long> nonces)
            {
                var taken = new HashSet<Transaction>(approvedMemPoolList, ReferenceEqualityComparer.Instance);
                // Include earlier rows still waiting outside the cut, even if their facts are not ready yet.
                foreach (var tx in memPoolTxList)
                    if (!taken.Contains(tx) && SenderOf(tx) is { } sender && (!nonces.TryGetValue(sender, out var nonce) || tx.Nonce < nonce))
                        nonces[sender] = tx.Nonce;
            }
            List<Transaction> FirstReaders()
            {
                var started = ProposalMilliseconds();
                FirstReadersSearchForTests?.Invoke();
                LowestWaiting(lowest);
                var first = cut.Order(MempoolSizeUtility.Lane.Rest).Where(t => cut.IsOpen(t) && CandidateFacts.Of(t) is { ProposalReadsCode: true, WaitedAt: null } facts
                        && SenderOf(t) is { } sender
                        && (VerifiedXCore.Trillium.ContractAdmissionReads.BlockUnitsOf(t.Hash) ?? facts.DataChars) <= Globals.MaxBlockContractReadWork / 10 * 9 / 4
                        && VerifiedXCore.Trillium.ContractAdmissionReads.UnitsOf(sender) < VerifiedXCore.Trillium.ContractAdmissionReads.MostUnitsPerSender / 4
                        && t.Nonce <= lowest.GetValueOrDefault(sender, t.Nonce)
                        && (!LargerThanAQuarter(t) || proposedHeight % 2 == 0 && cut.SizeOf(t) - facts.CodeChars <= LedgerIntegrityRules.DefaultMaxTxSizeBytes))
                    .OrderByDescending(LargerThanAQuarter).ThenByDescending(t => t.Fee).ToList();
                budget.Took(MempoolSizeUtility.Lane.Rest, ProposalMilliseconds() - started);
                return first;
            }
            var paymentTime = new ProposalCheckTime(MempoolSizeUtility.Lane.Payments);
            var restTime = new ProposalCheckTime(MempoolSizeUtility.Lane.Rest);
            IEnumerable<(Transaction Tx, bool ByPrice)> OrderOf(MempoolSizeUtility.Lane lane, bool ownPart, ProposalCheckTime? time)
            {
                bool Stop() => budget.Spent(lane, ownPart) || budget.IsFull(lane, ownPart);
                void Selection(long ms) => budget.Took(lane, ms);
                if (lane == MempoolSizeUtility.Lane.Rest && !firstPlaceDone)
                    foreach (var tx in firstReaders ??= FirstReaders())
                    {
                        if (budget.Ms(lane) - restPreparation >= MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, lane) / 4) break;
                        if (!cut.IsOpen(tx)) continue;
                        var (facts, checks) = (CandidateFacts.Of(tx), budget.Checks(lane));
                        atFirstPlace = tx;
                        yield return (tx, false);
                        atFirstPlace = null;
                        if (firstPlaceDone = Approved(tx)) { firstTaken = facts; break; }
                        if (budget.Checks(lane) > checks && !ReferenceEquals(waitsForItsNonce, tx)) facts.WaitedAt = CandidateFacts.TipNow(); // checked and not taken: not first again
                    }
                if (time == null)
                {
                    foreach (var tx in WithMarked(lane)) yield return (tx, false);
                    yield break;
                }
                if (lane == MempoolSizeUtility.Lane.Payments)
                {
                    // Link each sender's payments before selecting the oldest eligible marked
                    // row. Sorting all marks by arrival first would undo the sender's order.
                    var payments = cut.Order(lane);
                    var marked = payments.Any(t => CandidateFacts.Known(t)?.WaitedAt != null);
                    foreach (var turn in time.Order(payments.Select(t => (t, false)), cut.IsOpen, Stop, Selection, markedPayments: marked))
                        yield return turn;
                    yield break;
                }
                if (restTurns == null)
                {
                    var started = ProposalMilliseconds();
                    // An earlier first-place reader has already had its turn. Rebuild this list
                    // only when a claim or a recovery leaves more rows free to be offered.
                    if (started >= checksDeadline) yield break; // the first search can use the remaining time
                    RestTurnsForTests?.Invoke();
                    restTurns = RestTurns(WithMarked(lane).Where(cut.IsOpen));
                    budget.Took(lane, ProposalMilliseconds() - started);
                }
                foreach (var turn in time.Order(restTurns, cut.IsOpen, Stop, Selection)) yield return turn;
            }

            IEnumerable<Transaction> WithMarked(MempoolSizeUtility.Lane lane)
            {
                // A row marked as one that waited for a reason of its own goes behind its lane's others, and is still reached: one
                // look in MarkedRowsLookEvery goes to the marked rows, oldest first, so new rows coming in never keep it out.
                var order = cut.Order(lane);
                var marked = order.Where(t => CandidateFacts.Known(t)?.WaitedAt != null).OrderBy(MempoolSizeUtility.ArrivalKey).ToList();
                var markedSet = new HashSet<Transaction>(marked, ReferenceEqualityComparer.Instance);
                var (nextMarked, sinceMarked) = (0, 0);
                foreach (var tx in order)
                {
                    if (markedSet.Contains(tx)) continue;
                    yield return tx;
                    if (++sinceMarked >= MempoolSizeUtility.MarkedRowsLookEvery - 1 && nextMarked < marked.Count)
                    {
                        yield return marked[nextMarked++];
                        sinceMarked = 0;
                    }
                }
                while (nextMarked < marked.Count)
                    yield return marked[nextMarked++];
            }

            // A lane's candidates in its order, while the lane has time, full checks and rows to look at left (its own part, or
            // what all lanes left) and each fits the room. Each is offered once. With halves (the rest lane's own part), what fits
            // no more in half the part's room, full checks and time beside its own kind waits for the pass after it: the readers
            // are one kind, the others the other. Withdrawals are held to neither half and use neither up: they keep their turns
            // in the whole part, so beside many of them the readers have less than half of it (the others, first in the lane's
            // order, fill theirs), and still a turn for each withdrawal.
            // A row waits for that pass too while an earlier one of its sender waits, in whichever lane: a
            // kind's half may have room for a sender's second transaction when the first has found none.
            IEnumerable<Transaction> Fill(MempoolSizeUtility.Lane lane, bool ownPart, bool halves = false)
            {
                // Starting the iterator can sort a whole lane before it yields the first row.
                if (budget.PastTheChecksDeadline?.Invoke() == true) yield break;
                var holdReaders = false;
                long? beforeReaders = null;
                Dictionary<string, long>? waitingFrom = null; // with halves: each sender's lowest nonce not taken yet
                if (halves)
                {
                    var search = ProposalMilliseconds();
                    LowestWaiting(waitingFrom = new Dictionary<string, long>(StringComparer.Ordinal));
                    budget.Took(lane, ProposalMilliseconds() - search);
                }
                var time = lane == MempoolSizeUtility.Lane.Payments ? paymentTime : lane == MempoolSizeUtility.Lane.Rest ? restTime : null;
                foreach (var (tx, byPrice) in OrderOf(lane, ownPart, time))
                {
                    if ((byPrice && holdReaders) || !cut.IsOpen(tx))
                        continue;
                    var beforeTheParts = MempoolSizeUtility.TakenBeforeTheParts(tx);
                    if (budget.Spent(lane, ownPart) || budget.IsFull(lane, ownPart))
                    {
                        // The priority lane looks on for the Bitcoin attestation's own transactions, which its part does not hold
                        // back (MempoolSizeUtility.TakenBeforeTheParts), while the proposal has time and checks.
                        if (lane != MempoolSizeUtility.Lane.Priority || budget.Spent(lane, ownPart: false))
                            yield break;
                        if (!beforeTheParts)
                            continue;
                    }
                    var ahead = lane == MempoolSizeUtility.Lane.Priority && MempoolSizeUtility.AheadOfRecovers(tx);
                    if (ahead && budget.AheadShareSpent(ownPart)) continue;
                    // Keyed as the per-sender turns are (a private transaction has no sender of its own); the Bitcoin
                    // attestation's transactions share one sender name and are not counted.
                    var sender = SenderOf(tx);
                    if (sender != null && leftOut.GetValueOrDefault(sender) >= MempoolSizeUtility.MaxLeftOutPerSenderPerBlock)
                        continue; // its later candidates wait for the next block, unchecked
                    if (sender != null && waitingFrom != null && tx.Nonce > waitingFrom.GetValueOrDefault(sender, tx.Nonce))
                        continue; // after its sender's earlier ones
                    // Give a better-paid reader first use of shared room. The other two kinds can
                    // still use the rest of their own part while the cheaper readers wait with it.
                    var size = cut.SizeOf(tx);
                    var halfOf = halves && !ReferenceEquals(tx, atFirstPlace) ? cut.HalfOf(tx) : null;
                    if (budget.HalfSpent(halfOf)) continue;
                    if (!budget.HasRoom(lane, size, ownPart, beforeTheParts, ahead, halfOf))
                    {
                        // Only the sender's first waiting reader can reserve that room. Give it one block
                        // to use the reservation, even when this node proposes more than once at that tip. And only
                        // where the room is there for it after all that has its turn before the readers: if they fill the
                        // block, the cheaper readers would lose their own part and the larger one gain nothing.
                        if (byPrice && ownPart && sender != null && tx.Nonce <= lowest.GetValueOrDefault(sender, tx.Nonce)
                            && budget.HasRoom(lane, size, ownPart: false)
                            && budget.HasRoom(lane, size + (beforeReaders ??= cut.OpenBytesBeforeReaders()), ownPart: false))
                        {
                            var tip = CandidateFacts.TipNow();
                            holdReaders = (CandidateFacts.Of(tx).HeldReadersAt ??= tip) == tip;
                        }
                        continue;
                    }
                    var started = ProposalMilliseconds();
                    cut.Offered(tx);
                    budget.LookedAt(lane);
                    // Keep these even if the full check removes the row and its facts.
                    var facts = CandidateFacts.Of(tx);
                    time?.Offered(facts.WaitedAt != null);
                    ProposalPrecheck.Verdict verdict;
                    try { verdict = Precheck(tx, judgeDeath: !budget.PrecheckShareUsed(lane, ownPart)); }
                    catch (Exception ex)
                    {
                        // A precheck that cannot judge a candidate leaves it to its full check; it never costs the proposal.
                        ErrorLogUtility.LogError($"Prechecking {tx.Hash} failed: {ex.Message}", "TransactionData.ProcessTxPool()");
                        verdict = ProposalPrecheck.Verdict.Check;
                    }
                    switch (verdict)
                    {
                        case ProposalPrecheck.Verdict.Dead:
                            deadRows.Add((tx, lastDeadReason)); // removed when the lanes are done (RemoveDead)
                            if (cut.Failed(tx)) restTurns = null; // its reserve's other transactions are candidates again
                            break;
                        case ProposalPrecheck.Verdict.Held:
                            leftOutForClaims.Add(tx); // offered again if a claim is given back (Settle)
                            heldUnchecked.Add(tx.Hash); // not taken without its full check (TakeLeftOut)
                            break;
                        case ProposalPrecheck.Verdict.Waits:
                            // Behind its lane's others from the next proposal, when it cannot go in for a reason of its own (it creates a
                            // contract the block creates, or reads as a creation a waiting call names); not when the block's private
                            // places, its read allowance or a Recover() it took left no place for it.
                            if (waitsForItsOwnReason)
                                CandidateFacts.Of(tx).WaitedAt = CandidateFacts.TipNow();
                            break;
                    }
                    if (verdict != ProposalPrecheck.Verdict.Check)
                    {
                        var elapsed = ProposalMilliseconds() - started;
                        budget.TookWithoutACheck(lane, elapsed);
                        budget.TookOfHalf(cut.HalfOf(tx), elapsed, checkedInFull: false);
                        if (ahead) budget.TookAhead(elapsed, checkedInFull: false);
                        time?.Took(tx, facts, elapsed);
                        continue;
                    }
                    budget.Checked(lane);
                    yield return tx;
                    if (Approved(tx))
                    {
                        if (sender != null && waitingFrom?.GetValueOrDefault(sender, -1) == tx.Nonce)
                            waitingFrom[sender] = tx.Nonce + 1; // its next one follows in the same block
                        // Only a type that creates a contract counts as its creation here, once approved; one of another type that a
                        // block reads as a creation (below Globals.TypeDefinedFieldsHeight) holds only others of its kind back.
                        if (facts.CreatedAt(tx, proposedHeight) is { } uid)
                        {
                            (LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType) ? created : readAsCreated).Add(uid);
                            createdBy[tx.Hash] = uid;
                        }
                        if (facts.Clock.IsRecover)
                            leaving.AddLeaving(facts.Leaving);
                    }
                    else
                    {
                        if (PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)) privateFailed++;
                        if (sender != null && waitsBesideOthers.Contains(tx.Hash))
                            CountLeftOut(sender); // waits beside its sender's other transactions
                        else if (sender != null && !collection.Exists(t => t.Hash == tx.Hash))
                        {
                            CountLeftOut(sender); // failed its check and left the pool
                            if (cut.Failed(tx)) restTurns = null; // its reserve's other transactions are candidates again
                        }
                    }
                    Recount();
                    var checkedMs = ProposalMilliseconds() - started;
                    budget.TookCandidate(lane, checkedMs);
                    budget.TookOfHalf(cut.HalfOf(tx), checkedMs, checkedInFull: true);
                    if (ahead) budget.TookAhead(checkedMs, checkedInFull: true);
                    time?.Took(tx, facts, checkedMs);
                }
            }

            IEnumerable<Transaction> Candidates()
            {
                for (var round = 0; ; round++)
                {
                    foreach (var ownPart in new[] { true, false })
                        foreach (var lane in MempoolSizeUtility.Lanes)
                        {
                            // While readers and others both wait in the rest lane, each kind has half its part before either takes
                            // what the other leaves: the others come first in its order, and enough of them left no room for a reader.
                            if (ownPart && lane == MempoolSizeUtility.Lane.Rest && cut.BothKindsOpen())
                                foreach (var tx in Fill(lane, ownPart, halves: true))
                                    yield return tx;
                            foreach (var tx in Fill(lane, ownPart))
                                yield return tx;
                        }
                    if (round >= MempoolSizeUtility.MaxRefillRoundsPerBlock || budget.PastTheChecksDeadline?.Invoke() == true)
                        yield break; // (the closing passes of a refill take time too: none once the checks' time is gone)
                    bool freed;
                    var settling = ProposalMilliseconds();
                    try { using (Holding(_checking)) freed = Settle(); }
                    catch (Exception ex)
                    {
                        // The block keeps what it has: closing passes that cannot be read here are read once more at the end.
                        ErrorLogUtility.LogError($"Reading the closing passes failed: {ex.Message}", "TransactionData.ProcessTxPool()");
                        freed = false;
                    }
                    budget.TookBeforeTheLanes(ProposalMilliseconds() - settling); // the closing passes and the held rows: the lanes' time
                    if (!freed)
                        yield break;
                }
            }

            if (!cut.IsEmpty)
            {
                foreach (var tx in Candidates())
                {
                    using var checking = Holding(_checking);
                    FullCheckingForTests?.Invoke(tx);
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
                            var siblingTaken = false;

                            var fromAddress = tx.FromAddress;
                            if (Globals.ABL.Exists(x => x == fromAddress))
                                reject = true;

                            if (TakesAContractCall(tx.TransactionType))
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
                                                                                    siblingTaken = true; break;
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
                                                                                    siblingTaken = true; break;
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
                                if (NameCallOf(tx) is not { } nameCall)
                                    reject = true; // its Data does not read as a name call (NoProducerTakes)
                                else
                                {
                                    var function = nameCall.Function;
                                    if (!string.IsNullOrWhiteSpace(function))
                                    {
                                        var name = nameCall.Name;
                                        if (!string.IsNullOrWhiteSpace(name))
                                        {
                                            if (adnrNameList.Contains(name.ToLower()))
                                            {
                                                reject = true;
                                            }
                                            else
                                            {
                                                adnrNameList.Add(name.ToLower());
                                                nameClaims[tx.Hash] = (name.ToLower(), null);
                                            }
                                        }

                                        // One BTC name per Bitcoin address in a block: a create or transfer to an address
                                        // another one in this block already names is dropped, as validation refuses it once
                                        // the first has applied.
                                        var btcAddress = nameCall.BtcAddress;
                                        if (!reject && !string.IsNullOrWhiteSpace(btcAddress))
                                        {
                                            if (btcNameAddressList.Contains(btcAddress))
                                                reject = true;
                                            else
                                            {
                                                btcNameAddressList.Add(btcAddress);
                                                nameClaims[tx.Hash] = (nameClaims.GetValueOrDefault(tx.Hash).Name, btcAddress);
                                            }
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
                                        siblingTaken = true;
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
                                        siblingTaken = true;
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
                            // One that does not fit beside them is not invalid: it waits for a later proposal.
                            var overspendsBesideTaken = false;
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
                                                    {
                                                        // With no other transfer taken, this one cannot fit on its own.
                                                        // Only the combined outflow is a reason to wait for another block.
                                                        if (otherVbtcTxs.Count == 0) reject = true;
                                                        else overspendsBesideTaken = true;
                                                        break;
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                                catch { }
                            }
                            if (overspendsBesideTaken)
                            {
                                LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: beside its sender's transfers this block takes it spends more than the vault holds for it", "TransactionData.ProcessTxPool()");
                                waitsBesideOthers.Add(tx.Hash);
                                continue;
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

                            // Nor the cancellation of a withdrawal this validator signed a Bitcoin payment for that may still confirm: refunded
                            // for it, the withdrawal would be paid as well. Another validator's block that carries it stays valid.
                            if (!reject && VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.CancellationRefusal(tx) is { } signedFor)
                            {
                                reject = true;
                                LogUtility.Log($"[ProcessTxPool] Evicting {tx.Hash}: {signedFor}", "TransactionData.ProcessTxPool()");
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
                                    // Judged beside its sender's transactions this proposal took already, not beside those that
                                    // only wait: the first in the lane's order goes in, and the next waits if both do not fit.
                                    // What the senders hold is read once for the pass (held).
                                    // A sibling already has to wait. Check it alone so a combined overspend
                                    // cannot mask its own refusal (for example, a validator's bonded stake).
                                    var dblspndChk = await DoubleSpendReplayCheck(tx, skipDebitGuard: true,
                                        takenBeside: siblingTaken ? Array.Empty<Transaction>() :
                                            approvedMemPoolList.Where(x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash).ToList(), held: held);
                                    var isCraftedIntoBlock = await HasTxBeenCraftedIntoBlock(tx);
                                    // Spending more than the balance beside what the proposal took of its sender (not a replay, nor
                                    // one a block already carries): it is not invalid, and waits for a later proposal, where it is
                                    // judged against the balance that block leaves.
                                    if (dblspndChk && !isCraftedIntoBlock && !Globals.MemBlocks.ContainsKey(tx.Hash))
                                    {
                                        LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: beside its sender's other waiting transactions it spends more than its balance", "TransactionData.ProcessTxPool()");
                                        waitsBesideOthers.Add(tx.Hash);
                                        continue;
                                    }
                                    using var reading = contractReads.Begin(tx); // settled at the end of this turn, by whether it was taken
                                    // One already in a block, or spent twice, is deleted below whatever its code says.
                                    (bool, string) txVerify;
                                    var registration = tx.TransactionType is TransactionType.ADNR or TransactionType.DSTR ? CandidateFacts.Of(tx) : null;
                                    receipts.FrozenPaymentUid = null;
                                    receipts.CarriedReadUnits = null;
                                    using (TextReads.Holding(tx.Data)) // the full check reads the candidate's text once for each way it is read
                                        txVerify = reading.ReadsCode && (dblspndChk || isCraftedIntoBlock) ? (false, "") : await TransactionValidatorService.VerifyTX(tx, proposalReceipts: receipts);
                                    if (!reading.Fits(ref txVerify, receipts.CarriedReadUnits))
                                    {
                                        Interlocked.Increment(ref _leftForReadsForTests);
                                        continue; // stays in the pool for a later block
                                    }
                                    if (!txVerify.Item1) precheck.CheckedPayment(tx, txVerify.Item2, receipts.FrozenPaymentUid);
                                    if (!txVerify.Item1 && registration != null) precheck.CheckedRegistration(registration, txVerify.Item2);
                                    var refusedForTests = txVerify.Item1 ? FullCheckRefusalForTests?.Invoke(tx) : null;
                                    if (refusedForTests != null)
                                        txVerify = (false, refusedForTests);

                                    if (txVerify.Item1 && !dblspndChk && !isCraftedIntoBlock)
                                    {
                                        // Only a row still valid on its own waits for the sibling to leave the proposal.
                                        if (siblingTaken)
                                        {
                                            waitsBesideOthers.Add(tx.Hash);
                                            continue;
                                        }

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
                                                    if (await collection.DeleteManySafeAsync(x => x.Hash == existingTx.Hash) > 0) { MempoolEvictionUtility.NoteRemoved(existingTx); leftThePool.Add(existingTx.FromAddress); } // off admission's byte total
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
                                                        : VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(tx, poolBridgeState, proposedHeight, CandidateFacts.Known(tx)?.BridgeData);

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
                                                    if (await collection.DeleteManySafeAsync(x => x.Hash == tx.Hash) > 0) { MempoolEvictionUtility.NoteRemoved(tx); leftThePool.Add(tx.FromAddress); } // off admission's byte total
                                                    ReleasePrivateMempoolNullifiersForTx(tx.Hash); // its nullifier claims go with it (round 20)
                                                }
                                            }
                                            else if (tx.Nonce == expectedNonce)
                                            {
                                                // Nonce is sequential - accept it
                                                var (bridgeBatchOk, bridgeBatchReason) = VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(tx, poolBridgeState, proposedHeight, CandidateFacts.Known(tx)?.BridgeData);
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
                                            var (bridgeBatchOk, bridgeBatchReason) = VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(tx, poolBridgeState, proposedHeight, CandidateFacts.Known(tx)?.BridgeData);
                                            if (bridgeBatchOk)
                                                approvedMemPoolList.Add(tx);
                                            else
                                            {
                                                LogUtility.Log($"[ProcessTxPool] Skipping bridge tx {tx.Hash} for this block: {bridgeBatchReason}", "TransactionData.ProcessTxPool()");
                                                leftOutForClaims.Add(tx); // taken if one the closing passes leave out gives its claims back
                                            }
                                        }
                                    }
                                    else if (refusedForTests != null)
                                    {
                                        LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: {refusedForTests}", "TransactionData.ProcessTxPool()");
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
                                    else if (!txVerify.Item1 && TransactionValidatorService.IsNonceRefusal(txVerify.Item2)
                                        && tx.Nonce > (StateData.GetSpecificAccountStateTrei(tx.FromAddress)?.Nonce ?? 0))
                                    {
                                        // Later than the nonce its sender's state expects, which is all the check knows: not invalid, it waits
                                        // for its sender's earlier ones, those this proposal took among them. The 60-minute timestamp rule
                                        // removes it if they never come.
                                        LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: {txVerify.Item2}", "TransactionData.ProcessTxPool()");
                                        waitsBesideOthers.Add(tx.Hash);
                                        waitsForItsNonce = tx;
                                        if (cut.Failed(tx)) restTurns = null; // its reserve's earlier ones, withheld beside it, are what it waits for
                                    }
                                    else
                                    {
                                        var txToDelete = collection.FindOne(t => t.Hash == tx.Hash);
                                        if (txToDelete != null)
                                        {
                                            try
                                            {
                                                if (await collection.DeleteManySafeAsync(x => x.Hash == txToDelete.Hash) > 0) { MempoolEvictionUtility.NoteRemoved(txToDelete); leftThePool.Add(txToDelete.FromAddress); } // off admission's byte total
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
                                            if (await collection.DeleteManySafeAsync(x => x.Hash == txToDelete.Hash) > 0) { MempoolEvictionUtility.NoteRemoved(txToDelete); leftThePool.Add(txToDelete.FromAddress); } // off admission's byte total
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
                                        if (await collection.DeleteManySafeAsync(x => x.Hash == txToDelete.Hash) > 0) { MempoolEvictionUtility.NoteRemoved(txToDelete); leftThePool.Add(txToDelete.FromAddress); } // off admission's byte total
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
                                if (await collection.DeleteManySafeAsync(x => x.Hash == txToDelete.Hash) > 0) { MempoolEvictionUtility.NoteRemoved(txToDelete); leftThePool.Add(txToDelete.FromAddress); } // off admission's byte total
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
            List<Transaction> chosen;
            using (Holding(_checking))
            {
                chosen = Closed();
                contractReads.Settle(chosen);
            }
            RemoveDead();
            // Rows that left the pool in this proposal unmined (found dead, or refused by their full check): a reserve of this
            // wallet among their senders has its balances worked out again, once each, outside the timed part.
            await ReconcileReserveWallets(leftThePool);
            return chosen;
        }

        /// <summary>
        /// The proposal's closing passes, run in the order block validation reads a block (by sender, then nonce), so what
        /// they keep is what every receiver's running per-block guards accept.
        /// </summary>
        public static List<Transaction> ClosingPasses(List<Transaction> approved)
        {
            var inValidationOrder = RecoverAloneForItsReserve(BlockValidatorService.InValidationOrder(FirstMovePerVault(approved)));
            var kept = DropContractSiblingConflicts(VerifiedXCore.Bitcoin.Attestation.BtcAttestBlockRules.KeepOnePerBlock(SameBlockDebitGuard.DropSameBlockOverspends(DropDuplicateContractCreations(DropAgedRequestsOfOtherKeys(inValidationOrder)))));
            // Draw among the approvals that survived the other passes. A refusal spends neither a withdrawal
            // nor its share of the text allowance. Settle gives the space back before the next refill.
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            return BlockWriteLimit.WithinPool(BlockWithdrawalCap.WithinPool(kept, next), next);
        }

        // Before nonces are enforced, a block can still keep only one move per vault.
        // Select it in proposal order (TakeInTurns) before a lower nonce can move a
        // later choice ahead of it. The remaining guards still run in validation order.
        private static List<Transaction> FirstMovePerVault(List<Transaction> approved)
        {
            if (Globals.LastBlock?.Height > Globals.TXHeightRule4 ||
                !approved.Any(tx => tx.TransactionType == TransactionType.VBTC_V2_S3C_VAULT_MOVE)) return approved;
            var seen = new HashSet<(string Owner, string Vault)>();
            return approved.Where(tx => tx.TransactionType != TransactionType.VBTC_V2_S3C_VAULT_MOVE
                || CandidateFacts.Of(tx).Dispatched.ContractUID is not { } vault
                || seen.Add((tx.FromAddress, vault))).ToList();
        }

        /// <summary>
        /// A reserve with a Recover() among the proposal's transactions: its other transactions wait for a later block (a block
        /// carries a Recover() as its reserve's only transaction; SameBlockDebitGuard.DropSameBlockOverspends leaves them out
        /// too). Taken out before the other closing passes, so that none of them can drop the Recover() for what one of those
        /// transactions carries (a pass that drops a transaction drops its sender's later ones with it).
        /// </summary>
        internal static List<Transaction> RecoverAloneForItsReserve(List<Transaction> approved)
        {
            var recovering = new HashSet<string>(approved.Where(t => SameBlockDebitGuard.IsReserveRecover(t)).Select(t => t.FromAddress ?? ""), StringComparer.Ordinal);
            return recovering.Count == 0 ? approved
                : approved.Where(t => t.FromAddress == null || !recovering.Contains(t.FromAddress) || SameBlockDebitGuard.IsReserveRecover(t)).ToList();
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
                    try { holder = LedgerIntegrityRules.HoldsWithdrawalKey(tx, self); }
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
            catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) { return (null, false, false); } // the closing pass drops it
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

        // Waiting amounts matter only when this transaction can add a charge. Keep the checks for
        // ledger debits encoded in Data and calls that cannot share a contract with a waiting move.
        private static bool NeedsWaitingSum(Transaction tx) =>
            tx.Amount != 0M || tx.Fee != 0M || SameBlockDebitGuard.DebitsReadData(tx.TransactionType) || MayStepContract(tx.TransactionType);

        /// <summary>
        /// Why a transaction would be dropped by every peer for overspending, alone or together with its sender's
        /// transactions already waiting in the mempool; null when it would not. The check peers make on receipt
        /// (<see cref="OverspendWithWaiting"/>, which DoubleSpendReplayCheck asks too), for a route that submits a
        /// transaction signed elsewhere: without it the route answered "broadcast" for a transaction nobody kept. It throws
        /// when this node can not read what it judges by: that says nothing of the transaction.
        /// </summary>
        public static string? PendingOverspendReason(Transaction tx)
        {
            if (!NeedsWaitingSum(tx)) return null;
            var pool = GetPool();
            return OverspendWithWaiting(tx, WaitingBeside(tx, pool), pool);
        }

        /// <summary>
        /// The waiting rows of its sender that a transaction coming into the pool is judged beside. None for a reserve's CallBack(): a block takes it before them
        /// (MempoolSizeUtility.BlockCut), and whoever has the reserve's key could keep it out of the pools with a payment that waits.
        /// </summary>
        private static List<WaitingRow> WaitingBeside(Transaction tx, LiteDB.ILiteCollection<Transaction> pool) =>
            MempoolSizeUtility.ReserveCallOf(tx) == "CallBack()" ? new List<WaitingRow>() : WaitingRows(pool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash);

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
                var nonceBefore = VerifiedXCore.Services.RecoveryReceipts.NonceBefore(tx);
                if (WasSubmitted(tx))
                {
                    if (!Globals.MemBlocks.ContainsKey(tx.Hash)) VerifiedXCore.Services.RecoveryReceipts.Sent(tx, nonceBefore); // it came from a peer before: followed from here on all the same
                    return (null, false);
                }
                var answer = await JudgeAndAdmit(tx, verified);
                if (answer.Added) VerifiedXCore.Services.RecoveryReceipts.Sent(tx, nonceBefore);
                return answer.Refused != null && WasSubmitted(tx) ? (null, false) : answer;
            }
            catch (Exception) when (WasSubmitted(tx)) { return (null, false); } // nor does a fault on the way make it unsent
            finally
            {
                MempoolNullifierTracker.ReleaseClaimsIfNotPooled(tx.Hash); // refused: claims nothing
            }
        }

        private static async Task<(string? Refused, bool Added)> JudgeAndAdmit(Transaction tx, Func<Task<string?>> verified)
        {
            var pool = GetPool();
            for (var judged = 0; judged < MostJudgements; judged++)
            {
                // Read before anything is judged: what comes in from here on may not have been judged with.
                var mark = MempoolEvictionUtility.ArrivalMark;
                if (SenderWaitingLimit.Refusal(tx, pool) is { } full) return (full, false);
                if (await verified() is { } refused) return (refused, false);
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx); // the node's own; one supplied by the caller is ignored
                if (tx.TransactionRating == TransactionRating.F) return ("Transaction was rated F and cannot be added to the mempool.", false);
                try
                {
                    if (PendingOverspendReason(tx) is { } overspend) return (NotBroadcast(tx, overspend, pool), false);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"{tx.Hash} could not be judged beside its sender's waiting transactions: {ex.Message}", "TransactionData.JudgeAndAdmit()");
                    return ("Not broadcast: this node could not check it against this address's balance and waiting transactions just now. It was not sent. Submit it again.", false);
                }
                BeforeSubmittedAdmittedForTests?.Invoke();
                var facts = MempoolEvictionUtility.FactsToKeep(tx); // read before the lock, as the mempool's own admission reads them
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.LookBeforeAdmission(tx);
                lock (MempoolEvictionUtility.AdmitLock)
                {
                    if (WasSubmitted(tx)) return (null, false);
                    if (MempoolEvictionUtility.CameInSince(tx, mark)) continue;
                    if (IsPoolConflict(tx)) return ("Transaction conflicts with one already in the mempool.", false);
                    using var step = VerifiedXCore.Services.NodeShutdown.BeginSendStep(tx.Hash); // begun: a stop waits for what follows of it
                    return MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason, facts) ? (null, true) : ($"Transaction was not admitted to the mempool: {reason}", false);
                }
            }
            return ("Not broadcast: other transactions of this address kept coming in while it was judged. Submit it again.", false);
        }

        /// <summary>Each judgement after the first follows another transaction of the sender's that got in, so this is not reached but by a sender that never stops.</summary>
        private const int MostJudgements = 100;

        /// <summary>Tests only: runs once a submitted transaction is judged, before it is put in the pool.</summary>
        internal static Action? BeforeSubmittedAdmittedForTests;

        /// <summary>What became of a transaction a peer sent (<see cref="AdmitReceived"/>).</summary>
        /// <param name="Verified">The rules take it.</param>
        /// <param name="Stands">So do its sender's waiting transactions, the blocks and its rating.</param>
        /// <param name="Admitted">It is in the pool.</param>
        /// <param name="Why">The reason when it is not.</param>
        internal sealed record Received(bool Verified, bool Stands, bool Admitted, string Why);

        /// <summary>
        /// Judges a transaction a peer sent and puts it in the pool when it stands. Every path a peer's transaction comes in by goes
        /// through here. It is judged beside its sender's waiting transactions, which can ask the network, and put in the pool under
        /// the admission lock only when none of its sender's has come in since; when one has, it is judged again: two arriving at the
        /// same moment were each judged without the other, and both waited although no block takes them together. As
        /// <see cref="AdmitSubmitted"/> does for one submitted here. One that came in from another peer while it was judged waits
        /// already, whatever came in after it, and is not judged again: its own arrival is no reason to, and a caller deletes the copy
        /// that was refused. While a block is judged or applied, most wait for its end first, each time (<see cref="P2P.PeerTransactionTurns"/>).
        /// </summary>
        internal static async Task<Received> AdmitReceived(Transaction tx, LiteDB.ILiteCollection<Transaction> pool, bool twSkipVerify = false)
        {
            for (var judged = 0; judged < MostJudgements; judged++)
            {
                using var turn = await P2P.PeerTransactionTurns.TakeAsync(); // for each time it is judged
                // A peer can leave while another copy is admitted. Report the row already there even then.
                if (turn.Waited && RowsIdenticalTo(tx, pool).Any()) return new(true, true, true, "");
                if (turn.SenderLeft) return new(true, true, false, "Its sender left while it waited for a turn.");
                var mark = MempoolEvictionUtility.ArrivalMark; // before anything is judged
                if (SenderWaitingLimit.Refusal(tx, pool) is { } full)
                {
                    if (RowsIdenticalTo(tx, pool).Any()) return new(true, true, true, "");
                    return new(true, true, false, full);
                }
                // Nothing the rules say of a plain payment depends on what waits: judged again, it is only compared with that.
                if (judged == 0 || tx.TransactionType != TransactionType.TX)
                {
                    var (verified, why) = await TransactionValidatorService.VerifyTX(tx, false, false, twSkipVerify);
                    if (!verified) return new(false, false, false, why);
                }
                BeforeReceivedComparedForTests?.Invoke();
                var doubleSpend = await DoubleSpendReplayCheck(tx);
                var crafted = await HasTxBeenCraftedIntoBlock(tx);
                var rating = await TransactionRatingService.GetTransactionRating(tx);
                tx.TransactionRating = rating;
                if (doubleSpend || crafted || rating == TransactionRating.F)
                {
                    // Refused beside what waits by now, while its other copy is among that: what came in after that copy was judged
                    // beside it, and says nothing against it (what the rules above refuse beside a waiting one, they refuse in either
                    // order). One that is in a block by now goes out of the pool.
                    lock (MempoolEvictionUtility.AdmitLock)
                        if (!crafted && RowsIdenticalTo(tx, pool).Any()) return new(true, true, true, "");
                    return new(true, false, false, $"Rating {rating}, DoubleSpend {doubleSpend}, Crafted {crafted}");
                }
                var facts = MempoolEvictionUtility.FactsToKeep(tx);
                BeforeReceivedAdmittedForTests?.Invoke();
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.LookBeforeAdmission(tx);
                lock (MempoolEvictionUtility.AdmitLock)
                {
                    if (MempoolEvictionUtility.CameInSince(tx, mark) && !pool.Exists(x => x.Hash == tx.Hash)) continue;
                    var admitted = MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason, facts);
                    return new(true, true, admitted, reason);
                }
            }
            return new(true, true, false, "Other transactions of its sender kept coming in while it was judged.");
        }

        /// <summary>Tests only: runs once the rules took a transaction a peer sent, before it is compared with what waits.</summary>
        internal static Action? BeforeReceivedComparedForTests;

        /// <summary>Tests only: runs once a transaction a peer sent is judged, before it is put in the pool.</summary>
        internal static Action? BeforeReceivedAdmittedForTests;

        /// <summary>
        /// Records and sends a transaction a raw route has put in the pool, and waits for the peers' answers, so the API marks the
        /// answer when none took it (<see cref="RelayOwn"/>, NotRelayedAnswer). It goes out whatever fails here (a waiting
        /// transaction is sent again until it is mined), so a fault in this node's own records is logged and not answered: told
        /// that it was not sent, the caller would build and send a second one.
        /// </summary>
        internal static async Task SendSubmitted(Transaction tx, Func<Task>? record = null, Func<Task>? send = null)
        {
            send ??= () => RelayOwn(tx, pooled: true);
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
            : reason.StartsWith(ContractTakenPrefix, StringComparison.Ordinal) || SameBlockDebitGuard.IsReserveRecover(tx) || SameBlockDebitGuard.IsReserveRegister(tx, null) ? $"Not broadcast: {reason}"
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
            var noncesEnforced = WalletService.ReplaceByFeeIsActive();
            var reserveKeeps = account.Key.StartsWith("xRBX") ? 0.5M : 0M;
            return waiting.Where(x => StillPayable(x.TransactionType, x.Amount + x.Fee, x.Nonce,
                account, spendable, noncesEnforced, reserveKeeps)).ToList();
        }

        // A payment left in the pool after a recovery must satisfy the same balance and nonce
        // checks before it reserves a later deposit in the wallet or counts against a new send.
        private static bool StillPayable(TransactionType type, decimal takes, long nonce, AccountStateTrei account, decimal spendable, bool noncesEnforced, decimal reserveKeeps)
        {
            return (takes == 0M || takes <= (type == TransactionType.RESERVE ? spendable : spendable - reserveKeeps)) && !(noncesEnforced && nonce < account.Nonce);
        }

        /// <summary>What a contract call of a sender is to the block's rules for calls of one contract, as it stands in a <see cref="ContractSteps"/> key.</summary>
        private const string MovesContract = "moves|", OffersContract = "offers|", CallsContract = "calls|";

        /// <summary>The contract each waiting contract call names, and whether it moves it, offers it for sale or calls it otherwise.</summary>
        internal static readonly WaitingKeys ContractSteps = new(static (tx, _) => ContractStepOf(tx) is { } step ? new[] { step.Kind + step.Contract.ToUpperInvariant() } : null);

        private static bool MayStepContract(TransactionType type) => type == TransactionType.NFT_SALE || LedgerIntegrityRules.ContractFunctionTypes.Contains(type);

        /// <summary>
        /// A Transfer() or Burn() moves a contract, a Sale_Start() or M_Sale_Start() offers it, any other call the block's rule
        /// compares with a move (<see cref="ContractSiblingKey"/>) calls it. Null for every other transaction. Contracts are found
        /// whatever the case of their id, so it is compared so.
        /// </summary>
        private static (string Kind, string Contract)? ContractStepOf(Transaction tx)
        {
            if (!MayStepContract(tx.TransactionType) || string.IsNullOrEmpty(tx.Data)) return null;
            var (named, list, uid, function, _) = TransactionUtility.GetSCTXFunctionAndUID(tx);
            if (!named) return null;
            var kind = tx.TransactionType == TransactionType.NFT_SALE ? (function is "Sale_Start()" or "M_Sale_Start()" ? OffersContract : null)
                : function is "Transfer()" or "Burn()" ? MovesContract
                : list && ContractSiblingTypes.Contains(tx.TransactionType) ? CallsContract : null;
            return kind == null ? null : (kind, uid.Trim());
        }

        /// <summary>What starts the reason a contract call is refused beside a waiting one of its sender's (<see cref="MovedByWaiting"/>).</summary>
        private const string ContractTakenPrefix = "this contract is already taken by a waiting transaction";

        /// <summary>
        /// Why a contract call cannot follow what its sender already has waiting for the contract, or null. Beside a waiting
        /// Transfer() or Burn() no call or offer of the contract is mined: no block carries both, a proposal leaves out both, and
        /// once the first is mined the sender no longer holds the contract. Beside a waiting offer a producer drops the offer for
        /// any NFT call of the contract (the offer's own check, VerifyTX), and once the offer is mined the contract is locked. A
        /// Transfer() or Burn() after any other call is mined: the call in one block, it in the next.
        /// </summary>
        private static string? MovedByWaiting(Transaction tx, List<WaitingRow> txs, LiteDB.ILiteCollection<Transaction> mempool)
        {
            if (txs.Count == 0 || ContractStepOf(tx) is not { } step) return null;
            var contract = step.Contract.ToUpperInvariant();
            foreach (var waits in txs.Where(x => MayStepContract(x.TransactionType)))
            {
                // One it takes the place of, at the same nonce for a higher fee.
                if (WalletService.ReplaceByFeeIsActive() && waits.Nonce == tx.Nonce && waits.Fee < tx.Fee) continue;
                var named = ContractSteps.Of(waits, mempool);
                if (named.Contains(MovesContract + contract))
                    return $"{ContractTakenPrefix}: {tx.FromAddress} transfers or burns {step.Contract} in {waits.Hash}, which waits to be mined.";
                if (named.Contains(OffersContract + contract)
                    && (step.Kind == MovesContract || tx.TransactionType is TransactionType.NFT_TX or TransactionType.NFT_BURN or TransactionType.NFT_SALE))
                    return $"{ContractTakenPrefix}: {tx.FromAddress} puts {step.Contract} up for sale in {waits.Hash}, which waits to be mined.";
            }
            return null;
        }

        /// <summary>
        /// Whether a transaction overspends, alone or with its sender's waiting transactions (<paramref name="txs"/>, without
        /// their Data): the reason, or null. The one check behind what a peer admits (<see cref="DoubleSpendReplayCheck"/>) and
        /// what a raw route answers (<see cref="PendingOverspendReason"/>), so the two cannot differ. <paramref name="held"/>
        /// keeps the balances read, for a caller that asks this of many transactions at one time.
        /// </summary>
        private static string? OverspendWithWaiting(Transaction tx, List<WaitingRow> txs, LiteDB.ILiteCollection<Transaction> mempool, bool skipDebitGuard = false, SameBlockDebitGuard.State? held = null)
        {
            held ??= SameBlockDebitGuard.State.ForPolicy();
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
                    if (!takesNothing && amount + tx.Amount + tx.Fee > spendable)
                    {
                        // Nor is the fee of one taken whose vBTC or tokens its sender no longer holds. That is read from its Data, so only when it decides.
                        // When this node can not read what one draws on they all count; a producer, which would delete the payment, then gets no verdict.
                        try { txs = SameBlockDebitGuard.StillCovered(txs, mempool, held); }
                        catch when (!skipDebitGuard) { }
                        amount = txs.Sum(x => x.Amount + x.Fee);
                    }
                    if (!takesNothing && amount + tx.Amount + tx.Fee > spendable)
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
                            otherVbtcRows = SameBlockDebitGuard.StillCovered(otherVbtcRows, mempool, held);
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
                                        var covered = SameBlockDebitGuard.StillCovered(otherVbtcRows, mempool, held).Select(x => x.Hash).ToHashSet(StringComparer.Ordinal);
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
            if (MovedByWaiting(tx, txs, mempool) is { } moved) return moved;
            var (ok, reason) = SameBlockDebitGuard.CheckAgainstPending(tx, txs.Select(w => w.WithoutData()), WholeRowOf(mempool));
            return ok ? null : reason;
        }

        /// <param name="beside">Plain transfers of the sender's that a peer is sent before it and that are not in this node's mempool yet: counted as waiting ones.</param>
        /// <param name="takenBeside">For a block proposal: the sender's transactions the proposal took already, which the sums are
        /// judged beside in place of every waiting one (two that each fit alone do not hold each other out).</param>
        /// <param name="held">What the senders hold, read once for a caller that asks this of many transactions at one time.</param>
        public static async Task<bool> DoubleSpendReplayCheck(Transaction tx, bool skipDebitGuard = false, IEnumerable<Transaction>? beside = null, IReadOnlyCollection<Transaction>? takenBeside = null, SameBlockDebitGuard.State? held = null)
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

            if (beside == null && takenBeside == null && !NeedsWaitingSum(tx)) return false;

            var mempool = GetPool();
            // The sender's waiting rows without their Data: counted and summed here, and read whole below only where a check
            // reads a row's Data.
            var txs = takenBeside == null ? WaitingBeside(tx, mempool)
                : takenBeside.Select(x => new WaitingRow(x.Id, x.Hash, x.FromAddress, x.TransactionType, x.Amount, x.Fee, x.Nonce, x.Signature, x.TransactionRating)).ToList();
            if (beside != null)
                txs.AddRange(beside.Where(x => txs.All(waits => waits.Hash != x.Hash)).ToList()
                    .Select(x => new WaitingRow(x.Id, x.Hash, x.FromAddress, x.TransactionType, x.Amount, x.Fee, x.Nonce, x.Signature, x.TransactionRating)));

            return OverspendWithWaiting(tx, txs, mempool, skipDebitGuard, held) != null;//double spend or overspend has occurred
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
                foreach (var row in Rows())
                {
                    row.TransactionStatus = status;
                    await txDb.UpdateSafeAsync(row);
                }
            }
            catch { }

            List<Transaction> Rows()
            {
                using var own = NodeStateFaultException.ReadingOwnRecord();
                return Transaction.GetAll().Query().Where(x => x.Hash == hash).ToList();
            }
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
