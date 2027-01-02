using System;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block with evidence that is being applied while the node starts. The start completes a burn a stop cut off, and compares the
    /// slashing digest with the evidence rows: what a block is still writing is neither, and the state is not flagged for it.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        [Fact]
        public async Task ABurnUnderWayWhileTheNodeStarts_IsNotTakenForOneAStopCutOff()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 7_500M);
            Globals.SlashBurnHeight = Tip;
            StateTreiStatusService.SetSynced(Tip);
            var block = Next(Offence(Signers[0], culprit, Tip));
            var resyncing = Globals.IsResyncing;
            using var release = new ManualResetEventSlim();
            var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SlashingEvidence.StopAfterRowForTests = () =>
            {
                written.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException("The burn was never let go on.");
            };
            var taking = Task.Run(() => Take(block));
            var start = Task.CompletedTask;
            try
            {
                await written.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(SlashingEvidence.AnyDebitPending());
                Globals.IsResyncing = true; // the catch-up with peers is left out
                start = Task.Run(StartupService.DownloadBlocksOnStart);
                await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(1)));
                Assert.False(StateTreiStatusService.NeedsRepair());
                Assert.True(SlashingEvidence.AnyDebitPending());
                Assert.Equal(7_500M, Balance(culprit));
            }
            finally
            {
                release.Set();
                await Task.WhenAll(taking, start).WaitAsync(TimeSpan.FromSeconds(60));
                Globals.IsResyncing = resyncing;
            }

            Assert.True(await taking);
            Assert.Equal(2_500M, Balance(culprit));
            Assert.False(SlashingEvidence.AnyDebitPending());
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.True(await Take(Next()));
        }

        [Fact]
        public async Task EvidenceTakenWhileTheStartChecksTheDigest_DoesNotFlagTheState()
        {
            await StartTheChain(3);
            await Advance(3);
            StateTreiStatusService.SetSynced(Tip);
            var block = Next(Offence(Signers[0], _members[^1], Tip));
            var resyncing = Globals.IsResyncing;
            var (entriesRead, came) = (false, 0);
            var taking = Task.FromResult(false);
            WatchedStore.Around(DbContext.DB_BtcAttest, (method, collection) =>
            {
                if (method != "Query") return;
                if (collection == SlashDigest.Collection) entriesRead = true;
                // The entries were read and the rows come next: held there for as long as a block needs.
                if (collection != SlashingEvidence.Collection || !entriesRead || Interlocked.Exchange(ref came, 1) != 0) return;
                taking = Task.Run(() => Take(block));
                Task.WaitAny(taking, Task.Delay(TimeSpan.FromSeconds(2)));
            });
            try
            {
                StateData.ApplyStepForTests = height => { if (height == block.Height) Globals.IsResyncing = true; }; // from here on the catch-up with peers is left out
                await StartupService.DownloadBlocksOnStart().WaitAsync(TimeSpan.FromSeconds(60));
                Assert.Equal(1, came);
                Assert.True(await taking);
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                Globals.IsResyncing = resyncing;
            }

            Assert.Single(SlashingEvidence.AllRows());
            Assert.Null(SlashDigest.MismatchWithEvidence());
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.True(await Take(Next()));
        }

        /// <summary>A recovery that is past its wait for the block under way takes a block with evidence back without the block lock: the start waits for it.</summary>
        [Fact]
        public async Task EvidenceTakenBackByARecoveryWhileTheNodeStarts_DoesNotFlagTheState()
        {
            await StartTheChain(3);
            await Advance(3);
            StateTreiStatusService.SetSynced(Tip);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip))));
            var tip = Tip;
            var resyncing = Globals.IsResyncing;
            var (entriesRead, came) = (false, 0);
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(ForkRecoveryUtility.TryEnterRecovery());
            Assert.True(await ForkRecoveryUtility.DrainValidationAsync());
            var byTheRecovery = new AsyncLocal<bool>();
            var recovery = Task.Run(async () =>
            {
                byTheRecovery.Value = true;
                try
                {
                    await Task.WhenAny(go.Task, Task.Delay(TimeSpan.FromSeconds(2)));
                    return await BlockRollbackUtility.RollbackBlocksFast(1, manageIsResyncing: false);
                }
                finally { ForkRecoveryUtility.ExitRecovery(); }
            });
            WatchedStore.Around(DbContext.DB_BtcAttest, (method, collection) =>
            {
                if (method != "Query" || byTheRecovery.Value) return;
                if (collection == SlashDigest.Collection) entriesRead = true;
                // The entries were read and the rows come next: the block goes now, if the recovery still runs.
                if (collection != SlashingEvidence.Collection || !entriesRead || recovery.IsCompleted || Interlocked.Exchange(ref came, 1) != 0) return;
                go.SetResult();
                recovery.Wait(TimeSpan.FromSeconds(20));
            });
            try
            {
                Globals.IsResyncing = true; // the catch-up with peers is left out
                await StartupService.DownloadBlocksOnStart().WaitAsync(TimeSpan.FromSeconds(60));
                Assert.True(await recovery);
            }
            finally { Globals.IsResyncing = resyncing; }

            Assert.Equal(tip - 1, Tip);
            Assert.Empty(SlashingEvidence.AllRows());
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.Equal(1, BlockValidatorService.ValidateBlockSemaphore.CurrentCount);
            Assert.True(await Take(Next()));
        }
    }
}
