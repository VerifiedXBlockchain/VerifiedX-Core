using System;
using System.IO;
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
