using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Random histories of large vaults (more held rows than a pass takes, parts of two payments, reports in the blocks of parts, a row of the
    /// turns paid before a 30th block, cancels taken while held, 30th blocks with their budgets spent) applied by two nodes: one as it runs,
    /// and one that knows as little as a node can (BtcAttestTestBase.ApplyAgain). After every block they hold the same rows and accounts, and
    /// judge a cancel and a fee raise of some waiting rows alike.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>One seed on every run (12, whose history meets more tied held rows than a pass takes); VFX_TWO_NODE_SEEDS="from-to" replaces it (seeds four times those).</summary>
        public static IEnumerable<object[]> TwoNodeSeeds()
        {
            var (from, to) = (3, 3);
            if (Environment.GetEnvironmentVariable("VFX_TWO_NODE_SEEDS")?.Split('-') is { Length: 2 } range) (from, to) = (int.Parse(range[0]), int.Parse(range[1]));
            for (var seed = from; seed <= to; seed++) yield return new object[] { seed * 4 };
        }

        private VfxTx RaiseFee(V from, string vault, string requestHash, long feeRate)
        {
            var tx = new VfxTx
            {
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = from.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_COIN_PIN,
                Data = JsonConvert.SerializeObject(new { Function = BtcWithdrawals.FeeBumpFunction, ContractUID = vault, WithdrawalRequestHash = requestHash, FeeRate = feeRate, Nonce = "two-nodes" }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>A cancel and a fee raise of the first waiting rows by ref, judged for the next block.</summary>
        private async Task<string> CancelsAndRaisesJudged()
        {
            var said = new List<string>();
            var waiting = BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Waiting).Where(r => !r.IsSweep && !r.IsBridgeExit)
                .OrderBy(r => r.Ref, StringComparer.Ordinal).Take(4).ToList();
            foreach (var row in waiting)
            {
                if (Signers.FirstOrDefault(s => s.Address == row.Requester) is not { } requester) continue;
                var cancel = await Verify(Cancel(requester, row.SmartContractUID, row.RequestHash), Tip + 1);
                var raise = await Verify(RaiseFee(requester, row.SmartContractUID, row.RequestHash, row.FeeRate + 3), Tip + 1);
                said.Add($"judged {row.Ref[..12]}: cancel {(cancel.Ok ? "valid" : cancel.Why)}; fee raise {(raise.Ok ? "valid" : raise.Why)}");
            }
            return string.Join("\n", said);
        }

        /// <summary>
        /// A history of large vaults' turns: requests come in bursts held in one block (tied on since when they are held, more than a pass
        /// takes), payments of some of them are kept (by reports over their budget, in blocks whose start runs a part), payments of nothing
        /// open keep the vaults large, held rows are cancelled, and blocks pass, 30th ones among them, some with their budgets spent.
        /// </summary>
        private async Task LargeVaultTurnsHistory(int seed)
        {
            var rng = new Random(seed);
            await Start();
            await BeginRecording();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            BudgetFrom(true, blockBudget: 2_000);
            BtcWithdrawals.LargeVaultUnitsForTests = 1 + rng.Next(3);
            var vaults = new List<(string Uid, NBitcoin.Script Script)>();
            for (var v = 0; v < 2 + rng.Next(2); v++)
            {
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await MineAndReport(Pay(null, Enumerable.Range(0, 2 + rng.Next(3)).Select(_ => (vault.Script, 200_000L)).ToArray()));
                foreach (var who in Signers.Take(3)) await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, who));
                vaults.Add((vault.Uid, vault.Script));
            }
            var asked = new List<(string Vault, string Hash, string Address, long Sats, V Who)>();
            async Task Spent(Func<Task> step) { BtcWithdrawals.PinBudgetStartsUsedForTests = 2_000; try { await step(); } finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; } }
            async Task Over(Func<Task> step) { BtcWithdrawals.ReportBudgetForTests = 0; try { await step(); } finally { BtcWithdrawals.ReportBudgetForTests = null; } }
            const long lastBlock = 560;
            for (var step = 0; step < 45 && Tip < lastBlock; step++)
            {
                var kind = rng.Next(100);
                var vault = vaults[rng.Next(vaults.Count)];
                var coins = BtcAttestStore.CoinsOf(vault.Uid).Where(c => c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned && c.ValueSats >= 40_000).ToList();
                if (kind < 25)
                {
                    var txs = Enumerable.Range(0, 3 + rng.Next(6)).Select(_ =>
                    {
                        var who = Signers[rng.Next(3)];
                        var address = AnyAddress();
                        var sats = 20_000L + 1_000 * rng.Next(0, 10);
                        var tx = RequestTo(who, vault.Uid, sats, 2 + rng.Next(0, 20), address);
                        asked.Add((vault.Uid, tx.Hash, address, sats, who));
                        return tx;
                    }).ToArray();
                    await Spent(() => ValidThenApply(Tip + 1, txs)); // held in one block
                }
                else if (kind < 45 && coins.Count > 0)
                {
                    var open = asked.Where(a => a.Vault == vault.Uid && a.Sats > 0 && BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault)) is { State: VaultWithdrawalState.Waiting }).ToList();
                    if (open.Count == 0) continue;
                    var a = open[rng.Next(open.Count)];
                    var coin = coins[rng.Next(coins.Count)];
                    var pay = Spending(coin, (ScriptOf(a.Address), a.Sats - 500), (vault.Script, coin.ValueSats - a.Sats));
                    if (rng.Next(2) == 0) await Over(() => MineAndReport(pay)); else await MineAndReport(pay);
                }
                else if (kind < 55 && coins.Count > 0)
                {
                    var coin = coins[rng.Next(coins.Count)];
                    await Over(() => MineAndReport(Spending(coin, (Elsewhere(), 5_000L), (vault.Script, coin.ValueSats - 6_000))));
                }
                else if (kind < 65)
                {
                    var open = asked.Where(a => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault)) is { State: VaultWithdrawalState.Waiting }).ToList();
                    if (open.Count == 0) continue;
                    var a = open[rng.Next(open.Count)];
                    var cancel = Cancel(a.Who, a.Vault, a.Hash);
                    if ((await Verify(cancel, Tip + 1)).Ok) await Spent(() => ValidThenApply(Tip + 1, cancel));
                }
                else if (kind < 70)
                {
                    while (Tip < lastBlock && (Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
                    if (Tip < lastBlock) { if (rng.Next(2) == 0) await Spent(() => Apply(Tip + 1)); else await Apply(Tip + 1); }
                }
                else if (kind < 78)
                {
                    // A row in the turns or in a pass paid by a report in the block before a 30th, another held row of its vault beside it.
                    var turning = asked.Where(a => a.Sats > 0 && BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault)) is { State: VaultWithdrawalState.Waiting } r
                        && (r.TurnKey != null || r.MatchMark is { Pass: > 0 })).ToList();
                    if (turning.Count == 0 || Tip + 30 > lastBlock) continue;
                    var a = turning[rng.Next(turning.Count)];
                    var payFrom = BtcAttestStore.CoinsOf(a.Vault).Where(c => c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned && c.ValueSats >= a.Sats + 1_000).ToList();
                    if (payFrom.Count == 0) continue;
                    while ((Tip + 3) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
                    var who = Signers[rng.Next(3)];
                    var another = RequestTo(who, a.Vault, 20_000 + 1_000 * rng.Next(0, 10), 2 + rng.Next(0, 20), AnyAddress());
                    asked.Add((a.Vault, another.Hash, "", 0, who));
                    await Spent(() => ValidThenApply(Tip + 1, another)); // held, not in the pass
                    var coin = payFrom[rng.Next(payFrom.Count)];
                    var script = vaults.Single(v => v.Uid == a.Vault).Script;
                    await MineAndReport(Spending(coin, (ScriptOf(a.Address), a.Sats - 500), (script, coin.ValueSats - a.Sats))); // the block before the 30th
                }
                else if (kind < 95)
                {
                    for (var b = 0; b < 1 + rng.Next(8) && Tip < lastBlock; b++) { if (rng.Next(3) == 0) await Spent(() => Apply(Tip + 1)); else await Apply(Tip + 1); }
                }
                else await MineAndReport(Pay(vault.Script, 200_000));
            }
        }

        [Theory]
        [MemberData(nameof(TwoNodeSeeds))]
        public async Task TwoNodes_ApplyTheSameHistoryOfLargeVaultTurns_AlikeAfterEveryBlock_HoweverLittleTheSecondKnows(int seed)
        {
            var prior = SettingsNow();
            var priorMatch = DevnetMatchHeights();
            try
            {
                (BtcWithdrawals.PassRowsForTests, BtcWithdrawals.TurnUnitsForTests, BtcWithdrawals.TurnWorkForTests, BtcWithdrawals.MarkUnitsForTests) = (2, 2, 40, 4);
                await LargeVaultTurnsHistory(seed);
                var blocks = RecordedBlocks;
                RecordedBlocks = null;
                var plain = await ApplyAgain(blocks, RecordedTipBefore, CancelsAndRaisesJudged, null);
                // Applied again by a plain node from the recording's first state, the blocks leave what the test's own run left.
                var unlike = FirstDifference(blocks, RecordedStates, plain.States);
                Assert.True(unlike == null, $"seed {seed}: applied again, the blocks do not leave what they did in the run that made them, at {unlike}");
                var little = await ApplyAgain(blocks, RecordedTipBefore, CancelsAndRaisesJudged, new Random(seed));
                var found = FirstDifference(blocks, plain.AfterEach, little.AfterEach);
                var turns = blocks.Count(b => b.Block.Height % BtcAttestRules.TakeRetryBlocks == 0);
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "two-node-seeds.log"),
                    $"seed {seed}: {blocks.Count} blocks ({turns} 30th), {(found == null ? "alike" : "differ")}; {little.Steps.Count(x => x.Contains("other order"))} reorders, {little.Steps.Count(x => x.Contains("back to"))} restores: {string.Join("; ", little.Steps.Where(x => x.Contains("back to")))}\n");
                Assert.True(found == null, $"seed {seed} ({blocks.Count} blocks): the node that knows little differs at {found}\n  its steps: {string.Join("; ", little.Steps)}");
            }
            finally { RecordedBlocks = null; Use(prior); RestoreMatchHeights(priorMatch); (BtcWithdrawals.ReportBudgetForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null); }
        }
    }
}
