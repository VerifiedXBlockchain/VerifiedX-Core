using System.Text;
using LiteDB;
using Nethereum.Util;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>What the holder of a Base burn to Bitcoin asked for its exit (BtcWithdrawals.ExitControlRefusal). The id is the burn.</summary>
    public sealed class ExitControlRow
    {
        [BsonId] public string BurnHash { get; set; } = "";
        /// <summary>The burn's attested burner, who signed.</summary>
        public string Burner { get; set; } = "";
        /// <summary>The highest fee rate the holder asked for (sat/vB); 0 when none.</summary>
        public long FeeRate { get; set; }
        public bool Cancelled { get; set; }
        public long CancelledAtHeight { get; set; }
        public long RecordedAtHeight { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>A holder's control of its exit, as a transaction carries it.</summary>
    public sealed record ExitControl(string BurnHash, string Action, long FeeRate, string Signature);

    /// <summary>
    /// From Globals.ExitHolderControlHeight the holder of a Base burn to Bitcoin controls its exit, whatever function it burned
    /// with, by a control signed with the Base key that burned (VBTC_V2_BRIDGE_EXIT_CONTROL, sender-less and fee-less, carried by
    /// any node). The signature is the burn's attested burner's (BurnAttestations), over a digest of the chain, the burn, the
    /// action and the rate (<see cref="ExitControlDigest"/>), signed as an EIP-191 message.
    /// <list type="bullet">
    /// <item><b>Rate</b>: a fee rate above any asked before, up to the exit cap (BtcCanonicalWithdrawal.MaxFeeRate). Before the
    /// exit is recorded it is the rate the exit's parts start at. After, every pinned part gets a replacement at that rate at
    /// once, on the same coins, the fee out of the amount paid and never below its share of the holder's least payout, as the
    /// rule's own raises are; a part not pinned yet starts at it.</item>
    /// <item><b>Cancel</b>: before the exit is recorded, the burn is no longer exited and is refunded
    /// (VBTCBridgeRefundState.HolderCancelledReason). After, only while no transaction of the exit can have been signed (every
    /// one fixed fewer than BtcWithdrawalSigner.SettleBlocks - 1 blocks ago) and nothing of it was paid, voided or refunded: its
    /// parts close, their coins and locks come back as for an exit failed by rule, and the burn is refunded.</item>
    /// </list>
    /// </summary>
    public static partial class BtcWithdrawals
    {
        public const string ExitControlCollection = "bridge_exit_controls";
        public const string RateAction = "Rate";
        public const string CancelAction = "Cancel";
        private const string ExitControlDomain = "VerifiedX bridge exit control";

        private static ILiteCollection<ExitControlRow> ExitControls(LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection<ExitControlRow>(ExitControlCollection);

        public static void EnsureExitControlIndexes(LiteDatabase db) => ExitControls(db).EnsureIndex(x => x.LastModifiedHeight);

        public static bool ExitControlActive(long height) => height >= Globals.ExitHolderControlHeight;

        private static string BurnKey(string? burnHash) => VBTCBridgeBtcExitState.NormalizeBurn(burnHash);

        /// <summary>What the holder asked for the burn's exit, or null.</summary>
        public static ExitControlRow? ExitControlOf(string? burnHash, LiteDatabase? db = null)
        {
            var key = BurnKey(burnHash);
            if (key.Length == 0 || (db ?? BtcAttestStore.Db) == null) return null;
            return ExitControls(db).FindById(key);
        }

        /// <summary>Whether the holder cancelled the burn's exit (from Globals.ExitHolderControlHeight).</summary>
        public static bool ExitCancelledByHolder(string? burnHash, long height, LiteDatabase? db = null) =>
            ExitControlActive(height) && ExitControlOf(burnHash, db)?.Cancelled == true;

        /// <summary>
        /// Whether the chain has what a control asks for, or needs it no more: the exit is cancelled, paid, or its burn refunded, or
        /// each of its parts has a transaction at the rate asked or a higher one, or cannot bear that rate. The rate recorded alone
        /// does not say so: an exit that cannot bear it keeps the transactions it has (<see cref="RaiseExitTo"/>). Throws when
        /// the records cannot be read.
        /// </summary>
        internal static bool ExitControlStands(ExitControl asked)
        {
            var burn = BurnKey(asked.BurnHash);
            var recorded = ExitControlOf(burn);
            if (recorded?.Cancelled == true || VBTCBridgeRefundState.IsBurnRefunded(burn)) return true;
            if (LiveExitOf(burn) is not { } exit) return false;
            return exit.IsComplete || asked.Action == RateAction && recorded?.FeeRate >= asked.FeeRate
                && BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight).All(p => p.State != VaultWithdrawalState.Waiting && !LacksRate(p, asked.FeeRate));
        }

        /// <summary>
        /// Whether a rate can come no more although a part of the exit lacks a transaction at it: the chain has recorded that rate or
        /// a higher one, and takes only a higher one still.
        /// </summary>
        internal static bool ExitRateShutOut(ExitControl asked) =>
            asked.Action == RateAction && ExitControlOf(asked.BurnHash)?.FeeRate >= asked.FeeRate && LiveExitOf(asked.BurnHash) is { } exit
            && BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight).Any(p => LacksRate(p, asked.FeeRate));

        /// <summary>The burn's exit as this chain has it, or null while it has none (or only one that failed).</summary>
        internal static VBTCBridgeBtcExitState? LiveExitOf(string burnHash) =>
            VBTCBridgeBtcExitState.GetByBurnHash(BurnKey(burnHash)) is { IsFailedRecord: false } exit ? exit : null;

        /// <summary>
        /// What the chain has of a rate that a rewind is about to remove: whether it fixed a transaction of the burn's exit at it, so
        /// one may be signed, and whether each part of the exit has one at it or a higher rate, so an exit that starts at it can be
        /// fixed on coins.
        /// </summary>
        internal static (bool Fixed, bool Borne) ExitRateFixed(ExitControl asked)
        {
            if (asked.Action != RateAction || VBTCBridgeBtcExitState.GetByBurnHash(BurnKey(asked.BurnHash)) is not { } exit) return default;
            var parts = BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight).Select(part => part.Pins.Select(p => RateOf(p, part)).ToList()).ToList();
            return (parts.Any(rates => rates.Contains(asked.FeeRate)), parts.Count > 0 && parts.All(rates => rates.Any(r => r >= asked.FeeRate)));
        }

        /// <summary>
        /// Why a rate that a rewind removed waits for the burn's exit, or null when it goes in now. An exit starts at the last rate
        /// recorded before it, a part that waits for coins takes it over, and one that cannot bear it is not fixed on coins at all.
        /// So a rate goes in before each part is fixed only when one may be signed at it: when each part had a transaction at it or
        /// a higher one, or when a part that is fixed lacks the one it had. That its vault may have other coins now, on which it cannot
        /// bear the rate, does not hold it back: the exit then waits, and a part that waits takes the payment signed at that rate.
        /// Fixed on those coins at a lower rate it would not, as that payment is less than its own, and would pay a second time.
        /// </summary>
        internal static string? ExitRateWaits(ExitControl asked, bool wasFixed, bool wasBorne)
        {
            if (wasFixed && wasBorne) return null;
            if (LiveExitOf(asked.BurnHash) is not { } exit) return "its exit is not on this chain yet";
            var parts = BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight);
            return parts.Any(p => p.State == VaultWithdrawalState.Waiting) && !(wasFixed && parts.Any(p => LacksRate(p, asked.FeeRate))) ? "its exit waits for coins" : null;
        }

        private static long RateOf(VaultPin pin, VaultWithdrawalRow part) => pin.FeeRate > 0 ? pin.FeeRate : part.FeeRate;

        /// <summary>Whether a part of the burn's exit is fixed on coins with which it cannot bear a rate: it keeps its transactions.</summary>
        internal static bool ExitCannotBear(string burnHash, long rate) =>
            LiveExitOf(burnHash) is { } exit && BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight).Any(p => CouldBear(p, rate) == false);

        /// <summary>Whether an exit part fixed on coins could bear a rate and has no live transaction at it or a higher one.</summary>
        private static bool LacksRate(VaultWithdrawalRow part, long rate) => CouldBear(part, rate) == true;

        /// <summary>Whether an exit part fixed on coins could bear a rate; null when it is not fixed, or has a live transaction at it or a higher one.</summary>
        private static bool? CouldBear(VaultWithdrawalRow part, long rate) =>
            part.State != VaultWithdrawalState.Pinned || part.Pins.LastOrDefault(p => !p.Dead) is not { } newest
            || part.Pins.Any(p => !p.Dead && RateOf(p, part) >= rate) ? null
            : RaisedTo(part, rate, newest, out _, null) != null;

        /// <summary>The 32-byte digest the burner signs (as an EIP-191 message): keccak-256 of the control's text, on this chain.</summary>
        public static byte[] ExitControlDigest(string burnHash, string action, long feeRate) =>
            new Sha3Keccack().CalculateHash(Encoding.UTF8.GetBytes(
                $"{ExitControlDomain}\nchain:{ConsensusMessageFormatter.ChainId}\nburn:{BurnKey(burnHash)}\naction:{action}\nfeeRate:{(action == RateAction ? feeRate : 0)}"));

        /// <summary>A control as the transaction's data holds it, or null when it does not read.</summary>
        public static ExitControl? ParseExitControl(string? data, long height)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(data) || data.Length > 1_024) return null;
                var j = ConsensusData.ParseObject(data, height);
                if (j["BurnHash"]?.Type != JTokenType.String || j["Action"]?.Type != JTokenType.String
                    || j["Signature"]?.Type != JTokenType.String || j["FeeRate"] is { Type: not JTokenType.Integer }) return null;
                return new ExitControl(j["BurnHash"]!.ToObject<string>()!, j["Action"]!.ToObject<string>()!,
                    j["FeeRate"]?.ToObject<long>() ?? 0, j["Signature"]!.ToObject<string>()!);
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return null; }
        }

        /// <summary>The transaction's data for a control (canonical: keys in one order, so every copy hashes alike).</summary>
        public static string ExitControlData(ExitControl c) =>
            new JObject { ["BurnHash"] = BaseBridgeService.CanonicalBurnId(c.BurnHash) ?? (c.BurnHash ?? "").Trim(), ["Action"] = c.Action, ["FeeRate"] = c.Action == RateAction ? c.FeeRate : 0, ["Signature"] = c.Signature }
                .ToString(Newtonsoft.Json.Formatting.None);

        /// <summary>
        /// Why the control is not taken at <paramref name="height"/>, or null. Chain state only: the burn's attestation, the
        /// controls recorded, its exit record and parts.
        /// </summary>
        public static string? ExitControlRefusal(ExitControl? c, long height, LiteDatabase? db = null)
        {
            if (!ExitControlActive(height)) return "A holder's exit control is taken only from Globals.ExitHolderControlHeight.";
            if (c == null) return "The exit control does not read: it carries BurnHash, Action, FeeRate and Signature.";
            var canonical = BaseBridgeService.CanonicalBurnId(c.BurnHash);
            if (canonical == null) return "The exit control names no burn.";
            var burn = BurnKey(canonical);
            if (c.Action is not (RateAction or CancelAction)) return $"The exit control's action is {RateAction} or {CancelAction}.";
            var attested = BurnAttestations.Row(canonical, BurnAttestations.BtcExit, db);
            if (attested == null || string.IsNullOrEmpty(attested.Burner)) return $"Burn {burn} has no attested exit to Bitcoin with its burner yet.";
            var signer = ValidatorEthKeyService.RecoverSigner(ExitControlDigest(burn, c.Action, c.FeeRate), c.Signature, personalMessage: true);
            if (signer == null || !string.Equals(signer, attested.Burner, StringComparison.OrdinalIgnoreCase))
                return $"The exit control is not signed by the burn's burner {attested.Burner}.";
            var recorded = ExitControlOf(burn, db);
            if (recorded?.Cancelled == true) return "The holder has cancelled this exit already.";
            if (VBTCBridgeRefundState.IsBurnRefunded(burn)) return "The burn has been refunded.";
            var exit = VBTCBridgeBtcExitState.GetByBurnHash(burn);
            var live = exit != null && !exit.IsFailedRecord;
            if (live && exit!.IsComplete) return "The burn's exit has been paid.";
            if (c.Action == RateAction)
            {
                if (c.FeeRate <= ExitFeeRate || c.FeeRate > BtcCanonicalWithdrawal.MaxFeeRate)
                    return $"An exit's fee rate is above {ExitFeeRate} and at most {BtcCanonicalWithdrawal.MaxFeeRate} sat/vB.";
                if (recorded != null && c.FeeRate <= recorded.FeeRate) return $"The holder asked for {recorded.FeeRate} sat/vB already; a new rate is higher.";
                return null;
            }
            if (!live) return VBTCBridgeConsumedBurn.IsConsumed(burn) ? "The burn has been redeemed." : null;
            return ExitCancelWindowRefusal(exit!, height, db);
        }

        /// <summary>
        /// Why a recorded exit can no longer be cancelled, or null: something of it was paid, voided or refunded, or, from
        /// <see cref="Globals.ExitCancelBeforePinHeight"/>, any of its transactions was fixed on coins in an earlier block (before
        /// it: fixed for <see cref="BtcWithdrawalSigner.SettleBlocks"/> - 1 blocks, so it may be signed). A pinned transaction is
        /// signed once its pin is SettleBlocks deep; a cancellation taken in a later block would be shallower than that when
        /// signing starts. One fixed in the cancellation's own block (a report earlier in it bringing the coins a waiting part
        /// needed) is exactly as deep as the cancellation, which block validation judged against the state before the block:
        /// the cancellation still applies, and undoes that pin long before it could be signed.
        /// </summary>
        private static string? ExitCancelWindowRefusal(VBTCBridgeBtcExitState exit, long height, LiteDatabase? db)
        {
            var parts = BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight, db);
            if (parts.Count == 0) return "The exit is not on watched vaults: it cannot be cancelled.";
            if (parts.Any(p => p.State is not (VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned) || RefundedByRule(p) || p.ReopenedAtBitcoinHeight > 0))
                return "Part of the exit has been paid, voided or refunded: it can no longer be cancelled.";
            var firstPin = parts.SelectMany(p => p.Pins).Select(p => p.PinnedAtVfxHeight).DefaultIfEmpty(long.MaxValue).Min();
            if (height >= Globals.ExitCancelBeforePinHeight)
                return firstPin < height ? $"The exit's transactions were fixed on coins at block {firstPin}: it can no longer be cancelled." : null;
            if (firstPin != long.MaxValue && height >= firstPin + BtcWithdrawalSigner.SettleBlocks - 1)
                return $"The exit's transactions were fixed at block {firstPin} and may be signed: it can no longer be cancelled.";
            return null;
        }

        /// <summary>Applies a control the block's validation took. A control applied anyway that does not hold changes nothing.</summary>
        public static void ApplyExitControl(Transaction tx, long height, LiteDatabase? db = null)
        {
            using var applying = new ApplyingPins(height, db);
            try
            {
                var c = ParseExitControl(tx.Data, height);
                if (ExitControlRefusal(c, height, db) != null) return;
                var canonical = BaseBridgeService.CanonicalBurnId(c!.BurnHash)!;
                var burn = BurnKey(canonical);
                var attested = BurnAttestations.Row(canonical, BurnAttestations.BtcExit, db)!;
                var row = ExitControlOf(burn, db) ?? new ExitControlRow { BurnHash = burn, Burner = attested.Burner, RecordedAtHeight = height };
                var exit = VBTCBridgeBtcExitState.GetByBurnHash(burn);
                var live = exit != null && !exit.IsFailedRecord;
                if (c.Action == RateAction)
                {
                    row.FeeRate = c.FeeRate;
                    if (live) RaiseExitTo(exit!, c.FeeRate, height, db);
                }
                else
                {
                    row.Cancelled = true;
                    row.CancelledAtHeight = height;
                    if (live) CancelExit(exit!, height, db);
                }
                row.LastModifiedHeight = StateWriteContext.WriteHeight;
                ExitControls(db).Upsert(row);
                SCLogUtility.Log($"Bridge exit for burn {burn}: its holder asked for {(c.Action == RateAction ? $"a fee rate of {c.FeeRate} sat/vB" : "its cancellation")} at block {height}.", "BtcWithdrawals.ApplyExitControl()");
            }
            catch (Exception ex)
            {
                StateData.NoteApplyStepFailed(height, ex);
                ErrorLogUtility.LogError($"Applying exit control {tx.Hash} failed: {ex}", "BtcWithdrawals.ApplyExitControl()");
            }
        }

        /// <summary>The rate an exit's parts start at: the holder's when it asked for one before the exit was recorded.</summary>
        private static long StartingExitRate(VBTCBridgeBtcExitState exit, long vfxHeight, LiteDatabase? db) =>
            ExitControlActive(vfxHeight) && ExitControlOf(exit.BaseBurnTxHash, db) is { FeeRate: > ExitFeeRate } asked
                ? Math.Min(asked.FeeRate, BtcCanonicalWithdrawal.MaxFeeRate) : ExitFeeRate;

        /// <summary>An exit part's transaction at a rate, on the coins of its newest; null, with the reason it has one, when the part cannot bear it.</summary>
        private static BtcCanonicalTx? RaisedTo(VaultWithdrawalRow part, long rate, VaultPin newest, out string? why, LiteDatabase? db)
        {
            var replacement = BtcCanonicalWithdrawal.BuildReplacement(part.SmartContractUID, part.DestinationScriptHex, PayableSats(part), rate, newest.Inputs, part.Ref, out why, db);
            return replacement == null || part.MinPayoutShareSats > 0 && replacement.DestinationSats < part.MinPayoutShareSats ? null : replacement;
        }

        /// <summary>
        /// The holder asked for <paramref name="rate"/>: each pinned part whose newest transaction pays less gets a replacement at
        /// it now (same coins, fee out of the amount paid, not below its share of the least payout, at most MaxPins transactions);
        /// a part not pinned yet is fixed at it. A part that cannot bear it keeps what it has.
        /// </summary>
        private static void RaiseExitTo(VBTCBridgeBtcExitState exit, long rate, long vfxHeight, LiteDatabase? db)
        {
            foreach (var part in BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight, db).OrderBy(p => p.Ref, StringComparer.Ordinal))
            {
                if (part.State == VaultWithdrawalState.Waiting)
                {
                    if (part.FeeRate < rate) { part.FeeRate = rate; BtcAttestStore.SaveWithdrawal(part, db); }
                    continue;
                }
                if (part.State != VaultWithdrawalState.Pinned || !HasRoomForPayment(part)) continue;
                var newest = part.Pins.LastOrDefault(p => !p.Dead);
                if (newest == null || (newest.FeeRate > 0 ? newest.FeeRate : part.FeeRate) >= rate) continue;
                if (vfxHeight >= Globals.ExitFeeWorkHeight
                    && !BtcCanonicalWithdrawal.CanPayAtLeast(PayableSats(part), rate, newest.Inputs.Count, part.MinPayoutShareSats)) continue;
                var replacement = RaisedTo(part, rate, newest, out var why, db);
                if (replacement == null)
                {
                    SCLogUtility.Log($"Bridge exit for burn {exit.BaseBurnTxHash}: the part on vault {part.SmartContractUID} cannot bear {rate} sat/vB ({why ?? "below the holder's least payout"}); it keeps its transactions.", "BtcWithdrawals.RaiseExitTo()");
                    continue;
                }
                foreach (var earlier in part.Pins.Where(p => !p.Dead)) earlier.Superseded = true;
                part.Pins.Add(new VaultPin
                {
                    Txid = replacement.Txid, TxHex = replacement.TxHex, Inputs = replacement.Inputs, DestinationSats = replacement.DestinationSats,
                    ChangeSats = replacement.ChangeSats, FeeSats = replacement.FeeSats, FeeRate = rate, PinnedAtVfxHeight = vfxHeight,
                });
                BtcAttestStore.SaveWithdrawal(part, db);
            }
        }

        /// <summary>
        /// The holder cancelled a recorded exit inside its window (<see cref="ExitCancelWindowRefusal"/>): every part closes
        /// cancelled, its coins come back to the vault, the locks it drew are restored as for an exit failed by rule, and the
        /// record is marked failed so the burn is refunded (VBTCBridgeRefundState.HolderCancelledReason), never exited again.
        /// </summary>
        private static void CancelExit(VBTCBridgeBtcExitState exit, long vfxHeight, LiteDatabase? db)
        {
            var allParts = BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight, db);
            // From Globals.WithdrawalMatchBudgetHeight an exit with a part the block's budget held back has not been matched to every
            // payment Bitcoin shows for its vaults: one may pay a part. The cancel is only taken here, on every open part (none of them
            // is fixed on coins or signed from now on), and the exit is closed at its turn among the held rows, its waiting parts matched
            // first (ResolveExitCancel). Until then it stands, so the burn is not refunded (BridgeBurnRefundRules.HolderCancelledRefusal).
            if (vfxHeight >= Globals.WithdrawalMatchBudgetHeight && allParts.Any(p => p.State == VaultWithdrawalState.Waiting
                && (HeldSince(p) != null || HasRememberedPayment(p, vfxHeight, db))))
            {
                foreach (var part in allParts.Where(p => p.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned).OrderBy(p => p.Ref, StringComparer.Ordinal))
                {
                    part.CancelRequestedAtVfxHeight = vfxHeight;
                    if (part.State == VaultWithdrawalState.Waiting && HeldSince(part) == null) (part.WaitingReason, part.HeldSinceVfxHeight) = (PinBudgetWaitingReason, vfxHeight);
                    BtcAttestStore.SaveWithdrawal(part, db);
                }
                SCLogUtility.Log($"Bridge exit for burn {exit.BaseBurnTxHash}: its holder's cancel at block {vfxHeight} is taken; a part is held back, and the exit is closed at its turn, matched first.", "BtcWithdrawals.CancelExit()");
                return;
            }
            CancelExitNow(exit, allParts, vfxHeight, db);
        }

        /// <summary>An exit's record failed by its holder's cancel (CancelExitNow), so its burn is refunded.</summary>
        private static void MarkExitCancelled(VBTCBridgeBtcExitState exit, long vfxHeight)
        {
            exit.IsComplete = true;
            exit.BtcTxHash = $"{VBTCBridgeBtcExitState.FailedMarkerPrefix}cancelled@{vfxHeight}";
            VBTCBridgeBtcExitState.Update(exit);
        }

        /// <summary>Whether a control of the burn is waiting in the mempool, other than <paramref name="exceptHash"/>.</summary>
        internal static bool ExitControlInMempool(string burnHash, string? exceptHash) =>
            ControlledBurns.Naming(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, BurnKey(burnHash), exceptHash).Any();

        /// <summary>
        /// Whether a control waits in the mempool that <paramref name="control"/> does not go in beside: any other of the burn, but for a
        /// cancellation only another cancellation. A rate that waited kept the cancellation out for as long as its holder sent a higher
        /// one after each. None is taken while a cancellation waits, and a block takes one control of a burn, so at most the one rate that
        /// waited is mined before it.
        /// </summary>
        internal static bool ExitControlWaitsFor(ExitControl control, string? exceptHash) =>
            ControlledBurns.Naming(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, control.Action == CancelAction ? CancelledKey(control.BurnHash) : BurnKey(control.BurnHash), exceptHash).Any();

        private static string CancelledKey(string burnHash) => CancelAction + ":" + BurnKey(burnHash);

        /// <summary>The burn whose exit each waiting control is of, and once more for a cancellation, as one.</summary>
        internal static readonly WaitingKeys ControlledBurns = new(static (tx, height) => ParseExitControl(tx.Data, height) is not { } held ? null
            : held.Action == CancelAction ? new[] { BurnKey(held.BurnHash), CancelledKey(held.BurnHash) } : new[] { BurnKey(held.BurnHash) });

        /// <summary>The burn an exit to Bitcoin transaction redeems, or null.</summary>
        internal static string? ExitBurnOf(Transaction tx)
        {
            if (tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC) return null;
            try { return BurnKey((string?)ConsensusData.ParseObject(tx.Data, (Globals.LastBlock?.Height ?? 0) + 1)["BaseBurnTxHash"]); }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return null; }
        }
    }
}
