using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task StrandedLocks_OneSweepForOneHundredChecks_AndFreshAfterAChange(bool sameValue)
        {
            await Start();
            var prior = (Globals.RetiredKeyHealthHeight, Globals.CoinBacksHeight, Globals.SweepAndStepAgreeHeight);
            try
            {
                (Globals.RetiredKeyHealthHeight, Globals.CoinBacksHeight, Globals.SweepAndStepAgreeHeight) = (1, 2, 3);
                using var write = StateWriteContext.WritingAt(Tip);
                const string uid = "retired-lock";
                var key = new VaultDepositScriptRow
                {
                    SmartContractUID = uid, ScriptHex = OutputKey(1), Generation = 1,
                    RetiredAtVfxHeight = 5, StrandedSinceVfxHeight = 7
                };
                BtcAttestStore.SaveScript(key);
                BtcAttest19_EscapeTests.SeedCoins(uid, key.ScriptHex, 4_000, i => sameValue ? 576 : 576 + i,
                    (c, i) => { if (i % 2 == 0) c.Status = VaultCoinStatus.Pinned; });
                // Half appear on both old walks. Reopen to rebuild from raw rows.
                using var counts = CountedAttestStore.Install();
                using var scope = VaultFigureReads.Open();
                var timer = Stopwatch.StartNew();
                var answer = BtcVaultKeys.StrandedLockRefusal(uid, Tip);
                Assert.Equal(sameValue, answer == null);
                var reads = counts.Documents(BtcAttestStore.HeldByKey);
                Assert.Equal(sameValue ? 1 : BtcCanonicalWithdrawal.MaxInputs, reads);
                for (int i = 1; i < 100; i++) Assert.Equal(answer, BtcVaultKeys.StrandedLockRefusal(uid, Tip));
                Console.WriteLine($"100 lock checks of 4000 coins, equal {sameValue}, {reads} rows, {timer.ElapsedMilliseconds} ms");
                Assert.Equal(reads, counts.Documents(BtcAttestStore.HeldByKey));
                Assert.Equal(0, counts.Queries(BtcAttestStore.Coins));
                Assert.Equal(0, counts.OverlappingQueries);
                Assert.NotNull(BtcVaultKeys.StrandedLockRefusal(uid, 2));
                Assert.Equal(reads + 1, counts.Documents(BtcAttestStore.HeldByKey));
                var coin = new VaultCoinRow { SmartContractUID = uid, ScriptHex = key.ScriptHex,
                    Outpoint = $"{90000:x64}:0", Status = VaultCoinStatus.Unspent, ValueSats = 20_000 };
                BtcAttestStore.SaveCoin(coin, null);
                Assert.NotNull(BtcVaultKeys.StrandedLockRefusal(uid, Tip));
                counts.Reset();
                coin.Status = VaultCoinStatus.Pinned;
                BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint));
                Assert.NotNull(BtcVaultKeys.StrandedLockRefusal(uid, Tip));
                Assert.Equal(0, counts.Queries(BtcAttestStore.HeldByKey));
                coin.Status = VaultCoinStatus.Orphaned;
                BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint));
                Assert.Equal(answer, BtcVaultKeys.StrandedLockRefusal(uid, Tip));
                key.StrandedSinceVfxHeight = 0;
                BtcAttestStore.SaveScript(key);
                Assert.Null(BtcVaultKeys.StrandedLockRefusal(uid, Tip));
                Assert.All(BtcAttestStore.Db.GetCollection<BtcAttestStore.HeldRow>(BtcAttestStore.HeldByKey)
                    .FindAll().Where(r => r.Id.StartsWith("K", StringComparison.Ordinal)), r => Assert.True(r.Count > 0));
            }
            finally { (Globals.RetiredKeyHealthHeight, Globals.CoinBacksHeight, Globals.SweepAndStepAgreeHeight) = prior; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StrandedReads_FiftyRequestsOrFiftyPaymentsAndBookings(bool booked)
        {
            var limits = BudgetHeights();
            var sweep = Globals.SweepAndStepAgreeHeight;
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                await Start();
                BudgetFrom(true);
                Globals.SweepAndStepAgreeHeight = 1;
                (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var uid = vault.Uid;
                await OwnerBalanceHeld(uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Range(0, 50).Select(_ => (vault.Script, 20_000L)).ToArray()));
                var coins = BtcAttestStore.FreeCoinsOf(uid);
                Assert.Equal(50, coins.Count);
                var requests = coins.Select(_ => Request(uid, 15_000, 10)).ToArray();
                // A waiting row to this destination makes each reported payment
                // work out the current shortfall, but is too large for it to settle.
                var waiting = Request(uid, 2_000_000, 10);
                if (booked)
                {
                    await ValidThenApply(Next(retry: false), waiting);
                    Assert.Equal(VaultWithdrawalState.Waiting, Row(waiting, uid).State);
                }
                var old = OutputKey(801);
                using (StateWriteContext.WritingAt(Tip))
                {
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        SmartContractUID = uid, ScriptHex = old, Generation = -1,
                        RetiredAtVfxHeight = Tip - 2, StrandedSinceVfxHeight = Tip - 1
                    });
                    var db = BtcAttestStore.Db;
                    Assert.True(db.BeginTrans());
                    try
                    {
                        for (int i = 0; i < 4_000; i++)
                            BtcAttestStore.SaveCoin(new VaultCoinRow
                            {
                                SmartContractUID = uid, ScriptHex = old, Outpoint = $"{90000 + i:x64}:0",
                                Status = VaultCoinStatus.Unspent, ValueSats = 330, BacksNothing = true,
                                CreatedInHeight = Checkpoint - BtcDepositMaturity.MostRequired, CreditedAtVfxHeight = 1
                            }, null);
                        db.Commit();
                    }
                    catch { db.Rollback(); throw; }
                }
                using var counts = CountedAttestStore.Install();
                Assert.Equal(4_000 * 330, BtcVaultKeys.StrandedSats(uid));
                Assert.Equal(0, BtcVaultKeys.UnbackedSats(uid));
                var timer = Stopwatch.StartNew();
                void Check(string route)
                {
                    var read = counts.Documents(BtcAttestStore.Coins);
                    Console.WriteLine($"50 {route}, 4000 old coins, {read} coin rows, {counts.Documents(BtcAttestStore.HeldByKey)} derived rows, {timer.ElapsedMilliseconds} ms");
                    Assert.InRange(read, 0, 3_999);
                    counts.Reset();
                    timer.Restart();
                }
                counts.Reset();
                if (!booked)
                {
                    using var figuresOfBlock = VaultFigureReads.Open();
                    using var keysOfBlock = VaultKeyCheckReads.Open();
                    await ValidThenApply(Next(retry: false), requests);
                    Check("requests");
                    Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, uid).State));
                    return;
                }
                var payments = coins.Select(c => Spending(c, (Destination, 14_000L), (vault.Script, 5_000L))).ToArray();
                var figures = BtcWithdrawals.OwnerFigureReads;
                await MineAndReport(payments);
                Check("payments");
                Assert.True(BtcWithdrawals.OwnerFigureReads >= figures + payments.Length);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(waiting, uid).State);
                var bookings = requests.Select((request, i) =>
                {
                    var txid = payments[i].GetHash().ToString();
                    var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
                    return BtcPaymentBooking.Create(request, uid, txid, Signers.Take(3).Select(v => new BtcPaymentBooking.Attestation
                    {
                        ValidatorAddress = v.Address, Signature = SignatureService.CreateSignature(message, v.Key, v.Pub)
                    }));
                }).ToArray();
                // The inputs and change are mature when booked. Otherwise every
                // owner debit also measures the unrelated recent-deposit window.
                _btc.MineEmpty(BtcDepositMaturity.MostRequired);
                await MineAndReport(Pay(vault.Script, 1_000));
                counts.Reset();
                timer.Restart();
                using (VaultFigureReads.Open())
                using (VaultKeyCheckReads.Open())
                    await ValidThenApply(Next(retry: false), bookings);
                Check("bookings");
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
            }
            finally
            {
                (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
                Globals.SweepAndStepAgreeHeight = sweep;
                RestoreBudgetHeights(limits);
            }
        }
    }
}
