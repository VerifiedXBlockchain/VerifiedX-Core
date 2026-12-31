using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VbtcStoreIndexTests
    {
        private static ReserveTransactions Waiting(string hash, string sender = "reserve", string contract = "vault") => new()
        {
            Id = Guid.NewGuid(), Hash = hash, FromAddress = sender, TransactionType = TransactionType.VBTC_V2_TRANSFER,
            ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            Data = "{\"Amount\":1.25,\"ContractUID\":\"" + contract + "\"}"
        };

        private static decimal Arriving(string sender = "reserve", string contract = "vault", string? except = null)
        {
            using var scope = VaultFigureReads.Open(admission: true);
            return ReserveTransactions.GetPendingVBTCTransferTotal(sender, contract, except);
        }

        [Fact]
        public async Task ReceivedTransfers_ShareOneReadOfTheWaitingRows()
        {
            const int count = 5_000;
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.Insert(Enumerable.Range(0, count).Select(i => Waiting("h" + i, contract: i % 2 == 0 ? "vault" : "other")));

            var start = TextReads.AskedForTests;
            using var together = new ManualResetEventSlim();
            Task Read(string contract, int offset) => Task.Run(() =>
            {
                Assert.True(together.Wait(TimeSpan.FromSeconds(30)));
                for (var i = offset; i < 100; i += 2)
                {
                    Assert.Equal(1.25m * (count / 2 - 1), Arriving(contract: contract, except: "h" + i));
                    Assert.Equal(1.25m * (count / 2), Arriving(contract: contract, except: "elsewhere"));
                    Assert.Equal(count, TextReads.AskedForTests - start);
                }
            });
            var first = Read("vault", 0);
            var second = Read("other", 1);
            together.Set();
            await Task.WhenAll(first, second);
            Assert.Equal(count, TextReads.AskedForTests - start);
        }

        [Fact]
        public async Task ReceivedTransfers_FollowStatusChangesAndRollbackAcrossReaders()
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            var store = DbContext.DB_Reserve;
            var payments = Enumerable.Range(0, 4).Select(i => Waiting($"p{i}")).ToList();
            async Task Compare()
            {
                var expected = ReserveTransactions.GetPendingVBTCTransferTotal("reserve", "vault");
                Assert.Equal(expected, Arriving());
                Assert.Equal(expected, await Task.Run(() => Arriving()));
                Assert.Equal(0, Arriving(contract: "Vault"));
            }

            await Compare();
            rows.Insert(payments);
            await Compare();
            foreach (var (row, status) in payments.Zip(new[] { ReserveTransactionStatus.CalledBack, ReserveTransactionStatus.Recovered, ReserveTransactionStatus.Confirmed }))
            {
                row.ReserveTransactionStatus = status;
                Assert.True(rows.Update(row));
                await Compare();
            }

            Assert.True(store.BeginTrans());
            try
            {
                rows.Insert(Waiting("rolled back"));
                Assert.Equal(2.5m, Arriving());
            }
            finally { Assert.True(store.Rollback()); }
            await Compare();
            Assert.Equal(1.25m, Arriving());
        }

        [Fact]
        public async Task AnUncommittedWriteOutsideApply_NeitherSharesNorReplacesTheAnswer()
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.Insert(Waiting("first"));
            Assert.Equal(1.25m, Arriving());

            using var written = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            var writer = Task.Run(() =>
            {
                var store = DbContext.DB_Reserve;
                Assert.True(store.BeginTrans());
                try
                {
                    rows.Insert(Waiting("second"));
                    Assert.Equal(2.5m, Arriving());
                    written.Set();
                    Assert.True(finish.Wait(TimeSpan.FromSeconds(20)));
                }
                finally { Assert.True(store.Rollback()); }
            });
            try
            {
                Assert.True(written.Wait(TimeSpan.FromSeconds(10)));
                var before = TextReads.AskedForTests;
                Assert.Equal(1.25m, Arriving());
                Assert.Equal(1.25m, Arriving());
                Assert.Equal(2, TextReads.AskedForTests - before);
            }
            finally
            {
                finish.Set();
                await writer;
            }
            var after = TextReads.AskedForTests;
            Assert.Equal(1.25m, Arriving());
            Assert.Equal(1.25m, Arriving());
            Assert.Equal(1, TextReads.AskedForTests - after);
        }

        [Theory]
        [InlineData(20_000, true)]
        [InlineData(5_000, false)]
        public async Task ABlocksWrites_OnlyTheArrivalsMayUseTheEarlierTotal(int waiting, bool alreadyRead)
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.Insert(Enumerable.Range(0, waiting).Select(i => Waiting("h" + i)));
            var start = TextReads.AskedForTests;
            if (alreadyRead) Assert.Equal(1.25m * waiting, Arriving());
            var seen = waiting + (alreadyRead ? 0 : 1);
            using (ReserveTransactions.ForABlocksWrites())
            {
                for (int i = 0; i < 100; i++)
                {
                    rows.Insert(Waiting("added" + i));
                    Assert.Equal(1.25m * seen, await Task.Run(() => Arriving()));
                }
                Assert.Equal(seen, TextReads.AskedForTests - start);
                using (new ReserveTransactions.BlockReads())
                    Assert.Equal(1.25m * (waiting + 100), Arriving());
                using (VaultFigureReads.Open()) // a proposal
                    Assert.Equal(1.25m * (waiting + 100), Arriving());
                Assert.Equal(1.25m * seen, Arriving());
            }
            var after = TextReads.AskedForTests;
            Assert.Equal(1.25m * (waiting + 100), Arriving());
            Assert.Equal(1.25m * (waiting + 99), Arriving(except: "added1"));
            Assert.Equal(waiting + 100, TextReads.AskedForTests - after);
        }

        [Fact]
        public async Task AReadOfAnotherSender_NeverWaitsForTheFirstOne()
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.Insert(new[] { Waiting("one"), Waiting("two", "other") });
            using var reading = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var prior = StoreRoom.OpenForTests;
            int queries = 0;
            StoreRoom.OpenForTests = name =>
            {
                if (name == DbContext.RSRV_RESERVE_TRANSACTIONS && Interlocked.Increment(ref queries) == 1)
                {
                    reading.Set();
                    resume.Wait(TimeSpan.FromSeconds(15));
                }
            };
            Task<decimal> Ask(string sender) => Task.Run(() =>
            {
                using var room = StoreRoom.ForARequest(sender);
                return Arriving(sender);
            });
            var first = Ask("reserve");
            try
            {
                Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
                var same = Ask("reserve");
                var other = Ask("other");
                Assert.Equal(1.25m, await other.WaitAsync(TimeSpan.FromSeconds(8)));
                Assert.False(first.IsCompleted);
                resume.Set();
                Assert.Equal(1.25m, await same);
                Assert.Equal(2, queries);
            }
            finally
            {
                resume.Set();
                StoreRoom.OpenForTests = prior;
                Assert.Equal(1.25m, await first);
            }
        }

        [Fact]
        public void AnIncompleteReadOfWaitingTransfers_IsNotKept()
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            var incomplete = Waiting("incomplete");
            incomplete.Data = "{";
            rows.Insert(new[] { Waiting("one"), incomplete });
            var start = TextReads.AskedForTests;
            Assert.Equal(1.25m, Arriving());
            Assert.Equal(1.25m, Arriving());
            Assert.Equal(4, TextReads.AskedForTests - start);
        }
    }
}
