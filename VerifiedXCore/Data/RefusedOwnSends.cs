using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// This node's own transactions no peer can have (TransactionData.RelayOwn): out of the mempool, failed in the wallet,
    /// and the sender's local balance set back. Local wallet rows only; no committed row is written here.
    /// </summary>
    internal static class RefusedOwnSends
    {
        /// <summary>
        /// Takes a transaction of this node that every peer refused out of its mempool, marks its wallet record failed, and
        /// sets its sender's local balance from the state less what its sender still has waiting: nothing sends it again,
        /// and the next send from the sender takes its place. False when it could not be taken out (it is then answered as
        /// waiting, and sent again).
        /// </summary>
        internal static bool Forget(Transaction transaction)
        {
            try
            {
                TransactionData.RemoveRefusedFromPool(TransactionData.GetPool(), transaction); // releases its nullifier claims too
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var wallet = TransactionData.GetAll();
                if (wallet.FindOne(x => x.Hash == transaction.Hash) is { } record)
                {
                    record.TransactionStatus = TransactionStatus.Failed;
                    wallet.UpdateSafe(record);
                }
                SetLocalBalanceFromState(transaction.FromAddress);
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Taking refused transaction {transaction.Hash} out of the mempool failed: {ex.Message}", "RefusedOwnSends.Forget()");
                return false;
            }
        }

        /// <summary>A wallet account's (or reserve account's) local balance, from the state less what it has waiting in the mempool.</summary>
        private static void SetLocalBalanceFromState(string address)
        {
            if (StateData.GetSpecificAccountStateTrei(address) is not { } state)
                return;
            var waiting = TransactionData.GetPool().Find(x => x.FromAddress == address).Sum(x => x.Amount + x.Fee);
            var accounts = AccountData.GetAccounts();
            if (accounts.FindOne(x => x.Address == address) is { } account)
            {
                account.Balance = state.Balance - waiting;
                account.LockedBalance = state.LockedBalance;
                accounts.UpdateSafe(account);
            }
            var reserves = ReserveAccount.GetReserveAccountsDb();
            if (reserves?.FindOne(x => x.Address == address) is { } reserve)
            {
                reserve.AvailableBalance = state.Balance - waiting;
                reserve.LockedBalance = state.LockedBalance;
                reserves.UpdateSafe(reserve);
            }
        }
    }
}
