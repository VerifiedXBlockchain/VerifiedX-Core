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
        [Fact]
        public async Task SweepTurn_CountsTheSameExitOnceForAllItsInputs()
        {
            var prior = BudgetHeights();
            var heights = (Globals.SweepsInTurnHeight, Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight);
            try
            {
                await Start();
                BudgetFrom(true);
                Globals.ReplacedKeyCoinsHeight = Globals.ExitPartTakeoverHeight = 1;
                var retry = Next(retry: true);
                while (retry < Tip + BtcAttestRules.StuckPinBlocks) retry += BtcAttestRules.TakeRetryBlocks;
                Globals.SweepsInTurnHeight = retry;
                const string last = "z-free";
                using (StateWriteContext.WritingAt(Tip))
                {
                    for (int i = 1; i <= 5; i++)
                    {
                        var vault = i == 5 ? last : $"a-exit-{i}";
                        var old = OutputKey(i);
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            SmartContractUID = vault, ScriptHex = old, Generation = 1, RetiredAtVfxHeight = Tip
                        });
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            SmartContractUID = vault, ScriptHex = OutputKey(100 + i), Generation = 2
                        });
                        var held = vault != last;
                        var reference = held ? $"exit|{vault}|0" : null;
                        var inputs = Enumerable.Range(0, held ? 50 : 1).Select(n => $"{i:x64}:{n}").ToList();
                        foreach (var point in inputs)
                            BtcAttestStore.SaveCoin(new VaultCoinRow
                            {
                                SmartContractUID = vault, Outpoint = point, ValueSats = 70_000, CreatedInHeight = 1,
                                ScriptHex = old, PinnedToRef = reference, Status = held ? VaultCoinStatus.Pinned : VaultCoinStatus.Unspent
                            }, null);
                        if (held)
                        {
                            const long amount = 50 * 70_000;
                            var least = amount - BtcCanonicalWithdrawal.VSize(inputs.Count);
                            Assert.False(BtcCanonicalWithdrawal.CanPayAtLeast(amount, 2, inputs.Count, least));
                            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                            {
                                SmartContractUID = vault, Ref = reference!, RequestHash = $"{i:x64}", RequestVfxHeight = Tip,
                                IsBridgeExit = true, State = VaultWithdrawalState.Pinned, FeeRate = 1,
                                AmountSats = amount, MinPayoutShareSats = least, DestinationScriptHex = OutputKey(200 + i),
                                Pins = new() { new() { Inputs = inputs, Txid = $"{100 + i:x64}", FeeRate = 1, PinnedAtVfxHeight = Tip, DestinationSats = least } }
                            });
                        }
                    }
                }

                // Each exit has stopped and cannot raise its fee. Counting its 50 inputs afresh for
                // each of those inputs would use the whole allowance before the fifth vault.
                await Apply(retry);
                for (int i = 1; i <= 4; i++)
                {
                    var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf($"a-exit-{i}", VaultWithdrawalState.Pinned).Where(r => r.IsSweep));
                    Assert.Equal(50, Assert.Single(sweep.Pins).Inputs.Count);
                }
                Assert.True(Assert.Single(BtcAttestStore.WithdrawalsOf(last, VaultWithdrawalState.Pinned)).IsSweep);
                Assert.Null(BtcAttestStore.GetMeta()!.Sweeps);
            }
            finally
            {
                (Globals.SweepsInTurnHeight, Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight) = heights;
                RestoreBudgetHeights(prior);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SweepTurn_OnlyTheRoundThatVisitedASiblingContinuesAfterIt(bool sameRound)
        {
            var prior = BudgetHeights();
            var height = Globals.SweepsInTurnHeight;
            try
            {
                await Start();
                BudgetFrom(true);
                Globals.SweepsInTurnHeight = 1;
                const string vault = "between-rounds";
                var db = BtcAttestStore.Db;
                using (StateWriteContext.WritingAt(Tip))
                {
                    for (int i = 1; i <= 3; i++)
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            SmartContractUID = vault, ScriptHex = OutputKey(i), Generation = i == 3 ? 2 : 1,
                            SiblingOfScriptHex = i == 2 ? OutputKey(1) : null, RetiredAtVfxHeight = i == 3 ? 0 : Tip
                        });
                    VaultCoinRow Coin(int n, VaultCoinStatus status) => new()
                    {
                        SmartContractUID = vault, ScriptHex = OutputKey(n), Outpoint = $"{n:x64}:0",
                        ValueSats = 70_000, CreatedInHeight = 1, Status = status
                    };
                    var first = Coin(2, VaultCoinStatus.Unspent);
                    BtcAttestStore.SaveCoin(first, null);
                    var sibling = BtcAttestStore.NextSweepKey(vault, null, db)!;
                    Assert.Equal(OutputKey(2), sibling.ScriptHex);
                    var start = Tip - Tip % BtcAttestRules.TakeRetryBlocks;
                    BtcAttestStore.SaveSweepPlace(vault, new SweepPosition
                    {
                        StartedAt = sameRound ? start : start - BtcAttestRules.TakeRetryBlocks, AfterKey = sibling.SweepOrder!
                    }, db);
                    var spent = Coin(2, VaultCoinStatus.Spent);
                    BtcAttestStore.SaveCoin(spent, first);
                    Assert.Null(BtcAttestStore.NextSweepVault(null, db));

                    var meta = BtcAttestStore.GetMeta()!;
                    meta.Sweeps = new SweepPass { StartedAt = start, Continuing = true };
                    BtcAttestStore.SaveMeta(meta);
                    BtcAttestStore.SaveCoin(Coin(1, VaultCoinStatus.Unspent), null);
                    // Both keys are eligible again. Restarting at the sibling would sweep it too soon.
                    BtcAttestStore.SaveCoin(Coin(2, VaultCoinStatus.Unspent), spent);
                    Assert.Equal(sibling.ScriptHex, BtcAttestStore.NextSweepKey(vault, null, db)!.ScriptHex);
                }
                CountedAttestStore.Install().Dispose();
                string[] Swept() => BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned)
                    .Select(r => r.SweepFromScriptHex!).OrderBy(s => s, StringComparer.Ordinal).ToArray();
                await Apply(Next(retry: false));
                Assert.Equal(sameRound ? new[] { OutputKey(1) } : Array.Empty<string>(), Swept());
                Assert.Null(BtcAttestStore.GetMeta()!.Sweeps);
                await Apply(Next(retry: true));
                Assert.Equal(new[] { OutputKey(1), OutputKey(2) }, Swept());
                Assert.Null(BtcAttestStore.Total(vault).SweepPlace);
            }
            finally
            {
                Globals.SweepsInTurnHeight = height;
                RestoreBudgetHeights(prior);
            }
        }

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
                    Assert.Equal(moved < keys, total.SweepPlace != null);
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
