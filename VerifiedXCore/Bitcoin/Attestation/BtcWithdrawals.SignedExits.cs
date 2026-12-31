using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// From <see cref="Globals.SignedExitPaymentSettlesHeight"/>: a Bitcoin payment signed for a bridge exit on a chain that was left
    /// settles that exit's part by its key holders' word (<see cref="BtcPaymentBooking.ExitVersion"/>), as one signed for a withdrawal
    /// does. And parts of exits take part in what withdrawals that pay one address the same amount already do: taken by each
    /// other's payments, each is settled once.
    /// </summary>
    public static partial class BtcWithdrawals
    {
        internal static bool ExitsSettleBySignedPayment(long vfxHeight) => vfxHeight >= Globals.SignedExitPaymentSettlesHeight;

        /// <summary>
        /// The highest fee rate the chain's own raises can have reached for an exit: from <paramref name="signedRate"/>, the highest its
        /// holder asked for, or the rate every exit starts at if that is more, doubled for each transaction a part may have after
        /// its first (<see cref="MaxPins"/>), and never past the cap.
        /// </summary>
        internal static long MostExitFeeRate(long signedRate) =>
            Math.Min(BtcCanonicalWithdrawal.MaxFeeRate, Math.Clamp(signedRate, ExitFeeRate, BtcCanonicalWithdrawal.MaxFeeRate) << (MaxPins - 1));

        /// <summary>
        /// Blocks since its exit that a part the chain never fixed on coins waits for its vault to pay it, while the rest of the exit is paid, before it is refunded. One of
        /// the <paramref name="parts"/> paid by a transaction the chain never fixed was signed for on a chain that was left, and there the parts of an exit are
        /// fixed together: this one's own payment may be signed as well, and confirm after the refund. It is given as long as a withdrawal is for its booking.
        /// Told by what is on the parts' rows, whether Bitcoin still shows that payment or not.
        /// </summary>
        private static long NeverFixedPartWaits(IEnumerable<VaultWithdrawalRow> parts, long vfxHeight) =>
            ExitsSettleBySignedPayment(vfxHeight) && parts.Any(p => p.Pins.Any(pin => pin.ByUnfixedPayment == true)) ? BtcAttestRules.HeldForBookingBlocks : VBTCWithdrawalRequest.EXPIRY_BLOCKS;

        /// <summary>Whether a waiting part of an exit is not refunded yet, as its own payment may be signed on the chain that was left (<see cref="NeverFixedPartWaits"/>).</summary>
        private static bool AwaitsItsOwnPayment(VaultWithdrawalRow part, IEnumerable<VaultWithdrawalRow> parts, long vfxHeight) =>
            part.State == VaultWithdrawalState.Waiting && part.ReopenedAtBitcoinHeight == 0 && part.Pins.Count == 0
            && NeverFixedPartWaits(parts, vfxHeight) is > VBTCWithdrawalRequest.EXPIRY_BLOCKS and var wait && part.RequestVfxHeight >= vfxHeight - wait;

        /// <summary>
        /// Whether a kept payment pays a row its destination and amount, whatever its fee: that is judged by what was signed for. The row
        /// is left with the share of its vault's shortfall it is judged with, and an exit's part is paid its share of the
        /// holder's least payout.
        /// </summary>
        internal static bool PaidWhateverItsFee(VaultWithdrawalRow row, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db)
        {
            VaultShortfall? figure = null;
            long? leftTheVault = null;
            return PaidWhateverItsFee(row, payment, vfxHeight, db, ref figure, ref leftTheVault);
        }

        /// <summary>As above for each of many rows of the vault, nothing written in between: its figures are read once, for the first row the payment could pay.</summary>
        /// <remarks><paramref name="own"/>: the vault's own scripts among the row's destination, when the caller has looked.</remarks>
        private static bool PaidWhateverItsFee(VaultWithdrawalRow row, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db, ref VaultShortfall? figure, ref long? leftTheVault,
            HashSet<string>? own = null)
        {
            if (payment.Outputs == null || !PaymentOutputs.Of(payment.Outputs, payment.InputSats).CouldPay(row)) return false; // not output by output for each row
            leftTheVault ??= CountedAsLost(row.SmartContractUID, payment.Txid, payment.InputSats, payment.Outputs, vfxHeight, db);
            figure ??= ShortfallOf(row.SmartContractUID, vfxHeight, db);
            row.ShortfallShareSats = Math.Max(row.ShortfallShareSats, ShareLeftUnpaid(row, figure.Value, leftTheVault.Value)); // ShareOfVouched
            return PaidOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db, own, atLeastItsOwn: false) != null;
        }

        /// <summary>
        /// Whether a payment signed for a settled row may be owed to an equal withdrawal or exit part in its place: the payment that settled the row
        /// was then signed for that one, and taken for this by what it pays, or because the chain had fixed this one on that very transaction.
        /// </summary>
        internal static bool MayBeOwedInstead(VaultWithdrawalRow row, long vfxHeight) =>
            ExitsSettleBySignedPayment(vfxHeight) && row.State == VaultWithdrawalState.Settled && !row.IsSweep;

        /// <summary>
        /// The open withdrawal or exit part of the vault that <paramref name="payment"/>, signed for <paramref name="settled"/>, is owed to
        /// (<see cref="MayBeOwedInstead"/>): the one a payment would be matched to first of those it pays, whatever its fee. Null when there is none.
        /// The row is left with the share of its vault's shortfall it is judged with, as by <see cref="PaidWhateverItsFee(VaultWithdrawalRow, VaultPaymentRow, long, LiteDatabase?)"/>.
        /// </summary>
        /// <remarks>
        /// Looked for among rows kept for the operation (<see cref="PayoutRows"/>), and only the one found is read whole. Another flow may write
        /// beside an admission: a row that is not as it was looked at is looked for once more, among rows read again.
        /// </remarks>
        internal static VaultWithdrawalRow? OwedInstead(VaultWithdrawalRow settled, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db)
        {
            if (!MayBeOwedInstead(settled, vfxHeight)) return null;
            VaultShortfall? figure = null;
            long? leftTheVault = null;
            PayoutRows? lookedIn = null;
            for (var again = false; ; again = true)
            {
                var owed = PayoutRows.OwedTo(settled.SmartContractUID, payment, vfxHeight, db, (row, own) => PaidWhateverItsFee(row, payment, vfxHeight, db, ref figure, ref leftTheVault, own),
                    () => (figure, leftTheVault), ref lookedIn);
                if (owed == null) return null;
                if (BtcAttestStore.Withdrawal(owed, db) is { } whole && BtcAttestStore.IsOpenPayout(whole.State, vfxHeight >= Globals.SignedPaymentSettlesHeight)
                    && PaidWhateverItsFee(whole, payment, vfxHeight, db, ref figure, ref leftTheVault) && !IsAsClosed(whole, vfxHeight, db)) return whole;
                if (again) throw new System.IO.IOException($"Withdrawal {owed} on vault {settled.SmartContractUID} changed while payment {payment.Txid} was matched to it.");
                (figure, leftTheVault) = (null, null);
            }
        }

        /// <summary>
        /// Whether it is written down that key holders signed <paramref name="payment"/>, or the one it stands for (<paramref name="signed"/>, <see cref="AsSigned"/>), for a settled row
        /// (<see cref="NoteSignedFor"/>): the payment pays the row, and another that the chain never fixed settled it, which then was signed for an equal withdrawal. Each once,
        /// and from Globals.PaymentNamedExactlyHeight no more than <see cref="MostSignedFor"/> on one payment.
        /// </summary>
        internal static bool MayBeNotedFor(VaultWithdrawalRow settled, VaultPaymentRow payment, VaultPaymentRow signed, long vfxHeight, LiteDatabase? db) =>
            MayBeOwedInstead(settled, vfxHeight) && settled.SettledTxid != signed.Txid && settled.Pins.Any(p => p.Txid == settled.SettledTxid && p.ByUnfixedPayment == true)
                && (payment.SignedFor == null || payment.SignedFor.All(s => s.Txid != signed.Txid) && (payment.SignedFor.Count < MostSignedFor || vfxHeight < Globals.PaymentNamedExactlyHeight))
                && PaidWhateverItsFee(settled, payment, vfxHeight, db);

        /// <summary>
        /// The most withdrawals written down on one payment: every booking of it follows them all. Each is one more of its equal withdrawals that was settled by the payment
        /// of the next. One past that is not written down, and nothing else changes; the withdrawal the payment is owed to in the end can then not be booked either.
        /// The payment settles it when its request is mined again, or another request it pays. Until then it is a payment made for nothing.
        /// </summary>
        internal const int MostSignedFor = 100;

        /// <summary>
        /// Writes down on a kept payment that <paramref name="signedTxid"/> was signed for a settled row: <see cref="AsSigned"/> then reads the payment as the one that settled the
        /// row, and the withdrawal that one was signed for is booked with it. Nothing is settled, debited or freed, and no row changes: what they are paid by is Bitcoin's to say.
        /// </summary>
        internal static void NoteSignedFor(VaultPaymentRow payment, string signedTxid, VaultWithdrawalRow settled, LiteDatabase? db = null)
        {
            (payment.SignedFor ??= new List<PaymentSignedFor>()).Add(new PaymentSignedFor { Txid = signedTxid, Ref = settled.Ref });
            BtcAttestStore.SavePayment(payment, db);
        }

        // ── For the node's own rules (SignedRequestCarry, FrostStartup): who a payment was signed for, and whom it paid ─────────────────

        /// <summary>The withdrawal or exit part of the vault that a Bitcoin transaction settled, or null.</summary>
        internal static VaultWithdrawalRow? SettledBy(string vault, string txid) =>
            BtcAttestStore.WithdrawalsPinnedBy(vault, txid).FirstOrDefault(r => r.State == VaultWithdrawalState.Settled && !r.IsSweep && r.SettledTxid == txid);

        /// <summary>What validators sign the payments of a withdrawal or an exit's part under; null when the exit is not on this chain any more.</summary>
        internal static string? SignedUnder(VaultWithdrawalRow row) =>
            !row.IsBridgeExit ? row.RequestHash : VBTCBridgeBtcExitState.GetByBurnHash(row.ExitBurnHash ?? "") is { } exit ? ExitSigningReference(exit, row.SmartContractUID) : null;

        /// <summary>
        /// The withdrawal or exit parts on this chain that a signing record's reference may name: an exit's names its burn, or only a part of the burn's id where the exit was
        /// on a chain below <see cref="Globals.BridgeExitFullReferenceHeight"/>, wherever it is now.
        /// </summary>
        internal static IEnumerable<VaultWithdrawalRow> RowsSignedFor(string signingReference, string vault)
        {
            var burnFrom = FROST.FrostSigningAuthorization.BtcExitPrefix.Length;
            return (!signingReference.StartsWith(FROST.FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase) ? new[] { RefOf(signingReference.Trim().ToLowerInvariant(), vault) }
                    : signingReference.LastIndexOf('_') is var burnTo && burnTo > burnFrom ? VBTCBridgeBtcExitState.FindByBurnHashPrefix(signingReference[burnFrom..burnTo]).Select(exit => ExitRefOf(exit, vault))
                    : Enumerable.Empty<string>()).Select(reference => BtcAttestStore.Withdrawal(reference)).OfType<VaultWithdrawalRow>();
        }

        /// <summary>
        /// Whether a payment made for the one could settle the other of two withdrawals or exit parts of a vault: they pay one address, and amounts that differ by no more
        /// than what each may be paid less by (its share of the vault's shortfall, and the least output Bitcoin relays).
        /// </summary>
        internal static bool PaidAlike(VaultWithdrawalRow one, VaultWithdrawalRow other) =>
            one.SmartContractUID == other.SmartContractUID && one.Ref != other.Ref && !one.IsSweep && !other.IsSweep && one.DestinationScriptHex == other.DestinationScriptHex
            && PayableSats(one) - BtcCanonicalWithdrawal.DustSats <= other.AmountSats && PayableSats(other) - BtcCanonicalWithdrawal.DustSats <= one.AmountSats;

        /// <summary>
        /// The exit on this chain that a signing record's reference names, or null: one of a burn that has none here now, or from before
        /// exits are signed for under their whole burn id (<see cref="ExitSigningReference(VBTCBridgeBtcExitState, string)"/>).
        /// </summary>
        internal static VBTCBridgeBtcExitState? ExitSignedFor(string signingReference, string scUID)
        {
            var burnFrom = FROST.FrostSigningAuthorization.BtcExitPrefix.Length;
            var burnTo = signingReference.LastIndexOf('_');
            return burnTo > burnFrom && LiveExitOf(signingReference[burnFrom..burnTo]) is { } exit && NamedByWholeBurn(exit)
                && string.Equals(ExitSigningReference(exit, scUID), signingReference, StringComparison.OrdinalIgnoreCase) ? exit : null;
        }

        /// <summary>
        /// Whether validators may have signed one of an exit part's transactions, as they do once the block that fixed it is deep enough and
        /// final (<see cref="MaySignExit"/>); one that paid the part was signed. With no final block at all the state does not say.
        /// </summary>
        internal static bool MayBeSigned(VaultWithdrawalRow part, VaultPin pin)
        {
            if (pin.Dead) return false;
            if (pin.ByUnfixedPayment == true || part.State == VaultWithdrawalState.Settled && part.SettledTxid == pin.Txid) return true;
            // A node that is started to go back to a block has not loaded its last one yet.
            var tip = Globals.LastBlock is { Height: >= 0 } last ? last.Height : BlockchainData.GetHeight();
            return tip >= pin.PinnedAtVfxHeight + BtcWithdrawalSigner.SettleBlocks
                && (Finality.BitcoinActRefusal(pin.PinnedAtVfxHeight) == null || Finality.LastFinal() == null);
        }

        /// <summary>What an exit to Bitcoin asks of each vault, in satoshis; null when it does not read.</summary>
        internal static Dictionary<string, long>? ExitPartsAsked(Transaction tx)
        {
            try
            {
                var allocations = ConsensusData.ParseObjectNoDates(tx.Data)["Allocations"]?.ToObject<List<PoolUnlockAllocation>>();
                return allocations == null || allocations.Any(a => a == null) ? null : PartsOf(allocations).ToDictionary(p => p.Vault, p => p.Sats, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or OverflowException) { return null; }
        }

        /// <summary>The burn an exit to Bitcoin pays, as the casters follow one: its id as spelled there, its destination, and its burner (empty when the exit names none). Null when it does not read.</summary>
        internal static (string BurnId, string Destination, string Burner)? BurnOfExit(Transaction tx)
        {
            try
            {
                var data = ConsensusData.ParseObjectNoDates(tx.Data);
                return data["BaseBurnTxHash"]?.ToObject<string>() is { Length: > 0 } burn && data["BtcDestination"]?.ToObject<string>() is { Length: > 0 } destination
                    ? (burn, destination, data["BaseBurner"]?.ToObject<string>() ?? "") : null;
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or OverflowException) { return null; }
        }

        /// <summary>Whether an exit of this burn waits in this node's mempool.</summary>
        internal static bool ExitInMempool(string burn) =>
            TransactionData.GetPool().Find(t => t.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC).ToList().Any(t => ExitBurnOf(t) == BurnKey(burn));
    }
}
