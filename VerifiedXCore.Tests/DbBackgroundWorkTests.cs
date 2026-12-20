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
    /// waits for the units inside, for a bounded time; Initialize lets units in again.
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
        public void A_unit_inside_holds_the_close_until_it_leaves_and_none_enters_until_the_stores_reopen()
        {
            Assert.True(DbBackgroundWork.TryEnter());
            var close = System.Threading.Tasks.Task.Run(DbContext.CloseDB);
            Assert.False(close.Wait(TimeSpan.FromMilliseconds(300)));
            Assert.False(DbBackgroundWork.TryEnter());                 // closing: no new unit
            DbBackgroundWork.Leave();
            Assert.True(close.Wait(TimeSpan.FromSeconds(30)));
            Assert.False(DbBackgroundWork.Run(() => throw new InvalidOperationException("must not run")));   // closed

            DbContext.Initialize();
            var ran = false;
            Assert.True(DbBackgroundWork.Run(() => ran = true));
            Assert.True(ran);
            Assert.Equal(0, DbBackgroundWork.InsideForTests);
        }

        /// <summary>
        /// A membership pull asks its peers outside the gate, so a close does not wait on the network; what it then reads
        /// and adopts is inside it, so nothing is adopted onto closed stores.
        /// </summary>
        [Fact]
        public async System.Threading.Tasks.Task A_membership_pull_does_not_hold_the_close_while_it_asks_peers_and_adopts_nothing_after()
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
                answer.Set();
                Assert.Null(await pull);
                Assert.Empty(VerifiedXCore.Services.CasterDiscoveryService.LastObservedPeerHeads);   // nothing taken in
                Assert.Equal(0, DbBackgroundWork.InsideForTests);

                DbContext.Initialize();                                                  // open: the same pull takes it in
                answer.Set();
                await VerifiedXCore.Services.CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { "10.0.0.1" }, observeHeads: true);
                Assert.Equal(new long[] { 7 }, VerifiedXCore.Services.CasterDiscoveryService.LastObservedPeerHeads.ToArray());
            }
            finally
            {
                answer.Set();
                VerifiedXCore.Services.CasterDiscoveryService.FetchMembershipResponse = priorFetch;
                VerifiedXCore.Services.CasterDiscoveryService.SetObservedPeerHeadsForTests(priorHeads.ToArray());
            }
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
