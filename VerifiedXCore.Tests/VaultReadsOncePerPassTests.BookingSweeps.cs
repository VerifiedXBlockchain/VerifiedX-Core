using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public Task OneHundredBookingsAfterAMove_ReadAndGroupTheFreeCoinsOnce() =>
            BookingsAfterAMove(100, 0, false);

        [Theory]
        [InlineData(1, false)]
        [InlineData(200, false)]
        [InlineData(0, true)]
        public Task BookingsBetweenRequests_WithPaymentsOrASweepFixed_WalkTheFreeCoinsOnce(int fixedPayments, bool sweep) =>
            BookingsAfterAMove(90, fixedPayments, sweep);

        private async Task BookingsAfterAMove(int count, int fixedPayments, bool sweep)
        {
            const int free = 25_000;
            var interleaved = fixedPayments != 0 || sweep;
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight,
                Globals.VaultAccountingV3Height, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight,
                    Globals.VaultAccountingV3Height, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1, 1, 1, 1);
                var vault = await VaultOfKeys(sweep ? 2 : 1);
                var uid = vault.Uid;
                await MineAndReport(Pay(vault.Script, interleaved ? 3_000_000_000 : 200_000_000));
                await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (vault.Script, 20_000L)).ToArray()));
                var requests = Enumerable.Range(0, count).Select(_ => Request(uid, 15_000, 10)).ToArray();
                var payments = BtcAttestStore.FreeCoinsOf(uid).Where(c => c.ValueSats == 20_000)
                    .Select(c => Spending(c, (Destination, 14_000L), (vault.Script, 5_000L))).ToArray();
                Assert.Equal(count, payments.Length);
                await MineAndReport(payments);
                var bookings = requests.Select((request, i) =>
                {
                    var txid = payments[i].GetHash().ToString();
                    var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
                    return BtcPaymentBooking.Create(request, uid, txid, _pool.Select(v => new BtcPaymentBooking.Attestation
                    {
                        ValidatorAddress = v.Address,
                        Signature = SignatureService.CreateSignature(message, v.Key, v.Pub)
                    }));
                }).ToArray();
                var other = BtcAttestStore.ScriptRowForVault((await CreateVault(Tip + 1, keyHolders: Signers)).Uid)!;
                var move = VBTCService.BuildS3CVaultMoveTx(uid, Minter.Address, _pool.Select(p => p.Address));
                move.Signature = SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
                await ValidThenApply(Tip + 1, move);
                var key = BtcAttestStore.ScriptRowForVault(uid)!;
                Assert.Equal(Tip, key.RekeyDueSinceVfxHeight);
                Assert.Equal(Tip, key.MoveRequestedAtVfxHeight);
                if (sweep)
                {
                    var first = BtcAttestStore.FirstScriptRowForVault(uid)!;
                    await MineAndReport(Pay(NBitcoin.Script.FromHex(first.ScriptHex), 50_000));
                }
                var second = interleaved ? await VaultOfKeys(1) : default;
                if (interleaved)
                {
                    await MineAndReport(Pay(second.Script, 200_000_000));
                    await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (second.Script, 20_000L)).ToArray()));
                }
                if (fixedPayments > 0)
                {
                    BtcAttest19_EscapeTests.SeedCoins(uid, key.ScriptHex, fixedPayments, _ => 120_000,
                        (coin, _) => coin.CreatedInHeight = 1, tag: "held");
                    var priorRequests = Enumerable.Range(0, fixedPayments).Select(_ => Request(uid, 100_000, 10)).ToArray();
                    foreach (var batch in priorRequests.Chunk(25)) await ValidThenApply(Tip + 1, batch);
                    Assert.All(priorRequests, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, uid).State));
                }
                if (sweep) Assert.Contains(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned), r => r.IsSweep);
                BtcAttest19_EscapeTests.SeedCoins(uid, key.ScriptHex, free - count - 1, i => 5_000 + i % 100,
                    (coin, _) => coin.CreatedInHeight = 1, tag: "old");
                Assert.Equal(free, BtcAttestStore.FreeCoinsOf(uid).Count);
                var height = Next(retry: false);
                var block = interleaved ? bookings.SelectMany(b => new[] { Request(second.Uid, 12_000, 10), b }).ToArray() : bookings;
                Assert.False(VerifiedXCore.Services.BlockWithdrawalCap.Over(block, height));
                var expected = BtcWithdrawals.ReadSweepFeesAhead(uid, null, height, useTotals: false);
                Assert.True(expected > 0);
                using (VaultFigureReads.Open())
                    foreach (var tx in block)
                    {
                        var (ok, why) = await Verify(tx, height);
                        Assert.True(ok, why);
                    }

                // Reopen cold. Another vault's request or an unrelated key save makes each booking price the groups again.
                var store = BridgeStoreReads.OpenAttestation();
                var checks = 0;
                BtcPaymentBooking.BeforeApplyCheckForTests = () =>
                {
                    if (checks++ != 0 && !interleaved) BtcAttestStore.SaveScript(other);
                };
                var before = BtcCanonicalWithdrawal.SweepWalksForTests;
                var visited = BtcAttestStore.FreeCoinsVisitedForTests;
                var reads = await store.DuringAsync(() => Apply(height, block));
                Assert.Equal(count, checks);
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
                if (interleaved)
                    Assert.All(block.Where((_, i) => i % 2 == 0), r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, second.Uid).State));
                Assert.Equal(free, BtcAttestStore.FreeCoinsVisitedForTests - visited);
                var ranges = reads.Where(r => r.Collection == BtcAttestStore.Coins && r.Mode.Contains(BtcAttestStore.FreeCoinsLargestIndexName));
                if (!interleaved) Assert.Equal(free, ranges.Sum(r => r.Records));
                Assert.Equal(1, BtcCanonicalWithdrawal.SweepWalksForTests - before);
                Assert.Equal(expected, BtcWithdrawals.SweepFeesAhead(uid, null, height));
            }
            finally
            {
                BtcPaymentBooking.BeforeApplyCheckForTests = null;
                RestoreBudgetHeights(limits);
                (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight,
                    Globals.VaultAccountingV3Height, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
            }
        }
    }
}
