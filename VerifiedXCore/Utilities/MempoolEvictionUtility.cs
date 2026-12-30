using VerifiedXCore.Extensions;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// HAL-071 Fix: Utility to prevent unbounded mempool growth through global caps and eviction
    /// </summary>
    public class MempoolEvictionUtility
    {
        /// <summary>
        /// Check if adding a transaction would exceed global mempool limits
        /// </summary>
        public static (bool canAdd, string reason) CanAddToMempool(Transaction tx, int currentCount, long currentSize)
        {
            // Check entry count limit
            if (currentCount >= Globals.MaxMempoolEntries)
            {
                return (false, "Mempool at maximum entry capacity");
            }

            // Calculate transaction size
            var txSize = CalculateTransactionSize(tx);

            // Check size limit
            if (currentSize + txSize > Globals.MaxMempoolSizeBytes)
            {
                return (false, "Mempool at maximum size capacity");
            }

            return (true, string.Empty);
        }

        /// <summary>
        /// The admission bounds every path that inserts a received or submitted transaction into the mempool applies
        /// first: the fee floor, then the global entry and size caps. When the pool is full, those that make room for it are
        /// chosen by <see cref="MempoolParts"/>; if there are none it is refused.
        /// </summary>
        public static (bool admit, string reason) CheckAdmissionBounds(Transaction tx)
        {
            var plan = PlanAdmission(tx);
            if (plan.admit)
                Evict(plan.victims);
            return (plan.admit, plan.reason);
        }

        /// <summary>
        /// Transactions that stop being valid at a deadline: a reserve CallBack() or Recover() (until the send settles), a
        /// vBTC V2 withdrawal cancel or vote, attestations, and the casters' bridge transactions that carry the committee's
        /// votes, which age out (a pool unlock, an exit to Bitcoin, a burn refund).
        /// </summary>
        internal static bool IsDeadlineBound(Transaction tx)
        {
            if (tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL
                || tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_VOTE
                || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)
                || IsVotedBridgeTransaction(tx))
                return true;
            if (tx.TransactionType != TransactionType.RESERVE) return false; // no reserve call: and no facts asked of a row handed in without its Data
            // A row of the pool's call is in its facts, read once as ReserveCallOf reads it; another's is read by ReserveCallOf.
            return (Data.CandidateFacts.Known(tx) is { } facts ? facts.ReserveCall : MempoolSizeUtility.ReserveCallOf(tx)).Length > 0;
        }

        /// <summary>The casters' bridge transactions that carry the committee's votes: valid only until the votes age out.</summary>
        internal static bool IsVotedBridgeTransaction(Transaction tx) => tx.TransactionType is TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK
            or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC or TransactionType.VBTC_V2_BRIDGE_BURN_REFUND;

        /// <summary>
        /// Decides whether <paramref name="tx"/> can enter the pool, and which waiting ones must go to make room for it.
        /// Deletes nothing: the caller evicts the returned entries once the transaction is in.
        /// </summary>
        /// <param name="replacing">Entries the transaction takes the place of once it is in (a reserve's Recover() it outranks,
        /// OutrankedWaitingRecovers): their room counts as free for it, and they are among the entries removed after the insert.</param>
        /// <param name="beside">Transactions that enter with it (<see cref="TryAdmitTransfersTogether"/>): there is room for all of them, or it is not admitted.</param>
        /// <param name="facts">What was read of its text before the lock was taken (<see cref="FactsToKeep"/>), if the pool holds nothing of it.</param>
        private static (bool admit, string reason, List<Transaction> victims) PlanAdmission(Transaction tx, List<Transaction>? replacing = null, List<Transaction>? beside = null, Data.CandidateFacts? facts = null)
        {
            var none = new List<Transaction>();
            var feeValidation = ValidateMinimumFee(tx);
            if (!feeValidation.isValid)
                return (false, feeValidation.reason, none);

            var stats = GetAdmissionStats();
            var (besideCount, besideBytes) = (beside?.Count ?? 0, beside?.Sum(CalculateTransactionSize) ?? 0L); // measured only: they do not wait yet
            var canAdd = CanAddToMempool(tx, stats.count + besideCount, stats.sizeBytes + besideBytes);
            if (canAdd.canAdd)
                return (true, canAdd.reason, none);
            if (replacing is { Count: > 0 })
            {
                var withTheirRoom = CanAddToMempool(tx, stats.count + besideCount - replacing.Count, stats.sizeBytes + besideBytes - replacing.Sum(SizeOf));
                if (withTheirRoom.canAdd)
                    return (true, withTheirRoom.reason, replacing);
            }

            var asks = MempoolParts.RowOf(tx, CalculateTransactionSize(tx) + besideBytes, places: 1 + besideCount, facts: facts);
            var victims = PartsNow(stats).MakeRoom(asks, stats, (Globals.MaxMempoolEntries, Globals.MaxMempoolSizeBytes));
            return victims == null ? (false, canAdd.reason, none) : (true, string.Empty, victims);
        }

        /// <summary>
        /// A full pool as it was last read, with what admission has put in and taken out since: arrivals that find the pool full one
        /// after another cost one read of it, whether they enter or not. It says nothing once anything else has entered or left the
        /// pool, and is read again after <see cref="AdmissionSizeCacheTtl"/>: a rating can change where it waits. Used under <see cref="AdmitLock"/>.
        /// </summary>
        /// <param name="Pool">The entries, bytes and arrivals the pool had with these.</param>
        private sealed record KeptParts(MempoolParts Parts, object? Store, (int Count, long Bytes, long Arrivals) Pool, DateTime UntilUtc);
        private static volatile KeptParts? _kept;

        private static MempoolParts PartsNow((int count, long sizeBytes) stats)
        {
            var pool = (stats.count, stats.sizeBytes, ArrivalMark);
            if (_kept is not { } kept || kept.Pool != pool || !ReferenceEquals(kept.Store, DbContext.DB_Mempool) || kept.UntilUtc <= DateTime.UtcNow)
                _kept = kept = new KeptParts(ReadParts(), DbContext.DB_Mempool, pool, DateTime.UtcNow + AdmissionSizeCacheTtl);
            return kept.Parts;
        }

        /// <summary>Takes into the kept pool that <paramref name="entered"/> now wait and <paramref name="gone"/> no longer do.</summary>
        /// <param name="entered">Those just put in the pool, under <see cref="AdmitLock"/>, their bytes counted (<see cref="CountBytes"/>).</param>
        /// <param name="gone">Those just taken out for them.</param>
        internal static void KeepInStep(IReadOnlyCollection<Transaction> entered, IReadOnlyCollection<Transaction> gone)
        {
            if (_kept is not { } kept) return;
            _kept = null; // also when what follows fails: it is read again
            if (kept.UntilUtc <= DateTime.UtcNow) return;
            var (places, bytes, arrivals) = kept.Pool;
            if (gone.Count > 0)
                foreach (var row in kept.Parts.Leave(gone.Where(x => x.Hash != null).Select(x => x.Hash).ToHashSet(StringComparer.Ordinal)))
                {
                    places--;
                    bytes -= row.Takes[1];
                }
            foreach (var tx in entered)
            {
                var row = WaitingRow(tx);
                kept.Parts.Enter(row);
                places++;
                bytes += row.Takes[1];
                if (!string.IsNullOrEmpty(tx.FromAddress)) arrivals++; // as NoteArrival counts it
            }
            _kept = kept with { Pool = (places, bytes, arrivals) };
        }

        /// <summary>Tests only: the hashes of those that would make room for <paramref name="tx"/>, or null when it would be refused.</summary>
        internal static string[]? ChosenForTests(Transaction tx) => PlanAdmission(tx) is { admit: true } plan ? plan.victims.Select(x => x.Hash).ToArray() : null;

        /// <summary>Tests only: how often the whole pool was read to find what could make room.</summary>
        internal static int WholePoolReadsForTests;

        /// <summary>The pool's transactions by their parts, without their Data, read one at a time.</summary>
        private static MempoolParts ReadParts()
        {
            System.Threading.Interlocked.Increment(ref WholePoolReadsForTests);
            return new MempoolParts(MempoolParts.ByArrival(TransactionData.GetPool().FindAll().Select(WaitingRow)));
        }

        /// <summary>The row of a waiting transaction. One with no recorded arrival (inserted locally, or before a restart) counts as earlier than those with one.</summary>
        private static MempoolParts.Row WaitingRow(Transaction tx) =>
            MempoolParts.RowOf(tx, SizeOf(tx), tx.Hash != null && ArrivedAtUtc.TryGetValue(tx.Hash, out var at) ? at : DateTime.MinValue);

        private static void Evict(List<Transaction> victims)
        {
            if (victims.Count > 0) ExecuteEviction(TransactionData.GetPool(), victims);
        }

        /// <summary>
        /// When the payment a reserve's CallBack() names settles (its pending reserve row's ConfirmTimestamp), after which the
        /// CallBack() can no longer be valid; long.MinValue when the payment is no longer pending (it settled, or was called back
        /// or recovered), long.MaxValue while it is from Globals.SignedReserveWaitHeight, where no clock settles it; null for any other
        /// transaction, or one validation refuses for want of such a row.
        /// </summary>
        internal static long? CallBackDeadline(Transaction tx)
        {
            if (tx?.TransactionType != TransactionType.RESERVE || string.IsNullOrEmpty(tx.Data)) return null;
            string? hash;
            try
            {
                var data = ConsensusData.ParseObjectNoDates(tx.Data);
                if (data["Function"]?.Type != Newtonsoft.Json.Linq.JTokenType.String || (string?)data["Function"] != "CallBack()") return null;
                hash = data["Hash"]?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)data["Hash"] : null;
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or InvalidCastException or FormatException or InvalidOperationException)
            {
                return null; // validation refuses Data it cannot read: no deadline here
            }
            return string.IsNullOrEmpty(hash) ? null : CallBackDeadlineOf(hash);
        }

        /// <summary>
        /// Whether <paramref name="tx"/> can no longer be valid by its own deadline at <paramref name="now"/>: a reserve's Recover()
        /// whose recovery signature is past its ten minutes, or a CallBack() of a payment that has settled. The pool's upkeep
        /// removes such a row (StartupService.ClearStaleMempool and <see cref="CleanupMempool"/>).
        /// </summary>
        internal static bool PastItsDeadline(Transaction tx, long now) =>
            (VerifiedXCore.Services.SameBlockDebitGuard.IsReserveRecover(tx) && VerifiedXCore.Services.SameBlockDebitGuard.RecoverSignatureTime(tx) is { } signed && now - 600 > signed)
            || CallBackDeadline(tx) is { } settles && settles <= now;

        /// <summary>When the reserve payment <paramref name="paymentHash"/> settles (<see cref="CallBackDeadline"/>), read from its row.</summary>
        internal static long? CallBackDeadlineOf(string paymentHash)
        {
            var row = ReserveTransactions.GetTransactions(paymentHash);
            if (row == null) return null;
            // A payment no longer pending (settled, called back or recovered) can no longer be called back: its time has passed.
            if (row.ReserveTransactionStatus != ReserveTransactionStatus.Pending) return long.MinValue;
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            if (Services.ReserveSettlement.PastCallBack(row, next)) return long.MinValue;
            return next >= Globals.SignedReserveWaitHeight ? long.MaxValue : row.ConfirmTimestamp;
        }

        /// <summary>Serialises admissions, so a capacity decision and the insert it allows cannot interleave with another.</summary>
        internal static readonly object AdmitLock = new();

        /// <summary>
        /// Why <paramref name="tx"/> would take its sender past a per-sender limit on waiting transactions, or null. Asked
        /// under <see cref="AdmitLock"/> right before the insert, so submissions arriving together cannot all pass it.
        /// </summary>
        internal static string? SenderLimitRefusal(Transaction tx, LiteDB.ILiteCollection<Transaction>? pool = null) =>
            SenderWaitingLimit.Refusal(tx, pool ?? TransactionData.GetPool()) ?? KindLimitRefusal(tx);

        internal static string? KindLimitRefusal(Transaction tx)
        {
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK
                && TransactionData.BridgeLocksAhead(tx) >= VerifiedXCore.Services.TransactionValidatorService.MaxPendingBridgeLocksPerSender)
                return $"This address already has {VerifiedXCore.Services.TransactionValidatorService.MaxPendingBridgeLocksPerSender} bridge locks waiting to be mined. Send more once they are in a block.";
            if (IsFeeFreeValidatorLifecycle(tx))
            {
                var exit = tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT;
                if (CalculateTransactionSize(tx) > MaxValidatorLifecycleBytes)
                    return $"A validator {(exit ? "exit" : "registration or heartbeat")} is at most {MaxValidatorLifecycleBytes} bytes.";
                if (ValidatorLifecyclePending(tx))
                    return exit ? "This validator already has an exit waiting to be mined."
                        : "This validator already has a registration or heartbeat waiting to be mined.";
            }
            if (VerifiedXCore.Bitcoin.Services.VBTCService.PaddedTransferRefusal(tx) is { } padded)
                return padded;
            if (VbtcTransfersAhead(tx) >= MaxPendingVbtcTransfersPerSender)
                return $"This address already has {MaxPendingVbtcTransfersPerSender} vBTC transfers waiting to be mined. Send more once they are in a block.";
            if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.UnreadableAllocationsRefusal(tx) is { } unreadable)
                return unreadable;
            if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal(tx) is { } namesLocks)
                return namesLocks;
            if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.FirstCopyRefusal(tx) is { } copy)
                return copy;
            if (EvidencePendingRefusal(tx) is { } evidence)
                return evidence;
            if (VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.CancellationRefusal(tx) is { } signedFor)
                return signedFor;
            return VerifiedXCore.Services.TransactionRatingService.SecondCallBackRefusal(tx);
        }

        /// <summary>
        /// The most vBTC transfers one sender has waiting in the mempool, as for plain transfers (TransactionRatingService
        /// rates a sender's transfer F past 50 waiting). Every check of a sender's transfer, at admission and for each one a
        /// producer takes, reads the sender's waiting transfers whole, so what one check reads stays bounded. Node-local.
        /// </summary>
        internal const int MaxPendingVbtcTransfersPerSender = 50;

        /// <summary>
        /// The vBTC transfers from <paramref name="tx"/>'s sender already waiting in the mempool (not counting <paramref name="tx"/>).
        /// At the limit, those it no longer holds enough for are not counted.
        /// </summary>
        internal static int VbtcTransfersAhead(Transaction tx)
        {
            if (tx.TransactionType != TransactionType.VBTC_V2_TRANSFER || string.IsNullOrEmpty(tx.FromAddress)) return 0;
            var pool = TransactionData.GetPool();
            if (pool == null) return 0;
            var ahead = TransactionData.WaitingRows(pool, x => x.FromAddress == tx.FromAddress && x.TransactionType == TransactionType.VBTC_V2_TRANSFER)
                .Where(x => x.FromAddress == tx.FromAddress && x.TransactionType == TransactionType.VBTC_V2_TRANSFER && x.Hash != tx.Hash).ToList();
            return ahead.Count < MaxPendingVbtcTransfersPerSender ? ahead.Count : VerifiedXCore.Services.SameBlockDebitGuard.StillCovered(ahead, pool).Count;
        }

        /// <summary>
        /// Evidence waiting in the mempool: one per offence, and at most <see cref="VerifiedXCore.Services.SlashingEvidence.MaxRowsPerSigner"/>
        /// per signer (no more can be recorded against one while evidence burns nothing). A second evidence for an offence
        /// already waiting is refused, never swapped in: every valid evidence of one offence records the same row, so none is
        /// better than the one waiting, and if that one is dropped the watchers send theirs again. Fee-free evidence therefore
        /// takes pool room only for offences that are real (the full check ran first) and not yet recorded. A waiting evidence
        /// whose nonce is below its sender's (another of the sender's transactions took that nonce) is stale: it is dropped
        /// here and holds neither the offence nor a place under the cap (<see cref="DropStaleEvidence"/>). Node-local.
        /// </summary>
        internal static string? EvidencePendingRefusal(Transaction tx)
        {
            if (tx.TransactionType != TransactionType.VALIDATOR_EVIDENCE) return null;
            var pending = VerifiedXCore.Services.SlashingEvidence.PendingOf(tx);
            if (pending == null) return "The evidence names no offence that can be read.";
            var pool = TransactionData.GetPool();
            if (pool == null) return null;
            var waiting = DropStaleEvidence(pool, pool.Find(x => x.TransactionType == TransactionType.VALIDATOR_EVIDENCE)
                    .Where(x => x.TransactionType == TransactionType.VALIDATOR_EVIDENCE && x.Hash != tx.Hash).ToList())
                .Select(VerifiedXCore.Services.SlashingEvidence.PendingOf).Where(p => p != null).ToList();
            if (waiting.Any(p => string.Equals(p!.Key, pending.Key, StringComparison.OrdinalIgnoreCase)))
                return "Evidence of this offence is already waiting to be mined.";
            if (waiting.Count(p => string.Equals(p!.Signer, pending.Signer, StringComparison.Ordinal)) >= VerifiedXCore.Services.SlashingEvidence.MaxRowsPerSigner)
                return $"{VerifiedXCore.Services.SlashingEvidence.MaxRowsPerSigner} pieces of evidence against {pending.Signer} are already waiting to be mined.";
            return null;
        }

        /// <summary>
        /// Drops from the pool each evidence of <paramref name="waiting"/> whose nonce is below its sender's state nonce, and
        /// returns the rest. Such an evidence can never be its sender's next transaction (another took the nonce: a fee-paying
        /// one sent beside it, or the sender's own), so it would otherwise hold its offence's place and its sender's pending
        /// transactions until the pool's age rule removed it, an hour later. Every node that holds the pair sends it again.
        /// Node-local.
        /// </summary>
        internal static List<Transaction> DropStaleEvidence(LiteDB.ILiteCollection<Transaction> pool, IEnumerable<Transaction> waiting)
        {
            var live = new List<Transaction>();
            foreach (var w in waiting)
            {
                if (w.TransactionType != TransactionType.VALIDATOR_EVIDENCE || w.Nonce >= (StateData.GetSpecificAccountStateTrei(w.FromAddress)?.Nonce ?? 0))
                {
                    live.Add(w);
                    continue;
                }
                pool.DeleteManySafe(x => x.Hash == w.Hash);
                Data.CandidateFacts.Forget(w.Hash);
                LogUtility.Log($"Evidence {w.Hash} from {w.FromAddress} is stale (nonce {w.Nonce} is below its sender's): dropped from the pool.", "MempoolEvictionUtility.DropStaleEvidence()");
            }
            return live;
        }

        /// <summary>
        /// The largest validator registration, heartbeat or exit the mempool takes, serialised as it is measured for the
        /// pool. An honest heartbeat (two IP addresses, the FROST and Base keys, a signature) is under 2 KB, and a
        /// registration or an exit carries less; the fee is zero, so any larger is room in the pool taken for free. A
        /// node-local rule: what a block may hold is unchanged.
        /// </summary>
        internal const long MaxValidatorLifecycleBytes = 4096;

        /// <summary>The validator registration, heartbeat and exit: fee-free, and one per sender is all that can be mined
        /// (a block takes one registration or heartbeat per sender, and a validator that has exited cannot exit again).</summary>
        internal static bool IsFeeFreeValidatorLifecycle(Transaction tx) =>
            (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT || tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER
                || tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT)
            && tx.Fee == 0M;

        /// <summary>
        /// Whether another transaction of <paramref name="tx"/>'s kind from its sender is already in the mempool: for a
        /// registration or heartbeat, another registration or heartbeat (a block takes one per sender,
        /// TransactionData.ProcessTxPool); for an exit, another exit (once one is mined the rest are refused). A second one
        /// would only wait, taking room for free. An exit is not held out by a waiting registration or heartbeat, nor they
        /// by it. A waiting exit whose nonce is below its sender's can never be mined (another of the sender's transactions
        /// took that nonce): it is dropped here and does not count, so it cannot hold out the exit that can.
        /// </summary>
        private static bool ValidatorLifecyclePending(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx.FromAddress)) return false;
            var pool = TransactionData.GetPool();
            if (pool == null) return false;
            var others = TransactionData.WaitingRows(pool, x => x.FromAddress == tx.FromAddress).Where(x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash).ToList();
            if (tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_EXIT)
                return others.Any(x => x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT || x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER);

            var nonce = StateData.GetSpecificAccountStateTrei(tx.FromAddress)?.Nonce ?? 0;
            var pending = false;
            foreach (var w in others.Where(x => x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT))
            {
                if (w.Nonce >= nonce)
                {
                    pending = true;
                    continue;
                }
                pool.DeleteManySafe(x => x.Hash == w.Hash);
                Data.CandidateFacts.Forget(w.Hash);
                LogUtility.Log($"Validator exit {w.Hash} from {w.FromAddress} is stale (nonce {w.Nonce} is below its sender's): dropped from the pool.", "MempoolEvictionUtility.ValidatorLifecyclePending()");
            }
            return pending;
        }

        /// <summary>
        /// Applies the admission bounds and, if they admit, inserts <paramref name="tx"/> into <paramref name="mempool"/> in
        /// the same locked section, then counts its bytes and evicts what was planned to make room for it. Concurrent admissions therefore
        /// cannot together pass the entry or byte cap, and nothing is counted for a transaction that was not inserted.
        /// </summary>
        public static bool TryAdmitAndInsert(Transaction tx, LiteDB.ILiteCollection<Transaction> mempool) =>
            TryAdmitAndInsert(tx, mempool, out _);

        /// <param name="reason">Why the transaction was not admitted; empty when it was.</param>
        public static bool TryAdmitAndInsert(Transaction tx, LiteDB.ILiteCollection<Transaction> mempool, out string reason) =>
            // What the producer reads of its text, read before the lock: a dense row holds up no other admission meanwhile.
            TryAdmitAndInsert(tx, mempool, out reason, FactsToKeep(tx));

        /// <summary>The facts of <paramref name="tx"/> to keep once it is taken (none when the node holds them): read before <see cref="AdmitLock"/> is taken.</summary>
        internal static Data.CandidateFacts? FactsToKeep(Transaction tx) => Data.CandidateFacts.Holds(tx?.Hash) ? null : Data.CandidateFacts.ReadAhead(tx!);

        // Both peer and local admission can displace a waiting send. Recheck under the
        // admission lock using the pool clock, even while blocks are being downloaded.
        internal static bool RecoveryPastDeadline(Transaction tx, Data.CandidateFacts? facts) =>
            tx.TransactionType == TransactionType.RESERVE &&
            (facts ?? Data.CandidateFacts.Known(tx))?.Clock is { IsRecover: true, RecoverSignedAt: long signedAt } &&
            VerifiedXCore.Services.ClockRules.RecoverExpired(signedAt, null, forPool: true);

        /// <param name="facts">Its facts, read before the lock (<see cref="FactsToKeep"/>) by a caller that holds it.</param>
        internal static bool TryAdmitAndInsert(Transaction tx, LiteDB.ILiteCollection<Transaction> mempool, out string reason, Data.CandidateFacts? facts)
        {
            VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.LookBeforeAdmission(tx);
            lock (AdmitLock)
            {
                // Two deliveries of one transaction can both pass a caller's "not pooled" check before either inserts. The
                // second is the same transaction (same hash and signature): it is already admitted, and a refusal here made
                // that caller's cleanup delete the first copy. A pooled copy with another signature is refused.
                var pooled = string.IsNullOrEmpty(tx.Hash) ? null : mempool.FindOne(x => x.Hash == tx.Hash);
                if (pooled != null)
                {
                    var same = string.Equals(pooled.Hash, tx.Hash, StringComparison.Ordinal) // the lookup ignores case
                        && string.Equals(pooled.Signature, tx.Signature, StringComparison.Ordinal);
                    reason = same ? "" : "A different transaction with this hash is in the mempool.";
                    if (same) VerifiedXCore.Trillium.ContractAdmissionReads.NotePooled(tx);
                    return same;
                }

                if (SenderLimitRefusal(tx, mempool) is { } overLimit)
                {
                    reason = overLimit;
                    return false;
                }

                // The fee floor first: it reads nothing, and a transaction it refuses costs no read of the pool below.
                var fee = ValidateMinimumFee(tx);
                if (!fee.isValid)
                {
                    reason = fee.reason;
                    return false;
                }

                if (RecoveryPastDeadline(tx, facts))
                {
                    reason = "Recover request has expired.";
                    return false;
                }

                // Asked again here, under the lock GiveWayToRecover runs under: a transaction checked before its reserve's
                // Recover() came in must not enter beside it.
                if (WaitingRecoverRefusal(tx, mempool) is { } recovering)
                {
                    reason = recovering;
                    return false;
                }

                // A waiting Recover() this one outranks makes room for it: it stays until this one is in, then goes.
                var plan = PlanAdmission(tx, OutrankedWaitingRecovers(tx, mempool), facts: facts);
                reason = plan.reason;
                if (!plan.admit)
                    return false;
                if (VerifiedXCore.Privacy.MempoolNullifierTracker.ClaimForPool(tx) is { } spent)
                {
                    reason = spent;
                    return false;
                }
                // The row's id is its arrival here, which a producer orders registrations by: an id the transaction
                // already carries is not kept, and the insert makes a new one.
                tx.Id = LiteDB.ObjectId.Empty;
                // Inserted before anything is evicted for it: an insert that fails leaves the pool as it was.
                if (mempool.InsertSafe(tx) == null)
                {
                    reason = "The mempool insert failed.";
                    return false;
                }
                OnceItWaits(tx,
                    () => NoteInserted(tx, facts),
                    () => VerifiedXCore.Services.SeatRollCallService.NoteArrived(tx),
                    () => VerifiedXCore.Trillium.ContractAdmissionReads.NotePooled(tx),
                    () => VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.DropCopiesReplacedBy(tx),
                    () => Evict(plan.victims),
                    () => KeepInStep(new[] { tx }, plan.victims),
                    () => VerifiedXCore.Services.ReserveCallsLeftOut.Arrived(tx, mempool), // before what it takes the place of is gone
                    () => GiveWayToRecover(tx, mempool),
                    () => GiveWayToCallBack(tx, mempool));
                return true;
            }
        }

        /// <summary>Tests only: runs before the pool is read for what gives way to a Recover() just put in it.</summary>
        internal static Action? BeforeGivingWayForTests;

        /// <summary>
        /// What is done once <paramref name="tx"/> is in the pool. It waits and is sent out whatever fails here, so a fault in this
        /// node's own store is logged and each other step still runs: thrown on, the caller was told that it had not been sent.
        /// </summary>
        internal static void OnceItWaits(Transaction tx, params Action[] steps)
        {
            foreach (var step in steps)
                try { step(); }
                catch (Exception ex) { ErrorLogUtility.LogError($"{tx.Hash} waits in the mempool. What follows its insert failed: {ex.Message}", "MempoolEvictionUtility.OnceItWaits()"); }
        }

        /// <summary>
        /// Admits several plain transfers of one sender that are to be mined all or not at all, as <see cref="TryAdmitAndInsert(Transaction, LiteDB.ILiteCollection{Transaction}, out string)"/>
        /// admits one: each within its bounds with the others counted in, or none. They are written in one step: whoever reads the pool (a
        /// producer takes its next block's transactions from it without <see cref="AdmitLock"/>) sees all of them or none, and never one
        /// that is refused with the rest. One that is in the pool already stays there.
        /// </summary>
        /// <param name="reason">Why they were not admitted; empty when they were.</param>
        internal static bool TryAdmitTransfersTogether(IReadOnlyList<Transaction> transfers, LiteDB.ILiteCollection<Transaction> mempool, out string reason)
        {
            reason = "";
            if (transfers.Any(tx => tx.TransactionType != TransactionType.TX || !string.Equals(tx.FromAddress, transfers[0].FromAddress, StringComparison.Ordinal)))
            {
                reason = "Only plain transfers of one sender are admitted together.";
                return false;
            }
            var factsOf = transfers.Where(t => !Data.CandidateFacts.Holds(t.Hash)).ToDictionary(t => t, t => Data.CandidateFacts.ReadAhead(t), ReferenceEqualityComparer.Instance);
            lock (AdmitLock)
            {
                var entering = new List<Transaction>();
                foreach (var tx in transfers)
                {
                    if (mempool.FindOne(x => x.Hash == tx.Hash) is { } pooled)
                    {
                        if (string.Equals(pooled.Hash, tx.Hash, StringComparison.Ordinal) && string.Equals(pooled.Signature, tx.Signature, StringComparison.Ordinal)) continue;
                        reason = "A different transaction with this hash is in the mempool.";
                        return false;
                    }
                    var fee = ValidateMinimumFee(tx);
                    if ((KindLimitRefusal(tx) ?? (fee.isValid ? null : fee.reason) ?? WaitingRecoverRefusal(tx, mempool)) is { } refusal)
                    {
                        reason = refusal;
                        return false;
                    }
                    entering.Add(tx);
                }
                if (entering.Count == 0) return true;
                if (SenderWaitingLimit.Refusal(entering[0], mempool, entering) is { } full)
                {
                    reason = full;
                    return false;
                }

                var plan = PlanAdmission(entering[^1], beside: entering.SkipLast(1).ToList(), facts: factsOf.GetValueOrDefault(entering[^1]));
                reason = plan.reason;
                if (!plan.admit) return false;
                foreach (var tx in entering) tx.Id = LiteDB.ObjectId.Empty;
                if (mempool.InsertSafe(entering) != entering.Count)
                {
                    reason = "The mempool insert failed.";
                    return false;
                }
                foreach (var tx in entering)
                    OnceItWaits(tx, () => NoteInserted(tx, factsOf.GetValueOrDefault(tx)), () => VerifiedXCore.Trillium.ContractAdmissionReads.NotePooled(tx));
                OnceItWaits(entering[^1], () => Evict(plan.victims), () => KeepInStep(entering, plan.victims));
                return true;
            }
        }

        /// <summary>
        /// The reserves with a Recover() waiting in the pool, by address, with those Recover()s' hashes: the admission lock asks
        /// it instead of reading a reserve's waiting transactions. An entry is added when a Recover() is put in the pool, and
        /// checked against the pool (by hash) and dropped once its Recover() has left. Read from the pool once for each pool
        /// (a node's own at start). Node-local.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentDictionary<string, byte>> WaitingRecovers = new(StringComparer.Ordinal);
        private static object? _waitingRecoversOf;

        /// <summary>How many pool lookups the Recover() checks under the admission lock have made (for tests).</summary>
        internal static int RecoverCheckLookups;

        private static void SeedWaitingRecovers(LiteDB.ILiteCollection<Transaction> mempool)
        {
            if (ReferenceEquals(_waitingRecoversOf, DbContext.DB_Mempool)) return;
            WaitingRecovers.Clear();
            foreach (var row in TransactionData.WaitingRows(mempool, x => x.TransactionType == TransactionType.RESERVE))
                if (VerifiedXCore.Services.SameBlockDebitGuard.WaitingReserveCalls.Of(row, mempool).Contains("Recover()"))
                    NoteRecover(row.WithoutData());
            _waitingRecoversOf = DbContext.DB_Mempool;
        }

        private static void NoteRecover(Transaction tx) =>
            WaitingRecovers.GetOrAdd(tx.FromAddress, _ => new(StringComparer.Ordinal))[tx.Hash] = 0;

        /// <summary>The hash of a Recover() of <paramref name="address"/> still in <paramref name="mempool"/>, other than <paramref name="except"/>, or null.</summary>
        private static string? WaitingRecoverOf(string address, string? except, LiteDB.ILiteCollection<Transaction> mempool, List<string>? skip = null)
        {
            SeedWaitingRecovers(mempool);
            if (!WaitingRecovers.TryGetValue(address, out var hashes)) return null;
            foreach (var hash in hashes.Keys)
            {
                if (hash == except || (skip != null && skip.Contains(hash))) continue;
                System.Threading.Interlocked.Increment(ref RecoverCheckLookups);
                if (mempool.Exists(x => x.Hash == hash)) return hash;
                hashes.TryRemove(hash, out _);
            }
            if (hashes.IsEmpty) WaitingRecovers.TryRemove(new KeyValuePair<string, System.Collections.Concurrent.ConcurrentDictionary<string, byte>>(address, hashes));
            return null;
        }

        /// <summary>
        /// Why <paramref name="tx"/>, another transaction of a reserve, may not join its reserve's Recover() already waiting in
        /// <paramref name="mempool"/>, or null. A block carries a Recover() as its reserve's only transaction. Asked under
        /// <see cref="AdmitLock"/> right before the insert, from <see cref="WaitingRecovers"/>: no waiting transaction is read.
        /// A CallBack() may join it, as it may stay beside one that comes after it (<see cref="GiveWayToRecover"/>): kept out until the Recover() has lapsed, it would be missing in the next block.
        /// </summary>
        internal static string? WaitingRecoverRefusal(Transaction tx, LiteDB.ILiteCollection<Transaction> mempool)
        {
            if (string.IsNullOrEmpty(tx.FromAddress) || MempoolSizeUtility.ReserveCallOf(tx) == "CallBack()")
                return null;
            if (!VerifiedXCore.Services.SameBlockDebitGuard.IsReserveRecover(tx))
                // One past its time is mined no more, and keeps nothing out.
                return WaitingRecoverHashes(tx.FromAddress, tx.Hash, mempool)
                    .FirstOrDefault(hash => !VerifiedXCore.Services.SameBlockDebitGuard.IsPastRecover(hash, () => mempool.FindOne(x => x.Hash == hash))) is { } waiting
                    ? $"{tx.FromAddress} has Recover() {waiting} waiting; no other transaction of it may join it."
                    : null;
            // A Recover() beside a waiting one of its reserve: it takes the waiting one's place only when it outranks it
            // (SameBlockDebitGuard.ReplacesWaitingRecover); otherwise it is refused, as at the receipt check.
            foreach (var hash in WaitingRecoverHashes(tx.FromAddress, tx.Hash, mempool))
            {
                System.Threading.Interlocked.Increment(ref RecoverCheckLookups);
                if (mempool.FindOne(x => x.Hash == hash) is { } waiting && !VerifiedXCore.Services.SameBlockDebitGuard.ReplacesWaitingRecover(tx, waiting))
                    return $"{tx.FromAddress} has Recover() {hash} waiting, signed no earlier and still valid; a second one may not join it.";
            }
            return null;
        }

        /// <summary>The waiting Recover()s of <paramref name="tx"/>'s reserve that it outranks (SameBlockDebitGuard.ReplacesWaitingRecover); none unless <paramref name="tx"/> is a Recover().</summary>
        private static List<Transaction> OutrankedWaitingRecovers(Transaction tx, LiteDB.ILiteCollection<Transaction> mempool)
        {
            if (string.IsNullOrEmpty(tx.FromAddress) || !VerifiedXCore.Services.SameBlockDebitGuard.IsReserveRecover(tx))
                return new List<Transaction>();
            return WaitingRecoverHashes(tx.FromAddress, tx.Hash, mempool)
                .Select(hash => mempool.FindOne(x => x.Hash == hash))
                .Where(waiting => waiting != null && VerifiedXCore.Services.SameBlockDebitGuard.ReplacesWaitingRecover(tx, waiting))
                .Select(waiting => waiting!)
                .ToList();
        }

        /// <summary>The hashes of <paramref name="address"/>'s Recover()s still in <paramref name="mempool"/>, other than <paramref name="except"/>.</summary>
        private static List<string> WaitingRecoverHashes(string address, string? except, LiteDB.ILiteCollection<Transaction> mempool)
        {
            var found = new List<string>();
            while (WaitingRecoverOf(address, except, mempool, found) is { } hash)
                found.Add(hash);
            return found;
        }

        /// <summary>
        /// When <paramref name="tx"/>, just put in <paramref name="mempool"/>, is a reserve's Recover(): notes it in
        /// <see cref="WaitingRecovers"/> and removes its reserve's other waiting transactions that are not reserve transactions
        /// (its sends), and a waiting Recover() of the reserve it outranks (SameBlockDebitGuard.ReplacesWaitingRecover). A
        /// block carries a Recover() as its reserve's only transaction, so one of them waiting kept the Recover()
        /// out of the pool and of every block, and none of them is valid once it is applied. The reserve's own reserve
        /// transactions (a CallBack(), a Register(), another Recover()) are not removed: a CallBack() stays beside it, and a
        /// block takes the Recover() first (DropSameBlockOverspends); another Recover() it does not outrank refuses it at
        /// admission. Every caller
        /// has verified the Recover() (its reserve's key and its recovery key), so only those holding both remove anything, and
        /// only their reserve's sends. Node-local. Called under <see cref="AdmitLock"/>.
        /// </summary>
        internal static void GiveWayToRecover(Transaction tx, LiteDB.ILiteCollection<Transaction> mempool)
        {
            if (string.IsNullOrEmpty(tx.FromAddress) || !VerifiedXCore.Services.SameBlockDebitGuard.IsReserveRecover(tx))
                return;
            BeforeGivingWayForTests?.Invoke();
            SeedWaitingRecovers(mempool);
            // A waiting Recover() of the reserve it outranks (one signed earlier, or one past its time) goes too.
            var outranked = OutrankedWaitingRecovers(tx, mempool);
            NoteRecover(tx);
            // Read without their Data: what goes is told by its type alone.
            var replaced = TransactionData.WaitingRows(mempool, x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash && x.TransactionType != TransactionType.RESERVE)
                .Where(x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash && x.TransactionType != TransactionType.RESERVE)
                .Select(x => x.WithoutData())
                .Concat(outranked)
                .ToList();
            if (replaced.Count == 0)
                return;
            ExecuteEviction(mempool, replaced);
            LogUtility.Log($"Recover() {tx.Hash} of {tx.FromAddress} takes the place of its {replaced.Count} other waiting transactions.", "MempoolEvictionUtility.GiveWayToRecover()");
        }

        /// <summary>Removes the CallBack()s whose place <paramref name="tx"/>, just put in <paramref name="mempool"/>, took (TransactionRatingService.OthersCallingBack): one of a payment waits. Called under <see cref="AdmitLock"/>.</summary>
        internal static void GiveWayToCallBack(Transaction tx, LiteDB.ILiteCollection<Transaction> mempool)
        {
            if (MempoolSizeUtility.ReserveCallOf(tx) != "CallBack()") return;
            if (VerifiedXCore.Services.TransactionRatingService.OthersCallingBack(tx, mempool) is { Count: > 0 } replaced)
                ExecuteEviction(mempool, replaced);
        }

        /// <summary>
        /// Takes a transaction deleted from the pool outside admission's own evictions (the producer's and the upkeep's) off the
        /// byte total, once: by the size the total counted it at (every counted row is measured into SizeByHash), so a second
        /// removal of the same row, by the other path, takes nothing more off.
        /// </summary>
        internal static void NoteRemoved(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx.Hash)) return;
            ArrivedAtUtc.TryRemove(tx.Hash, out _);
            Data.CandidateFacts.Forget(tx.Hash);
            // Under the lock a recount holds: a recount between taking the size entry and taking the size off would leave the
            // row out of the new total, and the subtraction would then take it off a second time.
            lock (AdmissionStatsLock)
            {
                if (SizeByHash.TryRemove(tx.Hash, out var size))
                {
                    NoteRemovedForTests?.Invoke();
                    _cachedSizeBytes = Math.Max(0, _cachedSizeBytes - size);
                }
            }
        }

        /// <summary>
        /// Those that left the pool by another way than <see cref="NoteRemoved"/> (a block took them, for one), whose bytes are still in the
        /// total: taken off it before it is next asked. Noted here and not taken off at once, since a recount holds the total's lock while it
        /// reads the whole pool, and a block does not wait for that. Only those the total counts, each once, so never more than the pool had,
        /// and those that leave during a recount, which may have read them and not measured them yet.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> LeftUncounted = new(StringComparer.Ordinal);

        private static volatile bool _recounting;

        /// <summary>Notes that the transaction with <paramref name="hash"/> was removed from the pool. Waits for no lock.</summary>
        internal static void NoteLeft(string? hash)
        {
            // The recount is asked about first: once it is over, every row it counted has its size.
            if (!string.IsNullOrEmpty(hash) && (_recounting || SizeByHash.ContainsKey(hash))) LeftUncounted[hash] = 0;
        }

        /// <summary>Tests only: runs in a recount once it has read the pool, before it measures what it read.</summary>
        internal static Action? RecountReadForTests;

        /// <summary>Takes the bytes of those that left (<see cref="NoteLeft"/>) off the total. Under <see cref="AdmissionStatsLock"/>.</summary>
        private static void TakeOffThoseThatLeft()
        {
            foreach (var hash in LeftUncounted.Keys)
                if (LeftUncounted.TryRemove(hash, out _) && SizeByHash.TryRemove(hash, out var size))
                    _cachedSizeBytes = Math.Max(0, _cachedSizeBytes - size);
        }

        /// <summary>Test seam: runs in NoteRemoved between taking a row's size entry and taking its size off the total.</summary>
        internal static Action? NoteRemovedForTests;

        /// <summary>
        /// The latest arrival of each sender in the pool, numbered: a transaction judged beside its sender's waiting ones is put in
        /// the pool only when none of its sender's came in since it was judged (<see cref="CameInSince"/>), and no waiting transaction
        /// is read to know it. Every insert into the pool notes its own, after it and under <see cref="AdmitLock"/>. Node-local.
        /// </summary>
        private static readonly Dictionary<string, long> LatestArrivals = new(StringComparer.Ordinal);
        private static long _arrivals;
        private static long _arrivalsForgotten;

        /// <summary>To be read before a transaction is judged, for <see cref="CameInSince"/>.</summary>
        internal static long ArrivalMark => Interlocked.Read(ref _arrivals);

        /// <summary>Whether a transaction of the sender of <paramref name="tx"/> was put in the pool after <paramref name="mark"/> was read; never for one whose sender is a name that others share (the shielded pool's).</summary>
        internal static bool CameInSince(Transaction tx, long mark)
        {
            if (VerifiedXCore.Services.LedgerIntegrityRules.ProposalCutSender(tx) is not { } sender) return false;
            lock (AdmitLock)
                return mark < _arrivalsForgotten || (LatestArrivals.TryGetValue(sender, out var latest) && latest > mark);
        }

        internal static void NoteArrival(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx.FromAddress)) return;
            lock (AdmitLock)
            {
                var number = Interlocked.Increment(ref _arrivals);
                if (LatestArrivals.Count >= Globals.MaxMempoolEntries && !LatestArrivals.ContainsKey(tx.FromAddress))
                {
                    LatestArrivals.Clear();
                    _arrivalsForgotten = number; // what is being judged now is judged once more
                }
                LatestArrivals[tx.FromAddress] = number;
            }
        }

        /// <summary>Counts a transaction just inserted into the mempool toward the byte total and records when it arrived.</summary>
        public static void NoteInserted(Transaction tx) => NoteInserted(tx, null);

        /// <summary>As <see cref="NoteInserted(Transaction)"/>, keeping the facts admission read before it took its lock (null: read them now).</summary>
        internal static void NoteInserted(Transaction tx, Data.CandidateFacts? readAhead)
        {
            NoteArrival(tx);
            CountBytes(tx);
            if (!string.IsNullOrEmpty(tx.Hash))
                ArrivedAtUtc[tx.Hash] = DateTime.UtcNow;
            Data.CandidateFacts.Keep(tx, readAhead); // what the producer reads of its text, read once, with what the pool's passes ask of it
            VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.ReadAhead(tx); // and what the look-ups for copies ask of it
        }

        /// <summary>Counts a transaction just put in the pool toward its byte total, whoever sent it: what takes it out takes its bytes off again.</summary>
        internal static void CountBytes(Transaction tx)
        {
            lock (AdmissionStatsLock)
            {
                TakeOffThoseThatLeft(); // it may be one of them, back again
                _cachedSizeBytes += SizeOf(tx);
            }
        }

        private static readonly object AdmissionStatsLock = new();
        private static long _cachedSizeBytes;
        private static DateTime _cachedSizeAtUtc = DateTime.MinValue;

        /// <summary>Serialized size per pooled hash, so a refresh does not re-serialize rows it has already measured.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> SizeByHash = new();

        /// <summary>
        /// When this node admitted each hash. Of transactions that differ in nothing else <see cref="MempoolParts"/> goes by, the latest
        /// to arrive here makes room first, not by the sender-chosen Timestamp, which a sender could backdate to look as if it had been
        /// waiting longest.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> ArrivedAtUtc = new();

        /// <summary>How long the pool's byte total is reused between full recounts; the entry count is always exact.</summary>
        internal static TimeSpan AdmissionSizeCacheTtl = TimeSpan.FromSeconds(2);

        private static long SizeOf(Transaction tx) =>
            string.IsNullOrEmpty(tx.Hash) ? CalculateTransactionSize(tx) : SizeByHash.GetOrAdd(tx.Hash, _ => CalculateTransactionSize(tx));

        /// <summary>
        /// The pool's entry count and byte size for an admission decision. The count is read from the index. The byte
        /// total is recounted at most every <see cref="AdmissionSizeCacheTtl"/>; in between, what enters the
        /// pool is added to it and what leaves is taken off, so it never reads lower than what this check let in.
        /// </summary>
        public static (int count, long sizeBytes) GetAdmissionStats()
        {
            var mempool = TransactionData.GetPool();
            var count = mempool.Count();
            lock (AdmissionStatsLock)
            {
                if (DateTime.UtcNow - _cachedSizeAtUtc >= AdmissionSizeCacheTtl)
                {
                    _recounting = true;
                    try
                    {
                        var rows = mempool.FindAll().ToList();
                        RecountReadForTests?.Invoke();
                        var live = new HashSet<string>(rows.Where(t => t.Hash != null).Select(t => t.Hash), StringComparer.Ordinal);
                        foreach (var gone in SizeByHash.Keys.Where(h => !live.Contains(h)).ToList())
                            SizeByHash.TryRemove(gone, out _);
                        foreach (var gone in ArrivedAtUtc.Keys.Where(h => !live.Contains(h)).ToList())
                            ArrivedAtUtc.TryRemove(gone, out _);
                        Data.CandidateFacts.KeepOnly(live);
                        _cachedSizeBytes = rows.Sum(SizeOf);
                        _cachedSizeAtUtc = DateTime.UtcNow;
                    }
                    finally { _recounting = false; }
                }
                TakeOffThoseThatLeft(); // after a recount too: those that left while it read the pool
                return (count, _cachedSizeBytes);
            }
        }

        internal static void RecordArrivalForTests(string hash, DateTime atUtc) => ArrivedAtUtc[hash] = atUtc;

        internal static void InvalidateAdmissionStats()
        {
            lock (AdmissionStatsLock)
            {
                _cachedSizeAtUtc = DateTime.MinValue;
                _kept = null;
            }
        }

        /// <summary>
        /// Calculate transaction size in bytes
        /// </summary>
        public static long CalculateTransactionSize(Transaction tx)
        {
            var txJson = JsonConvert.SerializeObject(tx);
            return txJson.Length;
        }

        /// <summary>
        /// Types the per-KB floor does not apply to, because the protocol prices them another way: the fee-free types
        /// VerifyTX exempts from its minimum fee (keep the two lists in step), the types that pay a fixed VFX cost in their
        /// amount (ADNR, voting topics, DecShop), the private types (a flat fee in the payload) and the sender-less
        /// Bitcoin attestation types. Every other type pays at least <see cref="Globals.MinFeePerKB"/> per KB.
        /// </summary>
        private static readonly HashSet<TransactionType> FeeFloorExempt = new()
        {
            TransactionType.TKNZ_WD_ARB,
            TransactionType.VBTC_V2_VALIDATOR_REGISTER,
            TransactionType.VBTC_V2_VALIDATOR_EXIT,
            TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT,
            TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE,
            TransactionType.VBTC_V2_BRIDGE_UNLOCK,
            TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC,
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE,
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL,
            TransactionType.VBTC_V2_BRIDGE_BURN_REFUND,
            TransactionType.VALIDATOR_EVIDENCE,
            TransactionType.ADNR,
            TransactionType.VOTE_TOPIC,
            TransactionType.DSTR,
        };

        internal static bool PaysOwnFixedFee(TransactionType type) =>
            FeeFloorExempt.Contains(type)
            || VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(type)
            || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(type);

        /// <summary>
        /// Validate transaction meets minimum fee requirements (HAL-071 fee floor)
        /// </summary>
        public static (bool isValid, string reason) ValidateMinimumFee(Transaction tx)
        {
            // Calculate transaction size in KB
            var txSizeBytes = CalculateTransactionSize(tx);
            var txSizeKB = (decimal)txSizeBytes / 1024M;

            // Calculate minimum required fee
            var minRequiredFee = txSizeKB * Globals.MinFeePerKB;

            if (!PaysOwnFixedFee(tx.TransactionType) && tx.Fee < minRequiredFee)
                return (false, $"Transaction fee {tx.Fee} below minimum {minRequiredFee:F8} RBX");

            return (true, string.Empty);
        }

        /// <summary>
        /// Removes transactions until no more than <paramref name="targetCount"/> entries and <paramref name="targetSize"/> bytes are
        /// left (-1: no limit), each part giving what it has above its share of that (<see cref="MempoolParts"/>). Returns the hashes that were evicted.
        /// </summary>
        public static List<string> EvictLowestPriority(int targetCount = -1, long targetSize = -1) =>
            ExecuteEviction(TransactionData.GetPool(), ReadParts().Excess((targetCount < 0 ? long.MaxValue : targetCount, targetSize < 0 ? long.MaxValue : targetSize)));

        /// <summary>
        /// Removes <paramref name="victims"/> from the pool, all in one write, takes their bytes off its total and returns their hashes; none when
        /// nothing was removed. One arrival can take several hundred out: a write for each held up every other arrival for as long.
        /// </summary>
        private static List<string> ExecuteEviction(LiteDB.ILiteCollection<Transaction> mempool, List<Transaction> victims)
        {
            if (victims.Count == 0 || mempool.DeleteManySafe(DbQuery.In("Hash", victims.Select(x => new LiteDB.BsonValue(x.Hash)))) == 0)
                return new List<string>(); // none removed: none counted or reported as evicted

            long freed = 0;
            lock (AdmissionStatsLock) // with no recount under way, as in NoteRemoved: nothing is taken off twice
            {
                foreach (var tx in victims)
                    if (tx.Hash != null && SizeByHash.TryRemove(tx.Hash, out var size)) freed += size;
                _cachedSizeBytes = Math.Max(0, _cachedSizeBytes - freed);
            }
            foreach (var tx in victims)
            {
                try
                {
                    Data.CandidateFacts.Forget(tx.Hash); // its facts and its waiting mark go with it
                    TransactionData.ReleasePrivateMempoolNullifiersForTx(tx.Hash);
                    if (tx.Hash != null) ArrivedAtUtc.TryRemove(tx.Hash, out _);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Evicted transaction {tx.Hash}. What follows failed: {ex.Message}",
                        "MempoolEvictionUtility.EvictLowestPriority");
                }
            }
            LogEvicted(victims.Count, freed);

            // A reserve of this wallet among the senders: its balances worked out again, once each (TransactionData.ReconcileReserveWallet).
            TransactionData.ReconcileReserveWallets(victims.Select(x => x.FromAddress).ToList<string?>()).GetAwaiter().GetResult();
            return victims.Select(x => x.Hash).ToList();
        }

        private static int _evictedSinceLogged;
        private static long _evictedBytesSinceLogged;
        private static long _evictedLoggedAt = -60_000;

        /// <summary>Logs what made room, together and at most once a minute: in a full pool each arrival can take one out.</summary>
        private static void LogEvicted(int count, long bytes)
        {
            lock (AdmissionStatsLock)
            {
                _evictedSinceLogged += count;
                _evictedBytesSinceLogged += bytes;
                if (Environment.TickCount64 - _evictedLoggedAt < 60_000) return;
                ErrorLogUtility.LogError($"HAL-071: Evicted {_evictedSinceLogged} transactions from a full mempool since this was last logged (freed {_evictedBytesSinceLogged} bytes)",
                    "MempoolEvictionUtility.EvictLowestPriority");
                (_evictedSinceLogged, _evictedBytesSinceLogged, _evictedLoggedAt) = (0, 0, Environment.TickCount64);
            }
        }

        /// <summary>
        /// Get current mempool statistics
        /// </summary>
        public static (int count, long sizeBytes) GetMempoolStats()
        {
            var mempool = TransactionData.GetPool();
            var allTxs = mempool.FindAll().ToList();
            
            int count = allTxs.Count;
            long size = allTxs.Sum(tx => CalculateTransactionSize(tx));

            return (count, size);
        }

        /// <summary>
        /// Cleanup stale transactions and enforce global limits
        /// Should be called periodically (e.g., every 5 minutes)
        /// </summary>
        public static void CleanupMempool()
        {
            try
            {
                var mempool = TransactionData.GetPool();
                var allTxs = mempool.FindAll().ToList();

                if (allTxs.Count == 0)
                    return;

                var removedCount = 0;
                var removedSenders = new List<string?>();
                var currentTime = TimeUtil.GetTime();

                // Remove stale transactions (already handled by existing timestamp validation)
                foreach (var tx in allTxs)
                {
                    var isTxStale = TransactionData.IsTxTimestampStale(tx).GetAwaiter().GetResult() || PastItsDeadline(tx, currentTime);
                    if (isTxStale)
                    {
                        try
                        {
                            if (mempool.DeleteManySafe(x => x.Hash == tx.Hash) == 0) continue; // not this pass's: neither counted nor noted
                            NoteRemoved(tx); // off admission's byte total, with its facts
                            TransactionData.ReleasePrivateMempoolNullifiersForTx(tx.Hash);
                            removedSenders.Add(tx.FromAddress);
                            removedCount++;
                        }
                        catch { }
                    }
                }

                if (removedSenders.Count > 0) TransactionData.ReconcileReserveWallets(removedSenders).GetAwaiter().GetResult();

                // Enforce global limits
                var stats = GetMempoolStats();
                
                // If over entry limit, evict excess
                if (stats.count > Globals.MaxMempoolEntries)
                {
                    int targetCount = (int)(Globals.MaxMempoolEntries * 0.9); // Evict down to 90% capacity
                    var evicted = EvictLowestPriority(targetCount: targetCount);
                    removedCount += evicted.Count;
                }

                // If over size limit, evict excess
                if (stats.sizeBytes > Globals.MaxMempoolSizeBytes)
                {
                    long targetSize = (long)(Globals.MaxMempoolSizeBytes * 0.9); // Evict down to 90% capacity
                    var evicted = EvictLowestPriority(targetSize: targetSize);
                    removedCount += evicted.Count;
                }

                if (removedCount > 0)
                {
                    var newStats = GetMempoolStats();
                    ErrorLogUtility.LogError($"HAL-071 Mempool cleanup: Removed {removedCount} transactions. " +
                        $"Mempool now: {newStats.count} entries, {newStats.sizeBytes} bytes",
                        "MempoolEvictionUtility.CleanupMempool");
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error during mempool cleanup: {ex.Message}", 
                    "MempoolEvictionUtility.CleanupMempool");
            }
        }
    }
}
