using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>
        /// A vault of several keys and what happens to its coins, one random step at a time, each written with the store's own writers. A step looks up
        /// what it changes, so a change that was taken back is simply not found by the next one.
        /// </summary>
        private sealed class FeeHistory
        {
            private readonly Random _random;
            private readonly string _uid, _asker, _to;
            private readonly List<string> _coins = new(), _rows = new();
            private int _made;
            public readonly Dictionary<string, int> Steps = new(StringComparer.Ordinal);

            public FeeHistory(string uid, string asker, int seed)
            {
                (_uid, _asker, _random, _to) = (uid, asker, new Random(seed), ScriptOf(BtcDest).ToHex());
                _coins.AddRange(BtcAttestStore.CoinsOf(uid).Select(c => c.Outpoint).OrderBy(o => o, StringComparer.Ordinal));
            }

            private long Value() => _random.Next(5) switch { 0 => _random.Next(560, 600), 1 => 1_500, 2 => 5_000, 3 => _random.Next(1_000, 9_000), _ => _random.Next(9_000, 400_000) };
            private T One<T>(IReadOnlyList<T> of) => of[_random.Next(of.Count)];
            private List<VaultDepositScriptRow> Keys(LiteDatabase db) => BtcAttestStore.ScriptRowsForVault(_uid, db);
            private VaultCoinRow? Coin(string outpoint, LiteDatabase db) => BtcAttestStore.Coin(outpoint, db);

            private void Write(string outpoint, LiteDatabase db, Action<VaultCoinRow> change)
            {
                if (Coin(outpoint, db) is not { } next) return;
                change(next);
                BtcAttestStore.SaveCoin(next, Coin(outpoint, db), db);
            }

            private static void Free(VaultCoinRow c) => (c.Status, c.PinnedToRef, c.AlsoPinnedTo) = (VaultCoinStatus.Unspent, null, null);
            private static void Held(VaultCoinRow c, string by) => (c.Status, c.PinnedToRef) = (VaultCoinStatus.Pinned, by);
            private static void Spent(VaultCoinRow c) => (c.Status, c.SpentInHeight) = (VaultCoinStatus.Spent, 4_010);

            /// <summary>The first few coins in one state from a random place on.</summary>
            private List<VaultCoinRow> Some(int most, VaultCoinStatus status, LiteDatabase db, Func<VaultCoinRow, bool>? which = null)
            {
                var found = new List<VaultCoinRow>();
                var from = _random.Next(_coins.Count);
                for (var i = 0; i < Math.Min(_coins.Count, 40 + 4 * most) && found.Count < most; i++)
                    if (Coin(_coins[(from + i) % _coins.Count], db) is { } coin && coin.Status == status && which?.Invoke(coin) != false) found.Add(coin);
                return found;
            }

            private VaultWithdrawalRow? Fixed(LiteDatabase db, Func<VaultWithdrawalRow, bool>? which = null)
            {
                if (_rows.Count == 0) return null;
                var from = _random.Next(_rows.Count);
                for (var i = 0; i < _rows.Count; i++)
                    if (BtcAttestStore.Withdrawal(_rows[(from + i) % _rows.Count], db) is { State: VaultWithdrawalState.Pinned } row && which?.Invoke(row) != false) return row;
                return null;
            }

            private static void Note(VaultWithdrawalRow row, LiteDatabase db)
            {
                var coins = row.LiveCoins().Select(o => BtcAttestStore.Coin(o, db)!).ToList();
                var keys = coins.Select(c => BtcAttestStore.ScriptRowOfCoin(c, db)?.ScriptHex).Distinct().ToList();
                (row.CoinSats, row.CoinHeights, row.CoinsKeyScriptHex) = (coins.Select(c => c.ValueSats).ToList(), coins.Select(c => c.CreatedInHeight).ToList(), keys.Count == 1 ? keys[0] : null);
            }

            private void Fix(LiteDatabase db)
            {
                var kind = _random.Next(5); // sweeps mostly, payments, an exit part
                var first = Some(1, VaultCoinStatus.Unspent, db).FirstOrDefault();
                if (first == null) return;
                var coins = Some(1 + _random.Next(5), VaultCoinStatus.Unspent, db, c => c.ScriptHex == first.ScriptHex && c.Outpoint != first.Outpoint).Prepend(first).ToList();
                var n = ++_made;
                var row = new VaultWithdrawalRow
                {
                    Ref = kind < 3 ? $"{BtcWithdrawals.SweepPrefix}{_uid}|g0@{n}#0" : $"{n:x64}|{_uid}", RequestHash = kind < 3 ? "" : $"{n:x64}", SmartContractUID = _uid,
                    AmountSats = coins.Sum(c => c.ValueSats), FeeRate = 10, RequestVfxHeight = 1, IsSweep = kind < 3, IsBridgeExit = kind == 4,
                    State = VaultWithdrawalState.Pinned, DestinationScriptHex = _to, Requester = _asker,
                    Pins = new() { new VaultPin { Txid = $"{n:x64}", Inputs = coins.Select(c => c.Outpoint).ToList(), FeeRate = 10, FeeSats = 1_000 + _random.Next(500), ChangeSats = _random.Next(3) * 700, DestinationSats = 5_000, PinnedAtVfxHeight = Tip } },
                };
                BtcAttestStore.SaveWithdrawal(row, db);
                _rows.Add(row.Ref);
                foreach (var coin in coins) Write(coin.Outpoint, db, c => Held(c, row.Ref));
                if (_random.Next(2) == 0) return; // noted by a later step, as by the next block's start
                Note(row, db);
                BtcAttestStore.SaveWithdrawal(row, db);
            }

            public void Step(LiteDatabase db)
            {
                var kind = _random.Next(108);
                var name = kind switch
                {
                    < 14 => "pin", < 26 => "free", < 34 => "spend", < 46 => "make", < 52 => "value", < 55 => "key of a coin", < 66 => "fix", < 71 => "note", < 75 => "raise",
                    < 82 => "settle", < 86 => "close", < 90 => "free a swept coin", < 92 => "take over", < 95 => "pin many", < 97 => "strand", < 98 => "due", < 100 => "replace", _ => "key of a swept coin",
                };
                Steps[name] = Steps.GetValueOrDefault(name) + 1;
                switch (name)
                {
                    case "pin": foreach (var c in Some(1, VaultCoinStatus.Unspent, db)) Write(c.Outpoint, db, x => Held(x, "wait")); break;
                    case "free": foreach (var c in Some(1, VaultCoinStatus.Pinned, db, c => c.PinnedToRef == "wait")) Write(c.Outpoint, db, Free); break;
                    case "spend": foreach (var c in Some(1, VaultCoinStatus.Unspent, db)) Write(c.Outpoint, db, Spent); break;
                    case "make":
                        var n = ++_made;
                        var script = _random.Next(5) == 0 ? null : One(Keys(db)).ScriptHex; // without one: the first key's
                        BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = $"{n + 1_000_000:x64}:{n % 3}", SmartContractUID = _uid, ScriptHex = script, Status = VaultCoinStatus.Unspent, ValueSats = Value(), CreatedInHeight = 3_990 + n % 5 }, null, db);
                        _coins.Add($"{n + 1_000_000:x64}:{n % 3}");
                        break;
                    case "value": foreach (var c in Some(1, VaultCoinStatus.Unspent, db)) Write(c.Outpoint, db, x => x.ValueSats = Value()); break;
                    case "key of a coin": foreach (var c in Some(1, VaultCoinStatus.Unspent, db)) Write(c.Outpoint, db, x => x.ScriptHex = One(Keys(db)).ScriptHex); break;
                    case "fix": Fix(db); break;
                    case "note":
                        if (Fixed(db, r => r.CoinSats == null) is { } unnoted) { Note(unnoted, db); BtcAttestStore.SaveWithdrawal(unnoted, db); }
                        break;
                    case "raise":
                        if (Fixed(db, r => r.Pins.Count < 4) is not { } raised) break;
                        var last = raised.Pins[^1];
                        foreach (var pin in raised.Pins) pin.Superseded = true;
                        raised.Pins.Add(new VaultPin { Txid = $"{++_made:x64}", Inputs = last.Inputs.ToList(), FeeRate = 2 * last.FeeRate, FeeSats = 2 * last.FeeSats, ChangeSats = last.ChangeSats, DestinationSats = last.DestinationSats, PinnedAtVfxHeight = Tip });
                        BtcAttestStore.SaveWithdrawal(raised, db);
                        break;
                    case "settle":
                        if (Fixed(db) is not { } paid) break;
                        foreach (var o in paid.LiveCoins()) Write(o, db, Spent);
                        paid.State = VaultWithdrawalState.Settled;
                        BtcAttestStore.SaveWithdrawal(paid, db);
                        break;
                    case "close":
                        if (Fixed(db) is not { } closed) break;
                        closed.State = VaultWithdrawalState.Void;
                        BtcAttestStore.SaveWithdrawal(closed, db);
                        BtcAttestStore.SaveCoinHolders(closed.LiveCoins().Select(o => (Now: Coin(o, db)!, Was: Coin(o, db)!)).Where(c => c.Was.PinnedToRef == closed.Ref && c.Was.AlsoPinnedTo == null)
                            .Select(c => { Free(c.Now); return (c.Now, c.Was); }).ToList(), db);
                        break;
                    case "free a swept coin":
                        if (Fixed(db, r => r.IsSweep) is { } sweep) Write(One(sweep.LiveCoins()), db, Free);
                        break;
                    case "key of a swept coin": // free, with another script or without one
                        if (Fixed(db, r => r.IsSweep) is { } swept) Write(One(swept.LiveCoins()), db, c => { Free(c); c.ScriptHex = _random.Next(2) == 0 ? null : One(Keys(db)).ScriptHex; });
                        break;
                    case "take over": // another payment on the coins of one that has stopped moving
                        if (Fixed(db, r => !r.IsSweep) is not { } stopped) break;
                        var over = new VaultWithdrawalRow
                        {
                            Ref = $"{++_made:x64}|{_uid}", RequestHash = $"{_made:x64}", SmartContractUID = _uid, AmountSats = stopped.AmountSats, FeeRate = 40, RequestVfxHeight = 1,
                            State = VaultWithdrawalState.Pinned, DestinationScriptHex = _to, Requester = _asker,
                            Pins = new() { new VaultPin { Txid = $"{_made:x64}", Inputs = stopped.LiveCoins(), FeeRate = 40, FeeSats = 4_000, DestinationSats = 5_000, PinnedAtVfxHeight = Tip } },
                        };
                        BtcAttestStore.SaveWithdrawal(over, db);
                        _rows.Add(over.Ref);
                        foreach (var o in over.LiveCoins()) Write(o, db, c => { if (c.Status == VaultCoinStatus.Pinned) c.AlsoPinnedTo = new() { over.Ref }; });
                        break;
                    case "pin many": Many(5 + _random.Next(60), db); break;
                    case "strand":
                        var stranded = One(Keys(db));
                        stranded.StrandedSinceVfxHeight = stranded.StrandedSinceVfxHeight == 0 ? Tip : 0;
                        BtcAttestStore.SaveScript(stranded, db);
                        break;
                    case "due":
                        var current = BtcAttestStore.ScriptRowForVault(_uid, db)!;
                        current.RekeyDueSinceVfxHeight = current.RekeyDueSinceVfxHeight == 0 ? Tip : 0;
                        BtcAttestStore.SaveScript(current, db);
                        break;
                    case "replace":
                        if (Keys(db).Count >= 7) break;
                        var (old, next) = (BtcAttestStore.ScriptRowForVault(_uid, db)!, BtcAttestStore.ScriptRowForVault(_uid, db)!);
                        (next.ScriptHex, next.Generation, next.KeyUID, next.RekeyDueSinceVfxHeight, next.StrandedSinceVfxHeight) = (ScriptOf(NewTaprootAddress()).ToHex(), old.Generation + 1, $"{_uid}-g{old.Generation + 1}", 0, 0);
                        BtcAttestStore.SaveScript(next, db);
                        old.RetiredAtVfxHeight = Tip;
                        BtcAttestStore.SaveScript(old, db);
                        break;
                }
            }

            /// <summary>Coins that are free are held and coins that wait are freed, in one write.</summary>
            public int Many(int count, LiteDatabase db)
            {
                var changes = Some(count, VaultCoinStatus.Unspent, db).Concat(Some(count / 4, VaultCoinStatus.Pinned, db, c => c.PinnedToRef == "wait")).DistinctBy(c => c.Outpoint).Select(was =>
                {
                    var now = Coin(was.Outpoint, db)!;
                    if (was.Status == VaultCoinStatus.Unspent) Held(now, "wait"); else Free(now);
                    return (now, was);
                }).ToList();
                BtcAttestStore.SaveCoinHolders(changes, db);
                return changes.Count;
            }

            /// <summary>Rows written without their writers, and what is worked out from them made again, as a restore does.</summary>
            public void Restore(LiteDatabase db)
            {
                var rows = db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
                foreach (var coin in Some(6, VaultCoinStatus.Unspent, db))
                {
                    coin.ValueSats = Value();
                    rows.Update(coin);
                }
                BtcAttestStore.RebuildKeyCoins(db);
                BtcAttestStore.RebuildHeldByKey(db);
                FixedFigures.WorkOutAll(db);
                BtcAttestStore.NoteScriptsWritten();
                BtcAttestStore.NoteWritten();
            }
        }

        /// <summary>A vault with a due key, three replaced ones and coins under each: few, hundreds, more than a thousand, and some that say no script.</summary>
        private async Task<string> VaultWithAHistory(int large)
        {
            var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
            string Script() => BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            SeedCoins(uid, null, 12, i => 700 + 900 * i, tag: "early");
            SeedCoins(uid, Script(), 45, i => 2_000 + 700 * i, tag: "first");
            ReplaceTheKey(uid);
            SeedCoins(uid, Script(), large, i => 580 + 13 * (i % 400), tag: "second");
            ReplaceTheKey(uid);
            SeedCoins(uid, Script(), 7, i => 1_500 + i, tag: "third");
            ReplaceTheKey(uid);
            SeedCoins(uid, Script(), 130, i => 3_000 + 41 * i, tag: "due");
            var due = BtcAttestStore.ScriptRowForVault(uid)!;
            due.RekeyDueSinceVfxHeight = Tip;
            BtcAttestStore.SaveScript(due);
            return uid;
        }

        /// <summary>
        /// Whatever happens to a vault's coins, keys and fixed withdrawals, and however it is written (alone, together, in a transaction that is taken
        /// back, before the store is opened again or its rows are restored, beside another store with the same vault), its sweep fees are the plain walk's.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task TheSweepFeesThroughARandomHistory_AreThePlainWalksAfterEveryStep(int seed)
        {
            const int turns = 170;
            using var heights = new FixedRowHeights();
            await Start();
            var uid = await VaultWithAHistory(large: 1_400);
            var history = new FeeHistory(uid, Minter.Address, seed);
            var random = new Random(100 + seed);
            using var other = new LiteDatabase(new MemoryStream());
            BtcAttestStore.EnsureIndexes(other);
            foreach (var key in BtcAttestStore.ScriptRowsForVault(uid)) BtcAttestStore.SaveScript(key, other);
            foreach (var coin in BtcAttestStore.CoinsOf(uid).Where((_, i) => i % 9 == 0)) BtcAttestStore.SaveCoin(coin, null, other);
            FixedFigures.NoteAllWorkedOut(true); // as before the second store was opened

            var (compared, positive, batch) = (0, 0, 0);
            var different = new HashSet<long>();
            void Check(LiteDatabase db, string step)
            {
                var walked = BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1, useTotals: false);
                var fees = BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1);
                Assert.True(walked == fees, $"seed {seed}, comparison {compared}, {step}: {fees}, by the plain walk {walked}");
                compared++;
                if (walked > 0) positive++;
                different.Add(walked);
            }
            Check(BtcAttestStore.Db, "at the start");
            Check(other, "the other store at the start");
            for (var turn = 0; turn < turns; turn++)
            {
                var db = turn % 6 == 5 ? other : BtcAttestStore.Db;
                if (turn == 60 || turn == 120)
                {
                    batch = Math.Max(batch, history.Many(1_150, BtcAttestStore.Db));
                    Check(BtcAttestStore.Db, "after many coins at once");
                }
                if (turn % 40 == 39)
                {
                    history.Restore(db);
                    Check(db, "after a restore");
                }
                if (turn % 50 == 49)
                {
                    CountedAttestStore.Install(DbContext.OpenAttestation);
                    db = BtcAttestStore.Db;
                    Check(db, "opened again");
                }
                if (random.Next(3) == 0)
                {
                    history.Step(db);
                    Check(db, "after a write");
                    continue;
                }
                Assert.True(db.BeginTrans());
                var commit = random.Next(3) != 0;
                try
                {
                    for (var left = 1 + random.Next(4); left > 0; left--)
                    {
                        history.Step(db);
                        if (random.Next(4) != 0) Check(db, "inside a transaction"); // sometimes several writes between two figures
                    }
                    Assert.True(commit ? db.Commit() : db.Rollback());
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
                Check(db, commit ? "after a commit" : "after a rollback");
            }
            Check(BtcAttestStore.Db, "at the end");
            Check(other, "the other store at the end");
            Console.WriteLine($"seed {seed}: {compared} figures compared, {positive} above zero, {different.Count} different ones; {batch} coins in one write; {string.Join(", ", history.Steps.OrderBy(s => s.Key).Select(s => $"{s.Key} {s.Value}"))}");
            Assert.True(compared >= 375);
            Assert.True(positive > compared / 2 && different.Count > compared / 5);
            Assert.True(batch > 1_100);
        }

        /// <summary>
        /// One thread writes in transactions, a third of them taken back, while two others ask for the vault's sweep fees all the time. None of them
        /// fails, and whenever nothing is being written the figure is the plain walk's, on every thread.
        /// </summary>
        [Fact]
        public async Task TheSweepFeesAskedForBesideAWriter_AreThePlainWalksWheneverItRests()
        {
            const int writes = 240, mostAsked = 20_000;
            using var heights = new FixedRowHeights();
            await Start();
            var uid = await VaultWithAHistory(large: 300);
            CountedAttestStore.Install(DbContext.OpenAttestation);
            var db = BtcAttestStore.Db;
            var history = new FeeHistory(uid, Minter.Address, 77);
            var random = new Random(78);
            var limit = TimeSpan.FromSeconds(30);
            using var writing = new ReaderWriterLockSlim();
            using var stop = new CancellationTokenSource();
            var (asked, atRest) = (0, 0);
            void Compare(string who)
            {
                var walked = BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1, useTotals: false);
                var fees = BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1);
                Assert.True(walked == fees, $"{who} at rest: {fees}, by the plain walk {walked}");
                Interlocked.Increment(ref atRest);
            }
            void Read()
            {
                for (var i = 0; i < mostAsked && !stop.IsCancellationRequested; i++)
                {
                    if (i % 6 != 5)
                    {
                        Assert.True(BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1) >= 0);
                        Interlocked.Increment(ref asked);
                        continue;
                    }
                    Assert.True(writing.TryEnterReadLock(limit));
                    try { Compare("a reader"); }
                    finally { writing.ExitReadLock(); }
                }
            }
            void Write()
            {
                try
                {
                    for (var i = 0; i < writes; i++)
                    {
                        Assert.True(writing.TryEnterWriteLock(limit));
                        try
                        {
                            Assert.True(db.BeginTrans());
                            try
                            {
                                for (var left = 1 + random.Next(4); left > 0; left--) history.Step(db);
                                if (i % 4 == 0) BtcWithdrawals.ReadSweepFeesAhead(uid, db, Tip + 1); // the writer's own view of what it has not committed
                                Assert.True(i % 3 == 2 ? db.Rollback() : db.Commit());
                            }
                            catch
                            {
                                db.Rollback();
                                throw;
                            }
                        }
                        finally { writing.ExitWriteLock(); }
                        if (i % 5 != 0) continue;
                        Assert.True(writing.TryEnterReadLock(limit));
                        try { Compare("the writer"); }
                        finally { writing.ExitReadLock(); }
                    }
                }
                finally { stop.Cancel(); }
            }
            var threads = new[] { Task.Factory.StartNew(Read, TaskCreationOptions.LongRunning), Task.Factory.StartNew(Read, TaskCreationOptions.LongRunning), Task.Factory.StartNew(Write, TaskCreationOptions.LongRunning) };
            await Task.WhenAll(threads).WaitAsync(TimeSpan.FromMinutes(3));
            Compare("the last");
            Console.WriteLine($"{writes} transactions beside {asked} figures asked for and {atRest} compared at rest");
            Assert.True(asked >= writes && atRest >= writes / 2);
        }
    }
}
