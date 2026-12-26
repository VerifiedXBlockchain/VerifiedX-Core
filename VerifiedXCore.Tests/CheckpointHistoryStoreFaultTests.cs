using System;
using System.IO;
using System.Linq;
using System.Reflection;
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
    /// A write the store made and then threw for (LiteDB's checkpoint of its log after the commit) is swallowed by the Safe
    /// writers: the row is stored, but the object kept for a rollback by id has none, so that rollback leaves the row behind,
    /// and a state built again then holds a row the stored commitment never had. A node counts such a write as an incomplete
    /// apply; the random histories end as no result on one (see CheckpointAccumulatorTests.History), never as a difference.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointHistoryStoreFaultTests
    {
        [Fact]
        public void AnInsertThatWasStoredThenThrew_IsLeftBehindByTheTestsRollback_AndOnlyTheWholeBuildMoves()
        {
            using var fixture = new CheckpointAccumulatorTests();
            const long c = 640;
            void Start(long h) { using (StateWriteContext.WritingAt(h)) CheckpointCommitment.OnBlockStart(new Block { Height = h }); }
            Start(c + 1);
            var stored = CheckpointCommitment.At(c)!;
            Assert.Equal(CheckpointCommitment.Compute(c, stored.Previous).Commitment, stored.Commitment);

            // Block c + 1 adds an account. LiteDB's log checkpoint after the commit throws the message its writer race throws.
            var db = DbContext.DB_AccountStateTrei;
            var trei = StateData.GetAccountStateTrei();
            var added = new AccountStateTrei { Key = "xNew", Balance = 5M };
            int lost;
            using (var scope = new DbExtensions.FailureScope(DbContext.RSRV_ASTATE_TREI))
            {
                using (StateWriteContext.WritingAt(c + 1)) ThrowAfterTheNextCommit(db, () => trei.InsertSafe(added));
                lost = scope.Count;
            }
            Assert.Equal(1, lost);                                               // a node counts it: the block's apply is incomplete (UpdateTreis)
            Assert.Equal(0, added.Id);                                           // what the test's history logs for its rollback
            Assert.NotNull(trei.FindOne(x => x.Key == "xNew"));                  // and the row is there

            // The test's rollback of block c + 1 looks the row up by that id, finds none, and goes on (History.PutBack).
            Assert.Null(trei.FindById(added.Id));
            // Block c + 1 starts again: the commitment is the one stored, and the test compares it with the state as it is now.
            Start(c + 1);
            Assert.Equal(stored.Commitment, CheckpointCommitment.At(c)!.Commitment);
            Assert.NotEqual(CheckpointCommitment.Compute(c, stored.Previous).Commitment, stored.Commitment);   // the "value difference"

            trei.Delete(trei.FindOne(x => x.Key == "xNew").Id);                  // the rollback the test meant
            Assert.Equal(CheckpointCommitment.Compute(c, stored.Previous).Commitment, stored.Commitment);      // the kept value was right
        }

        /// <summary>Makes LiteDB's own check in DiskWriterQueue.Wait fail at the checkpoint after the next commit: a page queued with a writer said to be running.</summary>
        private static void ThrowAfterTheNextCommit(LiteDatabase db, Action write)
        {
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            object Get(object o, string n) => o.GetType().GetField(n, f)?.GetValue(o) ?? o.GetType().GetProperty(n, f)!.GetValue(o)!;
            var engine = Get(db, "_engine");
            if (engine is StoreRoom) engine = Get(engine, "_store");
            var queue = Get(Get(engine, "_disk"), "Queue");
            queue.GetType().GetMethod("Wait")!.Invoke(queue, null);
            System.Threading.SpinWait.SpinUntil(() => (int)Get(queue, "_running") == 0);
            var running = queue.GetType().GetField("_running", f)!;
            var pragmas = Get(Get(engine, "_header"), "Pragmas");
            var size = pragmas.GetType().GetField("<Checkpoint>k__BackingField", f)!;
            var before = size.GetValue(pragmas);
            running.SetValue(queue, 1); size.SetValue(pragmas, 1);              // the writer that finished late still holds the flag
            try { write(); }
            finally { size.SetValue(pragmas, before); running.SetValue(queue, 0); queue.GetType().GetMethod("Run")!.Invoke(queue, null); }
        }
    }
}
