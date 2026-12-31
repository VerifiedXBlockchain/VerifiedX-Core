using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// What sweeps of replaced keys will take is worked out from the totals of the keys, also for keys with more free coins than one sweep
        /// takes: no key's own row is looked up for it, however many there are, and the figure is that of the walk through every coin.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(51)]
        public async Task SweepFeesOfManyReplacedKeys_AreReadWithoutLookingUpEachKey(int coinsEach)
        {
            const int keys = 40;
            var prior = (Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height);
            try
            {
                await Start();
                (Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height) = (1, 1);
                var (uid, _) = await VaultOfKeys(1);
                ReplacedKeysSeed.Keys(new[] { uid }, keys, _pool.Select(v => v.Address).ToList(), Tip);
                BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(
                    from key in Enumerable.Range(1, keys)
                    from n in Enumerable.Range(0, coinsEach)
                    select new VaultCoinRow
                    {
                        Outpoint = $"{key * 1_000 + n:x64}:0", SmartContractUID = uid, FreeOf = uid, ScriptHex = ReplacedKeysSeed.Script(uid, key), ValueSats = 5_000 + key * 100 + n,
                        Status = VaultCoinStatus.Unspent, CreatedInHeight = 1, CreditedAtVfxHeight = 1,
                    });
                ReplacedKeysSeed.FreeCoins(new[] { uid }, 1, 1_500); // and the totals of all of them made anew
                using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
                var height = Tip + 1;
                var expected = BtcWithdrawals.ReadSweepFeesAhead(uid, null, height, useTotals: false);
                Assert.True(expected > 0);
                Assert.Equal(expected, BtcWithdrawals.ReadSweepFeesAhead(uid, null, height));
                counts.Reset();

                Assert.Equal(expected, BtcWithdrawals.ReadSweepFeesAhead(uid, null, height));

                Assert.Equal(0, counts.Documents(BtcAttestStore.Coins));
                Assert.InRange(counts.Queries(BtcAttestStore.Scripts), 0, 5);

                // A key replaced and stranded meanwhile, and one that is current again, count as the walk has them.
                foreach (var (key, change) in new (int, System.Action<VaultDepositScriptRow>)[] { (3, k => k.StrandedSinceVfxHeight = Tip), (7, k => k.RetiredAtVfxHeight = 0) })
                {
                    var row = BtcAttestStore.ScriptRow(ReplacedKeysSeed.Script(uid, key))!;
                    change(row);
                    BtcAttestStore.SaveScript(row);
                    var now = BtcWithdrawals.ReadSweepFeesAhead(uid, null, height, useTotals: false);
                    Assert.True(now < expected, $"key {key}: {now} of {expected}");
                    Assert.Equal(now, BtcWithdrawals.ReadSweepFeesAhead(uid, null, height));
                    expected = now;
                }
            }
            finally { (Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height) = prior; }
        }
    }
}
