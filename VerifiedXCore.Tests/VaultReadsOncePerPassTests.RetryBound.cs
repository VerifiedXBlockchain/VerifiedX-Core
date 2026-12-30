using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight a 30th block's retry reads no more waiting rows than its budget can try, in its own order (exit
    /// parts first, the higher fee rate, the earlier request, the row's tag); the rest stay as they are for the next retries.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task FromTheHeight_A30thBlocksRetryReadsNoMoreWaitingRowsThanItsBudgetCanTry_InItsOrder()
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true, blockBudget: 400); // 100 tries a block
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                while ((Tip + 2) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
                var rng = new Random(9);
                var rows = Enumerable.Range(0, 300).Select(i => new VaultWithdrawalRow
                {
                    Ref = $"{rng.Next():x8}{i:x4}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                    AmountSats = 50_000_000, FeeRate = 2 + rng.Next(40), RequestVfxHeight = Tip - rng.Next(10), State = VaultWithdrawalState.Waiting, WaitingReason = "coins",
                    DestinationScriptHex = "0014" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant(),
                }).ToList();
                foreach (var row in rows) BtcAttestStore.SaveWithdrawal(row);
                await Apply(Tip + 1);
                var read = BtcAttestStore.WaitingRowsReadForTests;
                await Apply(Tip + 1); // the 30th block
                Assert.Equal(0, (Tip) % BtcAttestRules.TakeRetryBlocks);
                Assert.InRange(BtcAttestStore.WaitingRowsReadForTests - read, 1, 100);
                var order = rows.OrderByDescending(r => r.FeeRate).ThenBy(r => r.RequestVfxHeight).ThenBy(r => BtcAttestStore.OrderTagOf(r.Ref), StringComparer.Ordinal).Select(r => r.Ref).ToList();
                var tried = rows.Where(r => BtcAttestStore.Withdrawal(r.Ref) is { } now && now.WaitingReason != r.WaitingReason).Select(r => r.Ref).ToList();
                Assert.NotEmpty(tried);
                Assert.All(tried, r => Assert.True(order.IndexOf(r) < 100, $"{r} tried, at {order.IndexOf(r)} of the retry's order"));
            }
            finally { RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// Rows tied on every number of their place in an order (held since, asked at): written from the height, they are taken by their tags,
        /// whatever order they were written in; written below it (no tag), by their refs in ordinal order, whatever order the store's
        /// collation gives refs of punctuation and letters. Which rows a block takes is the same on every system.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task RowsTiedOnTheirPlace_AreTakenByTheirTags_OrBelowTheHeightByTheirRefsInOrdinalOrder_NotTheStoresOrder(bool fromTheHeight, bool reversed)
        {
            var prior = Globals.WithdrawalMatchBudgetHeight;
            try
            {
                await Start();
                Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
                var rng = new Random(4);
                const string alphabet = "0123456789abcdefABCDEF:|.-_~ ";
                var refs = Enumerable.Range(0, 60).Select(_ => new string(Enumerable.Range(0, 6).Select(_ => alphabet[rng.Next(alphabet.Length)]).ToArray()) + "|v")
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var reference in reversed ? Enumerable.Reverse(refs) : refs)
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = reference, SmartContractUID = "v", RequestHash = Guid.NewGuid().ToString("N"), AmountSats = 1_000, RequestVfxHeight = 7,
                        State = VaultWithdrawalState.Waiting, WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = 5,
                    });
                using var counts = CountedAttestStore.Install();
                var taken = BtcAttestStore.HeldInOrder(10).Select(r => r.Ref).ToList();
                var expected = fromTheHeight ? refs.OrderBy(BtcAttestStore.OrderTagOf, StringComparer.Ordinal) : refs.OrderBy(r => r, StringComparer.Ordinal);
                Assert.Equal(expected.Take(10), taken);
                Assert.Equal(expected.Take(10), BtcAttestStore.OldestHeldOf("v", 10, _ => true).Select(r => r.Ref));
                Assert.Equal(0, counts.OverlappingQueries);
                var considered = 0;
                var page = BtcAttestStore.WaitingInRetryOrderAfter(null, 10, row =>
                {
                    Assert.NotNull(BtcAttestStore.Withdrawal(row.Ref));
                    return ++considered > 13;
                }, 40);
                Assert.Equal(expected.Take(23), page.Rows.Select(r => r.Ref));
                Assert.False(page.End);
                Assert.Equal(0, counts.OverlappingQueries);
                Assert.Equal(0, counts.OpenReaders);
            }
            finally { Globals.WithdrawalMatchBudgetHeight = prior; }
        }

        /// <summary>
        /// Many waiting rows at a high rate that nothing can pay, on a vault with no coins, and one row at a low rate on a vault that has
        /// them, behind them in the retry's order (with exit parts this retry does not try in front of all, when asked): the 30th block
        /// starts a pass and each block goes on from its kept place, so the row behind is tried, and fixed, within a few blocks. Read from
        /// the top every 30 blocks, it was never reached. A node restarted halfway tries the same rows in the same blocks.
        /// </summary>
        [Theory]
        [InlineData(false, false, 1_700, 12)]
        [InlineData(true, false, 1_700, 12)]
        [InlineData(false, true, 1_700, 12)]
        [InlineData(false, false, 400, 27)]
        [InlineData(true, false, 400, 27)]
        [InlineData(false, true, 400, 27)]
        public async Task FromTheHeight_The30thBlocksRetry_IsAPassThatGoesOnFromItsPlace_SoARowBehindManyUnpayableOnesIsTried(
            bool exitsInFront, bool restart, int budget, int bound)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                // After the first block the pass shares the start with held rows. A quarter of 1,700
                // covers a vault read (25) and 50 tries including matching (8 each). With 400, the
                // first block advances 50 places and a share of 100 then advances ten per block.
                BudgetFrom(true, blockBudget: budget);
                var empty = await CreateVault(Tip + 1, keyHolders: Signers);
                var paying = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(paying.Script, 50_000_000));
                await ValidThenApply(Tip + 1, TransferTo(paying.Uid, 0.4M, Signers[0]));
                var honest = RequestBy(Signers[0], paying.Uid, 100_000, 2);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                await ValidThenApply(Tip + 1, honest);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                var honestRow = Row(honest, paying.Uid);
                honestRow.WaitingReason = "the vault's coins are held by withdrawals still moving"; // waits for a takeover: only the retry tries it
                honestRow.HeldSinceVfxHeight = null;
                BtcAttestStore.SaveWithdrawal(honestRow);
                VaultWithdrawalRow Unpayable(int i, bool exit) => new()
                {
                    Ref = $"{(exit ? "e" : "u")}{i:x6}|{empty.Uid}", SmartContractUID = empty.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                    AmountSats = 50_000_000, FeeRate = 500, RequestVfxHeight = Tip, State = VaultWithdrawalState.Waiting, WaitingReason = "coins", IsBridgeExit = exit,
                    ExitBurnHash = exit ? "0x" + Guid.NewGuid().ToString("N") : null,
                    DestinationScriptHex = "0014" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant(),
                };
                for (var i = 0; i < 300; i++) BtcAttestStore.SaveWithdrawal(Unpayable(i, false));
                if (exitsInFront) for (var i = 0; i < 150; i++) BtcAttestStore.SaveWithdrawal(Unpayable(i, true));
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
                var blocks = 0;
                while (Row(honest, paying.Uid).State == VaultWithdrawalState.Waiting && blocks < bound)
                {
                    if (restart && blocks == 2) { KeptPaymentsCache.ForgetAll(); BtcAttestStore.RebuildPaymentSizes(); }
                    await Apply(Tip + 1);
                    blocks++;
                }
                Assert.Equal(VaultWithdrawalState.Pinned, Row(honest, paying.Uid).State);
                Assert.InRange(blocks, 2, bound);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// The held rows are read as a pass too: each block's start goes on from the place kept in the state, as far as its budget can try,
        /// and starts again from the longest held at the end. Held rows that stay held (the budget spent) do not keep the rows behind them
        /// from being read: 250 held rows at 100 a block are all read in three blocks.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_TheHeldRowsAreReadAsAPass_EveryOneWithinTheBlocksItTakesToReadThemAll()
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true, blockBudget: 400); // 100 tries a block
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0 || (Tip + 2) % BtcAttestRules.TakeRetryBlocks == 0 || (Tip + 3) % BtcAttestRules.TakeRetryBlocks == 0
                       || (Tip + 4) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                var rows = Enumerable.Range(0, 250).Select(i => new VaultWithdrawalRow
                {
                    Ref = $"{i:x6}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                    AmountSats = 50_000_000, FeeRate = 5, RequestVfxHeight = Tip - 1, State = VaultWithdrawalState.Waiting,
                    WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = Tip - 1 - i % 7,
                    DestinationScriptHex = "0014" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant(),
                }).ToList();
                foreach (var row in rows) BtcAttestStore.SaveWithdrawal(row);
                var order = rows.Select(BtcAttestStore.HeldOrderKey).OrderBy(k => k, StringComparer.Ordinal).ToList();
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000; // every held row stays held
                await Apply(Tip + 1);
                Assert.Equal(order[99], BtcAttestStore.GetMeta()!.HeldPassAfter);
                await Apply(Tip + 1);
                Assert.Equal(order[199], BtcAttestStore.GetMeta()!.HeldPassAfter);
                await Apply(Tip + 1);
                Assert.Null(BtcAttestStore.GetMeta()!.HeldPassAfter); // the end: the next block starts again from the longest held
            }
            finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; RestoreBudgetHeights(prior); }
        }
    }
}
