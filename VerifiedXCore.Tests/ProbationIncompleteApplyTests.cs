using System;
using System.Collections.Generic;
using System.IO;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block committed with some state writes not applied leaves the state missing those writes until a rebuild or a
    /// snapshot restore: probation's clean-block streak does not mark it synced. A state flagged unsynced for another
    /// reason still passes probation after the streak.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ProbationIncompleteApplyTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public ProbationIncompleteApplyTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"probation_incomplete_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            BlockValidatorService.ResetProbationForTests();
        }

        public void Dispose()
        {
            BlockValidatorService.ResetProbationForTests();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void CleanBlocks(long from, int count)
        {
            for (var h = from; h < from + count; h++)
                BlockValidatorService.AdvanceProbation(new Block { Height = h, Transactions = new List<Transaction>() }, stateApplied: true);
        }

        [Fact]
        public void AnIncompleteApply_IsNotClearedByCleanBlocks()
        {
            StateTreiStatusService.SetIncompleteApply("Incomplete state application at block 10.");
            CleanBlocks(11, BlockValidatorService.STATE_PROBATION_BLOCKS * 2);
            Assert.False(StateTreiStatusService.IsSynced());
            Assert.True(StateTreiStatusService.NeedsRepair());

            StateTreiStatusService.SetFailed("a later, unrelated failure");
            Assert.True(StateTreiStatusService.NeedsRepair()); // a later failure does not repair it
        }

        [Fact]
        public void ARebuildOrASyncedState_ClearsIt()
        {
            StateTreiStatusService.SetIncompleteApply("Incomplete state application at block 10.");
            StateTreiStatusService.SetRebuildStarted();
            Assert.False(StateTreiStatusService.NeedsRepair());

            StateTreiStatusService.SetIncompleteApply("Incomplete state application at block 20.");
            StateTreiStatusService.SetSynced(30);
            Assert.False(StateTreiStatusService.NeedsRepair());
        }

        [Fact]
        public void AnotherFailure_StillPassesProbationAfterTheStreak()
        {
            StateTreiStatusService.SetFailed("Unverified after a restart.");
            CleanBlocks(11, BlockValidatorService.STATE_PROBATION_BLOCKS);
            Assert.True(StateTreiStatusService.IsSynced());
        }

        /// <summary>A state that was synced and is marked failed later, by the same process, each time over.</summary>
        [Fact]
        public void AFailureWhileTheNodeRuns_IsOnProbationAtOnce_AndTheStreakClearsIt()
        {
            StateTreiStatusService.SetSynced(10);
            CleanBlocks(11, 1);
            Assert.False(BlockValidatorService.GetProbationStatus().Active);

            for (long failedAt = 12; failedAt <= 212; failedAt += 100)
            {
                StateTreiStatusService.SetFailed($"An error after block {failedAt} was committed.");
                Assert.True(BlockValidatorService.GetProbationStatus().Active);

                CleanBlocks(failedAt + 1, BlockValidatorService.STATE_PROBATION_BLOCKS - 1);
                Assert.True(BlockValidatorService.GetProbationStatus().Active);
                Assert.False(StateTreiStatusService.IsSynced());

                CleanBlocks(failedAt + BlockValidatorService.STATE_PROBATION_BLOCKS, 1);
                Assert.False(BlockValidatorService.GetProbationStatus().Active);
                Assert.True(StateTreiStatusService.IsSynced());
            }
        }

        /// <summary>The blocks before a failure say nothing about the state after it: one marked during probation takes a whole streak of its own.</summary>
        [Fact]
        public void AFailureDuringProbation_StartsTheStreakAgain()
        {
            StateTreiStatusService.SetSynced(10);
            StateTreiStatusService.SetFailed("An error after block 11 was committed.");
            CleanBlocks(12, BlockValidatorService.STATE_PROBATION_BLOCKS - 1);
            System.Threading.Thread.Sleep(5); // the record keeps its time in milliseconds
            StateTreiStatusService.SetFailed("An error after block 60 was committed.");

            CleanBlocks(61, BlockValidatorService.STATE_PROBATION_BLOCKS - 1);
            Assert.True(BlockValidatorService.GetProbationStatus().Active);
            CleanBlocks(110, 1);
            Assert.False(BlockValidatorService.GetProbationStatus().Active);
        }

        /// <summary>Writes lost while the node runs put the state on probation as well, and no streak ends that one.</summary>
        [Fact]
        public void AnIncompleteApplyWhileTheNodeRuns_StaysOnProbation()
        {
            StateTreiStatusService.SetSynced(10);
            CleanBlocks(11, 1);
            StateTreiStatusService.SetIncompleteApply("Incomplete state application at block 12.");
            Assert.True(BlockValidatorService.GetProbationStatus().Active);
            CleanBlocks(13, BlockValidatorService.STATE_PROBATION_BLOCKS * 2);
            Assert.True(BlockValidatorService.GetProbationStatus().Active);
        }

        /// <summary>
        /// The failure and the missing writes are one write: a stop between two would leave a failure that clean blocks clear,
        /// with the writes still missing.
        /// </summary>
        [Fact]
        public async System.Threading.Tasks.Task MissingWrites_AreNeverMarkedAsAPlainFailureFirst()
        {
            StateTreiStatusService.SetSynced(10);
            using var stop = new System.Threading.CancellationTokenSource();
            var seen = System.Threading.Tasks.Task.Run(() =>
            {
                var plain = 0;
                while (!stop.IsCancellationRequested)
                    if (StateTreiStatusService.GetStatus() is { IsSynced: false } status && status.IncompleteApply != true) plain++;
                return plain;
            });
            for (var i = 0; i < 100; i++)
            {
                StateTreiStatusService.SetIncompleteApply("Incomplete state application at block 11.");
                Assert.True(StateTreiStatusService.NeedsRepair());
                StateTreiStatusService.SetSynced(11);
            }
            stop.Cancel();
            Assert.Equal(0, await seen);
        }
    }
}
