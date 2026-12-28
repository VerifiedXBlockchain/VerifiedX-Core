using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public class StoreLogWriterTests
    {
        private sealed class Log : MemoryStream
        {
            public readonly ManualResetEventSlim Entered = new();
            public readonly ManualResetEventSlim Release = new();
            public bool Pause;
            public bool Fail;
            public bool UsedPool;

            public override void Flush()
            {
                if (Pause)
                {
                    UsedPool = Thread.CurrentThread.IsThreadPoolThread;
                    Entered.Set();
                    if (!Release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Waiting for the test to release the log");
                }
                if (Fail) throw new IOException("Test log unavailable");
                base.Flush();
            }
        }

        private static LiteDatabase Open(Log log, bool wrapped)
        {
            var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = log });
            return new LiteDatabase(wrapped ? new StoreRoom(engine) : engine);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWaitIncludesTheFlushAndLaterWritesRemainVisible(bool wrapped)
        {
            using var log = new Log();
            using var db = Open(log, wrapped);
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1 });
            db.WaitForLog();
            log.Pause = true;
            rows.Insert(new BsonDocument { ["_id"] = 2 });
            using var started = new ManualResetEventSlim();
            var waiting = Task.Run(() => { started.Set(); db.WaitForLog(); });
            try
            {
                Assert.True(log.Entered.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
                Assert.False(log.UsedPool);
                Assert.False(waiting.IsCompleted);
                rows.Insert(new BsonDocument { ["_id"] = 3 });
            }
            finally { log.Release.Set(); }
            await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            db.WaitForLog();
            db.Checkpoint();
            Assert.Equal(3, rows.Count());
        }

        [Fact]
        public void AFailedFlushStopsBothWaitingAndTheNextWriteThroughTheStoreRoom()
        {
            using var log = new Log();
            var db = Open(log, wrapped: true);
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1 });
            db.WaitForLog();
            log.Fail = true;
            rows.Insert(new BsonDocument { ["_id"] = 2 });
            var first = Assert.Throws<IOException>(db.WaitForLog);
            Assert.Equal("Test log unavailable", first.InnerException?.Message);
            Assert.Same(first.InnerException, Assert.Throws<IOException>(db.WaitForLog).InnerException);
            var length = log.Length;
            Assert.Throws<IOException>(() => rows.Insert(new BsonDocument { ["_id"] = 3 }));
            Assert.Equal(length, log.Length);
            Assert.Throws<IOException>(db.Dispose);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AWaitCannotCountAnUncommittedWriteAsSaved(bool wrapped)
        {
            using var log = new Log();
            using var db = Open(log, wrapped);
            var rows = db.GetCollection("changes");
            Assert.True(db.BeginTrans());
            rows.Insert(new BsonDocument { ["_id"] = 1 });
            Assert.Throws<LiteException>(db.WaitForLog);
            Assert.True(db.Rollback());
            db.WaitForLog();
            Assert.Equal(0, rows.Count());
        }

        [Fact]
        public void ACheckpointAndReopenPreserveTheLastCommitAndItsIndex()
        {
            var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var db = new LiteDatabase(new StoreRoom(new LiteEngine(new EngineSettings { Filename = file }))))
                {
                    db.CheckpointSize = 1;
                    var rows = db.GetCollection("rows");
                    rows.EnsureIndex("Value");
                    for (var n = 1; n <= 32; n++)
                        rows.Upsert(new BsonDocument { ["_id"] = 1, ["Value"] = n });
                    db.WaitForLog();
                }
                using var opened = new LiteDatabase(file);
                var read = opened.GetCollection("rows");
                Assert.Equal(32, read.FindById(1)["Value"].AsInt32);
                Assert.Equal(1, read.Count(LiteDB.Query.EQ("Value", 32)));
                Assert.Equal(0, read.Count(LiteDB.Query.EQ("Value", 31)));
            }
            finally { File.Delete(file); }
        }
    }
}
