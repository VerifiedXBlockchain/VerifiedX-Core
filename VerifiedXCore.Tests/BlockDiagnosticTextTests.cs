using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public class BlockDiagnosticTextTests : System.IDisposable
    {
        public void Dispose() => BlockDiagnostics.Clear();

        [Fact]
        public void RejectionDetails_KeepShortMessagesAndOnlyTheStartOfLongOnes()
        {
            var message = new string('m', 1023) + "\U0001F33F" + new string('n', 1000);
            BlockDiagnostics.RecordRollback("validation", "ordinary reason");
            Assert.Equal("ordinary reason", BlockDiagnostics.RollbackSnapshot()[0].Message);
            BlockDiagnostics.RecordRollback(message, message);
            BlockDiagnostics.RecordBlockRejection(12, message, "hash");
            var rollback = BlockDiagnostics.RollbackSnapshot()[0];
            var refusal = BlockDiagnostics.RejectionSnapshot()[0];
            Assert.Equal(new string('m', 1023), rollback.Message);
            Assert.Equal(rollback.Message, rollback.Location);
            Assert.Equal(rollback.Location, refusal.LastRollbackTag);
            Assert.Equal(rollback.Message, refusal.Validator);
        }
    }
}
