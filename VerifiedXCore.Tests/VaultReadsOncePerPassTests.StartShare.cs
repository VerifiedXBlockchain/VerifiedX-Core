using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight the work a block's start does for rows of earlier blocks (the 30th block's retry pass, the held vaults'
    /// matching, a large vault's part) counts against one half of the block's budget together: the other half is left for the block's own
    /// requests. Sixty vaults whose kept payments each cost a vault's whole share to match, half with rows waiting for coins (the retry) and
    /// half getting new requests each block (held, then matched at the next start); one more vault with free coins and nothing kept, whose
    /// holder asks for one withdrawal a block: each of those is fixed in its own block, and the retry still ends.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>One kept payment of the vault's that pays nothing open: <paramref name="outputs"/> outputs of nothing, written in the last block.</summary>
        private static void KeptWideOn(string vault, int outputs, int n)
        {
            StateWriteContext.SetHeight(Globals.LastBlock.Height);
            try
            {
                BtcAttestStore.SavePayment(new VaultPaymentRow
                {
                    Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault}|wide|{n}")).ToString(), SmartContractUID = vault, TxHex = "",
                    Inputs = new List<string> { new string('e', 64) + ":" + n }, InputSats = 10_000, BitcoinHeight = 1, SeenAtVfxHeight = Globals.LastBlock.Height,
                    Outputs = Enumerable.Range(0, outputs).Select(_ => new BtcTxOutput { ScriptHex = "", Sats = 0 }).ToList(),
                });
            }
            finally { StateWriteContext.Clear(); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task HeldRequestsWithFreeCoinsAndNoKeptPayments_LeaveHalfForThisBlocksRequest(bool fromTheHeight)
        {
            const int budget = 800;
            var prior = BudgetHeights();
            var started = BtcWithdrawals.PinBudgetStartsUsedForTests;
            try
            {
                await Start();
                var earlier = await CreateVault(Tip + 1, keyHolders: Signers);
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 20).Select(_ => (earlier.Script, 100_000L)).ToArray()));
                await MineAndReport(Pay(other.Script, 200_000));
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0 || (Tip + 2) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);

                BudgetFrom(false, blockBudget: budget);
                var held = Enumerable.Range(0, 12).Select(i => Request(earlier.Uid, 10_000, i + 2)).ToArray();
                BtcWithdrawals.PinBudgetStartsUsedForTests = budget;
                try { await ValidThenApply(Tip + 1, held); }
                finally { BtcWithdrawals.PinBudgetStartsUsedForTests = started; }
                Assert.All(held, t => Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(t, earlier.Uid).WaitingReason));

                Globals.WithdrawalMatchBudgetHeight = Tip + (fromTheHeight ? 1 : 2);
                var fresh = Request(other.Uid, 10_000, 2);
                await ValidThenApply(Tip + 1, fresh);
                Assert.Contains(held, t => Row(t, earlier.Uid).State == VaultWithdrawalState.Pinned);
                Assert.Contains(held, t => Row(t, earlier.Uid).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason);
                if (fromTheHeight)
                {
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(fresh, other.Uid).State);
                    // The last quarter of the start is kept for other vaults.
                    Assert.True(BtcWithdrawals.StartWorkUsedForTests >= budget / 2 * 3 / 4);
                    Assert.InRange(BtcWithdrawals.PinBudgetUsedForTests - BtcWithdrawals.StartWorkUsedForTests, 1L, budget / 2L);

                    // With no new requests all of the work must count exactly once at the start.
                    var pinned = held.Count(t => Row(t, earlier.Uid).State == VaultWithdrawalState.Pinned);
                    await Apply(Next(retry: false));
                    Assert.True(held.Count(t => Row(t, earlier.Uid).State == VaultWithdrawalState.Pinned) > pinned);
                    Assert.True(BtcWithdrawals.StartWorkUsedForTests > 0);
                    Assert.Equal(BtcWithdrawals.PinBudgetUsedForTests, BtcWithdrawals.StartWorkUsedForTests);
                }
                else
                {
                    Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(fresh, other.Uid).WaitingReason);
                    Assert.Equal(0L, BtcWithdrawals.StartWorkUsedForTests);
                }
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task TheRetryHeldVaultsAndAPart_CountAgainstOneHalf_SoAnotherVaultsWithdrawalIsFixedInItsOwnBlock_AndTheRetryEnds()
        {
            const int vaults = 60, waitingEach = 4, newEach = 30, blocks = 10;
            var prior = BudgetHeights();
            var priorLarge = BtcWithdrawals.LargeVaultUnitsForTests;
            try
            {
                await Start();
                BudgetFrom(true, blockBudget: 5_000); // a vault's share 500, the start's half 2,500
                var made = new List<(string Uid, NBitcoin.Script Script)>();
                for (var v = 0; v < vaults; v++)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script); // its coin held: every later request waits for coins
                    made.Add((vault.Uid, vault.Script));
                }
                var victim = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 40).Select(_ => (victim.Script, 1_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(victim.Uid, blocks * 0.001M, Signers[0]));
                // Each vault's kept payment counts more than its share to read (9,000 outputs: 564 units).
                for (var v = 0; v < vaults; v++) KeptWideOn(made[v].Uid, 9_000, v);
                // Rows waiting for coins on the first half, a few a block (each is tried and matched), the retry's order going from vault to vault.
                var waiting = Enumerable.Range(0, waitingEach).SelectMany(r => Enumerable.Range(0, vaults / 2).Select(i => (Vault: made[i].Uid, Rate: 5L + waitingEach * vaults - (r * vaults + i)))).ToList();
                foreach (var some in waiting.Chunk(4))
                {
                    while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                    await ValidThenApply(Tip + 1, some.Select(a => Request(a.Vault, 200_000, a.Rate)).ToArray());
                }
                // A part waiting at the periodic retry gives the retry a quarter of the block.
                // Without it the retry can now pass over every deferred window in a single block.
                var large = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(large.Script, 200_000));
                while ((Tip + 2) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 1_000;
                KeptWideOn(large.Uid, 18_000, vaults);
                await ValidThenApply(Tip + 1, Request(large.Uid, 10_000, 2));
                Assert.Equal(large.Uid, Assert.Single(BtcAttestStore.FirstInTurns(1)).SmartContractUID);
                var late = new List<string>();
                var retrying = 0;
                for (var b = 0; b < blocks; b++)
                {
                    var own = RequestBy(Signers[0], victim.Uid, 100_000, 10);
                    var others = Enumerable.Range(0, newEach).Select(i => Request(made[vaults / 2 + (b * newEach + i) % (vaults / 2)].Uid, 10_000, 5));
                    await ValidThenApply(Tip + 1, new[] { own }.Concat(others).ToArray());
                    if (BtcAttestStore.GetMeta()!.RetryPassAfter != null) retrying++;
                    if (Row(own, victim.Uid).State != VaultWithdrawalState.Pinned)
                        late.Add($"block {Tip}: {Row(own, victim.Uid).State} ({Row(own, victim.Uid).WaitingReason}); start counted {BtcWithdrawals.StartWorkUsedForTests}, block {BtcWithdrawals.PinBudgetUsedForTests}");
                }
                Assert.True(late.Count == 0, "the other vault's withdrawals were not fixed in their own blocks:\n" + string.Join("\n", late));
                Assert.NotEmpty(BtcAttestStore.WithdrawalsHeldByPinBudget()); // the new requests' vaults were held and matched at the starts
                // And the retry ends: a try on these vaults counts a vault's share (a tenth of the budget) and a little more, so a quarter of the
                // budget tries two rows a block at least, the half (with nothing else waiting) four; W waiting rows take at most W / 2 blocks.
                var rows = BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Waiting).Count;
                var more = 0;
                while (BtcAttestStore.GetMeta()!.RetryPassAfter != null && more < rows / 2 + 2) { await Apply(Tip + 1); more++; }
                Assert.True(BtcAttestStore.GetMeta()!.RetryPassAfter == null, $"the retry has not ended after {more} blocks with {rows} rows waiting");
                Assert.True(retrying >= blocks - 1, $"the retry was under way in {retrying} of {blocks} blocks");

                // Track each ordinary row left held by the pass. Use only non-periodic blocks so
                // another full retry cannot mask a row which never gets its turn from the held list.
                var held = BtcAttestStore.WithdrawalsHeldByPinBudget()
                    .Where(r => r.SmartContractUID != large.Uid).Select(r => r.Ref).ToHashSet(StringComparer.Ordinal);
                Assert.NotEmpty(held);
                var pending = new HashSet<string>(held, StringComparer.Ordinal);
                for (var i = 0; i < rows && pending.Count > 0; i++)
                {
                    await Apply(Next(retry: false));
                    pending.IntersectWith(BtcAttestStore.WithdrawalsHeldByPinBudget().Select(r => r.Ref));
                }
                Assert.Empty(pending);
                foreach (var reference in held)
                {
                    var row = BtcAttestStore.Withdrawal(reference)!;
                    Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                    Assert.Null(BtcWithdrawals.HeldSince(row));
                }
            }
            finally
            {
                BtcWithdrawals.LargeVaultUnitsForTests = priorLarge;
                RestoreBudgetHeights(prior);
            }
        }
    }
}
