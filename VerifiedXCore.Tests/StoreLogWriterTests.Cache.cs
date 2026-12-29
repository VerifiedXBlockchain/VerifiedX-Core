using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class StoreLogWriterTests
    {
        private static object Invoke(object instance, string name, params object[] args) =>
            instance.GetType().GetMethods().Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(instance, args)!;

        private static object ValueOf(object instance, string name) =>
            instance.GetType().GetProperty(name)!.GetValue(instance)!;

        private static object ReadData(object reader, long offset) =>
            Invoke(reader, "ReadPage", offset, false, Enum.Parse(typeof(LiteDatabase).Assembly.GetType("LiteDB.Engine.FileOrigin")!, "Data"));

        private static byte[] BytesOf(object page) =>
            ((byte[])ValueOf(page, "Array")).AsSpan((int)ValueOf(page, "Offset"), (int)ValueOf(page, "Count")).ToArray();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void APageReleaseErrorStillReleasesLaterPagesAndTheTransaction(bool finalizing)
        {
            using var log = new Log();
            using var db = Open(log, false);
            var rows = db.GetCollection("releases");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["text"] = "one" });
            db.WaitForLog();
            var engine = Engine(db);
            var monitor = Field(engine, "_monitor");
            var gate = (ReaderWriterLockSlim)Field(Field(engine, "_locker"), "_transaction");
            Assert.True(db.BeginTrans());
            Assert.Equal("one", rows.FindById(1)["text"].AsString);
            var transaction = Invoke(monitor, "GetThreadTransaction");
            var snapshot = ((IDictionary)Field(transaction, "_snapshots")).Values.Cast<object>().Single();
            var data = ((IEnumerable)ValueOf(snapshot, "LocalPages")).Cast<object>().First();
            var bad = ValueOf(data, "Buffer");
            var collection = ValueOf(ValueOf(snapshot, "CollectionPage"), "Buffer");
            var shares = bad.GetType().GetField("ShareCounter")!;
            Assert.True((int)shares.GetValue(collection)! > 0);
            Assert.True(gate.IsReadLockHeld);
            // Simulate one page already released, with the collection page still to go.
            Assert.Equal(1, (int)shares.GetValue(bad)!);
            Invoke(bad, "Release");
            GC.SuppressFinalize(transaction);
            try
            {
                if (finalizing)
                    transaction.GetType().GetMethod("Finalize", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(transaction, null);
                else
                {
                    var error = Assert.Throws<TargetInvocationException>(() => Invoke(monitor, "ReleaseTransaction", transaction));
                    Assert.Contains("share counter must be > 0", error.InnerException!.Message);
                }
                Assert.Equal(0, (int)shares.GetValue(collection)!);
                Assert.Equal("Disposed", ValueOf(transaction, "State").ToString());
                Assert.Empty((IDictionary)Field(monitor, "_transactions"));
                Assert.Null(Invoke(monitor, "GetThreadTransaction"));
                Assert.False(gate.IsReadLockHeld);
                Assert.True(db.BeginTrans());
                Assert.True(db.Rollback());
                db.Checkpoint();
                Assert.Equal("one", rows.FindById(1)["text"].AsString);
            }
            finally
            {
                if (Invoke(monitor, "GetThreadTransaction") == transaction)
                {
                    shares.SetValue(bad, 1);
                    Invoke(monitor, "ReleaseTransaction", transaction);
                }
            }
        }

        [Fact]
        public void AReaderWhosePageWasRecycledBeforeItCouldCountItselfInLooksAgain()
        {
            // One page in use, one spare, then one at a time. A freshly published page has
            // the oldest timestamp until its reader takes a share.
            var type = typeof(LiteDatabase).Assembly.GetType("LiteDB.Engine.MemoryCache")!;
            using var cache = (IDisposable)Activator.CreateInstance(type, new object[] { new[] { 2, 1 } })!;
            var get = type.GetMethod("GetReadablePage")!;
            var parameters = get.GetParameters();
            var data = Enum.Parse(parameters[1].ParameterType, "Data");
            int loads = 0;
            var loading = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var publish = new ManualResetEventSlim();
            void Fill(long position, object page)
            {
                if (position == 0) return;
                var bytes = (byte[])ValueOf(page, "Array");
                bytes[(int)ValueOf(page, "Offset")] = (byte)Interlocked.Increment(ref loads);
                if (loading.TrySetResult(page) && !publish.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Waiting to publish the test page");
            }
            Action<long, object> fill = Fill;
            var factory = Delegate.CreateDelegate(parameters[2].ParameterType, fill.Target, fill.Method);
            object Read(long offset) => get.Invoke(cache, new[] { (object)offset, data, factory })!;
            Invoke(Read(0), "Release");
            var reader = Task.Run(() => Read(8192));
            var candidate = loading.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            lock (candidate)
            {
                publish.Set();
                Assert.True(SpinWait.SpinUntil(() => ((System.Collections.ICollection)Invoke(cache, "GetPages")).Count == 2, TimeSpan.FromSeconds(5)));
                lock (Field(cache, "_free"))
                    type.GetMethod("Extend", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cache, null);
            }
            var held = reader.GetAwaiter().GetResult();
            try
            {
                Assert.Equal(2, loads);
                Assert.Equal(2, BytesOf(held)[0]);
                var again = Read(8192);
                try { Assert.Same(held, again); }
                finally { Invoke(again, "Release"); }
            }
            finally { Invoke(held, "Release"); }
        }

        [Fact]
        public void ACachedCopyForAWriterLooksAgainIfItsSourceWasRecycled()
        {
            var type = typeof(LiteDatabase).Assembly.GetType("LiteDB.Engine.MemoryCache")!;
            using var cache = (IDisposable)Activator.CreateInstance(type, new object[] { new[] { 3, 1 } })!;
            var parameters = type.GetMethod("GetWritablePage")!.GetParameters();
            var data = Enum.Parse(parameters[1].ParameterType, "Data");
            int loads = 0;
            Action<long, object> fill = (position, page) =>
            {
                if (position == 0)
                    ((byte[])ValueOf(page, "Array"))[(int)ValueOf(page, "Offset")] = (byte)Interlocked.Increment(ref loads);
            };
            var factory = Delegate.CreateDelegate(parameters[2].ParameterType, fill.Target, fill.Method);
            var source = Invoke(cache, "GetReadablePage", 0L, data, factory);
            Invoke(source, "Release");
            Invoke(Invoke(cache, "GetReadablePage", 8192L, data, factory), "Release");
            source.GetType().GetField("Timestamp")!.SetValue(source, 0L);
            var result = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer = new Thread(() =>
            {
                try { result.SetResult(Invoke(cache, "GetWritablePage", 0L, data, factory)); }
                catch (Exception error) { result.SetException(error); }
            });
            lock (source)
            {
                writer.Start();
                // The writer has allocated its destination and is waiting to take the source lock.
                Assert.True(SpinWait.SpinUntil(() => result.Task.IsCompleted ||
                    ((int)ValueOf(cache, "FreePages") == 0 && writer.ThreadState.HasFlag(ThreadState.WaitSleepJoin)), TimeSpan.FromSeconds(5)));
                lock (Field(cache, "_free"))
                    type.GetMethod("Extend", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cache, null);
            }
            Assert.True(writer.Join(TimeSpan.FromSeconds(5)));
            var copy = result.Task.GetAwaiter().GetResult();
            try
            {
                Assert.Equal(2, loads);
                Assert.Equal(2, BytesOf(copy)[0]);
            }
            finally { Invoke(cache, "DiscardPage", copy); }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ABadCleanPageIsReportedOnceAndTheCollectionIsReleased(bool rollback)
        {
            using var log = new Log();
            using var db = Open(log, false);
            var rows = db.GetCollection("another");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["text"] = "one" });
            db.WaitForLog();
            Assert.True(db.BeginTrans());
            Assert.True(rows.Update(new BsonDocument { ["_id"] = 1, ["text"] = "two" }));
            var monitor = Field(Engine(db), "_monitor");
            var tx = Invoke(monitor, "GetThreadTransaction");
            var snapshot = ((IDictionary)Field(tx, "_snapshots")).Values.Cast<object>().Single();
            Assert.NotEmpty(((IEnumerable)Invoke(snapshot, "GetWritablePages", true, true)).Cast<object>());
            var clean = ((IEnumerable)Invoke(snapshot, "GetWritablePages", false, true)).Cast<object>().First();
            var buffer = ValueOf(clean, "Buffer");
            // Returning a clean page needs a file position. The dirty pages went back first.
            buffer.GetType().GetField("Position")!.SetValue(buffer, long.MaxValue);
            var error = rollback
                ? Assert.Throws<Exception>(() => db.Rollback())
                : Assert.Throws<TargetInvocationException>(() => Invoke(monitor, "ReleaseTransaction", tx)).InnerException!;
            Assert.Contains("page must have a position", error.Message);
            AssertCollectionReleased(db);
            Assert.Null(Invoke(monitor, "GetThreadTransaction"));
            Assert.Empty((IDictionary)Field(monitor, "_transactions"));
            Assert.False(db.Rollback());
            Assert.Equal("one", rows.FindById(1)["text"].AsString);
        }

        [Fact]
        public void ARollbackWithABadReadPageReleasesTheCollectionPageAndTheNextSnapshot()
        {
            using var log = new Log();
            using var db = Open(log, false);
            db.GetCollection("first").Insert(new BsonDocument { ["_id"] = 1 });
            db.GetCollection("another").Insert(new BsonDocument { ["_id"] = 1 });
            db.WaitForLog();
            Assert.True(db.BeginTrans());
            Assert.NotNull(db.GetCollection("first").FindById(1));
            var monitor = Field(Engine(db), "_monitor");
            var tx = Invoke(monitor, "GetThreadTransaction");
            var read = ((IDictionary)Field(tx, "_snapshots")).Values.Cast<object>().Single();
            var page = ((IEnumerable)ValueOf(read, "LocalPages")).Cast<object>().First();
            var collection = ValueOf(ValueOf(read, "CollectionPage"), "Buffer");
            var shares = collection.GetType().GetField("ShareCounter")!;
            Assert.Equal(1, (int)shares.GetValue(collection)!);
            db.GetCollection("another").Insert(new BsonDocument { ["_id"] = 2 });
            Invoke(ValueOf(page, "Buffer"), "Release");
            var error = Assert.Throws<Exception>(() => db.Rollback());
            Assert.Contains("share counter must be > 0", error.Message);
            Assert.Equal(0, (int)shares.GetValue(collection)!);
            AssertCollectionReleased(db);
            Assert.Null(Invoke(monitor, "GetThreadTransaction"));
            Assert.Equal(1, db.GetCollection("another").Count());
        }

        [Fact]
        public void ClosingOnAnotherThreadDiscardsThePendingWriteWithoutExitingItsLock()
        {
            var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using var db = new LiteDatabase(file);
                db.CheckpointSize = 0;
                var rows = db.GetCollection("entries");
                rows.Insert(new BsonDocument { ["_id"] = 1, ["text"] = "saved" });
                db.WaitForLog();
                Assert.True(db.BeginTrans());
                Assert.True(rows.Update(new BsonDocument { ["_id"] = 1, ["text"] = "pending" }));
                var engine = Engine(db);
                var monitor = Field(engine, "_monitor");
                var transaction = Invoke(monitor, "GetThreadTransaction");
                Exception? failure = null;
                var closer = new Thread(() => failure = Record.Exception(db.Dispose));
                closer.Start();
                Assert.True(closer.Join(TimeSpan.FromSeconds(10)));
                Assert.Null(failure);
                Assert.True((bool)Field(engine, "_disposed"));
                Assert.Equal("Disposed", ValueOf(transaction, "State").ToString());
                Assert.Empty((IDictionary)Field(monitor, "_transactions"));
                using var reopened = new LiteDatabase(file);
                Assert.Equal("saved", reopened.GetCollection("entries").FindById(1)["text"].AsString);
            }
            finally { File.Delete(file); }
        }

        [Fact]
        public void ACheckpointDetachesAPageStillInUseAndTheNextReaderGetsTheNewHeader()
        {
            using var log = new Log();
            using var db = Open(log, false);
            var disk = Field(Engine(db), "_disk");
            var cache = Field(disk, "_cache");
            using var reader = (IDisposable)Invoke(disk, "GetReader");
            var held = ReadData(reader, 0);
            try
            {
                var previous = BytesOf(held);
                db.GetCollection("first").Insert(new BsonDocument { ["_id"] = 1 });
                db.Checkpoint();
                Assert.Equal(0, (int)ValueOf(cache, "PagesInUse"));
                var current = ReadData(reader, 0);
                try
                {
                    Assert.NotSame(held, current);
                    Assert.False(previous.SequenceEqual(BytesOf(current)));
                }
                finally { Invoke(current, "Release"); }
                db.GetCollection("second").Insert(new BsonDocument { ["_id"] = 2 });
                db.Checkpoint();
                Assert.Equal(previous, BytesOf(held));
                Assert.Equal(1, db.GetCollection("first").Count());
                Assert.Equal(1, db.GetCollection("second").Count());
            }
            finally { Invoke(held, "Release"); }
        }

        [Fact]
        public void AWriterWaitingThroughACheckpointKeepsItsNumberAndBothWritesReopen()
        {
            var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
            try
            {
                int waiting, later;
                using (var db = new LiteDatabase(file))
                {
                    db.CheckpointSize = 0;
                    var rows = db.GetCollection("entries");
                    rows.Insert(new BsonDocument { ["_id"] = 1 });
                    var engine = Engine(db);
                    var wal = Field(engine, "_walIndex");
                    var gate = (ReaderWriterLockSlim)Field(Field(engine, "_locker"), "_transaction");
                    Task write;
                    gate.EnterWriteLock();
                    try
                    {
                        write = Task.Run(() => rows.Insert(new BsonDocument { ["_id"] = 2 }));
                        Assert.True(SpinWait.SpinUntil(() => gate.WaitingReadCount > 0, TimeSpan.FromSeconds(5)));
                        waiting = (int)ValueOf(wal, "LastTransactionID");
                        db.Checkpoint();
                    }
                    finally { gate.ExitWriteLock(); }
                    write.GetAwaiter().GetResult();
                    rows.Insert(new BsonDocument { ["_id"] = 3 });
                    later = (int)ValueOf(wal, "LastTransactionID");
                    db.WaitForLog();
                }
                using var reopened = new LiteDatabase(file);
                var read = reopened.GetCollection("entries");
                Assert.Equal(new[] { 1, 2, 3 }, read.FindAll().Select(d => d["_id"].AsInt32).OrderBy(x => x));
                Assert.Equal(waiting + 1, later);
            }
            finally { File.Delete(file); }
        }
    }
}
