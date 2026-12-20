using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BridgeBurnOutcomeHeight the exit and unlock planners decide whether a burn may be refunded (NO_EXIT_PLAN,
    /// NO_UNLOCK_PLAN: BridgeBurnRefundRules.NoPlanCanPay), so what they plan is consensus. These vectors pin their answers on
    /// one pool for a spread of amounts: any change to either planner fails here, so it is made behind a height of its own
    /// rather than changing what refunds are valid on nodes that run it.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>The planners' answers, as pinned (vaults and locks named by the order they were made).</summary>
        private const string PlannerVectors =
            "exit 0.0002: none; none=True; unlock 0.0002: v0l0=20000; none=False\n" +
            "exit 0.00026: v1l1=26000; none=False; unlock 0.00026: v1l1=26000; none=False\n" +
            "exit 0.0005: v1l1=50000; none=False; unlock 0.0005: v1l1=50000; none=False\n" +
            "exit 0.00095186: v3l4=95186; none=False; unlock 0.00095186: v3l4=95186; none=False\n" +
            "exit 0.001: v3l4=100000; none=False; unlock 0.001: v3l4=100000; none=False\n" +
            "exit 0.0013: v3l4=130000; none=False; unlock 0.0013: v3l4=130000; none=False\n" +
            "exit 0.0035: v3l4=350000; none=False; unlock 0.0035: v3l4=350000; none=False\n" +
            "exit 0.006: v0l0=35000 v1l1=60000 v1l2=20000 v3l4=485000; none=False; unlock 0.006: v0l0=35000 v1l1=60000 v1l2=20000 v3l4=485000; none=False\n" +
            "exit 0.0066: v0l0=35000 v1l1=60000 v1l2=20000 v2l3=35000 v3l4=500000 v3l5=10000; none=False; unlock 0.0066: v0l0=35000 v1l1=60000 v1l2=20000 v2l3=35000 v3l4=500000 v3l5=10000; none=False\n" +
            "exit 0.0067: none; none=True; unlock 0.0067: none; none=True\n";

        [Fact]
        public async Task ThePlanners_AnswerAsPinned_SoAChangeToThemIsGated()
        {
            var prior = (Globals.BridgeBurnBindingHeight, Globals.VaultMinimumPositionHeight, Globals.VaultRemainderMinimumHeight, Globals.BridgeBurnOutcomeHeight);
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = Tip + 1;
                Globals.VaultMinimumPositionHeight = Tip + 1;
                Globals.VaultRemainderMinimumHeight = Tip + 1;
                Globals.BridgeBurnOutcomeHeight = Tip + 1;
                var vaults = new List<string>();
                var locks = new List<string>();
                foreach (var amounts in new[] { new[] { 0.00035M }, new[] { 0.0006M, 0.0002M }, new[] { 0.00035M }, new[] { 0.005M, 0.0001M } })
                {
                    var v = await CreateVault(Tip + 1);
                    await Deposit(v.Script, 2_000_000);
                    vaults.Add(v.Uid);
                    foreach (var amount in amounts) locks.Add(await Lock(v.Uid, amount));
                }
                var height = Tip + 1;
                string Plan(List<PoolUnlockAllocation>? plan) => plan == null ? "none"
                    : string.Join(" ", plan.OrderBy(x => vaults.IndexOf(x.SmartContractUID)).ThenBy(x => locks.IndexOf(x.LockId))
                        .Select(x => $"v{vaults.IndexOf(x.SmartContractUID)}l{locks.IndexOf(x.LockId)}={(long)(x.UnlockAmount * 100_000_000M)}"));
                var seen = new StringBuilder();
                foreach (var amount in new[] { 0.0002M, 0.00026M, 0.0005M, 0.00095186M, 0.001M, 0.0013M, 0.0035M, 0.006M, 0.0066M, 0.0067M })
                {
                    var text = amount.ToString(System.Globalization.CultureInfo.InvariantCulture);   // whatever the runner's culture
                    seen.Append($"exit {text}: {Plan(BridgePoolUnlockService.ComputeExitAllocationPlan(amount, null, height, BtcDest))};");
                    seen.Append($" none={BridgePoolUnlockService.NoExitPlanOnChain(amount, height, BtcDest)};");
                    seen.Append($" unlock {text}: {Plan(BridgePoolUnlockService.ComputeUnlockAllocationPlan(amount, height, Minter.Address))};");
                    seen.Append($" none={BridgePoolUnlockService.NoUnlockPlanOnChain(amount, height, Minter.Address)}\n");
                }
                Assert.Equal(PlannerVectors, seen.ToString());
            }
            finally { (Globals.BridgeBurnBindingHeight, Globals.VaultMinimumPositionHeight, Globals.VaultRemainderMinimumHeight, Globals.BridgeBurnOutcomeHeight) = prior; }
        }
    }
}
