using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From DataDatesAsTextHeight a token vote's key (holder, topic), which a block's one-vote-per-topic rule compares, holds
    /// a date-shaped topic id as the text it is. Read as a date it became this node's local time as text, so a vote naming
    /// "2026-11-18T12:00:00+00:00" and one naming "11/18/2026 12:00:00" were the same vote in UTC and two votes in Berlin.
    /// </summary>
    public class DataDatesAsTextTests
    {
        private static Transaction Vote(string topic) => new()
        {
            TransactionType = TransactionType.FTKN_TX, FromAddress = "xHolder",
            Data = JsonConvert.SerializeObject(new { Function = "TokenVoteTopicCast()", ContractUID = "abc:1", FromAddress = "xHolder", TopicUID = topic }),
        };

        [Fact]
        public void FromTheHeight_AVoteKeyHoldsADateShapedTopicAsItsText()
        {
            const string dated = "2026-11-18T12:00:00+00:00";
            var prior = Globals.DataDatesAsTextHeight;
            try
            {
                Globals.DataDatesAsTextHeight = 100;
                Assert.Equal("xHolder\u001d" + dated, LedgerIntegrityRules.TokenVoteKey(Vote(dated), 100));
                Assert.NotEqual(LedgerIntegrityRules.TokenVoteKey(Vote(dated), 100), LedgerIntegrityRules.TokenVoteKey(Vote("11/18/2026 12:00:00"), 100));

                // Below the height the topic was read as a date, and its key held other text.
                Assert.NotEqual("xHolder\u001d" + dated, LedgerIntegrityRules.TokenVoteKey(Vote(dated), 99));
            }
            finally { Globals.DataDatesAsTextHeight = prior; }
        }
    }
}
