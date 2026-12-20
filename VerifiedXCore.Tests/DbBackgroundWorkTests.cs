using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Background work that reads the stores is held against their close (DbBackgroundWork): CloseDB lets no new unit in and
    /// waits for the units inside, for a bounded time, and lets units in again once the stores are disposed.
    /// </summary>
    [Collection("DbContextSequential")]
    public class DbBackgroundWorkTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly TimeSpan _priorWait = DbBackgroundWork.CloseWait;

        public DbBackgroundWorkTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"dbbackground_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            DbBackgroundWork.CloseWait = _priorWait;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public void A_unit_inside_holds_the_close_until_it_leaves_and_none_enters_while_the_close_is_under_way()
        {
            Assert.True(DbBackgroundWork.TryEnter());
            var close = System.Threading.Tasks.Task.Run(DbContext.CloseDB);
            Assert.False(close.Wait(TimeSpan.FromMilliseconds(300)));
            Assert.False(DbBackgroundWork.TryEnter());                 // closing: no new unit
            Assert.False(DbBackgroundWork.Run(() => throw new InvalidOperationException("must not run")));
            DbBackgroundWork.Leave();
            Assert.True(close.Wait(TimeSpan.FromSeconds(30)));
            Assert.False(DbBackgroundWork.CloseRequested);             // the close is over: units enter again

            DbContext.Initialize();
            var ran = false;
            Assert.True(DbBackgroundWork.Run(() => ran = true));
            Assert.True(ran);
            Assert.Equal(0, DbBackgroundWork.InsideForTests);
        }

        /// <summary>
        /// A membership pull asks its peers outside the gate, so a close does not wait on the network; what it then reads
        /// and adopts is inside it.
        /// </summary>
        [Fact]
        public async System.Threading.Tasks.Task A_membership_pull_does_not_hold_the_close_while_it_asks_peers()
        {
            var priorFetch = VerifiedXCore.Services.CasterDiscoveryService.FetchMembershipResponse;
            var priorHeads = VerifiedXCore.Services.CasterDiscoveryService.LastObservedPeerHeads;
            using var asked = new System.Threading.ManualResetEventSlim(false);
            using var answer = new System.Threading.ManualResetEventSlim(false);
            VerifiedXCore.Services.CasterDiscoveryService.FetchMembershipResponse = async (ip, since) =>
            {
                asked.Set();
                await System.Threading.Tasks.Task.Run(() => answer.Wait(TimeSpan.FromSeconds(30)));
                return new MembershipRecordResponse { HeadSeq = 7, Records = new() };
            };
            try
            {
                VerifiedXCore.Services.CasterDiscoveryService.SetObservedPeerHeadsForTests();
                var pull = System.Threading.Tasks.Task.Run(() => VerifiedXCore.Services.CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { "10.0.0.1" }, observeHeads: true));
                Assert.True(asked.Wait(TimeSpan.FromSeconds(30)));
                var close = System.Threading.Tasks.Task.Run(DbContext.CloseDB);
                Assert.True(close.Wait(TimeSpan.FromSeconds(10)));                     // not held by the peer's answer
                DbContext.Initialize();                                                  // open again before it answers
                answer.Set();
                await pull;
                Assert.Equal(new long[] { 7 }, VerifiedXCore.Services.CasterDiscoveryService.LastObservedPeerHeads.ToArray());   // taken in
                Assert.Equal(0, DbBackgroundWork.InsideForTests);
            }
            finally
            {
                answer.Set();
                VerifiedXCore.Services.CasterDiscoveryService.FetchMembershipResponse = priorFetch;
                VerifiedXCore.Services.CasterDiscoveryService.SetObservedPeerHeadsForTests(priorHeads.ToArray());
            }
        }

        private sealed class Row { public int Id { get; set; } }

        /// <summary>
        /// An asynchronous safe write runs after an await its caller may not be waiting on: closing the stores waits for the
        /// write under way, which lands before they close.
        /// </summary>
        [Fact]
        public async System.Threading.Tasks.Task An_async_safe_write_under_way_holds_the_close_and_lands()
        {
            using var inside = new System.Threading.ManualResetEventSlim(false);
            using var hold = new System.Threading.ManualResetEventSlim(false);
            var col = DbContext.DB_Settings.GetCollection<Row>("bgw_rows");
            var write = System.Threading.Tasks.Task.Run(() => VerifiedXCore.Extensions.DbExtensions.CommandAsync(col, () =>
            {
                inside.Set();
                hold.Wait(TimeSpan.FromSeconds(30));
                col.Insert(new Row { Id = 1 });
            }));
            try
            {
                Assert.True(inside.Wait(TimeSpan.FromSeconds(30)));
                var close = System.Threading.Tasks.Task.Run(DbContext.CloseDB);
                await System.Threading.Tasks.Task.WhenAny(close, System.Threading.Tasks.Task.Delay(500));
                Assert.False(close.IsCompleted);                        // the close waits for the write
                hold.Set();
                await write;
                Assert.True(close.Wait(TimeSpan.FromSeconds(30)));
            }
            finally { hold.Set(); }

            DbContext.Initialize();
            Assert.NotNull(DbContext.DB_Settings.GetCollection<Row>("bgw_rows").FindById(1));   // it landed
            Assert.Equal(0, DbBackgroundWork.InsideForTests);
        }

        [Fact]
        public void A_unit_that_never_leaves_holds_the_close_only_for_the_wait()
        {
            DbBackgroundWork.CloseWait = TimeSpan.FromMilliseconds(200);
            Assert.True(DbBackgroundWork.TryEnter());
            try
            {
                var close = System.Threading.Tasks.Task.Run(DbContext.CloseDB);
                Assert.True(close.Wait(TimeSpan.FromSeconds(30)));      // closed anyway after the wait
            }
            finally { DbBackgroundWork.Leave(); }
            DbContext.Initialize();
            Assert.Equal(0, DbBackgroundWork.InsideForTests);
        }
    }
}
