using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block's start, an owner's figure, a waiting request and a sweep plan each need something of every withdrawal fixed on a vault. They
    /// are read from the store once and kept from block to block, changed with each that is fixed, changed or ended.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        private sealed class FixedRowHeights : IDisposable
        {
            private readonly (long, long, long, long, long, long, long, long) _prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultFeesBookedHeight,
                Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.WithdrawalMatchBudgetHeight, Globals.SweepsInTurnHeight, Globals.ReplacedKeyCoinsHeight);

            public FixedRowHeights() => (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight,
                Globals.WithdrawalMatchBudgetHeight, Globals.SweepsInTurnHeight, Globals.ReplacedKeyCoinsHeight) = (0, 0, 0, 0, 0, 0, 0, 0);

            public void Dispose() => (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight,
                Globals.WithdrawalMatchBudgetHeight, Globals.SweepsInTurnHeight, Globals.ReplacedKeyCoinsHeight) = _prior;
        }

        private static long FixedRowsRead(CountedAttestStore counts) => counts.Documents(BtcAttestStore.Withdrawals) + counts.Documents(FixedFigures.Collection);

        /// <summary>Withdrawals and sweeps fixed on one coin each, some of them noted, as blocks before left them.</summary>
        private void FixedOnOneCoinEach(string uid, int count, bool sweeps, string tag, bool noted = true, long sats = 6_400, long pinnedAt = 1, long? rate = null)
        {
            var key = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            var prefix = sweeps ? $"{BtcWithdrawals.SweepPrefix}{uid}|g0@{pinnedAt}#{tag}" : tag;
            string RefOf(int i) => sweeps ? prefix + i : $"{prefix}{i}|{uid}";
            var coins = new List<string>();
            SeedCoins(uid, key, count, _ => sats, (c, i) =>
            {
                (c.Status, c.FreeOf, c.PinnedToRef, c.CreatedInHeight) = (VaultCoinStatus.Pinned, null, RefOf(i), 3_000);
                coins.Add(c.Outpoint);
            }, tag);
            for (var i = 0; i < count; i++)
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = RefOf(i), RequestHash = sweeps ? "" : $"{tag}{i}", SmartContractUID = uid, AmountSats = sats, FeeRate = 1, RequestVfxHeight = noted ? -2_000 : 1, IsSweep = sweeps,
                    State = VaultWithdrawalState.Pinned, DestinationScriptHex = ScriptOf(BtcDest).ToHex(), Requester = Minter.Address,
                    CoinSats = noted ? new() { sats } : null, CoinHeights = noted ? new() { 3_000 } : null, CoinsKeyScriptHex = noted ? key : null,
                    Pins = new() { new VaultPin { Txid = $"{i:x64}", Inputs = new() { coins[i] }, FeeRate = rate ?? 1 + i % 40, FeeSats = 200, DestinationSats = sats - 200, PinnedAtVfxHeight = pinnedAt } },
                });
        }

        /// <summary>
        /// Four hundred fixed on a key that was replaced since, and a request kept past its window: a block with nothing, the owner's figure, a
        /// block with a new request that looks for coins to take, and one in which the vault's sweeps are planned read a few of them.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABlockDoesNotReadEveryFixedWithdrawalOfAVaultAgain(bool sweeps)
        {
            using var heights = new FixedRowHeights();
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 500;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                FixedOnOneCoinEach(vault.Uid, 400, sweeps, "old", pinnedAt: Tip - 60, rate: sweeps ? BtcWithdrawals.SweepMaxFeeRate : null); // no sweep can be raised further
                ReplaceTheKey(vault.Uid);
                var kept = Request(vault.Uid, 0.4M, feeRate: 30);
                await Apply(Tip + 1, kept);
                var window = Tip + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS;
                FixedOnOneCoinEach(vault.Uid, 1, false, "now", pinnedAt: window);                            // under the current key, still moving: what the request waits for
                while (window % BtcAttestRules.TakeRetryBlocks != 1) window++;
                await Apply(window);
                using var counts = CountedAttestStore.Install();
                async Task Block(int most, params VerifiedXCore.Models.Transaction[] txs)
                {
                    counts.Reset();
                    await Apply(Tip + 1, txs);
                    Assert.InRange(FixedRowsRead(counts), 0, most);
                    Assert.Equal(VaultWithdrawalState.Waiting, Row(kept, vault.Uid).State);
                }
                KeptFixedRows.MaxBytesForTests = 2_000; // even this vault alone exceeds the target
                KeptFixedRows.Forget();
                await Block(1_000);
                Assert.True(KeptFixedRows.BytesForTests > KeptFixedRows.MaxBytesForTests.Value);
                var reads = KeptFixedRows.StoreReadsForTests;
                await Block(20);
                Assert.Equal(reads, KeptFixedRows.StoreReadsForTests);
                Assert.Equal(0, counts.Documents(FixedFigures.Collection));
                counts.Reset();
                Assert.Equal(401, KeptFixedRows.Of(vault.Uid).Count);
                Assert.Equal(0, FixedRowsRead(counts));
                var fees = BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1);
                Assert.InRange(FixedRowsRead(counts), 0, 20);
                KeptFixedRows.OffForTests = true;
                Assert.Equal(fees, BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1));
                Assert.InRange(FixedRowsRead(counts), 400, 1_000);
                KeptFixedRows.OffForTests = false;
                await Block(20, Request(vault.Uid, 0.0002M, feeRate: 50));
                await Block(20);
                while (Tip % BtcAttestRules.TakeRetryBlocks != BtcAttestRules.TakeRetryBlocks - 1) await Block(20);
                await Block(20);
                await Block(20);
            }
            finally
            {
                KeptFixedRows.OffForTests = false;
                KeptFixedRows.MaxBytesForTests = null;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        private static string Said(VaultFixedRows rows) => Json(new
        {
            rows.Count, rows.Transactions, rows.CoinsNamed, rows.Bytes, Fees = rows.SweepFees(false), AtCeiling = rows.SweepFees(true), Keys = rows.SweptKeys.OrderBy(k => k, StringComparer.Ordinal), All = rows.All(),
            Payments = rows.PaymentsByKey() is { } sums ? new { Keys = sums.Keys.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => new { k.Key, k.Value.Exit, Values = k.Value.Values() }), Others = rows.Others(sums) } : null,
        });

        /// <summary>
        /// What is kept of a vault's fixed rows is what they say, whatever becomes of them: fixed, noted, raised, paid and taken back by a
        /// Bitcoin reorganisation, written in a transaction that is taken back, wiped and restored. Another thread is given what it can see of
        /// the store itself, and one who holds what was handed out keeps that.
        /// </summary>
        [Fact]
        public async Task WhatIsKeptOfAVaultsFixedRows_IsWhatTheyAreInTheStore()
        {
            using var heights = new FixedRowHeights();
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 5_000_000);
                await Deposit(vault.Script, 4_000_000);
                var uid = vault.Uid;
                string Store() => Said(VaultFixedRows.Of(FixedWithdrawal.OfVault(uid)));
                long reads = 0;
                void Same(int storeReads = 0, int? count = null)
                {
                    reads = KeptFixedRows.StoreReadsForTests;
                    foreach (var spelling in new[] { uid, uid.ToUpperInvariant() })
                    {
                        var kept = KeptFixedRows.Of(spelling);
                        Assert.Equal(Store(), Said(kept));
                        Assert.Equal(kept.All().Sum(r => (long)Math.Max(1, r.Says.Transactions)), kept.Transactions);
                        Assert.Equal(kept.All().Sum(r => (long)r.Says.CoinsNamed), kept.CoinsNamed);
                        if (count != null) Assert.Equal(count, kept.Count);
                    }
                    Assert.Equal(storeReads, KeptFixedRows.StoreReadsForTests - reads);
                }
                KeptFixedRows.Forget();
                Same(1, 0);
                FixedOnOneCoinEach(uid, 6, sweeps: true, "s");
                FixedOnOneCoinEach(uid, 4, sweeps: true, "unnoted", noted: false);
                FixedOnOneCoinEach(uid, 5, sweeps: false, "p");
                FixedOnOneCoinEach(uid, 3, sweeps: false, "q", noted: false);
                Same(0, 18);
                Assert.Equal(12, KeptFixedRows.Of(uid).NotSummed().Count());
                Assert.All(new[] { "p0|" + uid, BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).First(w => w.IsSweep).Ref }, r => Assert.Equal(Json(FixedWithdrawal.OfVault(uid).Single(w => w.Ref == r)), Json(KeptFixedRows.Of(uid).Find(r))));
                Assert.Null(KeptFixedRows.Of(uid).Find("p9|" + uid));
                var request = Request(uid, 0.01M, feeRate: 5);
                await Apply(Tip + 1, request);                                                                      // fixed, and at the next block's start its coins and the unnoted ones' are noted
                Assert.Equal(VaultWithdrawalState.Pinned, Row(request, uid).State);
                Same(0, 19);
                await Apply(Tip + 1);
                Same(0, 19);
                Assert.Equal(9, KeptFixedRows.Of(uid).NotSummed().Count());                                    // every sweep summed

                var handedOut = KeptFixedRows.Of(uid);
                var before = Said(handedOut);
                var paidAt = await Confirm(Row(request, uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, uid).State);
                Same(0, 18);
                Assert.Equal(before, Said(handedOut));
                await Reorganise(paidAt - 1);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(request, uid).State);
                Same(0, 19);

                // Written in a transaction: this thread sees it, another does not, and once it is taken back nobody does.
                var now = Store();
                BtcAttestStore.Db.BeginTrans();
                var raised = Row(request, uid);
                raised.Pins[^1].FeeRate = 77;
                BtcAttestStore.SaveWithdrawal(raised);
                Assert.NotEqual(now, Said(KeptFixedRows.Of(uid)));
                Same();
                string? seen = null;
                var other = new System.Threading.Thread(() => seen = Said(KeptFixedRows.Of(uid)));
                other.Start();
                Assert.True(other.Join(TimeSpan.FromSeconds(30)));
                Assert.Equal(now, seen);
                Assert.Contains(KeptFixedRows.Of(uid).All(), r => r.Pays == 77);
                DbContext.Rollback("test", "a block's writes taken back");
                Assert.Equal(now, Said(KeptFixedRows.Of(uid)));
                Assert.Equal(now, Store());
                Same();

                // A row whose figures could not be written after it: read from the store until the next start.
                FixedFigures.FailBetweenForTests = () => throw new System.IO.IOException("disk full");
                Assert.Throws<System.IO.IOException>(() => BtcAttestStore.SaveWithdrawal(raised));
                FixedFigures.FailBetweenForTests = null;
                Same(2);
                Assert.Contains(KeptFixedRows.Of(uid).All(), r => r.Pays == 77);
                DbContext.CloseDB();
                DbContext.Initialize();

                await VerifiedXCore.Services.StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = VerifiedXCore.Services.StateSnapshotService.GetSlots().Single(x => x.Height == Tip);
                now = Said(KeptFixedRows.Of(uid));
                VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                Same(1, 0);
                Assert.True(VerifiedXCore.Services.StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Same(1, 19);
                Assert.Equal(now, Said(KeptFixedRows.Of(uid)));
            }
            finally { FixedFigures.FailBetweenForTests = null; }
        }

        /// <summary>Vaults in use can exceed the target together. Only the one left idle makes way for the next.</summary>
        [Fact]
        public async Task FixedRowsStayForEachVaultInUse_AndAnIdleVaultMakesRoom()
        {
            using var heights = new FixedRowHeights();
            try
            {
                await Start();
                var first = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
                var second = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
                var third = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
                var empty = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
                FixedOnOneCoinEach(first, 60, sweeps: true, "a");
                FixedOnOneCoinEach(second, 60, sweeps: true, "b");
                FixedOnOneCoinEach(third, 60, sweeps: true, "c");
                KeptFixedRows.Forget();
                long Reads(string uid)
                {
                    var before = KeptFixedRows.StoreReadsForTests;
                    Assert.Equal(60, KeptFixedRows.Of(uid).Count);
                    return KeptFixedRows.StoreReadsForTests - before;
                }
                Assert.Equal(1, Reads(first));
                var one = KeptFixedRows.BytesForTests;
                KeptFixedRows.MaxBytesForTests = one + 3_000;
                Assert.Equal(1, Reads(second));
                Assert.True(KeptFixedRows.BytesForTests > KeptFixedRows.MaxBytesForTests.Value);
                var both = KeptFixedRows.BytesForTests;
                Assert.Equal(0, KeptFixedRows.Of(empty).Count);
                Assert.Equal(both, KeptFixedRows.BytesForTests);
                await Apply(Tip + 1);
                Assert.Equal(0, Reads(second));
                Assert.Equal(0, Reads(first));
                await AdvanceTo(Tip + BtcAttestRules.TakeRetryBlocks + 1);
                Assert.Equal(0, Reads(first));
                await AdvanceTo(Tip + BtcAttestRules.TakeRetryBlocks + 1);
                Assert.Equal(0, KeptFixedRows.Of(empty).Count);
                Assert.True(KeptFixedRows.BytesForTests <= KeptFixedRows.MaxBytesForTests.Value);
                Assert.Equal(1, Reads(third));
                Assert.Equal(0, Reads(first));
                Assert.Equal(0, Reads(third));
                Assert.Equal(1, Reads(second));
                Assert.Equal(0, Reads(first));
            }
            finally { KeptFixedRows.MaxBytesForTests = null; }
        }

        /// <summary>
        /// Sweeps and withdrawals drawn at random, on coins of their own, on coins they share and on coins a rewind has freed again: what is kept back
        /// from the owner for sweeps, and the coins a request or a sweep may take, are the same with the noted sweeps summed as with each looked at.
        /// </summary>
        [Fact]
        public async Task TheSummedSweeps_GiveWhatEachOfThemGives()
        {
            using var heights = new FixedRowHeights();
            var ceiling = Globals.VaultAccountingV3Height;
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 30;
                await Start();
                var (shared, freed, taken, fees) = (0, 0, 0, new HashSet<long>());
                for (var round = 0; round < 40; round++)
                {
                    var random = new Random(round);
                    var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                    var first = BtcAttestStore.ScriptRowForVault(uid)!;
                    var sweeps = random.Next(1, 12);
                    var many = random.Next(3) == 0;
                    FixedOnOneCoinEach(uid, many ? 60 : random.Next(0, 6), sweeps: false, "p", noted: random.Next(3) > 0, sats: 2_000 + 700 * random.Next(100), pinnedAt: random.Next(2) == 0 ? 1 : Tip);
                    FixedOnOneCoinEach(uid, sweeps, sweeps: true, "s", noted: random.Next(5) > 0, sats: 2_000 + 900 * random.Next(1_200));
                    foreach (var row in BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Where(r => r.IsSweep).ToList())
                    {
                        // Some spend a coin of a withdrawal too, some coins are free again, some rows have another newest transaction or none.
                        if (random.Next(3) == 0 && BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).FirstOrDefault(r => !r.IsSweep) is { } payment)
                        {
                            var coin = BtcAttestStore.Coin(payment.Pins[0].Inputs[0])!;
                            row.Pins[0].Inputs.Add(coin.Outpoint);
                            row.CoinSats?.Add(coin.ValueSats);
                            row.CoinHeights?.Add(coin.CreatedInHeight);
                            coin.AlsoPinnedTo = (coin.AlsoPinnedTo ?? new()).Append(row.Ref).Distinct().ToList();
                            BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint));
                            shared++;
                        }
                        else if (random.Next(4) == 0)
                        {
                            var coin = BtcAttestStore.Coin(row.Pins[0].Inputs[0])!;
                            (coin.Status, coin.FreeOf, coin.PinnedToRef) = (VaultCoinStatus.Unspent, uid, null);
                            BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint));
                            freed++;
                        }
                        if (random.Next(4) == 0) row.Pins.Add(PinnedAgain(row.Pins[0]));
                        if (random.Next(8) == 0) row.Pins.ForEach(p => p.Dead = true);
                        row.Pins[^1].FeeSats = random.Next(200, 300_000);
                        BtcAttestStore.SaveWithdrawal(row);
                    }
                    SeedCoins(uid, first.ScriptHex, random.Next(0, 70), i => 1_000 + 350 * i, (c, _) => c.CreatedInHeight = 3_000, tag: "free");
                    ReplaceTheKey(uid);
                    Globals.VaultAccountingV3Height = random.Next(4) == 0 ? long.MaxValue : 0;
                    (long, string) Read(bool summed)
                    {
                        (VaultFixedRows.SumNothingForTests, KeptFixedRows.OffForTests) = (!summed, false);
                        KeptFixedRows.Forget();
                        var takes = new List<string>();
                        foreach (var rate in new long[] { 2, 30, 500 })
                            foreach (var sats in new long[] { 1_000, 20_000, 60_000_000 })
                                takes.Add(Json(BtcWithdrawals.TakeableCoinsFor(uid, sats, rate, Tip + 60, null, first).Select(t => (t.Coin, t.Holders))));
                        taken += takes.Count(t => t != "[]");
                        return (BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 60), string.Join("\n", takes));
                    }
                    var (summedAll, each) = (Read(true), Read(false));
                    Assert.Equal(each, summedAll);
                    Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 60, useTotals: false), each.Item1);
                    fees.Add(each.Item1);
                }
                Assert.True(shared > 20 && freed > 20 && taken > 100 && fees.Count > 30, $"{shared} coins shared, {freed} freed, {taken} times some to take, {fees.Count} figures");
            }
            finally
            {
                VaultFixedRows.SumNothingForTests = false;
                KeptFixedRows.Forget();
                Globals.VaultAccountingV3Height = ceiling;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }
    }
}
