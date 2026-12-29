using System;
using System.Collections;
using System.IO;
using System.Threading;
using LiteDB;
using LiteDB.Engine;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class StoreLogWriterTests
    {
        private sealed class TestDataStream : MemoryStream
        {
            public int FailOnRead;

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (FailOnRead > 0 && --FailOnRead == 0)
                {
                    throw new IOException("Test store unavailable");
                }
                return base.Read(buffer, offset, count);
            }
        }

        private static LiteDatabase WithFirstReadPending(TestDataStream data)
        {
            using (var source = new MemoryStream())
            {
                using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = source, LogStream = new MemoryStream() })))
                {
                    db.GetCollection("another").Insert(new BsonDocument { ["_id"] = 1 });
                    db.Checkpoint();
                }
                data.Write(source.ToArray());
                data.Position = 0;
            }
            return new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = new MemoryStream() }));
        }

        [Fact]
        public void AFailedFirstReadForAWriteLetsTheNextWriterTakeTheCollection()
        {
            using var stream = new TestDataStream();
            using var db = WithFirstReadPending(stream);
            var rows = db.GetCollection("another");
            stream.FailOnRead = 1;
            var error = Assert.Throws<IOException>(() => rows.Insert(new BsonDocument { ["_id"] = 2 }));
            Assert.Equal("Test store unavailable", error.Message);
            AssertCollectionReleased(db);
            Assert.Equal(1, rows.Count());
            rows.Insert(new BsonDocument { ["_id"] = 2 });
            db.Checkpoint();
            Assert.Equal(2, rows.Count());
        }

        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 1)]
        [InlineData(false, 2)]
        [InlineData(true, 2)]
        public void AQueryThatCannotStartReleasesOnlyWhatItOpened(bool inTransaction, int failOnRead)
        {
            using var stream = new TestDataStream();
            using var db = WithFirstReadPending(stream);
            var monitor = Field(Engine(db), "_monitor");
            var transactions = (IDictionary)Field(monitor, "_transactions");
            var gate = (ReaderWriterLockSlim)Field(Field(Engine(db), "_locker"), "_transaction");
            var rows = db.GetCollection("another");
            if (inTransaction) Assert.True(db.BeginTrans());
            try
            {
                var before = transactions.Count;
                var available = Field(monitor, "_freePages");
                stream.FailOnRead = failOnRead;
                var error = Assert.Throws<IOException>(() => rows.FindById(1));
                Assert.Equal("Test store unavailable", error.Message);
                Assert.Equal(before, transactions.Count);
                Assert.Equal(available, Field(monitor, "_freePages"));
                Assert.Equal(inTransaction, gate.IsReadLockHeld);
                if (inTransaction)
                {
                    var active = Invoke(monitor, "GetThreadTransaction");
                    Assert.Empty((IList)ValueOf(active, "OpenCursors"));
                }
                Assert.Equal(1, rows.FindById(1)["_id"].AsInt32);
                if (inTransaction) Assert.True(db.Commit());
            }
            finally { if (inTransaction) db.Rollback(); }
            db.Checkpoint();
            Assert.Empty(transactions);
        }
    }
}
