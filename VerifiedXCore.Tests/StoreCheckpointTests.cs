using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// StoreCheckpoint moves the stores' logs between transactions, including within a block. What it does or cannot do
    /// never changes a block's verdict or marks its state incomplete, a write that must be on disk is, and a store that can
    /// no longer be relied on ends the node without a clean mark.
    /// </summary>
    [Collection("DbContextSequential")]
    public class StoreCheckpointTests : MembershipChainTestBase
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private readonly V _receiver = NewKey();
        private readonly bool _priorTimers = Globals.StopAllTimers;
        private readonly bool _priorWarden = Globals.IsWardenMonitoring;
        private readonly Action<int> _priorEnd = NodeShutdown.EndProcess;
        private readonly TimeSpan _priorPatience = StoreCheckpoint.Patience;
        private readonly long _priorWaiting = StoreCheckpoint.MostWaiting;
        private readonly (long Soon, long Most) _priorLengths = (StoreCheckpoint.SoonPages, StoreCheckpoint.MostPages);
        private readonly (long Due, long Long, TimeSpan Step, TimeSpan Durable, TimeSpan Again, TimeSpan Dead) _prior =
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.StepWait, StoreCheckpoint.DurableWait, StoreCheckpoint.AgainAfter, StoreCheckpoint.WriterDeadAfter);
        private readonly Func<string, long> _priorFree = StoreCheckpoint.FreeDiskBytes;
        private readonly TaskCompletionSource<int> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _filesAtTheEnd = "";

        private readonly Xunit.Abstractions.ITestOutputHelper _output;

        public StoreCheckpointTests(Xunit.Abstractions.ITestOutputHelper output)
        {
            _output = output;
            NodeShutdown.ResetForTests();
            NodeShutdown.EndProcess = code => { _filesAtTheEnd = CopyOfTheFiles(); _ended.TrySetResult(code); };
            Assert.True(Settings.RecordStartAsync().GetAwaiter().GetResult());
            StoreCheckpoint.DurableWait = TimeSpan.FromSeconds(1);
            StoreCheckpoint.ResetStepsForTests();
        }

        public override void Dispose()
        {
            StoreCheckpoint.BeforeCheckpointForTests = null;
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.StepWait, StoreCheckpoint.DurableWait, StoreCheckpoint.AgainAfter, StoreCheckpoint.WriterDeadAfter) = _prior;
            StoreCheckpoint.Patience = _priorPatience;
            StoreCheckpoint.MostWaiting = _priorWaiting;
            (StoreCheckpoint.SoonPages, StoreCheckpoint.MostPages) = _priorLengths;
            StoreCheckpoint.FreeDiskBytes = _priorFree;
            (StateData.ApplyStepForTests, StateData.TxApplyForTests) = (null, null);
            NodeShutdownTests.LetTheExitEnd();
            NodeShutdown.EndProcess = _priorEnd;
            NodeShutdown.ResetForTests();
            Globals.StopAllTimers = _priorTimers;
            Globals.IsWardenMonitoring = _priorWarden;
            base.Dispose();
            try { if (_filesAtTheEnd != "") Directory.Delete(_filesAtTheEnd, true); } catch { }
        }

        // ── Stores and their files ───────────────────────────────────────────────────────────────

        private static object Get(object o, string name) => o.GetType().GetField(name, Any)?.GetValue(o) ?? o.GetType().GetProperty(name, Any)!.GetValue(o)!;
        private static object Disk(LiteDatabase db) => Get(StoreCheckpoint.EngineOf(db), "_disk");

        /// <summary>The pages of the store that wait to be written.</summary>
        internal static int WaitingPages(LiteDatabase db) => (int)Get(Get(Disk(db), "Queue"), "Length");

        /// <summary>The store's log writer is held up: what is committed from here on stays queued until the returned action.</summary>
        internal static Action HoldTheLogWriter(LiteDatabase db, bool active = true)
        {
            var queue = Get(Disk(db), "Queue");
            var running = queue.GetType().GetField("_running", Any)!;
            queue.GetType().GetMethod("Wait", Any)!.Invoke(queue, null);
            Assert.True(SpinWait.SpinUntil(() => (int)running.GetValue(queue)! == 0, 10_000));
            // A slow writer still has a live task. For the old checkpoint and disposal cases
            // use an ended task with the flag set. LiteDB waits for the task before checking the queue.
            var task = queue.GetType().GetField("_task", Any)!;
            var busy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            task.SetValue(queue, active ? busy.Task : Task.CompletedTask);
            running.SetValue(queue, 1);
            return () => { busy.TrySetResult(true); running.SetValue(queue, 0); queue.GetType().GetMethod("Run", Any)!.Invoke(queue, null); };
        }

        /// <summary>The log writer has written its last page and not given it back yet, until the returned action.</summary>
        private static Action HoldAWrittenPage(LiteDatabase db)
        {
            var page = ((IDictionary)Get(Get(Disk(db), "Cache"), "_readable")).Values.Cast<object>().First();
            var shared = page.GetType().GetField("ShareCounter", Any)!;
            shared.SetValue(page, (int)shared.GetValue(page)! + 1);
            return () => shared.SetValue(page, (int)shared.GetValue(page)! - 1);
        }

        private static string FileOf(string name) => Path.Combine(GetPathUtility.GetDatabasePath(), name);
        private static string LogOf(string file) => file.Replace(".db", "-log.db");
        private static long LogPages(string file) => File.Exists(LogOf(file)) ? new FileInfo(LogOf(file)).Length / 8192 : 0;

        private static string CopyOfTheFiles()
        {
            var copy = Path.Combine(Path.GetTempPath(), $"checkpoint_copy_{Guid.NewGuid():N}");
            Directory.CreateDirectory(copy);
            foreach (var file in Directory.GetFiles(GetPathUtility.GetDatabasePath(), "*.db"))
            {
                using var from = new FileStream(file, System.IO.FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var to = File.Create(Path.Combine(copy, Path.GetFileName(file)));
                from.CopyTo(to);
            }
            return copy;
        }

        private bool MarkedCleanAtTheEnd()
        {
            using var db = new LiteDatabase(Path.Combine(_filesAtTheEnd, DbContext.RSRV_DB_SETTINGS));
            return db.GetCollection(DbContext.RSRV_SETTINGS).FindAll().Single()["CorrectShutdown"].AsBoolean;
        }

        private async Task<int> Ended()
        {
            Assert.Same(_ended.Task, await Task.WhenAny(_ended.Task, Task.Delay(TimeSpan.FromSeconds(90))));
            return await _ended.Task;
        }

        private VfxTx Transfer(long nonce = 0)
        {
            var sender = Casters[0];
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = _receiver.Address, Amount = 1.0M, Fee = 0, Nonce = nonce,
                TransactionType = TransactionType.TX, Data = "[\"memo\"]",
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        private decimal Received() => StateData.GetSpecificAccountStateTrei(_receiver.Address)?.Balance ?? 0M;
        private static ILiteCollection<BsonDocument> Rows(LiteDatabase db) => db.GetCollection("checkpoint_rows");
        private static BsonDocument Row(int id, int v) => new() { ["_id"] = id, ["V"] = v, ["Pad"] = new string('x', 200) };
        private static void Commits(LiteDatabase db, int count) { for (var i = 0; i < count; i++) Rows(db).Upsert(Row(i % 50, i)); }

        /// <summary>Returns once the log writer is done, not when so many pages are in the file: a step of a short log does not wait for it.</summary>
        private static void AllWritten(LiteDatabase db) => Assert.Null(StoreCheckpoint.OnDisk(db, TimeSpan.FromSeconds(60)));

        // ── A write that is left open ────────────────────────────────────────────────────────────

        /// <summary>A thread of its own that begins a write to the store and does not end it, until the returned action undoes it.</summary>
        private static Action LeaveAWriteOpen(LiteDatabase db)
        {
            using var begun = new ManualResetEventSlim();
            var end = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                db.BeginTrans();
                db.GetCollection("left_open").Upsert(Row(1, 1));
                begun.Set();
                end.Wait();
                try { db.Rollback(); } catch (Exception) { }                                 // the node may have closed it
            }) { IsBackground = true };
            thread.Start();
            Assert.True(begun.Wait(10_000));
            return () => { end.Set(); thread.Join(10_000); };
        }

        /// <summary>
        /// Makes the apply of the next block with a transfer go on on another thread than it began on: it finds the accounts being written to, and waits.
        /// </summary>
        private static void TheApplyChangesThreads() =>
            StateData.TxApplyForTests = _ =>
            {
                StateData.TxApplyForTests = null;
                TheAccountsAreWrittenTo();
            };

        /// <summary>Another thread writes to the accounts from now on, for a tenth of a second.</summary>
        private static void TheAccountsAreWrittenTo()
        {
            using var held = new ManualResetEventSlim();
            new Thread(() => StateData.GetAccountStateTrei().Command(() => { held.Set(); Thread.Sleep(100); })) { IsBackground = true }.Start();
            Assert.True(held.Wait(10_000));
        }

        /// <summary>What is awaited under it goes on on one of its two threads and then on the other, in turns.</summary>
        private sealed class TwoThreads : SynchronizationContext, IDisposable
        {
            private readonly System.Collections.Concurrent.BlockingCollection<Action>[] _work = { new(), new() };
            private readonly Thread[] _threads;
            private int _turn;
            public TwoThreads()
            {
                _threads = _work.Select(work => new Thread(() =>
                {
                    SetSynchronizationContext(this);
                    foreach (var one in work.GetConsumingEnumerable()) one();
                    foreach (var store in DbContext.Stores()) try { store.Db.Rollback(); } catch (Exception) { }     // what a test left open
                }) { IsBackground = true }).ToArray();
                foreach (var thread in _threads) thread.Start();
            }
            public override void Post(SendOrPostCallback go, object? state)
            {
                lock (_work)
                {
                    if (!_work[0].IsAddingCompleted)
                    {
                        _work[++_turn % 2].Add(() => go(state));
                        return;
                    }
                }
                // The exit task can finish just after it signalled the test. Let its continuation
                // run on the pool once the two threads stop taking work.
                base.Post(go, state);
            }
            public Task<T> Run<T>(Func<Task<T>> work)
            {
                var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                Post(async _ => { try { done.SetResult(await work()); } catch (Exception ex) { done.SetException(ex); } }, null);
                return done.Task;
            }
            public void Dispose()
            {
                lock (_work) foreach (var work in _work) work.CompleteAdding();
                foreach (var thread in _threads) thread.Join(10_000);
            }
        }

        [Fact]
        public async Task AShutdownContinuationPostedAfterTheTestThreadsStop_StillRuns()
        {
            var two = new TwoThreads();
            two.Dispose();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            two.Post(_ => done.SetResult(true), null);
            Assert.Same(done.Task, await Task.WhenAny(done.Task, Task.Delay(10_000)));
        }

        /// <summary>
        /// What LiteDB could neither commit nor undo stays open, and takes all that its thread writes after it with it, though each write returns. A
        /// block whose apply leaves one is not counted as applied, and the node ends and restores its state at the next start.
        /// </summary>
        [Fact]
        public async Task ABlockWhoseApplyLeavesAWriteOpen_IsNotCountedAsApplied_AndTheNodeEnds()
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            var before = StateData.StateAppliedThrough;
            Globals.IsWardenMonitoring = true;
            StateData.ApplyStepForTests = _ => { DbContext.DB_DNR.BeginTrans(); Commits(DbContext.DB_DNR, 1); };
            var block = Relayed(NextBlock(null, null, Transfer()));
            var thread = new Thread(() =>
            {
                BlockValidatorService.ValidateBlock(block, false).GetAwaiter().GetResult();
                try { DbContext.DB_DNR.Rollback(); } catch (Exception) { }
            });
            thread.Start();
            Assert.True(thread.Join(60_000));
            Assert.Equal(before, StateData.StateAppliedThrough);
            Assert.False(StateTreiStatusService.IsSynced());
            Assert.Equal(1, await Ended());                                             // a warden may start it again
            Assert.False(MarkedCleanAtTheEnd());
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task AnUnreadableStatusIsAnsweredLocally_EvenBesideAnOpenWrite(bool open, bool held)
        {
            await Start();
            Assert.True(StateTreiStatusService.SetSynced(Tip));
            var db = DbContext.DB_AccountStateTrei;
            var restore = ProbationWhileRunningTests.DamageTheRecord();
            ProbationWhileRunningTests.StartAgain();
            try
            {
                if (held) StateTreiStatusService.SetFailed("still held");
                if (open) Assert.True(db.BeginTrans());
                try
                {
                    if (open) StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = "open", Balance = 1M });
                    Assert.Equal(open, StoreCheckpoint.HasWriteOpenHere(db));
                    using var watch = NodeStateFaultException.Watching();
                    Assert.True(StateTreiStatusService.GetStatus()?.IncompleteApply);
                    if (held) Assert.Equal("still held", StateTreiStatusService.GetStatus()?.LastFailureReason);
                    Assert.True(StateTreiStatusService.CannotBeRead()); // tries to write a held mark, reading the old stops first
                    Assert.Null(watch.Seen);
                }
                finally { if (open) db.Rollback(); }

                // A normal query still reports the same unreadable field to its caller.
                using var other = NodeStateFaultException.Watching();
                Assert.ThrowsAny<Exception>(() => db.GetCollection<StateTreiStatus>("state_trei_status").FindById(1));
                Assert.NotNull(other.Seen);
            }
            finally
            {
                restore();
                if (held) Assert.True(StateTreiStatusService.WriteBeforeStop());
            }
            ProbationWhileRunningTests.StartAgain();
            Assert.Equal(!held, StateTreiStatusService.IsSynced());
            if (held) Assert.Equal("still held", StateTreiStatusService.GetStatus()?.LastFailureReason);
        }

        /// <summary>
        /// The state's record is kept in the accounts' store. When the write left open is in that one, the record of it does not join it: it is
        /// on disk when the process ends, with the write still open. The same after an apply that threw.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWriteLeftOpenAmongTheAccounts_DoesNotTakeTheRecordOfItAway(bool throws)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            Globals.IsWardenMonitoring = true;
            StateData.ApplyStepForTests = _ =>
            {
                DbContext.DB_AccountStateTrei.BeginTrans();
                StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = "left-open", Balance = 1M });
                Assert.True(StateTreiStatusService.IsSynced());                         // read before, on this thread
                if (throws) throw new IOException("the apply stops here");
            };
            var block = Relayed(NextBlock(null, null, Transfer()));
            using var ended = new ManualResetEventSlim();
            var syncedHere = true;
            var thread = new Thread(() =>
            {
                BlockValidatorService.ValidateBlock(block, false).GetAwaiter().GetResult();
                syncedHere = StateTreiStatusService.IsSynced();
                ended.Wait(100_000);
                try { DbContext.DB_AccountStateTrei.Rollback(); } catch (Exception) { }
            });
            thread.Start();
            try
            {
                Assert.Equal(1, await Ended());                                         // a warden may start it again
                Assert.False(MarkedCleanAtTheEnd());
                using var reopened = new LiteDatabase(Path.Combine(_filesAtTheEnd, DbContext.RSRV_DB_ASTATE_TREI));
                Assert.Null(reopened.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI).FindOne(x => x.Key == "left-open"));
                var record = reopened.GetCollection<StateTreiStatus>("state_trei_status").FindAll().Single();
                Assert.Equal((false, true), (record.IsSynced, record.IncompleteApply == true));
                Assert.True(record.WriterFailed == true);
            }
            finally { ended.Set(); Assert.True(thread.Join(60_000)); }
            Assert.False(syncedHere);
        }

        /// <summary>
        /// The same where the apply went on on another thread after it, and where it came back to the first one: a write left open on the
        /// thread between is on neither the first nor the last, and the thread is looked at before the apply leaves it.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task AWriteLeftOpenOnAThreadTheApplyLeft_IsSeen(int leftOpenOn)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            Globals.IsWardenMonitoring = true;
            var before = StateData.StateAppliedThrough;
            var threads = new List<int>();
            void At(int which)
            {
                threads.Add(Environment.CurrentManagedThreadId);
                if (which != leftOpenOn) return;
                DbContext.DB_DNR.BeginTrans();
                Commits(DbContext.DB_DNR, 1);
            }
            StateData.ApplyStepForTests = _ => { At(1); };
            StateData.TxApplyForTests = _ => { if (threads.Count == 2) At(2); TheAccountsAreWrittenTo(); if (threads.Count == 1) threads.Add(0); };
            using var two = new TwoThreads();
            var block = Relayed(NextBlock(null, null, Transfer(0), Transfer(1)));
            var ended = await two.Run(async () => { await BlockValidatorService.ValidateBlock(block, false); return 0; });
            _output.WriteLine(string.Join(" ", threads));
            Assert.Equal(before, StateData.StateAppliedThrough);
            Assert.False(StateTreiStatusService.IsSynced());
            Assert.Equal(1, await Ended());                                             // a warden may start it again
            Assert.False(MarkedCleanAtTheEnd());
        }

        /// <summary>A write of another thread is none of the block's, however long it stands still: the block is applied and the node goes on.</summary>
        [Fact]
        public async Task AWriteOfAnotherThreadThatStandsStill_IsNotTakenForTheBlocks()
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            var end = LeaveAWriteOpen(DbContext.DB_vBTC);
            try
            {
                TheApplyChangesThreads();
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
                Assert.Equal(Tip, StateData.StateAppliedThrough);
                await Task.Delay(3_000);
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
                Assert.True(StateTreiStatusService.IsSynced());
                Assert.False(NodeShutdown.Stopping || _ended.Task.IsCompleted);
            }
            finally { end(); }
        }

        /// <summary>Reserve transactions that fall due are settled after the block's apply: a write left open there is seen as one of the apply is.</summary>
        [Fact]
        public async Task ASettlementThatLeavesAWriteOpen_EndsTheNode()
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            Globals.IsWardenMonitoring = true;
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = "due-payment", FromAddress = Casters[0].Address, ToAddress = _receiver.Address, Amount = 1M, Height = 1, ConfirmTimestamp = 1,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            });
            StateData.SettleRowForTests = _ => { DbContext.DB_DNR.BeginTrans(); Commits(DbContext.DB_DNR, 1); };
            using var two = new TwoThreads();
            try { await two.Run(async () => { await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false); return 0; }); }
            finally { StateData.SettleRowForTests = null; }
            // The shutdown also posts to these threads. Wait for it even when an assertion fails.
            int exit;
            try
            {
                Assert.False(StateTreiStatusService.IsSynced());
                Assert.Contains("were settled", StateTreiStatusService.GetStatus()!.LastFailureReason);
                Assert.True(StateTreiStatusService.GetStatus()!.WriterFailed == true);
            }
            finally { exit = await Ended(); }
            Assert.Equal(1, exit);
            Assert.False(MarkedCleanAtTheEnd());
        }

        /// <summary>
        /// Background work writes to the state's stores beside the blocks: single writes one after the other, and one transaction that goes on for as long
        /// as the test, for which another write waits. None of them is taken for one that was left, a hundred blocks long.
        /// </summary>
        [Fact]
        public async Task WritesOfBackgroundWork_BesideAHundredBlocks_CountForNothing()
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            using var stop = new CancellationTokenSource();
            long written = 0;
            var stores = new[] { DbContext.DB_AccountStateTrei, DbContext.DB_BtcAttest, DbContext.DB_vBTC, DbContext.DB_VBTCWithdrawalRequests };
            var writers = stores.Select(db => new Thread(() =>
            {
                for (var i = 0; !stop.IsCancellationRequested; i++) { Rows(db).Upsert(Row(i % 50, i)); Interlocked.Increment(ref written); Thread.Sleep(4); }
            })).Append(new Thread(() =>
            {
                IEnumerable<BsonDocument> Slowly() { for (var i = 0; !stop.IsCancellationRequested; i++) { Thread.Sleep(20); yield return new() { ["_id"] = i, ["Pad"] = new string('x', 3_000) }; } }
                DbContext.DB_Privacy.GetCollection("long_write").Insert(Slowly());
            })).Append(new Thread(() =>
            {
                Thread.Sleep(200);
                try { DbContext.DB_Privacy.GetCollection("long_write").Upsert(Row(-1, 1)); } catch (LiteException) { }   // it waits for a minute at the most
            })).ToList();
            writers.ForEach(t => { t.IsBackground = true; t.Start(); });
            try
            {
                long atLastTick = 0;
                for (var i = 0; i < 100; i++)
                {
                    if (i % 10 == 0) StoreCheckpoint.Tick();
                    if (i % 25 == 0) TheApplyChangesThreads();
                    Assert.True(await BlockValidatorService.ValidateBlock(Relayed(i % 25 == 0 ? NextBlock(null, null, Transfer(i / 25)) : NextBlock(null, null)), false));
                    Assert.Equal(Tip, StateData.StateAppliedThrough);
                    if (i % 10 == 9)
                    {
                        // Keep at least 101 writes between ticks even when the blocks finish quickly.
                        Assert.True(SpinWait.SpinUntil(() => Interlocked.Read(ref written) - atLastTick >= 101, 10_000), $"{written} writes");
                        atLastTick = Interlocked.Read(ref written);
                    }
                }
            }
            finally { stop.Cancel(); writers.ForEach(t => t.Join(10_000)); }
            Assert.True(written > 1_000, $"{written} writes");
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.Equal(4M, Received());
            Assert.False(NodeShutdown.Stopping || _ended.Task.IsCompleted);
        }

        /// <summary>
        /// A write to any store that is left open outside a block is found by the timer, once it was the same at three of its steps. A read may stay
        /// open for as long as it likes, and so may a write that goes on.
        /// </summary>
        [Fact]
        public async Task TheTimer_EndsTheNode_ForAWriteLeftOpen_NotForAReadOrAWriteThatGoesOn()
        {
            Commits(DbContext.DB_DNR, 50);
            using var read = Rows(DbContext.DB_DNR).FindAll().GetEnumerator();
            Assert.True(read.MoveNext());
            var goesOn = new Thread(() =>
            {
                DbContext.DB_Peers.BeginTrans();
                for (var i = 0; i < 6; i++) { DbContext.DB_Peers.GetCollection("long_write").Insert(new BsonDocument { ["_id"] = i, ["Pad"] = new string('x', 9_000) }); StoreCheckpoint.Tick(); }
                DbContext.DB_Peers.Rollback();
            });
            goesOn.Start();
            goesOn.Join();
            Assert.False(NodeShutdown.Stopping);
            read.Dispose();
            Globals.IsWardenMonitoring = true;
            var end = LeaveAWriteOpen(DbContext.DB_Peers);
            try
            {
                StoreCheckpoint.Tick();
                StoreCheckpoint.Tick();
                Assert.False(NodeShutdown.Stopping);
                StoreCheckpoint.Tick();
                Assert.Equal(1, await Ended());                                             // a warden may start it again
                Assert.False(MarkedCleanAtTheEnd());
            }
            finally { end(); }
        }

        [Fact]
        public void BlockCommits_AnOpenBatchMayReadAcrossThreeTicks()
        {
            var db = DbContext.DB_BtcAttest;
            StoreCheckpoint.DuePages = long.MaxValue;
            using var block = StoreRoom.ForABlock();
            Assert.True(db.BeginTrans());
            try
            {
                Rows(db).Insert(Row(1, 3));
                // The transaction is on this thread. The timer sees the same pages while
                // the block computes the next part of its update before writing again.
                var timer = new Thread(() => { for (var i = 0; i < 4; i++) StoreCheckpoint.Tick(); });
                timer.Start();
                timer.Join();
                // EndStateUnsure records the decision before the shutdown task sets Stopping.
                Assert.Null(typeof(NodeShutdown).GetField("_unsure", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null));
                Assert.False(NodeShutdown.Stopping);
                Rows(db).Insert(Row(2, 4));
                Assert.True(db.Commit());
            }
            finally { if (StoreCheckpoint.HasWriteOpenHere(db)) db.Rollback(); }
            Assert.Equal(new[] { 3, 4 }, Rows(db).FindAll().OrderBy(row => row["_id"].AsInt32).Select(row => row["V"].AsInt32));
        }

        [Fact]
        public async Task BlockCommits_AnAbandonedBatchIsWatchedAsSoonAsItsBlockEnds()
        {
            Globals.IsWardenMonitoring = true;
            Action undo;
            using (StoreRoom.ForABlock()) undo = LeaveAWriteOpen(DbContext.DB_BtcAttest);
            try
            {
                StoreCheckpoint.Tick();
                StoreCheckpoint.Tick();
                Assert.False(NodeShutdown.Stopping);
                StoreCheckpoint.Tick();
                Assert.Equal(1, await Ended());
                Assert.False(MarkedCleanAtTheEnd());
            }
            finally { undo(); }
        }

        [Fact]
        public void BlockCommits_AReaderDefersLogMovesButTheQueueStillWaits()
        {
            var db = DbContext.DB_DNR;
            Commits(db, 3);
            Assert.Null(StoreCheckpoint.Try(db));
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.MostWaiting) = (1, 1, 1);
            StoreCheckpoint.AgainAfter = TimeSpan.FromMinutes(1);
            Assert.False(StoreCheckpoint.LastStepFailedForTests(db));
            var restore = SlowDisk.Under(db, TimeSpan.Zero, TimeSpan.FromMilliseconds(5));
            var attempts = 0;
            StoreCheckpoint.BeforeCheckpointForTests = store => { if (store == db) attempts++; };
            try
            {
                using var block = StoreRoom.ForABlock();
                var release = HoldAReadOf(db);
                try
                {
                    Rows(db).Insert(Row(3, 3));
                    Assert.True(StoreCheckpoint.LastStepFailedForTests(db));
                }
                finally { release(); }

                // The lock is free now. Another checkpoint attempt would reach the hook.
                for (var i = 4; i < 9; i++)
                {
                    Rows(db).Insert(Row(i, i));
                    Assert.InRange(WaitingPages(db), 0, 1);
                }
                Assert.Equal(0, attempts);
                Assert.True(StoreCheckpoint.LastStepFailedForTests(db));
                Assert.Null(StoreCheckpoint.Try(db));
                Assert.Equal(1, attempts);
                Assert.Equal(9, Rows(db).Count());
            }
            finally { restore(); }
        }

        [Fact]
        public void BlockCommits_AFailedCheckpointPreservesBothWriteResults()
        {
            var db = DbContext.DB_DNR;
            var rows = Rows(db);
            Assert.Null(StoreCheckpoint.Try(db));
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.StepWait) = (1, 1, TimeSpan.Zero);
            StoreCheckpoint.AgainAfter = TimeSpan.Zero; // exercise the maintenance exception on both commits
            var attempts = 0;
            StoreCheckpoint.BeforeCheckpointForTests = store =>
            {
                if (store != db) return;
                attempts++;
                throw new IOException("checkpoint unavailable");
            };
            using (StoreRoom.ForABlock())
            {
                Assert.Equal(1, rows.Insert(Row(1, 42)).AsInt32);
                Assert.Equal(1, attempts);
                Assert.True(db.BeginTrans());
                Assert.Equal(2, rows.Insert(Row(2, 43)).AsInt32);
                Assert.Equal(1, attempts);
                Assert.True(db.Commit());
                Assert.Equal(2, attempts);
            }
            StoreCheckpoint.BeforeCheckpointForTests = null;
            Assert.Null(StoreCheckpoint.Try(db));
            Assert.Equal(42, rows.FindById(1)["V"].AsInt32);
            Assert.Equal(43, rows.FindById(2)["V"].AsInt32);
            Assert.False(NodeShutdown.Stopping);
        }

        // One small group of real commits, with the log and queue limits lowered instead of a large fixture.
        internal sealed class BlockLog : IDisposable
        {
            private readonly LiteDatabase _db;
            private readonly string _file;
            private readonly Action _restore;
            private readonly (long Waiting, long Long, long Due) _limits = (StoreCheckpoint.MostWaiting, StoreCheckpoint.LongPages, StoreCheckpoint.DuePages);
            private readonly Action<LiteDatabase>? _before = StoreCheckpoint.BeforeCheckpointForTests;
            private int _moves, _attempts, _waiting, _samples;
            private long _beforeMove;
            private long _longest;
            private bool _open;

            public BlockLog(LiteDatabase db)
            {
                _db = db;
                _file = (string)Get(Get(StoreCheckpoint.EngineOf(db), "_settings"), "Filename");
                Assert.Null(StoreCheckpoint.Try(db));
                _restore = SlowDisk.Under(db, TimeSpan.FromMilliseconds(8), TimeSpan.FromMilliseconds(2));
                (StoreCheckpoint.MostWaiting, StoreCheckpoint.LongPages, StoreCheckpoint.DuePages) = (2, 12, 8);
                StoreCheckpoint.BeforeCheckpointForTests = store =>
                {
                    if (store != db) return;
                    _open |= StoreCheckpoint.HasWriteOpenHere(db);
                    _beforeMove = LogPages(_file);
                    _attempts++;
                };
            }

            public void Sample()
            {
                _samples++;
                _waiting = Math.Max(_waiting, WaitingPages(_db));
                var pages = LogPages(_file);
                _longest = Math.Max(_longest, pages);
                // A checkpoint attempt counts as a move only after the file got shorter.
                if (_beforeMove > pages) _moves++;
                _beforeMove = 0;
            }

            public void Check(int samples)
            {
                Assert.True(_samples >= samples, $"observations {_samples}");
                Assert.Null(StoreCheckpoint.OnDisk(_db));
                Sample();
                var figures = $"{_samples} observations, {_waiting} waiting, {_longest} pages, {_attempts} attempts, {_moves} moves";
                Console.WriteLine(figures);
                Assert.False(_open);
                Assert.True(_waiting <= StoreCheckpoint.MostWaiting, figures);
                Assert.True(_longest < StoreCheckpoint.LongPages, figures);
                Assert.True(_attempts >= 2, figures);
                Assert.True(_moves >= 2, figures);
            }

            public void Dispose()
            {
                StoreCheckpoint.BeforeCheckpointForTests = _before;
                (StoreCheckpoint.MostWaiting, StoreCheckpoint.LongPages, StoreCheckpoint.DuePages) = _limits;
                _restore();
            }
        }

        [Fact]
        public async Task BlockCommits_WaitForTheWriterAndMoveTheLogDuringApply()
        {
            await Start();
            var block = NextBlock(null, null, Enumerable.Range(0, 8).Select(i => Transfer(i)).ToArray());
            using var log = new BlockLog(DbContext.DB_AccountStateTrei);
            StateData.TxApplyForTests = _ => log.Sample();
            Assert.True(await StateData.UpdateTreis(block));
            Assert.Equal(8M, Received());
            log.Check(8);
            Assert.False(NodeShutdown.Stopping);
        }

        [Fact]
        public async Task BlockCommits_WaitForTheWriterAndMoveTheLogDuringSettlement()
        {
            await Start();
            var due = Enumerable.Range(1, 16).Select(i => new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = $"due-{i}", FromAddress = Casters[0].Address, ToAddress = _receiver.Address,
                Amount = 1M, Height = 1, ConfirmTimestamp = i, TransactionType = TransactionType.TX,
                ReserveTransactionStatus = ReserveTransactionStatus.Pending
            }).ToList();
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.Insert(due);
            using var log = new BlockLog(DbContext.DB_Reserve);
            StateData.SettleRowForTests = _ => log.Sample();
            try { Assert.True(await StateData.UpdateTreiFromReserve(due, Globals.LastBlock)); }
            finally { StateData.SettleRowForTests = null; }
            Assert.All(due, row => Assert.Equal(ReserveTransactionStatus.Confirmed, rows.FindById(row.Id).ReserveTransactionStatus));
            log.Check(due.Count);
            Assert.False(NodeShutdown.Stopping);
        }

        [Fact]
        public void BlockCommits_WaitWhileTheWriterMakesProgress()
        {
            var db = DbContext.DB_DNR;
            Assert.Null(StoreCheckpoint.Try(db));
            StoreCheckpoint.MostWaiting = 2;
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(60);
            StoreCheckpoint.WriterDeadAfter = TimeSpan.FromMilliseconds(90);
            StoreCheckpoint.DuePages = long.MaxValue;
            var restore = SlowDisk.Under(db, TimeSpan.Zero, TimeSpan.FromMilliseconds(12));
            var done = false;
            var ticks = 0;
            var timer = new Thread(() =>
            {
                var seen = int.MaxValue;
                while (!Volatile.Read(ref done))
                {
                    var left = WaitingPages(db);
                    if (left > 0 && left < seen)
                    {
                        StoreCheckpoint.Tick();
                        ticks++;
                        seen = left;
                    }
                    Thread.Sleep(5);
                }
            });
            timer.Start();
            try
            {
                using var block = StoreRoom.ForABlock();
                Assert.True(db.BeginTrans());
                var rows = Rows(db);
                for (var i = 0; i < 16; i++) rows.Insert(new BsonDocument { ["_id"] = i, ["Pad"] = new string('x', 9000) });
                Assert.True(db.Commit());
                Assert.InRange(WaitingPages(db), 0, (int)StoreCheckpoint.MostWaiting);
                Assert.False(NodeShutdown.Stopping);
                Assert.Equal(16, rows.Count());
            }
            finally
            {
                Volatile.Write(ref done, true);
                timer.Join();
                restore();
            }
            Assert.True(ticks >= 3, $"timer saw {ticks} advances");
            Assert.Null(typeof(NodeShutdown).GetField("_unsure", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null));
        }

        // ── A block's apply, with the log writer late ────────────────────────────────────────────

        /// <summary>
        /// A commit that finds the log long runs LiteDB's own checkpoint, which throws while the log writer is late: with
        /// LiteDB's setting the block is stored, and its state is marked as needing repair. With the stores
        /// as they are opened now the same block, on the same log, is applied in full, in the files too.
        /// </summary>
        [Theory]
        [InlineData("queued", true)]
        [InlineData("queued", false)]
        [InlineData("a written page not given back", true)]
        [InlineData("a written page not given back", false)]
        public async Task ABlockAppliedWhileTheLogWriterIsLate_IsAppliedInFull(string state, bool litedbsOwnCheckpoints)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            StoreCheckpoint.DuePages = 0;                            // the step after the block meets the late writer too
            var db = DbContext.DB_AccountStateTrei;
            var file = FileOf(DbContext.RSRV_DB_ASTATE_TREI);
            // The same log in both: longer than LiteDB lets one get, so its own setting is off as the stores are opened.
            Rows(db).InsertBulk(Enumerable.Range(1_000, 5_000).Select(i => new BsonDocument { ["_id"] = i, ["Pad"] = new string('x', 2_000) }));
            Assert.True(SpinWait.SpinUntil(() => LogPages(file) > LiteDbsOwnPages, 10_000), $"{LogPages(file)} pages");
            var block = NextBlock(null, null, Transfer());
            var release = state == "queued" ? HoldTheLogWriter(db, active: !litedbsOwnCheckpoints) : HoldAWrittenPage(db);
            if (state == "queued") Commits(db, 1);
            if (litedbsOwnCheckpoints) Assert.ThrowsAny<Exception>(() => db.CheckpointSize = LiteDbsOwnPages);

            var accepted = await BlockValidatorService.ValidateBlock(Relayed(block), false);
            release();
            if (litedbsOwnCheckpoints)
            {
                // What the setting is for: the block is stored, and its state is not taken as whole.
                Assert.Equal(block.Height, BlockchainData.GetHeight());
                Assert.True(accepted);
                // With the writer late the write landed. With a page still held it cannot be read.
                // Both interrupted applications must leave the node waiting for repair.
                Assert.Equal(state == "queued" ? 1M : 0M, Received());
                Assert.False(StateTreiStatusService.IsSynced());
                Assert.True(StateTreiStatusService.NeedsRepair());
                return;
            }
            Assert.True(accepted);
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(1M, Received());
            Assert.Null(StoreCheckpoint.OnDisk(db));
            var copy = CopyOfTheFiles();                             // what a process that ended now would come back with
            try
            {
                using var state2 = new LiteDatabase(Path.Combine(copy, Path.GetFileName(file)));
                using var blocks = new LiteDatabase(Path.Combine(copy, DbContext.RSRV_DB_NAME));
                Assert.Equal(1M, state2.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI).FindOne(x => x.Key == _receiver.Address).Balance);
                Assert.True(blocks.GetCollection(DbContext.RSRV_BLOCKS).Exists(Query.EQ("Height", block.Height)));
            }
            finally { Directory.Delete(copy, true); }
            Assert.Null(StoreCheckpoint.Try(db));
            Assert.Equal(1M, Received());
        }

        private const int LiteDbsOwnPages = 1_000;

        // ── The step between blocks ──────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("skipped")]
        [InlineData("throws")]
        public async Task AStepThatIsSkippedOrThrows_ChangesNoVerdict_AndMarksNothing(string how)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            StoreCheckpoint.DuePages = 0;
            var tried = 0;
            Action? release = null;
            if (how == "throws") StoreCheckpoint.BeforeCheckpointForTests = _ => { Interlocked.Increment(ref tried); throw new IOException("No space left on device"); };
            else release = HoldTheLogWriter(DbContext.DB_AccountStateTrei);
            Assert.False(StoreCheckpoint.LastStepFailedForTests(DbContext.DB_AccountStateTrei));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
            Assert.True(StoreCheckpoint.LastStepFailedForTests(DbContext.DB_AccountStateTrei));     // it was tried
            release?.Invoke();
            Assert.Equal(how == "throws", tried > 0);
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(1M, Received());
            Assert.False(_ended.Task.IsCompleted);
        }

        /// <summary>Once the block's state is recorded, with the block lock held, and never for a block that was refused.</summary>
        [Fact]
        public async Task TheStep_ComesAfterTheApply_UnderTheBlockLock_AndNotForARefusedBlock()
        {
            await Start();
            StoreCheckpoint.DuePages = 0;
            var applied = false;
            var seen = new List<(bool Applied, bool Locked)>();
            StateData.ApplyStepForTests = _ => { applied = true; Assert.Empty(seen); };
            StoreCheckpoint.BeforeCheckpointForTests = _ => seen.Add((applied && Received() == 1M, BlockValidatorService.ValidateBlockSemaphore.CurrentCount == 0));
            var refused = NextBlock(null, null, Transfer());
            refused.StateRoot = "x";
            refused.Hash = "x";
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(refused), false));
            Assert.Empty(seen);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
            Assert.NotEmpty(seen);
            Assert.All(seen, x => Assert.Equal((true, true), x));
        }

        [Fact]
        public void TheStep_MovesALongLog_AndLeavesAShortOne()
        {
            var (db, file) = (DbContext.DB_DNR, FileOf(DbContext.RSRV_DB_DNR));
            StoreCheckpoint.DuePages = 100;
            Assert.Null(StoreCheckpoint.Try(db));
            Commits(db, 20);
            AllWritten(db);
            StoreCheckpoint.StepAll();
            Assert.True(LogPages(file) >= 20);
            Commits(db, 100);
            AllWritten(db);
            StoreCheckpoint.StepAll();
            Assert.Equal(0, LogPages(file));
            Assert.Equal(50, Rows(db).Count());
        }

        /// <summary>When no block comes: the timer's step, which leaves the state alone while a block or a rebuild has it.</summary>
        [Fact]
        public async Task WhenNoBlockComes_TheTimerMovesTheLogs_ButNotBesideABlockOrARebuild()
        {
            var (db, file) = (DbContext.DB_DNR, FileOf(DbContext.RSRV_DB_DNR));
            StoreCheckpoint.DuePages = 10;
            Commits(db, 50);
            AllWritten(db);
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            StoreCheckpoint.Tick();
            Assert.True(LogPages(file) >= 50);
            BlockValidatorService.ValidateBlockSemaphore.Release();
            using (NodeShutdown.BeginStateWork())
            {
                StoreCheckpoint.Tick();
                Assert.True(LogPages(file) >= 50);
            }
            StoreCheckpoint.Tick();
            Assert.Equal(0, LogPages(file));
            Assert.Equal(1, BlockValidatorService.ValidateBlockSemaphore.CurrentCount);
        }

        /// <summary>A log that grows fast does not wait for the timer's next step: the lengths are looked at in between, and one of some length is moved. A shorter one stays, as before.</summary>
        [Fact]
        public async Task BetweenTwoSteps_ALogOfSomeLengthIsMoved_ButNotBesideABlock()
        {
            var (db, file) = (DbContext.DB_DNR, FileOf(DbContext.RSRV_DB_DNR));
            Assert.Null(StoreCheckpoint.Try(db));
            (StoreCheckpoint.DuePages, StoreCheckpoint.SoonPages) = (10, 200);
            Commits(db, 30);
            Assert.Null(StoreCheckpoint.OnDisk(db));
            StoreCheckpoint.Look();
            Assert.InRange(LogPages(file), 30, 199);
            Commits(db, 200);
            Assert.Null(StoreCheckpoint.OnDisk(db));
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            StoreCheckpoint.Look();
            Assert.True(LogPages(file) >= 200);
            BlockValidatorService.ValidateBlockSemaphore.Release();
            StoreCheckpoint.Look();
            Assert.Equal(0, LogPages(file));
            Assert.Equal(1, BlockValidatorService.ValidateBlockSemaphore.CurrentCount);
        }

        /// <summary>The timer waits for a slow log writer with nothing held: a block that comes meanwhile does not wait with it.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhileTheTimerWaitsForAWriter_ABlockDoesNotWait(bool farBehind)
        {
            var (db, file) = (DbContext.DB_DNR, FileOf(DbContext.RSRV_DB_DNR));
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.MostWaiting) = (10, 40, farBehind ? 40 : StoreCheckpoint.MostWaiting);
            StoreCheckpoint.Patience = TimeSpan.FromSeconds(5);
            StoreCheckpoint.All();                                   // no other store has a step to make
            var end = SlowDisk.Under(db, TimeSpan.FromMilliseconds(800), farBehind ? TimeSpan.FromMilliseconds(8) : TimeSpan.Zero);
            Commits(db, 60);
            var timer = Task.Run(StoreCheckpoint.Tick);
            await Task.Delay(100);                                   // it is at it: a block in hand would have ended it
            Assert.False(timer.IsCompleted);
            var waited = TimeSpan.Zero;
            while (!timer.IsCompleted)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
                if (clock.Elapsed > waited) waited = clock.Elapsed;
                BlockValidatorService.ValidateBlockSemaphore.Release();
                await Task.Delay(5);
            }
            await timer;
            _output.WriteLine($"a block waited {waited.TotalMilliseconds:0} ms at the most");
            end();
            Assert.True(waited < TimeSpan.FromMilliseconds(farBehind ? 900 : 300), $"{waited.TotalMilliseconds:0} ms");
            StoreCheckpoint.Tick();
            Assert.Equal(0, LogPages(file));
        }

        /// <summary>
        /// A read that does not end keeps a log from being moved, whatever is tried. From a length on its store takes nothing more
        /// from those who can send it again, and does once the log is moved, by a step or otherwise.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ALogThatCannotBeMoved_IsAddedToOnlyUpToALength(bool byAStep)
        {
            var db = DbContext.DB_DNR;
            Assert.Null(StoreCheckpoint.Try(db));
            (StoreCheckpoint.DuePages, StoreCheckpoint.SoonPages, StoreCheckpoint.MostPages) = (10, 20, 300);
            Commits(db, 1);
            var end = HoldAReadOf(db);
            Commits(db, 40);
            StoreCheckpoint.Look();
            Assert.False(StoreCheckpoint.IsFarBehind(db));
            Commits(db, 300);
            StoreCheckpoint.Look();
            Assert.True(StoreCheckpoint.IsFarBehind(db));
            end();
            if (byAStep) StoreCheckpoint.Look(); else Assert.Null(StoreCheckpoint.Try(db));
            Assert.False(StoreCheckpoint.IsFarBehind(db));
        }

        /// <summary>A store whose writer was behind is not taken for one after its log was moved by something other than a step.</summary>
        [Fact]
        public void AStoreThatWasFarBehind_IsNotForGood()
        {
            var db = DbContext.DB_DNR;
            (StoreCheckpoint.DuePages, StoreCheckpoint.SoonPages, StoreCheckpoint.MostWaiting) = (10, 20, 40);
            var release = HoldTheLogWriter(db);
            Commits(db, 60);
            StoreCheckpoint.Look();
            release();
            Assert.Null(StoreCheckpoint.Try(db));
            Assert.True(StoreCheckpoint.IsFarBehind(db));            // as the look left it
            StoreCheckpoint.Look();
            Assert.False(StoreCheckpoint.IsFarBehind(db));
        }

        /// <summary>Another thread's read of each store, begun and not ended, until the returned action.</summary>
        private static Action HoldAReadOf(params LiteDatabase[] stores)
        {
            using var reading = new ManualResetEventSlim();
            var end = new ManualResetEventSlim();
            var reader = new Thread(() =>
            {
                var reads = stores.Select(x => Rows(x).FindAll().GetEnumerator()).ToList();
                reads.ForEach(x => x.MoveNext());
                reading.Set();
                end.Wait();
                reads.ForEach(x => x.Dispose());
            }) { IsBackground = true };
            reader.Start();
            reading.Wait();
            return () => { end.Set(); reader.Join(); };
        }

        /// <summary>
        /// LiteDB's own checkpoint waits a minute for a read under way, and everything else behind it. A read of three stores
        /// with long logs that lasts ten seconds holds up neither the blocks nor the other reads and commits of those stores, but
        /// for the one second a minute a long log is given, and the logs are moved once it ends.
        /// </summary>
        [Fact]
        public async Task AReadThatLastsTenSeconds_HoldsUpNoBlock_AndTheLogsAreMovedAfterwards()
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.AgainAfter) = (10, 40, TimeSpan.Zero);  // tried after every block
            var stores = new[] { (DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI), (DbContext.DB_DNR, DbContext.RSRV_DB_DNR), (DbContext.DB_Peers, DbContext.RSRV_DB_PEERS_NAME) };
            foreach (var (db, _) in stores) Commits(db, 60);
            // A step also waits for the late writer of a long log, for longer with each 40 pages here. That wait is not what is measured.
            var patience = StoreCheckpoint.Patience;
            StoreCheckpoint.Patience = TimeSpan.FromMilliseconds(1);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var end = HoldAReadOf(stores.Select(x => x.Item1).ToArray());
            foreach (var (db, name) in stores)
            {
                Commits(db, 60);
                Assert.True(SpinWait.SpinUntil(() => LogPages(FileOf(name)) >= 60, 10_000));
            }
            var longest = TimeSpan.Zero;
            var others = Task.Run(() =>
            {
                while (clock.Elapsed < TimeSpan.FromSeconds(9.5))
                    foreach (var (db, _) in stores)
                    {
                        var one = System.Diagnostics.Stopwatch.StartNew();
                        Commits(db, 1);
                        Rows(db).FindById(0);
                        if (one.Elapsed > longest) longest = one.Elapsed;
                        Thread.Sleep(5);
                    }
            });
            var (steps, blocks, first) = (new List<double>(), new List<double>(), true);
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                var block = first ? NextBlock(null, null, Transfer()) : NextBlock(null, null);
                first = false;
                var one = System.Diagnostics.Stopwatch.StartNew();
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                blocks.Add(one.Elapsed.TotalMilliseconds);
                one.Restart();
                StoreCheckpoint.StepAll();
                steps.Add(one.Elapsed.TotalMilliseconds);
            }
            await others;
            foreach (var (_, name) in stores) Assert.True(LogPages(FileOf(name)) >= 60);   // the read kept them
            end();
            StoreCheckpoint.Patience = patience;
            var figures = $"{blocks.Count} blocks, longest {blocks.Max():0} ms, median {blocks.OrderBy(x => x).ElementAt(blocks.Count / 2):0} ms; step longest {steps.Max():0} ms, median {steps.OrderBy(x => x).ElementAt(steps.Count / 2):0} ms; another commit and read, longest {longest.TotalMilliseconds:0} ms";
            _output.WriteLine(figures);
            Assert.True(blocks.Count >= 3 && steps.Max() < 2_000 && longest.TotalMilliseconds < 2_000, figures);
            Assert.True(steps.Count(x => x > 500) + blocks.Count(x => x > 1_000) <= 1, figures);
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(1M, Received());

            for (var i = 0; i < 10 && stores.Any(x => LogPages(FileOf(x.Item2)) >= 10); i++)
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            foreach (var (db, name) in stores)
            {
                Assert.True(LogPages(FileOf(name)) < 10, name);
                Assert.Equal(50, Rows(db).Count());
            }
            Assert.False(_ended.Task.IsCompleted);
        }

        /// <summary>A store's log file, on a disk that takes this much longer for every flush, and for every page.</summary>
        internal sealed class SlowDisk : Stream
        {
            private readonly Stream _file;
            private readonly TimeSpan _slower;
            private readonly TimeSpan _aPage;
            private SlowDisk(Stream file, TimeSpan slower, TimeSpan aPage) => (_file, _slower, _aPage) = (file, slower, aPage);
            private Action? _onFirstFlush;
            public override void Flush()
            {
                Interlocked.Exchange(ref _onFirstFlush, null)?.Invoke();
                Thread.Sleep(_slower);
                _file.Flush();
            }
            public override void Write(byte[] buffer, int offset, int count) { if (_aPage > TimeSpan.Zero) Thread.Sleep(_aPage); _file.Write(buffer, offset, count); }
            public override int Read(byte[] buffer, int offset, int count) => _file.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => _file.Seek(offset, origin);
            public override void SetLength(long value) => _file.SetLength(value);
            public override long Position { get => _file.Position; set => _file.Position = value; }
            public override long Length => _file.Length;
            public override bool CanRead => _file.CanRead;
            public override bool CanSeek => _file.CanSeek;
            public override bool CanWrite => _file.CanWrite;

            /// <summary>The store writes its log to one from here on, until the returned action.</summary>
            public static Action Under(LiteDatabase db, TimeSpan slower, TimeSpan aPage = default, Action? onFirstFlush = null)
            {
                Assert.Null(StoreCheckpoint.OnDisk(db));
                object owner = Get(Disk(db), "Queue");
                var stream = owner.GetType().GetField("_stream", Any)!;
                // Delay the file itself, below the node's flush counter when present.
                if (stream.GetValue(owner) is Stream log && log.GetType().Name == "LogStream")
                {
                    owner = log;
                    stream = owner.GetType().GetField("_file", Any)!;
                }
                var file = (Stream)stream.GetValue(owner)!;
                stream.SetValue(owner, new SlowDisk(file, slower, aPage) { _onFirstFlush = onFirstFlush });
                return () => { Assert.Null(StoreCheckpoint.OnDisk(db, TimeSpan.FromSeconds(60))); stream.SetValue(owner, file); };
            }
        }

        /// <summary>Blocks one after another, as when a node catches up: with the disk's flush far slower than the short waits, the log is still moved.</summary>
        [Theory]
        [InlineData(100)]
        [InlineData(150)]
        public void OnASlowDisk_ALogStaysShort_WhileBlocksFollowOneAnother(int slowerByMs)
        {
            var (db, file) = (DbContext.DB_DNR, FileOf(DbContext.RSRV_DB_DNR));
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.AgainAfter) = (100, 1_000, TimeSpan.FromSeconds(1));   // a tenth of the node's
            var end = SlowDisk.Under(db, TimeSpan.FromMilliseconds(slowerByMs));
            var (written, longest, moved, slowest, last) = (0, 0L, 0, TimeSpan.Zero, 0L);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(12))
            {
                Commits(db, 10);                                     // a block's writes
                written += 10;
                var step = System.Diagnostics.Stopwatch.StartNew();
                StoreCheckpoint.StepAll();
                if (step.Elapsed > slowest) slowest = step.Elapsed;
                var now = LogPages(file);
                if (now < last) moved++;
                (last, longest) = (now, Math.Max(longest, now));
                Thread.Sleep(10);
            }
            end();
            var figures = $"{written} commits, moved {moved} times, longest log {longest} pages, slowest step {slowest.TotalMilliseconds:0} ms";
            _output.WriteLine(figures);
            Assert.True(written > 3 * longest && moved >= 3 && longest < 3_000 && slowest < TimeSpan.FromSeconds(2), figures);
            Assert.Equal(10, Rows(db).Count());
        }

        /// <summary>
        /// Blocks that write faster than the disk does go at its pace: what waits in memory stays short, and the log is moved.
        /// Beside the store the blocks write to, one that is as far behind does not cost the same block a second wait.
        /// </summary>
        [Fact]
        public void OnADiskSlowerThanTheBlocks_NeitherTheLogNorWhatWaitsForItGrows()
        {
            var (db, other, file) = (DbContext.DB_DNR, DbContext.DB_AssetQueue, FileOf(DbContext.RSRV_DB_DNR));
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.MostWaiting) = (100, 1_000, 200);   // a tenth of the node's
            var ends = new[] { db, other }.Select(x => SlowDisk.Under(x, TimeSpan.Zero, TimeSpan.FromMilliseconds(2))).ToList();
            int Waiting(LiteDatabase x) => (int)Get(Get(Disk(x), "Queue"), "Length");
            var (blocks, longest, waiting, moved, slowest, last) = (0, 0L, 0, 0, TimeSpan.Zero, 0L);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(12))
            {
                Commits(db, 20);
                Commits(other, 20);
                blocks++;
                waiting = Math.Max(waiting, Math.Max(Waiting(db), Waiting(other)));
                var step = System.Diagnostics.Stopwatch.StartNew();
                StoreCheckpoint.StepAll();
                if (step.Elapsed > slowest) slowest = step.Elapsed;
                var now = LogPages(file);
                if (now < last) moved++;
                (last, longest) = (now, Math.Max(longest, now));
            }
            ends.ForEach(x => x());
            var figures = $"{blocks} blocks, moved {moved} times, longest log {longest} pages, most waiting {waiting}, slowest step {slowest.TotalMilliseconds:0} ms";
            _output.WriteLine(figures);
            Assert.True(moved >= 3 && longest < 1_000 && waiting < 800 && slowest < StoreCheckpoint.MostPatience, figures);
            Assert.Equal(20, Rows(db).Count());
        }

        /// <summary>Stores whose logs cannot be moved, each tried for as long as a step may take, cost a block that time once and not each.</summary>
        [Fact]
        public void ManyStoresThatAreHeld_CostABlockNoMoreThanOne()
        {
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.AgainAfter, StoreCheckpoint.StepWait) = (10, 40, TimeSpan.Zero, TimeSpan.FromMilliseconds(200));
            var stores = DbContext.Stores().Select(x => x.Db).Where(x => !ReferenceEquals(x, DbContext.DB_Mempool) && !ReferenceEquals(x, DbContext.DB_Snapshot)).Take(8).ToList();
            stores.ForEach(x => Commits(x, 1));
            var end = HoldAReadOf(stores.ToArray());
            stores.ForEach(x => { Commits(x, 60); Assert.Null(StoreCheckpoint.OnDisk(x)); });
            var quickest = TimeSpan.MaxValue;                    // one of them may be held up for longer, once a minute
            for (var i = 0; i < 4; i++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                StoreCheckpoint.StepAll();
                if (clock.Elapsed < quickest) quickest = clock.Elapsed;
            }
            end();
            Assert.InRange(quickest, StoreCheckpoint.StepWait, 4 * StoreCheckpoint.StepWait);          // all of them would be eight times as long
        }

        /// <summary>A store whose log cannot be moved uses up a step's time. The step after it begins with the next store.</summary>
        [Fact]
        public void AStoreThatIsHeld_DoesNotTakeTheTurnOfTheOthers()
        {
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.AgainAfter) = (10, 40, TimeSpan.Zero);
            var stores = DbContext.Stores().Where(x => !ReferenceEquals(x.Db, DbContext.DB_Mempool) && !ReferenceEquals(x.Db, DbContext.DB_Snapshot)).ToList();
            var (held, behind) = (stores[0].Db, stores.Skip(1).Select(x => x.Db).ToList());
            stores.ForEach(x => { Commits(x.Db, 1); });
            var end = HoldAReadOf(held);
            stores.ForEach(x => { Commits(x.Db, 60); Assert.Null(StoreCheckpoint.OnDisk(x.Db)); });
            string LogFileOf(LiteDatabase db) => (string)Get(Get(StoreCheckpoint.EngineOf(db), "_settings"), "Filename");
            for (var i = 0; i < 4; i++) { StoreCheckpoint.StepAll(); Thread.Sleep(100); }
            var left = behind.Where(x => LogPages(LogFileOf(x)) > 0).Select(LogFileOf).ToList();
            Assert.True(LogPages(LogFileOf(held)) > 0);
            end();
            Assert.True(left.Count == 0, string.Join(", ", left));
        }

        /// <summary>Short reads that overlap, so that the store is never without one: the log is still moved.</summary>
        [Fact]
        public void ReadsThatOverlap_DoNotKeepTheLogForever()
        {
            var (db, file) = (DbContext.DB_DNR, FileOf(DbContext.RSRV_DB_DNR));
            (StoreCheckpoint.DuePages, StoreCheckpoint.AgainAfter) = (10, TimeSpan.Zero);
            Commits(db, 60);
            Assert.True(SpinWait.SpinUntil(() => LogPages(file) >= 60, 10_000));
            var stop = false;
            var readers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
            {
                while (!Volatile.Read(ref stop)) foreach (var row in Rows(db).FindAll()) Thread.SpinWait(200);
            }) { IsBackground = true }).ToList();
            readers.ForEach(x => x.Start());
            var moved = SpinWait.SpinUntil(() => { StoreCheckpoint.Step(db); return LogPages(file) == 0; }, 30_000);
            Volatile.Write(ref stop, true);
            readers.ForEach(x => x.Join());
            Assert.True(moved);
            Assert.Equal(50, Rows(db).Count());
        }

        /// <summary>
        /// Reads of a tenth of a second each, one of them always under way: the short waits never get past them. A long log is
        /// moved all the same, and no read waits longer than it may be held up.
        /// </summary>
        [Fact]
        public void LongReadsThatOverlapWithoutAGap_DoNotKeepALongLog()
        {
            var (db, file) = (DbContext.DB_DNR, FileOf(DbContext.RSRV_DB_DNR));
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.AgainAfter) = (10, 40, TimeSpan.FromMilliseconds(100));
            Commits(db, 60);
            Assert.Null(StoreCheckpoint.OnDisk(db));
            var (stop, slowest) = (false, 0L);
            var readers = Enumerable.Range(0, 4).Select(i => new Thread(() =>
            {
                Thread.Sleep(25 * i);
                while (!Volatile.Read(ref stop))
                {
                    var began = System.Diagnostics.Stopwatch.StartNew();
                    using var read = Rows(db).FindAll().GetEnumerator();
                    read.MoveNext();
                    if (began.ElapsedMilliseconds > Volatile.Read(ref slowest)) Volatile.Write(ref slowest, began.ElapsedMilliseconds);
                    Thread.Sleep(100);
                }
            }) { IsBackground = true }).ToList();
            readers.ForEach(x => x.Start());
            Thread.Sleep(200);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var moved = 0;
            while (clock.Elapsed < TimeSpan.FromSeconds(3))
            {
                StoreCheckpoint.StepAll();
                if (LogPages(file) == 0) { moved++; Commits(db, 60); Assert.Null(StoreCheckpoint.OnDisk(db)); }
                Thread.Sleep(20);
            }
            Volatile.Write(ref stop, true);
            readers.ForEach(x => x.Join());
            _output.WriteLine($"moved {moved} times in 3 s, a read waited {slowest} ms at the most");
            Assert.True(moved >= 1);
            Assert.True(slowest < 1_500, $"{slowest} ms");
            Assert.Equal(50, Rows(db).Count());
        }

        /// <summary>Commits from threads that share no lock with the step: each reads back what it wrote, whatever is moved meanwhile.</summary>
        [Fact]
        public void CommitsBesideTheCheckpoints_AreReadBack_AndNoneIsLost()
        {
            var db = DbContext.DB_Peers;
            var stop = false;
            var (last, wrong) = (new int[4], 0);
            var writers = Enumerable.Range(0, 4).Select(id => new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    Rows(db).Upsert(Row(id, ++last[id]));
                    if (Rows(db).FindById(id)?["V"].AsInt32 != last[id]) Interlocked.Increment(ref wrong);
                    // Commits are quicker than the disk: left to themselves they leave the log writer seconds behind.
                    if (last[id] % 10 == 0) StoreCheckpoint.OnDisk(db);
                }
            }) { IsBackground = true }).ToList();
            writers.ForEach(x => x.Start());
            var moved = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(5)) if (StoreCheckpoint.Try(db, TimeSpan.Zero) == null) moved++;
            Volatile.Write(ref stop, true);
            writers.ForEach(x => x.Join());
            _output.WriteLine($"{last.Sum()} commits, {moved} checkpoints");
            Assert.True(moved > 0);
            Assert.Equal(0, wrong);
            Assert.False(_ended.Task.IsCompleted);
            Assert.Null(StoreCheckpoint.Try(db));
            for (var id = 0; id < 4; id++) Assert.Equal(last[id], Rows(db).FindById(id)["V"].AsInt32);
        }

        /// <summary>What must be on disk is, while a read lasts: in the store's log, from where the next open takes it.</summary>
        [Fact]
        public void AWriteThatMustNotBeLost_DoesNotWaitForARead()
        {
            var db = DbContext.DB_Config;
            Rows(db).Upsert(Row(1, 1));
            Assert.True(SigningRecord.Durable());
            var end = HoldAReadOf(db);
            Rows(db).Upsert(Row(1, 2));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.True(SigningRecord.Durable());
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"{clock.ElapsedMilliseconds} ms");
            var copy = CopyOfTheFiles();
            try
            {
                var read = StoreCheckpoint.Open(Path.Combine(copy, DbContext.RSRV_DB_CONFIG));
                Assert.Equal(2, Rows(read).FindById(1)["V"].AsInt32);
                Assert.Null(StoreCheckpoint.Close("the copy", read));
                var release = HoldTheLogWriter(db);
                Rows(db).Upsert(Row(1, 3));
                Assert.False(SigningRecord.Durable());               // not on disk at all
                release();
            }
            finally { end(); Directory.Delete(copy, true); }
            Assert.True(SigningRecord.Durable());

            Assert.True(db.BeginTrans());                            // not committed: nowhere on disk
            Rows(db).Upsert(Row(1, 4));
            Assert.False(SigningRecord.Durable());
            Assert.True(db.Commit());
            Assert.True(SigningRecord.Durable());
        }

        /// <summary>A log that cannot be moved is reported once it is long, and again only when it has doubled.</summary>
        [Fact]
        public void ALogThatStaysLong_IsReported_AndNotAtEveryStep()
        {
            var (db, file) = (DbContext.DB_DNR, FileOf(DbContext.RSRV_DB_DNR));
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.AgainAfter) = (10, 400, TimeSpan.Zero);
            StoreCheckpoint.BeforeCheckpointForTests = _ => throw new IOException("not now");
            void GrowTo(long pages) => Assert.True(SpinWait.SpinUntil(() => { Commits(db, 50); return StoreCheckpoint.OnDisk(db) == null && LogPages(file) >= pages; }, 30_000));
            int Reports()
            {
                Thread.Sleep(300);                                   // the log is written on another thread
                var log = FileOf("errorlog.txt");
                return File.Exists(log) ? Regex.Matches(File.ReadAllText(log), "The log of rsrvdnr.db holds").Count : 0;
            }
            GrowTo(20);
            Assert.True(LogPages(file) < 400);
            StoreCheckpoint.Step(db);
            Assert.Equal(0, Reports());
            GrowTo(400);
            for (var i = 0; i < 3; i++) StoreCheckpoint.Step(db);
            Assert.Equal(1, Reports());
            GrowTo(2 * LogPages(file));
            StoreCheckpoint.Step(db);
            Assert.Equal(2, Reports());
            Assert.Equal(50, Rows(db).Count());
        }

        /// <summary>The pool and the background copy of a snapshot are written beside the blocks: the step takes their writers' lock.</summary>
        [Theory]
        [InlineData("pool")]
        [InlineData("snapshot")]
        public void AStoreWrittenBesideTheBlocks_IsNotCheckpointedWhileItsWritersLockIsHeld(string which)
        {
            var (db, file, writers) = which == "pool"
                ? (DbContext.DB_Mempool, FileOf(DbContext.RSRV_DB_MEMPOOL), MempoolEvictionUtility.AdmitLock)
                : (DbContext.DB_Snapshot, FileOf(DbContext.RSRV_DB_SNAPSHOT), StateSnapshotService.SlotWrites);
            StoreCheckpoint.DuePages = 10;
            Commits(db, 30);
            AllWritten(db);
            lock (writers) Assert.True(Task.Run(() => StoreCheckpoint.Step(db)).Wait(30_000));
            Assert.True(LogPages(file) >= 30);
            StoreCheckpoint.Step(db);
            Assert.Equal(0, LogPages(file));
        }

        // ── A write that must be on disk ─────────────────────────────────────────────────────────

        /// <summary>A signature is given only once its record is in the data file; while that cannot be, none is.</summary>
        [Fact]
        public void TheSigningRecord_IsInTheDataFile_BeforeItIsReliedOn()
        {
            var (db, file) = (DbContext.DB_Config, FileOf(DbContext.RSRV_DB_CONFIG));
            int V()
            {
                var copy = Path.Combine(Path.GetTempPath(), $"config_{Guid.NewGuid():N}.db");   // the data file alone, without its log
                using (var from = new FileStream(file, System.IO.FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) using (var to = File.Create(copy)) from.CopyTo(to);
                try { using var read = new LiteDatabase(copy); return Rows(read).FindById(1)?["V"].AsInt32 ?? 0; }
                finally { File.Delete(copy); }
            }
            for (var v = 1; v <= 20; v++)
            {
                Rows(db).Upsert(Row(1, v));
                Assert.True(SigningRecord.Durable());
                Assert.Equal(v, V());
            }
            var release = HoldTheLogWriter(db);
            Rows(db).Upsert(Row(1, 21));
            Assert.False(SigningRecord.Durable());
            Assert.Equal(20, V());
            release();
            Assert.True(SigningRecord.Durable());
            Assert.Equal(21, V());
        }

        // ── A store that can no longer be relied on ──────────────────────────────────────────────

        /// <summary>The state in which a checkpoint leaves the store reading old rows cannot be reached: the page is seen.</summary>
        [Fact]
        public void APageNotGivenBack_KeepsTheCheckpointAway_AndTheRowsStayRight()
        {
            var db = DbContext.DB_DNR;
            Commits(db, 50);
            Assert.Null(StoreCheckpoint.Try(db));
            Assert.Equal(50, Rows(db).Count());
            for (var i = 0; i < 50; i++) Rows(db).Upsert(Row(i, 1000));
            Assert.True(SpinWait.SpinUntil(() => LogPages(FileOf(DbContext.RSRV_DB_DNR)) >= 50, 10_000));
            var release = HoldAWrittenPage(db);
            Assert.Contains("still being written or read", StoreCheckpoint.Try(db));
            Assert.Equal(50, Rows(db).Find(Query.EQ("V", 1000)).Count());
            release();
            Assert.Null(StoreCheckpoint.Try(db));
            Assert.Equal(50, Rows(db).Find(Query.EQ("V", 1000)).Count());
            Assert.False(_ended.Task.IsCompleted);
        }

        /// <summary>
        /// Should a checkpoint meet such a page all the same, between the look and the checkpoint: the store is closed at
        /// once, the node ends with the mark unset, and the file read again holds every row.
        /// </summary>
        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 1)]
        public async Task AStoreThatLostTheIndexOfItsLog_IsNotReadAgain_AndTheNodeEndsWithTheMarkUnset(bool warden, int code)
        {
            Globals.IsWardenMonitoring = warden;                     // the warden starts it again: it restores by itself
            var db = DbContext.DB_DNR;
            Commits(db, 50);
            Assert.Null(StoreCheckpoint.Try(db));
            Assert.Equal(50, Rows(db).Count());
            for (var i = 0; i < 50; i++) Rows(db).Upsert(Row(i, 1000));
            StoreCheckpoint.BeforeCheckpointForTests = x => { if (ReferenceEquals(x, db)) HoldAWrittenPage(db); };
            Assert.NotNull(StoreCheckpoint.Try(db));
            Assert.ThrowsAny<Exception>(() => Rows(db).Count());
            Assert.Contains("closed", StoreCheckpoint.Try(db));

            Assert.Equal(code, await Ended());
            Assert.False(MarkedCleanAtTheEnd());
            using var again = new LiteDatabase(Path.Combine(_filesAtTheEnd, DbContext.RSRV_DB_DNR));
            Assert.Equal(50, Rows(again).Find(Query.EQ("V", 1000)).Count());
        }

        /// <summary>A read that waits for that checkpoint goes on before the store is closed: it reads the newest rows, or fails.</summary>
        [Fact]
        public async Task AReadThatWaitsForACheckpointThatFails_NeverSeesRowsFromBeforeTheLastCommits()
        {
            var db = DbContext.DB_DNR;
            Commits(db, 50);
            Assert.Null(StoreCheckpoint.Try(db));
            Assert.Equal(50, Rows(db).FindAll().ToList().Count);    // the old pages are in memory
            for (var i = 0; i < 50; i++) Rows(db).Upsert(Row(i, 1000));
            var engineLock = (ReaderWriterLockSlim)Get(Get(StoreCheckpoint.EngineOf(db), "_locker"), "_transaction");
            var read = new System.Collections.Concurrent.ConcurrentBag<int>();
            var readers = Enumerable.Range(0, 4).Select(_ => new Thread(() => { foreach (var row in Rows(db).FindAll().ToList()) read.Add(row["V"].AsInt32); })).ToList();
            StoreCheckpoint.BeforeCheckpointForTests = x =>
            {
                if (!ReferenceEquals(x, db)) return;
                HoldAWrittenPage(db);
                readers.ForEach(r => r.Start());
                Assert.True(SpinWait.SpinUntil(() => engineLock.WaitingReadCount == readers.Count, 10_000));
            };
            StoreCheckpoint.BeforeDisposeForTests = x => { if (ReferenceEquals(x, db)) readers.ForEach(r => r.Join()); };
            try { Assert.NotNull(StoreCheckpoint.Try(db)); }
            finally { StoreCheckpoint.BeforeDisposeForTests = null; }
            Assert.Equal(200, read.Count);
            Assert.All(read, v => Assert.Equal(1000, v));
            await Ended();
        }

        private sealed class FailingDisk : MemoryStream
        {
            public bool OnFlush;
            public override void Write(byte[] buffer, int offset, int count) { if (!OnFlush) throw new IOException("No space left on device"); }
            public override void Flush() { if (OnFlush) throw new IOException("Input/output error"); }
        }

        /// <summary>
        /// Commits return after the log writer died, and are lost: the node ends and stays down. The timer sees it, whether a page
        /// could not be written or the flush after the last page failed, which leaves no page behind.
        /// </summary>
        [Theory]
        [InlineData(false, false, 1)]
        [InlineData(false, true, 99)]
        [InlineData(true, true, 99)]
        public async Task ADiskThatTakesNoWrites_EndsTheNode_AndItIsNotStartedAgainOnItsOwn(bool onFlush, bool warden, int code)
        {
            Globals.IsWardenMonitoring = warden;
            var db = DbContext.DB_DNR;
            Commits(db, 5);
            Assert.Null(StoreCheckpoint.Try(db));
            var queue = Get(Disk(db), "Queue");
            var stream = queue.GetType().GetField("_stream", Any)!;
            var disk = stream.GetValue(queue);
            stream.SetValue(queue, new FailingDisk { OnFlush = onFlush });
            Commits(db, 1);                                          // returns as if all were well
            Assert.True(SpinWait.SpinUntil(() => ((Task)queue.GetType().GetField("_task", Any)!.GetValue(queue)!).IsFaulted, 10_000));
            StoreCheckpoint.Tick();
            Assert.Equal(code, await Ended());
            Assert.False(MarkedCleanAtTheEnd());
            // The process would be gone. Here the store is closed once more, by a writer that works, and asks for no second exit.
            stream.SetValue(queue, disk);
            queue.GetType().GetField("_task", Any)!.SetValue(queue, null);
            queue.GetType().GetField("_running", Any)!.SetValue(queue, 0);
        }

        /// <summary>The account log can lose both a row and any warning written to that same store.
        /// Open the files from the stop twice. The second open relies on the transferred status alone.</summary>
        [Fact]
        public async Task ALostAccountWrite_IsRememberedOnBothRestarts()
        {
            Globals.IsWardenMonitoring = true;
            var accounts = DbContext.DB_AccountStateTrei;
            var settings = DbContext.DB_Settings;
            Assert.True(StateTreiStatusService.SetSynced(Tip));
            Assert.Null(StoreCheckpoint.Try(accounts));
            var queue = Get(Disk(accounts), "Queue");
            var stream = queue.GetType().GetField("_stream", Any)!;
            var disk = stream.GetValue(queue);
            using var failed = new FailingDisk();
            try
            {
                stream.SetValue(queue, failed);
                StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = _receiver.Address, Balance = 7M });
                Assert.True(SpinWait.SpinUntil(() => ((Task)Get(queue, "_task")).IsFaulted, 10_000));
                StoreCheckpoint.Tick();
                Assert.Equal(NodeShutdown.StayDownCode, await Ended());
                Assert.False(MarkedCleanAtTheEnd());

                for (var restart = 0; restart < 2; restart++)
                {
                    SnapshotRestoreUtility.ClearStateDestroyed();
                    using var opened = StoreCheckpoint.Open(Path.Combine(_filesAtTheEnd, DbContext.RSRV_DB_ASTATE_TREI));
                    using var prefs = StoreCheckpoint.Open(Path.Combine(_filesAtTheEnd, DbContext.RSRV_DB_SETTINGS));
                    DbContext.DB_AccountStateTrei = opened;
                    DbContext.DB_Settings = prefs;
                    Assert.Null(StateData.GetAccountStateTrei().FindOne(x => x.Key == _receiver.Address));
                    Assert.Equal(restart == 0, StateTreiStatusService.IsSynced());
                    StateTreiStatusService.RecallWriterFailure();
                    SnapshotRestoreUtility.RecallStateDestroyed();
                    Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
                    Assert.True(StateTreiStatusService.NeedsRepair());
                    Assert.False(StateTreiStatusService.IsSynced());
                    Assert.Empty(prefs.GetCollection("state_writer_failure").FindAll());
                }
            }
            finally
            {
                DbContext.DB_AccountStateTrei = accounts;
                DbContext.DB_Settings = settings;
                SnapshotRestoreUtility.ClearStateDestroyed();
                stream.SetValue(queue, disk);
                queue.GetType().GetField("_task", Any)!.SetValue(queue, null);
                queue.GetType().GetField("_running", Any)!.SetValue(queue, 0);
            }
        }

        // Reopen all the stores as on startup. There is no snapshot here. A valid next
        // block must wait both on the first open and after the settings mark has gone.
        [Fact]
        public async Task AWriterFailureAtOpen_HoldsTheNextBlockUntilRepair()
        {
            await Start();
            Assert.True(StateTreiStatusService.SetSynced(Tip));
            var block = Relayed(NextBlock(null, null, Transfer()));
            Assert.True(await BlockValidatorService.ValidateBlock(block, false, validateOnly: true));
            StateTreiStatusService.NoteWriterFailure("account state");
            try
            {
                for (var restart = 0; restart < 2; restart++)
                {
                    DbContext.CloseDB();
                    SnapshotRestoreUtility.ClearStateDestroyed();
                    DbContext.Initialize();
                    SnapshotRestoreUtility.RecallStateDestroyed();
                    Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
                    Assert.Empty(DbContext.DB_Settings.GetCollection("state_writer_failure").FindAll());
                    Assert.False(await BlockValidatorService.ValidateBlock(block, false, validateOnly: true));
                }
                Assert.True(StateTreiStatusService.SetSynced(Tip));
                SnapshotRestoreUtility.ClearStateDestroyed();
                Assert.True(await BlockValidatorService.ValidateBlock(block, false, validateOnly: true));
            }
            finally { SnapshotRestoreUtility.ClearStateDestroyed(); }
        }

        /// <summary>A writer that does not fail and writes no more is taken for dead after a while, not at once: it may only be late.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWriterThatStandsStill_EndsTheNode(bool logOfFourGigabytes)
        {
            var db = DbContext.DB_DNR;
            Commits(db, 5);
            Assert.Null(StoreCheckpoint.Try(db));
            var release = HoldTheLogWriter(db);
            Commits(db, 1);
            var length = Disk(db).GetType().GetField("_logLength", Any)!;
            var was = (long)length.GetValue(Disk(db))!;
            if (logOfFourGigabytes) length.SetValue(Disk(db), (4L << 30) - 8192);     // a page less than its length
            StoreCheckpoint.WriterDeadAfter = TimeSpan.FromMilliseconds(300);
            StoreCheckpoint.Tick();
            Assert.False(NodeShutdown.Stopping);
            await Task.Delay(500);
            StoreCheckpoint.Tick();
            Assert.Equal(NodeShutdown.StayDownCode, await Ended());
            Assert.False(MarkedCleanAtTheEnd());
            length.SetValue(Disk(db), was);
            release();
        }

        /// <summary>
        /// Every store that hangs makes a look a second longer, so the next tick often falls into one. It is made up for at the next
        /// second: left out for half a minute, a node with more stores that hang would end later, not sooner.
        /// </summary>
        [Fact]
        public async Task ATickThatFindsALookUnderWay_IsMadeUpForAtOnce()
        {
            var tickAt = typeof(StoreCheckpoint).GetField("_tickAt", BindingFlags.Static | BindingFlags.NonPublic)!;
            var ticking = typeof(StoreCheckpoint).GetField("_ticking", BindingFlags.Static | BindingFlags.NonPublic)!;
            var stores = new[] { DbContext.DB_DNR, DbContext.DB_Peers };
            foreach (var db in stores) { Commits(db, 5); Assert.Null(StoreCheckpoint.Try(db)); }
            var release = stores.Select(db => HoldTheLogWriter(db)).ToList();
            foreach (var db in stores) Commits(db, 5);
            (StoreCheckpoint.WriterDeadAfter, StoreCheckpoint.SoonPages) = (TimeSpan.FromMilliseconds(300), 1);
            tickAt.SetValue(null, DateTime.MinValue);
            StoreCheckpoint.OnTimer();                                                  // the first tick: both stand still from here on
            Assert.False(NodeShutdown.Stopping);

            var look = Task.Run(StoreCheckpoint.OnTimer);
            Assert.True(SpinWait.SpinUntil(() => (int)ticking.GetValue(null)! == 1, 5_000));
            tickAt.SetValue(null, DateTime.MinValue);                                   // the half minute is over
            StoreCheckpoint.OnTimer();
            Assert.False(look.IsCompleted);
            await look;
            Assert.False(NodeShutdown.Stopping);
            StoreCheckpoint.OnTimer();                                                  // a second later
            Assert.Equal(NodeShutdown.StayDownCode, await Ended());
            foreach (var end in release) end();
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ALogWriterThatEndedWithItsFlagSet_AllowsTheNextCommitToReachDisk(bool queued, bool reader)
        {
            var db = DbContext.DB_DNR;
            Commits(db, 5);
            Assert.Null(StoreCheckpoint.Try(db));
            var queue = Get(Disk(db), "Queue");
            var running = queue.GetType().GetField("_running", Any)!;
            Assert.True(((Task)Get(queue, "_task")).IsCompletedSuccessfully);
            running.SetValue(queue, 1);
            try
            {
                if (queued) Commits(db, 1);
                StoreCheckpoint.WriterDeadAfter = TimeSpan.FromMilliseconds(300);
                StoreCheckpoint.Tick();
                await Task.Delay(500);
                if (reader)
                {
                    var release = HoldAReadOf(db);
                    try
                    {
                        StoreCheckpoint.Tick();
                        Assert.False(NodeShutdown.Stopping);
                        Assert.Equal(1, (int)running.GetValue(queue)!);
                    }
                    finally { release(); }
                }
                StoreCheckpoint.Tick();
                Assert.Null(StoreCheckpoint.OnDisk(db));
                Assert.False(NodeShutdown.Stopping);
                Commits(db, 1);
                Assert.Null(StoreCheckpoint.Try(db));
                Assert.Equal(0, WaitingPages(db));
            }
            finally
            {
                if ((int)running.GetValue(queue)! != 0 && Get(queue, "_task") is Task { IsCompletedSuccessfully: true })
                {
                    running.SetValue(queue, 0);
                    queue.GetType().GetMethod("Run", Any)!.Invoke(queue, null);
                }
            }
        }

        /// <summary>
        /// The last task ended, but its predecessor still flushes. Keep one real writer, including when
        /// more commits wait behind it. Work already under way can finish before the stores close.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(64)]
        public async Task AnEarlierWriterStillFlushing_IsNeverRestarted(int during)
        {
            var db = DbContext.DB_AccountStateTrei;
            var expected = new Dictionary<int, int>();
            void Commit(int count)
            {
                for (var i = 0; i < count; i++)
                {
                    var id = expected.Count;
                    var value = id * 31 + 7;
                    Rows(db).Insert(Row(id, value));
                    expected.Add(id, value);
                }
            }
            void Check(LiteDatabase store)
            {
                var actual = Rows(store).FindAll().ToDictionary(r => r["_id"].AsInt32, r => r["V"].AsInt32);
                Assert.Equal(expected.Count, actual.Count);
                foreach (var pair in expected) Assert.Equal(pair.Value, actual[pair.Key]);
            }

            Commit(4);
            Assert.Null(StoreCheckpoint.Try(db));
            using (var work = NodeShutdown.BeginStateWork())
            {
                Assert.NotNull(work);
                using var entered = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var restore = SlowDisk.Under(db, TimeSpan.Zero, onFirstFlush: () =>
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The held flush was never released");
                });
                var queue = Get(Disk(db), "Queue");
                var task = queue.GetType().GetField("_task", Any)!;
                Task? older = null;
                try
                {
                    Commit(1);
                    Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                    older = (Task)task.GetValue(queue)!;
                    Assert.False(older.IsCompleted);
                    Assert.Equal(0, WaitingPages(db));
                    // Only the identity of the last task is staged. The writer, file and commits are real.
                    var ended = Task.CompletedTask;
                    task.SetValue(queue, ended);
                    Commit(during);
                    Assert.Equal(during > 0, WaitingPages(db) > 0);
                    StoreCheckpoint.WriterDeadAfter = TimeSpan.FromMilliseconds(300);
                    StoreCheckpoint.Tick();
                    Assert.False(NodeShutdown.Stopping);
                    await Task.Delay(500);
                    StoreCheckpoint.Tick();
                    Assert.Same(ended, task.GetValue(queue));
                    Assert.Equal(1, (int)Get(queue, "_running"));
                    Assert.NotNull(StoreCheckpoint.OnDisk(db, TimeSpan.Zero));
                    Assert.True(SpinWait.SpinUntil(() => NodeShutdown.Stopping, 5_000));
                    Assert.False(older.IsCompleted);
                    if (during == 0)
                    {
                        // Even without the flag or any queued page, the held flush alone prevents a durable answer.
                        var running = queue.GetType().GetField("_running", Any)!;
                        running.SetValue(queue, 0);
                        try { Assert.NotNull(StoreCheckpoint.OnDisk(db, TimeSpan.Zero)); }
                        finally { running.SetValue(queue, 1); }
                    }
                }
                finally
                {
                    release.Set();
                    if (older != null) await older.WaitAsync(TimeSpan.FromSeconds(15));
                    restore();
                }
                Commit(64);
                AllWritten(db);
                Assert.Null(StoreCheckpoint.Try(db));
                Check(db);
            }
            Assert.Equal(NodeShutdown.StayDownCode, await Ended());
            Assert.False(MarkedCleanAtTheEnd());
            using var reopened = StoreCheckpoint.Open(Path.Combine(_filesAtTheEnd, DbContext.RSRV_DB_ASTATE_TREI));
            Check(reopened);
        }

        /// <summary>Also one that wrote its last page and whose flush does not end: no page waits, and nothing is known to be on disk any more.</summary>
        [Fact]
        public async Task AFlushThatDoesNotEnd_EndsTheNode()
        {
            var db = DbContext.DB_DNR;
            Commits(db, 5);
            Assert.Null(StoreCheckpoint.Try(db));
            var end = SlowDisk.Under(db, TimeSpan.FromSeconds(8));
            Commits(db, 1);
            Assert.True(SpinWait.SpinUntil(() => (int)Get(Get(Disk(db), "Queue"), "Length") == 0, 5_000));
            StoreCheckpoint.WriterDeadAfter = TimeSpan.FromMilliseconds(300);
            StoreCheckpoint.Tick();
            Assert.False(NodeShutdown.Stopping);
            await Task.Delay(500);
            // The last page may have reached the file only after the first look: its time is then counted from the next.
            Assert.True(SpinWait.SpinUntil(() => { StoreCheckpoint.Tick(); Thread.Sleep(50); return NodeShutdown.Stopping || _ended.Task.IsCompleted; }, 5_000));
            Assert.Equal(NodeShutdown.StayDownCode, await Ended());
            end();
        }

        /// <summary>
        /// A writer that gave its place up and took a page after all is still writing it, though the task that came after it has
        /// ended and no page waits.
        /// </summary>
        [Fact]
        public void AStoreWhoseEarlierWriterStillWrites_IsNotOnDisk()
        {
            var db = DbContext.DB_DNR;
            Commits(db, 5);
            Assert.Null(StoreCheckpoint.OnDisk(db));
            var queue = Get(Disk(db), "Queue");
            var running = queue.GetType().GetField("_running", Any)!;
            running.SetValue(queue, 1);
            Assert.NotNull(StoreCheckpoint.OnDisk(db, TimeSpan.FromMilliseconds(100)));
            Assert.Equal("its log writer has not caught up", StoreCheckpoint.Try(db, TimeSpan.Zero));    // nor is its log moved
            running.SetValue(queue, 0);
            Assert.Null(StoreCheckpoint.OnDisk(db));
        }

        /// <summary>A store found dead on the way out keeps the node down, though the exit was asked for with a code that starts it again.</summary>
        [Theory]
        [InlineData(0, 99)]
        [InlineData(99, 99)]
        public async Task AWriterFoundDeadDuringAnExit_KeepsTheNodeDown(int asked, int code)
        {
            Globals.IsWardenMonitoring = true;
            var db = DbContext.DB_DNR;
            Commits(db, 5);
            Assert.Null(StoreCheckpoint.Try(db));
            var queue = Get(Disk(db), "Queue");
            var stream = queue.GetType().GetField("_stream", Any)!;
            var disk = stream.GetValue(queue);
            stream.SetValue(queue, new FailingDisk { OnFlush = true });
            Commits(db, 1);
            Assert.True(SpinWait.SpinUntil(() => ((Task)queue.GetType().GetField("_task", Any)!.GetValue(queue)!).IsFaulted, 10_000));
            Assert.False(NodeShutdown.Stopping);                     // nobody has seen it yet
            await NodeShutdown.ExitAsync(asked, "test");
            Assert.Equal(code, await Ended());
            Assert.False(MarkedCleanAtTheEnd());
            stream.SetValue(queue, disk);
            queue.GetType().GetField("_task", Any)!.SetValue(queue, null);
            queue.GetType().GetField("_running", Any)!.SetValue(queue, 0);
        }

        /// <summary>Every store has to have its writes on disk, not only the one that holds the mark.</summary>
        [Fact]
        public void TheState_IsNotMarkedSynced_WhileAnotherStoreOwesAWrite()
        {
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(200);
            StateTreiStatusService.SetFailed("test");
            Commits(DbContext.DB_DNR, 1);
            var release = HoldTheLogWriter(DbContext.DB_DNR);
            Commits(DbContext.DB_DNR, 1);
            Assert.False(StateTreiStatusService.SetSynced(7));
            Assert.False(StateTreiStatusService.IsSynced());
            release();
            Assert.True(StateTreiStatusService.SetSynced(7));
            Assert.True(StateTreiStatusService.IsSynced());
        }

        /// <summary>The peers, say, may write all the time: a state that is whole is not taken for destroyed because of it.</summary>
        [Fact]
        public void TheState_IsMarkedSynced_WhileAStoreWithNothingOfItOwesAWrite()
        {
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(200);
            StateTreiStatusService.SetFailed("test");
            Commits(DbContext.DB_Peers, 1);
            var release = HoldTheLogWriter(DbContext.DB_Peers);
            Commits(DbContext.DB_Peers, 1);
            try { Assert.True(StateTreiStatusService.SetSynced(7)); }
            finally { release(); }
            // Every collection a block's apply counts its lost writes in is in one of the stores that are waited for.
            var waitedFor = StateSnapshotService.StateStores.Append(DbContext.DB).ToHashSet();
            var elsewhere = DbContext.Stores().Where(x => !waitedFor.Contains(x.Db)).ToList();
            _output.WriteLine(string.Join(", ", elsewhere.Select(x => x.Name)));
            Assert.Empty(elsewhere.SelectMany(x => x.Db.GetCollectionNames().Intersect(StateData.StateCollections()).Select(name => $"{x.Name}.{name}")));
        }

        /// <summary>A streak of clean blocks marks nothing while a store owes a write; the next block asks again.</summary>
        [Fact]
        public void ProbationPasses_OnlyOnceEveryStoreIsOnDisk()
        {
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(100);
            BlockValidatorService.ResetProbationForTests();
            try
            {
                void Clean(long h) => BlockValidatorService.AdvanceProbation(new Block { Height = h, Transactions = new List<VfxTx>() }, stateApplied: true);
                StateTreiStatusService.SetFailed("test");
                Commits(DbContext.DB_DNR, 1);
                var release = HoldTheLogWriter(DbContext.DB_DNR);
                Commits(DbContext.DB_DNR, 1);
                for (var h = 1; h <= BlockValidatorService.STATE_PROBATION_BLOCKS + 1; h++) Clean(h);
                Assert.False(StateTreiStatusService.IsSynced());
                release();
                Clean(BlockValidatorService.STATE_PROBATION_BLOCKS + 2);
                Assert.True(StateTreiStatusService.IsSynced());
            }
            finally { BlockValidatorService.ResetProbationForTests(); }
        }

        /// <summary>
        /// The privacy store's one rebuild from the chain is taken for done only once it is on disk and the snapshots from
        /// before it are marked unusable: until then the next start does it again.
        /// </summary>
        [Fact]
        public async Task ThePrivacyRebuild_IsMarkedDone_OnlyOnceItIsOnDisk()
        {
            await Start();
            var marker = FileOf(VerifiedXCore.Privacy.PrivacyDbRebuildService.RebuiltMarkerFileName);
            var prior = StoreCheckpoint.RepairWait;
            StoreCheckpoint.RepairWait = TimeSpan.FromMilliseconds(200);
            try
            {
                SnapshotManifest.GetManifest()!.Upsert(new SnapshotManifest { SlotId = 1, Height = Tip, Status = SnapshotSlotStatus.Valid, SchemaVersion = SnapshotManifest.CurrentSchemaVersion });
                Commits(DbContext.DB_Privacy, 1);
                var release = HoldTheLogWriter(DbContext.DB_Privacy);
                Commits(DbContext.DB_Privacy, 1);                    // the chain here has nothing private: this stands for the rebuild's last write
                await VerifiedXCore.Privacy.PrivacyDbRebuildService.EnsureRebuiltOnceAtStartupAsync(_ => { });
                Assert.False(File.Exists(marker));
                release();
                await VerifiedXCore.Privacy.PrivacyDbRebuildService.EnsureRebuiltOnceAtStartupAsync(_ => { });
                Assert.True(File.Exists(marker));
                Assert.NotEqual(SnapshotSlotStatus.Valid, SnapshotManifest.GetManifest()!.FindById(1).Status);
            }
            finally { StoreCheckpoint.RepairWait = prior; }
        }

        /// <summary>
        /// A disk with too little room for a restore keeps the node from starting only when there is a restore: not when the
        /// snapshot is of another branch, or the restore may not remove the blocks above it because they may be final.
        /// </summary>
        [Theory]
        [InlineData("its own", true)]
        [InlineData("of another branch", false)]
        [InlineData("below what may be final", false)]
        public async Task TheRoomForARestore_IsAskedFor_OnlyWhenTheRestoreWouldTakeTheSnapshot(string snapshot, bool asked)
        {
            await Start();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            SnapshotManifest.GetManifest()!.Upsert(new SnapshotManifest
            {
                SlotId = 1, Height = Tip, Status = SnapshotSlotStatus.Valid, SchemaVersion = SnapshotManifest.CurrentSchemaVersion,
                BlockHash = snapshot == "of another branch" ? "another" : BlockchainData.GetBlockByHeight(Tip)!.Hash,
            });
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                if (snapshot == "below what may be final")
                {
                    Globals.FinalityEnforceHeight = 1;
                    Finality.AcceptedFinalReadFailsForTests = true;                             // the node's mark of its last final block
                }
                StoreCheckpoint.FreeDiskBytes = _ => 64L << 20;                                 // enough to open the stores, not for a restore
                Assert.Equal(asked, StoreCheckpoint.NoRoomForRestore() != null);
                if (!asked) Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(Tip));
                Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            }
            finally
            {
                Globals.FinalityEnforceHeight = prior;
                Finality.AcceptedFinalReadFailsForTests = false;
            }
        }

        /// <summary>A disk that is full: the node ends before it opens a store, and writes nothing.</summary>
        [Fact]
        public void OnAFullDisk_NoStoreIsOpened()
        {
            var (open, ended) = (DbContext.DB, -1);
            NodeShutdown.EndProcess = code => ended = code;
            StoreCheckpoint.FreeDiskBytes = _ => 1 << 20;
            StartupService.StartupDatabase();
            Assert.Equal(1, ended);
            Assert.Same(open, DbContext.DB);
        }

        [Fact]
        public void AfterAWalletRebuild_TheNextSaveWaitsForTheCurrentLogWriter()
        {
            var db = DbContext.DB_Wallet;
            Rows(db).Insert(Row(1, 100));
            AllWritten(db);
            DbContext.RebuildWallet();
            Assert.Same(db, DbContext.DB_Wallet);

            var release = HoldTheLogWriter(db);
            try
            {
                Rows(db).Insert(Row(2, 200));
                Assert.True(WaitingPages(db) > 0);
                Assert.Contains("has not caught up", StoreCheckpoint.OnDisk(db, TimeSpan.FromMilliseconds(100)));
            }
            finally { release(); }
            AllWritten(db);

            // Read the files as a fresh start would, before a clean close can move the log.
            _filesAtTheEnd = CopyOfTheFiles();
            using var opened = new LiteDatabase(Path.Combine(_filesAtTheEnd, DbContext.RSRV_DB_WALLET_NAME));
            Assert.Equal(100, Rows(opened).FindById(1)["V"].AsInt32);
            Assert.Equal(200, Rows(opened).FindById(2)["V"].AsInt32);
        }

        /// <summary>
        /// A rebuild of the wallet's file that fails after the rows were written anew: the store is opened again from its file,
        /// with every row, and takes writes.
        /// </summary>
        [Fact]
        public void AWalletRebuildThatFails_LeavesAStoreReadFromItsFile()
        {
            const int count = 3_000;
            var before = DbContext.DB_Wallet;
            before.GetCollection("rows").InsertBulk(Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["Pad"] = new string('x', 2_000) }));
            Assert.Null(StoreCheckpoint.Try(before));
            using var stop = new ManualResetEventSlim();
            var held = false;
            var holder = new Thread(() =>
            {
                while (!stop.IsSet && !held)
                    try { if (LogPages(FileOf(DbContext.RSRV_DB_WALLET_NAME)) > 200) { HoldAWrittenPage(before); held = true; } }
                    catch (Exception) { }                            // the cache changes under it: again
            }) { IsBackground = true };
            holder.Start();
            var failed = Xunit.Record.Exception(DbContext.RebuildWallet);
            stop.Set();
            holder.Join();
            Assert.True(held);
            Assert.NotNull(failed);
            Assert.NotSame(before, DbContext.DB_Wallet);
            Assert.Equal(Enumerable.Range(1, count), DbContext.DB_Wallet.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32));
            DbContext.DB_Wallet.GetCollection("rows").Insert(new BsonDocument { ["_id"] = count + 1 });
            Assert.Null(StoreCheckpoint.Try(DbContext.DB_Wallet));
            Assert.Equal(count + 1, DbContext.DB_Wallet.GetCollection("rows").Count());
        }

        /// <summary>With no snapshot there is no restore, and no room is needed for one.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANodeThatHasToRestore_OnADiskWithoutRoom_DoesNotStart(bool snapshot)
        {
            await Start();
            if (snapshot) SnapshotManifest.GetManifest()!.Upsert(new SnapshotManifest { SlotId = 1, Height = Tip, Status = SnapshotSlotStatus.Valid, SchemaVersion = SnapshotManifest.CurrentSchemaVersion });
            Globals.IsWardenMonitoring = true;
            var rec = Settings.GetSettings()!;
            rec.CorrectShutdown = false;
            rec.LastShutdown = DateTime.Now.AddMinutes(-5);
            Settings.GetSettingsDb()!.Update(rec);
            Settings.StartRecorded = false;                          // this run has not begun yet
            StateTreiStatusService.SetSynced(Tip);
            StoreCheckpoint.FreeDiskBytes = _ => 1 << 20;
            await StartupService.RunSettingChecks();
            Assert.Equal(snapshot, NodeShutdown.Stopping || _ended.Task.IsCompleted);
            if (!snapshot) { Assert.True(Settings.StartRecorded); return; }
            Assert.Equal(99, await Ended());
            Assert.False(MarkedCleanAtTheEnd());
        }

        // ── Opening and closing ──────────────────────────────────────────────────────────────────

        [Fact]
        public void EveryStore_IsOpenedWithLiteDbsOwnCheckpointsOff()
        {
            Assert.True(DbContext.Stores().Count > 25);
            Assert.All(DbContext.Stores(), x => Assert.Equal(0, x.Db.CheckpointSize));
        }

        [Fact]
        public void AFileWithTheOldSetting_IsChangedByItsFirstOpen_AndABuildThatKnowsNothingOfItStillReadsIt()
        {
            var file = Path.Combine(Path.GetTempPath(), $"store_{Guid.NewGuid():N}.db");
            try
            {
                using (var old = new TestStore(file)) { old.CheckpointSize = 1000; Commits(old, 50); Assert.Equal(1000, old.CheckpointSize); }
                var db = StoreCheckpoint.Open(file);
                Assert.Equal(0, db.CheckpointSize);
                Commits(db, 1500);
                Assert.True(SpinWait.SpinUntil(() => LogPages(file) >= 1500, 30_000));      // none ran in a commit
                StoreCheckpoint.Release(db);                                                              // as a stop without our close
                Assert.True(LogPages(file) >= 1500);

                using (var old = new TestStore(file))                                   // no setting, no helper
                {
                    Assert.Equal(1499, Rows(old).FindById(49)["V"].AsInt32);
                    Commits(old, 1600);
                    old.Checkpoint();
                    Assert.Equal(1599, Rows(old).FindById(49)["V"].AsInt32);
                }
                db = StoreCheckpoint.Open(file);
                Assert.Equal(1599, Rows(db).FindById(49)["V"].AsInt32);
                Assert.Null(StoreCheckpoint.Close("the store", db));
            }
            finally { File.Delete(file); File.Delete(LogOf(file)); }
        }

        [Fact]
        public void ACloseWithAFullLog_LeavesNoLog_AndEveryRow()
        {
            var file = FileOf(DbContext.RSRV_DB_DNR);
            Commits(DbContext.DB_DNR, 1500);
            Assert.True(SpinWait.SpinUntil(() => LogPages(file) >= 1500, 30_000));
            DbContext.CloseDB();
            Assert.Equal(0, LogPages(file));
            DbContext.Initialize();
            Assert.Equal(50, Rows(DbContext.DB_DNR).Count());
            Assert.Equal(1499, Rows(DbContext.DB_DNR).FindById(49)["V"].AsInt32);
        }

        /// <summary>
        /// A commit that waited for a checkpoint keeps its number, and the numbers begin again: a log can hold two transactions
        /// of one number. The next open must still read the newest rows of each.
        /// </summary>
        [Fact]
        public void ALogWithTwoTransactionsOfOneNumber_IsReadAsItWasWritten()
        {
            var file = Path.Combine(GetPathUtility.GetDatabasePath(), "one_number.db");
            var db = StoreCheckpoint.Open(file);
            var rows = db.GetCollection("rows");
            for (var i = 0; i < 5; i++) rows.Insert(new BsonDocument { ["_id"] = i, ["V"] = 0 });
            Assert.Null(StoreCheckpoint.Try(db));

            var index = Get(StoreCheckpoint.EngineOf(db), "_walIndex");
            var last = index.GetType().GetField("_lastTransactionID", Any)!;
            rows.Update(new BsonDocument { ["_id"] = 1, ["V"] = 1 });
            var number = (int)last.GetValue(index)!;
            rows.Update(new BsonDocument { ["_id"] = 1, ["V"] = 2 });
            last.SetValue(index, number - 1);
            db.GetCollection("others").Insert(new BsonDocument { ["_id"] = 1 });       // the number of the update to 1, again
            Assert.Equal(number, (int)last.GetValue(index)!);
            Assert.Null(StoreCheckpoint.OnDisk(db));

            // As a process that ends here leaves the files.
            string Copy(string name)
            {
                foreach (var (from, to) in new[] { (file, Path.Combine(GetPathUtility.GetDatabasePath(), name)), (LogOf(file), LogOf(Path.Combine(GetPathUtility.GetDatabasePath(), name))) })
                {
                    using var source = new FileStream(from, System.IO.FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var target = File.Create(to);
                    source.CopyTo(target);
                }
                return Path.Combine(GetPathUtility.GetDatabasePath(), name);
            }
            using (var plain = new LiteDatabase(Copy("plain.db"))) Assert.Equal(1, plain.GetCollection("rows").FindById(1)["V"].AsInt32);   // what LiteDB alone reads
            var opened = StoreCheckpoint.Open(Copy("opened.db"));
            Assert.Equal(2, opened.GetCollection("rows").FindById(1)["V"].AsInt32);
            Assert.Equal(1, opened.GetCollection("others").Count());
            Assert.Null(StoreCheckpoint.Close("the copy", opened));
            Assert.Null(StoreCheckpoint.Close("the store", db));
        }

        /// <summary>
        /// A large write that began while a checkpoint had the store, and is undone: nothing of it may reach the data file. LiteDB
        /// writes it to the log before its end once all open transactions together hold 100,000 pages; reads that are open
        /// count a thousand each, which keeps this one small.
        /// </summary>
        [Fact]
        public void ALargeWriteThatIsUndone_LeavesNothingInTheDataFile_WhateverNumberItHas()
        {
            const int count = 9_000;
            var path = Path.Combine(GetPathUtility.GetDatabasePath(), "undone.db");
            var db = StoreCheckpoint.Open(path);
            var (rows, others) = (db.GetCollection("rows"), db.GetCollection("others"));
            BsonDocument Of(int id, int v) => new() { ["_id"] = id, ["V"] = v, ["Pad"] = new string('x', 7000) };   // a page each
            rows.Insert(Enumerable.Range(1, count).Select(i => Of(i, 1)));
            Commits(db, 2);                                          // something for the held reads
            for (var i = 0; i < 20; i++) rows.FindById(1);
            var last = Get(StoreCheckpoint.EngineOf(db), "_walIndex").GetType().GetField("_lastTransactionID", Any)!;
            int Last() => (int)last.GetValue(Get(StoreCheckpoint.EngineOf(db), "_walIndex"))!;
            var gate = (ReaderWriterLockSlim)Get(Get(StoreCheckpoint.EngineOf(db), "_locker"), "_transaction");

            using var begun = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            using var written = new ManualResetEventSlim();
            using var end = new ManualResetEventSlim();
            var large = new Thread(() =>
            {
                db.BeginTrans();
                begun.Set();
                go.Wait();
                for (var i = 1; i <= count; i++) rows.Update(Of(i, 2));
                written.Set();
                end.Wait();
                db.Rollback();
            }) { IsBackground = true };
            var number = 0;
            StoreCheckpoint.BeforeCheckpointForTests = x =>
            {
                if (!ReferenceEquals(x, db) || number != 0) return;
                large.Start();
                Assert.True(SpinWait.SpinUntil(() => gate.WaitingReadCount == 1, 10_000));
                number = Last();                                     // it has its number, and waits
            };
            var disk = TimeSpan.FromSeconds(60);                     // for nine thousand pages, whatever the disk
            Assert.Null(StoreCheckpoint.Try(db, disk));
            begun.Wait();
            Assert.True(number > 0);
            do others.Insert(new BsonDocument { ["_id"] = Last() }); while (Last() < number + 5);
            var held = Enumerable.Range(0, 95).Select(_ => HoldAReadOf(db)).ToList();
            go.Set();
            written.Wait();
            Assert.Null(StoreCheckpoint.OnDisk(db, disk));
            Assert.True(LogPages(path) > 1_000);                     // part of it is in the log
            end.Set();
            large.Join();
            held.ForEach(x => x());
            Assert.Null(StoreCheckpoint.Try(db, disk));
            Assert.Equal(0, rows.Count(Query.EQ("V", 2)));
            Assert.Equal(count, rows.Count(Query.EQ("V", 1)));
            Assert.Null(StoreCheckpoint.Close("the store", db));
        }

        /// <summary>A slot that is copied whole is written in batches, by a block or beside the blocks: the log is moved between them, and never holds the whole copy.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASnapshotCopiedWhole_IsMovedAsItIsWritten(bool beside)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            const int count = 12_000;
            var accounts = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);
            accounts.InsertBulk(Enumerable.Range(0, count).Select(i => new BsonDocument { ["Key"] = "xMany" + i, ["Balance"] = 1M, ["LastModifiedHeight"] = 1L, ["Pad"] = new string('x', 1_000) }));
            Assert.Null(StoreCheckpoint.Try(DbContext.DB_AccountStateTrei, TimeSpan.FromSeconds(60)));
            Assert.Null(StoreCheckpoint.Try(DbContext.DB_Snapshot));
            (StoreCheckpoint.DuePages, StoreCheckpoint.LongPages, StoreCheckpoint.Patience, StoreCheckpoint.AgainAfter) = (100, 100, TimeSpan.FromSeconds(60), TimeSpan.Zero);
            StoreCheckpoint.ResetStepsForTests();
            var (file, longest, moved) = (FileOf(DbContext.RSRV_DB_SNAPSHOT), 0L, 0);
            StoreCheckpoint.BeforeCheckpointForTests = db =>
            {
                if (!ReferenceEquals(db, DbContext.DB_Snapshot) || LogPages(file) < 100) return;
                (longest, moved) = (Math.Max(longest, LogPages(file)), moved + 1);
                StoreCheckpoint.ResetStepsForTests();                // no rest: every step may wait for the disk
            };
            await StateSnapshotService.UpdateCycleAsync(100, "h100", rebuildInBackground: beside);
            if (beside) Assert.True(await StateSnapshotService.RebuildCopy!);
            _output.WriteLine($"moved {moved} times, longest log {longest} pages");
            Assert.True(moved >= (beside ? 10 : 5), $"moved {moved} times, longest log {longest} pages");
            var slot = DbContext.DB_Snapshot.GetCollectionNames().Single(x => x.EndsWith("_astate"));
            Assert.True(DbContext.DB_Snapshot.GetCollection(slot).Count() >= count);
        }

        /// <summary>The timer runs before the start rebuilds, reverts or resets anything: those take long, and a log writer that dies meanwhile is seen.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void TheTimer_RunsBeforeTheStartChangesTheState()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(dir!.FullName, "VerifiedXCore", "Program.cs"))) dir = dir.Parent;
            var start = File.ReadAllText(Path.Combine(dir.FullName, "VerifiedXCore", "Program.cs"));
            int At(string call) => start.IndexOf(call, StringComparison.Ordinal) is >= 0 and var at ? at : throw new InvalidOperationException($"{call} is not there");
            Assert.True(At("StartupService.StartupDatabase()") < At("StoreCheckpoint.StartTimer()"));
            foreach (var later in new[] { "PrivacyDbRebuildService.EnsureRebuiltOnceAtStartupAsync()", "StoreCheckpoint.All()", "StoreCheckpoint.Require(", "BlockRollbackUtility.ResetTreis()", "StartupService.RunSettingChecks(" })
                Assert.True(At("StoreCheckpoint.StartTimer()") < At(later), later);
        }

        [Fact]
        public void ASecondCloseOfTheSameStore_DoesNotRetryADisposedHandle()
        {
            var file = Path.Combine(Path.GetTempPath(), $"twice_{Guid.NewGuid():N}.db");
            var prior = StoreCheckpoint.BeforeDisposeForTests;
            try
            {
                var db = StoreCheckpoint.Open(file);
                Rows(db).Insert(Row(1, 100));
                var disposals = 0;
                StoreCheckpoint.BeforeDisposeForTests = closing =>
                {
                    if (ReferenceEquals(closing, db)) disposals++;
                };
                Assert.Null(StoreCheckpoint.Close("first", db));
                Assert.Null(StoreCheckpoint.Close("again", db));
                Assert.Equal(1, disposals);

                var reopened = StoreCheckpoint.Open(file);
                Assert.Equal(100, Rows(reopened).FindById(1)["V"].AsInt32);
                Rows(reopened).Insert(Row(2, 200));
                Assert.Null(StoreCheckpoint.Close("reopened", reopened));
                var checkedAgain = StoreCheckpoint.Open(file);
                Assert.Equal(200, Rows(checkedAgain).FindById(2)["V"].AsInt32);
                Assert.Null(StoreCheckpoint.Close("last", checkedAgain));
            }
            finally
            {
                StoreCheckpoint.BeforeDisposeForTests = prior;
                File.Delete(file);
                File.Delete(LogOf(file));
            }
        }

        /// <summary>A store whose log writer needs longer than the node waits for it is still closed at the end of a test, and the output says so.</summary>
        [Fact]
        public void AStoreThatIsLateToClose_IsClosedAllTheSame_AndTold()
        {
            var db = DbContext.DB_DNR;
            var release = HoldTheLogWriter(db);
            Commits(db, 5);
            var late = Task.Run(async () => { await Task.Delay(3_000); release(); });       // the node's wait is one second here
            var told = new List<string>();
            TestStores.CloseAll(told.Add);
            late.Wait();
            // Reopen the set as a node does. The fixture also checks its rows before it closes the stores.
            DbContext.Initialize();
            Assert.Contains("DB_DNR closed only after", Assert.Single(told));
            Assert.Equal(5, Rows(DbContext.DB_DNR).Count());
        }

        /// <summary>A store of the tests' own keeps what it writes in its log, as the node's do: none of its commits runs a checkpoint.</summary>
        [Fact]
        public void AStoreOfTheTests_RunsNoCheckpointOfItsOwn()
        {
            var file = Path.Combine(Path.GetTempPath(), $"own_{Guid.NewGuid():N}.db");
            try
            {
                foreach (var open in new Func<TestStore>[] { () => new TestStore($"Filename={file}"), () => new TestStore(new ConnectionString { Filename = file }), () => new TestStore(new MemoryStream()) })
                    using (var db = open()) Assert.Equal(0, db.CheckpointSize);
                using (var db = new TestStore(new ConnectionString { Filename = file, ReadOnly = true })) Assert.Equal(0, db.CheckpointSize);
            }
            finally { File.Delete(file); File.Delete(LogOf(file)); }
        }

        // ── Nothing goes around it ───────────────────────────────────────────────────────────────

        /// <summary>LiteDB's own close throws when it meets the log writer at work. The node's waits for it, and the last writes are there at the next open.</summary>
        [Fact]
        public void AStoreWhoseWriterIsAtWork_IsClosedOnceItHasEnded()
        {
            var file = Path.Combine(Path.GetTempPath(), $"release_{Guid.NewGuid():N}.db");
            try
            {
                var db = StoreCheckpoint.Open(file);
                Commits(db, 10);
                var release = HoldTheLogWriter(db, active: false);
                Commits(db, 20);
                Assert.Contains("queue should be empty", Assert.ThrowsAny<Exception>(() => db.Dispose()).ToString());
                var late = Task.Run(async () => { await Task.Delay(300); release(); });
                StoreCheckpoint.Release(db);
                late.Wait();
                db = StoreCheckpoint.Open(file);
                Assert.Equal(19, Rows(db).FindById(19)["V"].AsInt32);
                Assert.Null(StoreCheckpoint.Close("the store", db));
            }
            finally { File.Delete(file); File.Delete(LogOf(file)); }
        }

        private static IEnumerable<(string Name, string Text)> ShippedCode()
        {
            var root = AppContext.BaseDirectory;
            while (!Directory.Exists(Path.Combine(root, "VerifiedXCore", "Services"))) root = Path.GetDirectoryName(root)!;
            root = Path.Combine(root, "VerifiedXCore");
            var sep = Path.DirectorySeparatorChar;
            return Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}"))
                .Select(f => (Path.GetFileName(f), Regex.Replace(File.ReadAllText(f), "//.*", "")));
        }

        /// <summary>
        /// A store is closed by StoreCheckpoint alone, which waits for the log writer. The one that a `using` closes is a copy in
        /// memory that is only read (OpenCopy).
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void NoOtherCodeClosesAStore()
        {
            var found = new List<string>();
            foreach (var (name, text) in ShippedCode().Where(x => x.Name != "StoreCheckpoint.cs"))
            {
                var opened = Regex.Matches(text, @"\b(\w+)\s*=\s*StoreCheckpoint\s*\.\s*Open\s*\(").Select(m => m.Groups[1].Value)
                    .Concat(Regex.Matches(text, @"\b(?:I?LiteDatabase|var)\??\s+(\w+)\s*=\s*(?:DbContext\s*\.\s*)?DB(?:_\w+)?\s*[;,)]").Select(m => m.Groups[1].Value))
                    .Concat(Regex.Matches(text, @"\bI?LiteDatabase\??\s+(\w+)").Select(m => m.Groups[1].Value)).Append(@"DB(?:_\w+)?").Distinct();
                if (Regex.IsMatch(text, $@"\b(?:{string.Join("|", opened)})\s*[?!]?\s*\.\s*Dispose\s*\(")
                    || Regex.IsMatch(text, @"\busing\b[^;{]*\bStoreCheckpoint\s*\.\s*Open\s*\(") || Regex.IsMatch(text, @"\.\s*Db\s*[?!]?\s*\.\s*Dispose\s*\("))
                    found.Add(name);
            }
            Assert.Empty(found);
        }

        /// <summary>A test's own store closes with everything in its file also when its log writer is gone.</summary>
        [Fact]
        public void ATestStoreWhoseWriterIsGone_ClosesWithItsRows()
        {
            var file = Path.Combine(Path.GetTempPath(), $"writer_gone_{Guid.NewGuid():N}.db");
            try
            {
                using (var db = new TestStore(file) { Patience = TimeSpan.FromMilliseconds(300) })
                {
                    db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                    NodeShutdownTests.HoldTheLogWriter(db);
                    db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
                }
                using var again = new TestStore(file);
                Assert.Equal(2, again.GetCollection("rows").Count());
            }
            finally { foreach (var left in new[] { file, file.Replace(".db", "-log.db") }) File.Delete(left); }
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void NoOtherCodeOpensAStore_OrCheckpointsOne()
        {
            // The opener supplies the node's wrapper and the wrapper forwards the checkpoint.
            // Exclude precisely these two expressions, so a second call in either file still counts.
            static string WithoutOne(string text, string permitted)
            {
                var at = text.IndexOf(permitted, StringComparison.Ordinal);
                Assert.True(at >= 0, permitted);
                return text.Remove(at, permitted.Length);
            }
            var found = ShippedCode()
                .Select(x => (x.Name, Text: x.Name switch
                {
                    "DbContext.cs" => WithoutOne(x.Text, "new StoreRoom(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings { Filename = file }))"),
                    "StoreRoom.cs" => WithoutOne(x.Text, "public int Checkpoint() => _store.Checkpoint();"),
                    _ => x.Text
                }))
                .Where(x => Regex.IsMatch(x.Text,
                    @"\.\s*Checkpoint\s*\(\s*\)|\bnew\s+(LiteDB\.)?(Engine\.)?Lite(Database|Engine|Repository)\s*\(|\.\s*CheckpointSize\b|\.\s*Rebuild\s*\(\s*\)|\bLiteDatabase\??\s+\w+\s*=\s*new\s*\(|\bPRAGMA\b"))
                .Select(x => x.Name);
            Assert.Equal(new[] { "StoreCheckpoint.cs" }, found);
        }
    }
}
