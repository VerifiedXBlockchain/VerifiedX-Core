using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public void NotedCoinsAndFreeCoinsGiveTheSameSweepsAsOneSortedList()
        {
            var random = new Random(712);
            var additions = new Random(1294);
            const long rate = BtcWithdrawals.SweepFeeRate;
            for (int i = 0; i < 250; i++)
            {
                long Value(Random source) => source.Next(3) == 0 ? 580 : source.Next(100, 50_000);
                var noted = Enumerable.Range(0, random.Next(201)).Select(_ => Value(random)).ToList();
                var other = Enumerable.Range(0, random.Next(151)).Select(_ => Value(random))
                    .Where(s => BtcCanonicalWithdrawal.WorthItsInput(s, rate)).ToList();
                var key = new VaultFixedRows.ByKey();
                foreach (var sats in noted) key.Add(false, sats);
                key.Finish();
                var expected = BtcCanonicalWithdrawal.MovableSweeps(noted.Concat(other), rate).ToArray();
                Assert.Equal(expected, key.Sweeps(other).ToArray());

                var free = new VaultFixedRows.ByKey();
                var coins = Enumerable.Range(0, additions.Next(201)).Select(_ => Value(additions))
                    .Where(s => BtcCanonicalWithdrawal.WorthItsInput(s, rate)).OrderByDescending(s => s).ToArray();
                foreach (var sats in coins) free.AppendSorted(sats);
                var together = BtcCanonicalWithdrawal.MovableSweeps(noted.Concat(other).Concat(coins), rate);
                Assert.Equal(together.ToArray(), free.Sweeps(other, key).ToArray());
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(64)]
        public async Task ASecondFeeReadUsesThePaymentsByKey(int free)
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var first = BtcAttestStore.ScriptRowForVault(uid)!;
            FixedOnOneCoinEach(uid, 117, false, "paid");
            SeedCoins(uid, first.ScriptHex, free, i => 601 + 187 * i, (c, _) => c.CreatedInHeight = 3_000, tag: "loose");
            ReplaceTheKey(uid);
            long Fees(bool summed) => BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1, useTotals: summed);
            void Check(int withoutNotes)
            {
                var each = Fees(false);
                Assert.True(each > 0);
                Assert.Equal(each, Fees(true));
                var opened = 0;
                VaultFixedRows.OpenedForTests = () => opened++;
                try { Assert.Equal(each, Fees(true)); }
                finally { VaultFixedRows.OpenedForTests = null; }
                Assert.Equal(withoutNotes, opened);
            }
            Check(0);
            FixedOnOneCoinEach(uid, 2, false, "late", noted: false);
            Check(2);
            var row = BtcAttestStore.Withdrawal("paid0|" + uid)!;
            row.State = VaultWithdrawalState.Waiting;
            BtcAttestStore.SaveWithdrawal(row);
            Check(2);
        }

        [Fact]
        public async Task ANewPaymentSharingAnInputOnlyOpensThePaymentsTiedToIt()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            FixedOnOneCoinEach(uid, 117, false, "paid");
            VaultWithdrawalRow Paid(int i) => BtcAttestStore.Withdrawal($"paid{i}|{uid}")!;
            // The new payment shares the first coin. Another payment holds that coin and a second one.
            var both = Paid(0);
            (both.Ref, both.RequestHash) = ($"both|{uid}", "both");
            both.Pins[0].Inputs.Add(Paid(1).Pins[0].Inputs[0]);
            both.CoinSats!.Add(6_400);
            both.CoinHeights!.Add(3_000);
            BtcAttestStore.SaveWithdrawal(both);
            var late = Paid(0);
            (late.Ref, late.RequestHash) = ($"late|{uid}", "late");
            (late.CoinSats, late.CoinHeights, late.CoinsKeyScriptHex) = (null, null, null);
            BtcAttestStore.SaveWithdrawal(late);
            ReplaceTheKey(uid);
            long Fees(bool summed) => BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1, useTotals: summed);
            var expected = Fees(false);
            Assert.True(expected > 0);
            Assert.Equal(expected, Fees(true));
            var opened = 0;
            VaultFixedRows.OpenedForTests = () => opened++;
            try { Assert.Equal(expected, Fees(true)); }
            finally { VaultFixedRows.OpenedForTests = null; }
            Assert.Equal(4, opened);
        }

        [Fact]
        public async Task AWriteBesideARollbackCanStillBeKept()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            FixedOnOneCoinEach(uid, 2, false, "paid");
            var before = KeptFixedRows.Of(uid);
            var row = BtcAttestStore.Withdrawal("paid0|" + uid)!;
            row.Pins[0].FeeRate = 31;
            FixedFigures.FailBetweenForTests = KeptFixedRows.RolledBack;
            try { BtcAttestStore.SaveWithdrawal(row); }
            finally { FixedFigures.FailBetweenForTests = null; }
            var after = KeptFixedRows.Of(uid);
            Assert.NotSame(before, after);
            Assert.Equal(31, after.Find(row.Ref)!.Pays);
            Assert.Same(after, KeptFixedRows.Of(uid));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AReaderKeepsTheFixedRowsUntilTheirMarkChanges(bool fixedNow)
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            FixedOnOneCoinEach(uid, 4, false, "first");
            var before = KeptFixedRows.Of(uid);
            var row = fixedNow ? BtcAttestStore.Withdrawal("first0|" + uid)! :
                new VaultWithdrawalRow { Ref = "wait|" + uid, SmartContractUID = uid, State = VaultWithdrawalState.Waiting };
            if (fixedNow) row.Pins[0].FeeRate = 31;
            VaultFixedRows? during = null;
            var reads = KeptFixedRows.StoreReadsForTests;
            FixedFigures.FailBetweenForTests = () =>
            {
                var reader = new Thread(() => during = KeptFixedRows.Of(uid));
                reader.Start();
                Assert.True(reader.Join(TimeSpan.FromSeconds(10)));
            };
            try { BtcAttestStore.SaveWithdrawal(row); }
            finally { FixedFigures.FailBetweenForTests = null; }
            Assert.Same(before, during);
            var after = KeptFixedRows.Of(uid);
            if (fixedNow)
            {
                Assert.Equal(31, after.Find(row.Ref)!.Pays);
                Assert.NotEqual(31, before.Find(row.Ref)!.Pays);
            }
            else Assert.Same(before, after);
            Assert.Equal(reads, KeptFixedRows.StoreReadsForTests);
        }
    }
}
