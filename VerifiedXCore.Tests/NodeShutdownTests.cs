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
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A shutdown is marked clean only when it is: the block being applied is finished, no other begins, every store is closed
    /// with what it was given on disk, and the mark is written last. On every way out of the node. Otherwise the mark stays
    /// unset, and the next start restores the state as after a crash. An ordinary stop is clean and causes no restore.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NodeShutdownTests : MembershipChainTestBase
    {
        private readonly V _receiver = NewKey();
        private readonly bool _priorTimers = Globals.StopAllTimers;
        private readonly TimeSpan _priorLimit = NodeShutdown.Limit;
        private readonly Action<int> _priorEnd = NodeShutdown.EndProcess;
        private readonly TaskCompletionSource<int> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _markAtTheEnd;
        private string _filesAtTheEnd = "";

        public NodeShutdownTests()
        {
            NodeShutdown.ResetForTests();
            // The process ends here: what is on disk at that moment is all the next start has.
            NodeShutdown.EndProcess = code => { _filesAtTheEnd = CopyOfTheFiles(); _ended.TrySetResult(code); };
            Settings.InitiateStartupUpdate().GetAwaiter().GetResult();
            Assert.False(Settings.GetSettings()!.CorrectShutdown);
        }

        public override void Dispose()
        {
            StateData.ApplyStepForTests = null;
            NodeShutdown.BeforeStoresCloseForTests = null;
            NodeShutdown.EndProcess = _priorEnd;
            NodeShutdown.Limit = _priorLimit;
            NodeShutdown.ResetForTests();
            Globals.StopAllTimers = _priorTimers;
            base.Dispose();
            try { if (_filesAtTheEnd != "") Directory.Delete(_filesAtTheEnd, true); } catch { }
        }

        // ── The files a process that ends now leaves ─────────────────────────────────────────────

        private static string CopyOfTheFiles()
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

        private static T FromFiles<T>(string folder, string file, Func<LiteDatabase, T> read)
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
            Assert.Equal(1M, ReceivedIn(_filesAtTheEnd));                                         // the block's state is on disk with it
            Assert.Equal(block.Hash, FromFiles(_filesAtTheEnd, DbContext.RSRV_DB_NAME, db => db.GetCollection(DbContext.RSRV_BLOCKS).FindOne(BsonExpression.Create("Height = @0", block.Height))["Hash"].AsString));
            await leaving;
        }

        [Fact]
        public async Task ABlockThatDoesNotFinishInTime_LeavesTheMarkUnset_AndNoBlockBeginsOnTheWayOut()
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
        }

        // ── Stores that do not close as they should ──────────────────────────────────────────────

        private static object Get(object o, string name)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            return o.GetType().GetField(name, any)?.GetValue(o) ?? o.GetType().GetProperty(name, any)!.GetValue(o)!;
        }

        /// <summary>The store's log writer is held up: what is committed from here on stays in memory until <c>Release</c>.</summary>
        private static Action HoldTheLogWriter(LiteDatabase db)
        {
            var queue = Get(Get(Get(db, "_engine"), "_disk"), "Queue");
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var running = queue.GetType().GetField("_running", any)!;
            queue.GetType().GetMethod("Wait", any)!.Invoke(queue, null);
            Assert.True(SpinWait.SpinUntil(() => (int)running.GetValue(queue)! == 0, 10_000));
            running.SetValue(queue, 1);
            return () => { running.SetValue(queue, 0); queue.GetType().GetMethod("Run", any)!.Invoke(queue, null); };
        }

        private void Pay(decimal amount) => StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = _receiver.Address, Balance = amount });

        [Fact]
        public async Task AStoreWhoseWritesNeverReachTheDisk_LeavesTheMarkUnset()
        {
            var release = HoldTheLogWriter(DbContext.DB_AccountStateTrei);
            Pay(7M);
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.Equal(0M, ReceivedIn(_filesAtTheEnd));    // committed, and not on disk when the process ends
            Assert.False(_markAtTheEnd);                      // so the next start does not take the state as whole
            release();
        }

        [Fact]
        public async Task AStoreWhoseWriterCatchesUp_IsClosedOnALaterTry_AndTheShutdownIsClean()
        {
            var release = HoldTheLogWriter(DbContext.DB_AccountStateTrei);
            Pay(7M);
            _ = Task.Run(async () => { await Task.Delay(400); release(); });
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.Equal(7M, ReceivedIn(_filesAtTheEnd));
            Assert.True(_markAtTheEnd);
        }

        [Fact]
        public async Task AStoreHeldByAnOpenTransaction_LeavesTheMarkUnset()
        {
            NodeShutdown.Limit = TimeSpan.FromSeconds(2);
            using var open = new ManualResetEventSlim();
            using var end = new ManualResetEventSlim();
            var other = new Thread(() =>
            {
                DbContext.DB_AccountStateTrei.BeginTrans();
                Pay(7M);
                open.Set();
                end.Wait();
                try { DbContext.DB_AccountStateTrei.Rollback(); } catch { }
            }) { IsBackground = true };
            other.Start();
            open.Wait();
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.False(_markAtTheEnd);
            end.Set();
            other.Join();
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
        public void AnOrdinaryClose_TriesAgain_WhenAStoresWriterIsLate()
        {
            var release = HoldTheLogWriter(DbContext.DB_AccountStateTrei);
            Pay(7M);
            _ = Task.Run(async () => { await Task.Delay(400); release(); });
            DbContext.CloseDB();
            DbContext.Initialize();
            Assert.Equal(7M, StateData.GetSpecificAccountStateTrei(_receiver.Address)!.Balance);
        }

        // ── Work on the state outside a block ────────────────────────────────────────────────────

        [Fact]
        public async Task ARollbackOrRestoreUnderWay_IsWaitedFor_AndNoneBeginsOnTheWayOut()
        {
            await Start();
            var tip = Tip;
            var work = NodeShutdown.BeginStateWork();
            Assert.NotNull(work);
            var leaving = NodeShutdown.ExitAsync(0, "test");
            Assert.NotSame(_ended.Task, await Task.WhenAny(_ended.Task, Task.Delay(1000)));
            using (var inside = NodeShutdown.BeginStateWork()) Assert.NotNull(inside);      // what has begun may go on to its next step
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

        // ── The mark ────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void TheStartOfARun_IsOnDisk_WhenItHasBeenRecorded()
        {
            var rec = Settings.GetSettings()!;
            rec.CorrectShutdown = true;                          // the run before ended cleanly
            Settings.GetSettingsDb()!.Update(rec);
            Settings.InitiateStartupUpdate().GetAwaiter().GetResult();
            var files = CopyOfTheFiles();                        // a process that ends here
            try { Assert.False(MarkedClean(files)); }
            finally { Directory.Delete(files, true); }
        }

        [Fact]
        public async Task AProcessThatEndsBeforeItsStartWasRecorded_LeavesTheMarkOfTheRunBefore()
        {
            Settings.StartRecorded = false;                      // the mark on disk says the run before did not end cleanly
            await NodeShutdown.ExitAsync(0, "test");
            await Ended();
            Assert.False(_markAtTheEnd);
        }

        [Fact]
        public async Task AskedForTwice_ItIsOneClose()
        {
            var first = NodeShutdown.CloseAsync("a signal");
            Assert.Same(first, NodeShutdown.CloseAsync("the exit command"));
            Assert.True(await first);
        }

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

            NodeShutdown.ResetForTests();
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

        /// <summary>Every way a running node ends goes through NodeShutdown, and nothing else sets the mark.</summary>
        [Fact]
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
