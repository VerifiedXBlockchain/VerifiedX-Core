using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Block = VerifiedXCore.Models.Block;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Transaction = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class VreeElectionTests
    {
        /// <summary>A pool unlock sent and voted by members of the committee <paramref name="record"/> seats.</summary>
        private Transaction UnlockBy(CasterMembershipRecord record, Member holder)
        {
            const string vault = "0123456789abcdef0123456789abcdef:1790600000";
            const decimal amount = 0.004M;
            const long sats = 400_000;
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = vault, ContractData = VbtcTestContracts.VbtcV2ContractData, MinterAddress = holder.Address, OwnerAddress = holder.Address });
            var lockId = "lock-" + Guid.NewGuid().ToString("N");
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState
            {
                LockId = lockId, SmartContractUID = vault, OwnerAddress = holder.Address, Amount = amount, AmountSats = sats,
                EvmDestination = "0x" + new string('a', 40), LockTimestamp = TimeUtil.GetTime(),
            });
            var burn = "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            var voted = TimeUtil.GetTime();
            var sender = Members(record).First();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 10M, Nonce = 0 });
            var tx = new Transaction
            {
                Timestamp = voted, FromAddress = sender.Address, ToAddress = sender.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
                Data = new JObject
                {
                    ["Function"] = "VBTCBridgePoolUnlock()", ["TotalAmount"] = amount, ["TotalAmountSats"] = sats, ["VfxDestinationAddress"] = holder.Address,
                    ["ExitBurnTxHash"] = burn,
                    ["Allocations"] = JArray.FromObject(new[] { new PoolUnlockAllocation { LockId = lockId, SmartContractUID = vault, UnlockAmount = amount } }),
                    ["CasterConsensusVotes"] = JArray.FromObject(Members(record).Select(c => new CasterConsensusVote
                    {
                        CasterAddress = c.Address, BaseBurnTxHash = burn, BurnType = "POOL_EXIT", Timestamp = voted,
                        Signature = SignatureService.CreateSignature(BridgeCasterConsensus.BuildBoundVoteMessage(burn, "POOL_EXIT", sats, holder.Address, voted), c.Key, c.Pub),
                    })),
                }.ToString(Formatting.None),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        /// <summary>
        /// An election's first block holds an unlock its new committee voted. Passed on without the record that seats that
        /// committee and without its certificate, the block is turned away a few times for a better copy and then judged by the
        /// committee this node knows, which refuses the unlock. However many such copies come, over whatever time, they say
        /// nothing about this node's state and count towards no restore, and the whole block is taken from the next peer.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnElectionsFirstBlock_PassedOnWithoutItsRecord_CountsTowardsNoRestore_AndIsTakenWhole(bool chain)
        {
            var (network, binding, guard) = (Globals.BTCNetwork, Globals.BridgeBurnBindingHeight, Globals.BridgeIntraBlockGuardHeight);
            using var clock = new ProbationWhileRunningTests.RecoveryClock();
            try
            {
                Globals.BTCNetwork = Network.Main;
                Globals.BridgeBurnBindingHeight = Globals.BridgeIntraBlockGuardHeight = 1;
                var record = Ratified(0);
                await PeersHoldWhileBehind(record);
                if (chain) TheChainStartedAt(H);
                var block = Served(Members(record).Take(3), record);
                var unlock = UnlockBy(record, _electors[11]);
                block = ProducedBlock(_electors[10], Members(record).Take(3), record, transactions: new List<Transaction> { block.Transactions[0], unlock });
                var before = BlockValidatorService.ConsecutiveTxFailures;

                for (var i = 0; i < CarriedRecordCompletion.MaxIncompleteCopies + 14; i++)
                {
                    var since = DateTime.UtcNow;
                    await Download(PassedOn(block, record: false, certificate: false), $"10.0.1.{i + 1}");
                    Assert.Equal(H, Globals.LastBlock.Height);
                    Assert.Equal(new[] { i < CarriedRecordCompletion.MaxIncompleteCopies ? "BlockValidatorService.ValidateBlock()-incompleteCopy" : "BlockValidatorService.ValidateBlock()-13" }, StepsSince(since));
                    Assert.Equal(before, BlockValidatorService.ConsecutiveTxFailures);
                    Assert.Empty(clock.Scheduled);
                    clock.Now += 10_000;
                }

                await Download(PassedOn(block, record: true, certificate: true), "10.0.1.100");
                Assert.Equal(H + 1, Globals.LastBlock.Height);
                Assert.Equal(record.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
            }
            finally
            {
                (Globals.BTCNetwork, Globals.BridgeBurnBindingHeight, Globals.BridgeIntraBlockGuardHeight) = (network, binding, guard);
            }
        }
    }
}
