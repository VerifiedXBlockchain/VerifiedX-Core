using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Short histories over rows that cross the large-row line (CheckpointAccumulator.LargeRowWork), one an epoch of 10 blocks, on one
    /// chain of epochs (so entries of earlier epochs stay): writes, growing, shrinking, deleting, making again, a row under the other
    /// letter case; rollbacks with the rows put back as they were or stamped above the tip; restarts; folds and takings back stopped
    /// at any step; starts without a fold; whole builds. Every checkpoint's commitment against the whole build of the same state; a
    /// difference is counted with its script. A short run by default; CHECKPOINT_HISTORIES=full runs them all (and
    /// CHECKPOINT_HISTORY_EPOCHS, CHECKPOINT_HISTORY_SEED, CHECKPOINT_HISTORY_RESTARTS=0 the random ones).
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointShortHistoryTests : IDisposable
    {
        private const long Gate = 640;
        private readonly ITestOutputHelper _out;
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"ckhist_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly string? _path = Globals.CustomPath;
        private readonly (long, long, long, long, long, long) _prior = (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height, Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight);
        private readonly long _applied = StateData.StateAppliedThrough;
        private readonly (int Budget, int Large, int WhereMet) _p = (CheckpointAccumulator.FoldBudget, CheckpointAccumulator.LargeRowWork, CheckpointAccumulator.FoldWhereMetWork);

        public CheckpointShortHistoryTests(ITestOutputHelper o)
        {
            _out = o;
            Directory.CreateDirectory(_root);
            Globals.CustomPath = _root;
            DbContext.Initialize();
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height, Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = (600, 10, 610, 620, Gate, Gate);
            CheckpointAccumulator.LargeRowWork = 1 * CheckpointAccumulator.RowUnit;
            CheckpointAccumulator.FoldWhereMetWork = 0;     // a small row whose key was folded this epoch is passed, as a dear one is
            Seed();
        }

        private void Seed()
        {
            (_h, _value, _stamp) = (Gate + 1, 1, Gate - 50);
            _before.Clear();
            _commitments.Clear();
            StateData.NoteStateAppliedThrough(Gate);
            At(Gate - 50, () =>
            {
                for (var i = 0; i < 6; i++) Rows("a").Insert(Acc($"xS{i}", 1, 0));
                Rows("a").Insert(Acc("xL0", 1, 80)); Rows("a").Insert(Acc("xL1", 1, 80));
                Rows("c").Insert(Con("uid-0", 1, 0)); Rows("c").Insert(Con("uid-L", 1, 80));
            });
        }

        /// <summary>A second store of its own, the same rows seeded again (the same ids), for a history run beside the first.</summary>
        private void AnotherStore()
        {
            DbContext.CloseDB();
            Directory.CreateDirectory(_root2);
            Globals.CustomPath = _root2;
            DbContext.Initialize();
            StateData.NoteStateAppliedThrough(-1);
            Seed();
        }

        private readonly string _root2 = Path.Combine(Path.GetTempPath(), $"ckhist2_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly List<string> _commitments = new();

        public void Dispose()
        {
            (CheckpointAccumulator.FoldBudget, CheckpointAccumulator.LargeRowWork, CheckpointAccumulator.FoldWhereMetWork) = _p;
            CheckpointAccumulator.FoldForTests = null; CheckpointAccumulator.FoldStepForTests = null; CheckpointAccumulator.UndoStepForTests = null; CheckpointAccumulator.NoteStepForTests = null;
            StateData.NoteStateAppliedThrough(_applied);
            try { DbContext.CloseDB(); } catch { }
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height, Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = _prior;
            Globals.CustomPath = _path;
            StateWriteContext.Clear();
            try { Directory.Delete(_root, true); } catch { }
            try { Directory.Delete(_root2, true); } catch { }
        }

        // ── the state, as documents: "a" accounts, "c" contracts ──
        private static ILiteCollection<BsonDocument> Rows(string c) => c == "a"
            ? DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI, BsonAutoId.Int64)
            : DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI, BsonAutoId.Int64);
        private static long _stamp = Gate - 50;
        private static BsonDocument Acc(string key, int value, int fat) => new() { ["Key"] = key, ["Nonce"] = (long)value, ["Balance"] = (decimal)value, ["StateRoot"] = "r", ["TokenAccounts"] = new BsonArray(Enumerable.Range(0, fat).Select(i => (BsonValue)i)), ["LastModifiedHeight"] = _stamp };
        private static BsonDocument Con(string uid, int value, int fat) => new() { ["SmartContractUID"] = uid, ["OwnerAddress"] = $"o{value}", ["MinterAddress"] = "m", ["PurchaseKeys"] = new BsonArray(Enumerable.Range(0, fat).Select(i => (BsonValue)$"k{i}")), ["LastModifiedHeight"] = _stamp };

        private static void At(long h, Action a) { StateWriteContext.SetHeight(h); _stamp = h; try { a(); } finally { StateWriteContext.Clear(); } }
        private static void Start(long h) { using (StateWriteContext.WritingAt(h)) CheckpointCommitment.OnBlockStart(new Block { Height = h }); }

        private static bool Full => Environment.GetEnvironmentVariable("CHECKPOINT_HISTORIES") == "full";
        private int _combination;
        private long _h;                                              // the next block to start
        private int _value = 1;
        private readonly Dictionary<long, List<BsonDocument>[]> _before = new();   // the rows as before each block's writes
        private static List<BsonDocument>[] Copy() => new[] { "a", "c" }.Select(c => Rows(c).FindAll().Select(d => new BsonDocument(d.ToDictionary(x => x.Key, x => x.Value))).ToList()).ToArray();

        private static BsonDocument? One(string c, string key) => Rows(c).FindAll().FirstOrDefault(d => string.Equals(d[c == "a" ? "Key" : "SmartContractUID"].AsString, key, StringComparison.Ordinal));
        private static string Fat(string c) => c == "a" ? "TokenAccounts" : "PurchaseKeys";

        /// <summary>One operation of a block on the row under a key: w write, g grow, s shrink, d delete, m make (small), M make (large), v/V a row under the other letter case, small or large, - nothing.</summary>
        private void Do(char op, string c, string key, long h)
        {
            var rows = Rows(c);
            var row = One(c, key);
            _value++;
            BsonDocument New(string k, int fat) => c == "a" ? Acc(k, _value, fat) : Con(k, _value, fat);
            switch (op)
            {
                case '-': return;
                case 'w': case 'g': case 's':
                    if (row == null) return;
                    if (c == "a") { row["Balance"] = (decimal)_value; row["Nonce"] = (long)_value; } else row["OwnerAddress"] = $"o{_value}";
                    if (op == 'g') row[Fat(c)] = new BsonArray(Enumerable.Range(0, 80).Select(i => (BsonValue)(c == "a" ? i : $"k{i}")));
                    if (op == 's') row[Fat(c)] = new BsonArray();
                    row["LastModifiedHeight"] = h;
                    rows.Update(row);
                    return;
                case 'd':
                    if (c == "a") return;                              // no rule deletes an account's row
                    if (row == null) return;
                    rows.DeleteMany(BsonExpression.Create("SmartContractUID = @0", key));
                    CheckpointAccumulator.NoteRemoved("scstate", key);
                    return;
                case 'm': case 'M':
                    if (row != null) return;
                    rows.Insert(New(key, op == 'M' ? 80 : 0));
                    return;
                case 'v': case 'V':
                    var other = key.ToUpperInvariant();
                    if (One(c, other) is { } there) { there[c == "a" ? "Nonce" : "OwnerAddress"] = c == "a" ? (BsonValue)(long)_value : $"o{_value}"; there["LastModifiedHeight"] = h; rows.Update(there); return; }
                    rows.Insert(New(other, op == 'V' ? 80 : 0));
                    return;
            }
        }

        private void Restart() { DbContext.CloseDB(); DbContext.Initialize(); }

        /// <summary>A block: its start, then its writes; the state applied through it.</summary>
        private void Block(params (char Op, string Coll, string Key)[] ops)
        {
            Start(_h);
            _before[_h] = Copy();
            if (ops.Length > 0) At(_h, () => { foreach (var (op, c, k) in ops) Do(op, c, k, _h); });
            StateData.NoteStateAppliedThrough(_h);
            _h++;
        }

        /// <summary>A block without writes whose start has a budget of one unit: a row it passes is left waiting.</summary>
        private void BlockWithNothingToSpare()
        {
            var budget = CheckpointAccumulator.FoldBudget;
            CheckpointAccumulator.FoldBudget = 1;
            try { Block(); }
            finally { CheckpointAccumulator.FoldBudget = budget; }
        }

        /// <summary>The last blocks taken back: the rows as they were (a replay), or stamped above the tip (a fast rollback).</summary>
        private void Rollback(int depth, bool asTheyWere)
        {
            var (tip, target) = (_h - 1, _h - 1 - depth);
            StateData.NoteStateAppliedThrough(target);
            var was = _before[target + 1];
            At(tip + 1, () =>
            {
                foreach (var (c, old) in new[] { ("a", was[0]), ("c", was[1]) })
                {
                    var rows = Rows(c);
                    var now = rows.FindAll().ToDictionary(d => d["_id"].AsInt64);
                    foreach (var id in now.Keys.Where(id => old.All(o => o["_id"].AsInt64 != id)).ToList()) { rows.Delete(id); if (c == "c") CheckpointAccumulator.NoteRemoved("scstate", now[id]["SmartContractUID"]); }
                    foreach (var o in old)
                    {
                        if (now.TryGetValue(o["_id"].AsInt64, out var n) && CheckpointCommitment.Canonical(n) == CheckpointCommitment.Canonical(o)) continue;
                        var doc = new BsonDocument(o.ToDictionary(x => x.Key, x => x.Value));
                        if (!asTheyWere) doc["LastModifiedHeight"] = tip + 1;
                        rows.Upsert(doc);
                    }
                }
            });
            StateData.NoteStateAppliedThrough(target);
            _h = target + 1;
        }

        private readonly Dictionary<string, (int Runs, int Bad, List<string> Scripts)> _tally = new();
        private void Epoch(string group, string script, Action body)
        {
            // From the block after the last checkpoint's start.
            Assert.Equal(1, _h % 10);
            foreach (var k in _before.Keys.Where(k => k < _h - 12).ToList()) _before.Remove(k);
            body();
            while (_h % 10 != 1) Block();
            Start(_h);                                                  // its checkpoint; the next epoch's first block starts again (no harm: folds nothing)
            var checkpoint = _h - 1;
            var row = CheckpointCommitment.At(checkpoint)!;
            _commitments.Add(row.Commitment);
            var same = CheckpointCommitment.Compute(checkpoint, row.Previous).Commitment == row.Commitment;
            if (!_tally.TryGetValue(group, out var t)) t = (0, 0, new());
            if (!same) { t.Scripts.Add(script); StateData.NoteStateAppliedThrough(checkpoint - 1); StateData.NoteStateAppliedThrough(checkpoint); }
            _tally[group] = (t.Runs + 1, t.Bad + (same ? 0 : 1), t.Scripts);
        }
        private int Report(Stopwatch w)
        {
            foreach (var (g, t) in _tally) { _out.WriteLine($"{g}: {t.Runs} epochs, {t.Bad} differ{(t.Bad > 0 ? "; first: " + string.Join("  ||  ", t.Scripts.Take(4)) : "")}"); }
            _out.WriteLine($"whole builds {CheckpointAccumulator.BuiltWholeForTests}, folds taken back {CheckpointAccumulator.FoldsTakenBackForTests}, passed {CheckpointAccumulator.RowsPassedForTests}, later folded {CheckpointAccumulator.LaterFoldedForTests}, taken at checkpoints {CheckpointAccumulator.LaterTakenInForTests}; {w.Elapsed.TotalSeconds:N0} s");
            return _tally.Values.Sum(t => t.Bad);
        }

        /// <summary>
        /// Every history of: one operation in block 2, one in block 3, a rollback of 0 to 2 blocks (as they were or stamped), one
        /// operation after it; on a large contract and a large account; with a budget that fits one row and one that fits all;
        /// the block that the rollback leaves idle or not; each beside a small write in every block.
        /// </summary>
        [Theory]
        [InlineData("c")]
        [InlineData("a")]
        public void EveryShortHistory_AroundARollback(string c)
        {
            var w = Stopwatch.StartNew();
            var key = c == "a" ? "xL0" : "uid-L";
            var ops = c == "a" ? "-wsV" : "-wsdMV";      // d then M: made again; s then w or g by the next epoch's first block: shrunk, then grown
            var ran = new HashSet<(int Place, char Op)>();
            foreach (var budget in new[] { 2, 24_576 })
                foreach (var back in new[] { (1, true), (1, false), (2, true), (2, false) })
                    foreach (var o1 in ops) foreach (var o2 in ops) foreach (var o3 in "-ws")
                    {
                        // One in 23 of them, unless full: 23 shares no factor with the numbers of budgets, rollbacks and operations,
                        // so that every operation comes at every place.
                        if (!Full && (++_combination % 23) != 0) continue;
                        ran.UnionWith(new[] { (1, o1), (2, o2), (3, o3) });
                        CheckpointAccumulator.FoldBudget = (budget) * CheckpointAccumulator.RowUnit;
                        Epoch($"{c} budget {budget} rollback {back}", $"{o1}{o2} back {back} {o3}", () =>
                        {
                            // Always from a large row in one spelling.
                            Block();
                            At(_h - 1, () =>
                            {
                                foreach (var d in Rows(c).FindAll().Where(d => d[c == "a" ? "Key" : "SmartContractUID"].AsString == key.ToUpperInvariant()).ToList()) { Rows(c).Delete(d["_id"]); CheckpointAccumulator.NoteRemoved(c == "a" ? "astate" : "scstate", d[c == "a" ? "Key" : "SmartContractUID"]); }
                                Do(One(c, key) == null ? 'M' : 'g', c, key, _h - 1);
                            });
                            Block((o1, c, key), ('w', "a", "xS0"));
                            Block((o2, c, key), ('w', "a", "xS1"));
                            Block();                                    // its start folds the block before
                            if (back.Item1 > 0) Rollback(back.Item1, back.Item2);
                            Block((o3, c, key));
                        });
                    }
            Assert.Equal(0, Report(w));
            Assert.Equal(2 * ops.Length + 3, ran.Count);                // each operation came at each place, each of the three last ones too
        }

        /// <summary>The counters of what the folds and the checkpoint did: passes, later keys folded, folds taken back, keys taken in.</summary>
        private static (long Passed, long LaterFolded, long TakenBack, long TakenIn) Did() => (CheckpointAccumulator.RowsPassedForTests,
            CheckpointAccumulator.LaterFoldedForTests, CheckpointAccumulator.FoldsTakenBackForTests, CheckpointAccumulator.LaterTakenInForTests);

        /// <summary>
        /// That each of the steps the history names took place: before the rollback (<paramref name="atRollback"/>, from
        /// <paramref name="before"/>) a row passed and its key folded with budget to spare; after it the fold taken back (at the
        /// next start, which settles the folds first) and the key taken in again, by a fold with budget to spare or by the
        /// checkpoint, from the entry the taking back put back.
        /// </summary>
        private static void TookPlace((long Passed, long LaterFolded, long TakenBack, long TakenIn) before, (long Passed, long LaterFolded, long TakenBack, long TakenIn) atRollback)
        {
            var now = Did();
            Assert.True(atRollback.Passed > before.Passed, "no row was passed");
            Assert.True(atRollback.LaterFolded > before.LaterFolded, "no key was folded with budget to spare");
            Assert.True(now.TakenBack > atRollback.TakenBack, "no fold was taken back");
            Assert.True(now.LaterFolded + now.TakenIn > atRollback.LaterFolded + atRollback.TakenIn, "the key was not taken in again");
        }

        /// <summary>
        /// A small row passed by its key's mark (a key folded this epoch), its entry dropped by a fold with budget to spare, that
        /// fold taken back while the one that passed the row stands: the entry comes back with the fold taken back, and the
        /// checkpoint takes the key in. With one row's budget and the shipped one, rows put back as they were or stamped above
        /// the tip.
        /// </summary>
        [Theory]
        [InlineData(2, true)]
        [InlineData(2, false)]
        [InlineData(24_576, true)]
        [InlineData(24_576, false)]
        public void AnEntryDroppedInAFoldTakenBack_ComesBack(int budget, bool asTheyWere)
        {
            CheckpointAccumulator.FoldBudget = (budget) * CheckpointAccumulator.RowUnit;
            var before = Did();
            var atRollback = before;
            Epoch("drop taken back", "", () =>
            {
                Block(('w', "a", "xS0"));
                Block(('w', "a", "xS0"));                           // its start folds the row: the key is marked
                BlockWithNothingToSpare();                          // its start passes the row by the mark: an entry, Pending
                Block();                                            // its start folds the key with budget to spare and drops the entry
                Rollback(2, asTheyWere);
                atRollback = Did();
            });
            Assert.Equal(0, Report(Stopwatch.StartNew()));
            TookPlace(before, atRollback);
        }

        /// <summary>
        /// The smallest history the taking back of the set's changes must get right: a large account written, a block that does
        /// not write it, one more start, both blocks taken back, nothing written to the account again. The fold taken back had
        /// folded the Pending key with budget to spare; its entry is put back with the fold. With one row's budget and the
        /// shipped one, rows put back as they were or stamped above the tip.
        /// </summary>
        [Theory]
        [InlineData(2, true)]
        [InlineData(2, false)]
        [InlineData(24_576, true)]
        [InlineData(24_576, false)]
        public void ALargeKeyFoldedWithSpareBudget_InAFoldTakenBack_IsTakenInAtTheCheckpoint(int budget, bool asTheyWere)
        {
            var w = Stopwatch.StartNew();
            CheckpointAccumulator.FoldBudget = (budget) * CheckpointAccumulator.RowUnit;
            var before = Did();
            var atRollback = before;
            Epoch("taken back", "", () =>
            {
                Block(('w', "a", "xL0"));
                BlockWithNothingToSpare();
                Block();
                Rollback(2, asTheyWere);
                atRollback = Did();
            });
            Assert.Equal(0, Report(w));
            TookPlace(before, atRollback);
        }

        /// <summary>
        /// A fold that passes a row and folds its key in the same start, as the row's block fits the budget, taken back: the entries
        /// are as they were before it, and the checkpoint's commitment is the one built whole. A small row passed by its key's mark
        /// and a large one passed by its entry, each written in two blocks; rows put back as they were or stamped above the tip;
        /// the row then left alone or written once more.
        /// </summary>
        [Theory]
        [InlineData("xS0", true, false)]
        [InlineData("xS0", false, false)]
        [InlineData("xS0", true, true)]
        [InlineData("xS0", false, true)]
        [InlineData("xL0", true, false)]
        [InlineData("xL0", false, false)]
        [InlineData("xL0", true, true)]
        [InlineData("xL0", false, true)]
        public void ARowPassedAndFoldedInOneStart_ThatIsTakenBack_LeavesTheEntriesAsTheyWere(string key, bool asTheyWere, bool writtenAgain)
        {
            static List<string> Entries() => DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection).FindAll().Select(e => JsonSerializer.Serialize(e)).OrderBy(e => e, StringComparer.Ordinal).ToList();
            CheckpointAccumulator.FoldBudget = 24_576 * CheckpointAccumulator.RowUnit;
            Epoch("passed and folded, taken back", "", () =>
            {
                Block(('w', "a", key));
                Block(('w', "a", key));                             // its start folds the row: marked, or with an entry
                var (entries, before) = (Entries(), Did());
                Block();                                            // its start passes the row and folds its key
                var folded = Did();
                Assert.Equal((before.Passed + 1, before.LaterFolded + 1), (folded.Passed, folded.LaterFolded));
                Assert.Equal(key == "xL0" ? 1 : 0, Entries().Count);
                Rollback(2, asTheyWere);                            // to before the row's second write: that fold does not stand
                if (writtenAgain) Block(('w', "a", key)); else Block();
                Assert.Equal(folded.TakenBack + 1, Did().TakenBack);
                Assert.Equal(entries, Entries());
            });
            Assert.Equal(0, Report(Stopwatch.StartNew()));
        }

        /// <summary>Random histories of the same operations on six rows, with restarts, folds and takings back that stop at any step, starts without a fold, whole builds, rollbacks.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void RandomHistories(int seed)
        {
            var w = Stopwatch.StartNew();
            RunRandom(seed + int.Parse(Environment.GetEnvironmentVariable("CHECKPOINT_HISTORY_SEED") ?? "0"), fold: true);
            Assert.Equal(0, Report(w));
        }

        /// <summary>The same random history on a node that folds and on one that never folds: every checkpoint's commitment the same.</summary>
        [Theory]
        [InlineData(3)]
        public void RandomHistories_OnANodeThatNeverFolds_GiveTheSameCommitments(int seed)
        {
            seed += int.Parse(Environment.GetEnvironmentVariable("CHECKPOINT_HISTORY_SEED") ?? "0");
            var w = Stopwatch.StartNew();
            var before = CheckpointAccumulator.KeysFoldedForTests;
            RunRandom(seed, fold: true);
            Assert.True(CheckpointAccumulator.KeysFoldedForTests > before);
            var folded = _commitments.ToList();
            AnotherStore();
            before = CheckpointAccumulator.KeysFoldedForTests;
            RunRandom(seed, fold: false);
            Assert.Equal(before, CheckpointAccumulator.KeysFoldedForTests);
            Assert.Equal(folded, _commitments);
            Assert.Equal(0, Report(w));
        }

        private void RunRandom(int seed, bool fold)
        {
            var epochs = int.Parse(Environment.GetEnvironmentVariable("CHECKPOINT_HISTORY_EPOCHS") ?? (Full ? "400" : "15"));
            var restarts = Environment.GetEnvironmentVariable("CHECKPOINT_HISTORY_RESTARTS") != "0";
            var random = new Random(seed);
            CheckpointAccumulator.FoldForTests = fold ? null : false;
            // With a long key of each kind: its name is kept as a digest, and v/V make its other spelling.
            var keys = new[] { ("a", "xL0"), ("a", "xL1"), ("a", "xS0"), ("c", "uid-L"), ("c", "uid-0"), ("c", "uid-n1"), ("c", "uid-n2"),
                ("a", "x" + new string('l', 1_009)), ("c", "uid-" + new string('l', 1_006)) };
            for (var e = 0; e < epochs; e++)
            {
                var script = new List<string>();
                CheckpointAccumulator.FoldBudget = (new[] { 1, 2, 3, 5, 24_576 }[random.Next(5)]) * CheckpointAccumulator.RowUnit;
                script.Add($"b{CheckpointAccumulator.FoldBudget}");
                CheckpointAccumulator.FoldWhereMetWork = new[] { 0, 1, 6 }[random.Next(3)] * CheckpointAccumulator.RowUnit;        // small rows passed by the mark, or folded where met
                script.Add($"m{CheckpointAccumulator.FoldWhereMetWork}");
                var end = _h + 9;
                var restarted = false;
                var whole = false;
                Epoch("random", "", () =>
                {
                    while (_h <= end)
                    {
                        if (restarts && random.Next(12) == 0) { Restart(); restarted = true; script.Add("restart"); }
                        if (random.Next(60) == 0) { StateData.NoteStateAppliedThrough(-1); BtcAttestStore.WipeAll(); StateData.NoteStateAppliedThrough(_h - 1); whole = true; script.Add("wipe"); }
                        if (random.Next(8) == 0)
                        {
                            var (at, n, what) = (random.Next(1, 6), 0, random.Next(3));
                            Action stop = () => { if (++n == at) throw new IOException("stopped"); };
                            if (what == 0) CheckpointAccumulator.FoldStepForTests = stop; else if (what == 1) CheckpointAccumulator.UndoStepForTests = stop; else CheckpointAccumulator.NoteStepForTests = stop;
                            script.Add($"stop{what}@{at}");
                        }
                        var skip = random.Next(10) == 0;
                        if (skip) CheckpointAccumulator.FoldForTests = false;
                        var ops = Enumerable.Range(0, random.Next(0, 5)).Select(_ => { var (c, k) = keys[random.Next(keys.Length)]; return ("wwwgsdmMVv"[random.Next(10)], c, k); }).ToArray();
                        script.Add($"{_h % 10}{(skip ? "x" : "")}:{string.Join(",", ops.Select(o => o.Item1 + o.k))}");
                        try { Block(ops); }
                        catch (IOException) when (CheckpointAccumulator.UndoStepForTests != null) { CheckpointAccumulator.UndoStepForTests = null; }   // a checkpoint's settling stopped: started again
                        finally { CheckpointAccumulator.FoldStepForTests = null; CheckpointAccumulator.UndoStepForTests = null; CheckpointAccumulator.NoteStepForTests = null; CheckpointAccumulator.FoldForTests = fold ? null : false; }
                        var inEpoch = (int)((_h - 1) % 10);
                        if (random.Next(4) == 0 && inEpoch >= 2)
                        {
                            var (depth, asWas) = (random.Next(1, Math.Min(4, inEpoch) + 0), random.Next(2) == 0);
                            Rollback(depth, asWas);
                            script.Add($"back{depth}{(asWas ? "" : "f")}");
                        }
                    }
                });
                var t = _tally["random"];
                if (t.Scripts.Count > 0 && t.Scripts[^1] == "") t.Scripts[^1] = string.Join(" ", script);
            }
            CheckpointAccumulator.FoldForTests = null;
        }
    }
}
