using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task PaymentAdded_KeptInTheSamePlaceAsAFreshRead(bool blockOnly, bool byHeight)
        {
            await Start();
            const string vault = "payment-order";
            var old = KeptPaymentsCache.MaxBytesForTests;
            try
            {
                if (blockOnly) KeptPaymentsCache.MaxBytesForTests = 0;
                using var counts = CountedAttestStore.Install();
                var db = BtcAttestStore.Db;
                var from = byHeight ? 1 : -10;
                void Save(int n, int seen) =>
                    BtcAttestStore.SavePayment(BookingPayment(vault, n, 12 - n, seen, (BookingAddress(n), 1_000)));
                Save(7, 5);
                Save(2, 9);
                var before = KeptPaymentsCache.PackedSeenSince(vault, from, Tip, db);
                Assert.Equal(2, before.PaymentCount);
                var reads = KeptPaymentsCache.StoreReadsForTests;
                Save(3, 5);
                Save(4, 3);
                Save(5, 9);
                Save(6, 0);
                var kept = KeptPaymentsCache.PackedSeenSince(vault, from, Tip, db);
                Assert.Equal(reads, KeptPaymentsCache.StoreReadsForTests);
                Assert.Equal(2, before.Payments.Count);
                KeptPaymentsCache.ForgetAll();
                var fresh = KeptPaymentsCache.PackedSeenSince(vault, from, Tip, db);
                Assert.Equal(fresh.Payments.Select(p => p.Id), kept.Payments.Select(p => p.Id));
                Assert.Equal(fresh.PaymentCount, kept.PaymentCount);
                Assert.Equal(fresh.Items, kept.Items);
                Assert.Equal(BtcAttestStore.PaymentsOfSeenSince(vault, from).Select(p => p.Id), kept.Payments.Select(p => p.Id));
            }
            finally { KeptPaymentsCache.MaxBytesForTests = old; }
        }

        [Theory]
        [InlineData(20)]
        [InlineData(201)]
        public async Task PaymentAdded_ReadOrderWhenTheWindowReachesZero(int length)
        {
            await Start();
            var vault = new string('v', length);
            void Add(int n) => BtcAttestStore.SavePayment(BookingPayment(vault, n, n, 10 - n, (BookingAddress(n), 1_000)));
            Add(4);
            Add(2);
            KeptPaymentsCache.PackedSeenSince(vault, -1, Tip, null);
            Add(3);
            var current = KeptPaymentsCache.PackedSeenSince(vault, 0, Tip + 1, null);
            Assert.Equal(BtcAttestStore.PaymentsOfSeenSince(vault, 0).Select(p => p.Id), current.Payments.Select(p => p.Id));
            var reads = KeptPaymentsCache.StoreReadsForTests;
            Add(1);
            current = KeptPaymentsCache.PackedSeenSince(vault, 0, Tip + 1, null);
            Assert.Equal(reads, KeptPaymentsCache.StoreReadsForTests);
            Assert.Equal(BtcAttestStore.PaymentsOfSeenSince(vault, 0).Select(p => p.Id), current.Payments.Select(p => p.Id));
        }

        [Fact]
        public async Task PaymentAdded_GrowthPastTheCacheLimitLeavesTheOtherVaultInPlace()
        {
            await Start();
            var old = KeptPaymentsCache.MaxBytesForTests;
            try
            {
                KeptPaymentsCache.ClearForTests();
                BtcAttestStore.SavePayment(BookingPayment("small", 1, 1, Tip, (BookingAddress(1), 1_000)));
                BtcAttestStore.SavePayment(BookingPayment("growing", 2, 1, Tip, (BookingAddress(2), 1_000)));
                var small = KeptPaymentsCache.PackedSeenSince("small", 0, Tip, null);
                var size = KeptPaymentsCache.SizeForTests;
                Assert.Equal(1, KeptPaymentsCache.PackedSeenSince("growing", 0, Tip, null).PaymentCount);
                KeptPaymentsCache.MaxBytesForTests = KeptPaymentsCache.SizeForTests.Bytes;
                var reads = KeptPaymentsCache.StoreReadsForTests;
                var wide = Enumerable.Range(1, 128).Select(i => (BookingAddress(i), 1_000L)).ToArray();
                BtcAttestStore.SavePayment(BookingPayment("growing", 3, 1, Tip, wide));
                Assert.Equal(size, KeptPaymentsCache.SizeForTests);
                Assert.Equal(2, KeptPaymentsCache.PackedSeenSince("growing", 0, Tip, null).PaymentCount);
                Assert.Same(small, KeptPaymentsCache.PackedSeenSince("small", 0, Tip + 1, null));
                Assert.Equal(reads, KeptPaymentsCache.StoreReadsForTests);
            }
            finally { KeptPaymentsCache.MaxBytesForTests = old; }
        }

        [Fact]
        public async Task PaymentAdded_GrowsIntoTheBlockAndThenPastBothLimits()
        {
            await Start();
            const string vault = "payment-growth";
            var old = KeptPaymentsCache.MaxBytesForTests;
            var block = KeptPaymentsCache.BlockMaxBytesForTests;
            try
            {
                KeptPaymentsCache.ClearForTests();
                void Add(int n) => BtcAttestStore.SavePayment(BookingPayment(vault, n, n, Tip, (BookingAddress(1), 1_000)));
                long Read() => KeptPaymentsCache.PackedSeenSince(vault, 0, Tip, null).PaymentCount;
                Add(1);
                Assert.Equal(1, Read());
                KeptPaymentsCache.MaxBytesForTests = KeptPaymentsCache.SizeForTests.Bytes;
                var reads = KeptPaymentsCache.StoreReadsForTests;
                Add(2);
                Assert.Equal((0L, 0), KeptPaymentsCache.SizeForTests);
                Assert.Equal(1, KeptPaymentsCache.BlockReadsForTests);
                Assert.Equal(2, Read());
                Assert.Equal(reads, KeptPaymentsCache.StoreReadsForTests);
                KeptPaymentsCache.BlockMaxBytesForTests = KeptPaymentsCache.BlockPeakBytesForTests;
                Add(3);
                Assert.Equal(0, KeptPaymentsCache.BlockReadsForTests);
                Assert.Equal(3, Read());
                Assert.Equal(reads + 1, KeptPaymentsCache.StoreReadsForTests);
                Assert.Equal(0, KeptPaymentsCache.BlockReadsForTests);
            }
            finally
            {
                KeptPaymentsCache.MaxBytesForTests = old;
                KeptPaymentsCache.BlockMaxBytesForTests = block;
            }
        }

        [Theory]
        [InlineData(8)]
        [InlineData(32)]
        public async Task PaymentAdded_OneWindowReadAcrossAReportBesideWidePayments(int count)
        {
            var prior = Globals.SignedPaymentSettlesHeight;
            try
            {
                await Start();
                Globals.SignedPaymentSettlesHeight = 1;
                const string vault = "report";
                using var write = StateWriteContext.WritingAt(Tip);
                var wide = Enumerable.Range(1, 128).Select(i => (BookingAddress(i + 100), 1_000L)).ToArray();
                for (int n = 1; n <= 6; n++)
                    BtcAttestStore.SavePayment(BookingPayment(vault, n, 1, Tip, wide));
                using var counts = CountedAttestStore.Install();
                var report = new BtcWithdrawals.ReportOpenRows(vault, null, Tip);
                for (int n = 1; n <= count; n++)
                {
                    var held = HeldForBooking(vault, $"hold-{n:D3}", BookingAddress(n), 51_000);
                    BtcAttestStore.SaveWithdrawal(held);
                    report.RowSaved(held, null);
                }
                var reads = KeptPaymentsCache.StoreReadsForTests;
                Assert.Empty(report.Awaited());
                for (int n = 1; n <= count; n++)
                {
                    var payment = BookingPayment(vault, 100 + n, 100 - n, Tip, (BookingAddress(n), 50_000));
                    BtcAttestStore.SavePayment(payment, null, new BtcAttestStore.PaymentWas(true, 0));
                    Assert.Equal(n, report.Awaited().Count);
                }
                Assert.Equal(reads + 1, KeptPaymentsCache.StoreReadsForTests);
                Assert.Equal(6, counts.Documents(BtcAttestStore.Payments));
                var current = report.Awaited().OrderBy(x => x.Key).ToArray();
                KeptPaymentsCache.ForgetAll();
                Assert.Equal(current, BtcWithdrawals.AwaitedPayments(vault, Tip, null).OrderBy(x => x.Key));
            }
            finally { Globals.SignedPaymentSettlesHeight = prior; }
        }
    }
}
