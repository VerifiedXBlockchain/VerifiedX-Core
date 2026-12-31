using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task SilentHolders_OnlyTheKeysCountedInThisBlockStopBackingTheVault()
        {
            await Start();
            var vault = (await VaultOfKeys(1)).Uid;
            using var restore = new CustomTestNetHeightsTests();
            Globals.IsTestNet = Globals.IsCustomTestNet = true;
            Globals.ApplyNetworkHeights();
            await Apply(Globals.ValidatorBondHeight); // the registrations still count when bonds are seeded
            await Apply(Tip + 1); // their funded accounts have been seen
            var db = BtcAttestStore.Db;
            var current = BtcAttestStore.ScriptRowForVault(vault)!;
            var holders = _pool.Select(v => v.Address).ToList();
            const int retired = 1_025;
            using (StateWriteContext.WritingAt(Tip))
            {
                Assert.True(db.BeginTrans());
                try
                {
                    current.Generation = retired + 1;
                    BtcAttestStore.SaveScript(current);
                    for (int i = 1; i <= retired; i++)
                    {
                        var script = OutputKey(i);
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            ScriptHex = script, SmartContractUID = vault, KeyUID = vault + ":" + i, Generation = i,
                            Holders = holders, HealthyHolders = holders.Count, MinSigners = 2, S3C = true, RetiredAtVfxHeight = Tip
                        });
                        BtcAttestStore.SaveCoin(new VaultCoinRow
                        {
                            SmartContractUID = vault, ScriptHex = script, Outpoint = $"{i:x64}:0", CreatedInHeight = 1,
                            Status = VaultCoinStatus.Unspent, ValueSats = 5_000 + i, BacksNothing = i % 3 == 0
                        }, null);
                    }
                    Assert.True(db.Commit());
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
            var active = VBTCValidatorRegistry.GetActiveValidatorsAt(Tip);
            Assert.All(holders, holder => Assert.Contains(active, v => v.ValidatorAddress == holder && v.IsActive));

            // The registration window expires without a heartbeat. Use the full devnet rules and the real slice size.
            const long first = 400_000;
            Assert.Null(BtcVaultKeys.HealthRowsPerBlockForTests);
            Assert.DoesNotContain(VBTCValidatorRegistry.GetActiveValidatorsAt(first - 1), v => holders.Contains(v.ValidatorAddress) && v.IsActive);
            var turns = CountedIn(first, 1_000);
            var warm = new[] { OutputKey(1), OutputKey(retired) }.ToDictionary(s => s, s => BtcAttestStore.FreeValues(vault, s, false, db));
            for (long height = first; height <= first + 1; height++)
            {
                var before = BtcAttestStore.ScriptsVersion;
                await Apply(height);
                var saved = BtcAttestStore.ScriptsVersion - before;
                // Script versions count saves, including any second write of the same key.
                Assert.Equal(height == first ? 1_000 : retired + 1 - 1_000, saved);
                var keys = AllKeys();
                Assert.Equal(keys.Count(k => k.HealthCheckedAtVfxHeight == height), saved);
                var old = keys.Where(k => k.RetiredAtVfxHeight > 0).ToDictionary(k => k.ScriptHex);
                Assert.Equal(retired, old.Count);
                var coins = db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().ToDictionary(c => c.ScriptHex!);
                var totals = BtcAttestStore.CoinsByKey(vault).ToDictionary(k => k.ScriptHex);
                var inOrder = db.GetCollection<BtcAttestStore.KeyCoinRow>(BtcAttestStore.KeyCoins).FindAll().Where(r => r.SweepOrder != null).Select(r => r.ScriptHex).ToHashSet();
                Assert.Equal(retired, coins.Count);
                Assert.Equal(retired, totals.Count);
                foreach (var (script, key) in old)
                {
                    var counted = turns[script] <= height;
                    Assert.Equal(counted ? 0 : holders.Count, key.HealthyHolders);
                    Assert.Equal(counted ? turns[script] : 0, key.StrandedSinceVfxHeight);
                    Assert.Equal(counted, totals[script].Stranded);
                    Assert.Equal(!counted, inOrder.Contains(script));
                    Assert.Equal(VaultCoinStatus.Unspent, coins[script].Status);
                    Assert.Equal(vault, coins[script].FreeOf);
                    Assert.Equal(1, totals[script].FreeCount);
                    Assert.Equal(coins[script].ValueSats, totals[script].FreeSats);
                }
                var stranded = coins.Values.Where(c => old[c.ScriptHex!].StrandedSinceVfxHeight > 0).ToList();
                Assert.Equal(stranded.Sum(c => c.ValueSats), BtcVaultKeys.StrandedSats(vault));
                Assert.Equal(stranded.Where(c => c.BacksNothing).Sum(c => c.ValueSats), BtcAttestStore.StrandedAmount(vault, true, db));
                foreach (var (script, kept) in warm)
                {
                    Assert.Same(kept, BtcAttestStore.FreeValues(vault, script, false, db));
                    Assert.Equal((1, coins[script].ValueSats), (kept.Count, kept.Value(1)));
                }
                Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(vault, db, height, useTotals: false),
                    BtcWithdrawals.ReadSweepFeesAhead(vault, db, height));
            }
            Assert.Equal(0, BtcAttestStore.GetMeta()!.Health!.Since);
        }
    }
}
