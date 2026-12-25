using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using Accumulator = VerifiedXCore.Services.CheckpointAccumulator;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The part of the kept elements each checkpoint reads again against the state. From Globals.CheckpointFoldHeight a fixed
    /// amount of rows' work, going on from where the checkpoint before stopped, however many keys there are and whatever they
    /// have in common; every element once a round; and the same place on a node that keeps the value and on one that builds it
    /// whole. Below that height one bucket of 1,024, as before. Checkpoints every 10 blocks, the set hash from 640.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointReadAgainTests : IDisposable
    {
        private const long Gate = 640;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (long Vote, long Epoch, long Defaults, long Format, long Acc, long Fold) _prior =
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight);
        private readonly long _priorApplied = StateData.StateAppliedThrough;
        private readonly (int ReadAgain, int Fold) _priorBudgets = (Accumulator.ReadAgainBudget, Accumulator.FoldBudget);

        public CheckpointReadAgainTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fncommit_again_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = (600, 10, 610, 620, Gate, Gate);
            StateData.NoteStateAppliedThrough(1_000_000);
            Fresh(open: false);
        }

        public void Dispose()
        {
            (Accumulator.ReadAgainBudget, Accumulator.FoldBudget) = _priorBudgets;
            (Accumulator.ReadAgainStepForTests, Accumulator.FoldForTests) = (null, null);
            StateData.NoteStateAppliedThrough(_priorApplied);
            try { DbContext.CloseDB(); } catch { }
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height,
             Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight) = _prior;
            Globals.CustomPath = _priorCustomPath;
            StateWriteContext.Clear();
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>A node with stores of its own and an empty state.</summary>
        private void Fresh(bool open = true)
        {
            if (open) DbContext.CloseDB();
            Globals.CustomPath = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N")) + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(Globals.CustomPath);
            DbContext.Initialize();
        }

        private static ILiteCollection<AccountStateTrei> Accounts => StateData.GetAccountStateTrei();

        /// <summary>Writes as a block at <paramref name="height"/> writes them (the write height its rows carry).</summary>
        private static void At(long height, Action write)
        {
            StateWriteContext.SetHeight(height);
            try { write(); } finally { StateWriteContext.Clear(); }
        }

        /// <summary>The start of the block after checkpoint <paramref name="checkpoint"/>, which computes its commitment.</summary>
        private static CheckpointCommitmentRow Checkpoint(long checkpoint)
        {
            using (StateWriteContext.WritingAt(checkpoint + 1)) CheckpointCommitment.OnBlockStart(new Block { Height = checkpoint + 1 });
            return CheckpointCommitment.At(checkpoint)!;
        }

        /// <summary>Whether the commitment stored for a checkpoint is the one built whole from the state as it is now.</summary>
        private static bool IsTheStates(CheckpointCommitmentRow row) => CheckpointCommitment.Compute(row.Height, row.Previous).Commitment == row.Commitment;

        private static int BucketOfAccount(string key) => Accumulator.BucketOf("astate\u0001" + CheckpointCommitment.Canonical(key));

        private static int BucketAt(long checkpoint) => (int)(checkpoint / Globals.FinalityEpochBlocks % Accumulator.Buckets);

        private static IEnumerable<string> KeysInBucket(int bucket, string stem) =>
            Enumerable.Range(0, int.MaxValue).Select(i => $"{stem}{i}").Where(k => BucketOfAccount(k) == bucket);

        /// <summary>
        /// 5,000 accounts whose keys were chosen to share the bucket of one checkpoint: at that checkpoint, and at the one before it,
        /// no more keys are read again than the fixed amount, 1,024 small rows.
        /// </summary>
        [Fact]
        public void ACheckpoint_ReadsAFixedAmountAgain_HoweverManyKeysShareABucket()
        {
            const int many = 5_000;
            var keys = KeysInBucket(BucketAt(Gate + 20), "xShare").Take(many).ToList();
            At(Gate - 40, () => Accounts.InsertBulkSafe(keys.Select((k, i) => new AccountStateTrei { Key = k, Balance = 1M + i }).ToList()));
            Checkpoint(Gate);
            foreach (var checkpoint in new[] { Gate + 10, Gate + 20, Gate + 30 })
            {
                var (read, built) = (Accumulator.KeysReadForTests, Accumulator.BuiltWholeForTests);
                Assert.True(IsTheStates(Checkpoint(checkpoint)));
                Assert.Equal(built, Accumulator.BuiltWholeForTests);
                Assert.True(Accumulator.KeysReadForTests - read <= 1_024, $"checkpoint {checkpoint} read {Accumulator.KeysReadForTests - read} keys again");
            }
        }

        /// <summary>
        /// Below the fold height nothing changes: a checkpoint reads the keys of its bucket again and no other, a change made
        /// without a write height is taken in at the checkpoint of its bucket, and the commitments are the ones an earlier build
        /// gave for the same writes.
        /// </summary>
        [Fact]
        public void BelowTheFoldHeight_ABucketIsReadAgain_AndTheCommitmentsAreAsBefore()
        {
            Globals.CheckpointFoldHeight = long.MaxValue;
            var inBucket = KeysInBucket(BucketAt(Gate + 20), "xBelow").Take(3).ToList();
            At(Gate - 40, () =>
            {
                Accounts.InsertBulkSafe(Enumerable.Range(0, 50).Select(i => $"xPlain{i}").Where(k => BucketOfAccount(k) != BucketAt(Gate + 10) && BucketOfAccount(k) != BucketAt(Gate + 20))
                    .Concat(inBucket).Select((k, i) => new AccountStateTrei { Key = k, Balance = 1M + i }).ToList());
            });
            var rows = new List<CheckpointCommitmentRow> { Checkpoint(Gate) };
            var changed = inBucket[1];
            var unstamped = Accounts.FindOne(x => x.Key == changed);
            unstamped.Balance = 777M;
            Accounts.Update(unstamped);

            var read = Accumulator.KeysReadForTests;
            rows.Add(Checkpoint(Gate + 10));
            Assert.Equal(0, Accumulator.KeysReadForTests - read);
            Assert.False(IsTheStates(rows[^1]));
            read = Accumulator.KeysReadForTests;
            rows.Add(Checkpoint(Gate + 20));
            Assert.Equal(inBucket.Count, Accumulator.KeysReadForTests - read);
            Assert.True(IsTheStates(rows[^1]));
            At(Gate + 22, () => Accounts.InsertSafe(new AccountStateTrei { Key = "xLater", Balance = 5M }));
            rows.Add(Checkpoint(Gate + 30));
            Assert.True(IsTheStates(rows[^1]));

            Assert.Equal(new[]
            {
                "cbf7fff587ba68d854a4d96c9040bc763e4dc600402063a6a75cf49592c6c2e9",
                "68255434534fed96abbe450b3878249beba86ae9b10eac6946393a7326a310f3",
                "45f9f9eefc3a3d4b3d168dc2c11a696c3eac24fe650d889a0120c396f6a8fa3f",
                "da6bdd90923a438588fa6c12da18d7c7c75ab429aa416c7b5d8b9ee0b2ff0149",
            }, rows.Select(r => r.Commitment));
        }

        /// <summary>The elements a checkpoint reads again, by key, in the order it reads them.</summary>
        private static List<string> ReadAgainAt(long checkpoint)
        {
            var read = new List<string>();
            Accumulator.ReadAgainStepForTests = (tag, key) => read.Add(tag + " " + key.AsString);
            try { Checkpoint(checkpoint); } finally { Accumulator.ReadAgainStepForTests = null; }
            return read;
        }

        private static string Place(CheckpointCommitmentRow row) => row.ReadAgainTo is { } to ? Convert.ToHexString(to) : "-";

        private static ILiteCollection<BsonDocument> Raw => DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);

        private static void Accounts21() => At(Gate - 40, () =>
        {
            for (var i = 0; i < 20; i++) Accounts.InsertSafe(new AccountStateTrei { Key = $"xA{i:D3}", Balance = 1M + i });
            SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = "uid-1", OwnerAddress = "xA001", MinterAddress = "xA001" });
        });

        /// <summary>With seven small rows a checkpoint, 21 elements are each read again once in three checkpoints, in one order, and then again.</summary>
        [Fact]
        public void EveryElementIsReadAgainOnce_InARound()
        {
            Accounts21();
            Accumulator.ReadAgainBudget = 7 * Accumulator.RowUnit;
            var rounds = Enumerable.Range(0, 7).Select(i => ReadAgainAt(Gate + 10 * i)).ToList();     // the first one builds the value whole
            Assert.All(rounds, read => Assert.Equal(7, read.Count));
            Assert.Equal(21, rounds.Take(3).SelectMany(r => r).Distinct().Count());
            Assert.Equal(rounds.Take(3), rounds.Skip(3).Take(3));
            Assert.Equal(rounds[0], rounds[6]);

            // More than there are: each once, and the next checkpoint begins after the same one.
            Accumulator.ReadAgainBudget = 100 * Accumulator.RowUnit;
            var all = ReadAgainAt(Gate + 70);
            Assert.Equal(21, all.Distinct().Count());
            Assert.Equal(21, all.Count);
            Assert.Equal(all, ReadAgainAt(Gate + 80));
        }

        /// <summary>A large row uses up as much of a checkpoint's amount as its work, so what one checkpoint reads is that amount and at most the last key's rows more.</summary>
        [Fact]
        public void ALargeRow_CountsAsItsWork()
        {
            Accounts21();
            At(Gate - 39, () =>
            {
                for (var i = 0; i < 6; i++)
                    SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = $"large-{i}", OwnerAddress = "xA001", MinterAddress = "xA001", ContractData = new string('c', 400_000) });
            });
            var work = DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI).FindAll().ToDictionary(d => "scstate " + d["SmartContractUID"].AsString, d => Accumulator.WorkOf(d));
            Assert.All(work.Where(w => w.Key.Contains("large")), w => Assert.True(w.Value > 7 * Accumulator.RowUnit));
            Accumulator.ReadAgainBudget = 7 * Accumulator.RowUnit;
            var seen = new List<string>();
            var least = int.MaxValue;
            for (var c = Gate; seen.Count < 27; c += 10)
            {
                Assert.True(c < Gate + 10 * 27, $"only {seen.Count} of 27 elements read again after {c}");
                var read = ReadAgainAt(c);
                Assert.True(read.Count > 0, $"checkpoint {c} read no element again");
                var before = read.Take(read.Count - 1).Sum(k => work.TryGetValue(k, out var w) ? w : Accumulator.RowUnit);
                Assert.True(before < Accumulator.ReadAgainBudget, $"checkpoint {c} went on after {before}");   // it stops with the key that uses it up
                least = Math.Min(least, read.Count);
                seen.AddRange(read);
            }
            Assert.Equal(27, seen.Take(27).Distinct().Count());
            Assert.True(least < 7);
        }

        /// <summary>
        /// Two nodes on one chain hold rows that hash alike and still differ: in the fields no commitment takes (an account's state
        /// root), and in fields left at their class's own value, which a row written before the field existed lacks. Their
        /// checkpoints stop at the same places.
        /// </summary>
        [Fact]
        public void ThePlace_IsTheSame_WhateverTheRowsHoldThatIsNotHashed()
        {
            Accumulator.ReadAgainBudget = 7 * Accumulator.RowUnit;
            List<string> Run(bool other)
            {
                Accounts21();
                if (other)
                    foreach (var row in Raw.FindAll().ToList())
                    {
                        var bare = new BsonDocument { ["_id"] = row["_id"], ["Key"] = row["Key"], ["Balance"] = row["Balance"], ["LastModifiedHeight"] = row["LastModifiedHeight"] };
                        bare["StateRoot"] = new string('r', 100_000);
                        Raw.Update(bare);
                    }
                return Enumerable.Range(0, 8).Select(i => Checkpoint(Gate + 10 * i)).Select(c => c.Commitment + " " + Place(c)).ToList();
            }
            var one = Run(other: false);
            Fresh();
            Assert.Equal(one, Run(other: true));
            Assert.Equal(3, one.Select(x => x.Split(' ')[1]).Distinct().Count());
        }

        /// <summary>
        /// Rows removed without a note: their elements, which a node that built the value whole does not have, are read again and
        /// taken out, and do not count towards where a checkpoint stops. The reads of such elements have a bound of their own.
        /// </summary>
        [Fact]
        public void ElementsWhoseRowsAreGone_AreTakenOut_AndDoNotMoveThePlace()
        {
            Accounts21();
            Accumulator.ReadAgainBudget = 7 * Accumulator.RowUnit;
            var gone = ReadAgainAt(Gate).Concat(ReadAgainAt(Gate + 10)).Concat(ReadAgainAt(Gate + 20)).Where((k, i) => k.StartsWith("astate") && i % 3 == 0).Select(k => k.Split(' ')[1]).ToList();
            void Remove() { foreach (var key in gone) Raw.DeleteMany(DbQuery.EQ("Key", key)); }
            Remove();
            var kept = Enumerable.Range(3, 5).Select(i => Checkpoint(Gate + 10 * i)).ToList();
            Assert.True(IsTheStates(kept[^1]));                                                       // all of them taken out by then

            Fresh();
            Accounts21();
            for (var i = 0; i < 3; i++) Checkpoint(Gate + 10 * i);
            Remove();
            Accumulator.Wipe(DbContext.DB_BtcAttest);                                                 // builds the value whole at the next one
            var whole = Enumerable.Range(3, 5).Select(i => Checkpoint(Gate + 10 * i)).ToList();
            Assert.Equal(whole.Select(Place), kept.Select(Place));
            Assert.Equal(whole[^1].Rows, kept[^1].Rows);

            // Every row gone: a checkpoint reads no more of them than its amount.
            foreach (var row in Raw.FindAll().ToList()) Raw.Delete(row["_id"]);
            Assert.InRange(ReadAgainAt(Gate + 80).Count, 7, 7 + 7);
        }

        /// <summary>
        /// Many epochs of random writes, on a node that keeps its value and one that builds it whole at some of the checkpoints:
        /// the same commitments and the same places, and each the state's.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void RandomHistories_GiveOnePlace_WhetherTheValueIsKeptOrBuiltWhole(int seed)
        {
            List<string> Run(bool whole)
            {
                Accounts21();
                Accumulator.FoldBudget = 3 * Accumulator.RowUnit;
                Accumulator.ReadAgainBudget = 5 * Accumulator.RowUnit;
                var random = new Random(seed);
                var wipes = new Random(seed + 100);
                var rows = new List<string>();
                for (var h = Gate; h <= Gate + 120; h++)
                {
                    using (StateWriteContext.WritingAt(h)) CheckpointCommitment.OnBlockStart(new Block { Height = h });
                    if (h > Gate && (h - 1) % 10 == 0)
                    {
                        var row = CheckpointCommitment.At(h - 1)!;
                        Assert.True(IsTheStates(row));
                        rows.Add($"{row.Height} {row.Commitment} {Place(row)}");
                        if (whole && wipes.Next(3) == 0) Accumulator.Wipe(DbContext.DB_BtcAttest);
                    }
                    var height = h;
                    At(height, () =>
                    {
                        for (var n = random.Next(4); n > 0; n--)
                        {
                            var key = $"xA{random.Next(40):D3}";
                            var account = Accounts.FindOne(x => x.Key == key);
                            var balance = random.Next(4) == 0 ? 0M : random.Next(1, 1_000);
                            if (account == null) Accounts.InsertSafe(new AccountStateTrei { Key = key, Balance = balance });
                            else { account.Balance = balance; Accounts.UpdateSafe(account); }
                        }
                        var uid = $"uid-{random.Next(6)}";
                        var contract = SmartContractStateTrei.GetSCST().FindOne(x => x.SmartContractUID == uid);
                        var size = random.Next(3) * 60_000;
                        if (contract == null) SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "xA001", MinterAddress = "xA001", ContractData = new string('c', size) });
                        else if (random.Next(5) == 0) SmartContractStateTrei.DeleteSmartContract(contract);
                    });
                }
                return rows;
            }
            var kept = Run(whole: false);
            Fresh();
            var built = Accumulator.BuiltWholeForTests;
            Assert.Equal(kept, Run(whole: true));
            Assert.True(Accumulator.BuiltWholeForTests > built + 1);
            Assert.True(kept.Select(k => k.Split(' ')[2]).Distinct().Count() > 6);
        }

        /// <summary>
        /// The reads of an update's changed keys end their read transaction by the work of the rows read, not by their number
        /// alone: over a few hundred rows of much text it is ended as often as over the thousands of small rows that take as long.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AnUpdatesReads_EndTheirTransactionByTheWorkOfTheRows(bool sweep)
        {
            const int rows = 400;
            var limit = (long)Accumulator.SeeksPerReadTransaction * Accumulator.RowUnit;
            Accumulator.FoldForTests = false;                                                         // every changed row is left to the checkpoint
            Accumulator.ReadAgainBudget = 0;
            void Write(long height, string text) => At(height, () =>
            {
                var old = Accounts.FindAll().ToList();
                if (old.Count == 0) Accounts.InsertBulkSafe(Enumerable.Range(0, rows).Select(i => new AccountStateTrei { Key = $"xW{i:D3}", Balance = 1M, StateRoot = text }).ToList());
                else { foreach (var a in old) (a.Balance, a.StateRoot) = (a.Balance + 1M, text); Accounts.UpdateSafe(old); }
            });
            long Ended(long checkpoint)
            {
                var before = Accumulator.ReadTransactions.EndedForTests;
                Assert.True(IsTheStates(Checkpoint(checkpoint)));
                return Accumulator.ReadTransactions.EndedForTests - before;
            }
            Write(Gate - 20, "");
            Checkpoint(Gate);
            Accumulator.SweepForTests = sweep;
            try
            {
                Write(Gate + 3, "short");
                Assert.InRange(Ended(Gate + 10), 1, 2);
                Write(Gate + 13, new string('"', 100_000));
                var times = Raw.FindAll().Sum(Accumulator.WorkOf) / limit;
                Assert.True(times >= 1);
                Assert.InRange(Ended(Gate + 20), times + 1, times + 2);
            }
            finally { Accumulator.SweepForTests = null; }
        }
    }
}
