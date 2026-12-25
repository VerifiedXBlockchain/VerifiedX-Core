using System;
using System.IO;
using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A store that a test opens itself. LiteDB's own close throws ("queue should be empty after wait() call") when it meets
    /// its log writer at work, which happens by chance: this one waits for the writer first, as the node does. For a store
    /// the node opened there is StoreCheckpoint.Release.
    /// </summary>
    internal sealed class TestStore : LiteDatabase
    {
        public TestStore(string connection, BsonMapper? mapper = null) : base(connection, mapper) { }
        public TestStore(ConnectionString connection, BsonMapper? mapper = null) : base(connection, mapper) { }
        public TestStore(Stream stream) : base(stream) { }

        protected override void Dispose(bool disposing)
        {
            if (disposing) StoreCheckpoint.WaitForWriterToEnd(this, TimeSpan.FromSeconds(10));
            base.Dispose(disposing);
        }
    }
}
