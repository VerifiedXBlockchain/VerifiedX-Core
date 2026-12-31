using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.VoteIsTopicVoteHeight a vote names TopicVote() as its function, in a block and in the apply; the pool and a proposal ask for it at every
    /// height. The voter's address is compared exactly from the same height, in the check and in the save.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        private const string AlreadyVoted = "You have already voted on this topic and may not do so again.";
        private const string NotTheSender = "Vote address must match the transactions From Address.";
        private const string VotingEnded = "Voting for this topic has ended.";

        private static async Task WithTopicVotesFrom(long height, Func<Task> act)
        {
            var prior = Globals.VoteIsTopicVoteHeight;
            try { Globals.VoteIsTopicVoteHeight = height; await act(); }
            finally { Globals.VoteIsTopicVoteHeight = prior; }
        }

        private static string AnEndedTopic()
        {
            var topic = TopicTrei.GetSpecificTopic(AnOpenTopic())!;
            topic.VotingEndDate = DateTime.UtcNow.AddDays(-1);
            TopicTrei.UpdateTopic(topic);
            return topic.TopicUID;
        }

        /// <summary>A yes (or <paramref name="type"/>) from <paramref name="sender"/>, in its own name unless another is given; no Function at all when that is null.</summary>
        private static Transaction AVote(Key sender, string topic, string? function = "TopicVote()", string? name = null, VoteType type = VoteType.Yes)
        {
            var data = new JObject();
            if (function != null) data["Function"] = function;
            data["Vote"] = JObject.FromObject(new Vote { TopicUID = topic, Address = name ?? sender.Address, VoteType = type });
            return Sign(new Transaction
            {
                FromAddress = sender.Address, ToAddress = "Vote_Base", Amount = 0.0M, Nonce = StateOf(sender.Address).Nonce, TransactionType = TransactionType.VOTE,
                Data = data.ToString(Formatting.None),
            }, sender);
        }

        private static async Task<string?> PoolRefusal(Transaction tx)
        {
            var (valid, why) = await TransactionValidatorService.VerifyTX(Copy(tx));
            Assert.Equal(valid, await PeerTakes(tx));
            return valid ? null : why;
        }

        private static async Task<string?> BlockRefusal(Transaction tx)
        {
            var (valid, why) = await TransactionValidatorService.VerifyTX(Copy(tx), false, true, false, null, false, Tip + 1, Now);
            return valid ? null : why;
        }

        private static Transaction Copy(Transaction tx) => JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;

        private Task<bool> TakenInABlock(params Transaction[] txs) => BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, txs)), false);

        /// <summary>A topic's yes votes, and the addresses its rows name, in the order they were written.</summary>
        private static (int Yes, string Names) Tally(string topic) =>
            (TopicTrei.GetSpecificTopic(topic)!.VoteYes, string.Join(",", Vote.GetVotes()!.FindAll().Where(v => v.TopicUID == topic).OrderBy(v => v.Id).Select(v => v.Address)));

        /// <summary>The pool asks for a TopicVote() at every height, a block at the height and above; on an open topic and on one that has ended.</summary>
        [Theory]
        [InlineData("X()")]
        [InlineData("TopicVote")]
        [InlineData("")]
        [InlineData(null)]
        public async Task AVoteWithAnotherFunction_IsRefusedByThePool_AndByABlockFromTheHeight(string? function)
        {
            await Start();
            foreach (var topic in new[] { AnOpenTopic(), AnEndedTopic() })
                foreach (var (after, refused) in new[] { (2, false), (1, true), (0, true) })
                    await WithTopicVotesFrom(Tip + after, async () =>
                    {
                        var (sender, other) = (Funded(6_000M), Funded(6_000M));
                        var (vote, before, tip) = (AVote(sender, topic, function, other.Address), Tally(topic), Tip);
                        Assert.Equal(TransactionValidatorService.VoteIsTopicVoteReason, await PoolRefusal(vote));
                        Assert.Equal(refused ? TransactionValidatorService.VoteIsTopicVoteReason : null, await BlockRefusal(vote));
                        Assert.Equal(!refused, await TakenInABlock(vote));
                        Assert.Equal(refused ? before : (before.Yes + 1, before.Names + other.Address), Tally(topic));
                        Assert.Equal(refused ? tip : tip + 1, Tip);
                        // The address of a refused vote still votes.
                        if (refused && TopicTrei.GetSpecificTopic(topic)!.VotingEndDate.ToUniversalTime() > DateTime.UtcNow)
                            Assert.True(await TakenInABlock(AVote(other, topic)));
                    });
        }

        /// <summary>The apply counts at each height what the check takes there.</summary>
        [Theory]
        [InlineData("X()")]
        [InlineData(null)]
        [InlineData("TopicVote()")]
        public async Task TheApplyCountsAVote_ByTheReadingOfTheCheck(string? function)
        {
            await Start();
            foreach (var (after, counts) in new[] { (2, true), (1, function == "TopicVote()"), (0, function == "TopicVote()") })
                await WithTopicVotesFrom(Tip + after, async () =>
                {
                    var (sender, topic) = (Funded(6_000M), AnOpenTopic());
                    await Apply(Tip + 1, AVote(sender, topic, function));
                    Assert.Equal(counts ? (1, sender.Address) : (0, ""), Tally(topic));
                });
        }

        /// <summary>
        /// The recount of a topic comes to the tally of the apply: by the function on both sides of the height, one vote for an address, and a topic named in capitals.
        /// </summary>
        [Fact]
        public async Task TheRecountOfATopic_CountsAsTheApplyDoes()
        {
            await Start();
            await WithTopicVotesFrom(Tip + 2, async () =>
            {
                var (below, sender, voter, other, topic) = (Funded(6_000M), Funded(6_000M), Funded(6_000M), Funded(6_000M), AnOpenTopic());
                Assert.True(await TakenInABlock(AVote(below, topic, "X()")));
                Assert.Equal(Globals.VoteIsTopicVoteHeight, Tip + 1);
                await Apply(Tip + 1, AVote(sender, topic, "X()"), AVote(voter, topic), AVote(voter, topic), AVote(other, topic.ToUpperInvariant()));
                BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
                var applied = Tally(topic);
                Assert.Equal((3, $"{below.Address},{voter.Address}"), applied); // the third row names the topic in capitals

                await TopicTrei.AuditTopic(topic);
                Assert.Equal(applied, Tally(topic));

                // One that is off is put right.
                var row = TopicTrei.GetSpecificTopic(topic)!;
                row.VoteYes = 7;
                TopicTrei.UpdateTopic(row);
                await TopicTrei.AuditTopic(topic);
                Assert.Equal(applied, Tally(topic));
            });
        }

        /// <summary>A vote the apply did not save below the height does not stand for the one its address casts from the height on.</summary>
        [Fact]
        public async Task TheRecountOfATopic_CountsTheVoteCastFromTheHeightOn()
        {
            await Start();
            await WithTopicVotesFrom(Tip + 2, async () =>
            {
                var (sender, second, voter, topic) = (Funded(6_000M), Funded(6_000M), Funded(6_000M), AnOpenTopic());
                await Apply(Tip + 1, AVote(sender, topic, "X()", voter.Address.ToLowerInvariant()), AVote(second, topic, "X()", voter.Address, VoteType.No));
                BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
                await Apply(Tip + 1, AVote(voter, topic));
                BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
                Assert.Equal((2, $"{voter.Address.ToLowerInvariant()},{voter.Address}"), Tally(topic));

                await TopicTrei.AuditTopic(topic);
                Assert.Equal(2, TopicTrei.GetSpecificTopic(topic)!.VoteYes);
            });
        }

        /// <summary>A vote is judged and written at the height of the block that carries it, whatever height its transaction names.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1_000_000)]
        public async Task AVote_IsAppliedAtTheHeightOfItsBlock(long named)
        {
            await Start();
            foreach (var after in new[] { 2, 1 })
                await WithTopicVotesFrom(Tip + after, async () =>
                {
                    var (voter, topic) = (Funded(6_000M), AnOpenTopic());
                    // A row the database's own comparison may take for the voter's: it counts below the height only.
                    Vote.GetVotes()!.InsertSafe(new Vote { TopicUID = topic, Address = voter.Address.ToLowerInvariant(), TransactionHash = "t", BlockHeight = 1 });
                    var alike = Vote.CheckSpecificAddressVoteOnTopic(voter.Address, topic, Tip + 1);
                    var vote = AVote(voter, topic);
                    vote.Height = named;
                    await Apply(Tip + 1, vote);
                    Assert.Equal(alike ? 0 : 1, TopicTrei.GetSpecificTopic(topic)!.VoteYes);
                    if (after == 1) Assert.False(alike);
                    if (!alike) Assert.Equal(Tip, Vote.GetVotes()!.FindAll().Single(v => v.TopicUID == topic && v.Address == voter.Address).BlockHeight);
                });
        }

        /// <summary>A proposal takes the TopicVote() from the pool and leaves out a vote with another function.</summary>
        [Fact]
        public async Task AProposal_CarriesOnlyTopicVotes_AtEveryHeight()
        {
            await Start();
            await WithTopicVotesFrom(long.MaxValue, async () =>
            {
                var (sender, other, voter, topic) = (Funded(6_000M), Funded(6_000M), Funded(6_000M), AnOpenTopic());
                var (vote, own) = (AVote(sender, topic, "X()", other.Address), AVote(voter, topic));
                Pooled(vote);
                Assert.True(await PeerTakes(own));
                var block = await CraftAndRelay();
                Assert.DoesNotContain(block.Transactions, t => t.Hash == vote.Hash);
                Assert.Contains(block.Transactions, t => t.Hash == own.Hash);
                Assert.Equal((1, voter.Address), Tally(topic));
            });
        }

        /// <summary>The rules of a TopicVote() hold as before, on both sides of the height.</summary>
        [Fact]
        public async Task ATopicVote_InAnothersName_OnAnEndedTopic_OrOnATopicWhoseIdIsNotPlain_IsRefused()
        {
            await Start();
            var (open, ended) = (AnOpenTopic(), AnEndedTopic());
            foreach (var after in new[] { 2, 1, 0 })
                await WithTopicVotesFrom(Tip + after, async () =>
                {
                    var (sender, other) = (Funded(6_000M), Funded(6_000M));
                    foreach (var (vote, why) in new[]
                             {
                                 (AVote(sender, open, name: other.Address), NotTheSender), (AVote(sender, open, name: sender.Address + "\u180F"), NotTheSender),
                                 (AVote(sender, ended), VotingEnded),
                                 (AVote(sender, open + "\u180F"), "This transaction names a name, address or id in characters other than plain ASCII."),
                             })
                    {
                        Assert.Equal(why, await PoolRefusal(vote));
                        Assert.Equal(why, await BlockRefusal(vote));
                        Assert.False(await TakenInABlock(vote));
                    }
                    Assert.Equal((0, ""), Tally(open));
                });
        }

        /// <summary>A vote goes from the pool into a block and is counted, below the height, at it and above; the same address votes once.</summary>
        [Fact]
        public async Task AVote_IsCountedOnce_OnBothSidesOfTheHeight()
        {
            await Start();
            foreach (var after in new[] { 2, 1, 0 })
                await WithTopicVotesFrom(Tip + after, async () =>
                {
                    var (voter, topic) = (Funded(6_000M), AnOpenTopic());
                    var vote = AVote(voter, topic);
                    Assert.Null(await PoolRefusal(vote));
                    Assert.Contains((await CraftAndRelay()).Transactions, t => t.Hash == vote.Hash);
                    Assert.Equal((1, voter.Address), Tally(topic));

                    var again = AVote(voter, topic);
                    Assert.Equal(AlreadyVoted, await PoolRefusal(again));
                    Assert.Equal(AlreadyVoted, await BlockRefusal(again));
                    Assert.False(await TakenInABlock(again));
                    Assert.Equal((1, voter.Address), Tally(topic));
                });
        }

        /// <summary>
        /// Another spelling of an address: a character added, or small letters.
        /// </summary>
        private static string Respelled(string address, string how) => how == "small letters" ? address.ToLowerInvariant() : address + how;

        /// <summary>
        /// A row written below the height counts, from the height on, for exactly the address it holds: in the pool, in the check of a block and in the save.
        /// </summary>
        [Theory]
        [InlineData("\u180F")]
        [InlineData("\u0001")]
        [InlineData("small letters")]
        [InlineData("")]
        public async Task ARowFromBelowTheHeight_CountsForExactlyItsOwnAddress(string how)
        {
            await Start();
            var (sender, voter, topic) = (Funded(6_000M), Funded(6_000M), AnOpenTopic());
            var name = Respelled(voter.Address, how);
            await WithTopicVotesFrom(Tip + 2, async () =>
            {
                Assert.True(await TakenInABlock(AVote(sender, topic, "X()", name)));
                Assert.Equal((1, name), Tally(topic));

                var vote = AVote(voter, topic); // for the block at the height
                Assert.Equal(Globals.VoteIsTopicVoteHeight, Tip + 1);
                var voted = name == voter.Address;
                Assert.Equal(voted ? AlreadyVoted : null, await PoolRefusal(vote));
                Assert.Equal(voted ? AlreadyVoted : null, await BlockRefusal(vote));
                Assert.Equal(!voted, await TakenInABlock(vote));
                Assert.Equal(voted ? (1, name) : (2, $"{name},{voter.Address}"), Tally(topic));

                Assert.Equal(AlreadyVoted, await BlockRefusal(AVote(voter, topic)));
            });
        }

        /// <summary>From the height a vote is written under its sender's exact address only.</summary>
        [Theory]
        [InlineData("\u180F")]
        [InlineData("small letters")]
        public async Task FromTheHeight_AVoteIsWrittenUnderItsSendersExactAddress(string how)
        {
            await Start();
            await WithTopicVotesFrom(Tip + 1, async () =>
            {
                var (voter, topic) = (Funded(6_000M), AnOpenTopic());
                foreach (var function in new[] { "X()", "TopicVote()" })
                    Assert.False(await TakenInABlock(AVote(voter, topic, function, Respelled(voter.Address, how))));
                Assert.True(await TakenInABlock(AVote(voter, topic)));
                Assert.Equal((1, voter.Address), Tally(topic));
            });
        }

        /// <summary>
        /// A vote's block taken back and given again, and the state rebuilt from the first block, come to the same rows and the same tally.
        /// </summary>
        [Theory]
        [InlineData("\u180F")]
        [InlineData("small letters")]
        public async Task AVoteTakenBackAndCastAgain_AndARebuild_ComeToTheSameRows(string how)
        {
            await Start();
            var (sender, voter, topic) = (Funded(6_000M), Funded(6_000M), AnOpenTopic());
            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            // What this harness wrote by hand, as the chain started from it.
            var accounts = StateData.GetAccountStateTrei().FindAll().ToList();
            var topics = TopicTrei.GetTopics()!.FindAll().ToList();
            await WithTopicVotesFrom(Tip + 2, async () =>
            {
                var name = Respelled(voter.Address, how);
                Assert.True(await TakenInABlock(AVote(sender, topic, "X()", name)));
                var (below, half) = (Tally(topic), Tip);
                StateTreiStatusService.SetSynced(half);
                await StateSnapshotService.UpdateCycleAsync(half, Globals.LastBlock.Hash);

                var carrying = NextBlock(null, null, AVote(voter, topic));
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(carrying), false));
                var voted = Tally(topic);
                Assert.Equal((2, $"{name},{voter.Address}"), voted);

                Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
                Assert.Equal((half, below), (Tip, Tally(topic)));
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(carrying), false));
                Assert.Equal((half + 1, voted), (Tip, Tally(topic)));

                var wiped = false;
                BlockRollbackUtility.StateWipedForTests = () =>
                {
                    wiped = true;
                    Assert.Empty(Vote.GetVotes()!.FindAll());
                    foreach (var row in accounts) StateData.GetAccountStateTrei().InsertSafe(row);
                    foreach (var row in topics) TopicTrei.GetTopics()!.InsertSafe(row);
                };
                try { Assert.True(await BlockRollbackUtility.ResetTreis()); }
                finally { BlockRollbackUtility.StateWipedForTests = null; }
                Assert.True(wiped);
                Assert.Equal(voted, Tally(topic));
            });
        }
    }
}
