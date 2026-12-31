using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CoinsInValueOrderHeight a withdrawal's coins are read in value order and only those it can choose, not every free
    /// coin of its vault. The same coins are chosen as from all of them. A block's budget counts what a try really costs, so
    /// one try no longer spends it on a vault of many small coins, and a vault's held-back withdrawals are tried by fee rate
    /// and as the height draws them in turn. Through the node's own block apply.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>Free coins of the vault written as a report would leave them, under its key (<paramref name="shape"/> changes each).</summary>
        internal static void SeedCoins(string uid, string? scriptHex, int count, Func<int, long> sats, Action<VaultCoinRow, int>? shape = null, string tag = "c")
        {
            var rows = Enumerable.Range(0, count).Select(i =>
            {
                var row = new VaultCoinRow
                {
                    Outpoint = $"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{tag}-{uid}-{i}"))).ToLowerInvariant()}:{i % 12}",
                    SmartContractUID = uid, FreeOf = uid, Status = VaultCoinStatus.Unspent, ScriptHex = scriptHex, ValueSats = sats(i), CreatedInHeight = 4_000, CreditedAtVfxHeight = 1,
                };
                shape?.Invoke(row, i);
                return row;
            }).ToList();
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(rows);
            BtcAttestStore.RebuildKeyCoins();
            BtcAttestStore.RebuildHeldByKey(); // Bulk insertion bypasses SaveCoin.
            BtcAttestStore.NoteWritten();
        }

        private static string Said(BtcCanonicalTx? tx, string? reason) => tx == null ? "none: " + reason : $"{tx.Txid} {tx.TxHex} [{string.Join(",", tx.Inputs)}]";

        /// <summary>
        /// Vaults of coins drawn at random (equal values, equal blocks, coins recorded without a script, coins of a replaced key
        /// and of another vault, coins too young to spend, coins held by withdrawals that stopped moving), and withdrawals of many
        /// amounts and rates: the payment, the payment that takes held coins, and the sweep are the same transactions, with the
        /// same reasons where there is none, as when every free coin of the vault, and every coin its fixed withdrawals hold, is read.
        /// Those are stopped and moving ones, bridge exits' parts, and coins several of them hold. An amount that does not pay the fee of a
        /// transaction of one coin has none either way, and says that.
        /// </summary>
        [Fact]
        public async Task TheCoinsReadInOrder_AreTheOnesChosenFromAllOfThem()
        {
            var prior = (Globals.CoinsInValueOrderHeight, Globals.ExitPartTakeoverHeight, Globals.ReplacedKeyCoinsHeight);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 40;
                await Start();
                Globals.ExitPartTakeoverHeight = 0;
                const long height = 5_000;
                var destination = ScriptOf(BtcDest).ToHex();
                var (paid, took, swept, manyInputs, compared, belowOneFee, fromExits) = (0, 0, 0, 0, 0, 0, 0);
                for (var round = 0; round < 14; round++)
                {
                    Globals.ReplacedKeyCoinsHeight = round % 4 == 1 ? 0 : long.MaxValue;         // whether a sweep takes an exit part's coins
                    var rnd = new Random(round);
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    var first = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                    var other = await CreateVault(Tip + 1, keyHolders: Signers);
                    var current = first;
                    if (round % 2 == 1)
                    {
                        current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;                  // a second key: the first is replaced
                        (current.ScriptHex, current.Generation, current.KeyUID) = (ScriptOf(NewTaprootAddress()).ToHex(), first.Generation + 1, vault.Uid + "-g1");
                        BtcAttestStore.SaveScript(current);
                        first.RetiredAtVfxHeight = 1;
                        BtcAttestStore.SaveScript(first);
                    }
                    var values = new long[] { 330, 330, 331, 900, 5_000, 10_000, 10_000, 10_001, 60_000 };
                    var through = Meta.EventsThroughHeight;
                    void Shape(VaultCoinRow c, int i)
                    {
                        c.CreatedInHeight = rnd.Next(3) == 0 ? through - rnd.Next(0, 5) : 3_000 + rnd.Next(3);
                        if (rnd.Next(4) == 0) (c.CreatedInHeight, c.RequiredDepthAtCredit) = (through - rnd.Next(0, 30), rnd.Next(2) == 0 ? 36 : 144); // some not deep enough yet
                        if (rnd.Next(12) == 0) (c.IsCoinbase, c.CreatedInHeight) = (true, through - rnd.Next(60, 140));
                        var kind = rnd.Next(6);
                        c.ScriptHex = kind == 0 ? null : kind == 1 ? first.ScriptHex : current.ScriptHex;
                    }
                    SeedCoins(vault.Uid, null, 20 + rnd.Next(200), _ => values[rnd.Next(round % 3 == 0 ? 3 : values.Length)], Shape);
                    SeedCoins(other.Uid, null, 60, _ => values[rnd.Next(values.Length)], (c, i) => c.ScriptHex = i % 2 == 0 ? null : BtcAttestStore.ScriptRowForVault(other.Uid)!.ScriptHex, "other");
                    VaultWithdrawalRow Holder(string tag, long rate, List<string> inputs, bool moving) => new()
                    {
                        Ref = $"{tag}-{round}|{vault.Uid}", RequestHash = $"{tag}-{round}", SmartContractUID = vault.Uid, AmountSats = 20_000, FeeRate = rate,
                        RequestVfxHeight = 1, State = VaultWithdrawalState.Pinned, DestinationScriptHex = destination, Requester = Minter.Address,
                        Pins = { new VaultPin { Txid = $"{round:x32}{tag.Length:x16}{rate:x16}", Inputs = inputs, FeeRate = rate, FeeSats = 200, DestinationSats = 10_000, PinnedAtVfxHeight = moving ? height - 10 : 1 } },
                    };
                    for (var h = 0; h < 3 + rnd.Next(9); h++)
                    {
                        // Held by a withdrawal that stopped moving, some under each key; some still moving, some an exit's part.
                        var inputs = new List<string>();
                        var held = Holder($"held-{h}", 1 + h % 5, inputs, moving: h > 2 && rnd.Next(4) == 0);
                        if (h > 2 && rnd.Next(4) == 0)
                        {
                            held.IsBridgeExit = true;
                            held.FeeRate = held.Pins[0].FeeRate = rnd.Next(2) == 0 ? 3 : 30;                 // paying what the requests here can outbid, or not
                            if (rnd.Next(3) != 0) held.MinPayoutShareSats = long.MaxValue;                    // its fee cannot be raised, so it is taken from
                        }
                        // Some of them taken over by others at higher rates, themselves stopped or still moving.
                        var over = h > 2 && rnd.Next(3) == 0 ? Holder($"over-held-{h}", 2 + rnd.Next(12), inputs, moving: rnd.Next(3) == 0) : null;
                        SeedCoins(vault.Uid, h % 5 == 1 ? first.ScriptHex : current == first && rnd.Next(3) == 0 ? null : current.ScriptHex, 2 + rnd.Next(4), _ => values[rnd.Next(3, values.Length)], (c, i) =>
                        {
                            (c.Status, c.FreeOf, c.PinnedToRef) = (VaultCoinStatus.Pinned, null, held.Ref);
                            if (over != null) c.AlsoPinnedTo = new List<string> { over.Ref };
                            c.CreatedInHeight = 3_000 + rnd.Next(3);
                            inputs.Add(c.Outpoint);
                        }, $"held{h}");
                        BtcAttestStore.SaveWithdrawal(held);
                        if (over != null) BtcAttestStore.SaveWithdrawal(over);
                    }
                    Globals.CoinsInValueOrderHeight = 0;
                    await Apply(Tip + 1);                                                                    // what those coins are worth is written on their withdrawals' rows

                    foreach (var amount in new long[] { 600, 5_000, 9_999, 10_000, 10_001, 16_500, 30_000, 60_000, 61_000, 150_000, 400_000, 900_000, 5_000_000 })
                        foreach (var rate in new long[] { 1, 2, 9, 40 })
                        {
                            (string Pay, string Take) Judge(long from)
                            {
                                Globals.CoinsInValueOrderHeight = from;
                                var tx = BtcCanonicalWithdrawal.Build(vault.Uid, destination, amount, rate, height, out var why);
                                var taking = BtcCanonicalWithdrawal.BuildTaking(vault.Uid, destination, amount, rate, height, out var from2, out var whyNot);
                                if (from > height) return (Said(tx, why), Said(taking, whyNot) + string.Join(",", from2));
                                if (tx != null) paid++;
                                if (tx?.Inputs.Count > 1) manyInputs++;
                                if (taking != null) took++;
                                if (from2.Any(r => BtcAttestStore.Withdrawal(r)!.IsBridgeExit)) fromExits++;
                                return (Said(tx, why), Said(taking, whyNot) + string.Join(",", from2));
                            }
                            var (fromAll, inOrder) = (Judge(long.MaxValue), Judge(height));
                            if (BtcCanonicalWithdrawal.VSize(1) * rate > amount - BtcCanonicalWithdrawal.DustSats)
                            {
                                Assert.StartsWith("none", fromAll.Pay);
                                Assert.StartsWith("none", fromAll.Take);
                                Assert.StartsWith("none: a fee of", inOrder.Pay);
                                Assert.Equal(inOrder.Pay, inOrder.Take);
                                belowOneFee++;
                            }
                            else Assert.Equal(fromAll, inOrder);
                            compared++;
                        }
                    if (current != first)
                        foreach (var rate in new long[] { 1, 4, 10, 100 })
                        {
                            string Sweep(long from)
                            {
                                Globals.CoinsInValueOrderHeight = from;
                                var tx = BtcCanonicalWithdrawal.BuildSweep(first, current, rate, height, out var takenFrom, out var why);
                                if (tx != null && from <= height) swept++;
                                return Said(tx, why) + string.Join(",", takenFrom);
                            }
                            Assert.Equal(Sweep(long.MaxValue), Sweep(height));
                        }
                }
                Assert.True(belowOneFee > 0 && belowOneFee < compared / 3, $"{belowOneFee} of {compared} below the fee of one coin");
                Assert.True(paid > 100 && manyInputs > 30 && took > 20 && swept > 10 && fromExits > 0, $"{compared} compared: {paid} paid ({manyInputs} on several coins), {took} took held coins ({fromExits} an exit's), {swept} sweeps");
            }
            finally
            {
                (Globals.CoinsInValueOrderHeight, Globals.ExitPartTakeoverHeight, Globals.ReplacedKeyCoinsHeight) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// A vault of many small coins and many requests that nothing can pay: the block that carries them, and the retry of every
        /// waiting request, read a few of its coins between them. Before the height each read every free coin and each request
        /// sorted them all.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RequestsNoneOfAVaultsManySmallCoinsCanPay_ReadAFewOfThem_FromTheHeight(bool rule)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight);
            try
            {
                await Start();
                Globals.VaultPinBudgetHeight = 0;
                Globals.CoinsInValueOrderHeight = rule ? 0 : long.MaxValue;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 2_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                const int coinCount = 3_000;
                SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, coinCount, _ => 330);
                var requests = Enumerable.Range(0, 40).Select(i => Request(vault.Uid, 0.0001M, feeRate: 10)).ToArray(); // fifty coins cannot bear the fee
                foreach (var r in requests) Assert.True((await Verify(r, Tip + 1)).Ok);

                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1, requests);
                var inTheirBlock = counts.Documents(BtcAttestStore.Coins);
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
                // Counted: the tries, and the coins read once for all of them.
                var charged = BtcWithdrawals.PinBudgetUsedForTests;

                await AdvanceTo((Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks - 1);
                counts.Reset();
                await Apply(Tip + 1);
                var inTheRetry = counts.Documents(BtcAttestStore.Coins);
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));

                if (rule)
                {
                    Assert.True(inTheirBlock < 300 && inTheRetry < 300, $"{inTheirBlock} coins read in the requests' block, {inTheRetry} in the retry");
                    Assert.Equal(40 * BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinVaultCharge + BtcCanonicalWithdrawal.MaxInputs, charged);
                }
                else Assert.True(inTheirBlock >= coinCount && inTheRetry >= coinCount, $"{inTheirBlock} and {inTheRetry} coins read");
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = prior; }
        }

        /// <summary>
        /// A vault with more coins than the block's budget, sixty cheap requests waiting on it and five that pay more: from the
        /// height one try no longer spends the budget, and the five are fixed by the block after the one that carries them. Before
        /// it, one or two of the vault's requests were tried a block, in an order the height drew, whatever they paid.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ManyCheapRequestsOnAVaultOfManyCoins_DoNotHoldBackTheOnesThatPayMore_FromTheHeight(bool rule)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.HeldRowsTurnHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                await Start();
                Globals.VaultPinBudgetHeight = Globals.HeldRowsTurnHeight = 0;
                Globals.CoinsInValueOrderHeight = rule ? 0 : long.MaxValue;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 5_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                const int coinCount = 2_500;
                SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, coinCount, _ => 10_000);
                BtcWithdrawals.PinCoinReadBudgetForTests = coinCount - 100;                                    // under one read of all of them
                await Apply(Tip + 1, Enumerable.Range(0, 60).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 2)).ToArray());

                var paying = Enumerable.Range(0, 5).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 20)).ToArray();
                foreach (var r in paying) Assert.True((await Verify(r, Tip + 1)).Ok);
                await Apply(Tip + 1, paying);
                await Apply(Tip + 1);
                var fixedNow = paying.Count(r => Row(r, vault.Uid).State == VaultWithdrawalState.Pinned);
                if (!rule)
                {
                    Assert.True(fixedNow < paying.Length, "every one was fixed before the height too");
                    return;
                }
                Assert.Equal(paying.Length, fixedNow);
                // And the cheap ones all follow, each block's within its budget.
                for (var block = 0; block < 8; block++) await Apply(Tip + 1);
                Assert.Empty(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Waiting));
                Assert.All(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned), r => Assert.Single(r.Pins.Single().Inputs));
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.HeldRowsTurnHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        /// <summary>
        /// The budget still bounds a block: once the tries, the coins read and the coins held have spent it, the rest wait with the
        /// reason and are fixed by the next blocks, every one on coins of its own.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ABlocksFixesStopAtItsBudget_AndTheNextBlocksGoOn()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 5_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));
                SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, 200, _ => 10_000);
                // Each fix: the try, the vault's figures and its fifty largest coins read again after the fix before it, the one that covers it, the fix, and its coin held.
                const int each = BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinVaultCharge + BtcCanonicalWithdrawal.MaxInputs + 1 + BtcWithdrawals.PinSearchCharge + BtcWithdrawals.PinFixCharge + BtcWithdrawals.PinCoinWriteCharge;
                BtcWithdrawals.PinCoinReadBudgetForTests = 3 * each;
                var requests = Enumerable.Range(0, 8).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 10)).ToArray();
                await Apply(Tip + 1, requests);
                int Fixed() => requests.Count(r => Row(r, vault.Uid).State == VaultWithdrawalState.Pinned);
                Assert.Equal(3, Fixed());
                Assert.Equal(3 * each, BtcWithdrawals.PinBudgetUsedForTests);
                Assert.All(requests.Where(r => Row(r, vault.Uid).State != VaultWithdrawalState.Pinned), r => Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(r, vault.Uid).WaitingReason));
                await Apply(Tip + 1);
                Assert.Equal(6, Fixed());
                await Apply(Tip + 1);
                Assert.Equal(8, Fixed());
                Assert.Equal(8, requests.Select(r => Row(r, vault.Uid).Pins.Single().Inputs.Single()).Distinct().Count());
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        /// <summary>
        /// The order of a vault's held-back withdrawals from the height: by turns the highest fee rate and the next the height draws,
        /// each once, whichever is first changing with the block; the vaults still round by round. The same whatever the input order.
        /// </summary>
        [Fact]
        public void FromTheHeight_AVaultsHeldWithdrawals_AreTriedByFeeRateAndAsDrawnInTurn()
        {
            var prior = (Globals.CoinsInValueOrderHeight, Globals.HeldRowsTurnHeight);
            try
            {
                VaultWithdrawalRow Row(string vault, long feeRate, long requested) =>
                    new() { SmartContractUID = vault, FeeRate = feeRate, RequestVfxHeight = requested, Ref = $"{vault}|{feeRate}|{requested}" };
                var ofA = new List<VaultWithdrawalRow>
                {
                    Row("vault-a", 30, 8), Row("vault-a", 20, 9), Row("vault-a", 5, 1), Row("vault-a", 1, 2), Row("vault-a", 1, 3), Row("vault-a", 1, 4), Row("vault-a", 1, 5),
                };                                                                                                          // the highest fee rate first, then the older
                var rows = ofA.AsEnumerable().Reverse().Concat(new[] { Row("vault-b", 5, 7), Row("vault-b", 50, 6) }).ToList();
                (Globals.CoinsInValueOrderHeight, Globals.HeldRowsTurnHeight) = (100, 0);
                var firstWhenDrawn = new HashSet<string>();
                for (long height = 100; height < 300; height++)
                {
                    var order = BtcWithdrawals.HeldInTurn(rows, height).ToList();
                    Assert.Equal(order.Select(r => r.Ref), BtcWithdrawals.HeldInTurn(rows.AsEnumerable().Reverse(), height).Select(r => r.Ref));
                    Assert.Equal(rows.Count, order.Select(r => r.Ref).Distinct().Count());
                    Assert.Equal(new[] { "vault-a", "vault-b" }, order.Take(2).Select(r => r.SmartContractUID).OrderBy(v => v));
                    var inA = order.Where(r => r.SmartContractUID == "vault-a").Select(r => r.Ref).ToList();
                    for (var i = 0; i < ofA.Count; i++) Assert.True(inA.IndexOf(ofA[i].Ref) <= 2 * i + 1, $"{ofA[i].Ref} is number {inA.IndexOf(ofA[i].Ref) + 1} at {height}");
                    if (height % 2 == 0) Assert.Equal(ofA[0].Ref, inA[0]);
                    else firstWhenDrawn.Add(inA[0]);
                }
                Assert.Equal(ofA.Count, firstWhenDrawn.Count);                                                               // every one is first in some block
            }
            finally { (Globals.CoinsInValueOrderHeight, Globals.HeldRowsTurnHeight) = prior; }
        }

        /// <summary>
        /// A key with more coins too young to spend than one search looks at. A coin above them is found first and pays when the
        /// search for a smaller one stops; a coin below them that covers the amount is found by that search; coins below them that
        /// cover it only together are not reached, and the request waits and is paid once the young coins can be spent. What each
        /// look costs is counted.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_MoreYoungCoinsThanOneSearchLooksAt_HideOnlyCoinsBelowThem_AndOnlyWhileYoung()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight);
            try
            {
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                const int most = BtcCanonicalWithdrawal.MostCoinsLookedAt;
                const int held = BtcWithdrawals.PinFixCharge + BtcWithdrawals.PinCoinWriteCharge;
                var other = await CreateVault(H1 + 1, keyHolders: Signers);

                // A vault whose own large coin is held, the young coins of 50,000 sats, and the coins given.
                async Task<(string Uid, string Script)> Vault(int count, long sats)
                {
                    var made = await CreateVault(Tip + 1, keyHolders: Signers);
                    await Deposit(made.Script, 200_000_000);                                                    // more than the young ones, which the owner cannot count on
                    await Mine(Request(made.Uid, 0.001M, feeRate: 100));
                    var script = BtcAttestStore.ScriptRowForVault(made.Uid)!.ScriptHex;
                    SeedCoins(made.Uid, script, most + 100, _ => 50_000, (c, _) => (c.CreatedInHeight, c.RequiredDepthAtCredit) = (Meta.EventsThroughHeight, 36), "young");
                    SeedCoins(made.Uid, script, count, _ => sats, tag: "old");
                    return (made.Uid, script);
                }
                async Task<VfxTx> Asked(string uid, long counted)
                {
                    while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                    var request = await Mine(Request(uid, 0.0002M, feeRate: 10));
                    Assert.Equal(BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinVaultCharge + BtcWithdrawals.PinSearchCharge + counted, BtcWithdrawals.PinBudgetUsedForTests);
                    return request;
                }
                long Pays(VfxTx request, string uid) => BtcAttestStore.Coin(Row(request, uid).Pins.Single().Inputs.Single())!.ValueSats;

                var above = await Vault(1, 900_000);
                Assert.Equal(900_000, Pays(await Asked(above.Uid, 2 * most + held), above.Uid));

                var below = await Vault(3, 30_000);
                Assert.Equal(30_000, Pays(await Asked(below.Uid, most + 1 + held), below.Uid));

                var together = await Vault(3, 15_000);
                var waits = await Asked(together.Uid, 2 * most);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(waits, together.Uid).State);
                Assert.StartsWith("the vault's free coins do not cover the amount", Row(waits, together.Uid).WaitingReason);

                var young = BtcAttestStore.FreeCoinsOf(together.Uid).First(c => c.ValueSats == 50_000);
                while (!BtcDepositMaturity.Mature(young, Meta)) await Deposit(other.Script, 1_000);                // Bitcoin moves on
                await AdvanceTo((Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks);
                Assert.Equal(50_000, Pays(waits, together.Uid));
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = prior; }
        }

        /// <summary>
        /// Requests that neither a vault's free coins nor the many coins of its stopped withdrawals can pay: from the height a block
        /// reads those withdrawals and the coins it would choose once for all of them, counts them once, and tries every request, so
        /// no block after it reads them again before the next retry of every waiting row. The retry and a Bitcoin report on the
        /// vault read them once each too. What the coins are worth is read once, by the block after the withdrawals are fixed.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_TheCoinsOfStoppedWithdrawals_AreReadAndCountedOnceForAVaultsRequests()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin, at a rate none here outbids
                const int stopped = 40;
                while (Tip % BtcAttestRules.TakeRetryBlocks > 5) await Apply(Tip + 1);
                StoppedWithdrawals(vault.Uid, stopped);
                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1);
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 50 * stopped, 50 * stopped + 200);
                var requests = Enumerable.Range(0, 60).Select(_ => Request(vault.Uid, 0.0004M, feeRate: 20)).ToArray(); // fifty of those coins hold 30,000 sats
                counts.Reset();
                await Apply(Tip + 1, requests);
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 50, 250);
                Assert.All(requests, r => Assert.StartsWith("the vault's", Row(r, vault.Uid).WaitingReason));            // each was tried
                Assert.Equal(60 * BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinVaultCharge + 50, BtcWithdrawals.PinBudgetUsedForTests); // and the fifty largest of those coins
                const int rows = stopped + 1 + (50 * stopped + 1) / BtcWithdrawals.HeldCoinsPerUnit;                      // the fixed withdrawals, and for the coins they hold
                Assert.Equal(rows, BtcWithdrawals.HeldRowsUsedForTests);
                counts.Reset();
                await Apply(Tip + 1);
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 0, 50);

                await AdvanceTo((Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks - 1);
                counts.Reset();
                await Apply(Tip + 1);                                                                                     // every waiting row is tried again
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 50, 250);
                Assert.Equal(rows, BtcWithdrawals.HeldRowsUsedForTests);
                counts.Reset();
                await Deposit(vault.Script, 1_000);                                                                       // and when a coin of the vault moves
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 50, 250);
                Assert.Equal(rows, BtcWithdrawals.HeldRowsUsedForTests);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// A vault with more fixed withdrawals than a block's share of them: they are read, once, and every
        /// request of the vault is tried in that block, so one its free coins can pay is fixed there behind thirty that nothing
        /// can. The next vault with stopped withdrawals has its turn in the next block, and says so meanwhile; what its free
        /// coins can pay does not wait for it.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_TheCoinsOfManyStoppedWithdrawals_DoNotHoldBackWhatTheirVaultCanPay()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.HeldRowsBudgetForTests, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                (BtcWithdrawals.HeldRowsBudgetForTests, BtcWithdrawals.PinCoinReadBudgetForTests) = (50, 1_000);
                async Task<string> Vault(long height)
                {
                    var made = await CreateVault(height, keyHolders: Signers);
                    await Deposit(made.Script, 50_000_000);
                    await Mine(Request(made.Uid, 0.001M, feeRate: 100));                                     // holds the only large coin
                    StoppedWithdrawals(made.Uid, 40);
                    SeedCoins(made.Uid, BtcAttestStore.ScriptRowForVault(made.Uid)!.ScriptHex, 1, _ => 100_000, tag: "free");
                    return made.Uid;
                }
                var (first, second) = (await Vault(H1 + 1), await Vault(Tip + 1));
                while (Tip % BtcAttestRules.TakeRetryBlocks > 5) await Apply(Tip + 1);
                await Apply(Tip + 1);

                VfxTx[] Unpaid(string uid, int count, int feeRate) => Enumerable.Range(0, count).Select(_ => Request(uid, 0.002M, feeRate: feeRate)).ToArray();
                var ofFirst = Unpaid(first, 30, feeRate: 30);
                var ofSecond = Unpaid(second, 3, feeRate: 20);
                var paid = new[] { (Uid: first, Tx: Request(first, 0.0005M, feeRate: 10)), (Uid: second, Tx: Request(second, 0.0005M, feeRate: 10)) };
                var block = ofFirst.Concat(ofSecond).Concat(paid.Select(p => p.Tx)).ToArray();
                foreach (var r in block) Assert.True((await Verify(r, Tip + 1)).Ok);
                var reads = BtcWithdrawals.PinnedSetReads;
                await Apply(Tip + 1, block);

                Assert.Equal(1, BtcWithdrawals.PinnedSetReads - reads);                                       // the first vault's, the block's share on its own
                Assert.Equal(41 + (40 * 50 + 1) / BtcWithdrawals.HeldCoinsPerUnit, BtcWithdrawals.HeldRowsUsedForTests);
                Assert.All(paid, p => Assert.Equal(VaultWithdrawalState.Pinned, Row(p.Tx, p.Uid).State));
                Assert.All(ofFirst, r => Assert.StartsWith("the vault's", Row(r, first).WaitingReason));
                Assert.All(ofSecond, r => Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(r, second).WaitingReason));

                await Apply(Tip + 1);
                Assert.Equal(2, BtcWithdrawals.PinnedSetReads - reads);
                Assert.All(ofSecond, r => Assert.StartsWith("the vault's", Row(r, second).WaitingReason));
                Assert.Empty(BtcAttestStore.WithdrawalsHeldByPinBudget());
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.HeldRowsBudgetForTests, BtcWithdrawals.PinCoinReadBudgetForTests) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// A long queue that nothing can pay is tried whole by the block that retries every waiting withdrawal. When the budget ends
        /// first, why the rest wait is written for all of them at once, not row by row, and the next blocks go on with those only.
        /// Every row ends with the reason a try of it gives.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ALongQueueNothingCanPay_IsTriedWhole_AndTheReasonsOfTheRestAreWrittenAtOnce()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.HeldRowsTurnHeight, Globals.VaultFiguresHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                Globals.VaultFiguresHeight = 1;
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = Globals.HeldRowsTurnHeight = 0;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 5_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));
                SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, 60, _ => 330);
                const int queue = 3_000;
                const string before = "as it waited before";
                BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).InsertBulk(Enumerable.Range(0, queue).Select(i => new VaultWithdrawalRow
                {
                    Ref = $"w{i:x63}|{vault.Uid}", RequestHash = $"w{i:x63}", SmartContractUID = vault.Uid, AmountSats = 20_000, FeeRate = 10, RequestVfxHeight = Tip,
                    State = VaultWithdrawalState.Waiting, DestinationScriptHex = ScriptOf(BtcDest).ToHex(), Requester = Minter.Address, WaitingReason = before,
                }));
                BtcAttestStore.NoteWritten();
                Dictionary<string, int> Reasons() => BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Waiting).GroupBy(w => w.WaitingReason!).ToDictionary(g => g.Key, g => g.Count());
                async Task ToTheRetry() => await AdvanceTo((Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks - 1);

                await ToTheRetry();
                Assert.Equal(queue, Reasons()[before]);
                await Apply(Tip + 1);
                var tried = Assert.Single(Reasons());
                Assert.StartsWith("the vault's", tried.Key);
                Assert.Equal(queue * BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinVaultCharge + BtcCanonicalWithdrawal.MaxInputs, BtcWithdrawals.PinBudgetUsedForTests);

                await ToTheRetry();
                const int aBlocks = 1_000;                                                                    // tries a block's budget allows now
                BtcWithdrawals.PinCoinReadBudgetForTests = aBlocks * BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinVaultCharge + BtcCanonicalWithdrawal.MaxInputs;
                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1);
                Assert.True(counts.Queries(BtcAttestStore.Withdrawals) < 100, $"{counts.Queries(BtcAttestStore.Withdrawals)} searches of the withdrawals");
                Assert.Equal((aBlocks, queue - aBlocks), (Reasons()[tried.Key], Reasons()[BtcWithdrawals.PinBudgetWaitingReason]));
                Assert.All(BtcAttestStore.WithdrawalsHeldByPinBudget(), w => Assert.Equal(Tip, w.LastModifiedHeight));
                await Apply(Tip + 1);
                Assert.Equal(queue - 2 * aBlocks, Reasons()[BtcWithdrawals.PinBudgetWaitingReason]);
                await Apply(Tip + 1);
                Assert.Equal(tried, Assert.Single(Reasons()));
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.HeldRowsTurnHeight, Globals.VaultFiguresHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        /// <summary>
        /// What backs a vault is kept across a block's pins within the block's own work. An admission, beside which another thread may
        /// be writing, reads it again after any write.
        /// </summary>
        [Fact]
        public async Task WhatBacksAVault_IsReadAgainByAnAdmissionAfterAPin_AndKeptByABlock()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var row = Row(await Mine(Request(vault.Uid, 0.0005M, feeRate: 10)), vault.Uid);
            foreach (var admission in new[] { true, false })
                using (VaultFigureReads.Open(admission))
                {
                    Assert.Equal(100_000, BtcVaultKeys.BackingSats(vault.Uid));
                    var reads = VaultFigureReads.ReadsInScope;
                    Assert.Equal(100_000, BtcVaultKeys.BackingSats(vault.Uid));
                    Assert.Equal(reads, VaultFigureReads.ReadsInScope);
                    BtcAttestStore.SaveWithdrawal(row);
                    Assert.Equal(100_000, BtcVaultKeys.BackingSats(vault.Uid));
                    Assert.Equal(reads + (admission ? 1 : 0), VaultFigureReads.ReadsInScope);
                }
        }

        /// <summary>Withdrawals of the vault, each holding <paramref name="coins"/> coins, that stopped moving <see cref="BtcAttestRules.StuckPinBlocks"/> blocks after <paramref name="pinnedAt"/>.</summary>
        private void StoppedWithdrawals(string uid, int stopped, long sats = 600, long rate = 1, long pinnedAt = 1, string tag = "held", int coins = 50)
        {
            for (var h = 0; h < stopped; h++)
            {
                var held = new VaultWithdrawalRow
                {
                    Ref = $"{tag}-{h}|{uid}", RequestHash = $"{tag}-{h}", SmartContractUID = uid, AmountSats = 20_000, FeeRate = rate, RequestVfxHeight = 1,
                    State = VaultWithdrawalState.Pinned, DestinationScriptHex = ScriptOf(BtcDest).ToHex(), Requester = Minter.Address,
                };
                var inputs = new List<string>();
                SeedCoins(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, coins, _ => sats, (c, _) =>
                {
                    (c.Status, c.FreeOf, c.PinnedToRef) = (VaultCoinStatus.Pinned, null, held.Ref);
                    inputs.Add(c.Outpoint);
                }, $"{tag}{h}");
                held.Pins.Add(new VaultPin { Txid = $"{h:x64}", Inputs = inputs, FeeRate = rate, FeeSats = 200, DestinationSats = coins * sats - 200, PinnedAtVfxHeight = pinnedAt });
                BtcAttestStore.SaveWithdrawal(held);
            }
        }

        /// <summary>
        /// What a block's budget counts is the same whether or not a node kept, across the block's fixes, the coins of stopped
        /// withdrawals: here three requests are fixed between requests that those coins are looked through for.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_WhatABlockCounts_DoesNotDependOnWhatTheNodeKept(bool keeps)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.KeepTakeableAcrossFixesOffForTests);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 40;
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                BtcWithdrawals.KeepTakeableAcrossFixesOffForTests = !keeps;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                const int stopped = 10;
                StoppedWithdrawals(vault.Uid, stopped);
                SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, 3, _ => 100_000, tag: "free");
                await AdvanceTo((Tip / BtcAttestRules.TakeRetryBlocks + 2) * BtcAttestRules.TakeRetryBlocks + 1);
                var unpaid = new[] { 40, 40, 20, 20 }.Select(rate => Request(vault.Uid, 0.01M, feeRate: rate)).ToArray();
                var paid = Enumerable.Range(0, 3).Select(_ => Request(vault.Uid, 0.0005M, feeRate: 30)).ToArray();

                var reads = BtcWithdrawals.PinnedSetReads;
                await Apply(Tip + 1, unpaid.Concat(paid).ToArray());
                Assert.True(keeps ? BtcWithdrawals.PinnedSetReads - reads == 1 : BtcWithdrawals.PinnedSetReads - reads > 1, $"{BtcWithdrawals.PinnedSetReads - reads} reads");
                Assert.All(unpaid, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
                Assert.All(paid, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, vault.Uid).State));
                Assert.Equal(7 * BtcWithdrawals.PinTryCharge + 3 * (BtcWithdrawals.PinFixCharge + BtcWithdrawals.PinCoinWriteCharge)
                             + 4 * BtcWithdrawals.PinVaultCharge + 3 + 2 + 1 + 50, BtcWithdrawals.PinBudgetUsedForTests); // the figures and the free coins, read again after each fix, and the fifty largest held
                Assert.Equal(stopped + 1 + (50 * stopped + 1) / BtcWithdrawals.HeldCoinsPerUnit, BtcWithdrawals.HeldRowsUsedForTests);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.KeepTakeableAcrossFixesOffForTests) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// A coin the block has fixed a request on is not counted among those a later try looks through, as a node that reads the
        /// stopped withdrawals' coins again no longer finds it there. Here they are 1,000, one unit for each try, before the first
        /// request takes one of them, and 999 after it: with a budget only just enough for the block, every request is tried on a
        /// node that kept them and on one that did not.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ACoinTheBlockTook_IsNotCountedByItsLaterTries_WhateverTheNodeKept(bool keeps)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.KeepTakeableAcrossFixesOffForTests, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 40;
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                BtcWithdrawals.KeepTakeableAcrossFixesOffForTests = !keeps;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 500_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin, looked through too: it has stopped by then
                StoppedWithdrawals(vault.Uid, 19, sats: 60_000, rate: 90, tag: "dear");                      // looked through, never taken: 950 coins
                StoppedWithdrawals(vault.Uid, 1, sats: 30_000, rate: 1, tag: "cheap", coins: 49);
                await AdvanceTo((Tip / BtcAttestRules.TakeRetryBlocks + 2) * BtcAttestRules.TakeRetryBlocks + 1);
                var takes = Request(vault.Uid, 0.0001M, feeRate: 30);
                var unpaid = Enumerable.Range(0, 61).Select(_ => Request(vault.Uid, 0.05M, feeRate: 20)).ToArray();
                // The tries, the one fixed on one coin, the figures before and after it, and each of the 49 coins read once.
                const int counts = 62 * BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinFixCharge + BtcWithdrawals.PinCoinWriteCharge + 2 * BtcWithdrawals.PinVaultCharge + 49;
                BtcWithdrawals.PinCoinReadBudgetForTests = counts;

                var reads = BtcWithdrawals.PinnedSetReads;
                await Apply(Tip + 1, new[] { takes }.Concat(unpaid).ToArray());
                Assert.Equal(keeps ? 1 : 2, BtcWithdrawals.PinnedSetReads - reads);
                Assert.Contains("cheap", BtcAttestStore.Coin(Assert.Single(Assert.Single(Row(takes, vault.Uid).Pins).Inputs))!.PinnedToRef);
                Assert.Equal(counts, BtcWithdrawals.PinBudgetUsedForTests);
                Assert.All(unpaid, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
                Assert.Empty(BtcAttestStore.WithdrawalsHeldByPinBudget());
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.KeepTakeableAcrossFixesOffForTests, BtcWithdrawals.PinCoinReadBudgetForTests) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// Requests of two vaults tried by turns, those of one fixed: a fix drops what is kept of both, and the figures of each are
        /// counted again at its next try. Those of a vault with no try between two fixes are not.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_TheFiguresOfEveryVaultTried_AreCountedAgainAfterAFix()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight);
            try
            {
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                async Task<string> Vault(int freeCoins)
                {
                    var made = await CreateVault(Tip + 1, keyHolders: Signers);
                    await Deposit(made.Script, 5_000_000);
                    await Mine(Request(made.Uid, 0.001M, feeRate: 100));                                     // holds the only large coin
                    if (freeCoins > 0) SeedCoins(made.Uid, BtcAttestStore.ScriptRowForVault(made.Uid)!.ScriptHex, freeCoins, _ => 100_000);
                    return made.Uid;
                }
                var (pays, waits) = (await Vault(3), await Vault(0));
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                var block = new[] { (waits, 60), (pays, 50), (waits, 40), (waits, 35), (pays, 30), (pays, 25), (waits, 20) }
                    .Select(r => (Uid: r.Item1, Tx: Request(r.Item1, 0.0005M, feeRate: r.Item2))).ToArray();
                await Apply(Tip + 1, block.Select(r => r.Tx).ToArray());

                Assert.All(block, r => Assert.Equal(r.Uid == pays ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Waiting, Row(r.Tx, r.Uid).State));
                const int figures = 6;                                                                        // waits, pays; waits, pays; pays; waits
                Assert.Equal(7 * BtcWithdrawals.PinTryCharge + figures * BtcWithdrawals.PinVaultCharge + 3 * (BtcWithdrawals.PinFixCharge + BtcWithdrawals.PinCoinWriteCharge)
                             + 3 + 2 + 1, BtcWithdrawals.PinBudgetUsedForTests);
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = prior; }
        }

        /// <summary>
        /// A withdrawal the block's budget holds back in the last block of its window has not been tried on the coins that came for
        /// it: it is not closed until it has been. Then it is fixed on them, or closed and refunded when they cannot pay it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_AWithdrawalTheBudgetHeldBack_IsNotClosedAtItsExpiry_BeforeItIsTried(bool payable)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only coin, at a rate the next one cannot outbid
                var request = await Mine(Request(vault.Uid, 0.001M, feeRate: 5));
                var last = Row(request, vault.Uid).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS;
                await AdvanceTo(last - 1);
                BtcWithdrawals.PinCoinReadBudgetForTests = 0;                                                // spent before the first try
                await Deposit(vault.Script, payable ? 200_000 : 1_000);
                Assert.Equal(last, Tip);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(request, vault.Uid).WaitingReason);

                for (var block = 0; block < 2; block++)
                {
                    await Apply(Tip + 1);
                    Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);
                    Assert.Equal(Tip + 2, BtcWithdrawals.ExpiresAtVfxHeight(Row(request, vault.Uid)));        // the next block tries it first
                }
                BtcWithdrawals.PinCoinReadBudgetForTests = null;
                await Apply(Tip + 1);
                Assert.Equal(payable ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);
                await Apply(Tip + 1);
                Assert.Equal(payable ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Expired, Row(request, vault.Uid).State);
                Assert.Equal(!payable, VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault.Uid)!.IsCompleted);
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        /// <summary>
        /// A request kept past its window for a withdrawal that pays less and has not stopped moving yet, on a vault where
        /// many more are held by stopped withdrawals that pay more than the request, on more valuable coins. It has one
        /// retry of every waiting row before it is closed, and is fixed there on the one it waited for.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARequestKeptForACheaperWithdrawal_IsFixedOnItsCoins_HoweverManyStoppedOnesPayMore(bool rule)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.HeldRowsBudgetForTests);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 40;
                await Start();
                Globals.VaultPinBudgetHeight = 0;
                Globals.CoinsInValueOrderHeight = rule ? 0 : long.MaxValue;
                BtcWithdrawals.HeldRowsBudgetForTests = 500;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                StoppedWithdrawals(vault.Uid, 150, sats: 2_000, rate: 10);
                while (Tip % BtcAttestRules.TakeRetryBlocks != 10) await Apply(Tip + 1);
                var request = await Mine(Request(vault.Uid, 0.00045M, feeRate: 5));
                await AdvanceTo(Tip + 340);                                                                  // the late one stops a block after a retry, the 380th
                StoppedWithdrawals(vault.Uid, 1, sats: 1_000, rate: 1, pinnedAt: Tip, tag: "late");
                var late = BtcAttestStore.Withdrawal($"late-0|{vault.Uid}")!;

                for (var block = 0; block < 40; block++) await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);
                for (var block = 0; block <= BtcAttestRules.TakeRetryBlocks; block++) await Apply(Tip + 1);
                Assert.True(Tip > Row(request, vault.Uid).RequestVfxHeight + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(request, vault.Uid).State);
                Assert.Empty(Row(request, vault.Uid).Pins.Single().Inputs.Except(late.Pins[0].Inputs));
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.HeldRowsBudgetForTests) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// A vault's shortfall, worked out without reading its young coins and its sweeps' fees, is the figure with both taken off
        /// and added back: here on a vault with a replaced key, coins of both keys, young coins and less Bitcoin than it owes. Its
        /// coins are not read for it.
        /// </summary>
        [Fact]
        public async Task TheShortfall_IsTheSameWithoutReadingYoungCoinsAndSweepFees_AndNoCoinIsReadForIt()
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.VaultAccountingV3Height);
            try
            {
                await Start();
                Globals.VaultFeesBookedHeight = Globals.VaultShortfallSharedFromStartHeight = Globals.VaultAccountingV3Height = 1;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 3_000_000);
                await Mine(Transfer(vault.Uid, 0.02M));
                var first = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                (current.ScriptHex, current.Generation, current.KeyUID) = (ScriptOf(NewTaprootAddress()).ToHex(), first.Generation + 1, vault.Uid + "-g1");
                BtcAttestStore.SaveScript(current);
                first.RetiredAtVfxHeight = 1;
                BtcAttestStore.SaveScript(first);
                foreach (var held in BtcAttestStore.CoinsOf(vault.Uid))                                       // most of its Bitcoin is gone
                {
                    var less = BtcAttestStore.Coin(held.Outpoint)!;
                    less.Status = VaultCoinStatus.Orphaned;
                    BtcAttestStore.SaveCoin(less, held);
                }
                var through = Meta.EventsThroughHeight;
                for (var i = 0; i < 6; i++)
                    BtcAttestStore.SaveCoin(new VaultCoinRow
                    {
                        Outpoint = $"{i:x64}:0", SmartContractUID = vault.Uid, ValueSats = 90_000 + i, Status = VaultCoinStatus.Unspent, CreatedInHeight = through, CreditedAtVfxHeight = 1,
                        ScriptHex = i % 2 == 0 ? first.ScriptHex : current.ScriptHex, RequiredDepthAtCredit = i < 3 ? 144 : BtcAttestRules.Depth,
                    }, null);

                var state = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                var height = Tip;
                var young = BtcAttestBalance.YoungBtc(vault.Uid);
                var fees = BtcWithdrawals.SweepFeesAhead(vault.Uid, null, height) / BtcAttestBalance.SatsPerBtc;
                var whole = VBTCService.AttestedOwnerSpendable(state, state.OwnerAddress, height) + BtcAttestBalance.OwedBackBtc(vault.Uid) + young + fees;
                Assert.True(young > 0M && fees > 0M && whole < 0M, $"young {young}, fees {fees}, owner {whole}");

                var counts = CountedAttestStore.Install();
                var figure = BtcWithdrawals.ShortfallOf(vault.Uid, height);
                Assert.Equal(whole, figure.Owner);
                Assert.Equal(BtcVaultKeys.BackingSats(vault.Uid), figure.BackingSats);
                Assert.Equal(0, counts.Documents(BtcAttestStore.Coins));
            }
            finally { (Globals.VaultFeesBookedHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.VaultAccountingV3Height) = prior; }
        }

        /// <summary>
        /// The block that looks for sweeps asks whether a replaced key holds any coin: one with none, on a vault with many coins
        /// under its current key, is answered without reading those. One coin under the replaced key is found and swept.
        /// </summary>
        [Fact]
        public async Task WhetherAReplacedKeyHoldsACoin_IsAnsweredWithoutReadingTheCurrentKeysCoins()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var first = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            (current.ScriptHex, current.Generation, current.KeyUID) = (ScriptOf(NewTaprootAddress()).ToHex(), first.Generation + 1, vault.Uid + "-g1");
            BtcAttestStore.SaveScript(current);
            first.RetiredAtVfxHeight = 1;
            BtcAttestStore.SaveScript(first);
            SeedCoins(vault.Uid, current.ScriptHex, 1_000, _ => 10_000);

            var counts = CountedAttestStore.Install();
            BtcWithdrawals.PlanSweeps(vault.Uid, Tip + 1);
            Assert.InRange(counts.Documents(BtcAttestStore.Coins), 0, 5);
            Assert.DoesNotContain(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned), w => w.IsSweep);

            SeedCoins(vault.Uid, null, 1, _ => 500_000, tag: "old");                                          // recorded without a script: the first key's
            BtcWithdrawals.PlanSweeps(vault.Uid, Tip + 1);
            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned), w => w.IsSweep);
            Assert.Equal(first.ScriptHex, sweep.SweepFromScriptHex);
        }

        /// <summary>
        /// The order a vault's coins are read in is the same on a store made under any machine's language, and is the rule's own:
        /// value, then age, then the outpoint's characters. Outpoints here differ in the letters and pairs of letters that some
        /// languages sort elsewhere (aa, ch, dd), and in their output number only.
        /// </summary>
        [Theory]
        [InlineData("en-US")]
        [InlineData("da-DK")]
        [InlineData("cy-GB")]
        [InlineData("hu-HU")]
        [InlineData("cs-CZ")]
        [InlineData("tr-TR")]
        public void TheOrderCoinsAreReadIn_IsTheSameUnderEveryMachinesLanguage(string language)
        {
            var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"coin-order-{Guid.NewGuid():N}.db");
            try
            {
                using (var db = new LiteDB.LiteDatabase(new LiteDB.ConnectionString
                       {
                           Filename = file, Collation = new LiteDB.Collation(new System.Globalization.CultureInfo(language).LCID, System.Globalization.CompareOptions.IgnoreCase),
                       }))
                {
                    BtcAttestStore.EnsureIndexes(db);
                    var rnd = new Random(7);
                    string Hex(int length) => string.Concat(Enumerable.Range(0, length).Select(_ => "0123456789abcdef"[rnd.Next(16)]));
                    var (uid, script, prefix) = (Hex(32) + ":1", "5120" + Hex(64), Hex(60));
                    var coins = Enumerable.Range(0, 3_000).Select(i => new VaultCoinRow
                    {
                        Outpoint = (i % 2 == 0 ? prefix + "aacddbf9"[rnd.Next(8)] + "aacddbf9"[rnd.Next(8)] + Hex(2) : Hex(64)) + ":" + rnd.Next(0, 1_200),
                        SmartContractUID = uid, FreeOf = uid, Status = VaultCoinStatus.Unspent, ScriptHex = i % 5 == 0 ? null : script, CreatedInHeight = 900_000 + rnd.Next(3),
                        ValueSats = i % 20 == 0 ? rnd.Next(1, 2_000_000_000) : 330 + rnd.Next(3),
                    }).DistinctBy(c => c.Outpoint).ToList();
                    db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(coins);

                    foreach (var withScriptless in new[] { true, false })
                    {
                        var mine = coins.Where(c => c.ScriptHex != null || withScriptless).ToList();
                        List<string> Read(bool largestFirst, long from, int want) =>
                            BtcAttestStore.FreeCoinsInValueOrder(uid, script, withScriptless, largestFirst, from, want, int.MaxValue, _ => true, db).Coins.Select(c => c.Outpoint).ToList();
                        var largest = mine.OrderByDescending(c => c.ValueSats).ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal).Select(c => c.Outpoint).ToList();
                        Assert.Equal(largest, Read(true, 0, int.MaxValue));
                        Assert.Equal(largest.Take(50), Read(true, 0, 50));
                        foreach (var from in new long[] { 1, 331, 332, 50_000, 1_000_000_000, 3_000_000_000 })
                        {
                            var smallest = mine.Where(c => c.ValueSats >= from).OrderBy(c => c.ValueSats).ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal).Select(c => c.Outpoint).ToList();
                            Assert.Equal(smallest.Take(1), Read(false, from, 1));
                            Assert.Equal(smallest, Read(false, from, int.MaxValue));
                        }
                    }
                }
            }
            finally
            {
                System.IO.File.Delete(file);
                System.IO.File.Delete(file.Replace(".db", "-log.db"));
            }
        }
    }
}
