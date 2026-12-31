using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class RefusedTransactionPlacesTests
    {
        [Fact]
        public async Task TheFirstIdPastEachRatingThreshold_GivesTheSameAnswerAsTheCount()
        {
            await Start();
            var pool = TransactionData.GetPool();
            // An unavailable store must still take the caller's error path, not the empty branch.
            LiteDB.ILiteCollection<Transaction> missing = null!;
            Assert.Equal(Record.Exception(() => missing.Count())?.GetType(),
                Record.Exception(() => TransactionData.PoolHasMoreThan(missing, 0))?.GetType());
            var cuts = new[] { 0, 1, 25, TransactionRatingService.MostTransfersWaiting };
            var ids = Enumerable.Range(0, cuts.Max() + 1)
                .Select(i => new Transaction { Hash = $"waiting-{i}", FromAddress = "a", ToAddress = "b" }).ToArray();
            foreach (var tx in ids)
            {
                foreach (var cut in cuts)
                    Assert.Equal(pool.Count() > cut, TransactionData.PoolHasMoreThan(pool, cut));
                pool.Insert(tx);
            }
            Assert.True(TransactionData.PoolHasMoreThan(pool, cuts.Max()));
            pool.Delete(ids[0].Id);
            Assert.False(TransactionData.PoolHasMoreThan(pool, cuts.Max()));
            pool.DeleteAll();
            Assert.False(TransactionData.PoolHasMoreThan(pool, 0));
        }

        [Theory]
        [InlineData("node")]
        [InlineData("validator")]
        public async Task AnAlreadyWaitingAnswer_KeepsOnlyThePlace_AndGivesItBackEvenBesideABlock(string hub)
        {
            await Start();
            const string ip = "172.29.4.6";
            var caller = Caller(ip);
            var payment = Payment(Funded(), 1M);
            TransactionData.GetPool().Insert(payment);
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                var answer = await Send(hub, caller, payment);
                Assert.Equal("AIMP", answer);
                var message = Globals.MessageLocks[ip];
                Assert.Equal((Places - 1, 0, 0), (message.TxSemaphore.CurrentCount, message.ConnectionCount, message.BufferCost));
                await Until(() => message.TxSemaphore.CurrentCount == Places, 2);
            }
            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
        }

        [Fact]
        public async Task AskingForAPaymentAlreadyWaiting_DoesNotCountTheOtherPayments()
        {
            await Start();
            var pool = TransactionData.GetPool();
            var payment = Payment(Funded(), 1M);
            Assert.Empty(pool.FindAll());
            Assert.Equal("ATMP", await Send("node", Caller("172.29.4.1"), payment));

            async Task<long> Answer(int peer)
            {
                var caller = Caller($"172.29.4.{peer}");
                var start = GC.GetAllocatedBytesForCurrentThread();
                var answer = Send("node", caller, payment);
                Assert.True(answer.IsCompletedSuccessfully);
                Assert.Equal("AIMP", await answer);
                return GC.GetAllocatedBytesForCurrentThread() - start;
            }

            await Answer(2);
            var one = await Answer(3);
            pool.InsertBulk(Enumerable.Range(1, Globals.MaxMempoolEntries - 1).Select(i =>
                new Transaction { Hash = $"waiting-{i}", FromAddress = "another", ToAddress = "recipient", Amount = 1M }));
            var many = await Answer(4);
            Assert.True(many < one + 256_000, $"One row allocated {one} bytes, many rows allocated {many} bytes.");
            Assert.Equal(Globals.MaxMempoolEntries, pool.Count());
        }

        [Theory]
        [InlineData("pushed to a validator")]
        [InlineData("pushed to a caster")]
        public async Task APeerPushingPaymentsAlreadyHere_StillGetsItsNewPaymentsIn(string way)
        {
            await Start();
            var known = Enumerable.Range(0, 500).Select(i => Payment(Funded(), 1M + i / 1000M)).ToArray();
            var fresh = Enumerable.Range(0, 50).Select(i => Payment(Funded(), 2M + i / 1000M)).ToArray();
            var pool = TransactionData.GetPool();
            pool.InsertBulk(known);
            const string ip = "172.29.4.7";
            var before = Globals.PeerRequestBytes;
            await Bring(way, ip, known[0]);
            var peer = Globals.MessageLocks[ip];
            var afterFirst = peer.TxSemaphore.CurrentCount;
            foreach (var payment in known.Skip(1).Concat(fresh))
                await Bring(way, ip, payment);

            await Until(() => peer.BufferCost == 0 && peer.TxSemaphore.CurrentCount == Places, 15);
            Assert.Equal(before, Globals.PeerRequestBytes);
            Assert.False(Globals.BannedIPs.ContainsKey(ip));
            Assert.Equal(fresh.Length, fresh.Count(tx => pool.Exists(x => x.Hash == tx.Hash)));
            Assert.Equal(Places - 1, afterFirst);
        }

        [Theory]
        [InlineData("node")]
        [InlineData("validator")]
        public async Task APeerPassingOnKnownAndNewPayments_HasEveryOneAnswered(string hub)
        {
            await Start();
            var known = Enumerable.Range(0, 500).Select(i => Payment(Funded(), 1M + i / 1000M)).ToArray();
            var fresh = Enumerable.Range(0, 50).Select(i => Payment(Funded(), 2M + i / 1000M)).ToArray();
            var pool = TransactionData.GetPool();
            pool.InsertBulk(known);
            const string ip = "172.29.4.5";
            var caller = Caller(ip);
            var all = known.Concat(fresh).Select(tx => Send(hub, caller, tx).WaitAsync(P2PClient.RelayAnswerLimit));
            var answers = await Task.WhenAll(all);
            Assert.All(answers.Take(known.Length), answer => Assert.Equal("AIMP", answer));
            Assert.All(answers.Skip(known.Length), answer => Assert.Equal("ATMP", answer));
            Assert.Equal(known.Length + fresh.Length, pool.Count());
            Assert.False(Globals.BannedIPs.ContainsKey(ip));
            Assert.Equal(0, Globals.MessageLocks[ip].BufferCost);
        }
    }
}
