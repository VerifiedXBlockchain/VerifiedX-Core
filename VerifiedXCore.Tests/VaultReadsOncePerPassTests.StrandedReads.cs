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
    }
}
