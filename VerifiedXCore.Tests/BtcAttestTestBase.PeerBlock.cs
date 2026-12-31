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
    public abstract partial class BtcAttestTestBase
    {
        /// <summary>The next block as its producer serves it, judged by block validation as a peer receives it (and applied when taken).</summary>
        protected static async Task<(bool Taken, string Why)> InPeerBlock(V producer, params VfxTx[] transactions)
        {
            using var node = new ANodeAtTheTip();
            var block = NextBlockOf(producer, transactions);
            var since = DateTime.UtcNow;
            var taken = await BlockValidatorService.ValidateBlock(AsServed(block), false);
            var why = string.Join(" | ", BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since).Select(r => r.Message));
            return (taken, why);
        }

        /// <summary>The next block, as <paramref name="producer"/> builds and signs it.</summary>
        protected static VfxBlock NextBlockOf(V producer, IEnumerable<VfxTx> transactions)
        {
            var height = Globals.LastBlock.Height + 1;
            var prev = Globals.LastBlock.Hash;
            var reward = new VfxTx
            {
                FromAddress = "Coinbase_BlkRwd", ToAddress = producer.Address, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(),
                Amount = BlockVersionUtility.GetBlockVersion(height) < 4 ? BlockchainData.GetBlockReward() : 0.0M,
            };
            reward.Build();
            var txs = new List<VfxTx> { reward };
            txs.AddRange(transactions);
            var block = new VfxBlock
            {
                Height = height, Version = BlockVersionUtility.GetBlockVersion(height), PrevHash = prev, Timestamp = TimeUtil.GetTime(), NumOfTx = txs.Count,
                Validator = producer.Address, ValidatorAnswer = ProofUtility.ComputeVrf(producer.Pub, height, VrfSeed.ThirdInput(height, prev) ?? prev).ProofHash,
                ChainRefId = BlockchainData.ChainRef, Transactions = txs,
            };
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = VerifiedXCore.Services.SignatureService.CreateSignature(block.Hash, producer.Key, producer.Pub);
            return block;
        }

        /// <summary>A copy of <paramref name="block"/> as another node gets it.</summary>
        protected static VfxBlock AsServed(VfxBlock block) => JsonConvert.DeserializeObject<VfxBlock>(JsonConvert.SerializeObject(block))!;

        /// <summary>This node takes blocks at its tip, as one that is no caster and asks nobody; put back as it was when disposed.</summary>
        protected sealed class ANodeAtTheTip : IDisposable
        {
            private readonly string _chainRef = BlockchainData.ChainRef;
            private readonly bool _synced = Globals.IsChainSynced, _caster = Globals.IsBlockCaster;
            private readonly string _address = Globals.ValidatorAddress;
            private readonly long _certEnforce = Globals.CertEnforceHeight, _membershipChain = Globals.MembershipChainHeight;
            private readonly ConcurrentBag<Peers> _casters = Globals.BlockCasters;
            private readonly Func<string, long, Task<MembershipRecordResponse?>> _fetch = CasterDiscoveryService.FetchMembershipResponse;

            public ANodeAtTheTip()
            {
                BlockchainData.ChainRef = "test-chain";
                Globals.IsChainSynced = true;
                Globals.IsBlockCaster = false;
                Globals.ValidatorAddress = "";
                Globals.CertEnforceHeight = long.MaxValue;
                Globals.BlockCasters = new ConcurrentBag<Peers>();
                Globals.MembershipChainHeight = long.MaxValue;
                CasterDiscoveryService.FetchMembershipResponse = (_, _) => Task.FromResult<MembershipRecordResponse?>(null);
            }

            public void Dispose()
            {
                CasterDiscoveryService.FetchMembershipResponse = _fetch;
                Globals.MembershipChainHeight = _membershipChain;
                Globals.BlockCasters = _casters;
                Globals.CertEnforceHeight = _certEnforce;
                Globals.ValidatorAddress = _address;
                Globals.IsBlockCaster = _caster;
                Globals.IsChainSynced = _synced;
                BlockchainData.ChainRef = _chainRef;
                CasterMembershipStore.InvalidateCache();
            }
        }
    }
}
