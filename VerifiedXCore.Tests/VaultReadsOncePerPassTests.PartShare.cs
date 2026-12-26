using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A large vault's part counts its settlements (each as a fix, a coin written for every coin its payment spent) against a share of its
    /// own, a fifth of the block's budget, at least one row a part: a part that settles costly rows block after block leaves the rest of
    /// the budget to every other vault, whose withdrawal beside it is fixed in its own block.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task ALargeVaultsPartSettlingCostlyRows_LeavesTheBlocksBudgetToAnotherVaultsWithdrawal_InEachBlock()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                var large = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(large.Script, 100_000_000));
                await ValidThenApply(Tip + 1, TransferTo(large.Uid, 0.9M, Signers[0]));
                var spent = BtcAttestStore.FreeCoinsOf(large.Uid).Single();
                await MineAndReport(Spending(spent, (Elsewhere(), 100_000_000 - 1_000))); // no coins: its rows are settled by kept payments only
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 8).Select(_ => (other.Script, 1_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(other.Uid, 0.05M, Signers[1]));
                while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
                string NewAddress() => new NBitcoin.Key().PubKey.GetAddress(NBitcoin.ScriptPubKeyType.Segwit, NBitcoin.Network.Main).ToString();
                var requests = Enumerable.Range(0, 20).Select(i => RequestTo(Signers[0], large.Uid, 30_000 + 1_000 * i, 5, NewAddress())).ToList();
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                await ValidThenApply(Tip + 1, requests.ToArray());
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                // Each row paid by a kept payment of 200 coins: a settlement counts 125 + 20 x 200. Written in the last block (a part ends before
                // the payments written in its own block).
                var n = 0;
                VerifiedXCore.Data.StateWriteContext.SetHeight(Tip);
                foreach (var row in requests.Select(r => Row(r, large.Uid)))
                {
                    var k = n++;
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{large.Uid}|{k}")).ToString(), SmartContractUID = large.Uid, TxHex = "",
                        Inputs = Enumerable.Range(0, 200).Select(i => NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"in|{k}|{i}")).ToString() + ":0").ToList(),
                        InputSats = row.AmountSats - 1_100 + 1_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                        Outputs = new List<BtcTxOutput> { new() { ScriptHex = row.DestinationScriptHex!, Sats = row.AmountSats - 1_100 } },
                    });
                }
                VerifiedXCore.Data.StateWriteContext.Clear();
                var settledIn = new List<int>();
                for (var b = 0; b < 4; b++)
                {
                    var mine = RequestBy(Signers[1], other.Uid, 100_000, 5);
                    var settledBefore = requests.Count(r => Row(r, large.Uid).State == VaultWithdrawalState.Settled);
                    await ValidThenApply(Tip + 1, mine);
                    settledIn.Add(requests.Count(r => Row(r, large.Uid).State == VaultWithdrawalState.Settled) - settledBefore);
                    Assert.True(Row(mine, other.Uid).State == VaultWithdrawalState.Pinned, $"block {b}: the other vault's withdrawal {Row(mine, other.Uid).State} ({Row(mine, other.Uid).WaitingReason}); settled in the parts so far {string.Join(",", settledIn)}, part counted {BtcWithdrawals.PartCountedForTests}");
                }
                Assert.True(settledIn.Sum() > 0, "nothing settled");
                Assert.True(settledIn.Max() < 20, $"one part settled them all: {string.Join(",", settledIn)}");
            }
            finally { (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null); RestoreMatchHeights(prior); }
        }
    }
}
