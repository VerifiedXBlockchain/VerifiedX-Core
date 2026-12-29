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
        public async Task APeriodicRetryResumedInTheNextBlock_StillTriesTheNextExpiredHeldRequest()
        {
            var prior = BudgetHeights();
            var used = BtcWithdrawals.PinBudgetStartsUsedForTests;
            try
            {
                await Start();
                var a = await CreateVault(Tip + 1, keyHolders: Signers);
                var b = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, (a.Script, 500_000L), (b.Script, 500_000L)));
                BudgetFrom(true);
                BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                var first = Request(a.Uid, 10_000, 5);
                var next = Request(b.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), first, next);
                var row = Row(first, a.Uid);
                var cursor = BtcAttestStore.RetryOrderKey(row);
                Assert.NotNull(cursor);
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(next, b.Uid)));
                var retry = row.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1;
                while (retry % BtcAttestRules.TakeRetryBlocks != 0) retry++;
                // The periodic pass reads just the first request. The same pass continues in the next block.
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                BudgetFrom(true, blockBudget: 2 * BtcWithdrawals.PinTryCharge);
                await Apply(retry);
                Assert.Equal(cursor, BtcAttestStore.GetMeta()!.RetryPassAfter);
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(next, b.Uid)));
                BudgetFrom(true);
                await Apply(retry + 1);
                Assert.Null(BtcAttestStore.GetMeta()!.RetryPassAfter);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(next, b.Uid).State);
                Assert.Single(Row(next, b.Uid).Pins);
            }
            finally
            {
                BtcWithdrawals.PinBudgetStartsUsedForTests = used;
                RestoreBudgetHeights(prior);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ADrawSkipsAnUnavailableVaultAndStillFindsTheNextOneOutsideThePage(bool exit)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                var height = Tip + 4;
                var names = new[] { "a", "b", "c" }.OrderBy(v => BtcWithdrawals.TurnOf($"{height}|{v}"), StringComparer.Ordinal).ToArray();
                using var write = VerifiedXCore.Data.StateWriteContext.WritingAt(height - 1);
                var rows = names.Select(name => new VaultWithdrawalRow
                {
                    Ref = $"held|{name}", SmartContractUID = name, RequestVfxHeight = height - 2,
                    WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = height - 1,
                    DestinationScriptHex = "51", State = VaultWithdrawalState.Waiting,
                }).ToArray();
                if (exit) rows[0].IsBridgeExit = true;
                else rows[0].CancelRequestedAtVfxHeight = height - 1;
                foreach (var row in rows) BtcAttestStore.SaveWithdrawal(row);
                var page = new List<VaultWithdrawalRow> { rows[2] };
                using var counts = CountedAttestStore.Install();
                var (first, order) = BtcWithdrawals.DrawHeldTry(page, new HashSet<string>(), true, height, null);
                Assert.Equal(rows[1].Ref, first?.Ref);
                Assert.Equal(new[] { rows[1].Ref, rows[2].Ref }, order.Select(r => r.Ref));
                Assert.Equal(3L, counts.Documents(BtcAttestStore.Withdrawals));
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnExpiredHeldRequestWaitsForTheNextClose_WhenTheClosingAllowanceIsSpent(bool withReport)
        {
            var prior = BudgetHeights();
            var used = (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests);
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 500_000));
                BudgetFrom(true);
                var mine = Request(vault.Uid, 10_000, 2);
                BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                await ValidThenApply(Next(retry: false), mine);
                var row = Row(mine, vault.Uid);
                Assert.NotNull(BtcWithdrawals.HeldSince(row));
                var height = row.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1;
                while (height % BtcAttestRules.TakeRetryBlocks < 2) height++;
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                if (withReport) await Apply(height - 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                if (withReport) await MineAndReport(Pay(vault.Script, 12_000));
                else await Apply(height);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(mine, vault.Uid).State);
                Assert.Empty(Row(mine, vault.Uid).Pins);
                BtcWithdrawals.ClosesStartUsedForTests = null;
                for (int i = 0; i < 3 && Row(mine, vault.Uid).State == VaultWithdrawalState.Waiting; i++)
                    await Apply(Next(retry: false));
                Assert.Equal(VaultWithdrawalState.Expired, Row(mine, vault.Uid).State);
            }
            finally
            {
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests) = used;
                RestoreBudgetHeights(prior);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ADrawUsesTheNextLiveRow_AndLeavesExitsAheadOfOrdinaryRequests(bool alreadyClosed)
        {
            const long height = 900;
            var names = new[] { "a", "b" }.OrderBy(v => BtcWithdrawals.TurnOf($"{height}|{v}"), StringComparer.Ordinal).ToArray();
            VaultWithdrawalRow Held(string tag, string vault) => new()
            {
                Ref = tag + "|" + vault, SmartContractUID = vault, RequestVfxHeight = height - 2,
                State = VaultWithdrawalState.Waiting, WaitingReason = BtcWithdrawals.PinBudgetWaitingReason,
                DestinationScriptHex = "51",
            };
            var exit = Held("exit", "exit");
            exit.IsBridgeExit = true;
            var older = Held("first", names[1]);
            var closing = Held("second", names[0]);
            var live = Held("third", names[0]);
            var done = new HashSet<string>(StringComparer.Ordinal);
            if (alreadyClosed) done.Add(closing.Ref);
            else closing.CancelRequestedAtVfxHeight = height - 1;
            var rows = new List<VaultWithdrawalRow> { exit, older, closing, live };
            var (first, order) = BtcWithdrawals.DrawHeldTry(rows, done, false, height, null);
            Assert.Same(live, first);
            Assert.Equal(new[] { exit, live, older, closing }, order);
            Assert.Equal(new[] { exit, older, closing, live }, rows);
        }

        [Fact]
        public void APartialVaultRangeNeverChoosesTheWinnerByStoreOrder()
        {
            const long height = 900;
            var names = new[] { "a", "b", "c", "d" }.OrderBy(v => BtcWithdrawals.TurnOf($"{height}|{v}"), StringComparer.Ordinal).ToArray();
            var rows = names.Select(vault => new VaultWithdrawalRow { SmartContractUID = vault }).ToArray();
            var page = rows.Skip(2).ToArray();
            foreach (var ranges in new[] { rows, rows.Reverse().ToArray() })
            {
                Assert.Same(rows[0], BtcWithdrawals.DrawVault(page, ranges, 4, height, _ => true));
                Assert.Same(rows[2], BtcWithdrawals.DrawVault(page, ranges, 3, height, _ => true));
                // Filtering a row cannot make an incomplete set look complete.
                Assert.Same(rows[2], BtcWithdrawals.DrawVault(page, ranges, 3, height, r => r != rows[0]));
            }
        }

        [Theory]
        [InlineData(3)]
        [InlineData(85)]
        public async Task ADrawnVaultGetsTheFirstTry_EvenOutsideThePageOfOlderRequests(int earlier)
        {
            const int budget = 320;
            var prior = BudgetHeights();
            var started = BtcWithdrawals.PinBudgetStartsUsedForTests;
            try
            {
                await Start();
                var busy = await CreateVault(Tip + 1, keyHolders: Signers);
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, (busy.Script, 2_000_000L), (other.Script, 2_000_000L)));
                // Both vaults require a full try. Pick the first ordinary block that draws the second vault.
                var draw = Tip + 3;
                while (draw % BtcAttestRules.TakeRetryBlocks < 3 ||
                    string.CompareOrdinal(BtcWithdrawals.TurnOf($"{draw}|{other.Uid}"), BtcWithdrawals.TurnOf($"{draw}|{busy.Uid}")) >= 0) draw++;
                KeptWideOn(busy.Uid, 2_400, 1);
                KeptWideOn(other.Uid, 2_400, 2);
                BudgetFrom(true);
                BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget;
                var first = Enumerable.Range(0, earlier).Select(_ => Request(busy.Uid, 10_000, 5)).ToArray();
                await ValidThenApply(draw - 2, first);
                var mine = Request(other.Uid, 10_000, 2);
                await ValidThenApply(draw - 1, mine);
                Assert.All(first, t => Assert.NotNull(BtcWithdrawals.HeldSince(Row(t, busy.Uid))));
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(mine, other.Uid)));
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                BudgetFrom(true, blockBudget: budget);
                Assert.Null(BtcAttestStore.GetMeta()!.HeldPassAfter);
                var counts = CountedAttestStore.Install();
                var names = BtcAttestStore.FirstHeldRowsByVault(100, null).Select(r => r.SmartContractUID).ToArray();
                Assert.Equal(new[] { busy.Uid, other.Uid }.OrderBy(v => v, StringComparer.Ordinal), names.OrderBy(v => v, StringComparer.Ordinal));
                Assert.Equal(2L, counts.Documents(BtcAttestStore.Withdrawals));
                await Apply(draw);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(mine, other.Uid).State);
                Assert.True(BtcWithdrawals.VaultMatchUsedForTests(other.Uid) >= 150);
                Assert.Contains(first, t => BtcWithdrawals.HeldSince(Row(t, busy.Uid)) != null);
            }
            finally { BtcWithdrawals.PinBudgetStartsUsedForTests = started; RestoreBudgetHeights(prior); }
        }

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
                await MineAndReport(Pay(null, new[] { empty, small }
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
                    counts.Reset();
                    await ValidThenApply(Tip + 1, wide.Select(v => Request(v, 10_000, 10)).Append(a).Append(b).ToArray());
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(first, empty.Uid).State);
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(second, small.Uid).State);
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(a, empty.Uid).State);
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(b, small.Uid).State);
                    Assert.Contains(wide, v => BtcAttestStore.WithdrawalsOf(v, VaultWithdrawalState.Waiting)
                        .Any(row => row.RequestVfxHeight == Tip && BtcWithdrawals.HeldSince(row) != null));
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

        [Fact]
        public async Task SmallWindows_OneVaultCannotSpendAllTheRemainingRoomOnItsOwnCoins()
        {
            var prior = BudgetHeights();
            var started = BtcWithdrawals.PinBudgetStartsUsedForTests;
            try
            {
                await Start();
                var busy = await CreateVault(Tip + 1, keyHolders: Signers);
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Repeat((busy.Script, 1_000_000L), 48)
                    .Append((other.Script, 1_000_000L)).ToArray()));
                KeptAtHeight(other.Uid, 1, Tip, "51", 501);
                BudgetFrom(true);
                // Enter the reserved part of a real 50,000-unit block with no prior work on either vault.
                BtcWithdrawals.PinBudgetStartsUsedForTests = BtcWithdrawals.PinCoinReadBudget - BtcWithdrawals.StartShare / 4;
                var same = Enumerable.Range(0, 40).Select(_ => Request(busy.Uid, 10_000, 5)).ToList();
                var last = Request(other.Uid, 10_000, 2);
                await ValidThenApply(Next(retry: false), same.Append(last).ToArray());
                Assert.Contains(same, tx => Row(tx, busy.Uid).State == VaultWithdrawalState.Pinned);
                Assert.Contains(same, tx => BtcWithdrawals.HeldSince(Row(tx, busy.Uid)) != null);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(last, other.Uid).State);
                Assert.InRange(BtcWithdrawals.PinBudgetUsedForTests, 1L, 50_000L);
            }
            finally
            {
                BtcWithdrawals.PinBudgetStartsUsedForTests = started;
                RestoreBudgetHeights(prior);
            }
        }

        [Fact]
        public async Task SmallWindows_RecordedCancelsFinishWhileOtherRequestsExpireEveryBlock()
        {
            const int budget = 5_000, blocks = 8;
            var prior = BudgetHeights();
            var started = BtcWithdrawals.PinBudgetStartsUsedForTests;
            try
            {
                await Start();
                var expiring = new List<string>();
                for (var i = 0; i < 2; i++)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script);
                    expiring.Add(vault.Uid);
                }
                var empty = await CreateVault(Tip + 1, keyHolders: Signers);
                var small = await CreateVault(Tip + 1, keyHolders: Signers);
                foreach (var vault in new[] { empty, small })
                {
                    await OwnerBalanceHeld(vault.Uid, vault.Script);
                    await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[0]));
                }
                BudgetFrom(true, blockBudget: budget);
                var expiry = Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 2;
                while (expiry % BtcAttestRules.TakeRetryBlocks >= BtcAttestRules.TakeRetryBlocks - blocks
                    || expiry % BtcAttestRules.TakeRetryBlocks <= 2) expiry++;
                for (var i = 0; i < blocks; i++)
                {
                    var rows = expiring.SelectMany(v => Enumerable.Range(0, 7).Select(_ => Request(v, 10_000, 2))).ToArray();
                    await ValidThenApply(expiry - VBTCWithdrawalRequest.EXPIRY_BLOCKS - 1 + i, rows);
                }
                // One immediate refund and one cancel with a payment to check before the first expiry.
                var a = RequestBy(Signers[0], empty.Uid, 10_000, 2);
                var b = RequestBy(Signers[0], small.Uid, 10_000, 2);
                BtcWithdrawals.PinBudgetStartsUsedForTests = budget;
                await ValidThenApply(expiry - 2, a, b);
                KeptAtHeight(small.Uid, 1, Tip, "51", 501);
                await ValidThenApply(expiry - 1, Cancel(Signers[0], empty.Uid, a.Hash), Cancel(Signers[0], small.Uid, b.Hash));
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                Assert.Null(Row(a, empty.Uid).CancelRequestedAtVfxHeight);
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(a, empty.Uid).State);
                Assert.Equal(expiry - 1, Row(b, small.Uid).CancelRequestedAtVfxHeight);
                foreach (var uid in expiring) KeptAtHeight(uid, 1, Tip, "51", 501);
                var counts = CountedAttestStore.Install();
                var closed = 0;
                for (var i = 0; i < blocks; i++)
                {
                    counts.Reset();
                    await Apply(expiry + i);
                    var now = expiring.Sum(v => CountOf(v, VaultWithdrawalState.Expired));
                    Assert.True(now > closed, $"No ordinary expiry in block {Tip}");
                    closed = now;
                    Assert.Equal(VaultWithdrawalState.Cancelled, Row(a, empty.Uid).State);
                    Assert.Equal(VaultWithdrawalState.Cancelled, Row(b, small.Uid).State);
                    Assert.InRange(BtcWithdrawals.ClosesUsedForTests, 1L, budget / 5L);
                    Assert.InRange(BtcWithdrawals.PinBudgetUsedForTests, 0L, budget);
                    Assert.InRange(counts.Documents(BtcAttestStore.Payments), 0L, 3L);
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
