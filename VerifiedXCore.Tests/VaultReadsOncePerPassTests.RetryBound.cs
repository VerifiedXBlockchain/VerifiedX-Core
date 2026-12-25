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
    }
}
