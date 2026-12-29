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
    public partial class StoreLogWriterTests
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
        public void AFailedLogDoesNotLeaveTheNextWriterInAnAutomaticTransaction()
        {
            using var log = new Log();
            var db = Open(log, wrapped: true);
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1 });
            db.WaitForLog();
            log.Fail = true;
            rows.Insert(new BsonDocument { ["_id"] = 2 });
            var failure = Assert.Throws<IOException>(db.WaitForLog);
            var later = db.GetCollection("another");
            var first = Record.Exception(() => later.Insert(new BsonDocument { ["_id"] = 3 }));
            var second = Record.Exception(() => later.Insert(new BsonDocument { ["_id"] = 4 }));
            Assert.Same(failure.InnerException, Assert.IsType<IOException>(first).InnerException);
            Assert.Same(failure.InnerException, Assert.IsType<IOException>(second).InnerException);
            Assert.False(db.Rollback());
            Assert.Same(failure.InnerException, Assert.Throws<IOException>(db.WaitForLog).InnerException);
            Assert.Throws<IOException>(() => db.BeginTrans());
            Assert.Throws<IOException>(db.Dispose);
        }

        private static object Field(object owner, string name) =>
            owner.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(owner)!;

        private static object Engine(LiteDatabase db)
        {
            var store = Field(db, "_engine");
            return store is StoreRoom ? Field(store, "_store") : store;
        }

        private static void AssertCollectionReleased(LiteDatabase db)
        {
            var locks = (System.Collections.Concurrent.ConcurrentDictionary<string, object>)Field(Field(Engine(db), "_locker"), "_collections");
            var collection = locks["another"];
            var entered = false;
            var other = new Thread(() =>
            {
                entered = Monitor.TryEnter(collection, TimeSpan.FromSeconds(2));
                if (entered) Monitor.Exit(collection);
            });
            other.Start();
            Assert.True(other.Join(TimeSpan.FromSeconds(5)));
            Assert.True(entered);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AFlushFailureAfterTheInsertQueuedItsPagesReleasesTheCollection(bool wrapped)
        {
            using var log = new Log();
            var db = Open(log, wrapped);
            var engine = Engine(db);
            log.Pause = true;
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            Assert.True(log.Entered.Wait(TimeSpan.FromSeconds(10)));
            var queued = 0;
            IOException? failure = null;
            System.Collections.Generic.IEnumerable<BsonDocument> DuringCommit()
            {
                yield return new BsonDocument { ["_id"] = 2 };
                // LiteDB calls the header event after queuing the collection pages, before Run.
                var monitor = Field(engine, "_monitor");
                var tx = monitor.GetType().GetMethod("GetThreadTransaction")!.Invoke(monitor, null)!;
                var pages = Field(tx, "_transPages");
                var disk = Field(engine, "_disk");
                var queue = disk.GetType().GetProperty("Queue", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!.GetValue(disk)!;
                Action<object> afterPages = _ =>
                {
                    queued = (int)queue.GetType().GetProperty("Length")!.GetValue(queue)!;
                    log.Fail = true;
                    log.Release.Set();
                    failure = Task.Run(() => Assert.Throws<IOException>(db.WaitForLog))
                        .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                };
                var commit = pages.GetType().GetEvent("Commit")!;
                // Delegate.Combine requires the actual Action<HeaderPage> type.
                commit.AddEventHandler(pages, afterPages.Method.CreateDelegate(commit.EventHandlerType!, afterPages.Target));
            }
            var error = Record.Exception(() => db.GetCollection("another").Insert(DuringCommit()));
            log.Release.Set();
            Assert.True(queued > 0, error?.ToString());
            Assert.NotNull(failure);
            Assert.True(error?.GetType() == typeof(IOException), error?.ToString());
            Assert.Same(failure!.InnerException, error!.InnerException);
            AssertCollectionReleased(db);
            Assert.False(db.Rollback());
            Assert.Same(failure.InnerException, Assert.Throws<IOException>(db.WaitForLog).InnerException);
            Assert.Throws<IOException>(db.Dispose);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AFlushFailureDuringAnotherInsertReleasesTheTransaction(bool wrapped)
        {
            using var log = new Log();
            var db = Open(log, wrapped);
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1 });
            db.WaitForLog();
            log.Pause = true;
            rows.Insert(new BsonDocument { ["_id"] = 2 });
            Assert.True(log.Entered.Wait(TimeSpan.FromSeconds(10)));

            IOException? failure = null;
            System.Collections.Generic.IEnumerable<BsonDocument> WhileAllocating()
            {
                yield return new BsonDocument { ["_id"] = 3 };
                // The new collection has its pages. Fail the preceding flush before committing them.
                log.Fail = true;
                log.Release.Set();
                failure = Task.Run(() => Assert.Throws<IOException>(db.WaitForLog))
                    .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
            var error = Record.Exception(() => db.GetCollection("another").Insert(WhileAllocating()));
            Assert.NotNull(failure);
            Assert.Same(failure!.InnerException, Assert.IsType<IOException>(error).InnerException);
            AssertCollectionReleased(db);
            Assert.False(db.Rollback());
            Assert.Same(failure.InnerException, Assert.Throws<IOException>(db.WaitForLog).InnerException);
            Assert.Throws<IOException>(db.Dispose);
        }

        [Fact]
        public void AFailedExplicitRollbackStillReleasesTheTransaction()
        {
            using var log = new Log();
            var db = Open(log, wrapped: true);
            log.Pause = true;
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            Assert.True(log.Entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(db.BeginTrans());
            db.GetCollection("another").Insert(new BsonDocument { ["_id"] = 2 });
            log.Fail = true;
            log.Release.Set();
            var failure = Task.Run(() => Assert.Throws<IOException>(db.WaitForLog))
                .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Assert.Same(failure.InnerException, Assert.Throws<IOException>(() => db.Rollback()).InnerException);
            AssertCollectionReleased(db);
            Assert.False(db.Rollback());
            Assert.Same(failure.InnerException, Assert.Throws<IOException>(db.WaitForLog).InnerException);
            Assert.Throws<IOException>(db.Dispose);
        }

        [Fact]
        public async Task AWaitForTheCurrentBatchDoesNotDependOnTheNextFlush()
        {
            using var firstPage = new ManualResetEventSlim();
            using var writeFirst = new ManualResetEventSlim();
            using var secondFlush = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            var pages = 1;
            var writes = 0;
            var flushes = 0;
            void WriteOne()
            {
                if (Interlocked.Increment(ref writes) == 1)
                {
                    firstPage.Set();
                    if (!writeFirst.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("First page was not released.");
                }
                Interlocked.Decrement(ref pages);
            }
            void Flush()
            {
                if (Interlocked.Increment(ref flushes) == 2)
                {
                    secondFlush.Set();
                    if (!finish.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Second flush was not released.");
                }
            }

            // Stop before dequeue so the first batch still appears in the pending page count.
            var type = typeof(LiteDatabase).Assembly.GetType("LiteDB.Engine.LogWriter", throwOnError: true)!;
            var writer = Activator.CreateInstance(type, (Func<int>)(() => Volatile.Read(ref pages)), (Action)WriteOne, (Action)Flush)!;
            Action Method(string name) => type.GetMethod(name)!.CreateDelegate<Action>(writer);
            var run = Method("Run");
            var wait = Method("Wait");
            var dispose = Method("Dispose");
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiter = new Thread(() =>
            {
                try { wait(); done.SetResult(true); }
                catch (Exception error) { done.SetException(error); }
            }) { IsBackground = true };
            try
            {
                run();
                Assert.True(firstPage.Wait(TimeSpan.FromSeconds(5)));
                waiter.Start();
                Assert.True(SpinWait.SpinUntil(() => (waiter.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)));
                Interlocked.Increment(ref pages);
                run();
                writeFirst.Set();
                Assert.True(secondFlush.Wait(TimeSpan.FromSeconds(5)));
                Assert.True(await done.Task.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.Equal(2, Volatile.Read(ref writes));
            }
            finally
            {
                writeFirst.Set();
                finish.Set();
                dispose();
            }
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
