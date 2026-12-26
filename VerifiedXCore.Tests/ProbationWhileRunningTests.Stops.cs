using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>What a node that stops still does to its state.</summary>
    public partial class ProbationWhileRunningTests
    {
        /// <summary>
        /// A block that is being applied as the node stops is waited for, with the mark its apply leaves: a mark the storage does not take makes the
        /// stop no good one. The blocks that come after it are not taken any more.
        /// </summary>
        [Theory]
        [InlineData("applied in full", true)]
        [InlineData("its writes fail, and the mark's", false)]
        [InlineData("not applied in time", false)]
        public async Task ANodeThatStops_WaitsForTheBlockBeingApplied_AndTakesNoOther(string block, bool goodStop)
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = "due-payment", FromAddress = From, ToAddress = To, Amount = 1M, Height = 1, ConfirmTimestamp = 1,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            });
            var (wait, again) = (Settings.BlockWaitMs, StateTreiStatusService.WriteAgainMs);
            using var applying = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            try
            {
                StateTreiStatusService.WriteAgainMs = 300_000;
                Globals.ValidatorAddress = "";
                await Settings.InitiateStartupUpdate();
                Assert.False(Settings.GetSettings()!.CorrectShutdown);
                if (block == "not applied in time") Settings.BlockWaitMs = 100;
                var fails = block.StartsWith("its writes");
                StateData.SettleRowForTests = _ =>
                {
                    applying.Set();
                    goOn.Wait(20_000);
                    if (fails) throw new IOException("the disk");
                };
                if (fails) StateTreiStatusService.BeforeMarkWriteForTests = _ => throw new IOException("the disk");
                var taken = Task.Run(() => TakeABlock());
                Assert.True(applying.Wait(20_000));
                var stop = Settings.InitiateShutdownUpdate();
                if (block != "not applied in time")
                {
                    await Task.Delay(300);
                    Assert.False(Settings.GetSettings()!.CorrectShutdown);                                               // nothing is noted before the block is through
                    goOn.Set();
                }
                await stop;
                Assert.Equal(goodStop, Settings.GetSettings()!.CorrectShutdown);
                goOn.Set();
                Assert.True(await taken);
                Assert.Equal(fails, StateTreiStatusService.NeedsRepair());
                if (block == "not applied in time") return;

                (StateData.SettleRowForTests, StateTreiStatusService.BeforeMarkWriteForTests) = (null, null);
                var tip = Globals.LastBlock.Height;
                var next = TakeABlock();
                await Task.Delay(300);
                Assert.Equal((false, tip), (next.IsCompleted, Globals.LastBlock.Height));
                await Settings.InitiateShutdownUpdate();                                                                 // asked to stop twice: as the first time
                Assert.Equal(tip, Globals.LastBlock.Height);
                Settings.TakeBlocksAgain();
                Assert.True(await next);
            }
            finally
            {
                goOn.Set();
                (StateData.SettleRowForTests, StateTreiStatusService.BeforeMarkWriteForTests) = (null, null);
                (Settings.BlockWaitMs, StateTreiStatusService.WriteAgainMs) = (wait, again);
                Settings.TakeBlocksAgain();
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>A stop that does not come to its exit leaves a node that takes blocks again, and that is not taken for one that was stopped properly.</summary>
        [Fact]
        public async Task AStopWithoutAnExit_LeavesANodeThatGoesOn()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            var hold = Settings.HoldMs;
            try
            {
                Globals.ValidatorAddress = "";
                Settings.HoldMs = 2_000;
                await Settings.InitiateShutdownUpdate();
                Assert.True(Settings.GetSettings()!.CorrectShutdown);
                var next = TakeABlock();
                await Task.Delay(200);
                Assert.False(next.IsCompleted);
                Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(20)));
                Assert.False(Settings.GetSettings()!.CorrectShutdown);
            }
            finally
            {
                Settings.HoldMs = hold;
                Settings.TakeBlocksAgain();
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>
        /// A stop held up by the storage until the node takes blocks again is not noted as a good one when it goes on: a block may be cut off then.
        /// </summary>
        [Fact]
        public async Task AStopHeldUpUntilBlocksAreTakenAgain_IsNoGoodOne()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            var (hold, again) = (Settings.HoldMs, StateTreiStatusService.WriteAgainMs);
            using var free = new ManualResetEventSlim();
            try
            {
                (Settings.HoldMs, StateTreiStatusService.WriteAgainMs) = (500, 300_000);
                Globals.ValidatorAddress = "";
                StateTreiStatusService.BeforeMarkWriteForTests = _ => throw new IOException("the disk");
                StateTreiStatusService.SetFailed(Reason);
                StateTreiStatusService.BeforeMarkWriteForTests = _ => free.Wait(20_000);
                var stop = Task.Run(Settings.InitiateShutdownUpdate);
                for (var i = 0; i < 200 && BlockValidatorService.ValidateBlockSemaphore.CurrentCount != 0; i++) await Task.Delay(10);
                Assert.True(await TakeABlock().WaitAsync(TimeSpan.FromSeconds(20)));
                Assert.False(stop.IsCompleted);
                free.Set();
                await stop;
                Assert.False(StoredStatus.FindById(1)["IsSynced"].AsBoolean);                                             // the mark is written, and yet
                Assert.False(Settings.GetSettings()!.CorrectShutdown);
            }
            finally
            {
                free.Set();
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                (Settings.HoldMs, StateTreiStatusService.WriteAgainMs) = (hold, again);
                Settings.TakeBlocksAgain();
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

        /// <summary>A rebuild of the withdrawal store keeps the lock for long. A block that waits behind it can still be applied, so the stop is no good one.</summary>
        [Fact]
        public async Task AStopDuringALongRebuildOfTheWithdrawalStore_IsNoGoodOne()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            var running = typeof(Bitcoin.Services.VBTCWithdrawalStoreRebuildService).GetField("_running", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var (wait, before) = (Settings.BlockWaitMs, running.GetValue(null));
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                running.SetValue(null, Convert.ChangeType(1, running.FieldType));
                Globals.ValidatorAddress = "";
                Settings.BlockWaitMs = 100;
                await Settings.InitiateShutdownUpdate();
                Assert.False(Settings.GetSettings()!.CorrectShutdown);
            }
            finally
            {
                running.SetValue(null, before);
                BlockValidatorService.ValidateBlockSemaphore.Release();
                Settings.BlockWaitMs = wait;
                Settings.TakeBlocksAgain();
            }
        }

        /// <summary>A forced stop goes on when its limit is over, also while the storage keeps the first of its writes waiting.</summary>
        [Fact]
        public async Task AForcedStop_KeepsToItsLimit_WhileTheStorageHoldsItUp()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            var again = StateTreiStatusService.WriteAgainMs;
            using var free = new ManualResetEventSlim();
            using var ended = new ManualResetEventSlim();
            try
            {
                StateTreiStatusService.WriteAgainMs = 300_000;
                Globals.ValidatorAddress = "";
                StateTreiStatusService.BeforeMarkWriteForTests = _ => throw new IOException("the disk");
                StateTreiStatusService.SetFailed(Reason);
                StateTreiStatusService.BeforeMarkWriteForTests = _ => { free.Wait(20_000); ended.Set(); };
                var time = Stopwatch.StartNew();
                Assert.False(await MonitoringService.UpdateForStopAsync(200));
                Assert.InRange(time.ElapsedMilliseconds, 150, 10_000);
                free.Set();
                Assert.True(ended.Wait(20_000));
                Settings.TakeBlocksAgain();
                Assert.True(await MonitoringService.UpdateForStopAsync(20_000));
                Assert.True(Settings.GetSettings()!.CorrectShutdown);
            }
            finally
            {
                free.Set();
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                StateTreiStatusService.WriteAgainMs = again;
                Settings.TakeBlocksAgain();
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }
    }
}
