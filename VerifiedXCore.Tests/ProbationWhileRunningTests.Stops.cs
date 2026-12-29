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
        private sealed class StopScope : IDisposable
        {
            private readonly TimeSpan _limit = NodeShutdown.Limit;
            private readonly bool _timers = Globals.StopAllTimers;
            private readonly int _retry = StateTreiStatusService.WriteAgainMs;
            private readonly string _validator = Globals.ValidatorAddress;

            public StopScope()
            {
                NodeShutdown.ResetForTests();
                Globals.ValidatorAddress = "";
                StateTreiStatusService.WriteAgainMs = 300_000;
            }

            public void Dispose()
            {
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                NodeShutdown.ResetForTests();
                Globals.StopAllTimers = _timers;
                Globals.ValidatorAddress = _validator;
                NodeShutdown.Limit = _limit;
                StateTreiStatusService.WriteAgainMs = _retry;
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            }
        }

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
            using var scope = new StopScope();
            using var applying = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            try
            {
                Assert.True(await Settings.RecordStartAsync());
                Assert.False(Settings.GetSettings()!.CorrectShutdown);
                if (block == "not applied in time") NodeShutdown.Limit = TimeSpan.FromMilliseconds(200);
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
                var stop = NodeShutdown.CloseAsync("stopping during apply");
                if (block != "not applied in time")
                {
                    await Task.Delay(300);
                    Assert.False(Settings.GetSettings()!.CorrectShutdown);                                               // nothing is noted before the block is through
                    goOn.Set();
                }
                Assert.Equal(goodStop, await stop);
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
                Assert.Same(stop, NodeShutdown.CloseAsync("again"));
                Assert.Equal(tip, Globals.LastBlock.Height);
                NodeShutdown.ResetForTests();
                Assert.True(await next);
            }
            finally
            {
                goOn.Set();
                (StateData.SettleRowForTests, StateTreiStatusService.BeforeMarkWriteForTests) = (null, null);
            }
        }

        /// <summary>A failed restart leaves the node running. No closing work or clean mark has begun.</summary>
        [Fact]
        public async Task AStopWithoutAnExit_LeavesANodeThatGoesOn()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            using var scope = new StopScope();
            Assert.True(await Settings.RecordStartAsync());
            await NodeShutdown.ExitAsync(0, "restart", () => throw new IOException("cannot start"));
            Assert.False(NodeShutdown.Stopping);
            Assert.True(await TakeABlock().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.False(Settings.GetSettings()!.CorrectShutdown);
        }

        /// <summary>A late write after the close timed out cannot turn that stop into a clean one.</summary>
        [Fact]
        public async Task AStopHeldUpUntilItsLimit_IsNoGoodOne()
        {
            await StopHeldUp(checkLimit: false);
        }

        /// <summary>A forced stop keeps to its time limit even while the state record waits on storage.</summary>
        [Fact]
        public async Task AForcedStop_KeepsToItsLimit_WhileTheStorageHoldsItUp()
        {
            await StopHeldUp(checkLimit: true);
        }

        private async Task StopHeldUp(bool checkLimit)
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            using var scope = new StopScope();
            Assert.True(await Settings.RecordStartAsync());
            using var free = new ManualResetEventSlim();
            using var writing = new ManualResetEventSlim();
            using var finished = new ManualResetEventSlim();
            StateTreiStatusService.BeforeMarkWriteForTests = _ => throw new IOException("the disk");
            StateTreiStatusService.SetFailed(Reason);
            StateTreiStatusService.BeforeMarkWriteForTests = _ => { writing.Set(); free.Wait(20_000); };
            NodeShutdown.Limit = TimeSpan.FromSeconds(2);
            NodeShutdown.StoresClosedForTests = () => finished.Set();
            try
            {
                var time = Stopwatch.StartNew();
                var close = NodeShutdown.CloseAsync("storage held up");
                Assert.True(writing.Wait(10_000));
                Assert.False(await close);
                if (checkLimit) Assert.InRange(time.ElapsedMilliseconds, 1_900, 10_000);
                Assert.False(Settings.GetSettings()!.CorrectShutdown);
                Assert.Equal(0, BlockValidatorService.ValidateBlockSemaphore.CurrentCount);
            }
            finally
            {
                free.Set();
                var done = finished.Wait(20_000);
                NodeShutdown.StoresClosedForTests = null;
                Assert.True(done);
            }
            Assert.False(StoredStatus.FindById(1)["IsSynced"].AsBoolean);
            Assert.False(Settings.GetSettings()!.CorrectShutdown);
        }

        /// <summary>A rebuild of the withdrawal store keeps the lock for long. A block that waits behind it can still be applied, so the stop is no good one.</summary>
        [Fact]
        public async Task AStopDuringALongRebuildOfTheWithdrawalStore_IsNoGoodOne()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            var running = typeof(Bitcoin.Services.VBTCWithdrawalStoreRebuildService).GetField("_running", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            using var scope = new StopScope();
            Assert.True(await Settings.RecordStartAsync());
            var before = running.GetValue(null);
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                running.SetValue(null, Convert.ChangeType(1, running.FieldType));
                NodeShutdown.Limit = TimeSpan.FromMilliseconds(200);
                Assert.False(await NodeShutdown.CloseAsync("during withdrawal rebuild"));
                Assert.False(Settings.GetSettings()!.CorrectShutdown);
            }
            finally
            {
                running.SetValue(null, before);
                BlockValidatorService.ValidateBlockSemaphore.Release();
            }
        }
    }
}
