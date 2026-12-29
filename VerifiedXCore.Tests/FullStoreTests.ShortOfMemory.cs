using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>A node that is out of memory for a moment is at fault itself, as one whose store is full is: what it could not read then says nothing.</summary>
    public partial class FullStoreTests
    {
        private sealed class LacksMemory
        {
            public int Part { get => 0; set => throw new OutOfMemoryException("this node's own"); }
        }

        /// <summary>
        /// A rule of the block that read nothing of a transaction for want of memory, and answered for it, let the block pass. It is no verdict
        /// now, and nobody is blamed; the block is taken once there is memory again.
        /// </summary>
        [Fact]
        public async Task ARuleThatReadNothingForWantOfMemory_PassesNoBlock_AndTheSameBlockIsTakenAfterwards()
        {
            await Start();
            var block = MintBlock(7);
            var counted = BlockValidatorService.ConsecutiveTxFailures;
            BlockValidatorService.BlockGuardForTests = tx =>
            {
                try { return TextReads.Of(tx.Data!, TextReads.Mode.TokenParse, string? (_) => throw new OutOfMemoryException("this node's own")); }
                catch (Exception) { return null; }
            };
            try { Assert.False(await Judge(block, forTask: false)); }
            finally { BlockValidatorService.BlockGuardForTests = null; }
            NobodyIsBlamed(block, counted);
            Assert.True(await Judge(block, forTask: false));
            Assert.Equal(block.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>
        /// Nor does a rule pass a sale's entries, a token's vote topic or a second draw on a bridge lock this node had no memory to turn into
        /// objects, the text read by then: the block is left for later here, where the other nodes refuse it.
        /// </summary>
        [Theory]
        [InlineData(nameof(LedgerIntegrityRules.SaleEntriesNonNegative))]
        [InlineData(nameof(LedgerIntegrityRules.TokenDocumentLimits))]
        [InlineData(nameof(BridgeIntraBlockGuard.AllocatedLockIds))]
        public async Task WhatARuleReads_NotReadForWantOfMemory_PassesNoBlock(string rule)
        {
            await Start();
            var block = MintBlock(7);
            var counted = BlockValidatorService.ConsecutiveTxFailures;
            var sale = new Transaction { TransactionType = TransactionType.NFT_SALE, Data = JObject.FromObject(new { Function = "Sale_Complete()", Transactions = new[] { new { Amount = -1M } } }).ToString() };
            var topic = new Transaction { TransactionType = TransactionType.FTKN_TX, Data = JObject.FromObject(new { Function = "TokenVoteTopicCreate()", TokenVoteTopic = new { TopicName = new string('n', LedgerIntegrityRules.MaxTopicNameLength + 1) } }).ToString() };
            var unlocks = new[] { "0xa1", "0xb2" }.Select(burn => new Transaction { TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, Data = JObject.FromObject(new { Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = burn, Allocations = new[] { new { LockId = "lock-1", UnlockAmount = 1M } } }).ToString() }).ToArray();
            string? DrawnTwice()
            {
                var ofTheBlock = new BridgeIntraBlockGuard.State();
                BridgeIntraBlockGuard.TryRegister(unlocks[0], ofTheBlock, Globals.BridgeAllocationsArrayHeight);
                return BridgeIntraBlockGuard.TryRegister(unlocks[1], ofTheBlock, Globals.BridgeAllocationsArrayHeight) is { Ok: false } second ? second.Reason : null;
            }
            string? Refusal() => rule switch
            {
                nameof(LedgerIntegrityRules.SaleEntriesNonNegative) => LedgerIntegrityRules.SaleEntriesNonNegative(sale, null),
                nameof(LedgerIntegrityRules.TokenDocumentLimits) => LedgerIntegrityRules.TokenDocumentLimits(topic, Globals.PathAuditRulesHeight),
                _ => DrawnTwice(),
            };
            Assert.NotNull(Refusal());
            BlockValidatorService.BlockGuardForTests = _ => Refusal();
            var taken = true;
            try { Assert.True(await RawSendWaitingOverspendTests.OutOfMemoryIn(rule, async () => taken = await Judge(block, forTask: false)) > 0); }
            finally { BlockValidatorService.BlockGuardForTests = null; }
            Assert.False(taken);
            NobodyIsBlamed(block, counted);
        }

        /// <summary>A rule that finds no feature in a contract's code, as this node had no memory for the digest it looks the code up by, has read nothing.</summary>
        [Fact]
        public void ACodeLookedUpWithoutMemory_IsNoted_WhereItsReadersFindNothing()
        {
            LedgerIntegrityRules.BodyDigestForTests = () => throw new OutOfMemoryException("this node's own");
            try
            {
                foreach (var findsNothing in new Func<bool>[]
                {
                    () => LedgerIntegrityRules.RoyaltyOf("code") == null,
                    () => !LedgerIntegrityRules.CarriesTokenizationV2("code"),
                    () => { SmartContractDeployBinding.Validate("code", "uid", "owner", false, out var read); return read == null; },
                })
                {
                    using var watch = NodeStateFaultException.Watching();
                    Assert.True(findsNothing());
                    Assert.True(watch.LackedMemory);
                }
            }
            finally { LedgerIntegrityRules.BodyDigestForTests = null; }
        }

        /// <summary>The rule that a block creates a contract once does not take a mint it had no memory to read for one that creates nothing.</summary>
        [Fact]
        public async Task ACreationReadWithoutMemory_IsNotTakenForNone()
        {
            var mint = Mint($"9e{9:x30}:1", Casters[0]);
            var created = new System.Collections.Generic.HashSet<string>();
            Assert.True(await RawSendWaitingOverspendTests.OutOfMemoryIn(nameof(LedgerIntegrityRules.RegisterCreationInBlock), () =>
            {
                Assert.True(StateData.IsNodeLocalFault(Xunit.Record.Exception(() => LedgerIntegrityRules.RegisterCreationInBlock(mint, created, 1))));
                return Task.CompletedTask;
            }) > 0);
            Assert.Null(LedgerIntegrityRules.RegisterCreationInBlock(mint, created, 1));
            Assert.NotNull(LedgerIntegrityRules.RegisterCreationInBlock(mint, created, 1)); // a second one of the same contract
        }

        /// <summary>
        /// Wherever a transaction's text is read, the lack of memory is noted before a catch answers for it, and what is kept of the text for
        /// the rest of its check is not that failure.
        /// </summary>
        [Fact]
        public async Task ATextReadWithoutMemory_IsNoted_AndReadAgain()
        {
            var mint = Mint($"9e{8:x30}:1", Casters[0]);
            using (TextReads.Holding(mint.Data))
            {
                using (var watch = NodeStateFaultException.Watching())
                {
                    foreach (var read in new Action[] { () => TextReads.DeserializeArray(mint.Data!), () => ConsensusData.ParseArrayNoDates(mint.Data, 1), () => ConsensusData.ParseArray(mint.Data, 1), () => new TransactionUtility.ScDataOnce().Info(mint) })
                        Assert.Equal(1, await RawSendWaitingOverspendTests.OutOfMemoryIn(nameof(ATextReadWithoutMemory_IsNoted_AndReadAgain), () =>
                        {
                            using var one = NodeStateFaultException.Watching();
                            try { read(); } catch (Exception) { } // one that answers for whatever fails
                            Assert.True(one.LackedMemory);
                            return Task.CompletedTask;
                        }));
                    Assert.True(watch.LackedMemory);
                }
                Assert.Equal($"9e{8:x30}:1", LedgerIntegrityRules.CreationNamedInText(mint));
            }

            // Nor is what comes before the parse left out of it, the check of the text's size and shape, or what is read of a part after it.
            foreach (var read in new Action[]
            {
                () => BoundedJson.Parse("{}", new JsonShape(MaxDepth: int.MaxValue - 1, MaxItems: 1, MaxContainers: 1, MaxStringBytes: 1)), // more levels than an array can have
                () => ConsensusData.ToObject<LacksMemory>(JToken.Parse("{\"Part\":1}")),
                () => ConsensusData.ToObject<LacksMemory>(JToken.Parse("{\"Part\":1}"), 0),
            })
            {
                using var one = NodeStateFaultException.Watching();
                Assert.NotNull(Xunit.Record.Exception(read));
                Assert.True(one.LackedMemory);
            }

            // Data that does not read is as before: the transaction's own fault, kept, and noted nowhere.
            using var calm = NodeStateFaultException.Watching();
            mint.Data = "no call";
            Assert.False(TransactionUtility.GetSCTXFunctionAndUID(mint).Item1);
            Assert.Throws<Newtonsoft.Json.JsonReaderException>(() => ConsensusData.ParseArrayNoDates(mint.Data, 1));
            Assert.Null(calm.Seen);
        }
    }
}
