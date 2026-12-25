using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A watched vault made between Globals.StoredReadBudgetHeight and Globals.ContractTextReadCountHeight whose code does not read as the
    /// vault on record is frozen from the second height (BtcLegacyFreeze.IsFrozenForItsCode). The bridge looks at every vault with a
    /// lock to pay anybody: such a vault is passed over, and neither its lock nor its code holds up a payout, an unlock or a refund of others.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private sealed class ReadHeights : IDisposable
        {
            private readonly (long, long) _prior = (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight);
            public void Dispose() => (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = _prior;
        }

        /// <summary>As <see cref="VaultWithOneLock"/>; then its code in state becomes code a judged read stops at.</summary>
        private async Task<(string Vault, string LockId)> VaultWhoseCodeIsStoppedAt(long lockSats)
        {
            var made = await VaultWithOneLock(lockSats);
            var state = SmartContractStateTrei.GetSmartContractState(made.Vault)!;
            state.ContractData = ContractTextReadCountTests.CatchesALimit(made.Vault, Minter.Address);
            SmartContractStateTrei.UpdateSmartContract(state);
            return made;
        }

        [Fact]
        public async Task AVaultFrozenForItsCode_IsPassedOver_AndEverybodyElseIsPaid()
        {
            using var gates = new UnplannableGates();
            using var heights = new ReadHeights();
            await StartWithVaultMinimums();
            Globals.StoredReadBudgetHeight = Tip + 1;
            var frozen = await VaultWhoseCodeIsStoppedAt(500_000);
            var sound = await VaultWithOneLock(500_000);
            var at = VBTCBridgeLockState.GetByLockId(frozen.LockId)!.LockTimestamp;
            var later = VBTCBridgeLockState.GetByLockId(sound.LockId)!;
            later.LockTimestamp = at + 1; VBTCBridgeLockState.GetCollection().Update(later);                         // first in the queue: the frozen one
            Globals.BitcoinAttestationHeight = Globals.ContractTextReadCountHeight = Tip + 1;
            var to = NewKey();

            PoolUnlockAllocation[] Plans(decimal amount, long height) => new[]
            {
                BridgePoolUnlockService.ComputeExitAllocationPlan(amount, null, height, BtcDest), BridgePoolUnlockService.ComputeUnlockAllocationPlan(amount, height),
                BridgePoolUnlockService.ComputeUnlockAllocationPlan(amount, height, to.Address),
            }.Where(p => p != null).Select(p => Assert.Single(p!)).ToArray();

            Globals.ContractTextReadCountHeight = Tip + 2;                                                          // below the height it is one like any other
            Assert.Equal(Enumerable.Repeat(frozen.LockId, 3), Plans(0.002M, Tip + 1).Select(p => p.LockId));
            Assert.False(BtcVaultView.KindOf(frozen.Vault).Frozen);
            Globals.ContractTextReadCountHeight = Tip + 1;
            Assert.Equal(Enumerable.Repeat(sound.LockId, 3), Plans(0.002M, Tip + 1).Select(p => p.LockId));
            Assert.Null(BridgePoolUnlockService.ComputeExitAllocationPlan(0.006M, null, Tip + 1, BtcDest));             // more than the sound vault holds
            Assert.Equal((true, (long?)(Tip + 1)), (BtcVaultView.KindOf(frozen.Vault).Frozen, BtcVaultView.KindOf(frozen.Vault).FreezeHeight));
            Assert.False(BtcVaultView.KindOf(sound.Vault).Frozen);

            const string why = "does not read as the vault whose Bitcoin the chain watches";
            await RefusedInBlock(VotedExit((frozen.LockId, frozen.Vault, 0.002M)), why);
            await RefusedInBlock(VotedExit((sound.LockId, sound.Vault, 0.002M), (frozen.LockId, frozen.Vault, 0.002M)), why);
            await RefusedInBlock(VotedPoolUnlock(to, (frozen.LockId, frozen.Vault, 0.002M)), why);
            foreach (var paid in new[] { VotedExit((sound.LockId, sound.Vault, 0.002M)), VotedPoolUnlock(to, (sound.LockId, sound.Vault, 0.002M)) })
            {
                var (ok, refused) = await Verify(paid, Tip + 1);
                Assert.True(ok, refused);
                await Mine(paid);
            }
        }

        /// <summary>
        /// What a vault's code reads as is kept by its digest. A lack of memory over the longest code there can be (past the limits of a body
        /// too, as a block could once carry) is no answer, and none is kept: the vault is asked again.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AVaultWhoseCodeCannotBeReadNow_IsNotKeptAsFrozen(bool pastTheLimits)
        {
            using var gates = new UnplannableGates();
            using var heights = new ReadHeights();
            await StartWithVaultMinimums();
            Globals.StoredReadBudgetHeight = Tip + 1;
            var (vault, _) = await VaultWithOneLock(500_000);
            var state = SmartContractStateTrei.GetSmartContractState(vault)!;
            if (pastTheLimits) state.ContractData = NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(state.ContractData) + new string('\n', LedgerIntegrityRules.MaxContractBodyChars));
            SmartContractStateTrei.UpdateSmartContract(state);
            Globals.BitcoinAttestationHeight = Globals.ContractTextReadCountHeight = Tip + 1;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            var faults = 0;
            LedgerIntegrityRules.ParseFactsForTests = read => { if (read == state.ContractData) { faults++; throw new OutOfMemoryException(); } };
            try { Assert.Throws<NodeStateFaultException>(() => BtcLegacyFreeze.IsFrozenForItsCode(vault, Tip + 1)); }
            finally { LedgerIntegrityRules.ParseFactsForTests = null; }
            Assert.True(faults > 0);
            Assert.False(BtcLegacyFreeze.IsFrozenForItsCode(vault, Tip + 1));
        }

        /// <summary>
        /// A refund says that no plan can pay the burn, so its judgement plans over every vault with a lock, one it does not name among them:
        /// the code of a frozen vault does not refuse it, and that vault's lock is no plan.
        /// </summary>
        [Fact]
        public async Task ARefundOfAnotherBurn_IsTaken_WhileAVaultFrozenForItsCodeHoldsALock()
        {
            using var gates = new UnplannableGates();
            using var heights = new ReadHeights();
            await StartWithVaultMinimums();
            for (var i = 0; i < 3; i++) await VaultWithOneLock(ThinLock);
            Globals.StoredReadBudgetHeight = Tip + 1;
            await VaultWhoseCodeIsStoppedAt(500_000);
            Globals.UnplannableBurnRefundHeight = Globals.BitcoinAttestationHeight = Tip + 1;
            var to = NewKey();
            VfxTx Refund() => RefundNaming(NewBurn(), ThreeLocksBurn, VBTCBridgeRefundState.NoUnlockPlanReason, to.Address);

            Globals.ContractTextReadCountHeight = Tip + 2;
            await RefusedInBlock(Refund(), "A pool unlock can pay");
            Globals.ContractTextReadCountHeight = Tip + 1;
            var (ok, why) = await Verify(Refund(), Tip + 1);                                                          // nothing has read the frozen vault's code yet
            Assert.True(ok, why);
            Assert.Equal(VBTCBridgeRefundState.NoUnlockPlanReason, BurnExitConsensusService.RefundReasonFor(VfxExitRecord(NewBurn(), ThreeLocksBurn, to.Address), Tip + 1));
        }
    }
}
