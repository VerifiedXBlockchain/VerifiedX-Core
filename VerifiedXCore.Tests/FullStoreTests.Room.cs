using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The room in a store (StoreRoom): requests leave some of it to blocks, whatever route they come by, and a block's work waits for a
    /// store that is full for a moment.
    /// </summary>
    public partial class FullStoreTests
    {
        private static StoreRoom RoomIn(LiteDatabase store) =>
            Assert.IsType<StoreRoom>(typeof(LiteDatabase).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store));

        private readonly List<LiteDatabase> _fresh = new();
        private readonly List<Task> _full = new();

        /// <summary>Waits until every store <see cref="FullFor"/> filled has all its room again: a test's own look-ups do not wait for it.</summary>
        private void RoomAgain() => Task.WaitAll(_full.ToArray());

        /// <summary>A store closes once no query of it is open: those of <see cref="FullFor"/> are waited for first.</summary>
        private void CloseStores()
        {
            RoomAgain();
            _fresh.ForEach(s => s.Dispose());
        }

        /// <summary>A store with nothing else in it, closed after the test.</summary>
        private (LiteDatabase Store, ILiteCollection<BsonDocument> Rows, StoreRoom Room) Fresh()
        {
            var room = new StoreRoom(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings { DataStream = new System.IO.MemoryStream() }));
            var store = new LiteDatabase(room);
            _fresh.Add(store);
            var rows = store.GetCollection("rows");
            rows.InsertBulk(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i }));
            return (store, rows, room);
        }

        /// <summary>A store that is full from now on, for so long.</summary>
        private void FullFor(LiteDatabase store, int ms)
        {
            var full = new Full(store);
            _full.Add(Task.Run(async () => { await Task.Delay(ms); full.Dispose(); }));
        }

        /// <summary>A query a request has open until it is disposed, on a thread of its own.</summary>
        private sealed class Asked : IDisposable
        {
            private readonly ManualResetEventSlim _end = new();
            private readonly TaskCompletionSource<Exception?> _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Thread _thread;

            public Asked(string caller, ILiteCollection<BsonDocument> rows, Action? before = null, Action? inside = null)
            {
                _thread = new Thread(() =>
                {
                    using var request = StoreRoom.ForARequest(caller);
                    before?.Invoke();
                    try
                    {
                        using var row = rows.FindAll().GetEnumerator();
                        row.MoveNext();
                        inside?.Invoke();
                        _open.SetResult(null);
                        _end.Wait();
                    }
                    catch (Exception ex) { _open.TrySetResult(ex); }
                }) { IsBackground = true };
                _thread.Start();
            }

            public bool Answered => _open.Task.IsCompleted;
            /// <summary>Whether its thread is held up by another's lock, or waits.</summary>
            public bool HeldUp => (_thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;
            /// <summary>What came of it: null when it is open, or what it was refused with.</summary>
            public Exception? Outcome(int ms = 20_000) => _open.Task.Wait(ms) ? _open.Task.Result : new TimeoutException("still waiting");
            public void Dispose() { _end.Set(); _thread.Join(); }
        }

        private static void Until(Func<bool> so, string what) => Assert.True(SpinWait.SpinUntil(so, 20_000), what);

        // ── Requests leave room ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// How large a document is decides only how long a query of it stays open. Here each stays open until the block was judged and
        /// taken, longer than the largest document a store can hold takes. The routes are not among those the door of contract reads knows.
        /// </summary>
        [Theory]
        [InlineData("/scapi/SCV1/GetSmartContractsState/" + Vault, false)]
        [InlineData("/scapi/SCV1/GetLastKnownLocators/" + Vault, false)]
        [InlineData("/valapi/Validator/GetSeatNotices", true)]
        [InlineData("/valapi/Validator/GetEvidence", true)]
        public async Task FourHundredRequestsAtOnce_OfAnyRoute_LeaveRoomForABlock(string path, bool validatorPort)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            Startup.APIEnabled = true;
            StoreRoom.RequestWaitMs = 60_000; // however long this machine takes for the rest
            VerifiedXCore.Utilities.RequestTurns.Places = 500; // (the validators' port lets so many no longer in at once)
            var block = MintBlock(21);
            var store = validatorPort ? DbContext.DB_BtcAttest : DbContext.DB_SmartContractStateTrei;
            var (room, own) = (RoomIn(store), store.GetCollectionNames().ToHashSet());
            using var host = validatorPort
                ? new TestServer(new WebHostBuilder().ConfigureServices(s => s.AddSingleton<IStartupFilter>(new FromHeader())).UseStartup<StartupP2PCaster>())
                : Api();
            using var release = new ManualResetEventSlim();
            StoreRoom.OpenForTests = collection => { if (own.Contains(collection)) release.Wait(60_000); };
            ThreadPool.GetMinThreads(out var workers, out var io);
            ThreadPool.SetMinThreads(450, io);
            try
            {
                var asked = Enumerable.Range(0, 400).Select(i => Task.Run(() => Ask(host, path, $"10.{i / 250 + 20}.{i % 250}.1"))).ToList();
                try
                {
                    Until(() => room.NowForTests is { Rooms: 83, Waiting: 317 }, $"{room.NowForTests}"); // each its first: see StoreRoom.Most
                    for (var i = 0; i < 50; i++)
                    {
                        Assert.NotNull(SmartContractStateTrei.GetSmartContractState(Vault));
                        ValidatorBond.AllRows();
                    }
                    Assert.True(await Judge(block, forTask: true));
                    Assert.True(await Judge(block, forTask: false));
                    Assert.InRange(room.NowForTests.Rooms, 83, 90);
                    Assert.True(StateTreiStatusService.IsSynced());
                }
                finally
                {
                    release.Set();
                    await Task.WhenAll(asked);
                }
                // Those that had room, or came to it beside the block, are answered; the others were told what a full store says.
                Assert.InRange(asked.Count(a => a.Result.Status == HttpStatusCode.OK), 83, 400);
                Assert.Equal((0, 0), room.NowForTests);
            }
            finally { ThreadPool.SetMinThreads(workers, io); }
        }

        /// <summary>
        /// Requests that wait for a room each come to it and are answered, as long as they may wait: the wait is a long one here. In the short
        /// one they have, those come to it whom the ones before leave in time; the rest is refused, as a full store refused three in four of these.
        /// </summary>
        [Fact]
        public async Task FourHundredRequestsThatMayWait_AreAllAnswered()
        {
            await Start();
            Startup.APIEnabled = true;
            StoreRoom.RequestWaitMs = 60_000; // however long this machine takes
            var uid = $"7e{1:x30}:1";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = new string('x', 1_100_000), MinterAddress = "xA", OwnerAddress = "xA" });
            using var api = Api();
            StoreRoom.OpenForTests = _ => Thread.Sleep(20);
            ThreadPool.GetMinThreads(out var workers, out var io);
            ThreadPool.SetMinThreads(450, io);
            try
            {
                var asked = await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(() => Ask(api, "/scapi/SCV1/GetLastKnownLocators/" + uid, $"10.{i % 3 + 20}.1.1"))));
                Assert.All(asked, a => Assert.Equal(HttpStatusCode.OK, a.Status));
                Assert.All(asked, a => Assert.Contains("Locators Found", a.Text));
            }
            finally { ThreadPool.SetMinThreads(workers, io); }
        }

        /// <summary>
        /// A request that waits for room may hold a lock this node needs, and the next one that gets it waits again. All together wait no
        /// longer than a moment, whatever the node does meanwhile, and are refused at once from then on, until there was room for a while.
        /// </summary>
        [Fact]
        public void WhoNeedsALock_IsNotHeldUp_ByRequestsThatWaitForRoomWithIt()
        {
            var (_, rows, _) = Fresh();
            StoreRoom.MostOfRequests = StoreRoom.MostOfRequestsInAll = 1;
            using var a = new Asked("a", rows);
            Assert.Null(a.Outcome());
            var needed = new object();
            var (refused, waited) = (0, 0);
            using var all = new Barrier(40);
            var holders = Enumerable.Range(0, 40).Select(i => new Thread(() =>
            {
                using var request = StoreRoom.ForARequest("h" + i);
                all.SignalAndWait();
                lock (needed)
                {
                    var took = Stopwatch.StartNew();
                    try { rows.Count(); } catch (LiteException) { refused++; }
                    if (took.ElapsedMilliseconds > 100) waited++;
                }
            }) { IsBackground = true }).ToList();
            holders.ForEach(h => h.Start());
            holders.ForEach(h => h.Join());
            Assert.Equal(40, refused);
            Assert.InRange(waited, 1, 20); // the first, and whom a busy machine held up (all 40, did each wait for itself)

            Thread.Sleep(1_100); // nobody without room meanwhile: they wait again
            var again = new Stopwatch();
            using var b = new Asked("b", rows, before: again.Start);
            Assert.True(StateData.IsStoreFull(b.Outcome()));
            Assert.True(again.ElapsedMilliseconds >= 150, $"{again.ElapsedMilliseconds} ms");
        }

        /// <summary>A validator signs, whoever asks for its health meanwhile, while other requests have all the room requests may take in the store its signing record is in.</summary>
        [Fact]
        public async Task AValidatorSigns_WhileRequestsTakeAllTheRoomTheyMay()
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            SigningRecord.UseMemoryForTests(false);
            StoreRoom.RequestWaitMs = 2_000; // long enough to be seen
            Hold(Signed(Record(0, 1, "GENESIS", Casters.Take(4), "Genesis"), Casters.Take(3)));
            CasterMembershipStore.GetCurrent();
            Assert.Null(SigningRecord.Refusal(Tip + 1)); // read once, as at the start of a node
            using var host = new TestServer(new WebHostBuilder().ConfigureServices(s => s.AddSingleton<IStartupFilter>(new FromHeader())).UseStartup<StartupP2PCaster>());
            using var release = new ManualResetEventSlim();
            StoreRoom.OpenForTests = c => { if (c == "rsrv_caster_membership") release.Wait(60_000); };
            ThreadPool.GetMinThreads(out var workers, out var io);
            ThreadPool.SetMinThreads(200, io);
            try
            {
                var room = RoomIn(DbContext.DB_Config);
                var asked = Enumerable.Range(0, 75).Select(_ => Task.Run(() => { using var request = StoreRoom.ForARequest("10.1.0.0/24"); CasterMembershipStore.GetSince(-1); })).ToList();
                try
                {
                    Until(() => room.NowForTests.Rooms == 75, $"{room.NowForTests}");
                    asked.AddRange(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Ask(host, "/valapi/Validator/Health", "10.1.0.1"))));
                    await Task.Delay(500);
                    var took = Stopwatch.StartNew();
                    Assert.Null(await Task.Run(() => SigningRecord.Refusal(Tip + 1)));
                    Assert.InRange(took.ElapsedMilliseconds, 0, 1_000); // (the first that asked for room with the lock would wait two seconds)
                }
                finally
                {
                    release.Set();
                    await Task.WhenAll(asked);
                }
            }
            finally
            {
                ThreadPool.SetMinThreads(workers, io);
                SigningRecord.UseMemoryForTests(true);
            }
        }

        /// <summary>A look-up inside another, and a write, find room when the requests' share is taken; a write never waits for it.</summary>
        [Fact]
        public void WhoHoldsRoomAlready_AndWhoWrites_FindRoomBeyondTheShare()
        {
            var (store, rows, room) = Fresh();
            (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll, StoreRoom.RequestWaitMs) = (2, 4, 60_000);
            using var go = new ManualResetEventSlim();
            using var a = new Asked("a", rows, inside: () => { go.Wait(); Assert.Equal(3, rows.Count()); });
            using var b = new Asked("b", rows);
            Until(() => room.NowForTests.Rooms == 2, "both open");
            using var waits = new Asked("b", rows);
            Until(() => room.NowForTests.Waiting == 1, "the second of one that has a room waits");
            go.Set();
            Assert.Null(a.Outcome());

            using (StoreRoom.ForARequest("d")) rows.Insert(new BsonDocument { ["_id"] = 10 });
            Assert.False(waits.Answered);
            using (new Full(store, 96)) Assert.NotNull(rows.FindById(10)); // (the node's own, beside the requests')
            (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll) = (2, 2);
            var took = Stopwatch.StartNew();
            using (StoreRoom.ForARequest("d")) Assert.True(StateData.IsStoreFull(Assert.ThrowsAny<LiteException>(() => rows.Insert(new BsonDocument { ["_id"] = 11 }))));
            Assert.InRange(took.ElapsedMilliseconds, 0, 1_000);
            Assert.Null(rows.FindById(11));

            b.Dispose();
            Assert.Null(waits.Outcome());
        }

        /// <summary>A transaction a request began has a room until it ends, and its look-ups and writes do not wait in it.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ARequestsTransaction_HoldsItsRoomUntilItEnds(bool commit)
        {
            var (store, rows, room) = Fresh();
            using (StoreRoom.ForARequest("a"))
            {
                Assert.True(store.BeginTrans());
                Assert.False(store.BeginTrans());
                rows.Insert(new BsonDocument { ["_id"] = 10 });
                StoreRoom.MostOfRequests = StoreRoom.MostOfRequestsInAll = 0; // what joins it needs no room of its own
                Assert.Equal(4, rows.Count());
                rows.Insert(new BsonDocument { ["_id"] = 11 });
                Assert.Equal(1, room.NowForTests.Rooms);
                Assert.True(commit ? store.Commit() : store.Rollback());
                Assert.Equal(0, room.NowForTests.Rooms);
                StoreRoom.MostOfRequests = StoreRoom.MostOfRequestsInAll = 1;
                Assert.Equal(commit ? 5 : 3, rows.Count());
            }
            Assert.Equal((0, 0), room.NowForTests);
        }

        /// <summary>
        /// A caller that holds no room finds one beyond the share, up to half way to what writes and inner look-ups may take, whatever another
        /// has taken; its next one does not, and many callers leave the rest.
        /// </summary>
        [Fact]
        public void WhoHoldsNoRoom_FindsOneBeyondTheShare_AndOnlyOne()
        {
            var (_, rows, room) = Fresh();
            (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll, StoreRoom.RequestWaitMs) = (2, 6, 0);
            var many = new[] { "many", "many", "many", "a", "a", "b", "c" }.Select(caller =>
            {
                var asked = new Asked(caller, rows);
                return (asked, refused: asked.Outcome() != null);
            }).ToList();
            Assert.Equal(new[] { false, false, true, false, true, false, true }, many.Select(m => m.refused));
            Assert.Equal((4, 0), room.NowForTests);
            using (StoreRoom.ForARequest("d")) rows.Insert(new BsonDocument { ["_id"] = 10 });
            many.ForEach(m => m.asked.Dispose());
            Assert.Equal((0, 0), room.NowForTests);
        }

        /// <summary>One caller with many requests keeps no other's waiting behind them, and does not fill the line.</summary>
        [Fact]
        public void TheCallerWithTheFewestRooms_IsNext_AndNoneFillsTheLine()
        {
            var (store, rows, room) = Fresh();
            (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll, StoreRoom.MostWaiting, StoreRoom.RequestWaitMs) = (3, 3, 8, 60_000);
            var many = Enumerable.Range(0, 3).Select(_ => new Asked("many", rows)).ToList();
            many.ForEach(m => Assert.Null(m.Outcome()));
            for (var i = 1; i <= 4; i++)
            {
                many.Add(new Asked("many", rows));
                Until(() => room.NowForTests.Waiting == i, $"{i} wait");
            }
            using var tooMany = new Asked("many", rows);
            Assert.True(StateData.IsStoreFull(tooMany.Outcome()));
            using var other = new Asked("other", rows);
            Until(() => room.NowForTests.Waiting == 5, "another's finds a place in the line");

            many[0].Dispose();
            Assert.Null(other.Outcome());
            Assert.Equal(4, room.NowForTests.Waiting);
            many.ForEach(m => m.Dispose());
        }

        /// <summary>The places in the line are those of all stores together, also for requests that ask different stores at the same moment.</summary>
        [Fact]
        public void TheLineHasOneLimit_ForAllStores()
        {
            var stores = Enumerable.Range(0, 6).Select(_ => Fresh()).ToList();
            (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll, StoreRoom.MostWaiting, StoreRoom.RequestWaitMs) = (0, 0, 2, 60_000);
            var asked = new List<Asked>();
            int Waiting() => stores.Sum(s => s.Room.NowForTests.Waiting);
            try
            {
                lock (typeof(StoreRoom).GetField("Crowd", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!)
                {
                    asked.AddRange(stores.Select((s, i) => new Asked("caller " + i, s.Rows)));
                    Until(() => asked.All(a => a.HeldUp), "each asks its store"); // and goes on with the others, in the midst of asking
                    Thread.Sleep(200);
                }
                Until(() => asked.Count(a => a.Answered) + Waiting() == 6, "each was refused or waits");
                Assert.Equal(2, Waiting());
            }
            finally
            {
                StoreRoom.RequestWaitMs = 0;
                asked.ForEach(a => { a.Outcome(); a.Dispose(); });
            }
            Assert.All(asked, a => Assert.True(StateData.IsStoreFull(a.Outcome())));
            Assert.Equal(0, Waiting());
        }

        [Fact]
        public void ARequestWaitsNoLongerThanItMay_AndIsToldWhatAFullStoreSays()
        {
            var (store, rows, room) = Fresh();
            (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll, StoreRoom.RequestWaitMs) = (1, 1, 300);
            using var a = new Asked("a", rows);
            Assert.Null(a.Outcome());
            var took = Stopwatch.StartNew();
            using var b = new Asked("b", rows);
            Assert.True(StateData.IsStoreFull(b.Outcome()));
            Assert.InRange(took.ElapsedMilliseconds, 250, 5_000);
            Assert.Equal((1, 0), room.NowForTests);
        }

        /// <summary>Whatever becomes of a request's query, its room is free afterwards.</summary>
        [Fact]
        public void ARoomIsGivenBack_HoweverTheQueryEnds()
        {
            var (store, rows, room) = Fresh();
            using (StoreRoom.ForARequest("a"))
            {
                Assert.Equal(3, rows.FindAll().ToList().Count);
                Assert.NotNull(rows.FindAll().First()); // left after the first
                Assert.Empty(store.GetCollection("none").FindAll());
                Assert.ThrowsAny<Exception>(() => rows.Insert(new BsonDocument { ["_id"] = 1 })); // a key that is there
                Assert.ThrowsAny<Exception>(() => rows.Insert(Enumerable.Range(20, 3).Select(i => i == 22 ? throw new InvalidOperationException() : new BsonDocument { ["_id"] = i })));
                Assert.Equal((0, 0), room.NowForTests);
            }
            var endless = new StoreRoom(DispatchProxy.Create<LiteDB.Engine.ILiteEngine, Endless>());
            Left(endless);
            Until(() => { GC.Collect(); GC.WaitForPendingFinalizers(); return endless.NowForTests.Rooms == 0; }, "one nobody ended is given back too");

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static void Left(StoreRoom store)
            {
                using var request = StoreRoom.ForARequest("a");
                Assert.True(store.Query("rows", new Query()).Read());
                Assert.Equal(1, store.NowForTests.Rooms);
            }
        }

        /// <summary>A store whose queries have no last row, and hold nothing of LiteDB's.</summary>
        public class Endless : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? method, object?[]? args) =>
                method!.ReturnType == typeof(IBsonDataReader) ? Create<IBsonDataReader, Endless>() : method.ReturnType == typeof(bool) ? true : null;
        }

        /// <summary>Work a request began and left running is the node's own once the request ended; so is what a block's work left.</summary>
        [Fact]
        public async Task WorkThatOutlivesWhatBeganIt_IsTheNodesOwn()
        {
            var (store, rows, room) = Fresh();
            StoreRoom.MostOfRequests = StoreRoom.MostOfRequestsInAll = 0;
            using var ended = new ManualResetEventSlim();
            Task<int> left;
            using (StoreRoom.ForARequest("a"))
            {
                Assert.ThrowsAny<LiteException>(() => rows.Insert(new BsonDocument { ["_id"] = 10 }));
                left = Task.Run(() => { ended.Wait(); return rows.Count(); });
                Task<int> ofItsBlock;
                using var judged = new ManualResetEventSlim();
                using (StoreRoom.ForABlock())
                {
                    Assert.Equal(3, rows.Count()); // a block a request brought is judged as any other
                    ofItsBlock = Task.Run(() => { judged.Wait(); return rows.Count(); });
                }
                judged.Set();
                Assert.Equal(3, await ofItsBlock); // and what it left running is not the request's, which goes on
                Assert.ThrowsAny<LiteException>(() => rows.Count());
            }
            ended.Set();
            Assert.Equal(3, await left);

            ended.Reset();
            Task<Exception?> after;
            using (StoreRoom.ForABlock()) after = Task.Run(() => { ended.Wait(); return Xunit.Record.Exception(() => rows.Count()); });
            using (new Full(store))
            {
                StoreRoom.PatienceMs = 20_000;
                ended.Set();
                Assert.True(StateData.IsStoreFull(await after.WaitAsync(TimeSpan.FromSeconds(5)))); // at once
            }
        }

        // ── A block's work waits ─────────────────────────────────────────────────────────────────

        /// <summary>A step of a block's apply that finds no room for a moment is done once there is some, once, and marks nothing.</summary>
        [Theory]
        [InlineData("read")]
        [InlineData("caught")]
        [InlineData("write")]
        [InlineData("write of many")]
        public async Task AStoreFullForAMoment_DelaysAnApply_AndMarksNothing(string how)
        {
            await Start();
            StoreRoom.PatienceMs = 20_000;
            StateData.BlockStartFailedAtHeight = -1;
            var (took, steps, given) = (new Stopwatch(), 0, 0);
            SmartContractStateTrei Row(int i) { given++; return new() { SmartContractUID = $"written:{i}", ContractData = "x", MinterAddress = "xA", OwnerAddress = "xA" }; }
            StateData.TxApplyForTests = _ =>
            {
                steps++;
                took.Start();
                FullFor(DbContext.DB_SmartContractStateTrei, 400);
                if (how == "read") Assert.NotNull(SmartContractStateTrei.GetSmartContractState(Vault));
                else if (how == "caught") { try { SmartContractStateTrei.GetSmartContractState(Vault); } catch (Exception) { } }
                else if (how == "write") SmartContractStateTrei.GetSCST().InsertSafe(Row(1));
                else SmartContractStateTrei.GetSCST().InsertBulkSafe(Enumerable.Range(1, 5).Select(Row));
                took.Stop();
            };

            Assert.True(await StateData.UpdateTreis(new VfxBlock { Height = 7, StateRoot = "sr", Transactions = new List<VerifiedXCore.Models.Transaction> { new() { Hash = "t", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } }));

            Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
            Assert.True(took.ElapsedMilliseconds >= 300, $"{took.ElapsedMilliseconds} ms");
            Assert.Equal((1, how == "write" ? 1 : how == "write of many" ? 5 : 0), (steps, given));
            RoomAgain();
            Assert.Equal(given, SmartContractStateTrei.GetSCST().FindAll().Count(s => s.SmartContractUID.StartsWith("written:")));
        }

        /// <summary>A block judged and taken over a store that is full for a moment, in each: the state stays good, and the block is taken.</summary>
        [Theory]
        [InlineData(400, true)]
        [InlineData(3_000, false)]
        public async Task ABlockTakenOverAFullStore_LeavesTheStateGood_UnlessItStaysFull(int fullMs, bool good)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            StoreRoom.PatienceMs = good ? 20_000 : 300;
            var block = MintBlock(22);
            StateData.TxApplyForTests = _ => { StateData.TxApplyForTests = null; FullFor(DbContext.DB_SmartContractStateTrei, fullMs); };
            Assert.True(await Judge(block, forTask: false));
            Assert.Equal(block.Hash, Globals.LastBlock.Hash);
            Assert.Equal(good, StateTreiStatusService.IsSynced());
            RoomAgain();
            Assert.Equal(good, SmartContractStateTrei.GetSmartContractState($"9e{22:x30}:1") != null);
        }

        /// <summary>
        /// All that is done with a block waits for a store that is full for a moment, from its first look-up on: each entry point on its own
        /// (a restore and a rebuild: SnapshotRestoreFailureTests).
        /// </summary>
        [Theory]
        [InlineData("judged")]
        [InlineData("judged for a round")]
        [InlineData("settled")]
        [InlineData("taken back")]
        public async Task WhateverIsDoneWithABlock_WaitsForAStoreThatIsFullForAMoment(string done)
        {
            await Start();
            StoreRoom.PatienceMs = 20_000;
            if (done.StartsWith("judged"))
            {
                var block = MintBlock(23);
                FullFor(DbContext.DB_SmartContractStateTrei, 400);
                Assert.True(await Judge(block, forTask: done != "judged"));
            }
            else if (done == "settled")
            {
                var row = new ReserveTransactions
                {
                    Id = Guid.NewGuid(), Hash = "rtx", FromAddress = "xRBXa", ToAddress = "xB", Amount = 1M, TransactionType = TransactionType.TX, ConfirmTimestamp = 1, Timestamp = 1,
                    Height = Tip, Signature = "", ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                };
                ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(row);
                FullFor(DbContext.DB_Reserve, 400);
                await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { row }, Globals.LastBlock);
                RoomAgain();
                Assert.NotEqual(ReserveTransactionStatus.Pending, ReserveTransactions.GetReserveTransactionsDb()!.FindById(row.Id)!.ReserveTransactionStatus);
            }
            else
            {
                // Start applies the state and sets the tip in memory. Rollback reloads that block from the store.
                var parent = Globals.LastBlock;
                BlockchainData.GetBlocks().InsertSafe(parent);
                Assert.Equal(parent.Hash, BlockchainData.GetBlockByHeight(parent.Height)?.Hash);
                Assert.True(await Judge(Relayed(NextBlock(null, null)), forTask: false));
                var tip = Globals.LastBlock.Height;
                Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
                FullFor(DbContext.DB, 400);
                try
                {
                    Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
                    RoomAgain();
                    Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
                    Assert.Null(BlockchainData.GetBlockByHeight(tip));
                    Assert.Equal(parent.Height, Globals.LastBlock.Height);
                    Assert.Equal(parent.Hash, Globals.LastBlock.Hash);
                }
                finally { SnapshotRestoreUtility.ClearStateDestroyed(); }
            }
        }

        /// <summary>
        /// A block a peer brings is the block's work from its arrival: with no room left for requests in any store it is taken as ever, on each
        /// way in, nothing looked up for it is refused, and the peer is not banned for a header this node could not check.
        /// </summary>
        [Theory]
        [InlineData("the peers' hub")]
        [InlineData("the validators' hub")]
        [InlineData("the casters' hub")]
        [InlineData("the casters' hub, by what the casters signed")]
        [InlineData("pushed to a caster")]
        public async Task ABlockAPeerBrings_IsTaken_WhenRequestsHaveNoRoom(string way)
        {
            const string ip = "198.51.100.7";
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            var (banned, validators, largest) = (Globals.BannedIPs, Globals.NetworkValidators.ToArray(), Globals.MaxBlockSizeBytes);
            Globals.MaxBlockSizeBytes = 10_485_760; // (other tests leave it at 0)
            Globals.BannedIPs ??= new();
            if (BlockchainData.GetBlockByHeight(Tip) == null) BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock); // a hub looks it up
            var block = Relayed(NextBlock(null, null));
            block.Size = BlockStaging.LocalSize(block);
            if (way == "the validators' hub") Globals.NetworkValidators[Producer.Address] = new NetworkValidator { Address = Producer.Address, IPAddress = ip };
            if (way == "pushed to a caster") Globals.BlockCasters = new() { new Peers { PeerIP = ip, ValidatorAddress = Producer.Address } };
            if (way.EndsWith("signed"))
            {
                Hold(Signed(Record(0, 1, "GENESIS", Casters.Take(4), "Genesis"), Casters.Take(3)));
                Certify(block, Casters.Take(3));
                foreach (var a in block.ConsensusCertificate!.Attestations) ConsensusAttestationStore.TryAdd(block.Height, a.CasterAddress, block.Hash, a, out _);
                Globals.IsBlockCaster = true;
            }
            var refused = new ConcurrentQueue<string>();
            void Note(object? _, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e) { if (e.Exception is StoreRoom.NoRoom) refused.Enqueue(Environment.StackTrace); }
            StoreRoom.MostOfRequests = StoreRoom.MostOfRequestsInAll = 0;
            AppDomain.CurrentDomain.FirstChanceException += Note;
            try
            {
                using (StoreRoom.ForARequest(ip))
                    await Task.Run(async () =>
                    {
                        if (way == "the peers' hub") await new P2PServer { Context = Caller(ip), Clients = Nobody() }.ReceiveBlock(block);
                        else if (way == "the validators' hub") await new P2PValidatorServer { Context = Caller(ip), Clients = Nobody() }.ReceiveBlockVal(block);
                        else if (way.StartsWith("the casters' hub")) await new P2PBlockcasterServer { Context = Caller(ip), Clients = Nobody() }.ReceiveBlockVal(block);
                        else
                        {
                            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
                            http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                            await new VerifiedXCore.Controllers.ValidatorController { ControllerContext = new() { HttpContext = http } }.ReceiveCatchUpBlock(block);
                        }
                    });
                Assert.Empty(refused);
                Assert.Equal(block.Hash, Globals.LastBlock.Hash);
                Assert.True(StateTreiStatusService.IsSynced());
                Assert.False(Globals.BannedIPs.ContainsKey(ip));
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= Note;
                (Globals.BannedIPs, Globals.MaxBlockSizeBytes) = (banned, largest);
                Globals.NetworkValidators.Clear();
                foreach (var (address, validator) in validators) Globals.NetworkValidators[address] = validator;
            }
        }

        private static HubCallerContext Caller(string ip)
        {
            var (context, features, connection) = (new Mock<HubCallerContext>(), new Microsoft.AspNetCore.Http.Features.FeatureCollection(), new Mock<Microsoft.AspNetCore.Http.Features.IHttpConnectionFeature>());
            connection.Setup(c => c.RemoteIpAddress).Returns(IPAddress.Parse(ip));
            features.Set(connection.Object);
            context.Setup(c => c.Features).Returns(features);
            context.Setup(c => c.ConnectionId).Returns(Guid.NewGuid().ToString());
            return context.Object;
        }

        private static IHubCallerClients Nobody()
        {
            var (clients, proxy) = (new Mock<IHubCallerClients>(), new Mock<IClientProxy>());
            proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            clients.Setup(c => c.All).Returns(proxy.Object);
            return clients.Object;
        }

        /// <summary>A store that stays full is waited for once, not again by each step, and is asked as before once it has room.</summary>
        [Fact]
        public void AStoreThatStaysFull_IsWaitedForOnce()
        {
            var (store, rows, _) = Fresh();
            StoreRoom.PatienceMs = 400;
            using (StoreRoom.ForABlock())
            {
                var took = Stopwatch.StartNew();
                using (new Full(store))
                    for (var i = 0; i < 20; i++) Assert.True(StateData.IsStoreFull(Assert.ThrowsAny<LiteException>(() => rows.Count())));
                Assert.InRange(took.ElapsedMilliseconds, 350, 2_500);
                Assert.Equal(3, rows.Count());
                FullFor(store, 100);
                Assert.Equal(3, rows.Count()); // and is waited for again when it next is full
            }
        }

        /// <summary>A look-up inside a transaction takes no room: that it is answered does not say the store has any, and nothing is waited for once more.</summary>
        [Fact]
        public void ALookUpInsideATransaction_SaysNothingOfTheRoomThereIs()
        {
            var (store, rows, _) = Fresh();
            StoreRoom.PatienceMs = 400;
            new Full(store, 1).Dispose(); // (its rows are there before the transaction)
            using (StoreRoom.ForARequest("a")) Assert.True(store.BeginTrans());
            using var full = new Full(store, 99);
            var took = Stopwatch.StartNew();
            for (var i = 0; i < 10; i++)
            {
                Assert.True(StateData.IsStoreFull(Task.Run(() => { using (StoreRoom.ForABlock()) return Xunit.Record.Exception(() => rows.Count()); }).Result));
                using (StoreRoom.ForARequest("a")) Assert.Equal(3, rows.Count());
            }
            Assert.InRange(took.ElapsedMilliseconds, 350, 2_500); // (4 seconds, did each wait)
            store.Rollback();
        }

        /// <summary>A refusal a block's work waited out is no fault of this node to those who watch for them; one it gave up on is, whoever caught it.</summary>
        [Fact]
        public void OnlyARefusalThatStood_IsNoted()
        {
            var (store, rows, _) = Fresh();
            using var work = StoreRoom.ForABlock();
            using (var watch = NodeStateFaultException.Watching())
            {
                StoreRoom.PatienceMs = 20_000;
                FullFor(store, 100);
                Assert.Equal(3, rows.Count());
                Assert.False(watch.StoreWasFull);
                Assert.Null(watch.Seen);
            }
            var (other, _, _) = Fresh();
            using (var watch = NodeStateFaultException.Watching())
            {
                StoreRoom.PatienceMs = 50;
                using (new Full(store))
                    // read while a write to another store takes its rows from it
                    Assert.ThrowsAny<LiteException>(() => other.GetCollection("copy").InsertBulk(rows.FindAll()));
                Assert.True(watch.StoreWasFull);
            }
        }

        /// <summary>While a block's work waits for room no request is given any: what gets free is the block's.</summary>
        [Fact]
        public void WhileABlockWaits_NoRequestTakesTheRoomThatGetsFree()
        {
            var (store, rows, room) = Fresh();
            StoreRoom.PatienceMs = 20_000;
            using var full = new Full(store);
            var counted = Task.Run(() => { using (StoreRoom.ForABlock()) return rows.Count(); });
            Thread.Sleep(300);
            using (StoreRoom.ForARequest("a")) Assert.IsType<StoreRoom.NoRoom>(Assert.ThrowsAny<LiteException>(() => rows.Count()));
            Assert.False(counted.IsCompleted);
            full.Dispose();
            Assert.Equal(3, counted.Result);
            using (StoreRoom.ForARequest("a")) Assert.Equal(3, rows.Count());
        }

        // ── Every store and every host ───────────────────────────────────────────────────────────

        /// <summary>Each of the node's stores is opened with its room shared out. One opened another way fails here.</summary>
        [Fact]
        public void EveryStoreOfTheNode_IsShared()
        {
            var stores = typeof(DbContext).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Where(p => p.PropertyType == typeof(LiteDatabase)).ToList();
            Assert.True(stores.Count >= 28);
            Assert.All(stores, s => Assert.Equal(1, RoomIn((LiteDatabase)s.GetValue(null)!).NowForTests.Rooms + 1));
        }

        /// <summary>Each host that answers others says so before anything else in it runs. A new one that does not fails here.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryHost_MarksWhatItsCallersAsk()
        {
            var hosts = typeof(Globals).Assembly.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                .Where(m => m.Name == "Configure" && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(IApplicationBuilder)).ToList();
            Assert.True(hosts.Count >= 7);
            Assert.All(hosts, h => Assert.Equal(nameof(StoreRoom.UseStoreRoom), ContractReadingRoutesTests.Calls(h).First().Name));
        }

        /// <summary>What a peer asks over a hub is a request's too: here of the P2P host as the node builds it, without its background work.</summary>
        [Fact]
        public async Task WhatAHubIsAsked_IsARequests()
        {
            await Start();
            Globals.BannedIPs ??= new(); // (read as the node starts)
            var asked = new ConcurrentQueue<string>();
            StoreRoom.OpenForTests = asked.Enqueue;
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = new WebHostBuilder().UseKestrel(o => o.ListenLocalhost(port)).UseStartup<StartupP2P>().ConfigureTestServices(s =>
            {
                foreach (var background in s.Where(d => d.ServiceType == typeof(IHostedService)).ToList()) s.Remove(background);
            }).Build();
            await host.StartAsync();
            await using (var peer = new HubConnectionBuilder().WithUrl($"http://127.0.0.1:{port}/blockchain", o =>
            {
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
            }).Build())
            {
                await peer.StartAsync();
                await peer.InvokeAsync<VfxBlock?>("SendBlock", Tip - 1);
            }
            Assert.Contains(DbContext.RSRV_BLOCKS, asked);
            await host.StopAsync();
        }
    }
}
