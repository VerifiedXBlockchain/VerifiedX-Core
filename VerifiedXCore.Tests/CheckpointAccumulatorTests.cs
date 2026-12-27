using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.CommitmentAccumulatorHeight a checkpoint's commitment takes the committed collections by a set hash kept up to
    /// date by the rows written since the checkpoint before, not by reading every row: its work no longer grows with every account
    /// ever made. The kept value a block brings to each checkpoint must equal the one built whole from the same state, whatever
    /// was written, emptied, removed or taken back on the way. Checkpoints every 10 blocks, the set hash from 640.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointAccumulatorTests : IDisposable
    {
        private const long Gate = 640;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (long Vote, long Epoch, long Defaults, long Format, long Acc) _prior =
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height, Globals.CommitmentAccumulatorHeight);
        private readonly long _priorFold = Globals.CheckpointFoldHeight;
        private readonly int _priorBudget = CheckpointAccumulator.FoldBudget;
        private readonly int _priorLarge = CheckpointAccumulator.LargeRowWork;
        private readonly int _priorWhereMet = CheckpointAccumulator.FoldWhereMetWork;
        private readonly long _priorApplied = StateData.StateAppliedThrough;
        private readonly long _unstampedBefore = StateWriteContext.UnstampedWrites;
        private string? _firstUnstamped;

        public CheckpointAccumulatorTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fncommit_acc_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FinalityVoteHeight = 600;
            Globals.FinalityEpochBlocks = 10;
            Globals.CommitmentDefaultFieldsHeight = 610;
            Globals.CommitmentFormatV3Height = 620;
            Globals.CommitmentAccumulatorHeight = Gate;
            Globals.CheckpointFoldHeight = Gate;
            StateData.NoteStateAppliedThrough(1_000_000);                   // blocks fold only on a state applied through them
            // Every write of the state here is made with a block height set (At, Start), as on every route of a node: one
            // made with none fails the test (see Dispose).
            StateWriteContext.UnstampedWriteForTests = () => _firstUnstamped ??= Environment.StackTrace;
            At(Gate - 50, () =>
            {
                for (var i = 0; i < 20; i++)
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = $"xA{i:D3}", Balance = 1M + i, Nonce = i });
                SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = "uid-1", OwnerAddress = "xA001", MinterAddress = "xA001" });
            });
        }

        public void Dispose()
        {
            StateWriteContext.UnstampedWriteForTests = null;
            var unstamped = StateWriteContext.UnstampedWrites - _unstampedBefore;
            StateData.NoteStateAppliedThrough(_priorApplied);
            try { DbContext.CloseDB(); } catch { }
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height, Globals.CommitmentAccumulatorHeight) = _prior;
            Globals.CheckpointFoldHeight = _priorFold;
            CheckpointAccumulator.FoldBudget = _priorBudget;
            CheckpointAccumulator.LargeRowWork = _priorLarge;
            CheckpointAccumulator.FoldWhereMetWork = _priorWhereMet;
            Globals.CustomPath = _priorCustomPath;
            StateWriteContext.Clear();
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            if (unstamped != 0) throw new Xunit.Sdk.XunitException($"{unstamped} state write(s) made with no block height set; the first at:\n{_firstUnstamped}");
        }

        /// <summary>Writes as a block at <paramref name="height"/> writes them (the write height its rows carry).</summary>
        private static void At(long height, Action write)
        {
            StateWriteContext.SetHeight(height);
            try { write(); } finally { StateWriteContext.Clear(); }
        }

        private static AccountStateTrei Account(string key) => StateData.GetAccountStateTrei().FindOne(x => x.Key == key)!;

        /// <summary>Applies the start of the block after checkpoint <paramref name="checkpoint"/>, and checks its stored commitment is the one built whole.</summary>
        private static CheckpointCommitmentRow Checkpoint(long checkpoint)
        {
            Start(checkpoint + 1);
            var row = CheckpointCommitment.At(checkpoint)!;
            Assert.Equal(CheckpointCommitment.Compute(checkpoint, row.Previous).Commitment, row.Commitment);
            return row;
        }

        [Fact]
        public void BlockCommits_BringToMovesTheLogBetweenBatchesAndKeepsTheSameValue()
        {
            Checkpoint(Gate);
            At(Gate + 1, () =>
            {
                for (var i = 0; i < 48; i++)
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = $"pace-{i}", Balance = i + 1 });
            });
            var expected = CheckpointAccumulator.FromScratch(Gate + 10);
            var built = CheckpointAccumulator.BuiltWholeForTests;
            using var log = new StoreCheckpointTests.BlockLog(DbContext.DB_BtcAttest);
            var prior = CheckpointAccumulator.KeyReadStepForTests;
            CheckpointAccumulator.WritesPerCommitForTests = 4;
            CheckpointAccumulator.KeyReadStepForTests = log.Sample;
            try { Assert.Equal(expected, CheckpointAccumulator.BringTo(Gate + 10)); }
            finally
            {
                CheckpointAccumulator.KeyReadStepForTests = prior;
                CheckpointAccumulator.WritesPerCommitForTests = null;
            }
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
            log.Check(48);
        }

        [Fact]
        public void WritesSinceTheCheckpointBefore_BringTheKeptValueToTheOneBuiltWhole()
        {
            var built = CheckpointAccumulator.BuiltWholeForTests;
            var first = Checkpoint(Gate);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);  // built whole once, at the first checkpoint
            Assert.True(string.IsNullOrEmpty(first.Previous));            // the first of the format chains from nothing
            Assert.Equal(21, first.Rows);

            At(Gate + 3, () =>
            {
                var a = Account("xA002"); a.Balance = 99M; StateData.GetAccountStateTrei().UpdateSafe(a);
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xNew", Balance = 3M });
                var emptied = Account("xA005"); (emptied.Balance, emptied.Nonce) = (0M, 0); StateData.GetAccountStateTrei().UpdateSafe(emptied);
            });
            var second = Checkpoint(Gate + 10);
            Assert.Equal(first.Commitment, second.Previous);
            Assert.Equal(21, second.Rows);                                  // one row in, one that holds nothing out
            Assert.NotEqual(CheckpointCommitment.Compute(Gate + 10, first.Commitment).Commitment, CheckpointCommitment.Compute(Gate + 10, "other").Commitment);

            // A row that holds something again comes back in.
            At(Gate + 12, () => { var back = Account("xA005"); back.Balance = 1M; StateData.GetAccountStateTrei().UpdateSafe(back); });
            Assert.Equal(22, Checkpoint(Gate + 20).Rows);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);  // every later one brought the kept value along
        }

        /// <summary>
        /// An account row's StateRoot is in no element, so a checkpoint keeps none of it in memory while it works: neither a whole
        /// build, which holds every row at once, nor an update over many rows written since the checkpoint before. A row
        /// written by an earlier build may keep a long text there. The value and the rows are as they were.
        /// </summary>
        [Fact]
        public void ACheckpointOverRowsWithALongStateRoot_KeepsNoneOfItInMemory_AndGivesTheSameValue()
        {
            const int rows = 400, chars = 65_536;
            const long half = (long)rows * chars;                           // half of what the rows' texts take, at two bytes a character
            void Write(long height, string root) => At(height, () =>
            {
                for (var i = 0; i < rows; i++)
                {
                    var key = $"xLong{i:D3}";
                    var row = StateData.GetAccountStateTrei().FindOne(x => x.Key == key);
                    if (row == null) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, Balance = 1M, StateRoot = root });
                    else { row.StateRoot = root; StateData.GetAccountStateTrei().UpdateSafe(row); }
                }
            });
            Write(Gate - 20, "short");
            var value = CheckpointAccumulator.FromScratch(Gate);
            Write(Gate - 10, new string('a', chars));
            Assert.Equal(value, CheckpointAccumulator.FromScratch(Gate));       // and the store's own page cache is as large as it gets

            Assert.InRange(MostKeptDuring(() => Assert.Equal(value, CheckpointAccumulator.FromScratch(Gate))), 0, half);

            Checkpoint(Gate);
            Write(Gate + 3, new string('b', chars));
            Assert.InRange(MostKeptDuring(() => Assert.Equal(value, CheckpointAccumulator.BringTo(Gate + 10))), 0, half);
            Assert.Equal(chars, Account("xLong000").StateRoot.Length);
        }

        /// <summary>
        /// Each checkpoint reads the rows written since the one before, the rows under each of their keys, and one part of the kept
        /// value: none of it leaves anything in memory for the keys or heights it looked for.
        /// </summary>
        [Fact]
        public async Task EachCheckpointsKeysAndHeights_LeaveNothingBehind()
        {
            Checkpoint(Gate);
            var built = CheckpointAccumulator.BuiltWholeForTests;
            await DbQueryTests.KeepsNothing(20, i =>
            {
                At(Gate + 10 * i + 3, () =>
                {
                    for (var n = 0; n < 5; n++) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = $"xK{i}-{n}", Balance = 1M });
                });
                Assert.Equal(21 + 5 * (i + 1), Checkpoint(Gate + 10 * (i + 1)).Rows);
            });
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// The finality votes a commitment reads are those from a floor that moves with each checkpoint, in the format with the
        /// set hash and in the one below it: each reads the votes from its own floor, and leaves nothing in memory for it. From
        /// the fold height the floor is never below the first epoch from it (CheckpointCommitment.VoteFloor): the set hash's first
        /// seven checkpoints here, whose kept epochs reach below it, all read from that epoch.
        /// </summary>
        [Theory]
        [InlineData(Gate)]
        [InlineData(long.MaxValue)]
        public async Task EachCheckpointsVoteFloor_IsTheOneRead_AndLeavesNothingBehind(long setHashFrom)
        {
            Globals.CommitmentAccumulatorHeight = setHashFrom;
            var db = BtcAttestStore.Db;
            // A final checkpoint far ahead: the floor is then the last epochs kept, one further at every checkpoint.
            db.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Insert(new FinalityCheckpointRow { Epoch = 1_000, Final = true });
            db.GetCollection<FinalityVoteRow>(Finality.VotesCollection).InsertBulk(Enumerable.Range(0, 200).Select(e => new FinalityVoteRow { Id = $"{e}|xV", TargetEpoch = e }));
            var floors = new HashSet<long>();
            var first = setHashFrom == Gate ? Gate : Gate + 700;             // floors of its own: one the other case read is kept already
            await DbQueryTests.KeepsNothing(60, i =>
            {
                var checkpoint = first + 10 * i;
                var floor = CheckpointCommitment.VoteFloor(checkpoint, db!);
                floors.Add(floor);
                Assert.Equal(21 + 1 + (200 - floor), CheckpointCommitment.Compute(checkpoint, "").Rows);
            });
            Assert.Equal(setHashFrom == Gate ? 63 - 6 : 63, floors.Count);
        }

        /// <summary>
        /// A whole build reads the accounts through the index on their key and holds one key's rows at a time: what it keeps in
        /// memory does not grow with the number of accounts.
        /// </summary>
        [Fact]
        public void AWholeBuild_DoesNotHoldEveryAccount()
        {
            const int accounts = 40_000;                                    // about 1,200 bytes each when they are all held
            StateData.GetAccountStateTrei().InsertBulk(Enumerable.Range(0, accounts)
                .Select(i => new AccountStateTrei { Key = $"xMany{i:D6}", Balance = 1M + i, LastModifiedHeight = Gate - 20 }));
            var value = CheckpointAccumulator.FromScratch(Gate);                // and the store's own page cache is as large as it gets
            Assert.Equal(accounts + 21, value.Count);

            Assert.InRange(MostKeptDuring(() => Assert.Equal(value, CheckpointAccumulator.FromScratch(Gate))), 0, 20_000_000);
        }

        /// <summary>
        /// A whole build runs inside one block's apply. What it writes is moved into the data file as it goes, not left in the log
        /// for the step after the block.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]                                                  // no part is on disk within the time a step has for it
        public void AWholeBuild_KeepsTheLogShort(bool slowDisk)
        {
            var prior = (StoreCheckpoint.DuePages, StoreCheckpoint.Patience, StoreCheckpoint.AgainAfter);
            var priorMost = (StoreCheckpoint.MostWaiting, StoreCheckpoint.MostPatience);
            Action? end = null;
            try
            {
                StateData.GetAccountStateTrei().InsertBulk(Enumerable.Range(0, 20_000)
                    .Select(i => new AccountStateTrei { Key = $"xMany{i:D6}", Balance = 1M + i, LastModifiedHeight = Gate - 20 }));
                Assert.Null(StoreCheckpoint.Try(DbContext.DB_BtcAttest));
                (StoreCheckpoint.DuePages, StoreCheckpoint.Patience, StoreCheckpoint.AgainAfter) = (100, TimeSpan.FromSeconds(30), TimeSpan.Zero);
                var log = new FileInfo(VerifiedXCore.Utilities.GetPathUtility.GetDatabasePath() + DbContext.RSRV_DB_BTC_ATTEST.Replace(".db", "-log.db"));
                if (slowDisk)
                {
                    (StoreCheckpoint.Patience, StoreCheckpoint.AgainAfter) = (prior.Patience, prior.AgainAfter);
                    (StoreCheckpoint.MostWaiting, StoreCheckpoint.MostPatience) = (50, TimeSpan.FromSeconds(60));         // a part is 200 pages and more
                    end = StoreCheckpointTests.SlowDisk.Under(DbContext.DB_BtcAttest, TimeSpan.Zero, TimeSpan.FromMilliseconds(5));
                }
                long longest = 0;
                StoreCheckpoint.BeforeCheckpointForTests = _ => { log.Refresh(); longest = Math.Max(longest, log.Exists ? log.Length : 0); };
                Checkpoint(Gate);
                Assert.Null(StoreCheckpoint.Try(DbContext.DB_BtcAttest, TimeSpan.FromSeconds(60)));
                Assert.InRange(longest, 1, 5 << 20);                        // about twice that when all of it waits for the end
            }
            finally
            {
                end?.Invoke();
                StoreCheckpoint.BeforeCheckpointForTests = null;
                (StoreCheckpoint.MostWaiting, StoreCheckpoint.MostPatience) = priorMost;
                (StoreCheckpoint.DuePages, StoreCheckpoint.Patience, StoreCheckpoint.AgainAfter) = prior;
            }
        }

        /// <summary>
        /// The index takes keys that differ only in case as one and may give them in any order. Below the fold height each is
        /// still an element of its own, with every row under exactly that key, and the value is the one a scan of the rows in
        /// store order gave; from it they are one element, as the update and the folds take them.
        /// </summary>
        [Fact]
        public void KeysThatDifferOnlyInCase_AreElementsOfTheirOwn_AndTheValueIsAsItWas()
        {
            At(Gate - 20, () =>
            {
                var i = 0;
                foreach (var key in new[] { "xCaseB", "xcaseb", "xCaseB", "xCASEB", "xcaseb", "xCaseA", "xCaseC" })
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, Balance = 10M + i++ });
            });

            var (digest, count) = CheckpointAccumulator.FromScratch(Gate - 10);                // below the fold height

            Assert.Equal(21 + 5, count);
            Assert.Equal("d5fb88f72d5ee52afbc1ac31495f1de354daaa2f8d0f83b707693a2d100d12bd", digest);

            // From the fold height the keys the collation takes as one are one element, as the update and the folds take them.
            Assert.Equal(21 + 3, CheckpointAccumulator.FromScratch(Gate).Count);
        }

        /// <summary>The most memory still in use at any full collection while <paramref name="work"/> runs, above what was in use before it.</summary>
        private static long MostKeptDuring(Action work)
        {
            var before = GC.GetTotalMemory(forceFullCollection: true);
            long most = 0;
            using var done = new System.Threading.ManualResetEventSlim();
            var watch = new System.Threading.Thread(() =>
            {
                do { most = Math.Max(most, GC.GetTotalMemory(forceFullCollection: true) - before); } while (!done.Wait(1));
            });
            watch.Start();
            try { work(); }
            finally { done.Set(); watch.Join(); }
            return most;
        }

        [Fact]
        public void AContractRemoved_LeavesTheSet_AndAUidHeldTwiceIsOneElementOfBothRows()
        {
            Checkpoint(Gate);
            At(Gate + 2, () => SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = "uid-1", OwnerAddress = "xA009", MinterAddress = "xA001" }));
            var twice = Checkpoint(Gate + 10);
            Assert.Equal(21, twice.Rows);                                   // still one key

            At(Gate + 14, () => SmartContractStateTrei.DeleteSmartContract(new SmartContractStateTrei { SmartContractUID = "uid-1" }));
            Assert.Equal(20, Checkpoint(Gate + 20).Rows);
        }

        /// <summary>
        /// A row changed without a write height (a path that does not stamp, as the snapshots would also miss) is taken in on every
        /// node at the checkpoint whose bucket holds it, so a node that built the value whole and one that kept it agree again.
        /// </summary>
        [Fact]
        public void ARowChangedWithoutAWriteHeight_IsTakenInAtTheCheckpointOfItsBucket()
        {
            Checkpoint(Gate);
            var row = Account("xA007");
            row.Balance = 777M;
            StateData.GetAccountStateTrei().Update(row);                    // no stamp: its write height stays below the checkpoint

            var built = CheckpointAccumulator.BuiltWholeForTests;
            var bucket = CheckpointAccumulator.BucketOf(CheckpointAccumulator.ElementId("astate", "xA007"));
            var dueAt = Enumerable.Range(1, CheckpointAccumulator.Buckets + 1).Select(k => Gate + 10L * k).First(c => (c / 10) % CheckpointAccumulator.Buckets == bucket);
            // A checkpoint before it has not read the row again: its commitment is not the state's.
            var earlier = dueAt == Gate + 10 ? Gate + 10 + 10 * CheckpointAccumulator.Buckets : Gate + 10;
            if (earlier < dueAt)
            {
                Start(earlier + 1);
                Assert.NotEqual(CheckpointCommitment.Compute(earlier, CheckpointCommitment.At(earlier)!.Previous).Commitment, CheckpointCommitment.At(earlier)!.Commitment);
            }
            Start(dueAt + 1);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);         // taken in, not built whole
            var healed = CheckpointCommitment.At(dueAt)!;
            Assert.Equal(CheckpointCommitment.Compute(dueAt, healed.Previous).Commitment, healed.Commitment);
        }

        /// <summary>
        /// State taken back below the checkpoint the value was brought to (a rollback's undo, a restore), or an update that did not
        /// finish: the value is built whole at the next checkpoint, so whatever the state was taken back to is in it.
        /// </summary>
        [Fact]
        public void StateTakenBackBelowTheCheckpoint_OrAnUnfinishedUpdate_IsBuiltWhole()
        {
            Checkpoint(Gate);
            StateData.NoteStateAppliedThrough(Gate + 9);
            var row = Account("xA011");
            row.Balance = 5_000M;
            StateData.GetAccountStateTrei().Update(row);                    // a row put back as of an earlier block, unstamped
            StateData.NoteStateAppliedThrough(Gate - 3);                    // taken back below the checkpoint
            var built = CheckpointAccumulator.BuiltWholeForTests;
            Checkpoint(Gate + 10);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);

            var meta = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.MetaCollection);
            var doc = meta.FindById(1);
            doc["Updating"] = true;                                         // a stop mid-update
            meta.Upsert(doc);
            row = Account("xA012");
            row.Balance = 6_000M;
            StateData.GetAccountStateTrei().Update(row);
            Checkpoint(Gate + 20);
            Assert.Equal(built + 2, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// A snapshot restore wipes the chain-derived state (the kept value with it) and copies a slot's rows back with their
        /// write heights: the next checkpoint builds the value whole from what was restored, and the one after brings it along
        /// from there again.
        /// </summary>
        [Fact]
        public void AfterASnapshotRestore_TheValueIsBuiltFromTheRestoredState_AndKeptFromThere()
        {
            Checkpoint(Gate);
            var accounts = StateData.GetAccountStateTrei().FindAll().ToList();
            StateData.NoteStateAppliedThrough(Gate + 9);
            StateData.NoteStateAppliedThrough(-1);                          // the wipe a restore starts with
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.WipeAll();
            StateData.GetAccountStateTrei().DeleteAll();
            foreach (var a in accounts.Where(a => a.Key != "xA004")) { if (a.Key == "xA006") a.Balance = 66M; StateData.GetAccountStateTrei().Insert(a); }
            StateData.NoteStateAppliedThrough(Gate + 5);                    // the slot's height

            var built = CheckpointAccumulator.BuiltWholeForTests;
            Checkpoint(Gate + 10);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);
            At(Gate + 13, () => { var a = Account("xA008"); a.Balance = 88M; StateData.GetAccountStateTrei().UpdateSafe(a); });
            Checkpoint(Gate + 20);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// The block the value was brought to is replaced (a rewind past it and another branch): the value is built whole at the
        /// next checkpoint, as the rows written on the dropped branch may carry write heights below it.
        /// </summary>
        [Fact]
        public void WhenTheCheckpointsBlockIsReplaced_TheValueIsBuiltWhole()
        {
            var blocks = BlockData.GetBlocks();
            blocks.Insert(new Block { Height = Gate, Hash = "branch-a-" + Gate, Transactions = new System.Collections.Generic.List<Transaction>() });
            Checkpoint(Gate);
            var built = CheckpointAccumulator.BuiltWholeForTests;
            At(Gate + 2, () => { var a = Account("xA001"); a.Balance = 11M; StateData.GetAccountStateTrei().UpdateSafe(a); });
            Checkpoint(Gate + 10);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);          // same branch: brought along

            blocks.Insert(new Block { Height = Gate + 20, Hash = "branch-a-" + (Gate + 20), Transactions = new System.Collections.Generic.List<Transaction>() });
            Checkpoint(Gate + 20);                                                   // brought to a block that is stored
            blocks.DeleteMany(b => b.Height == Gate + 20);
            blocks.Insert(new Block { Height = Gate + 20, Hash = "branch-b-" + (Gate + 20), Transactions = new System.Collections.Generic.List<Transaction>() });
            var row = Account("xA002");
            row.Balance = 222M;
            StateData.GetAccountStateTrei().Update(row);                             // written on the other branch, below the stamp read
            built = CheckpointAccumulator.BuiltWholeForTests;
            Checkpoint(Gate + 30);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// The kept value an update brings to each checkpoint is the one it gave before its writes went in transactions and its
        /// key reads took the key as a parameter: the commitments of a run of checkpoints over many shapes of change (rows
        /// added, changed, emptied and filled again, a contract held twice and removed, keys of every sort of character, more
        /// keys than one transaction takes, a row changed without a write height and taken in at its bucket, a checkpoint with
        /// nothing written) are those the earlier update gave, and each is the one built whole: whether each update reads the
        /// keys one by one, in one pass in key order, or as the rule chooses (the pass for the 4,596 rows changed at once).
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData(true)]
        [InlineData(false)]
        public void TheValueBroughtToEachCheckpoint_IsTheOneTheEarlierUpdateGave_OverManyShapesOfChange(bool? sweep)
        {
            CheckpointAccumulator.SweepForTests = sweep;
            try { ManyShapesOfChange(sweep); }
            finally { CheckpointAccumulator.SweepForTests = null; }
        }

        private void ManyShapesOfChange(bool? sweep)
        {
            const int bulk = 4_596;                                       // more than one batch, and enough for the pass at Gate + 13
            var healBucket = (int)((Gate + 40) / 10 % CheckpointAccumulator.Buckets);
            var healKey = Enumerable.Range(0, 100_000).Select(i => $"xHeal{i}").First(k => CheckpointAccumulator.BucketOf(CheckpointAccumulator.ElementId("astate", k)) == healBucket);
            var odd = new[] { "x\"quoted\"", "x\\back\\slash", "x\u00dcn\u00efc\u00f8d\u00e9", "x\u65e5\u672c", "x\U0001F600", "x tab\there", "x{\"a\":1}" };
            At(Gate - 40, () =>
            {
                StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, bulk).Select(i => new AccountStateTrei { Key = $"xBulk{i:D5}", Balance = 1M + i }).ToList());
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = healKey, Balance = 4M });
            });
            void Update(string key, Action<AccountStateTrei> change) { var a = Account(key); change(a); StateData.GetAccountStateTrei().UpdateSafe(a); }

            var commitments = new System.Collections.Generic.List<string> { Checkpoint(Gate).Commitment };

            At(Gate + 3, () =>
            {
                Update("xA002", a => a.Balance = 99M);
                Update("xA005", a => (a.Balance, a.Nonce) = (0M, 0));
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xNew", Balance = 3M });
                foreach (var (key, i) in odd.Select((k, i) => (k, i)))
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, Balance = 7M + i, Nonce = i });
            });
            commitments.Add(Checkpoint(Gate + 10).Commitment);

            var sweeps = CheckpointAccumulator.SweepsForTests;
            At(Gate + 13, () =>
            {
                var rows = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xBulk")).ToList();
                foreach (var a in rows) a.Balance += 0.5M;
                StateData.GetAccountStateTrei().UpdateSafe(rows);
                Update("xA005", a => a.Balance = 1M);
                Update(odd[2], a => a.Nonce = 40);
                SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = "uid-1", OwnerAddress = "xA009", MinterAddress = "xA001" });
                SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = "uid-2", OwnerAddress = "xA003", MinterAddress = "xA003" });
            });
            commitments.Add(Checkpoint(Gate + 20).Commitment);
            if (sweep != false) Assert.True(CheckpointAccumulator.SweepsForTests > sweeps);
            if (sweep == false) Assert.Equal(sweeps, CheckpointAccumulator.SweepsForTests);

            At(Gate + 24, () =>
            {
                SmartContractStateTrei.DeleteSmartContract(new SmartContractStateTrei { SmartContractUID = "uid-1" });
                StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 3_000).Select(i => new AccountStateTrei { Key = $"xLate{i:D5}", Balance = 2M }).ToList());
                var emptied = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xBulk0")).Take(100).ToList();
                foreach (var a in emptied) a.Balance = 0M;
                StateData.GetAccountStateTrei().UpdateSafe(emptied);
                Update(odd[0], a => (a.Balance, a.Nonce) = (0M, 0));
            });
            commitments.Add(Checkpoint(Gate + 30).Commitment);

            var unstamped = Account(healKey);
            unstamped.Balance = 444M;
            StateData.GetAccountStateTrei().Update(unstamped);                // no stamp: taken in at its bucket's checkpoint
            At(Gate + 35, () => Update("xA007", a => a.Nonce = 70));
            commitments.Add(Checkpoint(Gate + 40).Commitment);
            commitments.Add(Checkpoint(Gate + 50).Commitment);              // nothing written

            Assert.Equal(new[]
            {
                "91867ea741ebd6148d96342cb4d6b5690148e0ce88ef131ade7e823dae3dc054",
                "27e4c4a67ffbd14a4d789dd293503fbfca71fde44e018a3b9ce4b2c0307fa483",
                "6c980d19e5e81f2ed5e4788d95e21943ae3ab910112b8836e75acc96fef50bb9",
                "00ec0a55d2f454634a24dcbd5602535cc43328e758f6d1ecd8c55f0994172205",
                "ae62691f573ffd674c2e80c8bd5f9470bbdfa0889e4a13960f8dad2f58c4be32",
                "3b777358d77308b1bd5af99b42ec55508b952f3938a75da65723d75561019891",
            }, commitments);
        }


        /// <summary>
        /// Keys the store's collation takes as one (they differ in case, or by a character it ignores) are read as the reads a key
        /// read them, in one pass or one by one: changed together, or one changed beside another left as it was. The commitments
        /// are pinned (each such key's element under the spelling SpelledAs gives), and the whole build gives them too.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void KeysTheCollationTakesAsOne_AreReadAsBefore_InOnePassOrOneByOne(bool sweep)
        {
            Checkpoint(Gate);
            CheckpointAccumulator.SweepForTests = sweep;
            try
            {
                var commitments = new System.Collections.Generic.List<string>();
                void Next(long checkpoint) { Start(checkpoint + 1); commitments.Add(CheckpointCommitment.At(checkpoint)!.Commitment); }
                void Put(string key, decimal balance) { var a = StateData.GetAccountStateTrei().FindOne(x => x.Key == key); if (a == null) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, Balance = balance }); else { a.Balance = balance; StateData.GetAccountStateTrei().UpdateSafe(a); } }
                void PutExact(string key, decimal balance)
                {
                    var coll = DbContext.DB_AccountStateTrei.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI);
                    var a = coll.FindAll().FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.Ordinal));
                    if (a == null) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, Balance = balance });
                    else { a.Balance = balance; StateData.GetAccountStateTrei().UpdateSafe(a); }
                }
                At(Gate + 2, () => { PutExact("xCaseB", 10M); PutExact("xcaseb", 11M); PutExact("xIgn", 5M); Put("xPlain", 1M); });
                Next(Gate + 10);
                At(Gate + 12, () => { PutExact("xcaseb", 12M); PutExact("x\u0001Ign", 6M); Put("xPlain", 2M); });
                Next(Gate + 20);
                At(Gate + 22, () => { PutExact("xCASEB", 13M); PutExact("xIgn", 7M); });
                Next(Gate + 30);
                Next(Gate + 40);
                Assert.Equal(new[]
                {
                    "9f7c1bb159a27d09459ae287823a0f293a313c572cccc237dcd326554eabf0cf",
                    "adacc557bb8efcd6f22b1a8fa42d96abb27d0e07818d667ba46390887518ca1c",
                    "fecfbaf92d95d581360924ccbf96316016b0f8bf2b09f10ed792e3ebf7b8e251",
                    "3fb062eaa362f7fd886280b3d5cc76668e7177e17d091bf069f9486f1b5c83b2",
                }, commitments);
                // From the fold height the whole build takes these keys as the update does (one element under the greatest
                // spelling of the rows it hashes): the same value and the same number of elements.
                var last = CheckpointCommitment.At(Gate + 40)!;
                Assert.Equal(CheckpointCommitment.Compute(Gate + 40, last.Previous).Commitment, last.Commitment);
                Assert.Equal(CheckpointAccumulator.FromScratch(Gate + 40).Count, DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.MetaCollection).FindById(1)["Count"].AsInt64);
            }
            finally { CheckpointAccumulator.SweepForTests = null; }
        }

        /// <summary>The product modulo the prime without a division is the one the division gives, at the edges and for many values.</summary>
        [Fact]
        public void TheProductModuloThePrime_IsTheOneTheDivisionGives()
        {
            var p = CheckpointAccumulator.PrimeForTests;
            var random = new Random(7);
            System.Numerics.BigInteger Below()
            {
                var b = new byte[384];
                random.NextBytes(b);
                return new System.Numerics.BigInteger(b, isUnsigned: true) % p;
            }
            var edges = new[] { System.Numerics.BigInteger.Zero, System.Numerics.BigInteger.One, 2, p - 1, p - 2, (p - 1) / 2, System.Numerics.BigInteger.Pow(2, 3071), System.Numerics.BigInteger.Pow(2, 3072) - p + 1103717 - 1 };
            foreach (var a in edges)
                foreach (var b in edges)
                    Assert.Equal(a * b % p, CheckpointAccumulator.MulMod(a, b));
            for (var i = 0; i < 5_000; i++)
            {
                var (a, b) = (Below(), Below());
                Assert.Equal(a * b % p, CheckpointAccumulator.MulMod(a, b));
            }
        }

        /// <summary>
        /// The keys each block writes are folded into the set hash's next value as the block after it starts, so the checkpoint
        /// has only the rest to read; the commitment at each checkpoint is the one the checkpoint's update alone gives, and the
        /// one built whole. Random histories of blocks (accounts written, written twice in a block or in several, emptied, filled
        /// again, added; contracts added, held twice and removed), with rollbacks of a few blocks inside an epoch (rows put back
        /// as a fast rollback puts them back, stamped above the tip, or as a replay does, as they were), restarts of the store
        /// between blocks, restores of the state, and folds that fail part way: run with folds and without, the commitments are
        /// the same. (A history may have every epoch's folds dropped, so that none is taken in; EachFoldReadsTheKeys… and
        /// BlocksFoldFromTheirOwnHeight… check that they are.)
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        [InlineData(7)]
        [InlineData(8)]
        [InlineData(9)]
        [InlineData(10)]
        [InlineData(11)]
        [InlineData(12)]
        public void ARandomHistoryOfBlocks_GivesTheSameCommitments_FoldedThroughTheEpochOrNot(int seed)
        {
            CheckpointAccumulator.FoldBudget = (3 + seed % 23) * CheckpointAccumulator.RowUnit;                // folds stop inside heights, often
            var (folds, passes) = (CheckpointAccumulator.FoldsForTests, CheckpointAccumulator.RowsPassedForTests);
            var folded = History(seed, fold: true);
            Assert.True(CheckpointAccumulator.FoldsForTests > folds);
            Assert.True(CheckpointAccumulator.RowsPassedForTests > passes);                     // large rows were passed
            Fresh();
            CheckpointAccumulator.FoldForTests = false;
            try { Assert.Equal(History(seed, fold: false), folded); }
            finally { CheckpointAccumulator.FoldForTests = null; }
        }

        /// <summary>
        /// The same over every kept collection, the rows written to the stores as they are: number and text ids, ids too long for
        /// a place, keys that differ only in case, large rows, in blocks of up to 120 writes and folds of 1 to 39 small rows, some
        /// skipped, some stopped part way, with rollbacks inside an epoch (rows put back as they were, or stamped above the tip).
        /// Every checkpoint is the one built whole, no fold leaves a transaction open, and folds stopped inside each collection. A
        /// fold made after a block whose rows fit its budget leaves none of them, those it would pass among them.
        /// </summary>
        [Fact]
        public void RandomHistoriesOverEveryKeptCollection_GiveTheCommitmentsBuiltWhole()
        {
            var sources = CheckpointAccumulator.KeptSources.ToList();
            var stops = new System.Collections.Generic.HashSet<string>();
            // LiteDB can store a write and then throw, when it moves its log inside the commit: not here.
            foreach (var db in sources.Select(s => s.Db()!).Distinct()) db.CheckpointSize = 0;
            var takenBack = CheckpointAccumulator.FoldsTakenBackForTests;
            var fitted = 0;
            for (var seed = 0; seed < 4; seed++) fitted += RandomHistoryOverEveryKeptCollection(seed, sources, stops);
            Assert.True(fitted > 10, $"{fitted} blocks that fit had a row over the line");
            Assert.Empty(sources.Select(s => s.Tag).Except(stops));
            Assert.True(CheckpointAccumulator.FoldsTakenBackForTests > takenBack);
        }

        private static int RandomHistoryOverEveryKeptCollection(int seed, System.Collections.Generic.List<(string Tag, Func<LiteDatabase?> Db, string Coll)> sources, System.Collections.Generic.HashSet<string> stops)
        {
            var random = new Random(seed);
            CheckpointAccumulator.FoldBudget = random.Next(1, 40) * CheckpointAccumulator.RowUnit;
            CheckpointAccumulator.LargeRowWork = random.Next(2) == 0 ? 512 : 40;
            CheckpointAccumulator.FoldWhereMetWork = random.Next(3) == 0 ? 0 : 24;
            ILiteCollection<BsonDocument> Rows(int s) => sources[s].Db()!.GetCollection(sources[s].Coll);
            StateData.NoteStateAppliedThrough(Gate - 1);
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.WipeAll();
            for (var s = 0; s < sources.Count; s++) Rows(s).DeleteAll();
            StateData.NoteStateAppliedThrough(1_000_000);
            var keyFields = sources.Select(s => CheckpointCommitment.NaturalKeyOf(s.Tag)).ToArray();
            var before = new System.Collections.Generic.Dictionary<long, System.Collections.Generic.List<(int Source, BsonValue Id, BsonDocument? Row)>>();
            long serial = 0;
            var fitted = 0;
            // The rows of block tip, by their keys: whether they fit the budget, and then that the fold just made left none.
            void ABlockThatFitsIsFolded(long tip)
            {
                var (work, heavy, ids) = (0L, false, new System.Collections.Generic.HashSet<string>());
                for (var s = 0; s < sources.Count; s++)
                {
                    var all = Rows(s).FindAll().ToList();
                    BsonValue Key(BsonDocument row) => keyFields[s] is { } field ? row[field] : row["_id"];
                    foreach (var row in all.Where(r => r["LastModifiedHeight"].AsInt64 == tip))
                    {
                        // Keys that differ only in case are one key to the store: each row then counts for all of them.
                        var weighs = all.Where(r => Key(r).IsString ? string.Equals(Key(r).AsString, Key(row).AsString, StringComparison.OrdinalIgnoreCase) : Key(r) == Key(row)).Sum(CheckpointAccumulator.WorkOf);
                        (work, heavy) = (work + weighs, heavy || weighs > CheckpointAccumulator.FoldWhereMetWork);
                        ids.Add(sources[s].Tag + CheckpointCommitment.Canonical(row["_id"]));
                    }
                }
                if (work > CheckpointAccumulator.FoldBudget) return;
                if (heavy) fitted++;
                var run = CheckpointAccumulator.FoldedRunsForTests().Last();
                Assert.True(run.To >= tip, $"history {seed}: block {tip} weighs {work} and is folded to {run.To}");
                Assert.DoesNotContain(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection).Find(BsonExpression.Create("State = 1 OR State = 3")),
                    e => ids.Contains(e["Tag"].AsString + CheckpointCommitment.Canonical(e["RowId"])));
            }
            void Write(long height, int s, int k)
            {
                BsonValue id = CheckpointAccumulator.OrderOf(sources[s].Tag).Text == CheckpointAccumulator.FoldOrder ? k + 1L : $"id{k:D3}" + (k % 7 == 0 ? new string('x', 320) : "");
                before[height].Add((s, id, Rows(s).FindById(id)));
                var row = new BsonDocument { ["_id"] = id, ["LastModifiedHeight"] = height, ["V"] = ++serial };
                if (keyFields[s] is { } field) row[field] = k % 5 == 0 ? $"Key{k / 10}" : k % 5 == 1 ? $"kEY{k / 10}" : $"key-{k}";
                if (sources[s].Tag == "astate") row["Balance"] = random.Next(4) == 0 ? 0M : 1M + serial;
                if (random.Next(5) == 0) row["Text"] = new string('t', random.Next(1, 40_000));
                Rows(s).Upsert(row);
            }
            void PutBack(long tip, long target)
            {
                var asTheyWere = random.Next(2) == 0;
                CheckpointAccumulator.StateTakenBackTo(target);
                for (var b = tip; b > target; b--)
                {
                    if (!before.Remove(b, out var writes)) continue;
                    foreach (var (s, id, row) in Enumerable.Reverse(writes))
                    {
                        if (row == null)
                        {
                            var now = Rows(s).FindById(id);
                            CheckpointAccumulator.NoteRemoved(sources[s].Tag, now != null && keyFields[s] is { } field ? now[field] : id);
                            Rows(s).Delete(id);
                            continue;
                        }
                        if (!asTheyWere) row["LastModifiedHeight"] = tip + 1;
                        Rows(s).Upsert(row);
                    }
                }
            }
            CheckpointAccumulator.BringTo(Gate);
            for (var h = Gate + 1; h <= Gate + 41;)
            {
                var tip = h - 1;
                if (tip > Gate && tip % 10 == 0)
                    Assert.True(CheckpointAccumulator.FromScratch(tip) == CheckpointAccumulator.BringTo(tip), $"history {seed}, checkpoint {tip}");
                else if (tip > Gate && random.Next(8) != 0)
                {
                    var (step, at) = (0, random.Next(12) == 0 ? random.Next(1, 20) : -1);
                    CheckpointAccumulator.FoldStepForTests = () => { if (++step == at) throw new IOException("stopped in a fold"); };
                    var made = CheckpointAccumulator.FoldsForTests;
                    try { CheckpointAccumulator.FoldTo(tip); }
                    finally { CheckpointAccumulator.FoldStepForTests = null; }
                    if (CheckpointAccumulator.FoldsForTests > made) ABlockThatFitsIsFolded(tip);
                    if (DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.FoldsCollection).FindAll().OrderBy(f => f["_id"].AsInt32).LastOrDefault() is { } last)
                        stops.UnionWith(last["Regions"].AsArray.Select(r => r["PartialTag"].AsString).Append(last["PartialTag"].AsString));
                }
                foreach (var db in sources.Select(s => s.Db()!).Distinct())
                {
                    Assert.True(db.BeginTrans());                                       // none left open on this thread
                    db.Rollback();
                }
                var epochStart = tip - tip % 10;
                if (tip > epochStart && random.Next(5) == 0)                            // a rollback of a few blocks
                {
                    var target = Math.Max(epochStart, tip - random.Next(1, 4));
                    PutBack(tip, target);
                    h = target + 1;
                    continue;
                }
                before[h] = new();
                var writes = random.Next(6) == 0 ? random.Next(50, 120) : random.Next(0, 30);
                for (var w = 0; w < writes; w++) Write(h, random.Next(sources.Count), random.Next(30));
                h++;
            }
            return fitted;
        }

        /// <summary>
        /// Each block's fold reads the keys the block before wrote, no more; the checkpoint then reads only the last block's.
        /// A fold whose block was replaced is not used. A block that writes more keys than a fold's budget is folded anyway, and
        /// the blocks after it fold as before. The commitment is the one built whole throughout.
        /// </summary>
        [Fact]
        public void EachFoldReadsTheKeysItsBlockWrote_AndTheCheckpointOnlyTheRest()
        {
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 2_000).Select(i => new AccountStateTrei { Key = $"xF{i:D5}", Balance = 1M }).ToList()));
            Checkpoint(Gate);
            void Write(long height, int from, int count) => At(height, () =>
            {
                var rows = Enumerable.Range(from, count).Select(i => Account($"xF{i:D5}")).ToList();
                foreach (var a in rows) a.Balance += 1M;
                StateData.GetAccountStateTrei().UpdateSafe(rows);
            });
            for (var b = 1; b <= 9; b++)
            {
                var folded = CheckpointAccumulator.KeysFoldedForTests;
                Start(Gate + b);
                Assert.Equal(b == 1 ? 0 : 150, CheckpointAccumulator.KeysFoldedForTests - folded); // the block before's keys
                Write(Gate + b, (b - 1) * 150, 150);
            }
            var read = CheckpointAccumulator.KeysReadForTests;
            Checkpoint(Gate + 10);
            Assert.InRange(CheckpointAccumulator.KeysReadForTests - read, 150, 150 + 20);  // the last block's, and its bucket's share

            // The block a fold was made to is replaced, and a row is put back as it was on the other branch: not used.
            var blocks = BlockData.GetBlocks();
            Write(Gate + 11, 0, 10);
            Start(Gate + 12);
            var asItWas = Account("xF00015");
            Write(Gate + 12, 10, 10);
            blocks.Insert(new Block { Height = Gate + 12, Hash = "branch-a", Transactions = new System.Collections.Generic.List<Transaction>() });
            Start(Gate + 13);
            var record = CheckpointAccumulator.FoldedToForTests()!.Value;
            Assert.Equal(Gate + 12, record.To);                                      // folded to branch a's block
            Assert.Equal("branch-a", record.ToHash);
            blocks.DeleteMany(x => x.Height == Gate + 12);
            blocks.Insert(new Block { Height = Gate + 12, Hash = "branch-b", Transactions = new System.Collections.Generic.List<Transaction>() });
            var back = Account("xF00015");
            (back.Balance, back.LastModifiedHeight) = (asItWas.Balance, asItWas.LastModifiedHeight);
            StateData.GetAccountStateTrei().Update(back);                // as it was before branch a's block, with its write height
            var (takenIn, takenBack) = (CheckpointAccumulator.FoldsTakenInForTests, CheckpointAccumulator.FoldsTakenBackForTests);
            Checkpoint(Gate + 20);
            Assert.Equal(takenBack + 1, CheckpointAccumulator.FoldsTakenBackForTests);   // branch a's fold taken back
            Assert.Equal(takenIn + 1, CheckpointAccumulator.FoldsTakenInForTests);        // the one made before it kept

            // More than a fold's budget in one block: folded a budget at a time, the next fold going on inside the height, and
            // then the next block's keys.
            At(Gate + 21, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, CheckpointAccumulator.FoldBudget / CheckpointAccumulator.RowUnit + 10)
                .Select(i => new AccountStateTrei { Key = $"xBig{i:D5}", Balance = 2M }).ToList()));
            var big = CheckpointAccumulator.KeysFoldedForTests;
            Start(Gate + 22);
            Assert.Equal(CheckpointAccumulator.FoldBudget / CheckpointAccumulator.RowUnit, CheckpointAccumulator.KeysFoldedForTests - big);
            Assert.Equal(Gate + 21, CheckpointAccumulator.FoldedToForTests()!.Value.PartialHeight);    // stopped inside the height
            Write(Gate + 22, 0, 10);
            var after = CheckpointAccumulator.KeysFoldedForTests;
            Start(Gate + 23);
            Assert.Equal(10 + 10, CheckpointAccumulator.KeysFoldedForTests - after);                    // the height's rest, and Gate + 22's
            Assert.Equal((Gate + 22, -1L), (CheckpointAccumulator.FoldedToForTests()!.Value.To, CheckpointAccumulator.FoldedToForTests()!.Value.PartialHeight));
            Checkpoint(Gate + 30);
            Assert.Equal(takenIn + 2, CheckpointAccumulator.FoldsTakenInForTests);
        }

        /// <summary>
        /// The store answers every query an update or a fold makes from an index, never by reading the collection through: for
        /// each kept collection, the rows written above a height by the index on the write height, a key's rows by the index on
        /// the key (or the id), and a kept or folded element by its id. So the reads counted per key are the store's reads. Also
        /// on stores made anew by a change of chain reference, which declares none of the collections' indexes: the set hash makes
        /// sure of the ones it reads by.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EveryQueryOfAnUpdateOrAFold_IsAnsweredFromAnIndex(bool migrated)
        {
            if (migrated)
            {
                DbContext.MigrateDbNewChainRef();
                At(Gate - 50, () => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xA003", Balance = 1M }));
            }
            Checkpoint(Gate);
            At(Gate + 1, () => { var a = Account("xA003"); a.Nonce = 9; StateData.GetAccountStateTrei().UpdateSafe(a); });
            Start(Gate + 2);       // a fold, so its collection is there
            // The texts the update and the fold run, with their parameters.
            string Plan(LiteDatabase db, string coll, string where, BsonValue value) =>
                db.Execute($"EXPLAIN SELECT $ FROM {coll} WHERE {where}", new BsonDocument { ["0"] = value }).ToList().Single()["index"]["mode"].AsString;
            foreach (var (tag, source, coll) in StateSnapshotService.CommittedSources.Where(x => !CheckpointAccumulator.WholeTags.Contains(x.Tag)))
            {
                var db = source()!;
                var key = CheckpointCommitment.NaturalKeyOf(tag) ?? "_id";
                Assert.StartsWith("INDEX SCAN(LastModifiedHeight >", Plan(db, coll, "LastModifiedHeight > @0", 5));
                Assert.StartsWith($"INDEX SEEK({key} =", Plan(db, coll, $"{key} = @0", "x"));
                // The folds' and the checkpoint's reads in the folds' order: from a place, after one, and between two.
                var from = Gate.ToString("D20");
                var order = CheckpointAccumulator.OrderOf(tag).Text;
                foreach (var where in new[] { order + " >= @0", order + " > @0" })
                    Assert.Matches("^INDEX (RANGE )?SCAN\\(FoldPlace ", Plan(db, coll, where, from));
                var between = db.Execute($"EXPLAIN SELECT $ FROM {coll} WHERE {order} BETWEEN @0 AND @1",
                    new BsonDocument { ["0"] = from, ["1"] = (Gate + 5).ToString("D20") }).ToList().Single()["index"]["mode"].AsString;
                Assert.StartsWith("INDEX RANGE SCAN(FoldPlace BETWEEN", between);
            }
            foreach (var coll in new[] { CheckpointAccumulator.ElementsCollection, CheckpointAccumulator.FoldsCollection })
                Assert.StartsWith("INDEX SEEK(_id =", Plan(DbContext.DB_BtcAttest, coll, "_id = @0", "x"));
            Assert.StartsWith("INDEX SEEK(Fold =", Plan(DbContext.DB_BtcAttest, CheckpointAccumulator.UndoCollection, "Fold = @0", 1));
            Assert.StartsWith("INDEX SEEK(Height =", Plan(DbContext.DB, DbContext.RSRV_BLOCKS, "Height = @0", 5L));   // a fold's block, looked up

            // And in the next epoch, once the first one's folds were taken in, and after a wipe of the chain-derived state.
            Checkpoint(Gate + 10);
            At(Gate + 11, () => { var a = Account("xA003"); a.Nonce = 10; StateData.GetAccountStateTrei().UpdateSafe(a); });
            Start(Gate + 12);
            Assert.StartsWith("INDEX SEEK(Fold =", Plan(DbContext.DB_BtcAttest, CheckpointAccumulator.UndoCollection, "Fold = @0", 1));
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.WipeAll();
            Checkpoint(Gate + 20);
            At(Gate + 21, () => { var a = Account("xA003"); a.Nonce = 11; StateData.GetAccountStateTrei().UpdateSafe(a); });
            Start(Gate + 22);
            Assert.StartsWith("INDEX SEEK(Fold =", Plan(DbContext.DB_BtcAttest, CheckpointAccumulator.UndoCollection, "Fold = @0", 1));
        }

        /// <summary>
        /// Below CheckpointFoldHeight (the block's own height) no block folds: the checkpoint reads all its epoch's keys, as
        /// before. The first checkpoint from it is built whole on every node (the kept value was taken under the rules below
        /// it), so the blocks of that epoch do not fold either; from the next epoch each block folds the keys written since the
        /// checkpoint. The first checkpoint from the fold height starts a chain of its own, as each earlier format's first
        /// did. The commitment is the one built whole on every side.
        /// </summary>
        [Fact]
        public void BlocksFoldFromTheirOwnHeightAtTheFoldHeight_AndNotBelowIt()
        {
            Globals.CheckpointFoldHeight = Gate + 5;
            Checkpoint(Gate);
            void Blocks(int from, int to, bool fold)
            {
                for (var b = from; b <= to; b++)
                {
                    var folds = CheckpointAccumulator.FoldsForTests;
                    Start(Gate + b);
                    Assert.Equal(fold ? folds + 1 : folds, CheckpointAccumulator.FoldsForTests);
                    var height = Gate + b;
                    At(height, () => { var a = Account($"xA{b % 20:D3}"); a.Balance += 5M; StateData.GetAccountStateTrei().UpdateSafe(a); });
                }
            }
            Blocks(1, 9, fold: false);
            var built = CheckpointAccumulator.BuiltWholeForTests;
            var first = Checkpoint(Gate + 10);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);                 // the first from the fold height
            Assert.NotEqual("", CheckpointCommitment.At(Gate)!.Commitment);
            Assert.True(string.IsNullOrEmpty(first.Previous));                                 // and a chain of its own
            Blocks(11, 11, fold: false);                                                         // the checkpoint's own start
            Blocks(12, 19, fold: true);
            var takenIn = CheckpointAccumulator.FoldsTakenInForTests;
            Assert.Equal(first.Commitment, Checkpoint(Gate + 20).Previous);                    // which the next one chains to
            Assert.Equal(takenIn + 1, CheckpointAccumulator.FoldsTakenInForTests);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);

            Globals.CheckpointFoldHeight = long.MaxValue;
            At(Gate + 21, () => { var a = Account("xA015"); a.Nonce = 77; StateData.GetAccountStateTrei().UpdateSafe(a); });
            var none = CheckpointAccumulator.FoldsForTests;
            Start(Gate + 22);
            Assert.Equal(none, CheckpointAccumulator.FoldsForTests);
            Checkpoint(Gate + 30);
            Assert.Equal(takenIn + 1, CheckpointAccumulator.FoldsTakenInForTests);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// The random histories again, with keys that differ only in case written together in blocks of more than sixteen rows:
        /// folded or not, the same commitments (the fold reads a block's keys in the order the checkpoint's update does).
        /// </summary>
        [Theory]
        [InlineData(101)]
        [InlineData(102)]
        [InlineData(103)]
        [InlineData(104)]
        [InlineData(105)]
        [InlineData(106)]
        [InlineData(107)]
        [InlineData(108)]
        public void ARandomHistoryWithKeysTheCollationTakesAsOne_GivesTheSameCommitments_FoldedOrNot(int seed)
        {
            CheckpointAccumulator.FoldBudget = (3 + seed % 23) * CheckpointAccumulator.RowUnit;                // folds stop inside heights, often
            var (folds, passes) = (CheckpointAccumulator.FoldsForTests, CheckpointAccumulator.RowsPassedForTests);
            var folded = History(seed, fold: true, variants: true);
            Assert.True(CheckpointAccumulator.FoldsForTests > folds);
            Assert.True(CheckpointAccumulator.RowsPassedForTests > passes);                     // large rows were passed
            Fresh();
            CheckpointAccumulator.FoldForTests = false;
            try { Assert.Equal(History(seed, fold: false, variants: true), folded); }
            finally { CheckpointAccumulator.FoldForTests = null; }
        }

        /// <summary>
        /// Two keys the collation takes as one, written in one block among other rows, many or few, in either order: the commitment
        /// is the same whether the epoch's blocks fold or not.
        /// </summary>
        [Theory]
        [InlineData(10, 2, 7)]
        [InlineData(40, 3, 30)]
        [InlineData(200, 17, 150)]
        [InlineData(200, 150, 17)]
        [InlineData(1000, 400, 401)]
        public void KeysTheCollationTakesAsOne_InOneBlockAmongManyRows_GiveTheSameCommitment_FoldedOrNot(int rows, int first, int second)
        {
            System.Collections.Generic.List<string> Run()
            {
                var commitments = new System.Collections.Generic.List<string> { Checkpoint(Gate).Commitment };
                At(Gate + 1, () =>
                {
                    for (var i = 0; i < rows; i++)
                    {
                        if (i == first) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xCaseB", Balance = 10M });
                        if (i == second) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xcaseb", Balance = 11M });
                        StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = $"xRow{i:D4}", Balance = 1M });
                    }
                });
                for (var b = 2; b <= 11; b++) Start(Gate + b);
                commitments.Add(CheckpointCommitment.At(Gate + 10)!.Commitment);
                return commitments;
            }
            var folds = CheckpointAccumulator.FoldsTakenInForTests;
            var folded = Run();
            Assert.True(CheckpointAccumulator.FoldsTakenInForTests > folds);
            Fresh();
            CheckpointAccumulator.FoldForTests = false;
            try { Assert.Equal(Run(), folded); }
            finally { CheckpointAccumulator.FoldForTests = null; }
        }

        /// <summary>
        /// Two keys the collation takes as one, the first in a backlog and the second in a later block: the later block is folded
        /// first and the backlog after it, out of the folds' order, and the commitment is still the same whether the epoch's
        /// blocks fold or not (the element is taken under one spelling, of the rows' content alone).
        /// </summary>
        [Fact]
        public void KeysTheCollationTakesAsOne_FoldedOutOfOrder_GiveTheSameCommitment_FoldedOrNot()
        {
            System.Collections.Generic.List<string> Run()
            {
                var commitments = new System.Collections.Generic.List<string> { Checkpoint(Gate).Commitment };
                CheckpointAccumulator.FoldBudget = (5) * CheckpointAccumulator.RowUnit;
                var (folds, keys) = (CheckpointAccumulator.FoldsForTests, CheckpointAccumulator.KeysFoldedForTests);
                At(Gate + 1, () =>
                {
                    for (var i = 0; i < 30; i++)
                    {
                        if (i == 20) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xCaseC", Balance = 10M });
                        StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = $"xRow{i:D4}", Balance = 1M });
                    }
                });
                // No start of block Gate + 2 (as when its fold did not run): block Gate + 1 is left behind.
                At(Gate + 2, () => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xcasec", Balance = 11M }));
                for (var b = 3; b <= 9; b++) Start(Gate + b);
                // Folding, every one of the 32 rows was folded before the checkpoint (the two the collation takes as one once or
                // twice); not folding, none.
                var folding = CheckpointAccumulator.FoldForTests != false;
                Assert.Equal(folding, CheckpointAccumulator.FoldsForTests > folds);
                Assert.InRange(CheckpointAccumulator.KeysFoldedForTests - keys, folding ? 31 : 0, folding ? 32 : 0);
                for (var b = 10; b <= 11; b++) Start(Gate + b);
                commitments.Add(CheckpointCommitment.At(Gate + 10)!.Commitment);
                return commitments;
            }
            var folded = Run();
            Fresh();
            CheckpointAccumulator.FoldForTests = false;
            try { Assert.Equal(Run(), folded); }
            finally { CheckpointAccumulator.FoldForTests = null; }
        }

        /// <summary>
        /// Two keys the collation takes as one, written in one block on two nodes whose stores number rows differently (one once
        /// added and removed a row): the element is taken under a spelling of the rows' content alone, so the commitments are
        /// the same, and the one built whole.
        /// </summary>
        [Fact]
        public void KeysTheCollationTakesAsOne_InOneBlock_GiveOneCommitment_WhateverTheStoresRowIds()
        {
            (string Commitment, string Ids) Run(bool shiftIds)
            {
                var raw = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);
                // Rows up to id 97, so that the two keys get ids 98 and 99 here and 99 and 100 on the other store: ids as text
                // order 99 after 100.
                At(Gate - 50, () =>
                {
                    for (var i = 0; raw.Max("_id").AsInt64 < 97; i++) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = $"xIdF{i}", Balance = 1M });
                });
                if (shiftIds)
                {
                    At(Gate - 49, () => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xIdJunk", Balance = 1M }));
                    raw.DeleteMany(BsonExpression.Create("Key = @0", "xIdJunk"));
                }
                Checkpoint(Gate);
                At(Gate + 1, () =>
                {
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xTwinAbc", Balance = 5M });
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xTWINABC", Balance = 7M });
                });
                for (var b = 2; b <= 10; b++) Start(Gate + b);
                var ids = string.Join(",", raw.FindAll().Where(r => r["Key"].AsString.Equals("xtwinabc", StringComparison.OrdinalIgnoreCase)).Select(r => r["_id"].AsInt64).OrderBy(x => x));
                return (Checkpoint(Gate + 10).Commitment, ids);
            }
            var first = Run(shiftIds: false);
            Fresh();
            var other = Run(shiftIds: true);
            Assert.Equal(("98,99", "99,100"), (first.Ids, other.Ids));
            Assert.Equal(first.Commitment, other.Commitment);
        }

        /// <summary>
        /// One accepted history on stores that hold it differently: rows inserted in another order, under other ids, and some
        /// stamped with other write heights (a row put back stamped above the tip, as a fast rollback does, against one put
        /// back as it was). The rows' content is the same, so the commitment is, and so is the whole build, on every store.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OneHistory_OnStoresWithOtherInsertionOrdersIdsAndWriteHeights_GivesOneCommitment(bool folded)
        {
            (string Commitment, string Whole) Run(int store)
            {
                var raw = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);
                for (var i = 0; i < store; i++)                                                  // other ids from here on
                {
                    At(Gate - 49, () => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = $"xOrdJunk{i}", Balance = 1M }));
                    raw.DeleteMany(BsonExpression.Create("Key = @0", $"xOrdJunk{i}"));
                }
                Checkpoint(Gate);
                var rows = new List<AccountStateTrei>
                {
                    new() { Key = "xOrdA", Balance = 3M }, new() { Key = "xOrdTwin", Balance = 5M },
                    new() { Key = "XORDTWIN", Balance = 7M }, new() { Key = "xOrdB", Balance = 4M, Nonce = 2 },
                };
                if (store == 2) rows.Reverse();                                                  // another order
                At(Gate + 1, () => { foreach (var r in rows) StateData.GetAccountStateTrei().InsertSafe(r); });
                if (store == 2)
                {
                    // The same rows stamped higher, unchanged: a later write height and nothing else.
                    At(Gate + 3, () =>
                    {
                        foreach (var key in new[] { "xOrdTwin", "xOrdB" })
                        {
                            var row = StateData.GetAccountStateTrei().FindAll().First(a => a.Key == key);
                            StateData.GetAccountStateTrei().UpdateSafe(row);
                        }
                    });
                }
                CheckpointAccumulator.FoldForTests = folded ? null : false;
                try { for (var b = 2; b <= 10; b++) Start(Gate + b); }
                finally { CheckpointAccumulator.FoldForTests = null; }
                var stored = Checkpoint(Gate + 10);
                return (stored.Commitment, CheckpointAccumulator.FromScratch(Gate + 10).Digest);
            }
            var results = new List<(string Commitment, string Whole)>();
            for (var store = 0; store < 3; store++)
            {
                if (store > 0) Fresh();
                results.Add(Run(store));
            }
            Assert.Single(results.Distinct());
        }

        /// <summary>
        /// Two nodes that reached one state by different routes and so hold different commitments for the last checkpoint below
        /// the fold height (one an upgraded node, the other rebuilt), and a vote on that checkpoint carried by a block, which
        /// each counted against its own commitment there: the first commitment from the fold height depends on neither (it
        /// chains from nothing, and hashes only the votes on checkpoints from the height), so they are the same, and so is the
        /// next one. The vote is carried where a block may carry it, the vote delay after its checkpoint and before the fold
        /// height. (It is put in the votes as a block's counting leaves it, not through the vote's checks, which need a chain of
        /// signed blocks and seats.)
        /// </summary>
        [Fact]
        public void TwoNodesThatDifferBelowTheFoldHeight_AndAVoteCountedThere_GiveOneCommitmentFromIt()
        {
            Globals.CheckpointFoldHeight = Gate + 20;
            var carried = Gate + Globals.FinalityVoteDelayBlocks;                                // the first block that may carry it
            Assert.True(carried < Globals.CheckpointFoldHeight);
            Assert.True(FinalityVote.EpochOf(Gate) >= FinalityVote.EpochOf(carried) - Globals.FinalityVoteKeepEpochs);
            var mine = Checkpoint(Gate).Commitment;
            (string Below, string First, string Next) Run(bool upgraded)
            {
                Checkpoint(Gate);
                var below = upgraded ? new string('e', 64) : mine;                               // the commitment this node holds there
                if (upgraded)
                    VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db!.GetCollection<CheckpointCommitmentRow>(CheckpointCommitment.Collection)
                        .Upsert(new CheckpointCommitmentRow { Height = Gate, Commitment = below, Previous = "", LastModifiedHeight = Gate + 1 });
                CheckpointCommitmentRow? first = null, belowHeight = null;
                void Pay(long height) => At(height, () => { var a = Account($"xA{height % 20:D3}"); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); });
                for (var h = Gate + 1; h <= Gate + 29; h++)
                {
                    if (h == Gate + 11) belowHeight = Checkpoint(Gate + 10);                     // below the fold height: the two differ
                    else if (h == Gate + 21) first = Checkpoint(Gate + 20);
                    else Start(h);
                    if (h == carried)
                    {
                        var voter = "xVoter01";
                        VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db!.GetCollection<FinalityVoteRow>(Finality.VotesCollection).Insert(new FinalityVoteRow
                        {
                            Id = $"{FinalityVote.EpochOf(Gate)}|{voter}", Voter = voter, SourceEpoch = FinalityVote.EpochOf(Gate) - 1, SourceHash = "src",
                            TargetEpoch = FinalityVote.EpochOf(Gate), TargetHash = "tgt", Commitment = mine, Text = "vote", Signature = "sig",
                            Counted = below == mine, IncludedAtHeight = carried, LastModifiedHeight = carried,
                        });
                    }
                    Pay(h);
                }
                return (belowHeight!.Commitment, first!.Commitment, Checkpoint(Gate + 30).Commitment);
            }
            Fresh();
            var rebuilt = Run(upgraded: false);
            Fresh();
            var upgradedNode = Run(upgraded: true);
            Assert.NotEqual(rebuilt.Below, upgradedNode.Below);
            Assert.Equal((rebuilt.First, rebuilt.Next), (upgradedNode.First, upgradedNode.Next));
        }

        /// <summary>
        /// Many contracts removed through an epoch: no fold reads the removal notes (the checkpoint does, once), each fold reads
        /// only its block's keys, and the commitment is the one built whole.
        /// </summary>
        [Fact]
        public void RemovedContracts_AreReadByTheCheckpointOnce_NotByEveryFold()
        {
            Checkpoint(Gate);
            for (var b = 1; b <= 9; b++)
            {
                var folded = CheckpointAccumulator.KeysFoldedForTests;
                Start(Gate + b);
                Assert.Equal(b == 1 ? 0 : 200, CheckpointAccumulator.KeysFoldedForTests - folded);   // the 200 rows the block before kept
                var height = Gate + b;
                At(height, () =>
                {
                    for (var i = 0; i < 400; i++)
                        SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = $"uid-{height}-{i}", OwnerAddress = "xA001", MinterAddress = "xA001" });
                    for (var i = 0; i < 400; i += 2)
                        SmartContractStateTrei.DeleteSmartContract(new SmartContractStateTrei { SmartContractUID = $"uid-{height}-{i}" });
                });
            }
            Assert.True(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.RemovedCollection).Count() >= 9 * 200);
            var takenIn = CheckpointAccumulator.FoldsTakenInForTests;
            Checkpoint(Gate + 10);
            Assert.Equal(takenIn + 1, CheckpointAccumulator.FoldsTakenInForTests);
            Assert.Equal(0, DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.RemovedCollection).Count());
        }

        /// <summary>
        /// A block not applied in full (the state applied through the block before only) is not folded; once it is, it is. And a
        /// block taken back to the block a fold stands at keeps the fold's record, which the checkpoint then takes in.
        /// </summary>
        [Fact]
        public void AnIncompleteBlockIsNotFolded_AndARollbackToTheFoldsBlockKeepsItsRecord()
        {
            Checkpoint(Gate);
            void Write(long height, string key, decimal balance) => At(height, () => { var a = Account(key); a.Balance = balance; StateData.GetAccountStateTrei().UpdateSafe(a); });
            Write(Gate + 1, "xA001", 50M);
            StateData.NoteStateAppliedThrough(Gate);                        // block Gate + 1 not applied in full
            var folds = CheckpointAccumulator.FoldsForTests;
            Start(Gate + 2);
            Assert.Equal(folds, CheckpointAccumulator.FoldsForTests);
            StateData.NoteStateAppliedThrough(Gate + 1);
            Start(Gate + 2);
            Assert.Equal(folds + 1, CheckpointAccumulator.FoldsForTests);

            // Block Gate + 2 applied, then taken back to Gate + 1 (where the fold stands), its row put back as it was.
            var asItWas = Account("xA002");
            Write(Gate + 2, "xA002", 60M);
            StateData.NoteStateAppliedThrough(Gate + 2);
            StateData.NoteStateAppliedThrough(Gate + 1);
            var back = Account("xA002");
            (back.Balance, back.LastModifiedHeight) = (asItWas.Balance, asItWas.LastModifiedHeight);
            StateData.GetAccountStateTrei().Update(back);
            Assert.Equal(Gate + 1, CheckpointAccumulator.FoldedToForTests()!.Value.To);

            Write(Gate + 2, "xA003", 70M);                                    // the other block at Gate + 2
            StateData.NoteStateAppliedThrough(Gate + 2);
            for (var b = 3; b <= 10; b++) { Start(Gate + b); StateData.NoteStateAppliedThrough(Gate + b); }
            var takenIn = CheckpointAccumulator.FoldsTakenInForTests;
            Checkpoint(Gate + 10);
            Assert.Equal(takenIn + 1, CheckpointAccumulator.FoldsTakenInForTests);
        }

        /// <summary>
        /// The finding's workload, scaled down: a 50-block epoch whose every block writes 150 accounts already there and 150 new.
        /// Through the blocks' starts, each fold reads to choose, and folds, exactly its block's 300 keys, and the checkpoint
        /// block only the last block's and a bucket's share; without folds the checkpoint reads all 15,000.
        /// Before activation, the same workload batches its reads at the checkpoint. Each commitment matches a whole build.
        /// </summary>
        [Fact]
        public void ABusyEpoch_FoldsEachBlocksKeys_AndLeavesTheCheckpointOnlyTheLastBlocks()
        {
            Globals.FinalityEpochBlocks = 50;
            const int perBlock = 150;
            (long Read, string Commitment) Run(bool fold, long first = 650)
            {
                At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 50 * perBlock).Select(i => new AccountStateTrei { Key = $"xBusy{i:D5}", Balance = 1M }).ToList()));
                Checkpoint(first);
                for (long h = first + 1; h <= first + 50; h++)
                {
                    var (keys, chosen) = (CheckpointAccumulator.KeysFoldedForTests, CheckpointAccumulator.RowsChosenFromForTests);
                    Start(h);
                    if (fold && h > first + 1)
                    {
                        Assert.Equal(2 * perBlock, CheckpointAccumulator.KeysFoldedForTests - keys);
                        Assert.Equal(2 * perBlock, CheckpointAccumulator.RowsChosenFromForTests - chosen);
                    }
                    var block = h - first - 1;
                    At(h, () =>
                    {
                        var rows = Enumerable.Range((int)block * perBlock, perBlock).Select(i => Account($"xBusy{i:D5}")).ToList();
                        foreach (var a in rows) a.Balance += 1M;
                        StateData.GetAccountStateTrei().UpdateSafe(rows);
                        StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, perBlock).Select(i => new AccountStateTrei { Key = $"xBusyNew{h}_{i:D3}", Balance = 1M }).ToList());
                    });
                }
                var read = CheckpointAccumulator.KeysReadForTests;
                var row = Checkpoint(first + 50);
                return (CheckpointAccumulator.KeysReadForTests - read, row.Commitment);
            }
            var folded = Run(fold: true);
            Assert.InRange(folded.Read, 2 * perBlock, 2 * perBlock + 50);
            Fresh();
            Globals.FinalityEpochBlocks = 50;
            CheckpointAccumulator.FoldForTests = false;
            try
            {
                var plain = Run(fold: false);
                Assert.InRange(plain.Read, 100 * perBlock, 100 * perBlock + 50);
                Assert.Equal(plain.Commitment, folded.Commitment);
            }
            finally { CheckpointAccumulator.FoldForTests = null; }

            // A 50-block epoch at the standard testnet accumulator height, with the earlier format.
            Fresh();
            Globals.FinalityEpochBlocks = 50;
            Globals.CommitmentAccumulatorHeight = Globals.CommitmentAccumulatorTestnetHeight;
            Globals.CheckpointFoldHeight = long.MaxValue;
            var before = (CheckpointAccumulator.KeysFoldedForTests, CheckpointAccumulator.KeysReadAloneForTests, CheckpointAccumulator.SweepsForTests);
            var earlier = Run(fold: false, first: Globals.CommitmentAccumulatorHeight);
            Assert.InRange(earlier.Read, 100 * perBlock, 100 * perBlock + 50);
            Assert.Equal(before.KeysFoldedForTests, CheckpointAccumulator.KeysFoldedForTests);
            Assert.Equal(before.KeysReadAloneForTests, CheckpointAccumulator.KeysReadAloneForTests);
            Assert.True(CheckpointAccumulator.SweepsForTests > before.SweepsForTests);
        }

        /// <summary>
        /// A fold reads, to choose its keys, about its budget's rows, whatever the backlog (blocks the fold did not run for): the
        /// block before first, up to three quarters of the budget, then the backlog with the rest; the next folds take the rest.
        /// </summary>
        [Fact]
        public void AFoldReadsABoundedNumberOfRowsToChoose_WhateverTheBacklog()
        {
            CheckpointAccumulator.FoldBudget = (8_192) * CheckpointAccumulator.RowUnit;
            Checkpoint(Gate);
            const int perBlock = 5_000;
            CheckpointAccumulator.FoldForTests = false;
            try
            {
                for (var b = 1; b <= 3; b++)
                {
                    Start(Gate + b);
                    var height = Gate + b;
                    At(height, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, perBlock).Select(i => new AccountStateTrei { Key = $"xBack{height}_{i:D5}", Balance = 1M }).ToList()));
                }
            }
            finally { CheckpointAccumulator.FoldForTests = null; }
            var (keys, chosen) = (CheckpointAccumulator.KeysFoldedForTests, CheckpointAccumulator.RowsChosenFromForTests);
            Start(Gate + 4);
            Assert.InRange(CheckpointAccumulator.RowsChosenFromForTests - chosen, CheckpointAccumulator.FoldBudget / CheckpointAccumulator.RowUnit, CheckpointAccumulator.FoldBudget / CheckpointAccumulator.RowUnit + 2 * 512);
            Assert.Equal(CheckpointAccumulator.FoldBudget / CheckpointAccumulator.RowUnit, CheckpointAccumulator.KeysFoldedForTests - keys);   // a budget's keys
            // The block before whole (5,000 within three quarters of the budget), then the backlog from its first height.
            Assert.Equal(new[] { (Gate + 1, Gate, Gate + 1), (Gate + 3, Gate + 3, -1L) }, CheckpointAccumulator.FoldedRunsForTests());
            for (var b = 5; b <= 9; b++) Start(Gate + b);
            var takenIn = CheckpointAccumulator.FoldsTakenInForTests;
            Checkpoint(Gate + 10);
            Assert.Equal(takenIn + 1, CheckpointAccumulator.FoldsTakenInForTests);
        }

        /// <summary>
        /// A fold writes the kept elements as it runs, keeping each one it replaces. Taken back (the state taken back below its
        /// block, the rows put back as they were), it puts them back before the next fold: in transactions of WritesPerCommit,
        /// marked first, so one stopped part way keeps the batches it put back and is finished the next time. The elements are
        /// then those of the checkpoint. After a restart the value kept from before is not trusted, and the checkpoint builds it
        /// whole, with the commitment the whole build gives.
        /// </summary>
        [Fact]
        public void AFoldTakenBack_PutsTheKeptElementsBack_AndOneStoppedPartWayIsFinished()
        {
            const int keys = CheckpointAccumulator.WritesPerCommit + 500;
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, keys).Select(i => new AccountStateTrei { Key = $"xIn{i:D5}", Balance = 1M }).ToList()));
            Checkpoint(Gate);
            System.Collections.Generic.Dictionary<string, byte[]> Kept() => DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection)
                .FindAll().Where(e => e["Key"].AsString.StartsWith("xIn")).ToDictionary(e => e["_id"].AsString, e => e["Hash"].AsBinary);
            var keptAtGate = Kept();
            var rowsAtGate = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xIn")).ToList();
            At(Gate + 1, () =>
            {
                var rows = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xIn")).ToList();
                foreach (var a in rows) a.Balance = 2M;
                StateData.GetAccountStateTrei().UpdateSafe(rows);
            });
            StateData.NoteStateAppliedThrough(Gate + 1);
            Start(Gate + 2);                    // folded to Gate + 1
            var written = Kept();
            Assert.Equal(keys, keptAtGate.Count(e => !written[e.Key].AsSpan().SequenceEqual(e.Value)));

            // Block Gate + 1 taken back, its rows put back as they were.
            StateData.NoteStateAppliedThrough(Gate);
            foreach (var row in rowsAtGate) StateData.GetAccountStateTrei().Update(row);
            StateData.NoteStateAppliedThrough(Gate + 1);                                          // the other block at Gate + 1, writing nothing
            var step = 0;
            CheckpointAccumulator.UndoStepForTests = () => { if (++step == CheckpointAccumulator.WritesPerCommit + 100) throw new InvalidOperationException("stopped"); };
            try { Start(Gate + 2); }          // the next fold settles first (never throws)
            finally { CheckpointAccumulator.UndoStepForTests = null; }
            var part = Kept();
            Assert.Equal(CheckpointAccumulator.WritesPerCommit, keptAtGate.Count(e => part[e.Key].AsSpan().SequenceEqual(e.Value)));

            var back = CheckpointAccumulator.FoldsTakenBackForTests;
            Start(Gate + 2);                                                                        // the next start finishes it
            Assert.Equal(back + 1, CheckpointAccumulator.FoldsTakenBackForTests);
            var now = Kept();
            Assert.All(keptAtGate, e => Assert.True(now[e.Key].AsSpan().SequenceEqual(e.Value)));
            Assert.Equal(Gate + 1, CheckpointAccumulator.FoldedToForTests()!.Value.To);           // folded anew, to the other block

            DbContext.CloseDB();                                                                    // a restart: the value is dropped
            DbContext.Initialize();
            Assert.Null(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.MetaCollection).FindById(1));
            var built = CheckpointAccumulator.BuiltWholeForTests;
            Checkpoint(Gate + 10);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);                     // built whole
        }

        /// <summary>
        /// A fold of five transactions' worth of keys taken back: its taking-back entries are read once, not again for each
        /// transaction that puts some back, and the elements are those of the checkpoint again.
        /// </summary>
        [Fact]
        public void AFoldTakenBack_ReadsItsEntriesOnce()
        {
            const int keys = 5 * CheckpointAccumulator.WritesPerCommit;
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, keys).Select(i => new AccountStateTrei { Key = $"xOnce{i:D5}", Balance = 1M }).ToList()));
            Checkpoint(Gate);
            var rowsAtGate = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xOnce")).ToList();
            At(Gate + 1, () =>
            {
                var rows = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xOnce")).ToList();
                foreach (var a in rows) a.Balance = 2M;
                StateData.GetAccountStateTrei().UpdateSafe(rows);
            });
            StateData.NoteStateAppliedThrough(Gate + 1);
            Start(Gate + 2);                                                                     // folded to Gate + 1
            Assert.Equal(keys, DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.UndoCollection).Count());
            StateData.NoteStateAppliedThrough(Gate);                                             // block Gate + 1 taken back
            foreach (var row in rowsAtGate) StateData.GetAccountStateTrei().Update(row);
            StateData.NoteStateAppliedThrough(Gate + 1);
            var (read, back) = (CheckpointAccumulator.UndoEntriesReadForTests, CheckpointAccumulator.FoldsTakenBackForTests);
            Start(Gate + 2);
            Assert.Equal(back + 1, CheckpointAccumulator.FoldsTakenBackForTests);
            Assert.Equal(keys, CheckpointAccumulator.UndoEntriesReadForTests - read);
            Checkpoint(Gate + 10);
        }

        /// <summary>
        /// A catch-up fold that meets exactly the budget at its first height, or one more or one less, and rows above it: the
        /// rows above are folded later or read by the checkpoint, never skipped, and the commitment is the one built whole.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(-1)]
        public void ExactlyTheBudgetAtTheFirstHeight_TheRowsAboveAreNotSkipped(int off)
        {
            CheckpointAccumulator.FoldBudget = (1_000) * CheckpointAccumulator.RowUnit;
            Checkpoint(Gate);
            var trei = StateData.GetAccountStateTrei();
            At(Gate + 1, () => trei.InsertBulkSafe(Enumerable.Range(0, CheckpointAccumulator.FoldBudget / CheckpointAccumulator.RowUnit + off).Select(i => new AccountStateTrei { Key = $"xE{i:D5}", Balance = 1M }).ToList()));
            At(Gate + 2, () => trei.InsertBulkSafe(Enumerable.Range(0, 5).Select(i => new AccountStateTrei { Key = $"xAbove{i}", Balance = 1M }).ToList()));
            for (var b = 3; b <= 9; b++) Start(Gate + b);   // the start of Gate + 2 never folded: a catch-up
            Assert.NotNull(CheckpointAccumulator.FoldedToForTests());
            Checkpoint(Gate + 10);
        }

        /// <summary>
        /// One height with more keys than a fold takes is folded a budget at a time, each fold going on inside the height after a
        /// set of keys; the checkpoint, reached mid-way, reads only the keys the folds left, and the commitment is the one built
        /// whole.
        /// </summary>
        [Fact]
        public void AHeightTooLargeForOneFold_IsFoldedInParts_AndTheCheckpointReadsOnlyTheRest()
        {
            CheckpointAccumulator.FoldBudget = (100) * CheckpointAccumulator.RowUnit;
            Checkpoint(Gate);
            At(Gate + 6, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 350).Select(i => new AccountStateTrei { Key = $"xPartOf{i:D3}", Balance = 1M }).ToList()));
            StartWithoutFold(Gate + 7);                                                          // left behind: a backlog, folded by the budget
            for (var b = 8; b <= 9; b++)
            {
                var (folded, chosen) = (CheckpointAccumulator.KeysFoldedForTests, CheckpointAccumulator.RowsChosenFromForTests);
                Start(Gate + b);
                Assert.Equal(100, CheckpointAccumulator.KeysFoldedForTests - folded);
                // Each fold reads on from the last row the fold before took, in the folds' order, at most a part ahead of what it
                // takes: not the height's rows again.
                Assert.InRange(CheckpointAccumulator.RowsChosenFromForTests - chosen, 100, 100 + 512);
                Assert.Equal((Gate + 5, Gate + 6), (CheckpointAccumulator.FoldedToForTests()!.Value.To, CheckpointAccumulator.FoldedToForTests()!.Value.PartialHeight));
            }
            var (read, listed) = (CheckpointAccumulator.KeysReadForTests, CheckpointAccumulator.RowsListedForTests);
            Checkpoint(Gate + 10);
            Assert.InRange(CheckpointAccumulator.KeysReadForTests - read, 150, 150 + 20);       // the 150 left, and a bucket's share
            Assert.Equal(150, CheckpointAccumulator.RowsListedForTests - listed);                 // only the rows the folds left
        }

        /// <summary>
        /// The checkpoint does not walk its epoch's folds: they are left, and the next epoch's folds delete them a part at a time
        /// (shared evenly among the folds before the next checkpoint), all gone before it, over several busy epochs.
        /// </summary>
        [Fact]
        public void AnEpochsFolds_AreDeletedAPartAtATimeByTheNextEpochsFolds_NotByItsCheckpoint()
        {
            CheckpointAccumulator.FoldBudget = (50) * CheckpointAccumulator.RowUnit;
            Checkpoint(Gate);
            for (var b = 1; b <= 9; b++)
            {
                Start(Gate + b);
                var height = Gate + b;
                At(height, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 50).Select(i => new AccountStateTrei { Key = $"xOld{height}_{i:D2}", Balance = 1M }).ToList()));
            }
            var undo = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.UndoCollection);
            var entries = undo.Count();
            Assert.Equal(8 * 50, entries);                                       // the folds of blocks Gate + 1 to Gate + 8
            var deleted = CheckpointAccumulator.StaleEntriesDeletedForTests;
            Checkpoint(Gate + 10);
            Assert.Equal(deleted, CheckpointAccumulator.StaleEntriesDeletedForTests);
            Assert.Equal(entries, undo.Count());                                  // the checkpoint left them
            var earlier = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.FoldsCollection).FindAll().Select(f => f["_id"].AsInt32).ToHashSet();
            for (var b = 11; b <= 19; b++)
            {
                var before = CheckpointAccumulator.StaleEntriesDeletedForTests;
                Start(Gate + b);
                // Shared evenly among the folds at the starts of blocks Gate + 12 to Gate + 19 (Gate + 11's start built the
                // checkpoint, and Gate + 20's fold is the one kept to spare): 400 / 8 a fold.
                var expected = b == 11 ? 0 : 50;
                Assert.Equal(expected, CheckpointAccumulator.StaleEntriesDeletedForTests - before);
                var height = Gate + b;
                At(height, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 50).Select(i => new AccountStateTrei { Key = $"xNext{height}_{i:D2}", Balance = 1M }).ToList()));
            }
            Assert.DoesNotContain(undo.FindAll(), e => earlier.Contains(e["Fold"].AsInt32));    // all gone before the next checkpoint
            Assert.DoesNotContain(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.FoldsCollection).FindAll(), f => earlier.Contains(f["_id"].AsInt32));
            // Several busy epochs: what is left of an earlier epoch's entries never grows past one epoch's.
            for (var epoch = 2; epoch <= 4; epoch++)
            {
                Checkpoint(Gate + 10 * epoch);
                Assert.InRange(undo.Count(), 0, 8 * 50 + 50);
                for (var b = 1; b <= 9; b++)
                {
                    var height = Gate + 10 * epoch + b;
                    Start(height);
                    At(height, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 50).Select(i => new AccountStateTrei { Key = $"xEp{height}_{i:D2}", Balance = 1M }).ToList()));
                }
                Assert.All(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.FoldsCollection).FindAll(), f => Assert.Equal(Gate + 10 * epoch, f["Base"].AsInt64));
            }
            for (var b = 1; b <= 9; b++) Start(Gate + 50 + b);
            Checkpoint(Gate + 60);
            for (var b = 1; b <= 9; b++) Start(Gate + 60 + b);
            Assert.Equal(0, undo.Count());                                        // the last epoch's, gone in the next
            Assert.All(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.FoldsCollection).FindAll(), f => Assert.Equal(Gate + 60, f["Base"].AsInt64));
        }

        /// <summary>
        /// A taking back of folds that stops part way (a fault, a stop), and then a deeper rollback before the next block's start:
        /// the folds above the deeper height are taken back too, not only those the first taking back set out to, and the
        /// commitment is the one built whole, brought along by the folds left, not built whole. (The rows of the blocks taken
        /// back go; other blocks follow. No restart between: after one the value is built whole.)
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ADeeperRollbackDuringAnInterruptedUndo_TakesBackTheFoldsAboveIt(bool interrupt)
        {
            void TakenBackTo(long height) { StateData.NoteStateAppliedThrough(height); StateData.NoteStateAppliedThrough(1_000_000); }
            var trei = StateData.GetAccountStateTrei();
            At(Gate - 40, () => trei.InsertBulkSafe(Enumerable.Range(0, 50).Select(i => new AccountStateTrei { Key = $"xS{i:D3}", Balance = 1M }).ToList()));
            Checkpoint(Gate);
            for (var b = 1; b <= 5; b++)
            {
                if (b > 1) Start(Gate + b);     // folds made at 641 to 644
                var h = Gate + b;
                At(h, () => trei.InsertBulkSafe(Enumerable.Range(0, 5).Select(i => new AccountStateTrei { Key = $"xA{h}_{i}", Balance = 1M }).ToList()));
            }
            TakenBackTo(Gate + 3);                                                                   // 645 and 644 taken back
            foreach (var h in new[] { Gate + 5, Gate + 4 }) trei.DeleteManySafe(x => x.LastModifiedHeight == h);
            if (interrupt) CheckpointAccumulator.UndoStepForTests = () => throw new IOException("stopped in an undo");
            try { Start(Gate + 4); }             // its fold settles first
            finally { CheckpointAccumulator.UndoStepForTests = null; }

            var (back, whole) = (CheckpointAccumulator.FoldsTakenBackForTests, CheckpointAccumulator.BuiltWholeForTests);
            TakenBackTo(Gate + 1);                                                                   // a deeper rollback
            foreach (var h in new[] { Gate + 3, Gate + 2 }) trei.DeleteManySafe(x => x.LastModifiedHeight == h);
            for (var b = 2; b <= 10; b++)
            {
                Start(Gate + b);
                var h = Gate + b;
                At(h, () => trei.InsertBulkSafe(Enumerable.Range(0, 5).Select(i => new AccountStateTrei { Key = $"xB{h}_{i}", Balance = 2M }).ToList()));
            }
            Checkpoint(Gate + 10);                                                                   // the one built whole
            Assert.True(CheckpointAccumulator.FoldsTakenBackForTests > back);                        // the deeper taking back ran
            Assert.Equal(whole, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// Folds taken back after a rollback are put back the budget's elements at a block start, and no fold is made while some
        /// are left; then folding goes on, and the commitment is the one built whole.
        /// </summary>
        [Fact]
        public void FoldsTakenBack_ArePutBackABudgetAtATime_AndFoldingWaitsForThem()
        {
            CheckpointAccumulator.FoldBudget = (30) * CheckpointAccumulator.RowUnit;
            Checkpoint(Gate);
            for (var b = 1; b <= 4; b++)
            {
                Start(Gate + b);
                var height = Gate + b;
                At(height, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 30).Select(i => new AccountStateTrei { Key = $"xU{height}_{i:D2}", Balance = 1M }).ToList()));
            }
            Start(Gate + 5);                 // folds made at 641 to 644, 90 elements written
            StateData.NoteStateAppliedThrough(Gate + 1);                                         // 642 to 644 taken back
            foreach (var h in new[] { Gate + 4, Gate + 3, Gate + 2 }) StateData.GetAccountStateTrei().DeleteManySafe(x => x.LastModifiedHeight == h);
            StateData.NoteStateAppliedThrough(1_000_000);
            var undo = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.UndoCollection);
            var folds = CheckpointAccumulator.FoldsForTests;
            var left = undo.Count();
            var meta = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.MetaCollection);
            var starts = 0;
            do
            {
                Start(Gate + 2);                // the next block's start, again
                var now = undo.Count();
                Assert.InRange(left - now, 0, 30);                                               // at most the budget a start
                if (meta.FindById(3) is { } marker && marker["Undoing"].AsBoolean)
                    Assert.Equal(folds, CheckpointAccumulator.FoldsForTests);                      // and no fold while some are left
                left = now;
                starts++;
            }
            while (meta.FindById(3) != null);
            Assert.True(starts >= 3);                                                            // 90 entries, 30 a start
            for (var b = 2; b <= 9; b++) Start(Gate + b);
            Assert.True(CheckpointAccumulator.FoldsForTests > folds);
            Checkpoint(Gate + 10);
        }

        /// <summary>
        /// A fold's budget counts the work of the rows it takes, not their number: rows holding many values (an account with many
        /// token entries) take the budget's room of many small ones, so a block start's work is bounded whatever the rows hold.
        /// The rest goes on at the next block's start, and the commitment is the one built whole.
        /// </summary>
        [Fact]
        public void AFoldsBudget_CountsTheWorkOfItsRows_NotTheirNumber()
        {
            CheckpointAccumulator.FoldBudget = (1_000) * CheckpointAccumulator.RowUnit;
            Checkpoint(Gate);
            At(Gate + 1, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 120).Select(i => new AccountStateTrei
            {
                Key = $"xTok{i:D3}", Balance = 1M,
                TokenAccounts = Enumerable.Range(0, 300).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate + 1)).ToList(),
            }).ToList()));
            var row = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI).FindOne(BsonExpression.Create("Key = @0", "xTok000"));
            var each = CheckpointAccumulator.WorkOf(row);
            Assert.True(each > 30);                                                              // many small rows' work
            StartWithoutFold(Gate + 2);                                                          // left behind: a backlog
            var (folded, read) = (CheckpointAccumulator.KeysFoldedForTests, CheckpointAccumulator.RowsChosenFromForTests);
            Start(Gate + 3);
            var first = CheckpointAccumulator.KeysFoldedForTests - folded;
            Assert.InRange(first, 1, CheckpointAccumulator.FoldBudget / each + 1);               // what the budget's work takes, not 120
            // And what it reads is sized by the rows' work too: about one part ahead of what it takes, not 512 large rows.
            Assert.InRange(CheckpointAccumulator.RowsChosenFromForTests - read, first, first + CheckpointAccumulator.PartWork / each + 1);
            for (var b = 4; b <= 9; b++) Start(Gate + b);
            Checkpoint(Gate + 10);
        }

        /// <summary>
        /// A row's work from its parts: a small row; the values beyond 8; the first 8,192 characters of text a unit a kilobyte,
        /// the rest a unit for 4,096; text hashed dearer (escaped, wide) and binary a unit a kilobyte besides; a long key.
        /// </summary>
        [Fact]
        public void ARowsWork_IsCountedFromItsValues_ItsTextPlainOrDear_AndItsKey()
        {
            static long Work(BsonDocument row) => CheckpointAccumulator.WorkOf(row);
            Assert.Equal(16, Work(new BsonDocument { ["_id"] = "k", ["Balance"] = 1M }));
            Assert.Equal(16 + (980 - 64) / 64, Work(new BsonDocument { ["_id"] = 1, ["Key"] = new string('k', 980) }));
            Assert.Equal(16 + 8 + (100_000 - 8_192) / 4_096, Work(new BsonDocument { ["_id"] = 1, ["ContractData"] = new string('x', 100_000) }));
            Assert.Equal(16 + 4, Work(new BsonDocument { ["_id"] = 1, ["ContractData"] = new string('x', 4_100) }));
            Assert.Equal(16 + 8 + 22 + 100_000 / 1_024, Work(new BsonDocument { ["_id"] = 1, ["ContractData"] = new string('"', 50_000) + new string('\\', 50_000) }));
            Assert.Equal(16 + 8 + 22 + 200_000 / 1_024, Work(new BsonDocument { ["_id"] = 1, ["ContractData"] = new string('\u65e5', 100_000) }));
            Assert.Equal(16 + 100_000 / 1_024, Work(new BsonDocument { ["_id"] = 1, ["Zz"] = new byte[100_000] }));
            Assert.Equal(16 + (1_002 - 8) / 7, Work(new BsonDocument { ["_id"] = 1, ["Zz"] = new BsonArray(Enumerable.Range(0, 1_000).Select(i => (BsonValue)i)) }));
        }

        /// <summary>
        /// Rows written again after their keys were folded in the epoch, dearer than the line, are each passed for a small row's
        /// work: a fold with ten small rows' budget passes ten of them, and the rest wait for the next.
        /// </summary>
        [Fact]
        public void ARowPassedByItsMark_CostsASmallRowsWork()
        {
            CheckpointAccumulator.FoldWhereMetWork = 0;                                          // every row written again is passed
            Checkpoint(Gate);
            void Write(long height) => At(height, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 30)
                .Select(i => new AccountStateTrei { Key = $"xPass{i:D2}", Balance = 1M + height }).ToList()));
            Write(Gate + 1);
            Start(Gate + 2);                                                                     // folded where met: the budget holds them
            At(Gate + 2, () => { var trei = StateData.GetAccountStateTrei(); foreach (var a in trei.FindAll().Where(a => a.Key.StartsWith("xPass")).ToList()) { a.Balance += 1M; trei.UpdateSafe(a); } });
            CheckpointAccumulator.FoldBudget = (10) * CheckpointAccumulator.RowUnit;
            var passed = CheckpointAccumulator.RowsPassedForTests;
            Start(Gate + 3);
            Assert.Equal(10, CheckpointAccumulator.RowsPassedForTests - passed);
            for (var b = 4; b <= 9; b++) Start(Gate + b);
            Checkpoint(Gate + 10);
        }

        /// <summary>
        /// What a Bitcoin report writes to the attestation store, coins freed or held and their vault's totals in one write each
        /// (SaveCoinHolders), waiting withdrawals' reasons in one write (SaveWaitingReasons), coins and withdrawals one by one:
        /// each row is stamped with its block, the folds take it in at low budgets, and every checkpoint's value is the one built
        /// whole, over two epochs with a fold taken back between them.
        /// </summary>
        [Fact]
        public void ABitcoinReportsWrites_AreStampedWithTheirBlock_AndFoldedToTheValueBuiltWhole()
        {
            CheckpointAccumulator.FoldBudget = (3) * CheckpointAccumulator.RowUnit;
            Checkpoint(Gate);
            const string vault = "uid-report";
            VaultCoinRow Coin(int i) => BtcAttestStore.Coin(BtcAttestStore.OutpointKey(new string((char)('a' + i % 6), 64), i))!;
            var unstamped = StateWriteContext.UnstampedWrites;
            At(Gate + 1, () =>
            {
                for (var i = 0; i < 12; i++)
                    BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = BtcAttestStore.OutpointKey(new string((char)('a' + i % 6), 64), i), SmartContractUID = vault, ValueSats = 10_000 + i, Status = VaultCoinStatus.Unspent, CreatedInHeight = 1 }, null);
                for (var w = 0; w < 3; w++)
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow { Ref = $"w{w}|{vault}", RequestHash = $"w{w}", SmartContractUID = vault, AmountSats = 5_000, FeeRate = 2, RequestVfxHeight = 1, State = VaultWithdrawalState.Waiting });
            });
            void Report(long height, bool pin) => At(height, () =>
            {
                BtcAttestStore.SaveCoinHolders(Enumerable.Range(0, 12).Where(i => i % 2 == (pin ? 0 : 1) || !pin).Select(i =>
                {
                    var (now, was) = (Coin(i), Coin(i));
                    (now.Status, now.PinnedToRef) = pin ? (VaultCoinStatus.Pinned, $"w0|{vault}") : (VaultCoinStatus.Unspent, null);
                    return (now, was);
                }).ToList());
                var waiting = BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).FindAll().Where(r => r.State == VaultWithdrawalState.Waiting).ToList();
                foreach (var r in waiting) r.WaitingReason = $"short {height}";
                BtcAttestStore.SaveWaitingReasons(waiting, null);
            });
            for (var b = 2; b <= 9; b++)
            {
                Start(Gate + b);
                if (b % 3 == 2) Report(Gate + b, pin: b % 2 == 0);
            }
            Assert.All(BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll(), c => Assert.InRange(c.LastModifiedHeight, Gate + 1, Gate + 8));
            Assert.Equal(Gate + 8, BtcAttestStore.Total(vault).LastModifiedHeight);
            Assert.All(BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).FindAll(), r => Assert.Equal(Gate + 8, r.LastModifiedHeight));
            Checkpoint(Gate + 10);
            for (var b = 11; b <= 15; b++) { Start(Gate + b); Report(Gate + b, pin: b % 2 == 1); }
            Start(Gate + 16);                                                                    // folded to Gate + 15
            var back = CheckpointAccumulator.FoldsTakenBackForTests;
            StateData.NoteStateAppliedThrough(Gate + 14);                                        // block Gate + 15 taken back,
            StateData.NoteStateAppliedThrough(Gate + 15);                                        // and another writing the same
            Start(Gate + 16);
            Assert.True(CheckpointAccumulator.FoldsTakenBackForTests > back, "the fold of the block taken back was not taken back");
            Report(Gate + 16, pin: true);
            for (var b = 17; b <= 19; b++) Start(Gate + b);
            Checkpoint(Gate + 20);
            Assert.Equal(unstamped, StateWriteContext.UnstampedWrites);
        }

        /// <summary>
        /// The indexes the set hash reads by are there once the stores are opened, before any block is applied, on a store made the
        /// usual way and on one made anew by a change of chain reference: no block's apply builds them.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TheSetHashsIndexes_AreMadeWhenTheStoresAreOpened(bool migrated)
        {
            if (migrated) DbContext.MigrateDbNewChainRef();
            foreach (var (tag, source, coll) in StateSnapshotService.CommittedSources.Where(x => !CheckpointAccumulator.WholeTags.Contains(x.Tag)))
            {
                var names = source()!.GetCollection("$indexes").Find(BsonExpression.Create("collection = @0", coll)).Select(i => i["name"].AsString).ToList();
                Assert.Contains("FoldPlace", names);
                Assert.Contains("LastModifiedHeight", names);
                if (CheckpointCommitment.NaturalKeyOf(tag) is { } natural) Assert.Contains(natural, names);
            }
            Assert.Contains("Height", DbContext.DB.GetCollection("$indexes").Find(BsonExpression.Create("collection = @0", DbContext.RSRV_BLOCKS)).Select(i => i["name"].AsString));
        }

        /// <summary>
        /// Rows under keys the collation takes as one, at one height, in the order A, a, A (two rows under A), with a fold that
        /// stops after the second: the next fold, or the checkpoint, takes the third, and the commitment is the one the update
        /// without folds gives, which takes the key of every row in the same order.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void RowsUnderKeysTheCollationTakesAsOne_AaA_SplitByAFold_GiveTheSameCommitment(int budget)
        {
            System.Collections.Generic.List<string> Run()
            {
                CheckpointAccumulator.FoldBudget = (budget) * CheckpointAccumulator.RowUnit;
                var commitments = new System.Collections.Generic.List<string> { Checkpoint(Gate).Commitment };
                At(Gate + 1, () =>
                {
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xAaA", Balance = 10M });
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xaaa", Balance = 11M });
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xAaA", Balance = 12M });
                });
                for (var b = 2; b <= 11; b++) Start(Gate + b);
                commitments.Add(CheckpointCommitment.At(Gate + 10)!.Commitment);
                return commitments;
            }
            var folds = CheckpointAccumulator.FoldsForTests;
            var folded = Run();
            Assert.True(CheckpointAccumulator.FoldsForTests > folds);
            Fresh();
            CheckpointAccumulator.FoldForTests = false;
            try { Assert.Equal(Run(), folded); }
            finally { CheckpointAccumulator.FoldForTests = null; }
        }

        /// <summary>
        /// A block start's fold is held to its budget's work even for the block before (rows holding many token entries). Rows
        /// left behind (a backlog) do not hold back those written after them: each block start folds the block before first,
        /// then the backlog with what is left, so the light blocks between and after two large backlogs are all folded, and
        /// the checkpoint reads only what is left of the backlogs. The commitment is the one built whole.
        /// </summary>
        [Fact]
        public void ABlockStartsFold_IsHeldToItsBudget_AndABacklogDoesNotHoldBackTheRowsAfterIt()
        {
            Checkpoint(Gate);
            void Heavy(long height, int n) => At(height, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, n).Select(i => new AccountStateTrei
            {
                Key = $"xHv{height}_{i:D3}", Balance = 1M,
                TokenAccounts = Enumerable.Range(0, 100).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, height)).ToList(),
            }).ToList()));
            Heavy(Gate + 1, 200);
            var each = CheckpointAccumulator.WorkOf(DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI).FindOne(BsonExpression.Create("Key = @0", $"xHv{Gate + 1}_000")));
            Assert.True(each > 4);
            CheckpointAccumulator.FoldBudget = (int)(25 * each);                                 // 25 of these rows a fold

            var folded = CheckpointAccumulator.KeysFoldedForTests;
            Start(Gate + 2);
            Assert.Equal(25, CheckpointAccumulator.KeysFoldedForTests - folded);                // the block before: the budget, not its 200
            Assert.Equal(Gate + 1, CheckpointAccumulator.FoldedToForTests()!.Value.PartialHeight);

            bool Folded(long height) => CheckpointAccumulator.FoldedRunsForTests().Any(r => r.From <= height && height <= r.To);
            for (var b = 2; b <= 7; b++)
            {
                if (b == 4) Heavy(Gate + b, 200);                                               // a second backlog
                else At(Gate + b, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 10)
                    .Select(i => new AccountStateTrei { Key = $"xLt{b}_{i}", Balance = 1M }).ToList()));           // light rows
                Start(Gate + b + 1);
                if (b != 4) Assert.True(Folded(Gate + b), $"block {b}'s rows folded at the next start");
            }
            foreach (var b in new[] { 2, 3, 5, 6, 7 }) Assert.True(Folded(Gate + b), $"block {b}'s rows still folded");
            Assert.False(Folded(Gate + 1));
            Assert.False(Folded(Gate + 4));

            var read = CheckpointAccumulator.KeysReadForTests;
            Checkpoint(Gate + 10);
            Assert.InRange(CheckpointAccumulator.KeysReadForTests - read, 1, 400 - 25 + 20);   // what is left of the backlogs, once each
        }

        /// <summary>
        /// A fold reads, to choose its rows, about what its budget can fold, row by row, whatever the size of the rows before:
        /// large rows with a small one as every eighth are read a few beyond what is taken, not a part sized by the small row.
        /// </summary>
        [Fact]
        public void AFoldReadsAboutWhatItsBudgetFolds_WhateverTheSizeOfTheRowsBefore()
        {
            Checkpoint(Gate);
            At(Gate + 1, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 200).Select(i => new AccountStateTrei
            {
                Key = $"xMix{i:D3}", Balance = 1M,
                TokenAccounts = i % 8 == 7 ? new List<TokenAccount>()
                    : Enumerable.Range(0, 100).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate + 1)).ToList(),
            }).ToList()));
            var each = CheckpointAccumulator.WorkOf(DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI).FindOne(BsonExpression.Create("Key = @0", "xMix000")));
            CheckpointAccumulator.FoldBudget = (int)(20 * each);
            for (var b = 2; b <= 4; b++)
            {
                var (keys, chosen) = (CheckpointAccumulator.KeysFoldedForTests, CheckpointAccumulator.RowsChosenFromForTests);
                Start(Gate + b);
                var folded = CheckpointAccumulator.KeysFoldedForTests - keys;
                Assert.InRange(folded, 20, 24);                                                    // the budget's 20 large rows, and the small ones among them
                Assert.InRange(CheckpointAccumulator.RowsChosenFromForTests - chosen, folded, folded + 16);   // and the next row of each collection
            }
            Checkpoint(Gate + 10);
        }

        /// <summary>
        /// A delayed send settled after a block, live (this node's last block is that block) and on a replay (a rebuild at
        /// startup or a restore, whose last loaded block is another), between two folds and with the fold after it not run:
        /// the settled rows are stamped alike on both routes, so both checkpoints take the settled balances in, and the
        /// commitments are the same and the one built whole. The accounts are outside the bucket the checkpoint checks again.
        /// </summary>
        [Theory]
        [InlineData(-1L)]
        [InlineData(0L)]
        public async System.Threading.Tasks.Task ASettlementAfterABlock_IsStampedAlike_LiveAndOnAReplay(long replayLastBlock)
        {
            var bucket = (int)(((Gate + 10) / Globals.FinalityEpochBlocks) % CheckpointAccumulator.Buckets);
            string Outside(string stem) => Enumerable.Range(0, 100).Select(i => $"{stem}{i}")
                .First(k => CheckpointAccumulator.BucketOf(CheckpointAccumulator.ElementId("astate", k)) != bucket);
            var (sender, receiver) = (Outside("xRBXSettle"), Outside("xSettleTo"));
            var prior = Globals.LastBlock;
            async System.Threading.Tasks.Task<(string Commitment, decimal Balance)> Run(bool replay)
            {
                Checkpoint(Gate);
                At(Gate + 1, () => StateData.GetAccountStateTrei().InsertBulkSafe(new List<AccountStateTrei>
                {
                    new() { Key = sender, Balance = 0M, LockedBalance = 50M },
                    new() { Key = receiver, Balance = 1M, LockedBalance = 50M },
                }));
                Start(Gate + 2);             // folds the two rows
                var row = new ReserveTransactions
                {
                    Id = Guid.NewGuid(), Hash = "settle-1", FromAddress = sender, ToAddress = receiver, Amount = 50M, Height = Gate + 1,
                    TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending, ConfirmTimestamp = 1,
                };
                ReserveTransactions.GetReserveTransactionsDb()!.Insert(row);
                var block = new Block { Height = Gate + 2, Timestamp = 2, Transactions = new List<Transaction>() };
                Globals.LastBlock = replay ? new Block { Height = replayLastBlock } : block;
                try { Assert.True(await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { row }, block)); }
                finally { Globals.LastBlock = prior; }
                // No start of block Gate + 3 (its fold did not run), then the rest of the epoch.
                for (var b = 4; b <= 10; b++) Start(Gate + b);
                var stored = Checkpoint(Gate + 10);                                              // the one built whole
                return (stored.Commitment, StateData.GetSpecificAccountStateTrei(receiver)!.Balance);
            }
            var live = await Run(replay: false);
            Assert.Equal(51M, live.Balance);
            Fresh();
            var replayed = await Run(replay: true);
            Assert.Equal(live, replayed);
        }

        /// <summary>A block's start as its application makes it: with the block's height set for the writes (UpdateTreis).</summary>
        private static void Start(long height)
        {
            using (StateWriteContext.WritingAt(height)) CheckpointCommitment.OnBlockStart(new Block { Height = height });
        }

        /// <summary>
        /// A fold whose store fails its own check (LiteDB's ENSURE) drops the kept value, and the next checkpoint builds it whole,
        /// with the commitment the whole build gives; a fold that fails any other way leaves it, and the next block goes on.
        /// </summary>
        [Fact]
        public void AFoldWhoseStoreFailsItsOwnCheck_DropsTheKeptValue_AndTheCheckpointBuildsItWhole()
        {
            Checkpoint(Gate);
            At(Gate + 1, () => { var a = Account("xA001"); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); });
            var meta = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.MetaCollection);
            CheckpointAccumulator.FoldStepForTests = () => throw new IOException("a fold that fails another way");
            try { Start(Gate + 2); }
            finally { CheckpointAccumulator.FoldStepForTests = null; }
            Assert.NotNull(meta.FindById(1));                                                    // kept
            At(Gate + 2, () => { var a = Account("xA002"); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); });
            CheckpointAccumulator.FoldStepForTests = () => throw new Exception(StateData.LiteDbEnsurePrefix + "queue should be empty after wait() call");
            try { Start(Gate + 3); }
            finally { CheckpointAccumulator.FoldStepForTests = null; }
            Assert.Null(meta.FindById(1));                                                       // dropped
            var built = CheckpointAccumulator.BuiltWholeForTests;
            for (var b = 4; b <= 10; b++) Start(Gate + b);
            Checkpoint(Gate + 10);                                                               // the one built whole
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// A stop in which the account store loses its last block's writes (a commit returns while its pages are still queued)
        /// while the attestation store keeps the fold that hashed them. After the restart the value kept from before is not
        /// trusted: built whole at the node's start or at the next checkpoint, the node's next commitment is the one of the state
        /// it has, so it differs from its peers' and finality sees it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AStopThatLosesTheAccountsLastBlock_GivesTheCommitmentOfTheStateTheNodeHas(bool builtAtStart)
        {
            var prior = Globals.LastBlock;
            string Run(bool lose)
            {
                Checkpoint(Gate);
                AccountStateTrei? before = null;
                for (var b = 1; b <= 5; b++)
                {
                    var key = $"xA{b:D3}";
                    if (b == 5) before = Account(key);
                    At(Gate + b, () => { var a = Account(key); a.Balance += b; StateData.GetAccountStateTrei().UpdateSafe(a); });
                    Start(Gate + b + 1);                                                          // folds block Gate + b
                }
                if (lose) StateData.GetAccountStateTrei().Update(before!);                         // the lost commit: the row as it was, its old height
                DbContext.CloseDB();                                                                // the stop, and the start
                DbContext.Initialize();
                if (builtAtStart)
                {
                    Globals.LastBlock = new Block { Height = Gate + 6 };
                    StateTreiStatusService.SetSynced(Gate + 6);
                    var atStart = CheckpointAccumulator.BuiltAtStartForTests;
                    CheckpointAccumulator.BuildAtStart();
                    Assert.Equal(atStart + 1, CheckpointAccumulator.BuiltAtStartForTests);
                    var kept = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.MetaCollection).FindById(1);
                    Assert.NotNull(kept);                                                           // whole right after the start, not only tried
                    Assert.Equal((Gate + 6, false), (kept["Through"].AsInt64, kept["Updating"].AsBoolean));
                    Assert.Equal(CheckpointCommitment.Compute(Gate + 6, "").Rows, kept["Count"].AsInt64);
                }
                var whole = CheckpointAccumulator.BuiltWholeForTests;
                for (var b = 7; b <= 10; b++) Start(Gate + b);
                var commitment = Checkpoint(Gate + 10).Commitment;                                 // the one built whole from the state it has
                Assert.Equal(whole + (builtAtStart ? 0 : 1), CheckpointAccumulator.BuiltWholeForTests);    // built at the start, the checkpoint builds nothing
                return commitment;
            }
            try
            {
                var healthy = Run(lose: false);
                Fresh();
                Assert.NotEqual(healthy, Run(lose: true));
            }
            finally { Globals.LastBlock = prior; }
        }

        /// <summary>
        /// The same stop, with the drop of the kept value failing as the stores are opened: the value is built whole all the same,
        /// at the next checkpoint, and gives the commitment of the state the node has, the one a drop that worked gives.
        /// </summary>
        [Fact]
        public void AStopThatLosesTheAccountsLastBlock_WhenTheKeptValueCannotBeDropped_IsStillBuiltWhole()
        {
            string Run(bool dropFails)
            {
                Checkpoint(Gate);
                AccountStateTrei? before = null;
                for (var b = 1; b <= 5; b++)
                {
                    var key = $"xA{b:D3}";
                    if (b == 5) before = Account(key);
                    At(Gate + b, () => { var a = Account(key); a.Balance += b; StateData.GetAccountStateTrei().UpdateSafe(a); });
                    Start(Gate + b + 1);
                }
                StateData.GetAccountStateTrei().Update(before!);                                    // the lost commit
                var tried = 0;
                CheckpointAccumulator.DropKeptStepForTests = () => { tried++; if (dropFails) throw new IOException("the store refused the delete"); };
                try
                {
                    DbContext.CloseDB();
                    DbContext.Initialize();
                }
                finally { CheckpointAccumulator.DropKeptStepForTests = null; }
                Assert.True(tried > 0);
                var whole = CheckpointAccumulator.BuiltWholeForTests;
                for (var b = 7; b <= 10; b++) Start(Gate + b);
                var commitment = Checkpoint(Gate + 10).Commitment;
                Assert.Equal(whole + 1, CheckpointAccumulator.BuiltWholeForTests);
                return commitment;
            }
            var dropped = Run(dropFails: false);
            Fresh();
            Assert.Equal(dropped, Run(dropFails: true));
        }

        /// <summary>
        /// A ledger row with an id of 300 or 301 characters (the longest with a place in the folds' order, and the shortest
        /// without), written in blocks 3 and 8 of an epoch; blocks 8 to 10 taken back, the row put back as it was, stamped as
        /// it was or one above the tip (as a rollback that undoes blocks stamps what it puts back); blocks 8 to 10 applied
        /// again without it. The checkpoint reads the row either way and is the one built whole.
        /// </summary>
        [Theory]
        [InlineData(300, false)]
        [InlineData(300, true)]
        [InlineData(301, false)]
        [InlineData(301, true)]
        public void ARowPutBackAboveTheCheckpoint_IsReadByIt_WhateverItsIdsLength(int chars, bool stampedAboveTheTip)
        {
            var id = new string('z', chars);
            var ledger = DbContext.DB_SmartContractStateTrei.GetCollection(VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.CollectionName);
            void Write(decimal balance, long stamp) => At(stamp, () => ledger.Upsert(new BsonDocument { ["_id"] = id, ["ContractUid"] = "u", ["Address"] = "x", ["Balance"] = balance, ["LastModifiedHeight"] = stamp }));
            Write(1M, Gate - 40);
            Checkpoint(Gate);
            void Block(long h, decimal? balance) { Start(h); if (balance is { } b) Write(b, h); StateData.NoteStateAppliedThrough(h); }
            for (var h = Gate + 2; h <= Gate + 10; h++) Block(h, h == Gate + 3 ? 3M : h == Gate + 8 ? 8M : null);
            StateData.NoteStateAppliedThrough(Gate + 7);                                          // blocks 8 to 10 taken back
            Write(3M, stampedAboveTheTip ? Gate + 11 : Gate + 3);
            for (var h = Gate + 8; h <= Gate + 10; h++) Block(h, null);
            Checkpoint(Gate + 10);                                                               // the one built whole
        }

        /// <summary>
        /// A ledger row (an id of text, no key field), small or of 80,000 characters, written at block 2 of an epoch, then deleted
        /// and made again under its id in capitals at block 3: the element is taken under the row's own spelling, so the
        /// checkpoint and the next one are the ones built whole, with the shipped budget and with one of a single unit.
        /// </summary>
        [Theory]
        [InlineData(10, 24_576)]
        [InlineData(80_000, 24_576)]
        [InlineData(80_000, 1)]
        public void ARowWithATextIdMadeAgainInTheOtherCase_IsHashedUnderItsOwnSpelling(int text, int budget)
        {
            CheckpointAccumulator.FoldBudget = (budget) * CheckpointAccumulator.RowUnit;
            var ledger = DbContext.DB_SmartContractStateTrei.GetCollection(VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.CollectionName);
            BsonDocument Row(string id, decimal balance, long h) => new() { ["_id"] = id, ["ContractUid"] = "u", ["Fat"] = new string('f', text), ["Address"] = "x", ["Balance"] = balance, ["LastModifiedHeight"] = h };
            At(Gate - 40, () => ledger.Insert(Row("led-a", 1M, Gate - 40)));
            Checkpoint(Gate);
            Start(Gate + 2);
            At(Gate + 2, () => ledger.Update(Row("led-a", 2M, Gate + 2)));
            Start(Gate + 3);
            At(Gate + 3, () => { ledger.Delete("led-a"); ledger.Insert(Row("LED-A", 3M, Gate + 3)); });
            for (var b = 4; b <= 10; b++) Start(Gate + b);
            Checkpoint(Gate + 10);
            for (var b = 12; b <= 20; b++) Start(Gate + b);
            Checkpoint(Gate + 20);
        }

        /// <summary>
        /// A key whose element name is over 1,000 bytes (kept as a digest of its sort key): its bucket is taken from the name
        /// itself, before it is shortened (its text's SHA-256, as for any short name), so it does not hang on the platform's
        /// sort keys.
        /// </summary>
        [Fact]
        public void ALongNamesBucket_IsTakenFromTheNameItself()
        {
            var uid = new string('b', 1_013) + ":1";
            At(Gate - 40, () => SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "xA001", MinterAddress = "xA001" }));
            Checkpoint(Gate);
            var name = "scstate\u0001" + CheckpointCommitment.Canonical(uid);
            var element = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection).FindById(CheckpointAccumulator.ElementId("scstate", uid))!;
            Assert.Equal(CheckpointAccumulator.BucketOf(name), element["Bucket"].AsInt32);
            At(Gate + 1, () => { var c = SmartContractStateTrei.GetSCST().FindOne(x => x.SmartContractUID == uid); c.OwnerAddress = "xA002"; SmartContractStateTrei.GetSCST().UpdateSafe(c); });
            for (var b = 2; b <= 10; b++) Start(Gate + b);                                         // folded
            element = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection).FindById(CheckpointAccumulator.ElementId("scstate", uid))!;
            Assert.Equal(CheckpointAccumulator.BucketOf(name), element["Bucket"].AsInt32);
            Checkpoint(Gate + 10);
        }

        [Theory]
        [InlineData(true, 0)]
        [InlineData(false, 0)]
        [InlineData(true, 1)]
        [InlineData(false, 1)]
        [InlineData(true, 10)]
        [InlineData(false, 10)]
        public void ACheckpointAcrossTheStoredNameLimit_KeepsOneElementPerKey(bool sweep, int addShorterAt)
        {
            var prior = CheckpointAccumulator.SweepForTests;
            try
            {
                CheckpointAccumulator.SweepForTests = sweep;
                var prefix = new string('c', 988);
                var shorter = prefix + "\u00e9";
                var longer = prefix + "e\u0301";
                var same = DbContext.DB_SmartContractStateTrei.Collation.Compare(shorter, longer) == 0;
                Assert.Equal(1000, System.Text.Encoding.UTF8.GetByteCount(CheckpointAccumulator.ElementName("scstate", shorter)));
                Assert.Equal(1001, System.Text.Encoding.UTF8.GetByteCount(CheckpointAccumulator.ElementName("scstate", longer)));
                var contracts = SmartContractStateTrei.GetSCST();
                var changed = new SmartContractStateTrei { SmartContractUID = longer, OwnerAddress = "xA001", MinterAddress = "xA001" };
                void AddShorter() => Assert.NotNull(contracts.InsertSafe(new SmartContractStateTrei { SmartContractUID = shorter, OwnerAddress = "xA001", MinterAddress = "xA001" }));
                At(Gate - 40, () =>
                {
                    if (addShorterAt == 0) AddShorter();
                    Assert.NotNull(contracts.InsertSafe(changed));
                });
                Assert.Equal(same || addShorterAt != 0 ? 22 : 23, Checkpoint(Gate).Rows);
                var built = CheckpointAccumulator.BuiltWholeForTests;
                var folded = CheckpointAccumulator.KeysFoldedForTests;
                // Change the chosen spelling before a fold or in the checkpoint block itself.
                if (addShorterAt == 1) At(Gate + 1, AddShorter);
                for (var b = 2; b <= 10; b++) Start(Gate + b);
                if (addShorterAt == 1) Assert.True(CheckpointAccumulator.KeysFoldedForTests > folded);
                if (addShorterAt == 10) At(Gate + 10, AddShorter);
                if (addShorterAt == 0)
                    At(Gate + 10, () =>
                    {
                        changed.OwnerAddress = "xA002";
                        Assert.True(contracts.UpdateSafe(changed));
                    });
                Assert.Equal(same ? 22 : 23, Checkpoint(Gate + 10).Rows);
                Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
                var stored = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection)
                    .FindById(CheckpointAccumulator.ElementId("scstate", shorter));
                Assert.Equal(CheckpointAccumulator.BucketOf(CheckpointAccumulator.ElementName("scstate", shorter)), stored!["Bucket"].AsInt32);
            }
            finally { CheckpointAccumulator.SweepForTests = prior; }
        }

        [Fact]
        public void ContractNamesAcrossTheStoredNameLimit_ChangeFormOnlyAtTheFoldHeight()
        {
            Globals.CheckpointFoldHeight = Gate + 10;
            var prefix = new string('c', 988);
            var shorter = prefix + "\u00e9";
            var longer = prefix + "e\u0301";
            var same = DbContext.DB_SmartContractStateTrei.Collation.Compare(shorter, longer) == 0;
            At(Gate - 40, () =>
            {
                foreach (var uid in new[] { shorter, longer })
                    Assert.NotNull(SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "xA001", MinterAddress = "xA001" }));
            });
            Assert.Equal(23, Checkpoint(Gate).Rows);
            var name = CheckpointAccumulator.ElementName("scstate", shorter);
            Assert.NotNull(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection).FindById(name));
            for (var b = 2; b <= 10; b++) Start(Gate + b);
            Assert.Equal(same ? 22 : 23, Checkpoint(Gate + 10).Rows);
            Assert.Null(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection).FindById(name));
        }

        /// <summary>
        /// The names the set hash meets, in the spellings a store can hold: their sort keys under the attestation store's
        /// collation are equal exactly when the collation compares them as equal, so a long name's stored id (a digest of its
        /// sort key) is one for the spellings the store takes as one id when kept as they are, and two for others.
        /// </summary>
        [Fact]
        public void LongNames_AreOneStoredIdExactlyWhenTheCollationTakesThemAsOne()
        {
            var own = DbContext.DB_BtcAttest.Collation;
            var spellings = new[]
            {
                "ccc", "CCC", "cCc", "ccd",
                "\u00e9t\u00e9", "e\u0301te\u0301", "\u00c9T\u00c9", "ete",
                "\u65e5\u672c", "\u65e5\u5932",
                "\"q\\\"", "\"Q\\\"", "q", "\\\\",
                "Stra\u00dfe", "STRASSE", "a\u0001b", "ab",
            };
            byte[] SortKey(string x) => own.Culture.CompareInfo.GetSortKey(x, own.SortOptions).KeyData;
            foreach (var a in spellings)
                foreach (var b in spellings)
                {
                    var same = own.Compare(a, b) == 0;
                    Assert.True(same == SortKey(a).AsSpan().SequenceEqual(SortKey(b)), $"{a} and {b}: the sort keys disagree with the comparison");
                    var (longA, longB) = (new string('k', CheckpointAccumulator.LongestStoredName) + a, new string('k', CheckpointAccumulator.LongestStoredName) + b);
                    Assert.True(same == (CheckpointAccumulator.ElementId("scstate", longA) == CheckpointAccumulator.ElementId("scstate", longB)), $"{a} and {b}: one stored id is not the same as one name");
                }
        }

        /// <summary>
        /// A contract whose UID is in capitals, kept, then in one epoch the same UID in small letters: the first burnt and the
        /// second made, or the second made beside the first. The collation takes the two as one key, so they are one element
        /// whatever their length. Each checkpoint must agree with a whole build.
        /// </summary>
        [Theory]
        [InlineData(40, true)]
        [InlineData(990, true)]
        [InlineData(991, true)]
        [InlineData(1_021, true)]
        [InlineData(40, false)]
        [InlineData(990, false)]
        [InlineData(991, false)]
        [InlineData(1_021, false)]
        public void AKeyInTwoSpellings_IsOneElement_WhateverItsLength(int chars, bool burnFirst)
        {
            var (big, small) = (new string('C', chars), new string('c', chars));
            SmartContractStateTrei Contract(string uid) => new() { SmartContractUID = uid, OwnerAddress = "xA001", MinterAddress = "xA001" };
            At(Gate - 40, () => SmartContractStateTrei.GetSCST().InsertSafe(Contract(big)));
            Checkpoint(Gate);
            Start(Gate + 2);
            At(Gate + 2, () =>
            {
                if (burnFirst) SmartContractStateTrei.DeleteSmartContract(Contract(big));
                SmartContractStateTrei.GetSCST().InsertSafe(Contract(small));
            });
            for (var b = 3; b <= 10; b++) Start(Gate + b);
            Checkpoint(Gate + 10);                                                               // the one built whole
            At(Gate + 12, () => { var c = SmartContractStateTrei.GetSCST().FindOne(x => x.SmartContractUID == small); c.OwnerAddress = "xA002"; SmartContractStateTrei.GetSCST().UpdateSafe(c); });
            for (var b = 13; b <= 20; b++) Start(Gate + b);
            Checkpoint(Gate + 20);
        }

        /// <summary>
        /// A store whose folds' order index was made by an earlier build, from the expression for number ids, on a collection
        /// with text ids: when the stores are opened it is made again from this collection's own order, and a row with an id
        /// near the store's limit is then taken.
        /// </summary>
        [Fact]
        public void AFoldOrderIndexFromAnEarlierBuild_IsMadeAgainFromTheCollectionsOwnOrder()
        {
            string Expression() => DbContext.DB_BtcAttest.GetCollection("$indexes")
                .FindOne(BsonExpression.Create("collection = @0 AND name = @1", VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Totals, "FoldPlace"))["expression"].AsString;
            var totals = DbContext.DB_BtcAttest.GetCollection(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Totals);
            totals.DropIndex("FoldPlace");
            totals.EnsureIndex("FoldPlace", CheckpointAccumulator.FoldOrder);
            Assert.Equal(BsonExpression.Create(CheckpointAccumulator.FoldOrder).Source, Expression());
            DbContext.CloseDB();
            DbContext.Initialize();
            Assert.Equal(BsonExpression.Create(CheckpointAccumulator.FoldOrderOfText).Source, Expression());
            var uid = new string('c', 1_019) + ":1";
            At(Gate - 5, () => VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.AddSettledExit(uid, 5));
            Assert.NotNull(DbContext.DB_BtcAttest.GetCollection(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Totals).FindById(uid));
            Checkpoint(Gate);
        }

        /// <summary>
        /// Rows whose key is near the store's limit on a key (an index key must be under 1,023 bytes: the longest text a store
        /// takes as a key is 1,021 bytes), and keys 20 bytes shorter, at the edge of a place that is twenty digits and the id:
        /// a vault's total with a contract UID that long as its id, and a contract with that UID as its key. Each is written,
        /// folded over and written again, with a restart between or none, through its store's own writes; the contract is then
        /// deleted (totals have no delete). Every write is taken as without the set hash (the row reads back as written, the
        /// delete removes it), and every checkpoint is the one built whole, the last one brought along, not built whole.
        /// </summary>
        [Theory]
        [InlineData(1_021, true)]
        [InlineData(1_021, false)]
        [InlineData(1_002, true)]
        [InlineData(1_002, false)]
        [InlineData(1_001, false)]
        public void RowsWithKeysNearTheStoresLimit_AreWrittenAsWithoutTheSetHash_AndHashedAsTheWholeBuild(int bytes, bool restart)
        {
            var uid = new string('c', bytes - 2) + ":1";
            ILiteCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositTotalRow> Totals() => DbContext.DB_BtcAttest.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositTotalRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Totals);
            Checkpoint(Gate);
            At(Gate + 1, () =>
            {
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.AddSettledExit(uid, 5);
                SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "xA001", MinterAddress = "xA001" });
            });
            Assert.Equal(5, Totals().FindById(uid).SettledExitSats);
            Assert.Equal("xA001", SmartContractStateTrei.GetSCST().FindOne(x => x.SmartContractUID == uid).OwnerAddress);
            for (var b = 2; b <= 3; b++) Start(Gate + b);                                         // folded over
            At(Gate + 3, () =>
            {
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.AddSettledExit(uid, 2);
                var contract = SmartContractStateTrei.GetSCST().FindOne(x => x.SmartContractUID == uid);
                contract.OwnerAddress = "xA002";
                Assert.True(SmartContractStateTrei.GetSCST().UpdateSafe(contract));
            });
            Start(Gate + 4);
            Assert.Equal(7, Totals().FindById(uid).SettledExitSats);
            Assert.Equal("xA002", SmartContractStateTrei.GetSCST().FindOne(x => x.SmartContractUID == uid).OwnerAddress);
            if (restart) { DbContext.CloseDB(); DbContext.Initialize(); }
            Start(Gate + 5);
            Checkpoint(Gate + 10);
            At(Gate + 12, () =>
            {
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.AddSettledExit(uid, 1);
                SmartContractStateTrei.DeleteSmartContract(new SmartContractStateTrei { SmartContractUID = uid });
            });
            Assert.Equal(8, Totals().FindById(uid).SettledExitSats);
            Assert.Null(SmartContractStateTrei.GetSCST().FindOne(x => x.SmartContractUID == uid));
            for (var b = 13; b <= 19; b++) Start(Gate + b);
            var whole = CheckpointAccumulator.BuiltWholeForTests;
            Checkpoint(Gate + 20);
            Assert.Equal(whole, CheckpointAccumulator.BuiltWholeForTests);                         // brought along, not built whole
        }

        /// <summary>
        /// A large row the folds passed (Pending), then written again in the checkpoint's own block: the checkpoint takes its key in
        /// once, from the rows the folds left, not again from the Pending entry; without that write, from the entry. Its rows are
        /// read once either way: written again, the entry is dropped (the row is read when next met, and passed again if still
        /// large); taken in from the entry, the rows just read say it is still large, and it is kept.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ALargeRowPendingAndWrittenInTheCheckpointsOwnBlock_IsTakenInOnce(bool writtenAgain)
        {
            CheckpointAccumulator.LargeRowWork = 1 * CheckpointAccumulator.RowUnit;
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = "xLarge", Balance = 1M,
                TokenAccounts = Enumerable.Range(0, 10).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate - 40)).ToList(),
            }));
            Checkpoint(Gate);
            void Pay(long height) => At(height, () => { var a = Account("xLarge"); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); });
            for (var b = 1; b <= 8; b++) Start(Gate + b);
            Pay(Gate + 9);
            var passed = CheckpointAccumulator.RowsPassedForTests;
            StartWithNothingToSpare(Gate + 10);                                                  // passes it: Pending
            Assert.Equal(passed + 1, CheckpointAccumulator.RowsPassedForTests);
            if (writtenAgain) Pay(Gate + 10);                                                    // the checkpoint's own block
            var (taken, listed) = (CheckpointAccumulator.LaterTakenInForTests, CheckpointAccumulator.RowsListedForTests);
            Checkpoint(Gate + 10);                                                               // the one built whole
            Assert.Equal(writtenAgain ? 0 : 1, CheckpointAccumulator.LaterTakenInForTests - taken);
            Assert.Equal(writtenAgain ? 1 : 0, CheckpointAccumulator.RowsListedForTests - listed);
            Assert.Equal(writtenAgain ? 0 : 1, LaterEntries());
        }

        /// <summary>
        /// Pending large keys folded with spare budget: read in their order through the index, as many as the budget left can
        /// take, not all of them; those not yet folded in the epoch first, the longest waiting first among them. 150 accounts
        /// passed in one block, 150 in the next (no budget to spare in either), then an empty block folds some of the first
        /// 150; those written again then wait behind the first block's others. The checkpoint is the one built whole.
        /// </summary>
        [Fact]
        public void PendingLargeKeys_AreFoldedWithSpareBudget_InTheirOrder_ReadAsFarAsTheBudgetTakes()
        {
            CheckpointAccumulator.LargeRowWork = 1 * CheckpointAccumulator.RowUnit;
            string Key(int i) => $"xQueue{i:D3}";
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 300).Select(i => new AccountStateTrei
            {
                Key = Key(i), Balance = 1M,
                TokenAccounts = Enumerable.Range(0, 10).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate - 40)).ToList(),
            }).ToList()));
            Checkpoint(Gate);
            void Pay(long height, IEnumerable<int> which) => At(height, () =>
            {
                foreach (var i in which) { var a = Account(Key(i)); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); }
            });
            var later = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection);
            HashSet<string> InState(int state) => later.FindAll().Where(e => e["State"].AsInt32 == state).Select(e => e["Key"].AsString).ToHashSet();
            var first = Enumerable.Range(0, 150).Select(Key).ToHashSet();

            var pass = CheckpointAccumulator.WorkOf(DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI).FindOne(BsonExpression.Create("Key = @0", Key(0)))) / 8
                + CheckpointAccumulator.RowUnit;                                                   // what passing a large row met first costs
            CheckpointAccumulator.FoldBudget = (int)(150 * pass);                                  // each row passed costs that: nothing to spare
            Pay(Gate + 1, Enumerable.Range(0, 150));
            Start(Gate + 2);
            Pay(Gate + 2, Enumerable.Range(150, 150));
            Start(Gate + 3);
            Assert.Equal(300, InState(1).Count);                          // all Pending

            CheckpointAccumulator.FoldBudget = (60) * CheckpointAccumulator.RowUnit;
            var (chosen, folded) = (CheckpointAccumulator.RowsChosenFromForTests, CheckpointAccumulator.LaterFoldedForTests);
            Start(Gate + 4);                                              // an empty block: all of it to spare
            var foldedNow = InState(2);
            Assert.Equal(foldedNow.Count, CheckpointAccumulator.LaterFoldedForTests - folded);
            Assert.InRange(foldedNow.Count, 10, 60);
            Assert.Subset(first, foldedNow);                              // the longest waiting first
            Assert.InRange(CheckpointAccumulator.RowsChosenFromForTests - chosen, foldedNow.Count, 2 * (60 / 2 + 1));

            CheckpointAccumulator.FoldBudget = (foldedNow.Count) * CheckpointAccumulator.RowUnit;           // passed again, costing one each: nothing to spare
            At(Gate + 5, () =>
            {
                foreach (var k in foldedNow) { var a = Account(k); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); }
            });
            Start(Gate + 6);
            Assert.True(foldedNow.SetEquals(InState(3)));                 // Pending again
            CheckpointAccumulator.FoldBudget = (60) * CheckpointAccumulator.RowUnit;
            Start(Gate + 7);
            var foldedThen = InState(2);
            Assert.NotEmpty(foldedThen);
            Assert.Subset(first.Except(foldedNow).ToHashSet(), foldedThen);   // those not yet folded in the epoch first
            Assert.True(foldedNow.SetEquals(InState(3)));

            for (var b = 8; b <= 10; b++) Start(Gate + b);
            Checkpoint(Gate + 10);
        }

        private static int LaterEntries() => DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection).Count();

        /// <summary>
        /// A large account passed (an entry, Pending), then emptied of its tokens so that it is no longer large: the entry is
        /// dropped when it is met next, by a fold with budget to spare, or else by the checkpoint, so the entries stay as many as
        /// the large rows there are. Every checkpoint is the one built whole.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AnEntryWhoseRowIsNoLongerLarge_IsDropped_ByASpareFold_OrByTheCheckpoint(bool spareFold)
        {
            CheckpointAccumulator.LargeRowWork = 1 * CheckpointAccumulator.RowUnit;
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = "xShrinks", Balance = 1M,
                TokenAccounts = Enumerable.Range(0, 10).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate - 40)).ToList(),
            }));
            Checkpoint(Gate);
            At(Gate + 1, () => { var a = Account("xShrinks"); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); });
            StartWithNothingToSpare(Gate + 2);                                                   // passed: an entry
            Assert.Equal(1, LaterEntries());
            At(Gate + 2, () => { var a = Account("xShrinks"); a.TokenAccounts = new(); StateData.GetAccountStateTrei().UpdateSafe(a); });
            StartWithNothingToSpare(Gate + 3);                                                   // met, its entry Pending still
            Assert.Equal(1, LaterEntries());
            if (spareFold)
            {
                Start(Gate + 4);                                                                 // folded with budget to spare
                Assert.Equal(0, LaterEntries());
                Checkpoint(Gate + 10);
            }
            else
            {
                for (var b = 4; b <= 10; b++) StartWithoutFold(Gate + b);
                Assert.Equal(1, LaterEntries());
                Checkpoint(Gate + 10);                                                           // taken in there
            }
            Assert.Equal(0, LaterEntries());
        }

        /// <summary>
        /// A large account passed, then folded with budget to spare (its entry Folded), then emptied of its tokens in the
        /// checkpoint's own block: the checkpoint takes it in from the rows the folds left and drops the entry, so an entry
        /// does not outlive its row's being large. The checkpoint is the one built whole.
        /// </summary>
        [Fact]
        public void AFoldedEntryWhoseRowShrinksInTheCheckpointsOwnBlock_IsDropped()
        {
            CheckpointAccumulator.LargeRowWork = 1 * CheckpointAccumulator.RowUnit;
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = "xShrinksLate", Balance = 1M,
                TokenAccounts = Enumerable.Range(0, 10).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate - 40)).ToList(),
            }));
            Checkpoint(Gate);
            At(Gate + 1, () => { var a = Account("xShrinksLate"); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); });
            StartWithNothingToSpare(Gate + 2);                                                   // passed: Pending
            Start(Gate + 3);                                                                     // folded with budget to spare: Folded
            Assert.Equal(2, DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection).FindAll().Single()["State"].AsInt32);
            for (var b = 4; b <= 10; b++) Start(Gate + b);
            At(Gate + 10, () => { var a = Account("xShrinksLate"); a.TokenAccounts = new(); StateData.GetAccountStateTrei().UpdateSafe(a); });
            Checkpoint(Gate + 10);
            Assert.Equal(0, LaterEntries());
        }

        /// <summary>
        /// Three account rows whose keys the collation takes as one, written in one block: the fold reads their rows once for
        /// the key, not once for each row, and charges what it read; the checkpoint is the one built whole.
        /// </summary>
        [Fact]
        public void RowsTheCollationTakesAsOneKey_AreReadOnceByAFold()
        {
            Checkpoint(Gate);
            At(Gate + 1, () =>
            {
                foreach (var (key, balance) in new[] { ("xTriple", 1M), ("XTRIPLE", 2M), ("xTRIPLE", 3M) })
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, Balance = balance });
            });
            var (read, folded) = (CheckpointAccumulator.RowsFoldReadForTests, CheckpointAccumulator.KeysFoldedForTests);
            Start(Gate + 2);
            Assert.Equal(1, CheckpointAccumulator.KeysFoldedForTests - folded);
            Assert.Equal(3, CheckpointAccumulator.RowsFoldReadForTests - read);
            Checkpoint(Gate + 10);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ACheckpointReadsEveryPendingRowOfOneKeyInOneRefresh(bool rewritten)
        {
            CheckpointAccumulator.LargeRowWork = CheckpointAccumulator.RowUnit;
            Checkpoint(Gate);
            for (var b = 2; b <= 9; b++) Start(Gate + b);
            At(Gate + 9, () =>
            {
                foreach (var key in new[] { "xTriple", "XTRIPLE", "xTRIPLE" })
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
                    {
                        Key = key, Balance = 1M,
                        TokenAccounts = Enumerable.Range(0, 20).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate + 9)).ToList(),
                    });
            });
            var rows = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI)
                .Find(BsonExpression.Create("Key = @0", "xTriple")).ToList();
            Assert.Equal(3, rows.Count);
            CheckpointAccumulator.FoldBudget = (int)rows.Sum(r => CheckpointAccumulator.WorkOf(r) / 8 + CheckpointAccumulator.RowUnit);
            Start(Gate + 10);
            Assert.Equal(3, LaterEntries());
            if (rewritten)
                At(Gate + 10, () =>
                {
                    var changed = Account("xTriple");
                    changed.Balance++;
                    Assert.True(StateData.GetAccountStateTrei().UpdateSafe(changed));
                });
            var before = CheckpointAccumulator.LaterTakenInForTests;
            var built = CheckpointAccumulator.BuiltWholeForTests;
            Checkpoint(Gate + 10);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
            Assert.Equal(rewritten ? 0 : 1, CheckpointAccumulator.LaterTakenInForTests - before);
            Assert.Equal(rewritten ? 0 : 3, LaterEntries());
        }

        /// <summary>
        /// 200 accounts of 1,000 tokens each passed by the folds and left Pending (no fold after with budget to spare): the
        /// checkpoint takes their keys in one at a time, and what it holds at once stays about one key's rows, not all of them
        /// (they are over 300 MB as documents). The checkpoint is the one built whole, and every entry is kept, still large.
        /// </summary>
        [Fact]
        public void ACheckpointTakingInManyLargePendingKeys_HoldsOneKeysRowsAtATime()
        {
            const int accounts = 200;
            var tokens = Enumerable.Range(0, 1_000).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"Token number {t}", $"TK{t}", 5M, 2, Gate - 40)).ToList();
            AccountStateTrei Heavy(int i, decimal balance) => new AccountStateTrei { Key = $"xHeavy{i:D3}", Balance = balance, TokenAccounts = tokens };
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, accounts).Select(i => Heavy(i, 1M)).ToList()));
            Checkpoint(Gate);
            At(Gate + 1, () =>
            {
                foreach (var a in StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xHeavy")).ToList()) { a.Balance = 2M; StateData.GetAccountStateTrei().UpdateSafe(a); }
            });
            var passed = CheckpointAccumulator.RowsPassedForTests;
            CheckpointAccumulator.FoldBudget = accounts * (int)(CheckpointAccumulator.WorkOf(DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI).FindOne(BsonExpression.Create("Key = @0", "xHeavy000"))) / 8
                + CheckpointAccumulator.RowUnit);                                                // what passing them costs: nothing to spare
            Start(Gate + 2);                                                                     // passed, Pending
            Assert.Equal(accounts, CheckpointAccumulator.RowsPassedForTests - passed);
            for (var b = 3; b <= 10; b++) StartWithoutFold(Gate + b);
            var taken = CheckpointAccumulator.LaterTakenInForTests;
            var most = MostKeptDuring(() => Checkpoint(Gate + 10));
            Assert.Equal(accounts, CheckpointAccumulator.LaterTakenInForTests - taken);
            Assert.Equal(accounts, LaterEntries());
            Assert.InRange(most, 0, 64L * 1024 * 1024);
        }

        /// <summary>
        /// The contract store uses the same form of id for names of 1,000, 1,001 and 1,030 bytes.
        /// The bucket and commitment still use the original name.
        /// </summary>
        [Fact]
        public void ElementNamesOverAThousandBytes_AreKeptAsDigests_AndAllGoIntoTheStore()
        {
            var uids = new[] { 990, 991, 1_020 }.Select(n => new string('u', n - 2) + ":1").ToArray();
            At(Gate - 40, () => { foreach (var uid in uids) SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "xA001", MinterAddress = "xA001" }); });
            Checkpoint(Gate);
            var built = CheckpointAccumulator.BuiltWholeForTests;
            At(Gate + 1, () => { foreach (var uid in uids) { var c = SmartContractStateTrei.GetSCST().FindOne(x => x.SmartContractUID == uid); c.OwnerAddress = "xA002"; SmartContractStateTrei.GetSCST().UpdateSafe(c); } });
            for (var b = 2; b <= 10; b++) Start(Gate + b);
            Checkpoint(Gate + 10);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
            var names = uids.Select(uid => "scstate\u0001" + CheckpointCommitment.Canonical(uid)).ToArray();
            Assert.Equal(new[] { 1_000, 1_001, 1_030 }, names.Select(n => System.Text.Encoding.UTF8.GetByteCount(n)).ToArray());
            var elements = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection);
            foreach (var uid in uids)
            {
                var id = CheckpointAccumulator.ElementId("scstate", uid);
                Assert.Contains("\u0001#", id);
                var stored = elements.FindById(id);
                Assert.NotNull(stored);
                Assert.Equal(CheckpointAccumulator.BucketOf(CheckpointAccumulator.ElementName("scstate", uid)), stored!["Bucket"].AsInt32);
            }
        }

        /// <summary>
        /// Two accounts written twice in an epoch, one whose rows cost at most the line (FoldWhereMetWork) and one just over it:
        /// written again, the first is folded where it is met, the second passed by its mark, with an entry.
        /// </summary>
        [Fact]
        public void AKeyAtTheLine_IsFoldedWhereMet_AndOneJustOverIt_IsPassedByItsMark()
        {
            long WorkWith(int n) => CheckpointAccumulator.WorkOf(BsonMapper.Global.ToDocument(new AccountStateTrei { Key = "xW", Balance = 1M, TokenAccounts = Tokens(n) }));
            System.Collections.Generic.List<TokenAccount> Tokens(int n) => Enumerable.Range(0, n).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate - 40)).ToList();
            var eight = Enumerable.Range(0, 10_000).First(n => WorkWith(n) > CheckpointAccumulator.FoldWhereMetWork);
            var seven = eight - 1;
            At(Gate - 40, () =>
            {
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xSeven", Balance = 1M, TokenAccounts = Tokens(seven) });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xEight", Balance = 1M, TokenAccounts = Tokens(eight) });
            });
            Assert.InRange(CheckpointAccumulator.WorkOf(StateData.GetAccountStateTrei().Query().Where(x => x.Key == "xSeven").ToList().Select(a => BsonMapper.Global.ToDocument(a)).Single()),
                CheckpointAccumulator.FoldWhereMetWork - 8, CheckpointAccumulator.FoldWhereMetWork);
            Checkpoint(Gate);
            void Pay(long h) => At(h, () => { foreach (var k in new[] { "xSeven", "xEight" }) { var a = Account(k); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); } });
            Pay(Gate + 1);
            Start(Gate + 2);                                                                     // both folded, marked with their work
            Pay(Gate + 2);
            var passed = CheckpointAccumulator.RowsPassedForTests;
            var budget = CheckpointAccumulator.FoldBudget;                                       // for the first and the second's pass, not for both rows
            CheckpointAccumulator.FoldBudget = (int)CheckpointAccumulator.WorkOf(DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI).FindOne(BsonExpression.Create("Key = @0", "xSeven"))) + CheckpointAccumulator.RowUnit;
            Start(Gate + 3);
            CheckpointAccumulator.FoldBudget = budget;
            Assert.Equal(1, CheckpointAccumulator.RowsPassedForTests - passed);
            Assert.Equal(new[] { "xEight" }, DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection).FindAll().Select(e => e["Key"].AsString).ToArray());
            for (var b = 4; b <= 10; b++) Start(Gate + b);
            Checkpoint(Gate + 10);
        }

        /// <summary>
        /// A large account passed and then folded with budget to spare, not written again: the checkpoint keeps its entry, Idle
        /// (its row was large when folded and has not changed since), so the next epoch passes it without reading it whole.
        /// </summary>
        [Fact]
        public void AFoldedEntryWhoseRowIsUnchanged_IsKeptByTheCheckpoint()
        {
            CheckpointAccumulator.LargeRowWork = 1 * CheckpointAccumulator.RowUnit;
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = "xStays", Balance = 1M,
                TokenAccounts = Enumerable.Range(0, 10).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate - 40)).ToList(),
            }));
            Checkpoint(Gate);
            At(Gate + 1, () => { var a = Account("xStays"); a.Balance += 1M; StateData.GetAccountStateTrei().UpdateSafe(a); });
            StartWithNothingToSpare(Gate + 2);                                                   // passed: Pending
            Start(Gate + 3);                                                                     // folded with budget to spare: Folded
            var later = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection);
            Assert.Equal(2, later.FindAll().Single()["State"].AsInt32);
            for (var b = 4; b <= 10; b++) Start(Gate + b);
            Checkpoint(Gate + 10);
            Assert.Equal(0, later.FindAll().Single()["State"].AsInt32);                          // kept, Idle
        }

        /// <summary>
        /// A large contract passed, its entry left Idle by the checkpoint, then the contract burnt in the next epoch with no
        /// fold meeting a row of it: the checkpoint drops the entry with the removal note, so no entry outlives its row. Every
        /// checkpoint is the one built whole.
        /// </summary>
        [Fact]
        public void AnIdleEntryOfABurntContract_IsDroppedWithItsRemovalNote()
        {
            CheckpointAccumulator.LargeRowWork = 0;                                              // every row is large
            At(Gate - 40, () => SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = "uid-burnt", OwnerAddress = "xA001", MinterAddress = "xA001" }));
            Checkpoint(Gate);
            At(Gate + 1, () => { var c = SmartContractStateTrei.GetSCST().FindOne(x => x.SmartContractUID == "uid-burnt"); c.OwnerAddress = "xA002"; SmartContractStateTrei.GetSCST().UpdateSafe(c); });
            Start(Gate + 2);
            Assert.True(LaterEntries() >= 1);
            Checkpoint(Gate + 10);                                                               // Idle now
            var idle = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection).FindAll().Where(e => e["Key"].AsString == "uid-burnt").ToList();
            Assert.Single(idle);
            Assert.Equal(0, idle[0]["State"].AsInt32);
            At(Gate + 12, () => SmartContractStateTrei.DeleteSmartContract(new SmartContractStateTrei { SmartContractUID = "uid-burnt" }));
            for (var b = 13; b <= 19; b++) Start(Gate + b);
            Checkpoint(Gate + 20);
            Assert.DoesNotContain(DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.LaterCollection).FindAll(), e => e["Key"].AsString == "uid-burnt");
        }

        /// <summary>
        /// Folds that make two entries for the taking back for a unit of work (a large key folded with budget to spare writes its
        /// element and its later entry), in every block of several epochs: the next epoch's folds delete an earlier epoch's
        /// entries at twice the budget a fold, so they keep up, and what is left of them never grows past one epoch's.
        /// </summary>
        [Fact]
        public void TakingBackEntriesOfFoldsThatFoldLargeKeysWithSpareBudget_DoNotPileUp()
        {
            CheckpointAccumulator.LargeRowWork = 0;                                              // every row is large: passed, then folded with budget to spare
            CheckpointAccumulator.FoldBudget = (100) * CheckpointAccumulator.RowUnit;
            var undo = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.UndoCollection);
            Checkpoint(Gate);
            var most = 0;
            for (var epoch = 0; epoch < 5; epoch++)
            {
                var deleted = CheckpointAccumulator.StaleEntriesDeletedForTests;
                for (var b = 1; b <= 9; b++)
                {
                    var height = Gate + 10 * epoch + b;
                    Start(height);
                    At(height, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 50).Select(i => new AccountStateTrei { Key = $"xTwo{height}_{i:D2}", Balance = 1M }).ToList()));
                }
                Checkpoint(Gate + 10 * (epoch + 1));
                if (epoch == 0) Assert.True((most = undo.Count()) >= 8 * 50, $"{most} entries for an epoch's folds");   // one epoch's entries
                else
                {
                    Assert.True(CheckpointAccumulator.StaleEntriesDeletedForTests > deleted, "the folds deleted none of the epoch before's entries");
                    Assert.InRange(undo.Count(), 1, most + 2 * CheckpointAccumulator.FoldBudget / CheckpointAccumulator.RowUnit);
                }
            }
        }

        /// <summary>A block's start whose fold has a budget of one unit: it takes one row, and passes it if it is large.</summary>
        private static void StartWithNothingToSpare(long height)
        {
            var budget = CheckpointAccumulator.FoldBudget;
            CheckpointAccumulator.FoldBudget = 1;
            try { Start(height); }
            finally { CheckpointAccumulator.FoldBudget = budget; }
        }

        /// <summary>The start of a block whose fold does not run (as when its record was dropped): what it would fold is left behind.</summary>
        private static void StartWithoutFold(long height)
        {
            CheckpointAccumulator.FoldForTests = false;
            try { Start(height); }
            finally { CheckpointAccumulator.FoldForTests = null; }
        }

        /// <summary>A store of its own, with the rows the constructor writes.</summary>
        private void Fresh()
        {
            DbContext.CloseDB();
            Globals.CustomPath = Path.Combine(_tempRoot, $"again_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(Globals.CustomPath);
            DbContext.Initialize();
            At(Gate - 50, () =>
            {
                for (var i = 0; i < 20; i++)
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = $"xA{i:D3}", Balance = 1M + i, Nonce = i });
                SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = "uid-1", OwnerAddress = "xA001", MinterAddress = "xA001" });
            });
        }

        /// <summary>
        /// A random history of blocks from Gate to Gate + 60 (see the test above). With <paramref name="variants"/> some blocks
        /// also add two accounts whose keys differ only in case, among 17 to 30 writes: then no state is restored and no
        /// checkpoint is compared with the whole build, which takes such keys apart where the update takes them as one.
        /// </summary>
        private static System.Collections.Generic.List<string> History(int seed, bool fold, bool variants = false)
        {
            var random = new Random(seed);
            var commitments = new System.Collections.Generic.List<string>();
            var accounts = Enumerable.Range(0, 20).Select(i => $"xA{i:D3}").ToList();
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 300).Select(i => new AccountStateTrei { Key = $"xH{i:D4}", Balance = 1M }).ToList()));
            accounts.AddRange(Enumerable.Range(0, 300).Select(i => $"xH{i:D4}"));
            // Accounts that hold tokens, large for the folds here (LargeRowWork), written again in many blocks: the folds pass them.
            CheckpointAccumulator.LargeRowWork = 1 * CheckpointAccumulator.RowUnit;
            var large = Enumerable.Range(0, 8).Select(i => $"xL{i:D2}").ToList();
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(large.Select(k => new AccountStateTrei
            {
                Key = k, Balance = 1M,
                TokenAccounts = Enumerable.Range(0, 10).Select(t => TokenAccount.CreateTokenAccount($"uid-{t}", $"T{t}", $"T{t}", 1M, 0, Gate - 40)).ToList(),
            }).ToList()));
            var contracts = new System.Collections.Generic.List<string> { "uid-1" };
            Checkpoint(Gate);
            commitments.Add(CheckpointCommitment.At(Gate)!.Commitment);
            var trei = StateData.GetAccountStateTrei();

            // Each block's account writes, by row id, as the rows were before it (null: added by the block): what a rollback
            // puts back. Keys that differ only in case are found by id, never by key.
            var before = new System.Collections.Generic.Dictionary<long, System.Collections.Generic.List<(long Id, string Key, AccountStateTrei? Row)>>();
            var withContracts = new System.Collections.Generic.HashSet<long>();
            void PutBack(System.Collections.Generic.List<(long Id, string Key, AccountStateTrei? Row)> writes, bool asTheyWere)
            {
                for (var w = writes.Count - 1; w >= 0; w--)
                {
                    var (id, key, row) = writes[w];
                    var now = trei.FindById(id);
                    if (now == null) continue;
                    if (asTheyWere)
                    {
                        if (row == null) { trei.Delete(id); accounts.Remove(key); continue; }
                        (now.Balance, now.Nonce, now.LastModifiedHeight) = (row.Balance, row.Nonce, row.LastModifiedHeight);
                        trei.Update(now);
                        continue;
                    }
                    if (row == null) (now.Balance, now.Nonce) = (0M, 0);
                    else (now.Balance, now.Nonce) = (row.Balance, row.Nonce);
                    trei.UpdateSafe(now);
                }
            }
            var next = 0;
            var paired = new System.Collections.Generic.List<string>();
            long h = Gate + 1;
            // LiteDB can store a write and then throw (its log checkpoint after the commit), and the Safe writers swallow that: an
            // inserted row then has no id for the rollback below to find, and stays. A node counts such a write as an incomplete
            // apply; so does this, rather than compare a state the history did not mean.
            using var lost = new DbExtensions.FailureScope(DbContext.RSRV_ASTATE_TREI, DbContext.RSRV_SCSTATE_TREI);
            while (h <= Gate + 60)
            {
                if (lost.Count > 0) throw new IOException($"the store failed {lost.Count} of this history's own writes before block {h}: no result");
                if (random.Next(12) == 0) { DbContext.CloseDB(); DbContext.Initialize(); trei = StateData.GetAccountStateTrei(); } // a restart
                if (random.Next(40) == 0)                                                               // a restore of this state
                {
                    StateData.NoteStateAppliedThrough(-1);
                    VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.WipeAll();
                    StateData.NoteStateAppliedThrough(h - 1);
                }
                var failFold = random.Next(15) == 0;
                if (failFold)
                {
                    var step = 0;
                    var at = random.Next(1, 40);
                    CheckpointAccumulator.FoldStepForTests = () => { if (++step == at) throw new IOException("stopped in a fold"); };
                }
                // Now and then a block start whose fold does not run (not one after a checkpoint): what it would fold is left
                // behind, and the next folds take the blocks after it first.
                var skipStart = !CheckpointCommitment.IsCheckpoint(h - 1) && random.Next(8) == 0;
                try { if (!skipStart) Start(h); }
                finally { CheckpointAccumulator.FoldStepForTests = null; }
                var checkpoint = h - 1;
                if (CheckpointCommitment.IsCheckpoint(checkpoint))
                {
                    var row = CheckpointCommitment.At(checkpoint)!;
                    Assert.Equal(CheckpointCommitment.Compute(checkpoint, row.Previous).Commitment, row.Commitment);
                    commitments.Add(row.Commitment);
                }

                // A rollback of a few blocks inside this epoch, of blocks with no contract written: below the block folded to.
                var epochStart = checkpoint - checkpoint % 10;
                if (!CheckpointCommitment.IsCheckpoint(checkpoint) && random.Next(6) == 0)
                {
                    var back = random.Next(1, 4);
                    var target = Math.Max(epochStart, checkpoint - back);
                    for (var b = checkpoint; b > target; b--) if (withContracts.Contains(b)) target = b;
                    if (target < checkpoint)
                    {
                        // A fast rollback puts the rows back stamped above the tip; a replay puts them back as they were, with
                        // the write heights they had.
                        var asTheyWere = random.Next(2) == 0;
                        StateData.NoteStateAppliedThrough(checkpoint);
                        StateData.NoteStateAppliedThrough(target);                 // taken back, before its rows are
                        At(checkpoint + 1, () =>
                        {
                            for (var b = checkpoint; b > target; b--)
                                if (before.Remove(b, out var writes)) PutBack(writes, asTheyWere);
                        });
                        StateData.NoteStateAppliedThrough(target);
                        h = target + 1;
                        continue;
                    }
                }

                var height = h;
                var log = before[height] = new System.Collections.Generic.List<(long, string, AccountStateTrei?)>();
                var pair = variants && random.Next(3) == 0;
                // Now and then a later block writes a key of an earlier pair under a third spelling.
                var third = variants && !pair && paired.Count > 0 && random.Next(3) == 0 ? paired[random.Next(paired.Count)] : null;
                At(height, () =>
                {
                    if (third != null)
                    {
                        var key = char.ToUpperInvariant(third[0]) + third[1..];
                        var added = new AccountStateTrei { Key = key, Balance = random.Next(1, 50) };
                        trei.InsertSafe(added);
                        log.Add((added.Id, key, null));
                    }
                    // Now and then one height with many rows, folded over several blocks.
                    var writes = pair ? random.Next(17, 31) : random.Next(10) == 0 ? random.Next(60, 120) : random.Next(0, 25);
                    var (posA, posB) = (random.Next(writes), random.Next(writes));
                    var posC = random.Next(2) == 0 ? random.Next(writes) : -1;         // now and then a second row under the first spelling
                    // One key, written in its two spellings at the two positions (the same position: both there).
                    var lower = pair ? $"xvar{seed}_{next++:D5}" : "";
                    if (pair) paired.Add(lower);
                    for (var w = 0; w < writes; w++)
                    {
                        if (pair && w == posC)
                        {
                            var again = new AccountStateTrei { Key = lower, Balance = random.Next(1, 50) };
                            trei.InsertSafe(again);
                            log.Add((again.Id, lower, null));
                        }
                        if (pair && (w == posA || w == posB))
                        {
                            // Two keys the collation takes as one, in this block among many rows.
                            foreach (var key in w == posA && w == posB ? new[] { lower, lower.ToUpperInvariant() } : new[] { w == posA ? lower : lower.ToUpperInvariant() })
                            {
                                var added = new AccountStateTrei { Key = key, Balance = random.Next(1, 50) };
                                trei.InsertSafe(added);
                                log.Add((added.Id, key, null));
                            }
                        }
                        if (w == 0 && random.Next(2) == 0)
                            foreach (var key in Enumerable.Range(0, random.Next(1, 5)).Select(_ => large[random.Next(large.Count)]).Distinct().ToList())
                            {
                                var a = Account(key);
                                log.Add((a.Id, key, new AccountStateTrei { Balance = a.Balance, Nonce = a.Nonce, LastModifiedHeight = a.LastModifiedHeight }));
                                (a.Balance, a.Nonce) = (a.Balance + random.Next(1, 9), a.Nonce + 1);
                                trei.UpdateSafe(a);
                            }
                        var kind = random.Next(10);
                        if (kind < 6)
                        {
                            var key = accounts[random.Next(accounts.Count)];
                            var a = Account(key);
                            log.Add((a.Id, key, new AccountStateTrei { Balance = a.Balance, Nonce = a.Nonce, LastModifiedHeight = a.LastModifiedHeight }));
                            if (kind == 5) (a.Balance, a.Nonce) = (0M, 0); else { a.Balance += random.Next(1, 100); a.Nonce++; }
                            trei.UpdateSafe(a);
                        }
                        else if (kind < 8)
                        {
                            var key = $"xNew{seed}_{next++:D5}";
                            var added = new AccountStateTrei { Key = key, Balance = random.Next(1, 50) };
                            trei.InsertSafe(added);
                            accounts.Add(key);
                            log.Add((added.Id, key, null));
                        }
                        else if (kind == 8 && random.Next(3) == 0)
                        {
                            withContracts.Add(height);
                            if (random.Next(3) == 0 && contracts.Count > 0)
                            {
                                var uid = contracts[random.Next(contracts.Count)];
                                SmartContractStateTrei.DeleteSmartContract(new SmartContractStateTrei { SmartContractUID = uid });
                                contracts.Remove(uid);
                            }
                            else
                            {
                                var uid = random.Next(2) == 0 && contracts.Count > 0 ? contracts[random.Next(contracts.Count)] : $"uid-{seed}-{next++}";
                                SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = accounts[random.Next(accounts.Count)], MinterAddress = "xA001" });
                                if (!contracts.Contains(uid)) contracts.Add(uid);
                            }
                        }
                    }
                });
                StateData.NoteStateAppliedThrough(height);

                // This block taken back before the next one starts: to the block the fold stands at, so its record is kept,
                // and used once the block is applied again.
                if (!withContracts.Contains(height) && random.Next(8) == 0)
                {
                    var asTheyWere = random.Next(2) == 0;
                    StateData.NoteStateAppliedThrough(height - 1);
                    At(height + 1, () => { if (before.Remove(height, out var writes)) PutBack(writes, asTheyWere); });
                    continue;
                }
                h++;
            }
            return commitments;
        }

        /// <summary>
        /// An update reads each key written since the checkpoint before with one query text for every key, the key passed as a
        /// parameter: the store compiles no query of its own for each key, which took most of an update's time and stayed in
        /// its memory for good.
        /// </summary>
        [Fact]
        public void AnUpdateOverManyKeys_CompilesNoQueryOfItsOwnForEachKey()
        {
            const int keys = 3_000;
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, keys)
                .Select(i => new AccountStateTrei { Key = $"xEach{i:D5}", Balance = 1M }).ToList()));
            Checkpoint(Gate);
            At(Gate + 3, () =>
            {
                var rows = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xEach")).ToList();
                foreach (var a in rows) a.Balance = 2M;
                StateData.GetAccountStateTrei().UpdateSafe(rows);
            });

            var (before, rows) = (CheckpointAccumulator.KeysReadForTests, CheckpointAccumulator.RowsVisitedForTests);
            Checkpoint(Gate + 10);
            Assert.InRange(CheckpointAccumulator.KeysReadForTests - before, keys, keys + 50);
            Assert.InRange(CheckpointAccumulator.RowsVisitedForTests - rows, keys, keys + 50);   // each key's rows read by its own query
            Assert.Equal(0, CompiledQueriesNaming("xEach"));

            // And a fold's reads, a block's keys.
            At(Gate + 11, () => { foreach (var a in StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xEach01")).ToList()) { a.Balance = 3M; StateData.GetAccountStateTrei().UpdateSafe(a); } });
            var folded = CheckpointAccumulator.KeysFoldedForTests;
            Start(Gate + 12);
            Assert.Equal(1_000, CheckpointAccumulator.KeysFoldedForTests - folded);
            Assert.Equal(0, CompiledQueriesNaming("xEach"));
        }

        /// <summary>The query texts the store has compiled and keeps (LiteDB's cache of compiled expressions) that name <paramref name="text"/>.</summary>
        private static int CompiledQueriesNaming(string text)
        {
            var cache = typeof(BsonExpression).GetField("_cacheScalar", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)?.GetValue(null) as System.Collections.IDictionary;
            Assert.True(cache != null, "LiteDB's cache of compiled expressions is no longer where this test reads it");
            return cache!.Keys.Cast<object>().Count(k => k.ToString()!.Contains(text, StringComparison.Ordinal));
        }

        /// <summary>
        /// An update over many keys reads them together, none on its own in its turn, and reads at most a bounded number of rows
        /// and kept elements for each key written, whether the accounts beside them are few (one pass) or many (a seek each):
        /// its work grows with the keys written, not with the state. Only keys the collation takes as one are read on their own.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(20_000)]
        public void AnUpdateReadsTheKeysWrittenTogether_AndAtMostABoundedNumberOfItemsForEach(int others)
        {
            const int keys = 3_000;
            At(Gate - 40, () =>
            {
                StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, keys).Select(i => new AccountStateTrei { Key = $"xTogether{i:D5}", Balance = 1M }).ToList());
                StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, others).Select(i => new AccountStateTrei { Key = $"xBeside{i:D5}", Balance = 1M }).ToList());
            });
            Checkpoint(Gate);
            At(Gate + 3, () =>
            {
                var rows = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xTogether")).ToList();
                foreach (var a in rows) a.Balance = 2M;
                StateData.GetAccountStateTrei().UpdateSafe(rows);
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xAlike", Balance = 1M });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "XALIKE", Balance = 2M });
            });

            var (alone, rows0, elements0, read0) = (CheckpointAccumulator.KeysReadAloneForTests, CheckpointAccumulator.RowsVisitedForTests, CheckpointAccumulator.ElementsVisitedForTests, CheckpointAccumulator.KeysReadForTests);
            Start(Gate + 11);
            Assert.NotNull(CheckpointCommitment.At(Gate + 10));
            Assert.Equal(1, CheckpointAccumulator.KeysReadAloneForTests - alone);      // both spellings in one read
            Assert.InRange(CheckpointAccumulator.KeysReadForTests - read0, keys + 1, keys + 1 + 50);
            var items = CheckpointAccumulator.RowsVisitedForTests - rows0 + CheckpointAccumulator.ElementsVisitedForTests - elements0;
            Assert.InRange(items, keys, 2L * CheckpointAccumulator.ScansPerSeek * (keys + 2));
        }

        /// <summary>
        /// An update writes the kept elements in transactions of WritesPerCommit. One that fails part way keeps the batches it
        /// committed and none of the one it had open, leaves no transaction open and the value marked as updating: the next
        /// try, after the store is opened again, builds it whole, and it is the one built from the state. So whether the update
        /// reads its keys in one pass (few accounts beside the ones written) or by a seek each (many), as it chooses itself,
        /// and writes them in bulk.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(20_000)]
        public void AnUpdateThatFailsPartWay_LeavesNoTransactionOpen_AndTheNextTryBuildsTheValueWhole(int others)
        {
            const int keys = CheckpointAccumulator.WritesPerCommit + 500;
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, keys)
                .Select(i => new AccountStateTrei { Key = $"xPart{i:D5}", Balance = 1M }).ToList()));
            if (others > 0)
                At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, others)
                    .Select(i => new AccountStateTrei { Key = $"xOther{i:D5}", Balance = 1M }).ToList()));
            Checkpoint(Gate);
            System.Collections.Generic.Dictionary<string, byte[]> Kept() => DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection)
                .FindAll().Where(e => e["Key"].AsString.StartsWith("xPart")).ToDictionary(e => e["_id"].AsString, e => e["Hash"].AsBinary);
            var keptAtGate = Kept();
            At(Gate + 3, () =>
            {
                // Every tenth emptied: its element is deleted as its key is read, a write made at once, not held for the batch.
                var rows = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xPart")).ToList();
                foreach (var (a, i) in rows.Select((a, i) => (a, i))) a.Balance = i % 10 == 0 ? 0M : 3M;
                StateData.GetAccountStateTrei().UpdateSafe(rows);
            });

            var read = 0;
            var (sweeps, alone) = (CheckpointAccumulator.SweepsForTests, CheckpointAccumulator.KeysReadAloneForTests);
            CheckpointAccumulator.KeyReadStepForTests = () => { if (++read == CheckpointAccumulator.WritesPerCommit + 100) throw new InvalidOperationException("stopped"); };
            try { Assert.Throws<InvalidOperationException>(() => Start(Gate + 11)); }
            finally { CheckpointAccumulator.KeyReadStepForTests = null; }
            Assert.Null(CheckpointCommitment.At(Gate + 10));
            Assert.Equal(alone, CheckpointAccumulator.KeysReadAloneForTests);     // all read together, written in bulk
            Assert.Equal(others == 0, CheckpointAccumulator.SweepsForTests > sweeps); // the pass for few others, the seeks for many
            var now = Kept();
            var written = keptAtGate.Count(e => !now.TryGetValue(e.Key, out var hash) || !hash.AsSpan().SequenceEqual(e.Value));
            Assert.Equal(CheckpointAccumulator.WritesPerCommit, written);   // the first batch; the open one's writes are gone
            Assert.True(keptAtGate.Count - now.Count < CheckpointAccumulator.WritesPerCommit / 10 + 50);    // its deletes taken back too

            var db = DbContext.DB_BtcAttest;
            Assert.True(db.BeginTrans());                                   // none was left open on this thread
            db.Rollback();
            Assert.True(db.GetCollection(CheckpointAccumulator.MetaCollection).FindById(1)["Updating"].AsBoolean);

            DbContext.CloseDB();                                            // a restart
            DbContext.Initialize();
            var built = CheckpointAccumulator.BuiltWholeForTests;
            Checkpoint(Gate + 10);
            Assert.Equal(built + 1, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>The work of a checkpoint is the rows written since the one before and one bucket of the kept ones, not every row.</summary>
        [Fact]
        public void ACheckpointsWork_IsTheRowsWrittenSince_NotEveryRowThereIs()
        {
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, 5_000)
                .Select(i => new AccountStateTrei { Key = $"xBulk{i:D5}", Balance = 1M }).ToList()));
            Checkpoint(Gate);
            At(Gate + 4, () => { var a = Account("xA003"); a.Nonce = 50; StateData.GetAccountStateTrei().UpdateSafe(a); });

            var before = CheckpointAccumulator.KeysReadForTests;
            Checkpoint(Gate + 10);
            var read = CheckpointAccumulator.KeysReadForTests - before;
            Assert.InRange(read, 1, 1 + 50);                                // the one written, and its bucket's share of 5,021 keys
        }
    }
}
