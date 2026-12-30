using System;
using System.IO;
using System.Threading;
using LiteDB;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class StoreLogWriterTests
    {
        [Theory]
        [InlineData("create")]
        [InlineData("drop")]
        [InlineData("rename")]
        public void OpeningACollectionUsesTheVersionOfItsPublishedPage(string change)
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.CheckpointSize = 0;
            var rows = db.GetCollection("current");
            var pair = new[] { OnePage(1, "first"), OnePage(2, "second") };
            if (change == "drop") rows.Insert(pair);
            if (change == "rename") db.GetCollection("previous").Insert(pair);
            db.Checkpoint();

            var engine = Engine(db);
            var header = Field(engine, "_header");
            var index = (ReaderWriterLockSlim)Field(Field(engine, "_walIndex"), "_indexLock");
            var transactions = (ReaderWriterLockSlim)Field(Field(engine, "_locker"), "_transaction");
            var timeout = TimeSpan.FromSeconds(10);
            void Publish()
            {
                if (change == "drop") Assert.True(db.DropCollection("current"));
                else if (change == "rename") Assert.True(db.RenameCollection("previous", "current"));
                else Assert.Equal(2, rows.Insert(pair));
            }

            void Open(bool write)
            {
                Assert.True(db.BeginTrans());
                try
                {
                    // Deleting an absent row opens a write snapshot without creating a collection.
                    if (write) Assert.False(rows.Delete(3));
                    var first = rows.FindById(1);
                    var second = rows.FindById(2);
                    if (change == "drop")
                    {
                        Assert.Null(first);
                        Assert.Null(second);
                    }
                    else
                    {
                        Assert.Equal("first", first["note"].AsString);
                        Assert.Equal("second", second["note"].AsString);
                    }
                }
                finally { db.Rollback(); }
            }

            Exception? publishing = null, reading = null, writing = null;
            var publisher = new Thread(() => publishing = Record.Exception(Publish)) { IsBackground = true };
            var reader = new Thread(() => reading = Record.Exception(() => Open(false))) { IsBackground = true };
            var writer = new Thread(() => writing = Record.Exception(() => Open(true))) { IsBackground = true };
            // Pause confirmation with the change already in the header. Both
            // callers must wait for that change before opening their snapshots.
            index.EnterReadLock();
            try
            {
                publisher.Start();
                Assert.True(SpinWait.SpinUntil(() => index.WaitingWriteCount == 1, timeout));
                Assert.Equal(change == "drop", (uint)Invoke(header, "GetCollectionPageID", "current") == uint.MaxValue);
                reader.Start();
                writer.Start();
                Assert.True(SpinWait.SpinUntil(() => !reader.IsAlive || !writer.IsAlive ||
                    (transactions.CurrentReadCount == 3 && reader.ThreadState.HasFlag(ThreadState.WaitSleepJoin)
                        && writer.ThreadState.HasFlag(ThreadState.WaitSleepJoin)), timeout));
                Assert.True(reader.IsAlive);
                Assert.True(writer.IsAlive);
            }
            finally
            {
                index.ExitReadLock();
                foreach (var thread in new[] { publisher, reader, writer })
                    if (thread.IsAlive) Assert.True(thread.Join(timeout));
            }
            Assert.Null(publishing);
            Assert.Null(reading);
            Assert.Null(writing);
            Assert.Equal(0, transactions.CurrentReadCount);
        }
    }
}
