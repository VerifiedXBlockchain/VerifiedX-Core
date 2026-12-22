using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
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
            BtcAttestStore.NoteWritten();
        }

        private static string Said(BtcCanonicalTx? tx, string? reason) => tx == null ? "none: " + reason : $"{tx.Txid} {tx.TxHex} [{string.Join(",", tx.Inputs)}]";

        /// <summary>
        /// Vaults of coins drawn at random (equal values, equal blocks, coins recorded without a script, coins of a replaced key
        /// and of another vault, coins too young to spend, coins held by withdrawals that stopped moving), and withdrawals of many
        /// amounts and rates: the payment, the payment that takes held coins, and the sweep are the same transactions, with the
        /// same reasons where there is none, as when every free coin of the vault is read.
        /// </summary>
        [Fact]
        public async Task TheCoinsReadInOrder_AreTheOnesChosenFromAllOfThem()
        {
            var prior = Globals.CoinsInValueOrderHeight;
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 40;
                await Start();
                const long height = 5_000;
                var destination = ScriptOf(BtcDest).ToHex();
                var (paid, took, swept, manyInputs, compared) = (0, 0, 0, 0, 0);
                for (var round = 0; round < 14; round++)
                {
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
                    for (var h = 0; h < 3; h++)
                    {
                        // Held by a withdrawal that stopped moving, some under each key.
                        var held = new VaultWithdrawalRow
                        {
                            Ref = $"held-{round}-{h}|{vault.Uid}", RequestHash = $"held-{round}-{h}", SmartContractUID = vault.Uid, AmountSats = 20_000, FeeRate = 1 + h,
                            RequestVfxHeight = 1, State = VaultWithdrawalState.Pinned, DestinationScriptHex = destination, Requester = Minter.Address,
                        };
                        var inputs = new List<string>();
                        SeedCoins(vault.Uid, h == 1 ? first.ScriptHex : current.ScriptHex, 2, _ => values[rnd.Next(3, values.Length)], (c, i) =>
                        {
                            (c.Status, c.FreeOf, c.PinnedToRef) = (VaultCoinStatus.Pinned, null, held.Ref);
                            inputs.Add(c.Outpoint);
                        }, $"held{h}");
                        held.Pins.Add(new VaultPin { Txid = $"{round:x32}{h:x32}", Inputs = inputs, FeeRate = 1 + h, FeeSats = 200, DestinationSats = 10_000, PinnedAtVfxHeight = 1 });
                        BtcAttestStore.SaveWithdrawal(held);
                    }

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
                                return (Said(tx, why), Said(taking, whyNot) + string.Join(",", from2));
                            }
                            Assert.Equal(Judge(long.MaxValue), Judge(height));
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
                Assert.True(paid > 100 && manyInputs > 30 && took > 20 && swept > 10, $"{compared} compared: {paid} paid ({manyInputs} on several coins), {took} took held coins, {swept} sweeps");
            }
            finally
            {
                Globals.CoinsInValueOrderHeight = prior;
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
                    Assert.Equal(40 * BtcWithdrawals.PinTryCharge + BtcCanonicalWithdrawal.MaxInputs, charged);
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
                // Each fix: the try, the fifty largest coins read again after the fix before it, the one that covers it, the fix, and its coin held.
                const int each = BtcWithdrawals.PinTryCharge + BtcCanonicalWithdrawal.MaxInputs + 1 + BtcWithdrawals.PinFixCharge + BtcWithdrawals.PinCoinWriteCharge;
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
        /// Requests that neither a vault's free coins nor the many coins of its stopped withdrawals can pay: from the height a block
        /// reads those coins once for all of them, counts them once, and tries every request, so no block after it reads them again
        /// before the next retry of every waiting row.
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
                StoppedWithdrawals(vault.Uid, stopped);
                while (Tip % BtcAttestRules.TakeRetryBlocks > 5) await Apply(Tip + 1);
                var requests = Enumerable.Range(0, 60).Select(_ => Request(vault.Uid, 0.0004M, feeRate: 20)).ToArray(); // fifty of those coins hold 30,000 sats
                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1, requests);
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 50 * stopped, 50 * stopped + 200);
                Assert.All(requests, r => Assert.StartsWith("the vault's", Row(r, vault.Uid).WaitingReason));            // each was tried
                Assert.Equal(60 * BtcWithdrawals.PinTryCharge + (stopped + 1 + 50 * stopped + 1) / BtcWithdrawals.HeldRowsPerUnit, BtcWithdrawals.PinBudgetUsedForTests);
                counts.Reset();
                await Apply(Tip + 1);
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 0, 50);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>Withdrawals of the vault that stopped moving at 1 sat/vB, each holding fifty coins of 600 sats.</summary>
        private void StoppedWithdrawals(string uid, int stopped)
        {
            for (var h = 0; h < stopped; h++)
            {
                var held = new VaultWithdrawalRow
                {
                    Ref = $"held-{h}|{uid}", RequestHash = $"held-{h}", SmartContractUID = uid, AmountSats = 20_000, FeeRate = 1, RequestVfxHeight = 1,
                    State = VaultWithdrawalState.Pinned, DestinationScriptHex = ScriptOf(BtcDest).ToHex(), Requester = Minter.Address,
                };
                var inputs = new List<string>();
                SeedCoins(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, 50, _ => 600, (c, _) =>
                {
                    (c.Status, c.FreeOf, c.PinnedToRef) = (VaultCoinStatus.Pinned, null, held.Ref);
                    inputs.Add(c.Outpoint);
                }, $"held{h}");
                held.Pins.Add(new VaultPin { Txid = $"{h:x64}", Inputs = inputs, FeeRate = 1, FeeSats = 200, DestinationSats = 10_000, PinnedAtVfxHeight = 1 });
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
                             + 3 + 2 + 1                                                                      // the free coins, read again after each fix
                             + (stopped + 1 + 50 * stopped + 1) / BtcWithdrawals.HeldRowsPerUnit, BtcWithdrawals.PinBudgetUsedForTests);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.KeepTakeableAcrossFixesOffForTests) = prior;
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
