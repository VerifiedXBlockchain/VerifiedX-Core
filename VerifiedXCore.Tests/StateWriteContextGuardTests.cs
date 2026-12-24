using System;
using System.IO;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A write of the state made with no block height set is reported (counted, logged, and seen by a test), and still stamped
    /// as before; a write made with one set, or inside WritingAt, is not, and neither is a read of the height (a vault's
    /// figures read outside any block). The error log goes to a folder of the test's own.
    /// </summary>
    public class StateWriteContextGuardTests : IDisposable
    {
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"stamp_guard_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private int _seen;

        public StateWriteContextGuardTests()
        {
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            StateWriteContext.UnstampedWriteForTests = () => _seen++;
            StateWriteContext.Clear();
        }

        public void Dispose()
        {
            StateWriteContext.UnstampedWriteForTests = null;
            StateWriteContext.Clear();
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public void AWriteWithNoHeightSet_IsReported_AndOneWithAHeightIsNot()
        {
            Globals.LastBlock = new Block { Height = 41 };
            var before = StateWriteContext.UnstampedWrites;
            Assert.Equal(42, StateWriteContext.WriteHeight);                               // the block after this node's last, as before
            Assert.Equal(before + 1, StateWriteContext.UnstampedWrites);
            Assert.Equal(1, _seen);

            using (StateWriteContext.WritingAt(7)) Assert.Equal(7, StateWriteContext.WriteHeight);
            StateWriteContext.SetHeight(9);
            Assert.Equal(9, StateWriteContext.WriteHeight);
            StateWriteContext.Clear();
            Assert.Equal(before + 1, StateWriteContext.UnstampedWrites);
            Assert.Equal(1, _seen);
        }

        [Fact]
        public void AReadOfTheHeight_WithNoneSet_IsNotReported()
        {
            Globals.LastBlock = new Block { Height = 41 };
            var before = StateWriteContext.UnstampedWrites;
            Assert.Equal(42, StateWriteContext.StampHeight);
            Assert.Equal(42, StateWriteContext.StatusHeight);
            Assert.Equal(before, StateWriteContext.UnstampedWrites);
            Assert.Equal(0, _seen);
        }

        [Fact]
        public void WritingAt_PutsBackTheHeightSetBefore()
        {
            StateWriteContext.SetHeight(5);
            using (StateWriteContext.WritingAt(8)) Assert.Equal(8, StateWriteContext.WriteHeight);
            Assert.Equal(5, StateWriteContext.WriteHeight);
            Assert.Equal(0, _seen);
        }
    }
}
