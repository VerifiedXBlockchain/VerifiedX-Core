using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A booking has no sender and pays no fee, and a holder's signature over anything else costs a full check all the
    /// same. At admission, and in blocks from StrictBookingAttestationsHeight, a booking carries one attestation for each
    /// address and every attestation of a holder is valid: the first that is not refuses it before the rest are checked.
    /// Below the height a block's booking is judged as before.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        private static BtcPaymentBooking.Attestation OverSomethingElse(V holder) => new()
        {
            ValidatorAddress = holder.Address,
            Signature = SignatureService.CreateSignature("a transaction this holder sent", holder.Key, holder.Pub),
        };

        [Fact]
        public async Task ABookingFilledWithAHoldersSignatureOverSomethingElse_IsRefusedAtAdmissionAtItsFirstAttestation_AndTheHoldersWordIsAdmitted()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;

                // The holders' word for a requester that holds too little: refused, and sent again it costs only the
                // request's own signature, the holders' signatures having been found valid once.
                var vouched = Vouch(vault, txid, request.Hash, Signers.Take(3));
                var ((short1, shortWhy), firstChecks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(BtcPaymentBooking.Create(request, vault, txid, vouched)));
                Assert.False(short1);
                Assert.Contains("less than the 0.0003 it asks for", shortWhy);
                Assert.Equal(4, firstChecks);
                for (var i = 1; i <= 3; i++)
                {
                    var again = BtcPaymentBooking.Create(request, vault, txid, vouched);
                    again.Timestamp -= i;
                    again.Build();
                    var ((againOk, _), againChecks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(again));
                    Assert.False(againOk);
                    Assert.Equal(1, againChecks);
                }

                await Mine(Transfer(vault, 0.0002M));
                await Mine(Transfer(vault, 0.0002M));

                // One holder's public signature, carried 200 times: the request's signature and the first copy are checked.
                var padded = BtcPaymentBooking.Create(request, vault, txid, Enumerable.Repeat(OverSomethingElse(Signers[0]), 200));
                var ((ok, why), checks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(padded));
                Assert.False(ok);
                Assert.Contains($"the attestation of {Signers[0].Address} is not valid", why);
                Assert.Equal(2, checks);

                // One such signature from each holder: the same.
                var eachHolder = BtcPaymentBooking.Create(request, vault, txid, Signers.Select(OverSomethingElse));
                ((ok, why), checks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(eachHolder));
                Assert.False(ok);
                Assert.Contains("is not valid", why);
                Assert.Equal(2, checks);

                // The holders' own word, once each, is admitted.
                var booking = BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3)));
                var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(booking);
                Assert.True(admitted, admittedWhy);
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }

        [Fact]
        public async Task FromItsHeight_ABlocksBookingCarriesOneValidAttestationForEachAddress_AndBelowItTheCountAloneStands()
        {
            var priorBooking = Globals.OrphanedPaymentBookingHeight;
            var priorStrict = Globals.StrictBookingAttestationsHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                await Mine(Transfer(vault, 0.0002M));
                await Mine(Transfer(vault, 0.0002M));
                var vouched = Vouch(vault, txid, request.Hash, Signers.Take(3));
                var twice = BtcPaymentBooking.Create(request, vault, txid, vouched.Append(vouched[0]));
                var oneNotValid = BtcPaymentBooking.Create(request, vault, txid, vouched.Append(OverSomethingElse(Signers[3])));
                var good = BtcPaymentBooking.Create(request, vault, txid, vouched);

                // Below the height a block may carry either: three holders vouch, as the key needs.
                Globals.StrictBookingAttestationsHeight = Tip + 2;
                var (ok, why) = await Verify(twice, Tip + 1);
                Assert.True(ok, why);
                (ok, why) = await Verify(oneNotValid, Tip + 1);
                Assert.True(ok, why);
                // Admission holds every booking to the rule, at any height.
                Assert.Contains("one attestation for each address", (await TransactionValidatorService.VerifyTX(twice)).Item2);
                Assert.Contains($"the attestation of {Signers[3].Address} is not valid", (await TransactionValidatorService.VerifyTX(oneNotValid)).Item2);

                // From the height a block may not carry them either, and the holders' word once each still books the payment.
                Globals.StrictBookingAttestationsHeight = Tip + 1;
                Assert.Contains("one attestation for each address", (await Verify(twice, Tip + 1)).Why);
                Assert.Contains($"the attestation of {Signers[3].Address} is not valid", (await Verify(oneNotValid, Tip + 1)).Why);
                (ok, why) = await Verify(good, Tip + 1);
                Assert.True(ok, why);
                await Mine(good);
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault).State);
                Assert.Equal(txid, Row(request, vault).SettledTxid);
            }
            finally
            {
                Globals.OrphanedPaymentBookingHeight = priorBooking;
                Globals.StrictBookingAttestationsHeight = priorStrict;
            }
        }
    }
}
