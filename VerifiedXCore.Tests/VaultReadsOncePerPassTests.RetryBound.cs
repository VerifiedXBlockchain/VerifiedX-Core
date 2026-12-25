using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight a 30th block's retry reads no more waiting rows than its budget can try, in its own order (exit
    /// parts first, the higher fee rate, the earlier request, the ref); the rest stay as they are for the next retries.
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
                var order = rows.OrderByDescending(r => r.FeeRate).ThenBy(r => r.RequestVfxHeight).ThenBy(r => r.Ref, StringComparer.Ordinal).Select(r => r.Ref).ToList();
                var tried = rows.Where(r => BtcAttestStore.Withdrawal(r.Ref) is { } now && now.WaitingReason != r.WaitingReason).Select(r => r.Ref).ToList();
                Assert.NotEmpty(tried);
                Assert.All(tried, r => Assert.True(order.IndexOf(r) < 100, $"{r} tried, at {order.IndexOf(r)} of the retry's order"));
            }
            finally { RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// Rows tied on every number of their place in an order (held since, asked at) are taken by their refs in ordinal order, whatever
        /// order the store's collation gives refs of punctuation and letters: which rows a block takes is the same on every system.
        /// </summary>
        [Fact]
        public async Task RowsTiedOnTheirPlace_AreTakenByTheirRefsInOrdinalOrder_NotTheStoresOrder()
        {
            await Start();
            var rng = new Random(4);
            const string alphabet = "0123456789abcdefABCDEF:|.-_~ ";
            var refs = Enumerable.Range(0, 60).Select(_ => new string(Enumerable.Range(0, 6).Select(_ => alphabet[rng.Next(alphabet.Length)]).ToArray()) + "|v").Distinct().ToList();
            foreach (var reference in refs)
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = reference, SmartContractUID = "v", RequestHash = Guid.NewGuid().ToString("N"), AmountSats = 1_000, RequestVfxHeight = 7,
                    State = VaultWithdrawalState.Waiting, WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = 5,
                });
            var taken = BtcAttestStore.HeldInOrder(10).Select(r => r.Ref).ToList();
            Assert.Equal(refs.OrderBy(r => r, StringComparer.Ordinal).Take(10), taken);
        }
    }
}
