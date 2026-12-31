using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>The number of validators a voting topic's result is counted against (StateData.NormalizeNewTopic).</summary>
    public partial class SeatRollCallTests
    {
        private static Transaction NewTopic(Seat owner, string uid) => Signed(owner, TransactionType.VOTE_TOPIC, JsonConvert.SerializeObject(new
        {
            Function = "TopicAdd()",
            Topic = new TopicTrei { TopicUID = uid, TopicName = "t", TopicDescription = "d", TopicOwnerAddress = owner.Address, ValidatorCount = 1, VotingEndDate = new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
        }));

        private static Transaction Yes(Seat voter, string uid) => Signed(voter, TransactionType.VOTE, JsonConvert.SerializeObject(new
        {
            Function = "TopicVote()", Vote = new Vote { TopicUID = uid, Address = voter.Address, VoteType = VoteType.Yes },
        }));

        /// <summary>
        /// Blocks carry the heartbeats of three of ten seats alone for over 1,000 blocks. A topic made at the height or later is
        /// counted against the ten, so the three votes in favour read as 30%. One made in the block before the height keeps the
        /// count of the previous release: the three, whose votes read as all of them.
        /// </summary>
        [Fact]
        public async Task ANewTopic_IsCountedAgainstTheSeats_WhateverHeartbeatsBlocksCarried()
        {
            var prior = (Globals.KeyHoldersBySeatHeight, Globals.VoteTopicRulesHeight);
            try
            {
                (Globals.KeyHoldersBySeatHeight, Globals.VoteTopicRulesHeight) = (1_700, 1);
                await Network(10, Start);
                var carried = _seats.Take(3).ToList();
                await Through(1_599);
                await Apply(1_600, carried.Select(s => Life(s)).ToArray());
                await Through(1_698);
                await Apply(1_699, NewTopic(carried[0], "before"));
                Assert.Equal(3, VBTCValidatorRegistry.GetActiveValidatorsAt(1_699).Count);
                await Apply(1_700, NewTopic(carried[1], "at"));
                await Apply(1_701, NewTopic(carried[2], "after"));
                await Apply(1_702, carried.SelectMany(s => new[] { "before", "at", "after" }.Select(uid => Yes(s, uid))).ToArray());

                (int, int, decimal) Result(string uid) => TopicTrei.GetSpecificTopic(uid) is var t ? (t!.ValidatorCount, t.VoteYes, t.PercentInFavor) : default;
                Assert.Equal((3, 3, 100M), Result("before"));
                Assert.Equal((10, 3, 30M), Result("at"));
                Assert.Equal((10, 3, 30M), Result("after"));
            }
            finally { (Globals.KeyHoldersBySeatHeight, Globals.VoteTopicRulesHeight) = prior; }
        }
    }
}
