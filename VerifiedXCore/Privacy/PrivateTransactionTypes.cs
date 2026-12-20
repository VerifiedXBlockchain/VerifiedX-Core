using VerifiedXCore.Models;

namespace VerifiedXCore.Privacy
{
    public static class PrivateTransactionTypes
    {
        public static bool IsPrivateTransaction(TransactionType t) =>
            t == TransactionType.VFX_SHIELD
            || t == TransactionType.VFX_UNSHIELD
            || t == TransactionType.VFX_PRIVATE_TRANSFER
            || t == TransactionType.VBTC_V2_SHIELD
            || t == TransactionType.VBTC_V2_UNSHIELD
            || t == TransactionType.VBTC_V2_PRIVATE_TRANSFER;

        /// <summary>vBTC-only privacy types (VFX privacy excluded).</summary>
        public static bool IsVbtcPrivateTransaction(TransactionType t) =>
            t == TransactionType.VBTC_V2_SHIELD
            || t == TransactionType.VBTC_V2_UNSHIELD
            || t == TransactionType.VBTC_V2_PRIVATE_TRANSFER;

        /// <summary>T→Z: uses transparent sender nonce and ECDSA; hash includes amount/from/nonce.</summary>
        public static bool IsTransparentShield(TransactionType t) =>
            t == TransactionType.VFX_SHIELD || t == TransactionType.VBTC_V2_SHIELD;

        /// <summary>Z→T or Z→Z: PLONK sentinel signature, fee 0, nonce 0.</summary>
        public static bool IsZkAuthorizedPrivate(TransactionType t) =>
            t == TransactionType.VFX_UNSHIELD
            || t == TransactionType.VFX_PRIVATE_TRANSFER
            || t == TransactionType.VBTC_V2_UNSHIELD
            || t == TransactionType.VBTC_V2_PRIVATE_TRANSFER;

        /// <summary>
        /// The sender a block builder's per-sender cuts hold back, or null for a ZK-authorized private transaction: all of
        /// them are sent by Shielded_Pool at nonce 0 and no nonce rule applies to them in a block, so one left out of a block
        /// leaves no nonce gap and says nothing of the others. Node-local (what this node proposes).
        /// </summary>
        public static string? CutSender(Transaction tx) => IsZkAuthorizedPrivate(tx.TransactionType) ? null : tx.FromAddress;

        /// <summary>
        /// The order block validation checks a block's transactions in (FromAddress, Nonce, Hash). Not the order they are
        /// applied in: application, and so the privacy rebuild, takes the block's own order (round 21).
        /// </summary>
        public static IReadOnlyList<Transaction> OrderTransactionsForReplay(IEnumerable<Transaction> transactions) =>
            transactions
                .OrderBy(t => t.FromAddress, StringComparer.Ordinal)
                .ThenBy(t => t.Nonce)
                .ThenBy(t => t.Hash, StringComparer.Ordinal)
                .ToList();

        /// <summary>
        /// Preserves order; includes non-private txs; skips private txs once <paramref name="maxPrivate"/> is reached (default <see cref="Globals.MaxPrivateTxPerBlock"/>).
        /// </summary>
        public static List<Transaction> TakeWhilePrivateTxCap(IEnumerable<Transaction> transactions, int maxPrivate = -1)
        {
            if (maxPrivate < 0)
                maxPrivate = Globals.MaxPrivateTxPerBlock;

            var list = new List<Transaction>();
            int priv = 0;
            foreach (var t in transactions)
            {
                if (IsPrivateTransaction(t.TransactionType))
                {
                    if (priv >= maxPrivate)
                        continue;
                    priv++;
                }
                list.Add(t);
            }
            return list;
        }
    }
}
