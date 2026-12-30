using System;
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
        [InlineData(false, false, 80, 1)]
        [InlineData(true, false, 80, 1)]
        [InlineData(true, true, 80, 1)]
        [InlineData(true, false, 12, 50)]
        [InlineData(true, true, 12, 50)]
        public async Task SweepTurn_GivesTheSecondVaultRoomAndContinuesInTheFollowingBlock(bool enabled, bool reopen, int keys, int inputs)
        {
            var prior = BudgetHeights();
            var height = Globals.SweepsInTurnHeight;
            try
            {
                await Start();
                BudgetFrom(true);
                var retry = Next(retry: true);
                Globals.SweepsInTurnHeight = enabled ? retry : retry + 1;
                const string large = "a-large", small = "z-small";
                void Fund(string vault, int first, int count)
                {
                    for (int i = count; i >= 0; i--)
                    {
                        var script = OutputKey(first + i);
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            SmartContractUID = vault, ScriptHex = script, Generation = i + 1,
                            RetiredAtVfxHeight = i < count ? Tip : 0
                        });
                        if (i == count) continue;
                        for (int n = 0; n < inputs; n++)
                            BtcAttestStore.SaveCoin(new VaultCoinRow
                            {
                                Outpoint = $"{first + i:x64}:{n}", SmartContractUID = vault, ScriptHex = script,
                                ValueSats = 70_000, CreatedInHeight = 1, Status = VaultCoinStatus.Unspent
                            }, null);
                    }
                }
                string[] Fixed(string vault) => BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned)
                    .Where(r => r.IsSweep).Select(r => r.SweepFromScriptHex!).OrderBy(s => s, StringComparer.Ordinal).ToArray();
                void CheckTotals(int moved)
                {
                    var total = BtcAttestStore.Total(large);
                    Assert.Equal(70_000L * inputs * moved, total.PinnedSats);
                    Assert.Equal(70_000L * inputs * (keys - moved), total.UnspentSats);
                    Assert.Equal(keys - moved, BtcAttestStore.CoinsByKey(large).Count);
                    Assert.Equal(moved < keys, total.SweepAfterKey != null);
                }
                using (StateWriteContext.WritingAt(Tip))
                {
                    Fund(large, 1, keys);
                    Fund(small, 100, 1);
                    if (enabled)
                    {
                        BtcWithdrawals.PlanSweeps(large, retry);
                        Assert.Empty(Fixed(large));
                    }
                }
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await Apply(retry);
                clock.Stop();
                Assert.Equal(new[] { OutputKey(100) }, Fixed(small));
                var moved = Fixed(large);
                Console.WriteLine($"{moved.Length + 1} sweeps of {inputs} inputs took {clock.ElapsedMilliseconds} ms");
                Assert.Equal(enabled ? (inputs == 1 ? 64 : 7) : keys, moved.Length);
                Assert.Equal(Enumerable.Range(1, moved.Length).Select(OutputKey), moved);
                Assert.Equal(enabled, BtcAttestStore.GetMeta()!.Sweeps != null);
                CheckTotals(moved.Length);

                var at = Globals.LastBlock;
                if (reopen)
                {
                    await StateSnapshotService.UpdateCycleAsync(Tip);
                    BtcWithdrawals.ForgetNodeMemoryForTests();
                    CountedAttestStore.Install().Dispose();
                    CheckTotals(moved.Length);
                }
                await Apply(retry + 1);
                Assert.Equal(Enumerable.Range(1, keys).Select(OutputKey), Fixed(large));
                Assert.Equal(new[] { OutputKey(100) }, Fixed(small));
                CheckTotals(keys);
                Assert.Empty(BtcAttestStore.CoinsByKey(small));
                Assert.Null(BtcAttestStore.GetMeta()!.Sweeps);
                if (reopen)
                {
                    var expected = AttestState();
                    var last = Globals.LastBlock;
                    var slot = StateSnapshotService.GetSlots().First(s => s.Height == at.Height);
                    BlockRollbackUtility.WipeChainDerivedState();
                    Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                    Globals.LastBlock = at;
                    BtcWithdrawals.ForgetNodeMemoryForTests();
                    CheckTotals(moved.Length);
                    Assert.True(await StateData.UpdateTreis(last));
                    Globals.LastBlock = last;
                    Assert.Equal(expected, AttestState());
                    CheckTotals(keys);
                }
            }
            finally
            {
                Globals.SweepsInTurnHeight = height;
                RestoreBudgetHeights(prior);
            }
        }
    }
}
