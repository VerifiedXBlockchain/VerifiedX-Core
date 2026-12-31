using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task OnlyChangesToKeyFlagsOrOrderRefreshCoinTotals()
        {
            await Start();
            var vault = await VaultOfKeys(1);
            var prior = Globals.RetiredKeyHealthHeight;
            try
            {
                Globals.RetiredKeyHealthHeight = 0;
                for (int i = 1; i <= 8; i++)
                {
                    var script = $"5120{i:x64}";
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        SmartContractUID = vault.Uid, ScriptHex = script, Generation = -i, RetiredAtVfxHeight = Tip,
                        Holders = _pool.Select(p => p.Address).ToList(), MinSigners = 2, HealthyHolders = 0,
                    });
                    BtcAttestStore.SaveCoin(new VaultCoinRow
                    {
                        Outpoint = $"{i:x64}:0", SmartContractUID = vault.Uid, ScriptHex = script, ValueSats = 5_000,
                        Status = VaultCoinStatus.Unspent, CreatedInHeight = 1,
                    }, null);
                }
                BtcVaultKeys.CheckHealth(Tip + 1);
                var keys = BtcAttestStore.ScriptRowsForVault(vault.Uid).Where(k => k.RetiredAtVfxHeight > 0).ToList();
                Assert.All(keys, k => Assert.Equal(0, k.StrandedSinceVfxHeight));
                foreach (var key in keys)
                {
                    key.HealthyHolders = 0;
                    BtcAttestStore.SaveScript(key);
                }
                using var counts = CountedAttestStore.Install();
                BtcVaultKeys.CheckHealth(Tip + 1);
                Assert.Equal(0, counts.Queries(BtcAttestStore.KeyCoins));
                Assert.Equal(0, counts.Queries(BtcAttestStore.HeldByKey));
                Assert.All(keys, k => Assert.True(BtcAttestStore.ScriptRow(k.ScriptHex)!.HealthyHolders >= 2));

                var later = Tip + 100_000;
                BtcVaultKeys.CheckHealth(later);
                Assert.Equal(40_000, BtcAttestStore.StrandedAmount(vault.Uid, false, null));
                Assert.All(keys, k => Assert.Equal(later, BtcAttestStore.ScriptRow(k.ScriptHex)!.StrandedSinceVfxHeight));
                Assert.True(BtcAttestStore.Db.BeginTrans());
                try
                {
                    BtcVaultKeys.CheckHealth(Tip + 1);
                    Assert.Equal(0, BtcAttestStore.StrandedAmount(vault.Uid, false, null));
                }
                finally { Assert.True(BtcAttestStore.Db.Rollback()); }
                Assert.Equal(40_000, BtcAttestStore.StrandedAmount(vault.Uid, false, null));
            }
            finally { Globals.RetiredKeyHealthHeight = prior; }
        }
    }
}
