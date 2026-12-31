using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A bridge exit over a rewind. Its Bitcoin transactions may be signed, and one that was confirms whatever this chain does.
    /// It pays the part of the exit that asks its vault for that amount, so an exit of the burn made anew on another vault would
    /// pay the burn twice. Every node therefore holds an exit a payment of which may be signed (<see cref="Carried.ExitParts"/>)
    /// until each of those payments is taken for it on this chain, or can pay it no more (<see cref="MayYetPay"/>). Until then it goes back as it
    /// was signed or is made again with what those payments may pay on the same vaults for the same amounts (<see cref="ExitPartsToKeep"/>), no node
    /// takes one without it, or the cancellation of the exit, into its mempool or a block of its own, a caster looks for another producer than one whose draft has
    /// such a transaction (<see cref="DraftRefusal"/>), no caster agrees to a refund of the burn,
    /// no validator vouches on Base for giving back what such a payment may pay (<see cref="GiveBackRefusal"/>), and none signs for
    /// an exit that leaves it out (<see cref="PaidElsewhereRefusal"/>). These are
    /// this node's rules, not a block's: no block shows what was signed on a chain that was left.
    /// From <see cref="Globals.SignedExitPaymentSettlesHeight"/> the payment is booked for the exit's part (<see cref="BookExitPaymentAsync"/>).
    /// </summary>
    public static partial class SignedRequestCarry
    {
        /// <summary>One vault's part of a held exit, and the Bitcoin transactions fixed for it that may be signed.</summary>
        public sealed class ExitPart
        {
            public string Vault { get; set; } = string.Empty;
            public long Sats { get; set; }
            public List<ExitPayment> Payments { get; set; } = new();
        }

        public sealed class ExitPayment
        {
            public string Txid { get; set; } = string.Empty;
            public List<string> Coins { get; set; } = new();
        }

        /// <summary>
        /// The parts of the exit <paramref name="tx"/> made, read before a rewind takes them away, or null when none of its payments may
        /// be signed, it is not on watched vaults, or the state cannot say: that never stops a rewind, which may be the cure for that state.
        /// </summary>
        private static List<ExitPart>? PartsSignedFor(Transaction tx)
        {
            try
            {
                if (BtcWithdrawals.ExitBurnOf(tx) is not { Length: > 0 } burn || BtcWithdrawals.LiveExitOf(burn) is not { } exit || exit.ExitTxHash != tx.Hash) return null;
                var parts = BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight).Select(part => new ExitPart
                {
                    Vault = part.SmartContractUID, Sats = part.AmountSats,
                    Payments = part.Pins.Where(p => BtcWithdrawals.MayBeSigned(part, p)).Select(p => new ExitPayment { Txid = p.Txid, Coins = p.Inputs }).ToList(),
                }).ToList();
                return parts.Any(p => p.Payments.Count > 0) ? parts : null;
            }
            catch (Exception ex)
            {
                LogUtility.Log($"The Bitcoin transactions of bridge exit {tx.Hash} could not be read, so it is not held: {ex.Message}", "SignedRequestCarry.Hold()");
                return null;
            }
        }

        /// <summary>Writes down what a held exit may have been paid by, with what an earlier rewind that removed it had read.</summary>
        private static void KeepParts(Carried row, Transaction tx)
        {
            if (tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC || PartsSignedFor(tx) is not { } parts) return;
            row.ExitBurn = BtcWithdrawals.ExitBurnOf(tx);
            foreach (var before in row.ExitParts)
                if (parts.FirstOrDefault(p => p.Vault == before.Vault) is { } part)
                    part.Payments.AddRange(before.Payments.Where(b => part.Payments.All(p => p.Txid != b.Txid)));
            row.ExitParts = parts;
        }

        /// <summary>
        /// Whether a payment signed for a removed exit has confirmed or may still: false once Bitcoin shows another transaction in the
        /// place of one of its coins. A coin this chain does not know yet says nothing.
        /// </summary>
        private static bool MayConfirm(ExitPayment payment) =>
            BtcAttestStore.CoinsAt(payment.Coins).Values.All(c => c.Status != VaultCoinStatus.Spent || string.Equals(c.SpentByTxid, payment.Txid, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Whether a payment this validator signed settled another withdrawal or exit part of the vault than the one it was signed for, as the two are
        /// equal: it pays this one no more. What was signed for the other one may, and whoever signed that says so (<see cref="OwedAnothersPayment"/>). Every
        /// signer does from <see cref="Globals.SignedExitPaymentSettlesHeight"/> on, which none passes on an earlier version; below it this says no.
        /// </summary>
        internal static bool IsSpentOnAnother(string scUID, string txid, string signedFor) =>
            BtcWithdrawals.ExitsSettleBySignedPayment(Globals.LastBlock?.Height ?? 0)
                && BtcWithdrawals.SettledBy(BtcVaultKeys.VaultOf(scUID) ?? scUID, txid) is { } settled && BtcWithdrawals.SignedUnder(settled) is { } name
                && !FrostSignedWithdrawalEvidence.SamePayment(name, signedFor);

        /// <summary>
        /// A payment this validator signed for a settled withdrawal or exit part equal to <paramref name="owed"/>, which another payment settled, that may still
        /// pay (<see cref="MayStillPay(FrostSignedWithdrawalEvidence, string)"/>): it is owed to <paramref name="owed"/> then. One that spends a coin of <paramref name="with"/> cannot
        /// confirm beside a transaction of those coins, and is passed over. Null when there is none. Throws when the records cannot be read.
        /// Only a rewind leaves such a payment: it was signed on a chain that was left (<see cref="NoteSignedAbove"/>), or one from there settled what it was signed for.
        /// </summary>
        private static string? SignedForAnEqualOne(VaultWithdrawalRow owed, IEnumerable<string>? with = null)
        {
            NoteSignedBeforeMarks();
            var (vault, coins) = (owed.SmartContractUID, (with ?? Enumerable.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase));
            var signed = FrostSignedWithdrawalEvidence.LeftBehindOf(vault).Concat(BtcAttestStore.SettledByUnfixedTo(vault, owed.DestinationScriptHex).Where(row => BtcWithdrawals.PaidAlike(owed, row))
                .Select(BtcWithdrawals.SignedUnder).SelectMany(name => name == null ? new List<FrostSignedWithdrawalEvidence>() : FrostSignedWithdrawalEvidence.SignedFor(name, vault)));
            return signed.FirstOrDefault(e => e.BtcTxId.Length > 0 && !e.Outpoints.Any(coins.Contains) && MayStillPay(e, vault)
                && BtcWithdrawals.RowsSignedFor(e.WithdrawalRequestHash, vault).Any(settled => settled.State == VaultWithdrawalState.Settled && settled.SettledTxid != e.BtcTxId && BtcWithdrawals.PaidAlike(owed, settled))
                && BtcWithdrawals.SettledBy(vault, e.BtcTxId) == null)?.BtcTxId;
        }

        /// <summary>
        /// Before a rewind to <paramref name="height"/>: marks this validator's records of the transactions that the chain up to there has not fixed. Another chain may
        /// fix others in their place, and they can then confirm beside those (<see cref="SignedForAnEqualOne"/>). Throws when the records cannot be read or written.
        /// </summary>
        private static void NoteSignedAbove(long height)
        {
            // A store without the first block that goes may have others above it; where none goes (a restore at the tip), nothing is as new as the last that stays.
            var removedFrom = BlockchainData.StoredBlockTimeAt(height + 1) ?? BlockchainData.StoredBlockTimeAt(height) ?? 0;
            FrostSignedWithdrawalEvidence.NoteLeftBehind(removedFrom - ClocksApart, record =>
                !ChainHas(record, () => BtcAttestStore.WithdrawalsPinnedBy(record.VaultUID!, record.BtcTxId).Any(row => row.Pins.Any(p => p.Txid == record.BtcTxId && p.PinnedAtVfxHeight <= height))));
        }

        /// <summary>How far, in seconds, a validator's clock may be from that of a block's producer.</summary>
        private const long ClocksApart = 3_600;

        /// <summary>What <paramref name="has"/> says of the transaction of a signing record; that the chain does not have it when that cannot be read.</summary>
        private static bool ChainHas(FrostSignedWithdrawalEvidence record, Func<bool> has)
        {
            try { return has(); }
            catch (Exception ex)
            {
                LogUtility.Log($"Whether the chain has Bitcoin transaction {record.BtcTxId} could not be read: {ex.Message}", "SignedRequestCarry.ChainHas()");
                return false;
            }
        }

        /// <summary>Whether the state is being written anew, or was wiped by a restore that failed: it does not say what the chain has then.</summary>
        internal static bool StateIsNotWhole() =>
            BlockRollbackUtility.IsResetTreisRunning || SnapshotRestoreUtility.IsRestoreRunning || SnapshotRestoreUtility.StateDestroyedByFailedRestore;

        private static readonly object BeforeMarks = new();
        private static volatile LiteDatabase? _lookedThrough;
        /// <summary>The node was started again, for tests.</summary>
        internal static void StartedAgainForTests() => _lookedThrough = null;

        /// <summary>
        /// Once each time the store is opened, before this validator goes by the marks (<see cref="NoteSignedAbove"/>): marks its records of the transactions that the chain has not
        /// fixed for what they were signed for, or has only since long after they were signed. An earlier version went back without marking them, and may have run again since the
        /// last time. A rewind passes over a record that much older than what it takes away, so one fixed again later is marked here. Throws when the
        /// records cannot be read or written, or while the state is not whole.
        /// </summary>
        internal static void NoteSignedBeforeMarks()
        {
            var store = DbContext.DB_vBTC;
            if (store != null && ReferenceEquals(_lookedThrough, store)) return;
            lock (BeforeMarks)
            {
                if (store != null && ReferenceEquals(_lookedThrough, store)) return;
                static bool StillWhole() => !StateIsNotWhole() ? true : throw new InvalidOperationException("the state is not whole");
                StillWhole();
                FrostSignedWithdrawalEvidence.NoteLeftBehind(0, record => !BtcWithdrawals.IsSweepReference(record.WithdrawalRequestHash)
                    && !ChainHas(record, () => BtcWithdrawals.RowsSignedFor(record.WithdrawalRequestHash, record.VaultUID!).Any(row => row.Pins.Any(p =>
                        p.Txid == record.BtcTxId && !(BlockchainData.StoredBlockTimeAt(p.PinnedAtVfxHeight) > record.Timestamp + ClocksApart))))
                    && StillWhole()); // asked after the state: a restore that began since says so before it wipes that
                _lookedThrough = store;
            }
        }

        /// <summary>
        /// Makes that look, if it is still to be made, before <paramref name="tx"/> is judged under the mempool's admission lock: a cancellation is judged by the
        /// marks (<see cref="CancellationRefusal"/>), and every other transaction waited for the look with it. Asked wherever that lock is taken to admit one, before
        /// it is. One that cannot be made now is said there.
        /// </summary>
        internal static void LookBeforeAdmission(Transaction? tx)
        {
            if (tx?.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_CANCEL) return;
            try { NoteSignedBeforeMarks(); }
            catch (Exception ex) { LogUtility.Log($"The signing records could not be looked through before cancellation {tx.Hash} is judged: {ex.Message}", "SignedRequestCarry.LookBeforeAdmission()"); }
        }

        /// <summary>
        /// The payment this validator signed for an equal withdrawal or exit part of the vault that may pay the one <paramref name="txid"/> is fixed for in
        /// its place (<see cref="SignedForAnEqualOne"/>), or null. Asked before it signs that: whoever signed the payment that was taken for the
        /// equal one need not know of this, so its signers are the ones who see to it that no third is signed. Throws when the records cannot be read.
        /// </summary>
        internal static string? OwedAnothersPayment(string scUID, string? txid)
        {
            var asked = (txid ?? "").Trim().ToLowerInvariant();
            return asked.Length == 0 ? null : BtcAttestStore.WithdrawalsPinnedBy(BtcVaultKeys.VaultOf(scUID) ?? scUID, asked).Where(r => !r.IsSweep)
                .Select(r => SignedForAnEqualOne(r, r.Pins.Where(p => p.Txid == asked).SelectMany(p => p.Inputs))).FirstOrDefault(t => t != null);
        }

        /// <summary>
        /// Whether a payment signed for a part of a burn's removed exit may yet pay the burn: it can still confirm or has, and this chain has
        /// not paid that part, by it or another. One that settled an equal withdrawal or exit part of the vault is that one's; what was signed for that one may then pay
        /// this burn, there, and only who signed it knows of it. So the burn stays with its vault for as long as the chain
        /// would book such a payment (<see cref="BtcAttestRules.RememberedPaymentBlocks"/>), and is free after that.
        /// </summary>
        private static bool MayYetPay(string burn, ExitPart part, ExitPayment payment)
        {
            if (!MayConfirm(payment)) return false;
            if (BtcWithdrawals.LiveExitOf(burn) is { } exit && BtcAttestStore.Withdrawal(BtcWithdrawals.ExitRefOf(exit, part.Vault))?.State == VaultWithdrawalState.Settled) return false;
            return BtcWithdrawals.SettledBy(part.Vault, payment.Txid) is not { } settled || settled.LastModifiedHeight + BtcAttestRules.RememberedPaymentBlocks >= VBTCService.NextBlockHeight;
        }

        private static bool MayYetBePaid(string burn, ExitPart part) => part.Payments.Any(p => MayYetPay(burn, part, p));

        /// <summary>The parts of the exits of a burn held here that a payment signed for them may yet pay; those held first first. Throws when the store cannot be read.</summary>
        private static List<ExitPart> HeldPartsOf(string? burnId)
        {
            var c = Coll() ?? throw new System.IO.IOException("the vBTC store is not open");
            var burn = VBTCBridgeBtcExitState.NormalizeBurn(burnId);
            return c.Find(DbQuery.EQ(nameof(Carried.ExitBurn), burn)).ToList().Where(r => r.ExitBurn == burn).OrderBy(r => r.Id).SelectMany(r => r.ExitParts).Where(p => MayYetBePaid(burn, p)).ToList();
        }

        /// <summary>
        /// What an exit of a burn asks of which vaults when it is made again (sats by vault), whatever it asks of others; null when it is free to be made on
        /// any. A payment signed for the exit a rewind removed may still pay that, or has. Throws when what is held cannot be read.
        /// </summary>
        internal static Dictionary<string, long>? ExitPartsToKeep(string? burnId) =>
            HeldPartsOf(burnId) is { Count: > 0 } parts ? parts.GroupBy(p => p.Vault, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Sats, StringComparer.Ordinal) : null;

        /// <summary>
        /// Why this validator does not vouch on Base for a refund this chain has recorded, of a whole burn or of one vault's part of its exit, or null: a Bitcoin
        /// payment signed for that before a rewind may still confirm, or has. The burn would be given back and paid. So it would by the refund of any part while the exit
        /// this chain has leaves out a vault such a payment is on: that pays the burn what the part was to.
        /// </summary>
        internal static string? GiveBackRefusal(VBTCBridgeRefundState refund)
        {
            try
            {
                var held = HeldPartsOf(refund.BaseBurnTxHash);
                return (held.FirstOrDefault(p => refund.RefundId == refund.BaseBurnTxHash || refund.RefundId == VBTCBridgeRefundState.PartRefundId(refund.BaseBurnTxHash, p.Vault))
                    ?? LeftOutOf(BtcWithdrawals.LiveExitOf(refund.BaseBurnTxHash), held).FirstOrDefault()) is { } part
                    ? $"A Bitcoin payment signed for this burn before a rewind may still confirm, or has (vault {part.Vault}: {string.Join(", ", part.Payments.Select(p => p.Txid))}); it is not given back on Base until it cannot" : null;
            }
            catch (Exception ex)
            {
                LogUtility.Log($"What is held of burn {refund.BaseBurnTxHash} over a rewind could not be read: {ex.Message}", "SignedRequestCarry.GiveBackRefusal()");
                return "What this validator holds of the burn over a rewind could not be read; ask again in a moment";
            }
        }

        /// <summary>Of the parts held for a burn, those its exit on this chain does not ask their vault for, for that amount.</summary>
        private static IEnumerable<ExitPart> LeftOutOf(VBTCBridgeBtcExitState? exit, List<ExitPart> held)
        {
            if (held.Count == 0 || exit == null) return held;
            var asked = BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight).ToDictionary(p => p.SmartContractUID, p => p.AmountSats, StringComparer.Ordinal);
            return held.Where(p => asked.GetValueOrDefault(p.Vault) != p.Sats);
        }

        /// <summary>
        /// Why this validator signs no Bitcoin payment of <paramref name="exit"/>, or null: a payment signed for an exit of the burn that a
        /// rewind removed may still confirm, or has, on a vault this exit does not ask for that amount. It would pay the burn a second time.
        /// </summary>
        internal static string? PaidElsewhereRefusal(VBTCBridgeBtcExitState exit)
        {
            try
            {
                var paid = LeftOutOf(exit, HeldPartsOf(exit.BaseBurnTxHash)).Select(p => $"{p.Vault}: Bitcoin {string.Join(", ", p.Payments.Select(pay => pay.Txid))}").FirstOrDefault();
                return paid == null ? null : $"A payment signed for burn {exit.BaseBurnTxHash} before a rewind may still confirm, or has ({paid}), and this exit does not ask that vault for it; nothing else is signed for the burn until it cannot";
            }
            catch (Exception ex) { return $"What this validator holds over a rewind could not be read ({ex.Message}); no exit is signed until it can be"; }
        }

        /// <summary>
        /// Why this node takes a transaction about a burn's exit neither into its mempool nor into a block of its own, or null: while a payment signed
        /// for the exit a rewind removed may still confirm, or has, the exit is not cancelled, which would have the burn given back on
        /// Base as well, and it is made again only with what that may pay (<see cref="ExitPartsToKeep"/>).
        /// </summary>
        private static string? HeldExitRefusal(Transaction? tx) => HeldExitRefusal(tx, ExitPartsToKeep);

        private static string? HeldExitRefusal(Transaction? tx, Func<string?, Dictionary<string, long>?> partsToKeep)
        {
            if (!MakesOrControlsAnExit(tx)) return null;
            try
            {
                // Nothing held, as on nearly every node: its Data is not read.
                if (!(Coll() ?? throw new System.IO.IOException("the vBTC store is not open")).Exists(DbQuery.GT(nameof(Carried.ExitBurn), ""))) return null;
                if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL)
                    return BtcWithdrawals.ParseExitControl(tx.Data, VBTCService.NextBlockHeight) is { Action: BtcWithdrawals.CancelAction } cancel && partsToKeep(cancel.BurnHash) != null
                        ? "Validators may have signed a Bitcoin payment of this exit before the chain was rewound, and it may still confirm or has, so this node does not take its cancellation." : null;
                if (BtcWithdrawals.ExitBurnOf(tx) is not { Length: > 0 } burn || partsToKeep(burn) is not { } keep) return null;
                var asked = BtcWithdrawals.ExitPartsAsked(tx);
                return asked != null && keep.All(p => asked.GetValueOrDefault(p.Key) == p.Value) ? null
                    : "Validators may have signed a Bitcoin payment of this burn's exit on other vaults, or for other amounts, before the chain was rewound, and it may still confirm or has, so this node takes the exit only with that part of it as it was.";
            }
            catch (Exception ex)
            {
                LogUtility.Log($"Transaction {tx.Hash} not taken: what this node holds over a rewind cannot be read ({ex.Message}).", "SignedRequestCarry.HeldExitRefusal()");
                return "This node cannot read just now what it holds of this burn's exit over a rewind, so it does not take the transaction. Try again in a moment.";
            }
        }

        /// <summary>
        /// Why this caster looks for another producer first, or null: its draft makes or cancels an exit as this node takes it into no block of its own (<see cref="HeldExitRefusal"/>).
        /// Asked only as it chooses whom to vote for. A block the casters agreed on is signed and taken whatever this says: they may hold different exits, and the chain goes on.
        /// </summary>
        internal static string? DraftRefusal(Block draft)
        {
            // What is held of a burn is read once a draft, however often it is named there: nothing but its size was checked of the draft yet.
            var (looking, held) = (System.Diagnostics.Stopwatch.StartNew(), new Dictionary<string, Dictionary<string, long>?>(StringComparer.Ordinal));
            Dictionary<string, long>? PartsToKeep(string? burnId)
            {
                var burn = VBTCBridgeBtcExitState.NormalizeBurn(burnId);
                return held.TryGetValue(burn, out var parts) ? parts : held[burn] = ExitPartsToKeep(burn);
            }
            foreach (var tx in draft.Transactions ?? Enumerable.Empty<Transaction>())
            {
                if (!MakesOrControlsAnExit(tx)) continue;
                if (tx.Data?.Length > LedgerIntegrityRules.DefaultMaxTxSizeBytes) continue;       // no block can carry it, and its many locks take long to read
                if (HeldExitRefusal(tx, PartsToKeep) is { } why) return why;
                if (looking.ElapsedMilliseconds > LongestLookAtADraftMs) return null;
            }
            return null;
        }

        /// <summary>How long a caster looks through one draft: the checks of a round share a window of seconds, and a producer may send thousands of such transactions.</summary>
        internal const int LongestLookAtADraftMs = 1_000;

        private static bool MakesOrControlsAnExit(Transaction? tx) => tx?.TransactionType is TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC;

        /// <summary>
        /// A held exit to Bitcoin: let go once none of the payments that may be signed for it may yet pay it (<see cref="MayYetPay"/>): what this chain
        /// has of the burn by then, its exit paid or a part of it refunded, does not say that. Otherwise put back as it was signed until this chain has
        /// an exit of the burn; where it cannot go back so, too old for a block or its locks drawn by others, the casters take the burn up
        /// to make it again (<see cref="ExitPartsToKeep"/>). Returns the hash put back, or null.
        /// </summary>
        private static async Task<string?> ResubmitExitAsync(ILiteCollection<Carried> c, Carried row, Transaction held, bool letGoOnly)
        {
            if (row.ExitBurn is not { Length: > 0 } burn) return null;
            var name = $"The bridge exit {held.Hash} of burn {burn}";
            if (OverNow(c, row, name, () => !row.ExitParts.Any(p => MayYetBePaid(burn, p)))) return null;
            var atStake = $"A Bitcoin payment signed for it may confirm or has ({string.Join(", ", row.ExitParts.SelectMany(p => p.Payments.Select(pay => $"{p.Vault}: {pay.Txid}")))}). Until it is settled here the burn is paid by nothing else.";
            if (BtcWithdrawals.LiveExitOf(burn) is { } live)
            {
                if (!letGoOnly && PaidElsewhereRefusal(live) is { } elsewhere)
                    NotPutBack(c, row, name, $"this chain has another exit of the burn, {live.ExitTxHash}: {elsewhere}", overdue: true, atStake);
                return null;
            }
            // A rate that waits to be mined goes first: the exit then starts at it (Turn).
            if (letGoOnly || BtcWithdrawals.ExitInMempool(burn) || BtcWithdrawals.ExitControlInMempool(burn, null)) return null;
            var why = VBTCBridgeRefundState.IsBurnRefunded(burn) ? "this chain has refunded the burn" : HoldsGivenBack(burn, refundOnly: true) ? "a rewind removed the burn's refund as well, and it may have been given back on Base" : null;
            if (why == null)
            {
                why = await PutBackAsSignedAsync(held);
                if (why == null) return BackAs(row, name, held.Hash);
                // Its exit was final, so no caster may follow the burn any more.
                if (BtcWithdrawals.BurnOfExit(held) is { } asked && BtcWithdrawals.ExitPartsAsked(held) is { } parts)
                    await BurnExitConsensusService.TakeUpAgain(asked.BurnId, asked.Destination, parts.Values.Sum(), asked.Burner);
            }
            NotPutBack(c, row, name, why, HeldTooLong(row), atStake);
            return null;
        }

        /// <summary>
        /// Books a payment this validator signed for a burn's exit, where <paramref name="signedFor"/> names one on this chain and the
        /// chain did not take the payment for it (BtcPaymentBooking, version 3). False when it names none.
        /// </summary>
        private static async Task<bool> BookExitPaymentAsync(VaultPaymentRow payment, string signedFor, long height, List<string> put)
        {
            if (!signedFor.StartsWith(FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase)) return false;
            if (height < Globals.SignedExitPaymentSettlesHeight || BtcWithdrawals.ExitSignedFor(signedFor, payment.SmartContractUID) is not { } exit
                || BtcAttestTxValidator.BookingOfRequestInMempool(BtcPaymentBooking.NameOfExit(exit.BaseBurnTxHash), payment.SmartContractUID)) return true;
            string? rate = null;
            var why = BtcPaymentBooking.RefusalUnattested(exit.BaseBurnTxHash, payment, height, null);
            if (why != null && (rate = HighestHeldRate(exit.BaseBurnTxHash)) != null) why = BtcPaymentBooking.RefusalUnattested(exit.BaseBurnTxHash, payment, height, rate);
            Transaction? booking = null;
            if (why == null)
                (booking, why) = await SendBookingAsync(payment, BtcWithdrawals.ExitSigningReference(exit, payment.SmartContractUID),
                    attestations => BtcPaymentBooking.CreateForExit(exit.BaseBurnTxHash, payment.SmartContractUID, payment.Txid, attestations, rate));
            if (booking != null) put.Add(booking.Hash);
            else NoteNotBooked(payment, signedFor, why);
            return true;
        }

        /// <summary>The highest fee rate its holder signed for a burn's exit of those held here, as a booking carries it; null when none is.</summary>
        private static string? HighestHeldRate(string burnId)
        {
            var burn = VBTCBridgeBtcExitState.NormalizeBurn(burnId);
            return Held().Select(row => TransactionOf(row) is { TransactionType: TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL } tx ? BtcWithdrawals.ParseExitControl(tx.Data, row.RemovedAtHeight) : null)
                .Where(asked => asked?.Action == BtcWithdrawals.RateAction && VBTCBridgeBtcExitState.NormalizeBurn(asked.BurnHash) == burn)
                .MaxBy(asked => asked!.FeeRate) is { } highest ? BtcWithdrawals.ExitControlData(highest) : null;
        }

        /// <summary>The fee rate a removed booking of an exit's payment carried, as the transaction that asks for it: it may be the only trace of the rate the payment was signed at.</summary>
        private static Transaction? RateOfBooking(Transaction tx) =>
            BtcPaymentBooking.TryParse(tx.Data, out var booking, out _) && booking!.V == BtcPaymentBooking.ExitVersion && booking.Rate is { Length: > 0 } rate
                ? BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, rate, tx.Timestamp) : null;
    }
}
