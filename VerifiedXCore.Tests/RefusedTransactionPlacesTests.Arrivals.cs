using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class RefusedTransactionPlacesTests
    {
        // Count runs after staging has checked the producer's signature.
        private static Block NextFrom(string signer) => new()
        {
            Validator = signer, Height = Globals.LastBlock.Height + 1, PrevHash = Globals.LastBlock.Hash, Hash = Guid.NewGuid().ToString("N")
        };

        [Fact]
        public async Task AProducerHasOneArrivalAcrossRelays_AndGetsItBackWhenABlockIsStored()
        {
            await Start();
            var signer = NewKey();
            using (var first = StagedBlockArrival.Count(NextFrom(signer.Address), AddressOf(0), Environment.TickCount64))
            {
                Assert.NotNull(first);
                using var second = StagedBlockArrival.Count(NextFrom(signer.Address), AddressOf(1), Environment.TickCount64);
                Assert.Null(second);
                Assert.False((await InPeerBlock(signer, Payment(Funded(), 1_000M))).Taken);
            }
            using var retry = StagedBlockArrival.Count(NextFrom(signer.Address), AddressOf(2), Environment.TickCount64);
            Assert.Null(retry);
            var (taken, why) = await InPeerBlock(signer, Payment(Funded(), 1M));
            Assert.True(taken, why);
            using var again = StagedBlockArrival.Count(NextFrom(signer.Address), AddressOf(3), Environment.TickCount64);
            Assert.NotNull(again);
        }

        [Fact]
        public async Task OnlyARetryByThatProducerGivesUpPriorityAtTheLock()
        {
            await Start();
            var signer = NewKey();
            var other = NewKey();
            using (var first = StagedBlockArrival.Count(NextFrom(signer.Address), AddressOf(0), Environment.TickCount64))
            {
                Assert.NotNull(first);
                Assert.False((await InPeerBlock(signer, Payment(Funded(), 1_000M))).Taken);
            }

            bool? counted = null, arriving = null;
            try
            {
                BlockValidatorService.BlockLockTakenForTests = () =>
                {
                    counted = BlockValidatorService.BlockUnderWay;
                    using var next = StagedBlockArrival.Count(NextFrom(other.Address), AddressOf(1), Environment.TickCount64);
                    arriving = BlockValidatorService.BlockUnderWay;
                };
                var (taken, why) = await InPeerBlock(signer, Payment(Funded(), 1M));
                Assert.True(taken, why);
                Assert.False(counted);
                Assert.True(arriving);

                BlockValidatorService.BlockLockTakenForTests = () => counted = BlockValidatorService.BlockUnderWay;
                Assert.True((await InPeerBlock(signer, Payment(Funded(), 1M))).Taken);
                Assert.True(counted);
            }
            finally { BlockValidatorService.BlockLockTakenForTests = null; }

            Assert.True(await WhileABlockIsUnderWay(() => Task.FromResult(BlockValidatorService.BlockUnderWay)));
        }

        [Fact]
        public async Task AnEarlierArrivalEndingAfterTheNextOneDoesNotBlockItsProducer()
        {
            await Start();
            var producer = NewKey();
            using var first = StagedBlockArrival.Count(NextFrom(producer.Address), AddressOf(0), Environment.TickCount64);
            Assert.NotNull(first);
            var (taken, why) = await InPeerBlock(producer, Payment(Funded(), 1M));
            Assert.True(taken, why);
            using var next = StagedBlockArrival.Count(NextFrom(producer.Address), AddressOf(1), Environment.TickCount64);
            Assert.NotNull(next);
            first!.Dispose();
            Assert.True(BlockValidatorService.BlockUnderWay);
            using var other = StagedBlockArrival.Count(NextFrom(producer.Address), AddressOf(2), Environment.TickCount64);
            Assert.Null(other);
        }

        [Fact]
        public void OnlyABoundedNumberOfProducersAreRememberedAcrossHeights()
        {
            var tip = Globals.LastBlock;
            var count = BlockStaging.MaxStagedBlocks;
            try
            {
                Globals.LastBlock = new Block { Height = 600_000, Hash = "first" };
                using var pending = StagedBlockArrival.Count(NextFrom("pending"), AddressOf(1), Environment.TickCount64 - 500);
                Assert.NotNull(pending);
                for (var i = 0; i < count + 10; i++)
                {
                    if (i == count / 2) Globals.LastBlock = new Block { Height = 600_001, Hash = "second" };
                    using var one = StagedBlockArrival.Count(NextFrom($"signer-{i}"), AddressOf(2), Environment.TickCount64);
                    Assert.NotNull(one);
                }
                Assert.Equal(count, StagedBlockArrival.RememberedForTests);
                using var other = StagedBlockArrival.Count(NextFrom("pending"), AddressOf(3), Environment.TickCount64);
                Assert.NotNull(other); // its producer was the first to open an allowance
                Assert.Equal(count, StagedBlockArrival.RememberedForTests);
            }
            finally
            {
                Globals.LastBlock = tip;
                StagedBlockArrival.Taken(NextFrom("pending"));
                for (var i = 0; i < count + 10; i++) StagedBlockArrival.Taken(NextFrom($"signer-{i}"));
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task OtherPaymentsKeepTheirTurnsAfterAProducerMissesABlock(int producers)
        {
            await Start();
            var peers = Enumerable.Range(0, 16).Select(i => Caller(AddressOf(i))).ToArray();
            var payments = Enumerable.Range(0, peers.Length * Places).Select(_ => Payment(Funded(), 1M)).ToArray();
            foreach (var signer in Signers.Take(producers))
            {
                using var arrival = StagedBlockArrival.Count(NextFrom(signer.Address), AddressOf(20), Environment.TickCount64);
                Assert.NotNull(arrival);
                Assert.False((await InPeerBlock(signer, Payment(Funded(), 1_000M))).Taken);
            }

            using var first = StagedBlockArrival.Count(NextFrom(Signers[0].Address), AddressOf(21), Environment.TickCount64);
            using var second = producers == 1 ? null : StagedBlockArrival.Count(NextFrom(Signers[1].Address), AddressOf(22), Environment.TickCount64);
            Assert.False(BlockValidatorService.BlockUnderWay);
            var producer = NewKey();
            var next = Payment(Funded(), 2M);
            var watch = Stopwatch.StartNew();
            var sent = Task.WhenAll(payments.Select((tx, i) => Task.Run(() => Send("node", peers[i % peers.Length], tx))));
            try
            {
                using var arrival = StagedBlockArrival.Count(NextFrom(producer.Address), AddressOf(23), Environment.TickCount64);
                Assert.NotNull(arrival);
                Assert.True(BlockValidatorService.BlockUnderWay);
                var (taken, why) = await InPeerBlock(producer, next);
                Assert.True(taken, why);
            }
            finally { await sent; }
            Assert.False(BlockValidatorService.BlockUnderWay);
            Assert.All(await sent, answer => Assert.Equal("ATMP", answer));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"answered after {watch.Elapsed}");
            var pool = TransactionData.GetPool();
            Assert.All(payments, tx => Assert.True(pool.Exists(t => t.Hash == tx.Hash)));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PaymentsReachThePoolWhileCopiesKeepArriving(bool sameHash)
        {
            await Start();
            var peers = Enumerable.Range(0, 16).Select(i => Caller(AddressOf(i))).ToArray();
            var payments = Enumerable.Range(0, peers.Length * Places).Select(_ => Payment(Funded(), 1M)).ToArray();
            var pool = TransactionData.GetPool();
            var first = NextFrom(NewKey().Address);
            var watch = Stopwatch.StartNew();
            using (var arrival = StagedBlockArrival.Count(first, AddressOf(20), Environment.TickCount64))
                Assert.NotNull(arrival);

            Block Copy()
            {
                var next = NextFrom(first.Validator);
                if (sameHash) next.Hash = first.Hash;
                return next;
            }

            using var second = StagedBlockArrival.Count(Copy(), AddressOf(21), Environment.TickCount64);
            Assert.Equal(sameHash, second != null);
            var sent = Task.WhenAll(payments.Select((tx, i) => Task.Run(() => Send("node", peers[i % peers.Length], tx))));
            var open = second;
            try
            {
                // Overlap arrivals. A gap between copies must not be what lets a payment in.
                for (int i = 0; i < 350 && pool.Count() < payments.Length; i++)
                {
                    await Task.Delay(100);
                    var prior = open;
                    open = StagedBlockArrival.Count(Copy(), AddressOf(22 + i % 2), Environment.TickCount64);
                    prior?.Dispose();
                }
                Console.WriteLine($"Pool after {watch.ElapsedMilliseconds} ms, same hash {sameHash}, {pool.Count()} payments.");
                Assert.Equal(payments.Length, pool.Count());
            }
            finally
            {
                open?.Dispose();
                StagedBlockArrival.Taken(first);
                await sent.WaitAsync(TimeSpan.FromSeconds(15));
            }
            Assert.All(await sent, a => Assert.Equal("ATMP", a));
            Assert.All(payments, tx => Assert.True(pool.Exists(t => t.Hash == tx.Hash)));
        }
    }
}
