using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A store that a test opens itself. LiteDB's own close throws ("queue should be empty after wait() call") when it meets
    /// its log writer at work, which happens by chance: this one waits for the writer first, as the node does. For a store
    /// the node opened there is StoreCheckpoint.Release.
    ///
    /// It throws as well when the log writer is gone, which no wait helps: LiteDB can start a writer just as the one before
    /// it has emptied the queue, and one that finds it empty ends without giving its place up, so none follows it. That takes
    /// a commit that is held up for as long as a flush lasts, which in memory is no time at all. The writer is then started
    /// again here.
    ///
    /// LiteDB's own checkpoints are off, as in the node's stores: one inside a commit throws, also by chance, when it meets
    /// the log writer.
    /// </summary>
    internal sealed class TestStore : LiteDatabase
    {
        public TestStore(string connection, BsonMapper? mapper = null) : base(connection, mapper) => NoOwnCheckpoints();
        public TestStore(ConnectionString connection, BsonMapper? mapper = null) : base(connection, mapper) { if (!connection.ReadOnly) NoOwnCheckpoints(); }
        public TestStore(Stream stream) : base(stream) => NoOwnCheckpoints();

        private void NoOwnCheckpoints() { if (CheckpointSize != 0) CheckpointSize = 0; }

        /// <summary>How long the writer may take before it is taken for gone.</summary>
        internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(10);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StoreCheckpoint.WaitForWriterToEnd(this, Patience);
                if (StartWriterAgain()) StoreCheckpoint.WaitForWriterToEnd(this, Patience);
            }
            base.Dispose(disposing);
        }

        private bool StartWriterAgain()
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var disk = WatchedStore.EngineOf(this).GetType().GetField("_disk", any)!.GetValue(WatchedStore.EngineOf(this))!;
            var queue = (disk.GetType().GetProperty("Queue", any)?.GetValue(disk) ?? disk.GetType().GetField("Queue", any)?.GetValue(disk))!;
            FieldInfo Field(string name) => queue.GetType().GetField(name, any)!;
            lock (Field("_queue").GetValue(queue)!)
            {
                if ((int)Field("_running").GetValue(queue)! == 0 || Field("_task").GetValue(queue) is Task { IsCompletedSuccessfully: false }) return false;
                Field("_running").SetValue(queue, 0);
                queue.GetType().GetMethod("Run", any)!.Invoke(queue, null);
                return true;
            }
        }
    }
}
