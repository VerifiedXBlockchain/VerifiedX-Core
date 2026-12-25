using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Random histories of bridge exits over large vaults (parts held in one block and taken into passes of two rows, parts paid by reports
    /// before and after the exit, holders' cancels taken while held, 30th blocks) applied by two nodes: one as it runs, and one that knows as
    /// little as a node can (BtcAttestTestBase.ApplyAgain). After every block they hold the same rows and accounts, and judge each exit's
    /// cancel and refund alike.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>One seed on every run (3, whose history meets a vault's turn row settled before a 30th block); VFX_TWO_NODE_SEEDS="from-to" replaces it.</summary>
        public static IEnumerable<object[]> TwoNodeExitSeeds()
        {
            var (from, to) = (3, 3);
            if (Environment.GetEnvironmentVariable("VFX_TWO_NODE_SEEDS")?.Split('-') is { Length: 2 } range) (from, to) = (int.Parse(range[0]), int.Parse(range[1]));
            for (var seed = from; seed <= to; seed++) yield return new object[] { seed };
        }

        private async Task<List<string>> ExitsHistory(int seed)
        {
            var rng = new Random(seed);
            BtcWithdrawalSigner.SettleBlocksOverride = 10;
            await Start();
            if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)
                VerifiedXCore.Data.BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new List<VerifiedXCore.Models.Transaction>() });
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            await BeginRecording();
            var vaults = new List<(string Uid, Script Script, List<string> Locks)>();
            for (var v = 0; v < 3; v++)
            {
                var created = await CreateVault(Tip + 1);
                await Deposit(created.Script, 1_000_000); await Deposit(created.Script, 1_000_000);
                var locks = new List<string>();
                for (var k = 0; k < 3; k++) locks.Add(await Lock(created.Uid, 0.001M));
                vaults.Add((created.Uid, created.Script, locks));
            }
            (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitCancelBeforePinHeight, Globals.VreeActivationHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1, 1, 1);
            Globals.ExitHolderControlHeight = Tip + 1;
            BtcWithdrawals.LargeVaultUnitsForTests = 1;
            (BtcWithdrawals.PassRowsForTests, BtcWithdrawals.TurnUnitsForTests) = (2, 2);
            // Payments of nothing open on each vault, several: its passes take a part a payment, over several blocks.
            foreach (var v in vaults)
                for (var k = 0; k < 4; k++)
                {
                    var coin = BtcAttestStore.FreeCoinsOf(v.Uid).OrderByDescending(c => c.ValueSats).ThenBy(c => c.Outpoint, StringComparer.Ordinal).First();
                    var at = coin.Outpoint.LastIndexOf(':');
                    await Report(_btc.Mine(Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..at]), uint.Parse(coin.Outpoint[(at + 1)..])) }, (new Key().PubKey.WitHash.ScriptPubKey, 5_000L), (v.Script, coin.ValueSats - 6_000))));
                }
            var burns = new List<string>();
            var used = new HashSet<string>(StringComparer.Ordinal);
            for (var step = 0; step < 24; step++)
            {
                var kind = rng.Next(100);
                if (kind < 25)
                {
                    // An exit over one to three vaults, held, its holder's cancel in the same block or not.
                    var over = vaults.OrderBy(_ => rng.Next()).Take(1 + rng.Next(3)).Select(v => (Lock: v.Locks.FirstOrDefault(l => !used.Contains(l)), v.Uid)).Where(x => x.Lock != null).ToList();
                    if (over.Count == 0) continue;
                    foreach (var (l, _) in over) used.Add(l!);
                    var burn = NewBurn();
                    OutsideABlock(() => AttestHoldersBurn(burn, over.Count * 100_000L));
                    while (Enumerable.Range(1, 8).Any(i => IsLook(Tip + i))) await Apply(Tip + 1);
                    BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                    var exit = HoldersExit(burn, over.Select(x => (x.Lock!, x.Uid, 0.001M)).ToArray());
                    if (rng.Next(2) == 0) await Apply(Tip + 1, exit, Control(burn, BtcWithdrawals.CancelAction)); else await Apply(Tip + 1, exit);
                    BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                    burns.Add(burn);
                }
                else if (kind < 40 && burns.Count > 0)
                {
                    var burn = burns[rng.Next(burns.Count)];
                    var cancel = Control(burn, BtcWithdrawals.CancelAction);
                    if ((await Verify(cancel, Tip + 1)).Ok) await Apply(Tip + 1, cancel);
                }
                else if (kind < 60)
                {
                    // A payment of a part still open, to the exit's address, kept by a report (over its budget now and then).
                    var open = burns.SelectMany(b => vaults.Select(v => (Burn: b, Vault: v))).Where(x => BtcAttestStore.Withdrawal(BtcWithdrawals.ExitRefOf(Record(x.Burn), x.Vault.Uid)) is { State: VaultWithdrawalState.Waiting }).ToList();
                    if (open.Count == 0) continue;
                    var (_, vault) = open[rng.Next(open.Count)];
                    if (BtcAttestStore.FreeCoinsOf(vault.Uid).Where(c => c.ValueSats >= 100_000).OrderBy(c => c.Outpoint, StringComparer.Ordinal).FirstOrDefault() is not { } coin) continue;
                    var at = coin.Outpoint.LastIndexOf(':');
                    var pay = Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..at]), uint.Parse(coin.Outpoint[(at + 1)..])) },
                        (BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey, 99_000L), (vault.Script, coin.ValueSats - 100_000));
                    if (rng.Next(2) == 0) BtcWithdrawals.ReportBudgetForTests = 0;
                    try { await Report(_btc.Mine(pay)); }
                    finally { BtcWithdrawals.ReportBudgetForTests = null; }
                }
                else if (kind < 70)
                {
                    while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
                    await Apply(Tip + 1);
                }
                else for (var b = 0; b < 1 + rng.Next(6); b++) await Apply(Tip + 1);
            }
            return burns;
        }

        [Theory]
        [MemberData(nameof(TwoNodeExitSeeds))]
        public async Task TwoNodes_ApplyTheSameHistoryOfExitsOverLargeVaults_AlikeAfterEveryBlock_HoweverLittleTheSecondKnows(int seed)
        {
            var prior = SettingsNow();
            var marigold = MarigoldExitRulesFromOne();
            try
            {
                var burns = await ExitsHistory(seed);
                var blocks = RecordedBlocks!;
                RecordedBlocks = null;
                async Task<string> Judged()
                {
                    var said = new List<string> { $"exit parts in a pass {BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Waiting).Count(r => r.IsBridgeExit && r.MatchMark is { Pass: > 0 })}" };
                    foreach (var burn in burns)
                    {
                        var cancel = await Verify(Control(burn, BtcWithdrawals.CancelAction), Tip + 1);
                        var refund = await Verify(Refund(burn, 100_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason), Tip + 1);
                        said.Add($"burn {burn[..10]}: cancel {(cancel.Ok ? "valid" : cancel.Why)}; refund {(refund.Ok ? "valid" : refund.Why)}");
                    }
                    return string.Join("\n", said);
                }
                var plain = await ApplyAgain(blocks, RecordedTipBefore, Judged, null);
                // Applied again by a plain node from the recording's first state, the blocks leave what the test's own run left.
                var unlike = FirstDifference(blocks, RecordedStates, plain.States);
                Assert.True(unlike == null, $"seed {seed}: applied again, the blocks do not leave what they did in the run that made them, at {unlike}");
                var little = await ApplyAgain(blocks, RecordedTipBefore, Judged, new Random(seed));
                var found = FirstDifference(blocks, plain.AfterEach, little.AfterEach);
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "two-node-seeds.log"),
                    $"exits seed {seed}: {blocks.Count} blocks, {burns.Count} exits, {plain.AfterEach.Count(x => System.Text.RegularExpressions.Regex.IsMatch(x, "exit parts in a pass [1-9]"))} blocks with an exit part in a pass, {(found == null ? "alike" : "differ")}; {little.Steps.Count(x => x.Contains("other order"))} reorders, {little.Steps.Count(x => x.Contains("back to"))} restores\n");
                Assert.True(found == null, $"seed {seed} ({blocks.Count} blocks, {burns.Count} exits): the node that knows little differs at {found}\n  its steps: {string.Join("; ", little.Steps)}");
            }
            finally
            {
                RecordedBlocks = null;
                Use(prior);
                marigold();
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null, null);
            }
        }
    }
}
