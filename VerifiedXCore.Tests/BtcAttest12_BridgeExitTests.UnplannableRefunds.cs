using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.UnplannableBurnRefundHeight an exit to VFX of at least the smallest position that no pool unlock can pay
    /// because of the vaults' minimums (each vault's share for the destination, each lock's remainder) is refunded: the
    /// locks hold enough for a plan that ignores the minimums, but none keeps them. The refund names the destination, its
    /// votes sign it, and validators plan for it on the committed locks: a refund is refused while a plan exists, and when
    /// the locks cannot pay the burn even without the minimums. Below the height such a burn is failed, as before.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private const long ThreeLocksBurn = 26_000;
        private const long ThinLock = 12_000;

        /// <summary>Holds the gates these tests move, and puts them back.</summary>
        private sealed class UnplannableGates : IDisposable
        {
            private readonly (long, long, long, long, string) _prior = (Globals.BridgeUnpayableBurnRefundHeight, Globals.VaultMinimumPositionHeight,
                Globals.UnplannableBurnRefundHeight, Globals.VaultRemainderMinimumHeight, Globals.ValidatorAddress);
            public void Dispose() =>
                (Globals.BridgeUnpayableBurnRefundHeight, Globals.VaultMinimumPositionHeight, Globals.UnplannableBurnRefundHeight,
                    Globals.VaultRemainderMinimumHeight, Globals.ValidatorAddress) = _prior;
        }

        /// <summary>A vault with one lock of <paramref name="sats"/>, locked by its owner (Minter); returns the vault and the lock.</summary>
        private async Task<(string Vault, string LockId)> VaultWithOneLock(long sats)
        {
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            return (vault.Uid, await Lock(vault.Uid, sats / 100_000_000M));
        }

        /// <summary>Starts the chain with the minimum position set, the refunds of small exits to VFX active, and the committee seated.</summary>
        private async Task StartWithVaultMinimums()
        {
            Globals.VaultMinimumPositionHeight = H1;
            await Start();
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            Globals.BridgeUnpayableBurnRefundHeight = Tip + 1;
        }

        /// <summary>
        /// The handler of a refund round on <paramref name="record"/> sends its refund as production does
        /// (ExecuteExitTransaction), and the transaction it built is returned from the mempool.
        /// </summary>
        private async Task<VfxTx> HandlerSendsTheRefund(BurnExitConsensusService.ProcessedBurnRecord record)
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = Caster.Address, PublicKey = Caster.Pub, PrivateKey = "0" + Caster.Key.secret.ToString("x") });
            Globals.ValidatorAddress = Caster.Address;
            HoldVotesForTheRoundNow(record);
            Assert.StartsWith(BridgeCasterConsensus.RefundBurnType, record.ConsensusAction);
            await BurnExitConsensusService.ExecuteExitTransaction(record);
            Assert.Equal(BurnExitConsensusService.BurnExitStatus.Complete, record.Status);
            Assert.True(record.IsRefund);
            var sent = TransactionData.GetPool().FindOne(t => t.Hash == record.CompletionVfxTxHash);
            Assert.NotNull(sent);
            return sent;
        }

        /// <summary>
        /// Three watched vaults hold 12,000 sats each in one lock, and a 26,000-sat exit to VFX goes to an address with no
        /// position on any of them. Two vaults give at most 24,000; all three would each need the 10,000 a first position
        /// takes, 30,000 in all. No plan keeps the minimums, though the locks hold 36,000: from the height the burn is
        /// refunded, through the casters' round and the chain alike; below it the unlock fails, as before.
        /// </summary>
        [Fact]
        public async Task AnExitToVfxNoUnlockCanPayForTheVaultsMinimums_IsRefunded_FromTheHeight()
        {
            using var gates = new UnplannableGates();
            await StartWithVaultMinimums();
            for (var i = 0; i < 3; i++) await VaultWithOneLock(ThinLock);
            var fresh = NewKey();
            var amount = ThreeLocksBurn / 100_000_000M;
            Assert.True(ThreeLocksBurn >= BridgeBurnRefundRules.SmallestPositionSats);
            Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(amount, Tip + 1, fresh.Address));

            // Unset, and below the height: no refund round, the unlock fails with nothing paid and nothing refunded, and a
            // refund of it is refused.
            Globals.UnplannableBurnRefundHeight = long.MaxValue;
            var burn = NewBurn();
            var unlock = VfxExitRecord(burn, ThreeLocksBurn, fresh.Address);
            Assert.Null(BurnExitConsensusService.RefundReasonFor(unlock, Tip + 1));
            Assert.Equal("POOL_EXIT", BurnExitConsensusService.RoundBurnType(unlock, Tip + 1));
            HoldVotesForTheRoundNow(unlock);
            await BurnExitConsensusService.ExecuteExitTransaction(unlock);
            Assert.Equal(BurnExitConsensusService.BurnExitStatus.Failed, unlock.Status);
            Assert.Empty(TransactionData.GetPool().FindAll().Where(t => t.TransactionType is TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK or TransactionType.VBTC_V2_BRIDGE_BURN_REFUND));
            await RefusedInBlock(RefundNaming(burn, ThreeLocksBurn, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), "is not refunded for the reason");
            Globals.UnplannableBurnRefundHeight = Tip + 2;
            await RefusedInBlock(RefundNaming(burn, ThreeLocksBurn, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), "is not refunded for the reason");

            // From the height: unlock votes held from before it are given up for a refund round, whose votes sign the destination.
            var record = VfxExitRecord(burn, ThreeLocksBurn, fresh.Address);
            HoldVotesForTheRoundNow(record);
            Assert.Equal("POOL_EXIT", record.ConsensusAction);
            Globals.UnplannableBurnRefundHeight = Tip + 1;
            Assert.Equal($"{BridgeCasterConsensus.RefundBurnType}:{VBTCBridgeRefundState.NoUnlockPlanReason}", BurnExitConsensusService.RoundAction(record, Tip + 1));
            await BurnExitConsensusService.ExecuteExitTransaction(record);
            Assert.Equal(BurnExitConsensusService.BurnExitStatus.Pending, record.Status);
            Assert.Empty(record.ConsensusVotes);
            var ts = TimeUtil.GetTime();
            Assert.Equal(BridgeCasterConsensus.BuildUnplannableRefundVoteMessage(burn, ThreeLocksBurn, Burner, fresh.Address, ts), BurnExitConsensusService.RoundVoteMessage(record, ts, Tip + 1));

            // A refund that names no destination, or whose votes do not sign it under this reason, is refused.
            await RefusedInBlock(RefundNaming(burn, ThreeLocksBurn, VBTCBridgeRefundState.NoUnlockPlanReason, null), "names the VFX destination");
            await RefusedInBlock(RefundNaming(burn, ThreeLocksBurn, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address, plainVotes: true), "Caster consensus votes rejected");
            await RefusedInBlock(RefundNaming(burn, ThreeLocksBurn, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address, votedDestination: fresh.Address), "Caster consensus votes rejected");

            // The handler's refund is taken by the chain once, and records the reason.
            var sent = await HandlerSendsTheRefund(record);
            await Mine(sent);
            var recorded = VBTCBridgeRefundState.Get(burn)!;
            Assert.Equal(VBTCBridgeRefundState.NoUnlockPlanReason, recorded.Reason);
            Assert.Equal(ThreeLocksBurn, recorded.AmountSats);
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(burn));
            await RefusedInBlock(RefundNaming(burn, ThreeLocksBurn, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), "already redeemed");
        }

        /// <summary>
        /// A refund for the vaults' minimums is refused whenever a plan exists: an honest payable burn on the same three
        /// locks (24,000 sats: two locks whole), the same 26,000 to the vaults' owner (no share minimum there), and a burn
        /// the locks cannot pay even without the minimums (40,000 on 36,000), which waits for liquidity as before. A burn
        /// below the smallest position keeps its own reason.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ARefundForTheVaultsMinimums_IsRefusedWhileAPlanExists_OrWhenThePoolIsShort()
        {
            using var gates = new UnplannableGates();
            await StartWithVaultMinimums();
            for (var i = 0; i < 3; i++) await VaultWithOneLock(ThinLock);
            Globals.UnplannableBurnRefundHeight = Tip + 1;
            var fresh = NewKey();

            const long payable = 24_000;
            var plan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(payable / 100_000_000M, Tip + 1, fresh.Address);
            Assert.NotNull(plan);
            var (ok, why) = await Verify(VotedPoolUnlock(fresh, plan!.Select(a => (a.LockId, a.SmartContractUID, a.UnlockAmount)).ToArray()), Tip + 1);
            Assert.True(ok, why);
            Assert.Null(BurnExitConsensusService.RefundReasonFor(VfxExitRecord(NewBurn(), payable, fresh.Address), Tip + 1));
            await RefusedInBlock(RefundNaming(NewBurn(), payable, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), "A pool unlock can pay");

            Assert.NotNull(BridgePoolUnlockService.ComputeUnlockAllocationPlan(ThreeLocksBurn / 100_000_000M, Tip + 1, Minter.Address));
            Assert.Null(BurnExitConsensusService.RefundReasonFor(VfxExitRecord(NewBurn(), ThreeLocksBurn, Minter.Address), Tip + 1));
            await RefusedInBlock(RefundNaming(NewBurn(), ThreeLocksBurn, VBTCBridgeRefundState.NoUnlockPlanReason, Minter.Address), "A pool unlock can pay");

            const long beyondThePool = 40_000;
            var shortRecord = VfxExitRecord(NewBurn(), beyondThePool, fresh.Address);
            Assert.Null(BurnExitConsensusService.RefundReasonFor(shortRecord, Tip + 1));
            await RefusedInBlock(RefundNaming(shortRecord.BaseBurnTxHash, beyondThePool, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), "cannot pay it at all");

            // Votes for this refund count for no other reason that names a destination: carried under the reason for a
            // Bitcoin destination that is no address, they are refused, and the planner is not passed by.
            await RefusedInBlock(RefundNaming(NewBurn(), payable, VBTCBridgeRefundState.UnpayableBtcDestinationReason, fresh.Address,
                votedReason: VBTCBridgeRefundState.NoUnlockPlanReason), "Caster consensus votes rejected");

            var small = VfxExitRecord(NewBurn(), BelowSmallestPosition, fresh.Address);
            Assert.Equal(VBTCBridgeRefundState.BelowSmallestPositionReason, BurnExitConsensusService.RefundReasonFor(small, Tip + 1));
            await RefusedInBlock(RefundNaming(small.BaseBurnTxHash, BelowSmallestPosition, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), "refunded for that reason");
        }

        /// <summary>
        /// Locks of 60,000 and 50,000 sats on two watched vaults, and a 109,999-sat exit to VFX to a fresh address: every
        /// split leaves one lock a single satoshi, under the lock minimum, so no plan keeps it, though the locks hold
        /// 110,000. From the height it is refunded; below it the unlock fails and a refund is refused, as before. The whole
        /// 110,000 is still unlocked, not refunded.
        /// </summary>
        [Fact]
        public async Task AnExitToVfxThatWouldLeaveALockUnderTheMinimum_IsRefunded_FromTheHeight()
        {
            using var gates = new UnplannableGates();
            await StartWithVaultMinimums();
            await VaultWithOneLock(60_000);
            await VaultWithOneLock(50_000);
            Globals.VaultRemainderMinimumHeight = Tip + 1;
            var fresh = NewKey();
            const long sats = 109_999;
            Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(sats / 100_000_000M, Tip + 1, fresh.Address));
            var burn = NewBurn();

            Globals.UnplannableBurnRefundHeight = Tip + 2;
            var unlock = VfxExitRecord(burn, sats, fresh.Address);
            Assert.Null(BurnExitConsensusService.RefundReasonFor(unlock, Tip + 1));
            HoldVotesForTheRoundNow(unlock);
            await BurnExitConsensusService.ExecuteExitTransaction(unlock);
            Assert.Equal(BurnExitConsensusService.BurnExitStatus.Failed, unlock.Status);
            await RefusedInBlock(RefundNaming(burn, sats, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), "is not refunded for the reason");

            Globals.UnplannableBurnRefundHeight = Tip + 1;
            var record = VfxExitRecord(burn, sats, fresh.Address);
            Assert.Equal(VBTCBridgeRefundState.NoUnlockPlanReason, BurnExitConsensusService.RefundReasonFor(record, Tip + 1));
            await Mine(await HandlerSendsTheRefund(record));
            Assert.Equal(VBTCBridgeRefundState.NoUnlockPlanReason, VBTCBridgeRefundState.Get(burn)!.Reason);

            const long whole = 110_000;
            Assert.NotNull(BridgePoolUnlockService.ComputeUnlockAllocationPlan(whole / 100_000_000M, Tip + 1, fresh.Address));
            Assert.Null(BurnExitConsensusService.RefundReasonFor(VfxExitRecord(NewBurn(), whole, fresh.Address), Tip + 1));
            await RefusedInBlock(RefundNaming(NewBurn(), whole, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), "A pool unlock can pay");
        }
        /// <summary>
        /// One watched vault with 32 locks of 10,000 sats and locks of 7,500 and 7,499, all of the same time, and a
        /// 14,999-sat exit to VFX under the lock minimum: only the two small locks drawn whole pay it, and the search over
        /// small locks takes the first 32, so the order of locks of the same time decides whether a plan is found. The
        /// caster's plan and the refund rule read that order the same way (lock height, then id; never the store's order):
        /// locked first, the two small locks are planned and the burn is not refunded; locked last, no plan is found and the
        /// burn is refunded. Their ids sort after the others', so a plan in the store's order would differ. With every lock
        /// at one height too, the ids decide, and the verdict is the same whichever were locked first.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task LocksOfTheSameTime_AreReadInOneOrder_ByTheCastersPlanAndTheRefundRule(bool smallLockedFirst, bool oneHeight)
        {
            using var gates = new UnplannableGates();
            await StartWithVaultMinimums();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var small = new[] { ("z0", 7_500L), ("z1", 7_499L) };
            var large = Enumerable.Range(0, 32).Select(i => ($"m{i:D2}", 10_000L)).ToArray();
            foreach (var (id, sats) in smallLockedFirst ? small.Concat(large) : large.Concat(small))
                await Lock(vault.Uid, sats / 100_000_000M, id: id);
            var first = VBTCBridgeLockState.GetByLockId("m00")!;
            foreach (var (id, _) in small.Concat(large))
            {
                var rec = VBTCBridgeLockState.GetByLockId(id)!;
                rec.LockTimestamp = first.LockTimestamp;
                if (oneHeight) rec.LockBlockHeight = first.LockBlockHeight;
                VBTCBridgeLockState.GetCollection().Update(rec);
            }
            Globals.VaultRemainderMinimumHeight = Tip + 1;
            Globals.UnplannableBurnRefundHeight = Tip + 1;
            var fresh = NewKey();
            const long sats14999 = 14_999;
            var burn = NewBurn();
            var record = VfxExitRecord(burn, sats14999, fresh.Address);
            var plan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(sats14999 / 100_000_000M, Tip + 1, fresh.Address);
            var reason = BurnExitConsensusService.RefundReasonFor(record, Tip + 1);
            var planned = smallLockedFirst && !oneHeight;
            Assert.Equal(planned, plan != null);
            if (planned)
            {
                Assert.Equal(new[] { "z0", "z1" }, plan!.Select(a => a.LockId).OrderBy(x => x, StringComparer.Ordinal));
                var (ok, why) = await Verify(VotedPoolUnlock(fresh, plan.Select(a => (a.LockId, a.SmartContractUID, a.UnlockAmount)).ToArray()), Tip + 1);
                Assert.True(ok, why);
                Assert.Null(reason);
                await RefusedInBlock(RefundNaming(burn, sats14999, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), "A pool unlock can pay");
            }
            else
            {
                Assert.Equal(VBTCBridgeRefundState.NoUnlockPlanReason, reason);
                var (ok, why) = await Verify(RefundNaming(burn, sats14999, VBTCBridgeRefundState.NoUnlockPlanReason, fresh.Address), Tip + 1);
                Assert.True(ok, why);
            }
        }
    }
}
