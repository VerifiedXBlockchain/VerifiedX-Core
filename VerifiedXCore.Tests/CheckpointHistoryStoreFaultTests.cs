using System;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The checkpoint of a store's log after a commit can fail (a full or failing disk) with the commit already in the log. The
    /// write then returns as stored (StoreRoom): it is not counted as a lost write of the block, the object kept for a rollback by
    /// id has its id, and that rollback takes the row back, so a state built again holds what the stored commitment holds.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointHistoryStoreFaultTests
    {
        [Fact]
        public void AnInsertWhoseCheckpointFailsAfterItsCommit_IsNotCountedLost_AndARollbackByItsIdTakesItBack()
        {
            using var fixture = new CheckpointAccumulatorTests();
            var original = DbContext.DB_AccountStateTrei;
            using var data = new CheckpointData();
            using var log = new MemoryStream();
            using var db = new LiteDatabase(new StoreRoom(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log })), original.Mapper);
            DbContext.DB_AccountStateTrei = db;
            try { CheckHistory(data); }
            finally { DbContext.DB_AccountStateTrei = original; }
        }

        private static void CheckHistory(CheckpointData data)
        {
            const long c = 640;
            void Start(long h) { using (StateWriteContext.WritingAt(h)) CheckpointCommitment.OnBlockStart(new Block { Height = h }); }
            Start(c + 1);
            var stored = CheckpointCommitment.At(c)!;
            Assert.Equal(CheckpointCommitment.Compute(c, stored.Previous).Commitment, stored.Commitment);

            // Block c + 1 adds an account. Fail the data file flush in the checkpoint after the log commit.
            var db = DbContext.DB_AccountStateTrei;
            var trei = StateData.GetAccountStateTrei();
            var added = new AccountStateTrei { Key = "xNew", Balance = 5M };
            int lost;
            using (var scope = new DbExtensions.FailureScope(DbContext.RSRV_ASTATE_TREI))
            {
                db.CheckpointSize = 1;
                db.Checkpoint();
                data.FailNextFlush = true;
                using (StateWriteContext.WritingAt(c + 1)) trei.InsertSafe(added);
                Assert.True(data.Failed);
                lost = scope.Count;
            }
            Assert.Equal(0, lost);                                               // the commit is in the log: the block's apply is whole
            Assert.NotEqual(0, added.Id);                                        // what the test's history logs for its rollback
            Assert.NotNull(trei.FindOne(x => x.Key == "xNew"));                  // and the row is there

            // The test's rollback of block c + 1 looks the row up by that id and takes it back (History.PutBack).
            Assert.True(trei.Delete(added.Id));
            // Block c + 1 starts again: the commitment is the one stored, and the state as it is now gives it again.
            Start(c + 1);
            Assert.Equal(stored.Commitment, CheckpointCommitment.At(c)!.Commitment);
            Assert.Equal(CheckpointCommitment.Compute(c, stored.Previous).Commitment, stored.Commitment);
        }

        private sealed class CheckpointData : MemoryStream
        {
            public bool FailNextFlush;
            public bool Failed { get; private set; }

            public override void Flush()
            {
                if (FailNextFlush)
                {
                    FailNextFlush = false;
                    Failed = true;
                    throw new IOException("Test checkpoint data flush failed");
                }
                base.Flush();
            }
        }
    }
}
