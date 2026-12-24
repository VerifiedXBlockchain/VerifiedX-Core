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
    /// be mined, and runs the ceremony again. A validator that gives it a place then keeps it for the ceremony's next start, also once
    /// the fee counts no more (<see cref="Models.KeptDkgPlace"/>): one fee is for one creation, however slowly others fail it. Unsent, it lapses once the owner's account sends anything else (its nonce is
    /// used) or once it is older than <see cref="Globals.MaxTxAgeSeconds"/>. A wallet that leads the ceremony with its own
    /// owner's key signs the fee itself, at the moment it is needed (<see cref="PayFromThisWalletAsync"/>).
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
        /// Puts a fee transaction an outside signer sent into the form the node keeps, as the raw route does
        /// (TXV1Controller.SendRawTransaction): its address and amount as the node writes them, and its signature with the low
        /// form of s (a key store that writes the high form signs the same). Before <see cref="Refusal"/> and before sending.
        /// </summary>
        public static void Normalize(Transaction tx)
        {
            tx.ToAddress = tx.ToAddress.ToAddressNormalize();
            tx.Amount = tx.Amount.ToNormalizeDecimal();
            if (!string.IsNullOrEmpty(tx.Signature) && !SignatureSpelling.HasLowS(tx.Signature))
                tx.Signature = SignatureSpelling.NodeForm(tx.Signature);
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
        /// The priority fee of a ceremony this wallet leads for <paramref name="owner"/>, whose key it holds: signed and sent now, once
        /// validators have asked for it and the ceremony cannot do without them (FrostMPCService.CoordinateDKGCeremony). True once it
        /// is in a block. Not sent for a validator whose stake it would eat into. <paramref name="sinceHeight"/>: as for
        /// <see cref="SendAndWaitAsync"/>.
        /// </summary>
        public static async Task<bool> PayFromThisWalletAsync(string owner, long? sinceHeight = null)
        {
            try
            {
                var account = AccountData.GetSingleAccount(owner);
                if (account == null) return false;
                if (await EarlierFeeAsync(owner, sinceHeight) is { } earlier) return earlier;     // paid already: nothing more is spent
                var left = (StateData.GetSpecificAccountStateTrei(owner)?.Balance ?? 0M) - Models.FrostSessionStorage.DkgPriorityFeePerPlace;
                if (account.IsValidating && left - Models.FrostSessionStorage.MinDkgLeaderBalance < ValidatorService.ValidatorRequiredAmount())
                {
                    LogUtility.Log($"[FROST MPC] Priority fee not sent for {owner}: it validates, and what is left would be less than a validator holds.", "DkgPriorityFee.PayFromThisWalletAsync");
                    return false;
                }
                var tx = Template(owner);
                tx.Signature = SignatureService.AddressSignature(owner, tx.Hash);
                return await SendAndWaitAsync(tx, sinceHeight);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The priority fee of {owner} could not be paid: {ex.Message}", "DkgPriorityFee.PayFromThisWalletAsync");
                return false;
            }
        }

        /// <summary>
        /// Sends the priority fee as a raw transaction is sent (TXV1Controller.SendRawTransaction: verified, rated, checked
        /// against the sender's waiting transactions and the pool, admitted, broadcast), then waits up to
        /// <see cref="MinedWithinBlocks"/> blocks until it is in a block. True once it is. Not sent once it has lapsed: the
        /// owner's account has used its nonce (sent something else) since it was signed. Nor where what it leaves is less than a
        /// ceremony's leader holds (<see cref="Models.FrostSessionStorage.MinDkgLeaderBalance"/>): it would be paid for nothing.
        /// Nor beside an earlier one of the same owner: one still waiting to be mined is waited for in its place, and one mined
        /// since the ceremony began (above <paramref name="sinceHeight"/>, its start's height) is the fee it was asked for.
        /// </summary>
        public static async Task<bool> SendAndWaitAsync(Transaction tx, long? sinceHeight = null)
        {
            try
            {
                Normalize(tx);
                if (await EarlierFeeAsync(tx.FromAddress, sinceHeight) is { } earlier) return earlier;
                var payer = StateData.GetSpecificAccountStateTrei(tx.FromAddress);
                if ((payer?.Nonce ?? 0) != tx.Nonce)
                {
                    LogUtility.Log($"[FROST MPC] Priority fee {tx.Hash} not sent: it lapsed (the owner's account has used its nonce since it was signed).", "DkgPriorityFee.SendAndWaitAsync");
                    return false;
                }
                if ((payer?.Balance ?? 0M) - tx.Fee < Models.FrostSessionStorage.MinDkgLeaderBalance)
                {
                    LogUtility.Log($"[FROST MPC] Priority fee {tx.Hash} not sent: {tx.FromAddress} would be left with less than the {Models.FrostSessionStorage.MinDkgLeaderBalance} VFX a key ceremony's leader holds.", "DkgPriorityFee.SendAndWaitAsync");
                    return false;
                }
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
                var from = Globals.LastBlock?.Height ?? 0;
                if (AccountData.GetSingleAccount(tx.FromAddress) != null)
                {
                    // Shown in the owner's wallet, and off its balance, as any transaction this wallet sends: pending until it
                    // is mined, or given up and its amount back once it is too old to be (TransactionData.UpdateWalletTXTask).
                    tx.TransactionStatus = TransactionStatus.Pending;
                    await TransactionData.AddTxToWallet(tx, true);
                    await AccountData.UpdateLocalBalance(tx.FromAddress, tx.Fee + tx.Amount);
                }
                await P2PClient.SendTXMempool(tx);
                LogUtility.Log($"[FROST MPC] Priority fee {tx.Hash} sent for {tx.FromAddress}; waiting for it to be mined.", "DkgPriorityFee.SendAndWaitAsync");
                return await WaitUntilMinedAsync(tx.Hash, from);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Priority fee {tx.Hash} could not be sent: {ex.Message}", "DkgPriorityFee.SendAndWaitAsync");
                return false;
            }
        }

        /// <summary>
        /// An earlier priority fee of <paramref name="owner"/> that takes the place of another: one waiting in the pool is waited for,
        /// and one mined above <paramref name="sinceHeight"/> has been paid. Whether it is in a block; null when there is none.
        /// </summary>
        private static async Task<bool?> EarlierFeeAsync(string owner, long? sinceHeight)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            var waiting = TransactionData.GetPool().Find(t => t.FromAddress == owner && t.ToAddress == owner).FirstOrDefault(t => Refusal(t, owner) == null);
            if (waiting != null)
            {
                LogUtility.Log($"[FROST MPC] Priority fee {waiting.Hash} of {owner} still waits to be mined: no other is sent.", "DkgPriorityFee.EarlierFeeAsync");
                // The blocks since the ceremony began are looked at too, the tip at the least: a block's transactions leave the pool
                // some time after it became the tip.
                return await WaitUntilMinedAsync(waiting.Hash, tip, Math.Min(sinceHeight ?? tip, tip - 1));
            }
            for (var h = sinceHeight is long since ? since + 1 : long.MaxValue; h <= (Globals.LastBlock?.Height ?? 0); h++)
                if (BlockchainData.GetBlockByHeight(h)?.Transactions?.Any(t => t.FromAddress == owner && Refusal(t, owner) == null) == true) return true;
            return null;
        }

        /// <summary>
        /// True once the transaction <paramref name="hash"/> is in a block above <paramref name="fromHeight"/>, within
        /// <see cref="MinedWithinBlocks"/> blocks (and as many minutes: a stalled chain is not waited on for good). The sent
        /// transaction itself, not the owner's fees as a whole: fees it paid before counted already. One sent earlier is looked for
        /// above <paramref name="lookAbove"/> as well.
        /// </summary>
        internal static async Task<bool> WaitUntilMinedAsync(string hash, long fromHeight, long? lookAbove = null)
        {
            var until = fromHeight + MinedWithinBlocks;
            var deadline = DateTime.UtcNow.AddMinutes(MinedWithinBlocks);
            // The whole window is read again on every look (a few blocks): the node may have moved to a branch that holds the
            // fee at a height an earlier look found without it.
            bool InWindow()
            {
                var top = Math.Min(Globals.LastBlock?.Height ?? 0, until);
                for (var h = (lookAbove ?? fromHeight) + 1; h <= top; h++)
                    if (BlockchainData.GetBlockByHeight(h)?.Transactions?.Any(t => string.Equals(t.Hash, hash, StringComparison.Ordinal)) == true)
                        return true;
                return false;
            }
            while (true)
            {
                if (InWindow()) return true;
                if ((Globals.LastBlock?.Height ?? 0) >= until || DateTime.UtcNow >= deadline) return false;
                await Task.Delay(PollMilliseconds);
            }
        }
    }
}
