using System.Text;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>What a booking asks of a key holder: that it signed this vault's payment for this request.</summary>
    public sealed class BtcPaymentBookingAttestRequest
    {
        [JsonBound(Bytes = FROST.FrostRequestBodyLimits.NameBytes)]
        public string SmartContractUID { get; set; } = "";
        [JsonBound(Bytes = FROST.FrostRequestBodyLimits.NameBytes)]
        public string Txid { get; set; } = "";
        [JsonBound(Bytes = FROST.FrostRequestBodyLimits.NameBytes)]
        public string RequestHash { get; set; } = "";
    }

    /// <summary>
    /// A key holder's word that the Bitcoin payment it signed for a vault was for a given withdrawal request. Each holder
    /// gives it only from its own signing record (the request it gave its share for, and the transaction), so a booking
    /// that carries as many as the paying key signs with names the request its holders signed for, and no request written
    /// afterwards to match a payment someone saw.
    /// </summary>
    public static class BtcPaymentBookingAttest
    {
        public static string Message(string scUID, string txid, string requestHash) => $"VFX-PAYMENT-BOOKING|{scUID}|{txid}|{requestHash}";

        /// <summary>The key whose coins the payment spent: its holders, and how many of them sign together.</summary>
        public static VaultDepositScriptRow? PayingKey(VaultPaymentRow payment, LiteDB.LiteDatabase? db = null)
        {
            var coin = payment.Inputs.Count == 0 ? null : BtcAttestStore.Coin(payment.Inputs[0], db);
            if (coin == null) return null;
            return coin.ScriptHex != null ? BtcAttestStore.ScriptRow(coin.ScriptHex, db) : BtcAttestStore.ScriptRowsForVault(payment.SmartContractUID, db).FirstOrDefault();
        }

        /// <summary>
        /// Why the attestations do not show the payment was signed for the request, or null: as many valid ones from holders
        /// of the paying key as it signs with. <paramref name="strict"/> (at admission, and in blocks from
        /// <see cref="Globals.StrictBookingAttestationsHeight"/>): each address attests once, and every attestation of a
        /// holder is valid, so the first that is not refuses the booking before the rest are checked. A booking has no
        /// sender and pays no fee, and a holder's signature over anything else costs a full check all the same. Its builder
        /// (<see cref="GatherAsync"/>) only ever carries one valid attestation for each holder.
        /// </summary>
        public static string? Refusal(VaultPaymentRow payment, string requestHash, IReadOnlyList<BtcPaymentBooking.Attestation>? attestations, LiteDB.LiteDatabase? db = null, bool strict = false)
        {
            var key = PayingKey(payment, db);
            if (key == null) return $"the key that made payment {payment.Txid} is not known";
            var holders = new HashSet<string>(BtcVaultKeys.Holders(key), StringComparer.Ordinal);
            var needed = BtcVaultKeys.MinSigners(key);
            var message = Message(payment.SmartContractUID, payment.Txid, requestHash);
            var named = new HashSet<string>(StringComparer.Ordinal);
            var vouchedBy = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in attestations ?? new List<BtcPaymentBooking.Attestation>())
            {
                if (strict && (a == null || !named.Add(a.ValidatorAddress ?? "")))
                    return "a booking carries one attestation for each address";
                if (!holders.Contains(a!.ValidatorAddress)) continue;
                if (BtcReportVerifier.SignatureHolds(a.ValidatorAddress, message, a.Signature)) vouchedBy.Add(a.ValidatorAddress);
                else if (strict) return $"the attestation of {a.ValidatorAddress} is not valid";
            }
            var vouched = vouchedBy.Count;
            return vouched >= needed ? null
                : $"{vouched} of the paying key's holders say they signed payment {payment.Txid} for withdrawal request {requestHash}; {needed} are needed";
        }

        /// <summary>
        /// This validator's attestation, when its own signing record shows it gave a share for <paramref name="txid"/> of
        /// <paramref name="scUID"/> for <paramref name="requestHash"/>; null otherwise.
        /// </summary>
        public static BtcPaymentBooking.Attestation? Mine(string scUID, string txid, string requestHash)
        {
            var me = VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.Current;     // a holder that has stopped validating keeps its record
            if (string.IsNullOrEmpty(me)) return null;
            var signed = FrostSignedWithdrawalEvidence.AllFor(requestHash).Any(e =>
                string.Equals(FROST.FrostSigningAuthorization.VaultOf(e.ScUID), scUID, StringComparison.Ordinal)
                && string.Equals(e.BtcTxId, txid, StringComparison.OrdinalIgnoreCase));
            if (!signed && VBTCService.NextBlockHeight >= Globals.SignedPaymentSettlesHeight)
                try { signed = OwedTo(scUID, txid).Contains(requestHash, StringComparer.Ordinal); } catch { } // its records cannot be read: no word
            if (!signed) return null;
            // Signed as the holder: after it stops validating, it has no validator address to sign with.
            var signature = VerifiedXCore.Services.SignatureService.AddressSignature(me, Message(scUID, txid, requestHash));
            return string.IsNullOrEmpty(signature) || signature == "ERROR" ? null : new BtcPaymentBooking.Attestation { ValidatorAddress = me, Signature = signature };
        }

        /// <summary>
        /// The requests this chain has not paid, on it or not, that a payment this validator gave its share for is owed to: the one it signed it for, or,
        /// where another payment settled that one, the one it signed that other for. The chain takes a payment for a withdrawal it
        /// pays by destination and amount, so of two equal withdrawals one can be settled by the other's payment while the
        /// other is not back on the chain yet: each is then paid by the other's. Throws when its records cannot be read.
        /// </summary>
        internal static List<string> OwedTo(string scUID, string txid)
        {
            var owed = new List<string>();
            var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var next = new Queue<string>(new[] { txid });
            while (next.TryDequeue(out var payment))
            {
                if (!asked.Add(payment)) continue;
                foreach (var requestHash in FrostSignedWithdrawalEvidence.RequestsSignedWith(payment, scUID))
                    if (BtcVaultView.Row(scUID, requestHash) is { State: VaultWithdrawalState.Settled } settled) next.Enqueue(settled.SettledTxid ?? payment);
                    else if (!owed.Contains(requestHash, StringComparer.Ordinal)) owed.Add(requestHash);
            }
            return owed;
        }

        /// <summary>POST /frost/booking/attest: this validator's attestation for the request in the body, from its own record.</summary>
        public static async Task HandleAsync(HttpContext context)
        {
            BtcPaymentBookingAttestRequest? request = null;
            try
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var token = BoundedJson.Parse(await reader.ReadToEndAsync(), FROST.FrostRequestBodyLimits.SmallShape);
                request = token.ToObject<BtcPaymentBookingAttestRequest>();
            }
            catch { }
            if (request == null || string.IsNullOrEmpty(request.SmartContractUID) || string.IsNullOrEmpty(request.Txid) || string.IsNullOrEmpty(request.RequestHash))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "SmartContractUID, Txid and RequestHash required" }));
                return;
            }
            var attestation = Mine(request.SmartContractUID, request.Txid, request.RequestHash);
            context.Response.StatusCode = attestation == null ? StatusCodes.Status409Conflict : StatusCodes.Status200OK;
            await context.Response.WriteAsync(JsonConvert.SerializeObject(attestation == null
                ? new { Success = false, Message = "This validator holds no record of signing that payment for that request." }
                : (object)new { Success = true, attestation.ValidatorAddress, attestation.Signature }));
        }

        /// <summary>
        /// The attestations of the paying key's holders for the payment and request: this validator's own, and as many of the
        /// others' as answer within the deadline, asked together.
        /// </summary>
        public static async Task<List<BtcPaymentBooking.Attestation>> GatherAsync(VaultPaymentRow payment, string requestHash)
        {
            var found = new List<BtcPaymentBooking.Attestation>();
            if (Mine(payment.SmartContractUID, payment.Txid, requestHash) is { } mine) found.Add(mine);
            var key = PayingKey(payment);
            if (key == null) return found;
            var needed = BtcVaultKeys.MinSigners(key);
            var others = BtcVaultKeys.Holders(key).Where(h => !string.Equals(h, VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.Current, StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
            var peers = VBTCValidatorRegistry.GetActiveValidatorsAt(Globals.LastBlock?.Height ?? 0).Where(v => others.Contains(v.ValidatorAddress) && !string.IsNullOrEmpty(v.IPAddress)).ToList();
            // A holder that has left the active set since (an exit, or no heartbeat) may still run and hold its record: it
            // is asked at the address this node last knew for it, as the withdrawal signer asks it for its share.
            VerifiedXCore.Bitcoin.FROST.FrostHolderEndpoints.Note(peers);
            peers.AddRange(VerifiedXCore.Bitcoin.FROST.FrostHolderEndpoints.OfInactive(others, peers));
            var body = JsonConvert.SerializeObject(new BtcPaymentBookingAttestRequest { SmartContractUID = payment.SmartContractUID, Txid = payment.Txid, RequestHash = requestHash });
            var message = Message(payment.SmartContractUID, payment.Txid, requestHash);
            var answers = await PeerAsk.AskAsync(peers, async (peer, ct) =>
            {
                // Through this node's short-request pool to validators, so it opens no more connections to one than its FROST server gives a source.
                var text = await NodeHttp.PostForShortReplyAsync($"http://{peer.IPAddress.Replace("::ffff:", "")}:{Globals.FrostValidatorPort}/frost/booking/attest", body, ct,
                    via: FROST.FrostPeerHttp.ForShortRequests(System.Threading.Timeout.InfiniteTimeSpan));
                if (text == null) return null;
                var answer = BoundedJson.Parse(text, FROST.FrostRequestBodyLimits.SmallShape);
                var signature = BoundedJson.TextOf(answer["Signature"], FROST.FrostRequestBodyLimits.SignatureBytes);
                return !string.IsNullOrEmpty(signature) && VerifiedXCore.Services.SignatureService.VerifySignature(peer.ValidatorAddress, message, signature)
                    ? new BtcPaymentBooking.Attestation { ValidatorAddress = peer.ValidatorAddress, Signature = signature } : null;
            }, a => a != null, enough: Math.Max(0, needed - found.Count), perPeer: NodeHttp.PeerReplyTimeout, grace: TimeSpan.Zero);
            found.AddRange(answers.Values.Where(a => a != null)!);
            return found.DistinctBy(a => a.ValidatorAddress, StringComparer.Ordinal).OrderBy(a => a.ValidatorAddress, StringComparer.Ordinal).ToList();
        }
    }
}
