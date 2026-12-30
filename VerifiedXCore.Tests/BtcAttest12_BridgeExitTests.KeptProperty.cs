using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Short random histories of bridge exits on both sides of WithdrawalMatchBudgetHeight: two vaults, exits over one or both, each to an
    /// address of its own, payments of a vault's key that pay a part (reported with the report's budget spent or not, the block's budget
    /// spent or not), holders' cancels, the burns' refunds asked for, blocks passing with 30th blocks among them, windows running out.
    /// After every step and every block: no exit part waits unheld while a payment kept for its vault would settle it, and no part paid
    /// on Bitcoin before it closed is refunded, by rule or with its burn (what Bitcoin paid and what was refunded never more than asked).
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>Seeds 1 to 8 on every run; VFX_EXIT_KEPT_SEEDS="from-to" replaces them.</summary>
        public static IEnumerable<object[]> ExitKeptSeeds()
        {
            var (from, to) = (1, 8);
            if (Environment.GetEnvironmentVariable("VFX_EXIT_KEPT_SEEDS")?.Split('-') is { Length: 2 } range) (from, to) = (int.Parse(range[0]), int.Parse(range[1]));
            for (var seed = from; seed <= to; seed++) yield return new object[] { seed };
        }

        private sealed class AskedExit
        {
            public string Burn = "", Address = "";
            public long Sats;
            public List<(string Vault, string LockId, long Sats)> Parts = new();
            /// <summary>Per vault: the block whose report kept the payment made for that part, and its transaction.</summary>
            public Dictionary<string, (long At, string Txid)> Paid = new(StringComparer.Ordinal);
            /// <summary>Per vault: the Bitcoin block the payment made for that part is in (a rewind above it takes it back).</summary>
            public Dictionary<string, long> PaidInBitcoinBlock = new(StringComparer.Ordinal);
            public long? RefundedAt;
        }

        [Theory]
        [MemberData(nameof(ExitKeptSeeds))]
        public async Task RandomExitHistories_NoPartWaitsUnheldWhileAKeptPaymentPaysIt_NorIsPaidAndRefunded(int seed)
        {
            var rng = new Random(seed);
            var fromTheHeight = seed % 2 == 0;
            var log = new List<string>();
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride);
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
            // What payments of its vault the store kept, standing, when each row was closed unpaid: a part paid by one of them was refunded.
            var keptWhenClosed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            BtcWithdrawals.OnClosingForTests = (row, db) =>
                keptWhenClosed[row.Ref] = BtcAttestStore.PaymentsOf(row.SmartContractUID, db).Where(p => !p.Dropped).Select(p => p.Txid).ToHashSet(StringComparer.Ordinal);
            try
            {
                BtcWithdrawalSigner.SettleBlocksOverride = 10;
                await Start();
                if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)
                    VerifiedXCore.Data.BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new List<VfxTx>() });
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                var vaults = new List<(string Uid, Script Script)>();
                for (var v = 0; v < (BtcWithdrawals.LargeVaultUnitsForTests != null ? 4 : 2); v++)
                {
                    var vault = await CreateVault(Tip + 1);
                    for (var c = 0; c < 4; c++) await Deposit(vault.Script, 600_000);
                    vaults.Add((vault.Uid, vault.Script));
                }
                Globals.ExitHolderControlHeight = Tip + 1;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitCancelBeforePinHeight, Globals.VreeActivationHeight) = (1, 1, 1, 1);
                Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
                var exits = new List<AskedExit>();
                var (paidWhileHeld, cancelsTaken, refunds) = (0, 0, 0);
                // With large vaults: three of the four start large, kept payments of nothing open on them (spends of their key to elsewhere).
                async Task PayNothingOpen((string Uid, Script Script) vault)
                {
                    var coin = BtcAttestStore.CoinsOf(vault.Uid).Where(c => c.Status == VaultCoinStatus.Unspent && c.ValueSats >= 20_000).OrderBy(_ => rng.Next()).FirstOrDefault();
                    if (coin == null) return;
                    var split = coin.Outpoint.LastIndexOf(':');
                    var pay = Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) },
                        (new Key().PubKey.WitHash.ScriptPubKey, 5_000L), (vault.Script, coin.ValueSats - 6_000));
                    await Report(_btc.Mine(pay));
                }
                if (BtcWithdrawals.LargeVaultUnitsForTests != null)
                    foreach (var vault in vaults.Take(3))
                        for (var k = 0; k < 1 + rng.Next(3); k++) await PayNothingOpen(vault);

                VaultWithdrawalRow? PartOf(AskedExit e, string vault) =>
                    VBTCBridgeBtcExitState.GetByBurnHash(e.Burn) is { } record ? BtcAttestStore.Withdrawal(BtcWithdrawals.ExitRefOf(record, vault)) : null;

                static long FloorOf(IEnumerable<VaultPin> pins) =>
                    pins.Where(p => !p.IsRelease && p.DestinationSats > 0).Select(p => p.DestinationSats).DefaultIfEmpty(0).Min();
                // The floor where the block's report reads it: the part's own fixed transactions before the block, and the one the block's
                // start may have fixed it on (its first new pin). Read before the block alone, a part fixed at that start was counted as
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
                    string Fail(string what) => $"seed {seed} ({(fromTheHeight ? "from" : "below")} the height), after {after} at block {Tip}: {what}.\n  {string.Join("\n  ", log.TakeLast(25))}";
                    foreach (var e in exits)
                    {
                        foreach (var (vault, _, _) in e.Parts)
                        {
                            var part = PartOf(e, vault);
                            if (part == null) continue;
                            if (part.State == VaultWithdrawalState.Waiting && BtcWithdrawals.HeldSince(part) == null && BtcWithdrawals.KeptPaymentThatPaysForTests(part, Tip) is { } txid)
                                Assert.True(false, Fail($"exit {e.Burn[..10]}'s part on {vault[..6]} waits unheld ({part.WaitingReason}) while kept payment {txid} pays it"));
                            // Every close of a part unpaid is heard by the check, whichever way it is made.
                            if (part.State is VaultWithdrawalState.Cancelled or VaultWithdrawalState.Expired or VaultWithdrawalState.Void && !keptWhenClosed.ContainsKey(part.Ref))
                                Assert.True(false, Fail($"exit {e.Burn[..10]}'s part on {vault[..6]} closed {part.State} without the check hearing of it ({part.WaitingReason})"));
                            if (e.Paid.TryGetValue(vault, out var paid))
                            {
                                if (part.State is VaultWithdrawalState.Cancelled or VaultWithdrawalState.Expired or VaultWithdrawalState.Void
                                    && keptWhenClosed.TryGetValue(part.Ref, out var keptThen) && keptThen.Contains(paid.Txid))
                                    Assert.True(false, Fail($"exit {e.Burn[..10]}'s part on {vault[..6]} was paid on Bitcoin ({paid.Txid}, block {paid.At}) and closed {part.State} at {part.ClosedAtVfxHeight}{(part.ExitRefundedAtVfxHeight > 0 ? ", refunded by rule" : "")} ({part.WaitingReason}); pins {string.Join(",", part.Pins.Select(p => $"{p.Txid[..8]}{(p.Dead ? " dead" : "")} on {string.Join("+", p.Inputs.Select(i => i[..8]))} dest {p.DestinationSats}"))}; reopened {part.ReopenedAtBitcoinHeight}; share {part.ShortfallShareSats}; payment kept {BtcAttestStore.PaymentsOf(vault).Where(p => p.Txid == paid.Txid).Select(p => $"seen {p.SeenAtVfxHeight} claimed {p.ClaimedByRef} dropped {p.Dropped} spends {string.Join("+", p.Inputs.Select(i => i[..8]))} outputs {string.Join("/", p.Outputs.Select(o => o.Sats))}").FirstOrDefault() ?? "no"}; other parts {string.Join(",", e.Parts.Where(x => x.Vault != vault).Select(x => PartOf(e, x.Vault)).Select(o => o == null ? "-" : $"{o.State}"))}"));
                                // The burn refunded after a payment the chain knew of while the part was open (one closed at the start of the
                                // block whose report then kept the payment was closed before it).
                                if (e.RefundedAt > paid.At && (part.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned || part.ClosedAtVfxHeight > paid.At))
                                    Assert.True(false, Fail($"exit {e.Burn[..10]}'s part on {vault[..6]} was paid on Bitcoin ({paid.Txid}, block {paid.At}) and its burn refunded at {e.RefundedAt} (part {part.State} at {part.ClosedAtVfxHeight}, cancel taken at {part.CancelRequestedAtVfxHeight}, reason {part.WaitingReason}; payment kept {BtcAttestStore.PaymentsOf(vault).Where(p => p.Txid == paid.Txid).Select(p => $"seen {p.SeenAtVfxHeight} claimed {p.ClaimedByRef}").FirstOrDefault() ?? "no"})"));
                            }
                        }
                    }
                }

                async Task InABlock(Func<Task> step, bool budgetSpent, bool reportOverBudget = false)
                {
                    if (budgetSpent) BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                    if (reportOverBudget) BtcWithdrawals.ReportBudgetForTests = 0;
                    try { await step(); }
                    finally { (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null); }
                }

                const long lastBlock = 560;
                for (var step = 0; step < 30 && Tip < lastBlock; step++)
                {
                    var kind = rng.Next(100);
                    var spent = rng.Next(2) == 0;
                    if (kind < 30)
                    {
                        // An exit over one vault or both, to an address of its own; mostly in a block whose budget is spent (held, so its
                        // holder can still cancel it).
                        spent = rng.Next(4) > 0;
                        var over = vaults.Count > 2 ? vaults.Where(_ => rng.Next(2) == 0).DefaultIfEmpty(vaults[rng.Next(vaults.Count)]).ToList()
                            : rng.Next(3) == 0 ? vaults : new List<(string Uid, Script Script)> { vaults[rng.Next(2)] };
                        var parts = new List<(string Vault, string LockId, long Sats)>();
                        foreach (var v in over)
                        {
                            var sats = 100_000L + 1_000 * rng.Next(0, 50);
                            var (ok, lockWhy) = await Verify(SignedBy(Minter, Minter.Address, VerifiedXCore.Models.TransactionType.VBTC_V2_BRIDGE_LOCK,
                                new { Function = "VBTCBridgeLock()", ContractUID = v.Uid, LockId = "probe", Amount = sats / 100_000_000M, AmountSats = sats, EvmDestination = "0x" + new string('a', 40) }), Tip + 1);
                            if (!ok) { log.Add($"{Tip}: exit refused: lock on {v.Uid[..6]}: {lockWhy}"); continue; }
                            parts.Add((v.Uid, await Lock(v.Uid, sats / 100_000_000M), sats));
                        }
                        if (parts.Count == 0) continue;
                        var burn = NewBurn();
                        var address = new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.Main).ToString();
                        var total = parts.Sum(p => p.Sats);
                        VerifiedXCore.Data.DbContext.DB_BtcAttest.GetCollection<BurnAttestationRow>(BurnAttestations.Collection).Insert(new BurnAttestationRow
                        {
                            Id = $"{ConsensusMessageFormatter.NormalizeHash(burn)}|{BurnAttestations.BtcExit}", BurnHash = burn, BurnType = BurnAttestations.BtcExit,
                            AmountSats = total, Destination = address, Burner = HolderAddress, RecordedAtHeight = Tip,
                        });
                        var data = JObject.Parse(Exit(burn, address, parts.Select(p => (p.LockId, p.Vault, p.Sats / 100_000_000M)).ToArray()).Data);
                        data["BaseBurner"] = HolderAddress;
                        var exitTx = SignedBy(Caster, Caster.Address, VerifiedXCore.Models.TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true);
                        var (exitOk, why) = await Verify(exitTx, Tip + 1);
                        if (!exitOk) { log.Add($"{Tip}: exit refused: {why}"); continue; }
                        await InABlock(() => Apply(Tip + 1, exitTx), spent);
                        exits.Add(new AskedExit { Burn = burn, Address = address, Sats = total, Parts = parts });
                        log.Add($"{Tip}: exit {burn[..10]} of {total} over {parts.Count} vault(s){(spent ? " (budget spent)" : "")}");
                    }
                    else if (kind < 55)
                    {
                        // A payment of a vault's key that pays an exit's part, mostly one still waiting.
                        var open = exits.SelectMany(e => e.Parts.Where(p => !e.Paid.ContainsKey(p.Vault)).Select(p => (Exit: e, Part: p, Row: PartOf(e, p.Vault))))
                            .Where(x => x.Row is { State: VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned }).ToList();
                        if (open.Count == 0) continue;
                        var waitingOnes = open.Where(x => x.Row!.State == VaultWithdrawalState.Waiting).ToList();
                        var pick = waitingOnes.Count > 0 && rng.Next(5) > 0 ? waitingOnes[rng.Next(waitingOnes.Count)] : open[rng.Next(open.Count)];
                        var vault = vaults.Single(v => v.Uid == pick.Part.Vault);
                        var coins = BtcAttestStore.CoinsOf(vault.Uid).Where(c => c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned && c.ValueSats >= pick.Part.Sats + 2_000).ToList();
                        if (coins.Count == 0) continue;
                        if (pick.Row!.State == VaultWithdrawalState.Waiting && BtcWithdrawals.HeldSince(pick.Row) != null) paidWhileHeld++;
                        var coin = coins[rng.Next(coins.Count)];
                        var split = coin.Outpoint.LastIndexOf(':');
                        var paidSats = pick.Part.Sats - 1_000;
                        var pay = Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) },
                            (BitcoinAddress.Create(pick.Exit.Address, Network.Main).ScriptPubKey, paidSats), (vault.Script, coin.ValueSats - paidSats - 1_000));
                        var overBudget = fromTheHeight && rng.Next(2) == 0;
                        var minedAt = _btc.Mine(pay);
                        await InABlock(() => Report(minedAt), spent, overBudget);
                        // Counted as its payment only when it pays at least what the part's own fixed transactions pay it (the chain's floor):
                        // one below that is a key holder giving Bitcoin away, which settles nothing.
                        if (paidSats >= FloorAtTheReport(pick.Row!, BtcAttestStore.Withdrawal(pick.Row!.Ref)))
                        {
                            pick.Exit.Paid[pick.Part.Vault] = (Tip, pay.GetHash().ToString());
                            pick.Exit.PaidInBitcoinBlock[pick.Part.Vault] = minedAt;
                        }
                        log.Add($"{Tip}: payment of exit {pick.Exit.Burn[..10]}'s part on {vault.Uid[..6]}{(overBudget ? " (report over its budget)" : "")}{(spent ? " (budget spent)" : "")}");
                    }
                    else if (kind < 72)
                    {
                        // The holder cancels an exit, mostly a held one a payment was made for.
                        if (exits.Count == 0) continue;
                        var paidOnes = exits.Where(e => e.Paid.Count > 0 && e.Parts.Any(p => PartOf(e, p.Vault) is { State: VaultWithdrawalState.Waiting })).ToList();
                        var e = paidOnes.Count > 0 && rng.Next(4) > 0 ? paidOnes[rng.Next(paidOnes.Count)] : exits[rng.Next(exits.Count)];
                        var cancel = Control(e.Burn, BtcWithdrawals.CancelAction);
                        var (ok, why) = await Verify(cancel, Tip + 1);
                        if (ok) { await InABlock(() => Apply(Tip + 1, cancel), spent); cancelsTaken++; }
                        log.Add($"{Tip}: holder's cancel of {e.Burn[..10]} {(ok ? "taken" : "refused: " + why)}{(spent ? " (budget spent)" : "")}");
                    }
                    else if (kind < 80)
                    {
                        // The burn's refund asked for, for an exit its holder cancelled.
                        var cancelled = exits.Where(e => e.RefundedAt == null && BtcWithdrawals.ExitControlOf(e.Burn)?.Cancelled == true).ToList();
                        if (cancelled.Count == 0) continue;
                        var e = cancelled[rng.Next(cancelled.Count)];
                        var refund = Refund(e.Burn, e.Sats, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason);
                        var (ok, why) = await Verify(refund, Tip + 1);
                        if (ok) { await Apply(Tip + 1, refund); e.RefundedAt = Tip; refunds++; }
                        log.Add($"{Tip}: refund of {e.Burn[..10]} {(ok ? "mined" : "refused: " + why)}");
                    }
                    else if (kind < 84 && largeSize != null)
                    {
                        // A kept payment of nothing open: a vault grows (and becomes large, or stays so).
                        var vault = vaults[rng.Next(vaults.Count)];
                        await InABlock(() => PayNothingOpen(vault), spent);
                        log.Add($"{Tip}: payment of nothing open on {vault.Uid[..6]}");
                    }
                    else if (kind < 88 && fromTheHeight)
                    {
                        // The order a held exit is open to: a payment of its held part kept (the report over its budget, the block's budget
                        // spent), then its holder's cancel in the next block, before that block's start could try it.
                        var held = exits.SelectMany(e => e.Parts.Where(p => !e.Paid.ContainsKey(p.Vault)).Select(p => (Exit: e, Part: p, Row: PartOf(e, p.Vault))))
                            .Where(x => x.Row is { State: VaultWithdrawalState.Waiting } r && BtcWithdrawals.HeldSince(r) != null && BtcWithdrawals.ExitControlOf(x.Exit.Burn)?.Cancelled != true).ToList();
                        if (held.Count == 0) continue;
                        var pick = held[rng.Next(held.Count)];
                        var vault = vaults.Single(v => v.Uid == pick.Part.Vault);
                        var coins = BtcAttestStore.CoinsOf(vault.Uid).Where(c => c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned && c.ValueSats >= pick.Part.Sats + 2_000).ToList();
                        if (coins.Count == 0) continue;
                        var coin = coins[rng.Next(coins.Count)];
                        var split = coin.Outpoint.LastIndexOf(':');
                        var paidSats = pick.Part.Sats - 1_000;
                        var pay = Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..split]), uint.Parse(coin.Outpoint[(split + 1)..])) },
                            (BitcoinAddress.Create(pick.Exit.Address, Network.Main).ScriptPubKey, paidSats), (vault.Script, coin.ValueSats - paidSats - 1_000));
                        var minedAt = _btc.Mine(pay);
                        await InABlock(() => Report(minedAt), true, true);
                        // Counted as its payment only when it pays at least what the part's own fixed transactions pay it (the chain's floor):
                        // one below that is a key holder giving Bitcoin away, which settles nothing.
                        if (paidSats >= FloorAtTheReport(pick.Row!, BtcAttestStore.Withdrawal(pick.Row!.Ref)))
                        {
                            pick.Exit.Paid[pick.Part.Vault] = (Tip, pay.GetHash().ToString());
                            pick.Exit.PaidInBitcoinBlock[pick.Part.Vault] = minedAt;
                        }
                        paidWhileHeld++;
                        Check($"payment of held exit {pick.Exit.Burn[..10]}");
                        var cancel = Control(pick.Exit.Burn, BtcWithdrawals.CancelAction);
                        var (ok, why) = await Verify(cancel, Tip + 1);
                        if (ok) { await InABlock(() => Apply(Tip + 1, cancel), true); cancelsTaken++; }
                        log.Add($"{Tip}: held exit {pick.Exit.Burn[..10]} paid, then its holder's cancel {(ok ? "taken" : "refused: " + why)}");
                    }
                    else if (kind < 91)
                    {
                        // Bitcoin drops its last block or two of the attested chain for a longer branch: the payments in them are dropped
                        // (and with them what this history counts as paid), settled rows paid by them reopened.
                        // Above the last payment's block: there are events to take back.
                        var lastPaid = exits.SelectMany(e => e.PaidInBitcoinBlock.Values).DefaultIfEmpty(0).Max();
                        if (lastPaid <= 0) continue;
                        var shared = lastPaid - 1;
                        await Reorganise(shared);
                        foreach (var e in exits)
                            foreach (var vault in e.PaidInBitcoinBlock.Where(p => p.Value > shared).Select(p => p.Key).ToList())
                            {
                                e.Paid.Remove(vault);
                                e.PaidInBitcoinBlock.Remove(vault);
                            }
                        log.Add($"{Tip}: Bitcoin rewound above {shared}");
                    }
                    else if (kind < 95)
                    {
                        if (largeSize != null && rng.Next(3) == 0)
                        {
                            // The vaults go from large to ordinary, or back, between blocks (as a vault's payments grow past the size, or leave its window).
                            BtcWithdrawals.LargeVaultUnitsForTests = BtcWithdrawals.LargeVaultUnitsForTests == 10_000 ? largeSize : 10_000;
                            log.Add($"{Tip}: vaults large above {BtcWithdrawals.LargeVaultUnitsForTests}");
                        }
                        var blocks = (int)Math.Min(1 + rng.Next(12), lastBlock - Tip);
                        for (var b = 0; b < blocks; b++) { await InABlock(() => Apply(Tip + 1), rng.Next(3) == 0); Check($"block {Tip}"); }
                        log.Add($"{Tip}: {blocks} blocks passed");
                    }
                    else
                    {
                        var end = Math.Min(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 2, lastBlock);
                        while (Tip < end) { await InABlock(() => Apply(Tip + 1), rng.Next(3) == 0); Check($"block {Tip}"); }
                        log.Add($"{Tip}: windows ran out");
                    }
                    Check(log.LastOrDefault() ?? "start");
                }
                // A node that builds the sums whole now calls the same vaults large as this one, which kept them in step.
                var inStep = BtcAttestStore.PaymentSizesForTests().Kept;
                BtcAttestStore.RebuildPaymentSizes();
                Assert.Equal(inStep, BtcAttestStore.PaymentSizesForTests().Kept);
                // Every row matched on what a read of the store gives, however much was kept.
                Assert.True(BtcWithdrawals.KeptMismatchesForTests.Count == 0, $"seed {seed}: {string.Join("; ", BtcWithdrawals.KeptMismatchesForTests.Take(3))}");
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "exit-kept-property-seeds.log"),
                    $"seed {seed} {(fromTheHeight ? "from" : "below")}{(largeSize is { } large ? $", large above {large} ({BtcWithdrawals.LargeTurnsForTests!.Count} turns)" : "")}: {exits.Count} exits ({log.Count(l => l.Contains("exit refused"))} refused{log.Where(l => l.Contains("exit refused")).Select(l => ": " + l).FirstOrDefault()}), {exits.Sum(e => e.Paid.Count)} parts paid ({paidWhileHeld} while held), {cancelsTaken} holders' cancels taken, {refunds} burns refunded\n");
            }
            finally
            {
                (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests, BtcWithdrawals.CheckKeptAgainstStoreForTests) = (null, null, false);
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.CheckFixesAgainstKeptForTests, BtcWithdrawals.OnClosingForTests) = (null, false, null);
                marigold();
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                    Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride) = prior;
            }
        }
    }
}
