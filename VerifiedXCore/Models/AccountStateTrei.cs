using VerifiedXCore.Extensions;
using VerifiedXCore.Data;

namespace VerifiedXCore.Models
{
    public class AccountStateTrei
    {
        public long Id { get; set; }
        public string Key { get; set; }
        public string? RecoveryAccount { get; set; }
        public long Nonce { get; set; }
        public decimal Balance { get; set; }
        public decimal LockedBalance { get; set; }
        public string StateRoot { get; set; }
        public string CodeHash { get; set; }
        public List<TokenAccount>? TokenAccounts { get; set; }

        /// <summary>
        /// Block height at which this record was last inserted/updated. Stamped automatically by
        /// the typed overloads in <see cref="Extensions.StateTreiStampExtensions"/> and used by
        /// StateSnapshotService to diff-copy only changed records into snapshot slots.
        /// Legacy records without the field deserialize as 0 (always older than any snapshot).
        /// </summary>
        public long LastModifiedHeight { get; set; }

        /// <summary>Local undo information. The first observed block either inserted this row or
        /// changed one that already existed. An older block may predate this record.</summary>
        [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public AccountWrite? FirstBlockWrite { get; set; }

        public sealed class AccountWrite
        {
            public long Height { get; set; }
            public bool Created { get; set; }
        }

        public static decimal GetAccountBalance(string address)
        {
            var balance = 0.00M;
            var accounts = DbContext.DB_AccountStateTrei.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI);
            var account = accounts.FindOne(x => x.Key == address);
            if(account != null)
            {
                balance = account.Balance;
            }    

            return balance;
        }

        public static decimal GetNetworkTotal()
        {
            var accounts = DbContext.DB_AccountStateTrei.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI);
            var networkBalance = accounts.Query().Where(x => x.Balance > 0.00M).ToList().Sum(x => x.Balance);

            return networkBalance;
        }

        public static long GetNextNonce(string address)
        {
            long nonce = 0;
            var accounts = DbContext.DB_AccountStateTrei.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI);
            var account = accounts.FindOne(x => x.Key == address);
            if (account != null)
            {
                nonce = account.Nonce;
            }

            // HAL-067 Fix: Check mempool for pending TXs from this address to prevent duplicate nonces
            // when sending multiple transactions in rapid succession
            var mempool = Data.TransactionData.GetPool();
            if (mempool != null)
            {
                var pendingTxs = mempool.Find(x => x.FromAddress == address)
                    .OrderBy(x => x.Nonce)
                    .ToList();

                if (pendingTxs.Any())
                {
                    // Return highest mempool nonce + 1
                    var highestNonce = pendingTxs.Last().Nonce;
                    if (highestNonce >= nonce)
                    {
                        nonce = highestNonce + 1;
                    }
                }
            }

            return nonce;
        }

        /// <summary>
        /// The nonce for a transaction this node builds and signs for its own address (a caster's bridge transactions, a
        /// validator's heartbeat and exit), and, when it must wait instead, why. Once nonces are enforced (TXHeightRule4) the
        /// mempool takes a sender's transaction only at the nonce its state expects, so a sender has one transaction waiting
        /// at a time and the next is built once that one is mined. Counting the waiting one (GetNextNonce) got the next one
        /// refused by its own check; building it beside the waiting one gave both one nonce, and block building kept only
        /// one of them. The reason starts with TransactionData.MempoolRefusedPrefix: nothing was sent, and it can clear.
        /// Before the rule, GetNextNonce's nonce and no wait, as before.
        /// </summary>
        public static (long Nonce, string? Waits) NonceForOwnTransaction(string address)
        {
            if (Globals.LastBlock.Height <= Globals.TXHeightRule4)
                return (GetNextNonce(address), null);
            var nonce = StateData.GetSpecificAccountStateTrei(address)?.Nonce ?? 0;
            var waiting = Data.TransactionData.GetPool()?.Find(x => x.FromAddress == address && x.Nonce >= nonce).FirstOrDefault();
            return waiting == null
                ? (nonce, null)
                : (nonce, $"{Data.TransactionData.MempoolRefusedPrefix}: transaction {waiting.Hash} of {address} is still waiting to be mined, and the next one is sent once it is.");
        }
    }
}
