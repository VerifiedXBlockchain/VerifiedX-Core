using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A store's log is moved into its data file while requests keep reading the store: once it is far past the engine's limit, a block's
    /// work has its turn, new reads of requests wait a moment (no longer than StoreRoom.LogMoveHoldMs), and a read under way is never cut off.
    /// </summary>
    [Collection("DbContextSequential")]
    public class StoreLogMoveTests : CheckpointBlockApplyHarness
    {
        private readonly int _priorHold = StoreRoom.LogMoveHoldMs;
        private readonly (int, int, int, int) _priorRoom = (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll, StoreRoom.MostWaiting, StoreRoom.RequestWaitMs);
        private readonly List<LiteDatabase> _fresh = new();

        public StoreLogMoveTests(ITestOutputHelper output) : base(output) { }

        public override void Dispose()
        {
            StoreRoom.OpenForTests = null;
            StoreRoom.LogMoveHoldMs = _priorHold;
            (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll, StoreRoom.MostWaiting, StoreRoom.RequestWaitMs) = _priorRoom;
            StoreRoom.CalmForTests();
            _fresh.ForEach(s => s.Dispose());
            base.Dispose();
        }

        private static StoreRoom RoomIn(LiteDatabase store) =>
            Assert.IsType<StoreRoom>(typeof(LiteDatabase).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store));

        /// <summary>Readers of requests, one after another on each of a few threads, each read open for a while: always one open, between them.</summary>
        private sealed class Readers : IDisposable
        {
            private readonly CancellationTokenSource _stop = new();
            private readonly List<Thread> _threads = new();
            private int _reads;
            public int Reads => Volatile.Read(ref _reads);

            public Readers(int threads, Action read)
            {
                for (var i = 0; i < threads; i++)
                {
                    var caller = $"10.0.{i}.0/24";
                    var start = i * 5;
                    var thread = new Thread(() =>
                    {
                        Thread.Sleep(start);
                        while (!_stop.IsCancellationRequested)
                        {
                            using (StoreRoom.ForARequest(caller)) read();
                            Interlocked.Increment(ref _reads);
                        }
                    }) { IsBackground = true };
                    _threads.Add(thread);
                    thread.Start();
                }
            }

            public void Dispose()
            {
                _stop.Cancel();
                foreach (var thread in _threads) Assert.True(thread.Join(30_000), "a reader did not end");
            }
        }

        /// <summary>
        /// One block of many writes of large contract rows (token pauses), applied while requests read the contract store with no gap between
        /// their reads: it is applied in full, and the store's log stays near the engine's limit instead of taking in all of the block.
        /// </summary>
        [Fact]
        public async Task ABlockOfLargeWrites_WithReadersThatNeverLeaveAGap_IsAppliedInFull_AndTheLogStaysBounded()
        {
            var owner = Address("token owner");
            SeedAccounts(new[] { owner });
            var tokens = Enumerable.Range(0, 20).Select(t => Uid($"token{t}")).ToList();
            foreach (var uid in tokens) SeedToken(uid, owner, 40);
            var store = DbContext.DB_SmartContractStateTrei;
            var room = RoomIn(store);
            store.Checkpoint();
            store.CheckpointSize = 64; // 512 KB
            var limit = 64 * 8192L;
            await Apply(Gate + 1);

            var txs = Enumerable.Range(0, 160).Select(i => Pause(owner, tokens[i % tokens.Count], i + 1)).ToList();
            var contracts = store.GetCollection(DbContext.RSRV_SCSTATE_TREI);
            StoreRoom.OpenForTests = c => { if (c == DbContext.RSRV_SCSTATE_TREI) Thread.Sleep(20); };
            long peak = 0;
            using var watching = new CancellationTokenSource();
            var watch = Task.Run(() =>
            {
                while (!watching.IsCancellationRequested) { peak = Math.Max(peak, room.LogForTests.LogBytes); Thread.Sleep(1); }
            });
            int reads;
            using (var readers = new Readers(4, () => contracts.FindOne(Query.All())))
            {
                Thread.Sleep(100);
                await Apply(Gate + 2, txs);
                reads = readers.Reads;
            }
            watching.Cancel();
            await watch;
            peak = Math.Max(peak, room.LogForTests.LogBytes);
            Out.WriteLine($"{txs.Count} pauses of {tokens.Count} contracts of {WorkOfContract(tokens[0]):N0} units; {reads:N0} reads beside them; log at most {peak / 1024:N0} KB (limit {limit / 1024:N0} KB)");
            Assert.True(reads > 0);
            Assert.InRange(peak, 0, 6 * limit);
            Assert.True(room.LogForTests.Held > 0);
            foreach (var uid in tokens) Assert.False(SmartContractStateTrei.GetSmartContractState(uid)!.TokenDetails!.IsPaused); // 8 pauses each
        }

        /// <summary>A store of its own, with a low limit for its log, and a way to write a large row as a block's work does.</summary>
        private (LiteDatabase Store, ILiteCollection<BsonDocument> Rows, StoreRoom Room, long Limit) Fresh(int pages = 16)
        {
            var room = new StoreRoom(new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() }));
            var store = new LiteDatabase(room);
            _fresh.Add(store);
            store.CheckpointSize = pages;
            var rows = store.GetCollection("rows");
            rows.InsertBulk(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i, ["v"] = "" }));
            return (store, rows, room, pages * 8192L);
        }

        private static int _row = 100;
        private static void WriteLarge(ILiteCollection<BsonDocument> rows) =>
            rows.Insert(new BsonDocument { ["_id"] = Interlocked.Increment(ref _row), ["v"] = new string('x', 40_000) });

        /// <summary>
        /// While a read of a request stays open, the block's work holds new reads for the time limit and no longer: one that arrives meanwhile
        /// waits, then goes on and finds its rows; the read under way reads on untouched; and once it ended, the log is moved.
        /// </summary>
        [Fact]
        public void ANewReadIsHeldNoLongerThanTheLimit_AndAReadUnderWayIsNotCutOff()
        {
            StoreRoom.LogMoveHoldMs = 300;
            var (store, rows, room, limit) = Fresh();
            using var open = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            var readUnderWay = new List<int>();
            Exception? underWayFailed = null;
            var underWay = new Thread(() =>
            {
                try
                {
                    using var request = StoreRoom.ForARequest("10.0.1.0/24");
                    using var reader = store.Execute("SELECT $ FROM rows WHERE _id < 10");
                    Assert.True(reader.Read());
                    readUnderWay.Add(reader.Current["_id"].AsInt32);
                    open.Set();
                    goOn.Wait(30_000);
                    while (reader.Read()) readUnderWay.Add(reader.Current["_id"].AsInt32);
                }
                catch (Exception ex) { underWayFailed = ex; }
            }) { IsBackground = true };
            underWay.Start();
            Assert.True(open.Wait(30_000));

            var block = Task.Run(() =>
            {
                using var work = StoreRoom.ForABlock();
                while (room.LogForTests.LogBytes <= 2 * limit) WriteLarge(rows);
                WriteLarge(rows); // its turn: it holds requests while the read under way is open
            });
            var began = Stopwatch.StartNew();
            while (!room.LogForTests.Holds && !block.IsCompleted) Thread.Sleep(1);
            Assert.True(room.LogForTests.Holds, "the block's work did not hold requests");

            var waited = Stopwatch.StartNew();
            int found;
            using (StoreRoom.ForARequest("10.0.2.0/24")) found = rows.Count();
            waited.Stop();
            Out.WriteLine($"a new read waited {waited.ElapsedMilliseconds} ms, the hold began {began.ElapsedMilliseconds - waited.ElapsedMilliseconds} ms after the writes");
            Assert.True(found > 3);
            Assert.InRange(waited.ElapsedMilliseconds, 30, StoreRoom.LogMoveHoldMs + 1_000);
            Assert.True(block.Wait(30_000));
            Assert.False(room.LogForTests.Holds);
            Assert.True(room.LogForTests.LogBytes > 2 * limit); // not moved: the read was still open

            goOn.Set();
            Assert.True(underWay.Join(30_000));
            Assert.Null(underWayFailed);
            Assert.Equal(new[] { 1, 2, 3 }, readUnderWay);

            using (StoreRoom.ForABlock()) WriteLarge(rows);
            Assert.InRange(room.LogForTests.LogBytes, 0, limit);
        }

        /// <summary>
        /// A block's work that writes in a transaction of its own gives the log its turn as it commits, not before: inside the transaction the
        /// engine could not move it anyway.
        /// </summary>
        [Fact]
        public void ABlocksTransaction_GivesTheLogItsTurnAtItsCommit()
        {
            StoreRoom.LogMoveHoldMs = 50;
            var (store, rows, room, limit) = Fresh();
            using var open = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            var underWay = new Thread(() =>
            {
                using var request = StoreRoom.ForARequest("10.0.1.0/24");
                using var reader = store.Execute("SELECT $ FROM rows WHERE _id < 10");
                reader.Read();
                open.Set();
                goOn.Wait(30_000);
            }) { IsBackground = true };
            underWay.Start();
            Assert.True(open.Wait(30_000));
            using (StoreRoom.ForABlock())
            {
                Assert.True(store.BeginTrans());
                for (var i = 0; i < 12; i++) WriteLarge(rows);
                Assert.Equal(0, room.LogForTests.Held);
                Assert.True(store.Commit());
            }
            Assert.True(room.LogForTests.LogBytes > 2 * limit);
            Assert.Equal(1, room.LogForTests.Held);
            goOn.Set();
            Assert.True(underWay.Join(30_000));
        }

        /// <summary>A request's own writes, beside requests that read without a gap, give the log its turn too.</summary>
        [Fact]
        public void ARequestsWrites_BesideReadersThatNeverLeaveAGap_KeepTheLogBounded()
        {
            var (_, rows, room, limit) = Fresh();
            StoreRoom.OpenForTests = c => { if (c == "rows") Thread.Sleep(5); };
            long peak = 0;
            using (var readers = new Readers(3, () => rows.FindOne(Query.All())))
            {
                Thread.Sleep(50);
                using (StoreRoom.ForARequest("10.0.4.0/24"))
                    for (var i = 0; i < 60; i++)
                    {
                        WriteLarge(rows);
                        peak = Math.Max(peak, room.LogForTests.LogBytes);
                    }
                Assert.True(readers.Reads > 0);
            }
            Out.WriteLine($"log at most {peak / 1024:N0} KB (limit {limit / 1024:N0} KB), {room.LogForTests.Held} holds");
            Assert.InRange(peak, 0, 6 * limit);
        }

        /// <summary>With the log within the engine's limit, a block's writes beside requests that read without a gap never hold them.</summary>
        [Fact]
        public void WithoutLogPressure_ReadsAreNeverHeld()
        {
            var (_, rows, room, limit) = Fresh(pages: 1_000); // the engine's own limit (8 MB)
            StoreRoom.OpenForTests = c => { if (c == "rows") Thread.Sleep(5); };
            using (var readers = new Readers(3, () => rows.FindOne(Query.All())))
            {
                Thread.Sleep(50);
                using (StoreRoom.ForABlock())
                    for (var i = 0; i < 200; i++) rows.Update(new BsonDocument { ["_id"] = 1, ["v"] = new string('x', 1_000 + i) });
                Assert.True(readers.Reads > 0);
            }
            Assert.InRange(room.LogForTests.LogBytes, 1, limit);
            Assert.Equal(0, room.LogForTests.Held);
        }

        /// <summary>A request's read that opens and stays open until <paramref name="goOn"/>, on a thread of its own; <paramref name="opened"/> once open.</summary>
        private static Thread OpenRead(LiteDatabase store, string caller, ManualResetEventSlim? opened, ManualResetEventSlim goOn, List<Exception> failed)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    using var request = StoreRoom.ForARequest(caller);
                    using var reader = store.Execute("SELECT $ FROM rows WHERE _id < 10");
                    reader.Read();
                    opened?.Set();
                    goOn.Wait(30_000);
                    while (reader.Read()) { }
                }
                catch (Exception ex) { lock (failed) failed.Add(ex); }
            }) { IsBackground = true };
            thread.Start();
            return thread;
        }

        /// <summary>
        /// Requests that wait in line for a room when the hold begins are not let in while it lasts, as the rooms of those under way come free:
        /// the log is moved first, then they go on.
        /// </summary>
        [Fact]
        public void RequestsWaitingInLine_AreNotLetInWhileTheLogIsMoved()
        {
            StoreRoom.LogMoveHoldMs = 2_000;
            StoreRoom.RequestWaitMs = 30_000;
            StoreRoom.MostOfRequests = StoreRoom.MostOfRequestsInAll = 2;
            StoreRoom.CalmForTests();
            var (store, rows, room, limit) = Fresh();
            var failed = new List<Exception>();
            var release = new[] { new ManualResetEventSlim(), new ManualResetEventSlim() };
            using var queuedGoOn = new ManualResetEventSlim(true);
            var underWay = Enumerable.Range(0, 2).Select(i =>
            {
                var opened = new ManualResetEventSlim();
                var thread = OpenRead(store, $"10.0.{i}.0/24", opened, release[i], failed);
                Assert.True(opened.Wait(30_000));
                return thread;
            }).ToList();
            var logAtOpen = new List<long>();
            StoreRoom.OpenForTests = c => { lock (logAtOpen) logAtOpen.Add(room.LogForTests.LogBytes); Thread.Sleep(50); };
            var queued = Enumerable.Range(0, 2).Select(i => OpenRead(store, $"10.0.{5 + i}.0/24", null, queuedGoOn, failed)).ToList();
            var waited = Stopwatch.StartNew();
            while (room.NowForTests.Waiting < 2 && waited.ElapsedMilliseconds < 30_000) Thread.Sleep(1);
            Assert.Equal((2, 2), room.NowForTests);

            var block = Task.Run(() =>
            {
                using var work = StoreRoom.ForABlock();
                while (room.LogForTests.Held == 0) WriteLarge(rows);
            });
            while (!room.LogForTests.Holds && !block.IsCompleted) Thread.Sleep(1);
            Assert.True(room.LogForTests.Holds);
            // The reads under way end one after the other during the hold: the first one's room comes free while the second still reads.
            release[0].Set();
            Assert.True(underWay[0].Join(30_000));
            Thread.Sleep(200);
            release[1].Set();
            Assert.True(underWay[1].Join(30_000));
            Assert.True(block.Wait(30_000));
            foreach (var thread in queued) Assert.True(thread.Join(30_000));
            Assert.Empty(failed);
            Assert.Equal(2, logAtOpen.Count);
            Assert.All(logAtOpen, bytes => Assert.InRange(bytes, 0, limit)); // let in after the move
        }

        /// <summary>
        /// Who waits for a log move takes a place of those who wait for a room, in all stores: with the places taken by a line in another
        /// store, a request's new read during a hold is refused at once instead of holding one more thread.
        /// </summary>
        [Fact]
        public void WaitingForALogMove_SharesThePlacesOfThoseWaitingForARoom()
        {
            StoreRoom.LogMoveHoldMs = 3_000;
            StoreRoom.RequestWaitMs = 30_000;
            StoreRoom.MostOfRequests = StoreRoom.MostOfRequestsInAll = 1;
            StoreRoom.MostWaiting = 2;
            StoreRoom.CalmForTests();
            var failed = new List<Exception>();
            using var goOn = new ManualResetEventSlim();
            var (lineStore, _, lineRoom, _) = Fresh();
            using var opened = new ManualResetEventSlim();
            var threads = new List<Thread> { OpenRead(lineStore, "10.0.1.0/24", opened, goOn, failed) };
            Assert.True(opened.Wait(30_000));
            threads.AddRange(Enumerable.Range(0, 2).Select(i => OpenRead(lineStore, $"10.0.{2 + i}.0/24", null, goOn, failed)));
            var waited = Stopwatch.StartNew();
            while (lineRoom.NowForTests.Waiting < 2 && waited.ElapsedMilliseconds < 30_000) Thread.Sleep(1);
            Assert.Equal(2, lineRoom.NowForTests.Waiting);

            var (store, rows, room, limit) = Fresh();
            using var openHere = new ManualResetEventSlim();
            threads.Add(OpenRead(store, "10.0.4.0/24", openHere, goOn, failed));
            Assert.True(openHere.Wait(30_000));
            var block = Task.Run(() =>
            {
                using var work = StoreRoom.ForABlock();
                while (room.LogForTests.Held == 0) WriteLarge(rows);
            });
            while (!room.LogForTests.Holds && !block.IsCompleted) Thread.Sleep(1);
            Assert.True(room.LogForTests.Holds);
            var asked = Stopwatch.StartNew();
            LiteException? refused;
            using (StoreRoom.ForARequest("10.0.9.0/24")) refused = Assert.ThrowsAny<LiteException>(() => rows.Count());
            Assert.True(StateData.IsStoreFull(refused));
            Assert.InRange(asked.ElapsedMilliseconds, 0, 1_000);
            Assert.True(room.LogForTests.Holds);

            goOn.Set();
            Assert.True(block.Wait(30_000));
            foreach (var thread in threads) Assert.True(thread.Join(30_000));
            Assert.Empty(failed);
        }
    }
}
