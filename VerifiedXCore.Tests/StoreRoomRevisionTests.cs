using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.Engine;
using Moq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    [Collection("DbContextSequential")]
    public class StoreRoomRevisionTests
    {
        private static BsonDocument Row(int id) => new() { ["_id"] = id };

        private static void ChangedSince(StoreRoom.CollectionRevision headers, long before, params int[] expected)
        {
            var (version, ids) = headers.Since(before);
            Assert.Equal(headers.Version, version);
            Assert.NotNull(ids);
            Assert.Equal(expected, ids!.Select(id => id.AsInt32).OrderBy(id => id));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EachWatcherCountsEachWriteOnce_AndTheEndOfAnExplicitTransactionOnce(bool commit)
        {
            var keys = new StoreRoom.CollectionRevision(BtcAttestStore.Scripts);
            var headers = new StoreRoom.CollectionRevision(BtcAttestStore.Headers, byId: true);
            var young = new StoreRoom.CollectionRevision(BtcDepositMaturity.ReadByYoungSats);
            var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() });
            using var db = new LiteDatabase(new StoreRoom(engine, keys, headers, young));
            (long, long, long) Versions() => (keys.Version, headers.Version, young.Version);
            var scripts = db.GetCollection(BtcAttestStore.Scripts);
            var rows = db.GetCollection(BtcAttestStore.Headers);

            scripts.Insert(Row(1));
            Assert.Equal((1L, 0L, 1L), Versions());
            rows.Insert(Row(1));
            Assert.Equal((1L, 1L, 1L), Versions());
            ChangedSince(headers, 0, 1);
            db.GetCollection(BtcAttestStore.Coins).Insert(Row(1));
            Assert.Equal((1L, 1L, 2L), Versions());

            Assert.True(db.BeginTrans());
            Assert.False(headers.SameForAll);
            scripts.Insert(Row(2));
            Assert.Equal((true, false, true), (keys.Pending, headers.Pending, young.Pending));
            rows.Insert(Row(2));
            rows.Insert(Row(3));
            Assert.Equal((2L, 3L, 3L), Versions());
            Assert.True(headers.Pending);
            ChangedSince(headers, 1, 2, 3);
            Assert.True(commit ? db.Commit() : db.Rollback());
            Assert.Equal((3L, 4L, 4L), Versions());
            Assert.True(keys.SameForAll && headers.SameForAll && young.SameForAll);
            ChangedSince(headers, 1, 2, 3);
            ChangedSince(headers, 2, 3);
            ChangedSince(headers, 3);
            Assert.Equal(commit, rows.FindById(2) != null);
        }

        [Fact]
        public void AStandaloneWriteIsPendingUntilTheEngineReturns_AndReportsJustItsDocuments()
        {
            var headers = new StoreRoom.CollectionRevision("headers", byId: true);
            var keys = new StoreRoom.CollectionRevision("keys");
            var engine = new Mock<ILiteEngine>();
            engine.Setup(e => e.Update("headers", It.IsAny<IEnumerable<BsonDocument>>()))
                .Returns((string name, IEnumerable<BsonDocument> docs) =>
                {
                    Assert.True(headers.Pending);
                    Assert.False(keys.Pending);
                    var count = docs.ToArray().Length;
                    Assert.True(headers.Pending);
                    return count;
                });
            using var store = new StoreRoom(engine.Object, keys, headers);
            Assert.Equal(2, store.Update("headers", new[] { Row(2), Row(1) }));
            Assert.False(headers.Pending);
            Assert.Equal(1, headers.Version);
            ChangedSince(headers, 0, 1, 2);
            ChangedSince(headers, 1);
            store.Update("headers", new[] { Row(2), Row(3) });
            Assert.Equal(2, headers.Version);
            ChangedSince(headers, 0, 1, 2, 3);
            ChangedSince(headers, 1, 2, 3);
            ChangedSince(headers, 2);
            Assert.Equal(0, keys.Version);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AWriteThatStopsDuringTheBatchCannotNameAllTheChangedDocuments(bool transaction)
        {
            var headers = new StoreRoom.CollectionRevision("headers", byId: true);
            var engine = new Mock<ILiteEngine>();
            engine.Setup(e => e.BeginTrans()).Returns(true);
            engine.Setup(e => e.Rollback()).Returns(true);
            engine.Setup(e => e.Update("headers", It.IsAny<IEnumerable<BsonDocument>>()))
                .Returns((string name, IEnumerable<BsonDocument> docs) =>
                {
                    Assert.Equal(1, docs.First()["_id"].AsInt32);
                    throw new IOException("write interrupted");
                });
            using var store = new StoreRoom(engine.Object, headers);
            if (transaction) Assert.True(store.BeginTrans());
            Assert.Throws<IOException>(() => store.Update("headers", new[] { Row(1), Row(2) }));
            Assert.Equal(transaction, headers.Pending);
            Assert.Equal(1, headers.Version);
            if (transaction) Assert.True(store.Rollback());
            Assert.Equal(transaction ? 2 : 1, headers.Version);
            Assert.False(headers.Pending);
            Assert.Null(headers.Since(0).Ids);
            ChangedSince(headers, headers.Version);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AnUncertainEndStaysPendingUntilAnotherTransactionBeginsOrTheStoreRollsBack(bool beginAgain)
        {
            var headers = new StoreRoom.CollectionRevision("headers", byId: true);
            var engine = new Mock<ILiteEngine>();
            engine.Setup(e => e.BeginTrans()).Returns(true);
            engine.Setup(e => e.Commit()).Throws(new IOException("end not confirmed"));
            engine.Setup(e => e.Rollback()).Returns(true);
            engine.Setup(e => e.Update("headers", It.IsAny<IEnumerable<BsonDocument>>()))
                .Returns((string name, IEnumerable<BsonDocument> docs) => docs.ToArray().Length);
            using (var store = new StoreRoom(engine.Object, headers))
            {
                Assert.True(store.BeginTrans());
                store.Update("headers", new[] { Row(7) });
                Assert.Throws<IOException>(() => store.Commit());
                Assert.True(headers.Pending);
                if (beginAgain)
                {
                    Assert.True(store.BeginTrans());
                    Assert.False(headers.Pending);
                    Assert.Equal(false, headers.TransactionWrite.Value);
                }
                Assert.True(store.Rollback());
                Assert.False(headers.Pending);
                Assert.Null(headers.TransactionWrite.Value);
                Assert.Equal(2, headers.Version);
                ChangedSince(headers, 0, 7);
                ChangedSince(headers, 1);
            }
            Assert.Null(headers.Since(2).Ids);
        }

        /// <summary>Whatever was written, a reader who has seen all but the last MostWritten writes is told each document written since, and never fewer.</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        public void TheLastWritesAreAlwaysTold(int seed)
        {
            var random = new System.Random(seed);
            var rows = new StoreRoom.CollectionRevision(BtcAttestStore.Withdrawals, byId: true);
            var written = new Dictionary<int, long>(); // everything, told apart without an end
            var ends = new List<long> { 0 }; // the version after each write, and the documents written by then
            var sums = new List<int> { 0 };
            var known = 0;
            for (var write = 0; write < 400; write++)
            {
                if (random.Next(150) == 0)
                {
                    rows.Changed(); // names none
                    known = ends.Count;
                }
                else
                {
                    var ids = Enumerable.Range(0, random.Next(1, 700)).Select(_ => random.Next(60_000)).Distinct().ToArray();
                    rows.Changed(ids.Select(id => new BsonValue(id)).ToArray());
                    foreach (var id in ids) written[id] = rows.Version;
                    sums.Add(sums[^1] + ids.Length);
                    ends.Add(rows.Version);
                }
                if (known >= ends.Count) continue;
                foreach (var from in new[] { ends.Count - 1, random.Next(known, ends.Count), known })
                {
                    var (version, told) = rows.Since(ends[from]);
                    Assert.Equal(rows.Version, version);
                    if (told == null)
                    {
                        Assert.True(sums[^1] - sums[from] >= StoreRoom.CollectionRevision.MostWritten, $"write {write} from {from}");
                        continue;
                    }
                    Assert.Equal(written.Where(w => w.Value > ends[from]).Select(w => w.Key).OrderBy(id => id), told.Select(id => id.AsInt32).OrderBy(id => id));
                }
            }
        }
    }
}
