using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node whose state is marked failed while it runs is on probation from that moment: it does not offer itself as a
    /// producer until enough blocks applied cleanly, and a state that misses writes is not cleared by them. When many nodes
    /// are on probation at once a round passes over only the first few of them, and the chain goes on.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class ProbationWhileRunningTests : BtcAttestTestBase
    {
        private readonly bool _priorSynced = Globals.IsChainSynced, _priorCaster = Globals.IsBlockCaster;
        private readonly string _priorAddress = Globals.ValidatorAddress, _priorChainRef = BlockchainData.ChainRef;
        private readonly long _priorCert = Globals.CertEnforceHeight;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly ConcurrentDictionary<string, NetworkValidator> _priorValidators = Globals.NetworkValidators;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly ConcurrentDictionary<long, string> _priorHashes = Globals.BlockHashes;
        private readonly ConcurrentDictionary<string, VfxTx> _priorBroadcasted = Globals.BroadcastedTrxDict;
        private readonly V _caster = NewKey();
        private readonly Network _network = new();

        public ProbationWhileRunningTests() : base(realMainnetRules: false)
        {
            Globals.IsChainSynced = true;
            Globals.IsBlockCaster = true;
            Globals.ValidatorAddress = _caster.Address;
            Globals.CertEnforceHeight = long.MaxValue;
            Globals.BlockCasters = new ConcurrentBag<Peers> { new Peers { ValidatorAddress = _caster.Address, PeerIP = "10.8.0.9" } };
            Globals.NetworkValidators = new ConcurrentDictionary<string, NetworkValidator>();
            Globals.HttpClientFactory = _network;
            BlockchainData.ChainRef = "test-chain";
            BlockDownloadService.BlockDict.Clear();
            Forget();
        }

        public override void Dispose()
        {
            Forget();
            BlockDownloadService.BlockDict.Clear();
            Globals.CasterApprovedBlockHashDict.Clear();
            Globals.BlockHashes = _priorHashes;
            Globals.BroadcastedTrxDict = _priorBroadcasted;
            Globals.HttpClientFactory = _priorFactory;
            Globals.NetworkValidators = _priorValidators;
            Globals.BlockCasters = _priorCasters;
            Globals.CertEnforceHeight = _priorCert;
            Globals.ValidatorAddress = _priorAddress;
            Globals.IsBlockCaster = _priorCaster;
            Globals.IsChainSynced = _priorSynced;
            BlockchainData.ChainRef = _priorChainRef;
            base.Dispose();
        }

        private static void Forget()
        {
            BlockValidatorService.ResetProbationForTests();
            BlockcasterNode.ForgetUndeliveredWinners();
            ProofUtility.ForgetRefusedBlockProducersInMemory();
            ProofUtility.StartOfSearch();
            ProofUtility.ClearProofGenerationCache();
            CasterMembershipStore.InvalidateCache();
        }

        private static VfxBlock BlockOf(V by, params VfxTx[] with)
        {
            var height = Globals.LastBlock.Height + 1;
            var reward = new VfxTx { FromAddress = "Coinbase_BlkRwd", ToAddress = by.Address, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), Amount = 0.0M };
            reward.Build();
            var block = new VfxBlock
            {
                Height = height, Version = BlockVersionUtility.GetBlockVersion(height), PrevHash = Globals.LastBlock.Hash, Validator = by.Address, ChainRefId = "test-chain",
                Transactions = with.Prepend(reward).ToList(), NumOfTx = 1 + with.Length, Timestamp = TimeUtil.GetTime(), ValidatorAnswer = ProofUtility.ComputeVrf(by.Pub, height, Globals.LastBlock.Hash).ProofHash,
            };
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, by.Key, by.Pub);
            return block;
        }

        /// <summary>The next block, taken as a node takes one the casters agreed on.</summary>
        private async Task<bool> TakeABlock(params VfxTx[] with)
        {
            var block = BlockOf(Signers[0], with);
            Globals.CasterApprovedBlockHashDict[block.Height] = block.Hash;
            return await BlockValidatorService.ValidateBlock(block, false);
        }

        private async Task TakeBlocks(int count)
        {
            for (var i = 0; i < count; i++)
                Assert.True(await TakeABlock());
        }

        /// <summary>What this node answers a caster, as this release asks and as earlier ones did.</summary>
        private static (string? Now, string? Before) Answers() =>
            (((OkObjectResult)new ValidatorController().ProducerReadyCheck(probation: true).Result!).Value as string,
             ((OkObjectResult)new ValidatorController().ProducerReadyCheck().Result!).Value as string);

        // ── The node itself ────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The mark this node sets while it runs that says nothing of missing writes: transactions refused in ten blocks in a
        /// row, and no snapshot to go back to. The blocks that follow apply, so the state was not the reason.
        /// </summary>
        [Fact]
        public async Task AStateMarkedFailedWhileTheNodeRuns_IsOnProbationAtOnce_UntilEnoughCleanBlocks()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(2);
            Assert.True(Globals.ProducerReady);
            Assert.Equal(("true", "true"), Answers());

            await RefuseTransactionsUntilRecovery();
            // The failed status becomes visible before the recovery releases its interlock.
            for (var i = 0; i < 200 && (StateTreiStatusService.IsSynced() || ForkRecoveryUtility.IsRecoveryInProgress); i++)
                await Task.Delay(50);
            Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);

            Assert.StartsWith("Repeated TX validation failures", StateTreiStatusService.GetStatus()!.LastFailureReason);
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.False(Globals.ProducerReady);
            Assert.Equal(("probation", "false"), Answers());

            await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS - 1);
            Assert.False(Globals.ProducerReady);
            await TakeBlocks(1);
            Assert.True(StateTreiStatusService.IsSynced()); // and with it snapshots are taken again
            Assert.True(Globals.ProducerReady);
            Assert.Equal(("true", "true"), Answers());
        }

        private async Task RefuseTransactionsUntilRecovery()
        {
            using var clock = new RecoveryClock(capture: false);
            for (var i = 0; i < BlockValidatorService.TX_FAIL_RECOVERY_THRESHOLD; i++)
            {
                if (i == BlockValidatorService.TX_FAIL_RECOVERY_THRESHOLD - 1) clock.Now = 60_000;
                var tx = new VfxTx { FromAddress = Minter.Address, ToAddress = Signers[0].Address, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), Amount = 1_000M + i, Fee = 0.01M, Nonce = 0 };
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
                Assert.False(await TakeABlock(tx));
            }
        }

        [Fact]
        public async Task RecoveryScheduledByRejectedTransactionsLeavesANewerBlockAlone()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(2);
            StateSnapshotService.InvalidateAbove(-1);
            var height = Globals.LastBlock.Height;
            var pending = new List<Func<Task>>();
            var previous = BlockValidatorService.ScheduleTransactionRecoveryForTests;
            try
            {
                BlockValidatorService.ScheduleTransactionRecoveryForTests = pending.Add;
                await RefuseTransactionsUntilRecovery();
            }
            finally { BlockValidatorService.ScheduleTransactionRecoveryForTests = previous; }

            var recover = Assert.Single(pending);
            Assert.Equal(height, Globals.LastBlock.Height);
            Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
            Assert.True(await TakeABlock());
            var hash = Globals.LastBlock.Hash;
            var before = StateTreiStatusService.GetStatus()!;
            Assert.True(before.IsSynced);
            await recover();
            Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
            Assert.Equal(height + 1, Globals.LastBlock.Height);
            Assert.Equal(hash, Globals.LastBlock.Hash);
            var after = StateTreiStatusService.GetStatus()!;
            Assert.True(after.IsSynced);
            Assert.Equal(before.LastSyncTime, after.LastSyncTime);
            Assert.Equal(before.LastFailureReason, after.LastFailureReason);
            Assert.Equal(("true", "true"), Answers());
        }

        /// <summary>The wallet and the pool come after the state: an error there, at every block, says nothing about it and holds no healthy node back.</summary>
        [Fact]
        public async Task AnErrorOnceABlocksStateIsIn_HoldsNothingBack()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            var tip = Globals.LastBlock.Height;
            Globals.BroadcastedTrxDict = null!; // read once the block's state is in
            for (var i = 1; i <= 3; i++)
            {
                Assert.False(await TakeABlock());
                Assert.Equal(tip + i, Globals.LastBlock.Height);
                Assert.True(StateTreiStatusService.IsSynced());
                Assert.Equal(("true", "true"), Answers());
            }
        }

        /// <summary>The state misses a block that was stored and never applied: blocks applied after it do not bring its writes back.</summary>
        [Fact]
        public async Task AnErrorBeforeAStoredBlockWasApplied_IsNotClearedByCleanBlocks()
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            var tip = Globals.LastBlock.Height;

            Globals.BlockHashes = null!; // written between the block's store and its state
            Assert.False(await TakeABlock());
            Globals.BlockHashes = _priorHashes;

            Assert.Equal(tip + 1, Globals.LastBlock.Height); // stored
            Assert.True(StateTreiStatusService.NeedsRepair());
            Assert.False(Globals.ProducerReady);
            await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS + 5);
            Assert.False(StateTreiStatusService.IsSynced());
            Assert.False(Globals.ProducerReady);
        }

        /// <summary>
        /// Held back by more than its probation, a node says so: no caster takes it however many are on probation. One that
        /// judges no block until its state is repaired (outvoted on its slashing state, or stopped inside a burn) is one.
        /// </summary>
        [Theory]
        [InlineData("resyncing", false)]
        [InlineData("outvoted", false)]
        [InlineData("burn cut off", false)]
        [InlineData("missing writes", true)]
        public async Task OnProbation_ANodeSaysSoOnlyWhenItCanStillServeABlock(string besides, bool canServe)
        {
            await Start();
            StateTreiStatusService.SetFailed("a failure");
            Assert.Equal(("probation", "false"), Answers());
            if (besides == "resyncing") Globals.IsChainSynced = false;
            else if (besides == "outvoted") StateTreiStatusService.SetSlashDigestOutvoted(Globals.LastBlock.Height, "outvoted");
            else if (besides == "burn cut off") Assert.True(StateTreiStatusService.SetBurnCutOff("a burn cut off"));
            else StateTreiStatusService.SetIncompleteApply("a block not applied");
            var answers = Answers();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height); // lifts the mark this process holds
            Assert.Equal((canServe ? "probation" : "false", "false"), answers);
        }

        private const string From = "xRBXprobationSender", To = "xProbationReceiver";

        /// <summary>
        /// A delayed payment that falls due and meets an account row this node cannot read, before anything of it was written or
        /// after its sender's half. It is settled later than on the other nodes, or its first half twice: that state is
        /// repaired, not waited out.
        /// </summary>
        [Theory]
        [InlineData(From)]
        [InlineData(To)]
        public async Task ASettlementThisNodeCouldNotMakeInTime_IsNotClearedByCleanBlocks(string unreadable)
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await TakeBlocks(1);
            var accounts = StateData.GetAccountStateTrei();
            accounts.Insert(new AccountStateTrei { Key = From, Balance = 5M, LockedBalance = 3M, StateRoot = "" });
            accounts.Insert(new AccountStateTrei { Key = To, Balance = 0M, LockedBalance = 1M, StateRoot = "" });
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = "due-payment", FromAddress = From, ToAddress = To, Amount = 1M, Height = 1, ConfirmTimestamp = 1,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            });
            var raw = DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI);
            var row = raw.FindOne(x => x["Key"] == unreadable);
            var balance = row["Balance"];
            row["Balance"] = "not a number";
            raw.Update(row);

            await TakeBlocks(1);
            Assert.True(StateTreiStatusService.NeedsRepair());
            Assert.False(Globals.ProducerReady);

            row = raw.FindOne(x => x["Key"] == unreadable);
            row["Balance"] = balance;
            raw.Update(row);
            await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS + 1);
            Assert.Equal(1M, StateData.GetSpecificAccountStateTrei(To)!.Balance); // settled since, and still not cleared
            Assert.True(BlockValidatorService.GetProbationStatus().Active);
        }

        /// <summary>
        /// A settlement whose write is refused for its size is refused on every node at the same block. No caster casts while it
        /// waits for a repair, so that one is on probation alone, which leaves the casters casting and is cleared by clean blocks.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASettlementRefusedOnEveryNodeAlike_LeavesNoNodeWaitingForARepair(bool rethrown)
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = "due-payment", FromAddress = From, ToAddress = To, Amount = 1M, Height = 1, ConfirmTimestamp = 1,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            });
            Exception tooLarge = new LiteDB.LiteException(0, "Document size exceed 1 limit");
            try
            {
                StateData.SettleRowForTests = _ => throw (rethrown ? new InvalidOperationException("not written", tooLarge) : tooLarge);
                await TakeBlocks(1);
            }
            finally { StateData.SettleRowForTests = null; }
            Assert.StartsWith("Reserve settlement due-payment failed", StateTreiStatusService.GetStatus()!.LastFailureReason);
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(("probation", "false"), Answers());
            await TakeBlocks(BlockValidatorService.STATE_PROBATION_BLOCKS);
            Assert.True(Globals.ProducerReady);
        }

        // ── The casters ────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>The eligible producers of the next height, the winner first, each serving its block.</summary>
        private async Task<List<V>> Producers(int count, bool withThisNode = false)
        {
            await Start();
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            var next = Globals.LastBlock.Height + 1;
            var producers = Signers.Take(count).ToList();
            if (withThisNode)
            {
                // This node is the producer with the lowest VRF.
                var self = producers.OrderBy(s => ProofUtility.ComputeVrf(s.Pub, next, Globals.LastBlock.Hash).VrfNumber).First();
                Globals.ValidatorAddress = self.Address;
            }
            for (var i = 0; i < producers.Count; i++)
            {
                var v = producers[i];
                Globals.NetworkValidators[v.Address] = new NetworkValidator { Address = v.Address, IPAddress = $"10.7.0.{i + 1}", PublicKey = v.Pub, IsFullyTrusted = true, LastSeen = TimeUtil.GetTime(), CheckFailCount = 0 };
                _network.Blocks[$"10.7.0.{i + 1}"] = JsonConvert.SerializeObject(BlockOf(v));
            }
            ProofUtility.ClearProofGenerationCache();
            return producers.OrderBy(s => ProofUtility.ComputeVrf(s.Pub, next, Globals.LastBlock.Hash).VrfNumber).ToList();
        }

        private void Answer(V node, string ready) => _network.Ready[Globals.NetworkValidators[node.Address].IPAddress] = ready;

        /// <summary>A round's search for a producer that can serve its block, as the casting loop runs it: the one found, and those checked.</summary>
        private static async Task<(string? Winner, List<string> Checked, List<string> Counted)> Round()
        {
            ProofUtility.StartOfSearch();
            var height = Globals.LastBlock.Height + 1;
            var proofs = BlockcasterNode.WithoutUndeliveredWinners(await ProofUtility.GenerateProofs(), height);
            List<string> excluded = new(), asked = new(), counted = new();
            var candidate = await ProofUtility.SortProofs(proofs);
            while (candidate != null)
            {
                Assert.True(asked.Count < 20, "the search ends");
                asked.Add(candidate.Address);
                if ((await ProofUtility.VerifyWinnerAvailability(candidate, height, 5_000)).Item1) break;
                if (BlockcasterNode.CountsAgainstCandidate(Globals.NetworkValidators[candidate.Address], candidate.Address, height)) counted.Add(candidate.Address);
                excluded.Add(candidate.Address);
                candidate = await BlockcasterNode.NextCandidateAsync(proofs, excluded);
            }
            return (candidate?.Address, asked, counted);
        }

        /// <summary>The casting loop itself searches that way: from nothing passed over, on to the next candidate as above.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void TheCastingLoop_SearchesAsTheseTestsDo()
        {
            var source = File.ReadAllText(Path.Combine(RepoRoot(), "VerifiedXCore", "Nodes", "BlockcasterNode.cs"));
            var search = source.IndexOf("ProofUtility.StartOfSearch();", StringComparison.Ordinal);
            var loop = source.IndexOf("while (!verificationResult && verifySw.ElapsedMilliseconds < WINNER_VERIFY_TIMEOUT_MS)", StringComparison.Ordinal);
            var next = source.IndexOf("winningCasterProof = await NextCandidateAsync(candidateProofs, ExcludeValList);", StringComparison.Ordinal);
            Assert.True(search > 0 && search < loop && loop < next, $"{search} {loop} {next}");
        }

        private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        private static List<string> Addresses(params V[] nodes) => nodes.Select(n => n.Address).ToList();

        [Fact]
        public async Task AFewOnProbation_ArePassedOver_AndNotCountedAsUnreachable()
        {
            var p = await Producers(4);
            Answer(p[0], "probation");
            Answer(p[1], "probation");
            for (var round = 0; round < 3; round++) // the same in every round of the height
            {
                var (winner, asked, counted) = await Round();
                Assert.Equal(p[2].Address, winner);
                Assert.Equal(Addresses(p[0], p[1], p[2]), asked);
                Assert.Empty(counted);
            }
        }

        /// <summary>One fault put them all on probation: the round costs two checks more, not one for every node, and has a winner.</summary>
        [Fact]
        public async Task ManyOnProbation_AreNotAllPassedOver()
        {
            var p = await Producers(4);
            foreach (var v in p) Answer(v, "probation");
            for (var round = 0; round < 3; round++)
            {
                var (winner, asked, _) = await Round();
                Assert.Equal(p[2].Address, winner);
                Assert.Equal(3, asked.Count);
            }

            // The one taken delivered nothing: the next is taken, with nobody asked besides.
            Assert.True(BlockcasterNode.NoteUndeliveredWinner(Globals.LastBlock.Height + 1, p[2].Address, "no block from it"));
            Assert.Equal(p[3].Address, (await Round()).Winner);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task WhenOnlyNodesOnProbationAreLeft_TheFirstOfThemIsTakenInTheSameRound(int count)
        {
            var p = await Producers(count);
            foreach (var v in p) Answer(v, "probation");
            for (var round = 0; round < 3; round++)
            {
                var (winner, asked, counted) = await Round();
                Assert.Equal(p[0].Address, winner);
                Assert.Equal(count + 1, asked.Count);
                Assert.Empty(counted);
            }
        }

        /// <summary>A node held back by more than its probation is never taken, and a node that says only "false" is one.</summary>
        [Fact]
        public async Task ANodeThatIsNotReady_IsRefusedHoweverManyAreOnProbation()
        {
            var p = await Producers(3);
            Answer(p[0], "false");
            Answer(p[1], "probation");
            Answer(p[2], "false");
            var (winner, asked, counted) = await Round();
            Assert.Equal(p[1].Address, winner);
            Assert.Equal(Addresses(p[0], p[1], p[2], p[1]), asked);
            Assert.Equal(Addresses(p[0], p[2]), counted);

            Answer(p[1], "false");
            Assert.Null((await Round()).Winner);
        }

        /// <summary>A caster on probation passes itself over as the others do, so they look for the same winner; alone, it takes itself.</summary>
        [Theory]
        [InlineData(2, false)]
        [InlineData(1, true)]
        public async Task ACasterOnProbation_PassesItselfOver_UnlessNobodyElseIsLeft(int count, bool takesItself)
        {
            var p = await Producers(count, withThisNode: true);
            Assert.Equal(Globals.ValidatorAddress, p[0].Address);
            Assert.Equal(p[0].Address, (await Round()).Winner);

            StateTreiStatusService.SetFailed("a failure while the node runs");
            Assert.Equal(p[takesItself ? 0 : 1].Address, (await Round()).Winner);
        }

        /// <summary>The producers' nodes: each serves its block, and answers whether it is ready as this release does.</summary>
        private sealed class Network : IHttpClientFactory
        {
            public readonly ConcurrentDictionary<string, string> Blocks = new(), Ready = new();
            public HttpClient CreateClient(string name) => new(new Handler(this));

            private sealed class Handler : HttpMessageHandler
            {
                private readonly Network _of;
                public Handler(Network of) => _of = of;
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                {
                    var (host, path) = (request.RequestUri!.Host, request.RequestUri.AbsolutePath);
                    var ready = _of.Ready.GetValueOrDefault(host, "true");
                    if (ready == "probation" && !request.RequestUri.Query.Contains("probation=true")) ready = "false";
                    var body = path.EndsWith("/GetWalletVersion") ? "999.0.0" : path.EndsWith("/GetBlockHeight") ? Globals.LastBlock.Height.ToString()
                        : path.EndsWith("/ProducerReady") ? ready : path.Contains("/VerifyBlock/") ? _of.Blocks[host] : "0";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
                }
            }
        }
    }
}
