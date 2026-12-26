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
    /// </summary>
    public sealed class BtcPaymentBooking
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

        /// <summary>A booking of <paramref name="request"/> by the payment <paramref name="txid"/> of <paramref name="scUID"/>, as a transaction.</summary>
        public static Transaction Create(Transaction request, string scUID, string txid, IEnumerable<Attestation>? attestations = null) =>
            BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED,
                new BtcPaymentBooking { ContractUID = scUID, Txid = txid, Request = RequestText(request), Attestations = (attestations ?? Enumerable.Empty<Attestation>()).ToList() }.ToCanonicalJson());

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

        /// <summary>The hash of the request a booking carries, or null when it does not read.</summary>
        public static string? RequestHashOf(BtcPaymentBooking booking) =>
            ConsensusData.TryRead(booking.Request, out var token, out _) && token is JObject request ? request["Hash"]?.ToString() : null;

        /// <summary>What a valid booking books: the request as one vault's request, and the payment that settles it.</summary>
        public sealed class Plan
        {
            public Transaction Request { get; init; } = null!;
            public VaultPaymentRow Payment { get; init; } = null!;
            public VaultWithdrawalRow Draft { get; init; } = null!;
        }

        public static bool Active(long vfxHeight) => vfxHeight >= Globals.OrphanedPaymentBookingHeight;

        /// <summary>The withdrawal request a booking carries, read as <see cref="Refusal"/> reads it; null when it does not read.</summary>
        public static Transaction? RequestOf(BtcPaymentBooking booking)
        {
            if (!ConsensusData.TryRead(booking.Request, out var token, out _) || token is not JObject) return null;
            try { return ConsensusData.ToObject<Transaction>(token); }
            catch { return null; }
        }

        /// <summary>
        /// Who a booking debits on its vault and how much, read from its request as <see cref="Refusal"/> reads it; null when
        /// the request does not read as a withdrawal from that vault.
        /// </summary>
        public static (string Requester, decimal Amount)? DebitOf(BtcPaymentBooking booking)
        {
            var request = RequestOf(booking);
            if (request == null || string.IsNullOrEmpty(request.FromAddress)) return null;
            return OneVaultRequest(request, booking.ContractUID) is { } one ? (request.FromAddress, one.Amount) : null;
        }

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
            if (booking.V != 1) return "unknown payment booking version";
            var scUID = booking.ContractUID;
            if (string.IsNullOrEmpty(scUID) || BtcAttestStore.ScriptRowForVault(scUID, db) is not { } key || !string.Equals(key.SmartContractUID, scUID, StringComparison.Ordinal))
                return $"no vault {scUID} is watched (a booking names the vault's UID exactly)";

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

            // Never mined on this chain: booked once, and the request itself is refused after it (its row is there).
            if (BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, scUID), db) != null || VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, scUID) != null)
                return $"withdrawal request {request.Hash} on vault {scUID} is already on this chain";
            if (VBTCWithdrawalRequest.UniqueIdReuseError(request.FromAddress, one.UniqueId, scUID, request.Hash, vfxHeight) is { } reused)
                return reused;

            // The payment: kept by the chain as made for nothing open, not taken since, still within its window.
            var payment = BtcAttestStore.Payment(booking.Txid, scUID, db);
            if (payment == null) return $"vault {scUID} has no payment {booking.Txid} made for nothing open";
            if (payment.ClaimedByRef != null) return $"payment {booking.Txid} already settled {payment.ClaimedByRef}";
            if (payment.Dropped) return $"payment {booking.Txid} is no longer on Bitcoin's chain";
            if (payment.SeenAtVfxHeight < vfxHeight - BtcAttestRules.RememberedPaymentBlocks)
                return $"payment {booking.Txid} was kept longer ago than a payment is booked";
            // The request was made before Bitcoin showed the payment: it is what the payment was signed for, not a request
            // written afterwards to match a payment someone saw.
            if (request.Timestamp > payment.ReportTimestamp)
                return $"withdrawal request {request.Hash} was made after payment {booking.Txid} was reported";
            // And the paying key's holders say it was what they signed the payment for.
            if (requireAttestations && BtcPaymentBookingAttest.Refusal(payment, request.Hash, booking.Attestations, db,
                    strict: admission || vfxHeight >= Globals.StrictBookingAttestationsHeight) is { } unvouched)
                return unvouched;

            // It pays the request: its destination, the amount less what a request there now leaves for the vault's fees.
            var draft = new VaultWithdrawalRow
            {
                Ref = BtcWithdrawals.RefOf(request.Hash, scUID), SmartContractUID = scUID, RequestHash = request.Hash, Requester = request.FromAddress,
                AmountSats = (long)(one.Amount * BtcAttestBalance.SatsPerBtc), FeeRate = one.FeeRate, RequestVfxHeight = vfxHeight, State = VaultWithdrawalState.Waiting,
            };
            if (!BtcCanonicalWithdrawal.TryDestinationScript(one.BtcAddress, out var script))
                return "the booked request's destination is not a Bitcoin address on this network";
            draft.DestinationScriptHex = script;
            draft.ShortfallShareSats = BtcWithdrawals.ShortfallShare(scUID, draft.AmountSats, vfxHeight, db);
            if (BtcWithdrawals.PaidOutput(draft, payment.Outputs, payment.InputSats, vfxHeight, db) == null)
                return $"payment {booking.Txid} does not pay withdrawal request {request.Hash}'s destination and amount";

            // Its requester holds what the request debits, by the figure a request mined now is judged by: a booking never
            // takes its requester below zero. A payment its requester cannot cover stays made for nothing, the owner's to carry.
            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
            if (scState == null) return $"vault {scUID} has no contract state";
            var holds = request.FromAddress == scState.OwnerAddress
                ? VBTCService.AttestedOwnerSpendable(scState, request.FromAddress, vfxHeight)
                : VaultLedgerStore.Balance(scState, request.FromAddress);
            if (holds < one.Amount)
                return $"withdrawal request {request.Hash}'s requester holds {holds} on vault {scUID}, less than the {one.Amount} it asks for";

            plan = new Plan { Request = one.AsSingle, Payment = payment, Draft = draft };
            return null;
        }

        /// <summary>
        /// Books it: the request is recorded and its requester debited as when a request is mined, and settled at once by the
        /// payment. Judged again against the state it lands on first: a payment an earlier transaction of the block took (a
        /// bridge exit's part), or a requester an earlier transaction left holding less than the request, books nothing.
        /// </summary>
        public static void Apply(Transaction tx, long vfxHeight)
        {
            if (!TryParse(tx.Data, out var booking, out var reason) || booking == null)
            {
                SCLogUtility.Log($"Payment booking {tx.Hash} not applied: {reason}", "BtcPaymentBooking.Apply()");
                return;
            }
            var refusal = Refusal(booking, vfxHeight, out var plan);
            if (refusal != null || plan == null)
            {
                SCLogUtility.Log($"Payment booking {tx.Hash} not applied: {refusal}", "BtcPaymentBooking.Apply()");
                return;
            }
            plan.Request.Height = vfxHeight;
            Data.StateData.ApplyWithdrawalRequest(plan.Request);
            var row = BtcAttestStore.Withdrawal(plan.Draft.Ref)
                ?? throw new IOException($"Payment booking {tx.Hash}: withdrawal request {plan.Request.Hash} was recorded but its row on vault {booking.ContractUID} was not written.");
            if (!BtcWithdrawals.ClaimNamedPayment(row, plan.Payment, vfxHeight))
                throw new IOException($"Payment booking {tx.Hash}: payment {booking.Txid} did not settle withdrawal request {plan.Request.Hash} it was judged to pay.");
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
            catch { return null; }
        }

        /// <summary>
        /// The kept payments of <paramref name="scUID"/> that pay <paramref name="request"/> and could book it once their
        /// holders vouch for it: what a validator holding the request after a rewind sends a booking for. The payment this
        /// validator's own signing record names for the request comes first; two requests for one destination and amount
        /// match each other's payment too, and only the one the holders signed for it will be vouched for.
        /// </summary>
        public static List<VaultPaymentRow> BookablePayments(Transaction request, string scUID, long vfxHeight)
        {
            var signedHere = FrostSignedWithdrawalEvidence.AllFor(request.Hash)
                .Where(e => string.Equals(FROST.FrostSigningAuthorization.VaultOf(e.ScUID), scUID, StringComparison.Ordinal))
                .Select(e => e.BtcTxId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return BtcAttestStore.PaymentsOf(scUID).Where(p => p.ClaimedByRef == null && !p.Dropped)
                .Where(p => Refusal(new BtcPaymentBooking { ContractUID = scUID, Txid = p.Txid, Request = RequestText(request) }, vfxHeight, out _, requireAttestations: false) == null)
                .OrderBy(p => signedHere.Contains(p.Txid) ? 0 : 1).ThenBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal)
                .ToList();
        }
    }
}
