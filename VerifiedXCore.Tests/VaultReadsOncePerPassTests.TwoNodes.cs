using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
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

        /// <summary>No kept payment is claimed for two rows: each settled row's payment settled it alone, and names it as its claimer.</summary>
        private static void NoPaymentClaimedTwice()
        {
            var settled = BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Settled).Where(r => r.SettledTxid != null).ToList();
            foreach (var twice in settled.GroupBy(r => (r.SmartContractUID, r.SettledTxid)).Where(g => g.Count() > 1))
                Assert.True(false, $"block {Tip}: payment {twice.Key.SettledTxid} settled {twice.Count()} rows");
            foreach (var row in settled)
                if (BtcAttestStore.Payment(row.SettledTxid!, row.SmartContractUID) is { } payment && payment.ClaimedByRef != null && payment.ClaimedByRef != row.Ref)
                    Assert.True(false, $"block {Tip}: payment {row.SettledTxid} settled {row.Ref} and is claimed by {payment.ClaimedByRef}");
        }

        /// <summary>A cancel and a fee raise of the first waiting rows by ref, judged for the next block (and no payment claimed twice).</summary>
        private async Task<string> CancelsAndRaisesJudged()
        {
            NoPaymentClaimedTwice();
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
            // The S3C vault's pool announces itself outside blocks: made before the recording, its state is in the snapshot the nodes start from.
            var s3c = await VaultOfKeys(1);
            await MineAndReport(Pay(s3c.Script, 3_000_000));
            foreach (var who in Signers.Take(3)) await ValidThenApply(Tip + 1, TransferTo(s3c.Uid, 0.009M, who));
            await MineAndReport(Spending(BtcAttestStore.FreeCoinsOf(s3c.Uid).Single(), (Elsewhere(), 2_999_000L)));
            await BeginRecording();
            BtcWithdrawals.PinOrderForTests = new();
            // Shares of a short vault left out: the S3C vault's coins are gone (so it may be moved and re-keyed by turns), and with shares its
            // rows' would be all they ask for, no payment paying them.
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (long.MaxValue, 1);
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
            BtcWithdrawals.CheckFixesAgainstKeptForTests = true; // no row fixed, cancelled or expired while a kept payment pays it, read afresh
            BtcWithdrawals.FixMismatchesForTests.Clear();
            // An S3C vault beside them, on a stream of its own (the others' steps stay those of the seed): its coins gone, its rows wait, its
            // owner moves and re-keys it, its kept payments are written outside blocks: some to a new key's address before its re-key, and one
            // payment for two rows that ask for the same amount to the same address.
            var side = new Random(seed * 7_919 + 1);
            var s3cAsked = new List<(string Hash, string Address, long Sats, V Who)>();
            var pairs = new List<(string Uid, NBitcoin.Script Script, string Address, long Sats, List<string> Hashes)>();
            var kept = 0;
            void KeepOnS3C(params (string Script, long Sats)[] outputs)
            {
                var n = kept++;
                OutsideABlock(() =>
                {
                    StateWriteContext.SetHeight(Globals.LastBlock.Height);
                    try
                    {
                        BtcAttestStore.SavePayment(new VaultPaymentRow
                        {
                            Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{s3c.Uid}|side|{n}")).ToString(), SmartContractUID = s3c.Uid, TxHex = "",
                            Inputs = new List<string> { new string('9', 64) + ":" + n }, InputSats = outputs.Sum(o => o.Sats) + 1_000, BitcoinHeight = 1, SeenAtVfxHeight = Globals.LastBlock.Height,
                            Outputs = outputs.Select(o => new BtcTxOutput { ScriptHex = o.Script, Sats = o.Sats }).ToList(),
                        });
                    }
                    finally { StateWriteContext.Clear(); }
                });
            }
            async Task SideStep()
            {
                var sk = side.Next(100);
                if (sk < 20)
                {
                    var (address, sats) = (AnyAddress(), 20_000L + 1_000 * side.Next(0, 10));
                    var txs = Enumerable.Range(0, 2 + side.Next(2)).Select(i =>
                    {
                        var who = Signers[side.Next(3)];
                        var to = i < 2 ? address : AnyAddress(); // the first two ask for the same
                        var tx = RequestTo(who, s3c.Uid, sats, 2 + side.Next(0, 20), to);
                        s3cAsked.Add((tx.Hash, to, sats, who));
                        return tx;
                    }).ToArray();
                    var valid = new List<VfxTx>();
                    foreach (var tx in txs) if ((await Verify(tx, Tip + 1)).Ok) valid.Add(tx);
                    if (valid.Count > 0) await Spent(() => ValidThenApply(Tip + 1, valid.ToArray()));
                }
                else if (sk < 35)
                {
                    var open = s3cAsked.Where(a => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, s3c.Uid)) is { State: VaultWithdrawalState.Waiting }).ToList();
                    if (open.Count == 0) return;
                    var a = open[side.Next(open.Count)];
                    KeepOnS3C((ScriptOf(a.Address).ToHex(), a.Sats - 500), (BtcAttestStore.ScriptRowForVault(s3c.Uid)!.ScriptHex, 1_000));
                    await Apply(Tip + 1);
                }
                else if (sk < 50)
                {
                    var move = VBTCService.BuildS3CVaultMoveTx(s3c.Uid, Minter.Address, _pool.Select(p => p.Address));
                    move.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
                    if (!(await Verify(move, Tip + 1)).Ok) return;
                    await ValidThenApply(Tip + 1, move);
                    var (proof, address) = CeremonyWithAddress(BtcAttestStore.ScriptRowForVault(s3c.Uid)!, s3c.Uid);
                    if (side.Next(2) == 0) { KeepOnS3C((ScriptOf(address).ToHex(), 546), (Elsewhere().ToHex(), 5_000)); await Apply(Tip + 1); } // the new key paid before its re-key
                    var rekey = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, new BtcRekey { ContractUID = s3c.Uid, DKGProof = proof }.ToCanonicalJson());
                    if ((await Verify(rekey, Tip + 1)).Ok) await ValidThenApply(Tip + 1, rekey);
                }
                else if (sk < 60) { KeepOnS3C((Elsewhere().ToHex(), 5_000)); await Apply(Tip + 1); }
                else if (sk < 68)
                {
                    // Two rows of an ordinary vault asking for the same amount to the same address, held in one block.
                    var vault = vaults[side.Next(vaults.Count)];
                    var (address, sats) = (AnyAddress(), 20_000L + 1_000 * side.Next(0, 10));
                    var txs = new[] { Signers[0], Signers[1] }.Select(who => RequestTo(who, vault.Uid, sats, 2 + side.Next(0, 20), address)).ToArray();
                    var valid = new List<VfxTx>();
                    foreach (var tx in txs) if ((await Verify(tx, Tip + 1)).Ok) valid.Add(tx);
                    if (valid.Count == 0) return;
                    await Spent(() => ValidThenApply(Tip + 1, valid.ToArray()));
                    pairs.Add((vault.Uid, vault.Script, address, sats, valid.Select(t => t.Hash).ToList()));
                }
                else if (sk < 76 && pairs.Count > 0)
                {
                    // One payment for such a pair: one row is paid by it, never both.
                    var (uid, script, address, sats, _) = pairs[side.Next(pairs.Count)];
                    var coin = BtcAttestStore.CoinsOf(uid).Where(c => c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned && c.ValueSats >= sats + 1_000).OrderBy(c => c.Outpoint, StringComparer.Ordinal).FirstOrDefault();
                    if (coin == null) return;
                    await Over(() => MineAndReport(Spending(coin, (ScriptOf(address), sats - 500), (script, coin.ValueSats - sats))));
                }
            }
            async Task Spent(Func<Task> step) { BtcWithdrawals.PinBudgetStartsUsedForTests = 2_000; try { await step(); } finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; } }
            async Task Over(Func<Task> step) { BtcWithdrawals.ReportBudgetForTests = 0; try { await step(); } finally { BtcWithdrawals.ReportBudgetForTests = null; } }
            const long lastBlock = 560;
            for (var step = 0; step < 45 && Tip < lastBlock; step++)
            {
                await SideStep();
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
            // What a node matching afresh says: no row was closed unpaid or fixed while a kept payment paid it, and no payment paid two rows.
            Assert.True(BtcWithdrawals.FixMismatchesForTests.Count == 0, $"seed {seed}: {string.Join("; ", BtcWithdrawals.FixMismatchesForTests.Take(3))}");
            var twice = vaults.Select(v => v.Uid).Append(s3c.Uid).SelectMany(v => BtcAttestStore.WithdrawalsOf(v, VaultWithdrawalState.Settled))
                .Where(r => r.SettledTxid != null).GroupBy(r => (r.SmartContractUID, r.SettledTxid)).Where(g => g.Count() > 1).ToList();
            Assert.True(twice.Count == 0, $"seed {seed}: one payment settled two rows: {string.Join("; ", twice.Select(g => g.Key.SettledTxid))}");
            // Of each pair, at most one row paid by the payment made for them.
            foreach (var (uid, _, _, _, hashes) in pairs)
            {
                var paid = hashes.Select(h => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(h, uid))!).Where(r => r.State == VaultWithdrawalState.Settled && r.SettledTxid != null).ToList();
                Assert.True(paid.Select(r => r.SettledTxid).Distinct().Count() == paid.Count, $"seed {seed}: one payment paid both rows of a pair");
                PairsPaid += paid.Count;
            }
            HistoryFigures = (s3cAsked.Count(a => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, s3c.Uid)) is { State: VaultWithdrawalState.Settled }), BtcAttestStore.ScriptRowCountForVault(s3c.Uid) - 1, kept);
        }

        /// <summary>Of the last turns history: the S3C vault's rows settled, its re-keys and the payments kept on it outside blocks.</summary>
        private static (int Settled, int Rekeys, int Kept) HistoryFigures;
        private static int PairsPaid;

        [Theory]
        [MemberData(nameof(TwoNodeSeeds))]
        public async Task TwoNodes_ApplyTheSameHistoryOfLargeVaultTurns_AlikeAfterEveryBlock_HoweverLittleTheSecondKnows(int seed)
        {
            var prior = SettingsNow();
            var priorMatch = DevnetMatchHeights();
            try
            {
                (BtcWithdrawals.PassRowsForTests, BtcWithdrawals.TurnUnitsForTests, BtcWithdrawals.TurnWorkForTests, BtcWithdrawals.MarkUnitsForTests) = (2, 2, 40, 4);
                BtcWithdrawals.ReadTurnEachTimeForTests = false;
                var before = BtcAttestStore.TurnLookupsForTests;
                await LargeVaultTurnsHistory(seed);
                var liveReads = BtcAttestStore.TurnLookupsForTests - before;
                var blocks = RecordedBlocks!;
                RecordedBlocks = null;
                var fixedInOrder = BtcWithdrawals.PinOrderForTests!;
                BtcWithdrawals.PinOrderForTests = new();
                // ApplyAgain restores the switches before every block. Keep the original recording
                // for the node that forgets its in-memory answers.
                var plainBlocks = blocks.Select(b => (b.Block, ReadingTurnsEachTime(b.Settings))).ToList();
                before = BtcAttestStore.TurnLookupsForTests;
                var plain = await ApplyAgain(plainBlocks, RecordedTipBefore, CancelsAndRaisesJudged, null);
                var plainReads = BtcAttestStore.TurnLookupsForTests - before;
                Assert.True(plainReads > liveReads, $"seed {seed}: {plainReads} plain turn reads, {liveReads} live");
                BtcWithdrawals.ReadTurnEachTimeForTests = false;
                Assert.Equal(fixedInOrder, BtcWithdrawals.PinOrderForTests);
                BtcWithdrawals.PinOrderForTests = null;
                // Applied again by a plain node from the recording's first state, the blocks leave what the test's own run left.
                var unlike = FirstDifference(blocks, RecordedStates, plain.States);
                Assert.True(unlike == null, $"seed {seed}: applied again, the blocks do not leave what they did in the run that made them, at {unlike}");
                var little = await ApplyAgain(blocks, RecordedTipBefore, CancelsAndRaisesJudged, new Random(seed));
                var found = FirstDifference(blocks, plain.AfterEach, little.AfterEach);
                var turns = blocks.Count(b => b.Block.Height % BtcAttestRules.TakeRetryBlocks == 0);
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "two-node-seeds.log"),
                    $"seed {seed}: {blocks.Count} blocks ({turns} 30th), turn reads {liveReads} live and {plainReads} plain, S3C settled {HistoryFigures.Settled} re-keys {HistoryFigures.Rekeys} kept {HistoryFigures.Kept}, pair rows paid so far {PairsPaid}, {(found == null ? "alike" : "differ")}; {little.Steps.Count(x => x.Contains("other order"))} reorders, {little.Steps.Count(x => x.Contains("back to"))} restores: {string.Join("; ", little.Steps.Where(x => x.Contains("back to")))}\n");
                Assert.True(found == null, $"seed {seed} ({blocks.Count} blocks): the node that knows little differs at {found}\n  its steps: {string.Join("; ", little.Steps)}");
            }
            finally { BtcWithdrawals.PinOrderForTests = null; BtcWithdrawals.ReadTurnEachTimeForTests = false; RecordedBlocks = null; Use(prior); RestoreMatchHeights(priorMatch); (BtcWithdrawals.ReportBudgetForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null); }
        }
    }
}
