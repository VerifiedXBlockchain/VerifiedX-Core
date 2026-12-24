using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// A Base burn, or a part of one, that VFX records it cannot pay: the validators sign it for the vBTCb contract's
    /// refundBurn(to, amount, burnId), which mints it back once. Written only by block application (from
    /// Globals.BridgeBurnRefundHeight), wiped and replayed with the rest of the bridge state, and kept in state snapshots.
    /// </summary>
    public class VBTCBridgeRefundState
    {
        /// <summary>
        /// The id the contract refunds under, exactly as signed: the burn's id as BaseBridgeService.BurnId names it, in its
        /// one spelling (BaseBridgeService.CanonicalBurnId).
        /// </summary>
        [BsonId]
        public string RefundId { get; set; } = string.Empty;
        /// <summary>The burn the refund is for, as RefundId names it.</summary>
        public string BaseBurnTxHash { get; set; } = string.Empty;
        /// <summary>The Base address that burned, in lower case: the refund's recipient.</summary>
        public string BaseBurner { get; set; } = string.Empty;
        public long AmountSats { get; set; }
        public string Reason { get; set; } = string.Empty;
        public string VfxTxHash { get; set; } = string.Empty;
        public long VfxHeight { get; set; }
        /// <summary>The block that last wrote the row (StateWriteContext.StampHeight): the snapshot copies the rows changed since a slot's height.</summary>
        public long LastModifiedHeight { get; set; }

        public const string CollectionName = "rsrv_vbtc_bridge_refunds";
        /// <summary>The refund of a whole burn has the burn's id as its own (<see cref="RefundId"/>).</summary>
        internal const string BurnField = "_id";

        /// <summary>The refund of a burn VFX cannot pay at all: it is below the smallest part a vault pays in an exit.</summary>
        public const string BelowSmallestExitReason = "BELOW_SMALLEST_EXIT";

        /// <summary>
        /// The refund of a burn whose exit carried the holder's least payout and was failed by rule (Globals.ExitMinPayoutHeight):
        /// no transaction could pay it at that minimum. The failed exit record is the evidence; the whole burn is refunded.
        /// </summary>
        public const string MinPayoutExitFailedReason = "MIN_PAYOUT_EXIT_FAILED";

        /// <summary>
        /// The refund of a Bitcoin exit burn whose destination is not a Bitcoin address on this network
        /// (Globals.BridgeUnpayableBurnRefundHeight): no exit to it is accepted. The refund carries the destination.
        /// </summary>
        public const string UnpayableBtcDestinationReason = "UNPAYABLE_BTC_DESTINATION";

        /// <summary>
        /// The refund of an exit to VFX below the smallest position a holder keeps on a watched vault
        /// (BtcVaultLedger.MinPositionBtc, Globals.BridgeUnpayableBurnRefundHeight): no pool unlock may pay it to a
        /// destination that holds no position there.
        /// </summary>
        public const string BelowSmallestPositionReason = "BELOW_SMALLEST_POSITION";

        /// <summary>
        /// The refund of an exit to VFX of at least the smallest position that no pool unlock can pay to its destination
        /// because of the vaults' minimums (Globals.UnplannableBurnRefundHeight; BridgePoolUnlockService.UnlockBlockedByMinimums):
        /// the locks hold enough, but no split keeps each vault's share and each lock's remainder at its minimum. The
        /// refund carries the destination, which its votes sign and validators plan for.
        /// </summary>
        public const string NoUnlockPlanReason = "NO_UNLOCK_PLAN";
        /// <summary>
        /// From Globals.BridgeBurnOutcomeHeight: an exit to Bitcoin no plan on the committed locks can pay, once the seats'
        /// attestation of its burn is Globals.NoPlanRefundWaitBlocks old (BridgeBurnRefundRules.NoPlanCanPay).
        /// </summary>
        public const string NoExitPlanReason = "NO_EXIT_PLAN";
        /// <summary>
        /// From Globals.ExitHolderControlHeight: an exit to Bitcoin its holder cancelled, before it was recorded or while none of
        /// its transactions could have been signed (BtcWithdrawals.ExitControlRefusal). The whole burn goes back to its burner.
        /// </summary>
        public const string HolderCancelledReason = "HOLDER_CANCELLED";

        /// <summary>
        /// A part of an exit that its vault could not pay after its transaction was voided while another part was paid
        /// (Globals.ExitPartRefundHeight): written by the chain, not by a transaction, under "{burn}#{vault}".
        /// </summary>
        public const string ExitPartUnpaidReason = "EXIT_PART_UNPAID";

        /// <summary>The id of the refund of one vault's part of the exit for a burn.</summary>
        public static string PartRefundId(string burnId, string scUID) =>
            $"{VerifiedXCore.Bitcoin.Services.BaseBridgeService.CanonicalBurnId(burnId) ?? (burnId ?? "").Trim()}#{scUID}";

        public static ILiteCollection<VBTCBridgeRefundState> GetCollection() =>
            DbContext.DB_VBTCWithdrawalRequests.GetCollection<VBTCBridgeRefundState>(CollectionName);

        /// <summary>The refund recorded under exactly this id, or null.</summary>
        public static VBTCBridgeRefundState? Get(string? refundId)
        {
            if (string.IsNullOrEmpty(refundId) || DbContext.DB_VBTCWithdrawalRequests == null) return null; // no store at all holds nothing
            // A store that cannot be read throws: "no refund recorded" is an answer only from a store read in full.
            return NodeStateFaultException.OnRead("the bridge refund records", () => GetCollection().FindById(refundId));
        }

        /// <summary>Whether a refund of the whole burn is recorded under any spelling of it (or of the transaction's hash, VBTCBridgeConsumedBurn.Overlaps).</summary>
        public static bool IsBurnRefunded(string? burnId)
        {
            var n = VBTCBridgeConsumedBurn.Normalize(burnId);
            if (n.Length == 0 || DbContext.DB_VBTCWithdrawalRequests == null) return false; // no store at all holds nothing
            return NodeStateFaultException.OnRead("the bridge refund records", () => OfWholeBurn(n).Any());
        }

        /// <summary>
        /// The VFX block that holds a refund of the whole burn (<see cref="IsBurnRefunded"/>), or null when none does: the higher
        /// of its own block and its write height. A store that cannot be read throws.
        /// </summary>
        public static long? RefundedAtHeight(string? burnId)
        {
            var n = VBTCBridgeConsumedBurn.Normalize(burnId);
            if (n.Length == 0 || DbContext.DB_VBTCWithdrawalRequests == null) return null;
            var heights = NodeStateFaultException.OnRead("the bridge refund records", () => OfWholeBurn(n)
                .Select(r => Math.Max(r.VfxHeight, r.LastModifiedHeight)).ToList());
            return heights.Count == 0 ? null : heights.Max();
        }

        /// <summary>The refunds of the whole burn <paramref name="n"/> (normalized), read through <see cref="BridgeBurnIndex"/>: refunds are kept for good, and other burns' are not loaded.</summary>
        private static IEnumerable<VBTCBridgeRefundState> OfWholeBurn(string n) =>
            BridgeBurnIndex.RecordsNaming(GetCollection(), BurnField, n)
                .Where(r => r.RefundId == r.BaseBurnTxHash && VBTCBridgeConsumedBurn.Overlaps(VBTCBridgeConsumedBurn.Normalize(r.BaseBurnTxHash), n));

        /// <summary>Records the refund unless one is recorded under its id. A storage fault stops the node as a failed apply.</summary>
        public static bool TryInsert(VBTCBridgeRefundState refund)
        {
            try
            {
                var c = GetCollection();
                if (c.FindById(refund.RefundId) != null) return false;
                refund.LastModifiedHeight = StateWriteContext.WriteHeight;
                c.Insert(refund);
                return true;
            }
            catch (Exception ex)
            {
                StateData.NoteApplyStepFailed(StateWriteContext.StampHeight, ex);
                ErrorLogUtility.LogError($"TryInsert: refund {refund.RefundId} not written: {ex.Message}", "VBTCBridgeRefundState.TryInsert");
                return false;
            }
        }
    }
}
