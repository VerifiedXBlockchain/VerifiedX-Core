using System;
using System.IO;
using System.Linq;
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
