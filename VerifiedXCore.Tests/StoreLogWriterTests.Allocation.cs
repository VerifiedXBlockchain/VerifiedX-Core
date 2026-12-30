using System;
using System.Collections;
using System.IO;
using System.Threading;
using LiteDB;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class StoreLogWriterTests
    {
        private static BsonDocument OnePage(int key, string note) =>
            new() { ["_id"] = key, ["note"] = note, ["data"] = new string('v', 5000) };

        [Fact]
        public void ANewFreePageStaysUnderTheHeaderLockUntilLogConfirmation()
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.CheckpointSize = 0;
            var rows = db.GetCollection("older");
            rows.Insert(OnePage(1, "one"));
            db.Checkpoint();
            var engine = Engine(db);
            var header = Field(engine, "_header");
            var index = (ReaderWriterLockSlim)Field(Field(engine, "_walIndex"), "_indexLock");
            Assert.Equal(uint.MaxValue, (uint)ValueOf(header, "FreeEmptyPageList"));

            // Hold just the last step in commit. A new allocation takes the
            // header lock before it can see the newly returned page.
            Exception? failed = null;
            var writer = new Thread(() => failed = Record.Exception(() => Assert.True(rows.Delete(1)))) { IsBackground = true };
            index.EnterReadLock();
            try
            {
                writer.Start();
                Assert.True(SpinWait.SpinUntil(() => index.WaitingWriteCount == 1, TimeSpan.FromSeconds(10)));
                Assert.InRange((uint)ValueOf(header, "FreeEmptyPageList"), 1u, uint.MaxValue - 1);
                var entered = Monitor.TryEnter(header);
                if (entered) Monitor.Exit(header);
                Assert.False(entered);
            }
            finally
            {
                index.ExitReadLock();
                Assert.True(writer.Join(TimeSpan.FromSeconds(10)));
            }
            Assert.Null(failed);
            db.GetCollection("current").Insert(OnePage(2, "two"));
            db.WaitForLog();
            Assert.Equal("two", db.GetCollection("current").FindById(2)["note"].AsString);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void AWriterCanUseAPageReturnedByAnotherCollection(bool afterStart, bool rollback)
        {
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            var file = Path.Combine(folder.FullName, "rows.db");
            try
            {
                using (var db = new LiteDatabase(file))
                {
                    db.CheckpointSize = 0;
                    var current = db.GetCollection("current");
                    var older = db.GetCollection("older");
                    current.EnsureIndex("note");
                    current.Insert(OnePage(1, "first"));
                    older.Insert(OnePage(2, "second"));
                    older.Insert(OnePage(5, "kept"));
                    db.Checkpoint();

                    void ReleasePage()
                    {
                        Assert.True(older.Delete(2));
                        db.WaitForLog();
                    }

                    if (!afterStart) ReleasePage();
                    Assert.True(db.BeginTrans());
                    try
                    {
                        Assert.True(current.Update(OnePage(1, "changed")));
                        var active = Invoke(Field(Engine(db), "_monitor"), "GetThreadTransaction");
                        var snapshot = ((IDictionary)Field(active, "_snapshots"))["current"]!;
                        var version = ValueOf(snapshot, "ReadVersion");
                        if (afterStart)
                        {
                            // Start the older snapshot on a different data page.
                            Assert.Equal("kept", older.FindById(5)["note"].AsString);
                            Exception? failed = null;
                            var writer = new Thread(() => failed = Record.Exception(ReleasePage)) { IsBackground = true };
                            writer.Start();
                            Assert.True(writer.Join(TimeSpan.FromSeconds(10)));
                            Assert.Null(failed);
                            Assert.NotEqual(version, ValueOf(Field(Engine(db), "_walIndex"), "CurrentReadVersion"));
                        }

                        var header = Field(Engine(db), "_header");
                        var first = (uint)ValueOf(header, "FreeEmptyPageList");
                        Assert.InRange(first, 1u, uint.MaxValue - 1);
                        if (afterStart)
                        {
                            var reader = ((IDictionary)Field(active, "_snapshots"))["older"]!;
                            Assert.False(((IDictionary)Field(reader, "_localPages")).Contains(first));
                        }
                        current.Insert(OnePage(3, "another"));
                        Assert.NotEqual(first, (uint)ValueOf(header, "FreeEmptyPageList"));
                        Assert.NotEqual(0u, (uint)ValueOf(header, "FreeEmptyPageList"));
                        Assert.Equal(version, ValueOf(snapshot, "ReadVersion"));
                        if (afterStart) Assert.Equal("second", older.FindById(2)["note"].AsString);
                        Assert.True(rollback ? db.Rollback() : db.Commit());
                    }
                    finally { db.Rollback(); }
                    db.WaitForLog();
                }

                using var reopened = new LiteDatabase(file);
                var rows = reopened.GetCollection("current");
                Assert.Equal(rollback ? 1 : 2, rows.Count());
                Assert.Equal(1, rows.FindOne(Query.EQ("note", rollback ? "first" : "changed"))["_id"].AsInt32);
                Assert.Equal(!rollback, rows.Exists(Query.EQ("note", "another")));
                Assert.Equal(1, reopened.GetCollection("older").Count());
                Assert.Equal("kept", reopened.GetCollection("older").FindById(5)["note"].AsString);
                reopened.GetCollection("older").Insert(OnePage(4, "reused"));
                reopened.Checkpoint();
                Assert.Equal("reused", reopened.GetCollection("older").FindById(4)["note"].AsString);
            }
            finally { folder.Delete(recursive: true); }
        }
    }
}
