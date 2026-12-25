using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block marks the locks it makes and draws on in this node's own record of them, if it made them. On a node that made
    /// very many, a block reads its own locks' records only, not all of them once for each lock.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task ABlocksLocksUnlocksAndExits_ReadOnlyTheirOwnRecords_OnANodeThatMadeManyLocks()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 5_000_000);
            var drawn = new List<string>();
            for (var i = 0; i < 6; i++) drawn.Add(await Lock(vault.Uid, 0.002M));
            PoolUnlockAllocation Part(string lockId) => new() { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = 0.002M };

            // This node made the locks drawn on but one, a lock that is mined now, and many others.
            var others = drawn[2];
            var made = Guid.NewGuid().ToString("N");
            foreach (var id in drawn.Where(id => id != others))
                Assert.True(BridgeLockRecord.Save(new BridgeLockRecord { LockId = id, SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, Status = BridgeLockStatus.Redeeming }));
            Assert.True(BridgeLockRecord.Save(new BridgeLockRecord { LockId = made, SmartContractUID = vault.Uid, OwnerAddress = Minter.Address }));
            OwnBridgeLockLookupTests.FillOwnLocks(400);

            var block = new[]
            {
                SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                    new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = made, Amount = 0.002M, AmountSats = 200_000L, EvmDestination = "0x" + new string('a', 40) }),
                Exit(NewBurn(), BtcDest, (drawn[0], vault.Uid, 0.002M), (drawn[1], vault.Uid, 0.002M), (others, vault.Uid, 0.002M)),
                SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = NewBurn(), VfxDestinationAddress = _holder.Address, TotalAmount = 0.004M, TotalAmountSats = 400_000L,
                    Allocations = new[] { Part(drawn[3]), Part(drawn[4]) },
                }, free: true),
                SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_UNLOCK,
                    new { Function = "VBTCBridgeUnlock()", ContractUID = vault.Uid, LockId = drawn[5], Amount = 0.002M, AmountSats = 200_000L, ExitBurnTxHash = NewBurn() }, free: true),
            };
            var reads = BridgeStoreReads.OpenOwnLocks();
            var of = await reads.DuringAsync(() => Apply(Tip + 1, block));

            var told = string.Join(Environment.NewLine, of);
            Assert.True(of.Count >= 7, told); // one for the lock made and for each of the six drawn on
            Assert.True(BridgeStoreReads.Full(of).Count == 0, told);
            Assert.True(of.Sum(r => r.Records) == 6, told); // the other node's lock has none here

            Assert.All(drawn, id => Assert.True(VBTCBridgeLockState.GetByLockId(id)!.IsUnlocked));
            Assert.All(drawn.Where(id => id != others), id => Assert.Equal(BridgeLockStatus.Unlocked, BridgeLockRecord.GetByLockId(id)!.Status));
            Assert.Null(BridgeLockRecord.GetByLockId(others));
            Assert.Equal((true, block[0].Hash), (BridgeLockRecord.GetByLockId(made)!.VfxLockConfirmedOnChain, BridgeLockRecord.GetByLockId(made)!.VfxLockTxHash));
            Assert.Equal(400, BridgeLockRecord.GetByStatus(BridgeLockStatus.Minted).Count); // none of the others was touched
        }
    }
}
