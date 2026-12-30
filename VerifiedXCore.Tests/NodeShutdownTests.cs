using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VBTCWithdrawalStoreRebuildService = VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A shutdown is marked clean only when it is: the block being applied is finished, no other begins, every store is closed
    /// with what it was given on disk, and the mark is written last. On every way out of the node. Otherwise the mark stays
    /// unset, and the next start restores the state as after a crash. An ordinary stop is clean and causes no restore.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class NodeShutdownTests : MembershipChainTestBase
    {
        private readonly V _receiver = NewKey();
        private readonly bool _priorTimers = Globals.StopAllTimers;
        private readonly TimeSpan _priorLimit = NodeShutdown.Limit;
        private readonly Action<int> _priorEnd = NodeShutdown.EndProcess;
        private readonly TaskCompletionSource<int> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<string?> _priorRestartVariable = NodeShutdown.SetRestartVariable;
        private readonly TimeSpan _priorQuiet = NodeShutdown.QuietAfterSends;
        private readonly List<string?> _restartVariable = new();
        private readonly TimeSpan _priorLastWrite = NodeShutdown.LastWrite;
        private readonly Action<int> _priorEndNow = NodeShutdown.EndProcessNow;
        private readonly Func<Task> _priorDeparture = ValidatorService.BroadcastDeparture;
        private readonly (object?, object?) _priorNotice = (Registered.Value, Announced.Value);
        private bool _markAtTheEnd;
        private string _filesAtTheEnd = "";
        private string _filesAtForcedExit = "";

        public NodeShutdownTests()
        {
            NodeShutdown.ResetForTests();
            // The process ends here: what is on disk at that moment is all the next start has.
            NodeShutdown.EndProcess = code => { _filesAtTheEnd = CopyOfTheFiles(); _ended.TrySetResult(code); };
            NodeShutdown.SetRestartVariable = value => { lock (_restartVariable) _restartVariable.Add(value); };   // never the user's own
            Assert.True(Settings.RecordStartAsync().GetAwaiter().GetResult());
            Assert.False(Settings.GetSettings()!.CorrectShutdown);
        }

        public override void Dispose()
        {
            StateData.ApplyStepForTests = null;
            NodeShutdown.BeforeStoresCloseForTests = null;
            NodeShutdown.StoresClosedForTests = null;
            LetTheExitEnd();
            NodeShutdown.EndProcess = _priorEnd;
            NodeShutdown.Limit = _priorLimit;
            NodeShutdown.SetRestartVariable = _priorRestartVariable;
            NodeShutdown.QuietAfterSends = _priorQuiet;
            NodeShutdown.LastWrite = _priorLastWrite;
            NodeShutdown.EndProcessNow = _priorEndNow;
            ValidatorService.BroadcastDeparture = _priorDeparture;
            Settings.StartWrittenForTests = null;
            NodeShutdown.BeforeTheMarkForTests = null;
            NodeShutdown.AfterLogWaitsForTests = null;
            (Registered.Value, Announced.Value) = _priorNotice;
            VBTCWithdrawalStoreRebuildService.BlockScannedForTests = null;
            NodeShutdown.ResetForTests();
            Globals.StopAllTimers = _priorTimers;
            base.Dispose();
            if (Directory.Exists(_filesAtTheEnd)) Directory.Delete(_filesAtTheEnd, true);
            if (Directory.Exists(_filesAtForcedExit)) Directory.Delete(_filesAtForcedExit, true);
        }

        /// <summary>
        /// Before a test gives up its node: an exit it left under way, as one that failed in the middle of it does, would go on
        /// into the next test and end that one's node, with its own code, or the whole run.
        /// </summary>
        internal static void LetTheExitEnd()
        {
            var exit = (Task?)typeof(NodeShutdown).GetField("_exit", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
            if (exit is null or { IsCompleted: true }) return;
            var limit = NodeShutdown.HardLimit;
            NodeShutdown.ResetForTests();                        // what the test still holds is let go of
            exit.Wait(limit);
        }

        // ── The files a process that ends now leaves ─────────────────────────────────────────────

        internal static string CopyOfTheFiles()
        {
            var copy = Path.Combine(Path.GetTempPath(), $"shutdown_copy_{Guid.NewGuid():N}");
            Directory.CreateDirectory(copy);
            foreach (var file in Directory.GetFiles(GetPathUtility.GetDatabasePath(), "*.db"))
            {
                using var from = new FileStream(file, System.IO.FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var to = File.Create(Path.Combine(copy, Path.GetFileName(file)));
                from.CopyTo(to);
            }
            return copy;
        }

        internal static T FromFiles<T>(string folder, string file, Func<LiteDatabase, T> read)
        {
            using var db = new LiteDatabase(Path.Combine(folder, file));
            return read(db);
        }

        private static bool MarkedClean(string folder) =>
            FromFiles(folder, DbContext.RSRV_DB_SETTINGS, db => db.GetCollection(DbContext.RSRV_SETTINGS).FindAll().Single()["CorrectShutdown"].AsBoolean);

        private decimal ReceivedIn(string folder) => FromFiles(folder, DbContext.RSRV_DB_ASTATE_TREI,
            db => db.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI).FindOne(x => x.Key == _receiver.Address)?.Balance ?? 0M);

        private async Task<int> Ended(int seconds = 60)
        {
            Assert.Same(_ended.Task, await Task.WhenAny(_ended.Task, Task.Delay(TimeSpan.FromSeconds(seconds))));
            _markAtTheEnd = MarkedClean(_filesAtTheEnd);
            return await _ended.Task;
        }

        // ── A block held while its state is applied ──────────────────────────────────────────────

        private VfxTx Transfer()
        {
            var sender = Casters[0];
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = _receiver.Address, Amount = 1.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.TX, Data = "[\"memo\"]",
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        /// <summary>A block stored and in the middle of its apply until <paramref name="go"/> is set.</summary>
        private async Task<(Block Block, Task<bool> Applying)> ABlockInItsApply(ManualResetEventSlim go)
        {
            await Start();
            var block = NextBlock(null, null, Transfer());
            using var reached = new ManualResetEventSlim();
            StateData.ApplyStepForTests = _ => { reached.Set(); go.Wait(); };
            var applying = Task.Run(() => BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));
            return (block, applying);
        }

        // ── The ways out ────────────────────────────────────────────────────────────────────────

        private static async Task Leave(string way)
        {
            const BindingFlags any = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            switch (way)
            {
                case "exit command":
                    await (Task)typeof(StateData).Assembly.GetType("VerifiedXCore.Program")!.GetMethod("RunCommandAsync", any)!.Invoke(null, new object?[] { "/exit" })!;
                    break;
                case "API exit": await new V1Controller().SendExit(); break;
                case "API restart": await new V1Controller().SetRestartAndExit(); break;
                case "high CPU":
                    for (var i = 0; i < 10 && !Globals.StopAllTimers; i++)
                        await (Task)typeof(MonitoringService).GetMethod("CheckForHighCpu", any)!.Invoke(null, new object[] { 100.0 })!;
                    break;
                default: NodeShutdown.OnSignal(new PosixSignalContext(Enum.Parse<PosixSignal>(way))); break;
            }
        }

        /// <summary>
        /// The same result on every way out. The commands and the API waited for a block's state before too, and closed no
        /// store; a signal was not handled at all. The signals are given to the handler here, not raised.
        /// </summary>
        [Theory]
        [InlineData("exit command", 0)]
        [InlineData("API exit", 99)]
        [InlineData("API restart", 99)]
        [InlineData("high CPU", 0)]
        [InlineData("SIGTERM", 0)]
        [InlineData("SIGINT", 0)]
        [InlineData("SIGHUP", 0)]
        public async Task EveryWayOut_FinishesTheBlockBeingApplied_ThenMarksTheShutdownClean(string way, int code)
        {
            Globals.StopAllTimers = false;
            using var go = new ManualResetEventSlim();
            var (block, applying) = await ABlockInItsApply(go);

            var leaving = Task.Run(() => Leave(way));
            Assert.NotSame(_ended.Task, await Task.WhenAny(_ended.Task, Task.Delay(3000)));     // held by the block
            Assert.False(Settings.GetSettings()!.CorrectShutdown);
            go.Set();

            Assert.Equal(code, await Ended());
            Assert.True(await applying);
            Assert.True(_markAtTheEnd);
            Assert.Equal(way == "API restart" ? new[] { Environment.ProcessId.ToString() } : Array.Empty<string?>(), _restartVariable);
            Assert.Equal(1M, ReceivedIn(_filesAtTheEnd));                                         // the block's state is on disk with it
            Assert.Equal(block.Hash, FromFiles(_filesAtTheEnd, DbContext.RSRV_DB_NAME, db => db.GetCollection(DbContext.RSRV_BLOCKS).FindOne(BsonExpression.Create("Height = @0", block.Height))["Hash"].AsString));
            await leaving;
        }

        [Fact]
        public async Task ABlockThatDoesNotFinishInTime_LeavesTheMarkUnset()
        {
            NodeShutdown.Limit = TimeSpan.FromSeconds(1);
            using var go = new ManualResetEventSlim();
            var (_, applying) = await ABlockInItsApply(go);
            await NodeShutdown.ExitAsync(0, "test");
            Assert.Equal(0, await Ended());
            Assert.False(_markAtTheEnd);
            go.Set();
            await applying;
        }

        [Fact]
        public async Task OnceTheExitHoldsTheBlockLock_ABlockThatArrivesIsNotStored()
        {
            await Start();
            var block = NextBlock(null, null, Transfer());
            Task<bool>? late = null;
            NodeShutdown.BeforeStoresCloseForTests = () =>
            {
                late = Task.Run(() => BlockValidatorService.ValidateBlock(Relayed(block), false));
                Assert.False(late.Wait(500));
            };
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.True(_markAtTheEnd);
            Assert.False(late!.IsCompleted);
            Assert.Equal(0M, ReceivedIn(_filesAtTheEnd));
            Assert.Null(FromFiles(_filesAtTheEnd, DbContext.RSRV_DB_NAME, db => db.GetCollection(DbContext.RSRV_BLOCKS).FindOne(BsonExpression.Create("Height = @0", block.Height))));

            // It would have waited to the end of the process. Here it is let go, and is over before the test is.
            NodeShutdown.ResetForTests();
            Assert.Same(late, await Task.WhenAny(late, Task.Delay(TimeSpan.FromSeconds(30))));
        }

        /// <summary>A store can report a write that landed as failed; the block is then stored and its state is not applied.</summary>
        [Fact]
        public async Task ABlockStoredAndNotApplied_LeavesTheMarkUnset()
        {
            await Start();
            BlockchainData.GetBlocks().Insert(NextBlock(null, null, Transfer()));
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.False(_markAtTheEnd);
        }

        // ── Stores that do not close as they should ──────────────────────────────────────────────

        private static object Get(object o, string name)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            return o.GetType().GetField(name, any)?.GetValue(o) ?? o.GetType().GetProperty(name, any)!.GetValue(o)!;
        }

        private static object LogQueue(LiteDatabase db)
        {
            var engine = Get(db, "_engine");
            if (engine is StoreRoom) engine = Get(engine, "_store");
            return Get(Get(engine, "_disk"), "Queue");
        }

        // Hold or delay the call that writes a page to the log. Enqueue, flush and wait run unchanged.
        private static Action BeforePage(LiteDatabase db, Action delay)
        {
            db.WaitForLog();
            var writer = Get(LogQueue(db), "_writer");
            var field = writer.GetType().GetField("_writeOne", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var write = (Action)field.GetValue(writer)!;
            field.SetValue(writer, (Action)(() => { delay(); write(); }));
            return () => field.SetValue(writer, write);
        }

        internal static async Task<T> WaitForCommit<T>(LiteDatabase db, Func<Task<T>> action)
        {
            using var entered = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            var restore = BeforePage(db, () =>
            {
                entered.Set();
                if (!go.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Waiting for the test to release the page.");
            });
            var result = Task.Run(action);
            try
            {
                Assert.True(entered.Wait(10_000));
                Assert.NotSame(result, await Task.WhenAny(result, Task.Delay(250)));
            }
            finally { restore(); go.Set(); }
            return await result.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task ASigningRecordWaitsForTheConfigLogAndSurvivesAReopen()
        {
            var db = DbContext.DB_Config;
            var rows = db.GetCollection("record");
            for (var value = 1; value <= 20; value++)
            {
                rows.Upsert(new BsonDocument { ["_id"] = 1, ["value"] = value });
                Assert.True(SigningRecord.Durable());
                Assert.Equal(value, OnDisk());
            }
            Assert.True(await WaitForCommit(db, () =>
            {
                rows.Upsert(new BsonDocument { ["_id"] = 1, ["value"] = 21 });
                return Task.FromResult(SigningRecord.Durable());
            }));
            Assert.Equal(21, OnDisk());

            int OnDisk()
            {
                var files = CopyOfTheFiles();
                try { return FromFiles(files, DbContext.RSRV_DB_CONFIG, d => d.GetCollection("record").FindById(1)["value"].AsInt32); }
                finally { Directory.Delete(files, true); }
            }
        }

        internal static Action HoldTheLogWriter(LiteDatabase db)
        {
            var go = new ManualResetEventSlim();
            var restore = BeforePage(db, () =>
            {
                if (!go.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The test did not release the writer.");
            });
            return () => { restore(); go.Set(); };
        }

        private void Pay(decimal amount) => StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = _receiver.Address, Balance = amount });

        [Fact]
        public async Task AStoreWhoseWritesNeverReachTheDisk_LeavesTheMarkUnset()
        {
            NodeShutdown.Limit = TimeSpan.FromSeconds(2);
            using var closed = new ManualResetEventSlim();
            NodeShutdown.StoresClosedForTests = closed.Set;
            var release = HoldTheLogWriter(DbContext.DB_AccountStateTrei);
            try
            {
                Pay(7M);
                await NodeShutdown.ExitAsync(0, "test");
                await Ended();
                Assert.Equal(0M, ReceivedIn(_filesAtTheEnd));
                Assert.False(_markAtTheEnd);
            }
            finally
            {
                release();
                Assert.True(closed.Wait(10_000));
                NodeShutdown.StoresClosedForTests = null;
            }
        }

        [Fact]
        public async Task AStoreWhoseWriterCatchesUp_IsFlushedAndTheShutdownIsClean()
        {
            var release = HoldTheLogWriter(DbContext.DB_AccountStateTrei);
            Pay(7M);
            NodeShutdown.BeforeStoresCloseForTests = () => _ = Task.Run(async () => { await Task.Delay(400); release(); });   // late, once the close has begun
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.Equal(7M, ReceivedIn(_filesAtTheEnd));
            Assert.True(_markAtTheEnd);
        }

        /// <summary>The exit waits for a backlog of pages to reach the log and flush.</summary>
        [Fact]
        public async Task AStoreWhoseWriterIsSlowAndGetsOn_IsWaitedFor_AndTheShutdownIsClean()
        {
            var end = BeforePage(DbContext.DB_AccountStateTrei, () => Thread.Sleep(40));
            try
            {
                for (var i = 0; i < 60; i++) StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = $"x{i}", Balance = 1M });
                Pay(7M);
                Assert.True((int)Get(LogQueue(DbContext.DB_AccountStateTrei), "Length") > 50);
                await NodeShutdown.ExitAsync(0, "test");
                await Ended();
                Assert.Equal(7M, ReceivedIn(_filesAtTheEnd));
                Assert.True(_markAtTheEnd);
            }
            finally { end(); }
        }

        [Fact]
        public async Task AStoreHeldByAnOpenTransaction_LeavesTheMarkUnset()
        {
            NodeShutdown.Limit = TimeSpan.FromSeconds(2);
            using var open = new ManualResetEventSlim();
            using var end = new ManualResetEventSlim();
            using var closed = new ManualResetEventSlim();
            NodeShutdown.StoresClosedForTests = closed.Set;
            var other = new Thread(() =>
            {
                DbContext.DB_AccountStateTrei.BeginTrans();
                Pay(7M);
                open.Set();
                end.Wait();
                DbContext.DB_AccountStateTrei.Rollback();
            }) { IsBackground = true };
            other.Start();
            open.Wait();
            try
            {
                await NodeShutdown.ExitAsync(0, "test");
                await Ended();
                Assert.False(_markAtTheEnd);
            }
            finally
            {
                end.Set();
                other.Join();
                Assert.True(closed.Wait(10_000));
                NodeShutdown.StoresClosedForTests = null;
            }
        }

        [Fact]
        public async Task BackgroundWorkThatDoesNotEnd_LeavesTheMarkUnset()
        {
            NodeShutdown.Limit = TimeSpan.FromSeconds(1);
            Assert.True(DbBackgroundWork.TryEnter());
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.False(_markAtTheEnd);
            DbBackgroundWork.Leave();
        }

        [Fact]
        public void AnOrdinaryClose_WaitsForALateWriter()
        {
            var release = HoldTheLogWriter(DbContext.DB_AccountStateTrei);
            Pay(7M);
            _ = Task.Run(async () => { await Task.Delay(400); release(); });
            DbContext.CloseDB();
            DbContext.Initialize();
            Assert.Equal(7M, StateData.GetSpecificAccountStateTrei(_receiver.Address)!.Balance);
        }

        // ── Work on the state outside a block ────────────────────────────────────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExitWaitsForTransactionFailureRecoveryAndRefusesALateStart(bool exitFirst)
        {
            await Start();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            StateTreiStatusService.SetSynced(Tip);
            StateSnapshotService.InvalidateAbove(-1);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            Assert.Equal(Tip, StateSnapshotService.PickVerifiedSlotForRestore(Tip)!.Height);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
            var tip = Globals.LastBlock;
            var before = StateTreiStatusService.GetStatus()!;
            var last = typeof(BlockValidatorService).GetField("_lastTxFailRestoreHeight", BindingFlags.Static | BindingFlags.NonPublic)!;
            var exhausted = typeof(BlockValidatorService).GetField("_lastRecoveryExhaustedLogUtc", BindingFlags.Static | BindingFlags.NonPublic)!;
            var prior = last.GetValue(null);
            var priorLog = exhausted.GetValue(null);
            using var replay = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim(exitFirst);
            using var closing = new ManualResetEventSlim();
            NodeShutdown.BeforeStoresCloseForTests = closing.Set;
            StateData.ApplyStepForTests = h =>
            {
                if (h != tip.Height) return;
                replay.Set();
                if (!release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Replay was not released.");
            };

            Task Recover() => BlockValidatorService.RecoverAfterTransactionFailures(tip.Height, tip.Hash);
            Task recovery = Task.CompletedTask;
            Task leaving = Task.CompletedTask;
            last.SetValue(null, -1L);
            try
            {
                if (exitFirst)
                {
                    // Keep the stores open while a separate caller tries to begin a restore.
                    using var other = NodeShutdown.BeginStateWork();
                    Assert.NotNull(other);
                    using (ExecutionContext.SuppressFlow()) leaving = Task.Run(() => NodeShutdown.ExitAsync(0, "test"));
                    Assert.True(SpinWait.SpinUntil(() => NodeShutdown.Stopping, 10_000));
                    using (ExecutionContext.SuppressFlow()) recovery = Task.Run(Recover);
                    await recovery;
                    Assert.False(replay.IsSet);
                    Assert.Equal(-1L, (long)last.GetValue(null)!);
                    var after = StateTreiStatusService.GetStatus()!;
                    Assert.Equal(before.LastFailureReason, after.LastFailureReason);
                    Assert.Equal(before.LastSyncTime, after.LastSyncTime);
                    Assert.Equal(before.IsSynced, after.IsSynced);
                }
                else
                {
                    recovery = Task.Run(Recover);
                    Assert.True(replay.Wait(TimeSpan.FromSeconds(20)));
                    Assert.True(SnapshotRestoreUtility.IsRestoreRunning);
                    leaving = NodeShutdown.ExitAsync(0, "test");
                    Assert.True(SpinWait.SpinUntil(() => NodeShutdown.Stopping, 10_000));
                    Assert.False(closing.Wait(1000));
                    Assert.False(_ended.Task.IsCompleted);
                    release.Set();
                    await recovery;
                    Assert.Equal(tip.Height, (long)last.GetValue(null)!);
                }
                Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
                Assert.Equal(priorLog, exhausted.GetValue(null));
                await leaving;
                Assert.Equal(0, await Ended());
                Assert.True(_markAtTheEnd);
                Assert.Equal(1M, ReceivedIn(_filesAtTheEnd));
            }
            finally
            {
                release.Set();
                try { await Task.WhenAll(recovery, leaving); }
                finally
                {
                    StateData.ApplyStepForTests = null;
                    NodeShutdown.BeforeStoresCloseForTests = null;
                    last.SetValue(null, prior);
                    exhausted.SetValue(null, priorLog);
                }
            }
        }

        [Fact]
        public async Task ARollbackOrRestoreUnderWay_IsWaitedFor_AndNoneBeginsOnTheWayOut()
        {
            await Start();
            var tip = Tip;
            var work = NodeShutdown.BeginStateWork();
            Assert.NotNull(work);
            var leaving = NodeShutdown.ExitAsync(0, "test");
            Assert.NotSame(_ended.Task, await Task.WhenAny(_ended.Task, Task.Delay(1000)));
            Assert.True(NodeShutdown.Stopping);
            using (var inside = NodeShutdown.BeginStateWork()) Assert.NotNull(inside);      // what has begun may go on to its next step
            Task<IDisposable?> unrelated;
            using (ExecutionContext.SuppressFlow()) unrelated = Task.Run(() => NodeShutdown.BeginStateWork());
            Assert.Null(await unrelated);                                                    // another caller's work may not begin beside it
            work!.Dispose();
            await leaving;
            await Ended();
            Assert.True(_markAtTheEnd);

            Assert.Null(NodeShutdown.BeginStateWork());
            Assert.False(await BlockRollbackUtility.RollbackBlocksFast(1, manageIsResyncing: false));
            Assert.False(await BlockRollbackUtility.RollbackBlocks(1, manageIsResyncing: false));
            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(tip, manageFlags: false));
            Assert.False(await BlockRollbackUtility.ResetTreis());
        }

        [Fact]
        public async Task ARollbackThatDoesNotEndInTime_LeavesTheMarkUnset()
        {
            NodeShutdown.Limit = TimeSpan.FromSeconds(1);
            using var work = NodeShutdown.BeginStateWork();
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.False(_markAtTheEnd);
        }

        /// <summary>The rebuild is inside the background gate and waits for the block lock, which the exit holds for good.</summary>
        [Fact]
        public async Task AWithdrawalStoreRebuildThatWaitsForTheBlockLock_GivesWayToTheExit()
        {
            await Start();
            NodeShutdown.Limit = TimeSpan.FromSeconds(10);
            Task<VBTCWithdrawalStoreRebuildService.RebuildResult>? rebuild = null;
            NodeShutdown.BeforeStoresCloseForTests = () =>
            {
                rebuild = Task.Run(() => VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test"));
                Assert.True(SpinWait.SpinUntil(() => DbBackgroundWork.InsideForTests > 0, 10_000));
            };
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.True(_markAtTheEnd);
            Assert.Contains("nothing was changed", (await rebuild!).Message);
        }

        /// <summary>The rebuild holds the block lock for the length of its scan, which the exit needs.</summary>
        [Fact]
        public async Task AWithdrawalStoreRebuildInItsScan_StopsForTheExit()
        {
            await Start();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
            using var scanning = new ManualResetEventSlim();
            VBTCWithdrawalStoreRebuildService.BlockScannedForTests = _ =>
            {
                scanning.Set();
                Assert.True(SpinWait.SpinUntil(() => NodeShutdown.Stopping, 10_000));
            };
            var rebuild = Task.Run(() => VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test"));
            Assert.True(scanning.Wait(10_000));
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.True(_markAtTheEnd);
            Assert.Contains("the stores are closing", (await rebuild).Message);
        }

        // ── A long wait inside a request ─────────────────────────────────────────────────────────

        /// <summary>
        /// The completion of a withdrawal waits minutes for its request to be deep enough in the chain. The exit waits for the
        /// requests under way, so that wait ends with it: the caller is told that nothing was signed.
        /// </summary>
        [Fact]
        public async Task ACompletionThatWaitsForItsRequestToSettle_EndsWithTheExit_AndSignsNothing()
        {
            await Start();
            const string vault = "a1c501f9351f4565a930fb6407fce731:1787335542";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = vault, ContractData = VbtcTestContracts.VaultContractData(vault, _receiver.Address, "bc1pvaultdeposit"),
                MinterAddress = _receiver.Address, OwnerAddress = _receiver.Address,
            });
            Assert.True(VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.Save(new VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest
            {
                RequestorAddress = _receiver.Address, OriginalUniqueId = "request", SmartContractUID = vault, Amount = 0.001M,
                BTCDestination = "tb1qrdch62tavgpq7jc6zx096mltyfuxkl4rptxuqx", FeeRate = 10, TransactionHash = "request",
                Status = VerifiedXCore.Bitcoin.Models.VBTCWithdrawalStatus.Requested, RequestBlockHeight = Tip, Timestamp = TimeUtil.GetTime(),
            }));
            NodeShutdown.Limit = TimeSpan.FromSeconds(8);
            VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.UnwatchedVaultsSignedForTests = true;
            try
            {
                var answer = (Success: true, VFXTxHash: "", BTCTxHash: "", ErrorMessage: "", Ceremony: (VerifiedXCore.Bitcoin.FROST.Models.FrostCeremonyOutcome?)null);
                var request = RequestGate.RunAsync(RequestGate.Side.Api, async () => answer = await VerifiedXCore.Bitcoin.Services.VBTCService.CompleteWithdrawal(vault, "request"));
                await Task.Delay(500);
                Assert.False(request.IsCompleted);                       // it waits
                await NodeShutdown.ExitAsync(0, "test");
                await Ended();
                Assert.True(_markAtTheEnd);
                await request;
                Assert.False(answer.Success);
                Assert.Contains("nothing was signed", answer.ErrorMessage);
                Assert.Null(answer.Ceremony);
            }
            finally { VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.UnwatchedVaultsSignedForTests = false; }
        }

        // ── A transaction of this node's own being sent ─────────────────────────────────────────

        [Fact]
        public async Task ASendUnderWay_IsRecordedInFull_AndANewOneIsRefused_WithNothingOfItWritten()
        {
            await Start();
            NodeShutdown.QuietAfterSends = TimeSpan.FromSeconds(2);
            var (sent, refused) = (Transfer(), Transfer());
            refused.Hash += "x";
            Assert.True(await TransactionData.AddToPool(sent));

            var leaving = NodeShutdown.ExitAsync(0, "test");
            Assert.True(SpinWait.SpinUntil(() =>
            {
                try { NodeShutdown.BeginSendStep("probe" + Guid.NewGuid()).Dispose(); return false; }
                catch (InvalidOperationException) { return true; }
            }, 10_000));
            Assert.Contains("was not sent", (await Assert.ThrowsAsync<InvalidOperationException>(() => TransactionData.AddToPool(refused))).Message);
            Assert.Contains("was not sent", (await Assert.ThrowsAsync<InvalidOperationException>(() => TransactionData.AddTxToWallet(refused, true))).Message);
            Assert.False(_ended.Task.IsCompleted);
            await TransactionData.AddTxToWallet(sent, true);        // between the two writes the exit had begun
            await leaving;
            await Ended();

            Assert.True(_markAtTheEnd);
            bool Has(string file, string collection, string hash) => FromFiles(_filesAtTheEnd, file, db => db.GetCollection(collection).Exists(BsonExpression.Create("Hash = @0", hash)));
            Assert.True(Has(DbContext.RSRV_DB_MEMPOOL, DbContext.RSRV_TRANSACTION_POOL, sent.Hash));
            Assert.True(Has(DbContext.RSRV_DB_WALLET_NAME, DbContext.RSRV_TRANSACTIONS, sent.Hash));
            Assert.False(Has(DbContext.RSRV_DB_MEMPOOL, DbContext.RSRV_TRANSACTION_POOL, refused.Hash));
            Assert.False(Has(DbContext.RSRV_DB_WALLET_NAME, DbContext.RSRV_TRANSACTIONS, refused.Hash));
            // One that comes later still is not told that all went well.
            Assert.Contains("not recorded in full", (await Assert.ThrowsAsync<InvalidOperationException>(() => TransactionData.AddTxToWallet(sent, true))).Message);
        }

        /// <summary>
        /// A send that leaves a validating account under the validator amount ends its validating. One that is refused on the way
        /// out was not made, and ends nothing.
        /// </summary>
        [Fact]
        public async Task ARefusedSend_DoesNotEndTheAccountsValidating()
        {
            await Start();
            var tx = Transfer();
            var account = new Account { Address = tx.FromAddress, PrivateKey = "key", PublicKey = "pub", Balance = 2M, IsValidating = true };
            AccountData.GetAccounts().Insert(account);
            Validators.Validator.GetAll().Insert(new Validators { Address = tx.FromAddress, UniqueName = "name", Signature = "sig", NodeIP = "ip" });
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var other = Task.Run(async () => { using var send = NodeShutdown.BeginSend(); begun.SetResult(); await held.Task; });      // keeps the stores open until the look at them
            await begun.Task;
            var leaving = Task.Run(() => NodeShutdown.ExitAsync(0, "test"));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                try { NodeShutdown.BeginSend().Dispose(); return false; }
                catch (InvalidOperationException) { return true; }
            }, 30_000));

            await Assert.ThrowsAsync<InvalidOperationException>(() => WalletService.SendTransaction(tx, account));
            Assert.True(AccountData.GetSingleAccount(tx.FromAddress)!.IsValidating);
            Assert.NotNull(Validators.Validator.GetAll().FindOne(x => x.Address == tx.FromAddress));
            held.SetResult();
            await Task.WhenAll(other, leaving);
            await Ended();
        }

        // ── One exit, and a restart ─────────────────────────────────────────────────────────────

        /// <summary>
        /// A send held up between its writes for longer than the quiet time, in either order of its writes: the exit waits for
        /// all of it, and the shutdown is clean.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AWholeSend_IsWaitedFor_HoweverLongItPausesBetweenItsWrites(bool walletFirst)
        {
            await Start();
            NodeShutdown.QuietAfterSends = TimeSpan.FromMilliseconds(50);
            var tx = Transfer();
            using var paused = new ManualResetEventSlim();
            var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task First() => walletFirst ? TransactionData.AddTxToWallet(tx, true) : TransactionData.AddToPool(tx);
            Task Second() => walletFirst ? TransactionData.AddToPool(tx) : TransactionData.AddTxToWallet(tx, true);
            var sending = Task.Run(async () =>
            {
                using var send = NodeShutdown.BeginSend();
                await First();
                paused.Set();
                await goOn.Task;
                await Second();
            });
            Assert.True(paused.Wait(10_000));
            var leaving = NodeShutdown.ExitAsync(0, "test");
            Assert.True(SpinWait.SpinUntil(() =>
            {
                try { NodeShutdown.BeginSend().Dispose(); return false; }
                catch (InvalidOperationException) { return true; }
            }, 10_000));
            await Task.Delay(500);
            Assert.False(_ended.Task.IsCompleted);
            goOn.SetResult();
            await sending;
            await leaving;
            await Ended();
            Assert.True(_markAtTheEnd);
            bool Has(string file, string collection) => FromFiles(_filesAtTheEnd, file, db => db.GetCollection(collection).Exists(BsonExpression.Create("Hash = @0", tx.Hash)));
            Assert.True(Has(DbContext.RSRV_DB_MEMPOOL, DbContext.RSRV_TRANSACTION_POOL));
            Assert.True(Has(DbContext.RSRV_DB_WALLET_NAME, DbContext.RSRV_TRANSACTIONS));
        }

        /// <summary>
        /// The loop that goes on looking for the vaults' keys has no way to be told to stop: the exit waits for the step it is
        /// in, and lets it into the stores no more.
        /// </summary>
        [Fact]
        public async Task AStepOfThePassOverTheVaultsKeys_IsWaitedFor_AndNoneFollows()
        {
            await Start();
            for (var i = 0; i < 200; i++)
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = $"pass{i}:1", ContractData = "c", MinterAddress = "x", OwnerAddress = "x" });
            var prior = VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.ClockMs;
            using var loop = new CancellationTokenSource();
            using var inStep = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            var (now, asked, hold) = (0L, 0, false);
            VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.ResetForTests();
            VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.ClockMs = () =>
            {
                Interlocked.Increment(ref asked);
                if (Volatile.Read(ref hold)) { inStep.Set(); goOn.Wait(); }
                return Interlocked.Add(ref now, 1_000);              // a step gets through one contract
            };
            try
            {
                Assert.Throws<VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.NotReadYetException>(() => VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.Read());
                Volatile.Write(ref hold, true);
                var reading = Task.Run(() => VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.KeepReadingAsync(loop.Token));
                Assert.True(inStep.Wait(10_000));
                var leaving = NodeShutdown.ExitAsync(0, "test");
                await Task.Delay(1_000);
                Assert.False(_ended.Task.IsCompleted);
                Volatile.Write(ref hold, false);
                goOn.Set();
                await leaving;
                await Ended();
                Assert.True(_markAtTheEnd);
                var then = Volatile.Read(ref asked);
                await Task.Delay(6_000);                             // longer than the loop ever waits
                Assert.False(reading.IsCompleted);
                Assert.Equal(then, Volatile.Read(ref asked));
                loop.Cancel();
                await reading;
            }
            finally
            {
                goOn.Set();
                loop.Cancel();
                VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.ClockMs = prior;
                VerifiedXCore.Bitcoin.FROST.VaultKeyDirectory.ResetForTests();
            }
        }

        /// <summary>
        /// Read from the source: whoever sets notes aside for a send has begun that send first, in the same block, so a send
        /// refused on the way out leaves its notes spendable.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void NotesAreSetAside_OnlyByASendThatHasBegun()
        {
            var callers = 0;
            foreach (var file in Directory.GetFiles(NodeSource(), "*.cs", SearchOption.AllDirectories).Where(x => !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
            {
                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].TrimStart().StartsWith("PrivacyApiHelper.MarkInputsSpentLocally(")) continue;
                    callers++;
                    var indent = lines[i].Length - lines[i].TrimStart().Length;
                    var begun = false;
                    for (var j = i - 1; j >= 0 && !begun; j--)
                    {
                        if (lines[j].Trim().Length > 0 && lines[j].Length - lines[j].TrimStart().Length < indent) break;   // out of the block
                        begun = lines[j].Contains("using var send = NodeShutdown.BeginSend();");
                    }
                    Assert.True(begun, $"{Path.GetFileName(file)}:{i + 1} sets notes aside before its send has begun.");
                }
            }
            Assert.True(callers >= 8, $"Only {callers} callers found.");
        }

        private static string NodeSource([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!, "VerifiedXCore");

        /// <summary>The next process waits for the one that started it by its id, not by a port it may not know yet.</summary>
        [Fact]
        public void TheNextProcess_WaitsForTheOneThatStartedIt()
        {
            if (System.OperatingSystem.IsWindows()) return;          // it has no "sleep"
            using var other = System.Diagnostics.Process.Start("sleep", "3")!;
            Assert.True(NodeShutdown.WaitForTheOneBefore(other.Id, TimeSpan.FromSeconds(1)));             // another program has that id now
            Assert.False(other.HasExited);
            Assert.False(NodeShutdown.WaitForTheOneBefore(other.Id, TimeSpan.FromMilliseconds(200), "sleep"));   // no longer than asked
            Assert.True(NodeShutdown.WaitForTheOneBefore(other.Id, TimeSpan.FromSeconds(30), "sleep"));
            Assert.True(other.HasExited);
            Assert.True(NodeShutdown.WaitForTheOneBefore(other.Id, TimeSpan.FromSeconds(1), "sleep"));    // it has ended
            Assert.True(NodeShutdown.WaitForTheOneBefore(Environment.ProcessId, TimeSpan.FromSeconds(1)));   // never for itself
        }

        [Fact]
        public async Task AFailedApiRestartLeavesRunningTimersAlone()
        {
            Globals.StopAllTimers = false;
            NodeShutdown.SetRestartVariable = _ => throw new IOException("Restart unavailable.");
            var response = await new V1Controller().SetRestartAndExit();
            Assert.False(Globals.StopAllTimers);
            Assert.Equal(500, Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(response).StatusCode);
            Assert.False(NodeShutdown.Begun);
            Assert.False(_ended.Task.IsCompleted);
            await NodeShutdown.ExitAsync(5, "test");
            Assert.Equal(5, await Ended());
            Assert.True(_markAtTheEnd);
        }

        [Fact]
        public async Task ARestartWhoseNextProcessCannotBeStarted_LeavesTheNodeRunning()
        {
            await NodeShutdown.ExitAsync(0, "restart", () => throw new System.ComponentModel.Win32Exception(2));
            Assert.False(_ended.Task.IsCompleted);
            Assert.False(NodeShutdown.Stopping);
            Pay(7M);                                                 // the stores are open, and take a write
            Assert.Equal(7M, StateData.GetSpecificAccountStateTrei(_receiver.Address)!.Balance);

            await NodeShutdown.ExitAsync(5, "test");                 // and it can still be closed
            Assert.Equal(5, await Ended());
            Assert.True(_markAtTheEnd);
            Assert.Equal(7M, ReceivedIn(_filesAtTheEnd));
        }

        [Fact]
        public async Task OfSeveralExitsAskedForAtOnce_TheFirstOneHappens_WithItsCodeAndItsRestart()
        {
            var codes = new List<int>();
            var end = NodeShutdown.EndProcess;
            NodeShutdown.EndProcess = code => { lock (codes) codes.Add(code); end(code); };
            var restarts = new List<string>();
            using var begun = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            var first = NodeShutdown.ExitAsync(99, "first", () => { restarts.Add("first"); Assert.NotNull(Settings.GetSettings()); begun.Set(); go.Wait(); });
            Assert.True(begun.Wait(10_000));
            var others = Enumerable.Range(0, 5).Select(i => Task.Run(() => NodeShutdown.ExitAsync(i, "other", () => { lock (restarts) restarts.Add("other"); }))).ToList();
            await Task.Delay(200);
            go.Set();
            await Task.WhenAll(others.Append(first));
            Assert.Equal(99, await Ended());
            Assert.Equal(new[] { 99 }, codes);
            Assert.Equal(new[] { "first" }, restarts);
            Assert.True(_markAtTheEnd);
        }

        // ── The seat of a caster ────────────────────────────────────────────────────────────────

        private sealed class Static
        {
            private readonly FieldInfo _field;
            public Static(string name) => _field = typeof(ValidatorService).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!;
            public object? Value { get => _field.GetValue(null); set => _field.SetValue(null, value); }
        }

        private static readonly Static Registered = new("_processExitCasterDepartureRegistered");
        private static readonly Static Announced = new("_departureAnnounced");

        /// <summary>A signal is how a service is restarted: the peers keep the seat. Whoever exits by hand gives it up.</summary>
        [Theory]
        [InlineData("SIGTERM", 0)]
        [InlineData("SIGINT", 0)]
        [InlineData("SIGHUP", 0)]
        [InlineData("SIGQUIT", 0)]
        [InlineData("API exit", 1)]
        [InlineData("exit command", 1)]
        public async Task ACasterTellsItsPeersThatItLeaves_ButNotOnASignal(string way, int notices)
        {
            var sent = 0;
            ValidatorService.BroadcastDeparture = () => { Assert.NotNull(Settings.GetSettings()); Interlocked.Increment(ref sent); return Task.CompletedTask; };
            (Registered.Value, Announced.Value) = (true, 0);
            Globals.IsBlockCaster = true;
            await Leave(way);
            await Ended();
            await ValidatorService.AnnounceDepartureOnExitAsync();      // and once more, as the process ends
            Assert.Equal(notices, sent);
            Assert.True(_markAtTheEnd);
        }

        // ── The limit, and what is not taken back ───────────────────────────────────────────────

        [Fact]
        public void TheWholeWayOut_EndsBeforeAServiceManagerKillsIt() =>
            Assert.True(NodeShutdown.HardLimit < TimeSpan.FromSeconds(85) && NodeShutdown.OwnProofsWait < NodeShutdown.Limit && WardenService.ChildClose < TimeSpan.FromSeconds(90));

        /// <summary>Everything else on the way out runs on the thread pool, which may be what hangs.</summary>
        [Fact]
        public void WithTheThreadPoolBlocked_TheProcessEndsAtTheLimit_WithTheMarkUnset()
        {
            NodeShutdown.Limit = NodeShutdown.LastWrite = TimeSpan.FromMilliseconds(500);
            var now = new TaskCompletionSource<int>();
            NodeShutdown.EndProcessNow = code => { _filesAtForcedExit = CopyOfTheFiles(); now.TrySetResult(code); };
            using var go = new ManualResetEventSlim();
            ThreadPool.GetMinThreads(out var least, out _);
            var blocked = 0;
            for (var i = 0; i < least + 200; i++) ThreadPool.UnsafeQueueUserWorkItem(_ => { Interlocked.Increment(ref blocked); go.Wait(); }, null);
            var code = -1;
            var took = TimeSpan.Zero;
            var caller = new Thread(() =>
            {
                SpinWait.SpinUntil(() => Volatile.Read(ref blocked) >= least, 10_000);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                NodeShutdown.OnSignal(new PosixSignalContext(PosixSignal.SIGTERM));
                if (now.Task.Wait(30_000)) code = now.Task.Result;
                took = clock.Elapsed;
            });
            caller.Start();
            caller.Join();
            var normalEnd = _ended.Task.IsCompleted;
            go.Set();
            Assert.True(SpinWait.SpinUntil(() => _ended.Task.IsCompleted, 60_000));       // here the process goes on, and the rest ends too
            Assert.Equal(0, code);
            Assert.False(normalEnd);
            Assert.InRange(took, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(8));
            Assert.NotEqual(_filesAtTheEnd, _filesAtForcedExit);
            Assert.False(MarkedClean(_filesAtForcedExit));
            Assert.False(MarkedClean(_filesAtTheEnd));
        }

        [Fact]
        public async Task OnceAnExitHasBegun_NothingStartsTheTimersAgain()
        {
            Globals.StopAllTimers = false;
            using var work = NodeShutdown.BeginStateWork();
            var leaving = NodeShutdown.ExitAsync(0, "test");
            Assert.True(SpinWait.SpinUntil(() => Globals.StopAllTimers, 10_000));
            Globals.StopAllTimers = false;                       // as a rollback does when it ends
            Assert.True(Globals.StopAllTimers);
            work!.Dispose();
            await leaving;
            await Ended();
        }

        /// <summary>
        /// The node's start, a timer or a connection may still use the stores while the process ends (a stop may come while the
        /// node starts). None of them fails, and what they committed before the mark is on disk with it.
        /// </summary>
        [Fact]
        public async Task WhatStillUsesTheStoresAsTheNodeEnds_DoesNotFail_AndACommitBeforeTheMarkIsOnDisk()
        {
            using var over = new CancellationTokenSource();
            var uses = 0;
            var beforeLastWait = 0;
            NodeShutdown.BeforeTheMarkForTests = () =>
            {
                beforeLastWait = Volatile.Read(ref uses);
                Pay(9M);
            };
            var user = Task.Factory.StartNew(() =>
            {
                while (!over.IsCancellationRequested)
                {
                    DbContext.DB_Mempool.GetCollection("used_at_the_end").Insert(new BsonDocument { ["n"] = uses });
                    Assert.Equal(++uses, DbContext.DB_Mempool.GetCollection("used_at_the_end").Count());
                    Thread.Sleep(5);
                }
            }, TaskCreationOptions.LongRunning);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref uses) > 3, 10_000));
            await Leave("SIGTERM");
            await Ended();
            var then = Volatile.Read(ref uses);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref uses) > then + 3 || user.IsCompleted, 10_000));
            over.Cancel();
            await user;                                          // throws what it met
            Assert.True(_markAtTheEnd);
            Assert.Equal(9M, ReceivedIn(_filesAtTheEnd));
            Assert.True(beforeLastWait > 3);
            var persisted = FromFiles(_filesAtTheEnd, DbContext.RSRV_DB_MEMPOOL, db =>
                db.GetCollection("used_at_the_end").FindAll().Select(row => row["n"].AsInt32).OrderBy(n => n).ToArray());
            Assert.Equal(Enumerable.Range(0, beforeLastWait), persisted.Take(beforeLastWait));
        }

        private sealed class PendingAnswer : StringReader
        {
            internal readonly ManualResetEventSlim Prompt = new();
            internal readonly ManualResetEventSlim Answer = new();

            internal PendingAnswer() : base("12") { }

            public override string? ReadLine()
            {
                Prompt.Set();
                if (!Answer.Wait(20_000)) throw new TimeoutException("Waiting for the word count.");
                return base.ReadLine();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { Prompt.Dispose(); Answer.Dispose(); }
                base.Dispose(disposing);
            }
        }

        [Fact]
        public async Task TheMenuPrintsARefusalWithoutAnnouncingANewPhrase()
        {
            DbContext.DB_HD_Wallet.GetCollection(DbContext.RSRV_HD_WALLET)
                .Insert(new BsonDocument { ["_id"] = 1, ["Nonce"] = 7 });
            using var input = new StringReader("24");
            using var output = new StringWriter();
            var (priorIn, priorOut, stopped) = (Console.In, Console.Out, Globals.StopConsoleOutput);
            using var closing = DbBackgroundWork.BeginClose();
            try
            {
                Console.SetIn(input);
                Console.SetOut(output);
                await VerifiedXCore.Commands.BaseCommand.ProcessCommand("2hd");
            }
            finally
            {
                Console.SetIn(priorIn);
                Console.SetOut(priorOut);
                Globals.StopConsoleOutput = stopped;
            }
            Assert.Contains("The node is closing. No HD wallet was created.", output.ToString());
            Assert.DoesNotContain("Process Completed", output.ToString());
            Assert.DoesNotContain("Mnemonic:", output.ToString());
        }

        [Fact]
        public async Task AnAnswerAtTheCleanMarkCannotStartANewSave()
        {
            // An existing placeholder makes the test independent of phrase generation.
            var rows = DbContext.DB_HD_Wallet.GetCollection(DbContext.RSRV_HD_WALLET);
            rows.Insert(new BsonDocument { ["_id"] = 1, ["Nonce"] = 7 });
            using var atMark = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            using var input = new PendingAnswer();
            var previous = Console.In;
            var restore = BeforePage(DbContext.DB_Settings, () =>
            {
                atMark.Set();
                if (!finish.Wait(20_000)) throw new TimeoutException("Waiting for the last settings page.");
            });
            Console.SetIn(input);
            var command = Task.Run(VerifiedXCore.Commands.BaseCommandServices.CreateHDWallet);
            try
            {
                Assert.True(input.Prompt.Wait(10_000));
                var leaving = NodeShutdown.ExitAsync(0, "test");
                Assert.True(atMark.Wait(10_000));
                Assert.True(DbBackgroundWork.CloseRequested);
                input.Answer.Set();
                var response = await command;
                finish.Set();
                await leaving;
                Assert.Equal(0, await Ended());
                Assert.True(_markAtTheEnd);
                Assert.Equal(7, FromFiles(_filesAtTheEnd, DbContext.RSRV_DB_HD_WALLET_NAME,
                    db => db.GetCollection(DbContext.RSRV_HD_WALLET).FindAll().Single()["Nonce"].AsInt32));
                Assert.Equal("The node is closing. No HD wallet was created.", response);
            }
            finally
            {
                input.Answer.Set();
                finish.Set();
                Console.SetIn(previous);
                restore();
                await command;
            }
        }

        // Pause a real store call after LiteDB queues the pages but before StoreRoom observes the return.
        public class PausedCommit : DispatchProxy
        {
            private LiteDB.Engine.ILiteEngine _inner = null!;
            private string _operation = null!;
            private Action _committed = null!;

            internal static StoreRoom On(LiteDatabase db, bool explicitTransaction, Action committed)
            {
                var engine = Create<LiteDB.Engine.ILiteEngine, PausedCommit>();
                var pause = (PausedCommit)(object)engine;
                pause._inner = (LiteDB.Engine.ILiteEngine)Get(Get(db, "_engine"), "_store");
                pause._operation = explicitTransaction ? "Commit" : "Insert";
                pause._committed = committed;
                return new StoreRoom(engine);
            }

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                var result = method!.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
                if (method.Name == _operation) _committed();
                return result;
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnUnreportedCommitDuringTheLastWaitPreventsACleanMark(bool explicitTransaction)
        {
            NodeShutdown.Limit = TimeSpan.FromSeconds(2);
            using var closed = new ManualResetEventSlim();
            using var prepared = new ManualResetEventSlim();
            using var commit = new ManualResetEventSlim();
            using var committed = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            NodeShutdown.StoresClosedForTests = closed.Set;
            Action? release = null;
            Task? writing = null;
            NodeShutdown.BeforeTheMarkForTests = () =>
            {
                var room = PausedCommit.On(DbContext.DB_Mempool, explicitTransaction, () =>
                {
                    committed.Set();
                    if (!finish.Wait(20_000)) throw new TimeoutException("Waiting to report the commit.");
                });
                writing = Task.Factory.StartNew(() =>
                {
                    var row = new BsonDocument { ["_id"] = 42 };
                    // Prepare before the last pass so only the commit itself can cause a repeat.
                    if (explicitTransaction)
                    {
                        Assert.True(room.BeginTrans());
                        Assert.Equal(1, room.Insert("late", new[] { row }, BsonAutoId.Int32));
                    }
                    prepared.Set();
                    if (!commit.Wait(20_000)) throw new TimeoutException("Waiting for the last pass.");
                    if (explicitTransaction) Assert.True(room.Commit());
                    else Assert.Equal(1, room.Insert("late", new[] { row }, BsonAutoId.Int32));
                }, TaskCreationOptions.LongRunning);
                Assert.True(prepared.Wait(10_000));
            };
            NodeShutdown.AfterLogWaitsForTests = () =>
            {
                if (commit.IsSet) return;
                release = HoldTheLogWriter(DbContext.DB_Mempool);
                commit.Set();
                Assert.True(committed.Wait(10_000));
            };
            try
            {
                await NodeShutdown.ExitAsync(0, "test");
                Assert.Equal(0, await Ended());
                Assert.True(committed.IsSet);
                Assert.False(writing!.IsCompleted);
                Assert.False(_markAtTheEnd);
                Assert.Null(FromFiles(_filesAtTheEnd, DbContext.RSRV_DB_MEMPOOL,
                    db => db.GetCollection("late").FindById(42)));
            }
            finally
            {
                commit.Set();
                finish.Set();
                release?.Invoke();
                if (writing != null) await writing.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(closed.Wait(10_000));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWriteAfterTheLastLogWaitIsOnDiskOrPreventsACleanMark(bool hold)
        {
            using var closed = new ManualResetEventSlim();
            NodeShutdown.StoresClosedForTests = closed.Set;
            if (hold) NodeShutdown.Limit = TimeSpan.FromSeconds(2);
            var attempts = 0;
            Action? release = null;
            NodeShutdown.AfterLogWaitsForTests = () =>
            {
                if (++attempts != 1) return;
                if (hold) release = HoldTheLogWriter(DbContext.DB_Mempool);
                DbContext.DB_Mempool.GetCollection("late").Insert(new BsonDocument { ["_id"] = 42 });
            };
            try
            {
                await NodeShutdown.ExitAsync(0, "test");
                Assert.Equal(0, await Ended());
                Assert.True(attempts > 0);
                Assert.Equal(!hold, _markAtTheEnd);
                var present = FromFiles(_filesAtTheEnd, DbContext.RSRV_DB_MEMPOOL,
                    db => db.GetCollection("late").FindById(42) != null);
                Assert.Equal(!hold, present);
                if (!hold) Assert.True(attempts > 1);
            }
            finally
            {
                release?.Invoke();
                Assert.True(closed.Wait(10_000));
            }
        }

        // ── The mark ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// While the stores have their last checkpoints, one after another, those already done may be written to. What was
        /// committed then and has not reached the disk when the mark is due leaves the mark unset.
        /// </summary>
        [Fact]
        public async Task ACommitAfterAStoresLastCheckpoint_ThatIsNotOnDisk_LeavesTheMarkUnset()
        {
            NodeShutdown.Limit = TimeSpan.FromSeconds(2);
            using var closed = new ManualResetEventSlim();
            NodeShutdown.StoresClosedForTests = closed.Set;
            Action? release = null;
            NodeShutdown.BeforeTheMarkForTests = () =>
            {
                release = HoldTheLogWriter(DbContext.DB_AccountStateTrei);
                Pay(9M);
            };
            try
            {
                await NodeShutdown.ExitAsync(0, "test");
                await Ended();
                Assert.NotNull(release);
                Assert.Equal(0M, ReceivedIn(_filesAtTheEnd));
                Assert.False(_markAtTheEnd);
            }
            finally
            {
                release?.Invoke();
                Assert.True(closed.Wait(10_000));
                NodeShutdown.StoresClosedForTests = null;
            }
        }

        private static bool MarkedCleanOnDiskNow()
        {
            var files = CopyOfTheFiles();                        // a process that ends here
            try { return MarkedClean(files); }
            finally { Directory.Delete(files, true); }
        }

        /// <summary>The run before ended cleanly, and that is on disk.</summary>
        private static void TheRunBeforeEndedCleanly()
        {
            var rec = Settings.GetSettings()!;
            rec.CorrectShutdown = true;
            rec.LastShutdown = DateTime.Now.AddMinutes(-5);      // not started again at once (the start waits then)
            Assert.Null(DbContext.SaveOnDisk(DbContext.DB_Settings, () => Settings.GetSettingsDb()!.Update(rec)));
            Settings.StartRecorded = false;
            Assert.True(MarkedCleanOnDiskNow());
        }

        [Fact]
        public async Task TheStartOfARun_IsRecordedOnlyOnceTheFileHoldsIt()
        {
            TheRunBeforeEndedCleanly();
            using var entered = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            var restore = BeforePage(DbContext.DB_Settings, () =>
            {
                entered.Set();
                if (!go.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Waiting for the test to release the log.");
            });
            var recording = Task.Run(Settings.RecordStartAsync);
            try
            {
                Assert.True(entered.Wait(10_000));
                Assert.False(recording.IsCompleted);
                Assert.False(Settings.StartRecorded);
                Assert.True(MarkedCleanOnDiskNow());
            }
            finally { restore(); go.Set(); }
            Assert.True(await recording);
            Assert.False(MarkedCleanOnDiskNow());
        }

        /// <summary>The write was reported to be on disk, and the file says otherwise: what the file says counts.</summary>
        [Fact]
        public async Task AStartThatTheFileDoesNotHold_IsNotTakenForRecorded()
        {
            TheRunBeforeEndedCleanly();
            var tries = 0;
            Settings.StartWrittenForTests = () =>
            {
                tries++;
                var rec = Settings.GetSettings()!;
                rec.CorrectShutdown = true;                      // as if the write had never reached the file
                Assert.Null(DbContext.SaveOnDisk(DbContext.DB_Settings, () => Settings.GetSettingsDb()!.Update(rec)));
            };
            Assert.False(await Settings.RecordStartAsync());
            Assert.Equal(5, tries);
            Assert.False(Settings.StartRecorded);
            Settings.StartWrittenForTests = null;
            Assert.True(await Settings.RecordStartAsync());
            Assert.False(MarkedCleanOnDiskNow());
        }

        [Fact]
        public async Task ANodeWhoseStartCannotBeRecorded_DoesNotRun()
        {
            TheRunBeforeEndedCleanly();
            Settings.StartWrittenForTests = () => throw new IOException("settings unavailable");
            try
            {
                await StartupService.RunSettingChecks();
                Assert.Equal(1, await Ended());
                Assert.False(Settings.StartRecorded);
            }
            finally { Settings.StartWrittenForTests = null; }
        }

        [Fact]
        public async Task AProcessThatEndsBeforeItsStartWasRecorded_LeavesTheMarkOfTheRunBefore()
        {
            Settings.StartRecorded = false;                      // the mark on disk says the run before did not end cleanly
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.False(_markAtTheEnd);
        }

        /// <summary>The start's own write has cleared the mark, and the process does not know it yet: the stop waits for that and sets it.</summary>
        [Fact]
        public async Task AStopWhileTheStartIsBeingRecorded_IsMarkedClean()
        {
            TheRunBeforeEndedCleanly();
            var exit = Task.CompletedTask;
            Settings.StartWrittenForTests = () =>
            {
                exit = NodeShutdown.ExitAsync(0, "a signal");
                Assert.True(SpinWait.SpinUntil(() => DbBackgroundWork.CloseRequested, 60_000));
                _ended.Task.Wait(2_000);                         // the time an exit that does not wait would end in
            };
            await StartupService.RunSettingChecks();
            await exit;
            Assert.Equal(0, await Ended());
            Assert.True(_markAtTheEnd);
        }

        /// <summary>A start that comes to its record once the stores close writes nothing: the mark of the run before is still right.</summary>
        [Fact]
        public async Task AStopBeforeTheStartIsRecorded_LeavesTheMark_AndNothingIsRecordedAfterIt()
        {
            TheRunBeforeEndedCleanly();
            await NodeShutdown.ExitAsync(0, "a signal");
            await StartupService.RunSettingChecks();
            Assert.Equal(0, await Ended());
            Assert.True(_markAtTheEnd);
            Assert.False(Settings.StartRecorded);
            Assert.True(MarkedCleanOnDiskNow());
        }

        [Fact]
        public async Task AskedForTwice_ItIsOneClose()
        {
            var first = NodeShutdown.CloseAsync("a signal");
            Assert.Same(first, NodeShutdown.CloseAsync("the exit command"));
            Assert.True(await first);
        }

        private sealed class DataFile : MemoryStream
        {
            public Action? BeforeWrite;
            public override void Write(byte[] buffer, int offset, int count)
            {
                BeforeWrite?.Invoke();
                base.Write(buffer, offset, count);
            }

            public LiteDatabase Open()
            {
                var db = new LiteDatabase(new StoreRoom(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings
                {
                    DataStream = this, LogStream = new MemoryStream()
                })));
                db.GetCollection("entries").Insert(new BsonDocument { ["_id"] = 1 });
                db.WaitForLog();
                return db;
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneLongMoveUsesTheWholeBudget_AndItsWriteMustSucceed(bool fail)
        {
            using var first = new DataFile();
            using var second = new DataFile();
            using var peers = first.Open();
            using var bans = second.Open();
            var saved = (DbContext.DB_Peers, DbContext.DB_Banlist);
            (DbContext.DB_Peers, DbContext.DB_Banlist) = (peers, bans);
            var completed = false;
            var next = false;
            try
            {
                var stores = DbContext.Stores();
                Assert.True(stores.FindIndex(x => x.Db == peers) < stores.FindIndex(x => x.Db == bans));
                NodeShutdown.Limit = TimeSpan.FromSeconds(8);
                first.BeforeWrite = () =>
                {
                    first.BeforeWrite = null;
                    Thread.Sleep(2200);
                    completed = true;
                    if (fail) throw new IOException("checkpoint write failed");
                };
                second.BeforeWrite = () => next = true;
                Pay(7M);
                await NodeShutdown.ExitAsync(0, "test");
                await Ended();
                Assert.True(completed);
                Assert.False(next);
                Assert.Equal(!fail, _markAtTheEnd);
                Assert.Equal(7M, ReceivedIn(_filesAtTheEnd));
            }
            finally
            {
                first.BeforeWrite = second.BeforeWrite = null;
                (DbContext.DB_Peers, DbContext.DB_Banlist) = saved;
            }
        }

        [Fact]
        public async Task ACheckpointWriteThatFailsAfterTheBudget_LeavesTheMarkUnset()
        {
            NodeShutdown.Limit = TimeSpan.FromSeconds(4);
            using var finished = new ManualResetEventSlim();
            DbContext.DB_Peers = WatchedStore.InPlaceOf(DbContext.DB_Peers, DbContext.RSRV_DB_PEERS_NAME, (call, _) =>
            {
                if (call != "Checkpoint") return;
                Thread.Sleep(2300);
                finished.Set();
                throw new IOException("late write failed");
            });
            Pay(7M);
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.True(finished.Wait(5_000));
            Assert.False(_markAtTheEnd);
            Assert.Equal(7M, ReceivedIn(_filesAtTheEnd));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACheckpointCanWaitForStartupOnlyIfNoWriteFailed(bool lockTimeout)
        {
            var attempted = false;
            DbContext.DB_Peers = WatchedStore.InPlaceOf(DbContext.DB_Peers, DbContext.RSRV_DB_PEERS_NAME, (call, _) =>
            {
                if (call != "Checkpoint") return;
                attempted = true;
                if (lockTimeout) throw new LiteException(LiteException.LOCK_TIMEOUT, "reader still open");
                throw new IOException("write failed");
            });
            Pay(7M);
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.True(attempted);
            Assert.Equal(lockTimeout, _markAtTheEnd);
            Assert.Equal(7M, ReceivedIn(_filesAtTheEnd));
        }

        [Theory]
        [InlineData(1, false)]
        [InlineData(2, false)]
        [InlineData(1, true)]
        [InlineData(1, false, true)]
        public async Task AReadLeftOpenAtExit_DoesNotPreventACleanStartOrLoseAnyCommit(int count, bool explicitRead, bool heldMark = false)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            if (heldMark)
            {
                StateTreiStatusService.SetRebuildStarted();
                StateTreiStatusService.BeforeMarkWriteForTests = _ => throw new IOException("retry the record at exit");
                try { StateTreiStatusService.SetSynced(Tip); }
                finally { StateTreiStatusService.BeforeMarkWriteForTests = null; }
                Assert.False(DbContext.DB_AccountStateTrei.GetCollection<StateTreiStatus>("state_trei_status").FindAll().Single().IsSynced);
            }
            var stores = heldMark ? new[] { (DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI) }
                : new[] { (DbContext.DB_Peers, DbContext.RSRV_DB_PEERS_NAME), (DbContext.DB_Config, DbContext.RSRV_DB_CONFIG) }.Take(count).ToArray();
            foreach (var (db, _) in stores)
            {
                var rows = db.GetCollection("at_exit");
                rows.Insert(new BsonDocument { ["_id"] = 1 });
                rows.Insert(new BsonDocument { ["_id"] = 2 });
            }

            using var release = new ManualResetEventSlim();
            using var closed = new ManualResetEventSlim();
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = Task.Factory.StartNew(() =>
            {
                var cursors = new List<IEnumerator<BsonDocument>>();
                try
                {
                    foreach (var (db, _) in stores)
                    {
                        if (explicitRead) Assert.True(db.BeginTrans());
                        var cursor = db.GetCollection("at_exit").FindAll().GetEnumerator();
                        cursors.Add(cursor);
                        Assert.True(cursor.MoveNext());
                    }
                    reading.SetResult(true);
                    Assert.True(release.Wait(20_000));
                }
                finally
                {
                    foreach (var cursor in cursors) cursor.Dispose();
                    if (explicitRead) foreach (var (db, _) in stores) db.Rollback();
                }
            }, TaskCreationOptions.LongRunning);

            try
            {
                await Task.WhenAny(reading.Task, reader).WaitAsync(TimeSpan.FromSeconds(10));
                if (reader.IsCompleted) await reader;
                foreach (var (db, _) in stores) db.GetCollection("at_exit").Insert(new BsonDocument { ["_id"] = 3 });
                Pay(7M);
                NodeShutdown.Limit = TimeSpan.FromSeconds(5);
                NodeShutdown.StoresClosedForTests = closed.Set;
                await NodeShutdown.ExitAsync(0, "test");
                await Ended(12);
                Assert.False(reader.IsCompleted);
                Assert.True(_markAtTheEnd);
                // Leave the account log in this copy untouched until startup reads it.
                if (!heldMark)
                {
                    Assert.Equal(7M, ReceivedIn(_filesAtTheEnd));
                    foreach (var (_, file) in stores)
                        Assert.Equal(3, FromFiles(_filesAtTheEnd, file, db => db.GetCollection("at_exit").Count()));
                }
            }
            finally
            {
                release.Set();
                await reader;
                if (NodeShutdown.StoresClosedForTests != null) Assert.True(closed.Wait(10_000));
                NodeShutdown.StoresClosedForTests = null;
            }
            await CheckStartFromExitFiles();
            if (heldMark)
            {
                Assert.Equal(7M, DbContext.DB_AccountStateTrei.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI).FindOne(x => x.Key == _receiver.Address)?.Balance);
                Assert.Equal(3, DbContext.DB_AccountStateTrei.GetCollection("at_exit").Count());
            }
        }

        /// <summary>The start read the mark this way before too: this shows that the new way out gives it one it takes, quickly.</summary>
        [Fact]
        public async Task ANormalStopAndStart_AsksForNoRestore_AndAnUncleanOneDoes()
        {
            await Start();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
            StateTreiStatusService.SetSynced(Tip);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"an ordinary stop took {clock.Elapsed}");

            await CheckStartFromExitFiles();
        }

        private async Task CheckStartFromExitFiles()
        {
            NodeShutdown.ResetForTests();
            // Reopen the fixture from the copy made at process exit, before test teardown closes the stores.
            DbContext.CloseDB();
            var folder = GetPathUtility.GetDatabasePath();
            foreach (var file in Directory.GetFiles(folder, "*.db")) File.Delete(file);
            foreach (var file in Directory.GetFiles(_filesAtTheEnd)) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            DbContext.Initialize();
            var rec = Settings.GetSettings()!;
            Assert.True(rec.CorrectShutdown);
            rec.LastShutdown = DateTime.Now.AddMinutes(-5);      // not started again at once (the start waits then)
            Settings.GetSettingsDb()!.Update(rec);
            await StartupService.RunSettingChecks();
            Assert.True(StateTreiStatusService.IsSynced());      // the start takes the state as it is: no restore

            // And the run that has now begun is not closed: the next start does not trust its state.
            Assert.False(Settings.GetSettings()!.CorrectShutdown);
            await StartupService.RunSettingChecks();
            Assert.False(StateTreiStatusService.IsSynced());
        }

        /// <summary>The "skip" argument leaves out the wait after an improper stop, and not the check that such a stop asks for.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AStartThatSkipsTheWait_TrustsOnlyTheStateOfARunThatEndedInOrder(bool inOrder)
        {
            await Start();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
            StateTreiStatusService.SetSynced(Tip);
            var rec = Settings.GetSettings()!;
            rec.CorrectShutdown = inOrder;
            rec.LastShutdown = DateTime.Now.AddMinutes(-5);
            Assert.True(Settings.GetSettingsDb()!.Update(rec));

            var clock = System.Diagnostics.Stopwatch.StartNew();
            await StartupService.RunSettingChecks(skipStateSync: true);

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), $"the start took {clock.Elapsed}");
            Assert.Equal(inOrder, StateTreiStatusService.IsSynced());
        }

        /// <summary>Every way a running node ends goes through NodeShutdown, and nothing else sets the mark.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void NoOtherCodeEndsARunningNode_OrMarksAShutdownClean()
        {
            var root = AppContext.BaseDirectory;
            while (!Directory.Exists(Path.Combine(root, "VerifiedXCore", "Services"))) root = Path.GetDirectoryName(root)!;
            root = Path.Combine(root, "VerifiedXCore");
            var code = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                .SelectMany(f => File.ReadLines(f).Select(l => (File: Path.GetFileName(f), Line: Regex.Replace(l, "//.*", ""))))
                .ToList();
            Dictionary<string, int> Where(string pattern) => code.Where(x => Regex.IsMatch(x.Line, pattern)).GroupBy(x => x.File).ToDictionary(g => g.Key, g => g.Count());

            // The others end a process that has not begun to run a node (a config for another network, a second instance, a
            // one-off report) or that is not one (the warden).
            Assert.Equal(new Dictionary<string, int> { ["NodeShutdown.cs"] = 1, ["Program.cs"] = 3, ["StartupService.cs"] = 1, ["WardenService.cs"] = 2 }.OrderBy(x => x.Key),
                Where(@"Environment\.(Exit|FailFast)\b").OrderBy(x => x.Key));
            Assert.Equal(new[] { "NodeShutdown.cs", "Settings.cs" }, Where(@"\bMarkCleanShutdown\(").Keys.OrderBy(x => x));
            Assert.Equal(new[] { "Settings.cs" }, Where(@"CorrectShutdown = true").Keys);
        }
    }
}
