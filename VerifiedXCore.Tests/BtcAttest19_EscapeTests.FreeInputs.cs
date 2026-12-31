using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task ABlockFixingRequestsAndAdmissionsOnTheSameVault_UsesTheFreeCoinsAsTheyChange()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var uid = vault.Uid;
            await Deposit(vault.Script, 200_000_000);
            var key = BtcAttestStore.ScriptRowForVault(uid)!;
            key.RekeyDueSinceVfxHeight = Tip;
            BtcAttestStore.SaveScript(key);
            const int free = 2_000, count = 30;
            SeedCoins(uid, key.ScriptHex, free, i => 30_000 + i, (coin, _) => coin.CreatedInHeight = 1, tag: "spend");
            var block = Enumerable.Range(0, count).Select(_ => Request(uid, 0.00025M)).ToArray();
            var state = SmartContractStateTrei.GetSmartContractState(uid)!;
            var balance = VBTCService.AttestedOwnerSpendable(state, Minter.Address, Tip + 1);
            Assert.True(balance > 0);
            var transfers = Enumerable.Range(1, count).Select(i => Transfer(uid, balance + i * 0.00000001M, _other)).ToArray();
            foreach (var request in block)
            {
                var (ok, why) = await Verify(request, Tip + 1);
                Assert.True(ok, why);
            }

            using var reads = CountedAttestStore.Install();
            var start = BtcAttestStore.FreeCoinsVisitedForTests;
            using var turn = new SemaphoreSlim(0);
            using var done = new SemaphoreSlim(0);
            using var stop = new CancellationTokenSource();
            var seen = 0L;
            var admissions = Task.Run(async () =>
            {
                foreach (var tx in transfers)
                {
                    await turn.WaitAsync(stop.Token);
                    try
                    {
                        using var scope = VaultFigureReads.Open(admission: true, transfer: true);
                        var result = await TransactionValidatorService.VerifyTX(tx);
                        Assert.False(result.Item1);
                        seen += VaultFigureReads.ReadsInScope;
                    }
                    finally { done.Release(); }
                }
            });
            long pinned = 0;
            var prior = FixedFigures.FailBetweenForTests;
            var checks = 0;
            try
            {
                // A request first waits. Interleave at its second write, with the coins pinned.
                FixedFigures.FailBetweenForTests = () =>
                {
                    var now = BtcAttestStore.Total(uid).PinnedSats;
                    if (now == pinned) return;
                    pinned = now;
                    turn.Release();
                    if (!done.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The transfer check did not finish.");
                    checks++;
                };
                await Apply(Tip + 1, block);
                Assert.Equal(count, checks);
                await admissions;
            }
            finally
            {
                FixedFigures.FailBetweenForTests = prior;
                stop.Cancel();
                try { await admissions; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { Assert.True(checks < count); }
            }
            var visited = BtcAttestStore.FreeCoinsVisitedForTests - start;
            var rows = reads.Documents(BtcAttestStore.Coins);
            Console.WriteLine($"{count} requests and {checks} refused transfers read {rows} coin rows, visited {visited} free coins and took {seen} figures");
            Assert.All(block, request => Assert.Equal(VaultWithdrawalState.Pinned, Row(request, uid).State));
            Assert.True(seen >= count);
            Assert.InRange(visited, free + count - 2, free + 3 * count);
            Assert.InRange(rows, free, 3 * free);
            Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1, useTotals: false),
                BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1));
        }

        [Fact]
        public async Task FreeInputsFollowTheStoreThroughPinsReleasesAndChangesOfKey()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var key = BtcAttestStore.ScriptRowForVault(uid)!;
            var rnd = new Random(1294);
            FixedOnOneCoinEach(uid, 4, true, "swept");
            FixedOnOneCoinEach(uid, 7, false, "payment");
            SeedCoins(uid, null, 33, i => 600 + i, tag: "early");
            SeedCoins(uid, key.ScriptHex, 310, i => i % 2 == 0 ? 2_000 : rnd.Next(575, 1_000_000), tag: "same");
            ReplaceTheKey(uid);
            var second = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            SeedCoins(uid, second, 63, i => 800 + i, tag: "new");
            ReplaceTheKey(uid);
            // The inputs of the fixed sweeps too: one that is free, as a rewind may leave it, is not to be moved again.
            var sweeps = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Where(r => r.IsSweep).ToDictionary(r => r.LiveCoins().Single(), r => r.Ref);
            var points = BtcAttestStore.FreeCoinsOf(uid).Select(c => c.Outpoint).Concat(Enumerable.Repeat(sweeps.Keys, 30).SelectMany(o => o)).ToArray();
            var (freed, held) = (0, 0);
            void Check()
            {
                var db = BtcAttestStore.Db;
                foreach (var script in new[] { key.ScriptHex, second })
                {
                    var first = script == key.ScriptHex;
                    var fresh = BtcAttestStore.FreeCoinsWorth(uid, script, first, 115L * BtcWithdrawals.SweepFeeRate / 2 + 1, db);
                    var kept = BtcAttestStore.FreeValues(uid, script, first, db);
                    Assert.Equal(fresh.Select(c => c.ValueSats), ValuesOf(kept));
                    Assert.Equal(BtcCanonicalWithdrawal.MovableSweeps(fresh.Select(c => c.ValueSats), BtcWithdrawals.SweepFeeRate).ToArray(),
                        kept.Sweeps(null).ToArray());
                }
                Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1, useTotals: false),
                    BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1));
                if (BtcAttestStore.CoinsAt(sweeps.Keys, db).Values.Any(c => c.Status == VaultCoinStatus.Unspent)) freed++; else held++;
            }
            Check();
            for (int turn = 0; turn < 120; turn++)
            {
                var db = BtcAttestStore.Db;
                Assert.True(db.BeginTrans());
                try
                {
                    for (var step = 0; step < 4; step++)
                    {
                        var point = points[rnd.Next(points.Length)];
                        var was = BtcAttestStore.Coin(point)!;
                        var next = BtcAttestStore.Coin(point)!;
                        next.Status = rnd.Next(4) switch
                        {
                            0 => VaultCoinStatus.Pinned, 1 => VaultCoinStatus.Spent, _ => VaultCoinStatus.Unspent
                        };
                        next.PinnedToRef = next.Status == VaultCoinStatus.Pinned ? sweeps.GetValueOrDefault(point, "pin") : null;
                        if (step == 0) next.ScriptHex = new[] { null, key.ScriptHex, second }[rnd.Next(3)];
                        if (step == 1) next.ValueSats = new long[] { 575, 576, 2_000, 10_000 }[rnd.Next(4)];
                        BtcAttestStore.SaveCoin(next, was);
                    }
                    if (turn % 9 == 0)
                    {
                        var row = BtcAttestStore.ScriptRow(key.ScriptHex)!;
                        row.StrandedSinceVfxHeight = row.StrandedSinceVfxHeight == 0 ? Tip : 0;
                        BtcAttestStore.SaveScript(row);
                    }
                    // Now and then every sweep holds its input again.
                    if (turn % 8 == 0)
                        foreach (var (point, sweep) in sweeps)
                        {
                            var next = BtcAttestStore.Coin(point)!;
                            (next.Status, next.PinnedToRef) = (VaultCoinStatus.Pinned, sweep);
                            BtcAttestStore.SaveCoin(next, BtcAttestStore.Coin(point));
                        }
                    Check();
                    if (turn % 5 == 0) Assert.True(db.Rollback());
                    else Assert.True(db.Commit());
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
                if (turn == 39)
                {
                    using var reopened = CountedAttestStore.Install();
                    Check();
                }
                if (turn % 5 == 0) Check();
            }
            Assert.True(freed >= 20 && held >= 5, $"{freed} with an input free, {held} with each held");
        }

        [Fact]
        public async Task FreeInputsOfTwoStoresAndOfAWriterThatRollsBack_StayApart()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var key = BtcAttestStore.ScriptRowForVault(uid)!;
            key.RekeyDueSinceVfxHeight = Tip;
            BtcAttestStore.SaveScript(key);
            var script = key.ScriptHex;
            SeedCoins(uid, script, 111, i => 5_000 + i);
            var store = BtcAttestStore.Db;
            using var other = new LiteDatabase(new System.IO.MemoryStream());
            BtcAttestStore.EnsureIndexes(other);
            BtcAttestStore.SaveScript(BtcAttestStore.ScriptRow(script)!, other);
            var point = BtcAttestStore.FreeCoinsOf(uid)[0].Outpoint;
            BtcAttestStore.SaveCoin(BtcAttestStore.Coin(point)!, null, other);
            VaultFixedRows.ByKey Read(LiteDatabase db) => BtcAttestStore.FreeValues(uid, script, true, db);
            long Fees(LiteDatabase db)
            {
                var fresh = BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1, useTotals: false);
                Assert.Equal(fresh, BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1));
                return fresh;
            }
            var original = Read(store);
            var separate = Read(other);
            var originalFee = Fees(store);
            var separateFee = Fees(other);
            Assert.True(originalFee > separateFee);
            Assert.Equal(1, separate.Count);
            var value = BtcAttestStore.Coin(point)!.ValueSats;
            foreach (var commit in new[] { false, true })
            {
                var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var finish = new ManualResetEventSlim();
                var writer = Task.Run(() =>
                {
                    Assert.True(store.BeginTrans());
                    try
                    {
                        var coin = BtcAttestStore.Coin(point)!;
                        coin.Status = VaultCoinStatus.Pinned;
                        coin.PinnedToRef = "one";
                        BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(point));
                        Assert.Equal(110, Read(store).Count);
                        Assert.True(Fees(store) < originalFee);
                        changed.SetResult(true);
                        Assert.True(finish.Wait(TimeSpan.FromSeconds(30)));
                        Assert.True(commit ? store.Commit() : store.Rollback());
                    }
                    catch
                    {
                        store.Rollback();
                        throw;
                    }
                });
                try
                {
                    await Task.WhenAny(changed.Task, writer).WaitAsync(TimeSpan.FromSeconds(30));
                    // One set is kept for the key. It goes back to what this reader sees without reading a coin.
                    var visited = BtcAttestStore.FreeCoinsVisitedForTests;
                    Assert.Equal(ValuesOf(original), ValuesOf(Read(store)));
                    Assert.InRange(BtcAttestStore.FreeCoinsVisitedForTests - visited, 0, 1);
                    Assert.Equal(originalFee, Fees(store));
                    Assert.Same(separate, Read(other));
                    Assert.Equal(separateFee, Fees(other));
                }
                finally
                {
                    finish.Set();
                    await writer;
                }
                Assert.Equal(commit ? 110 : 111, Read(store).Count);
                Assert.Equal(commit, Fees(store) < originalFee);
                Assert.Equal(111, original.Count);
                Assert.Contains(value, ValuesOf(original));
                Assert.Equal(!commit, ValuesOf(Read(store)).Contains(value));
                Assert.Same(separate, Read(other));
            }
        }

        [Fact]
        public void FreeInputsStayInOrderThroughSplitsAndEmptyRuns()
        {
            var prior = new VaultFixedRows.ByKey();
            var random = new Random(850);
            var values = new List<long>();
            var fixedValues = new VaultFixedRows.ByKey();
            fixedValues.Add(false, 1_001);
            fixedValues.Add(false, 27_000);
            fixedValues.Finish();
            void Check(VaultFixedRows.ByKey sums)
            {
                var all = values.Concat(new long[] { 1_001, 27_000, 2_000 });
                Assert.Equal(values.Count, sums.Count);
                Assert.Equal(values.Sum(), sums.Total);
                Assert.Equal(BtcCanonicalWithdrawal.MovableSweeps(all, BtcWithdrawals.SweepFeeRate).ToArray(),
                    sums.Sweeps(new() { 2_000 }, fixedValues).ToArray());
            }
            for (int step = 0; step < 1_200; step++)
            {
                var adding = step < 600;
                var index = adding ? -1 : random.Next(values.Count);
                long value = adding ? (step % 2 == 0 ? 900 : random.Next(576, 100_000)) : values[index];
                var next = prior.Changed(new() { adding ? value : -value })!;
                Check(prior);
                if (adding) values.Add(value);
                else values.RemoveAt(index);
                prior = next;
            }
            Check(prior);

            // Many at once, in one pass: as many as there are, or thousands, some of them coming and going in the same step.
            foreach (var (count, step) in new[] { (3_000, 1), (1, 2), (2_500, 3), (5_000, 4), (40, 5), (9_000, 6) })
            {
                var changes = Enumerable.Range(0, count).Select(i => i % 3 == 0 ? 7_000L : random.Next(576, 100_000)).ToList();
                var gone = values.OrderBy(_ => random.Next()).Take(step % 2 == 0 ? values.Count - 7 : values.Count / 3).ToList();
                var before = values.ToList();
                values.AddRange(changes);
                gone.ForEach(value => values.Remove(value));
                var next = prior.Changed(changes.Concat(gone.Select(value => -value)).Append(812).Append(-812).ToList())!;
                Check(next);
                Assert.Equal(before.Sum(), prior.Total);
                Assert.Null(next.Changed(new() { -575 }));
                Assert.Null(next.Changed(Enumerable.Repeat(-7_000L, values.Count(v => v == 7_000) + 1).ToList()));
                prior = next;
            }
            Assert.Equal(0, prior.Changed(values.Select(value => -value).ToList())!.Count);
        }

        [Fact]
        public async Task FreeInputsAfterALargeBatch_AreNotReadAgain()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var script = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            const int batch = 5_000, left = 55;
            SeedCoins(uid, script, batch + left, _ => 8_000);
            using var reads = CountedAttestStore.Install();
            var stored = BtcAttestStore.FreeCoinsOf(uid);
            var byPoint = BtcAttestStore.FreeCoinsOf(uid).ToDictionary(c => c.Outpoint);
            VaultFixedRows.ByKey Read() => BtcAttestStore.FreeValues(uid, script, true, null);
            var before = Read();
            BtcAttestStore.SaveCoinHolders(stored.Take(batch).Select(c =>
            {
                var next = byPoint[c.Outpoint];
                next.Status = VaultCoinStatus.Pinned;
                next.PinnedToRef = "payment";
                return (next, c);
            }));
            reads.Reset();
            var after = Read();
            Assert.Equal(left, after.Count);
            Assert.Equal(0, reads.Documents(BtcAttestStore.Coins));
            Assert.Same(after, Read());
            BtcAttestStore.SaveCoin(stored[0], byPoint[stored[0].Outpoint]);
            reads.Reset();
            Assert.Equal(left + 1, Read().Count);
            Assert.Equal(0, reads.Documents(BtcAttestStore.Coins));
            Assert.Equal(batch + left, before.Count);
            Assert.Equal(left, after.Count);
        }
    }
}
