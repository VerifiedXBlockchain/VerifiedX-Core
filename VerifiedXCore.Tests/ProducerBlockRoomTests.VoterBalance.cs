using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.VoterBalanceAlwaysHeight the sender of a vote holds the validator balance after paying in every block, whether the node that judges it
    /// downloads blocks or not (TransactionValidatorService.AsksForTheVotersBalance); the pool and the producer judge it for the next block alike.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        private const string VoterHoldsTooLittle = "Balance is under 5000. Vote will not be allowed.";

        private static string AnOpenTopic()
        {
            var uid = Guid.NewGuid().ToString("N");
            TopicTrei.GetTopics()!.InsertSafe(new TopicTrei
            {
                TopicUID = uid, TopicName = "t", TopicDescription = "d", TopicOwnerAddress = AKey().Address, TopicOwnerSignature = "s", BlockHeight = Tip,
                TopicCreateDate = DateTime.UtcNow, VotingEndDate = DateTime.UtcNow.AddDays(30), VoterType = TopicVoterType.Validator, VoteTopicCategory = VoteTopicCategories.Other,
            });
            return uid;
        }

        /// <summary>A vote on an open topic whose sender is left with the validator balance and <paramref name="over"/> once it has paid.</summary>
        private static Transaction AVoteLeaving(decimal over, string function = "TopicVote()")
        {
            var voter = Funded(ValidatorService.ValidatorRequiredAmount());
            var vote = Sign(new Transaction
            {
                FromAddress = voter.Address, ToAddress = "Vote_Base", Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.VOTE,
                Data = JsonConvert.SerializeObject(new { Function = function, Vote = new Vote { TopicUID = AnOpenTopic(), Address = voter.Address, VoteType = VoteType.Yes } }),
            }, voter);
            LeftWith(vote, over);
            return vote;
        }

        private static void LeftWith(Transaction vote, decimal over)
        {
            var row = StateOf(vote.FromAddress);
            row.Balance = ValidatorService.ValidatorRequiredAmount() + vote.Amount + vote.Fee + over;
            StateData.GetAccountStateTrei().UpdateSafe(row);
        }

        private static bool Voted(Transaction vote) => Vote.GetVotes()!.Exists(v => v.TransactionHash == vote.Hash);

        private static SemaphoreSlim? DownloadLock(string? download) => download switch { "blocks" => Globals.BlocksDownloadSlim, "v2" => Globals.BlocksDownloadV2Slim, _ => null };

        private static async Task WhileDownloading(string? download, Func<Task> act)
        {
            var held = DownloadLock(download);
            if (held != null) Assert.True(held.Wait(0));
            try { await act(); }
            finally { held?.Release(); }
        }

        private static async Task WithTheVotersBalanceFrom(long height, Func<Task> act)
        {
            var prior = Globals.VoterBalanceAlwaysHeight;
            try { Globals.VoterBalanceAlwaysHeight = height; await act(); }
            finally { Globals.VoterBalanceAlwaysHeight = prior; }
        }

        /// <summary>
        /// One vote, 0.00000001 VFX short of what it must leave or with exactly that, in one block: judged live and as a downloaded one, by a node that
        /// downloads nothing and by one that does. From the height all say the same; below it each says what it did before.
        /// </summary>
        [Theory]
        [InlineData(null, false)]
        [InlineData("blocks", false)]
        [InlineData("v2", false)]
        [InlineData(null, true)]
        [InlineData("blocks", true)]
        [InlineData("v2", true)]
        public async Task AVoteInABlock_IsHeldToItsVotersBalance_FromTheHeight_WhateverTheNodeDownloads(string? download, bool holdsEnough)
        {
            await Start();
            foreach (var below in new[] { true, false })
                await WithTheVotersBalanceFrom(below ? Tip + 2 : Tip + 1, async () =>
                {
                    var vote = AVoteLeaving(holdsEnough ? 0M : -0.00000001M);
                    var taken = holdsEnough || (below && download != null);
                    await WhileDownloading(download, async () =>
                    {
                        foreach (var downloaded in new[] { false, true })
                        {
                            var (valid, why) = await TransactionValidatorService.VerifyTX(vote, downloaded, true, false, null, false, Tip + 1, Now);
                            Assert.Equal((taken, taken ? null : VoterHoldsTooLittle), (valid, valid ? null : why));
                        }
                        // A pool and a proposal, for the next block.
                        Assert.Equal(taken, (await TransactionValidatorService.VerifyTX(vote)).Item1);
                        Assert.Equal(taken, new ProposalPrecheck(Tip + 1).DeadReason(vote) == null);

                        var tip = Tip;
                        Assert.Equal(taken, await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, vote)), false, blockDownloads: download != null));
                        Assert.Equal((taken ? tip + 1 : tip, taken), (Tip, Voted(vote)));
                    });
                });
        }

        /// <summary>
        /// The balance is asked for with any function the Data names, as the vote counts with any below Globals.VoteIsTopicVoteHeight; below this rule's
        /// own height as before. A pool takes only a TopicVote().
        /// </summary>
        [Theory]
        [InlineData(null, "TopicVote")]
        [InlineData("blocks", "TopicVote")]
        [InlineData("v2", "")]
        public async Task AVoteWithAnotherFunction_IsHeldToTheSameBalance_FromTheHeight(string? download, string function)
        {
            await Start();
            foreach (var (below, holdsEnough) in new[] { (true, false), (false, false), (false, true) })
                await WithTheVotersBalanceFrom(below ? Tip + 2 : Tip + 1, async () =>
                {
                    var (vote, taken, tip) = (AVoteLeaving(holdsEnough ? 0M : -0.00000001M, function), below || holdsEnough, Tip);
                    await WhileDownloading(download, async () =>
                    {
                        Assert.Equal(TransactionValidatorService.VoteIsTopicVoteReason, (await TransactionValidatorService.VerifyTX(vote)).Item2);
                        Assert.Equal(taken, new ProposalPrecheck(Tip + 1).DeadReason(vote) == null);
                        Assert.Equal(taken, await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, vote)), false, blockDownloads: download != null));
                    });
                    Assert.Equal((taken ? tip + 1 : tip, taken), (Tip, Voted(vote)));
                });
        }

        /// <summary>A block the downloader fetched, taken from its staging map while it runs, as a node that catches up takes each: refused from the height.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ADownloadedBlock_WithAVoteWhoseSenderHoldsTooLittle_IsRefusedFromTheHeight(bool rule)
        {
            await Start();
            await WithTheVotersBalanceFrom(rule ? Tip + 1 : Tip + 2, async () =>
            {
                var (vote, tip) = (AVoteLeaving(-1M), Tip);
                Assert.True(BlockStaging.Stage(Relayed(NextBlock(null, null, vote)), "10.0.0.7"));
                await WhileDownloading("blocks", () => BlockValidatorService.ValidateBlocks());
                Assert.Equal((rule ? tip : tip + 1, !rule), (Tip, Voted(vote)));
            });
        }

        /// <summary>
        /// A vote in the pool whose sender has spent the balance since, and a download that begins once the producer has loaded its pool: from the height
        /// the vote leaves the pool, and the payment beside it is proposed.
        /// </summary>
        [Theory]
        [InlineData("blocks", true)]
        [InlineData("v2", true)]
        [InlineData("blocks", false)]
        [InlineData("v2", false)]
        public async Task AProducerWhoseDownloadBegins_ProposesNoVoteABlockRefuses(string download, bool rule)
        {
            await Start();
            await WithTheVotersBalanceFrom(rule ? Tip + 1 : Tip + 2, async () =>
            {
                var (vote, payment) = (AVoteLeaving(1M), Pay(Funded(), 0));
                Assert.True(await PeerTakes(vote));
                Assert.True(await PeerTakes(payment));
                LeftWith(vote, -1M);
                var (gate, held, before) = (DownloadLock(download)!, false, TransactionData.LoadedForTests);
                try
                {
                    TransactionData.LoadedForTests = () => held = gate.Wait(0);
                    var chosen = await TransactionData.ProcessTxPool();
                    Assert.True(held);
                    Assert.Contains(chosen, t => t.Hash == payment.Hash);
                    Assert.Equal((!rule, !rule), (chosen.Any(t => t.Hash == vote.Hash), InPool(vote)));
                }
                finally
                {
                    TransactionData.LoadedForTests = before;
                    if (held) gate.Release();
                }
            });
        }

        /// <summary>
        /// Whether this node downloads blocks is no fact of a block, so no rule of a transaction asks for it: in these files of the full check and the producer's
        /// quick one only TransactionValidatorService.AsksForTheVotersBalance does, for the blocks below its height. (ClockRules asks outside a block only.)
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void NoRuleOfATransaction_AsksWhetherThisNodeDownloadsBlocks()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "Services", "TransactionValidatorService.cs"))) dir = dir.Parent;
            Assert.NotNull(dir);
            var asks = new[]
                {
                    Path.Combine("Services", "TransactionValidatorService.cs"), Path.Combine("Privacy", "PrivateTransactionValidatorService.cs"),
                    Path.Combine("Services", "LedgerIntegrityRules.cs"), Path.Combine("Services", "SameBlockDebitGuard.cs"), Path.Combine("Data", "ProposalPrecheck.cs"),
                    Path.Combine("Bitcoin", "Attestation", "BtcAttestTxValidator.cs"), Path.Combine("Services", "SlashingEvidence.cs"), Path.Combine("Services", "Finality.cs"),
                }
                .SelectMany(file => File.ReadAllLines(Path.Combine(dir!.FullName, "VerifiedXCore", file)))
                .Where(line => line.Contains("BlocksDownloadSlim") || line.Contains("BlocksDownloadV2Slim")).Select(line => line.Trim()).ToList();
            Assert.Equal(new[] { "|| (function == \"TopicVote()\" && Globals.BlocksDownloadSlim.CurrentCount != 0 && Globals.BlocksDownloadV2Slim.CurrentCount != 0);" }, asks);
        }
    }
}
