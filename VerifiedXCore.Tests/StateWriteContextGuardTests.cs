using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A write of the state made with no block height set is reported (counted, logged, and seen by a test), and still stamped
    /// as before; a write made with one set, or inside WritingAt, is not.
    /// </summary>
    public class StateWriteContextGuardTests
    {
        [Fact]
        public void AWriteWithNoHeightSet_IsReported_AndOneWithAHeightIsNot()
        {
            var prior = Globals.LastBlock;
            var seen = 0;
            StateWriteContext.UnstampedWriteForTests = () => seen++;
            try
            {
                StateWriteContext.Clear();
                Globals.LastBlock = new Block { Height = 41 };
                var before = StateWriteContext.UnstampedWrites;
                Assert.Equal(42, StateWriteContext.StampHeight);                       // the block after this node's last, as before
                Assert.Equal(before + 1, StateWriteContext.UnstampedWrites);
                Assert.Equal(1, seen);

                using (StateWriteContext.WritingAt(7)) Assert.Equal(7, StateWriteContext.StampHeight);
                StateWriteContext.SetHeight(9);
                Assert.Equal(9, StateWriteContext.StampHeight);
                StateWriteContext.Clear();
                Assert.Equal(before + 1, StateWriteContext.UnstampedWrites);
                Assert.Equal(1, seen);
            }
            finally
            {
                StateWriteContext.UnstampedWriteForTests = null;
                StateWriteContext.Clear();
                Globals.LastBlock = prior;
            }
        }

        [Fact]
        public void WritingAt_PutsBackTheHeightSetBefore()
        {
            try
            {
                StateWriteContext.SetHeight(5);
                using (StateWriteContext.WritingAt(8)) Assert.Equal(8, StateWriteContext.StampHeight);
                Assert.Equal(5, StateWriteContext.StampHeight);
            }
            finally { StateWriteContext.Clear(); }
        }
    }
}
