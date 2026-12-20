using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A vault creation's priority fee. When every key ceremony place a validator has is taken, a place goes to a leader whose
    /// address paid at least <see cref="Models.FrostSessionStorage.DkgPriorityFeePerPlace"/> in fees for each place it would hold
    /// over the last <see cref="Models.FrostSessionStorage.DkgTicketBlocks"/> blocks (FrostSessionStorage.DkgPlaceToTake). A web
    /// wallet's owner signs this fee beforehand, with its ceremony's other messages (VBTCController.PrepareMPCCeremonyRaw); the
    /// node coordinating the ceremony holds it, sends it only once validators refuse the start for want of it, waits for it to
    /// be mined, and runs the ceremony again. Unsent, it lapses once the owner's account sends anything else (its nonce is
    /// used) or once it is older than <see cref="Globals.MaxTxAgeSeconds"/>.
    /// </summary>
    public static class DkgPriorityFee
    {
        /// <summary>In a validator's refusal of a start: its places are full and this leader has not paid the priority fee.</summary>
        public const string Marker = "PRIORITY_FEE_NEEDED";

        /// <summary>The blocks the coordinator waits for a sent priority fee to be mined before it gives up on it.</summary>
        internal static int MinedWithinBlocks = 10;

        /// <summary>How often the coordinator looks for the sent fee in a new block, in milliseconds (tests lower it).</summary>
        internal static int PollMilliseconds = 5_000;

        /// <summary>
        /// The fee transaction an owner signs: from its own address to itself, nothing sent, the priority fee as its fee, its
        /// next nonce, built (its hash is what the owner signs).
        /// </summary>
        public static Transaction Template(string owner)
        {
            var nonce = StateData.GetSpecificAccountStateTrei(owner)?.Nonce ?? 0;
            var tx = new Transaction
            {
                FromAddress = owner,
                ToAddress = owner,
                Amount = 0M.ToNormalizeDecimal(),                                    // written with decimal places, as every amount is
                Fee = Models.FrostSessionStorage.DkgPriorityFeePerPlace.ToNormalizeDecimal(),
                Nonce = nonce,
                Timestamp = TimeUtil.GetTime(),
                TransactionType = TransactionType.TX,
            };
            tx.Build();
            return tx;
        }

        /// <summary>
        /// Why <paramref name="tx"/> is not a priority fee <paramref name="owner"/> signed for its ceremony; null when it is: from
        /// and to the owner, a plain transfer of nothing, a fee of at least the priority fee, its hash its content's, and the
        /// owner's signature over it.
        /// </summary>
        public static string? Refusal(Transaction? tx, string owner)
        {
            if (tx == null) return "No priority fee transaction.";
            if (!string.Equals(tx.FromAddress, owner, StringComparison.Ordinal) || !string.Equals(tx.ToAddress, owner, StringComparison.Ordinal))
                return "The priority fee must be sent from the owner's address to itself.";
            if (tx.TransactionType != TransactionType.TX || tx.Amount != 0M || !string.IsNullOrEmpty(tx.Data))
                return "The priority fee must be a plain transfer of nothing.";
            if (tx.Fee < Models.FrostSessionStorage.DkgPriorityFeePerPlace)
                return $"The priority fee must be at least {Models.FrostSessionStorage.DkgPriorityFeePerPlace} VFX.";
            if (!string.Equals(tx.Hash, tx.GetHash(), StringComparison.Ordinal))
                return "The priority fee transaction's hash does not match its content.";
            if (string.IsNullOrEmpty(tx.Signature) || !SignatureService.VerifySignature(owner, tx.Hash, tx.Signature))
                return "The priority fee transaction is not signed by the owner.";
            return null;
        }

        /// <summary>
        /// Sends the priority fee as a raw transaction is sent (TXV1Controller.SendRawTransaction: verified, rated, checked
        /// against the sender's waiting transactions and the pool, admitted, broadcast), then waits up to
        /// <see cref="MinedWithinBlocks"/> blocks until this node counts it for the owner. True once it does.
        /// </summary>
        public static async Task<bool> SendAndWaitAsync(Transaction tx)
        {
            try
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                if (!ok)
                {
                    LogUtility.Log($"[FROST MPC] Priority fee {tx.Hash} not sent: {why}", "DkgPriorityFee.SendAndWaitAsync");
                    return false;
                }
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                if (tx.TransactionRating == TransactionRating.F || TransactionData.PendingOverspendReason(tx) != null || TransactionData.IsPoolConflict(tx)
                    || !MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out _))
                {
                    LogUtility.Log($"[FROST MPC] Priority fee {tx.Hash} not admitted to the mempool.", "DkgPriorityFee.SendAndWaitAsync");
                    return false;
                }
                await P2PClient.SendTXMempool(tx);
                LogUtility.Log($"[FROST MPC] Priority fee {tx.Hash} sent for {tx.FromAddress}; waiting for it to be mined.", "DkgPriorityFee.SendAndWaitAsync");
                return await WaitUntilCountedAsync(tx.FromAddress);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Priority fee {tx.Hash} could not be sent: {ex.Message}", "DkgPriorityFee.SendAndWaitAsync");
                return false;
            }
        }

        /// <summary>True once this node counts at least the priority fee for <paramref name="owner"/>, within <see cref="MinedWithinBlocks"/> blocks.</summary>
        internal static async Task<bool> WaitUntilCountedAsync(string owner)
        {
            var until = (Globals.LastBlock?.Height ?? 0) + MinedWithinBlocks;
            var deadline = DateTime.UtcNow.AddMinutes(MinedWithinBlocks);   // and a stalled chain is not waited on for good
            while ((Globals.LastBlock?.Height ?? 0) <= until && DateTime.UtcNow < deadline)
            {
                if (Models.FrostSessionStorage.LeaderTicketNow(owner) >= Models.FrostSessionStorage.DkgPriorityFeePerPlace) return true;
                await Task.Delay(PollMilliseconds);
            }
            return Models.FrostSessionStorage.LeaderTicketNow(owner) >= Models.FrostSessionStorage.DkgPriorityFeePerPlace;
        }
    }
}
