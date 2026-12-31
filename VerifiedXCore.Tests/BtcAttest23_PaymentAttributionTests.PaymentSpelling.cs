using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A payment booking spells the id of its payment as the chain does: in a mempool and a proposal at any height, in a block from
    /// Globals.PaymentNamedExactlyHeight. Through VerifyTX, AdmitReceived, ProcessTxPool and UpdateTreis.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        private static string Spelled(string txid, string how) => how switch
        {
            "capitals" => txid.ToUpperInvariant(),
            "one capital" => txid.Remove(txid.IndexOfAny("abcdef".ToCharArray())) + char.ToUpperInvariant(txid[txid.IndexOfAny("abcdef".ToCharArray())]) + txid[(txid.IndexOfAny("abcdef".ToCharArray()) + 1)..],
            _ => txid + "\u00AD",
        };

        /// <summary>
        /// <paramref name="other"/> books the payment as <paramref name="exact"/> does, its id spelled otherwise. A block below the height takes it as
        /// before, one from the height on does not, and applied anyway it books nothing. No mempool and no proposal takes it, below the height or from it.
        /// </summary>
        private async Task OnlyTheExactSpellingIsTaken(VfxTx exact, VfxTx other, Func<bool> booked)
        {
            const string says = "a booking names its payment as the chain does";
            var pool = TransactionData.GetPool();
            foreach (var from in new[] { Tip + 2, Tip + 1 })
            {
                Globals.PaymentNamedExactlyHeight = from;
                var (ok, why) = await Verify(other, Tip + 1);
                Assert.Equal(from > Tip + 1, ok);
                if (!ok) Assert.Contains(says, why);
                Assert.True((await Verify(exact, Tip + 1)).Ok);

                Assert.Contains(says, (await TransactionValidatorService.VerifyTX(other)).Item2);
                var received = await TransactionData.AdmitReceived(other, pool);
                Assert.False(received.Admitted);
                Assert.Contains(says, received.Why);
                pool.InsertSafe(other);                                                             // as an earlier version left it waiting
                Assert.DoesNotContain(await TransactionData.ProcessTxPool(), t => t.Hash == other.Hash);
                pool.DeleteManySafe(x => x.Hash == other.Hash);
            }
            await Apply(Tip + 1, other);
            Assert.False(booked());

            Globals.PaymentNamedExactlyHeight = Tip + 1;
            var taken = await TransactionData.AdmitReceived(exact, pool);
            Assert.True(taken.Admitted, taken.Why);
            Assert.Contains(await TransactionData.ProcessTxPool(), t => t.Hash == exact.Hash);
            await Mine(exact);
            Assert.True(booked());
        }

        /// <summary>A booking of a request a rewind removed (version 1).</summary>
        [Theory]
        [InlineData("capitals")]
        [InlineData("one capital")]
        [InlineData("a soft hyphen")]
        public async Task ABookingOfARemovedRequest_SpellsItsPaymentAsTheChainDoes(string how)
        {
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.PaymentNamedExactlyHeight);
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                await Mine(Transfer(vault, 0.0004M));
                var vouched = Vouch(vault, txid, request.Hash, Signers.Take(3));
                await OnlyTheExactSpellingIsTaken(BtcPaymentBooking.Create(request, vault, txid, vouched), BtcPaymentBooking.Create(request, vault, Spelled(txid, how), vouched),
                    () => BtcAttestStore.Payment(txid, vault)!.ClaimedByRef != null);
                Assert.Equal(txid, Row(request, vault).SettledTxid);
            }
            finally { (Globals.OrphanedPaymentBookingHeight, Globals.PaymentNamedExactlyHeight) = prior; }
        }

        /// <summary>A booking of a request that is on the chain and not paid (version 2).</summary>
        [Theory]
        [InlineData("capitals")]
        [InlineData("a soft hyphen")]
        public async Task ABookingOfARequestOnTheChain_SpellsItsPaymentAsTheChainDoes(string how)
        {
            var prior = Globals.PaymentNamedExactlyHeight;
            using var node = new Settling(Signers);
            try
            {
                var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 1);
                var (request, raise, payment) = of[0];
                await MineAndReport(payment);
                var vouched = Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3));
                await OnlyTheExactSpellingIsTaken(BtcPaymentBooking.Create(request, vault, IdOf(payment), vouched, onChain: true, raise),
                    BtcPaymentBooking.Create(request, vault, Spelled(IdOf(payment), how), vouched, onChain: true, raise), () => Row(request, vault).State == VaultWithdrawalState.Settled);
                PaidBy(payment, request, vault);
            }
            finally { Globals.PaymentNamedExactlyHeight = prior; }
        }
    }
}
