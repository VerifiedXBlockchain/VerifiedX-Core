using System;
using System.Reflection;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class RefusedTransactionPlacesTests
    {
        [Theory]
        [InlineData("snapshot")]
        [InlineData("reset")]
        [InlineData("withdrawals")]
        [InlineData("fork")]
        [InlineData("resync")]
        public async Task WhileRecoveryHoldsBlocks_PeersWaitForTurnsAndTheirPaymentsStillEnter(string state)
        {
            await Start();
            var payment = Payment(Funded(), 1M);
            Action<bool> set = state switch
            {
                "snapshot" => SnapshotRestoreUtility.SetRestoreRunningForTests,
                "reset" => on => typeof(BlockRollbackUtility).GetField("_isResetTreisRunning", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, on),
                "withdrawals" => VBTCWithdrawalStoreRebuildService.SetRunningForTests,
                "fork" => ForkRecoveryUtility.SetRecoveryInProgressForTests,
                "resync" => on => Globals.IsResyncing = on,
                _ => throw new ArgumentOutOfRangeException(nameof(state))
            };

            Assert.False(BlockValidatorService.BlockUnderWay);
            try
            {
                set(true);
                Assert.True(BlockValidatorService.BlockUnderWay);
                Assert.True(await OneTurnWaited());
                Assert.Equal("ATMP", await Send("node", Caller(AddressOf(0)), payment));
            }
            finally { set(false); }
            Assert.False(BlockValidatorService.BlockUnderWay);
            Assert.False(await OneTurnWaited());
        }

        // Return each place immediately so only the block's limit can make a turn wait.
        private static async Task<bool> OneTurnWaited()
        {
            for (var i = 0; i < PeerTransactionTurns.BesideABlock + 2; i++)
            {
                var turn = PeerTransactionTurns.TakeAsync();
                var waited = !turn.IsCompletedSuccessfully;
                using var taken = await turn.WaitAsync(TimeSpan.FromSeconds(5));
                if (waited) return true;
            }
            return false;
        }

        [Fact]
        public void ForkDownloadsCanTakeBlocksAgain_UnlessTheStateIsBeingRestored()
        {
            var downloading = typeof(ForkRecoveryUtility).GetField("_isInDownloadPhase", BindingFlags.NonPublic | BindingFlags.Static)!;
            var prior = Globals.IsResyncing;
            try
            {
                Globals.IsResyncing = true;
                ForkRecoveryUtility.SetRecoveryInProgressForTests(true);
                Assert.True(BlockValidatorService.BlockUnderWay);
                downloading.SetValue(null, true);
                Assert.False(BlockValidatorService.BlockUnderWay);
                SnapshotRestoreUtility.SetRestoreRunningForTests(true);
                Assert.True(BlockValidatorService.BlockUnderWay);
            }
            finally
            {
                SnapshotRestoreUtility.SetRestoreRunningForTests(false);
                downloading.SetValue(null, false);
                ForkRecoveryUtility.SetRecoveryInProgressForTests(false);
                Globals.IsResyncing = prior;
            }
        }
    }
}
