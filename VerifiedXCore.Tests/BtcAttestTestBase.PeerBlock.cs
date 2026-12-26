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
                    ChainRefId = "test-chain", Transactions = txs,
                };
                block.MerkleRoot = block.MerkleRootOf();
                block.Hash = block.GetBlockHash();
                block.ValidatorSignature = VerifiedXCore.Services.SignatureService.CreateSignature(block.Hash, producer.Key, producer.Pub);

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
    }
}
