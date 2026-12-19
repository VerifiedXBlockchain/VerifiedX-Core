using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Extensions;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.TypeDefinedFieldsHeight a block refuses a bridge transaction that names a lock it does not draw on (a
    /// refund naming locks, a pool unlock with an outer LockId, a bridge unlock with Allocations, an exit whose LockId is
    /// not one of its allocations), as the mempool already does: the block's guard claims what it names, which kept the
    /// transactions drawing on those locks out of the block. Driven through BlockValidatorService.ValidateBlock and
    /// TXV1Controller.SendRawTransaction at the height, and through ValidateBlock one block below it, where such a block is
    /// taken as before.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private readonly V _producer = NewKey();

        /// <summary>The next block as its producer serves it, judged by block validation as a peer receives it (and applied when taken).</summary>
        private async Task<(bool Taken, string Why)> InABlock(params VfxTx[] transactions)
        {
            var priorChainRef = BlockchainData.ChainRef;
            var priorSynced = Globals.IsChainSynced;
            var priorCaster = Globals.IsBlockCaster;
            var priorAddress = Globals.ValidatorAddress;
            var priorCertEnforce = Globals.CertEnforceHeight;
            var priorCasters = Globals.BlockCasters;
            var priorChainHeight = Globals.MembershipChainHeight;
            var priorFetch = CasterDiscoveryService.FetchMembershipResponse;
            try
            {
                BlockchainData.ChainRef = "test-chain";
                Globals.IsChainSynced = true;
                Globals.IsBlockCaster = false;
                Globals.ValidatorAddress = "";
                Globals.CertEnforceHeight = long.MaxValue;
                Globals.BlockCasters = new ConcurrentBag<Peers>();
                Globals.MembershipChainHeight = long.MaxValue;
                CasterDiscoveryService.FetchMembershipResponse = (_, _) => Task.FromResult<MembershipRecordResponse?>(null);

                var height = Tip + 1;
                var prev = Globals.LastBlock.Hash;
                var reward = new VfxTx
                {
                    FromAddress = "Coinbase_BlkRwd", ToAddress = _producer.Address, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(),
                    Amount = BlockVersionUtility.GetBlockVersion(height) < 4 ? BlockchainData.GetBlockReward() : 0.0M,
                };
                reward.Build();
                var txs = new List<VfxTx> { reward };
                txs.AddRange(transactions);
                var block = new VfxBlock
                {
                    Height = height, Version = BlockVersionUtility.GetBlockVersion(height), PrevHash = prev, Timestamp = TimeUtil.GetTime(), NumOfTx = txs.Count,
                    Validator = _producer.Address, ValidatorAnswer = ProofUtility.ComputeVrf(_producer.Pub, height, VrfSeed.ThirdInput(height, prev) ?? prev).ProofHash,
                    ChainRefId = "test-chain", Transactions = txs,
                };
                block.MerkleRoot = block.MerkleRootOf();
                block.Hash = block.GetBlockHash();
                block.ValidatorSignature = VerifiedXCore.Services.SignatureService.CreateSignature(block.Hash, _producer.Key, _producer.Pub);

                var since = DateTime.UtcNow;
                var taken = await BlockValidatorService.ValidateBlock(JsonConvert.DeserializeObject<VfxBlock>(JsonConvert.SerializeObject(block))!, false);
                var why = string.Join(" | ", BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since).Select(r => r.Message));
                return (taken, why);
            }
            finally
            {
                CasterDiscoveryService.FetchMembershipResponse = priorFetch;
                Globals.MembershipChainHeight = priorChainHeight;
                Globals.BlockCasters = priorCasters;
                Globals.CertEnforceHeight = priorCertEnforce;
                Globals.ValidatorAddress = priorAddress;
                Globals.IsBlockCaster = priorCaster;
                Globals.IsChainSynced = priorSynced;
                BlockchainData.ChainRef = priorChainRef;
                CasterMembershipStore.InvalidateCache();
            }
        }

        /// <summary>The raw submit route's answer for <paramref name="tx"/>: its Result and Message.</summary>
        private static async Task<(string Result, string Message)> SentRaw(VfxTx tx)
        {
            var body = JObject.Parse(JsonConvert.SerializeObject(tx));
            body["Data"] = JToken.Parse(tx.Data!); // sent as the JSON object itself, as a wallet sends it
            var answer = JObject.Parse(await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(body));
            return (answer["Result"]?.ToString() ?? "", answer["Message"]?.ToString() ?? "");
        }

        /// <summary>
        /// At the height a block carrying <paramref name="tx"/> is refused for it and the raw route refuses it; one block below
        /// the height the same block is taken.
        /// </summary>
        private async Task RefusedFromTheHeight_TakenOneBlockBelow(VfxTx tx, string prefix)
        {
            var tip = Tip;
            Globals.TypeDefinedFieldsHeight = Tip + 1;
            var (taken, why) = await InABlock(tx);
            Assert.False(taken, "taken at the height");
            Assert.Contains(prefix, why);
            Assert.Equal(tip, Tip);

            var (result, message) = await SentRaw(tx);
            Assert.Equal("Fail", result);
            Assert.Contains(prefix, message);
            Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash));

            Globals.TypeDefinedFieldsHeight = Tip + 2;
            (taken, why) = await InABlock(tx);
            Assert.True(taken, "refused one block below the height: " + why);
            Assert.Equal(tip + 1, Tip);
        }

        [Fact]
        public async Task FromTheHeight_APoolUnlockWithAnOuterLockId_OrAnExitWhoseLockIdIsNotItsOwn_IsRefusedInABlock()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            var priorArray = Globals.BridgeAllocationsArrayHeight;
            var priorGate = Globals.TypeDefinedFieldsHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = 1;
                Globals.BridgeAllocationsArrayHeight = 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 2_000_000);
                var drawn = await Lock(vault.Uid, 0.004M);
                var named = await Lock(vault.Uid, 0.004M);
                var exitDrawn = await Lock(vault.Uid, 0.004M);

                // A pool unlock drawing on one lock and naming another as its outer LockId.
                var unlockData = JObject.Parse(VotedPoolUnlock(Minter, (drawn, vault.Uid, 0.002M)).Data!);
                unlockData["LockId"] = named;
                var unlock = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, unlockData, free: true);
                await RefusedFromTheHeight_TakenOneBlockBelow(unlock, BridgeIntraBlockGuard.NamesLockItDoesNotDrawPrefix);

                // An exit drawing on one lock whose outer LockId names another.
                var exitData = JObject.Parse(VotedExit((exitDrawn, vault.Uid, 0.002M)).Data!);
                exitData["LockId"] = named;
                var exit = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, exitData, free: true);
                await RefusedFromTheHeight_TakenOneBlockBelow(exit, BridgeIntraBlockGuard.NamesLockItDoesNotDrawPrefix);

                // From the height an exit whose LockId is one of its allocations' (as its builder writes it) is taken.
                Globals.TypeDefinedFieldsHeight = Tip + 1;
                var own = await Lock(vault.Uid, 0.004M);
                var honest = VotedExit((own, vault.Uid, 0.002M));
                Assert.Equal(own, JObject.Parse(honest.Data!)["LockId"]?.ToString());
                var (taken, why) = await InABlock(honest);
                Assert.True(taken, why);
            }
            finally
            {
                Globals.BridgeBurnBindingHeight = priorBinding;
                Globals.BridgeAllocationsArrayHeight = priorArray;
                Globals.TypeDefinedFieldsHeight = priorGate;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        [Fact]
        public async Task FromTheHeight_ARefundNamingALock_IsRefusedInABlock()
        {
            var priorDrawn = Globals.BridgeAllocationsDrawnHeight;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorEvents = BaseBridgeService.BurnEventsForTests;
            var priorGate = Globals.TypeDefinedFieldsHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeAllocationsDrawnHeight = Tip + 1;
                var burn = NewBurn();
                BaseBridgeService.ContractAddress = "0x" + new string('d', 40);
                var onBase = new BaseBridgeService.BurnEventInfo { AmountSats = BelowSmallestExit, Destination = BtcDest, Burner = Burner };
                BaseBridgeService.BurnEventsForTests = (id, vfx) => id == burn && !vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");

                var data = JObject.Parse(Refund(burn, BelowSmallestExit).Data!);
                data["LockId"] = "someone-elses-lock";
                var refund = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, data, free: true);
                await RefusedFromTheHeight_TakenOneBlockBelow(refund, BridgeIntraBlockGuard.RefundNamesLocksPrefix);
            }
            finally
            {
                Globals.BridgeAllocationsDrawnHeight = priorDrawn;
                Globals.TypeDefinedFieldsHeight = priorGate;
                BaseBridgeService.ContractAddress = priorContract;
                BaseBridgeService.BurnEventsForTests = priorEvents;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        [Fact]
        public async Task FromTheHeight_ABridgeUnlockCarryingAllocations_IsRefusedInABlock()
        {
            var priorGate = Globals.TypeDefinedFieldsHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.002M);
                var others = await Lock(vault.Uid, 0.002M);
                var unlock = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_UNLOCK, new
                {
                    Function = "VBTCBridgeUnlock()", ContractUID = vault.Uid, LockId = lockId, Amount = 0.002M, AmountSats = 200_000L,
                    ExitBurnTxHash = "0x" + new string('e', 64),
                    Allocations = new[] { new PoolUnlockAllocation { LockId = others, SmartContractUID = vault.Uid, UnlockAmount = 0.002M } },
                }, free: true);
                await RefusedFromTheHeight_TakenOneBlockBelow(unlock, BridgeIntraBlockGuard.NamesLockItDoesNotDrawPrefix);
            }
            finally
            {
                Globals.TypeDefinedFieldsHeight = priorGate;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        /// <summary>The refusal is the producer's fault, read from the transaction alone: it does not send the node to a snapshot restore.</summary>
        [Fact]
        public void ALockNamingRefusal_IsNotTakenForDamageToThisNodesState()
        {
            Assert.False(BlockValidatorService.IsStateCorruptionSignal(BridgeIntraBlockGuard.RefundNamesLocksPrefix + ": x"));
            Assert.False(BlockValidatorService.IsStateCorruptionSignal(BridgeIntraBlockGuard.NamesLockItDoesNotDrawPrefix + ": x"));
        }
    }
}
