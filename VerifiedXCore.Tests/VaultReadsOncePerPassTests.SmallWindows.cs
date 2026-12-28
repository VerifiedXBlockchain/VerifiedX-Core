using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task SmallWindows_HeldAndNewRequestsKeepTheirTurnAcrossBlocks()
        {
            const int budget = 5_000, outputs = 21_000, blocks = 8;
            var prior = BudgetHeights();
            var started = BtcWithdrawals.PinBudgetStartsUsedForTests;
            try
            {
                await Start();
                var wide = new List<string>();
                for (var i = 0; i < 6; i++)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script);
                    wide.Add(vault.Uid);
                }
                var empty = await CreateVault(Tip + 1, keyHolders: Signers);
                var small = await CreateVault(Tip + 1, keyHolders: Signers);
                var busy = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, new[] { empty, small, busy }
                    .SelectMany(v => Enumerable.Repeat((v.Script, 1_000_000L), 40)).ToArray()));
                while (Tip % BtcAttestRules.TakeRetryBlocks >= BtcAttestRules.TakeRetryBlocks - blocks - 2) await Apply(Tip + 1);
                BudgetFrom(true, blockBudget: budget);
                for (var i = 0; i < wide.Count; i++) KeptWideOn(wide[i], outputs, i);
                KeptAtHeight(small.Uid, 1, Tip, "51", 501);
                var counts = CountedAttestStore.Install();
                var first = Request(empty.Uid, 10_000, 2);
                var second = Request(small.Uid, 10_000, 2);
                BtcWithdrawals.PinBudgetStartsUsedForTests = budget;
                await ValidThenApply(Tip + 1, wide.Select(v => Request(v, 10_000, 10)).ToArray());
                await ValidThenApply(Tip + 1, first, second);
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(first, empty.Uid)));
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(second, small.Uid)));
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                for (var i = 0; i < blocks; i++)
                {
                    var a = Request(empty.Uid, 10_000, 2);
                    var b = Request(small.Uid, 10_000, 2);
                    var same = Enumerable.Range(0, 6).Select(_ => Request(busy.Uid, 10_000, 5)).ToList();
                    counts.Reset();
                    await ValidThenApply(Tip + 1, wide.Select(v => Request(v, 10_000, 10)).Concat(same).Append(a).Append(b).ToArray());
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(first, empty.Uid).State);
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(second, small.Uid).State);
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(a, empty.Uid).State);
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(b, small.Uid).State);
                    Assert.Contains(same, tx => BtcWithdrawals.HeldSince(Row(tx, busy.Uid)) != null);
                    Assert.InRange(BtcWithdrawals.StartWorkUsedForTests, 1L, budget / 2L);
                    Assert.InRange(BtcWithdrawals.PinBudgetUsedForTests, 1L, budget);
                    Assert.Contains(wide, v => BtcWithdrawals.VaultMatchUsedForTests(v) > budget / 10);
                    // Every wide window has a single payment. A full read counts for all its outputs,
                    // even when a pass could reuse the view in memory. The small vault adds one row.
                    var perRead = 1 + (outputs + 1 + BtcWithdrawals.OutputsPerUnit - 1) / BtcWithdrawals.OutputsPerUnit;
                    var paidFor = wide.Sum(v => BtcWithdrawals.VaultMatchUsedForTests(v) / perRead);
                    Assert.InRange(counts.Documents(BtcAttestStore.Payments), 0L, paidFor + 1);
                    Assert.True(paidFor * perRead <= BtcWithdrawals.PinBudgetUsedForTests);
                }
            }
            finally
            {
                BtcWithdrawals.PinBudgetStartsUsedForTests = started;
                RestoreBudgetHeights(prior);
            }
        }
    }
}
