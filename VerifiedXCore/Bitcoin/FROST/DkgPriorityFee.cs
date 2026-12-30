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
    /// <para>
    /// Left to itself a ceremony pays <see cref="Models.FrostSessionStorage.DkgPriorityFeePerPlace"/>, and never more, on top of what its
    /// owner paid before (it is asked for where that was not enough). An owner that is outbid is told the fee that would win a place
    /// (FrostSessionStorage.DkgFeeThatWins, FrostDkgRun.PriorityFeeThatWins), and may begin the creation again with a higher one of
    /// its choice: the priority fees it paid over the last blocks are part of it, and only what is missing is paid. The fees of its other
    /// transactions are not, though validators count them: the first to count no more, they left it less than it chose.
    /// </para>
    /// <para>
    /// It is carried by several transactions (<see cref="Split"/>): a block takes none whose fee is 1 VFX or more
    /// (LedgerIntegrityRules.FeeBelowOneVfx), so one of 1 VFX was never mined and no fee could be paid. They enter the mempool together, once
    /// each passes, and one block can take them all: sent one after another, a fee could be paid in part and then not completed. (Once nonces are
    /// enforced, Globals.TXHeightRule4, only the first passes and none is sent: they would have to go one a block.)
    /// </para>
    /// </summary>
    public static class DkgPriorityFee
    {
        /// <summary>In a validator's refusal of a start: its places are full and this leader has not paid the priority fee.</summary>
        public const string Marker = "PRIORITY_FEE_NEEDED";

        /// <summary>What one transaction of the fee carries at most.</summary>
        internal const decimal MostPerTransaction = 0.99M;

        /// <summary>What one transaction of the fee carries at the least: a block takes none that pays less than a small fee, however little is missing.</summary>
        internal const decimal LeastPerTransaction = 0.0001M;

        /// <summary>The most an owner can choose.</summary>
        public const decimal Most = 20M;

        /// <summary>The most transactions a fee is carried by: more than the highest needs, as one is signed in shares (<see cref="Shares"/>), and fewer than a sender may have waiting.</summary>
        internal const int MostTransactions = 40;

        /// <summary>The blocks the coordinator waits for a sent priority fee to be mined before it gives up on it.</summary>
        internal static int MinedWithinBlocks = 10;

        /// <summary>How often the coordinator looks for the sent fee in a new block, in milliseconds (tests lower it).</summary>
        internal static int PollMilliseconds = 5_000;

        /// <summary>Why an owner cannot choose this fee for its creation; null when it can.</summary>
        public static string? ChoiceRefusal(decimal fee) =>
            fee < Models.FrostSessionStorage.DkgPriorityFeePerPlace ? $"The priority fee must be at least {Models.FrostSessionStorage.DkgPriorityFeePerPlace} VFX."
            : fee > Most ? $"The priority fee can be at most {Most} VFX."
            : decimal.Round(fee, 8) != fee ? "The priority fee has at most eight decimal places." : null;

        /// <summary>What each of the transactions that carry <paramref name="fee"/> pays: alike but for the last, which pays the rest, and none above <see cref="MostPerTransaction"/>.</summary>
        internal static List<decimal> Split(decimal fee)
        {
            var count = Math.Max(1, (int)Math.Ceiling(fee / MostPerTransaction));
            var each = Math.Ceiling(fee / count * 100_000_000M) / 100_000_000M;
            return Enumerable.Range(1, count).Select(i => i < count ? each : fee - each * (count - 1)).ToList();
        }

        /// <summary>
        /// The fee transactions an owner signs: each from its own address to itself, nothing sent, a part of the priority fee (or of the
        /// higher <paramref name="fee"/> it chose) as its fee, its next nonces, built (its hash is what the owner signs). Of a fee it chose,
        /// those for what it did not pay already come first (<see cref="Shares"/>): the rest are sent only as far as what it paid counts no more by then.
        /// </summary>
        public static List<Transaction> Templates(string owner, decimal? fee = null)
        {
            var all = fee ?? Models.FrostSessionStorage.DkgPriorityFeePerPlace;
            return Templates(owner, all > Models.FrostSessionStorage.DkgPriorityFeePerPlace
                ? Shares(all, Models.FrostSessionStorage.PriorityFeesAhead(owner, MinedWithinBlocks)) : Split(all));
        }

        /// <summary>
        /// The parts of a fee signed some time before it is sent, cut where more of it comes to be missing: what the owner paid of it counts
        /// <paramref name="counts"/> now and after each block in which some of it stops counting, down to nothing. The first of them that add
        /// up to what is missing when it is sent then come to no more than that, but for a step where little stops counting at a time: about a
        /// hundredth of a VFX, and more (never as much as one of them) where the owner paid something in twenty of the blocks or more.
        /// </summary>
        internal static List<decimal> Shares(decimal all, IReadOnlyList<decimal> counts)
        {
            // The smallest step with which they are not too many: an owner may have paid something in each of the blocks that count.
            for (var step = Models.FrostSessionStorage.DkgFeeStep; ; step += Models.FrostSessionStorage.DkgFeeStep)
            {
                var (parts, upTo) = (new List<decimal>(), 0M);
                foreach (var paid in counts.Where(paid => paid < all))
                {
                    var missing = ToSend(all - paid);
                    if (missing <= upTo) continue;
                    if (upTo > 0M) missing = Math.Max(missing, upTo + step);
                    if (all - missing < LeastPerTransaction) missing = all;
                    parts.AddRange(Split(missing - upTo));
                    upTo = missing;
                }
                if (parts.Count <= MostTransactions) return parts;
            }
        }

        /// <summary>What is sent for a fee of which <paramref name="missing"/> is missing: no less than a block takes, and with no more decimals than a fee has.</summary>
        private static decimal ToSend(decimal missing) => Math.Max(Math.Ceiling(missing * 100_000_000M) / 100_000_000M, LeastPerTransaction);

        private static List<Transaction> Templates(string owner, IEnumerable<decimal> parts)
        {
            var nonce = StateData.GetSpecificAccountStateTrei(owner)?.Nonce ?? 0;
            return parts.Select((part, i) => Template(owner, part, nonce + i)).ToList();
        }

        private static Transaction Template(string owner, decimal fee, long nonce)
        {
            var tx = new Transaction
            {
                FromAddress = owner,
                ToAddress = owner,
                Amount = 0M.ToNormalizeDecimal(),                                    // written with decimal places, as every amount is
                Fee = LedgerIntegrityRules.CanonicalDecimal(fee),                    // at every height: a web wallet that reads it as a number writes it so, and the hash covers it
                Nonce = nonce,
                Timestamp = TimeUtil.GetTime(),
                TransactionType = TransactionType.TX,
            };
            tx.Build();
            return tx;
        }

        /// <summary>
        /// Puts a fee transaction an outside signer sent into the form the node keeps, as the raw route does
        /// (TXV1Controller.SendRawTransaction): its address, amount and fee as the node writes them, and its signature with the low
        /// form of s (a key store that writes the high form signs the same). Before <see cref="Refusal"/> and before sending.
        /// </summary>
        public static void Normalize(Transaction tx)
        {
            tx.ToAddress = tx.ToAddress.ToAddressNormalize();
            tx.Amount = tx.Amount.ToNormalizeDecimal();
            tx.Fee = LedgerIntegrityRules.CanonicalDecimal(tx.Fee);                  // as Template writes it
            if (!string.IsNullOrEmpty(tx.Signature) && !SignatureSpelling.HasLowS(tx.Signature))
                tx.Signature = SignatureSpelling.NodeForm(tx.Signature);
        }

        /// <summary>Whether <paramref name="tx"/> only pays a fee of <paramref name="owner"/>'s: a plain transfer of nothing from it to itself.</summary>
        internal static bool OnlyPaysAFee(Transaction tx, string owner) =>
            string.Equals(tx.FromAddress, owner, StringComparison.Ordinal) && string.Equals(tx.ToAddress, owner, StringComparison.Ordinal)
            && tx.TransactionType == TransactionType.TX && tx.Amount == 0M && string.IsNullOrEmpty(tx.Data) && tx.Fee > 0M;

        /// <summary>
        /// Why <paramref name="fee"/> is not a priority fee <paramref name="owner"/> signed for its ceremony; null when it is: each
        /// from and to the owner, a plain transfer of nothing, a fee a block takes, its hash its content's, and the owner's signature over
        /// it; one nonce after another; and together a fee the owner can choose (<see cref="ChoiceRefusal"/>).
        /// </summary>
        public static string? Refusal(IReadOnlyList<Transaction>? fee, string owner)
        {
            if (fee is not { Count: > 0 }) return "No priority fee transaction.";
            if (fee.Count > MostTransactions) return $"A priority fee is carried by at most {MostTransactions} transactions.";
            for (var i = 0; i < fee.Count; i++)
            {
                var tx = fee[i];
                if (tx == null) return "No priority fee transaction.";
                if (!string.Equals(tx.FromAddress, owner, StringComparison.Ordinal) || !string.Equals(tx.ToAddress, owner, StringComparison.Ordinal))
                    return "The priority fee must be sent from the owner's address to itself.";
                if (tx.Fee <= 0M || tx.Fee >= 1M)
                    return "Each transaction of the priority fee must pay a part of it that is below 1 VFX.";
                if (!OnlyPaysAFee(tx, owner))
                    return "The priority fee must be a plain transfer of nothing.";
                if (tx.Nonce != fee[0].Nonce + i)
                    return "The priority fee's transactions must have one nonce after another.";
                if (!string.Equals(tx.Hash, tx.GetHash(), StringComparison.Ordinal))
                    return "The priority fee transaction's hash does not match its content.";
                if (string.IsNullOrEmpty(tx.Signature) || !SignatureService.VerifySignature(owner, tx.Hash, tx.Signature))
                    return "The priority fee transaction is not signed by the owner.";
            }
            return ChoiceRefusal(fee.Sum(tx => tx.Fee));
        }

        /// <summary>
        /// The priority fee of a ceremony this wallet leads for <paramref name="owner"/>, whose key it holds: signed and sent now, once
        /// validators have asked for it and the ceremony cannot do without them (FrostMPCService.CoordinateDKGCeremony). True once it is
        /// in a block. <paramref name="fee"/>: the one its owner chose, else the priority fee. Not sent for a validator whose stake it would
        /// eat into. <paramref name="sinceHeight"/>, <paramref name="stillWanted"/>: as for <see cref="SendAndWaitAsync"/>.
        /// </summary>
        public static async Task<bool> PayFromThisWalletAsync(string owner, long? sinceHeight = null, decimal? fee = null, Func<bool>? stillWanted = null)
        {
            try
            {
                var account = AccountData.GetSingleAccount(owner);
                if (account == null) return false;
                return await PayAsync(owner, fee ?? Models.FrostSessionStorage.DkgPriorityFeePerPlace, sinceHeight, stillWanted, (left, payer) =>
                {
                    if (account.IsValidating && (payer?.Balance ?? 0M) - left - Models.FrostSessionStorage.MinDkgLeaderBalance < ValidatorService.ValidatorRequiredAmount())
                    {
                        LogUtility.Log($"[FROST MPC] Priority fee not sent for {owner}: it validates, and what is left would be less than a validator holds.", "DkgPriorityFee.PayFromThisWalletAsync");
                        return null;
                    }
                    var parts = Templates(owner, Split(left));
                    foreach (var tx in parts) tx.Signature = SignatureService.AddressSignature(owner, tx.Hash);
                    return parts;
                });
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The priority fee of {owner} could not be paid: {ex.Message}", "DkgPriorityFee.PayFromThisWalletAsync");
                return false;
            }
        }

        /// <summary>
        /// Sends the priority fee an owner signed beforehand (<see cref="Refusal"/> is null for it), as many of its transactions as what is left
        /// to pay needs, and waits up to <see cref="MinedWithinBlocks"/> blocks until they are in blocks: true once they are. Not sent once
        /// it has lapsed: the owner's account has used its nonce (sent something else) since it was signed. Nor once
        /// <paramref name="stillWanted"/> says the ceremony no longer is. What the owner paid since the ceremony began (above
        /// <paramref name="sinceHeight"/>, its start's height) is part of it (<see cref="PayAsync"/>).
        /// </summary>
        public static async Task<bool> SendAndWaitAsync(IReadOnlyList<Transaction> fee, long? sinceHeight = null, Func<bool>? stillWanted = null)
        {
            try
            {
                foreach (var tx in fee) Normalize(tx);
                var owner = fee[0].FromAddress;
                return await PayAsync(owner, fee.Sum(tx => tx.Fee), sinceHeight, stillWanted, (left, payer) =>
                {
                    if ((payer?.Nonce ?? 0) != fee[0].Nonce)
                    {
                        LogUtility.Log($"[FROST MPC] Priority fee of {owner} not sent: it lapsed (the owner's account has used its nonce since it was signed).", "DkgPriorityFee.SendAndWaitAsync");
                        return null;
                    }
                    var parts = new List<Transaction>();
                    foreach (var tx in fee)
                        if (parts.Sum(part => part.Fee) < left) parts.Add(tx);
                    return parts;
                });
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The signed priority fee could not be sent: {ex.Message}", "DkgPriorityFee.SendAndWaitAsync");
                return false;
            }
        }

        /// <summary>
        /// Pays what is left of <paramref name="fee"/> with the transactions <paramref name="signed"/> gives for it (from what is left, and the
        /// owner's account), all of them or none, and waits until they are mined. A priority fee of the owner's still waiting to be
        /// mined is waited for first. Then the priority fees it paid are taken off that will still count once a fee sent now is mined: those since the
        /// ceremony began where this is the priority fee it was asked for, and all of them where it chose a higher one. What counts no more wins no
        /// place, and a ceremony can last longer than a fee counts. The fees of its other transactions are not taken off (<see cref="Models.FrostSessionStorage.PriorityFeesAhead"/>).
        /// Where none can be sent (it lapsed, was signed too long ago, or the owner holds too little), what still
        /// counts in the next block is relied on, of whatever the owner sent, for the little time it has. None is sent where it would leave the owner less than a
        /// ceremony's leader holds (<see cref="Models.FrostSessionStorage.MinDkgLeaderBalance"/>), or less than its stake, which it cannot
        /// spend (<see cref="ValidatorBond.LockedAmount"/>): it would be paid for nothing.
        /// </summary>
        private static async Task<bool> PayAsync(string owner, decimal fee, long? sinceHeight, Func<bool>? stillWanted, Func<decimal, AccountStateTrei?, IReadOnlyList<Transaction>?> signed)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            var since = Math.Min(sinceHeight ?? tip, tip);
            foreach (var waiting in TransactionData.GetPool().Find(t => t.FromAddress == owner && t.ToAddress == owner).Where(t => OnlyPaysAFee(t, owner)).ToList())
            {
                LogUtility.Log($"[FROST MPC] Priority fee {waiting.Hash} of {owner} still waits to be mined: no other is sent before it.", "DkgPriorityFee.PayAsync");
                // The blocks since the ceremony began are looked at too, the tip at the least: a block's transactions leave the pool
                // some time after it became the tip.
                since = Math.Min(since, tip - 1);
                if (!await WaitUntilMinedAsync(waiting.Hash, tip, since)) return false;
            }
            tip = Globals.LastBlock?.Height ?? 0;
            var chosen = fee > Models.FrostSessionStorage.DkgPriorityFeePerPlace;
            decimal PaidSince(int ahead, bool onlyPriorityFees) =>
                Models.FrostSessionStorage.FeesPaid(owner, Math.Max(since + 1, tip - Models.FrostSessionStorage.DkgTicketBlocks + 1 + ahead), tip, onlyPriorityFees);
            var left = fee - (chosen ? Models.FrostSessionStorage.PriorityFeesAhead(owner, MinedWithinBlocks)[0] : PaidSince(MinedWithinBlocks, onlyPriorityFees: true));
            if (left <= 0M) return true;
            left = ToSend(left);

            // A block becomes the tip before its transactions are applied: the account is read as they leave it.
            var payer = StateData.GetSpecificAccountStateTrei(owner);
            var used = BlockchainData.GetBlockByHeight(tip)?.Transactions?.Where(t => t.FromAddress == owner).Select(t => t.Nonce).DefaultIfEmpty(-1).Max() ?? -1;
            for (var waited = 0; (payer?.Nonce ?? 0) <= used && waited < AppliedWithinMilliseconds; waited += 100)
            {
                await Task.Delay(100);
                payer = StateData.GetSpecificAccountStateTrei(owner);
            }
            bool EarlierCountsStill()
            {
                tip = Globals.LastBlock?.Height ?? 0;
                return stillWanted?.Invoke() != false && (chosen ? Models.FrostSessionStorage.LeaderTicketAhead(owner, 1) : PaidSince(1, onlyPriorityFees: false)) >= fee;
            }
            if (stillWanted?.Invoke() == false) return false;
            if (signed(left, payer) is not { Count: > 0 } parts) return EarlierCountsStill();
            var keeps = Math.Max(Models.FrostSessionStorage.MinDkgLeaderBalance, ValidatorBond.LockedAmount(owner, tip + 1));
            if ((payer?.Balance ?? 0M) - parts.Sum(tx => tx.Fee) < keeps)
            {
                LogUtility.Log($"[FROST MPC] Priority fee not sent: {owner} would be left with less than the {keeps} VFX it must keep, as a key ceremony's leader or for its stake.", "DkgPriorityFee.PayAsync");
                return EarlierCountsStill();
            }
            var from = Globals.LastBlock?.Height ?? 0;
            if (!await SendAsync(parts, stillWanted)) return EarlierCountsStill();              // signed too long ago, or not taken by the pool
            return await WaitUntilMinedAsync(parts.Select(tx => tx.Hash).ToList(), from);
        }

        /// <summary>
        /// The transactions that only pay a fee of <paramref name="owner"/>'s in the blocks that count now, each with its block's height: what a
        /// creation that goes on as paid relies on (<see cref="Dropped"/>). None where the blocks cannot be read: the creation goes on all the same.
        /// </summary>
        internal static List<(Transaction Tx, long Height)> InBlocks(string owner)
        {
            var fees = new List<(Transaction, long)>();
            try
            {
                var tip = Globals.LastBlock?.Height ?? 0;
                for (var h = Math.Max(0, tip - Models.FrostSessionStorage.DkgTicketBlocks + 1); h <= tip; h++)
                    fees.AddRange((BlockchainData.GetBlockByHeight(h)?.Transactions ?? new List<Transaction>()).Where(tx => OnlyPaysAFee(tx, owner)).Select(tx => (tx, h)));
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"The priority fee's blocks could not be read: {ex.Message}", "DkgPriorityFee.InBlocks"); }
            return fees;
        }

        /// <summary>
        /// Those of <paramref name="paid"/> (<see cref="InBlocks"/>) that would count still and are in their block no more: the node moved to a
        /// branch without it. Validators count nothing for them, unless the branch holds them in another block (<see cref="MinedAgainAsync"/>).
        /// None where the blocks cannot be read.
        /// </summary>
        internal static List<(Transaction Tx, long Height)> Dropped(IReadOnlyCollection<(Transaction Tx, long Height)> paid)
        {
            var dropped = new List<(Transaction Tx, long Height)>();
            try
            {
                foreach (var block in paid.Where(fee => fee.Height > (Globals.LastBlock?.Height ?? 0) - Models.FrostSessionStorage.DkgTicketBlocks).GroupBy(fee => fee.Height))
                {
                    var holds = BlockchainData.GetBlockByHeight(block.Key)?.Transactions?.Select(tx => tx.Hash).ToHashSet(StringComparer.Ordinal);
                    dropped.AddRange(block.Where(fee => holds?.Contains(fee.Tx.Hash) != true));
                }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"The priority fee's blocks could not be read: {ex.Message}", "DkgPriorityFee.Dropped"); }
            return dropped;
        }

        /// <summary>
        /// Waits until <paramref name="dropped"/> are in blocks again, for as long as for a fee just sent: true once they are, all of them. Nobody
        /// puts what a dropped block held back into this node's pool, and a restore empties it: those that are not there, nor in a block, are sent
        /// again, with each new block until they are. They are the same transactions, as the owner signed them, so a block takes each of them once: nothing is paid a second time.
        /// </summary>
        internal static async Task<bool> MinedAgainAsync(IReadOnlyCollection<(Transaction Tx, long Height)> dropped, Func<bool>? stillWanted)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            long? triedAt = null;
            async Task SendAgain()
            {
                if (Globals.LastBlock?.Height == triedAt) return;
                triedAt = Globals.LastBlock?.Height;
                try
                {
                    // Those that the branch the node is on holds in another block are mined again already: sent with the rest, they would have it refused.
                    var (pool, mined) = (TransactionData.GetPool(), InBlocks(dropped.First().Tx.FromAddress).Select(fee => fee.Tx.Hash).ToHashSet(StringComparer.Ordinal));
                    var gone = dropped.Select(fee => fee.Tx).Where(tx => !mined.Contains(tx.Hash) && !pool.Exists(t => t.Hash == tx.Hash)).ToList();
                    foreach (var tx in gone) (tx.Height, tx.TransactionStatus) = (0, null);    // as they were sent: the block set these
                    if (gone.Count > 0) await SendAsync(gone, stillWanted);
                }
                catch (Exception ex) { ErrorLogUtility.LogError($"A dropped priority fee could not be sent again: {ex.Message}", "DkgPriorityFee.MinedAgainAsync"); }
            }
            LogUtility.Log($"[FROST MPC] The chain dropped {dropped.Count} transaction(s) of the priority fee of {dropped.First().Tx.FromAddress}: waiting for them to be mined again.", "DkgPriorityFee.MinedAgainAsync");
            return await WaitUntilMinedAsync(dropped.Select(fee => fee.Tx.Hash).ToList(), Math.Max(tip, dropped.Max(fee => fee.Height)),
                tip - Models.FrostSessionStorage.DkgTicketBlocks, SendAgain, stillWanted);
        }

        /// <summary>How long a new tip's transactions may take to be applied to the owner's account, in milliseconds.</summary>
        internal static int AppliedWithinMilliseconds = 30_000;

        /// <summary>
        /// Held while a fee enters the mempool, and while a ceremony is let go of (VBTCController.RemoveCeremony): once a cancel is answered, no
        /// fee is sent for its ceremony.
        /// </summary>
        internal static readonly object SendOrCancel = new();

        /// <summary>
        /// Sends a fee's transactions as a raw transaction is sent (TXV1Controller.SendRawTransaction: verified, rated, checked
        /// against the sender's waiting transactions and the pool, admitted, broadcast): whether they were. All of them or none: each is
        /// checked with the others counted in, and they enter the pool in one step (a producer reads it at any time: admitted one after
        /// another, the first could be mined though a later one was then refused). None where <paramref name="stillWanted"/> says by then that the
        /// ceremony no longer is: checking them takes a while, and it may be cancelled meanwhile.
        /// </summary>
        private static async Task<bool> SendAsync(IReadOnlyList<Transaction> parts, Func<bool>? stillWanted)
        {
            foreach (var tx in parts)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                if (ok) continue;
                LogUtility.Log($"[FROST MPC] Priority fee {tx.Hash} not sent: {why}", "DkgPriorityFee.SendAsync");
                return false;
            }
            var (pool, owner, refusal) = (TransactionData.GetPool(), parts[0].FromAddress, "");
            foreach (var tx in parts)
            {
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                if (tx.TransactionRating == TransactionRating.F || TransactionData.IsPoolConflict(tx)) refusal = $"{tx.Hash} is not one the mempool takes";
            }
            // As the last of them is rated beside the others, here and by every peer.
            var waiting = TransactionData.WaitingRows(pool, t => t.FromAddress == owner && t.TransactionType == TransactionType.TX).Where(t => parts.All(tx => tx.Hash != t.Hash)).ToList();
            if (waiting.Count + parts.Count - 1 > TransactionRatingService.MostTransfersWaiting)
                waiting = SameBlockDebitGuard.StillCovered(waiting, pool);
            if (waiting.Count + parts.Count - 1 > TransactionRatingService.MostTransfersWaiting)
                refusal = "too many of the owner's transactions wait to be mined";
            // Each beside those before it, by the check a peer makes that is sent them: what is admitted here is what it takes. All of them, as
            // the check passes over a waiting one that no longer fits: the last alone can pass where one before it does not.
            for (var i = 0; refusal == "" && i < parts.Count; i++)
                if (await TransactionData.DoubleSpendReplayCheck(parts[i], beside: parts.Take(i))) refusal = "with those that wait to be mined, they take more than the owner can spend";
            bool Admitted()
            {
                lock (SendOrCancel)
                {
                    if (stillWanted?.Invoke() != false) return MempoolEvictionUtility.TryAdmitTransfersTogether(parts, pool, out refusal);
                    refusal = "the ceremony was cancelled";
                    return false;
                }
            }
            IDisposable? send = null;
            if (refusal == "")
                try { send = NodeShutdown.BeginSend(); }                    // from the pool to the wallet: an exit waits for all of it, or none is sent
                catch (InvalidOperationException ex) { refusal = ex.Message; }
            using (send)
            {
                if (refusal != "" || !Admitted())
                {
                    LogUtility.Log($"[FROST MPC] Priority fee of {owner} not admitted to the mempool: {refusal}", "DkgPriorityFee.SendAsync");
                    return false;
                }
                try
                {
                    // Not one sent before (MinedAgainAsync) that the wallet still shows: it is off the balance. A rollback gave the amount back and took it out.
                    foreach (var tx in parts.Where(tx => AccountData.GetSingleAccount(tx.FromAddress) != null && TransactionData.GetTxByHash(tx.Hash) == null))
                    {
                        // Shown in the owner's wallet, and off its balance, as any transaction this wallet sends: pending until it
                        // is mined, or given up and its amount back once it is too old to be (TransactionData.UpdateWalletTXTask).
                        tx.TransactionStatus = TransactionStatus.Pending;
                        await TransactionData.AddTxToWallet(tx, true);
                        await AccountData.UpdateLocalBalance(tx.FromAddress, tx.Fee + tx.Amount);
                    }
                }
                catch (Exception ex)
                {
                    // Sent all the same, and whole: only what the wallet shows lacks it until it is mined.
                    ErrorLogUtility.LogError($"The priority fee could not be written to the wallet: {ex.Message}", "DkgPriorityFee.SendAsync");
                }
            }
            foreach (var tx in parts)
            {
                await P2PClient.SendTXMempool(tx);
                LogUtility.Log($"[FROST MPC] Priority fee {tx.Hash} ({tx.Fee} VFX) sent for {tx.FromAddress}; waiting for it to be mined.", "DkgPriorityFee.SendAsync");
            }
            return true;
        }

        /// <summary>
        /// True once the transactions <paramref name="hashes"/> are in blocks above <paramref name="fromHeight"/>, all of them at one look, within
        /// <see cref="MinedWithinBlocks"/> blocks (and as many minutes: a stalled chain is not waited on for good). The sent
        /// transactions themselves, not the owner's fees as a whole: fees it paid before counted already. Those sent earlier are looked for
        /// above <paramref name="lookAbove"/> as well. <paramref name="meanwhile"/> is run after each look that does not find them, and
        /// the wait ends where <paramref name="stillWanted"/> says that the ceremony no longer is.
        /// </summary>
        internal static async Task<bool> WaitUntilMinedAsync(IReadOnlyCollection<string> hashes, long fromHeight, long? lookAbove = null, Func<Task>? meanwhile = null, Func<bool>? stillWanted = null)
        {
            var until = fromHeight + MinedWithinBlocks;
            var deadline = DateTime.UtcNow.AddMinutes(MinedWithinBlocks);
            // The whole window is read again on every look (a few blocks): the node may have moved to a branch that holds the
            // fee at a height an earlier look found without it.
            bool InWindow()
            {
                var top = Math.Min(Globals.LastBlock?.Height ?? 0, until);
                var missing = hashes.ToHashSet(StringComparer.Ordinal);
                for (var h = (lookAbove ?? fromHeight) + 1; h <= top && missing.Count > 0; h++)
                    missing.ExceptWith(BlockchainData.GetBlockByHeight(h)?.Transactions?.Select(t => t.Hash) ?? Enumerable.Empty<string>());
                return missing.Count == 0;
            }
            while (true)
            {
                if (InWindow()) return true;
                if ((Globals.LastBlock?.Height ?? 0) >= until || DateTime.UtcNow >= deadline || stillWanted?.Invoke() == false) return false;
                if (meanwhile != null) await meanwhile();
                await Task.Delay(PollMilliseconds);
            }
        }

        internal static Task<bool> WaitUntilMinedAsync(string hash, long fromHeight, long? lookAbove = null) => WaitUntilMinedAsync(new[] { hash }, fromHeight, lookAbove);
    }
}
