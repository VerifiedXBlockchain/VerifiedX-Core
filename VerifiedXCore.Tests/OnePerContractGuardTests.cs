using System;
using System.Collections.Generic;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The guard keeping one withdrawal request per contract in a block (mainnet below VbtcWithdrawalConcurrencyHeight)
    /// read each request's contracts inside a bare catch: a read this node's store failed skipped the guard, and the node
    /// could take a block its peers refuse. Such a read now refuses the request, watched as this node's fault, so the
    /// refusal is no verdict on the block. Anything the request's own data throws keeps the verdict the guard always gave.
    /// Driven through the guard block validation calls (BlockValidatorService.OnePerContractRefusal).
    /// </summary>
    [Collection("DbContextSequential")]
    public class OnePerContractGuardTests : BtcAttestTestBase
    {
        public OnePerContractGuardTests() : base(realMainnetRules: false) { }

        private static Transaction Request(string data) => new()
        {
            Hash = "req-" + Guid.NewGuid().ToString("N"), TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, FromAddress = "xOwner", ToAddress = "xOwner",
            Data = data,
        };

        private static Transaction For(string contract) => Request(JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = contract }));

        [Fact]
        public void ARequestsContractThisNodeCannotRead_IsRefused_AsThisNodesFault_AndAHealthyDuplicateStillIs()
        {
            // As before: one request per contract, a second refused.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            Assert.Null(BlockValidatorService.OnePerContractRefusal(For("vault-a"), seen));
            Assert.Contains("Duplicate withdrawal request for contract vault-a", BlockValidatorService.OnePerContractRefusal(For("vault-a"), seen));

            // A contract row this node's store can no longer read: refused, and seen as this node's fault, not the block's.
            var rows = DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI);
            rows.Insert(new BsonDocument { ["SmartContractUID"] = "damaged:row", ["Nonce"] = "not a number" });
            try
            {
                using var watch = NodeStateFaultException.Watching();
                var refusal = BlockValidatorService.OnePerContractRefusal(For("damaged:row"), new HashSet<string>(StringComparer.Ordinal));
                Assert.Contains("could not read the contracts of withdrawal request", refusal);
                Assert.True(NodeStateFaultException.SeenInCurrentWatch);
            }
            finally { rows.DeleteMany(Query.EQ("SmartContractUID", "damaged:row")); }

            // A throw from the request's own data (a contract that is not text) is the same on every node: the guard's
            // verdict is the one it always gave, and nothing is taken for this node's fault.
            using (NodeStateFaultException.Watching())
            {
                Assert.Null(BlockValidatorService.OnePerContractRefusal(Request("{\"ContractUID\":{\"not\":\"text\"}}"), new HashSet<string>(StringComparer.Ordinal)));
                Assert.False(NodeStateFaultException.SeenInCurrentWatch);
            }
        }
    }
}
