using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task BookingsOnAVaultOfManyReplacedKeysWithASweepEach_GoThroughTheKeysOnceForTheBlock()
        {
            const int count = 90, keys = 1_000;
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight,
                Globals.VaultAccountingV3Height, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight,
                    Globals.VaultAccountingV3Height, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1, 1, 1, 1);
                var (uid, script) = await VaultOfKeys(1);
                await MineAndReport(Pay(script, 3_000_000_000));
                await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (script, 20_000L)).ToArray()));
                var requests = Enumerable.Range(0, count).Select(_ => Request(uid, 15_000, 10)).ToArray();
                var payments = BtcAttestStore.FreeCoinsOf(uid).Where(c => c.ValueSats == 20_000)
                    .Select(c => Spending(c, (Destination, 14_000L), (script, 5_000L))).ToArray();
                Assert.Equal(count, payments.Length);
                await MineAndReport(payments);
                var bookings = requests.Select((request, i) =>
                {
                    var txid = payments[i].GetHash().ToString();
                    var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
                    return BtcPaymentBooking.Create(request, uid, txid, _pool.Select(v => new BtcPaymentBooking.Attestation
                    {
                        ValidatorAddress = v.Address, Signature = SignatureService.CreateSignature(message, v.Key, v.Pub)
                    }));
                }).ToArray();
                var other = await VaultOfKeys(1);
                await MineAndReport(Pay(other.Script, 200_000_000));
                await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (other.Script, 20_000L)).ToArray()));
                // Under each replaced key a free coin too small to move alone, and a sweep fixed on another.
                ReplacedKeysSeed.Keys(new[] { uid }, keys, _pool.Select(v => v.Address).ToList(), Tip);
                ReplacedKeysSeed.FreeCoins(new[] { uid }, keys, 1_500);
                ReplacedKeysSeed.Sweeps(new[] { uid }, keys, Tip);

                // A request of another vault before each booking: the vault's figure is worked out again for every one of them.
                var height = Next(retry: false);
                var block = bookings.SelectMany(b => new[] { Request(other.Uid, 12_000, 10), b }).ToArray();
                Assert.False(VerifiedXCore.Services.BlockWithdrawalCap.Over(block, height));
                using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
                var expected = BtcWithdrawals.ReadSweepFeesAhead(uid, null, height, useTotals: false);
                Assert.True(expected > 0);
                Assert.Equal(expected, BtcWithdrawals.ReadSweepFeesAhead(uid, null, height));
                using (VaultFigureReads.Open())
                    foreach (var tx in block)
                    {
                        var (ok, why) = await Verify(tx, height);
                        Assert.True(ok, why);
                    }

                counts.Reset();
                var visited = BtcAttestStore.FreeCoinsVisitedForTests;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await Apply(height, block);
                watch.Stop();
                visited = BtcAttestStore.FreeCoinsVisitedForTests - visited;
                var (rows, transactions) = (counts.Documents(BtcAttestStore.KeyCoins), counts.Transactions);
                Console.WriteLine($"{count} bookings on a vault of {keys} replaced keys visited {visited} free coins, read {rows} rows of its keys' coins and began {transactions} transactions, {watch.ElapsedMilliseconds} ms");
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
                Assert.All(block.Where((_, i) => i % 2 == 0), r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, other.Uid).State));
                Assert.Equal(expected, BtcWithdrawals.ReadSweepFeesAhead(uid, null, height + 1, useTotals: false));
                Assert.Equal(expected, BtcWithdrawals.ReadSweepFeesAhead(uid, null, height + 1));
                Assert.InRange(visited, 0, 2 * keys);
                // The totals of the keys about once for the block, and for each figure only what was written since the one before.
                Assert.InRange(rows, 0, 2 * keys + 10 * count);
                Assert.InRange(transactions, 0, 3 * count);
            }
            finally
            {
                RestoreBudgetHeights(limits);
                (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight,
                    Globals.VaultAccountingV3Height, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
            }
        }
    }
}
