using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        /// <summary>A vote on its way through the pool, the proposal, the block's check and its apply, and one more on the same topic: each step asks for the voter's own votes.</summary>
        [Fact]
        public async Task AVoteOnItsWayIntoABlock_ReadsTheVotersOwnVotes()
        {
            await Start();
            VoteLookUpTests.VotesOfOthers(300);
            var (voter, topic) = (Funded(ValidatorService.ValidatorRequiredAmount() + 1M), AnOpenTopic());
            Transaction AVote() => Sign(new Transaction
            {
                FromAddress = voter.Address, ToAddress = "Vote_Base", Amount = 0.0M, Nonce = StateOf(voter.Address).Nonce, TransactionType = TransactionType.VOTE,
                Data = JsonConvert.SerializeObject(new { Function = "TopicVote()", Vote = new Vote { TopicUID = topic, Address = voter.Address, VoteType = VoteType.Yes } }),
            }, voter);
            var vote = AVote();
            var reads = BridgeStoreReads.OpenVotes();

            var into = await reads.DuringAsync(async () =>
            {
                Assert.True(await PeerTakes(vote));
                Assert.Contains((await CraftAndRelay()).Transactions, t => t.Hash == vote.Hash);
            });
            Assert.True(Voted(vote));
            Assert.True(into.Count >= 4, $"{into.Count} queries");
            VoteLookUpTests.AllByTheVoter(into);

            VoteLookUpTests.AllByTheVoter(await reads.DuringAsync(async () =>
                Assert.Equal((false, "You have already voted on this topic and may not do so again."), await TransactionValidatorService.VerifyTX(AVote()))));
        }
    }
}
