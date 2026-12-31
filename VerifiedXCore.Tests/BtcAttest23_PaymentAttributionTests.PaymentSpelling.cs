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
    /// A payment booking spells the id of its payment as the chain does, and a fee raise it carries names its withdrawal by the texts the
    /// chain has for it: in a mempool and a proposal at any height, in a block from Globals.PaymentNamedExactlyHeight. Through VerifyTX,
    /// AdmitReceived, ProcessTxPool and UpdateTreis.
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
        private async Task OnlyTheExactSpellingIsTaken(VfxTx exact, VfxTx other, Func<bool> booked, string says = "a booking names its payment as the chain does")
        {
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

        /// <summary>The requester's signed raise to 40 sat/vB, its request's hash and its vault as given; <paramref name="escaped"/>: what is not ASCII in them written as JSON escapes.</summary>
        private VfxTx RaiseNaming(string vault, string requestHash, bool escaped = false)
        {
            var raise = Raise(vault, requestHash, 40);
            if (!escaped) return raise;
            raise.Data = string.Concat(raise.Data!.Select(c => c > '~' ? $"\\u{(int)c:x4}" : c.ToString()));
            raise.Build();
            raise.Signature = SignatureService.CreateSignature(raise.Hash, _holder.Key, _holder.Pub);
            return raise;
        }

        /// <summary>A booking with a raise that has a character nobody sees behind the hash of its request, or behind the UID of its vault (version 2).</summary>
        [Theory]
        [InlineData("\u00AD", "", false)]
        [InlineData("\u200D", "", true)]
        [InlineData("", "\u00AD", false)]
        [InlineData("", "\u200D", true)]
        public async Task ABookingsRaise_NamesItsWithdrawalAsTheChainDoes(string behindTheHash, string behindTheVault, bool escaped)
        {
            var prior = Globals.PaymentNamedExactlyHeight;
            using var node = new Settling(Signers);
            try
            {
                var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 1);
                var (request, raise, payment) = of[0];
                await MineAndReport(payment);
                var vouched = Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3));
                VfxTx With(VfxTx signed) => BtcPaymentBooking.Create(request, vault, IdOf(payment), vouched, onChain: true, signed);
                var other = RaiseNaming(vault + behindTheVault, request.Hash + behindTheHash, escaped);
                Assert.Equal(escaped, other.Data!.All(c => c <= '~'));
                await OnlyTheExactSpellingIsTaken(With(raise), With(other), () => Row(request, vault).State == VaultWithdrawalState.Settled, "names another withdrawal");
                PaidBy(payment, request, vault);
            }
            finally { Globals.PaymentNamedExactlyHeight = prior; }
        }

        /// <summary>
        /// From the height no character but the withdrawal's own is passed over, whichever of them the look-ups of the machine pass over: before,
        /// behind or within either text. A raise in capitals counts below the height and from it, and is taken by a mempool, a proposal and a block.
        /// </summary>
        [Fact]
        public async Task ABookingsRaise_MayNameItsWithdrawalInCapitals_AndInNoOtherCharacters()
        {
            var prior = Globals.PaymentNamedExactlyHeight;
            using var node = new Settling(Signers);
            try
            {
                var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 1);
                var (request, _, payment) = of[0];
                await MineAndReport(payment);
                var vouched = Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3));
                VfxTx With(VfxTx signed) => BtcPaymentBooking.Create(request, vault, IdOf(payment), vouched, onChain: true, signed);

                Globals.PaymentNamedExactlyHeight = Tip + 1;
                foreach (var unseen in new[] { "\u180F", "\u180E", "\u200B", "\uFEFF", "\u0001", "\u0301", "\uFE0F", "\u2064", " " })
                    foreach (var (uid, hash) in new[] { (vault, request.Hash + unseen), (vault, unseen + request.Hash), (vault, request.Hash.Insert(9, unseen)), (vault + unseen, request.Hash), (vault.Insert(9, unseen), request.Hash) })
                    {
                        var (ok, why) = await Verify(With(RaiseNaming(uid, hash)), Tip + 1);
                        Assert.False(ok, $"U+{(int)unseen[0]:X4}");
                        Assert.Contains("names another withdrawal", why);
                    }

                var capitals = With(RaiseNaming(vault.ToUpperInvariant(), request.Hash.ToUpperInvariant()));
                Globals.PaymentNamedExactlyHeight = Tip + 2;
                Assert.True((await Verify(capitals, Tip + 1)).Ok);
                Globals.PaymentNamedExactlyHeight = Tip + 1;
                var taken = await TransactionData.AdmitReceived(capitals, TransactionData.GetPool());
                Assert.True(taken.Admitted, taken.Why);
                Assert.Contains(await TransactionData.ProcessTxPool(), t => t.Hash == capitals.Hash);
                await Mine(capitals);
                PaidBy(payment, request, vault);
            }
            finally { Globals.PaymentNamedExactlyHeight = prior; }
        }

        /// <summary>In a block below the height a raise is looked up as before, and what it books is booked.</summary>
        [Fact]
        public async Task BelowTheHeight_ABookingsRaiseIsLookedUp_AndItIsBooked()
        {
            var prior = Globals.PaymentNamedExactlyHeight;
            using var node = new Settling(Signers);
            try
            {
                var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 1);
                var (request, _, payment) = of[0];
                await MineAndReport(payment);
                Globals.PaymentNamedExactlyHeight = Tip + 2;
                await Mine(BtcPaymentBooking.Create(request, vault, IdOf(payment), Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3)), onChain: true, RaiseNaming(vault, request.Hash + "\u00AD")));
                PaidBy(payment, request, vault);
            }
            finally { Globals.PaymentNamedExactlyHeight = prior; }
        }
    }
}
