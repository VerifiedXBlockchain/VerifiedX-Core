using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// Equal withdrawals were settled by one another's payments, and it is written down on one kept payment which of them it was signed for, one after the other: up to
        /// BtcWithdrawals.MostSignedFor. The booking of one more is refused from the height and leaves everything as it was: that withdrawal stays settled, nothing is refunded or
        /// debited. The withdrawal the payment is owed to in the end is not booked then either: the payment settles it, once, when its request is mined again.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task NoMoreIsWrittenDownOnAPayment_ThanItsBookingsFollow_AndARequestItPaysStillTakesIt(int heightAfterTheBlock)
        {
            const int most = BtcWithdrawals.MostSignedFor;
            using var heights = new BookingHeights();
            var prior = Globals.PaymentNamedExactlyHeight;
            try
            {
                Globals.PaymentNamedExactlyHeight = long.MaxValue;
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var uid = vault.Uid;
                await OwnerBalanceHeld(uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Repeat((vault.Script, 20_000L), most + 3).ToArray()));
                var requests = Enumerable.Range(0, most + 2).Select(_ => Request(uid, 15_000, 10)).ToArray(); // not on this chain
                var payments = BtcAttestStore.FreeCoinsOf(uid).Where(c => c.ValueSats == 20_000).Take(most + 2).Select(c => Spending(c, (Destination, 14_000L), (vault.Script, 5_000L))).ToArray();
                await MineAndReport(payments);
                var (kept, settling) = (payments[0].GetHash().ToString(), payments.Skip(1).Select(p => p.GetHash().ToString()).ToArray());
                VfxTx Book(VfxTx request, string txid, string signed, bool onChain) => BtcPaymentBooking.Create(request, uid, txid, Signers.Take(3).OrderBy(v => v.Address, StringComparer.Ordinal)
                    .Select(v => new BtcPaymentBooking.Attestation { ValidatorAddress = v.Address, Signature = SignatureService.CreateSignature(BtcPaymentBookingAttest.Message(uid, signed, request.Hash), v.Key, v.Pub) }), onChain);
                foreach (var some in Enumerable.Range(0, most + 1).Chunk(50))
                    await ValidThenApply(Next(retry: false), some.Select(n => Book(requests[n], settling[n], settling[n], onChain: false)).ToArray());
                Assert.All(requests.Take(most + 1), r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));

                // Each names the withdrawal that was settled by the payment of the next.
                VfxTx Noting(int n) => Book(requests[n], kept, n == 0 ? kept : settling[n - 1], onChain: true);
                int Written() => BtcAttestStore.Payment(kept, uid)!.SignedFor?.Count ?? 0;
                using (VerifiedXCore.Data.StateWriteContext.WritingAt(Tip))
                    for (var n = 0; n < most - 2; n++) BtcWithdrawals.NoteSignedFor(BtcAttestStore.Payment(kept, uid)!, n == 0 ? kept : settling[n - 1], Row(requests[n], uid));
                Globals.PaymentNamedExactlyHeight = Tip + 3 + heightAfterTheBlock;
                for (var n = most - 2; n < most; n++)
                {
                    var (noted, whyNot) = await InPeerBlock(NewKey(), Noting(n));
                    Assert.True(noted, whyNot);
                }
                Assert.Equal(most, Written());

                string State() => JsonConvert.SerializeObject((requests.Take(most + 1).Select(r => Row(r, uid)), BtcAttestStore.Payment(kept, uid)));
                var (before, balance) = (State(), OwnerHas(uid));
                var (taken, why) = await InPeerBlock(NewKey(), Noting(most));
                // Whom the payment is owed to in the end: what was signed for it settled the one before.
                var last = requests[most + 1];
                VfxTx BookLast() => Book(last, kept, settling[most], onChain: false);
                if (heightAfterTheBlock > 0)
                {
                    Assert.True(taken, why);
                    Assert.Equal(most + 1, Written());
                }
                else
                {
                    Assert.False(taken);
                    Assert.Empty(await ThroughThePool(new[] { Noting(most) }));
                    Assert.False((await InPeerBlock(NewKey(), BookLast())).Taken);
                    Assert.Empty(await ThroughThePool(new[] { BookLast() }));
                    Assert.Equal((before, balance), (State(), OwnerHas(uid)));
                }

                await ValidThenApply(Next(retry: false), heightAfterTheBlock > 0 ? BookLast() : last);
                Assert.Equal((VaultWithdrawalState.Settled, kept), (Row(last, uid).State, Row(last, uid).SettledTxid));
                Assert.Equal(Row(last, uid).Ref, BtcAttestStore.Payment(kept, uid)!.ClaimedByRef);
                Assert.Equal(balance, OwnerHas(uid)); // asked for by the vault's owner, who carried the payment until then and is debited for it now
                Assert.DoesNotContain(BtcAttestStore.PaymentsOf(uid), p => p.ClaimedByRef == null);
            }
            finally { Globals.PaymentNamedExactlyHeight = prior; }
        }

        private static decimal OwnerHas(string uid)
        {
            var state = VerifiedXCore.Models.SmartContractStateTrei.GetSmartContractState(uid)!;
            return VerifiedXCore.Bitcoin.Services.VBTCService.AttestedOwnerSpendable(state, state.OwnerAddress, Tip + 1);
        }
    }
}
