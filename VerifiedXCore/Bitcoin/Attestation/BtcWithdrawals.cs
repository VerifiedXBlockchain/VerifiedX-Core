using LiteDB;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// A withdrawal from a vault the chain watches, from request to Bitcoin
    /// (docs/PLAN-vBTC-Bitcoin-Attestation.md, section 5). Everything here runs inside block application and is worked
    /// out from state, so every node takes each step at the same block. The requester sends one transaction, the
    /// request, and nothing after it.
    ///
    /// <list type="number">
    /// <item><b>Request</b> (unchanged transaction): the amount is debited from the requester at once.</item>
    /// <item><b>Pin</b>: in the same block, the Bitcoin transaction that will pay it is worked out from the vault's
    /// coins (<see cref="BtcCanonicalWithdrawal"/>) and recorded with its coins, which become Pinned. No transaction
    /// and no vote is needed for this: it is a function of state. A request the vault's free coins cannot pay yet
    /// waits, and is tried again whenever the vault's coins change.</item>
    /// <item><b>Sign</b>: the vault's signers sign exactly the pinned transaction (they refuse any other).</item>
    /// <item><b>Settle</b>: when a Bitcoin report shows the pinned transaction, the request is Completed. Nobody sends
    /// a "complete": Bitcoin is the completion.</item>
    /// <item><b>Void</b>: when a report shows a pinned coin spent by some other transaction, the pinned transaction can
    /// never confirm; the request is closed and the requester is refunded.</item>
    /// <item><b>Expiry</b>: a request that was never pinned is closed and refunded after 360 blocks. Safe because no
    /// pin means no signer has signed anything.</item>
    /// <item><b>Cancel</b>: the requester may cancel only while there is no pin, for the same reason; it takes effect
    /// at once, with no vote.</item>
    /// <item><b>Fee bump</b>: the requester of a pinned withdrawal that is not confirming may have it pinned again at a
    /// higher fee rate, on the same coins (BtcWithdrawals.FeeBump.cs).</item>
    /// <item><b>Release</b> and <b>takeover</b>: the ways out of a pinned withdrawal that still does not confirm
    /// (BtcWithdrawals.Escape.cs).</item>
    /// </list>
    /// </summary>
    public static partial class BtcWithdrawals
    {
        public static string RefOf(string requestHash, string scUID) => $"{requestHash}|{scUID}";

        // ── Rules checked by VerifyTX ───────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The least a withdrawal request takes from each watched vault it draws on, from Globals.WithdrawalMinimumHeight:
        /// 10,000 sats (0.0001 BTC). Below it the Bitcoin fee takes most of a payout anyway.
        /// </summary>
        public const long MinRequestSats = 10_000;

        /// <summary>
        /// Why a withdrawal transaction is refused on a vault the chain watches; null when it is not refused here
        /// (other vaults, other types, or a transaction these rules allow). Judged for the block at <paramref name="atHeight"/>,
        /// the next one when not given.
        /// </summary>
        public static string? Refusal(Transaction tx, long? atHeight = null)
        {
            try
            {
                switch (tx.TransactionType)
                {
                    case TransactionType.VBTC_V2_WITHDRAWAL_REQUEST:
                    {
                        var outflows = VBTCService.GetVbtcV2WithdrawalOutflows(tx, atHeight).Where(o => BtcAttestBalance.IsAttestedVault(Stored(o.ScUid))).ToList();
                        var watched = outflows.Select(o => o.ScUid).ToList();
                        if (watched.Count == 0) return null;
                        // A request is mined once. Mined again (a producer putting it in a block after the recent-blocks
                        // check has forgotten it, with the nonce rule off), its requester was debited a second time with
                        // no row to pay, expire or cancel, and a settled withdrawal's request was reopened (fourth review,
                        // round 2). A new request has a new hash.
                        foreach (var vault in watched)
                            if (BtcAttestStore.Withdrawal(RefOf(tx.Hash, Stored(vault)!)) != null)
                                return $"Withdrawal request {tx.Hash} on vault {vault} was mined before.";
                        // Nobody is debited for a transaction the vault's key holders can no longer sign (plan 8.8).
                        var cannotSignAt = new BtcVaultKeys.CannotSignAt(atHeight ?? (Globals.LastBlock?.Height ?? 0) + 1);
                        foreach (var vault in watched)
                            if (cannotSignAt.Refusal(Stored(vault)) is { } cannotSign)
                                return cannotSign;
                        var data = JObject.Parse(tx.Data);
                        var address = data["BTCAddress"]?.ToObject<string?>();
                        if (!BtcCanonicalWithdrawal.TryDestinationScript(address, out var script))
                            return $"The withdrawal's Bitcoin address is not an address on this network: {address}";
                        // Exactly the address, nothing around it: what is stored is what every reader parses.
                        if (address != address!.Trim())
                            return "The withdrawal's Bitcoin address has spaces around it.";
                        // The chain fixes a transaction that pays any kind of address, so what is left after the fee of
                        // the smallest one must be an output Bitcoin relays. A request below that could never be
                        // pinned: it would only hold its requester's vBTC until its window ran out.
                        var feeRate = data["FeeRate"]?.ToObject<long?>() ?? 0;
                        if (feeRate > BtcCanonicalWithdrawal.MaxFeeRate)
                            return $"A withdrawal's fee rate is at most {BtcCanonicalWithdrawal.MaxFeeRate} sat/vB; this one names {feeRate}.";
                        var judgedAt = atHeight ?? (Globals.LastBlock?.Height ?? 0) + 1;
                        foreach (var (vault, amount) in outflows)
                        {
                            var sats = (long)(amount * BtcAttestBalance.SatsPerBtc);
                            // From WithdrawalMinimumHeight each part waits as a row the retry passes read every block: a part
                            // too small to cost its requester anything held made those passes grow for almost nothing.
                            if (judgedAt >= Globals.WithdrawalMinimumHeight && sats < MinRequestSats)
                                return $"A withdrawal takes at least {MinRequestSats} sats from each vault it draws on; this one takes {sats} sats from vault {vault}.";
                            long fee;
                            try { fee = checked(BtcCanonicalWithdrawal.VSize(1) * feeRate); }
                            catch (OverflowException) { return "The withdrawal's fee rate is out of range."; }
                            if (feeRate > 0 && sats - fee < BtcCanonicalWithdrawal.DustSats)
                                return $"A withdrawal of {sats} sats from vault {vault} at {feeRate} sat/vB leaves less than {BtcCanonicalWithdrawal.DustSats} sats to pay: its Bitcoin transaction costs at least {fee} sats, taken out of the amount. Raise the amount or lower the fee rate.";
                        }
                        // A payment to the vault's own address cannot be told from its change: the vault's signers
                        // would refuse the transaction and the withdrawal would hold its coins without ever being paid.
                        foreach (var vault in watched)
                            if (VaultKeyCheckReads.HasScript(Stored(vault), script)) // once per vault in a check
                                return $"The withdrawal's Bitcoin address is the deposit address of vault {vault}, which it withdraws from. Bitcoin that is to stay in the vault is not withdrawn.";
                        return null;
                    }
                    case TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE:
                        return IsWatched(tx)
                            ? "A withdrawal from this vault is completed by the chain when Bitcoin shows its transaction; no completion transaction is accepted."
                            : null;
                    case TransactionType.VBTC_V2_WITHDRAWAL_VOTE:
                        return IsWatched(tx) ? "Withdrawals from this vault are not cancelled by vote." : null;
                    case TransactionType.VBTC_V2_COIN_PIN:
                        return FeeBumpRefusal(tx, atHeight ?? (Globals.LastBlock?.Height ?? 0) + 1, out _, out _, out _, out _);
                    case TransactionType.VBTC_V2_S3C_VAULT_MOVE:
                        return BtcVaultKeys.MoveRequestRefusal(tx, atHeight ?? (Globals.LastBlock?.Height ?? 0) + 1);
                    case TransactionType.VBTC_V2_WITHDRAWAL_CANCEL:
                    {
                        if (!IsWatched(tx)) return null;
                        var data = JObject.Parse(tx.Data);
                        var scUID = Stored(data["ContractUID"]?.ToObject<string?>());
                        var hash = data["WithdrawalRequestHash"]?.ToObject<string?>();
                        if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(hash)) return "A cancellation names its contract and its withdrawal request.";
                        var row = BtcAttestStore.Withdrawal(RefOf(hash, scUID));
                        if (row == null) return $"No withdrawal request {hash} is known on contract {scUID}.";
                        if (row.Requester != tx.FromAddress) return "Only the requester can cancel a withdrawal.";
                        // From Globals.WithdrawalMatchBudgetHeight a held row's cancel is taken once, and waits for its vault's turn (ApplyCancel).
                        if (row.State == VaultWithdrawalState.Waiting && row.CancelRequestedAtVfxHeight != null) return CancelTakenMessage;
                        return row.State switch
                        {
                            VaultWithdrawalState.Waiting => null,
                            VaultWithdrawalState.Pinned => "This withdrawal's Bitcoin transaction is fixed and may already be signed, so it cannot be cancelled. It completes when Bitcoin confirms it.",
                            VaultWithdrawalState.Held => $"Bitcoin transaction {row.HeldForTxid} took the coins this withdrawal was to be paid from, and a payment signed for it may have confirmed or still confirm, so it cannot be cancelled. It is refunded after block {row.HeldUntilVfxHeight} unless its key holders confirm one.",
                            _ => $"This withdrawal is already closed ({row.State}).",
                        };
                    }
                    default:
                        return null;
                }
            }
            catch (Exception ex)
            {
                // Applied, this answer skips the cancel: a fault of this node's storage counts as a lost write to the
                // withdrawal store, so the block is not taken as applied (validation, which only refuses, is unchanged).
                if (StateData.IsNodeLocalFault(ex)) VerifiedXCore.Extensions.DbExtensions.NoteFailure(DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS);
                return $"The withdrawal transaction could not be read: {ex.Message}";
            }
        }

        /// <summary>
        /// The Bitcoin address rules of a withdrawal request (see <see cref="Refusal"/>), with the same answers, for the
        /// routes that build a request before its requester signs it: an address that is not one on this network, one
        /// with spaces around it, or the deposit address of a watched vault it withdraws from is refused there, so a
        /// signer is never handed a transaction the chain will not accept. The routes apply them to every vault, a
        /// little stricter than the chain, which applies them only to watched vaults: an older vault's withdrawal to
        /// such an address could never be paid either. Null when the address passes.
        /// </summary>
        public static string? DestinationRefusal(string? address, IEnumerable<string?> vaults)
        {
            if (!BtcCanonicalWithdrawal.TryDestinationScript(address, out var script))
                return $"The withdrawal's Bitcoin address is not an address on this network: {address}";
            if (address != address!.Trim())
                return "The withdrawal's Bitcoin address has spaces around it.";
            foreach (var vault in vaults)
                if (BtcAttestBalance.IsAttestedVault(Stored(vault)) && BtcAttestStore.HasScript(Stored(vault), script))
                    return $"The withdrawal's Bitcoin address is the deposit address of vault {vault}, which it withdraws from. Bitcoin that is to stay in the vault is not withdrawn.";
            return null;
        }

        /// <summary>
        /// Whether <paramref name="txid"/> is the Bitcoin transaction fixed in state for this withdrawal: the only one
        /// a signer of the vault may sign for it. The reason when it is not.
        /// </summary>
        public static (bool Ok, string Reason) IsPinnedTransaction(string requestHash, string scUID, string txid) =>
            IsPinnedTransactionOf(RefOf(requestHash, Stored(scUID) ?? scUID), txid);

        /// <summary>As <see cref="IsPinnedTransaction"/>, for one vault's part of a bridge exit.</summary>
        public static (bool Ok, string Reason) IsPinnedExitTransaction(VBTCBridgeBtcExitState exit, string scUID, string txid) =>
            IsPinnedTransactionOf(ExitRefOf(exit, Stored(scUID) ?? scUID), txid);

        /// <summary>
        /// Whether a signer of the vault gives its share for <paramref name="txid"/> now: it is fixed in state for this
        /// withdrawal, and the block that fixed it has <see cref="BtcWithdrawalSigner.SettleBlocks"/> blocks on it.
        /// </summary>
        public static (bool Ok, string Reason) MaySign(string requestHash, string scUID, string txid) =>
            IsPinnedTransactionOf(RefOf(requestHash, Stored(scUID) ?? scUID), txid, Globals.LastBlock?.Height ?? 0);

        /// <summary>
        /// As <see cref="MaySign"/>, for one vault's part of a bridge exit; and not while a refund of its burn is held over a rewind, or
        /// a payment signed for the burn on another vault may still confirm.
        /// </summary>
        public static (bool Ok, string Reason) MaySignExit(VBTCBridgeBtcExitState exit, string scUID, string txid) =>
            (FROST.SignedRequestCarry.GivenBackRefusal(exit.BaseBurnTxHash) ?? FROST.SignedRequestCarry.PaidElsewhereRefusal(exit)) is { } paidOtherwise ? (false, paidOtherwise) : IsPinnedTransactionOf(ExitRefOf(exit, Stored(scUID) ?? scUID), txid, Globals.LastBlock?.Height ?? 0);

        private static (bool Ok, string Reason) IsPinnedTransactionOf(string reference, string txid, long? signingAtHeight = null)
        {
            var row = BtcAttestStore.Withdrawal(reference);
            if (row == null) return (false, "This withdrawal is not recorded for the vault in state");
            if (row.State != VaultWithdrawalState.Pinned)
                return (false, $"No Bitcoin transaction is fixed in state for this withdrawal ({row.State}); nothing may be signed for it");
            var pin = row.Pins.FirstOrDefault(p => !p.Dead && string.Equals(p.Txid, txid, StringComparison.OrdinalIgnoreCase));
            if (pin == null) return (false, "Only the Bitcoin transaction fixed in state for this withdrawal may be signed");
            if (signingAtHeight != null && row.CancelRequestedAtVfxHeight != null)
                return (false, row.IsBridgeExit
                    ? "Its exit's cancel is taken: it is closed at its turn, matched to the payments Bitcoin shows first; nothing is signed for it"
                    : "Its cancel is taken: it is closed at its vault's turn, matched to the payments Bitcoin shows first; nothing is signed for it");
            if (signingAtHeight != null && signingAtHeight.Value < pin.PinnedAtVfxHeight + BtcWithdrawalSigner.SettleBlocks)
                return (false, $"This transaction was fixed at block {pin.PinnedAtVfxHeight}; it is signed from block {pin.PinnedAtVfxHeight + BtcWithdrawalSigner.SettleBlocks}, once the block that fixed it has settled");
            if (signingAtHeight != null && VerifiedXCore.Services.Finality.BitcoinActRefusal(pin.PinnedAtVfxHeight) is { } notFinal)
                return (false, notFinal);
            return (true, "");
        }

        /// <summary>
        /// Whether <paramref name="txid"/> is a release fixed for this withdrawal: the one fixed transaction that pays
        /// nobody, every sat of it (less the fee) returning to the vault.
        /// </summary>
        public static bool IsPinnedRelease(string requestHash, string scUID, string txid)
        {
            var row = BtcAttestStore.Withdrawal(RefOf(requestHash, Stored(scUID) ?? scUID));
            return row != null && row.State == VaultWithdrawalState.Pinned
                && row.Pins.Any(p => !p.Dead && p.IsRelease && string.Equals(p.Txid, txid, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The script a pinned withdrawal pays, as state holds it (lowercase hex); null when there is no such
        /// withdrawal. The vault's signers check a transaction's outputs against this, not against an address parsed
        /// a second time.
        /// </summary>
        public static string? DestinationScriptOf(string requestHash, string scUID) =>
            NullIfEmpty(BtcAttestStore.Withdrawal(RefOf(requestHash, Stored(scUID) ?? scUID))?.DestinationScriptHex);

        /// <summary>As <see cref="DestinationScriptOf"/>, for one vault's part of a bridge exit.</summary>
        public static string? ExitDestinationScriptOf(VBTCBridgeBtcExitState exit, string scUID) =>
            NullIfEmpty(BtcAttestStore.Withdrawal(ExitRefOf(exit, Stored(scUID) ?? scUID))?.DestinationScriptHex);

        private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

        /// <summary>Whether a complete, cancel or vote transaction names a vault the chain watches.</summary>
        public static bool IsWatched(Transaction tx)
        {
            if (tx == null || string.IsNullOrEmpty(tx.Data)) return false;
            if (tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE && tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_CANCEL
                && tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_VOTE)
                return false;
            try { return BtcAttestBalance.IsAttestedVault(Stored(JObject.Parse(tx.Data)["ContractUID"]?.ToObject<string?>())); }
            catch (Exception ex)
            {
                // "Not watched" on a fault of this node's storage sends a block's apply down the other vault kind's path:
                // counted as a lost write to the withdrawal store, so that block is not taken as applied.
                if (StateData.IsNodeLocalFault(ex)) VerifiedXCore.Extensions.DbExtensions.NoteFailure(DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS);
                return false;
            }
        }

        /// <summary>The withdrawal a cancellation on a watched vault names, as this chain has it, or null.</summary>
        internal static VaultWithdrawalRow? CancelledBy(Transaction tx)
        {
            if (tx?.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_CANCEL || !IsWatched(tx)) return null;
            JObject data;
            try { data = VerifiedXCore.Utilities.ConsensusData.ParseObject(tx.Data, VBTCService.NextBlockHeight); }
            catch (Newtonsoft.Json.JsonException) { return null; } // refused for its text
            return Stored(data["ContractUID"]?.ToObject<string?>()) is { Length: > 0 } scUID && data["WithdrawalRequestHash"]?.ToObject<string?>() is { Length: > 0 } hash
                ? BtcAttestStore.Withdrawal(RefOf(hash, scUID)) : null;
        }

        /// <summary>
        /// Every Bitcoin transaction state has fixed for a payment of a vault the chain watches, live or dead: a withdrawal
        /// by its request hash, one vault's part of a bridge exit by its signing reference. Empty when state holds none.
        /// Of several exits a reference could name, <paramref name="txid"/> (the transaction asked for) says which.
        /// </summary>
        public static List<string> TxidsFixedFor(string scUID, string signingReference, string? txid = null)
        {
            // A signing session names its key; a later key of a vault has its own UID, and the rows are kept under the vault's.
            var vault = BtcVaultKeys.VaultOf(scUID) ?? scUID;
            vault = Stored(vault) ?? vault;
            VaultWithdrawalRow? row;
            if ((signingReference ?? "").StartsWith(VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var (exit, _, _) = VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.ResolveBtcExitForContract(signingReference!, vault, txid);
                row = exit == null ? null : BtcAttestStore.Withdrawal(ExitRefOf(exit, vault));
            }
            else
                // A withdrawal's row is named by its request and vault; a sweep's by its reference alone.
                row = BtcAttestStore.Withdrawal(RefOf(signingReference ?? "", vault)) ?? BtcAttestStore.Withdrawal(signingReference ?? "");
            return row?.Pins.Select(p => p.Txid).Where(t => !string.IsNullOrEmpty(t)).ToList() ?? new List<string>();
        }

        /// <summary>Every Bitcoin transaction state has fixed for one vault's part of an exit, live or dead.</summary>
        public static List<string> TxidsOfExitPart(VBTCBridgeBtcExitState exit, string scUID)
        {
            var vault = BtcVaultKeys.VaultOf(scUID) ?? scUID;
            vault = Stored(vault) ?? vault;
            return BtcAttestStore.Withdrawal(ExitRefOf(exit, vault))?.Pins.Select(p => p.Txid).Where(t => !string.IsNullOrEmpty(t)).ToList() ?? new List<string>();
        }

        /// <summary>The contract's UID as state holds it (a lookup ignores case; the tables here are keyed by the stored spelling).</summary>
        private static string? Stored(string? scUID) =>
            string.IsNullOrEmpty(scUID) ? scUID : SmartContractStateTrei.GetSmartContractHeader(scUID)?.SmartContractUID ?? scUID;

        // ── Block application ───────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A withdrawal request on a watched vault has just been applied (its row written, its amount debited): it is
        /// recorded. Its Bitcoin transaction is fixed once all of the block's transactions are applied
        /// (<see cref="OnBlockTransactionsApplied"/>).
        /// </summary>
        public static void OnRequestApplied(string? scUID, string requestHash, long vfxHeight, LiteDatabase? db = null)
        {
            try
            {
                scUID = Stored(scUID);
                if (string.IsNullOrEmpty(scUID) || !BtcAttestBalance.IsAttestedVault(scUID, db)) return;
                var request = VBTCWithdrawalRequest.GetByTransactionHash(requestHash, scUID);
                if (request == null)
                {
                    ErrorLogUtility.LogError($"Withdrawal request {requestHash} on {scUID} has no row to pin.", "BtcWithdrawals.OnRequestApplied()");
                    return;
                }
                var reference = RefOf(requestHash, scUID);
                if (BtcAttestStore.Withdrawal(reference, db) != null) return;

                var row = new VaultWithdrawalRow
                {
                    Ref = reference, SmartContractUID = scUID, RequestHash = requestHash, Requester = request.RequestorAddress,
                    AmountSats = (long)(request.Amount * BtcAttestBalance.SatsPerBtc), FeeRate = request.FeeRate,
                    RequestVfxHeight = vfxHeight, State = VaultWithdrawalState.Waiting,
                };
                if (BtcCanonicalWithdrawal.TryDestinationScript(request.BTCDestination, out var script))
                    row.DestinationScriptHex = script;
                else
                    row.WaitingReason = "the destination is not a Bitcoin address on this network";
                BtcAttestStore.SaveWithdrawal(row, db);
            }
            catch (Exception ex)
            {
                VerifiedXCore.Data.StateData.NoteApplyStepFailed(vfxHeight, ex);
                ErrorLogUtility.LogError($"Recording withdrawal {requestHash} on {scUID} failed: {ex}", "BtcWithdrawals.OnRequestApplied()");
            }
        }

        /// <summary>
        /// After a block's transactions: the withdrawals the block requested are fixed on coins, the one paying the
        /// higher Bitcoin fee rate first, then by reference. Each used to be fixed as its transaction was applied, so
        /// when two of a block asked for a vault's last free coin, the one its producer had placed first got it.
        /// The order a producer gives a block's transactions now decides nothing here. No catch around the whole: a
        /// failure counts against the block's application, as at the block's start.
        /// </summary>
        public static void OnBlockTransactionsApplied(long vfxHeight, LiteDatabase? db = null)
        {
            using var applying = new ApplyingPins(vfxHeight, db);
            if (!BtcAttestRules.Recording(vfxHeight)) return;
            Exception? failed = null;
            // Each vault's figures, coins and the coins a rate may take are read once for the block's requests
            // (RetryReadsOnce), not once per request and fee rate.
            using var reads = RetryReadsOnce(db);
            foreach (var requested in InTurn(BtcAttestStore.WaitingWithdrawalsRequestedAt(vfxHeight, db).Where(w => !w.IsBridgeExit)))
            {
                try
                {
                    // Read again: fixing an earlier one of the block may have changed what this one can have.
                    var row = BtcAttestStore.Withdrawal(requested.Ref, db);
                    BeginRowReads();
                    if (row != null) TryPin(row, vfxHeight, db);
                }
                catch (Exception ex)
                {
                    failed ??= ex;
                    ErrorLogUtility.LogError($"Fixing withdrawal {requested.Ref} on coins at block {vfxHeight} failed: {ex}", "BtcWithdrawals.OnBlockTransactionsApplied()");
                }
            }
            if (failed != null) throw new VerifiedXCore.Data.NodeStateFaultException($"a withdrawal requested in block {vfxHeight} could not be fixed on coins", failed);
        }

        /// <summary>
        /// A Bitcoin report has just changed vault coins. A pinned transaction that Bitcoin now shows settles its
        /// request; a pinned coin spent by anything else kills the transactions that needed it. Then the requests still
        /// waiting on the touched vaults are tried again, oldest first.
        /// </summary>
        public static void OnCoinsChanged(IReadOnlyList<BtcCoinEffect> effects, Transaction report, long vfxHeight, LiteDatabase? db = null)
        {
            using var applying = new ApplyingPins(vfxHeight, db);
            if (effects == null || effects.Count == 0) return;
            using var keyCheck = VaultKeyCheckReads.Open();
            try
            {
                using var rowReads = RowReadsOnce(db); // a row once until it is saved, not again for each of its coins
                var vaults = new SortedSet<string>(effects.Select(e => e.SmartContractUID), StringComparer.Ordinal);
                var unmatched = new Dictionary<string, long>(StringComparer.Ordinal); // AttributeSpend: transactions an earlier coin matched to nothing
                var (outerOpenRows, outerByVault, outerMatches, outerSpends) = (_reportOpenRows, _reportOpenRowsByVault, _reportMatches, _reportSpends);
                var (outerKept, outerSettledAlone, outerSettledAloneByRef, outerBudget) = (_reportKept, _reportSettledAlone, _reportSettledAloneByRef, _reportBudget);
                _reportKept = new HashSet<string>(StringComparer.Ordinal);
                _reportSettledAlone = new Dictionary<string, string>(StringComparer.Ordinal);
                _reportSettledAloneByRef = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
                _reportBudget = OpenReportBudget(vfxHeight, db); // from Globals.WithdrawalMatchBudgetHeight
                ReportBudgetUsedForTests = 0;
                ReportFiguresForTests = default;
                var outerHeight = _reportHeight;
                _reportHeight = vfxHeight;
                var openRows = _reportOpenRows = new Dictionary<string, ReportOpenRows>(StringComparer.Ordinal); // AttributeSpend: each vault's open rows, read once
                _reportOpenRowsByVault = new Dictionary<string, List<ReportOpenRows>>(StringComparer.Ordinal);
                _reportMatches = new Dictionary<string, ReportMatch>(StringComparer.Ordinal);
                _reportSpends = new Dictionary<string, (List<string>, long)>(StringComparer.Ordinal);
                var (outerNewPayments, outerCloses) = (_reportNewPayments, _reportCloses);
                _reportNewPayments = new BtcAttestStore.NewPayments(db);
                // From Globals.WithdrawalWorkInTurnsHeight what the spends close is closed after them, in turns (CloseTurns).
                var closes = _reportCloses = vfxHeight >= Globals.WithdrawalWorkInTurnsHeight ? new ReportCloses(db) : null;
                try
                {
                    foreach (var spend in effects.Where(e => e.IsSpend))
                    {
                        _reportNewPayments.Reading();
                        var coin = BtcAttestStore.Coin(spend.Outpoint, db);
                        if (coin == null) continue;
                        // What follows may read or write what the payments still to be written are part of.
                        if (coin.PinnedToRef != null || IsOfANewPayment(coin.SmartContractUID, spend.Txid)) WriteNewPayments();
                        // A further coin of a transaction that settled the row holding it, alone: nothing to write (SettledAloneEarlier).
                        if (SettledAloneEarlier(coin, spend)) continue;
                        // In turns, a transaction that settled a withdrawal settles no other by a further coin.
                        var paidOne = closes != null && PaidAlready(coin.SmartContractUID, spend.Txid, db);
                        if (coin.PinnedToRef == null)
                        {
                            // Not pinned: the Bitcoin left, nothing was owed for it (plan 5.7). Unless it is a transaction of a
                            // withdrawal that had stopped holding the coin (#262), or it pays an open one (payment attribution).
                            if (!paidOne) ShownWithoutAHolder(coin, spend, effects, report, vfxHeight, db, unmatched);
                            continue;
                        }

                        // Nearly always one withdrawal holds the coin. After a takeover several do, and Bitcoin has now
                        // confirmed the transaction of one of them (or of none).
                        var answered = false;
                        // A transaction that settled a row it alone has a pin of, written on this coin beside other holders: that row
                        // is not read again for the coin (it holds nothing now, and the transaction paid it), nor the transaction
                        // asked again whether it paid a row; the other holders are voided as before.
                        var settledAlone = SettledAloneOn(coin, spend);
                        // Or paid one by an earlier coin: the holders are then only asked whether they are held for a booking.
                        var paidBefore = closes != null && (paidOne || closes.HasAnswered(coin.SmartContractUID, spend.Txid));
                        var holders = closes == null ? HoldersOf(coin, db, except: settledAlone)
                            : closes.HoldersToAsk(coin, spend.Txid, paidBefore, except: settledAlone, vfxHeight);
                        foreach (var holder in holders)
                        {
                            var row = holder;
                            // One whose every transaction needs a coin spent before is as closed, whatever its turn: this one is only left for it.
                            var canConfirm = closes?.CanConfirm(row, closes.Spends(coin.SmartContractUID, spend.Txid, effects));
                            if (canConfirm is { Count: 0 })
                            {
                                closes!.Leave(coin);
                                continue;
                            }
                            // Two withdrawals to the same address for the same amount, on the same coins at the same fee,
                            // are the same Bitcoin transaction. It paid once: it answers the first, and is a foreign spend
                            // to the other.
                            // A transaction of its own that was voided pays it as well: a Bitcoin reorganisation dropped the spend
                            // that voided it (#262).
                            var shown = answered || paidBefore ? null : row.Pins.FirstOrDefault(p => !p.Dead && p.Txid == spend.Txid)
                                ?? row.Pins.FirstOrDefault(p => p.Dead && !p.IsRelease && p.Txid == spend.Txid);
                            if (shown != null)
                            {
                                answered = true;
                                closes?.Answered(coin.SmartContractUID, spend.Txid);
                                row = closes?.ToChange(row) ?? row;
                                if (shown.IsRelease) CloseReleased(row, shown, report, vfxHeight, db);
                                else
                                {
                                    Settle(row, spend.Txid, report, vfxHeight, db, byUnfixedPayment: shown.ByUnfixedPayment == true);
                                    NoteSettledInReport(row, coin.SmartContractUID, spend.Txid, db);
                                }
                                continue;
                            }
                            // Not one of its transactions, but it pays this holder what it is owed: the transaction its signers
                            // signed on a chain this node has left, confirming in place of the one fixed here (payment attribution).
                            // One transaction pays one: not a second holder, of another coin it spends, owed the same.
                            if (!answered && !paidBefore && settledAlone == null && BtcAttestRules.PaysByDestination(vfxHeight) && spend.Outputs != null && !PaidAlready(coin.SmartContractUID, spend.Txid, db)
                                && closes?.IsOfSeveralVaults(spend.Txid, effects) != true)
                            {
                                var (inputs, inputSats) = ReportSpendsOf(spend.Txid, coin.SmartContractUID, effects);
                                // Counted for the report's budget, and matched even once it is spent: the holder is voided otherwise.
                                ChargeReport(vfxHeight, db, PinMatchCharge);
                                bool? inPlaceOfAnother = null;
                                var ownScripts = ReportOwnScripts(coin.SmartContractUID, db, spend.Outputs);
                                var paid = PaidOutput(row, spend.Outputs, inputSats, vfxHeight, db, ownScripts)
                                    ?? PaidInPlaceOfAnother(row, spend.Txid, spend.Outputs, inputSats, vfxHeight, db, ownScripts, ref inPlaceOfAnother);
                                if (paid != null)
                                {
                                    answered = true;
                                    closes?.Answered(coin.SmartContractUID, spend.Txid);
                                    row = closes?.ToChange(row) ?? row;
                                    SettleByPayment(row, spend.Txid, spend.TxHex ?? "", inputs.ToList(), inputSats, spend.Outputs, paid, report, vfxHeight, db);
                                    NoteSettledInReport(row, coin.SmartContractUID, spend.Txid, db);
                                    continue;
                                }
                            }
                            var live = canConfirm ?? row.Pins.Where(p => !p.Dead).ToList();
                            IReadOnlyCollection<string> spent = closes != null ? closes.Spends(coin.SmartContractUID, spend.Txid, effects) : ReportSpendsOf(spend.Txid, row.SmartContractUID, effects).Inputs;
                            // The payment may be its own, at a fee the chain knows of no raise for.
                            bool PaysIt() => !answered && !paidBefore && spend.Outputs != null && !closes!.IsOfSeveralVaults(spend.Txid, effects)
                                && PaidOutput(row, spend.Outputs, ReportSpendsOf(spend.Txid, coin.SmartContractUID, effects).Sats, vfxHeight, db, ReportOwnScripts(coin.SmartContractUID, db, spend.Outputs), atLeastItsOwn: false) != null;
                            var held = TakenByAPaymentNeverFixed(row, live, spent, spend.Txid, vfxHeight, db) && (closes == null || closes.HoldsAtOnce(coin.SmartContractUID, spend.Txid, PaysIt));
                            if (held)
                            {
                                row = closes?.ToChange(row) ?? row;
                                foreach (var pin in row.Pins) pin.Dead |= !live.Any(p => p.Txid == pin.Txid);
                                HoldForBooking(row, spend.Txid, vfxHeight, db, freeInTurn: closes != null);
                            }
                            closes?.Leave(coin);
                            if (held || closes != null) continue;
                            foreach (var pin in row.Pins.Where(p => !p.Dead && p.Inputs.Contains(spend.Outpoint)))
                                pin.Dead = true;
                            // From Globals.WithdrawalMatchBudgetHeight counted for the report's budget, as writing a fix is (it is written
                            // whatever the budget: the coin is gone).
                            ChargeReport(vfxHeight, db, PinFixCharge);
                            if (row.Pins.All(p => p.Dead))
                                Close(row, VaultWithdrawalState.Void, vfxHeight, db,
                                    $"its coin {spend.Outpoint} was spent by another Bitcoin transaction ({spend.Txid})");
                            else
                                BtcAttestStore.SaveWithdrawal(row, db);
                        }
                        if (!answered && !paidOne && settledAlone == null)
                            ShownWithoutAHolder(coin, spend, effects, report, vfxHeight, db, unmatched);
                    }
                    WriteNewPayments();
                    if (closes != null) CloseHoldersAfterReport(closes.Coins, vfxHeight, db);
                    CloseWhatWaitsForLostCoins(effects, vfxHeight, db);
                }
                finally
                {
                    (_reportOpenRows, _reportOpenRowsByVault, _reportMatches, _reportSpends) = (outerOpenRows, outerByVault, outerMatches, outerSpends);
                    (_reportKept, _reportSettledAlone, _reportSettledAloneByRef, _reportBudget) = (outerKept, outerSettledAlone, outerSettledAloneByRef, outerBudget);
                    _reportHeight = outerHeight;
                    _reportCloses = outerCloses;
                    // Some are left only when the matching failed: found before that, they stay kept.
                    try { WriteNewPayments(); }
                    finally { _reportNewPayments = outerNewPayments; }
                }

                RetryWaiting(vaults, vfxHeight, db);
                // The retry has written its waiting reasons. Read the current rows before adding any holds.
                if (openRows.Count != 0) HoldDeferredExitParts(openRows, vfxHeight, db);
                // What a replaced key of these vaults now holds free (change of an earlier withdrawal, a late deposit) moves on.
                foreach (var vault in vaults)
                    PlanSweeps(vault, vfxHeight, db);
            }
            catch (Exception ex)
            {
                VerifiedXCore.Data.StateData.NoteWithdrawalStoreStepFailed(vfxHeight, ex); // settling writes the request rows
                ErrorLogUtility.LogError($"Settling withdrawals after Bitcoin report {report?.Hash} failed: {ex}", "BtcWithdrawals.OnCoinsChanged()");
            }
        }

        /// <summary>
        /// Bitcoin shows a transaction of a withdrawal that did not hold the coin it spends: one voided by a spend that a
        /// Bitcoin reorganisation later dropped (#262). A withdrawal still open is paid by it, and settled: its other
        /// transactions' coins are freed, so no validator signs them. One already paid or closed was paid again from the
        /// vault: nothing was owed for it, and the payment is recorded on it (<see cref="VaultWithdrawalRow.UnowedPaymentTxids"/>), unless
        /// what settled it may have been an equal withdrawal's: that one is paid by this (<see cref="PaidInPlaceOfAnother"/>).
        /// A transaction of no row at all pays the open row it matches, or is kept for one (payment attribution).
        /// </summary>
        private static void ShownWithoutAHolder(VaultCoinRow coin, BtcCoinEffect spend, IReadOnlyList<BtcCoinEffect> effects, Transaction report, long vfxHeight, LiteDatabase? db,
            Dictionary<string, long>? unmatched = null)
        {
            var ofARow = false;
            var owedToAnother = false;
            // Only a row with a pin of this transaction can match: those are read through the pin index (not every row of
            // the vault, in every state, once for each coin a transaction spends), and walked as before, state by state in
            // the enum's order, each state's rows as they stand when it is reached, by reference.
            // While none of them was saved, one with nothing to write for this coin is not read again for it: the row the
            // transaction settled is asked for each of the transaction's coins.
            var pinnedBy = RowsPinnedBy(coin.SmartContractUID, spend.Txid, db);
            bool AsRead() => StillStand(pinnedBy, coin.SmartContractUID, spend.Txid, db);
            List<VaultWithdrawalRow> ToLookAt(VaultWithdrawalState state)
            {
                var rows = new List<VaultWithdrawalRow>();
                foreach (var read in pinnedBy)
                {
                    if (AsRead())
                    {
                        if (read.State != state || !read.Pays.Any(coins => coins.Contains(spend.Outpoint))) continue;
                        ofARow = true;
                        if (read.SettledTxid == spend.Txid || read.NothingToWrite) continue;
                    }
                    if (BtcAttestStore.Withdrawal(read.Ref, db) is { } now && now.State == state) rows.Add(now);
                }
                return rows;
            }
            void NothingToWrite(VaultWithdrawalRow row) { if (AsRead()) pinnedBy.First(r => r.Ref == row.Ref).NothingToWrite = true; }
            foreach (var state in Enum.GetValues<VaultWithdrawalState>())
                foreach (var row in ToLookAt(state))
                {
                    var pin = row.Pins.FirstOrDefault(p => !p.IsRelease && p.Txid == spend.Txid && p.Inputs.Contains(spend.Outpoint));
                    if (pin == null) continue;
                    ofARow = true;
                    if (row.SettledTxid == spend.Txid) continue;
                    WriteNewPayments();
                    if (row.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned or VaultWithdrawalState.Held)
                    {
                        // One transaction pays one: two can have it, once by what it pays and once as whom it was signed for.
                        if (vfxHeight >= Globals.PaymentsOnOtherCoinsHeight && PaidAlready(coin.SmartContractUID, spend.Txid, db)) continue;
                        ErrorLogUtility.LogError($"Withdrawal {row.Ref} on {row.SmartContractUID} is paid by its earlier transaction {spend.Txid}, voided before by a spend Bitcoin no longer contains; its other transactions are given up.",
                            "BtcWithdrawals.ShownWithoutAHolder()");
                        // Held by its payment's coins as a settlement through them is, so that a rewind dropping this
                        // transaction too opens it again (from ShownPaymentHoldsItsCoinsHeight; before it, it stayed settled).
                        if (vfxHeight >= Globals.ShownPaymentHoldsItsCoinsHeight)
                            HoldItsPaymentsCoins(row, spend.Txid, pin.Inputs, db);
                        Settle(row, spend.Txid, report, vfxHeight, db, byUnfixedPayment: pin.ByUnfixedPayment == true);
                        continue;
                    }
                    // Not unowed, from SharedCoinReplacementHeight: a transaction that settled another withdrawal (after a takeover
                    // two can hold the same coins and have the same transaction) paid that one what it was owed, and one that paid
                    // an address of the vault itself (a re-key gave it the destination) left the Bitcoin in the vault.
                    if (vfxHeight >= Globals.SharedCoinReplacementHeight
                        && (PaidAlready(coin.SmartContractUID, spend.Txid, db) || PaysOwnVault(row, row.DestinationScriptHex, vfxHeight, db)))
                    {
                        NothingToWrite(row);
                        continue;
                    }
                    // Settled by a payment the chain never fixed, taken for it by what that pays: it may have been signed for an equal withdrawal
                    // that was not back yet, and this one, its own, is owed to that one instead (from SignedPaymentSettlesHeight). The same where
                    // this one is such a payment, and after a rewind the row's own confirmed first (from PaymentsOnOtherCoinsHeight).
                    if (vfxHeight >= Globals.SignedPaymentSettlesHeight && row.State == VaultWithdrawalState.Settled && (!row.IsBridgeExit || ExitsSettleBySignedPayment(vfxHeight)) && !row.IsSweep
                        && (row.Pins.Any(p => p.Txid == row.SettledTxid && p.ByUnfixedPayment == true) || vfxHeight >= Globals.PaymentsOnOtherCoinsHeight && pin.ByUnfixedPayment == true))
                    {
                        owedToAnother = true;
                        continue;
                    }
                    row.UnowedPaymentTxids ??= new List<string>();
                    if (row.UnowedPaymentTxids.Contains(spend.Txid, StringComparer.Ordinal))
                    {
                        NothingToWrite(row);
                        continue;
                    }
                    row.UnowedPaymentTxids.Add(spend.Txid);
                    BtcAttestStore.SaveWithdrawal(row, db);
                    ErrorLogUtility.LogError($"UNOWED PAYMENT: vault {row.SmartContractUID} paid withdrawal {row.Ref}{(row.IsBridgeExit ? $" (bridge exit {row.ExitBurnHash})" : "")} again: Bitcoin transaction {spend.Txid} confirmed after it was {row.State}{(row.SettledTxid != null ? $" by {row.SettledTxid}" : "")}. {pin.DestinationSats} sats left the vault for nothing owed.",
                        "BtcWithdrawals.ShownWithoutAHolder()");
                }
            if (!ofARow || owedToAnother)
                AttributeSpend(coin, spend, effects, report, vfxHeight, db, unmatched);
        }

        /// <summary>
        /// The requests still waiting on these vaults are tried again: their coins have changed. The one that pays the
        /// higher Bitcoin fee rate first, then the older. A coin that has just come back goes to the withdrawal most
        /// likely to confirm and give it back as change, and somebody who queues requests at a fee that never
        /// confirms does not get every coin a vault receives ahead of everybody else.
        /// </summary>
        private static void RetryWaiting(IEnumerable<string> vaults, long vfxHeight, LiteDatabase? db)
        {
            // The requests of this very block have their turn when all of its transactions are applied.
            // Each vault's figures, coins and payments are read once for its rows (RetryReadsOnce), not once per row.
            using (RetryReadsOnce(db))
                foreach (var vault in vaults)
                {
                    if (MatchBudgeted(vfxHeight, db))
                    {
                        RetryReportPageByPage(vault, vfxHeight, db);
                        continue;
                    }
                    foreach (var waiting in InTurn(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting, db).Where(w => w.IsBridgeExit || w.RequestVfxHeight != vfxHeight)))
                    {
                        BeginRowReads();
                        TryPin(waiting, vfxHeight, db);
                    }
                }
        }

        // A report over its allowance can keep a payment without matching it to a reopened exit part.
        // If the retry stopped short of it too, give that part a turn next block, even beyond the first page.
        private static void HoldDeferredExitParts(Dictionary<string, ReportOpenRows> openRows, long height, LiteDatabase? db)
        {
            using var reads = RetryReadsOnce(db);
            if (!MatchBudgeted(height, db) || _pinBudget!.ReportExitsDeferred) return;
            const int maxReads = 32;
            foreach (var (vault, rows) in openRows.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!MatchSpent(vault, height, db)) continue;
                foreach (var reference in rows.WaitingExitsAtKeptDestinations())
                {
                    if (_pinBudget.ReportExitReads >= maxReads)
                    {
                        // Wake the stored retry next block. Never reset a pass in progress. Exit parts
                        // go first there, and a refund still has to check kept payments before closing.
                        _pinBudget.ReportExitsDeferred = true;
                        if (BtcAttestStore.GetMeta(db) is { RetryPassAfter: null } meta)
                        {
                            meta.RetryPassAfter = RetryPassStart;
                            BtcAttestStore.SaveMeta(meta, db);
                        }
                        return;
                    }
                    _pinBudget.ReportExitReads++;
                    var part = BtcAttestStore.Withdrawal(reference, db);
                    if (part is not { State: VaultWithdrawalState.Waiting, IsBridgeExit: true } || HeldSince(part) != null) continue;
                    NoteWaiting(part, PinBudgetWaitingReason, height, db);
                    ChargeMatch(vault, PinCoinWriteCharge);
                }
            }
        }

        // From WithdrawalMatchBudgetHeight, leave the rest untouched for the regular retry pass. Close the
        // reader before writing. A row first given a tag during this report can move ahead of the cursor.
        private static void RetryReportPageByPage(string vault, long vfxHeight, LiteDatabase? db)
        {
            // Give the first request a place in the next block even if this vault got no turn at all.
            // Only one such handoff per vault and block. The rest are checked on demand before a refund.
            if (MatchSpent(vault, vfxHeight, db))
            {
                if (!(_pinBudget!.ReportHolds ??= new(StringComparer.Ordinal)).Add(vault)) return;
                var first = BtcAttestStore.ReportRetryPage(vault, null, 1, db).FirstOrDefault().Row;
                if (first != null && !first.IsBridgeExit && first.RequestVfxHeight != vfxHeight && Matchable(first, vfxHeight))
                {
                    NoteWaiting(first, PinBudgetWaitingReason, vfxHeight, db);
                    ChargeMatch(vault, PinCoinWriteCharge);
                }
                return;
            }
            const int page = 32;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            string? after = null;
            while (!MatchSpent(vault, vfxHeight, db))
            {
                var rows = BtcAttestStore.ReportRetryPage(vault, after, page, db);
                foreach (var (waiting, order) in rows)
                {
                    after = order;
                    if (!visited.Add(waiting.Ref)) continue;
                    if (waiting.IsBridgeExit || waiting.RequestVfxHeight != vfxHeight)
                    {
                        BeginRowReads();
                        TryPin(waiting, vfxHeight, db);
                    }
                    // Even a row passed over or given up before matching took a read.
                    ChargeMatch(vault, 1);
                    if (MatchSpent(vault, vfxHeight, db)) return;
                }
                if (rows.Count < page) return;
            }
        }

        /// <summary>The order waiting withdrawals are tried in: higher fee rate, then older, then by reference.</summary>
        private static IEnumerable<VaultWithdrawalRow> InTurn(IEnumerable<VaultWithdrawalRow> waiting) =>
            waiting.OrderByDescending(w => w.FeeRate).ThenBy(w => w.RequestVfxHeight).ThenBy(w => w.Ref, StringComparer.Ordinal);

        /// <summary>Tests only: the requests one block's start closes from Globals.CoinsInValueOrderHeight, when not as many as a block may carry.</summary>
        internal static int? ClosedPerBlockForTests { get; set; }

        // A request kept for a lower-fee pin still costs a look at its vault. Allow one block's
        // worth of distinct vaults and bound the walk even when all requests are on one vault.
        internal const int WindowVaultLimit = VerifiedXCore.Services.BlockWithdrawalCap.MaxWithdrawalsPerBlock;
        internal const int WindowRowLimit = HeldRowsBudget;
        internal static int? WindowVaultLimitForTests { get; set; }
        internal static int? WindowRowLimitForTests { get; set; }

        /// <summary>
        /// From the matching height resume at the last (height, reference), even if the row has
        /// since gone. Finish the original interval before taking in newly expired requests. That
        /// gives a kept row another turn even under a continuous stream of newer requests.
        /// Exit parts still come from the entire interval ending at this block.
        /// </summary>
        private static IEnumerable<VaultWithdrawalRow> WindowRequests(long before, int page, Func<bool> closesMore, LiteDatabase? db)
        {
            var prior = BtcAttestStore.GetMeta(db)?.Window;
            var end = prior?.Before ?? before;
            var from = prior?.Height ?? 0;
            var vaults = new HashSet<string>(StringComparer.Ordinal);
            var examined = 0;
            VaultWithdrawalRow? last = null;
            void Pause()
            {
                if (last == null || BtcAttestStore.GetMeta(db) is not { } meta) return;
                meta.Window = new WindowPass { Before = end, Height = last.RequestVfxHeight, After = last.Ref };
                BtcAttestStore.SaveMeta(meta, db);
            }
            while (BtcAttestStore.OldestWaitingRequests(from, end, page, db) is { Count: > 0 } requests)
            {
                foreach (var row in requests)
                {
                    if (prior != null && row.RequestVfxHeight == prior.Height && string.CompareOrdinal(row.Ref, prior.After) <= 0) continue;
                    if (!closesMore() || examined >= (WindowRowLimitForTests ?? WindowRowLimit)
                        || (vaults.Add(row.SmartContractUID) && vaults.Count > (WindowVaultLimitForTests ?? WindowVaultLimit)))
                    {
                        Pause();
                        yield break;
                    }
                    examined++;
                    last = row;
                    yield return row;
                }
                from = requests[^1].RequestVfxHeight + 1;
                if (from >= end || requests.Count < page) break;
                if (!closesMore() || examined >= (WindowRowLimitForTests ?? WindowRowLimit))
                {
                    // An exact page boundary must neither fetch another page nor leave a phantom pass.
                    if (BtcAttestStore.AnyWaitingRequests(from, end, db))
                    {
                        Pause();
                        yield break;
                    }
                    break;
                }
            }
            if (prior != null && BtcAttestStore.GetMeta(db) is { } finished)
            {
                finished.Window = null;
                BtcAttestStore.SaveMeta(finished, db);
            }
        }

        /// <summary>
        /// The rows still waiting past their window at a block's start, the oldest first, then by reference. From
        /// Globals.CoinsInValueOrderHeight the requests among them are read <paramref name="page"/> at a time, and no more once
        /// <paramref name="closesMore"/> says the block closes none: what is left to the next blocks is not read by this one. A bridge
        /// exit's parts are all read, as every block looks at each of them. From the matching height
        /// <see cref="WindowRequests"/> bounds the personal requests examined as well as those closed.
        /// </summary>
        internal static IEnumerable<VaultWithdrawalRow> PastTheirWindow(long vfxHeight, int page, Func<bool> closesMore, LiteDatabase? db)
        {
            var before = vfxHeight - VBTCWithdrawalRequest.EXPIRY_BLOCKS;
            if (vfxHeight < Globals.CoinsInValueOrderHeight)
            {
                foreach (var row in BtcAttestStore.WaitingWithdrawalsRequestedBefore(before, db).OrderBy(w => w.RequestVfxHeight).ThenBy(w => w.Ref, StringComparer.Ordinal))
                    yield return row;
                yield break;
            }
            IEnumerable<VaultWithdrawalRow> AllRequests()
            {
                var from = 0L;
                while (closesMore() && BtcAttestStore.OldestWaitingRequests(from, before, page, db) is { Count: > 0 } requests)
                {
                    foreach (var row in requests) yield return row;
                    from = requests[^1].RequestVfxHeight + 1;
                }
            }
            var exits = new Queue<VaultWithdrawalRow>(BtcAttestStore.WaitingExitPartsBefore(before, db));
            var personal = vfxHeight >= Globals.WithdrawalMatchBudgetHeight
                ? WindowRequests(before, page, closesMore, db) : AllRequests();
            foreach (var row in personal)
            {
                while (exits.TryPeek(out var exit) && (exit.RequestVfxHeight < row.RequestVfxHeight
                           || exit.RequestVfxHeight == row.RequestVfxHeight && string.CompareOrdinal(exit.Ref, row.Ref) < 0))
                    yield return exits.Dequeue();
                yield return row;
            }
            foreach (var exit in exits) yield return exit;
        }

        /// <summary>Before a block's transactions: requests that were never pinned and are past their window are closed and refunded.</summary>
        public static void OnBlockStart(long vfxHeight, LiteDatabase? db = null)
        {
            ForgetLargeVaultReads();
            OpenPinBudget(vfxHeight, db); // first: every try of this block counts against it
            using var applying = new ApplyingPins(vfxHeight, db);
            try
            {
                SignedWalk.TakeUpWrites(db ?? BtcAttestStore.Db);
                NoteHeldVaults(vfxHeight, db); // from Globals.WithdrawalMatchBudgetHeight, before any try of this block
                NoteCoins(vfxHeight, db); // from Globals.CoinsInValueOrderHeight, before any try of this block chooses from them
                CloseHoldersInTurns(vfxHeight, db); // from Globals.WithdrawalWorkInTurnsHeight, before any try: it frees coins
                var exits = new HashSet<string>(StringComparer.Ordinal);
                // Worked out once for all the waiting rows of a vault: closing one below changes coins' holders and status, never
                // a fixed row, the script a coin pays nor a vault's keys.
                var waitedForByVault = new Dictionary<string, long>(StringComparer.Ordinal);
                // From Globals.CoinsInValueOrderHeight as many as a block may carry, the oldest first, the rest by the next blocks:
                // what becomes of one withdrawal can end the wait of the requests kept for it all at once.
                var closed = 0;
                var most = vfxHeight >= Globals.CoinsInValueOrderHeight ? ClosedPerBlockForTests ?? VerifiedXCore.Services.BlockWithdrawalCap.MaxWithdrawalsPerBlock : int.MaxValue;
                closed += CloseHeldPastTheirWait(vfxHeight, most, db); // from Globals.SignedPaymentSettlesHeight, of the same number
                foreach (var row in PastTheirWindow(vfxHeight, most, () => closed < most, db))
                {
                    if (!row.IsBridgeExit)
                    {
                        if (closed >= most) continue;
                        if (HeldBackUntried(row, vfxHeight)) continue; // tried below, before the block that would close it
                        // Kept past its window while it is waiting for a withdrawal that pays less to stop moving,
                        // so that it can take that one's coins without having to be requested again.
                        if (!waitedForByVault.TryGetValue(row.SmartContractUID, out var waitedFor))
                            waitedForByVault[row.SmartContractUID] = waitedFor =
                                LowestRateWaitedFor(row.SmartContractUID, KeptFixedRows.Of(row.SmartContractUID, db), vfxHeight);
                        if (waitedFor < row.FeeRate && CanWaitForTakeover(row, vfxHeight)) continue;
                        if (CheckPaymentBeforeRefund(row, vfxHeight, db)) { closed++; continue; }
                        Close(row, VaultWithdrawalState.Expired, vfxHeight, db, $"it could not be pinned within {VBTCWithdrawalRequest.EXPIRY_BLOCKS} blocks ({row.WaitingReason})");
                        closed++;
                    }
                    else if (exits.Add($"{row.RequestHash}@{row.RequestVfxHeight}"))
                        ExpireExit(row, vfxHeight, db); // an exit is failed as a whole, once
                }
                RetryWaitingForTakeover(vfxHeight, db);
                RunLargeVaultTurn(vfxHeight, db); // from Globals.WithdrawalMatchBudgetHeight: one large vault's rows matched, before they are tried
                RetryHeldByPinBudget(vfxHeight, db); // from Globals.VaultPinBudgetHeight
                PayBackShares(vfxHeight, db); // from Globals.VaultShortfallSharedFromStartHeight
                RefundUnpaidExitParts(vfxHeight, db); // from Globals.ExitPartRefundHeight
                RaiseStuckExitFees(vfxHeight, db); // and sweeps' (plan 8.8)
                PlanAllSweeps(vfxHeight, db);
            }
            catch (Exception ex)
            {
                // Passed on: what this does is consensus state, and a failure here counts against the block's
                // application (it used to be swallowed, leaving this node with other withdrawals than its peers).
                VerifiedXCore.Data.StateData.NoteWithdrawalStoreStepFailed(vfxHeight, ex); // closing writes the request rows
                ErrorLogUtility.LogError($"Expiring unpinned withdrawals at {vfxHeight} failed: {ex}", "BtcWithdrawals.OnBlockStart()");
                throw;
            }
        }

        // A bounded report retry can leave a waiting row untouched. A change of backing can
        // make an older payment sufficient. Use the same window as ClaimRememberedPayment.
        private static bool HasRememberedPayment(VaultWithdrawalRow row, long height, LiteDatabase? db) =>
            height >= Globals.WithdrawalMatchBudgetHeight && height >= Globals.CoinsInValueOrderHeight
            && height >= Globals.VaultPinBudgetHeight && Matchable(row, height)
            && HasPaymentInWindow(row.SmartContractUID, height, db);

        private enum CancelCheck { Refund, Match, Wait }

        // Like a claim, a cancel reads the current window once per vault and block. Unlike
        // the closing pass each cancel walks the destination again, even on a warm node.
        private static CancelCheck CouldPayCancel(VaultWithdrawalRow row, long height, LiteDatabase? db)
        {
            var vault = row.SmartContractUID;
            var destination = row.DestinationScriptHex!;
            var since = height - BtcAttestRules.RememberedPaymentBlocks;
            var key = $"{since}|{vault}";
            var closes = MatchBudgeted(height, db) || MatchCountedOutsidePass(height, db) ? _pinBudget!.Closes : null;
            long Room() => (closes?.Room(vault) ?? long.MaxValue) - CloseCharge;
            if (PinBudgetSpent(height, db) || Room() < PinMatchCharge || IsLargeVault(vault, height, db))
                return CancelCheck.Wait;
            if (closes != null)
            {
                ChargeVaultKeys(vault, height, db);
                if (Room() < PinMatchCharge + (closes.Payments.Contains(key) ? 0 : PaymentWindowUnits(vault, height, db)))
                    return CancelCheck.Wait;
            }
            var set = PaymentsSeenSince(vault, since, height, db);
            var own = OwnScriptsOf(vault, db);
            var kept = KeptPaymentsCache.Reduced(set, destination, own);
            if (closes != null)
            {
                ChargePaymentsRead(vault, key, SizeOf(set), inPass: true);
                ChargeMatch(vault, PinMatchCharge + OpenPaymentsTo(row, kept, db) + OutputsTo(destination, kept) / OutputsPerUnit);
                if (Room() < 0) return CancelCheck.Wait;
            }

            CancelCheck Refund()
            {
                if (closes != null) ChargeMatch(vault, CloseCharge);
                return CancelCheck.Refund;
            }

            if (PaysOwnVault(row, destination, height, db, own)) return Refund();
            // The candidate contributes either to backing through a booking or to the
            // amount paid out. In either case its credit reduces the possible shortfall.
            var highest = OwedSats(row);
            var shared = SharesShortfall(row, height);
            var lowest = (shared ? highest : PayableSats(row)) - BtcCanonicalWithdrawal.DustSats;
            var floor = PayoutFloor(row, height);
            VaultShortfall? withoutBookings = null, exact = null;
            using var decision = new AwaitedScope();
            // A smaller candidate can spend the booking allowance before a direct match.
            // Visit them in the same order as a claim, regardless of the store's order.
            IEnumerable<VaultPaymentRow> ordered = PaymentIndexOffForTests
                ? kept.OrderBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal)
                : IndexOf(kept, RetryReadsOf(vault, db)).Ordered;
            foreach (var payment in ordered)
            {
                if (payment.Dropped || payment.ClaimedByRef != null || payment.Outputs == null) continue;
                var figures = PaymentOutputs.Of(payment.Outputs, payment.InputSats);
                foreach (var (amount, index) in figures.AmountsTo(destination))
                {
                    if (amount > highest || payment.Outputs[index].Sats < floor) continue;
                    if (amount >= lowest) return CancelCheck.Match;
                    if (!shared) continue;
                    withoutBookings ??= new VaultShortfall(OwnerFigure(vault, withBookings: false), BtcVaultKeys.BackingSats(vault, db));
                    if (withoutBookings.Value.Owner is not < 0M) continue;
                    var paidOut = figures.LeftTheVault(payment.Outputs, own);
                    if (withoutBookings.Value.BackingSats >= 0 && amount < lowest - ShareOf(withoutBookings.Value, highest, paidOut)) continue;
                    // Price the exact share only after its booking lookup fits. A partial answer
                    // is never used by ShortfallOf or by the refund decision.
                    if (exact == null)
                    {
                        if (closes != null)
                        {
                            var complete = TryAwaited(vault, height, db, out var read, allowance: Room());
                            ChargeMatch(vault, read.Charge);
                            if (!complete) return CancelCheck.Wait;
                        }
                        exact = ShortfallOf(vault, height, db);
                    }
                    var lost = CountedAsLost(vault, payment.Txid, payment.InputSats, payment.Outputs, height, db, own, figures);
                    if (amount >= lowest - ShareOf(exact.Value, highest, lost)) return CancelCheck.Match;
                }
            }
            return Refund();
        }

        // True when a remembered payment settles the row or the check must wait. No refund in either case.
        private static bool CheckPaymentBeforeRefund(VaultWithdrawalRow row, long height, LiteDatabase? db, bool cancel = false)
        {
            if (!HasRememberedPayment(row, height, db)) return false;
            return ChargingCloses(() =>
            {
                if (ClosesSpent(height, db, row.SmartContractUID)
                    || (cancel ? PinBudgetSpent(height, db) : ExpiryShareSpent(row, height, db))
                    || HeldForVaultTurn(row, height, db))
                {
                    if (cancel) row.CancelRequestedAtVfxHeight = height;
                    NoteWaiting(row, PinBudgetWaitingReason, height, db);
                    return true;
                }
                VaultShortfall? figure = null;
                ChargeMatch(row.SmartContractUID, CloseCharge);
                return ClaimRememberedPayment(row, height, db, ref figure, evenIfSpent: true);
            });
        }

        /// <summary>
        /// Applies a cancellation on a watched vault. True when the transaction was one (whether or not it changed
        /// anything), so the vote-based handler leaves it alone.
        /// </summary>
        public static bool ApplyCancel(Transaction tx, long vfxHeight, LiteDatabase? db = null)
        {
            using var applying = new ApplyingPins(vfxHeight, db);
            if (!IsWatched(tx)) return false;
            try
            {
                if (Refusal(tx, vfxHeight) != null) return true; // block validation refuses it (judged at this block, on a replay too); applied anyway it changes nothing
                var data = JObject.Parse(tx.Data);
                var row = BtcAttestStore.Withdrawal(RefOf(data["WithdrawalRequestHash"]!.ToObject<string>()!, Stored(data["ContractUID"]!.ToObject<string>())!), db);
                if (row != null && row.State == VaultWithdrawalState.Waiting)
                {
                    if (vfxHeight >= Globals.SignedPaymentSettlesHeight && HasRememberedPayment(row, vfxHeight, db))
                    {
                        var check = ChargingCloses(() => CouldPayCancel(row, vfxHeight, db));
                        if (check == CancelCheck.Refund)
                        {
                            Close(row, VaultWithdrawalState.Cancelled, vfxHeight, db, CancelledWhy);
                            return true;
                        }
                        if (check == CancelCheck.Wait)
                        {
                            row.CancelRequestedAtVfxHeight = vfxHeight;
                            if (HeldSince(row) != null) BtcAttestStore.SaveWithdrawal(row, db);
                            else NoteWaiting(row, PinBudgetWaitingReason, vfxHeight, db);
                            return true;
                        }
                    }
                    // A held row can still be paid by a payment in the window. Only then does the
                    // cancel need to wait for the vault's turn. A report in this block can change the answer.
                    if (vfxHeight >= Globals.WithdrawalMatchBudgetHeight && HeldSince(row) != null
                        && HasPaymentInWindow(row.SmartContractUID, vfxHeight, db))
                    {
                        row.CancelRequestedAtVfxHeight = vfxHeight;
                        BtcAttestStore.SaveWithdrawal(row, db);
                        return true;
                    }
                    if (CheckPaymentBeforeRefund(row, vfxHeight, db, cancel: true)) return true;
                    Close(row, VaultWithdrawalState.Cancelled, vfxHeight, db, CancelledWhy);
                }
            }
            catch (Exception ex)
            {
                VerifiedXCore.Data.StateData.NoteWithdrawalStoreStepFailed(vfxHeight, ex); // closing writes the request row
                ErrorLogUtility.LogError($"Cancelling a withdrawal ({tx.Hash}) failed: {ex}", "BtcWithdrawals.ApplyCancel()");
            }
            return true;
        }

        /// <summary>
        /// The one rule for whether a row is held back by the block's budget, and since when: a waiting row with
        /// <see cref="PinBudgetWaitingReason"/> (what the retries and the expiry go by), since <see cref="VaultWithdrawalRow.HeldSinceVfxHeight"/>,
        /// or, for one held back before Globals.WithdrawalMatchBudgetHeight (which wrote no height), since that height. Null when not held.
        /// </summary>
        internal static long? HeldSince(VaultWithdrawalRow row) =>
            row.State == VaultWithdrawalState.Waiting && row.WaitingReason == PinBudgetWaitingReason
                ? row.HeldSinceVfxHeight ?? Globals.WithdrawalMatchBudgetHeight
                : null;

        /// <summary>
        /// What mining a cancel of the withdrawal does, for the wallet's answers before it is mined: closed and refunded at once; or, from
        /// Globals.WithdrawalMatchBudgetHeight for a held withdrawal with a payment in the window, taken and closed at its vault's turn a
        /// block or a few later, paid instead of refunded when Bitcoin already shows a payment of it (ApplyCancel).
        /// </summary>
        public static string CancelOutcome(string? scUID, string? requestHash)
        {
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            if (height < Globals.WithdrawalMatchBudgetHeight) return "When it is mined the withdrawal is closed and its vBTC returned at once; no vote is held.";
            var held = BtcVaultView.Row(scUID, requestHash) is { } row && HeldSince(row) != null;
            return held
                ? "This withdrawal is held back by its block's budget. If the vault has no recent payment to check, the vBTC is returned when the cancel is mined. Otherwise the withdrawal is closed at its vault's turn. A matching payment settles it. If none matches, the vBTC is returned in full. No vote is held."
                : "When the cancel is mined, the node checks for a Bitcoin payment before returning the vBTC. A matching payment settles the withdrawal. If the check has to wait, the withdrawal is closed at its vault's turn. No vote is held.";
        }

        internal const string CancelTakenMessage = "This withdrawal's cancellation is already taken: it is closed at its vault's next turn, settled if Bitcoin shows a payment of it and refunded otherwise.";

        private const string CancelledWhy = "its requester cancelled it before it was pinned";

        /// <summary>
        /// A row whose cancel was taken (<see cref="VaultWithdrawalRow.CancelRequestedAtVfxHeight"/>), at its vault's turn: matched to the
        /// vault's kept payments first, so one that pays it settles it; otherwise cancelled and refunded in full. Never fixed on coins.
        /// While the block's allowance for closes is spent (<see cref="CloseAllowance"/>) it stays held for the next block. True when it
        /// was settled.
        /// </summary>
        private static bool ResolveCancelTaken(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db)
        {
            // A report later in this block is not the next vault turn. Leave the
            // recorded cancel for that turn even if a few units remain for closes.
            if (vfxHeight >= Globals.SignedPaymentSettlesHeight && row.CancelRequestedAtVfxHeight == vfxHeight)
                return false;
            // Within the closes' allowance (CloseAllowance), not the vault's share: closes never hold back the vault's other rows.
            // A large vault's row without a standing mark: closed at its vault's turn, when it has been matched to every payment.
            if (ClosesSpent(vfxHeight, db, row.SmartContractUID) || ChargingCloses(() => HeldForVaultTurn(row, vfxHeight, db)))
            {
                NoteWaiting(row, PinBudgetWaitingReason, vfxHeight, db);
                return false;
            }
            return ChargingCloses(() =>
            {
                VaultShortfall? figure = null;
                if (ClaimRememberedPayment(row, vfxHeight, db, ref figure, evenIfSpent: true)) return true;
                ChargeMatch(row.SmartContractUID, CloseCharge);
                Close(row, VaultWithdrawalState.Cancelled, vfxHeight, db, CancelledWhy);
                return false;
            });
        }

        /// <summary>
        /// What closing a waiting row counts for the closes' allowance (from Globals.WithdrawalMatchBudgetHeight): it writes the row, its
        /// request and the requester's refund (no coins: a waiting row holds none), four writes of a coin's charge.
        /// </summary>
        internal const int CloseCharge = 4 * PinCoinWriteCharge;

        // ── Steps ───────────────────────────────────────────────────────────────────────────────────────────

        private static bool TryPin(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db, bool periodicRetry = false)
        {
            if (!MatchBudgeted(vfxHeight, db)) return TryPinRow(row, vfxHeight, db, periodicRetry);
            var budget = _pinBudget!;
            var before = budget.Used;
            var result = TryPinRow(row, vfxHeight, db, periodicRetry);
            if (budget.Used > before)
            {
                var key = (row.SmartContractUID, budget.InRetry);
                budget.Tries[key] = budget.Tries.GetValueOrDefault(key) + budget.Used - before;
            }
            return result;
        }

        private static bool TryPinRow(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db, bool periodicRetry)
        {
            if (row.IsBridgeExit)
            {
                if (vfxHeight < Globals.CoinsInValueOrderHeight) return TryPinExitUnlessInVain(row, vfxHeight, db);
                // From that height it shares what the pass keeps, dropped before it writes (TryPinExit).
                if (!FirstTryOfExit(row)) return false;
                return TryPinExit(row, vfxHeight, db); // with the exit's other vaults, or not at all
            }
            if (row.State != VaultWithdrawalState.Waiting || string.IsNullOrEmpty(row.DestinationScriptHex)) return false;
            if (row.CancelRequestedAtVfxHeight != null) return ResolveCancelTaken(row, vfxHeight, db); // never fixed on coins once its cancel is taken
            VaultShortfall? figure = null; // the vault's figures, read once for this row: nothing below writes before its share is set
            // From Globals.WithdrawalMatchBudgetHeight, with the block's budget spent, not even matched to the kept payments: held back.
            // Checking a standing mark can itself spend the last unit. Remember admission before checking it.
            var triedInFull = MatchBudgeted(vfxHeight, db) && !MatchSpent(row.SmartContractUID, vfxHeight, db);
            if (MatchHeldBack(row, vfxHeight, db))
            {
                NoteWaiting(row, PinBudgetWaitingReason, vfxHeight, db);
                return false;
            }
            // From the height a row whose matching the budget had room for is tried in full, though its own matching spent the rest
            // (its charge alone can be more than a block's budget): otherwise it is matched in every block and never tried.
            // Matching and the two checks below it read the keys even when this request never reaches coin selection.
            // The row that had room at entry finishes its match even if its own keys spend the last unit.
            if (triedInFull) ChargeVaultKeys(row.SmartContractUID, vfxHeight, db);
            if (ClaimRememberedPayment(row, vfxHeight, db, ref figure, evenIfSpent: triedInFull)) return true; // paid already, by a transaction the chain had not seen a request for
            // Both the block's start and a later report can settle a payment already made.
            // Leave an expired held request to close without fixing new coins. The periodic
            // retry still gives every waiting row its last try, even if resumed in a later block.
            if (!periodicRetry && vfxHeight >= Globals.WithdrawalMatchBudgetHeight && vfxHeight % BtcAttestRules.TakeRetryBlocks != 0
                && ClosesUntried(row, vfxHeight) && (HeldBackUntried(row, vfxHeight) || row.WaitingReason == PastItsWindowReason))
                return false;
            // Not fixed on a key that cannot sign any more (plan 8.8): pinned, it could be neither paid nor given up; waiting,
            // it expires and its requester is refunded.
            if (CannotSignRead(row.SmartContractUID, db) is { } cannotSign) // once per pass
            {
                NoteWaiting(row, cannotSign, vfxHeight, db);
                return false;
            }
            if (OwnVaultDestination(row, vfxHeight, db) is { } ownVault)
            {
                NoteWaiting(row, ownVault, vfxHeight, db);
                return false;
            }
            // The block's tries have read their share of vault coins (from Globals.VaultPinBudgetHeight): fixed on coins later.
            // Only choosing coins is held back: a payment Bitcoin already shows for it is claimed above, so a row it paid is
            // never left waiting, where its requester could cancel it and be refunded as well.
            if (PinBudgetSpent(vfxHeight, db) && !triedInFull)
            {
                NoteWaiting(row, PinBudgetWaitingReason, vfxHeight, db);
                return false;
            }
            ChargePinWork(vfxHeight, PinTryCharge);
            if (WaitsForCoinReads(row.SmartContractUID, vfxHeight, db))
            {
                NoteWaiting(row, PinBudgetWaitingReason, vfxHeight, db, forCoinReads: true);
                return false;
            }
            ChargeVaultRead(row.SmartContractUID, vfxHeight, db);
            row.ShortfallShareSats = ShareLeftUnpaid(row, figure ??= ShortfallOf(row.SmartContractUID, vfxHeight, db), 0);
            var tx = BtcCanonicalWithdrawal.Build(row.SmartContractUID, row.DestinationScriptHex, PayableSats(row), row.FeeRate, vfxHeight, out var reason, db);
            if (tx == null)
            {
                // The free coins cannot pay it. Coins held by withdrawals that have stopped moving may (plan 5.5), looked through
                // later once the block has read its share of them.
                if (HeldRowsSpent(row.SmartContractUID, vfxHeight, db))
                {
                    NoteWaiting(row, PinBudgetWaitingReason, vfxHeight, db);
                    return false;
                }
                tx = BtcCanonicalWithdrawal.BuildTaking(row.SmartContractUID, row.DestinationScriptHex, PayableSats(row), row.FeeRate, vfxHeight, out var takenFrom, out _, db);
                if (tx == null)
                {
                    NoteWaiting(row, reason, vfxHeight, db);
                    return false;
                }
                SCLogUtility.Log($"vBTC withdrawal {row.RequestHash} on {row.SmartContractUID} is fixed on coins held by {string.Join(", ", takenFrom)}, unconfirmed for {BtcAttestRules.StuckPinBlocks} blocks or more: Bitcoin transaction {tx.Txid} at {row.FeeRate} sat/vB. Whichever confirms is paid; the other is refunded.",
                    "BtcWithdrawals.TryPin()");
            }
            PinInPass(row, tx, vfxHeight, db); // drops what the pass kept, all but the coins a takeover may take (less these)
            return true;
        }

        /// <summary>
        /// Why a withdrawal or exit part is not fixed on coins now: its destination is an address of the vault that pays
        /// it. Mining checked the vault's addresses as they stood then; a re-key adds one later. Fixed, its payment and its
        /// change would go to the same address, which the vault's signers cannot tell apart, so they would never sign it
        /// and its coins would stay held. Waiting, it holds nothing and is cancelled or expires and is refunded. Null when
        /// it may be fixed, and before <see cref="Globals.WithdrawalDestinationRecheckHeight"/>.
        /// </summary>
        private static string? OwnVaultDestination(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.WithdrawalDestinationRecheckHeight || string.IsNullOrEmpty(row.DestinationScriptHex)) return null;
            return BtcAttestStore.HasScript(row.SmartContractUID, row.DestinationScriptHex, db)
                ? $"its Bitcoin destination is an address of vault {row.SmartContractUID}, which pays it; a payment there cannot be told from the vault's change"
                : null;
        }

        /// <summary>What a withdrawal's or exit part's Bitcoin transaction pays out of the vault: its amount less its share of the vault's shortfall.</summary>
        internal static long PayableSats(VaultWithdrawalRow row) => row.AmountSats - Math.Max(0, row.ShortfallShareSats);

        private static void NoteWaiting(VaultWithdrawalRow row, string? reason, long vfxHeight, LiteDatabase? db, bool forCoinReads = false)
        {
            if (row.WaitingReason == reason)
            {
                if (!forCoinReads || row.WaitsForCoinReads != null) return;
                row.WaitsForCoinReads = true; // held already, for something else: it keeps its place
                if (!KeepNote(row, vfxHeight, db)) BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
                return;
            }
            row.WaitsForCoinReads = forCoinReads ? true : null;
            // From Globals.WithdrawalMatchBudgetHeight, when it was first held back by the budget (HeldInTurn); none once it waits for anything else.
            if (vfxHeight >= Globals.WithdrawalMatchBudgetHeight)
                // A row waiting again for its large vault's turn keeps the place its mark held; not one held past its window, which its turn still tries (ClosesUntried).
                row.HeldSinceVfxHeight = reason != PinBudgetWaitingReason ? null
                    : row.MatchMark is { } mark && mark.Since < vfxHeight && !(vfxHeight >= Globals.CoinWaitsCountedHeight && PastItsWindow(row, vfxHeight)) ? mark.Since : vfxHeight;
            else if (row.HeldSinceVfxHeight != null && reason != PinBudgetWaitingReason) row.HeldSinceVfxHeight = null;
            row.WaitingReason = reason;
            if (reason == PinBudgetWaitingReason) EnterIfUnmarked(row, vfxHeight, db, save: false); // a large vault's: into the turns, saved below
            if (KeepNote(row, vfxHeight, db)) return;
            BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
        }

        /// <summary>Records a transaction as the one that pays this row, and holds its coins for it.</summary>
        /// <remarks><paramref name="vaultsOfCoins"/>, when given, is told the vault of each coin it holds (PinInPass).</remarks>
        private static void Pin(VaultWithdrawalRow row, BtcCanonicalTx tx, long vfxHeight, LiteDatabase? db, HashSet<string>? vaultsOfCoins = null)
        {
            PinOrderForTests?.Add((vfxHeight, row.Ref));
            if (CheckFixesAgainstKeptForTests) CheckNotPaidAlready(row, "fixed on coins", vfxHeight, db);
            ChargePinWork(vfxHeight, PinFixCharge + PinCoinWriteCharge * tx.Inputs.Count);
            foreach (var outpoint in tx.Inputs)
            {
                var coin = BtcAttestStore.Coin(outpoint, db)!;
                vaultsOfCoins?.Add(coin.SmartContractUID);
                var pinned = Copy(coin);
                if (coin.Status == VaultCoinStatus.Pinned && coin.PinnedToRef != null && coin.PinnedToRef != row.Ref)
                {
                    // Taken from a withdrawal that stopped moving: both hold it until Bitcoin confirms one of them.
                    pinned.AlsoPinnedTo = (coin.AlsoPinnedTo ?? new List<string>()).Where(r => r != row.Ref).Append(row.Ref).ToList();
                }
                else
                {
                    pinned.Status = VaultCoinStatus.Pinned;
                    pinned.PinnedToRef = row.Ref;
                }
                BtcAttestStore.SaveCoin(pinned, coin, db);
            }
            row.Pins.Add(new VaultPin
            {
                Txid = tx.Txid, TxHex = tx.TxHex, Inputs = tx.Inputs, DestinationSats = tx.DestinationSats, ChangeSats = tx.ChangeSats,
                FeeSats = tx.FeeSats, FeeRate = row.FeeRate, PinnedAtVfxHeight = vfxHeight,
            });
            row.State = VaultWithdrawalState.Pinned;
            row.WaitingReason = null;
            row.ReopenedAtBitcoinHeight = 0; // a part fixed again after its wait (#262)
            BtcAttestStore.SaveWithdrawal(row, db);
        }

        private static void Settle(VaultWithdrawalRow row, string txid, Transaction report, long vfxHeight, LiteDatabase? db, bool byUnfixedPayment = false)
        {
            // Its transaction paid an address of its own vault (a re-key gave the vault that address after the row was
            // fixed): the Bitcoin is still the vault's, and nothing was paid. Closed unpaid as a release is, its requester
            // refunded less the Bitcoin fee that transaction cost; an exit part is void, as when its coin is spent elsewhere.
            if (!row.IsSweep && PaysOwnVault(row, row.DestinationScriptHex, vfxHeight, db))
            {
                var why = $"Bitcoin transaction {txid} paid its destination, an address of vault {row.SmartContractUID} itself: nothing left the vault";
                var shown = row.Pins.FirstOrDefault(p => p.Txid == txid);
                if (!row.IsBridgeExit && shown != null)
                {
                    CloseReleased(row, shown, report, vfxHeight, db, why);
                    return;
                }
                foreach (var pin in row.Pins) pin.Dead = true; // every one spends the coins this one spent
                // From Globals.VaultFeesBookedHeight its fee is kept on the part: booked, and taken off what it gives back (VoidExitPart).
                if (vfxHeight >= Globals.VaultFeesBookedHeight && shown != null) row.OwnVaultFeeSats = shown.FeeSats;
                Close(row, VaultWithdrawalState.Void, vfxHeight, db, why);
                return;
            }
            row.State = VaultWithdrawalState.Settled;
            row.SettledTxid = txid;
            row.ClosedAtVfxHeight = vfxHeight;
            // Paid: a cancel taken before is spent. Kept, a rewind that drops the payment would leave the row pinned and never signed.
            row.CancelRequestedAtVfxHeight = null;
            NoteShareToReturn(row, txid, vfxHeight, db);
            BtcAttestStore.SaveWithdrawal(row, db);
            ReleasePinnedCoins(row, db); // those of the request's other transactions; the ones this transaction spent are Spent already
            CloseWhatRestedOnItsOtherTransactions(row, txid, vfxHeight, db);
            if (row.IsBridgeExit)
            {
                SettleExitPart(row, txid, report, vfxHeight, db);
                return;
            }
            if (row.IsSweep)
            {
                SettleSweep(row, txid, vfxHeight, db);
                return;
            }

            var request = VBTCWithdrawalRequest.GetByTransactionHash(row.RequestHash, row.SmartContractUID);
            if (request == null)
                // Every withdrawal recorded here was recorded from its request's row (OnRequestApplied), and that row is never
                // deleted: it is gone only by a fault of this node's store. Settled without it, the owner's add-back was
                // missing here alone and this node judged the owner's debits apart from its peers. A storage fault:
                // OnCoinsChanged reports it, the block is not applied and blocks are held until the state is rebuilt.
                throw new System.IO.IOException($"Withdrawal {row.Ref} settled by {txid} but its request row is missing.");
            // Completed is what the owner's balance adds back (VBTCWithdrawalRequest.GetCompletedWithdrawalAmount): the
            // Bitcoin has left the vault's coins in this same block, so the two always move together.
            var wasCompleted = request.IsCompleted && request.Status == VBTCWithdrawalStatus.Completed;
            request.Status = VBTCWithdrawalStatus.Completed;
            request.IsCompleted = true;
            request.BTCTxHash = txid;
            request.CompletionTxHash = report?.Hash;
            request.CompletionTimestamp = report?.Timestamp;
            VBTCWithdrawalRequest.Save(request, true);
            if (!wasCompleted) VaultFigures.AddCompleted(row.SmartContractUID, request.Amount, db);
            // From Globals.SweepRateRingHeight its rate joins the sweep rate's samples. From VaultAccountingV3Height not for a
            // payment by a transaction state did not fix for it: the rate on its row is the one requested, not anything
            // Bitcoin was paid, so anyone paying one large withdrawal could raise every re-keyed vault's sweep rate.
            if (byUnfixedPayment && vfxHeight >= Globals.VaultAccountingV3Height) VaultFigures.OnWithdrawalUnpaid(row, db); // and any sample it left goes
            else VaultFigures.OnWithdrawalPaid(row, db);
            VBTCWithdrawalRequest.SaveCompletionRecord(request.TransactionHash, request.SmartContractUID, report?.Hash, report?.Timestamp); // the report is its completion
            NoteOnLocalRecord(request, completed: true);
            SCLogUtility.Log($"vBTC withdrawal {row.RequestHash} on {row.SmartContractUID} completed by Bitcoin transaction {txid} (reported in {report?.Hash}).", "BtcWithdrawals.Settle()");
        }

        /// <summary>Closes a request that will never be paid (void, expired, cancelled): its coins are freed and its requester refunded.</summary>
        private static void Close(VaultWithdrawalRow row, VaultWithdrawalState state, long vfxHeight, LiteDatabase? db, string why)
        {
            if (CheckFixesAgainstKeptForTests && state is VaultWithdrawalState.Cancelled or VaultWithdrawalState.Expired) CheckNotPaidAlready(row, $"closed {state}", vfxHeight, db);
            OnClosingForTests?.Invoke(row, db);
            CountClosing(row);
            row.State = state;
            row.ClosedAtVfxHeight = vfxHeight;
            row.WaitingReason = why;
            BtcAttestStore.SaveWithdrawal(row, db);
            ReleasePinnedCoins(row, db);
            CloseWhatRestedOnItsOtherTransactions(row, null, vfxHeight, db);
            if (row.IsBridgeExit)
            {
                VoidExitPart(row, vfxHeight, db, why);
                return;
            }
            if (row.IsSweep)
            {
                // Nothing was debited for a sweep: its coins are free again and the next sweep takes what is left.
                SCLogUtility.Log($"Vault {row.SmartContractUID}: sweep {row.Ref} closed ({state}): {why}.", "BtcWithdrawals.Close()");
                return;
            }

            var request = VBTCWithdrawalRequest.GetByTransactionHash(row.RequestHash, row.SmartContractUID);
            if (request == null)
            {
                // The row here holds the requester and the amount: the refund does not depend on the other table.
                var owed = (row.AmountSats - TakeBackReturnedShare(row, db)) / BtcAttestBalance.SatsPerBtc;
                var written = StateData.RefundVbtcWithdrawalEscrow(row.SmartContractUID, row.Requester, owed);
                ErrorLogUtility.LogError($"Withdrawal {row.Ref} closed ({state}) but its request row is missing; {owed} refunded to {row.Requester} from the attested record ({(written ? "written" : "NOT written")}).", "BtcWithdrawals.Close()");
                return;
            }
            if (request.IsCompleted) return;
            request.Status = VBTCWithdrawalStatus.Cancelled;
            request.IsCompleted = true;
            VBTCWithdrawalRequest.Save(request, true);
            // What was already paid back to the requester of its share (it was settled, the share was paid back, and a
            // Bitcoin reorganisation deeper than the share's wait then undid the settlement) is not refunded a second time.
            var refund = request.Amount - TakeBackReturnedShare(row, db) / BtcAttestBalance.SatsPerBtc;
            if (refund > 0M && !StateData.RefundVbtcWithdrawalEscrow(row.SmartContractUID, request.RequestorAddress, refund))
                ErrorLogUtility.LogError($"Refund of {refund} to {request.RequestorAddress} on {row.SmartContractUID} could not be written.", "BtcWithdrawals.Close()");
            NoteOnLocalRecord(request, completed: false);
            SCLogUtility.Log($"vBTC withdrawal {row.RequestHash} on {row.SmartContractUID} closed ({state}): {why}. {refund} refunded to {request.RequestorAddress}.", "BtcWithdrawals.Close()");
        }

        /// <summary>
        /// A withdrawal is decided: one of its transactions confirmed, or none can any more. Every other transaction
        /// fixed for it spends the same coins and can now never confirm, so a coin one of them once created (it had
        /// confirmed, in a block a Bitcoin reorganisation then dropped) will never exist again. A withdrawal pinned on
        /// such a coin could never be paid and, being pinned, could never be cancelled or expire; it is closed and
        /// refunded here, and its requester can ask again. Reached only after a deep reorganisation.
        /// From Globals.PaymentsOnOtherCoinsHeight each report's spends tell it instead (<see cref="CloseWhatWaitsForLostCoins"/>): a
        /// withdrawal settled by an equal one's payment has transactions on other coins, which can still confirm.
        /// </summary>
        private static void CloseWhatRestedOnItsOtherTransactions(VaultWithdrawalRow row, string? confirmedTxid, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight >= Globals.PaymentsOnOtherCoinsHeight) return;
            // Looked for at once: nearly always none of them is there. What is closed below makes no coin orphaned, nor any other.
            var orphaned = BtcAttestStore.CoinsAt(row.Pins.Where(p => p.Txid != confirmedTxid)
                    .SelectMany(p => new[] { BtcAttestStore.OutpointKey(p.Txid, 0), BtcAttestStore.OutpointKey(p.Txid, 1) }), db)
                .Where(c => c.Value.Status == VaultCoinStatus.Orphaned).Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (orphaned.Count == 0) return;
            foreach (var lost in row.Pins.Where(p => p.Txid != confirmedTxid))
                for (var vout = 0; vout <= 1; vout++) // a payment's change is output 1; a release's only output is 0
                {
                    if (!orphaned.Contains(BtcAttestStore.OutpointKey(lost.Txid, vout))) continue;
                    var coin = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(lost.Txid, vout), db);
                    if (coin == null || coin.Status != VaultCoinStatus.Orphaned) continue;
                    CloseHoldersOfLost(coin, HoldersOf(coin, db), lost.Txid, confirmedTxid ?? "another transaction", vfxHeight, db);
                }
        }

        /// <summary>The transactions that need a coin which can never exist are dead; a withdrawal with no other is closed and refunded.</summary>
        private static void CloseHoldersOfLost(VaultCoinRow coin, List<VaultWithdrawalRow> holders, string madeBy, string lostTo, long vfxHeight, LiteDatabase? db)
        {
            foreach (var holder in holders)
            {
                foreach (var pin in holder.Pins.Where(p => !p.Dead && p.Inputs.Contains(coin.Outpoint)))
                    pin.Dead = true;
                if (holder.Pins.All(p => p.Dead))
                    Close(holder, VaultWithdrawalState.Void, vfxHeight, db,
                        $"its coin {coin.Outpoint} can never exist: Bitcoin transaction {madeBy}, which would create it, lost to {lostTo}");
                else
                    BtcAttestStore.SaveWithdrawal(holder, db);
            }
        }

        /// <summary>
        /// The wallet's own record of a vault (present only on nodes whose wallet holds it; display only, never read by
        /// consensus) stops showing a withdrawal as active when the chain ends it, and lists it once paid: what the
        /// completion transaction's handler does for vaults the chain does not watch.
        /// </summary>
        private static void NoteOnLocalRecord(VBTCWithdrawalRequest request, bool completed)
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            try
            {
                var local = VBTCContractV2.GetContract(request.SmartContractUID);
                if (local == null) return;
                if (completed)
                {
                    local.WithdrawalHistory ??= new List<VBTCWithdrawalHistory>();
                    if (!local.WithdrawalHistory.Any(h => h.RequestHash == request.TransactionHash))
                        local.WithdrawalHistory.Add(new VBTCWithdrawalHistory
                        {
                            RequestHash = request.TransactionHash, CompletionHash = request.CompletionTxHash ?? "", BTCTransactionHash = request.BTCTxHash ?? "",
                            Amount = request.Amount, BTCDestination = request.BTCDestination, RequestTime = request.Timestamp,
                            CompletionTime = request.CompletionTimestamp ?? 0, FeeRate = request.FeeRate,
                        });
                    VBTCContractV2.KeepNewestHistory(local);
                }
                if (local.ActiveWithdrawalRequestHash == request.TransactionHash)
                {
                    local.WithdrawalStatus = completed ? VBTCWithdrawalStatus.Completed : VBTCWithdrawalStatus.None;
                    local.ActiveWithdrawalRequestHash = null;
                    local.ActiveWithdrawalAmount = 0;
                    local.ActiveWithdrawalBTCDestination = null;
                    local.ActiveWithdrawalFeeRate = 0;
                    local.ActiveWithdrawalRequestTime = 0;
                }
                VBTCContractV2.UpdateContract(local);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The wallet's record of vault {request.SmartContractUID} could not be updated after withdrawal {request.TransactionHash} ended: {ex.Message}", "BtcWithdrawals.NoteOnLocalRecord()");
            }
        }

        private static void ReleasePinnedCoins(VaultWithdrawalRow row, LiteDatabase? db)
        {
            // The coins are read at once and written at once, and each other withdrawal that holds some of them is read once, not
            // once for each coin.
            using var rowReads = RowReadsOnce(db);
            var outpoints = row.Pins.SelectMany(p => p.Inputs).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); // as the store tells them apart
            var coins = BtcAttestStore.CoinsAt(outpoints, db);
            var freed = new List<(VaultCoinRow, VaultCoinRow)>();
            foreach (var outpoint in outpoints)
            {
                var coin = coins.GetValueOrDefault(outpoint);
                if (coin == null || coin.Status != VaultCoinStatus.Pinned || !RefsOn(coin).Contains(row.Ref, StringComparer.Ordinal)) continue;
                // The row is closed already, so it is no longer among the coin's holders. A coin another withdrawal
                // holds too (a takeover) stays pinned, for that one.
                var next = Copy(coin);
                if (!SetHolders(next, db))
                    next.Status = VaultCoinStatus.Unspent;
                freed.Add((next, coin));
            }
            BtcAttestStore.SaveCoinHolders(freed, db);
        }

        private static VaultCoinRow Copy(VaultCoinRow c) => c.Copy();
    }
}
