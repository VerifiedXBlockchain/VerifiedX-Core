using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProbationWhileRunningTests
    {
        [Fact]
        public async Task Bootstrap_TheNextBlockWaitsForTheFirstCopy_AndRollbackGivesTheRebuiltState()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            // The fixture stores registration blocks before Start without applying them.
            // Include them in the state copied into the first slot as well as in the comparison.
            await Rebuild();
            Assert.False(StateSnapshotService.HasValidSlot());
            var tip = Globals.LastBlock;
            var tx = new Transaction
            {
                FromAddress = Minter.Address, ToAddress = Signers[0].Address, TransactionType = TransactionType.TX,
                Timestamp = TimeUtil.GetTime(), Amount = 1M, Fee = 0.01M, Nonce = 0,
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            var timeout = TimeSpan.FromSeconds(20);
            var copying = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            DbContext.DB_Snapshot = WatchedStore.InPlaceOf(DbContext.DB_Snapshot, DbContext.RSRV_DB_SNAPSHOT, (method, name) =>
            {
                if (method == "DeleteMany" && name?.EndsWith("_astate", StringComparison.Ordinal) == true
                    && copying.TrySetResult(true) && !resume.Wait(timeout)) throw new TimeoutException("First slot copy did not resume.");
            });

            var bootstrap = Task.Run(StateSnapshotService.BootstrapAsync);
            Task<bool> next;
            bool held;
            try
            {
                await copying.Task.WaitAsync(timeout);
                held = BlockValidatorService.ValidateBlockSemaphore.CurrentCount == 0;
                next = TakeABlock(tx);
                held &= !next.IsCompleted && Globals.LastBlock.Height == tip.Height;
            }
            finally
            {
                resume.Set();
                await bootstrap.WaitAsync(timeout);
            }
            Assert.True(await next.WaitAsync(timeout));
            Assert.True(held);
            Assert.Equal(tip.Height + 1, Globals.LastBlock.Height);
            Assert.True(StateData.GetSpecificAccountStateTrei(Minter.Address)!.Balance < 100M);
            var slot = StateSnapshotService.PickVerifiedSlotForRestore(tip.Height);
            Assert.NotNull(slot);
            Assert.Equal((tip.Height, tip.Hash), (slot!.Height, slot.BlockHash));
            Assert.True(await BlockRollbackUtility.RollbackBlocks(1));
            Assert.Equal((tip.Height, tip.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            var restored = AccountsAtTip();
            Assert.Equal(100M, StateData.GetSpecificAccountStateTrei(Minter.Address)!.Balance);

            await Rebuild();
            Assert.Equal(AccountsAtTip(), restored);

            async Task Rebuild()
            {
                // The fixture supplies the initial balances outside the block store.
                var previous = BlockRollbackUtility.StateWipedForTests;
                BlockRollbackUtility.StateWipedForTests = SeedAccounts;
                try { Assert.True(await BlockRollbackUtility.ResetTreis()); }
                finally { BlockRollbackUtility.StateWipedForTests = previous; }
            }

            static (string, decimal, decimal, long)[] AccountsAtTip() => StateData.GetAccountStateTrei().FindAll()
                .OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => (a.Key, a.Balance, a.LockedBalance, a.Nonce)).ToArray();
        }
    }
}
