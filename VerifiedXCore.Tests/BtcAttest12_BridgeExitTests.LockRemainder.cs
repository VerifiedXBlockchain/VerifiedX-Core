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
