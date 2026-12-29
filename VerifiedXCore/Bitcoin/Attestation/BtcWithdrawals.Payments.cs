using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Payment attribution, from the VREE height (<see cref="BtcAttestRules.PaysByDestination"/>). A withdrawal or exit part
    /// was paid only as the exact Bitcoin transaction state had fixed for it. After a deep VFX rewind the chain the node is
    /// on has not seen the request, so the transaction its signers already signed (T) is unknown to it; the request mined
    /// again is fixed on whatever coins are free then (T'). When T confirmed it was a foreign spend: the request was voided
    /// and refunded, or left stuck, and the vault had paid for nothing recorded.
    ///
    /// Only the vault's key can spend its coins, so a transaction that spends them and pays an open withdrawal's or exit
    /// part's destination the amount it owes, less the fee the transaction itself paid, was signed by the vault's
    /// threshold for that payment. It settles the payment, as the fixed transaction would have: the coin's holder first,
    /// otherwise the oldest open one on the vault; one transaction pays one. Its transaction goes on the row as a pin and
    /// the coins it spent are written as held by the row, so a Bitcoin rewind that drops its block reopens the payment the
    /// way it reopens any other. A payment nothing was open for is kept (<see cref="VaultPaymentRow"/>) and claimed by the
    /// request or exit part applied later for that destination and amount, instead of fixing a second transaction.
    /// </summary>
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// The output of a transaction that pays this row, or null. The script is the row's destination; the amount is the
        /// row's less the fee the transaction paid, read from the transaction (every input of a vault-key transaction is a
        /// recorded vault coin), allowing the dust top-up the builder takes out of the payout, and never above the amount.
        /// Every attribution of a payment to a row asks here, and an output to the row's own vault is never its payment
        /// (<see cref="PaysOwnVault"/>). <paramref name="atLeastItsOwn"/> false: a payout below the row's own transactions'
        /// (<see cref="PaysAtLeastItsOwn"/>) is its payment too, for a payment whose fee is judged by what the requester signed; an
        /// exit part's is still at least its share of the holder's least payout.
        /// </summary>
        internal static BtcTxOutput? PaidOutput(VaultWithdrawalRow row, IReadOnlyList<BtcTxOutput>? outputs, long inputSats, long vfxHeight, LiteDatabase? db, bool atLeastItsOwn = true)
        {
            if (outputs == null || outputs.Count == 0 || row.IsSweep || string.IsNullOrEmpty(row.DestinationScriptHex)) return null;
            var feeSats = inputSats - outputs.Sum(o => o.Sats);
            if (feeSats < 0) return null; // not every input is a coin this layer knows: the fee cannot be read
            foreach (var output in outputs)
            {
                if (!string.Equals(output.ScriptHex, row.DestinationScriptHex, StringComparison.OrdinalIgnoreCase) || output.Sats < BtcCanonicalWithdrawal.DustSats) continue;
                var amount = output.Sats + feeSats;
                if (amount > OwedSats(row) || amount < PayableSats(row) - BtcCanonicalWithdrawal.DustSats) continue; // first: it reads nothing
                if (PaysOwnVault(row, output.ScriptHex, vfxHeight, db)) continue;
                if (atLeastItsOwn ? PaysAtLeastItsOwn(row, output.Sats, vfxHeight) : output.Sats >= row.MinPayoutShareSats) return output;
            }
            return null;
        }

        /// <summary>
        /// From <see cref="Globals.TakeoverPayoutBoundHeight"/>: whether <paramref name="paidSats"/> to the row's destination is
        /// at least what the row's own fixed transactions pay it (the least of them, its most raised) and, for an exit part, at
        /// least its share of the holder's minimum payout. The fee of a transaction the chain did not fix for the row was
        /// bounded only by the row's amount: a withdrawal that took a stuck withdrawal's coin, asking for its amount to its
        /// address at a far higher fee rate, settled it with a payout almost all spent on miner fees, and was itself refunded.
        /// Refused here, the stuck row's transactions die with its coin and it is refunded in full; the taker is paid by its
        /// own transaction. A row never fixed (paid by a transaction signed for it before a rewind) has nothing to hold to.
        /// </summary>
        private static bool PaysAtLeastItsOwn(VaultWithdrawalRow row, long paidSats, long vfxHeight)
        {
            if (vfxHeight < Globals.TakeoverPayoutBoundHeight) return true;
            if (row.IsBridgeExit && row.MinPayoutShareSats > 0 && paidSats < row.MinPayoutShareSats) return false;
            var own = row.Pins.Where(p => !p.IsRelease && p.DestinationSats > 0).Select(p => p.DestinationSats).ToList();
            return own.Count == 0 || paidSats >= own.Min();
        }

        /// <summary>
        /// Whether a script is one of the row's own vault, under any key the vault has had: an output to it leaves the
        /// Bitcoin in the vault, so it pays nobody. From <see cref="Globals.WithdrawalOwnScriptAttributionHeight"/> such an
        /// output is never the row's payment, neither attributed to it (<see cref="PaidOutput"/>) nor, when it is the row's
        /// own fixed transaction, settling it (<see cref="Settle"/>). A re-key can make a withdrawal's destination the vault's
        /// own after it was mined or fixed, and every release and sweep pays the vault's current key: matched by script,
        /// one of them settled that withdrawal while nothing reached its requester. False below the height.
        /// </summary>
        private static bool PaysOwnVault(VaultWithdrawalRow row, string? scriptHex, long vfxHeight, LiteDatabase? db) =>
            vfxHeight >= Globals.WithdrawalOwnScriptAttributionHeight && !string.IsNullOrEmpty(scriptHex)
            && BtcAttestStore.ScriptRowsForVault(row.SmartContractUID, db).Any(k => string.Equals(k.ScriptHex, scriptHex, StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether a transaction already settled a row of the vault: one transaction pays one, whichever of its coins is looked at.</summary>
        /// The transaction that settled a row is always among its pins (a pin is never removed), so the rows read are those
        /// the pin index finds for it, not every settled row the vault has ever had, once for each coin.
        private static bool PaidAlready(string vault, string txid, LiteDatabase? db) =>
            RowsPinnedBy(vault, txid, db).Any(r => r.State == VaultWithdrawalState.Settled && r.SettledTxid == txid);

        /// <summary>The spends of one transaction in a report's effects: the vault coins it spent, and what they held.</summary>
        private static (List<string> Inputs, long Sats) SpendsOf(string txid, string vault, IReadOnlyList<BtcCoinEffect> effects)
        {
            var spends = effects.Where(e => e.IsSpend && e.Txid == txid && e.SmartContractUID == vault).ToList();
            return (spends.Select(s => s.Outpoint).Distinct(StringComparer.Ordinal).ToList(), spends.Sum(s => s.Sats));
        }

        /// <summary>
        /// A spend the chain had not fixed, of a vault's coin, that no pinned transaction answers: it pays the open
        /// withdrawal or exit part of the vault it matches, the oldest first and those held for their own last, or is kept for one that comes later. True when
        /// it settled one. Nothing happens below the height, or for a spend-only event (no outputs to read).
        /// </summary>
        /// <paramref name="unmatched"/>: the transactions of this report an earlier coin matched to no open row, each with the
        /// store's <see cref="BtcAttestStore.WritesVersion"/> after it was kept. A later coin of one of them, with nothing
        /// written since, would match the same rows to the same outputs and find the same kept payment, so it is not matched
        /// again: each coin of a release used to read and sort every open withdrawal of its vault once more.
        private static bool AttributeSpend(VaultCoinRow coin, BtcCoinEffect spend, IReadOnlyList<BtcCoinEffect> effects, Transaction report, long vfxHeight, LiteDatabase? db,
            Dictionary<string, long>? unmatched = null)
        {
            if (!BtcAttestRules.PaysByDestination(vfxHeight) || spend.Outputs == null) return false;
            var vault = coin.SmartContractUID;
            // One transaction pays one: an earlier coin of this transaction settled a row already.
            if (PaidAlready(vault, spend.Txid, db)) return true;
            var key = vault + "|" + spend.Txid;
            if (unmatched != null && unmatched.TryGetValue(key, out var keptAt) && keptAt == BtcAttestStore.WritesVersion) return false;
            var (inputs, inputSats) = SpendsOf(spend.Txid, vault, effects);
            var open = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting, db).Concat(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned, db))
                .Concat(HeldRows(vault, vfxHeight, db)) // its own payment may confirm after the one that took its coins
                .OrderBy(r => ItsPaymentIsKept(r, vfxHeight, db)).ThenBy(r => r.RequestVfxHeight).ThenBy(r => r.Ref, StringComparer.Ordinal);
            long? leftTheVault = null; // read for the first row the transaction could pay
            VaultShortfall? figure = null; // read once: nothing is written until a row takes the payment
            bool? inPlaceOfAnother = null; // read for the first row it does not pay as its own
            foreach (var row in open)
            {
                // A row whose destination the transaction does not pay is never matched: its share is not worked out (the
                // row is not saved, so the share it would have had is nowhere).
                if (!CouldPay(row, spend.Outputs)) continue;
                ShareOfWaiting(row, leftTheVault ??= CountedAsLost(vault, spend.Txid, inputSats, spend.Outputs, vfxHeight, db), vfxHeight, db, ref figure);
                var paid = PaidOutput(row, spend.Outputs, inputSats, vfxHeight, db)
                    ?? PaidInPlaceOfAnother(row, spend.Txid, spend.Outputs, inputSats, vfxHeight, db, ref inPlaceOfAnother);
                if (paid == null) continue;
                SettleByPayment(row, spend.Txid, spend.TxHex ?? "", inputs, inputSats, spend.Outputs, paid, report, vfxHeight, db);
                return true;
            }

            var kept = BtcAttestStore.Payment(spend.Txid, vault, db);
            if (kept != null)
            {
                // Confirmed again after a Bitcoin rewind dropped it: claimable again, as of this confirmation.
                if (!kept.Dropped)
                {
                    if (unmatched != null) unmatched[key] = BtcAttestStore.WritesVersion;
                    return false;
                }
                kept.Dropped = false;
                kept.BitcoinHeight = spend.BitcoinHeight;
                kept.SeenAtVfxHeight = vfxHeight;
                kept.ReportHash = report?.Hash;
                kept.ReportTimestamp = report?.Timestamp ?? 0;
                BtcAttestStore.SavePayment(kept, db);
                HoldOnFor(kept, vfxHeight, db);
                if (unmatched != null) unmatched[key] = BtcAttestStore.WritesVersion;
                return false;
            }
            kept = new VaultPaymentRow
            {
                Txid = spend.Txid, SmartContractUID = vault, TxHex = spend.TxHex ?? "", Inputs = inputs, InputSats = inputSats,
                Outputs = spend.Outputs.Select(o => new BtcTxOutput { ScriptHex = o.ScriptHex, Sats = o.Sats }).ToList(),
                BitcoinHeight = spend.BitcoinHeight, SeenAtVfxHeight = vfxHeight, ReportHash = report?.Hash, ReportTimestamp = report?.Timestamp ?? 0,
            };
            BtcAttestStore.SavePayment(kept, db);
            HoldOnFor(kept, vfxHeight, db);
            if (unmatched != null) unmatched[key] = BtcAttestStore.WritesVersion;
            SCLogUtility.Log($"Vault {vault}: Bitcoin transaction {spend.Txid} spent its coins and paid nothing open on it; kept for a request or exit part for what it paid, for {BtcAttestRules.RememberedPaymentBlocks} blocks.", "BtcWithdrawals.AttributeSpend()");
            return false;
        }

        /// <summary>
        /// From <see cref="Globals.VaultShortfallSharedFromStartHeight"/>, a waiting row is matched to a payment with the
        /// share of its vault's shortfall it has now, as it would be fixed: nothing has worked its share out yet, and
        /// held to its whole amount it would not take the payment made for it, and would be fixed and paid again. A
        /// fixed row keeps the share it was fixed with. Below the height nothing changes. The payment being matched has
        /// left the vault and settled nothing yet (<paramref name="leftTheVaultSats"/>): it is not counted as part of the
        /// shortfall, or a payment smaller than the row is owed would look like enough.
        /// </summary>
        /// <paramref name="figure"/> is the vault's figures, read on the first row that needs them and kept by the caller for
        /// the rows after it: the same as reading them for each row, as nothing is written in between.
        private static void ShareOfWaiting(VaultWithdrawalRow row, long leftTheVaultSats, long vfxHeight, LiteDatabase? db, ref VaultShortfall? figure)
        {
            if (vfxHeight >= Globals.VaultShortfallSharedFromStartHeight && row.State == VaultWithdrawalState.Waiting && !row.IsSweep)
                row.ShortfallShareSats = ShareLeftUnpaid(row, figure ??= ShortfallOf(row.SmartContractUID, vfxHeight, db), leftTheVaultSats);
        }

        /// <summary>What a transaction took out of a vault: the coins it spent less what it paid back to an address of the vault.</summary>
        private static long LeftTheVault(string vault, long inputSats, IReadOnlyList<BtcTxOutput>? outputs, LiteDatabase? db)
        {
            var scripts = ScriptsOf(vault, db).Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Math.Max(0, inputSats - (outputs ?? Array.Empty<BtcTxOutput>()).Where(o => scripts.Contains(o.ScriptHex ?? "")).Sum(o => o.Sats));
        }

        /// <summary>
        /// A waiting row takes the payment a transaction already made for its destination and amount, if the vault has one
        /// kept and still claimable: settled by it, nothing fixed. True when it did.
        /// </summary>
        private static bool ClaimRememberedPayment(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db, ref VaultShortfall? figure)
        {
            if (!BtcAttestRules.PaysByDestination(vfxHeight) || row.State != VaultWithdrawalState.Waiting || row.IsSweep || string.IsNullOrEmpty(row.DestinationScriptHex)) return false;
            // The vault's figures are read once (the caller keeps them): nothing is written until a payment pays the row.
            // A payment none of whose outputs pays the row's destination is never matched to it, and its share against the
            // payment is not worked out; the share the row is left with is the one the last payment looked at gives it.
            VaultPaymentRow? lastPassedOver = null;
            foreach (var payment in PaymentsSeenSince(row.SmartContractUID, vfxHeight - BtcAttestRules.RememberedPaymentBlocks, db)
                         .Where(p => p.ClaimedByRef == null && !p.Dropped)
                         .OrderBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal))
            {
                if (!CouldPay(row, payment.Outputs)) { lastPassedOver = payment; continue; }
                lastPassedOver = null;
                ShareOfWaiting(row, CountedAsLost(row.SmartContractUID, payment.Txid, payment.InputSats, payment.Outputs, vfxHeight, db), vfxHeight, db, ref figure);
                var paid = PaidOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db);
                if (paid == null) continue;
                EndRowReads(); // the row is settled: what a retry pass kept is not read again
                payment.ClaimedByRef = row.Ref;
                BtcAttestStore.SavePayment(payment, db);
                var report = payment.ReportHash == null ? null : new Transaction { Hash = payment.ReportHash, Timestamp = payment.ReportTimestamp };
                SettleByPayment(row, payment.Txid, payment.TxHex, payment.Inputs, payment.InputSats, payment.Outputs, paid, report, vfxHeight, db);
                return true;
            }
            if (lastPassedOver != null)
                ShareOfWaiting(row, CountedAsLost(row.SmartContractUID, lastPassedOver.Txid, lastPassedOver.InputSats, lastPassedOver.Outputs, vfxHeight, db), vfxHeight, db, ref figure);
            return false;
        }

        /// <summary>
        /// A waiting row takes one named kept payment (a payment booking's): settled by it, nothing fixed. Its share of the
        /// vault's fees is the one a request there has now, as the booking was judged with. True when it did.
        /// </summary>
        internal static bool ClaimNamedPayment(VaultWithdrawalRow row, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db = null)
        {
            if (row.State != VaultWithdrawalState.Waiting || row.IsSweep || string.IsNullOrEmpty(row.DestinationScriptHex) || payment.ClaimedByRef != null || payment.Dropped)
                return false;
            row.ShortfallShareSats = ShareLeftUnpaid(row, vfxHeight, db);
            var paid = PaidOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db, atLeastItsOwn: false); // its key holders vouch for it, whatever its fee
            if (paid == null) return false;
            payment.ClaimedByRef = row.Ref;
            BtcAttestStore.SavePayment(payment, db);
            var report = payment.ReportHash == null ? null : new Transaction { Hash = payment.ReportHash, Timestamp = payment.ReportTimestamp };
            SettleByPayment(row, payment.Txid, payment.TxHex, payment.Inputs, payment.InputSats, payment.Outputs, paid, report, vfxHeight, db);
            return true;
        }

        // ── Signed on a chain that was left (from Globals.SignedPaymentSettlesHeight) ───────────────────────

        /// <summary>
        /// Whether the chain never fixed this transaction for any row of the vault. Validators sign only what the chain has fixed, so
        /// it was signed on a chain that was left: for which withdrawal this one cannot tell, its key holders can
        /// (<see cref="BtcPaymentBooking"/>).
        /// </summary>
        private static bool NeverFixed(string vault, string txid, LiteDatabase? db) => RowsPinnedBy(vault, txid, db).All(r => !r.Fixed);

        /// <summary>
        /// The payment that settled the withdrawal <paramref name="txid"/> was fixed for, where that is another, one the chain never fixed: taken
        /// for it by what it pays, it may have been signed for an equal withdrawal, and <paramref name="txid"/> is then
        /// owed to that one. Followed on through a withdrawal that one was fixed for in turn. Null for any other transaction. An exit's
        /// part is such a withdrawal from Globals.SignedExitPaymentSettlesHeight.
        /// </summary>
        private static VaultPin? SettledInstead(string vault, string txid, long vfxHeight, LiteDatabase? db)
        {
            VaultPin? instead = null;
            for (var seen = new HashSet<string>(StringComparer.Ordinal); seen.Add(txid); txid = instead!.Txid)
            {
                var by = RowsPinnedBy(vault, txid, db).Where(r => r.Fixed && r.State == VaultWithdrawalState.Settled && r.SettledTxid != txid)
                    .Select(r => BtcAttestStore.Withdrawal(r.Ref, db)).Where(r => r is { IsSweep: false } && (!r.IsBridgeExit || ExitsSettleBySignedPayment(vfxHeight)))
                    .SelectMany(r => r!.Pins.Where(p => p.Txid == r.SettledTxid && p.ByUnfixedPayment == true)).FirstOrDefault();
                if (by == null) break;
                instead = by;
            }
            return instead;
        }

        /// <summary>
        /// The output that pays a withdrawal its destination and amount by a transaction fixed for an equal one that was settled by another
        /// payment (<see cref="SettledInstead"/>), whatever its fee: the two are paid by each other's, which their requesters
        /// signed for between them. Refunded for want of it, one of them was paid as well. Null for any other transaction.
        /// </summary>
        private static BtcTxOutput? PaidInPlaceOfAnother(VaultWithdrawalRow row, string txid, IReadOnlyList<BtcTxOutput>? outputs, long inputSats, long vfxHeight, LiteDatabase? db, ref bool? inPlaceOfAnother)
        {
            if (vfxHeight < Globals.SignedPaymentSettlesHeight || row.IsBridgeExit && !ExitsSettleBySignedPayment(vfxHeight)
                || PaidOutput(row, outputs, inputSats, vfxHeight, db, atLeastItsOwn: false) is not { } paid) return null;
            return (inPlaceOfAnother ??= SettledInstead(row.SmartContractUID, txid, vfxHeight, db) != null) ? paid : null;
        }

        /// <summary>
        /// A kept payment as the holders of its key can say what they signed it for: itself, or the payment that settled the withdrawal it was
        /// fixed for (<see cref="SettledInstead"/>). Whoever that one was signed for is owed this one; its signers say so from their own record,
        /// and its fee is the one that requester signed for.
        /// </summary>
        internal static VaultPaymentRow AsSigned(VaultPaymentRow payment, long vfxHeight, LiteDatabase? db = null) =>
            vfxHeight < Globals.SignedPaymentSettlesHeight || SettledInstead(payment.SmartContractUID, payment.Txid, vfxHeight, db) is not { } by ? payment
            : new VaultPaymentRow
            {
                Txid = by.Txid, SmartContractUID = payment.SmartContractUID, Inputs = by.Inputs, InputSats = by.DestinationSats + by.ChangeSats + by.FeeSats,
                Outputs = new List<BtcTxOutput> { new() { Sats = by.DestinationSats }, new() { Sats = by.ChangeSats } },
            };

        /// <summary>
        /// Whether a payment that takes a withdrawal's coins leaves it to be paid by its key holders' word: the chain never fixed the
        /// payment, and none of the withdrawal's own transactions can confirm beside it. The payment may be the withdrawal's own, at
        /// a fee the chain has no raise for, or another's, and the withdrawal's own, signed on that same chain on other coins, is
        /// still to confirm. Refunded now, it would be paid as well.
        /// </summary>
        private static bool TakenByAPaymentNeverFixed(VaultWithdrawalRow row, string txid, IReadOnlyList<BtcCoinEffect> effects, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.SignedPaymentSettlesHeight || row.IsBridgeExit || row.IsSweep || !NeverFixed(row.SmartContractUID, txid, db)) return false;
            var (inputs, _) = SpendsOf(txid, row.SmartContractUID, effects);
            return row.Pins.Where(p => !p.Dead).All(p => p.Inputs.Any(inputs.Contains));
        }

        /// <summary>
        /// Whether a withdrawal is held for a payment that pays it and is still kept for it: its holders' word settles it by that one, so any
        /// other payment is for another withdrawal first.
        /// </summary>
        private static bool ItsPaymentIsKept(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db) =>
            row.State == VaultWithdrawalState.Held && BtcAttestStore.Payment(row.HeldForTxid ?? "", row.SmartContractUID, db) is { ClaimedByRef: null, Dropped: false } its
            && PaidOutput(row, its.Outputs, its.InputSats, vfxHeight, db, atLeastItsOwn: false) != null;

        /// <summary>
        /// Holds a withdrawal for the booking of its payment, in place of closing and refunding it: refunded in that very
        /// block, its requester could spend the refund before the key holders' word arrived, and the vault had paid it
        /// twice. Its transactions are left as they are, for a Bitcoin rewind that drops the payment (<see cref="ReopenHeld"/>); its
        /// other coins are free.
        /// </summary>
        private static void HoldForBooking(VaultWithdrawalRow row, string txid, long vfxHeight, LiteDatabase? db)
        {
            row.State = VaultWithdrawalState.Held;
            row.HeldForTxid = txid;
            row.HeldUntilVfxHeight = vfxHeight + BtcAttestRules.HeldForBookingBlocks;
            row.WaitingReason = $"its coins were spent by Bitcoin transaction {txid}, signed before the chain was rewound; it is refunded after block {row.HeldUntilVfxHeight} unless its key holders confirm a payment signed for it";
            BtcAttestStore.SaveWithdrawal(row, db);
            ReleasePinnedCoins(row, db);
            SCLogUtility.Log($"vBTC withdrawal {row.RequestHash} on {row.SmartContractUID} is held until block {row.HeldUntilVfxHeight}: {row.WaitingReason}.", "BtcWithdrawals.HoldForBooking()");
        }

        /// <summary>
        /// A payment nothing open took by itself has confirmed: a withdrawal held already, that it may pay, waits for its booking as
        /// long as if it had been held for it. Each payment of the vault does so once.
        /// </summary>
        private static void HoldOnFor(VaultPaymentRow payment, long vfxHeight, LiteDatabase? db)
        {
            var until = vfxHeight + BtcAttestRules.HeldForBookingBlocks;
            foreach (var row in HeldRows(payment.SmartContractUID, vfxHeight, db).Where(r => r.HeldUntilVfxHeight < until && CouldPay(r, payment.Outputs)
                         && PaidOutput(r, payment.Outputs, payment.InputSats, vfxHeight, db, atLeastItsOwn: false) != null).OrderBy(r => r.Ref, StringComparer.Ordinal).ToList())
            {
                row.HeldUntilVfxHeight = until;
                row.WaitingReason = $"Bitcoin transaction {payment.Txid} pays its destination and amount; it is refunded after block {until} unless its key holders confirm a payment signed for it";
                BtcAttestStore.SaveWithdrawal(row, db);
            }
        }

        /// <summary>The vault's withdrawals held for a booking; none below the height, from which there are any.</summary>
        private static List<VaultWithdrawalRow> HeldRows(string vault, long vfxHeight, LiteDatabase? db) =>
            vfxHeight < Globals.SignedPaymentSettlesHeight ? new List<VaultWithdrawalRow>() : BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Held, db);

        /// <summary>
        /// At a block's start: the withdrawals whose wait for a booking has passed are closed and refunded, at most
        /// <paramref name="most"/>, the oldest wait first. Returns how many.
        /// </summary>
        private static int CloseHeldPastTheirWait(long vfxHeight, int most, LiteDatabase? db)
        {
            if (vfxHeight < Globals.SignedPaymentSettlesHeight) return 0;
            var closed = 0;
            foreach (var row in BtcAttestStore.HeldPastTheirWait(vfxHeight, most, db))
            {
                if (closed >= most) break;
                foreach (var pin in row.Pins) pin.Dead = true; // every one spends a coin the payment spent
                Close(row, VaultWithdrawalState.Void, vfxHeight, db, $"its coins were spent by another Bitcoin transaction ({row.HeldForTxid}), and its key holders confirmed no payment signed for it within {BtcAttestRules.HeldForBookingBlocks} blocks");
                closed++;
            }
            return closed;
        }

        /// <summary>
        /// The kept payments that may be those the vault's held withdrawals wait for, one for each of them at most, with what each took
        /// out of the vault. Paid already if they are, they are no shortfall of the vault's meanwhile.
        /// </summary>
        private static Dictionary<string, long> AwaitedPayments(string vault, long vfxHeight, LiteDatabase? db)
        {
            var reads = RetryReadsOf(vault, db);
            if (reads?.Awaited is { } kept) return kept;
            var awaited = new Dictionary<string, long>(StringComparer.Ordinal);
            if (HeldRows(vault, vfxHeight, db) is { Count: > 0 } held)
            {
                var payments = PaymentsSeenSince(vault, vfxHeight - BtcAttestRules.RememberedPaymentBlocks, db).Where(p => p.ClaimedByRef == null && !p.Dropped)
                    .OrderBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal).ToList();
                foreach (var row in held.OrderBy(r => r.Ref, StringComparer.Ordinal))
                    if (payments.FirstOrDefault(p => !awaited.ContainsKey(p.Txid) && CouldPay(row, p.Outputs) && PaidOutput(row, p.Outputs, p.InputSats, vfxHeight, db, atLeastItsOwn: false) != null) is { } its)
                        awaited[its.Txid] = LeftTheVault(vault, its.InputSats, its.Outputs, db);
            }
            if (reads != null) reads.Awaited = awaited;
            return awaited;
        }

        /// <summary>What the vault's held withdrawals wait for, in sats (<see cref="AwaitedPayments"/>).</summary>
        private static long HeldForBookingSats(string scUID, long vfxHeight, LiteDatabase? db) => AwaitedPayments(scUID, vfxHeight, db).Values.Sum();

        /// <summary>What a payment took out of the vault that the vault's figures count as lost until it settles something: nothing for one a held withdrawal waits for.</summary>
        private static long CountedAsLost(string vault, string txid, long inputSats, IReadOnlyList<BtcTxOutput>? outputs, long vfxHeight, LiteDatabase? db) =>
            AwaitedPayments(vault, vfxHeight, db).ContainsKey(txid) ? 0 : LeftTheVault(vault, inputSats, outputs, db);

        /// <summary>
        /// The share of the vault's shortfall a payment its key holders vouch for may have left out of a withdrawal: the share the
        /// withdrawal was fixed with, or the one it would have now if that is more. The payment has left the vault, and is no
        /// part of the shortfall.
        /// </summary>
        internal static long ShareOfVouched(VaultWithdrawalRow row, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db) =>
            Math.Max(row.ShortfallShareSats, ShareLeftUnpaid(row, vfxHeight, db, CountedAsLost(row.SmartContractUID, payment.Txid, payment.InputSats, payment.Outputs, vfxHeight, db)));

        /// <summary>
        /// Settles a withdrawal that is on this chain and not paid by the payment its key holders and its requester vouch for (a
        /// payment booking's, version 2, which has judged all of it). One that was refunded has been debited again by the caller.
        /// </summary>
        internal static void SettleByVouchedPayment(VaultWithdrawalRow row, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db = null)
        {
            var paid = PaidOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db, atLeastItsOwn: false)
                ?? throw new System.IO.IOException($"Withdrawal {row.Ref}: payment {payment.Txid} does not pay it, though it was judged to.");
            payment.ClaimedByRef = row.Ref;
            BtcAttestStore.SavePayment(payment, db);
            row.ClosedAtVfxHeight = 0;
            row.WaitingReason = null;
            var report = payment.ReportHash == null ? null : new Transaction { Hash = payment.ReportHash, Timestamp = payment.ReportTimestamp };
            SettleByPayment(row, payment.Txid, payment.TxHex, payment.Inputs, payment.InputSats, payment.Outputs, paid, report, vfxHeight, db);
        }

        /// <summary>
        /// A Bitcoin rewind has dropped the payment a withdrawal was held for: its own transactions can confirm again, so it is fixed on
        /// them as before, and holds their coins (those the rewind frees, <paramref name="unspent"/>, are held by the caller). One
        /// whose other coins were spent for good meanwhile is dead. With none left it stays held, for the payment to confirm
        /// again or its wait to end.
        /// </summary>
        private static void ReopenHeld(VaultWithdrawalRow row, Dictionary<string, VaultCoinRow> touched, HashSet<string> unspent, long bitcoinHeight, LiteDatabase? db)
        {
            var others = BtcAttestStore.CoinsAt(row.LiveCoins().Where(o => !unspent.Contains(o)), db);
            var live = row.Pins.Where(p => !p.Dead && !p.Inputs.Any(o => others.GetValueOrDefault(o)?.Status == VaultCoinStatus.Spent)).ToList();
            if (live.Count == 0) return;
            foreach (var pin in row.Pins.Where(p => !live.Contains(p))) pin.Dead = true;
            var paidBy = row.HeldForTxid;
            row.State = VaultWithdrawalState.Pinned;
            row.WaitingReason = null;
            BtcAttestStore.SaveWithdrawal(row, db);
            foreach (var outpoint in live.SelectMany(p => p.Inputs).Distinct(StringComparer.Ordinal))
                if (touched.TryGetValue(outpoint, out var taken)) AddHolder(taken, row.Ref); // written by the caller, with the rest of what the rewind does to it
                else if (others.GetValueOrDefault(outpoint) is { } coin) HoldAgain(coin, row.Ref, db);
            SCLogUtility.Log($"Bitcoin rewind to block {bitcoinHeight}: {paidBy}, which had taken the coins of vBTC withdrawal {row.RequestHash} on {row.SmartContractUID}, is gone; the withdrawal is pinned again.", "BtcWithdrawals.ReopenHeld()");
        }

        /// <summary>
        /// A Bitcoin rewind to <paramref name="bitcoinHeight"/>: a kept payment confirmed above it is no longer on Bitcoin. It is
        /// marked dropped, and claims nothing until it confirms again (<see cref="AttributeSpend"/> then takes it back up).
        /// One claimed already is reopened through its row, as any settlement is.
        /// </summary>
        private static void DropPaymentsAbove(long bitcoinHeight, LiteDatabase? db)
        {
            foreach (var payment in BtcAttestStore.PaymentsConfirmedAbove(bitcoinHeight, db).OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                payment.Dropped = true;
                BtcAttestStore.SavePayment(payment, db);
            }
        }

        /// <summary>
        /// Makes <paramref name="txid"/>, spending <paramref name="inputs"/>, the transaction a withdrawal is paid by before it
        /// is settled: the row is pinned to those coins, as one of its own transactions is, and its transactions on other
        /// coins are given up (never signed for this payment, or they would pay it twice). A rewind that drops the payment
        /// finds the row through those coins and opens it again (TakeBack); a settlement written without them stayed settled.
        /// </summary>
        private static void HoldItsPaymentsCoins(VaultWithdrawalRow row, string txid, IReadOnlyCollection<string> inputs, LiteDatabase? db)
        {
            foreach (var pin in row.Pins.Where(p => p.Txid != txid && !p.Dead && !p.Inputs.Any(inputs.Contains)))
                pin.Dead = true; // on other coins: it was never signed for this payment, or it would pay it twice; nobody signs it now
            foreach (var pin in row.Pins.Where(p => p.Txid == txid))
                pin.Dead = false;
            row.State = VaultWithdrawalState.Pinned;
            BtcAttestStore.SaveWithdrawal(row, db);
            foreach (var outpoint in inputs)
            {
                var coin = BtcAttestStore.Coin(outpoint, db);
                if (coin == null || RefsOn(coin).Contains(row.Ref, StringComparer.Ordinal)) continue;
                var held = Copy(coin);
                if (held.PinnedToRef == null) held.PinnedToRef = row.Ref;
                else held.AlsoPinnedTo = (held.AlsoPinnedTo ?? new List<string>()).Append(row.Ref).ToList();
                BtcAttestStore.SaveCoin(held, coin, db);
            }
        }

        /// <summary>
        /// Settles a row by a transaction state had not fixed for it. The transaction goes on the row as a pin and the row is
        /// written as a holder of the coins it spent (Spent already), so that <see cref="TakeBack"/> reopens the row should
        /// Bitcoin drop the transaction's block, exactly as for a fixed transaction.
        /// </summary>
        private static void SettleByPayment(VaultWithdrawalRow row, string txid, string txHex, List<string> inputs, long inputSats, IReadOnlyList<BtcTxOutput> outputs, BtcTxOutput paid,
            Transaction? report, long vfxHeight, LiteDatabase? db)
        {
            var change = outputs.Where(o => o != paid && BtcAttestStore.ScriptRow(o.ScriptHex, db)?.SmartContractUID == row.SmartContractUID).Sum(o => o.Sats);
            row.Pins.Add(new VaultPin
            {
                Txid = txid, TxHex = txHex, Inputs = inputs, DestinationSats = paid.Sats, ChangeSats = change, FeeSats = inputSats - outputs.Sum(o => o.Sats),
                FeeRate = row.FeeRate, PinnedAtVfxHeight = vfxHeight,
                // So that a settlement by it again (after a rewind) adds no sweep-rate sample either, and it is known as never fixed (NeverFixed).
                ByUnfixedPayment = vfxHeight >= Globals.VaultAccountingV3Height || vfxHeight >= Globals.SignedPaymentSettlesHeight ? true : null,
            });
            var wasWaiting = row.State == VaultWithdrawalState.Waiting;
            HoldItsPaymentsCoins(row, txid, inputs, db);
            SCLogUtility.Log($"{(row.IsBridgeExit ? $"Bridge exit {row.ExitBurnHash}'s part" : $"vBTC withdrawal {row.RequestHash}")} on {row.SmartContractUID} is paid by Bitcoin transaction {txid}, which the chain had not fixed for it{(wasWaiting ? "" : " (its fixed transaction is given up)")}: {paid.Sats} sats to its destination.",
                "BtcWithdrawals.SettleByPayment()");
            Settle(row, txid, report!, vfxHeight, db, byUnfixedPayment: true);
        }
    }
}
