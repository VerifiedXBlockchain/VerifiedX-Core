using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using T = VerifiedXCore.Tests.AttestationFormTestText;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>
        /// Below Globals.CanonicalReadsHeight and Globals.CanonicalSignatureHeight a block takes a payment booking whose booked
        /// request carries an extra field or spaces, or a holder's signature spaces in its Base64; a mempool and a proposal take
        /// one only as its writer gives it, each signature in its one spelling. The booking as BtcPaymentBooking.Create makes it
        /// is taken.
        /// </summary>
        [Fact]
        public async Task APaymentBooking_IsTakenOnlyAsItsWriterGivesIt_AtAnyHeight()
        {
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.CanonicalSignatureHeight);
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                await Mine(Transfer(vault, 0.0004M));
                Globals.CanonicalReadsHeight = long.MaxValue;
                Globals.CanonicalSignatureHeight = long.MaxValue;
                var written = BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3)));
                VfxTx Changed(System.Action<BtcPaymentBooking> change)
                {
                    Assert.True(BtcPaymentBooking.TryParse(written.Data, out var b, out _));
                    change(b!);
                    return BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED, b!.ToCanonicalJson());
                }

                Assert.True((await TransactionValidatorService.VerifyTX(written)).Item1);
                Assert.False((await TransactionValidatorService.VerifyTX(Changed(b => b.Request = T.WithField(b.Request, 2_000)))).Item1);
                Assert.False((await TransactionValidatorService.VerifyTX(Changed(b => b.Request = T.WithSpaces(b.Request, 2_000)))).Item1);
                Assert.False((await TransactionValidatorService.VerifyTX(Changed(b => b.Attestations[0].Signature = T.SpacedSignature(b.Attestations[0].Signature, 2_000)))).Item1);
            }
            finally { (Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.CanonicalSignatureHeight) = prior; }
        }

        /// <summary>
        /// A booking may carry an attestation of an address that holds none of the vault's key, whose signature its own rule
        /// passes over (BtcPaymentBookingAttest.Refusal): a mempool and a proposal hold that signature to its one spelling too,
        /// so beside enough holders' attestations it cannot carry any text.
        /// </summary>
        [Fact]
        public async Task ANonHoldersSignature_IsHeldToItsOneSpellingToo()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                await Mine(Transfer(vault, 0.0004M));
                var written = BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3)));
                Assert.True((await TransactionValidatorService.VerifyTX(written)).Item1);
                Assert.True(BtcPaymentBooking.TryParse(written.Data, out var booking, out _));
                booking!.Attestations.Add(new BtcPaymentBooking.Attestation { ValidatorAddress = "RBdwbhyqwJCTnoNe1n7vTXPJqi5HKc6NTH", Signature = "not.spelled" });
                var tx = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED, booking.ToCanonicalJson());
                var unspelled = $"A {TransactionType.VBTC_V2_PAYMENT_BOOKED} transaction is taken only with each signature in its one spelling.";
                Assert.Equal(unspelled, BtcAttestTxValidator.FormRefusal(tx, Tip + 1));
                var (taken, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.False(taken);
                Assert.Equal(unspelled, why);
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }
    }
}
