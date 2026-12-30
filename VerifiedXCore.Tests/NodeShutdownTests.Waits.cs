using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using System.IO;
using System.Net;
using System.Net.Http;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class NodeShutdownTests
    {
        private static Task<bool> UntilAsync(Func<bool> condition, int ms = 10_000) => Task.Run(async () =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition()) { if (clock.ElapsedMilliseconds > ms) return false; await Task.Delay(10); }
            return true;
        });

        /// <summary>
        /// The checkpoint before every 150th block holds the block lock while it waits for a reader of a store to leave, with nothing
        /// of the block written. An exit then does not wait for it: the shutdown is marked clean, and the block is not taken. Also when
        /// the block came by a request the exit waits for (a caster's catch-up push), and another request waits for the lock behind it,
        /// and when the reader is in a store the exit reads itself (the blocks, or the settings where the mark goes): the checkpoint
        /// holds no store's reads behind it, and stops once the node is on its way out.
        /// </summary>
        [Theory]
        [InlineData(false, "peers")]
        [InlineData(true, "peers")]
        [InlineData(false, "blocks")]
        [InlineData(false, "settings")]
        public async Task AnExitWhileTheCheckpointBeforeABlockWaitsForAReader_IsMarkedClean_AndTakesNoBlock(bool byRequest, string readIn)
        {
            using var waits = CheckpointWaits(TimeSpan.FromMinutes(1));                       // so that the exit comes while it waits
            await Start();
            await Apply(149);
            var block = NextBlock(null, null, Transfer());
            Assert.Equal(0, block.Height % 150);
            var store = readIn switch { "blocks" => DbContext.DB, "settings" => DbContext.DB_Settings, _ => DbContext.DB_Peers };
            var rows = store.GetCollection("at_exit");
            rows.Insert(new BsonDocument { ["_id"] = 1 });
            rows.Insert(new BsonDocument { ["_id"] = 2 });

            using var release = new ManualResetEventSlim();
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = Task.Factory.StartNew(() =>
            {
                using var cursor = store.GetCollection("at_exit").FindAll().GetEnumerator();
                Assert.True(cursor.MoveNext());
                reading.SetResult(true);
                Assert.True(release.Wait(60_000));
            }, TaskCreationOptions.LongRunning);
            Task<bool>? applying = null, behind = null;
            try
            {
                await Task.WhenAny(reading.Task, reader).WaitAsync(TimeSpan.FromSeconds(10));
                if (reader.IsCompleted) await reader;
                using var host = byRequest ? CasterHost() : null;
                applying = byRequest ? CatchUp(host!, block) : Task.Run(() => BlockValidatorService.ValidateBlock(Relayed(block), false));
                Assert.True(await UntilAsync(() => BlockValidatorService.ValidateBlockSemaphore.CurrentCount == 0));
                behind = byRequest ? CatchUp(host!, block) : null;   // waits for the lock
                if (byRequest)
                {
                    await UntilAsync(() => RequestGate.CountUnderWay == 0, 3_000);              // both are under way, and wait for the block lock
                    Assert.False(behind!.IsCompleted);
                }
                Assert.NotSame(applying, await Task.WhenAny(applying, Task.Delay(500)));   // in its checkpoint, waiting for the reader

                NodeShutdown.Limit = TimeSpan.FromSeconds(3);
                await NodeShutdown.ExitAsync(0, "test");
                await Ended(15);
                Assert.True(_markAtTheEnd);
            }
            finally { release.Set(); }
            await reader;
            Assert.False(await applying!.WaitAsync(TimeSpan.FromSeconds(90)));
            Assert.Equal(149, Tip);
            Assert.Null(BlockchainData.GetBlockByHeight(150));
            Assert.Equal(0M, ReceivedIn(_filesAtTheEnd));
            Assert.Equal(0, BlockValidatorService.ValidateBlockSemaphore.CurrentCount);   // the exit's, to the end of the process
            if (behind != null)
            {
                Assert.False(behind.IsCompleted);                                           // it would wait to the end of the process
                NodeShutdown.ResetForTests();                                               // here it is let go
                await behind.WaitAsync(TimeSpan.FromSeconds(60));
            }
        }

        /// <summary>The host a caster pushes its catch-up blocks to (the validator API), its caller taken from a header.</summary>
        private TestServer CasterHost()
        {
            Globals.BlockCasters = new() { new Peers { PeerIP = CasterIp, ValidatorAddress = Producer.Address } };
            return new TestServer(new WebHostBuilder().ConfigureServices(s => s.AddSingleton<IStartupFilter>(new CallerFromHeader())).UseStartup<StartupP2PCaster>());
        }

        private const string CasterIp = "198.51.100.9";

        private sealed class CallerFromHeader : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (HttpContext context, Func<Task> run) =>
                {
                    if (context.Request.Headers.TryGetValue("From-Address", out var from)) context.Connection.RemoteIpAddress = IPAddress.Parse(from);
                    await run();
                });
                next(app);
            };
        }

        /// <summary>The block as a caster sends it from its store, with the fields the route's model asks for.</summary>
        private static Models.Block AsStored(Models.Block block)
        {
            var copy = Relayed(block);
            copy.StateRoot ??= "root";
            copy.AdjudicatorSignature ??= "none";
            foreach (var tx in copy.Transactions)
            {
                tx.Id ??= LiteDB.ObjectId.NewObjectId();
                tx.Signature ??= "COINBASE_TX";
            }
            return copy;
        }

        /// <summary>Whether the pushed block was accepted.</summary>
        private static Task<bool> CatchUp(TestServer host, Models.Block block) => Task.Run(async () =>
        {
            using var client = host.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/valapi/Validator/ReceiveCatchUpBlock")
            {
                Content = new StringContent(JsonConvert.SerializeObject(AsStored(block)), System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("From-Address", CasterIp);
            try
            {
                using var answer = await client.SendAsync(request);
                var said = await answer.Content.ReadAsStringAsync();
                return answer.IsSuccessStatusCode && said.Contains("accepted");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { return false; } // cut off
        });

        /// <summary>
        /// A snapshot holds a read of a store open while it copies it (StateSnapshotService). The checkpoint before a 150th block does
        /// not wait for that read with the block lock held: the block is taken at once, and what the store committed is on disk.
        /// </summary>
        [Fact]
        public async Task TheCheckpointBeforeA150thBlock_DoesNotWaitForASnapshotsHeldRead_AndTheCommitIsOnDisk()
        {
            using var waits = CheckpointWaits(TimeSpan.FromMinutes(1));                       // what it would wait for any other reader
            await Start();
            await Apply(149);
            var rows = DbContext.DB_Peers.GetCollection("snapshot_read");
            rows.Insert(new BsonDocument { ["_id"] = 1 });
            using var release = new ManualResetEventSlim();
            using var holding = new ManualResetEventSlim();
            var snapshot = Task.Factory.StartNew(() =>
            {
                Assert.True(StoreRoom.BeginHeldRead(DbContext.DB_Peers));
                try
                {
                    Assert.Equal(1, DbContext.DB_Peers.GetCollection("snapshot_read").Count());
                    holding.Set();
                    Assert.True(release.Wait(90_000));
                }
                finally { StoreRoom.EndHeldRead(DbContext.DB_Peers); }
            }, TaskCreationOptions.LongRunning);
            try
            {
                Assert.True(holding.Wait(10_000));
                rows.Insert(new BsonDocument { ["_id"] = 2 });                                  // committed while the read is held
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{clock.Elapsed}");     // not the minute a reader is waited for
                Assert.Equal(150, Tip);
                var files = CopyOfTheFiles();
                try { Assert.Equal(2, FromFiles(files, DbContext.RSRV_DB_PEERS_NAME, db => db.GetCollection("snapshot_read").Count())); }
                finally { System.IO.Directory.Delete(files, true); }
            }
            finally
            {
                release.Set();
                await snapshot;
            }
        }

        private sealed class Restore : IDisposable
        {
            private readonly Action _undo;
            public Restore(Action undo) => _undo = undo;
            public void Dispose() => _undo();
        }

        private static IDisposable CheckpointWaits(TimeSpan wait)
        {
            var prior = DbContext.CheckPointBeforeBlockWait;
            DbContext.CheckPointBeforeBlockWait = wait;
            return new Restore(() => DbContext.CheckPointBeforeBlockWait = prior);
        }

        /// <summary>
        /// Peers can keep a few reads of a store open one after another with no gap between them (block serving). The checkpoint before
        /// a 150th block waits for a gap with the block lock held: no longer than its short limit over all stores, and the block is taken.
        /// </summary>
        [Fact]
        public async Task TheCheckpointBeforeA150thBlock_BesideSteadyReaders_HoldsTheBlockNoLongerThanItsShortLimit()
        {
            await Start();
            await Apply(149);
            var rows = DbContext.DB.GetCollection("steady_reads");
            for (var i = 0; i < 20; i++) rows.Insert(new BsonDocument { ["_id"] = i });
            DbContext.DB.WaitForLog();
            using var stop = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 6).Select(n => Task.Factory.StartNew(() =>
            {
                Thread.Sleep(n);
                while (!stop.IsCancellationRequested)
                {
                    using var cursor = DbContext.DB.GetCollection("steady_reads").FindAll().GetEnumerator();
                    cursor.MoveNext();
                    Thread.Sleep(6);
                }
            }, TaskCreationOptions.LongRunning)).ToArray();
            try
            {
                await Task.Delay(200);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"{clock.Elapsed}");
                Assert.Equal(150, Tip);
            }
            finally
            {
                stop.Cancel();
                await Task.WhenAll(readers);
            }
        }

        [Fact]
        public async Task TheCheckpointBeforeA150thBlock_StillRuns_AndTheBlockIsTaken()
        {
            await Start();
            await Apply(149);
            var checkpoints = 0;
            DbContext.DB_Peers = WatchedStore.InPlaceOf(DbContext.DB_Peers, DbContext.RSRV_DB_PEERS_NAME, (call, _) =>
            {
                if (call == "Checkpoint") Interlocked.Increment(ref checkpoints);
            });
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer())), false));
            Assert.Equal(150, Tip);
            Assert.Equal(1, checkpoints);
            Assert.Equal(1, BlockValidatorService.ValidateBlockSemaphore.CurrentCount);
        }

        /// <summary>
        /// A move of a store's log cannot stop halfway, and one of several GB outlasts the exit on any disk. A log above the size an
        /// exit moves is left to the next start, which moves every log, as a busy store's is: the shutdown is marked clean. Here the
        /// size is lowered, and the disk so slow that a log of a few MB outlasts the exit. A log below it is moved as before.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ALogAboveTheSizeAnExitMoves_IsLeftToTheNextStart_AndTheShutdownIsClean(bool large)
        {
            using var file = new DataFile();
            using var peers = file.Open();
            var saved = DbContext.DB_Peers;
            var priorMost = NodeShutdown.MostLogMovedAtExit;
            DbContext.DB_Peers = peers;
            try
            {
                var rows = peers.GetCollection("rows");
                for (var i = 2; i < 66; i++) rows.Insert(new BsonDocument { ["_id"] = i, ["text"] = new string('a', 16_000) });
                peers.WaitForLog();
                var room = Assert.IsType<StoreRoom>(StoreRoom.EngineAtExit(peers));
                var logBytes = room.LogForTests.LogBytes;
                Assert.InRange(logBytes, 1L << 20, 8L << 20);                                  // under the engine's own limit: not moved yet

                NodeShutdown.MostLogMovedAtExit = large ? 512L << 10 : 16L << 20;
                NodeShutdown.Limit = TimeSpan.FromSeconds(3);
                var moved = 0;
                file.BeforeWrite = () => { if (Interlocked.Increment(ref moved) == 1 && large) Thread.Sleep(5_000); }; // a disk too slow for it
                Pay(7M);
                await NodeShutdown.ExitAsync(0, "test");
                await Ended(20);
                Assert.True(_markAtTheEnd);
                Assert.Equal(!large, moved > 0);
                Assert.Equal(7M, ReceivedIn(_filesAtTheEnd));
                if (large) Assert.Equal(logBytes, room.LogForTests.LogBytes);                  // the whole log, for the next start
                Assert.Equal(64, rows.Count());
            }
            finally
            {
                file.BeforeWrite = null;
                NodeShutdown.MostLogMovedAtExit = priorMost;
                DbContext.DB_Peers = saved;
            }
        }
        /// <summary>
        /// The engine moves a store's whole log after any commit once nobody reads the store. On the way out a log above the size an
        /// exit moves is held for the next start: a write that lands during the exit does not move it, and the exit ends clean in time.
        /// Here the log grew while a reader held it, and the disk is so slow that moving it outlasts the exit.
        /// </summary>
        [Fact]
        public async Task AWriteDuringTheExit_DoesNotMoveALogAboveTheSizeAnExitMoves_AndTheShutdownIsClean()
        {
            using var file = new DataFile();
            using var peers = file.Open();
            var saved = DbContext.DB_Peers;
            var priorMost = NodeShutdown.MostLogMovedAtExit;
            DbContext.DB_Peers = peers;
            try
            {
                peers.Pragma("CHECKPOINT", 1);                                                  // every commit moves the log, once nobody reads
                var rows = peers.GetCollection("rows");
                using (var release = new ManualResetEventSlim())
                using (var reading = new ManualResetEventSlim())
                {
                    var reader = Task.Factory.StartNew(() =>
                    {
                        using var cursor = peers.GetCollection("entries").FindAll().GetEnumerator();
                        Assert.True(cursor.MoveNext());
                        reading.Set();
                        Assert.True(release.Wait(30_000));
                    }, TaskCreationOptions.LongRunning);
                    Assert.True(reading.Wait(10_000));
                    for (var i = 2; i < 66; i++) rows.Insert(new BsonDocument { ["_id"] = i, ["text"] = new string('a', 16_000) });
                    release.Set();
                    await reader;
                }
                peers.WaitForLog();
                var room = Assert.IsType<StoreRoom>(StoreRoom.EngineAtExit(peers));
                var logBytes = room.LogForTests.LogBytes;
                Assert.True(logBytes > 1L << 20, $"{logBytes}");

                NodeShutdown.MostLogMovedAtExit = 512L << 10;
                NodeShutdown.Limit = TimeSpan.FromSeconds(3);
                var moved = 0;
                file.BeforeWrite = () => { if (Interlocked.Increment(ref moved) == 1) Thread.Sleep(5_000); }; // a disk too slow for it
                NodeShutdown.BeforeStoresCloseForTests = () => rows.Insert(new BsonDocument { ["_id"] = 100 });   // a write during the exit
                await NodeShutdown.ExitAsync(0, "test");
                await Ended(20);
                Assert.True(_markAtTheEnd);
                Assert.Equal(0, moved);
                Assert.True(room.LogForTests.LogBytes >= logBytes);                             // the whole log, for the next start
                Assert.NotNull(rows.FindById(100));
            }
            finally
            {
                file.BeforeWrite = null;
                NodeShutdown.BeforeStoresCloseForTests = null;
                NodeShutdown.MostLogMovedAtExit = priorMost;
                NodeShutdown.ResetForTests();
                DbContext.DB_Peers = saved;
            }
        }
    }
}
