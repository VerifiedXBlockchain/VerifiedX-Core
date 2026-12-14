using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Consensus rules for cancelling a vBTC V2 withdrawal and refunding its escrow, from
    /// Globals.VbtcCancellationVoteRulesHeight. One set of rules for every vBTC V2 contract: a public contract's voters
    /// are its DKG snapshot (or the public validators when it has none); an S3C contract's voters are its own S3C
    /// snapshot. Validation (VerifyTX), block apply (StateData) and the store rebuild all call these methods, so they
    /// cannot drift apart.
    ///
    /// What a refund must never do is pay twice: the requester coordinates the Bitcoin signing, so it can hold a
    /// signed transaction back, cancel, collect the refund, and then broadcast. Counting approvals cannot rule that
    /// out - when most of a contract's validators are offline the signing quorum shrinks to as few as two - so the
    /// rule is evidence, not arithmetic:
    ///  - an approver states that it never released a signature share for the withdrawal (its node checks its own
    ///    signing records before it votes; see VBTCCancellationVoteService);
    ///  - a validator that did sign rejects and names the transaction, and that one vote rejects the cancellation:
    ///    the withdrawal is payable, so it is completed instead;
    ///  - while a cancellation is open, validators refuse to sign for the withdrawal (same window, in blocks).
    /// Everything here reads committed chain data only (blocks, state trei, the withdrawal and cancellation tables
    /// written while blocks are applied), so every node - and a node replaying history - reaches the same result.
    /// </summary>
    public static class VBTCCancellationVoting
    {
        /// <summary>Share of the active voters that must approve.</summary>
        public const int ApprovalPercent = 75;

        /// <summary>Approvals are never fewer than this, or than every active voter when fewer are active.</summary>
        public const int MinApprovals = 3;

        public enum Outcome { Pending, Approved, Rejected }

        public static bool RulesActive(long height) => height >= Globals.VbtcCancellationVoteRulesHeight;

        /// <summary>Approvals needed from <paramref name="activeVoters"/> voters; never reachable with none.</summary>
        public static int RequiredApprovals(int activeVoters)
        {
            if (activeVoters <= 0)
                return int.MaxValue;
            var byPercent = (activeVoters * ApprovalPercent + 99) / 100; // ceiling, integer math
            return Math.Max(byPercent, Math.Min(MinApprovals, activeVoters));
        }

        /// <summary>A Bitcoin transaction id: 64 hex characters.</summary>
        public static bool IsBtcTxId(string? value) =>
            !string.IsNullOrEmpty(value) && value.Length == 64 && value.All(Uri.IsHexDigit);

        /// <summary>
        /// The state of a cancellation after a vote. A reject naming a signed transaction decides it at once; otherwise
        /// it is approved at the required approvals, and rejected once the voters still able to approve cannot reach them.
        /// </summary>
        public static Outcome Decide(int approveCount, int rejectCount, int activeVoters, bool rejectNamesSignedTx)
        {
            if (rejectNamesSignedTx)
                return Outcome.Rejected;
            var required = RequiredApprovals(activeVoters);
            if (approveCount >= required)
                return Outcome.Approved;
            if (activeVoters - rejectCount < required)
                return Outcome.Rejected;
            return Outcome.Pending;
        }

        /// <summary>
        /// The validators that may vote on a contract's cancellations in the block after <paramref name="atHeight"/>,
        /// and the denominator of the approval: the contract's voter set, limited to validators active at that height.
        /// </summary>
        public static HashSet<string> ActiveVoters(string scUID, long atHeight)
        {
            var vault = VBTCChainView.GetVault(scUID);
            var snapshot = vault?.Feature.ValidatorAddressesSnapshot;
            // From SeatRolesHeight a public vault's voters are counted from the seats in force at the block: its holders that
            // are seats, or (no snapshot) every seat. An S3C vault's holders are its owner's validators, never seats, and
            // keep the active-set rule.
            if (atHeight + 1 >= Globals.SeatRolesHeight && vault?.Feature.IsS3C != true)
            {
                var seats = new HashSet<string>(VerifiedXCore.Services.ValidatorSeats.SetInForceAt(atHeight + 1)?.Members ?? new List<string>(), StringComparer.Ordinal);
                if (snapshot != null && snapshot.Count > 0) seats.IntersectWith(snapshot);
                // From the burn height a seat slashed by this block or earlier votes on nothing, from the next.
                seats.ExceptWith(VerifiedXCore.Services.ValidatorBond.SlashedAmong(seats, atHeight + 1));
                return seats;
            }
            var active = VBTCValidatorRegistry.GetActiveValidatorsAt(atHeight);
            HashSet<string> voters;
            if (snapshot != null && snapshot.Count > 0)
            {
                var members = new HashSet<string>(snapshot, StringComparer.Ordinal);
                voters = active.Where(v => members.Contains(v.ValidatorAddress)).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            }
            // No snapshot (legacy contract): the public validators. S3C validators never vote on a public contract.
            else voters = active.Where(v => !v.IsS3C).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            voters.ExceptWith(VerifiedXCore.Services.ValidatorBond.SlashedAmong(voters, atHeight + 1));
            return voters;
        }

        /// <summary>The approvals and rejections among <paramref name="votes"/> cast by <paramref name="voters"/>.</summary>
        internal static (int Approve, int Reject) CountsAmong(IReadOnlyDictionary<string, bool>? votes, IReadOnlySet<string> voters)
        {
            var counted = (votes ?? new Dictionary<string, bool>()).Where(v => voters.Contains(v.Key)).ToList();
            return (counted.Count(v => v.Value), counted.Count(v => !v.Value));
        }

        private static (string? Uid, bool Approve, string? SignedBtcTxId) ParseVote(Transaction tx)
        {
            var jobj = JObject.Parse(tx.Data);
            return (jobj["CancellationUID"]?.ToObject<string?>(),
                    jobj["Approve"]?.ToObject<bool?>() ?? false,
                    jobj["SignedBtcTxId"]?.ToObject<string?>());
        }

        // ── Validation ──────────────────────────────────────────────────────────────────────────

        /// <summary>Null when a cancel at <paramref name="height"/> is valid, else the reason.</summary>
        public static string? ValidateCancel(Transaction tx, long height)
        {
            if (string.IsNullOrWhiteSpace(tx.Data))
                return "Transaction data cannot be null for vBTC V2 withdrawal cancel.";
            var jobj = JObject.Parse(tx.Data);
            var scUID = jobj["ContractUID"]?.ToObject<string?>();
            var requestHash = jobj["WithdrawalRequestHash"]?.ToObject<string?>();
            if (string.IsNullOrEmpty(scUID))
                return "ContractUID is required for vBTC V2 withdrawal cancel.";
            if (string.IsNullOrEmpty(requestHash))
                return "WithdrawalRequestHash is required for vBTC V2 withdrawal cancel.";

            // Contract-scoped: each contract's share of a multi-contract withdrawal is cancelled on its own.
            var request = VBTCWithdrawalRequest.GetByTransactionHash(requestHash, scUID);
            if (request == null)
                return $"Withdrawal request not found: {requestHash} on contract {scUID}";
            if (request.RequestorAddress != tx.FromAddress)
                return "Only the original withdrawal requestor can submit a cancellation.";
            if (request.IsCompleted)
                return "Cannot cancel an already completed/cancelled withdrawal.";

            var open = VBTCWithdrawalCancellation.GetOpenCancellation(requestHash, scUID, height);
            if (open != null)
                return $"A cancellation of this withdrawal is already being voted on ({open.CancellationUID}); it is decided or lapses by block {open.RequestBlockHeight + VBTCWithdrawalCancellation.VOTE_WINDOW_BLOCKS}.";
            return null;
        }

        /// <summary>Null when a vote at <paramref name="height"/> is valid, else the reason.</summary>
        public static string? ValidateVote(Transaction tx, long height)
        {
            if (string.IsNullOrWhiteSpace(tx.Data))
                return "Transaction data cannot be null for vBTC V2 withdrawal vote.";
            var (uid, approve, signedTxId) = ParseVote(tx);
            if (string.IsNullOrEmpty(uid))
                return "CancellationUID is required for vBTC V2 withdrawal vote.";

            var cancellation = VBTCWithdrawalCancellation.GetCancellation(uid);
            if (cancellation == null || !VBTCWithdrawalCancellation.IsOnChainRecord(cancellation))
                return $"Cancellation request not found: {uid}";
            if (cancellation.IsProcessed)
                return "Cannot vote on an already decided cancellation.";
            if (!VBTCWithdrawalCancellation.IsVoteWindowOpen(cancellation, height))
                return cancellation.RequestBlockHeight > 0
                    ? $"The vote window of cancellation {uid} closed at block {cancellation.RequestBlockHeight + VBTCWithdrawalCancellation.VOTE_WINDOW_BLOCKS}. The withdrawal can be cancelled again."
                    : $"Cancellation {uid} was filed before the voting rules were active. The withdrawal can be cancelled again.";

            if (!string.IsNullOrEmpty(signedTxId))
            {
                if (approve)
                    return "An approve vote cannot name a signed Bitcoin transaction.";
                if (!IsBtcTxId(signedTxId))
                    return "SignedBtcTxId must be a Bitcoin transaction id (64 hex characters).";
            }

            if (!ActiveVoters(cancellation.SmartContractUID, height - 1).Contains(tx.FromAddress))
                return "Only active validators in this contract's voter set can vote on its cancellation.";
            if (VBTCWithdrawalCancellation.HasValidatorVoted(uid, tx.FromAddress))
                return "Validator has already voted on this cancellation.";
            return null;
        }

        // ── Apply ───────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Creates the cancellation record of a mined cancel (tx.Height). False when the cancel does not apply (the same
        /// checks as ValidateCancel) or its record already exists (store rebuild running beside live processing).
        /// </summary>
        public static bool ApplyCancel(Transaction tx, out VBTCWithdrawalCancellation? created)
        {
            created = null;
            var uid = $"{VBTCWithdrawalCancellation.OnChainUidPrefix}{tx.Hash}";
            if (VBTCWithdrawalCancellation.GetCancellation(uid) != null)
                return false;

            var reason = ValidateCancel(tx, tx.Height);
            if (reason != null)
            {
                ErrorLogUtility.LogError($"Cancel {tx.Hash} not applied: {reason}", "VBTCCancellationVoting.ApplyCancel()");
                return false;
            }

            var jobj = JObject.Parse(tx.Data);
            created = new VBTCWithdrawalCancellation
            {
                CancellationUID = uid,
                SmartContractUID = jobj["ContractUID"]!.ToObject<string>()!,
                OwnerAddress = tx.FromAddress,
                WithdrawalRequestHash = jobj["WithdrawalRequestHash"]!.ToObject<string>()!,
                BTCTxHash = "",
                FailureProof = jobj["FailureProof"]?.ToObject<string?>() ?? "",
                RequestTime = tx.Timestamp,
                RequestBlockHeight = tx.Height,
                ValidatorVotes = new Dictionary<string, bool>(),
                ApproveCount = 0,
                RejectCount = 0,
                IsApproved = false,
                IsProcessed = false
            };
            VBTCWithdrawalCancellation.SaveCancellation(created);
            return true;
        }

        public sealed class VoteResult
        {
            /// <summary>False when the vote was not counted (invalid, duplicate, or the cancellation is decided).</summary>
            public bool Applied { get; init; }
            public Outcome Outcome { get; init; }
            public VBTCWithdrawalCancellation? Cancellation { get; init; }
            public int ApproveCount { get; init; }
            public int RejectCount { get; init; }
            public int ActiveVoters { get; init; }
        }

        /// <summary>
        /// The withdrawal whose escrow the vote <paramref name="tx"/> refunds, or null. A refund belongs to the vote
        /// that approved the cancellation (DecidedByTxHash), not to whoever counted that vote: the store rebuild reads
        /// blocks, which are stored before their state is applied, and a node replaying state finds every cancellation
        /// already decided. The ledger's owner (StateData) calls this for every vote it applies and writes the credit.
        /// </summary>
        public static VBTCWithdrawalRequest? RefundDueFor(Transaction tx)
        {
            try
            {
                RefundReadForTests?.Invoke(tx);
                var (uid, _, _) = ParseVote(tx);
                if (string.IsNullOrEmpty(uid))
                    return null;
                var cancellation = VBTCWithdrawalCancellation.GetCancellation(uid);
                if (cancellation == null || !cancellation.IsProcessed || !cancellation.IsApproved
                    || !string.Equals(cancellation.DecidedByTxHash, tx.Hash, StringComparison.Ordinal))
                    return null;

                var request = VBTCWithdrawalRequest.GetByTransactionHash(cancellation.WithdrawalRequestHash, cancellation.SmartContractUID);
                if (request == null || request.Status != VBTCWithdrawalStatus.Cancelled)
                    return null; // completed with a burn: nothing to give back
                return VBTCWithdrawalRequest.EscrowAppliesTo(request.RequestBlockHeight) ? request : null;
            }
            // A fault of this node's storage is passed on: answered "no refund", the approving vote's block counted as
            // applied without the requester's credit. The vote's apply reports it, and the block is not taken as applied.
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) { return null; }
        }

        internal static Action<Transaction>? RefundReadForTests;

        /// <summary>
        /// Counts a mined vote (tx.Height) and decides the cancellation when it can be. On approval the withdrawal row
        /// becomes Cancelled - unless it already completed with a burn, which stands.
        /// </summary>
        public static VoteResult ApplyVote(Transaction tx)
        {
            var reason = ValidateVote(tx, tx.Height);
            if (reason != null)
            {
                ErrorLogUtility.LogError($"Vote {tx.Hash} from {tx.FromAddress} not counted: {reason}", "VBTCCancellationVoting.ApplyVote()");
                return new VoteResult { Applied = false };
            }

            var (uid, approve, signedTxId) = ParseVote(tx);
            // Read before the write (a read error is thrown, not answered "no"): the voters as of the block before the vote.
            var voters = ActiveVoters(VBTCWithdrawalCancellation.GetCancellation(uid!)!.SmartContractUID, tx.Height - 1);
            var activeVoters = voters.Count;
            var namesSignedTx = !approve && IsBtcTxId(signedTxId);
            var outcome = Outcome.Pending;
            // From the burn height the totals are of the same voters as the denominator: a vote cast before its voter was
            // slashed (or left the set) counts for nothing once the denominator no longer holds it.
            var countOnlyVoters = VerifiedXCore.Services.ValidatorBond.BurnActive(tx.Height);

            // The vote and the decision it makes are one write: a vote counted without its decision was refused on replay
            // as a second vote, and the cancellation stayed undecided.
            var cancellation = VBTCWithdrawalCancellation.AddVoteAndDecide(uid!, tx.FromAddress, approve, tx.Hash, c =>
            {
                var (approvals, rejections) = countOnlyVoters ? CountsAmong(c.ValidatorVotes, voters) : (c.ApproveCount, c.RejectCount);
                outcome = Decide(approvals, rejections, activeVoters, namesSignedTx);
                return outcome switch
                {
                    Outcome.Rejected => new VBTCWithdrawalCancellation.VoteDecision(false, tx.Height, tx.Hash,
                        namesSignedTx ? signedTxId!.ToLowerInvariant() : null, namesSignedTx ? tx.FromAddress : null),
                    Outcome.Approved => new VBTCWithdrawalCancellation.VoteDecision(true, tx.Height, tx.Hash, null, null),
                    _ => null,
                };
            });
            if (cancellation == null)
            {
                ErrorLogUtility.LogError($"Vote {tx.Hash} from {tx.FromAddress} could not be recorded.", "VBTCCancellationVoting.ApplyVote()");
                return new VoteResult { Applied = false };
            }

            if (outcome == Outcome.Approved)
            {
                var request = VBTCWithdrawalRequest.GetByTransactionHash(cancellation.WithdrawalRequestHash, cancellation.SmartContractUID);
                if (request != null && !(request.IsCompleted && request.Status == VBTCWithdrawalStatus.Completed))
                {
                    request.Status = VBTCWithdrawalStatus.Cancelled;
                    request.IsCompleted = true;
                    VBTCWithdrawalRequest.Save(request, true);
                }
            }

            return new VoteResult
            {
                Applied = true,
                Outcome = outcome,
                Cancellation = VBTCWithdrawalCancellation.GetCancellation(uid!),
                ApproveCount = cancellation.ApproveCount,
                RejectCount = cancellation.RejectCount,
                ActiveVoters = activeVoters,
            };
        }
    }
}
