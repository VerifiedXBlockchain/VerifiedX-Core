using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Every rule of a transaction's full check (<see cref="TransactionValidatorService.VerifyTX"/>) that reads the clock: in a
    /// block by the block's time, outside one by this node's clock. VerifyTX reads the clock through these alone
    /// (ClockRulesTests scans it), and each is listed as <see cref="Dying"/> (a transaction valid when it came fails it by
    /// waiting) or <see cref="Ripening"/> (one refused now can pass it by waiting). A block producer's precheck asks
    /// <see cref="ProducerRefusal"/>, which applies every dying rule, so a transaction that dies by the clock is never left to
    /// a full check.
    /// </summary>
    public static class ClockRules
    {
        /// <summary>The rules a transaction valid when it came can come to fail by waiting; <see cref="ProducerRefusal"/> applies each.</summary>
        public static readonly IReadOnlyList<string> Dying = new[]
        {
            nameof(TimestampStale), nameof(ReserveUnlockTimeRefusal), nameof(BtcMessageTooOld), nameof(BtcAcceptanceTooOld),
            nameof(TopicVotingEnded), nameof(CallBackClock), nameof(CallBackPassed), nameof(RecoverExpired),
        };

        /// <summary>The clock reads a transaction refused now can pass by waiting, which can kill none that was valid.</summary>
        public static readonly IReadOnlyList<string> Ripening = new[] { nameof(DecShopUpdateNow), nameof(DecShopWaitNow), nameof(TopicOwnerNow) };

        /// <summary>Outside a block: the transaction's timestamp is older than the hour it is valid for, or too far ahead (TransactionData.IsTxTimestampStale).</summary>
        public static bool TimestampStale(Transaction tx) => TransactionData.IsTxTimestampStale(tx, allowHistorical: false).GetAwaiter().GetResult();

        /// <summary>How long a reserve account's payment waits at the least: 24 hours less the three the rule has always allowed.</summary>
        internal const long ReserveWaitSeconds = 21 * 3600;

        /// <summary>Why a reserve account's transaction does not unlock late enough, by its block's time or this node's clock; null when it does.</summary>
        public static string? ReserveUnlockTimeRefusal(Transaction tx, long? blockTime)
        {
            if (tx.UnlockTime == null) return "There must be an unlock time for this transaction";
            const string tooSoon = "Unlock time does not meet 24 hour requirement.";
            // From the block's timestamp.
            if (blockTime != null) return tx.UnlockTime.Value < LedgerIntegrityRules.NowForAgeRules(blockTime) + ReserveWaitSeconds ? tooSoon : null;
            if (Globals.BlocksDownloadSlim.CurrentCount == 0 || Globals.BlocksDownloadV2Slim.CurrentCount == 0) return null;
            return tx.UnlockTime.Value < TimeUtil.GetReserveTime(-3) ? tooSoon : null;
        }

        /// <summary>A Bitcoin name creation's signed message is more than 30 minutes old.</summary>
        public static bool BtcMessageTooOld(long messageTimestamp, long? blockTime, bool blockDownloads)
        {
            if (blockTime != null) return messageTimestamp < LedgerIntegrityRules.NowForAgeRules(blockTime) - 30 * 60;
            if (!blockDownloads) return messageTimestamp < TimeUtil.GetTime(0, -30);
            return false;
        }

        /// <summary>A Bitcoin name transfer's acceptance by the receiving key is older than it may be.</summary>
        public static bool BtcAcceptanceTooOld(long acceptTimestamp, long? blockTime, bool blockDownloads)
        {
            var maxAge = Bitcoin.Services.BtcNameSignatures.TransferAcceptanceMaxAgeSeconds;
            if (blockTime != null) return acceptTimestamp < LedgerIntegrityRules.NowForAgeRules(blockTime) - maxAge;
            if (!blockDownloads) return acceptTimestamp < TimeUtil.GetTime() - maxAge;
            return false;
        }

        /// <summary>A topic's voting has ended: from the path-audit rules read as the moment it is, against the block's time in a block.</summary>
        public static bool TopicVotingEnded(DateTime votingEndDate, bool pathAuditRules, long? blockTime) => pathAuditRules
            ? DateTimeOffset.FromUnixTimeSeconds(LedgerIntegrityRules.NowForAgeRules(blockTime)).UtcDateTime > votingEndDate.ToUniversalTime()
            : DateTime.UtcNow > votingEndDate;

        /// <summary>This node's clock for <see cref="CallBackPassed"/>, read before the CallBack()'s payment is looked up.</summary>
        public static long CallBackClock() => TimeUtil.GetTime();

        /// <summary>
        /// The parent can have left an eligible payment waiting only for a settlement turn. Until it qualifies,
        /// a signed wait keeps the payment open to a call-back. Before signed waits, use the block or admission clock.
        /// </summary>
        public static bool CallBackPassed(ReserveTransactions payment, long? blockTime, long now, long height)
        {
            if (ReserveSettlement.PastCallBack(payment, height)) return true;
            if (height >= Globals.SignedReserveWaitHeight) return false;
            if (blockTime != null) return payment.ConfirmTimestamp <= LedgerIntegrityRules.NowForAgeRules(blockTime);
            if (Globals.BlocksDownloadSlim.CurrentCount != 0 && Globals.BlocksDownloadV2Slim.CurrentCount != 0) return payment.ConfirmTimestamp <= now;
            return false;
        }

        /// <summary>A Recover()'s recovery signature, made at <paramref name="signatureTime"/>, is past its ten minutes.</summary>
        public static bool RecoverExpired(long signatureTime, long? blockTime, bool forPool = false)
        {
            if (blockTime != null) return LedgerIntegrityRules.NowForAgeRules(blockTime) - 600 > signatureTime;
            // A download can begin after the producer has loaded its pool. Its local deadline still applies.
            if (forPool || (Globals.BlocksDownloadSlim.CurrentCount != 0 && Globals.BlocksDownloadV2Slim.CurrentCount != 0))
                return TimeUtil.GetTime(-600) > signatureTime;
            return false;
        }

        /// <summary>"Now" for an auction house's update wait, below the path-audit rules: a later update only waits less.</summary>
        public static long DecShopUpdateNow() => TimeUtil.GetTime();

        /// <summary>"Now" for an auction house's update wait, from the path-audit rules: a later update only waits less.</summary>
        public static long DecShopWaitNow(long? blockTime) => LedgerIntegrityRules.NowForWaitRules(blockTime);

        /// <summary>"Now" for a topic owner's active topics: a later topic only finds fewer of them active.</summary>
        public static DateTime TopicOwnerNow(long? blockTime) => DateTimeOffset.FromUnixTimeSeconds(LedgerIntegrityRules.NowForAgeRules(blockTime)).UtcDateTime;

        /// <summary>
        /// Why <paramref name="tx"/>, judged now by this node's clock outside a block, fails one of the <see cref="Dying"/> rules,
        /// or null: each read from the transaction and at most one state row, as VerifyTX reads it.
        /// </summary>
        public static string? ProducerRefusal(Transaction tx)
        {
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            return ProducerRefusal(tx, ReadClockFacts(tx, next), next);
        }

        /// <summary>What <see cref="ProducerRefusal(Transaction, ClockFacts, long)"/> reads of a transaction's Data, read once from its text.</summary>
        internal sealed record ClockFacts(string? Function, string? BtcMessage, string? BtcToMessage, string? TopicUid, string? CallBackHash, long? RecoverSignedAt, bool IsRecover);

        /// <summary>
        /// The fields of <paramref name="tx"/>'s Data the clock rules read, each read as VerifyTX reads it; for a proposal for the
        /// block at <paramref name="height"/>, by default the next.
        /// </summary>
        internal static ClockFacts ReadClockFacts(Transaction tx, long? height = null)
        {
            var function = FunctionOf(tx, out var data);
            string? Text(string name) => data?[name]?.Type == JTokenType.String ? (string?)data[name] : null;
            var topic = tx.TransactionType == TransactionType.VOTE && function == "TopicVote()" && data != null ? ReadVote(data)?.TopicUID : null;
            var callBack = tx.TransactionType == TransactionType.RESERVE && function == "CallBack()" ? Text("Hash") : null;
            var isRecover = height is { } at ? SameBlockDebitGuard.IsReserveRecoverInAProposalAt(tx, at) : SameBlockDebitGuard.IsReserveRecover(tx);
            return new ClockFacts(function, tx.TransactionType == TransactionType.ADNR ? Text("Message") : null, tx.TransactionType == TransactionType.ADNR ? Text("BTCToMessage") : null,
                topic, callBack, isRecover ? SameBlockDebitGuard.RecoverSignatureTime(tx) : null, isRecover);
        }

        /// <summary><see cref="ProducerRefusal(Transaction)"/> from what was read of the transaction's Data once (<see cref="ReadClockFacts"/>).</summary>
        internal static string? ProducerRefusal(Transaction tx, ClockFacts f, long next)
        {
            if (TimestampStale(tx))
                return "The timestamp of this transaction is too old or too far in the future.";
            var function = f.Function;
            if ((tx.FromAddress ?? "").StartsWith("xRBX") && tx.UnlockTime != null
                && (tx.TransactionType != TransactionType.RESERVE || function is not ("Register()" or "CallBack()" or "Recover()"))
                && ReserveUnlockTimeRefusal(tx, null) is { } unlocksTooSoon)
                return unlocksTooSoon;
            if (tx.TransactionType == TransactionType.ADNR)
            {
                var signerOwnsAddress = next >= Globals.BtcNameSignerOwnsAddressHeight;
                if (function == "BTCAdnrCreate()" && f.BtcMessage is { } message)
                {
                    long signed;
                    var parsed = signerOwnsAddress ? Bitcoin.Services.BtcNameSignatures.TryParse(message, out signed, out _, out _) : long.TryParse(message, out signed);
                    if (parsed && BtcMessageTooOld(signed, null, false))
                        return "Signature message is too old. Please resubmit a new tx.";
                }
                if (function == "BTCAdnrTransfer()" && signerOwnsAddress && f.BtcToMessage is { } toMessage
                    && Bitcoin.Services.BtcNameSignatures.TryParse(toMessage, out var accepted, out _, out _)
                    && BtcAcceptanceTooOld(accepted, null, false))
                    return "The receiving BTC address's signature is too old. Please sign again.";
            }
            if (f.TopicUid is { } topicUid && TopicTrei.GetSpecificTopic(topicUid) is { } topic
                && TopicVotingEnded(topic.VotingEndDate, next >= Globals.PathAuditRulesHeight, null))
                return "Voting for this topic has ended.";
            var callBackNow = CallBackClock();
            if (f.CallBackHash is { Length: > 0 } paymentHash && ReserveTransactions.GetTransactions(paymentHash) is { } payment
                && (payment.ReserveTransactionStatus != ReserveTransactionStatus.Pending || CallBackPassed(payment, null, callBackNow, next)))
                return "This TX has already passed and can no longer be called back.";
            if (f.IsRecover && f.RecoverSignedAt is { } signedAt && RecoverExpired(signedAt, null, forPool: true))
                return "Recover request has expired.";
            return null;
        }

        /// <summary>
        /// A TopicVote()'s vote, read from its Data as VerifyTX reads it (property names without regard to case, a number as
        /// text). Throws as VerifyTX's read throws, for VerifyTX to refuse the transaction.
        /// </summary>
        internal static Vote TopicVoteOf(JObject data) => data["Vote"]!.ToObject<Vote>()!;

        /// <summary><see cref="TopicVoteOf"/>, or null where it would throw: such a vote is refused by its full check, not by the clock.</summary>
        private static Vote? ReadVote(JObject data)
        {
            try { return TopicVoteOf(data); }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or InvalidCastException or FormatException
                                           or InvalidOperationException or NullReferenceException)
            { return null; }
        }

        /// <summary>The function a transaction's Data names when it is an object, read as VerifyTX reads it; null otherwise.</summary>
        private static string? FunctionOf(Transaction tx, out JObject? data)
        {
            data = null;
            if (string.IsNullOrEmpty(tx.Data) || tx.Data.TrimStart().StartsWith("[")) return null;
            try { data = ConsensusData.ParseObjectNoDates(tx.Data); }
            catch (Newtonsoft.Json.JsonException) { return null; }
            return data["Function"]?.Type == JTokenType.String ? (string?)data["Function"] : null;
        }
    }
}
