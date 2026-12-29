using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a reserve's next transaction costs a node does not grow with what its waiting ones carry, and a second CallBack() of
    /// one payment is refused as before.
    /// </summary>
    public partial class ReserveRecoverGivesWayTests
    {
        /// <summary>A reserve transaction with a function no rule knows, which waits like any other.</summary>
        private Transaction OtherCall(long nonce, int padding) => Sign(new Transaction
        {
            FromAddress = _reserve, ToAddress = "Reserve_Base", Amount = 0M, Nonce = nonce, TransactionType = TransactionType.RESERVE, UnlockTime = TimeUtil.GetReserveTime(),
            Data = JsonConvert.SerializeObject(new { Function = "Other()", Pad = Enumerable.Repeat(0, padding) }),
        }, _vault);

        /// <summary>A payment of the reserve that is still to settle, which it can call back.</summary>
        private string PendingPayment(char digit)
        {
            var hash = new string(digit, 64);
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = hash, FromAddress = _reserve, ToAddress = _otherAddress, Amount = 1M, TransactionType = TransactionType.TX,
                ReserveTransactionStatus = ReserveTransactionStatus.Pending, ConfirmTimestamp = TimeUtil.GetTime() + 100_000,
            });
            return hash;
        }

        private static void NextBlock() => Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1 };

        [Fact]
        public async Task WhatAReservesNextTransactionCosts_DoesNotGrowWithWhatItsWaitingOnesCarry()
        {
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1); // the pool's bytes are recounted apart from this
            try
            {
                var payment = PendingPayment('a');

                // What this node allocates to take one more of the reserve's calls from a peer, the first since the last block.
                async Task<long> Taking(int padding, Transaction next)
                {
                    TransactionData.GetPool().DeleteAll();
                    MempoolEvictionUtility.InvalidateAdmissionStats();
                    for (var i = 0; i < 40; i++) Waiting(OtherCall(i, padding));
                    NextBlock();
                    Assert.True(await PeerTakes(OtherCall(100, 1))); // the first since a block warms the store
                    NextBlock();
                    var before = GC.GetTotalAllocatedBytes(precise: true);
                    Assert.True(await PeerTakes(next));
                    return GC.GetTotalAllocatedBytes(precise: true) - before;
                }

                foreach (var (kind, call) in new (string, Func<int, Transaction>)[] { ("another call", n => OtherCall(n, 1)), ("a CallBack()", n => CallBack(payment, n)) })
                {
                    await Taking(1, call(200));                       // the code is compiled
                    var small = await Taking(1, call(201));
                    var large = await Taking(9_000, call(202));       // 18,000 characters each
                    var carried = 40 * 18_000L;
                    Assert.True(large - small < carried, $"taking {kind} allocated {small} bytes beside small calls and {large} beside ones that carry {carried} characters");
                }
            }
            finally { MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl; }
        }

        /// <summary>The first admission after a start finds a Recover() among the transactions left in the pool without reading them again.</summary>
        [Fact]
        public async Task AfterAStart_AWaitingRecoverIsFound_WithoutReadingWhatItsReservesOtherCallsCarry()
        {
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1); // the pool's bytes are recounted apart from this
            try
            {
                for (var i = 0; i < 40; i++) TransactionData.GetPool().InsertSafe(OtherCall(i, 9_000)); // left in the pool when the node stopped
                TransactionData.GetPool().InsertSafe(Recover(40));
                await StartupService.ClearStaleMempool();
                MempoolEvictionUtility.GetAdmissionStats();

                var (send, other) = (ReserveSend(41), OtherSend(0));
                var before = GC.GetAllocatedBytesForCurrentThread();
                Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(send, TransactionData.GetPool(), out var why));
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Contains("Recover()", why);
                Assert.True(allocated < 4_000_000L, $"the first admission allocated {allocated} bytes"); // reading the 40 whole and parsing them takes over ten times that
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(other, TransactionData.GetPool()));
            }
            finally { MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl; }
        }

        [Fact]
        public async Task ASecondCallBackOfOnePayment_IsRefused_HoweverItSpellsTheHash_AndOneOfAnotherPaymentIsTaken()
        {
            var (payment, another) = (PendingPayment('a'), PendingPayment('b'));
            var first = CallBack(payment);
            Assert.True(await PeerTakes(first));

            Assert.False(await PeerTakes(CallBack(payment, 1)));
            Assert.False(await PeerTakes(CallBack(payment.ToUpperInvariant())));       // the payment is found by either spelling
            NextBlock();
            Assert.False(await PeerTakes(CallBack(payment, 2)));

            var second = CallBack(another);
            Assert.True(await PeerTakes(second));
            Assert.Equal(Sorted(first, second), Pooled());
        }

        /// <summary>Each is rated before any of them waits, as ones that arrive at the same moment are.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OfCallBacksOfOnePaymentThatComeTogether_OneWaits(bool ofThisWallet)
        {
            var (payment, another) = (PendingPayment('a'), PendingPayment('b'));
            var together = new[] { CallBack(payment), CallBack(payment, 1), CallBack(payment.ToUpperInvariant(), 2), CallBack(another, 3) };
            foreach (var tx in together) Assert.Equal(TransactionRating.A, tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx));

            var (taken, why) = (new List<bool>(), new List<string>());
            foreach (var tx in together)
            {
                var reason = "";
                taken.Add(ofThisWallet ? await TransactionData.AddToPool(tx) : MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out reason));
                if (reason != "") why.Add(reason);
            }

            Assert.Equal(new[] { true, false, false, true }, taken);
            Assert.Equal(Sorted(together[0], together[3]), Pooled());
            Assert.Equal(ofThisWallet ? 0 : 2, why.Count(reason => reason.Contains("already waiting")));
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(together[0], TransactionData.GetPool()));   // the one that waits, arriving again
        }

        [Fact]
        public async Task AWaitingCallBackThatNamesNoPayment_KeepsNoOtherOut()
        {
            Transaction Naming(string? hash, int padding) => Sign(new Transaction
            {
                FromAddress = _reserve, ToAddress = "Reserve_Base", Amount = 0M, Nonce = 0, TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = hash, Pad = new string('p', padding) }),
            }, _vault);
            var none = Naming(null, 0);
            Assert.False(await PeerTakes(none));
            TransactionData.GetPool().InsertSafe(none); // as a pool an older node left holds it

            Assert.False(await PeerTakes(Naming(null, 1)));
            Assert.False(await PeerTakes(Naming("", 2)));
            var callBack = CallBack(PendingPayment('a'));
            Assert.True(await PeerTakes(callBack));
            Assert.Equal(Sorted(none, callBack), Pooled());
        }
    }
}
