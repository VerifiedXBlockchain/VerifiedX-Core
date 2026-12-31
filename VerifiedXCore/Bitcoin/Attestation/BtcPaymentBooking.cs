using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// The content of a payment booking (<see cref="TransactionType.VBTC_V2_PAYMENT_BOOKED"/>): a vault's Bitcoin payment
    /// the chain keeps as made for nothing open, and the withdrawal request it was made for.
    ///
    /// A withdrawal is signed once its request is deep enough, and the signed Bitcoin transaction is final. A rewind deeper
    /// than that removes the request with its block while the payment still confirms. The chain then keeps the payment as
    /// made for nothing (<see cref="VaultPaymentRow"/>) and nobody is debited: the vault's owner carries it. Mining the
    /// request again books it, but only while its requester can still afford it and the request itself can still be mined
    /// (it may be too old, or its sender unable to pay its fee). A booking carries the requester's own signed request
    /// instead, and books it against its requester while the requester still holds what it asks for, never below zero: the
    /// request is recorded and debited as when it was first mined, and settled at once by the payment. A payment its
    /// requester cannot cover stays made for nothing. Its sender is no one and it pays no fee, like the other attestation
    /// transactions; its authority is the requester's signature on the request, and the payment the chain already holds.
    /// From <see cref="Globals.OrphanedPaymentBookingHeight"/>.
    ///
    /// The request can also be back on the chain when the payment confirms, and not be paid by it: fixed on other coins, or at
    /// its first rate while the payment was signed at a rate its requester raised it to on the chain that was left, or closed
    /// and refunded. From <see cref="Globals.SignedPaymentSettlesHeight"/> a booking of version 2 settles such a request. It carries
    /// the requester's signed raise as well when the payment's fee is above the request's own rate: the raise is evidence of the
    /// fee its requester signed for, so neither its age nor its nonce matters. A request that was refunded is debited again first,
    /// under the same condition as above; one still open was never refunded, and nobody is debited.
    /// From <see cref="Globals.SignedExitPaymentSettlesHeight"/> version 3 settles a bridge exit's part the same way (BtcPaymentBooking.Exits.cs).
    /// From there on, where another's payment settled the request or part and nothing equal to it is open, its booking writes down on the
    /// payment whom it was signed for: whoever the other payment was signed for can then be booked with this one, on the chain or not
    /// (<see cref="BtcWithdrawals.NoteSignedFor"/>).
    /// </summary>
    public sealed partial class BtcPaymentBooking
    {
        [JsonProperty(Order = 1)] public int V { get; set; } = 1;
        /// <summary>The vault that paid.</summary>
        [JsonProperty(Order = 2)] public string ContractUID { get; set; } = "";
        /// <summary>The Bitcoin transaction that paid, as the kept payment names it.</summary>
        [JsonProperty(Order = 3)] public string Txid { get; set; } = "";
        /// <summary>The withdrawal request the payment was made for: the requester's own signed transaction, as JSON.</summary>
        [JsonProperty(Order = 4)] public string Request { get; set; } = "";
        /// <summary>
        /// The paying key's holders' word that they signed this payment for this request (<see cref="BtcPaymentBookingAttest"/>):
        /// as many as the key signs with. A request's own timestamp is the requester's to choose, so it alone cannot show
        /// which request a payment was for.
        /// </summary>
        [JsonProperty(Order = 5)] public List<Attestation> Attestations { get; set; } = new();
        /// <summary>Version 2: the requester's own signed fee raise of the request, as JSON, when the payment's fee is above the request's rate; null otherwise.</summary>
        [JsonProperty(Order = 6)] public string? Raise { get; set; }

        /// <summary>The version that settles a request that is on the chain (<see cref="Globals.SignedPaymentSettlesHeight"/>).</summary>
        public const int OnChainVersion = 2;

        public sealed class Attestation
        {
            [JsonProperty(Order = 1)] public string ValidatorAddress { get; set; } = "";
            [JsonProperty(Order = 2)] public string Signature { get; set; } = "";
        }

        private static readonly JsonSerializerSettings Canonical = new()
        {
            NullValueHandling = NullValueHandling.Ignore,
            Formatting = Formatting.None,
            MissingMemberHandling = MissingMemberHandling.Error,
        };

        public string ToCanonicalJson() => JsonConvert.SerializeObject(this, Canonical);

        /// <summary>Parses a booking's Data. False unless the text is exactly the canonical form of what it parses to.</summary>
        public static bool TryParse(string? data, out BtcPaymentBooking? booking, out string? reason)
        {
            booking = null;
            reason = null;
            if (string.IsNullOrWhiteSpace(data)) { reason = "a payment booking carries no data"; return false; }
            if (!ConsensusData.TryRead(data, out var token, out var readReason) || token is not JObject)
            { reason = $"the payment booking does not parse: {readReason ?? "not an object"}"; return false; }
            try { booking = ConsensusData.ToObject<BtcPaymentBooking>(token); }
            catch (Exception ex) { reason = $"the payment booking does not parse: {ex.Message}"; return false; }
            if (booking == null) { reason = "the payment booking does not parse"; return false; }
            if (!string.Equals(booking.ToCanonicalJson(), data, StringComparison.Ordinal))
            {
                booking = null;
                reason = "the payment booking is not in its canonical form";
                return false;
            }
            return true;
        }

        /// <summary>The kept payment's id, as the payment rows are keyed.</summary>
        public string PaymentId => VaultPaymentRow.IdOf(Txid, ContractUID);

        /// <summary>
        /// A booking of <paramref name="request"/> by the payment <paramref name="txid"/> of <paramref name="scUID"/>, as a transaction.
        /// <paramref name="onChain"/>: the request is on the chain (version 2), <paramref name="raise"/> its signed raise if it needs one.
        /// </summary>
        public static Transaction Create(Transaction request, string scUID, string txid, IEnumerable<Attestation>? attestations = null, bool onChain = false, Transaction? raise = null) =>
            BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED, Of(request, scUID, txid, attestations, onChain, raise).ToCanonicalJson());

        private static BtcPaymentBooking Of(Transaction request, string scUID, string txid, IEnumerable<Attestation>? attestations, bool onChain, Transaction? raise) => new()
        {
            V = onChain ? OnChainVersion : 1, ContractUID = scUID, Txid = txid, Request = RequestText(request),
            Attestations = (attestations ?? Enumerable.Empty<Attestation>()).ToList(), Raise = onChain && raise != null ? RequestText(raise) : null,
        };

        /// <summary>
        /// The one text of a withdrawal request a booking carries: the request's signed fields as JSON, in the order the
        /// transaction writes them, its signature as the node writes it (SignatureSpelling.NodeForm: the hash does not cover
        /// the signature, and its other forms verify alike), and none of this node's own records of it (its id, height,
        /// rating or status). From
        /// <see cref="Globals.CanonicalReadsHeight"/> a booking's Request is exactly this text of what it reads as, so a
        /// pending booking cannot be copied with its request re-ordered, re-spaced or padded under another hash.
        /// </summary>
        public static string RequestText(Transaction request) => JsonConvert.SerializeObject(new Transaction
        {
            Hash = request.Hash, ToAddress = request.ToAddress, FromAddress = request.FromAddress, Amount = request.Amount,
            Nonce = request.Nonce, Fee = request.Fee, Timestamp = request.Timestamp, Data = request.Data, UnlockTime = request.UnlockTime,
            Signature = VerifiedXCore.Services.SignatureSpelling.NodeForm(request.Signature), TransactionType = request.TransactionType,
        });

        /// <summary>The hash of the request a booking carries, or null when it does not read; of a bridge exit's, what stands for its burn (<see cref="NameOfExit"/>).</summary>
        public static string? RequestHashOf(BtcPaymentBooking booking) =>
            booking.V == ExitVersion ? NameOfExit(booking.Burn) : ConsensusData.TryRead(booking.Request, out var token, out _) && token is JObject request ? request["Hash"]?.ToString() : null;

        /// <summary>What a valid booking books: the request as one vault's request, and the payment that settles it.</summary>
        public sealed class Plan
        {
            /// <summary>Null for a bridge exit's booking (version 3).</summary>
            public Transaction? Request { get; init; }
            public VaultPaymentRow Payment { get; init; } = null!;
            public VaultWithdrawalRow Draft { get; init; } = null!;
            /// <summary>Version 2: <see cref="Draft"/> is the request's row on this chain, or the open one that is owed the payment in its place.</summary>
            public bool OnChain { get; init; }
            /// <summary>What is debited of the requester again first: the amount a request on this chain was refunded. 0 when it was not.</summary>
            public decimal DebitAgain { get; init; }
            /// <summary>Not null: nothing is settled, it is written down that this payment was signed for <see cref="Draft"/>, which another's settled (<see cref="BtcWithdrawals.NoteSignedFor"/>).</summary>
            public string? NotedTxid { get; init; }
        }

        public static bool Active(long vfxHeight) => vfxHeight >= Globals.OrphanedPaymentBookingHeight;

        /// <summary>The withdrawal request a booking carries, read as <see cref="Refusal"/> reads it; null when it does not read.</summary>
        public static Transaction? RequestOf(BtcPaymentBooking booking) => ReadTransaction(booking.Request);

        private static Transaction? ReadTransaction(string text)
        {
            if (!ConsensusData.TryRead(text, out var token, out _) || token is not JObject) return null;
            try { return ConsensusData.ToObject<Transaction>(token); }
            catch { return null; }
        }

        /// <summary>The fee raise a booking carries (version 2), read as <see cref="Refusal"/> reads it; null when it carries none or it does not read.</summary>
        public static Transaction? RaiseOf(BtcPaymentBooking booking) => booking.Raise == null ? null : ReadTransaction(booking.Raise);

        /// <summary>
        /// Who a booking debits on its vault and how much, read from its request as <see cref="Refusal"/> reads it; null when
        /// the request does not read as a withdrawal from that vault, or is on the chain and was not refunded.
        /// </summary>
        public static (string Requester, decimal Amount)? DebitOf(BtcPaymentBooking booking)
        {
            var request = RequestOf(booking);
            if (request == null || string.IsNullOrEmpty(request.FromAddress)) return null;
            if (booking.V == OnChainVersion && !(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, booking.ContractUID)) is { } row && WasRefunded(row))) return null;
            return OneVaultRequest(request, booking.ContractUID) is { } one ? (request.FromAddress, one.Amount) : null;
        }

        // Keep just the request's fields. Whether an on-chain request was refunded can change while the booking waits.
        internal sealed record BookingDebit(string Uid, string Holder, decimal Amount, string? RefundRef)
        {
            internal bool Applies() => RefundRef == null || BtcAttestStore.Withdrawal(RefundRef) is { } row && WasRefunded(row);
        }

        internal static BookingDebit? ReadDebit(string? text)
        {
            if (!TryParse(text, out var booking, out _) || booking == null || RequestOf(booking) is not { } request
                || string.IsNullOrEmpty(request.FromAddress) || OneVaultRequest(request, booking.ContractUID) is not { } one) return null;
            return new(booking.ContractUID, request.FromAddress, one.Amount,
                booking.V == OnChainVersion ? BtcWithdrawals.RefOf(request.Hash, booking.ContractUID) : null);
        }

        /// <summary>Whether a request on this chain was closed unpaid, its whole amount given back to its requester.</summary>
        private static bool WasRefunded(VaultWithdrawalRow row) =>
            row.State is VaultWithdrawalState.Void or VaultWithdrawalState.Expired or VaultWithdrawalState.Cancelled;

        /// <summary>
        /// Why the booking is refused against the state it lands on (before its block at validation, the same state at
        /// apply), or null with what it books in <paramref name="plan"/>. At admission (<paramref name="admission"/>), and in
        /// blocks from <see cref="Globals.StrictBookingAttestationsHeight"/>, its attestations are judged strictly
        /// (<see cref="BtcPaymentBookingAttest.Refusal"/>).
        /// </summary>
        public static string? Refusal(BtcPaymentBooking booking, long vfxHeight, out Plan? plan, LiteDatabase? db = null, bool requireAttestations = true, bool admission = false)
        {
            plan = null;
            if (!Active(vfxHeight)) return "payment bookings are not accepted before their height";
            if (booking.V == ExitVersion && vfxHeight >= Globals.SignedExitPaymentSettlesHeight) return ExitRefusal(booking, vfxHeight, out plan, db, requireAttestations);
            var onChain = booking.V == OnChainVersion && vfxHeight >= Globals.SignedPaymentSettlesHeight;
            if (booking.V != 1 && !onChain) return "unknown payment booking version";
            if (!onChain && booking.Raise != null) return "a version 1 booking carries no fee raise";
            if (booking.Burn != null || booking.Rate != null) return "a booking of a withdrawal request names no burn";
            var scUID = booking.ContractUID;
            if (VaultRefusal(scUID, db) is { } unwatched) return unwatched;

            // The request: the requester's own, signed, for this vault.
            Transaction? request;
            if (!ConsensusData.TryRead(booking.Request, out var requestToken, out var requestReason) || requestToken is not JObject)
                return $"the booked request does not parse: {requestReason ?? "not an object"}";
            try { request = ConsensusData.ToObject<Transaction>(requestToken); }
            catch (Exception ex) { return $"the booked request does not parse: {ex.Message}"; }
            if (request == null || request.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST)
                return "a booking carries a withdrawal request";
            if (vfxHeight >= Globals.CanonicalReadsHeight && !string.Equals(RequestText(request), booking.Request, StringComparison.Ordinal))
                return "the booked request is not in its canonical form";
            if (string.IsNullOrEmpty(request.Hash) || !string.Equals(request.Hash, request.GetHash(), StringComparison.Ordinal))
                return "the booked request's hash is not the hash of its content";
            if (string.IsNullOrEmpty(request.FromAddress) || string.IsNullOrEmpty(request.Signature)
                || !VerifiedXCore.Services.SignatureService.VerifySignature(request.FromAddress, request.Hash, request.Signature))
                return "the booked request is not signed by its requester";
            var one = OneVaultRequest(request, scUID);
            if (one == null) return $"the booked request does not withdraw from vault {scUID}";

            var row = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, scUID), db);
            if (onChain)
            {
                if (row == null || VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, scUID) == null)
                    return $"withdrawal request {request.Hash} on vault {scUID} is not on this chain; a version 1 booking books it";
                if (row.State == VaultWithdrawalState.Released || row.State == VaultWithdrawalState.Settled && !BtcWithdrawals.MayBeOwedInstead(row, vfxHeight))
                    return $"withdrawal request {request.Hash} on vault {scUID} is already closed ({row.State})";
            }
            else
            {
                // Never mined on this chain: booked once, and the request itself is refused after it (its row is there).
                if (row != null || VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, scUID) != null)
                    return $"withdrawal request {request.Hash} on vault {scUID} is already on this chain";
                if (VBTCWithdrawalRequest.UniqueIdReuseError(request.FromAddress, one.UniqueId, scUID, request.Hash, vfxHeight) is { } reused)
                    return reused;
            }

            var exactly = admission || vfxHeight >= Globals.PaymentNamedExactlyHeight;
            if (PaymentRefusal(booking, vfxHeight, exactly, out var payment, db) is { } notKept) return notKept;
            // The request was made before Bitcoin showed the payment: it is what the payment was signed for, not a request
            // written afterwards to match a payment someone saw.
            if (request.Timestamp > payment!.ReportTimestamp)
                return $"withdrawal request {request.Hash} was made after payment {booking.Txid} was reported";
            // And the paying key's holders say it was what they signed the payment for.
            if (requireAttestations && BtcPaymentBookingAttest.Refusal(BtcWithdrawals.AsSigned(payment, vfxHeight, db), request.Hash, booking.Attestations, db,
                    strict: admission || onChain || vfxHeight >= Globals.StrictBookingAttestationsHeight) is { } unvouched)
                return unvouched;
            if (onChain) return OnChainRefusal(booking, request, one, row!, payment, vfxHeight, exactly, out plan, db);

            // It pays the request: its destination, the amount less what a request there now leaves for the vault's fees.
            if (DraftOf(request, one, scUID, vfxHeight, db) is not { } draft)
                return "the booked request's destination is not a Bitcoin address on this network";
            if (BtcWithdrawals.PaidOutput(draft, payment.Outputs, payment.InputSats, vfxHeight, db, atLeastItsOwn: false) == null) // nothing is fixed for it here to hold the payout to
                return $"payment {booking.Txid} does not pay withdrawal request {request.Hash}'s destination and amount";

            if (CannotCover(request, one, scUID, vfxHeight) is { } uncovered) return uncovered;

            plan = new Plan { Request = one.AsSingle, Payment = payment, Draft = draft };
            return null;
        }

        /// <summary>The row <paramref name="request"/> would have on the vault, mined at the height; null when its destination is no Bitcoin address.</summary>
        private static VaultWithdrawalRow? DraftOf(Transaction request, OneVault one, string scUID, long vfxHeight, LiteDatabase? db)
        {
            var draft = new VaultWithdrawalRow
            {
                Ref = BtcWithdrawals.RefOf(request.Hash, scUID), SmartContractUID = scUID, RequestHash = request.Hash, Requester = request.FromAddress,
                AmountSats = (long)(one.Amount * BtcAttestBalance.SatsPerBtc), FeeRate = one.FeeRate, RequestVfxHeight = vfxHeight, State = VaultWithdrawalState.Waiting,
            };
            if (!BtcCanonicalWithdrawal.TryDestinationScript(one.BtcAddress, out var script)) return null;
            draft.DestinationScriptHex = script;
            draft.ShortfallShareSats = BtcWithdrawals.ShortfallShare(scUID, draft.AmountSats, vfxHeight, db);
            return draft;
        }

        /// <summary>Why a booking names no vault the chain watches, or null.</summary>
        private static string? VaultRefusal(string scUID, LiteDatabase? db) =>
            string.IsNullOrEmpty(scUID) ||
            (db == null ? VaultKeyCheckReads.CurrentKey(scUID) : BtcAttestStore.ScriptRowForVault(scUID, db)) is not { } key ||
            !string.Equals(key.SmartContractUID, scUID, StringComparison.Ordinal)
                ? $"no vault {scUID} is watched (a booking names the vault's UID exactly)" : null;

        /// <summary>
        /// The payment a booking names: kept by the chain as made for nothing open, not taken since, still within its window. Why there is none, or null.
        /// The look-up finds an id written in other letters as well. With <paramref name="exactly"/> a booking has to spell its payment's id
        /// as the chain does: spelled one way only, it has no copies beside it in a mempool.
        /// </summary>
        private static string? PaymentRefusal(BtcPaymentBooking booking, long vfxHeight, bool exactly, out VaultPaymentRow? payment, LiteDatabase? db)
        {
            payment = BtcAttestStore.Payment(booking.Txid, booking.ContractUID, db);
            if (payment == null) return $"vault {booking.ContractUID} has no payment {booking.Txid} made for nothing open";
            if (exactly && !string.Equals(payment.Txid, booking.Txid, StringComparison.Ordinal)) return $"a booking names its payment as the chain does ({payment.Txid})";
            if (payment.ClaimedByRef != null) return $"payment {booking.Txid} already settled {payment.ClaimedByRef}";
            if (payment.Dropped) return $"payment {booking.Txid} is no longer on Bitcoin's chain";
            return payment.SeenAtVfxHeight < vfxHeight - BtcAttestRules.RememberedPaymentBlocks ? $"payment {booking.Txid} was kept longer ago than a payment is booked" : null;
        }

        /// <summary>
        /// Its requester holds what the request debits, by the figure a request mined now is judged by: a booking never
        /// takes its requester below zero. A payment its requester cannot cover stays made for nothing, the owner's to carry.
        /// </summary>
        private static string? CannotCover(Transaction request, OneVault one, string scUID, long vfxHeight)
        {
            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
            if (scState == null) return $"vault {scUID} has no contract state";
            var holds = request.FromAddress == scState.OwnerAddress
                ? VBTCService.AttestedOwnerSpendable(scState, request.FromAddress, vfxHeight)
                : VaultLedgerStore.Balance(scState, request.FromAddress);
            return holds < one.Amount
                ? $"withdrawal request {request.Hash}'s requester holds {holds} on vault {scUID}, less than the {one.Amount} it asks for" : null;
        }

        /// <summary>
        /// The rest of <see cref="Refusal"/> for a request that is on this chain and not paid (version 2): the payment pays its
        /// destination and amount, at a fee its requester signed for, and one that was refunded can be debited again.
        /// </summary>
        private static string? OnChainRefusal(BtcPaymentBooking booking, Transaction request, OneVault one, VaultWithdrawalRow row, VaultPaymentRow payment, long vfxHeight, bool exactly, out Plan? plan, LiteDatabase? db)
        {
            plan = null;
            // The payment may pay less than the transactions fixed for the request here (PaysAtLeastItsOwn): what it left out went to
            // Bitcoin's miners, so it is held to the highest rate its requester signed instead.
            // A raise that is on the chain is the rate of the transactions fixed under it.
            var rate = row.Pins.Where(p => !p.IsRelease).Select(p => p.FeeRate).Append(one.FeeRate).Max();
            if (booking.Raise != null)
            {
                if (SignedRaiseRefusal(booking.Raise, request, row, vfxHeight, exactly, out var raised, db) is { } notItsRaise) return notItsRaise;
                rate = Math.Max(rate, raised);
            }
            var signed = BtcWithdrawals.AsSigned(payment, vfxHeight, db);
            var fee = signed.InputSats - signed.Outputs.Sum(o => o.Sats);
            var signedFor = BtcCanonicalWithdrawal.VSize(signed.Inputs.Count) * Math.Clamp(rate, 0, BtcCanonicalWithdrawal.MaxFeeRate);
            if (fee > signedFor)
                return $"payment {signed.Txid} costs {fee} sats of Bitcoin fee, more than the {signedFor} sats withdrawal request {request.Hash}'s requester signed for ({rate} sat/vB)";

            // Paid already, by what may be the payment of an equal one: that one is owed this.
            if (row.State == VaultWithdrawalState.Settled)
            {
                if (BtcWithdrawals.OwedInstead(row, payment, vfxHeight, db) is not { } instead)
                {
                    if (BtcWithdrawals.MayBeNotedFor(row, payment, signed, vfxHeight, db))
                    {
                        plan = new Plan { Request = one.AsSingle, Payment = payment, Draft = row, OnChain = true, NotedTxid = signed.Txid };
                        return null;
                    }
                    return $"withdrawal request {request.Hash} on vault {booking.ContractUID} is already closed ({row.State}), and nothing equal to it is open";
                }
                plan = new Plan { Request = one.AsSingle, Payment = payment, Draft = instead, OnChain = true };
                return null;
            }
            row.ShortfallShareSats = BtcWithdrawals.ShareOfVouched(row, payment, vfxHeight, db);
            if (BtcWithdrawals.PaidOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db, atLeastItsOwn: false) == null)
                return $"payment {booking.Txid} does not pay withdrawal request {request.Hash}'s destination and amount";

            var refunded = WasRefunded(row);
            if (refunded && CannotCover(request, one, booking.ContractUID, vfxHeight) is { } uncovered) return uncovered;
            plan = new Plan { Request = one.AsSingle, Payment = payment, Draft = row, OnChain = true, DebitAgain = refunded ? one.Amount : 0M };
            return null;
        }

        /// <summary>
        /// Why <paramref name="text"/> is not a fee raise the request's requester signed for it on this vault, or null with the rate it names.
        /// It was mined on a chain that was left or never at all; what counts is that its requester signed that rate for this withdrawal.
        /// A release is no raise: it pays the requester nothing. With <paramref name="exactly"/> it names the withdrawal by the hash of its
        /// request and the UID of its vault, in capitals or not, and no look-up is asked what else might stand for them.
        /// </summary>
        private static string? SignedRaiseRefusal(string text, Transaction request, VaultWithdrawalRow row, long vfxHeight, bool exactly, out long feeRate, LiteDatabase? db)
        {
            feeRate = 0;
            if (!ConsensusData.TryRead(text, out var token, out var reason) || token is not JObject)
                return $"the booking's fee raise does not parse: {reason ?? "not an object"}";
            Transaction? raise;
            try { raise = ConsensusData.ToObject<Transaction>(token); }
            catch (Exception ex) { return $"the booking's fee raise does not parse: {ex.Message}"; }
            if (raise == null || !string.Equals(RequestText(raise), text, StringComparison.Ordinal)) return "the booking's fee raise is not in its canonical form";
            // The withdrawal it names is this one. Below the height it is looked up, as a raise that is mined is.
            if (BtcWithdrawals.FeeBumpAsked(raise, vfxHeight) is not { } asked
                || (exactly ? !string.Equals(asked.RequestHash, row.RequestHash, StringComparison.OrdinalIgnoreCase) || !string.Equals(asked.ContractUID, row.SmartContractUID, StringComparison.OrdinalIgnoreCase)
                    : BtcWithdrawals.FeeBumpRef(raise) is not { } named || BtcAttestStore.Withdrawal(named, db)?.Ref != row.Ref))
                return $"the booking's fee raise names another withdrawal than request {request.Hash} on vault {row.SmartContractUID}";
            if (asked.IsRelease) return "the booking carries a release, which raises no fee";
            if (asked.FeeRate is <= 0 or > BtcCanonicalWithdrawal.MaxFeeRate) return $"the booking's fee raise names {asked.FeeRate} sat/vB";
            if (string.IsNullOrEmpty(raise.Hash) || !string.Equals(raise.Hash, raise.GetHash(), StringComparison.Ordinal))
                return "the booking's fee raise's hash is not the hash of its content";
            if (!string.Equals(raise.FromAddress, request.FromAddress, StringComparison.Ordinal) || string.IsNullOrEmpty(raise.Signature)
                || !VerifiedXCore.Services.SignatureService.VerifySignature(raise.FromAddress, raise.Hash, raise.Signature))
                return "the booking's fee raise is not signed by the request's requester";
            feeRate = asked.FeeRate;
            return null;
        }

        internal static Action? BeforeApplyCheckForTests;

        /// <summary>
        /// Books it: the request is recorded and its requester debited as when a request is mined, and settled at once by the
        /// payment. Judged again against the state it lands on first: a payment an earlier transaction of the block took (a
        /// bridge exit's part), or a requester an earlier transaction left holding less than the request, books nothing.
        /// </summary>
        public static void Apply(Transaction tx, long vfxHeight)
        {
            using var applying = new BtcWithdrawals.ApplyingPins(vfxHeight, null);
            if (!TryParse(tx.Data, out var booking, out var reason) || booking == null)
            {
                SCLogUtility.Log($"Payment booking {tx.Hash} not applied: {reason}", "BtcPaymentBooking.Apply()");
                return;
            }
            BeforeApplyCheckForTests?.Invoke();
            var refusal = Refusal(booking, vfxHeight, out var plan);
            if (refusal != null || plan == null)
            {
                SCLogUtility.Log($"Payment booking {tx.Hash} not applied: {refusal}", "BtcPaymentBooking.Apply()");
                return;
            }
            if (plan.NotedTxid is { } signedTxid)
            {
                BtcWithdrawals.NoteSignedFor(plan.Payment, signedTxid, plan.Draft);
                SCLogUtility.Log($"Vault {booking.ContractUID}: payment {signedTxid} was signed for {plan.Draft.Ref}, which {plan.Draft.SettledTxid} settled; whoever that one was signed for is owed payment {booking.Txid}.", "BtcPaymentBooking.Apply()");
                return;
            }
            if (plan.Request == null)
            {
                BtcWithdrawals.SettleByVouchedPayment(plan.Draft, plan.Payment, vfxHeight);
                SCLogUtility.Log($"Vault {booking.ContractUID}: payment {booking.Txid} booked for the bridge exit of burn {booking.Burn}, which was not paid by it; it settles {plan.Draft.Ref}.", "BtcPaymentBooking.Apply()");
                return;
            }
            // Closing a fixed withdrawal changes the sweep fees. A missing or refunded
            // request has no fixed row before the booking and none after it.
            using var figures = !plan.OnChain || WasRefunded(plan.Draft) ? new VaultFigureReads.Booking(plan.Draft.Ref) : null;
            if (plan.OnChain)
            {
                if (plan.DebitAgain > 0M && !Data.StateData.DebitVbtcWithdrawalEscrow(booking.ContractUID, plan.Draft.Requester, plan.DebitAgain))
                    throw new IOException($"Payment booking {tx.Hash}: {plan.DebitAgain} refunded to {plan.Draft.Requester} on vault {booking.ContractUID} could not be debited again.");
                BtcWithdrawals.SettleByVouchedPayment(plan.Draft, plan.Payment, vfxHeight);
                if (figures != null) figures.Settled = plan.Draft.State == VaultWithdrawalState.Settled;
                SCLogUtility.Log($"Vault {booking.ContractUID}: payment {booking.Txid} booked for withdrawal request {plan.Request.Hash} of {plan.Draft.Requester}, which was not paid by it{(plan.DebitAgain > 0M ? $"; the {plan.DebitAgain} it was refunded is debited again" : "")}.",
                    "BtcPaymentBooking.Apply()");
                return;
            }
            plan.Request.Height = vfxHeight;
            Data.StateData.ApplyWithdrawalRequest(plan.Request);
            var row = BtcAttestStore.Withdrawal(plan.Draft.Ref)
                ?? throw new IOException($"Payment booking {tx.Hash}: withdrawal request {plan.Request.Hash} was recorded but its row on vault {booking.ContractUID} was not written.");
            if (!BtcWithdrawals.ClaimNamedPayment(row, plan.Payment, vfxHeight))
                throw new IOException($"Payment booking {tx.Hash}: payment {booking.Txid} did not settle withdrawal request {plan.Request.Hash} it was judged to pay.");
            figures!.Settled = row.State == VaultWithdrawalState.Settled;
            SCLogUtility.Log($"Vault {booking.ContractUID}: payment {booking.Txid} booked against {plan.Request.FromAddress} for withdrawal request {plan.Request.Hash}, which a rewind had removed.",
                "BtcPaymentBooking.Apply()");
        }

        /// <summary>One vault's part of a withdrawal request.</summary>
        private sealed class OneVault
        {
            public decimal Amount { get; init; }
            public string BtcAddress { get; init; } = "";
            public int FeeRate { get; init; }
            public string UniqueId { get; init; } = "";
            /// <summary>The request as a request on this vault alone, with the original's hash, sender, time and signature.</summary>
            public Transaction AsSingle { get; init; } = null!;
        }

        private static OneVault? OneVaultRequest(Transaction request, string scUID)
        {
            try
            {
                if (!ConsensusData.TryRead(request.Data, out var dataToken, out _) || dataToken is not JObject data) return null;
                var btcAddress = data["BTCAddress"]?.ToObject<string?>();
                var feeRate = data["FeeRate"]?.ToObject<int?>();
                if (string.IsNullOrEmpty(btcAddress) || feeRate == null) return null;
                var uniqueId = data["UniqueId"]?.ToObject<string?>() ?? request.Hash;
                decimal? amount = null;
                if (data["Inputs"] is JArray inputs)
                {
                    var mine = inputs.Where(i => string.Equals(i["SCUID"]?.ToObject<string?>(), scUID, StringComparison.Ordinal)).ToList();
                    if (mine.Count != 1) return null;
                    amount = mine[0]["Amount"]?.ToObject<decimal?>();
                }
                else if (string.Equals(data["ContractUID"]?.ToObject<string?>(), scUID, StringComparison.Ordinal))
                    amount = data["Amount"]?.ToObject<decimal?>();
                if (amount is not > 0M) return null;
                var single = new JObject
                {
                    ["Function"] = "VBTCWithdrawalRequest()", ["ContractUID"] = scUID, ["BTCAddress"] = btcAddress, ["Amount"] = amount.Value,
                    ["FeeRate"] = feeRate.Value, ["UniqueId"] = uniqueId,
                };
                if (data["OriginalRequestTime"] != null) single["OriginalRequestTime"] = data["OriginalRequestTime"];
                if (data["OriginalSignature"] != null) single["OriginalSignature"] = data["OriginalSignature"];
                var asSingle = new Transaction
                {
                    Hash = request.Hash, // the request's own hash: its rows and its debit are the request's
                    FromAddress = request.FromAddress, ToAddress = request.ToAddress, // recorded, never hashed or sent: its VFX amount and fee are not booked
                    Timestamp = request.Timestamp, TransactionType = request.TransactionType, Signature = request.Signature,
                    Data = single.ToString(Formatting.None),
                };
                return new OneVault { Amount = amount.Value, BtcAddress = btcAddress, FeeRate = feeRate.Value, UniqueId = uniqueId, AsSingle = asSingle };
            }
            catch (Exception ex)
            {
                VerifiedXCore.Data.StateData.IsOutOfMemory(ex); // noted: the booking would be passed over here alone
                return null;
            }
        }

        /// <summary>
        /// The kept payments of <paramref name="scUID"/> that pay <paramref name="request"/> and could book it once their
        /// holders vouch for it: what a validator holding the request after a rewind sends a booking for. The payment this
        /// validator's own signing record names for the request comes first; two requests for one destination and amount
        /// match each other's payment too, and only the one the holders signed for it will be vouched for. Each is judged in
        /// full (<see cref="Refusal"/>) when it is its turn; one that does not pay what the request asks for, or none while its
        /// requester does not hold that, is left out before.
        /// </summary>
        /// <param name="unclaimed">The vault's payments to look through (<see cref="UnclaimedPaymentsOf"/>).</param>
        public static IEnumerable<VaultPaymentRow> BookablePayments(Transaction request, string scUID, long vfxHeight, IReadOnlyList<VaultPaymentRow> unclaimed)
        {
            var made = unclaimed.Where(p => request.Timestamp <= p.ReportTimestamp).ToList();
            if (made.Count == 0 || OneVaultRequest(request, scUID) is not { } one || DraftOf(request, one, scUID, vfxHeight, null) is not { } draft)
                return Enumerable.Empty<VaultPaymentRow>();
            var paying = made.Where(p => BtcWithdrawals.PaidOutput(draft, p.Outputs, p.InputSats, vfxHeight, null, atLeastItsOwn: false) != null).ToList();
            if (paying.Count == 0 || CannotCover(request, one, scUID, vfxHeight) != null) return Enumerable.Empty<VaultPaymentRow>();
            var signedHere = FrostSignedWithdrawalEvidence.AllFor(request.Hash)
                .Where(e => string.Equals(FROST.FrostSigningAuthorization.VaultOf(e.ScUID), scUID, StringComparison.Ordinal))
                .Select(e => e.BtcTxId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return paying.OrderBy(p => signedHere.Contains(BtcWithdrawals.AsSigned(p, vfxHeight).Txid) ? 0 : 1).ThenBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal)
                .Where(p => Refusal(new BtcPaymentBooking { ContractUID = scUID, Txid = p.Txid, Request = RequestText(request) }, vfxHeight, out _, requireAttestations: false) == null);
        }

        /// <summary>The vault's kept payments a booking at <paramref name="vfxHeight"/> may name (<see cref="PaymentRefusal"/>).</summary>
        public static List<VaultPaymentRow> UnclaimedPaymentsOf(string scUID, long vfxHeight) =>
            BtcAttestStore.PaymentsOfSeenSince(scUID, vfxHeight - BtcAttestRules.RememberedPaymentBlocks).Where(p => p.ClaimedByRef == null && !p.Dropped).ToList();

        /// <summary>
        /// Why <paramref name="payment"/> cannot be booked for a request that is on this chain (version 2), with <paramref name="raise"/>
        /// if its requester signed one, whatever its holders say; null when only their word is missing.
        /// </summary>
        public static string? RefusalUnattested(Transaction request, VaultPaymentRow payment, long vfxHeight, Transaction? raise) =>
            Refusal(Of(request, payment.SmartContractUID, payment.Txid, null, onChain: true, raise), vfxHeight, out _, requireAttestations: false);
    }
}
