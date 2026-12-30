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
        public async Task OneHundredBookingsAfterAMove_ReadAndGroupTheFreeCoinsOnce()
        {
            const int count = 100, free = 25_000;
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight,
                Globals.VaultAccountingV3Height, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight,
                    Globals.VaultAccountingV3Height, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1, 1, 1, 1);
                var vault = await VaultOfKeys(1);
                var uid = vault.Uid;
                await MineAndReport(Pay(vault.Script, 200_000_000));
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
                BtcAttest19_EscapeTests.SeedCoins(uid, key.ScriptHex, free - count - 1, i => 5_000 + i % 100,
                    (coin, _) => coin.CreatedInHeight = 1, tag: "old");
                Assert.Equal(free, BtcAttestStore.FreeCoinsOf(uid).Count);
                var height = Next(retry: false);
                var expected = BtcWithdrawals.ReadSweepFeesAhead(uid, null, height, useTotals: false);
                Assert.True(expected > 0);
                using (VaultFigureReads.Open())
                    foreach (var booking in bookings)
                    {
                        var (ok, why) = await Verify(booking, height);
                        Assert.True(ok, why);
                    }

                // Reopen cold. An unrelated key save between bookings makes the block price the groups again.
                var store = BridgeStoreReads.OpenAttestation();
                var checks = 0;
                BtcPaymentBooking.BeforeApplyCheckForTests = () =>
                {
                    if (checks++ != 0) BtcAttestStore.SaveScript(other);
                };
                var before = BtcCanonicalWithdrawal.SweepWalksForTests;
                var reads = await store.DuringAsync(() => Apply(height, bookings));
                Assert.Equal(count, checks);
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
                var ranges = reads.Where(r => r.Collection == BtcAttestStore.Coins && r.Mode.Contains(BtcAttestStore.FreeCoinsLargestIndexName));
                Assert.Equal(free, ranges.Sum(r => r.Records));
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
