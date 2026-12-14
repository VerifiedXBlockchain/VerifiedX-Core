using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.VaultRemainderMinimumHeight what a watched vault's smallest position (BtcVaultLedger.MinPositionBtc)
    /// asks of a single debit also holds for what is left after a block: a bridge allocation draws a lock on a watched vault
    /// whole or leaves it at least the minimum (an open lock keeps its owner on the vault's ledger), in validation and in the
    /// casters' plans alike; and a pool unlock's credit counts in what the block's other transactions leave its holder, so
    /// the holder ends the block with nothing or at least the minimum in either order. Below the height both are judged as
    /// before.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private const decimal OneSat = 0.00000001M;

        /// <summary>A pool unlock the committee voted for, crediting <paramref name="to"/> from the given locks.</summary>
        private VfxTx VotedPoolUnlock(V to, params (string LockId, string Vault, decimal Amount)[] allocations)
        {
            var burn = NewBurn();
            var total = allocations.Sum(a => a.Amount);
            var sats = (long)(total * 100_000_000M);
            var ts = TimeUtil.GetTime();
            return SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
            {
                Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = burn, VfxDestinationAddress = to.Address,
                TotalAmount = total, TotalAmountSats = sats,
                Allocations = allocations.Select(a => new PoolUnlockAllocation { LockId = a.LockId, SmartContractUID = a.Vault, UnlockAmount = a.Amount }).ToList(),
                CasterConsensusVotes = Signers.Select(v => new CasterConsensusVote
                {
                    CasterAddress = v.Address, BaseBurnTxHash = burn, BurnType = "POOL_EXIT", Timestamp = ts,
                    Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BridgeCasterConsensus.BuildBoundVoteMessage(burn, "POOL_EXIT", sats, to.Address, ts), v.Key, v.Pub),
                }).ToList(),
            }, free: true);
        }

        /// <summary>An exit to Bitcoin the committee voted for, drawing on the given locks.</summary>
        private VfxTx VotedExit(params (string LockId, string Vault, decimal Amount)[] allocations)
        {
            var burn = NewBurn();
            var data = Newtonsoft.Json.Linq.JObject.Parse(Exit(burn, BtcDest, allocations).Data);
            var sats = (long)(allocations.Sum(a => a.Amount) * 100_000_000M);
            var ts = TimeUtil.GetTime();
            data["CasterConsensusVotes"] = Newtonsoft.Json.Linq.JArray.FromObject(Signers.Select(v => new CasterConsensusVote
            {
                CasterAddress = v.Address, BaseBurnTxHash = burn, BurnType = "BTC_EXIT", Timestamp = ts,
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BridgeCasterConsensus.BuildBoundVoteMessage(burn, "BTC_EXIT", sats, BtcDest, ts), v.Key, v.Pub),
            }));
            return SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true);
        }

        /// <summary>Whether a plan leaves any lock it draws with at least a satoshi and less than the minimum.</summary>
        private static bool LeavesALockBelowTheMinimum(IEnumerable<PoolUnlockAllocation> plan) =>
            plan.Any(a => VBTCBridgeLockState.GetByLockId(a.LockId)!.RemainingAmount - a.UnlockAmount is var left && left >= OneSat && left < BtcVaultLedger.MinPositionBtc);

        [Fact]
        public async Task FromTheHeight_ABridgeDrawTakesALockOnAWatchedVaultWhole_OrLeavesItTheMinimum()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            var gate = Globals.VaultRemainderMinimumHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                await Mine(Transfer(vault.Uid, 0.003M));
                var lockId = await Lock(vault.Uid, 0.003M, from: _holder);   // a holder's whole position, locked for the bridge
                var almostAll = 0.003M - OneSat;                             // would leave the lock one satoshi

                // Unset, and below the height: a draw may leave a lock any remainder, as before.
                Globals.VaultRemainderMinimumHeight = long.MaxValue;
                var (ok, why) = await Verify(VotedPoolUnlock(Minter, (lockId, vault.Uid, almostAll)), Tip + 1);
                Assert.True(ok, why);
                (ok, why) = await Verify(VotedExit((lockId, vault.Uid, almostAll)), Tip + 1);
                Assert.True(ok, why);
                Globals.VaultRemainderMinimumHeight = Tip + 2;
                (ok, why) = await Verify(VotedPoolUnlock(Minter, (lockId, vault.Uid, almostAll)), Tip + 1);
                Assert.True(ok, why);

                // At the height and above, an unlock back to VFX and an exit to Bitcoin alike are refused.
                foreach (var height in new[] { Tip + 2, Tip + 500 })
                {
                    await RefusedInBlock(VotedPoolUnlock(Minter, (lockId, vault.Uid, almostAll)), "a lock there is drawn whole or keeps at least 0.0001", height);
                    await RefusedInBlock(VotedExit((lockId, vault.Uid, almostAll)), "a lock there is drawn whole or keeps at least 0.0001", height);
                }

                // Drawing it whole, or leaving it the minimum, is paid as before.
                foreach (var draw in new[] { 0.003M, 0.003M - BtcVaultLedger.MinPositionBtc })
                {
                    (ok, why) = await Verify(VotedPoolUnlock(Minter, (lockId, vault.Uid, draw)), Tip + 2);
                    Assert.True(ok, why);
                    (ok, why) = await Verify(VotedExit((lockId, vault.Uid, draw)), Tip + 2);
                    Assert.True(ok, why);
                }
            }
            finally
            {
                Globals.VaultRemainderMinimumHeight = gate;
                Globals.BridgeBurnBindingHeight = priorBinding;
            }
        }

        [Fact]
        public async Task FromTheHeight_TheCastersPlansTakeALockOnAWatchedVaultWhole_OrLeaveItTheMinimum()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            var gate = Globals.VaultRemainderMinimumHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                await Mine(Transfer(vault.Uid, 0.003M));
                var first = await Lock(vault.Uid, 0.003M, from: _holder);
                var second = await Lock(vault.Uid, 0.002M);
                InQueueOrder(first, second);

                // Below the height the queue's plan draws the first lock down to a satoshi.
                Globals.VaultRemainderMinimumHeight = long.MaxValue;
                var unlockPlan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.003M - OneSat, Tip + 1, Minter.Address);
                Assert.True(LeavesALockBelowTheMinimum(unlockPlan!));
                Assert.NotNull(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.005M - OneSat, Tip + 1, Minter.Address));

                // From it the first lock keeps the minimum and the rest comes from the next; each plan is one a block takes.
                Globals.VaultRemainderMinimumHeight = Tip + 1;
                unlockPlan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.003M - OneSat, Tip + 1, Minter.Address);
                Assert.NotNull(unlockPlan);
                Assert.Equal(0.003M - OneSat, unlockPlan!.Sum(a => a.UnlockAmount));
                Assert.False(LeavesALockBelowTheMinimum(unlockPlan));
                var (ok, why) = await Verify(VotedPoolUnlock(Minter, unlockPlan.Select(a => (a.LockId, a.SmartContractUID, a.UnlockAmount)).ToArray()), Tip + 1);
                Assert.True(ok, why);

                var exitPlan = BridgePoolUnlockService.ComputeExitAllocationPlan(0.003M - OneSat, null, Tip + 1, BtcDest);
                Assert.NotNull(exitPlan);
                Assert.Equal(0.003M - OneSat, exitPlan!.Sum(a => a.UnlockAmount));
                Assert.False(LeavesALockBelowTheMinimum(exitPlan));
                (ok, why) = await Verify(VotedExit(exitPlan.Select(a => (a.LockId, a.SmartContractUID, a.UnlockAmount)).ToArray()), Tip + 1);
                Assert.True(ok, why);

                // A burn that cannot be drawn without leaving a lock a satoshi is not planned (both locks less a satoshi).
                Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.005M - OneSat, Tip + 1, Minter.Address));
                Assert.Null(BridgePoolUnlockService.ComputeExitAllocationPlan(0.005M - OneSat, null, Tip + 1, BtcDest));
                // Everything, or leaving a lock the minimum, is.
                Assert.NotNull(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.005M, Tip + 1, Minter.Address));
                Assert.NotNull(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.005M - BtcVaultLedger.MinPositionBtc, Tip + 1, Minter.Address));

                // A transaction waiting in the mempool draws a satoshi of the first lock. Taking the rest of it whole would
                // leave that satoshi if the waiting one is not mined, so the plan stays one the committed locks take.
                var priorDraws = BridgePoolUnlockService.PendingDraws;
                try
                {
                    BridgePoolUnlockService.PendingDraws = _ => new Dictionary<string, decimal?>(StringComparer.Ordinal) { [BridgeIntraBlockGuard.NormalizeLockId(first)] = OneSat };
                    var around = BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.003M - OneSat, Tip + 1, Minter.Address);
                    Assert.NotNull(around);
                    Assert.False(LeavesALockBelowTheMinimum(around!));
                }
                finally { BridgePoolUnlockService.PendingDraws = priorDraws; }
            }
            finally
            {
                Globals.VaultRemainderMinimumHeight = gate;
                Globals.BridgeBurnBindingHeight = priorBinding;
            }
        }

        /// <summary>
        /// Locks of 0.0001, 0.0003 and 0.0001 in that order and a burn of 0.00035: the walk took the first whole, cut the
        /// second to leave the minimum, and could not take the third (it would keep half the minimum), while 0.0001,
        /// 0.00015 and 0.0001 pay it with every lock drawn whole or keeping the minimum.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ABurnThatCanBePaidKeepingTheMinimum_IsPlanned_WhenTheWalkComesUpShort()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            var gate = Globals.VaultRemainderMinimumHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var a = await Lock(vault.Uid, 0.0001M);
                var b = await Lock(vault.Uid, 0.0003M);
                var c = await Lock(vault.Uid, 0.0001M);
                InQueueOrder(a, b, c);
                Globals.VaultRemainderMinimumHeight = Tip + 1;

                var plan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00035M, Tip + 1, Minter.Address);
                Assert.NotNull(plan);
                Assert.Equal(0.00035M, plan!.Sum(x => x.UnlockAmount));
                Assert.False(LeavesALockBelowTheMinimum(plan));
                Assert.Equal(new[] { (a, 0.0001M), (b, 0.00015M), (c, 0.0001M) }, plan.Select(x => (x.LockId, x.UnlockAmount)).OrderBy(x => x.LockId == a ? 0 : x.LockId == b ? 1 : 2));
                var (ok, why) = await Verify(VotedPoolUnlock(Minter, plan.Select(x => (x.LockId, x.SmartContractUID, x.UnlockAmount)).ToArray()), Tip + 1);
                Assert.True(ok, why);
                // The same pool plans the same way every time.
                Assert.Equal(plan.Select(x => (x.LockId, x.UnlockAmount)), BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00035M, Tip + 1, Minter.Address)!.Select(x => (x.LockId, x.UnlockAmount)));
            }
            finally
            {
                Globals.VaultRemainderMinimumHeight = gate;
                Globals.BridgeBurnBindingHeight = priorBinding;
            }
        }

        /// <summary>
        /// Vault A with one lock of 60,000 sats and vault B with one of 50,000, and an unlock of 65,000 to a fresh address
        /// (each vault's share at least the minimum, 10,000). With A first in the queue the plan took A whole and 5,000 of B;
        /// lifting B to 10,000 by taking 5,000 back from A would leave A's lock 5,000, which consensus refuses, so no plan
        /// was made and the burn, too large to refund, was neither paid nor refunded. A's lock now keeps the minimum and B
        /// takes the rest: planned in either order, and the plan is one a block takes. An exit to Bitcoin is lifted the same
        /// way.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ALiftedVaultIsPaidFromALockThatKeepsTheMinimum_InEitherQueueOrder()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            var positions = Globals.VaultMinimumPositionHeight;
            var gate = Globals.VaultRemainderMinimumHeight;
            try
            {
                Globals.VaultMinimumPositionHeight = H1;
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = 1;
                var a = await CreateVault(H1 + 1);
                var b = await CreateVault(H1 + 2);
                await Deposit(a.Script, 1_000_000);
                await Deposit(b.Script, 1_000_000);
                var a1 = await Lock(a.Uid, 0.0006M);
                var b1 = await Lock(b.Uid, 0.0005M);
                var fresh = NewKey();
                Globals.VaultRemainderMinimumHeight = Tip + 1;
                Assert.Equal(BtcVaultLedger.MinPositionBtc, BtcVaultLedger.UnlockShareMinimum(a.Uid, fresh.Address, Tip + 1));
                Assert.Equal(BtcVaultLedger.MinPositionBtc, BtcVaultLedger.UnlockShareMinimum(b.Uid, fresh.Address, Tip + 1));

                // An exit whose walk gives B 5,000 under the smallest part: A first, A whole and the rest of B.
                var exitSats = 60_000 + BtcWithdrawals.MinExitPartSats - 5_000;
                Assert.True(exitSats > 60_000 && BtcWithdrawals.MinExitPartSats + 5_000 <= 40_000, "neither vault pays alone, and B's lock keeps the minimum after the lift");
                var exitBtc = exitSats / 100_000_000M;

                foreach (var order in new[] { new[] { a1, b1 }, new[] { b1, a1 } })
                {
                    InQueueOrder(order);
                    var described = order[0] == a1 ? "A first" : "B first";

                    var plan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00065M, Tip + 1, fresh.Address);
                    Assert.True(plan != null, $"{described}: no unlock plan");
                    Assert.Equal(65_000, Sats(plan!, a.Uid) + Sats(plan!, b.Uid));
                    Assert.True(Sats(plan!, a.Uid) >= 10_000 && Sats(plan!, b.Uid) >= 10_000, described);
                    Assert.False(LeavesALockBelowTheMinimum(plan!), described);
                    var (ok, why) = await Verify(VotedPoolUnlock(fresh, plan!.Select(x => (x.LockId, x.SmartContractUID, x.UnlockAmount)).ToArray()), Tip + 1);
                    Assert.True(ok, $"{described}: {why}");

                    var exitPlan = BridgePoolUnlockService.ComputeExitAllocationPlan(exitBtc, null, Tip + 1, BtcDest);
                    Assert.True(exitPlan != null, $"{described}: no exit plan");
                    Assert.Equal(exitSats, Sats(exitPlan!, a.Uid) + Sats(exitPlan!, b.Uid));
                    Assert.True(Sats(exitPlan!, a.Uid) >= BtcWithdrawals.MinExitPartSats && Sats(exitPlan!, b.Uid) >= BtcWithdrawals.MinExitPartSats, described);
                    Assert.False(LeavesALockBelowTheMinimum(exitPlan!), described);
                    (ok, why) = await Verify(VotedExit(exitPlan!.Select(x => (x.LockId, x.SmartContractUID, x.UnlockAmount)).ToArray()), Tip + 1);
                    Assert.True(ok, $"{described}: {why}");
                }

                // A first, the lifted plans keep A's lock exactly the minimum.
                InQueueOrder(a1, b1);
                Assert.Equal(50_000, Sats(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00065M, Tip + 1, fresh.Address)!, a.Uid));
                Assert.Equal(50_000, Sats(BridgePoolUnlockService.ComputeExitAllocationPlan(exitBtc, null, Tip + 1, BtcDest)!, a.Uid));
                // What neither order can pay keeping every minimum is still not planned: both locks less a satoshi.
                Assert.Null(BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.0011M - OneSat, Tip + 1, fresh.Address));
            }
            finally
            {
                Globals.VaultRemainderMinimumHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
                Globals.BridgeBurnBindingHeight = priorBinding;
            }
        }

        /// <summary>
        /// Vault A with a lock of 60,000 sats, vault B with locks of 20,000 and 10,000, and an unlock of 65,000 to a fresh
        /// address. In queue order A, B 20,000, B 10,000 the plan took A whole and 5,000 of B's first lock; A's lock gives
        /// 10,000 back to keep the minimum, and B, lock by lock, could top its first lock up only 5,000 more (to keep the
        /// minimum) and draw nothing of its second without leaving it 5,000, so no plan was made. B's second lock is taken
        /// whole instead. Planned in every queue order of the three locks, and each plan is one a block takes.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AShortVaultTakesWhatItIsGivenOnAnyOfItsLocks_InEveryQueueOrder()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            var positions = Globals.VaultMinimumPositionHeight;
            var gate = Globals.VaultRemainderMinimumHeight;
            try
            {
                Globals.VaultMinimumPositionHeight = H1;
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = 1;
                var a = await CreateVault(H1 + 1);
                var b = await CreateVault(H1 + 2);
                await Deposit(a.Script, 1_000_000);
                await Deposit(b.Script, 1_000_000);
                var a1 = await Lock(a.Uid, 0.0006M);
                var b1 = await Lock(b.Uid, 0.0002M);
                var b2 = await Lock(b.Uid, 0.0001M);
                var fresh = NewKey();
                Globals.VaultRemainderMinimumHeight = Tip + 1;
                var names = new Dictionary<string, string> { [a1] = "A 60,000", [b1] = "B 20,000", [b2] = "B 10,000" };

                var orders = new[]
                {
                    new[] { a1, b1, b2 }, new[] { b2, b1, a1 },   // the reported order and its reverse
                    new[] { a1, b2, b1 }, new[] { b1, b2, a1 }, new[] { b1, a1, b2 }, new[] { b2, a1, b1 },
                };
                foreach (var order in orders)
                {
                    InQueueOrder(order);
                    var described = string.Join(", ", order.Select(id => names[id]));
                    var plan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(0.00065M, Tip + 1, fresh.Address);
                    Assert.True(plan != null, $"{described}: no unlock plan");
                    Assert.Equal(65_000, Sats(plan!, a.Uid) + Sats(plan!, b.Uid));
                    Assert.True(Sats(plan!, a.Uid) >= 10_000 && Sats(plan!, b.Uid) >= 10_000, described);
                    Assert.Equal(plan!.Count, plan.Select(x => x.LockId).Distinct().Count());
                    Assert.False(LeavesALockBelowTheMinimum(plan), described);
                    var (ok, why) = await Verify(VotedPoolUnlock(fresh, plan.Select(x => (x.LockId, x.SmartContractUID, x.UnlockAmount)).ToArray()), Tip + 1);
                    Assert.True(ok, $"{described}: {why}");
                }
            }
            finally
            {
                Globals.VaultRemainderMinimumHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
                Globals.BridgeBurnBindingHeight = priorBinding;
            }
        }

        /// <summary>
        /// Whether some draw on these locks pays <paramref name="amount"/> sats with every watched lock drawn whole or left at
        /// least the minimum: every lock untouched, whole or drawn in part (at least a satoshi; a watched lock at most what
        /// it holds above the minimum), tried exhaustively.
        /// </summary>
        private static bool PayableKeepingTheMinimum(IReadOnlyList<(long Sats, bool Watched)> locks, long amount)
        {
            const long minimum = 10_000;
            var ways = 1;
            for (var i = 0; i < locks.Count; i++) ways *= 3;
            for (var way = 0; way < ways; way++)
            {
                long least = 0, most = 0;
                var w = way;
                var possible = true;
                foreach (var (sats, isWatched) in locks)
                {
                    var mode = w % 3; w /= 3;
                    if (mode == 1) { least += sats; most += sats; }
                    else if (mode == 2)
                    {
                        var cap = isWatched ? sats - minimum : sats;
                        if (cap < 1) { possible = false; break; }
                        least += 1; most += cap;
                    }
                }
                if (possible && least <= amount && amount <= most) return true;
            }
            return false;
        }

        /// <summary>
        /// The casters' unlock plan finds a plan whenever one exists that keeps every watched lock whole or at the minimum,
        /// over pools of up to six locks on two vaults (one watched, the other watched or not), lock sizes around the minimum,
        /// and burns from small to the whole pool, checked against an exhaustive search; and every plan it makes is one
        /// consensus takes.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_TheUnlockPlanIsFound_WheneverOneKeepsTheMinimum_InSmallPoolsSearchedExhaustively()
        {
            var gate = Globals.VaultRemainderMinimumHeight;
            try
            {
                await Start();
                var watchedA = await CreateVault(Tip + 1);
                await Deposit(watchedA.Script, 1_000_000);
                var watchedB = await CreateVault(Tip + 1);
                await Deposit(watchedB.Script, 1_000_000);
                var older = "0123456789abcdef0123456789abcdef:1790600000";
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = older, ContractData = VbtcTestContracts.VbtcV2ContractData, MinterAddress = Minter.Address, OwnerAddress = Minter.Address });
                Assert.True(BtcAttestBalance.IsAttestedVault(watchedA.Uid));
                Assert.False(BtcAttestBalance.IsAttestedVault(older));
                Globals.VaultRemainderMinimumHeight = Tip + 1;

                var sizes = new long[] { 3_000, 10_000, 12_000, 15_000, 20_000, 25_000, 40_000 };
                var random = new Random(849);
                var misses = new List<string>();
                var plans = 0;
                for (var pool = 0; pool < 250; pool++)
                {
                    var other = pool % 2 == 0 ? watchedB.Uid : older;
                    var count = 1 + random.Next(6);
                    var drawn = Enumerable.Range(0, count).Select(_ => (Sats: sizes[random.Next(sizes.Length)], Vault: random.Next(2) == 0 ? watchedA.Uid : other)).ToList();
                    var collection = VBTCBridgeLockState.GetCollection();
                    collection.DeleteAll();
                    var t = TimeUtil.GetTime();
                    for (var i = 0; i < drawn.Count; i++)
                        collection.Insert(new VBTCBridgeLockState
                        {
                            LockId = $"p{pool}-l{i}", SmartContractUID = drawn[i].Vault, OwnerAddress = Minter.Address,
                            Amount = drawn[i].Sats / 100_000_000M, AmountSats = drawn[i].Sats, EvmDestination = "0x" + new string('a', 40), LockTimestamp = t + i,
                        });
                    var shape = drawn.Select(d => (d.Sats, Watched: d.Vault != older)).ToList();
                    var total = drawn.Sum(d => d.Sats);
                    var burns = new long[] { 1_000, 5_000, 10_000, 15_000, 20_000, 25_000, 35_000, total - 10_000, total - 5_000, total - 1, total }
                        .Where(b => b > 0 && b <= total).Distinct();
                    foreach (var burn in burns)
                    {
                        var plan = BridgePoolUnlockService.ComputeUnlockAllocationPlan(burn / 100_000_000M, Tip + 1, Minter.Address);
                        var payable = PayableKeepingTheMinimum(shape, burn);
                        var described = $"pool {string.Join(",", shape.Select(x => $"{x.Sats}{(x.Watched ? "w" : "u")}"))} burn {burn}";
                        if (plan == null)
                        {
                            if (payable) misses.Add(described);
                            continue;
                        }
                        plans++;
                        Assert.True(payable, "a plan where none keeps the minimum: " + described);
                        Assert.Equal(burn / 100_000_000M, plan.Sum(a => a.UnlockAmount));
                        Assert.Equal(plan.Count, plan.Select(a => a.LockId).Distinct().Count());
                        foreach (var a in plan)
                        {
                            var held = VBTCBridgeLockState.GetByLockId(a.LockId)!;
                            Assert.True(a.UnlockAmount > 0M && a.UnlockAmount <= held.RemainingAmount, described);
                            Assert.Null(BtcVaultLedger.LockRemainderRefusal(held, a.UnlockAmount));
                        }
                    }
                }
                Assert.True(misses.Count == 0, $"{misses.Count} payable burns not planned: " + string.Join("; ", misses.Take(10)));
                Assert.True(plans > 500, $"only {plans} plans made");
            }
            finally { Globals.VaultRemainderMinimumHeight = gate; }
        }

        /// <summary>
        /// A holder below the minimum (from before the minimum-position height) may send all it has. A pool unlock to it in
        /// the same block does not change that, in either order: the credit is counted only in what is left.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AHolderBelowTheMinimumSendsAllItHas_BesideAPoolUnlockToIt_InEitherOrder()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            var positions = Globals.VaultMinimumPositionHeight;
            var gate = Globals.VaultRemainderMinimumHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = 1;
                Globals.VaultMinimumPositionHeight = long.MaxValue;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var liquidity = await Lock(vault.Uid, 0.003M);
                await Mine(Transfer(vault.Uid, OneSat));                    // a satoshi position, from before the height
                Globals.VaultMinimumPositionHeight = H1;
                Globals.VaultRemainderMinimumHeight = Tip + 1;
                var other = NewKey();
                var sendAll = Transfer(vault.Uid, OneSat, from: _holder, to: other);
                var unlock = VotedPoolUnlock(_holder, (liquidity, vault.Uid, BtcVaultLedger.MinPositionBtc));
                (bool Ok, string Why) InBlockGuard(params VfxTx[] txs)
                {
                    var block = new SameBlockDebitGuard.State { BlockHeight = Tip + 1 };
                    (bool, string) last = (true, "");
                    foreach (var tx in txs) { last = SameBlockDebitGuard.TryRegister(tx, block); if (!last.Item1) break; }
                    return last;
                }

                var (ok, why) = await Verify(sendAll, Tip + 1);
                Assert.True(ok, why);
                (ok, why) = await Verify(unlock, Tip + 1);
                Assert.True(ok, why);
                (ok, why) = InBlockGuard(unlock, sendAll);
                Assert.True(ok, why);
                (ok, why) = InBlockGuard(sendAll, unlock);
                Assert.True(ok, why);
            }
            finally
            {
                Globals.VaultRemainderMinimumHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
                Globals.BridgeBurnBindingHeight = priorBinding;
            }
        }

        [Fact]
        public async Task FromTheHeight_AHolderEndsTheBlockWithNothingOrTheMinimum_WhenAPoolUnlockCreditsItBesideItsOwnTransfer()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            var positions = Globals.VaultMinimumPositionHeight;
            var gate = Globals.VaultRemainderMinimumHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = 1;
                Globals.VaultMinimumPositionHeight = H1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var liquidity = await Lock(vault.Uid, 0.003M);
                await Mine(Transfer(vault.Uid, 0.0003M));
                var other = NewKey();
                var sendAll = Transfer(vault.Uid, 0.0003M, from: _holder, to: other);
                VfxTx Unlock(decimal amount) => VotedPoolUnlock(_holder, (liquidity, vault.Uid, amount));
                var oneSat = Unlock(OneSat);
                (bool Ok, string Why) InBlockGuard(params VfxTx[] txs)
                {
                    var block = new SameBlockDebitGuard.State { BlockHeight = Tip + 1 };
                    (bool, string) last = (true, "");
                    foreach (var tx in txs) { last = SameBlockDebitGuard.TryRegister(tx, block); if (!last.Item1) break; }
                    return last;
                }

                // Each is a block's transaction on its own: the holder keeps 0.0003, so a satoshi more is no new position.
                Globals.VaultRemainderMinimumHeight = Tip + 1;
                var (ok, why) = await Verify(sendAll, Tip + 1);
                Assert.True(ok, why);
                (ok, why) = await Verify(oneSat, Tip + 1);
                Assert.True(ok, why);
                Assert.True(InBlockGuard(oneSat).Ok);

                // Below the height the two share a block, in either order, and leave the holder one satoshi.
                Globals.VaultRemainderMinimumHeight = long.MaxValue;
                Assert.True(InBlockGuard(sendAll, oneSat).Ok);
                Assert.True(InBlockGuard(oneSat, sendAll).Ok);

                // From it the block refuses the second, whichever comes first.
                Globals.VaultRemainderMinimumHeight = Tip + 1;
                (ok, why) = InBlockGuard(sendAll, oneSat);
                Assert.False(ok);
                Assert.StartsWith(SameBlockDebitGuard.MinimumPositionPrefix, why);
                (ok, why) = InBlockGuard(oneSat, sendAll);
                Assert.False(ok);
                Assert.StartsWith(SameBlockDebitGuard.MinimumPositionPrefix, why);
                // The producer leaves the unlock for a later block.
                Assert.Equal(new[] { sendAll.Hash }, SameBlockDebitGuard.DropSameBlockOverspends(new List<VfxTx> { sendAll, oneSat }).Select(t => t.Hash));

                // A credit that ends the block at the minimum or more shares it, in either order.
                Assert.True(InBlockGuard(sendAll, Unlock(BtcVaultLedger.MinPositionBtc)).Ok);
                Assert.True(InBlockGuard(Unlock(BtcVaultLedger.MinPositionBtc), sendAll).Ok);
                Assert.True(InBlockGuard(Unlock(0.0002M), Transfer(vault.Uid, 0.0003M, from: _holder, to: other)).Ok);
                // A credit never lifts a debit's own refusal: 0.00025 of 0.0003 leaves 0.00005 whatever the unlock adds.
                Assert.False(InBlockGuard(Unlock(0.0002M), Transfer(vault.Uid, 0.00025M, from: _holder, to: other)).Ok);
                // The vault's owner keeps no smallest position: a satoshi unlocked to it shares a block with its transfer.
                Assert.True(InBlockGuard(Transfer(vault.Uid, 0.0003M, to: other), VotedPoolUnlock(Minter, (liquidity, vault.Uid, OneSat))).Ok);
            }
            finally
            {
                Globals.VaultRemainderMinimumHeight = gate;
                Globals.VaultMinimumPositionHeight = positions;
                Globals.BridgeBurnBindingHeight = priorBinding;
            }
        }
    }
}
