using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SignedPaymentSettlesHeight a Bitcoin payment settles the withdrawal its key holders signed it for, whatever the chain
    /// the node is on has of that withdrawal: fixed at its first rate because the raise did not come back, fixed on other coins, or
    /// closed and refunded. Without it the withdrawal was refunded although Bitcoin had paid it, or stayed fixed on coins for good.
    /// Through the snapshot restore, VerifyTX, UpdateTreis, ResubmitDueAsync and ProcessTxPool, as the node runs them.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>The rule on from <paramref name="height"/>, with the rules it builds on; what the node sends is kept in Node.Sent.</summary>
        private sealed class Settling : IDisposable
        {
            private readonly (long, long, long, long, long, long, int?) _prior = (Globals.VaultShortfallSharedFromStartHeight, Globals.TXHeightRule4, Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.SignedPaymentSettlesHeight, Globals.CoinsInValueOrderHeight, BtcAttestRules.StuckPinBlocksOverride);
            public readonly Resending Node = new();
            private readonly Dictionary<string, V> _at = new();
            private readonly HashSet<(string Txid, string Request)> _signed = new();
            private readonly IReadOnlyList<V> _signers;

            public Settling(IReadOnlyList<V> signers, long height = 1) =>
                (_signers, Globals.VaultShortfallSharedFromStartHeight, Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.SignedPaymentSettlesHeight, Globals.CoinsInValueOrderHeight) = (signers, 1, 1, 1, height, 1);

            /// <summary>
            /// The key's holders signed the payment for the request: this node is the first of them and has its own record, the others
            /// answer at their addresses, each only for what it signed.
            /// </summary>
            public async Task HoldersSigned(string vault, VfxTx request, BtcTx payment)
            {
                Recorded(vault, request, payment);
                if (_at.Count > 0) return;
                await Register();
                FrostPeerHttp.ShortHandlerForTests = new Answering(this);
                Globals.ValidatorAddress = _signers[0].Address;
                AccountData.GetAccounts().InsertSafe(new Account { Address = _signers[0].Address, PublicKey = _signers[0].Pub, PrivateKey = "0" + _signers[0].Key.secret.ToString("x") });
            }

            /// <summary>The other holders register, each at an address of its own; again once they were not heard for many blocks.</summary>
            public async Task Register()
            {
                for (var i = 1; i < 3; i++)
                {
                    _at[$"10.0.9.{i}"] = _signers[i];
                    await Apply(Tip + 1, new VfxTx { TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = _signers[i].Address, ToAddress = _signers[i].Address, Hash = $"reg{i}-{Guid.NewGuid():N}",
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = _signers[i].Address, IPAddress = $"10.0.9.{i}", FrostPublicKey = _signers[i].Pub, IsS3C = false }) });
                    BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                }
                VBTCValidatorRegistry.InvalidateCache();
            }

            /// <summary>How the caller spelled the request's hash when this node signed; the record is written from that.</summary>
            public Func<string, string> Spelled = hash => hash;

            /// <summary>This node's own record that it gave a share for the payment, with the coins it spends.</summary>
            public void Recorded(string vault, VfxTx request, BtcTx payment)
            {
                Assert.True(FrostSignedWithdrawalEvidence.Record(vault, Spelled(request.Hash), payment.GetHash().ToString(), payment.Inputs.Select(i => BtcAttestStore.OutpointKey(i.PrevOut.Hash.ToString(), i.PrevOut.N))));
                _signed.Add((payment.GetHash().ToString(), request.Hash));
            }

            private sealed class Answering : HttpMessageHandler
            {
                private readonly Settling _of;
                public Answering(Settling of) => _of = of;
                protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                {
                    var holder = _of._at[request.RequestUri!.Host];
                    var asked = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
                    var (vault, txid, hash) = ((string)asked["SmartContractUID"]!, (string)asked["Txid"]!, (string)asked["RequestHash"]!);
                    if (!_of._signed.Contains((txid, hash))) return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{\"Success\":false}") };
                    var signature = VerifiedXCore.Services.SignatureService.CreateSignature(BtcPaymentBookingAttest.Message(vault, txid, hash), holder.Key, holder.Pub);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, holder.Address, Signature = signature })) };
                }
            }

            public void Dispose()
            {
                FrostPeerHttp.ShortHandlerForTests = null;
                Node.Dispose();
                (Globals.VaultShortfallSharedFromStartHeight, Globals.TXHeightRule4, Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.SignedPaymentSettlesHeight, Globals.CoinsInValueOrderHeight, BtcAttestRules.StuckPinBlocksOverride) = _prior;
            }
        }

        private static string IdOf(BtcTx tx) => tx.GetHash().ToString();
        private static BtcPaymentBooking Read(VfxTx booking) => BtcPaymentBooking.TryParse(booking.Data, out var read, out var why) ? read! : throw new InvalidOperationException(why);

        /// <summary>Another withdrawal than the holder's, made by the vault's owner.</summary>
        private VfxTx OwnersRequest(string vault, decimal amount) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
            new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") });

        private VfxTx Cancellation(string vault, VfxTx request) => SignedBy(_holder, _holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
            new { Function = "VBTCWithdrawalCancel()", ContractUID = vault, WithdrawalRequestHash = request.Hash, FailureProof = "" });

        /// <summary>One pass of the carry sends one booking, this node proposes it, and it is mined.</summary>
        private async Task<VfxTx> TheCarryBooks(Settling node)
        {
            node.Node.Sent.Clear();
            var put = await SignedRequestCarry.ResubmitDueAsync();
            var booking = Assert.Single(TransactionData.GetPool().FindAll().ToList(), x => x.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED);
            Assert.Contains(booking.Hash, put);
            Assert.Single(node.Node.Sent, booking.Hash);
            Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());                          // it waits to be mined: nothing more to send
            Assert.Contains(await TransactionData.ProcessTxPool(), t => t.Hash == booking.Hash);
            await MineStored(booking);
            TransactionData.GetPool().DeleteManySafe(x => x.Hash == booking.Hash);              // as applying its block does
            return booking;
        }

        /// <summary>The withdrawal is paid by that payment, and nothing of it is held for it any more.</summary>
        private void PaidBy(BtcTx payment, VfxTx request, string vault)
        {
            var row = Row(request, vault);
            Assert.Equal(VaultWithdrawalState.Settled, row.State);
            Assert.Equal(IdOf(payment), row.SettledTxid);
            Assert.Null(row.HeldForTxid);
            Assert.Null(row.HeldUntilVfxHeight);
            var coins = payment.Inputs.Select(i => BtcAttestStore.OutpointKey(i.PrevOut.Hash.ToString(), i.PrevOut.N)).ToList();
            Assert.All(row.Pins.Where(p => !p.Inputs.Intersect(coins).Any()), p => Assert.True(p.Dead)); // it could confirm beside the payment
            Assert.Equal(VBTCWithdrawalStatus.Completed, Request(request, vault).Status);
            Assert.Equal(IdOf(payment), Request(request, vault).BTCTxHash);
            foreach (var coin in BtcAttestStore.CoinsOf(vault).Where(c => c.Status == VaultCoinStatus.Pinned)) Assert.NotEqual(row.Ref, coin.PinnedToRef);
        }

        /// <summary>
        /// The raise a rewind removed does not come back: it is too old for a block and its requester's wallet is off, its requester has
        /// used its nonce for something else, or the payment is reported first. The payment signed at the raised fee takes the
        /// withdrawal's coins. The withdrawal is not refunded in that block but held; the carry books the payment with the raise as
        /// evidence of the fee, and it is settled: paid once and debited once, and the owner carries nothing.
        /// </summary>
        [Theory]
        [InlineData("too old")]
        [InlineData("nonce used")]
        [InlineData("reported first")]
        public async Task APaymentSignedAtARaiseThatDoesNotComeBack_SettlesItsWithdrawal_AndItsRequesterIsDebitedOnce(string raiseIs)
        {
            using var node = new Settling(Signers);
            var (vault, request, raise, payment) = await ARaiseARewindRemoved(raiseIs == "too old" ? 2 * 3_600 : 0);
            await node.HoldersSigned(vault, request, payment);
            var (holder, owner) = (await Spendable(vault, _holder), await Spendable(vault, Minter));
            if (raiseIs == "nonce used")
            {
                var account = StateData.GetSpecificAccountStateTrei(_holder.Address)!;
                account.Nonce = raise.Nonce + 1;
                Globals.TXHeightRule4 = 0;                                                         // nonces are checked
                StateData.GetAccountStateTrei().UpdateSafe(account);
            }
            if (raiseIs != "reported first")
            {
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(await TransactionData.ProcessTxPool());                             // no validator proposes the raise
            }

            await MineAndReport(payment);
            var row = Row(request, vault);
            Assert.Equal(VaultWithdrawalState.Held, row.State);
            Assert.Equal(IdOf(payment), row.HeldForTxid);
            Assert.Equal(Tip + BtcAttestRules.HeldForBookingBlocks, row.HeldUntilVfxHeight);
            Assert.Equal(VBTCWithdrawalStatus.Requested, Request(request, vault).Status);
            Assert.Equal(holder, await Spendable(vault, _holder));                               // nothing given back
            Assert.True(await Spendable(vault, Minter) <= owner);
            Assert.False((await Verify(raise, Tip + 1)).Ok);
            Assert.Contains("cannot be cancelled", (await Verify(Cancellation(vault, request), Tip + 1)).Why);

            var booking = await TheCarryBooks(node);
            Assert.NotNull(Read(booking).Raise);
            PaidBy(payment, request, vault);
            Assert.Equal(holder, await Spendable(vault, _holder));
            Assert.Equal(owner, await Spendable(vault, Minter));
            Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
            Assert.Empty(SignedRequestCarry.Held());

            // Past the day nothing is given back either.
            await Apply(Tip + BtcAttestRules.HeldForBookingBlocks + 2);
            PaidBy(payment, request, vault);
            Assert.Equal(holder, await Spendable(vault, _holder));
        }

        /// <summary>The request a rewind removed is back, waiting for coins others took meanwhile; its signed payment is not reported yet.</summary>
        private async Task<(string Vault, VfxTx Request, BtcTx Payment)> ASignedRequestThatWaitsForCoins(Settling node)
        {
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            var slot = await Snapshot();
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            var payment = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);
            node.Recorded(vault.Uid, request, payment);
            await Restore(slot);
            await MineStored(OwnersRequest(vault.Uid, 0.0002M));
            await MineStored(request);
            Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);
            await node.HoldersSigned(vault.Uid, request, payment);
            return (vault.Uid, request, payment);
        }

        /// <summary>
        /// The requester cancels the request while it waits for coins on the new chain, and is refunded; then its payment confirms. The
        /// refund is debited again and the request settled, as far as the requester still holds it. One that moved it away stays
        /// refunded, nobody's position goes below zero, and the payment stays the owner's to carry until the requester holds it again.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARequestCancelledOnTheNewChain_IsDebitedAgain_AndSettledByItsPayment_WhileItsRequesterHoldsTheAmount(bool movedAway)
        {
            using var node = new Settling(Signers);
            var (vault, request, payment) = await ASignedRequestThatWaitsForCoins(node);
            var (holder, owner) = (await Spendable(vault, _holder), await Spendable(vault, Minter));
            await MineStored(Cancellation(vault, request));                                       // in another validator's block
            Assert.Equal(VaultWithdrawalState.Cancelled, Row(request, vault).State);
            Assert.Equal(holder + 0.0003M, await Spendable(vault, _holder));
            if (movedAway) await MineStored(TransferBack(vault, 0.0005M));

            await MineAndReport(payment);
            Assert.Null(BtcAttestStore.Payment(IdOf(payment), vault)!.ClaimedByRef);
            if (movedAway)
            {
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                var booking = BtcPaymentBooking.Create(request, vault, IdOf(payment), Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3)), onChain: true);
                Assert.Contains("less than the 0.0003 it asks for", (await Verify(booking, Tip + 1)).Why);
                await Apply(Tip + 1, booking);                                                    // a block that carries it anyway books nothing
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(request, vault).State);
                Assert.Equal(0M, await Spendable(vault, _holder));
                await MineStored(Transfer(vault, 0.0004M));
            }
            var before = await Spendable(vault, _holder);
            await TheCarryBooks(node);
            PaidBy(payment, request, vault);
            Assert.Equal(before - 0.0003M, await Spendable(vault, _holder));
            // The owner's own withdrawal was fixed on the coin the payment spent: refunded after its wait, and the owner carries nothing.
            if (!movedAway)
            {
                Assert.Equal((holder, owner), (await Spendable(vault, _holder), await Spendable(vault, Minter)));
                await Apply(Tip + BtcAttestRules.HeldForBookingBlocks + 1);
                Assert.Equal((holder, owner + 0.0002M), (await Spendable(vault, _holder), await Spendable(vault, Minter)));
            }
            Assert.Contains("already closed (Settled)", (await Verify(BtcPaymentBooking.Create(request, vault, IdOf(payment), Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3)), onChain: true), Tip + 1)).Why);
        }

        /// <summary>
        /// A validator that signed a payment for the request does not take its cancellation into its mempool or a block of its own while
        /// that payment can still confirm, on the raw path and in the pool pass alike; once another transaction spent one of its
        /// coins, it does. A block that carries it is valid throughout.
        /// </summary>
        [Fact]
        public async Task AValidatorThatSignedThePayment_TakesNoCancellation_WhileThePaymentCanStillConfirm()
        {
            using var node = new Settling(Signers);
            var (vault, request, payment) = await ASignedRequestThatWaitsForCoins(node);
            var cancel = Cancellation(vault, request);
            Assert.True((await Verify(cancel, Tip + 1)).Ok);
            Assert.Contains("may still confirm", MempoolEvictionUtility.SenderLimitRefusal(cancel));
            Assert.False(await TransactionData.AddToPool(cancel));
            TransactionData.GetPool().InsertSafe(cancel);                                         // waiting since before it signed
            Assert.Empty(await TransactionData.ProcessTxPool());
            Assert.Null(TransactionData.GetPool().FindOne(x => x.Hash == cancel.Hash));

            // Its coin is spent by the withdrawal the new chain fixed on it: the payment can never confirm.
            var others = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned).Single();
            await MineAndReport(BtcTx.Parse(Assert.Single(others.Pins).TxHex, Network.Main));
            if (Row(request, vault).State != VaultWithdrawalState.Waiting) return;                // it was fixed on the change at once: nothing to cancel
            Assert.Null(MempoolEvictionUtility.SenderLimitRefusal(cancel));
        }

        /// <summary>
        /// An earlier version signed for a request under whatever spelling its caller sent: with spaces around the hash, which the store
        /// does not keep, or in capitals. That record counts as any other does: the request is held over the rewind, its cancellation
        /// is not taken, and its payment is booked for it, with this holder's word.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARecordUnderAnotherSpellingOfTheRequestsHash_CountsAsAnyOther(bool capitals)
        {
            using var node = new Settling(Signers) { Spelled = hash => capitals ? hash.ToUpperInvariant() : $" {hash}\t" };
            var (vault, request, payment) = await ASignedRequestThatWaitsForCoins(node);
            Assert.Contains(SignedRequestCarry.Held(), r => r.TxHash == request.Hash);
            var cancel = Cancellation(vault, request);
            Assert.Contains("may still confirm", MempoolEvictionUtility.SenderLimitRefusal(cancel));
            Assert.False(await TransactionData.AddToPool(cancel));

            await MineStored(cancel);                                                             // in another validator's block
            await MineAndReport(payment);
            Assert.NotNull(BtcPaymentBookingAttest.Mine(vault, IdOf(payment), request.Hash));
            await TheCarryBooks(node);
            PaidBy(payment, request, vault);
        }

        /// <summary>
        /// The request is mined again on other coins than its signed payment spends, without its raise. The payment confirms, and
        /// settles it; the coins it was fixed on are free again. Left as it was, it kept them for good, for a transaction no
        /// holder signs.
        /// </summary>
        [Fact]
        public async Task ARequestFixedOnOtherCoins_IsSettledByItsSignedPayment_AndItsCoinsAreFreeAgain()
        {
            using var node = new Settling(Signers);
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            await MineAndReport(Pay(vault.Script, 100_000));
            BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
            var slot = await Snapshot();
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            await MineStored(Raise(vault.Uid, request.Hash, 40));
            var payment = BtcTx.Parse(Row(request, vault.Uid).Pins.Last().TxHex, Network.Main);
            node.Recorded(vault.Uid, request, payment);
            await Restore(slot);
            await MineStored(OwnersRequest(vault.Uid, 0.0002M));
            await MineStored(request);
            await node.HoldersSigned(vault.Uid, request, payment);
            var own = Assert.Single(Row(request, vault.Uid).Pins).Txid;
            var fixedOn = Assert.Single(Row(request, vault.Uid).Pins).Inputs.Single();
            var before = await Spendable(vault.Uid, _holder);

            var at = await MineAndReport(payment);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(request, vault.Uid).State);             // its own coins are not spent: it is fixed on
            Assert.Equal(VaultCoinStatus.Pinned, Coin(fixedOn).Status);
            Assert.NotNull(Read(await TheCarryBooks(node)).Raise);
            PaidBy(payment, request, vault.Uid);
            Assert.Equal(VaultCoinStatus.Unspent, Coin(fixedOn).Status);
            Assert.Null(Coin(fixedOn).PinnedToRef);
            Assert.Equal(before, await Spendable(vault.Uid, _holder));

            // Bitcoin drops the payment: the withdrawal is fixed on it alone, for its own transaction would pay it a second time.
            await Reorganise(at - 1);
            Assert.Equal(IdOf(payment), Assert.Single(Row(request, vault.Uid).Pins.Where(p => !p.Dead)).Txid);
            Assert.False(BtcWithdrawals.IsPinnedTransaction(request.Hash, vault.Uid, own).Ok);
            Assert.Equal(VaultCoinStatus.Unspent, Coin(fixedOn).Status);
            await MineAndReport(payment);
            PaidBy(payment, request, vault.Uid);
        }

        /// <summary>
        /// The key's holders never confirm the payment: the withdrawal is refunded in the first block after the wait, in full and once,
        /// as many a block as the expiries take. A booking that comes later debits the refund again and settles it.
        /// </summary>
        [Fact]
        public async Task WithoutABooking_TheRefundComesInTheBlockAfterTheWait_InFull_AndOnce()
        {
            using var node = new Settling(Signers);
            var (vault, request, raise, payment) = await ARaiseARewindRemoved();
            var before = await Spendable(vault, _holder);
            await MineAndReport(payment);
            var until = Row(request, vault).HeldUntilVfxHeight!.Value;

            await Apply(until);
            Assert.Equal(VaultWithdrawalState.Held, Row(request, vault).State);
            Assert.Equal(before, await Spendable(vault, _holder));
            await Apply(until + 1);
            var row = Row(request, vault);
            Assert.Equal((VaultWithdrawalState.Void, (long?)null, (string?)null), (row.State, row.HeldUntilVfxHeight, row.HeldForTxid));
            Assert.All(row.Pins, p => Assert.True(p.Dead));
            Assert.Equal(before + 0.0003M, await Spendable(vault, _holder));
            Assert.Equal(VBTCWithdrawalStatus.Cancelled, Request(request, vault).Status);
            await Apply(until + 2);
            Assert.Equal(before + 0.0003M, await Spendable(vault, _holder));

            var vouched = Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3));
            Assert.Contains("more than the", (await Verify(BtcPaymentBooking.Create(request, vault, IdOf(payment), vouched, onChain: true), Tip + 1)).Why);
            await Mine(BtcPaymentBooking.Create(request, vault, IdOf(payment), vouched, onChain: true, raise));
            PaidBy(payment, request, vault);
            Assert.Equal(before, await Spendable(vault, _holder));
        }

        /// <summary>
        /// Equal requests of the holder, each fixed on a coin of its own at its first rate; the raises of their fees were in blocks a
        /// restore removed, and the payments are the raised ones.
        /// </summary>
        private async Task<(string Vault, long Slot, List<(VfxTx Request, VfxTx Raise, BtcTx Payment)> Of)> EqualRequestsWhoseRaisesAreGone(Settling node, int count, params long[] rates)
        {
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            for (var i = 1; i < count; i++)
            {
                await MineAndReport(Pay(vault.Script, 100_000));
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                await MineStored(Transfer(vault.Uid, 0.0003M));
            }
            var requests = new List<VfxTx>();
            for (var i = 0; i < count; i++) requests.Add(await MineStored(RequestTx(vault.Uid, 0.0003M)));
            foreach (var r in requests) node.Recorded(vault.Uid, r, BtcTx.Parse(Assert.Single(Row(r, vault.Uid).Pins).TxHex, Network.Main));
            var slot = await Snapshot();
            var of = new List<(VfxTx, VfxTx, BtcTx)>();
            foreach (var r in requests)
            {
                VfxTx raise = null!;
                foreach (var rate in rates.Length == 0 ? new[] { 40L } : rates) raise = await MineStored(Raise(vault.Uid, r.Hash, rate));
                var payment = BtcTx.Parse(Row(r, vault.Uid).Pins.Last().TxHex, Network.Main);
                node.Recorded(vault.Uid, r, payment);
                of.Add((r, raise, payment));
            }
            await Restore(slot);
            foreach (var (r, _, payment) in of) await node.HoldersSigned(vault.Uid, r, payment);
            return (vault.Uid, slot, of);
        }

        /// <summary>
        /// Two equal requests of one requester, and one of them is paid. The holders' word is for the one they signed for, so the
        /// payment books that one alone, once. Should they give it for the other, that one is settled, and the first, whose coins the
        /// payment took, waits out its day for a payment of its own before it is refunded: one payment closes one withdrawal.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OnePayment_SettlesOneOfTwoEqualRequests(bool vouchedForTheOther)
        {
            using var node = new Settling(Signers);
            var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 2);
            var (first, second) = (of[0], of[1]);
            var before = await Spendable(vault, _holder);
            await MineAndReport(first.Payment);
            Assert.Equal((VaultWithdrawalState.Held, VaultWithdrawalState.Pinned), (Row(first.Request, vault).State, Row(second.Request, vault).State));

            VfxTx Booking((VfxTx Request, VfxTx Raise, BtcTx Payment) request, string vouchedFor) => BtcPaymentBooking.Create(request.Request, vault, IdOf(first.Payment),
                Vouch(vault, IdOf(first.Payment), vouchedFor, Signers.Take(3)), onChain: true, request.Raise);
            Assert.Contains("is not valid", (await Verify(Booking(second, first.Request.Hash), Tip + 1)).Why);
            if (vouchedForTheOther)
            {
                await Mine(Booking(second, second.Request.Hash));
                PaidBy(first.Payment, second.Request, vault);
                Assert.Equal((VaultWithdrawalState.Held, before), (Row(first.Request, vault).State, await Spendable(vault, _holder)));
                await Apply(Row(first.Request, vault).HeldUntilVfxHeight!.Value + 1);
                Assert.Equal(VaultWithdrawalState.Void, Row(first.Request, vault).State);
                Assert.Equal(before + 0.0003M, await Spendable(vault, _holder));
                return;
            }
            await TheCarryBooks(node);
            PaidBy(first.Payment, first.Request, vault);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(second.Request, vault).State);
            Assert.False((await Verify(Booking(second, second.Request.Hash), Tip + 1)).Ok);        // paid one already
            Assert.Equal(before, await Spendable(vault, _holder));
        }

        /// <summary>Withdrawals held together are refunded as many a block as a block closes withdrawals, the oldest wait first, none left out.</summary>
        [Fact]
        public async Task WithdrawalsHeldTogether_AreRefunded_AsManyABlockAsItCloses()
        {
            var prior = BtcWithdrawals.ClosedPerBlockForTests;
            try
            {
                using var node = new Settling(Signers);
                var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 3);
                var before = await Spendable(vault, _holder);
                await MineAndReport(of.Select(o => o.Payment).ToArray());
                Assert.All(of, o => Assert.Equal(VaultWithdrawalState.Held, Row(o.Request, vault).State));
                BtcWithdrawals.ClosedPerBlockForTests = 2;
                await Apply(Row(of[0].Request, vault).HeldUntilVfxHeight!.Value + 1);
                Assert.Equal(2, of.Count(o => Row(o.Request, vault).State == VaultWithdrawalState.Void));
                await Apply(Tip + 1);
                Assert.Equal(3, of.Count(o => Row(o.Request, vault).State == VaultWithdrawalState.Void));
                Assert.Equal(before + 0.0009M, await Spendable(vault, _holder));
            }
            finally { BtcWithdrawals.ClosedPerBlockForTests = prior; }
        }

        /// <summary>
        /// What a raise has to be to stand as evidence of the fee: the requester's own signed raise of this withdrawal. One of another
        /// request, another vault or another signer, one changed after it was signed, a release and a rate below the payment's
        /// fee are each refused, and the withdrawal stays held.
        /// </summary>
        [Fact]
        public async Task ABookingsRaise_MustBeTheRequestersOwn_OfThisWithdrawal_AndCoverTheFee()
        {
            using var node = new Settling(Signers);
            var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 2);
            var (request, raise, payment) = of[0];
            await MineAndReport(payment);
            var vouched = Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3));
            VfxTx With(string? text, int version = 2) => BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED, new BtcPaymentBooking
                { V = version, ContractUID = vault, Txid = IdOf(payment), Request = BtcPaymentBooking.RequestText(request), Attestations = vouched, Raise = text }.ToCanonicalJson());
            string Text(VfxTx tx) => BtcPaymentBooking.RequestText(tx);
            var otherVault = await CreateVault(Tip + 1);
            var byOther = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_COIN_PIN, new { Function = BtcWithdrawals.FeeBumpFunction, ContractUID = vault, WithdrawalRequestHash = request.Hash, FeeRate = 40 });
            var changed = Raise(vault, request.Hash, 39);
            changed.Data = changed.Data!.Replace("\"FeeRate\":39", "\"FeeRate\":40");
            var signedByOther = Raise(vault, request.Hash, 40);
            signedByOther.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(signedByOther.Hash, Minter.Key, Minter.Pub);

            foreach (var (text, says) in new (string?, string)[]
            {
                (null, "more than the"),
                (Text(Raise(vault, request.Hash, 39)), "more than the"),
                (Text(Raise(vault, request.Hash, 40, release: true)), "a release, which raises no fee"),
                (Text(of[1].Raise), "names another withdrawal"),
                (Text(Raise(otherVault.Uid, request.Hash, 40)), "names another withdrawal"),
                (Text(Raise(vault, request.Hash, BtcCanonicalWithdrawal.MaxFeeRate + 1)), "names 5001 sat/vB"),
                (Text(byOther), "not signed by the request's requester"),
                (Text(signedByOther), "not signed by the request's requester"),
                (Text(changed), "not the hash of its content"),
                (Text(raise) + " ", "not in its canonical form"),
                (Text(request), "names another withdrawal"),
                ("[]", "does not parse"),
                ("{", "does not parse"),
            })
            {
                var booking = With(text);
                var (ok, why) = await Verify(booking, Tip + 1);
                Assert.False(ok, says);
                Assert.Contains(says, why);
                await Apply(Tip + 1, booking);
                Assert.Equal(VaultWithdrawalState.Held, Row(request, vault).State);
            }
            Assert.Contains("carries no fee raise", (await Verify(With(Text(raise), version: 1), Tip + 1)).Why);
            Assert.Contains("already on this chain", (await Verify(With(null, version: 1), Tip + 1)).Why);
            Assert.Contains("unknown payment booking version", (await Verify(With(Text(raise), version: 3), Tip + 1)).Why);
            await Mine(With(Text(raise)));                                                        // however it was mined: neither its age nor its nonce is asked
            PaidBy(payment, request, vault);
        }

        /// <summary>The fee of the payment is held to the canonical size at the signed rate exactly: one sat above it is not what the requester signed.</summary>
        [Theory]
        [InlineData(0, true)]
        [InlineData(1, false)]
        public async Task ThePaymentsFee_IsAtMostTheCanonicalSizeAtTheSignedRate(long above, bool booked)
        {
            using var node = new Settling(Signers);
            var (vault, request, raise, raised) = await ARaiseARewindRemoved();
            var pin = Assert.Single(Row(request, vault).Pins);
            var payment = PaymentOf(pin.Inputs, 100_000, raised.Outputs.Last().ScriptPubKey, 30_000, BtcCanonicalWithdrawal.VSize(1) * 40 + above);
            await MineAndReport(payment);
            Assert.Equal(VaultWithdrawalState.Held, Row(request, vault).State);
            var (ok, why) = await Verify(BtcPaymentBooking.Create(request, vault, IdOf(payment), Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3)), onChain: true, raise), Tip + 1);
            Assert.Equal(booked, ok);
            if (!booked) Assert.Contains($"costs {BtcCanonicalWithdrawal.VSize(1) * 40 + above} sats of Bitcoin fee, more than the {BtcCanonicalWithdrawal.VSize(1) * 40} sats", why);
        }

        /// <summary>The fee was raised twice, and the payment is signed at the higher rate: the carry books it with the raise that names it.</summary>
        [Fact]
        public async Task OfTwoRaisesARewindRemoved_TheHigherOneBooksThePaymentSignedAtIt()
        {
            using var node = new Settling(Signers);
            var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 1, 40, 70);
            await MineAndReport(of[0].Payment);
            var booking = await TheCarryBooks(node);
            Assert.Equal(BtcPaymentBooking.RequestText(of[0].Raise), Read(booking).Raise);
            PaidBy(of[0].Payment, of[0].Request, vault);
        }

        /// <summary>
        /// Bitcoin drops the block with the payment. While the withdrawal is held, its own transaction counts again: it is fixed on it
        /// as before, and either that or the payment settles it when it confirms. After the booking, the withdrawal is to be paid
        /// again by the payment that was booked. Its requester is debited once throughout.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABitcoinReorganisation_WhileItIsHeld_AndAfterItWasBooked(bool itsOwnConfirms)
        {
            using var node = new Settling(Signers);
            var (vault, request, raise, payment) = await ARaiseARewindRemoved();
            var (holder, owner) = (await Spendable(vault, _holder), await Spendable(vault, Minter));
            var own = Assert.Single(Row(request, vault).Pins);
            async Task Pinned(string by)
            {
                var row = Row(request, vault);
                Assert.Equal((VaultWithdrawalState.Pinned, (long?)null, (string?)null), (row.State, row.HeldUntilVfxHeight, row.HeldForTxid));
                Assert.Contains(row.Pins, p => p.Txid == by && !p.Dead);
                Assert.Equal((VaultCoinStatus.Pinned, row.Ref), (Coin(own.Inputs.Single()).Status, Coin(own.Inputs.Single()).PinnedToRef));
                Assert.True(BtcWithdrawals.IsPinnedTransaction(request.Hash, vault, by).Ok);
                Assert.Equal(VBTCWithdrawalStatus.Requested, Request(request, vault).Status);
                Assert.Equal((holder, owner), (await Spendable(vault, _holder), await Spendable(vault, Minter)));
            }

            var at = await MineAndReport(payment);
            Assert.Equal(VaultWithdrawalState.Held, Row(request, vault).State);
            await Reorganise(at - 1);
            await Pinned(own.Txid);
            if (itsOwnConfirms)
            {
                await MineAndReport(BtcTx.Parse(own.TxHex, Network.Main));
                PaidBy(BtcTx.Parse(own.TxHex, Network.Main), request, vault);
                Assert.Equal((holder, owner), (await Spendable(vault, _holder), await Spendable(vault, Minter)));
                return;
            }
            at = await MineAndReport(payment);
            Assert.Equal(Tip + BtcAttestRules.HeldForBookingBlocks, Row(request, vault).HeldUntilVfxHeight);    // the whole wait again
            await Mine(BtcPaymentBooking.Create(request, vault, IdOf(payment), Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3)), onChain: true, raise));
            PaidBy(payment, request, vault);

            await Reorganise(at - 1);
            await Pinned(IdOf(payment));
            await MineAndReport(payment);
            PaidBy(payment, request, vault);
            Assert.Equal((holder, owner), (await Spendable(vault, _holder), await Spendable(vault, Minter)));
        }

        /// <summary>
        /// A booking in one block with the cancellation of its withdrawal, with a second booking of its payment, and with the end of
        /// the wait: in every order the withdrawal ends settled by the payment and its requester debited once.
        /// </summary>
        [Theory]
        [InlineData("cancellation first")]
        [InlineData("cancellation last")]
        [InlineData("booked twice")]
        [InlineData("the wait ends")]
        public async Task ABooking_WithAnotherEventOfItsWithdrawalInTheBlock_DebitsItsRequesterOnce(string beside)
        {
            using var node = new Settling(Signers);
            var (vault, request, raise, payment) = await ARaiseARewindRemoved();
            var (holder, owner) = (await Spendable(vault, _holder), await Spendable(vault, Minter));
            await MineAndReport(payment);
            VfxTx Booking(int signers) => BtcPaymentBooking.Create(request, vault, IdOf(payment), Vouch(vault, IdOf(payment), request.Hash, Signers.Take(signers)), onChain: true, raise);
            var (booking, cancel) = (Booking(3), Cancellation(vault, request));
            if (beside == "cancellation first") await Apply(Tip + 1, cancel, booking);
            else if (beside == "cancellation last") await Apply(Tip + 1, booking, cancel);
            else if (beside == "the wait ends") await Apply(Row(request, vault).HeldUntilVfxHeight!.Value + 1, booking);
            else
            {
                var block = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(booking, block).Ok);
                Assert.False(BtcAttestBlockRules.TryRegister(Booking(4), block).Ok);
                await Apply(Tip + 1, booking, Booking(4));
            }
            PaidBy(payment, request, vault);
            Assert.Equal((holder, owner), (await Spendable(vault, _holder), await Spendable(vault, Minter)));
        }

        /// <summary>
        /// A booking of a refunded withdrawal debits its requester, so it counts with the block's other debits: it does not share a
        /// block with a transfer that together with it takes more than the requester holds, and books nothing when it lands after
        /// one. The booking of a withdrawal that was not refunded debits nobody, and stands beside any transfer.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABooking_CountsWithItsRequestersOtherDebits_OnlyWhereItWasRefunded(bool refunded)
        {
            using var node = new Settling(Signers);
            var (vault, request, raise, payment) = await ARaiseARewindRemoved();
            await MineAndReport(payment);
            if (refunded) await Apply(Row(request, vault).HeldUntilVfxHeight!.Value + 1);
            var holds = await Spendable(vault, _holder);
            var booking = BtcPaymentBooking.Create(request, vault, IdOf(payment), Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3)), onChain: true, raise);
            var all = TransferBack(vault, holds);
            foreach (var (first, second) in new[] { (booking, all), (all, booking) })
            {
                var block = new SameBlockDebitGuard.State { BlockHeight = Tip + 1 };
                Assert.True(SameBlockDebitGuard.TryRegister(first, block).Ok);
                Assert.Equal(!refunded, SameBlockDebitGuard.TryRegister(second, block).Ok);
            }
            await Apply(Tip + 1, all, booking);
            Assert.Equal(0M, await Spendable(vault, _holder));
            if (!refunded) { PaidBy(payment, request, vault); return; }
            Assert.Equal(VaultWithdrawalState.Void, Row(request, vault).State);
            Assert.Null(BtcAttestStore.Payment(IdOf(payment), vault)!.ClaimedByRef);
        }

        /// <summary>
        /// While a withdrawal is held, what it is for is no shortfall of its vault's: another withdrawal of the same day is fixed on its
        /// whole amount. Once it is refunded the vault does fall short, and says so, as before.
        /// </summary>
        [Fact]
        public async Task WhileAWithdrawalIsHeld_TheVaultsOtherWithdrawalsAreNotCut()
        {
            using var node = new Settling(Signers);
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            await MineStored(Transfer(vault.Uid, 0.0005M));                                       // the owner has nothing left of its own
            Assert.Equal(0M, await Spendable(vault.Uid, Minter));
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            var slot = await Snapshot();
            await MineStored(Raise(vault.Uid, request.Hash, 40));
            var payment = BtcTx.Parse(Row(request, vault.Uid).Pins.Last().TxHex, Network.Main);
            await Restore(slot);

            await MineAndReport(payment);
            Assert.Equal(VaultWithdrawalState.Held, Row(request, vault.Uid).State);
            var other = await Mine(RequestTx(vault.Uid, 0.0002M));
            var pin = Row(other, vault.Uid).Pins.Single();
            Assert.Equal(0, Row(other, vault.Uid).ShortfallShareSats);
            Assert.Equal(20_000, pin.DestinationSats + pin.FeeSats);
            Assert.True(await Spendable(vault.Uid, Minter) <= 0M);                                // and the owner can spend no more than before

            await AdvanceTo(Row(request, vault.Uid).HeldUntilVfxHeight!.Value + 1);
            Assert.Equal(VaultWithdrawalState.Void, Row(request, vault.Uid).State);
            await MineAndReport(BtcTx.Parse(pin.TxHex, Network.Main));
            var last = await Mine(RequestTx(vault.Uid, 0.0002M));
            Assert.True(Row(last, vault.Uid).ShortfallShareSats > 0);
        }

        /// <summary>
        /// A vault that holds a third less than it owes: while one of its withdrawals is held, another is cut by that third as before,
        /// no more and no less, and so is a withdrawal the payment they wait for turns out to be.
        /// </summary>
        [Fact]
        public async Task InAVaultThatIsShort_WhatAHeldWithdrawalWaitsFor_IsCountedOnce()
        {
            using var node = new Settling(Signers);
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            var at = await MineAndReport(Pay(vault.Script, 100_000));
            await Mine(Transfer(vault.Uid, 0.0010M));
            await Reorganise(at - 1);                                                             // the second deposit is gone: 100,000 for claims of 150,000
            foreach (var block in AppliedBlocks.Where(b => BlockchainData.GetBlockByHeight(b.Height) == null)) BlockchainData.GetBlocks().InsertSafe(block);
            StateTreiStatusService.SetSynced(Tip);
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            Assert.Equal(10_000, Row(request, vault.Uid).ShortfallShareSats);
            var slot = await Snapshot();
            await MineStored(Raise(vault.Uid, request.Hash, 40));
            var payment = BtcTx.Parse(Row(request, vault.Uid).Pins.Last().TxHex, Network.Main);
            await Restore(slot);

            await MineAndReport(payment);
            var held = Row(request, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Held, held.State);
            held.ShortfallShareSats = 0;                                                          // as one that was never fixed here
            Assert.Equal(10_000, BtcWithdrawals.ShareOfVouched(held, BtcAttestStore.Payment(IdOf(payment), vault.Uid)!, Tip, null));
            var other = await Mine(RequestTx(vault.Uid, 0.00015M));
            Assert.Equal(5_000, Row(other, vault.Uid).ShortfallShareSats);
        }

        /// <summary>
        /// Someone takes the coins of a stuck withdrawal for a request of its own to the same address and amount, and spends most of it
        /// on Bitcoin's miners. On a chain that has that request, the stuck one is refunded in the block that reports the payment, as
        /// before. After a rewind that lost it, the stuck one is held, no booking makes the payment its own, its holders' word or
        /// not, and it is refunded in full after the wait. The request the payment was made for is settled by it when it is back.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ATakersPaymentSpentOnFees_NeverSettlesTheStuckWithdrawal(bool rewound, bool takerIsBack)
        {
            using var node = new Settling(Signers);
            BtcAttestRules.StuckPinBlocksOverride = 40;
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 2_000_000));
            await Mine(Transfer(vault.Uid, 0.005M));
            VfxTx Asks(V who, long feeRate) => SignedBy(who, who.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.005M, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") });
            var stuck = await Mine(Asks(_holder, 1));
            var takenFrom = Row(stuck, vault.Uid).Pins.Single().PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks;
            await AdvanceTo(takenFrom + BtcAttestRules.TakeRetryBlocks - takenFrom % BtcAttestRules.TakeRetryBlocks);
            foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
            StateTreiStatusService.SetSynced(Tip);
            var slot = await Snapshot();
            var (before, taker) = (await Spendable(vault.Uid, _holder), await Spendable(vault.Uid, Minter));
            var take = await MineStored(Asks(Minter, 3_000));
            var payment = BtcTx.Parse(Row(take, vault.Uid).Pins.Single().TxHex, Network.Main);
            if (rewound) await Restore(slot);

            await MineAndReport(payment);
            if (!rewound)
            {
                Assert.Equal(VaultWithdrawalState.Void, Row(stuck, vault.Uid).State);
                PaidBy(payment, take, vault.Uid);
                Assert.Equal((before + 0.005M, taker - 0.005M), (await Spendable(vault.Uid, _holder), await Spendable(vault.Uid, Minter)));
                return;
            }
            Assert.Equal(VaultWithdrawalState.Held, Row(stuck, vault.Uid).State);
            var booking = BtcPaymentBooking.Create(stuck, vault.Uid, IdOf(payment), Vouch(vault.Uid, IdOf(payment), stuck.Hash, Signers), onChain: true);
            Assert.Contains("more than the 154 sats", (await Verify(booking, Tip + 1)).Why);
            await Apply(Tip + 1, booking);
            Assert.Equal(VaultWithdrawalState.Held, Row(stuck, vault.Uid).State);
            if (takerIsBack)
            {
                await Mine(take);                                                                 // its requester asked for that fee
                PaidBy(payment, take, vault.Uid);
            }
            await Apply(Row(stuck, vault.Uid).HeldUntilVfxHeight!.Value + 1);
            Assert.Equal(VaultWithdrawalState.Void, Row(stuck, vault.Uid).State);
            Assert.Equal(before + 0.005M, await Spendable(vault.Uid, _holder));
        }

        /// <summary>
        /// Below the height a withdrawal whose coins the payment took is refunded in that block, and no booking of version 2 is taken: a
        /// node without the rule reads the same. From the height the same withdrawal is booked, and debited again.
        /// </summary>
        [Fact]
        public async Task BelowTheHeight_ItIsRefundedAtOnce_AndNoVersion2BookingIsTaken()
        {
            using var node = new Settling(Signers, long.MaxValue);
            var (vault, request, raise, payment) = await ARaiseARewindRemoved();
            await node.HoldersSigned(vault, request, payment);
            var before = await Spendable(vault, _holder);
            await MineAndReport(payment);
            Assert.Equal(VaultWithdrawalState.Void, Row(request, vault).State);
            Assert.Equal(before + 0.0003M, await Spendable(vault, _holder));
            var booking = BtcPaymentBooking.Create(request, vault, IdOf(payment), Vouch(vault, IdOf(payment), request.Hash, Signers.Take(3)), onChain: true, raise);
            Assert.Contains("unknown payment booking version", (await Verify(booking, Tip + 1)).Why);
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.DoesNotContain(TransactionData.GetPool().FindAll(), t => t.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED);
            TransactionData.GetPool().DeleteAll();

            Globals.SignedPaymentSettlesHeight = Tip + 2;
            Assert.Contains("unknown payment booking version", (await Verify(booking, Tip + 1)).Why);
            await Apply(Tip + 1);
            await TheCarryBooks(node);
            PaidBy(payment, request, vault);
            Assert.Equal(before, await Spendable(vault, _holder));
        }

        /// <summary>
        /// A chain that was never rewound: withdrawals that wait, are raised, cancelled, taken over, released, paid, and paid again
        /// after a Bitcoin reorganisation. Every row of the Bitcoin state, every account and every position are the same with
        /// the rule and without it, and nothing is ever held.
        /// </summary>
        [Fact]
        public async Task AChainWithoutARewind_HasTheSameState_WithAndWithoutTheRule_AndHoldsNothing()
        {
            using var node = new Settling(Signers, long.MaxValue);
            BtcAttestRules.StuckPinBlocksOverride = 40;
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            var slot = await Snapshot();
            var from = AppliedBlocks.Count;
            BtcTx PaymentFor(VfxTx request) => BtcTx.Parse(Row(request, vault.Uid).Pins.Last(p => !p.Dead).TxHex, Network.Main);

            await MineAndReport(Pay(vault.Script, 80_000), Pay(vault.Script, 60_000));
            var paid = await Mine(RequestTx(vault.Uid, 0.0001M));
            var raised = await Mine(RequestTx(vault.Uid, 0.0001M));
            var first = PaymentFor(raised);
            await Mine(Raise(vault.Uid, raised.Hash, 25));
            var released = await Mine(OwnersRequest(vault.Uid, 0.0002M));
            var waiting = await Mine(RequestTx(vault.Uid, 0.0001M));
            if (Row(waiting, vault.Uid).State == VaultWithdrawalState.Waiting) await Mine(Cancellation(vault.Uid, waiting));
            await MineAndReport(PaymentFor(paid));
            var at = await MineAndReport(first);                                                  // paid at its first rate, not the raised one
            Assert.Equal(VaultWithdrawalState.Settled, Row(raised, vault.Uid).State);
            await Reorganise(at - 1);
            await MineAndReport(PaymentFor(raised));
            var stuck = await Mine(RequestTx(vault.Uid, 0.0001M));
            await AdvanceTo(Tip + 80);
            var takes = await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.0001M, FeeRate = 45, UniqueId = Guid.NewGuid().ToString("N") }));
            foreach (var request in new[] { takes, stuck, released })
                if (Row(request, vault.Uid).Pins.Any(p => !p.Dead) && Row(request, vault.Uid).State == VaultWithdrawalState.Pinned) await MineAndReport(PaymentFor(request));
            await Apply(Tip + BtcAttestRules.HeldForBookingBlocks + 2);

            string State() => string.Join("\n", BtcAttestStore.Db.GetCollectionNames().Where(n => n != KeptFixedRows.Marks).OrderBy(n => n, StringComparer.Ordinal)
                    .SelectMany(n => BtcAttestStore.Db.GetCollection(n).FindAll().Select(d => $"{n} {AttestStateComparison.Serialize(n, d)}").OrderBy(d => d, StringComparer.Ordinal)))
                + "\n" + string.Join("\n", StateData.GetAccountStateTrei().FindAll().OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => JsonConvert.SerializeObject(new { a.Key, a.Balance, a.Nonce })))
                + "\n" + JsonConvert.SerializeObject(SmartContractStateTrei.GetSmartContractState(vault.Uid));
            var (without, blocks) = (State(), AppliedBlocks.Skip(from).ToList());
            Assert.Contains("\"State\"", without);

            await Restore(slot);
            Globals.SignedPaymentSettlesHeight = 1;
            foreach (var block in blocks)
            {
                Assert.True(await StateData.UpdateTreis(block));
                Globals.LastBlock = block;
                Assert.Empty(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Held));
            }
            Assert.Equal(without, State());
        }
    }
}
