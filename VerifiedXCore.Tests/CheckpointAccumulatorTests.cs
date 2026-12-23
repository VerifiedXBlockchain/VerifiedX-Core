using System;
using System.IO;
using System.Linq;
using LiteDB;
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

        /// <summary>
        /// The kept value an update brings to each checkpoint is the one it gave before its writes went in transactions and its
        /// key reads took the key as a parameter: the commitments of a run of checkpoints over many shapes of change (rows
        /// added, changed, emptied and filled again, a contract held twice and removed, keys of every sort of character, more
        /// keys than one transaction takes, a row changed without a write height and taken in at its bucket, a checkpoint with
        /// nothing written) are those the earlier update gave, and each is the one built whole.
        /// </summary>
        [Fact]
        public void TheValueBroughtToEachCheckpoint_IsTheOneTheEarlierUpdateGave_OverManyShapesOfChange()
        {
            const int bulk = CheckpointAccumulator.WritesPerCommit + 500;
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
                "2ced22c024d3b65db64d4345388898a0bdd73421fbd2eb6b01ca7c5df682aa54",
                "4391c5e1966cba2e7aabcc7f16e3aef25285a600a1e8fd3ce69d1758935d53e9",
                "c1770d059b1a05bc8fbe2f907daf6c83bde32e50fa936efb47e4f105bce6f9a6",
                "a19616f8c7f557305a0c78140d43636105cb538e4cd53f94c0a11befe9e9bc16",
                "90db9a67f17725de7d30e5df87f7a968a3cd04de3c94dc6f4351fca2c6d9e746",
                "0ec1c8b37e1e2609944916b0a7d150c9139b2d99b143e9ed692c08c58829fd04",
            }, commitments);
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

            var before = CheckpointAccumulator.KeysReadForTests;
            Checkpoint(Gate + 10);
            Assert.InRange(CheckpointAccumulator.KeysReadForTests - before, keys, keys + 50);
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
        /// An update writes the kept elements in transactions of WritesPerCommit. One that fails part way keeps the batches it
        /// committed and none of the one it had open, leaves no transaction open and the value marked as updating: the next
        /// try, after the store is opened again, builds it whole, and it is the one built from the state.
        /// </summary>
        [Fact]
        public void AnUpdateThatFailsPartWay_LeavesNoTransactionOpen_AndTheNextTryBuildsTheValueWhole()
        {
            const int keys = CheckpointAccumulator.WritesPerCommit + 500;
            At(Gate - 40, () => StateData.GetAccountStateTrei().InsertBulkSafe(Enumerable.Range(0, keys)
                .Select(i => new AccountStateTrei { Key = $"xPart{i:D5}", Balance = 1M }).ToList()));
            Checkpoint(Gate);
            System.Collections.Generic.Dictionary<string, byte[]> Kept() => DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.ElementsCollection)
                .FindAll().Where(e => e["Key"].AsString.StartsWith("xPart")).ToDictionary(e => e["_id"].AsString, e => e["Hash"].AsBinary);
            var keptAtGate = Kept();
            At(Gate + 3, () =>
            {
                var rows = StateData.GetAccountStateTrei().Find(x => x.Key.StartsWith("xPart")).ToList();
                foreach (var a in rows) a.Balance = 3M;
                StateData.GetAccountStateTrei().UpdateSafe(rows);
            });

            var read = 0;
            CheckpointAccumulator.KeyReadStepForTests = () => { if (++read == CheckpointAccumulator.WritesPerCommit + 100) throw new InvalidOperationException("stopped"); };
            try { Assert.Throws<InvalidOperationException>(() => CheckpointCommitment.OnBlockStart(new Block { Height = Gate + 11 })); }
            finally { CheckpointAccumulator.KeyReadStepForTests = null; }
            Assert.Null(CheckpointCommitment.At(Gate + 10));
            var written = Kept().Count(e => !e.Value.AsSpan().SequenceEqual(keptAtGate[e.Key]));
            Assert.Equal(CheckpointAccumulator.WritesPerCommit, written);   // the first batch; the 99 writes of the open one are gone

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
