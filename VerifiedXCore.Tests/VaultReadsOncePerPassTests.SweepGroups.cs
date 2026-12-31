using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SweepFees_UseTheTotalsForOneGroup_AndReadOnlyKeysThatNeedAnother(bool ceiling)
        {
            var prior = (Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight);
            try
            {
                await Start();
                Globals.VaultAccountingV3Height = ceiling ? 1 : long.MaxValue;
                Globals.SweepAndStepAgreeHeight = 1;
                var vault = await VaultOfKeys(1);
                await AddKey(vault.Uid);
                var second = BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex;
                await AddKey(vault.Uid);
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex;
                var first = vault.Script.ToHex();
                var id = 0;
                void Put(string? script, long sats) => BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    SmartContractUID = vault.Uid, ScriptHex = script, ValueSats = sats, CreatedInHeight = 1,
                    Outpoint = $"{++id:x64}:0", Status = VaultCoinStatus.Unspent
                }, null);

                const int limit = BtcCanonicalWithdrawal.MaxInputs;
                var single = Enumerable.Range(0, limit).Select(i => i == 0 ? 8_000L : 576).ToArray();
                var multiple = Enumerable.Range(0, limit + 1).Select(i => i == 0 ? 575L : 100_000).ToList();
                using var write = StateWriteContext.WritingAt(Tip);
                for (int i = 0; i < single.Length; i++) Put(i % 2 == 0 ? first : null, single[i]);
                foreach (var sats in multiple) Put(second, sats);
                Put(current, 300_000);

                long Fee(long[] values) =>
                    BtcCanonicalWithdrawal.MovableSweeps(values, BtcWithdrawals.SweepFeeRate).Sum(group =>
                    {
                        var size = BtcCanonicalWithdrawal.VSize(group.Inputs);
                        return ceiling ? System.Math.Min(size * BtcWithdrawals.SweepMaxFeeRate, group.Sats - BtcCanonicalWithdrawal.DustSats)
                            : size * BtcWithdrawals.SweepFeeRate;
                    });
                using var counts = CountedAttestStore.Install();
                void Check(int expectedReads)
                {
                    counts.Reset();
                    var actual = BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1);
                    Assert.Equal(Fee(single) + Fee(multiple.ToArray()), actual);
                    Assert.Equal(expectedReads, counts.Documents(BtcAttestStore.Coins));
                    Assert.Equal(0, counts.OverlappingQueries);
                    Assert.Equal(0, counts.OpenReaders);
                    Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(vault.Uid, null, Tip + 1, useTotals: false), actual);
                }
                Check(0);
                Put(second, 2_086);
                multiple.Add(2_086);
                Check(limit + 1);
            }
            finally { (Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight) = prior; }
        }
    }
}
