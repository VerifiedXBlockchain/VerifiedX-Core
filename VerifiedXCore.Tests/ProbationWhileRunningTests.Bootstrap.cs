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
        public async Task Bootstrap_TheNextBlockGoesOnDuringTheFirstCopy_TheSlotHoldsItsBlock_AndRollbackGivesTheRebuiltState()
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
                if (method == "Insert" && name?.EndsWith("_astate", StringComparison.Ordinal) == true
                    && copying.TrySetResult(true) && !resume.Wait(timeout)) throw new TimeoutException("First slot copy did not resume.");
            });

            var bootstrap = Task.Run(StateSnapshotService.BootstrapAsync);
            bool free, taken;
            try
            {
                // The copy is held: the block lock is free, and the next block is taken meanwhile.
                await copying.Task.WaitAsync(timeout);
                free = BlockValidatorService.ValidateBlockSemaphore.CurrentCount == 1;
                taken = await TakeABlock(tx).WaitAsync(timeout);
            }
            finally
            {
                resume.Set();
                await bootstrap.WaitAsync(timeout);
            }
            Assert.True(free);
            Assert.True(taken);
            Assert.Equal(tip.Height + 1, Globals.LastBlock.Height);
            Assert.True(StateData.GetSpecificAccountStateTrei(Minter.Address)!.Balance < 100M);
            // Finished from reads opened at the tip it found then: the block taken meanwhile, and its anchor.
            var slot = StateSnapshotService.PickVerifiedSlotForRestore(Globals.LastBlock.Height);
            Assert.NotNull(slot);
            Assert.Equal((Globals.LastBlock.Height, Globals.LastBlock.Hash), (slot!.Height, slot.BlockHash));
            var inSlot = DbContext.DB_Snapshot.GetCollection($"s{slot.SlotId}_astate").FindOne("$.Key = @0", Minter.Address);
            Assert.Equal(StateData.GetSpecificAccountStateTrei(Minter.Address)!.Balance, inSlot["Balance"].AsDecimal);
            // One block more, taken back: the slot takes the node back to the block it holds.
            var atSlot = (Globals.LastBlock.Height, Globals.LastBlock.Hash, StateData.GetSpecificAccountStateTrei(Minter.Address)!.Balance);
            await TakeBlocks(1);
            Assert.True(await BlockRollbackUtility.RollbackBlocks(1));
            Assert.Equal(atSlot, (Globals.LastBlock.Height, Globals.LastBlock.Hash, StateData.GetSpecificAccountStateTrei(Minter.Address)!.Balance));
            var restored = AccountsAtTip();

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
