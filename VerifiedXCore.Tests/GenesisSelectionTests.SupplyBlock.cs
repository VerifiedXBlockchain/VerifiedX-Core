using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class GenesisSelectionTests
    {
        private const string Sender = "203.0.113.7";

        /// <summary>
        /// A node of its own at the height before the supply block: its genesis taken, and the tip put to one below <paramref name="height"/>.
        /// </summary>
        private async Task NodeBefore(long height, Block genesis)
        {
            Close();
            Globals.CustomPath = Path.Combine(_root, Guid.NewGuid().ToString("N")) + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(Globals.CustomPath);
            Open();
            Globals.LastBlock = new Block { Height = -1 };
            Assert.True(await BlockValidatorService.ValidateBlock(Again(genesis), false), BlockDiagnostics.MostRecentRollbackTag());
            Globals.LastBlock = BlockchainData.GetBlockByHeight(0)!;
            if (height > 1)
            {
                var tip = new Block
                {
                    Height = height - 1, Version = BlockVersionUtility.GetBlockVersion(height - 1), PrevHash = new string('b', 64), Hash = new string('c', 64), MerkleRoot = new string('d', 64),
                    Timestamp = 1_790_000_000, Validator = "v", ChainRefId = BlockchainData.ChainRef, Transactions = new List<Transaction>(),
                };
                BlockchainData.GetBlocks().InsertSafe(tip);
                Globals.LastBlock = tip;
            }
            StateData.NoteStateAppliedThrough(height - 1);
            Globals.IsChainSynced = true;
        }

        /// <summary>A payment of a first block, as a new network writes one: every field it is hashed over reads the same from JSON.</summary>
        private static Transaction Payment(string to, decimal amount)
        {
            var payment = new Transaction { Amount = amount, Fee = 0.0M, FromAddress = "rbx_genesis_transaction", ToAddress = to, Signature = "COINBASE_TX", Timestamp = 1643932800, TransactionType = TransactionType.TX };
            payment.Build();
            return payment;
        }

        private static Block SentGenesis(params Transaction[] payments) => BlockData.CreateGenesisBlock(payments);

        private static Block Again(Block block) => JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(block), JsonSecurityHelper.PeerObjectSettings)!;

        private static async Task Send(string way, Block block)
        {
            block = Again(block);
            block.Size = BlockStaging.LocalSize(block);
            Globals.NetworkValidators[block.Validator] = new NetworkValidator { Address = block.Validator, IPAddress = Sender };
            if (way == "hub")
            {
                var clients = new Moq.Mock<Microsoft.AspNetCore.SignalR.IHubCallerClients>();
                clients.Setup(c => c.All).Returns(Moq.Mock.Of<Microsoft.AspNetCore.SignalR.IClientProxy>());
                await new P2P.P2PServer { Context = RefusedTransactionPlacesTests.Caller(Sender), Clients = clients.Object }.ReceiveBlock(block);
            }
            else if (way == "message 7") await Nodes.ValidatorNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(block), Sender);
            else
            {
                await Globals.BlocksDownloadSlim.WaitAsync();
                try
                {
                    BlockStaging.Stage(block, Sender);
                    await BlockValidatorService.ValidateBlocks(true);
                }
                finally { Globals.BlocksDownloadSlim.Release(); }
            }
        }

        /// <summary>
        /// The block that fills the supply, on a new main network at block 1 and on a testnet at block 2,000. Where blocks commit to their transactions
        /// as they are written from the first one, its producer makes and takes it, a node takes it from a peer, and with another amount
        /// in it, it does not have its root. Where that starts above it, it is judged by the hash of its rewards, as ever.
        /// </summary>
        [Theory]
        [InlineData(1, false, true, "hub")]
        [InlineData(1, false, true, "message 7")]
        [InlineData(1, false, true, "download")]
        [InlineData(2_000, true, true, "hub")]
        [InlineData(2_000, true, true, "message 7")]
        [InlineData(2_000, true, true, "download")]
        [InlineData(1, false, false, "hub")]
        [InlineData(2_000, true, false, "hub")]
        [InlineData(2_000, true, false, "download")]
        public async Task TheSupplyBlock_IsTakenByItsProducerAndByTheNodesItIsSentTo_AndNotWithAnotherAmount(long height, bool testnet, bool fromTheFirst, string way)
        {
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight, Globals.SpecialBlockHeight, Globals.V4Height, Globals.IsTestNet,
                Globals.GenesisValidator, Globals.ValidatorAddress, Globals.BannedIPs, Globals.BlockProcessingDelayMs);
            try
            {
                var starts = fromTheFirst ? 0 : height + 1;
                (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight, Globals.SpecialBlockHeight, Globals.V4Height, Globals.IsTestNet) = (starts, starts, starts, height, 1, testnet);
                (Globals.BannedIPs, Globals.BlockProcessingDelayMs) = (new(), 0);
                var (key, holder) = (TestKeys.New(), TestKeys.New());
                static string Pub(EllipticCurve.PrivateKey k) => "04" + Convert.ToHexString(k.publicKey().toString()).ToLowerInvariant();
                var producer = AccountData.GetHumanAddress(Pub(key));
                (Globals.GenesisValidator, Globals.ValidatorAddress) = (AccountData.GetHumanAddress(Pub(holder)), producer);
                var genesis = SentGenesis(Payment("first account", 10.0M));
                Globals.ExpectedGenesisHash = genesis.Hash;

                await NodeBefore(height, genesis);
                AccountData.GetAccounts().InsertSafe(new Account { Address = producer, PublicKey = Pub(key), PrivateKey = "0" + key.secret.ToString("x") });
                var answer = ProofUtility.ComputeVrf(Pub(key), height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
                var made = await BlockchainData.CraftBlock_V5(producer, 1, answer, height, false, true);
                Assert.True(made != null, BlockDiagnostics.MostRecentRollbackTag());
                Assert.Equal(new[] { (producer, 0M), (Globals.GenesisValidator, 199_999_990M) }, made!.Transactions.Select(tx => (tx.ToAddress, tx.Amount)));
                Assert.True(made.HasItsRoot());
                var sent = Again(made);
                Assert.True(await BlockValidatorService.ValidateBlock(made, false), BlockDiagnostics.MostRecentRollbackTag());
                IsTaken();

                await NodeBefore(height, genesis);
                foreach (var reward in new[] { 0, 1 })
                {
                    var other = Again(sent);
                    other.Transactions[reward].Amount += 1M;
                    Assert.Equal((sent.Hash, !fromTheFirst), (other.GetBlockHash(), other.HasItsRoot()));
                    Assert.False(await BlockValidatorService.ValidateBlock(Again(other), false));
                    Assert.Equal(fromTheFirst ? "BlockValidatorService.ValidateBlock()-10" : reward == 1 ? "BlockValidatorService.ValidateBlock()-12" : "BlockValidatorService.ValidateBlock()-specialBlock",
                        BlockDiagnostics.RollbackSnapshot().OrderBy(r => r.TimeUtc).Last().Location);
                    Assert.Equal(!fromTheFirst, BlockValidatorService.WasRefusedForItsContents(height, sent.Hash));
                    Assert.False(await BlockValidatorService.ValidateBlockForTask(Again(other), false));
                    if (fromTheFirst) await Send(way, other);
                    Assert.Equal(height - 1, Globals.LastBlock.Height);
                    Assert.Null(StateData.GetSpecificAccountStateTrei(Globals.GenesisValidator));
                }

                await NodeBefore(height, genesis);
                Assert.True(await BlockValidatorService.ValidateBlockForTask(Again(sent), false));
                Assert.Null(ForkCorrectionService.TransactionIntegrityError(Again(sent)));
                await Send(way, sent);
                IsTaken();

                // The scan of a stored chain finds nothing in it, and does where an amount in the store is another.
                Assert.DoesNotContain(AuditReplayScanService.ScanChain().Hits, h => h.Height == height && h.Rule.StartsWith("NEW-25"));
                var kept = BlockchainData.GetBlockByHeight(height)!;
                kept.Transactions[1].Amount += 1M;
                BlockchainData.GetBlocks().DeleteMany(b => b.Height == height);
                BlockchainData.GetBlocks().Insert(kept);
                Assert.Contains(AuditReplayScanService.ScanChain().Hits, h => h.Height == height && h.Rule.StartsWith("NEW-25"));

                void IsTaken()
                {
                    Assert.True((height, sent.Hash) == (Globals.LastBlock.Height, Globals.LastBlock.Hash), BlockDiagnostics.MostRecentRollbackTag());
                    var stored = BlockchainData.GetBlockByHeight(height)!;
                    Assert.True(stored.HasItsRoot());
                    Assert.Equal(sent.Hash, stored.GetBlockHash());
                    Assert.Equal(199_999_990M, StateData.GetSpecificAccountStateTrei(Globals.GenesisValidator)?.Balance);
                    Assert.Equal(200_000_000M, AccountStateTrei.GetNetworkTotal());
                }
            }
            finally
            {
                Globals.NetworkValidators.TryRemove(Globals.ValidatorAddress, out _);
                (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight, Globals.SpecialBlockHeight, Globals.V4Height, Globals.IsTestNet,
                    Globals.GenesisValidator, Globals.ValidatorAddress, Globals.BannedIPs, Globals.BlockProcessingDelayMs) = prior;
            }
        }

        /// <summary>A reward in a first block is held to its hash, as every payment there, also where the supply block is off (height 0).</summary>
        [Fact]
        public async Task ARewardInAFirstBlock_IsHeldToItsHash()
        {
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight, Globals.SpecialBlockHeight);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight, Globals.SpecialBlockHeight) = (0, 0, 0, 0);
                foreach (var more in new[] { 0M, 1M })
                {
                    var reward = new Transaction { FromAddress = "Coinbase_BlkRwd", ToAddress = "a", Amount = 5.0M, Fee = 0.0M, Timestamp = 1643932800, TransactionType = TransactionType.TX };
                    reward.Build();
                    reward.Amount += more;
                    var first = SentGenesis(Payment("b", 10.0M), reward);
                    Assert.True(first.HasItsRoot());
                    Assert.Equal(more == 0M, BlockchainData.ValidateBlock(Again(first)));
                    Assert.Equal(more == 0M, await BlockValidatorService.ValidateBlock(Again(first), false));
                    Assert.Equal(more == 0M, BlockchainData.GetBlockByHeight(0) != null);
                    if (more == 0M) { Close(); Globals.CustomPath = Path.Combine(_root, "next") + Path.DirectorySeparatorChar; Directory.CreateDirectory(Globals.CustomPath); Open(); Globals.LastBlock = new Block { Height = -1 }; }
                }
            }
            finally { (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight, Globals.SpecialBlockHeight) = prior; }
        }
    }
}
