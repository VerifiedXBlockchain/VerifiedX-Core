using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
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
    /// After a rewind several withdrawals of a vault can have payments signed on the chain that was left: equal ones, ones mined again
    /// on each other's coins, one that comes back later than the other's payment. From SignedPaymentSettlesHeight each payment
    /// settles the withdrawal it was signed for, or one it pays the same, and no withdrawal is refunded while its own
    /// payment is still to come: as many are debited as Bitcoin paid.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        private static BtcTx NewestPaymentOf(VfxTx request, string vault) => BtcTx.Parse(Row(request, vault).Pins.Last(p => !p.Dead).TxHex, Network.Main);
        private static List<string> CoinsOf(BtcTx tx) => tx.Inputs.Select(i => BtcAttestStore.OutpointKey(i.PrevOut.Hash.ToString(), i.PrevOut.N)).ToList();

        private VfxTx Asks(V who, string vault, decimal amount, long feeRate) => SignedBy(who, who.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
            new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") });

        private async Task CoinArrives(string vaultAddress, long sats = 100_000)
        {
            await MineAndReport(Pay(BitcoinAddress.Create(vaultAddress, Network.Main).ScriptPubKey, sats));
            BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
        }

        /// <summary>A vault of the validators with these coins, all of it the holder's.</summary>
        private async Task<(string Uid, string Address, NBitcoin.Script Script)> AVaultOf(params long[] coins)
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            foreach (var sats in coins) await MineAndReport(Pay(vault.Script, sats));
            await Mine(Transfer(vault.Uid, coins.Sum() / 100_000_000M));
            foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
            StateTreiStatusService.SetSynced(Tip);
            return vault;
        }

        /// <summary>
        /// A withdrawal loses its raise in a rewind, and its payment confirms at the raised fee: an equal withdrawal that has a transaction at
        /// that fee is settled by it. That one's own payment, signed too, then settles the first, whatever its fee, and with no
        /// holder's word: it was noted as owed to nobody, and the first, refunded by then, was paid without a debit.
        /// </summary>
        [Theory]
        [InlineData("its raise is back")]
        [InlineData("asked for after the rewind")]
        public async Task TwoEqualWithdrawals_AreSettledByEachOthersPayments(string theEqualOne)
        {
            using var node = new Settling(Signers);
            var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 2);
            var (first, equal) = (of[0], of[1].Request);
            if (theEqualOne == "its raise is back") await Mine(of[1].Raise);
            else
            {
                await CoinArrives(BtcAttestStore.ScriptRowForVault(vault)!.DepositAddress);
                await MineStored(Transfer(vault, 0.0003M));
                equal = await MineStored(Asks(_holder, vault, 0.0003M, 40));
            }
            var before = await Spendable(vault, _holder);
            var own = NewestPaymentOf(equal, vault);
            await MineAndReport(first.Payment);
            Assert.Equal(VaultWithdrawalState.Held, Row(first.Request, vault).State);
            PaidBy(first.Payment, equal, vault);

            var lookups = BtcWithdrawals.MatchKeyLookupsForTests;
            await MineAndReport(own);
            Assert.Equal(lookups, BtcWithdrawals.MatchKeyLookupsForTests);
            PaidBy(own, first.Request, vault);
            PaidBy(first.Payment, equal, vault);
            Assert.Null(Row(equal, vault).UnowedPaymentTxids);
            Assert.Equal(before, await Spendable(vault, _holder));
        }

        /// <summary>
        /// The equal withdrawal is asked for after the first one's payment confirmed: it is settled by that payment, and has no transaction
        /// of its own. Bitcoin paid once, so one of the two is debited: the first is refunded after its wait.
        /// </summary>
        [Fact]
        public async Task AnEqualWithdrawalAskedForAfterThePayment_IsSettledByIt_AndTheFirstIsRefunded()
        {
            using var node = new Settling(Signers);
            var (vault, _, of) = await EqualRequestsWhoseRaisesAreGone(node, 1);
            await MineAndReport(of[0].Payment);
            await MineStored(Transfer(vault, 0.0002M));
            var had = await Spendable(vault, _holder);
            var equal = await Mine(Asks(_holder, vault, 0.0003M, 40));
            PaidBy(of[0].Payment, equal, vault);
            Assert.Equal(VaultWithdrawalState.Held, Row(of[0].Request, vault).State);
            await Apply(Row(of[0].Request, vault).HeldUntilVfxHeight!.Value + 1);
            Assert.Equal(VaultWithdrawalState.Void, Row(of[0].Request, vault).State);
            Assert.Equal(had, await Spendable(vault, _holder));                                    // 0.0003 debited, 0.0003 given back
        }

        /// <summary>
        /// A withdrawal is back on one of the coins its signed payment spends, or on another coin, and its payment confirms at the fee it
        /// asks for. It is settled by it in that block, whether an equal one is open or not, and no holder is asked.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task ASignedPaymentAtTheFeeAskedFor_SettlesItsWithdrawal_WithoutAWord(bool onACoinOfIts, bool equalOpen)
        {
            using var node = new Settling(Signers);
            var vault = await AVaultOf(onACoinOfIts ? new[] { 40_000L, 40_000L } : new[] { 60_000L });
            var slot = await Snapshot();
            var one = await MineStored(RequestTx(vault.Uid, 0.0005M));
            var pays = NewestPaymentOf(one, vault.Uid);
            await Restore(slot);
            foreach (var sats in onACoinOfIts ? new[] { 45_000L } : new[] { 55_000L, 58_000L })
            {
                await CoinArrives(vault.Address, sats);
                await MineStored(Transfer(vault.Uid, sats / 100_000_000M));
            }
            await MineStored(one);
            Assert.Equal(onACoinOfIts, Row(one, vault.Uid).LiveCoins().Intersect(CoinsOf(pays)).Any());
            Assert.DoesNotContain(Row(one, vault.Uid).Pins, p => p.Txid == IdOf(pays));
            if (equalOpen) await MineStored(RequestTx(vault.Uid, 0.0005M));
            var before = await Spendable(vault.Uid, _holder);
            await MineAndReport(pays);
            PaidBy(pays, one, vault.Uid);
            Assert.Equal(before, await Spendable(vault.Uid, _holder));
        }

        /// <summary>
        /// A withdrawal is held for its own payment, at a raise that did not come back, and an equal one is open on another coin. The equal one's
        /// payment, signed on the chain that was left too, settles that one though it is the younger; the first is settled by its own with its
        /// holders' word. Taken by the first, the older, it left the equal one fixed on a transaction its holders do not sign, and the
        /// first one's payment owed to nobody. The same in turns, with no closing's turn yet, the two payments in one Bitcoin block or in two.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task AWithdrawalHeldForItsOwnPayment_LeavesAnEqualOnesPaymentToThatOne(bool inTurns, bool inOneBlock)
        {
            using var node = new Settling(Signers);
            using var rules = inTurns ? ClosesInTurns(inTurns, units: 0) : null;
            using var bookings = Bookings(true);
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            await CoinArrives(vault.Address);
            await MineStored(Transfer(vault.Uid, 0.0001M));
            var first = await MineStored(RequestTx(vault.Uid, 0.0003M));
            var slot = await Snapshot();
            await MineStored(Raise(vault.Uid, first.Hash, 40));
            var equal = await MineStored(RequestTx(vault.Uid, 0.0003M));
            var (paysFirst, paysEqual) = (NewestPaymentOf(first, vault.Uid), NewestPaymentOf(equal, vault.Uid));
            node.Recorded(vault.Uid, first, paysFirst);
            node.Recorded(vault.Uid, equal, paysEqual);
            await Restore(slot);
            await CoinArrives(vault.Address, 60_000);
            await MineStored(equal);
            Assert.Empty(CoinsOf(paysEqual).Intersect(Row(equal, vault.Uid).LiveCoins()));
            await node.HoldersSigned(vault.Uid, first, paysFirst);
            var (holder, owner) = (await Spendable(vault.Uid, _holder), await Spendable(vault.Uid, Minter));

            if (inOneBlock) await MineAndReport(paysFirst, paysEqual);
            else
            {
                await MineAndReport(paysFirst);
                Assert.Equal(VaultWithdrawalState.Held, Row(first, vault.Uid).State);
                await MineAndReport(paysEqual);
            }
            Assert.Equal(VaultWithdrawalState.Held, Row(first, vault.Uid).State);
            PaidBy(paysEqual, equal, vault.Uid);
            Assert.NotNull(Read(await TheCarryBooks(node)).Raise);
            PaidBy(paysFirst, first, vault.Uid);
            Assert.Equal((holder, owner), (await Spendable(vault.Uid, _holder), await Spendable(vault.Uid, Minter)));
        }

        /// <summary>
        /// Two signed withdrawals are mined again in the other order, so each is fixed on the coin the other's payment spends. When the first
        /// payment confirms, the withdrawal whose coin it took is not refunded: its own payment is still to come. That may
        /// be at the end of its wait, which then goes on for as long again. Of equal ones each is settled by the payment signed for it.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task TwoWithdrawalsFixedOnEachOthersCoins_AreEachPaidByTheirOwnPayment(bool equal, bool inTurns)
        {
            using var node = new Settling(Signers);
            using var rules = inTurns ? ClosesInTurns(inTurns, units: 0) : null;
            using var bookings = Bookings(true);
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            await CoinArrives(vault.Address);
            await MineStored(Transfer(vault.Uid, 0.0001M));                                       // the holder has 0.0006
            var slot = await Snapshot();
            var one = await MineStored(equal ? RequestTx(vault.Uid, 0.0003M) : OwnersRequest(vault.Uid, 0.0002M));
            var two = await MineStored(RequestTx(vault.Uid, 0.0003M));
            if (equal) foreach (var r in new[] { one, two }) await MineStored(Raise(vault.Uid, r.Hash, 40));
            var (paysOne, paysTwo) = (NewestPaymentOf(one, vault.Uid), NewestPaymentOf(two, vault.Uid));
            foreach (var (r, p) in new[] { (one, paysOne), (two, paysTwo) }) node.Recorded(vault.Uid, r, p);
            await Restore(slot);
            await MineStored(two);
            await MineStored(one);
            await node.HoldersSigned(vault.Uid, one, paysOne);
            await node.HoldersSigned(vault.Uid, two, paysTwo);
            Assert.Equal(CoinsOf(paysOne), Row(two, vault.Uid).Pins.Single().Inputs);
            var (holder, owner) = (await Spendable(vault.Uid, _holder), await Spendable(vault.Uid, Minter));

            await MineAndReport(paysOne);
            Assert.Equal(VaultWithdrawalState.Held, Row(two, vault.Uid).State);
            if (equal) await TheCarryBooks(node);
            PaidBy(paysOne, one, vault.Uid);
            Assert.Equal((holder, owner), (await Spendable(vault.Uid, _holder), await Spendable(vault.Uid, Minter)));

            var until = Row(two, vault.Uid).HeldUntilVfxHeight!.Value;
            await AdvanceTo(until - 1);
            await MineAndReport(paysTwo);
            if (equal)
            {
                Assert.Equal(until + BtcAttestRules.HeldForBookingBlocks, Row(two, vault.Uid).HeldUntilVfxHeight);
                await Apply(until + 1);
                Assert.Equal(VaultWithdrawalState.Held, Row(two, vault.Uid).State);
                await node.Register();
                await TheCarryBooks(node);
            }
            PaidBy(paysTwo, two, vault.Uid);
            Assert.Equal((holder, owner), (await Spendable(vault.Uid, _holder), await Spendable(vault.Uid, Minter)));
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Empty(SignedRequestCarry.Held());
        }

        /// <summary>
        /// A withdrawal is not back on the chain when its payment confirms, and an equal one, the only one open, is settled by it. That one's
        /// own payment then confirms as well: it is kept for the withdrawal that is not back, and settles it when it is mined
        /// again, or is booked for it when no block takes it any more, by those who signed the first payment: the holders that signed the second
        /// need not be the same. It was noted as owed to nobody, and the other one was paid without a debit, or stayed fixed on coins for good.
        /// </summary>
        [Theory]
        [InlineData("after its payment", 0, 1)]
        [InlineData("after its payment", 40, 1)]
        [InlineData("before its payment", 40, 1)]                                                 // fixed on the very coin the payment spends
        [InlineData("too old for a block", 0, 1)]
        [InlineData("too old for a block", 40, 1)]
        [InlineData("too old for a block", 0, 2)]                                                 // each settled by the payment of the one before
        public async Task AWithdrawalSettledByAnEqualOnesPayment_LeavesItsOwnToThatOne(string lateIsBack, long raisedTo, int openOnes)
        {
            using var node = new Settling(Signers);
            var tooOld = lateIsBack == "too old for a block";
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            for (var i = 0; i < openOnes; i++) await CoinArrives(vault.Address);
            await MineStored(Transfer(vault.Uid, 0.0003M * openOnes - 0.0002M));                  // the holder has as much as they ask for
            var slot = await Snapshot();
            var here = new List<VfxTx>();
            for (var i = 0; i < openOnes; i++) here.Add(await MineStored(RequestTx(vault.Uid, 0.0003M)));
            var late = RequestTx(vault.Uid, 0.0003M, ageSeconds: tooOld ? LedgerIntegrityRules.AgedRequestMaxAgeSeconds + 600 : 0);
            var (mined, whyNot) = await TransactionValidatorService.VerifyTX(late, false, true, false, null, false, Tip + 1, late.Timestamp + 5);
            Assert.True(mined, whyNot);
            await Apply(Tip + 1, late);
            BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
            var paysLate = NewestPaymentOf(late, vault.Uid);
            node.Recorded(vault.Uid, late, paysLate);
            await Restore(slot);
            foreach (var request in here)
            {
                await MineStored(request);
                if (raisedTo > 0) await MineStored(Raise(vault.Uid, request.Hash, raisedTo));
            }
            var paysHere = here.Select(request => NewestPaymentOf(request, vault.Uid)).ToList();
            await node.HoldersSigned(vault.Uid, late, paysLate);                                   // nobody here signed the others'
            var holder = await Spendable(vault.Uid, _holder);

            await MineAndReport(paysLate);
            PaidBy(paysLate, here[0], vault.Uid);
            Assert.False(SignedRequestCarry.MayStillPay(late.Hash, vault.Uid));                     // it settled the other
            for (var i = 1; i < openOnes; i++)
            {
                await MineAndReport(paysHere[i - 1]);
                PaidBy(paysHere[i - 1], here[i], vault.Uid);
            }
            if (lateIsBack == "before its payment")
            {
                await MineStored(OwnersRequest(vault.Uid, 0.0002M));                              // takes the coin the first payment left
                await Mine(late);
                Assert.Equal(CoinsOf(paysHere[^1]), Row(late, vault.Uid).Pins.Single().Inputs);
                await MineAndReport(paysHere[^1]);
            }
            else
            {
                await MineAndReport(paysHere[^1]);
                Assert.Null(BtcAttestStore.Payment(IdOf(paysHere[^1]), vault.Uid)!.ClaimedByRef);
                if (tooOld) Assert.Equal(1, Read(await TheCarryBooks(node)).V);
                else await Mine(late);
            }
            Assert.All(here, request => Assert.Null(Row(request, vault.Uid).UnowedPaymentTxids));
            PaidBy(paysHere[^1], late, vault.Uid);
            PaidBy(paysLate, here[0], vault.Uid);
            Assert.Equal(holder - 0.0003M, await Spendable(vault.Uid, _holder));
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Empty(SignedRequestCarry.Held());
        }

        /// <summary>
        /// The rewind leaves the request where it is and takes away the coin it was fixed on, so nothing of it is removed and no
        /// validator holds it. It is cancelled or runs out on the new chain and is refunded, then its payment confirms: the validators
        /// that signed book it from their records, and its requester is debited again.
        /// </summary>
        [Theory]
        [InlineData("cancelled")]
        [InlineData("expired")]
        [InlineData("paid before the rewind")]
        public async Task ARequestTheRewindDidNotRemove_IsBookedByThoseWhoSignedItsPayment(string how)
        {
            using var node = new Settling(Signers);
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            await MineStored(OwnersRequest(vault.Uid, 0.0002M));                                  // takes the only coin
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);
            var slot = await Snapshot();
            var coinAt = await MineAndReport(Pay(vault.Script, 100_000));
            BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
            var payment = NewestPaymentOf(request, vault.Uid);
            node.Recorded(vault.Uid, request, payment);
            var paidAt = 0L;
            if (how == "paid before the rewind")
            {
                paidAt = await MineAndReport(payment);
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
            }
            await Restore(slot);
            await node.HoldersSigned(vault.Uid, request, payment);
            Assert.Empty(SignedRequestCarry.Held());
            var holder = await Spendable(vault.Uid, _holder);
            if (how == "expired") for (var i = 0; i < 3 && Row(request, vault.Uid).State == VaultWithdrawalState.Waiting; i++) await Apply(Tip + 400);
            else await MineStored(Cancellation(vault.Uid, request));                              // in another validator's block
            Assert.Equal(holder + 0.0003M, await Spendable(vault.Uid, _holder));

            await ReportAgain(coinAt);
            if (paidAt > 0) await ReportAgain(paidAt); else await MineAndReport(payment);
            await TheCarryBooks(node);
            PaidBy(payment, request, vault.Uid);
            Assert.Equal(holder, await Spendable(vault.Uid, _holder));
        }

        /// <summary>
        /// A second rewind removes the booking that settled a withdrawal, with the raise it carried, which had been let go. The validators
        /// that signed hold the raise again from the booking, and book the payment again.
        /// </summary>
        [Fact]
        public async Task ASecondRewindThatRemovesABooking_BooksItAgain_WithTheRaiseItCarried()
        {
            using var node = new Settling(Signers);
            var (vault, request, raise, payment) = await ARaiseARewindRemoved(2 * 3_600);
            await node.HoldersSigned(vault, request, payment);
            var slot = await Snapshot();
            var before = await Spendable(vault, _holder);
            var paidAt = await MineAndReport(payment);
            BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
            var first = await TheCarryBooks(node);
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Empty(SignedRequestCarry.Held());

            await Restore(slot);
            Assert.Contains(SignedRequestCarry.Held(), h => h.TxHash == raise.Hash);
            await ReportAgain(paidAt);
            Assert.Equal(VaultWithdrawalState.Held, Row(request, vault).State);
            Assert.Equal(Read(first).Raise, Read(await TheCarryBooks(node)).Raise);
            PaidBy(payment, request, vault);
            Assert.Equal(before, await Spendable(vault, _holder));
        }

        /// <summary>
        /// The raise is on this chain, and the payment signed at its rate spends more coins than the withdrawal has here, so it pays
        /// less. The chain has the raised rate itself: the payment is booked without the raise beside it, up to that rate.
        /// </summary>
        [Fact]
        public async Task ARaiseThatIsOnTheChain_CoversAPaymentOnMoreCoins()
        {
            using var node = new Settling(Signers);
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            await CoinArrives(vault.Address);
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            await MineStored(Raise(vault.Uid, request.Hash, 40));
            var coins = BtcAttestStore.CoinsOf(vault.Uid).Select(c => c.Outpoint).OrderBy(o => o, StringComparer.Ordinal).ToList();
            Assert.Equal(2, coins.Count);
            BtcTx Signed(long aboveSats) => PaymentOf(coins, 200_000, vault.Script, 30_000, BtcCanonicalWithdrawal.VSize(2) * 40 + aboveSats);
            var payment = Signed(0);
            await node.HoldersSigned(vault.Uid, request, payment);
            var before = await Spendable(vault.Uid, _holder);
            // At its first rate it would be the withdrawal's own; at the raised one alone it is not.
            var row = Row(request, vault.Uid);
            row.Pins.RemoveAt(0);
            BtcAttestStore.SaveWithdrawal(row);

            await MineAndReport(payment);
            Assert.Equal(VaultWithdrawalState.Held, Row(request, vault.Uid).State);
            Assert.Null(Read(await TheCarryBooks(node)).Raise);
            PaidBy(payment, request, vault.Uid);
            Assert.Equal(before, await Spendable(vault.Uid, _holder));
        }

        /// <summary>
        /// A validator that cannot read its signing records takes no cancellation: "none" from a failed read would refund a
        /// withdrawal it signed a payment for. The wallet's own cancellation is refused before it is sent, with the reason.
        /// </summary>
        [Fact]
        public async Task ACancellation_IsNotTaken_WhileTheSigningRecordsCannotBeRead()
        {
            using var node = new Settling(Signers);
            var (vault, request, payment) = await ASignedRequestThatWaitsForCoins(node);
            var cancel = Cancellation(vault, request);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _holder.Address, PublicKey = _holder.Pub, PrivateKey = "0" + _holder.Key.secret.ToString("x") });
            var (sent, why) = await VerifiedXCore.Bitcoin.Services.VBTCService.CancelWithdrawal(vault, _holder.Address, request.Hash);
            Assert.False(sent);
            Assert.Contains("may still confirm", why);
            Assert.Empty(TransactionData.GetPool().FindAll());

            var records = DbContext.DB_vBTC.GetCollection(FrostSignedWithdrawalEvidence.CollectionName);
            foreach (var record in records.FindAll().ToList()) { record["Timestamp"] = "not a time"; records.Update(record); }
            Assert.Contains("cannot read just now", MempoolEvictionUtility.SenderLimitRefusal(cancel));
            records.DeleteAll();                                                                  // it signed nothing: taken
            Assert.Null(MempoolEvictionUtility.SenderLimitRefusal(cancel));
        }
    }
}
