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
        private readonly long _priorApplied = StateData.StateAppliedThrough;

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
            At(Gate - 50, () =>
            {
                for (var i = 0; i < 20; i++)
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = $"xA{i:D3}", Balance = 1M + i, Nonce = i });
                SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = "uid-1", OwnerAddress = "xA001", MinterAddress = "xA001" });
            });
        }

        public void Dispose()
        {
            StateWriteContext.Clear();
            StateData.NoteStateAppliedThrough(_priorApplied);
            try { DbContext.CloseDB(); } catch { }
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height, Globals.CommitmentAccumulatorHeight) = _prior;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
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
            CheckpointCommitment.OnBlockStart(new Block { Height = checkpoint + 1 });
            var row = CheckpointCommitment.At(checkpoint)!;
            Assert.Equal(CheckpointCommitment.Compute(checkpoint, row.Previous).Commitment, row.Commitment);
            return row;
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
            var value = CheckpointAccumulator.FromScratch();
            Write(Gate - 10, new string('a', chars));
            Assert.Equal(value, CheckpointAccumulator.FromScratch());       // and the store's own page cache is as large as it gets

            Assert.InRange(MostKeptDuring(() => Assert.Equal(value, CheckpointAccumulator.FromScratch())), 0, half);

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
        /// set hash and in the one below it: each reads the votes from its own floor, and leaves nothing in memory for it.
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
                var floor = Finality.LiveVoteFloor(checkpoint);
                floors.Add(floor);
                Assert.Equal(21 + 1 + (200 - floor), CheckpointCommitment.Compute(checkpoint, "").Rows);
            });
            Assert.Equal(63, floors.Count);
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
            var value = CheckpointAccumulator.FromScratch();                // and the store's own page cache is as large as it gets
            Assert.Equal(accounts + 21, value.Count);

            Assert.InRange(MostKeptDuring(() => Assert.Equal(value, CheckpointAccumulator.FromScratch())), 0, 20_000_000);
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
        /// The index takes keys that differ only in case as one and may give them in any order. Each is still an element of its
        /// own, with every row under exactly that key, and the value is the one a scan of the rows in store order gave.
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

            var (digest, count) = CheckpointAccumulator.FromScratch();

            Assert.Equal(21 + 5, count);
            Assert.Equal("d5fb88f72d5ee52afbc1ac31495f1de354daaa2f8d0f83b707693a2d100d12bd", digest);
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
                CheckpointCommitment.OnBlockStart(new Block { Height = earlier + 1 });
                Assert.NotEqual(CheckpointCommitment.Compute(earlier, CheckpointCommitment.At(earlier)!.Previous).Commitment, CheckpointCommitment.At(earlier)!.Commitment);
            }
            CheckpointCommitment.OnBlockStart(new Block { Height = dueAt + 1 });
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
