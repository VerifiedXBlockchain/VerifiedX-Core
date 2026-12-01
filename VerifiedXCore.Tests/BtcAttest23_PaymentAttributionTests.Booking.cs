using System;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A rewind deeper than the signing wait removed a withdrawal request after its Bitcoin transaction was signed. The
    /// transaction confirms and the chain keeps the payment as made for nothing open; mined again, the request books it,
    /// but only while its requester still holds what it asked for, and a requester who moved its vBTC first kept both.
    /// From OrphanedPaymentBookingHeight a booking carries the requester's own signed request and books the payment against
    /// it whatever it holds now, through VerifyTX and UpdateTreis.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        private VfxTx TransferBack(string vault, decimal amount) =>
            SignedBy(_holder, Minter.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = _holder.Address, ToAddress = Minter.Address, Amount = amount });

        /// <summary>The requester's request is removed by a rewind, the requester moves its vBTC away, and the signed payment confirms.</summary>
        private async Task<(string Vault, VfxTx Request, string Txid)> APaymentForARequestTheRequesterNoLongerAffords()
        {
            var vault = await StoredChainWithAFundedVault();
            var slot = await Snapshot();
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            var signed = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);

            await Restore(slot);
            await Mine(TransferBack(vault.Uid, 0.0005M));                               // all it held on the vault, moved away
            var (again, why) = await Verify(request, Tip + 1);
            Assert.False(again, "the request was mined again though its requester no longer holds what it asks for");

            await MineAndReport(signed);
            var txid = signed.GetHash().ToString();
            Assert.Null(BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);         // kept, for nothing open
            return (vault.Uid, request, txid);
        }

        [Fact]
        public async Task APaymentForARequestARewindRemoved_IsBookedAgainstItsRequester_WhateverItHoldsNow()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                var booking = BtcPaymentBooking.Create(request, vault, txid);
                Assert.Equal(0M, await Spendable(vault, _holder));

                // Before the height: refused, and the owner carries the payment as before.
                Globals.OrphanedPaymentBookingHeight = Tip + 2;
                var (ok, why) = await Verify(booking, Tip + 1);
                Assert.False(ok);
                Assert.Contains("not accepted before their height", why);

                // From it: booked. The request stands, settled by that payment; its requester is debited below what it holds.
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                await Mine(booking);
                var row = Row(request, vault);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(txid, row.SettledTxid);
                Assert.Equal(VBTCWithdrawalStatus.Completed, Request(request, vault).Status);
                Assert.Equal(row.Ref, BtcAttestStore.Payment(txid, vault)!.ClaimedByRef);
                Assert.Equal(_holder.Address, row.Requester);

                // What it receives on the vault from now on pays that debit off first.
                await Mine(Transfer(vault, 0.0004M));
                Assert.Equal(0.0001M, await Spendable(vault, _holder));

                // Once: the request itself is refused now, and so is a second booking of it or of the payment.
                Assert.False((await Verify(request, Tip + 1)).Item1);
                Assert.Contains("is already on this chain", (await Verify(BtcPaymentBooking.Create(request, vault, txid), Tip + 1)).Item2);
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }

        [Fact]
        public async Task ABooking_IsRefused_ForARequestNotTheRequestersOwn_OrMadeAfterThePaymentWasReported_AndOnceABlock()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;

                // Its signature is not the requester's.
                var forged = JsonConvert.DeserializeObject<VfxTx>(JsonConvert.SerializeObject(request))!;
                forged.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(forged.Hash, Minter.Key, Minter.Pub);
                Assert.Contains("not signed by its requester", (await Verify(BtcPaymentBooking.Create(forged, vault, txid), Tip + 1)).Item2);

                // A request for the same destination and amount written after Bitcoin showed the payment: not what it was signed for.
                var later = RequestTx(vault, 0.0003M);
                later.Timestamp = BtcAttestStore.Payment(txid, vault)!.ReportTimestamp + 1;
                later.Build();
                later.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(later.Hash, _holder.Key, _holder.Pub);
                Assert.Contains("was made after payment", (await Verify(BtcPaymentBooking.Create(later, vault, txid), Tip + 1)).Item2);

                // A payment that does not pay the request (another amount).
                var smaller = JsonConvert.DeserializeObject<VfxTx>(JsonConvert.SerializeObject(RequestTx(vault, 0.0001M)))!;
                smaller.Timestamp = request.Timestamp;
                smaller.Build();
                smaller.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(smaller.Hash, _holder.Key, _holder.Pub);
                Assert.Contains("does not pay withdrawal request", (await Verify(BtcPaymentBooking.Create(smaller, vault, txid), Tip + 1)).Item2);

                // One booking of a payment a block.
                var state = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(BtcPaymentBooking.Create(request, vault, txid), state).Ok);
                Assert.Equal(BtcAttestBlockRules.OneBookingReason, BtcAttestBlockRules.TryRegister(BtcPaymentBooking.Create(request, vault, txid), state).Reason);
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }
        /// <summary>
        /// The validator that signed holds the request over the rewind (SignedRequestCarry). Its requester has moved what it
        /// held, so the request is not mined again; once Bitcoin shows the payment, the carry sends a booking of it instead,
        /// and the booking is mined from the mempool.
        /// </summary>
        [Fact]
        public async Task TheCarry_BooksThePaymentOfARequestItCannotPutBack()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            var priorAtHeight = VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.AtNetworkHeight;
            var priorBroadcast = VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Broadcast;
            var priorSignedFor = VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.SignedFor;
            var sent = new System.Collections.Generic.List<VfxTx>();
            try
            {
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.AtNetworkHeight = () => true;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Broadcast = tx => { sent.Add(tx); return Task.CompletedTask; };
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.SignedFor = _ => true;          // this validator gave a share for it
                Globals.OrphanedPaymentBookingHeight = 1;

                var vault = await StoredChainWithAFundedVault();
                var slot = await Snapshot();
                var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
                var signed = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);
                await Restore(slot);
                Assert.Contains(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Held(), h => h.TxHash == request.Hash);
                await Mine(TransferBack(vault.Uid, 0.0005M));

                // Nothing to book yet: the payment is not shown. The request is not put back either (its requester cannot pay it).
                Assert.Empty(await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync());

                await MineAndReport(signed);
                var put = await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync();
                var booking = Assert.Single(sent);
                Assert.Equal(TransactionType.VBTC_V2_PAYMENT_BOOKED, booking.TransactionType);
                Assert.Equal(new[] { booking.Hash }, put);
                Assert.DoesNotContain(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Held(), h => h.TxHash == request.Hash);

                await Mine(VerifiedXCore.Data.TransactionData.GetPool().FindOne(x => x.Hash == booking.Hash)!);
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
                Assert.Equal(signed.GetHash().ToString(), Row(request, vault.Uid).SettledTxid);
            }
            finally
            {
                Globals.OrphanedPaymentBookingHeight = prior;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.AtNetworkHeight = priorAtHeight;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Broadcast = priorBroadcast;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.SignedFor = priorSignedFor;
            }
        }
    }
}
