using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class RefusedTransactionPlacesTests
    {
        private static Transaction Delivered(Transaction tx) =>
            JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;

        [Theory]
        [InlineData("node", false, false)]
        [InlineData("node", false, true)]
        [InlineData("node", true, false)]
        [InlineData("node", true, true)]
        [InlineData("validator", false, false)]
        [InlineData("validator", false, true)]
        [InlineData("validator", true, false)]
        [InlineData("validator", true, true)]
        public async Task AWaitingCopy_RecognisesThePaymentAlreadyTaken_WhenItsSenderLeaves(string hub, bool block, bool poolStartedEmpty)
        {
            await Start();
            var tx = Payment(Funded(), 0.123M);
            if (!poolStartedEmpty) Assert.True(await TransactionData.AddToPool(Payment(Funded(), 0.456M)));
            using var left = new CancellationTokenSource();
            await WithAllTurns(async _ =>
            {
                if (block) await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
                try
                {
                    var waiting = Send(hub, Caller("172.29.6.1", left.Token), Delivered(tx));
                    await Until(() => PeerTransactionTurns.Waiting > 0, 2);
                    Assert.True(await TransactionData.AddToPool(Delivered(tx)));
                    left.Cancel();
                    var reply = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(TransactionData.GetPool().Exists(row => row.Hash == tx.Hash));
                    Assert.Equal("ATMP", reply);
                }
                finally
                {
                    left.Cancel();
                    if (block) BlockValidatorService.ValidateBlockSemaphore.Release();
                }
            });
        }

        [Fact]
        public async Task PaymentsTakenFromTwoValidators_StayWhenTheThirdStopsForwarding()
        {
            await Start();
            var payments = Enumerable.Range(0, 60).Select(i => Payment(Funded(), 0.123001M + i / 10_000_000M)).ToArray();
            var first = Caller("172.29.6.2");
            var second = Caller("172.29.6.3");
            using var left = new CancellationTokenSource();
            var third = Caller("172.29.6.4", left.Token);
            var forward = Array.Empty<Task<string>>();
            var copies = Array.Empty<Task<string>>();
            var locked = false;
            try
            {
                // Queue in opposite orders so the first payment has a copy still waiting.
                await WithAllTurns(async _ =>
                {
                    await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
                    locked = true;
                    forward = payments.Take(2 * Places).Select((tx, i) =>
                        Send("validator", i < Places ? first : second, Delivered(tx))).ToArray();
                    copies = payments.Take(Places).Reverse().Select(tx => Send("validator", third, Delivered(tx))).ToArray();
                    await Until(() => PeerTransactionTurns.Waiting == 3 * Places, 2);
                });
                Assert.Equal("ATMP", await forward[0].WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.False(copies[^1].IsCompleted);
                left.Cancel();
                await Task.WhenAll(copies).WaitAsync(TimeSpan.FromSeconds(10));
                var taken = payments[0].Hash;
                Assert.True(TransactionData.GetPool().Exists(row => row.Hash == taken));
            }
            finally
            {
                left.Cancel();
                if (locked) BlockValidatorService.ValidateBlockSemaphore.Release();
                await Task.WhenAll(forward.Concat(copies)).WaitAsync(TimeSpan.FromSeconds(20));
            }

            await Task.WhenAll(payments.Skip(2 * Places).Select(tx => Send("validator", first, Delivered(tx))));
            Assert.All(payments, tx => Assert.True(TransactionData.GetPool().Exists(row => row.Hash == tx.Hash)));
        }

        [Theory]
        [InlineData("node")]
        [InlineData("validator")]
        public async Task ACopyJudgedAfterThePaymentWasMined_StillRemovesItsWaitingRow(string hub)
        {
            await Start();
            var payment = Payment(Funded(), 0.123M);
            var pool = TransactionData.GetPool();
            TransactionData.BeforeReceivedComparedForTests = () =>
            {
                TransactionData.BeforeReceivedComparedForTests = null;
                pool.Insert(Delivered(payment));
                Globals.MemBlocks[payment.Hash] = Globals.LastBlock.Height;
            };
            try
            {
                Assert.Equal("TFVP", await Send(hub, Caller("172.29.6.5"), Delivered(payment)));
                Assert.True(Globals.MemBlocks.ContainsKey(payment.Hash));
                Assert.False(pool.Exists(row => row.Hash == payment.Hash));
            }
            finally
            {
                TransactionData.BeforeReceivedComparedForTests = null;
                Globals.MemBlocks.TryRemove(payment.Hash, out _);
            }
        }
    }
}
