using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BridgeBurnOutcomeHeight the exit planner finds a split under the lock minimum that moving a shortfall one way
    /// missed: three vaults of 35,000, 60,000 and 35,000 sats pay an exit of 95,186 with parts of at least 25,186 as
    /// 35,000, 25,186 and 35,000 (each 35,000 lock drawn whole). Below the height no plan is found, as before. The plan is
    /// one a block takes.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task FromTheHeight_AnExitIsPlannedAsAnExactSplit_WhereTheOneWayMoveFindsNone()
        {
            var prior = (Globals.BridgeBurnBindingHeight, Globals.VaultMinimumPositionHeight, Globals.VaultRemainderMinimumHeight, Globals.BridgeBurnOutcomeHeight);
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = Tip + 1;
                Globals.VaultMinimumPositionHeight = Tip + 1;
                Globals.VaultRemainderMinimumHeight = Tip + 1;
                var a = await CreateVault(Tip + 1);
                var b = await CreateVault(Tip + 1);
                var c = await CreateVault(Tip + 1);
                foreach (var v in new[] { a, b, c }) await Deposit(v.Script, 1_000_000);
                await Lock(a.Uid, 0.00035M);
                await Lock(b.Uid, 0.0006M);
                await Lock(c.Uid, 0.00035M);
                Assert.Equal(25_186, BtcWithdrawals.MinExitPartSats);
                const decimal exit = 0.00095186M;
                long Sats(System.Collections.Generic.List<PoolUnlockAllocation> plan, string vault) =>
                    (long)(plan.Where(x => x.SmartContractUID == vault).Sum(x => x.UnlockAmount) * 100_000_000M);

                Globals.BridgeBurnOutcomeHeight = Tip + 2;
                Assert.Null(BridgePoolUnlockService.ComputeExitAllocationPlan(exit, null, Tip + 1, BtcDest));      // below: none

                Globals.BridgeBurnOutcomeHeight = Tip + 1;
                var plan = BridgePoolUnlockService.ComputeExitAllocationPlan(exit, null, Tip + 1, BtcDest);
                Assert.NotNull(plan);
                Assert.Equal((35_000L, 25_186L, 35_000L), (Sats(plan!, a.Uid), Sats(plan!, b.Uid), Sats(plan!, c.Uid)));
                Assert.False(LeavesALockBelowTheMinimum(plan!));
                var (ok, why) = await Verify(VotedExit(plan!.Select(x => (x.LockId, x.SmartContractUID, x.UnlockAmount)).ToArray()), Tip + 1);
                Assert.True(ok, why);
            }
            finally { (Globals.BridgeBurnBindingHeight, Globals.VaultMinimumPositionHeight, Globals.VaultRemainderMinimumHeight, Globals.BridgeBurnOutcomeHeight) = prior; }
        }
    }
}
