using System.Collections.Generic;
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
        public async Task SweepPlan_SkipsEmptyAndSmallKeys_AndKeepsTheOrderOfSiblings(bool valueOrder)
        {
            await Start();
            Globals.CoinsInValueOrderHeight = valueOrder ? 1 : long.MaxValue;
            using var write = StateWriteContext.WritingAt(Tip);
            const string vault = "sweep-plan";
            long height = Tip + 1;
            void Coin(int index, string? script, long sats) => BtcAttestStore.SaveCoin(new VaultCoinRow
            {
                Outpoint = $"{index:x64}:0", SmartContractUID = vault, ScriptHex = script,
                ValueSats = sats, CreatedInHeight = 1, Status = VaultCoinStatus.Unspent
            }, null);

            Coin(101, null, 90_000);
            for (int i = 80; i >= 1; i--)
            {
                var key = new VaultDepositScriptRow
                {
                    SmartContractUID = vault, ScriptHex = OutputKey(i), Generation = i == 41 ? 40 : i,
                    SiblingOfScriptHex = i == 41 ? OutputKey(40) : null, RetiredAtVfxHeight = i == 80 ? 0 : 1
                };
                BtcAttestStore.SaveScript(key);
                if (i == 40 || i == 41 || i == 80) Coin(i, key.ScriptHex, 70_000 + i);
                else if (i % 2 == 0) Coin(i, key.ScriptHex, i == 22 ? 576 : 575);
            }
            // Insert two larger inputs in reverse order to check both the value and outpoint order.
            Coin(103, OutputKey(40), 90_000);
            Coin(102, OutputKey(40), 90_000);
            var keys = BtcAttestStore.ScriptRowsForVault(vault);
            var rate = BtcWithdrawals.SweepRateAt(height);
            var expected = new Dictionary<string, (string Script, BtcCanonicalTx Tx)>();
            var next = new Dictionary<int, int>();
            foreach (var key in keys.SkipLast(1))
            {
                var tx = BtcCanonicalWithdrawal.BuildSweep(key, keys[^1], rate, height, out _, out _);
                if (tx == null) continue;
                var n = next.GetValueOrDefault(key.Generation);
                expected.Add($"sweep:{vault}|g{key.Generation}@{height}#{n}", (key.ScriptHex, tx));
                next[key.Generation] = n + 1;
            }
            Assert.Equal(new[] { OutputKey(1), OutputKey(41), OutputKey(40) }, expected.Values.Select(p => p.Script));

            var candidates = BtcAttestStore.SweepKeys(vault, keys[^1].ScriptHex, System.Array.Empty<string>(), null);
            Assert.Equal(new[] { OutputKey(1), OutputKey(22), OutputKey(41), OutputKey(40) }, candidates.Select(k => k.ScriptHex));
            using var counts = CountedAttestStore.Install();
            var lists = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            BtcWithdrawals.PlanSweeps(vault, height);
            Assert.Equal(lists, BtcAttestStore.ScriptRowsForVaultCallsForTests);
            if (valueOrder)
            {
                Assert.InRange(counts.Documents(BtcAttestStore.Scripts), 1, 16);
                Assert.InRange(counts.Queries(BtcAttestStore.Coins), 1, 24);
            }
            var sweeps = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned).Where(r => r.IsSweep).ToList();
            Assert.Equal(expected.Count, sweeps.Count);
            foreach (var row in sweeps)
            {
                var (script, tx) = expected[row.Ref];
                var pin = Assert.Single(row.Pins);
                Assert.Equal(script, row.SweepFromScriptHex);
                Assert.Equal(tx.Txid, pin.Txid);
                Assert.Equal(tx.Inputs, pin.Inputs);
                if (script == OutputKey(40))
                    Assert.Equal(new[] { $"{102:x64}:0", $"{103:x64}:0", $"{40:x64}:0" }, pin.Inputs);
            }
        }

        [Theory]
        [InlineData(8, 50)]
        [InlineData(65, 1)]
        public async Task SweepPlan_TheBlockPinsEachInputOnceAndLeavesNoFreeBalance(int keys, int inputs)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                const string vault = "planned-sweeps";
                using (StateWriteContext.WritingAt(Tip))
                {
                    for (int n = 1; n <= keys + 1; n++)
                    {
                        var script = OutputKey(n);
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            SmartContractUID = vault, ScriptHex = script, Generation = n,
                            RetiredAtVfxHeight = n <= keys ? Tip : 0
                        });
                        if (n > keys) continue;
                        for (int i = 0; i < inputs; i++)
                            BtcAttestStore.SaveCoin(new VaultCoinRow
                            {
                                Outpoint = $"{n:x64}:{i}", SmartContractUID = vault, ScriptHex = script,
                                ValueSats = 70_000 + i, CreatedInHeight = 1, Status = VaultCoinStatus.Unspent
                            }, null);
                    }
                }

                Assert.Equal(keys * inputs, BtcAttestStore.CoinsByKey(vault).Sum(k => k.FreeCount));
                using var counts = CountedAttestStore.Install();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await Apply(Next(retry: true));
                clock.Stop();
                System.Console.WriteLine($"{keys} sweeps of {inputs} inputs in a block took {clock.ElapsedMilliseconds} ms, read {counts.Documents(BtcAttestStore.Coins)} coins and {counts.Documents(BtcAttestStore.Scripts)} scripts");
                var sweeps = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned).Where(r => r.IsSweep).ToList();
                Assert.Equal(keys, sweeps.Count);
                Assert.All(sweeps, s => Assert.Equal(inputs, Assert.Single(s.Pins).Inputs.Count));
                Assert.Equal(keys * inputs, sweeps.SelectMany(s => s.Pins.Single().Inputs).Distinct().Count());
                Assert.Empty(BtcAttestStore.CoinsByKey(vault));
                Assert.Empty(BtcAttestStore.FreeCoinsOf(vault));
            }
            finally { RestoreBudgetHeights(prior); }
        }
    }
}
