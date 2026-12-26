using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// What a <see cref="TransactionType.VBTC_V2_BRIDGE_BURN_REFUND"/> is, and when it is accepted (from
    /// Globals.BridgeBurnRefundHeight): a committee caster records, with the committee's votes bound to the burn, the
    /// refunded satoshis and the burner, a Base burn VFX cannot pay and that nothing has redeemed or refunded. Its apply
    /// (StateData) records a <see cref="VBTCBridgeRefundState"/> and consumes the burn, so no exit can follow it.
    /// </summary>
    public static class BridgeBurnRefundRules
    {
        public const string Function = "VBTCBridgeBurnRefund()";

        public const string NotYetReason = "A bridge burn refund is accepted only from Globals.BridgeBurnRefundHeight.";

        /// <summary>
        /// A refund as its transaction carries it. <paramref name="Destination"/>: the burn's Bitcoin destination, carried
        /// by a refund for <see cref="VBTCBridgeRefundState.UnpayableBtcDestinationReason"/>, or its VFX destination, carried
        /// by a refund for <see cref="VBTCBridgeRefundState.NoUnlockPlanReason"/> (empty when none is carried).
        /// </summary>
        public sealed record Refund(string BurnId, string Burner, long AmountSats, string Reason, List<CasterConsensusVote> Votes, string Destination = "");

        /// <summary>The smallest position a holder keeps on a watched vault, in satoshis (BtcVaultLedger.MinPositionBtc).</summary>
        public static long SmallestPositionSats => (long)(Attestation.BtcVaultLedger.MinPositionBtc * 100_000_000M);

        /// <summary>Whether a refund for <paramref name="reason"/> refunds an exit to VFX (read on Base as one), not an exit to Bitcoin.</summary>
        public static bool RefundsAVfxExit(string? reason) =>
            reason == VBTCBridgeRefundState.BelowSmallestPositionReason || reason == VBTCBridgeRefundState.NoUnlockPlanReason;

        /// <summary>
        /// The destination a refund's votes sign: the Bitcoin destination for an unpayable one, the VFX destination for an
        /// exit no unlock plan can pay, else none.
        /// </summary>
        public static string? VotedDestination(string? reason, string? destination) =>
            reason == VBTCBridgeRefundState.UnpayableBtcDestinationReason || reason == VBTCBridgeRefundState.NoUnlockPlanReason
            || reason == VBTCBridgeRefundState.NoExitPlanReason ? destination ?? "" : null;

        /// <summary>
        /// What a caster signs to vote for a refund for <paramref name="reason"/>: the plain refund vote, the vote naming the
        /// Bitcoin destination, or for <see cref="VBTCBridgeRefundState.NoUnlockPlanReason"/> the vote naming the VFX
        /// destination under that reason.
        /// </summary>
        public static string VoteMessage(string burnId, long amountSats, string burner, string? reason, string? destination, long timestamp) =>
            reason == VBTCBridgeRefundState.NoUnlockPlanReason
                ? BridgeCasterConsensus.BuildUnplannableRefundVoteMessage(burnId, amountSats, burner, destination ?? "", timestamp)
                : BridgeCasterConsensus.BuildRefundVoteMessage(burnId, amountSats, burner, VotedDestination(reason, destination), timestamp);

        /// <summary>Whether a Base address is written as the refund carries one: "0x" and 40 hex digits in lower case.</summary>
        public static bool IsBurnerAddress(string? address) =>
            address != null && address.Length == 42 && address.StartsWith("0x", StringComparison.Ordinal)
            && address.Skip(2).All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        /// <summary>The refund a transaction carries, or why it carries none that can be judged.</summary>
        public static (Refund? Refund, string? Refusal) Read(Transaction tx, long height)
        {
            if (string.IsNullOrWhiteSpace(tx.Data)) return (null, "A bridge burn refund carries data.");
            JObject jobj;
            try { jobj = ConsensusData.ParseObject(tx.Data, height); }
            catch { return (null, "A bridge burn refund's data does not parse."); }
            if (jobj["Function"]?.Type != JTokenType.String || jobj["Function"]!.ToObject<string>() != Function)
                return (null, "Invalid Function for a bridge burn refund.");
            if (jobj["BaseBurnTxHash"]?.Type != JTokenType.String || jobj["BaseBurner"]?.Type != JTokenType.String
                || jobj["AmountSats"]?.Type != JTokenType.Integer || jobj["Reason"]?.Type != JTokenType.String)
                return (null, "A bridge burn refund carries BaseBurnTxHash, BaseBurner, AmountSats and Reason.");
            if (jobj["CasterConsensusVotes"] is not JArray votesToken)
                return (null, "A bridge burn refund requires a CasterConsensusVotes array.");
            long amountSats;
            List<CasterConsensusVote>? votes;
            try
            {
                amountSats = jobj["AmountSats"]!.ToObject<long>();
                votes = ConsensusData.ToObject<List<CasterConsensusVote>>(votesToken, height);
            }
            catch { return (null, "A bridge burn refund's amount or votes do not read."); }
            return (new Refund(jobj["BaseBurnTxHash"]!.ToObject<string>()!, jobj["BaseBurner"]!.ToObject<string>()!, amountSats,
                jobj["Reason"]!.ToObject<string>()!, votes ?? new List<CasterConsensusVote>(), jobj["Destination"] is { Type: JTokenType.String } destination ? destination.ToObject<string>() ?? "" : ""), null);
        }

        /// <summary>
        /// Why the refund's reason does not hold for its burn, or null. <see cref="VBTCBridgeRefundState.BelowSmallestExitReason"/>:
        /// the burn is below the smallest part a vault pays in an exit, so no exit of it can be paid.
        /// </summary>
        public static string? ReasonRefusal(Refund refund, long height)
        {
            if (refund.Reason == VBTCBridgeRefundState.BelowSmallestExitReason)
                return refund.AmountSats < Attestation.BtcWithdrawals.MinExitPartSats
                    ? null
                    : $"A burn of {refund.AmountSats} sats can be paid by an exit (the smallest is {Attestation.BtcWithdrawals.MinExitPartSats}); it is not refunded.";
            if (refund.Reason == VBTCBridgeRefundState.HolderCancelledReason)
                return HolderCancelledRefusal(refund, height);
            if (refund.Reason == VBTCBridgeRefundState.MinPayoutExitFailedReason)
            {
                if (height < Globals.ExitMinPayoutHeight) return "A failed exit with a minimum payout is refunded only from Globals.ExitMinPayoutHeight.";
                var failed = ExpiredExit(refund.BurnId);
                if (failed == null || (failed.MinPayoutSats <= 0 && height < Globals.ExpiredExitRefundHeight))
                    return "This burn has no exit that carried a minimum payout and was failed by rule.";
                // From ExpiredExitRefundHeight an exit with no least payout that expired counts too, once the burn has waited
                // as long as one no plan can pay (its attestation's age, which a new exit of it does not restart).
                if (failed.MinPayoutSats <= 0 && AttestationWaitRefusal(refund.BurnId, vfxExit: false, height) is { } waits) return waits;
                if (failed.AmountSats != refund.AmountSats) return $"The failed exit was for {failed.AmountSats} sats; the whole burn is refunded.";
                if (!string.IsNullOrEmpty(failed.BaseBurner) && !string.Equals(failed.BaseBurner, refund.Burner, StringComparison.OrdinalIgnoreCase))
                    return $"The failed exit's burner was {failed.BaseBurner}; its burn is refunded to that address.";
                return null;
            }
            // From Globals.BridgeUnpayableBurnRefundHeight: a destination no exit is accepted to (BtcWithdrawals.ExitRefusal
            // reads it the same way), and an exit to VFX too small for a holder's first position on a watched vault.
            if (refund.Reason == VBTCBridgeRefundState.UnpayableBtcDestinationReason && height >= Globals.BridgeUnpayableBurnRefundHeight)
            {
                // The destination as Base gives it, trimmed: one that is empty or only spaces is no address and is refunded.
                return Attestation.BtcCanonicalWithdrawal.TryDestinationScript(refund.Destination, out _)
                    ? $"The destination {refund.Destination} is a Bitcoin address on this network: the burn can be paid by an exit; it is not refunded."
                    : null;
            }
            if (refund.Reason == VBTCBridgeRefundState.BelowSmallestPositionReason && height >= Globals.BridgeUnpayableBurnRefundHeight)
                return height < Globals.VaultMinimumPositionHeight
                    ? "An exit to VFX below the smallest position is refunded only from Globals.VaultMinimumPositionHeight, which sets that minimum."
                    : refund.AmountSats < SmallestPositionSats
                    ? null
                    : $"A burn of {refund.AmountSats} sats is at least the smallest position ({SmallestPositionSats}); a pool unlock can pay it, and it is not refunded.";
            // From Globals.UnplannableBurnRefundHeight: an exit to VFX of at least the smallest position that the planner,
            // run on the committed locks for the destination the refund names, cannot pay because of the minimums alone.
            if (refund.Reason == VBTCBridgeRefundState.NoUnlockPlanReason && height >= Globals.UnplannableBurnRefundHeight
                && height >= Globals.BridgeUnpayableBurnRefundHeight)
                return NoUnlockPlanRefusal(refund, height);
            // From BridgeBurnOutcomeHeight an exit to Bitcoin no plan can pay is refunded, once its attestation is old enough:
            // without it such a burn was neither paid nor refunded.
            if (refund.Reason == VBTCBridgeRefundState.NoExitPlanReason && height >= Globals.BridgeBurnOutcomeHeight)
                return NoPlanCanPay(refund.BurnId, vfxExit: false, refund.AmountSats, refund.Destination, height);
            return $"A bridge burn is not refunded for the reason \"{refund.Reason}\".";
        }

        /// <summary>
        /// Why a refund for <see cref="VBTCBridgeRefundState.NoUnlockPlanReason"/> does not hold, or null: the burn is at least
        /// the smallest position (a smaller one is refunded for <see cref="VBTCBridgeRefundState.BelowSmallestPositionReason"/>),
        /// its destination names a VFX address (resolved as the unlock credits it), and no unlock plan on the committed locks
        /// pays it there while one that ignores the minimums would. Never accepted while the planner finds a plan.
        /// </summary>
        private static string? NoUnlockPlanRefusal(Refund refund, long height)
        {
            if (height < Globals.VaultMinimumPositionHeight)
                return "An exit to VFX is refunded for its vaults' minimums only from Globals.VaultMinimumPositionHeight, which sets them.";
            if (refund.AmountSats < SmallestPositionSats)
                return $"A burn of {refund.AmountSats} sats is below the smallest position ({SmallestPositionSats}); it is refunded for that reason, not this one.";
            var credited = height >= Globals.PoolUnlockCreditsAddressHeight ? BridgeTxRules.ResolveVfxDestination(refund.Destination) : refund.Destination;
            // From BridgeBurnOutcomeHeight a destination that names no VFX address (none, or a name no address holds) is one
            // no unlock can credit, once its attestation is old enough for the name to be registered: such a burn was
            // neither paid nor refunded.
            if (string.IsNullOrEmpty(credited))
                return height >= Globals.BridgeBurnOutcomeHeight
                    ? AttestationWaitRefusal(refund.BurnId, vfxExit: true, height)
                    : "A refund of an exit to VFX no unlock plan can pay names the VFX destination of its burn.";
            bool blocked;
            try { blocked = BridgePoolUnlockService.UnlockBlockedByMinimums(refund.AmountSats / 100_000_000M, height, credited); }
            catch (Exception ex) { return $"Whether a pool unlock can pay the burn could not be judged: {ex.Message}"; }
            if (blocked) return null;
            // From BridgeBurnOutcomeHeight also when no unlock plan pays it for any reason (full ledgers, keys that cannot
            // sign), once its attestation is old enough: before, only the minimums alone refunded it.
            if (height >= Globals.BridgeBurnOutcomeHeight && NoPlanCanPay(refund.BurnId, vfxExit: true, refund.AmountSats, credited, height) == null)
                return null;
            return $"A pool unlock can pay {refund.AmountSats} sats to {refund.Destination}, or the locks cannot pay it at all; it is not refunded for the vaults' minimums.";
        }

        /// <summary>
        /// From <see cref="Globals.BridgeBurnOutcomeHeight"/>: why a burn is not refunded as one no plan can pay, or null. The
        /// seats' attestation of its exit (to Bitcoin, or to VFX when <paramref name="vfxExit"/>) must be at least
        /// <see cref="Globals.NoPlanRefundWaitBlocks"/> old, so a vault paused for a while, a key failing its count or
        /// liquidity on its way makes the burn wait, not be refunded; and no plan on the committed locks may pay it (paused
        /// vaults count as able to pay). Chain state only, the same on every node; the casters ask it too
        /// (BurnExitConsensusService.RefundReasonFor), so they and the validators cannot disagree.
        /// </summary>
        public static string? NoPlanCanPay(string burnId, bool vfxExit, long amountSats, string? destination, long height)
        {
            if (AttestationWaitRefusal(burnId, vfxExit, height) is { } waits) return waits;
            if (string.IsNullOrEmpty(destination)) return "A burn no plan can pay is refunded on its attested destination.";
            bool noPlan;
            try
            {
                noPlan = vfxExit
                    ? BridgePoolUnlockService.NoUnlockPlanOnChain(amountSats / 100_000_000M, height, destination)
                    : BridgePoolUnlockService.NoExitPlanOnChain(amountSats / 100_000_000M, height, destination);
            }
            catch (Exception ex) { return $"Whether a plan can pay the burn could not be judged: {ex.Message}"; }
            return noPlan ? null : $"A plan on the committed locks can pay {amountSats} sats to {destination}; it is not refunded.";
        }

        /// <summary>
        /// Why a burn is not yet refunded for want of a way to pay it, or null: the seats attest burns, its exit (to VFX when
        /// <paramref name="vfxExit"/>) is attested, and the attestation is at least <see cref="Globals.NoPlanRefundWaitBlocks"/> old.
        /// </summary>
        public static string? AttestationWaitRefusal(string burnId, bool vfxExit, long height)
        {
            if (!BurnAttestations.Active(height)) return "A burn no plan can pay is refunded only while the seats attest burns.";
            var row = BurnAttestations.Row(burnId, vfxExit ? BurnAttestations.PoolExit : BurnAttestations.BtcExit);
            if (row == null) return $"Burn {burnId} has no attested exit.";
            if (row.RecordedAtHeight > height - Globals.NoPlanRefundWaitBlocks)
                return $"The burn's attestation (block {row.RecordedAtHeight}) is less than {Globals.NoPlanRefundWaitBlocks} blocks old; it waits for a plan first.";
            return null;
        }

        /// <summary>
        /// Why a refund for <see cref="VBTCBridgeRefundState.HolderCancelledReason"/> does not hold, or null: the holder cancelled
        /// the burn's exit, no exit of it stands (none was recorded, or the one recorded was cancelled or failed), and the refund
        /// is of the whole attested burn to its attested burner.
        /// </summary>
        public static string? HolderCancelledRefusal(Refund refund, long height)
        {
            if (!Attestation.BtcWithdrawals.ExitCancelledByHolder(refund.BurnId, height)) return "The holder of this burn has not cancelled its exit.";
            if (VBTCBridgeBtcExitState.GetByBurnHash(refund.BurnId) is { IsFailedRecord: false }) return "An exit of this burn stands: it is paid, not refunded.";
            var attested = BurnAttestations.Row(refund.BurnId, BurnAttestations.BtcExit);
            if (attested == null) return $"Burn {refund.BurnId} has no attested exit.";
            if (attested.AmountSats != refund.AmountSats) return $"The burn was of {attested.AmountSats} sats; the whole burn is refunded.";
            if (!string.Equals(attested.Burner, refund.Burner, StringComparison.OrdinalIgnoreCase)) return $"The burn's burner was {attested.Burner}; it is refunded to that address.";
            return null;
        }

        /// <summary>
        /// The exit recorded for the burn when it was failed by rule (expired) and is refunded for it at <paramref name="height"/>:
        /// one that carried the holder's least payout, or from <see cref="Globals.ExpiredExitRefundHeight"/> any, once the burn's
        /// attestation is <see cref="Globals.NoPlanRefundWaitBlocks"/> old. Else null. The casters ask it with the validators' rule.
        /// </summary>
        public static VBTCBridgeBtcExitState? FailedMinPayoutExit(string burnId, long height) =>
            ExpiredExit(burnId) is { } failed
            && (failed.MinPayoutSats > 0 || (height >= Globals.ExpiredExitRefundHeight && AttestationWaitRefusal(burnId, vfxExit: false, height) == null))
                ? failed : null;

        /// <summary>The burn's latest exit, when it expired by rule (no part fixed on coins within the window); null otherwise.</summary>
        private static VBTCBridgeBtcExitState? ExpiredExit(string burnId) =>
            VBTCBridgeBtcExitState.GetByBurnHash(burnId) is { IsFailedRecord: true } failed
            && (failed.BtcTxHash ?? "").StartsWith(VBTCBridgeBtcExitState.FailedMarkerPrefix + "expired", StringComparison.Ordinal)
                ? failed : null;

        /// <summary>
        /// Why the transaction is not a refund this chain takes at <paramref name="height"/>, or null. In a block
        /// (<paramref name="blockHeight"/> set) everything judged is the chain's own state and the votes; at admission the
        /// burn is also read on Base, and must be a Bitcoin exit burn (an exit to VFX for
        /// <see cref="VBTCBridgeRefundState.BelowSmallestPositionReason"/>) of the refunded amount by the refunded address,
        /// to the destination the refund names when it names one.
        /// </summary>
        public static async Task<string?> RefusalAsync(Transaction tx, long height, long? blockHeight, long? blockTime, ProposalReceipts? proposalReceipts = null)
        {
            if (height < Globals.BridgeBurnRefundHeight) return NotYetReason;
            if (tx.Fee != 0M) return "A bridge burn refund is fee-free (Fee must equal 0).";
            if (tx.Amount != 0M) return "A bridge burn refund carries no VFX amount.";
            if (tx.FromAddress != tx.ToAddress) return "A bridge burn refund is a self-transaction (from == to).";

            var (refund, readRefusal) = Read(tx, height);
            if (refund == null) return readRefusal;

            // One spelling: the contract refunds a burn once by the exact bytes of its id, so the id must be the one Core
            // names the burn by.
            if (!VerifiedXCore.Services.TransactionValidatorService.IsValidBurnId(refund.BurnId, height)
                || BaseBridgeService.CanonicalBurnId(refund.BurnId) != refund.BurnId)
                return "A bridge burn refund names its burn by its id in its one spelling (\"0x\", 64 lower-case hex digits, \":n\" for one of several).";
            if (refund.AmountSats <= 0) return "A bridge burn refund refunds a positive amount.";
            if (!IsBurnerAddress(refund.Burner)) return "A bridge burn refund's BaseBurner is a Base address (\"0x\" and 40 lower-case hex digits).";
            // The submitter before the reason: judging a reason can read the name table and plan over the bridge's locks.
            // Both refuse, so only the order of refusals changes.
            var (subOk, subReason) = BridgeTxRules.CheckSubmitter(tx.FromAddress, BridgeCasterConsensus.CountingCommitteeForHeight(height));
            if (!subOk) return subReason;
            // From BridgeBurnOutcomeHeight a refund is judged on what the seats attested for the burn's own exit (its kind,
            // destination, amount and burner), never on the refund's own word: the destination it names must be the attested
            // one, and its reason is judged on the attested destination. A committee majority could otherwise refund a
            // payable exit, or a VFX exit under a Bitcoin reason.
            var judgedOnRow = height >= Globals.BridgeBurnOutcomeHeight && BurnAttestations.Active(height);
            if (judgedOnRow)
            {
                var kind = RefundsAVfxExit(refund.Reason) ? BurnAttestations.PoolExit : BurnAttestations.BtcExit;
                // A refund pays no least payout: the attested one is not compared (an exit's default of 0 would refuse the
                // refund of every burn that named one, MIN_PAYOUT_EXIT_FAILED's included).
                var attestedMinimum = BurnAttestations.Row(refund.BurnId, kind)?.MinPayoutSats;
                if (BurnAttestations.ExitRefusal(kind, refund.BurnId, refund.AmountSats, VotedDestination(refund.Reason, refund.Destination), attestedMinimum, refund.Burner, height) is { } notAttested)
                    return notAttested;
                var attested = BurnAttestations.Row(refund.BurnId, kind)!;
                if (ReasonRefusal(refund with { Destination = attested.Destination ?? "" }, height) is { } attestedReasonRefusal) return attestedReasonRefusal;
            }
            else if (ReasonRefusal(refund, height) is { } reasonRefusal) return reasonRefusal;

            if (VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(refund.BurnId) || VBTCBridgeRefundState.IsBurnRefunded(refund.BurnId))
                return "This Base burn is already redeemed, held by an exit or refunded.";

            var (attempt, attemptRefusal) = BridgeCasterConsensus.AttemptFor(tx.FromAddress, refund.BurnId, height, blockHeight, blockTime);
            if (attemptRefusal != null) return attemptRefusal;
            var (votesOk, votesReason) = BridgeCasterConsensus.VerifyBoundVotes(refund.Votes, refund.BurnId, BridgeCasterConsensus.RefundBurnType,
                refund.AmountSats, refund.Burner, height, eachCasterOnce: true, attempt: attempt,
                voteMessage: v => VoteMessage(v.BaseBurnTxHash, refund.AmountSats, refund.Burner, refund.Reason, refund.Destination, v.Timestamp));
            if (!votesOk) return $"Caster consensus votes rejected for the bridge burn refund: {votesReason}";

            // From the seats' roles height two thirds of P attest the burn and its burner first (TM-X2); from
            // BridgeBurnOutcomeHeight on the row of its exit kind, above.
            if (!judgedOnRow && BurnAttestations.ExitRefusal(BurnAttestations.Refund, refund.BurnId, refund.AmountSats, null, null, refund.Burner, height) is { } refundNotAttested)
                return refundNotAttested;

            // Admission only: a block is judged on the committee's votes, never on a live answer from Base.
            if (BridgeBurnEvidencePolicy.ShouldQueryBase(blockHeight, BaseBridgeService.IsBridgeConfigured))
            {
                var (evOk, ev, evReason) = await BaseBridgeService.TryGetBurnEventAsync(refund.BurnId, vfxExit: RefundsAVfxExit(refund.Reason), proposalReceipts);
                if (!evOk || ev == null) return $"Base burn transaction could not be verified: {evReason}";
                if (ev.AmountSats != refund.AmountSats) return "Base burn amount does not match the refunded amount.";
                if (!string.Equals((ev.Burner ?? "").Trim(), refund.Burner, StringComparison.OrdinalIgnoreCase))
                    return "Base burn's burner does not match the refunded address.";
                if (VotedDestination(refund.Reason, refund.Destination) is { } destination
                    && !string.Equals((ev.Destination ?? "").Trim(), destination.Trim(), StringComparison.Ordinal))
                    return "Base burn's destination does not match the refunded destination.";
            }
            return null;
        }
    }
}
