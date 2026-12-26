using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Short random histories on both sides of WithdrawalMatchBudgetHeight: several vaults, requests to addresses of their own, payments of
    /// a vault's key that pay one (reported with the report's budget spent or not, the block's budget spent or not), payments that pay
    /// nothing, cancels, blocks passing (30th blocks and takeovers of stopped withdrawals among them), windows running out, deposits.
    /// After every step: no withdrawal waits unheld while a payment Bitcoin shows for its vault would settle it, and none paid on
    /// Bitcoin before it closed is refunded (paid and refunded never more than asked).
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>Seeds 1 to 12 on every run; VFX_KEPT_SEEDS="from-to" (for example "1-300") replaces them.</summary>
        public static IEnumerable<object[]> KeptPropertySeeds()
        {
            var (from, to) = (1, 12);
            if (Environment.GetEnvironmentVariable("VFX_KEPT_SEEDS")?.Split('-') is { Length: 2 } range) (from, to) = (int.Parse(range[0]), int.Parse(range[1]));
            for (var seed = from; seed <= to; seed++) yield return new object[] { seed };
        }

        private VfxTx RequestTo(V from, string vault, long sats, long feeRate, string btcAddress)
        {
            var tx = new VfxTx
            {
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = from.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = btcAddress, Amount = sats / 100_000_000M, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        private sealed class Asked
        {
            public string Vault = "", Hash = "", Address = "";
            public long Sats;
            public long? PaidAtVfxHeight; // the block whose report kept (or settled by) the payment made for it
            public string? PaidTxid;
        }

        [Theory]
        [MemberData(nameof(KeptPropertySeeds))]
        public async Task RandomHistories_NoWithdrawalWaitsUnheldWhileAKeptPaymentPaysIt_NorIsPaidAndRefunded(int seed)
        {
            var rng = new Random(seed);
            var fromTheHeight = seed % 2 == 0;
            var log = new List<string>();
            // What is kept in memory: as it comes, nothing (every read from the store), or a little of each (vaults let go and read again).
            (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests) = (seed % 3) switch { 1 => (1L, 1L), 2 => (200_000L, 200_000L), _ => ((long?)null, (long?)null) };
            // The other rules for withdrawals and exits that devnet runs, from block 1 (without them an exit whose last pinned part is
            // voided fails as a whole, the takeover rule unset, though another part is paid by a payment kept two blocks before).
            var marigold = MarigoldExitRulesFromOne();
            BtcWithdrawals.CheckKeptAgainstStoreForTests = true;
            BtcWithdrawals.KeptMismatchesForTests.Clear();
            // From the height, one seed in two has large vaults (a size low enough that vaults move between large and ordinary): matched at
            // their turns and on their marks.
            BtcWithdrawals.LargeVaultUnitsForTests = fromTheHeight && seed % 4 == 0 ? 1 + (seed / 4) % 4 : null;
            var largeSize = BtcWithdrawals.LargeVaultUnitsForTests;
            BtcWithdrawals.CheckFixesAgainstKeptForTests = true;
            BtcWithdrawals.FixMismatchesForTests.Clear();
            BtcWithdrawals.LargeTurnsForTests = new();
            var waitingForTurn = new Dictionary<string, long>(StringComparer.Ordinal);
            // What payments of its vault the store kept, standing, when each row was closed unpaid: a row paid by one of them was refunded.
            var keptWhenClosed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            BtcWithdrawals.OnClosingForTests = (row, db) =>
                keptWhenClosed[row.Ref] = BtcAttestStore.PaymentsOf(row.SmartContractUID, db).Where(p => !p.Dropped).Select(p => p.Txid).ToHashSet(StringComparer.Ordinal);
            var prior = BudgetHeights();
            BtcAttestRules.StuckPinBlocksOverride = 40; // pinned withdrawals stop moving within a history: takeovers happen
            try
            {
                await Start();
                BudgetFrom(fromTheHeight, blockBudget: 3_000);
                var vaults = new List<(string Uid, Script Script)>();
                for (var v = 0; v < 3; v++)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script);
                    await MineAndReport(Pay(null, Enumerable.Range(0, 1 + rng.Next(2)).Select(_ => (vault.Script, 60_000L)).ToArray()));
                    foreach (var who in Signers.Take(3)) await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.02M, who));
                    vaults.Add((vault.Uid, vault.Script));
                }
                var asked = new List<Asked>();
                var (paidWaiting, paidHeld, cancelsHeld, cancelsClosed) = (0, 0, 0, 0);
                // With large vaults: two of the three start large, kept payments of nothing open on them.
                if (largeSize != null)
                    foreach (var vault in vaults.Take(2))
                        for (var k = 0; k < 1 + rng.Next(3); k++)
                        {
                            var coin = BtcAttestStore.CoinsOf(vault.Uid).Where(c => c.Status == VaultCoinStatus.Unspent && c.ValueSats >= 20_000).OrderBy(_ => rng.Next()).FirstOrDefault();
                            if (coin != null) await MineAndReport(Spending(coin, (Elsewhere(), 5_000L), (vault.Script, coin.ValueSats - 6_000)));
                        }

                static long FloorOf(IEnumerable<VaultPin> pins) =>
                    pins.Where(p => !p.IsRelease && p.DestinationSats > 0).Select(p => p.DestinationSats).DefaultIfEmpty(0).Min();
                // The floor where the block's report reads it: the row's own fixed transactions before the block, and the one the block's
                // start may have fixed it on (its first new pin). Read before the block alone, a row fixed at that start was counted as
                // paid by a payment below its new transaction's, which by rule settles nothing.
                static long FloorAtTheReport(VaultWithdrawalRow before, VaultWithdrawalRow? after) =>
                    FloorOf(before.Pins.Concat(after?.Pins.Skip(before.Pins.Count).Take(1) ?? Enumerable.Empty<VaultPin>()));

                void Check(string after)
                {
                    var (keptSizes, countedSizes) = BtcAttestStore.PaymentSizesForTests();
                    // Never fixed on coins, cancelled or expired while a kept payment pays it.
                    Assert.True(BtcWithdrawals.FixMismatchesForTests.Count == 0, $"seed {seed}, after {after} at block {Tip}: {string.Join("; ", BtcWithdrawals.FixMismatchesForTests.Take(3))}\n  {string.Join("\n  ", log.TakeLast(25))}");
                    // A row held for its large vault's turn has one within a few blocks: one vault a block, the one that waited longest.
                    var stillWaiting = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var (uid, _) in vaults)
                        foreach (var row in BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Waiting))
                            if (BtcWithdrawals.HeldSince(row) != null && BtcWithdrawals.WaitsForTurnForTests(row, Tip + 1))
                            {
                                stillWaiting.Add(row.Ref);
                                if (!waitingForTurn.TryGetValue(row.Ref, out var since)) waitingForTurn[row.Ref] = Tip;
                                else Assert.True(Tip - since <= vaults.Count + 3, $"seed {seed}, after {after} at block {Tip}: {row.Ref} has waited for its vault's turn since {since} (turns {string.Join(",", BtcWithdrawals.LargeTurnsForTests!.TakeLast(8).Select(t => $"{t.Height}:{t.Vault[..6]}"))})");
                            }
                    foreach (var gone in waitingForTurn.Keys.Where(k => !stillWaiting.Contains(k)).ToList()) waitingForTurn.Remove(gone);
                    Assert.True(keptSizes == countedSizes, $"seed {seed}, after {after} at block {Tip}: the vaults' payment sums are not a count of the payments");
                    foreach (var (uid, _) in vaults)
                        foreach (var row in BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Waiting))
                        {
                            if (row.IsSweep || BtcWithdrawals.HeldSince(row) != null) continue;
                            if (BtcWithdrawals.KeptPaymentThatPaysForTests(row, Tip) is { } txid)
                                Assert.True(false, $"seed {seed} ({(fromTheHeight ? "from" : "below")} the height), after {after} at block {Tip}: {row.Ref} waits unheld ({row.WaitingReason}) while kept payment {txid} pays it.\n  {string.Join("\n  ", log.TakeLast(25))}");
                        }
                    foreach (var a in asked.Where(a => a.PaidAtVfxHeight != null))
                    {
                        var row = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault))!;
                        if (row.State is VaultWithdrawalState.Cancelled or VaultWithdrawalState.Expired or VaultWithdrawalState.Void or VaultWithdrawalState.Released && !keptWhenClosed.ContainsKey(row.Ref))
                            Assert.True(false, $"seed {seed}, after {after}: {row.Ref} closed {row.State} without the check hearing of it ({row.WaitingReason})");
                        // Closed unpaid while the store kept the payment made for it (recorded at the moment it closed, whatever the order in its block).
                        if (row.State is VaultWithdrawalState.Cancelled or VaultWithdrawalState.Expired or VaultWithdrawalState.Void
                            && keptWhenClosed.TryGetValue(row.Ref, out var keptThen) && keptThen.Contains(a.PaidTxid!))
                            Assert.True(false, $"seed {seed} ({(fromTheHeight ? "from" : "below")} the height), after {after} at block {Tip}: {row.Ref} was paid on Bitcoin ({a.PaidTxid}, block {a.PaidAtVfxHeight}) and closed {row.State} at {row.ClosedAtVfxHeight}, refunded.\n  {string.Join("\n  ", log.TakeLast(25))}");
                        if (row.State == VaultWithdrawalState.Settled && row.SettledTxid != a.PaidTxid)
                            Assert.True(false, $"seed {seed}: {row.Ref} settled by {row.SettledTxid}, not the payment made for it {a.PaidTxid}");
                    }
                }

                // Blocks whose start, or whose budget once a report is in, may be spent by others' work.
                async Task InABlock(Func<Task> step, bool budgetSpent)
                {
                    if (budgetSpent) BtcWithdrawals.PinBudgetStartsUsedForTests = 3_000;
                    try { await step(); }
                    finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; }
                }

                // A history stays inside the reports' first epoch (600 blocks: its signer set).
                const long lastBlock = 560;
                for (var step = 0; step < 30 && Tip < lastBlock; step++)
                {
                    var kind = rng.Next(100);
                    var spent = rng.Next(2) == 0;
                    var vault = vaults[rng.Next(vaults.Count)];
                    if (kind < 30)
                    {
                        var who = Signers[rng.Next(3)];
                        var address = new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.Main).ToString();
                        var sats = 20_000L + 2_000 * rng.Next(0, 16);
                        var tx = RequestTo(who, vault.Uid, sats, 2 + rng.Next(0, 30), address);
                        var at = Tip + 1;
                        if (!(await Verify(tx, at)).Ok) continue;
                        await InABlock(() => ValidThenApply(at, tx), spent);
                        asked.Add(new Asked { Vault = vault.Uid, Hash = tx.Hash, Address = address, Sats = sats });
                        log.Add($"{Tip}: request {sats} on {vault.Uid[..6]}{(spent ? " (budget spent)" : "")}");
                    }
                    else if (kind < 50)
                    {
                        // A payment of the vault's key that pays a request of it: on one of its coins, free or held.
                        var open = asked.Where(a => a.Vault == vault.Uid && a.PaidTxid == null
                            && BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault)) is { State: VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned }).ToList();
                        var coins = BtcAttestStore.CoinsOf(vault.Uid).Where(c => c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned && c.ValueSats >= 21_000).ToList();
                        if (open.Count == 0 || coins.Count == 0) continue;
                        // Mostly one still waiting: the case where a payment can be kept unmatched.
                        var waitingOnes = open.Where(o => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(o.Hash, o.Vault))!.State == VaultWithdrawalState.Waiting).ToList();
                        var a = waitingOnes.Count > 0 && rng.Next(5) > 0 ? waitingOnes[rng.Next(waitingOnes.Count)] : open[rng.Next(open.Count)];
                        var coin = coins.Where(c => c.ValueSats >= a.Sats + 1_000).OrderBy(_ => rng.Next()).FirstOrDefault();
                        if (coin == null) continue;
                        var before = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault))!;
                        if (before.State == VaultWithdrawalState.Waiting) { paidWaiting++; if (BtcWithdrawals.HeldSince(before) != null) paidHeld++; }
                        var paid = a.Sats - 500;
                        var pay = Spending(coin, (BitcoinAddress.Create(a.Address, Network.Main).ScriptPubKey, paid), (vault.Script, coin.ValueSats - paid - 500));
                        var overBudget = fromTheHeight && rng.Next(2) == 0;
                        if (overBudget) BtcWithdrawals.ReportBudgetForTests = 0;
                        try { await InABlock(() => MineAndReport(pay), spent); }
                        finally { BtcWithdrawals.ReportBudgetForTests = null; }
                        // Counted as its payment only when it pays at least what the row's own fixed transactions pay it where the report reads
                        // them (the chain's floor, from TakeoverPayoutBoundHeight): one below that is a key holder giving Bitcoin away, which settles nothing.
                        if (paid >= FloorAtTheReport(before, BtcAttestStore.Withdrawal(before.Ref))) (a.PaidTxid, a.PaidAtVfxHeight) = (pay.GetHash().ToString(), Tip);
                        log.Add($"{Tip}: payment of {a.Hash[..8]} on {vault.Uid[..6]}{(overBudget ? " (report over its budget)" : "")}{(spent ? " (block's budget spent)" : "")}");
                    }
                    else if (kind < 55)
                    {
                        var coins = BtcAttestStore.CoinsOf(vault.Uid).Where(c => c.Status == VaultCoinStatus.Unspent && c.ValueSats >= 20_000).ToList();
                        if (coins.Count == 0) continue;
                        var coin = coins[rng.Next(coins.Count)];
                        await InABlock(() => MineAndReport(Spending(coin, (Elsewhere(), 5_000L), (vault.Script, coin.ValueSats - 6_000))), spent);
                        log.Add($"{Tip}: payment of nothing open on {vault.Uid[..6]}");
                    }
                    else if (kind < 70)
                    {
                        var open = asked.Where(a => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault)) is { State: VaultWithdrawalState.Waiting }).ToList();
                        if (open.Count == 0) continue;
                        // Mostly one a payment was made for: the requester who paid itself and asks for its vBTC back.
                        var paidOnes = open.Where(o => o.PaidTxid != null).ToList();
                        var a = paidOnes.Count > 0 && rng.Next(4) > 0 ? paidOnes[rng.Next(paidOnes.Count)] : open[rng.Next(open.Count)];
                        var requester = Signers.First(s => s.Address == BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault))!.Requester);
                        var cancel = Cancel(requester, a.Vault, a.Hash);
                        var at = Tip + 1;
                        var (ok, why) = await Verify(cancel, at);
                        if (ok) await InABlock(() => ValidThenApply(at, cancel), spent);
                        var after = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault))!;
                        if (ok && after.State == VaultWithdrawalState.Waiting) cancelsHeld++;
                        else if (ok) cancelsClosed++;
                        log.Add($"{Tip}: cancel of {a.Hash[..8]} {(ok ? "taken" : "refused: " + why)}{(spent ? " (budget spent)" : "")}");
                    }
                    else if (kind < 85)
                    {
                        if (largeSize != null && rng.Next(3) == 0)
                        {
                            // The vaults go from large to ordinary, or back, between blocks (as a vault's payments grow past the size, or leave its window).
                            BtcWithdrawals.LargeVaultUnitsForTests = BtcWithdrawals.LargeVaultUnitsForTests == 10_000 ? largeSize : 10_000;
                            log.Add($"{Tip}: vaults large above {BtcWithdrawals.LargeVaultUnitsForTests}");
                        }
                        var blocks = (int)Math.Min(1 + rng.Next(35), lastBlock - Tip);
                        for (var b = 0; b < blocks; b++) { await InABlock(() => Apply(Tip + 1), rng.Next(4) == 0); Check($"block {Tip}"); }
                        log.Add($"{Tip}: {blocks} blocks passed");
                    }
                    else if (kind < 90)
                    {
                        var waiting = asked.Select(a => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault))).Where(r => r is { State: VaultWithdrawalState.Waiting }).ToList();
                        if (waiting.Count == 0) continue;
                        var end = Math.Min(waiting.Max(r => r!.RequestVfxHeight) + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS + 2, lastBlock);
                        while (Tip < end) { await InABlock(() => Apply(Tip + 1), rng.Next(4) == 0); Check($"block {Tip}"); }
                        log.Add($"{Tip}: windows ran out");
                    }
                    else if (kind < 96 && fromTheHeight)
                    {
                        // The two orders that need a held row: a payment of it kept while it is held, then its cancel (or the end of its
                        // window) in the next block, before the block's start could try it.
                        var heldOnes = asked.Where(a => a.PaidTxid == null && BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault)) is { State: VaultWithdrawalState.Waiting } r
                            && BtcWithdrawals.HeldSince(r) != null).ToList();
                        if (heldOnes.Count == 0)
                        {
                            // Hold the waiting ones: a 30th block whose budget is spent from its start.
                            while (Tip + 1 < lastBlock && (Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) { await Apply(Tip + 1); Check($"block {Tip}"); }
                            if (Tip + 1 >= lastBlock) continue;
                            await InABlock(() => Apply(Tip + 1), true);
                            Check($"block {Tip}");
                            log.Add($"{Tip}: a 30th block with its budget spent");
                            continue;
                        }
                        var a = heldOnes[rng.Next(heldOnes.Count)];
                        var row = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault))!;
                        var windowEnds = rng.Next(2) == 0;
                        var last = row.RequestVfxHeight + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS;
                        if (windowEnds)
                        {
                            if (last + 1 >= lastBlock) continue;
                            while (Tip + 1 < last) { await InABlock(() => Apply(Tip + 1), true); Check($"block {Tip}"); }
                        }
                        var coins = BtcAttestStore.CoinsOf(a.Vault).Where(c => c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned && c.ValueSats >= a.Sats + 1_000).ToList();
                        if (coins.Count == 0 || BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault)) is not { State: VaultWithdrawalState.Waiting } stillHeld || BtcWithdrawals.HeldSince(stillHeld) == null) continue;
                        var coin = coins[rng.Next(coins.Count)];
                        var vaultScript = vaults.Single(v => v.Uid == a.Vault).Script;
                        var pay = Spending(coin, (BitcoinAddress.Create(a.Address, Network.Main).ScriptPubKey, a.Sats - 500), (vaultScript, coin.ValueSats - a.Sats));
                        BtcWithdrawals.ReportBudgetForTests = 0;
                        try { await InABlock(() => MineAndReport(pay), true); }
                        finally { BtcWithdrawals.ReportBudgetForTests = null; }
                        (a.PaidTxid, a.PaidAtVfxHeight) = (pay.GetHash().ToString(), Tip);
                        paidWaiting++; paidHeld++;
                        Check($"payment of held {a.Hash[..8]}");
                        if (windowEnds) { await InABlock(() => Apply(Tip + 1), true); log.Add($"{Tip}: held {a.Hash[..8]} paid at the end of its window, then past it"); }
                        else
                        {
                            var cancel = Cancel(Signers.First(x => x.Address == stillHeld.Requester), a.Vault, a.Hash);
                            var at = Tip + 1;
                            var (ok, _) = await Verify(cancel, at);
                            if (ok) { await InABlock(() => ValidThenApply(at, cancel), true); cancelsHeld++; }
                            log.Add($"{Tip}: held {a.Hash[..8]} paid, then cancelled ({(ok ? "taken" : "refused")})");
                        }
                    }
                    else
                    {
                        await MineAndReport(Pay(vault.Script, 40_000 + 10_000 * rng.Next(0, 6)));
                        log.Add($"{Tip}: deposit on {vault.Uid[..6]}");
                    }
                    Check(log.LastOrDefault() ?? "start");
                }
                // A node that builds the sums whole now calls the same vaults large as this one, which kept them in step.
                var inStep = BtcAttestStore.PaymentSizesForTests().Kept;
                BtcAttestStore.RebuildPaymentSizes();
                Assert.Equal(inStep, BtcAttestStore.PaymentSizesForTests().Kept);
                // Every row matched on what a read of the store gives, however much was kept.
                Assert.True(BtcWithdrawals.KeptMismatchesForTests.Count == 0, $"seed {seed}: {string.Join("; ", BtcWithdrawals.KeptMismatchesForTests.Take(3))}");
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "kept-property-seeds.log"),
                    $"seed {seed} {(fromTheHeight ? "from" : "below")}{(largeSize is { } large ? $", large above {large} ({BtcWithdrawals.LargeTurnsForTests!.Count} turns)" : "")}: {asked.Count} requests, {asked.Count(a => a.PaidTxid != null)} paid ({paidWaiting} while waiting, {paidHeld} held), cancels {cancelsHeld} taken to its turn, {cancelsClosed} closed at once, takeovers {asked.Count(a => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault))!.Pins.Count(p => p.Dead) > 0)} rows with a dead fix; end states {string.Join(",", asked.Select(a => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(a.Hash, a.Vault))!.State).GroupBy(s => s).Select(g => $"{g.Key}={g.Count()}"))}\n");
            }
            finally
            {
                (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests, BtcWithdrawals.CheckKeptAgainstStoreForTests) = (null, null, false);
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.CheckFixesAgainstKeptForTests, BtcWithdrawals.OnClosingForTests) = (null, false, null);
                marigold();
                BtcAttestRules.StuckPinBlocksOverride = null;
                (BtcWithdrawals.ReportBudgetForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null);
                RestoreBudgetHeights(prior);
            }
        }
    }
}
